# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Checks that a release is complete, from the release manifest: the builder workflow runs for the
# tag succeeded, the pre-release images exist, the release assets are attached and the packages
# are on the feed. A release is two-stage: publishing GitHub Release vX.Y.Z as a pre-release
# starts the builders, and a human then flips it to a full release, which promotes packages and
# images. Running these checks before the flip replaces looking at each of them by hand.
#
# Every check takes the external system it reads as a scriptblock, so a caller can run it against
# fakes with no network. Each check returns result rows (Category, Item, Expected, Actual, Passed)
# and never throws for a failed external call: a call that throws becomes a failed row carrying
# the message, so one unreachable system does not hide the other results.
#
# Row categories are Manifest, Release, Builder, Image, Asset and Feed. A package whose publication
# is held is checked like any other, because the flip promotes it whether or not the hold is still
# on: it is ready only if it was published. A failed row of a held package names the hold.
#
# The release facts, such as the version each contract package declares, come from the source
# tree of the tag being checked, never from the checkout this code runs in. The manifest is this
# checkout's, so a tag that carries a different one fails the Manifest row.

$ErrorActionPreference = 'Stop'

# No -Force, for the reason package-helpers.psm1 gives: re-importing a loaded module replaces the
# instance other modules already hold.
Import-Module (Join-Path $PSScriptRoot '../../package-helpers.psm1')
Import-Module (Join-Path $PSScriptRoot 'release-manifest.psm1')

# Where every pushed package version is visible, whether or not it has been released.
$script:FeedViewName = 'Local'

# The feed index the release workflows publish to.
$script:DefaultServiceIndexUrl = 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json'

$script:RunsPerPage = 100
$script:MaxRunPages = 10

# A GitHub request that has not answered by then fails its row instead of holding the run.
$script:RequestTimeoutSeconds = 60

function ConvertTo-PlainText {
    # A value that came from an API, a registry or an exception: control characters, including
    # line breaks and escape sequences, become spaces, so the value stays on the one line its row
    # is written on and cannot add a line to the log or the summary. Test-ReleaseReadiness.ps1
    # opens each of those lines with the row's verdict, so a value never starts a line, where the
    # runner would read it as a workflow command.
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [AllowNull()]
        [AllowEmptyString()]
        [object]
        $Value
    )

    return ([regex]::Replace([string] $Value, '[\x00-\x1F\x7F]+', ' ')).Trim()
}

function New-ReadinessRow {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Builds an in-memory object only.')]
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [string] $Category,
        [Parameter(Mandatory)] [string] $Item,
        [Parameter(Mandatory)] [string] $Expected,
        [Parameter(Mandatory)] [string] $Actual,
        [Parameter(Mandatory)] [bool] $Passed
    )

    [pscustomobject][ordered]@{
        Category = $Category
        Item     = ConvertTo-PlainText $Item
        Expected = ConvertTo-PlainText $Expected
        Actual   = ConvertTo-PlainText $Actual
        Passed   = $Passed
    }
}

function Invoke-GitHubApiGet {
    <#
    .SYNOPSIS
        Reads one path of the GitHub REST API and returns the parsed response.
    .DESCRIPTION
        The default for the InvokeGitHubApi seam. GITHUB_TOKEN is sent as a bearer token when it
        is set; the token is never written anywhere.
    .PARAMETER Path
        The path and query, starting with a slash, for example /repos/owner/name/releases/tags/v1.0.0.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]
        $Path
    )

    $headers = @{ Accept = 'application/vnd.github+json' }
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
        $headers.Authorization = "Bearer $env:GITHUB_TOKEN"
    }

    return Invoke-RestMethod -Uri "https://api.github.com$Path" -Headers $headers -Method Get -TimeoutSec $script:RequestTimeoutSeconds
}

function Get-ImageIndexDigest {
    <#
    .SYNOPSIS
        Returns the top-level digest of an image reference, or $null when the registry has no such image.
    .DESCRIPTION
        The default for the InspectImage seam. The digest is read from the JSON form of the top-level
        descriptor, because the --format template {{.Manifest.Digest}} is ignored by some buildx
        versions, which print the whole human-readable report instead. Any failure other than "not
        found" throws, so an unreachable registry is never read as a missing image.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [string]
        $Reference
    )

    $output = (& docker buildx imagetools inspect $Reference --format '{{json .Manifest}}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        if ($output -match 'not found') {
            return $null
        }
        throw "docker buildx imagetools inspect $Reference exited with code ${LASTEXITCODE}: $(ConvertTo-PlainText $output)"
    }

    $digest = [string] (ConvertFrom-Json -InputObject $output).digest
    if ($digest -cnotmatch '^sha256:[0-9a-f]{64}$') {
        throw "docker buildx imagetools inspect $Reference printed no top-level digest."
    }

    return $digest
}

function Get-HeldPackage {
    <#
    .SYNOPSIS
        Returns the packages whose publication is held under the given repository variables.
    .DESCRIPTION
        A package is held when its manifest entry lists publication variables and any of them is
        not 'true'. The comparison ignores case, as the workflows' own `vars.X == 'true'`
        expressions do, so a value both sides read alike decides the same way. A package with no
        listed variables is never held.
    .PARAMETER Package
        Package entries from Get-ReleaseManifest.
    .PARAMETER RepositoryVariables
        Repository variable names and their values.
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter(Mandatory)]
        [object[]]
        $Package,

        [hashtable]
        $RepositoryVariables = @{}
    )

    return @($Package | Where-Object {
            $hold = @($_.PublicationHold)
            $hold.Count -gt 0 -and @($hold | Where-Object { $RepositoryVariables[$_] -ne 'true' }).Count -gt 0
        })
}

function Test-ReleaseBuilder {
    <#
    .SYNOPSIS
        Returns one row per builder workflow: whether its latest run for the release succeeded.
    .DESCRIPTION
        Runs are listed by event, ref and commit and matched to the builder by workflow file. The
        latest run is judged, by run number, because a rerun is a new attempt of the same run and
        its conclusion is that of the latest attempt, while a new push is a new run. A run that has
        not completed, or did not conclude success, fails the row. Only the event the manifest
        names is listed, so a builder recovered by a manual dispatch rather than a rerun keeps its
        failed run as the latest and fails here.
    .PARAMETER Commit
        The full SHA of the commit the release tag points at. A run of any other commit is not a
        run of this release.
    .PARAMETER InvokeGitHubApi
        Returns the parsed response for a GitHub REST path, or throws.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [object[]] $Builder,
        [Parameter(Mandatory)] [string] $ReleaseVersion,
        [Parameter(Mandatory)] [string] $Commit,
        [Parameter(Mandatory)] [string] $Repository,
        [Parameter(Mandatory)] [scriptblock] $InvokeGitHubApi
    )

    foreach ($builder in $Builder) {
        $ref = $builder.RefFormat -f $ReleaseVersion
        $item = "$($builder.Workflow) ($($builder.Event) $ref)"
        $expected = "latest run on $($Commit.Substring(0, 12)) completed with success"
        try {
            $path = ".github/workflows/$($builder.Workflow)"
            $latest = $null
            for ($page = 1; $page -le $script:MaxRunPages; $page++) {
                $query = "event=$($builder.Event)&branch=$([uri]::EscapeDataString($ref))&head_sha=$Commit&per_page=$($script:RunsPerPage)&page=$page"
                $response = & $InvokeGitHubApi "/repos/$Repository/actions/runs?$query"
                $runs = @($response.workflow_runs)
                foreach ($run in @($runs | Where-Object { $_.path -ceq $path -and $_.head_sha -ceq $Commit })) {
                    if ($null -eq $latest -or [int] $run.run_number -gt [int] $latest.run_number) {
                        $latest = $run
                    }
                }
                if ($runs.Count -lt $script:RunsPerPage) { break }
            }

            if ($null -eq $latest) {
                New-ReadinessRow -Category Builder -Item $item -Expected $expected -Actual 'no run found' -Passed $false
            }
            else {
                $actual = "run $($latest.run_number) $($latest.status), conclusion $($latest.conclusion)"
                New-ReadinessRow -Category Builder -Item $item -Expected $expected -Actual $actual -Passed (($latest.status -ceq 'completed') -and ($latest.conclusion -ceq 'success'))
            }
        }
        catch {
            New-ReadinessRow -Category Builder -Item $item -Expected $expected -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }
    }
}

function Test-ReleaseImage {
    <#
    .SYNOPSIS
        Returns rows for the pre-release images: each X.Y.Z and X.Y tag resolves, and each X.Y tag
        points at the same digest as its X.Y.Z tag.
    .DESCRIPTION
        The X.Y row fails when the floating tag does not resolve, or resolves to a different digest
        than the X.Y.Z tag. When the X.Y.Z tag did not resolve, its own row already fails and the
        floating tag is checked only for resolving.
    .PARAMETER InspectImage
        Returns the top-level digest of an image reference, $null when it does not exist, or throws.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [object[]] $Image,
        [Parameter(Mandatory)] [string] $ReleaseVersion,
        [Parameter(Mandatory)] [scriptblock] $InspectImage
    )

    $floating = ($ReleaseVersion -split '-', 2)[0] -replace '^([0-9]+\.[0-9]+)\..*$', '$1'

    foreach ($image in $Image) {
        $patchRef = "$($image.Repository):$($image.PrereleasePrefix)$ReleaseVersion"
        $floatingRef = "$($image.Repository):$($image.PrereleasePrefix)$floating"

        $patchDigest = $null
        try {
            $patchDigest = & $InspectImage $patchRef
            if ($patchDigest) {
                New-ReadinessRow -Category Image -Item $patchRef -Expected 'resolves' -Actual $patchDigest -Passed $true
            }
            else {
                New-ReadinessRow -Category Image -Item $patchRef -Expected 'resolves' -Actual 'not found' -Passed $false
            }
        }
        catch {
            New-ReadinessRow -Category Image -Item $patchRef -Expected 'resolves' -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }

        try {
            $floatingDigest = & $InspectImage $floatingRef
            $expected = if ($patchDigest) { "resolves to $patchDigest" } else { 'resolves' }
            if (-not $floatingDigest) {
                New-ReadinessRow -Category Image -Item $floatingRef -Expected $expected -Actual 'not found' -Passed $false
            }
            else {
                New-ReadinessRow -Category Image -Item $floatingRef -Expected $expected -Actual $floatingDigest -Passed ((-not $patchDigest) -or ($floatingDigest -ceq $patchDigest))
            }
        }
        catch {
            New-ReadinessRow -Category Image -Item $floatingRef -Expected 'resolves' -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }
    }
}

function Test-ReleaseAsset {
    <#
    .SYNOPSIS
        Returns a row for the GitHub Release, one row per expected release asset, and a passing
        warning row for each attached asset that is not expected.
    .DESCRIPTION
        The Release row fails when the release cannot be read, and when it is already a full
        release: a promoted release has nothing left to promote, so it is never ready. An asset
        counts as attached only once its upload completed; one GitHub still holds in another
        state, as a failed upload can leave it, fails its row.
    .PARAMETER ExpectedAsset
        The asset names the release must carry.
    .PARAMETER InvokeGitHubApi
        Returns the parsed response for a GitHub REST path, or throws.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [string] $Tag,
        [Parameter(Mandatory)] [string] $Repository,
        [AllowEmptyCollection()] [string[]] $ExpectedAsset = @(),
        [Parameter(Mandatory)] [scriptblock] $InvokeGitHubApi
    )

    $item = "GitHub Release $Tag"
    $expected = 'a pre-release, not yet promoted'
    try {
        $release = & $InvokeGitHubApi "/repos/$Repository/releases/tags/$([uri]::EscapeDataString($Tag))"
        $attached = @($release.assets | ForEach-Object { [string] $_.name })
        $state = @{}
        foreach ($asset in @($release.assets)) { $state[[string] $asset.name] = [string] $asset.state }
    }
    catch {
        New-ReadinessRow -Category Release -Item $item -Expected $expected -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        return
    }

    $isPrerelease = $release.prerelease -eq $true
    New-ReadinessRow -Category Release -Item $item -Expected $expected -Actual $(if ($isPrerelease) { 'a pre-release' } else { 'already a full release' }) -Passed $isPrerelease

    foreach ($name in $ExpectedAsset) {
        $actual = if ($name -cnotin $attached) { 'missing' } elseif ($state[$name] -ceq 'uploaded') { 'attached' } else { "attached in state $($state[$name]), not uploaded" }
        New-ReadinessRow -Category Asset -Item $name -Expected 'attached' -Actual $actual -Passed ($actual -ceq 'attached')
    }

    foreach ($name in $attached | Where-Object { $_ -cnotin $ExpectedAsset }) {
        New-ReadinessRow -Category Asset -Item $name -Expected 'not in the manifest' -Actual 'warning: attached but not in the manifest' -Passed $true
    }
}

function Test-ReleaseFeed {
    <#
    .SYNOPSIS
        Returns one row per package: whether the feed's Local view has it at its expected version.
    .PARAMETER Package
        Objects with Name and Version.
    .PARAMETER TestPackageInView
        Returns whether a package version is in the feed view, or throws.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [AllowEmptyCollection()] [object[]] $Package = @(),
        [Parameter(Mandatory)] [scriptblock] $TestPackageInView
    )

    foreach ($package in $Package) {
        $expected = "$($package.Version) in the $($script:FeedViewName) view"
        try {
            $found = [bool] (& $TestPackageInView $package.Name $package.Version)
            New-ReadinessRow -Category Feed -Item $package.Name -Expected $expected -Actual $(if ($found) { 'present' } else { 'missing' }) -Passed $found
        }
        catch {
            New-ReadinessRow -Category Feed -Item $package.Name -Expected $expected -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }
    }
}

function Invoke-ReleaseReadiness {
    <#
    .SYNOPSIS
        Runs every readiness check for a release tag and returns the result rows.
    .DESCRIPTION
        Reads what the release produces from Get-ReleaseManifest. A package whose manifest entry
        requires an attestation companion is expected on the feed together with its .Attestation
        companion package at the same version, because its promotion refuses to run without it.

        A package whose publication is held under RepositoryVariables is expected like any other,
        because the flip promotes it whether or not the hold is still on. Its failed feed and asset
        rows name the variables that hold it, which is why it was likely never published.

        When the tag's source tree carries eng/ci/release-manifest.psm1, a Manifest row compares it
        with the one this module reads: a tag with a different manifest builds and promotes a
        different release than the one checked here. A tag with none gets no Manifest row.
    .PARAMETER Tag
        The release tag, for example v8.1.0.
    .PARAMETER Commit
        The full SHA of the commit the release tag points at.
    .PARAMETER SourceRoot
        The root of the tag's source tree, where each package's declared version is read.
    .PARAMETER Repository
        The GitHub repository that owns the release. Default: this repository.
    .PARAMETER ServiceIndexUrl
        The feed's NuGet v3 service index. Default: the one feed this module reads, held in
        DefaultServiceIndexUrl.
    .PARAMETER DmsImage
        The DMS image repository. Default: the release manifest's.
    .PARAMETER RepositoryVariables
        Repository variable names and values, used to name the hold of a package that is missing.
    .PARAMETER InvokeGitHubApi
        Seam: param($Path) returns the parsed GitHub REST response. Default: Invoke-GitHubApiGet.
    .PARAMETER InspectImage
        Seam: param($Reference) returns an image's top-level digest or $null. Default: Get-ImageIndexDigest.
    .PARAMETER TestPackageInView
        Seam: param($PackageName, $Version) returns whether the Local view has the version.
        Default: Test-PackageInView with no API key, because the feed is anonymously readable.
    .PARAMETER GetPackageVersion
        Seam: param($Package, $ReleaseVersion) returns the expected version of a package.
        Default: Get-ReleasePackageVersion over SourceRoot.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [string] $Tag,
        [Parameter(Mandatory)] [string] $Commit,
        [Parameter(Mandatory)] [string] $SourceRoot,
        [string] $Repository = 'Ed-Fi-Alliance-OSS/Data-Management-Service',
        [string] $ServiceIndexUrl = $script:DefaultServiceIndexUrl,
        [string] $DmsImage,
        [hashtable] $RepositoryVariables = @{},
        [scriptblock] $InvokeGitHubApi,
        [scriptblock] $InspectImage,
        [scriptblock] $TestPackageInView,
        [scriptblock] $GetPackageVersion
    )

    $releaseVersion = $Tag.Substring(1)

    if ($null -eq $InvokeGitHubApi) {
        $InvokeGitHubApi = { param($Path) Invoke-GitHubApiGet -Path $Path }
    }
    if ($null -eq $InspectImage) {
        $InspectImage = { param($Reference) Get-ImageIndexDigest -Reference $Reference }
    }
    if ($null -eq $TestPackageInView) {
        # Not a closure: a closure would lose this module's session state, and with it the
        # package-helpers functions. The values it needs live in script scope.
        $script:ActiveServiceIndexUrl = $ServiceIndexUrl
        $TestPackageInView = {
            param($PackageName, $Version)
            Test-PackageInView -ServiceIndexUrl $script:ActiveServiceIndexUrl -ViewName $script:FeedViewName -PackageName $PackageName -Version $Version -ApiKey ''
        }
    }
    if ($null -eq $GetPackageVersion) {
        $script:ActiveSourceRoot = $SourceRoot
        $GetPackageVersion = {
            param($Package, $ReleaseVersion)
            Get-ReleasePackageVersion -Package $Package -ReleaseVersion $ReleaseVersion -SourceRoot $script:ActiveSourceRoot
        }
    }

    # The manifest owns the DMS image default.
    $manifestArguments = @{}
    if ($PSBoundParameters.ContainsKey('DmsImage')) { $manifestArguments.DmsImageRepository = $DmsImage }
    $manifest = Get-ReleaseManifest @manifestArguments
    Test-ReleaseManifestSource -SourceRoot $SourceRoot

    Test-ReleaseBuilder -Builder $manifest.Builders -ReleaseVersion $releaseVersion -Commit $Commit -Repository $Repository -InvokeGitHubApi $InvokeGitHubApi
    Test-ReleaseImage -Image $manifest.Images -ReleaseVersion $releaseVersion -InspectImage $InspectImage

    # A failed row of a held package says why it is likely absent.
    $holdNote = @{}
    foreach ($package in @(Get-HeldPackage -Package $manifest.Packages -RepositoryVariables $RepositoryVariables)) {
        $note = "publication held until $($package.PublicationHold -join ' and ') are 'true'"
        foreach ($item in $package.Name, "$($package.Name).Attestation", $package.Sbom, $package.Provenance) {
            if ($item) { $holdNote[$item] = $note }
        }
    }

    $expectedAssets = @(@($manifest.Packages | ForEach-Object { $_.Sbom; $_.Provenance } | Where-Object { $_ }) + @($manifest.ExtraAssets))
    $assetRows = @(Test-ReleaseAsset -Tag $Tag -Repository $Repository -ExpectedAsset $expectedAssets -InvokeGitHubApi $InvokeGitHubApi)

    $versioned = foreach ($package in $manifest.Packages) {
        try {
            $version = [string] (& $GetPackageVersion $package $releaseVersion)
            [pscustomobject]@{ Name = $package.Name; Version = $version; Error = $null }
            if ($package.AttestationCompanion -ceq 'Required') {
                [pscustomobject]@{ Name = "$($package.Name).Attestation"; Version = $version; Error = $null }
            }
        }
        catch {
            [pscustomobject]@{ Name = $package.Name; Version = $null; Error = $_.Exception.Message }
        }
    }
    $feedRows = @(
        Test-ReleaseFeed -Package @($versioned | Where-Object { $null -eq $_.Error }) -TestPackageInView $TestPackageInView
        foreach ($failure in @($versioned | Where-Object { $null -ne $_.Error })) {
            New-ReadinessRow -Category Feed -Item $failure.Name -Expected 'expected version can be derived' -Actual "could not be derived: $($failure.Error)" -Passed $false
        }
    )

    foreach ($row in @($assetRows) + @($feedRows)) {
        if (-not $row.Passed -and $row.Category -cin 'Asset', 'Feed' -and $holdNote.ContainsKey($row.Item)) {
            $row.Actual = "$($row.Actual); $($holdNote[$row.Item])"
        }
        $row
    }
}

function Test-ReleaseManifestSource {
    <#
    .SYNOPSIS
        Returns a Manifest row for each readiness file that decides the result, when the tag's
        source tree carries a release manifest: whether it is the one this checkout reads.
    .DESCRIPTION
        The builders ran, and the flip runs, the tag's own workflows, while this module reads the
        files of the checkout it runs from. Three of them decide the result: release-manifest.psm1
        lists what is released, package-helpers.psm1 supplies the expected versions, and
        release-readiness.psm1 holds the check rules. When the tag's copy of any of them differs,
        this check can judge a different release than the one the flip promotes, so that file's row
        fails and says to run the check from the tag. The files are compared as text, with line
        endings ignored. A tag whose tree has no manifest, from before it existed, gets no rows.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [string] $SourceRoot
    )

    if (-not (Test-Path -LiteralPath (Join-Path $SourceRoot 'eng/ci/release-manifest.psm1') -PathType Leaf)) {
        return
    }

    $files = @(
        @{ Item = 'eng/ci/release-manifest.psm1'; Local = (Join-Path $PSScriptRoot 'release-manifest.psm1') }
        @{ Item = 'eng/ci/release-readiness.psm1'; Local = (Join-Path $PSScriptRoot 'release-readiness.psm1') }
        @{ Item = 'package-helpers.psm1'; Local = (Join-Path $PSScriptRoot '../../package-helpers.psm1') }
    )
    $expected = "the tag's, so the release checked is the one the flip promotes"
    $read = { param($Path) (Get-Content -LiteralPath $Path -Raw) -replace "`r`n", "`n" }
    foreach ($file in $files) {
        try {
            $same = (& $read (Join-Path $SourceRoot $file.Item)) -ceq (& $read $file.Local)
            $actual = if ($same) { "the tag's" } else { "differs from the tag's: run this check from the tag" }
            New-ReadinessRow -Category Manifest -Item $file.Item -Expected $expected -Actual $actual -Passed $same
        }
        catch {
            New-ReadinessRow -Category Manifest -Item $file.Item -Expected $expected -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }
    }
}

function ConvertTo-ReadinessChecklist {
    <#
    .SYNOPSIS
        Renders result rows as a markdown checklist for the job summary.
    .DESCRIPTION
        A passed row is a checked item and a failed row an unchecked one. Every value is reduced to
        one line of plain text with pipes escaped, because rows can carry text from an API.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [AllowEmptyCollection()] [object[]] $Row,
        [Parameter(Mandatory)] [string] $Tag
    )

    $escape = { param($Value) (ConvertTo-PlainText $Value) -replace '\|', '\|' }
    $failed = @($Row | Where-Object { -not $_.Passed }).Count
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("## Release readiness for $(& $escape $Tag)")
    $lines.Add('')
    $lines.Add($(if ($failed -eq 0) { "All $($Row.Count) checks passed." } else { "$failed of $($Row.Count) checks failed." }))
    $lines.Add('')
    foreach ($result in $Row) {
        $mark = if ($result.Passed) { 'x' } else { ' ' }
        $lines.Add("- [$mark] **$(& $escape $result.Category)** $(& $escape $result.Item): expected $(& $escape $result.Expected); actual $(& $escape $result.Actual)")
    }

    return ($lines -join "`n") + "`n"
}

Export-ModuleMember -Function Invoke-ReleaseReadiness, Test-ReleaseManifestSource, Test-ReleaseBuilder, Test-ReleaseImage, Test-ReleaseAsset, Test-ReleaseFeed, Get-HeldPackage, ConvertTo-ReadinessChecklist, Invoke-GitHubApiGet, Get-ImageIndexDigest
