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
# Row categories are Release, Builder, Image, Asset and Feed. A package whose publication is held
# is checked like any other, because the flip promotes it whether or not the hold is still on: it
# is ready only if it was published. A failed row of a held package names the hold.
#
# Invoke-ReleaseOutcome is the same check after the flip, over the same manifest and the same
# held packages: the released images must carry the digest of the pre-release images they were
# promoted from, and every package must be in the feed's Release view.
#
# The release facts, such as the version each contract package declares, come from SourceRoot. In
# the Verify Release Readiness workflow SourceRoot is the tree this code runs from, the tag's, so
# the tag's own rules judge the tag. A local run from a branch with -SourceRoot pointing at a tag's
# tree judges that tree by the branch's rules.

$ErrorActionPreference = 'Stop'

# No -Force, for the reason package-helpers.psm1 gives: re-importing a loaded module replaces the
# instance other modules already hold.
Import-Module (Join-Path $PSScriptRoot '../../package-helpers.psm1')
Import-Module (Join-Path $PSScriptRoot 'release-manifest.psm1')
Import-Module (Join-Path $PSScriptRoot 'release-classification.psm1')

# The repository this module checks when the caller names none.
$script:DefaultRepository = 'Ed-Fi-Alliance-OSS/Data-Management-Service'

# Where every pushed package version is visible, whether or not it has been released.
$script:FeedViewName = 'Local'

# Where a package version is visible once it has been promoted.
$script:ReleaseViewName = 'Release'

# The feed index the release workflows publish to.
$script:DefaultServiceIndexUrl = 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json'

$script:RunsPerPage = 100
$script:MaxRunPages = 10

# A GitHub, feed or registry request that has not answered by then fails its row instead of holding
# the run.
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
        $Reference,

        # docker is run as a process this function can kill, because GNU timeout is not on every
        # machine the checks run on. A registry that has not answered by then throws, so it is a
        # failed row and never a missing image.
        [int]
        $TimeoutSeconds = $script:RequestTimeoutSeconds
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new('docker')
    foreach ($argument in 'buildx', 'imagetools', 'inspect', $Reference, '--format', '{{json .Manifest}}') {
        $startInfo.ArgumentList.Add($argument)
    }
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.UseShellExecute = $false

    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        # Both streams are read while the process runs, so a full pipe cannot stall it.
        $standardOutput = $process.StandardOutput.ReadToEndAsync()
        $standardError = $process.StandardError.ReadToEndAsync()

        if (-not $process.WaitForExit([TimeSpan]::FromSeconds($TimeoutSeconds))) {
            $process.Kill($true)
            throw "docker buildx imagetools inspect $Reference did not answer within $TimeoutSeconds seconds."
        }
        # The parameterless wait returns once the streams have reached their end.
        $process.WaitForExit()

        $exitCode = $process.ExitCode
        $output = $standardOutput.GetAwaiter().GetResult() + $standardError.GetAwaiter().GetResult()
    }
    finally {
        $process.Dispose()
    }

    if ($exitCode -ne 0) {
        if ($output -match 'not found') {
            return $null
        }
        throw "docker buildx imagetools inspect $Reference exited with code ${exitCode}: $(ConvertTo-PlainText $output)"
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

function Get-FloatingTag {
    # The X.Y tag that floats over the X.Y.Z releases, for example 8.1 for 8.1.0 and 8.2 for 8.2.0-preview.1.
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $ReleaseVersion
    )

    return ($ReleaseVersion -split '-', 2)[0] -replace '^([0-9]+\.[0-9]+)\..*$', '$1'
}

function Get-FullReleaseVersion {
    <#
    .SYNOPSIS
        Returns the versions, without the v, of the repository's published full GitHub Releases.
    .DESCRIPTION
        A full release is neither a pre-release nor a draft, and its tag starts with v. A v tag
        cannot decide this: it exists from the moment a release is published as a pre-release, and
        it outlives a deleted release. The releases are read a page at a time until a page has none.
        An API failure is not caught, so an unreadable list is never read as an empty one.
    .PARAMETER Repository
        The GitHub repository that owns the releases, for example owner/name.
    .PARAMETER InvokeGitHubApi
        Seam: param($Path) returns the parsed GitHub REST response. Default: Invoke-GitHubApiGet.
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)] [string] $Repository,
        [scriptblock] $InvokeGitHubApi
    )

    if ($null -eq $InvokeGitHubApi) {
        $InvokeGitHubApi = { param($Path) Invoke-GitHubApiGet -Path $Path }
    }

    $versions = [System.Collections.Generic.List[string]]::new()
    $pageNumber = 1
    do {
        # Invoke-RestMethod returns a JSON array as one object, so it is assigned before it is enumerated.
        $page = & $InvokeGitHubApi "/repos/$Repository/releases?per_page=100&page=$pageNumber"
        $releases = @($page)
        foreach ($release in $releases) {
            if ($release.prerelease -or $release.draft) { continue }
            if (-not ([string] $release.tag_name).StartsWith('v', [System.StringComparison]::Ordinal)) { continue }
            $versions.Add(([string] $release.tag_name).Substring(1))
        }
        $pageNumber++
    } while ($releases.Count -gt 0)

    return [string[]] $versions
}

function Get-NewerReleaseVersion {
    <#
    .SYNOPSIS
        Returns the newest stable released version on the release's X.Y line that is greater than the
        release, or nothing when there is none.
    .DESCRIPTION
        Versions are compared as semantic versions, so 8.2.10 is newer than 8.2.9 and 8.1.0 is newer
        than 8.1.0-beta2. A prerelease version never counts as newer. A released version that does
        not parse, or is on another major.minor line, is ignored, as is the release's own version.
    .PARAMETER ReleasedVersion
        The versions Get-FullReleaseVersion returned, without the v.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $ReleaseVersion,
        [Parameter(Mandatory)] [AllowEmptyCollection()] [string[]] $ReleasedVersion
    )

    $release = $null
    if (-not [System.Management.Automation.SemanticVersion]::TryParse($ReleaseVersion, [ref] $release)) {
        return
    }

    $newest = $null
    foreach ($released in $ReleasedVersion) {
        $version = $null
        if (-not [System.Management.Automation.SemanticVersion]::TryParse($released, [ref] $version)) { continue }
        if ($version.PreReleaseLabel) { continue }
        if ($version.Major -ne $release.Major -or $version.Minor -ne $release.Minor) { continue }
        if ($version -le $release) { continue }
        if ($null -eq $newest -or $version -gt $newest) { $newest = $version }
    }

    if ($null -ne $newest) { return $newest.ToString() }
}

function Get-ReleaseImageTag {
    <#
    .SYNOPSIS
        Returns the image tags a release writes: X.Y.Z always, and the floating X.Y only while no
        newer full release is on its line.
    .DESCRIPTION
        X.Y points at the newest full release of its line, so a release that an X.Y.(Z+1) already
        followed leaves it alone. Get-NewerReleaseVersion names that newer release.
    .PARAMETER ReleasedVersion
        The versions Get-FullReleaseVersion returned, without the v.
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)] [string] $ReleaseVersion,
        [Parameter(Mandatory)] [AllowEmptyCollection()] [string[]] $ReleasedVersion
    )

    $tags = @($ReleaseVersion)
    if ($null -eq (Get-NewerReleaseVersion -ReleaseVersion $ReleaseVersion -ReleasedVersion $ReleasedVersion)) {
        $tags += Get-FloatingTag -ReleaseVersion $ReleaseVersion
    }

    return [string[]] $tags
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

    $floating = Get-FloatingTag -ReleaseVersion $ReleaseVersion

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

function Test-ReleaseImageOutcome {
    <#
    .SYNOPSIS
        Returns rows for the released images: the X.Y.Z tag, and the X.Y tag while this is the newest
        full release of its line, point at the same digest as the pre-release tag they were
        promoted from.
    .DESCRIPTION
        The pre-release tag is the source of the promotion, so its row fails when it cannot be
        read, and the release rows then fail too, because without it nothing can be compared. A
        release tag that does not resolve, or resolves to another digest, fails its own row.

        X.Y is written only for the newest full release of its line, as Get-ReleaseImageTag
        decides. When a newer release is published, the X.Y row passes without reading the tag and
        names that release, because X.Y belongs to it.
    .PARAMETER ReleasedVersion
        The versions Get-FullReleaseVersion returned, without the v.
    .PARAMETER InspectImage
        Returns the top-level digest of an image reference, $null when it does not exist, or throws.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [object[]] $Image,
        [Parameter(Mandatory)] [string] $ReleaseVersion,
        [Parameter(Mandatory)] [AllowEmptyCollection()] [string[]] $ReleasedVersion,
        [Parameter(Mandatory)] [scriptblock] $InspectImage
    )

    $floating = Get-FloatingTag -ReleaseVersion $ReleaseVersion
    $newer = Get-NewerReleaseVersion -ReleaseVersion $ReleaseVersion -ReleasedVersion $ReleasedVersion

    foreach ($image in $Image) {
        $sourceRef = "$($image.Repository):$($image.PrereleasePrefix)$ReleaseVersion"

        $sourceDigest = $null
        try {
            $sourceDigest = & $InspectImage $sourceRef
            if ($sourceDigest) {
                New-ReadinessRow -Category Image -Item $sourceRef -Expected 'resolves' -Actual $sourceDigest -Passed $true
            }
            else {
                New-ReadinessRow -Category Image -Item $sourceRef -Expected 'resolves' -Actual 'not found' -Passed $false
            }
        }
        catch {
            New-ReadinessRow -Category Image -Item $sourceRef -Expected 'resolves' -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }

        foreach ($tag in Get-ReleaseImageTag -ReleaseVersion $ReleaseVersion -ReleasedVersion $ReleasedVersion) {
            $ref = "$($image.Repository):$tag"
            $expected = if ($sourceDigest) { "resolves to $sourceDigest, the digest of $sourceRef" } else { "resolves to the digest of $sourceRef, which could not be read" }
            try {
                $digest = & $InspectImage $ref
                if (-not $digest) {
                    New-ReadinessRow -Category Image -Item $ref -Expected $expected -Actual 'not found' -Passed $false
                }
                else {
                    New-ReadinessRow -Category Image -Item $ref -Expected $expected -Actual $digest -Passed ([bool] $sourceDigest -and ($digest -ceq $sourceDigest))
                }
            }
            catch {
                New-ReadinessRow -Category Image -Item $ref -Expected $expected -Actual "could not be read: $($_.Exception.Message)" -Passed $false
            }
        }

        if ($null -ne $newer) {
            New-ReadinessRow -Category Image -Item "$($image.Repository):$floating" -Expected "not written, and not checked, because v$newer is newer on the $floating line" -Actual "not read, v$newer owns $floating" -Passed $true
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
        Returns one row per package: whether the feed's view has it at its expected version.
    .PARAMETER Package
        Objects with Name and Version.
    .PARAMETER TestPackageInView
        Returns whether a package version is in the feed view, or throws.
    .PARAMETER ViewName
        The view the rows name as the one expected to hold each package. The seam is what reads the
        view, so this must be the view it reads. Default: Local.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [AllowEmptyCollection()] [object[]] $Package = @(),
        [Parameter(Mandatory)] [scriptblock] $TestPackageInView,
        [string] $ViewName = $script:FeedViewName
    )

    foreach ($package in $Package) {
        $expected = "$($package.Version) in the $ViewName view"
        try {
            $found = [bool] (& $TestPackageInView $package.Name $package.Version)
            New-ReadinessRow -Category Feed -Item $package.Name -Expected $expected -Actual $(if ($found) { 'present' } else { 'missing' }) -Passed $found
        }
        catch {
            New-ReadinessRow -Category Feed -Item $package.Name -Expected $expected -Actual "could not be read: $($_.Exception.Message)" -Passed $false
        }
    }
}

function Get-DefaultVersionLookup {
    # The default for the GetPackageVersion seam: each package's version from the release source.
    # Not a closure, for the reason Get-DefaultFeedLookup gives.
    [CmdletBinding()]
    [OutputType([scriptblock])]
    param(
        [Parameter(Mandatory)] [string] $SourceRoot
    )

    $script:ActiveSourceRoot = $SourceRoot
    return {
        param($Package, $ReleaseVersion)
        Get-ReleasePackageVersion -Package $Package -ReleaseVersion $ReleaseVersion -SourceRoot $script:ActiveSourceRoot
    }
}

function Get-DefaultFeedLookup {
    # The default for the TestPackageInView seam: the named view of the feed, read with no API key,
    # because the feed is anonymously readable. Not a closure: a closure would lose this module's
    # session state, and with it the package-helpers functions. The values it needs live in script
    # scope.
    [CmdletBinding()]
    [OutputType([scriptblock])]
    param(
        [Parameter(Mandatory)] [string] $ServiceIndexUrl,
        [Parameter(Mandatory)] [string] $ViewName
    )

    $script:ActiveServiceIndexUrl = $ServiceIndexUrl
    $script:ActiveViewName = $ViewName
    return {
        param($PackageName, $Version)
        $bounded = {
            param($ViewIndexUrl, $Name, $ApiKey)
            Get-FeedViewVersion -ViewIndexUrl $ViewIndexUrl -PackageName $Name -ApiKey $ApiKey -TimeoutSec $script:RequestTimeoutSeconds
        }
        Test-PackageInView -ServiceIndexUrl $script:ActiveServiceIndexUrl -ViewName $script:ActiveViewName -PackageName $PackageName -Version $Version -ApiKey '' -GetViewVersions $bounded
    }
}

function Get-HoldNote {
    # Maps each item a held package produces, its feed names and its assets, to the sentence that
    # says why it is likely absent.
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)] [object[]] $Package,
        [hashtable] $RepositoryVariables = @{}
    )

    $holdNote = @{}
    foreach ($package in @(Get-HeldPackage -Package $Package -RepositoryVariables $RepositoryVariables)) {
        $note = "publication held until $($package.PublicationHold -join ' and ') are 'true'"
        foreach ($item in $package.Name, "$($package.Name).Attestation", $package.Sbom, $package.Provenance) {
            if ($item) { $holdNote[$item] = $note }
        }
    }
    return $holdNote
}

function Add-HoldNote {
    # Appends the hold to a failed Asset or Feed row of a held package, and returns the row.
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [pscustomobject] $Row,
        [Parameter(Mandatory)] [hashtable] $HoldNote
    )

    if (-not $Row.Passed -and $Row.Category -cin 'Asset', 'Feed' -and $HoldNote.ContainsKey($Row.Item)) {
        $Row.Actual = "$($Row.Actual); $($HoldNote[$Row.Item])"
    }
    $Row
}

function Test-ManifestPackageFeed {
    <#
    .SYNOPSIS
        Returns the Feed rows for every manifest package, and each attestation companion the
        manifest requires, in one view of the feed.
    .DESCRIPTION
        A package whose expected version cannot be derived has a failed row of its own and the
        others are still checked. A failed row of a held package names the hold.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [object[]] $Package,
        [Parameter(Mandatory)] [string] $ReleaseVersion,
        [Parameter(Mandatory)] [string] $ViewName,
        [Parameter(Mandatory)] [hashtable] $HoldNote,
        [Parameter(Mandatory)] [scriptblock] $TestPackageInView,
        [Parameter(Mandatory)] [scriptblock] $GetPackageVersion
    )

    $versioned = foreach ($package in $Package) {
        try {
            $version = [string] (& $GetPackageVersion $package $ReleaseVersion)
            [pscustomobject]@{ Name = $package.Name; Version = $version; Error = $null }
            if ($package.AttestationCompanion -ceq 'Required') {
                [pscustomobject]@{ Name = "$($package.Name).Attestation"; Version = $version; Error = $null }
            }
        }
        catch {
            [pscustomobject]@{ Name = $package.Name; Version = $null; Error = $_.Exception.Message }
        }
    }
    # Piped, not looped over, because a foreach statement waits for every lookup before its first row.
    Test-ReleaseFeed -Package @($versioned | Where-Object { $null -eq $_.Error }) -TestPackageInView $TestPackageInView -ViewName $ViewName |
        ForEach-Object { Add-HoldNote -Row $_ -HoldNote $HoldNote }
    foreach ($failure in @($versioned | Where-Object { $null -ne $_.Error })) {
        Add-HoldNote -Row (New-ReadinessRow -Category Feed -Item $failure.Name -Expected 'expected version can be derived' -Actual "could not be derived: $($failure.Error)" -Passed $false) -HoldNote $HoldNote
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
        [string] $Repository = $script:DefaultRepository,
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
        $TestPackageInView = Get-DefaultFeedLookup -ServiceIndexUrl $ServiceIndexUrl -ViewName $script:FeedViewName
    }
    if ($null -eq $GetPackageVersion) {
        $GetPackageVersion = Get-DefaultVersionLookup -SourceRoot $SourceRoot
    }

    # The manifest owns the DMS image default.
    $manifestArguments = @{}
    if ($PSBoundParameters.ContainsKey('DmsImage')) { $manifestArguments.DmsImageRepository = $DmsImage }
    $manifest = Get-ReleaseManifest @manifestArguments

    Test-ReleaseBuilder -Builder $manifest.Builders -ReleaseVersion $releaseVersion -Commit $Commit -Repository $Repository -InvokeGitHubApi $InvokeGitHubApi
    Test-ReleaseImage -Image $manifest.Images -ReleaseVersion $releaseVersion -InspectImage $InspectImage

    # A failed row of a held package says why it is likely absent.
    $holdNote = Get-HoldNote -Package $manifest.Packages -RepositoryVariables $RepositoryVariables

    $expectedAssets = @(@($manifest.Packages | ForEach-Object { $_.Sbom; $_.Provenance } | Where-Object { $_ }) + @($manifest.ExtraAssets))

    # Rows leave this function as each check produces them, so a caller that prints them as they
    # come keeps the checked rows visible when a later check stalls.
    foreach ($row in @(Test-ReleaseAsset -Tag $Tag -Repository $Repository -ExpectedAsset $expectedAssets -InvokeGitHubApi $InvokeGitHubApi)) {
        Add-HoldNote -Row $row -HoldNote $holdNote
    }

    Test-ManifestPackageFeed -Package $manifest.Packages -ReleaseVersion $releaseVersion -ViewName $script:FeedViewName -HoldNote $holdNote -TestPackageInView $TestPackageInView -GetPackageVersion $GetPackageVersion
}

function Invoke-ReleaseOutcome {
    <#
    .SYNOPSIS
        Runs every outcome check for a release tag after it was promoted and returns the result rows.
    .DESCRIPTION
        The counterpart of Invoke-ReleaseReadiness for the end of a release. The image X.Y.Z, and X.Y
        while this is the newest full release of its line, must point at the digest of the
        pre-release image they were promoted from, and every manifest package, with each attestation
        companion the manifest requires, must be in the feed's Release view at the version it is
        promoted at.

        A package whose publication is held under RepositoryVariables is expected like any other,
        exactly as in Invoke-ReleaseReadiness, so the two never disagree about the same release.
        Its failed rows name the variables that hold it.
    .PARAMETER Tag
        The release tag, for example v8.1.0.
    .PARAMETER SourceRoot
        The root of the tag's source tree, where each package's declared version is read.
    .PARAMETER ServiceIndexUrl
        The feed's NuGet v3 service index. Default: the one feed this module reads, held in
        DefaultServiceIndexUrl.
    .PARAMETER DmsImage
        The DMS image repository. Default: the release manifest's.
    .PARAMETER RepositoryVariables
        Repository variable names and values, used to name the hold of a package that is missing.
    .PARAMETER InspectImage
        Seam: param($Reference) returns an image's top-level digest or $null. Default: Get-ImageIndexDigest.
    .PARAMETER TestPackageInView
        Seam: param($PackageName, $Version) returns whether the Release view has the version.
        Default: Test-PackageInView with no API key, because the feed is anonymously readable.
    .PARAMETER GetPackageVersion
        Seam: param($Package, $ReleaseVersion) returns the expected version of a package.
        Default: Get-ReleasePackageVersion over SourceRoot.
    .PARAMETER GetReleasedVersion
        Seam: returns the versions of every published full release, without the v, which decide
        whether a newer release owns X.Y. Default: Get-FullReleaseVersion for the repository this
        runs in, GITHUB_REPOSITORY when set.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)] [string] $Tag,
        [Parameter(Mandatory)] [string] $SourceRoot,
        [string] $ServiceIndexUrl = $script:DefaultServiceIndexUrl,
        [string] $DmsImage,
        [hashtable] $RepositoryVariables = @{},
        [scriptblock] $InspectImage,
        [scriptblock] $TestPackageInView,
        [scriptblock] $GetPackageVersion,
        [scriptblock] $GetReleasedVersion
    )

    $releaseVersion = $Tag.Substring(1)

    if ($null -eq $GetReleasedVersion) {
        $GetReleasedVersion = {
            $repository = if ([string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY)) { $script:DefaultRepository } else { $env:GITHUB_REPOSITORY }
            Get-FullReleaseVersion -Repository $repository
        }
    }
    if ($null -eq $InspectImage) {
        $InspectImage = { param($Reference) Get-ImageIndexDigest -Reference $Reference }
    }
    if ($null -eq $TestPackageInView) {
        $TestPackageInView = Get-DefaultFeedLookup -ServiceIndexUrl $ServiceIndexUrl -ViewName $script:ReleaseViewName
    }
    if ($null -eq $GetPackageVersion) {
        $GetPackageVersion = Get-DefaultVersionLookup -SourceRoot $SourceRoot
    }

    # The manifest owns the DMS image default.
    $manifestArguments = @{}
    if ($PSBoundParameters.ContainsKey('DmsImage')) { $manifestArguments.DmsImageRepository = $DmsImage }
    $manifest = Get-ReleaseManifest @manifestArguments

    $releasedVersion = [string[]] @(& $GetReleasedVersion)
    Test-ReleaseImageOutcome -Image $manifest.Images -ReleaseVersion $releaseVersion -ReleasedVersion $releasedVersion -InspectImage $InspectImage

    $holdNote = Get-HoldNote -Package $manifest.Packages -RepositoryVariables $RepositoryVariables
    Test-ManifestPackageFeed -Package $manifest.Packages -ReleaseVersion $releaseVersion -ViewName $script:ReleaseViewName -HoldNote $holdNote -TestPackageInView $TestPackageInView -GetPackageVersion $GetPackageVersion
}

function ConvertTo-ReadinessChecklist {
    <#
    .SYNOPSIS
        Renders result rows as a markdown checklist for the job summary.
    .PARAMETER Title
        The heading's text before the tag. Default: Release readiness.
    .DESCRIPTION
        A passed row is a checked item and a failed row an unchecked one. Every value is reduced to
        one line of plain text with pipes escaped, because rows can carry text from an API.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [AllowEmptyCollection()] [object[]] $Row,
        [Parameter(Mandatory)] [string] $Tag,
        [string] $Title = 'Release readiness'
    )

    $escape = { param($Value) (ConvertTo-PlainText $Value) -replace '\|', '\|' }
    $failed = @($Row | Where-Object { -not $_.Passed }).Count
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("## $(& $escape $Title) for $(& $escape $Tag)")
    $lines.Add('')
    $lines.Add($(if ($failed -eq 0) { "All $($Row.Count) checks passed." } else { "$failed of $($Row.Count) checks failed." }))
    $lines.Add('')
    foreach ($result in $Row) {
        $mark = if ($result.Passed) { 'x' } else { ' ' }
        $lines.Add("- [$mark] **$(& $escape $result.Category)** $(& $escape $result.Item): expected $(& $escape $result.Expected); actual $(& $escape $result.Actual)")
    }

    return ($lines -join "`n") + "`n"
}

Export-ModuleMember -Function Invoke-ReleaseReadiness, Invoke-ReleaseOutcome, Test-ReleaseImageOutcome, Get-FullReleaseVersion, Get-NewerReleaseVersion, Get-ReleaseImageTag, Test-ReleaseBuilder, Test-ReleaseImage, Test-ReleaseAsset, Test-ReleaseFeed, Get-HeldPackage, ConvertTo-ReadinessChecklist, Invoke-GitHubApiGet, Get-ImageIndexDigest
