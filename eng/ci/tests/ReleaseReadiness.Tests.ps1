# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Pins eng/ci/release-readiness.psm1 and eng/ci/Test-ReleaseReadiness.ps1, which check that a
# pre-release is ready to be flipped to a full release: the builders succeeded, the pre-release
# images exist, the release assets are attached and the packages are on the feed. Every external
# system is a fake here, so no case touches the network, a registry or the feed. The fakes are
# written to a file so the script, which ends in an exit code, can be run in a child process with
# the same fakes.

BeforeAll {
    # No -Force, for the reason package-helpers.psm1 gives.
    Import-Module (Join-Path $PSScriptRoot '../release-manifest.psm1')
    Import-Module (Join-Path $PSScriptRoot '../release-readiness.psm1')
    $script:repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
    $script:scriptPath = Join-Path $script:repoRoot 'eng/ci/Test-ReleaseReadiness.ps1'
    $script:tag = 'v8.1.0'
    $script:version = '8.1.0'
    $script:repository = 'Ed-Fi-Alliance-OSS/Data-Management-Service'
    $script:commit = '0123456789abcdef0123456789abcdef01234567'
    $script:bothVariables = @{
        MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = 'true'
        TEMPLATE_ATTESTATION_SIGNING_ENABLED  = 'true'
    }

    # The contract versions the fake release source declares; every other package carries the
    # release version.
    $script:contractVersions = @{
        'EdFi.Api.Plugins'               = '1.1.0'
        'EdFi.Api.CustomValidation'      = '1.2.0'
        'EdFi.Api.Identity'              = '1.3.0'
        'EdFi.Api.Secrets'               = '1.4.0'
        'EdFi.Api.SecurityMetadataTools' = '8.1.2'
    }

    # One fake per external system, driven by a state hashtable. Defined in a file so a child
    # process can load the same code.
    $script:fakesPath = Join-Path $TestDrive 'fakes.ps1'
    Set-Content -LiteralPath $script:fakesPath -Value @'
function New-FakeSeams {
    param([hashtable] $State)

    $github = {
        param($Path)
        $State.GitHubCalls.Add($Path)
        if ($State.GitHubThrows -and $Path -match $State.GitHubThrows) { throw $State.GitHubThrowMessage }
        if ($Path -match '^/repos/[^/]+/[^/]+/actions/runs\?(?<query>.*)$') {
            $query = @{}
            foreach ($pair in $Matches.query -split '&') { $k, $v = $pair -split '=', 2; $query[$k] = [uri]::UnescapeDataString($v) }
            $matching = @($State.Runs | Where-Object { $_.event -eq $query.event -and $_.head_branch -eq $query.branch -and (-not $query.head_sha -or $_.head_sha -eq $query.head_sha) })
            $perPage = [int] $query.per_page
            $page = [int] $query.page
            return @{ total_count = $matching.Count; workflow_runs = @($matching | Select-Object -Skip (($page - 1) * $perPage) -First $perPage) }
        }
        if ($Path -match '^/repos/[^/]+/[^/]+/releases/tags/(?<tag>.+)$') {
            if ($State.ReleaseMissing) { throw 'Not Found' }
            return @{
                prerelease = (-not $State.Promoted)
                assets     = @($State.Assets | ForEach-Object { @{ name = $_; state = $(if ($_ -in $State.IncompleteAssets) { 'starter' } else { 'uploaded' }) } })
            }
        }
        throw "Unexpected GitHub path $Path"
    }.GetNewClosure()

    $image = {
        param($Reference)
        if ($State.ImageThrows -and $Reference -match $State.ImageThrows) { throw $State.ImageThrowMessage }
        if ($State.Images.ContainsKey($Reference)) { return $State.Images[$Reference] }
        return $null
    }.GetNewClosure()

    $feed = {
        param($PackageName, $Version)
        if ($State.FeedThrows -and $PackageName -match $State.FeedThrows) { throw 'feed unreachable' }
        return ("$PackageName|$Version" -in $State.Feed)
    }.GetNewClosure()

    $version = {
        param($Package, $ReleaseVersion)
        if ($State.Versions.ContainsKey($Package.Name)) { return $State.Versions[$Package.Name] }
        return $ReleaseVersion
    }.GetNewClosure()

    @{ InvokeGitHubApi = $github; InspectImage = $image; TestPackageInView = $feed; GetPackageVersion = $version }
}
'@
    . $script:fakesPath

    # A release in which everything is present: every builder succeeded, every image resolves with
    # matching floating digests, every asset is attached and every package, with the attestation
    # companion a SQL Server template requires, is on the feed. With the publication variables unset
    # the held packages are absent, as a v-tag push leaves them.
    function Get-FakeReleaseState {
        param([switch] $IncludeHeld)

        $manifest = Get-ReleaseManifest
        $runNumber = 0
        $state = @{
            GitHubCalls = [System.Collections.Generic.List[string]]::new()
            Runs        = @(foreach ($builder in $manifest.Builders) {
                    $runNumber++
                    @{
                        path = ".github/workflows/$($builder.Workflow)"; event = $builder.Event
                        head_branch = ($builder.RefFormat -f $script:version); head_sha = $script:commit; run_number = $runNumber
                        status = 'completed'; conclusion = 'success'
                    }
                })
            Assets      = [System.Collections.Generic.List[string]]::new()
            Images      = @{}
            Feed        = [System.Collections.Generic.List[string]]::new()
            Versions    = $script:contractVersions
        }
        # The skipped on-prerelease.yml run for the v tag itself is not a builder.
        $state.Runs += @{ path = '.github/workflows/on-prerelease.yml'; event = 'release'; head_branch = $script:tag; head_sha = $script:commit; run_number = 99; status = 'completed'; conclusion = 'skipped' }

        foreach ($package in $manifest.Packages) {
            if ($package.PublicationHold.Count -gt 0 -and -not $IncludeHeld) { continue }
            $expected = if ($script:contractVersions.ContainsKey($package.Name)) { $script:contractVersions[$package.Name] } else { $script:version }
            $state.Feed.Add("$($package.Name)|$expected")
            if ($package.AttestationCompanion -eq 'Required') { $state.Feed.Add("$($package.Name).Attestation|$expected") }
            foreach ($asset in $package.Sbom, $package.Provenance) { if ($asset) { $state.Assets.Add($asset) } }
        }
        foreach ($asset in $manifest.ExtraAssets) { $state.Assets.Add($asset) }

        $digest = 1
        foreach ($img in $manifest.Images) {
            $digest++
            $value = 'sha256:' + ([string] $digest) * 64
            foreach ($suffix in '8.1.0', '8.1') { $state.Images["$($img.Repository):$($img.PrereleasePrefix)$suffix"] = $value }
        }
        return $state
    }

    function Invoke-Readiness {
        param([hashtable] $State, [hashtable] $Variables = @{}, [string] $DmsImage = 'edfialliance/ed-fi-api', [string] $SourceRoot = $TestDrive)
        $seams = New-FakeSeams -State $State
        Invoke-ReleaseReadiness -Tag $script:tag -Commit $script:commit -SourceRoot $SourceRoot -Repository $script:repository `
            -ServiceIndexUrl 'https://feed.example/index.json' -DmsImage $DmsImage -RepositoryVariables $Variables @seams
    }

    function Get-Failed { param($Rows) @($Rows | Where-Object { -not $_.Passed }) }
}

Describe 'Invoke-ReleaseReadiness with everything present' {
    BeforeAll {
        $script:state = Get-FakeReleaseState -IncludeHeld
        $script:rows = @(Invoke-Readiness -State $script:state -Variables $script:bothVariables)
    }

    It 'passes every row' {
        Get-Failed $script:rows | Should -BeNullOrEmpty
    }

    It 'returns rows of exactly Category, Item, Expected, Actual and Passed' {
        foreach ($row in $script:rows) {
            ($row.PSObject.Properties.Name -join ',') | Should -Be 'Category,Item,Expected,Actual,Passed'
        }
    }

    It 'has one row for the release and one per builder, image tag, asset, package and required companion' {
        $manifest = Get-ReleaseManifest
        @($script:rows | Where-Object Category -eq 'Release').Count | Should -Be 1
        @($script:rows | Where-Object Category -eq 'Builder').Count | Should -Be $manifest.Builders.Count
        # Two rows per image: the X.Y.Z tag and the X.Y floating tag.
        @($script:rows | Where-Object Category -eq 'Image').Count | Should -Be (2 * $manifest.Images.Count)
        $companionCount = @($manifest.Packages | Where-Object { $_.AttestationCompanion -ceq 'Required' }).Count
        @($script:rows | Where-Object Category -eq 'Feed').Count | Should -Be ($manifest.Packages.Count + $companionCount)
        $assetCount = @($manifest.Packages | ForEach-Object { $_.Sbom; $_.Provenance } | Where-Object { $_ }).Count + $manifest.ExtraAssets.Count
        @($script:rows | Where-Object Category -eq 'Asset').Count | Should -Be $assetCount
        @($script:rows.Category | Select-Object -Unique | Sort-Object) | Should -Be @('Asset', 'Builder', 'Feed', 'Image', 'Release')
    }

    It 'checks the attestation companion of each SQL Server template, and of no other package' {
        $companions = @($script:rows | Where-Object { $_.Category -eq 'Feed' -and $_.Item -like '*.Attestation' } | ForEach-Object Item)
        $required = @((Get-ReleaseManifest).Packages | Where-Object { $_.AttestationCompanion -ceq 'Required' } | ForEach-Object { "$($_.Name).Attestation" })
        $required | Should -Not -BeNullOrEmpty
        @($companions | Sort-Object) | Should -Be @($required | Sort-Object)
        ($script:rows | Where-Object Item -eq 'EdFi.Api.Minimal.Template.MsSql.5.2.0.Attestation').Expected | Should -Match '^8\.1\.0 '
    }

    It 'looks each builder up by event, ref and the tag''s commit, never the skipped v-tag prerelease run' {
        $script:state.GitHubCalls | Should -Contain "/repos/$($script:repository)/actions/runs?event=release&branch=dms-pre-8.1.0&head_sha=$($script:commit)&per_page=100&page=1"
        $script:state.GitHubCalls | Should -Contain "/repos/$($script:repository)/actions/runs?event=push&branch=v8.1.0&head_sha=$($script:commit)&per_page=100&page=1"
        @($script:state.GitHubCalls | Where-Object { $_ -like '*event=release&branch=v8.1.0&*' }) | Should -BeNullOrEmpty
    }

    It 'expects each package at the version the release source declares' {
        $row = $script:rows | Where-Object { $_.Category -eq 'Feed' -and $_.Item -eq 'EdFi.Api.Plugins' }
        $row.Expected | Should -Match '1\.1\.0'
        $row.Passed | Should -BeTrue
    }
}

Describe 'Builder rows' {
    It 'fails only the row of a builder with no run' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Runs = @($state.Runs | Where-Object { $_.path -ne '.github/workflows/Pkg EdFi.Api.Sdk.yml' })
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Builder'
        $failed[0].Item | Should -Match 'Pkg EdFi\.Api\.Sdk\.yml'
        $failed[0].Actual | Should -Match 'no run found'
    }

    It 'fails a builder run that is <Status> with conclusion <Conclusion>' -ForEach @(
        @{ Status = 'in_progress'; Conclusion = $null }
        @{ Status = 'completed'; Conclusion = 'failure' }
        @{ Status = 'completed'; Conclusion = 'cancelled' }
    ) {
        $state = Get-FakeReleaseState -IncludeHeld
        $run = $state.Runs | Where-Object { $_.path -like '*on-dms-merge-or-tag.yml' }
        $run.status = $Status
        $run.conclusion = $Conclusion
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Builder'
        $failed[0].Item | Should -Match 'on-dms-merge-or-tag\.yml'
    }

    It 'judges the latest run: a rerun that succeeded passes and a later failure fails' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Runs += @{ path = '.github/workflows/on-dms-merge-or-tag.yml'; event = 'push'; head_branch = 'v8.1.0'; head_sha = $script:commit; run_number = 0; status = 'completed'; conclusion = 'failure' }
        Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables) | Should -BeNullOrEmpty

        $state.Runs += @{ path = '.github/workflows/on-dms-merge-or-tag.yml'; event = 'push'; head_branch = 'v8.1.0'; head_sha = $script:commit; run_number = 500; status = 'completed'; conclusion = 'failure' }
        (Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)).Count | Should -Be 1
    }

    It 'judges only runs of the tag''s commit, so a run of another commit never stands in for it' {
        $state = Get-FakeReleaseState -IncludeHeld
        $run = $state.Runs | Where-Object { $_.path -like '*on-dms-merge-or-tag.yml' }
        $run.conclusion = 'failure'
        $state.Runs += @{ path = '.github/workflows/on-dms-merge-or-tag.yml'; event = 'push'; head_branch = 'v8.1.0'; head_sha = 'f' * 40; run_number = 500; status = 'completed'; conclusion = 'success' }
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Item | Should -Match 'on-dms-merge-or-tag\.yml'
        $failed[0].Expected | Should -Match $script:commit.Substring(0, 12)
    }

    It 'finds a run on a later page of the run list' {
        $state = Get-FakeReleaseState -IncludeHeld
        # 100 runs of other workflows on the same ref push the run being looked for onto page 2.
        $filler = 1..100 | ForEach-Object { @{ path = '.github/workflows/other.yml'; event = 'push'; head_branch = 'v8.1.0'; head_sha = $script:commit; run_number = 1000 + $_; status = 'completed'; conclusion = 'success' } }
        $state.Runs = @($filler) + @($state.Runs)
        Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables) | Should -BeNullOrEmpty
    }

    It 'still requires a held template builder to succeed' {
        $state = Get-FakeReleaseState -IncludeHeld
        $run = $state.Runs | Where-Object { $_.path -like '*EdFi.Api.Minimal.Template.MsSql.yml' }
        $run.conclusion = 'failure'
        $failed = @(Get-Failed (Invoke-Readiness -State $state))
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Builder'
    }
}

Describe 'Image rows' {
    It 'fails only the row of a missing <Name> image tag' -ForEach @(
        @{ Name = 'dms patch'; Reference = 'edfialliance/ed-fi-api:dms-pre-8.1.0' }
        @{ Name = 'dms floating'; Reference = 'edfialliance/ed-fi-api:dms-pre-8.1' }
        @{ Name = 'cs patch'; Reference = 'edfialliance/ed-fi-api-configuration-service:cs-pre-8.1.0' }
        @{ Name = 'cs floating'; Reference = 'edfialliance/ed-fi-api-configuration-service:cs-pre-8.1' }
    ) {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Images.Remove($Reference)
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Image'
        $failed[0].Item | Should -Be $Reference
    }

    It 'fails the floating tag whose digest differs from the patch tag, and only that row' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Images['edfialliance/ed-fi-api:dms-pre-8.1'] = 'sha256:' + 'f' * 64
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Item | Should -Be 'edfialliance/ed-fi-api:dms-pre-8.1'
        $failed[0].Actual | Should -Match ('f' * 64)
    }

    It 'checks the patch and X.Y tags of both images for the pre-release v8.2.0-preview.1' {
        # The floating tag drops the pre-release suffix: both producers publish X.Y, not X.Y.Z-suffix.
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Images.Clear()
        $digests = [ordered]@{
            'edfialliance/ed-fi-api:dms-pre-8.2.0-preview.1'                      = 'sha256:' + '3' * 64
            'edfialliance/ed-fi-api:dms-pre-8.2'                                  = 'sha256:' + '3' * 64
            'edfialliance/ed-fi-api-configuration-service:cs-pre-8.2.0-preview.1' = 'sha256:' + '4' * 64
            'edfialliance/ed-fi-api-configuration-service:cs-pre-8.2'             = 'sha256:' + '4' * 64
        }
        foreach ($reference in $digests.Keys) { $state.Images[$reference] = $digests[$reference] }

        $seams = New-FakeSeams -State $state
        $rows = @(Test-ReleaseImage -Image (Get-ReleaseManifest).Images -ReleaseVersion '8.2.0-preview.1' -InspectImage $seams.InspectImage)

        @($rows | ForEach-Object Item) | Should -Be @($digests.Keys)
        Get-Failed $rows | Should -BeNullOrEmpty
    }

    It 'checks the image named by DmsImage' {
        $state = Get-FakeReleaseState -IncludeHeld
        foreach ($suffix in '8.1.0', '8.1') {
            $state.Images["example/other-api:dms-pre-$suffix"] = $state.Images["edfialliance/ed-fi-api:dms-pre-$suffix"]
            $state.Images.Remove("edfialliance/ed-fi-api:dms-pre-$suffix")
        }
        Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables -DmsImage 'example/other-api') | Should -BeNullOrEmpty
    }
}

Describe 'Asset rows' {
    It 'fails only the row of a missing asset' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Assets.Remove('edfiApi.intoto.jsonl') | Out-Null
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Asset'
        $failed[0].Item | Should -Be 'edfiApi.intoto.jsonl'
    }

    It 'fails an attached asset whose upload never completed, and only that row' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.IncompleteAssets = @('edfiApiConfig.intoto.jsonl')
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Item | Should -Be 'edfiApiConfig.intoto.jsonl'
        $failed[0].Actual | Should -Match 'starter'
    }

    It 'fails the extra asset host-assembly-manifest.md when it is missing' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Assets.Remove('host-assembly-manifest.md') | Out-Null
        (Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)).Item | Should -Be 'host-assembly-manifest.md'
    }

    It 'reports an asset outside the manifest as a passing warning row' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Assets.Add('stray-file.txt')
        $rows = @(Invoke-Readiness -State $state -Variables $script:bothVariables)
        Get-Failed $rows | Should -BeNullOrEmpty
        $warning = $rows | Where-Object { $_.Category -eq 'Asset' -and $_.Item -eq 'stray-file.txt' }
        $warning | Should -Not -BeNullOrEmpty
        $warning.Actual | Should -Match 'warning'
    }

    It 'fails when the release itself cannot be read' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.ReleaseMissing = $true
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Release'
        $failed[0].Actual | Should -Match 'Not Found'
    }
}

Describe 'Release row' {
    It 'passes a release that is still a pre-release' {
        $rows = @(Invoke-Readiness -State (Get-FakeReleaseState -IncludeHeld) -Variables $script:bothVariables)
        $row = @($rows | Where-Object Category -eq 'Release')
        $row.Count | Should -Be 1
        $row[0].Item | Should -Be 'GitHub Release v8.1.0'
        $row[0].Passed | Should -BeTrue
    }

    It 'fails a release that is already a full release, so it is not announced as ready to promote' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Promoted = $true
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Release'
        $failed[0].Actual | Should -Match 'full release'
    }
}

Describe 'Feed rows' {
    It 'fails only the row of a package missing from the feed' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Feed.Remove('EdFi.Api|8.1.0') | Out-Null
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Feed'
        $failed[0].Item | Should -Be 'EdFi.Api'
    }

    It 'fails a contract that is on the feed only at the release version' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Feed.Remove('EdFi.Api.Identity|1.3.0') | Out-Null
        $state.Feed.Add('EdFi.Api.Identity|8.1.0')
        (Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)).Item | Should -Be 'EdFi.Api.Identity'
    }

    It 'fails only the companion row of a SQL Server template whose attestation companion is missing' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Feed.Remove('EdFi.Api.Populated.Template.MsSql.5.2.0.Attestation|8.1.0') | Out-Null
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Feed'
        $failed[0].Item | Should -Be 'EdFi.Api.Populated.Template.MsSql.5.2.0.Attestation'
    }

    It 'fails only the row of a package whose version cannot be derived and still checks everything else' {
        $state = Get-FakeReleaseState -IncludeHeld
        $seams = New-FakeSeams -State $state
        $derive = $seams.GetPackageVersion
        $seams.GetPackageVersion = {
            param($Package, $ReleaseVersion)
            if ($Package.Name -ceq 'EdFi.Api.Identity') { throw 'csproj moved on the tag' }
            & $derive $Package $ReleaseVersion
        }.GetNewClosure()
        $rows = @(Invoke-ReleaseReadiness -Tag $script:tag -Commit $script:commit -SourceRoot $TestDrive -Repository $script:repository `
                -ServiceIndexUrl 'https://feed.example/index.json' -DmsImage 'edfialliance/ed-fi-api' -RepositoryVariables $script:bothVariables @seams)

        $failed = Get-Failed $rows
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Feed'
        $failed[0].Item | Should -Be 'EdFi.Api.Identity'
        $failed[0].Actual | Should -BeLike 'could not be derived: *'
        $failed[0].Actual | Should -Match 'csproj moved on the tag'

        $packages = @((Get-ReleaseManifest).Packages)
        $expectedItems = @($packages.Name) + @($packages | Where-Object { $_.AttestationCompanion -ceq 'Required' } | ForEach-Object { "$($_.Name).Attestation" })
        $feedItems = @($rows | Where-Object Category -eq 'Feed' | ForEach-Object Item)
        $feedItems | Sort-Object | Should -Be ($expectedItems | Sort-Object)
        @($feedItems | Where-Object { $_ -ceq 'EdFi.Api.Identity' }).Count | Should -Be 1

        $categories = @($rows | ForEach-Object Category | Select-Object -Unique)
        $categories | Should -Contain 'Builder'
        $categories | Should -Contain 'Image'
        $categories | Should -Contain 'Asset'
        $categories | Should -Contain 'Feed'
    }

    It 'asks the Local view anonymously through Test-PackageInView when no seam is given' {
        $state = Get-FakeReleaseState -IncludeHeld
        $seams = New-FakeSeams -State $state
        $seams.Remove('TestPackageInView')
        Mock -ModuleName release-readiness Test-PackageInView { $true }
        $rows = @(Invoke-ReleaseReadiness -Tag $script:tag -Commit $script:commit -SourceRoot $TestDrive -Repository $script:repository `
                -ServiceIndexUrl 'https://feed.example/index.json' -RepositoryVariables $script:bothVariables @seams)
        Get-Failed $rows | Should -BeNullOrEmpty
        $packages = (Get-ReleaseManifest).Packages
        $lookups = $packages.Count + @($packages | Where-Object { $_.AttestationCompanion -ceq 'Required' }).Count
        Should -Invoke -ModuleName release-readiness Test-PackageInView -ParameterFilter {
            $ViewName -eq 'Local' -and $ApiKey -eq '' -and $ServiceIndexUrl -eq 'https://feed.example/index.json'
        } -Times $lookups -Exactly
    }
}

Describe 'Held packages' {
    BeforeAll {
        $script:heldNames = @((Get-ReleaseManifest).Packages | Where-Object { $_.PublicationHold.Count -gt 0 } | ForEach-Object Name)
    }

    # The flip promotes every package whether or not its hold is still on, so a held package is
    # checked like any other: it is ready only if it was published.
    It 'fails the feed and asset rows of each unpublished held template, naming the hold, when the variables are <Name>' -ForEach @(
        @{ Name = 'absent'; Variables = @{} }
        @{ Name = 'false'; Variables = @{ MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = 'false'; TEMPLATE_ATTESTATION_SIGNING_ENABLED = 'false' } }
        @{ Name = 'only one true'; Variables = @{ MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = 'true' } }
    ) {
        $failed = Get-Failed (Invoke-Readiness -State (Get-FakeReleaseState) -Variables $Variables)
        $script:heldNames | Should -Not -BeNullOrEmpty
        @($failed.Category | Select-Object -Unique | Sort-Object) | Should -Be @('Asset', 'Feed')
        @($failed | Where-Object Category -eq 'Feed' | ForEach-Object Item | Sort-Object) |
            Should -Be @($script:heldNames | ForEach-Object { $_; "$_.Attestation" } | Sort-Object)
        @($failed | Where-Object Category -eq 'Asset').Count | Should -Be (2 * $script:heldNames.Count)
        foreach ($row in $failed) {
            $row.Actual | Should -Match "held until MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED and TEMPLATE_ATTESTATION_SIGNING_ENABLED are 'true'"
        }
    }

    It 'passes a held template that was published before the hold was put back' {
        Get-Failed (Invoke-Readiness -State (Get-FakeReleaseState -IncludeHeld) -Variables @{}) | Should -BeNullOrEmpty
    }

    It 'names no hold once the variables are <Value>, as GitHub expressions compare them without regard to case' -ForEach @(
        @{ Value = 'True' }
        @{ Value = 'TRUE' }
    ) {
        $variables = @{ MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = $Value; TEMPLATE_ATTESTATION_SIGNING_ENABLED = 'true' }
        $failed = Get-Failed (Invoke-Readiness -State (Get-FakeReleaseState) -Variables $variables)
        $failed | Should -Not -BeNullOrEmpty
        @($failed | Where-Object { $_.Actual -match 'held' }) | Should -BeNullOrEmpty
    }

    It 'fails only the feed row of a template missing once both variables are true' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Feed.Remove('EdFi.Api.Populated.Template.MsSql.6.1.0|8.1.0') | Out-Null
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be 1
        $failed[0].Category | Should -Be 'Feed'
        $failed[0].Item | Should -Be 'EdFi.Api.Populated.Template.MsSql.6.1.0'
        $failed[0].Actual | Should -BeExactly 'missing'
    }

    It 'expects the held assets once both variables are true' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Assets.Remove('minimal.template.mssql.intoto.jsonl') | Out-Null
        (Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)).Item | Should -Be 'minimal.template.mssql.intoto.jsonl'
    }
}

Describe 'A failing seam' {
    It 'becomes a failed row with the message and the other checks still run' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.FeedThrows = '^EdFi\.Api\.Secrets$'
        $state.ImageThrows = 'cs-pre-8\.1\.0$'
        $state.ImageThrowMessage = "registry`nunreachable`e[31m"
        $rows = @(Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed = Get-Failed $rows
        $failed.Count | Should -Be 2
        ($failed | Where-Object Category -eq 'Feed').Actual | Should -Match 'feed unreachable'
        $image = $failed | Where-Object Category -eq 'Image'
        $image.Actual | Should -Match 'registry'
        $image.Actual | Should -Not -Match '[\x00-\x1F\x7F]'
        @($rows | Where-Object Category -eq 'Builder').Count | Should -Be @((Get-ReleaseManifest).Builders).Count
    }

    It 'fails every builder row when GitHub cannot be reached, without throwing' {
        $state = Get-FakeReleaseState -IncludeHeld
        $state.GitHubThrows = 'actions/runs'
        $state.GitHubThrowMessage = 'connection refused'
        $failed = Get-Failed (Invoke-Readiness -State $state -Variables $script:bothVariables)
        $failed.Count | Should -Be @((Get-ReleaseManifest).Builders).Count
        $failed.Category | Select-Object -Unique | Should -Be 'Builder'
        $failed[0].Actual | Should -Match 'connection refused'
    }
}

Describe 'The default seams' {
    Context 'Invoke-GitHubApiGet' {
        BeforeAll {
            $script:savedToken = $env:GITHUB_TOKEN
        }

        AfterAll {
            $env:GITHUB_TOKEN = $script:savedToken
        }

        BeforeEach {
            Mock -ModuleName release-readiness Invoke-RestMethod { @{ read = $true } }
        }

        It 'reads the path from api.github.com with the workflow token as a bearer token' {
            $env:GITHUB_TOKEN = 'token-value'
            (Invoke-GitHubApiGet -Path '/repos/o/r/releases/tags/v1.0.0').read | Should -BeTrue
            Should -Invoke -ModuleName release-readiness Invoke-RestMethod -Times 1 -Exactly -ParameterFilter {
                $Uri -ceq 'https://api.github.com/repos/o/r/releases/tags/v1.0.0' -and $Method -eq 'Get' -and
                $Headers.Authorization -ceq 'Bearer token-value' -and $Headers.Accept -ceq 'application/vnd.github+json'
            }
        }

        It 'sends no Authorization header when there is no token' {
            $env:GITHUB_TOKEN = $null
            Invoke-GitHubApiGet -Path '/repos/o/r/releases/tags/v1.0.0' | Out-Null
            Should -Invoke -ModuleName release-readiness Invoke-RestMethod -Times 1 -Exactly -ParameterFilter {
                -not $Headers.ContainsKey('Authorization')
            }
        }

        It 'gives up on a request after a minute, so a stalled API becomes a failed row' {
            Invoke-GitHubApiGet -Path '/repos/o/r/releases/tags/v1.0.0' | Out-Null
            Should -Invoke -ModuleName release-readiness Invoke-RestMethod -Times 1 -Exactly -ParameterFilter { $TimeoutSec -eq 60 }
        }
    }

    Context 'the feed lookup' {
        BeforeAll {
            # Already loaded by release-readiness; importing it again, with no -Force, only makes its
            # functions visible here.
            Import-Module (Join-Path $PSScriptRoot '../../../package-helpers.psm1')
        }

        BeforeEach {
            Mock -ModuleName package-helpers Invoke-RestMethod {
                if ($Uri -like '*/nuget/v3/index.json') {
                    return @{ resources = @(@{ '@type' = 'PackageBaseAddress/3.0.0'; '@id' = 'https://feed.example/base/' }) }
                }
                return @{ versions = @('8.1.0') }
            }
        }

        It 'reaches both feed requests with the minute limit when the default lookup is used, so a stalled feed becomes a failed row' {
            $state = Get-FakeReleaseState -IncludeHeld
            $seams = New-FakeSeams -State $state
            $seams.Remove('TestPackageInView')
            $rows = @(Invoke-ReleaseReadiness -Tag $script:tag -Commit $script:commit -SourceRoot $TestDrive -Repository $script:repository `
                    -ServiceIndexUrl 'https://feed.example/_packaging/EdFi/nuget/v3/index.json' -RepositoryVariables $script:bothVariables @seams)
            @($rows | Where-Object Category -eq 'Feed').Count | Should -BeGreaterThan 0
            Should -Invoke -ModuleName package-helpers Invoke-RestMethod -Scope It -ParameterFilter { $TimeoutSec -ne 60 } -Times 0 -Exactly
            Should -Invoke -ModuleName package-helpers Invoke-RestMethod -Scope It -ParameterFilter { $Uri -like '*/nuget/v3/index.json' -and $TimeoutSec -eq 60 }
            Should -Invoke -ModuleName package-helpers Invoke-RestMethod -Scope It -ParameterFilter { $Uri -ceq 'https://feed.example/base/edfi.api/index.json' -and $TimeoutSec -eq 60 }
        }

        It 'passes the limit to both requests' {
            $result = Get-FeedViewVersion -ViewIndexUrl 'https://feed.example/_packaging/EdFi/nuget/v3/index.json' -PackageName 'EdFi.Api' -ApiKey '' -TimeoutSec 7
            $result.Found | Should -BeTrue
            Should -Invoke -ModuleName package-helpers Invoke-RestMethod -Times 2 -Exactly -ParameterFilter { $TimeoutSec -eq 7 }
        }

        It 'sets no limit when none is given, as release promotion calls it' {
            $result = Get-FeedViewVersion -ViewIndexUrl 'https://feed.example/_packaging/EdFi/nuget/v3/index.json' -PackageName 'EdFi.Api' -ApiKey ''
            $result.Found | Should -BeTrue
            Should -Invoke -ModuleName package-helpers Invoke-RestMethod -Times 2 -Exactly -ParameterFilter { $TimeoutSec -eq 0 }
        }

        It 'throws, and does not report an absent package, when the package request times out' {
            Mock -ModuleName package-helpers Invoke-RestMethod {
                if ($Uri -like '*/nuget/v3/index.json') {
                    return @{ resources = @(@{ '@type' = 'PackageBaseAddress/3.0.0'; '@id' = 'https://feed.example/base/' }) }
                }
                throw [System.TimeoutException]::new('The request was canceled due to the configured HttpClient.Timeout of 60 seconds elapsing.')
            }
            { Get-FeedViewVersion -ViewIndexUrl 'https://feed.example/_packaging/EdFi/nuget/v3/index.json' -PackageName 'EdFi.Api' -ApiKey '' -TimeoutSec 60 } |
                Should -Throw '*HttpClient.Timeout*not an absent package*'
        }
    }

    Context 'the expected package versions' {
        # A release source whose contracts each declare a version the real repository does not,
        # so versions read from anywhere but SourceRoot give themselves away.
        It 'reads each declared version from SourceRoot when no seam is given' {
            $source = Join-Path $TestDrive 'version-source'
            $files = @{
                'src/plugins/Directory.Build.props' = '<Project><PropertyGroup><VersionPrefix>1.1.0</VersionPrefix></PropertyGroup></Project>'
                'src/dms/core/EdFi.DataManagementService.CustomValidation/EdFi.DataManagementService.CustomValidation.csproj' = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><VersionPrefix>1.2.0</VersionPrefix></PropertyGroup></Project>'
                'src/dms/core/EdFi.DataManagementService.Identity/EdFi.DataManagementService.Identity.csproj' = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><VersionPrefix>1.3.0</VersionPrefix></PropertyGroup></Project>'
                'src/config/contracts/EdFi.DmsConfigurationService.Secrets/EdFi.DmsConfigurationService.Secrets.csproj' = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><Version>1.4.0</Version></PropertyGroup></Project>'
                'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/EdFi.DmsConfigurationService.SecurityMetadataTools.csproj' = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><SecurityMetadataToolsPatchVersion>2</SecurityMetadataToolsPatchVersion></PropertyGroup></Project>'
            }
            foreach ($relative in $files.Keys) {
                $path = Join-Path $source $relative
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
                Set-Content -LiteralPath $path -Value $files[$relative]
            }
            $seams = New-FakeSeams -State (Get-FakeReleaseState -IncludeHeld)
            $seams.Remove('GetPackageVersion')

            $rows = @(Invoke-ReleaseReadiness -Tag $script:tag -Commit $script:commit -SourceRoot $source -Repository $script:repository `
                    -ServiceIndexUrl 'https://feed.example/index.json' -RepositoryVariables $script:bothVariables @seams)

            Get-Failed $rows | Should -BeNullOrEmpty
            foreach ($name in $script:contractVersions.Keys) {
                ($rows | Where-Object { $_.Category -eq 'Feed' -and $_.Item -eq $name }).Expected | Should -BeLike "$($script:contractVersions[$name]) *"
            }
        }
    }

    Context 'Get-ImageIndexDigest' {
        BeforeAll {
            $script:digest = 'sha256:' + ('ab' * 32)

            # The call runs docker as a process it can kill, so a fake docker executable goes first
            # on PATH. It records its arguments, one per line, then runs the body given.
            function script:Use-FakeDocker([string] $Body) {
                $directory = Join-Path $TestDrive "fake-docker-$([guid]::NewGuid())"
                New-Item -ItemType Directory -Path $directory | Out-Null
                $script:dockerArgumentsFile = Join-Path $directory 'arguments.txt'
                $docker = Join-Path $directory 'docker'
                Set-Content -LiteralPath $docker -Value ("#!/usr/bin/env bash`nprintf '%s\n' `"`$@`" > '$($script:dockerArgumentsFile)'`n$Body`n")
                & chmod +x $docker
                $env:PATH = "$directory$([IO.Path]::PathSeparator)$script:savedPath"
            }
        }

        BeforeEach {
            $script:savedPath = $env:PATH
        }

        AfterEach {
            $env:PATH = $script:savedPath
        }

        It 'returns the top-level digest from the JSON form of the descriptor' {
            Use-FakeDocker ("echo '{`"mediaType`": `"application/vnd.oci.image.index.v1+json`", `"digest`": `"$($script:digest)`", `"size`": 1609}'")
            Get-ImageIndexDigest -Reference 'example/api:dms-pre-8.1.0' | Should -BeExactly $script:digest
            @(Get-Content -LiteralPath $script:dockerArgumentsFile) | Should -Be @('buildx', 'imagetools', 'inspect', 'example/api:dms-pre-8.1.0', '--format', '{{json .Manifest}}')
        }

        It 'returns nothing for an image the registry does not have' {
            Use-FakeDocker "echo 'ERROR: example/api:dms-pre-9.9.9: not found' >&2`nexit 1"
            Get-ImageIndexDigest -Reference 'example/api:dms-pre-9.9.9' | Should -BeNullOrEmpty
        }

        It 'throws, without control characters, when the registry cannot be read' {
            Use-FakeDocker "printf 'ERROR: connection\nrefused\033[31m' >&2`nexit 1"
            $failure = { Get-ImageIndexDigest -Reference 'example/api:dms-pre-8.1.0' } | Should -Throw -PassThru
            $failure.Exception.Message | Should -Match 'exited with code 1: ERROR: connection refused'
            $failure.Exception.Message | Should -Not -Match '[\x00-\x1F\x7F]'
        }

        It 'throws when the output carries no top-level digest' {
            Use-FakeDocker "echo '{`"mediaType`": `"application/vnd.oci.image.index.v1+json`", `"size`": 1609}'"
            { Get-ImageIndexDigest -Reference 'example/api:dms-pre-8.1.0' } | Should -Throw '*no top-level digest*'
        }

        It 'gives up on a registry that does not answer, naming the limit, and never reads that as not found' {
            Use-FakeDocker 'sleep 30'
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $failure = { Get-ImageIndexDigest -Reference 'example/api:dms-pre-8.1.0' -TimeoutSeconds 1 } | Should -Throw -PassThru
            $watch.Elapsed.TotalSeconds | Should -BeLessThan 10
            $failure.Exception.Message | Should -Match 'did not answer within 1 seconds'
        }
    }
}

Describe 'The defaults nothing was passed for' {
    BeforeAll {
        # Records what the checks asked for, so a default shows as the literal it resolves to. The
        # fake state is built from the manifest, so it cannot tell a wrong default from a right one.
        function Get-DefaultsLookup {
            param([scriptblock] $Run)
            $state = Get-FakeReleaseState -IncludeHeld
            $seams = New-FakeSeams -State $state
            $images = [System.Collections.Generic.List[string]]::new()
            $inspect = $seams.InspectImage
            $seams.InspectImage = { param($Reference) $images.Add($Reference); & $inspect $Reference }.GetNewClosure()
            $rows = @(& $Run $seams)
            return @{ Rows = $rows; GitHub = @($state.GitHubCalls); Images = @($images) }
        }

        function Assert-DefaultsLookup {
            param($Lookup)
            Get-Failed $Lookup.Rows | Should -BeNullOrEmpty
            @($Lookup.GitHub | Where-Object { $_ -notlike '/repos/Ed-Fi-Alliance-OSS/Data-Management-Service/*' }) | Should -BeNullOrEmpty
            @($Lookup.GitHub).Count | Should -BeGreaterThan 0
            $Lookup.Images | Should -Contain 'edfialliance/ed-fi-api:dms-pre-8.1.0'
            $Lookup.Images | Should -Contain 'edfialliance/ed-fi-api:dms-pre-8.1'
        }
    }

    It 'checks the default repository, image and feed in Invoke-ReleaseReadiness' {
        Mock -ModuleName release-readiness Test-PackageInView { $true }
        $lookup = Get-DefaultsLookup -Run {
            param($seams)
            $seams.Remove('TestPackageInView')
            Invoke-ReleaseReadiness -Tag $script:tag -Commit $script:commit -SourceRoot $TestDrive -RepositoryVariables $script:bothVariables @seams
        }
        Assert-DefaultsLookup $lookup
        # One lookup per package, and one more per attestation companion a template requires.
        $packages = @((Get-ReleaseManifest).Packages)
        $lookups = $packages.Count + @($packages | Where-Object { $_.AttestationCompanion -ceq 'Required' }).Count
        Should -Invoke -ModuleName release-readiness Test-PackageInView -ParameterFilter {
            $ServiceIndexUrl -ceq 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json'
        } -Times $lookups -Exactly
    }

    It 'checks the default repository, image and feed in Test-ReleaseReadiness.ps1' {
        $state = Get-FakeReleaseState -IncludeHeld
        $stateFile = Join-Path $TestDrive "$([guid]::NewGuid()).json"
        $driver = Join-Path $TestDrive "$([guid]::NewGuid()).ps1"
        $logFile = Join-Path $TestDrive "$([guid]::NewGuid()).log"
        ($state | ConvertTo-Json -Depth 10) | Set-Content -LiteralPath $stateFile
        Set-Content -LiteralPath $driver -Value @"
`$ErrorActionPreference = 'Stop'
. '$($script:fakesPath)'
`$state = Get-Content -LiteralPath '$stateFile' -Raw | ConvertFrom-Json -AsHashtable
`$state.GitHubCalls = [System.Collections.Generic.List[string]]::new()
`$state.Feed = [System.Collections.Generic.List[string]]@(`$state.Feed)
`$seams = New-FakeSeams -State `$state
`$seams.Remove('TestPackageInView')
`$inspect = `$seams.InspectImage
`$seams.InspectImage = { param(`$Reference) Add-Content -LiteralPath '$logFile' -Value "image `$Reference"; & `$inspect `$Reference }.GetNewClosure()
`$github = `$seams.InvokeGitHubApi
`$seams.InvokeGitHubApi = { param(`$Path) Add-Content -LiteralPath '$logFile' -Value "github `$Path"; & `$github `$Path }.GetNewClosure()
# Load the module the script will reuse, and answer the feed's Local view from the fake state.
Import-Module '$(Join-Path $script:repoRoot 'eng/ci/release-readiness.psm1')'
& (Get-Module release-readiness) { function script:Test-PackageInView { param(`$ServiceIndexUrl, `$ViewName, `$PackageName, `$Version, `$ApiKey) Add-Content -LiteralPath '$logFile' -Value "feed `$ServiceIndexUrl"; `$true } }
& '$($script:scriptPath)' -Tag '$($script:tag)' -Commit '$($script:commit)' -SourceRoot '$TestDrive' -RepositoryVariables @{ MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = 'true'; TEMPLATE_ATTESTATION_SIGNING_ENABLED = 'true' } @seams
exit `$LASTEXITCODE
"@
        $output = & pwsh -NoProfile -File $driver 2>&1 | Out-String
        $exitCode = $LASTEXITCODE
        $exitCode | Should -Be 0 -Because $output
        $log = @(Get-Content -LiteralPath $logFile)
        $log | Should -Contain 'image edfialliance/ed-fi-api:dms-pre-8.1.0'
        $log | Should -Contain 'image edfialliance/ed-fi-api:dms-pre-8.1'
        @($log | Where-Object { $_ -like 'github *' -and $_ -notlike 'github /repos/Ed-Fi-Alliance-OSS/Data-Management-Service/*' }) | Should -BeNullOrEmpty
        @($log | Where-Object { $_ -like 'github *' }).Count | Should -BeGreaterThan 0
        @($log | Where-Object { $_ -like 'feed *' } | Select-Object -Unique) |
            Should -Be @('feed https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json')
    }
}

Describe 'ConvertTo-ReadinessChecklist' {
    It 'marks passed rows checked and failed rows unchecked' {
        $rows = @(
            [pscustomobject]@{ Category = 'Feed'; Item = 'A'; Expected = '1.0.0'; Actual = 'present'; Passed = $true }
            [pscustomobject]@{ Category = 'Feed'; Item = 'B'; Expected = '1.0.0'; Actual = 'absent'; Passed = $false }
        )
        $text = ConvertTo-ReadinessChecklist -Row $rows -Tag $script:tag
        $text | Should -Match '- \[x\] .*A'
        $text | Should -Match '- \[ \] .*B'
        $text | Should -Match 'v8\.1\.0'
    }

    It 'strips control characters and newlines and escapes pipes in API-derived text' {
        $rows = @([pscustomobject]@{ Category = 'Asset'; Item = "a|b`nc"; Expected = 'x'; Actual = "bad`r`n## injected`e[31m|"; Passed = $false })
        $text = ConvertTo-ReadinessChecklist -Row $rows -Tag $script:tag
        $text | Should -Not -Match '[\x00-\x08\x0B-\x1F\x7F]'
        ($text -split "`n" | Where-Object { $_ -match 'injected' }).Count | Should -Be 1
        (($text -split "`n") | Where-Object { $_ -match 'injected' }) | Should -Match '^- \[ \]'
        $text | Should -Match 'a\\\|b'
    }
}

Describe 'Test-ReleaseReadiness.ps1' {
    BeforeAll {
        function Invoke-ScriptInChild {
            param([hashtable] $State, [string] $Tag = $script:tag, [hashtable] $Variables = $script:bothVariables, [string] $SummaryPath)
            $stateFile = Join-Path $TestDrive "$([guid]::NewGuid()).json"
            $driver = Join-Path $TestDrive "$([guid]::NewGuid()).ps1"
            ($State | ConvertTo-Json -Depth 10) | Set-Content -LiteralPath $stateFile
            ($Variables | ConvertTo-Json) | Set-Content -LiteralPath "$stateFile.vars"
            Set-Content -LiteralPath $driver -Value @"
`$ErrorActionPreference = 'Stop'
. '$($script:fakesPath)'
`$state = Get-Content -LiteralPath '$stateFile' -Raw | ConvertFrom-Json -AsHashtable
`$state.GitHubCalls = [System.Collections.Generic.List[string]]::new()
`$state.Feed = [System.Collections.Generic.List[string]]@(`$state.Feed)
`$variables = Get-Content -LiteralPath '$stateFile.vars' -Raw | ConvertFrom-Json -AsHashtable
`$seams = New-FakeSeams -State `$state
& '$($script:scriptPath)' -Tag '$Tag' -Commit '$($script:commit)' -SourceRoot '$TestDrive' -RepositoryVariables `$variables @seams
exit `$LASTEXITCODE
"@
            # The runner's own summary path is restored, so a later test file in the same run still has it.
            $savedSummary = $env:GITHUB_STEP_SUMMARY
            $env:GITHUB_STEP_SUMMARY = $SummaryPath
            try {
                $output = & pwsh -NoProfile -File $driver 2>&1 | Out-String
                $exitCode = $LASTEXITCODE
            }
            finally { $env:GITHUB_STEP_SUMMARY = $savedSummary }
            return @{ ExitCode = $exitCode; Output = $output }
        }
    }

    It 'prints each row on one line that opens with its verdict, so no value can start a workflow command' {
        $state = Get-FakeReleaseState -IncludeHeld
        # A long attached asset name: a table that wrapped it could put its tail at the start of a line.
        $state.Assets.Add(('word ' * 38) + '::error title=injected::forged')
        $result = Invoke-ScriptInChild -State $state -SummaryPath (Join-Path $TestDrive 'summary-lines.md')
        $result.ExitCode | Should -Be 0 -Because $result.Output
        $lines = @($result.Output -split '\r?\n' | Where-Object { $_ -ne '' })
        @($lines | Where-Object { $_ -notmatch '^(PASS|FAIL) ' -and $_ -notmatch '^All \d+ readiness checks passed\.$' }) | Should -BeNullOrEmpty
        @($lines | Where-Object { $_.TrimStart().StartsWith('::') }) | Should -BeNullOrEmpty
        @($lines | Where-Object { $_ -match 'injected' }) | Should -HaveCount 1
        @($lines | Where-Object { $_ -match 'injected' })[0] | Should -Match '^PASS Asset '
        @($lines | Where-Object { $_ -match '^FAIL ' }) | Should -BeNullOrEmpty
        @($lines | Where-Object { $_ -match '^PASS Feed EdFi\.Api: expected 8\.1\.0 ' }) | Should -HaveCount 1
    }

    It 'exits 0 and appends a checklist to the step summary when every row passes' {
        $summary = Join-Path $TestDrive 'summary-pass.md'
        Set-Content -LiteralPath $summary -Value 'existing line'
        $result = Invoke-ScriptInChild -State (Get-FakeReleaseState -IncludeHeld) -SummaryPath $summary
        $result.ExitCode | Should -Be 0 -Because $result.Output
        $content = Get-Content -LiteralPath $summary -Raw
        $content | Should -Match 'existing line'
        $content | Should -Match '- \[x\] '
        $content | Should -Not -Match '- \[ \] '
    }

    It 'exits 1 when a row fails and marks it in the summary' {
        $summary = Join-Path $TestDrive 'summary-fail.md'
        $state = Get-FakeReleaseState -IncludeHeld
        $state.Feed.Remove('EdFi.Api|8.1.0') | Out-Null
        $result = Invoke-ScriptInChild -State $state -SummaryPath $summary
        $result.ExitCode | Should -Be 1 -Because $result.Output
        (Get-Content -LiteralPath $summary -Raw) | Should -Match '- \[ \] .*EdFi\.Api'
    }

    It 'prints each row as it is checked, so a feed lookup that ends the process leaves every earlier row in the output' {
        $state = Get-FakeReleaseState -IncludeHeld
        $driver = Join-Path $TestDrive "$([guid]::NewGuid()).ps1"
        $stateFile = Join-Path $TestDrive "$([guid]::NewGuid()).json"
        ($state | ConvertTo-Json -Depth 10) | Set-Content -LiteralPath $stateFile
        Set-Content -LiteralPath $driver -Value @"
`$ErrorActionPreference = 'Stop'
. '$($script:fakesPath)'
`$state = Get-Content -LiteralPath '$stateFile' -Raw | ConvertFrom-Json -AsHashtable
`$state.GitHubCalls = [System.Collections.Generic.List[string]]::new()
`$state.Feed = [System.Collections.Generic.List[string]]@(`$state.Feed)
`$seams = New-FakeSeams -State `$state
`$global:feedLookups = 0
`$seams.TestPackageInView = { param(`$PackageName, `$Version) if (++`$global:feedLookups -gt 1) { [Environment]::Exit(3) }; `$true }
& '$($script:scriptPath)' -Tag '$($script:tag)' -Commit '$($script:commit)' -SourceRoot '$TestDrive' -RepositoryVariables @{} @seams
exit `$LASTEXITCODE
"@
        $savedSummary = $env:GITHUB_STEP_SUMMARY
        $env:GITHUB_STEP_SUMMARY = $null
        try {
            $output = & pwsh -NoProfile -File $driver 2>&1 | Out-String
            $exitCode = $LASTEXITCODE
        }
        finally { $env:GITHUB_STEP_SUMMARY = $savedSummary }
        $exitCode | Should -Be 3 -Because $output
        foreach ($category in 'Release', 'Builder', 'Image', 'Asset', 'Feed') {
            $output | Should -Match "(?m)^PASS $category " -Because $output
        }
    }

    It 'refuses a tag that is not a release tag before checking anything' {
        $result = Invoke-ScriptInChild -State (Get-FakeReleaseState -IncludeHeld) -Tag 'dms-pre-8.1.0'
        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'dms-pre-8\.1\.0'
    }
}

Describe 'the Verify Release Readiness workflow' {
    # The release manager's button between the two release stages. It runs the tag's own readiness
    # tooling over the tag's own tree, and announces only a release that is ready. It must carry no publishing credential, so pressing it can never publish.
    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot 'WorkflowText.psm1')
        Import-Module (Join-Path $PSScriptRoot 'WorkflowExpression.psm1')
        $script:workflowPath = Join-Path $script:repoRoot '.github/workflows/verify-release-readiness.yml'
        $script:jobId = 'verify'

        # Workflow text with its comment lines removed, YAML and script alike, so a commented-out
        # line can neither satisfy nor break a check. Every check below reads only this text.
        function script:Get-WorkflowCode([string] $Text) {
            (($Text -replace "`r`n", "`n") -split '\n' | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
        }
        function script:Get-CodeStep([string] $Text) {
            @(Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow (Get-WorkflowCode $Text) -Id $script:jobId))
        }

        $script:code = Get-WorkflowCode (Get-Content -LiteralPath $script:workflowPath -Raw)
        $script:steps = @(Get-CodeStep $script:code)

        function script:Find-Step([string] $Pattern) {
            @($script:steps | Where-Object { $_ -match $Pattern })
        }
        function script:Get-StepIndex([string] $Pattern) {
            for ($i = 0; $i -lt $script:steps.Count; $i++) { if ($script:steps[$i] -match $Pattern) { return $i } }
            return -1
        }
    }

    It 'reads no step line from a comment' {
        $steps = @(Get-CodeStep @'
jobs:
  verify:
    steps:
      - name: Check release readiness
        shell: pwsh
        env:
          # DMS_IMAGE: ${{ vars.IMAGE_NAME }}
          REPOSITORY: ${{ github.repository }}
        run: |
          # ./eng/ci/Test-ReleaseReadiness.ps1 @parameters
          Write-Output 'skipped'
'@)
        $steps | Should -HaveCount 1
        $steps[0] | Should -Not -Match 'DMS_IMAGE|Test-ReleaseReadiness'
        Get-WorkflowStepRun -Step $steps[0] | Should -BeExactly "Write-Output 'skipped'"
    }

    It 'runs only on a manual dispatch' {
        $on = [regex]::Match($script:code, '(?m)^on:\n(?<body>(?:(?:[ ]+.*)?\n)+?)(?=\S)').Groups['body'].Value
        @($on -split '\n' | Where-Object { $_ -match '^  \S' } | ForEach-Object { $_.Trim() }) |
            Should -Be @('workflow_dispatch:')
    }

    It 'requires a string tag input' {
        $inputBlock = [regex]::Match($script:code, '(?m)^    inputs:\n      tag:\n(?<body>(?:        .*\n)+)').Groups['body'].Value
        $inputBlock | Should -Match '(?m)^        required: true$'
        $inputBlock | Should -Match '(?m)^        type: string$'
    }

    It 'holds exactly read access to contents and actions' {
        $permissions = [regex]::Match($script:code, '(?m)^permissions:\n(?<body>(?:  .*\n)+)').Groups['body'].Value
        @($permissions -split '\n' | Where-Object { $_ } | ForEach-Object { $_.Trim() }) |
            Should -Be @('contents: read', 'actions: read')
        $script:code | Should -Not -Match '(?m)^[ ]+permissions:'
    }

    It 'stops a stalled check after 15 minutes rather than the six-hour default' {
        Get-WorkflowJobText -Workflow $script:code -Id $script:jobId | Should -Match '(?m)^    timeout-minutes: 15$'
    }

    It 'binds no environment' {
        $script:code | Should -Not -Match '(?m)^[ ]*environment:'
    }

    It 'reads no secret other than the workflow token and the Slack webhook' {
        $names = @([regex]::Matches($script:code, 'secrets\.([A-Za-z0-9_]+)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
        $names | Should -Be @('GITHUB_TOKEN', 'SLACK_WEBHOOK_URL')
        $script:code | Should -Not -Match 'ARTIFACTS_API_KEY|AZURE_ARTIFACTS_(USER_NAME|PERSONAL_ACCESS_TOKEN)|DOCKER_HUB|DOCKERHUB|secrets\.inherit|toJSON\(secrets\)'
        $script:code | Should -Not -Match 'docker/login-action'
    }

    It 'validates the tag in the first step that reads it, through env' {
        $first = Get-StepIndex 'inputs\.tag'
        $first | Should -BeGreaterOrEqual 0
        $script:steps[$first] | Should -Match 'Assert-ReleaseRef -ReleaseRef \$env:RELEASE_TAG -Prefix v'
        $script:steps[$first] | Should -Match '(?m)^        env:\n          RELEASE_TAG: \$\{\{ inputs\.tag \}\}$'
        # The tooling is checked out before, and carries no tag.
        $first | Should -Be (1 + (Get-StepIndex 'actions/checkout') )
        $run = Get-WorkflowStepRun -Step $script:steps[$first]
        $run | Should -Not -Match '\$\{\{'
    }

    It 'reads the tag nowhere in a run script except as an environment variable' {
        foreach ($step in $script:steps) {
            (Get-WorkflowStepRun -Step $step) | Should -Not -Match '\$\{\{'
        }
    }

    It 'checks out the tag after validating it, into the workspace itself, without credentials' {
        $validate = Get-StepIndex 'Assert-ReleaseRef'
        $tree = Get-StepIndex 'ref: refs/tags/'
        $validate | Should -BeGreaterOrEqual 0
        $tree | Should -BeGreaterThan $validate
        $step = $script:steps[$tree]
        $step | Should -Match 'uses: actions/checkout@[0-9a-f]{40}'
        $step | Should -Match 'ref: refs/tags/\$\{\{ inputs\.tag \}\}'
        $step | Should -Match 'persist-credentials: false'
        # With no path, the tag's tree replaces the dispatch ref's, so everything after it, the
        # readiness script and its modules included, is the tag's.
        $step | Should -Not -Match '(?m)^\s+path:'
        @(Find-Step 'ref: refs/tags/') | Should -HaveCount 1
    }

    It 'sets up dotnet before the readiness check, which loads NuGet parsers from the SDK' {
        (Get-StepIndex 'actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68 # v6\.0\.0') |
            Should -BeLessThan (Get-StepIndex 'Test-ReleaseReadiness\.ps1 @parameters')
        $script:code | Should -Match "dotnet-version: '10\.0\.x'"
    }

    It 'runs the tag''s own readiness script over the tree it runs from, with the hold variables' {
        $steps = @(Find-Step 'Test-ReleaseReadiness\.ps1 @parameters')
        $steps.Count | Should -Be 1
        $step = $steps[0]
        $step | Should -Match '(?m)^          GITHUB_TOKEN: \$\{\{ secrets\.GITHUB_TOKEN \}\}$'
        $step | Should -Match '(?m)^          MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED: \$\{\{ vars\.MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED \}\}$'
        $step | Should -Match '(?m)^          TEMPLATE_ATTESTATION_SIGNING_ENABLED: \$\{\{ vars\.TEMPLATE_ATTESTATION_SIGNING_ENABLED \}\}$'
        $step | Should -Match '(?m)^          REPOSITORY: \$\{\{ github\.repository \}\}$'
        $step | Should -Match '(?m)^          RELEASE_COMMIT: \$\{\{ steps\.release-tag\.outputs\.commit \}\}$'
        $run = Get-WorkflowStepRun -Step $step
        $run | Should -Match '(?m)^\./eng/ci/Test-ReleaseReadiness\.ps1 @parameters$'
        $run | Should -Match '(?m)^\s+Tag\s+= \$env:RELEASE_TAG$'
        $run | Should -Match '(?m)^\s+Commit\s+= \$env:RELEASE_COMMIT$'
        $run | Should -Match "(?m)^\s+SourceRoot\s+= '\.'$"
        $run | Should -Match '(?m)^\s+Repository\s+= \$env:REPOSITORY$'
        $run | Should -Match '(?m)^\s+MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED\s+= \$env:MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED$'
        $run | Should -Match '(?m)^\s+TEMPLATE_ATTESTATION_SIGNING_ENABLED\s+= \$env:TEMPLATE_ATTESTATION_SIGNING_ENABLED$'
    }

    It 'passes <Parameter> only when the repository variable <Variable> is set' -ForEach @(
        @{ Parameter = 'DmsImage'; Env = 'DMS_IMAGE'; Variable = 'IMAGE_NAME' }
        @{ Parameter = 'ServiceIndexUrl'; Env = 'ARTIFACTS_FEED_URL'; Variable = 'AZURE_ARTIFACTS_FEED_URL' }
    ) {
        $step = @(Find-Step 'Test-ReleaseReadiness\.ps1 @parameters')[0]
        $step | Should -Match "(?m)^          ${Env}: \`$\{\{ vars\.$Variable \}\}$"
        $run = Get-WorkflowStepRun -Step $step
        $run | Should -Match "(?s)IsNullOrWhiteSpace\(\`$env:$Env\)\)\s*\{\s*\`$parameters\.$Parameter = \`$env:$Env\s*\}"
    }

    It 'explains in the summary a release tag that cannot be checked out' {
        $checkout = Get-StepIndex 'ref: refs/tags/'
        $script:steps[$checkout] | Should -Match '(?m)^        id: release-tag$'
        $explain = @(Find-Step 'steps\.release-tag\.outcome')
        $explain | Should -HaveCount 1
        (Get-StepIndex 'steps\.release-tag\.outcome') | Should -Be ($checkout + 1)
        $explain[0] | Should -Match "(?m)^        if: failure\(\) && steps\.release-tag\.outcome == 'failure'$"
        $explain[0] | Should -Match '(?m)^          RELEASE_TAG: \$\{\{ inputs\.tag \}\}$'

        $summary = Join-Path $TestDrive 'missing-tag-summary.md'
        $savedSummary = $env:GITHUB_STEP_SUMMARY
        $savedTag = $env:RELEASE_TAG
        try {
            $env:GITHUB_STEP_SUMMARY = $summary
            $env:RELEASE_TAG = 'v8.1.99'
            & ([scriptblock]::Create((Get-WorkflowStepRun -Step $explain[0])))
        }
        finally {
            $env:GITHUB_STEP_SUMMARY = $savedSummary
            $env:RELEASE_TAG = $savedTag
        }
        $text = Get-Content -LiteralPath $summary -Raw
        $text | Should -Match 'v8\.1\.99'
        $text | Should -Match 'could not be checked out'
    }

    It 'fails with a summary, before any check runs, when the tag predates the readiness script' {
        $guard = @(Find-Step 'predates the readiness check')
        $guard | Should -HaveCount 1
        $checkout = Get-StepIndex 'ref: refs/tags/'
        (Get-StepIndex 'predates the readiness check') | Should -BeGreaterThan $checkout
        (Get-StepIndex 'predates the readiness check') | Should -BeLessThan (Get-StepIndex 'Test-ReleaseReadiness\.ps1 @parameters')
        $guard[0] | Should -Match '(?m)^          RELEASE_TAG: \$\{\{ inputs\.tag \}\}$'
        $body = Get-WorkflowStepRun -Step $guard[0]
        $body | Should -Not -Match '\$\{\{'

        # The step body runs in a child process, from the tag's tree as the workspace.
        $savedSummary = $env:GITHUB_STEP_SUMMARY
        $savedTag = $env:RELEASE_TAG
        try {
            $env:RELEASE_TAG = 'v8.1.99'
            foreach ($case in @(@{ Name = 'without'; HasScript = $false; ExitIsZero = $false }, @{ Name = 'with'; HasScript = $true; ExitIsZero = $true })) {
                $tree = Join-Path $TestDrive "tag-tree-$($case.Name)"
                New-Item -ItemType Directory -Path (Join-Path $tree 'eng/ci') -Force | Out-Null
                if ($case.HasScript) { Set-Content -LiteralPath (Join-Path $tree 'eng/ci/Test-ReleaseReadiness.ps1') -Value '' }
                $summary = Join-Path $TestDrive "guard-summary-$($case.Name).md"
                $env:GITHUB_STEP_SUMMARY = $summary
                Push-Location $tree
                try {
                    $output = & (Get-Process -Id $PID).Path -NoProfile -Command $body 2>&1
                    $exitCode = $LASTEXITCODE
                }
                finally { Pop-Location }
                ($exitCode -eq 0) | Should -Be $case.ExitIsZero -Because "a tag $($case.Name) the script: $output"
                if ($case.HasScript) {
                    Test-Path -LiteralPath $summary | Should -BeFalse
                }
                else {
                    $text = Get-Content -LiteralPath $summary -Raw
                    $text | Should -Match '## Release readiness for v8\.1\.99'
                    $text | Should -Match 'predates the readiness check'
                    $text | Should -Match 'nothing was checked'
                    $text | Should -Match 'by hand'
                }
            }
        }
        finally {
            $env:GITHUB_STEP_SUMMARY = $savedSummary
            $env:RELEASE_TAG = $savedTag
        }
    }

    It 'announces readiness through Slack only after a successful run from main or the checked tag in Ed-Fi-Alliance-OSS' {
        $steps = @(Find-Step 'slackapi/slack-github-action')
        $steps.Count | Should -Be 1
        $step = $steps[0]
        (Get-StepIndex 'slackapi/slack-github-action') | Should -Be ($script:steps.Count - 1)
        $step | Should -Match 'uses: slackapi/slack-github-action@485a9d42d3a73031f12ec201c457e2162c45d02d # v2\.0\.0'
        $step | Should -Match 'webhook: \$\{\{ secrets\.SLACK_WEBHOOK_URL \}\}'
        $step | Should -Match 'READY TO PROMOTE \$\{\{ inputs\.tag \}\}'
        $step | Should -Match 'actions/runs/\$\{\{ github\.run_id \}\}'
        $expression = [regex]::Match($step, '(?m)^        if: (?<e>.+)$').Groups['e'].Value
        $expression | Should -Not -BeNullOrEmpty
        $expression = $expression -replace '^\$\{\{ (.+) \}\}$', '$1'
        # success() and failure() are the step status functions; the evaluator knows neither.
        # The workflow file still comes from the dispatch ref, so the announcement rests on it. A run
        # dispatched from another branch runs that branch's unreviewed workflow, so it may check but
        # never announce. A run from main or from the tag being checked runs a reviewed workflow, so
        # it may announce; a run from any other tag may not.
        foreach ($case in @(
                @{ Status = 'success'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/heads/main'; Type = 'branch'; Name = 'main'; Tag = 'v8.1.0'; Posts = $true },
                @{ Status = 'failure'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/heads/main'; Type = 'branch'; Name = 'main'; Tag = 'v8.1.0'; Posts = $false },
                @{ Status = 'cancelled'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/heads/main'; Type = 'branch'; Name = 'main'; Tag = 'v8.1.0'; Posts = $false },
                @{ Status = 'success'; Owner = 'someone-else'; Ref = 'refs/heads/main'; Type = 'branch'; Name = 'main'; Tag = 'v8.1.0'; Posts = $false },
                @{ Status = 'success'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/heads/feature'; Type = 'branch'; Name = 'feature'; Tag = 'v8.1.0'; Posts = $false },
                @{ Status = 'success'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/tags/v8.1.0'; Type = 'tag'; Name = 'v8.1.0'; Tag = 'v8.1.0'; Posts = $true },
                @{ Status = 'failure'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/tags/v8.1.0'; Type = 'tag'; Name = 'v8.1.0'; Tag = 'v8.1.0'; Posts = $false },
                @{ Status = 'success'; Owner = 'someone-else'; Ref = 'refs/tags/v8.1.0'; Type = 'tag'; Name = 'v8.1.0'; Tag = 'v8.1.0'; Posts = $false },
                @{ Status = 'success'; Owner = 'Ed-Fi-Alliance-OSS'; Ref = 'refs/tags/v8.0.0'; Type = 'tag'; Name = 'v8.0.0'; Tag = 'v8.1.0'; Posts = $false })) {
            $translated = $expression -replace 'success\(\)', ($case.Status -eq 'success' ? 'true' : 'false')
            $translated | Should -Not -Match 'always\(\)|failure\(\)|cancelled\(\)'
            $run = @{
                'github.repository_owner' = $case.Owner
                'github.ref'              = $case.Ref
                'github.ref_type'         = $case.Type
                'github.ref_name'         = $case.Name
                'inputs.tag'              = $case.Tag
            }
            Test-WorkflowExpression -Expression $translated -Run $run |
                Should -Be $case.Posts -Because "status $($case.Status), owner $($case.Owner), ref $($case.Ref), tag $($case.Tag)"
        }
        $expression | Should -Match 'success\(\)'
    }

    It 'pins every action to a full commit SHA' {
        $uses = @([regex]::Matches($script:code, '(?m)^\s+(?:- )?uses: (\S+)') | ForEach-Object { $_.Groups[1].Value })
        $uses.Count | Should -BeGreaterOrEqual 4
        foreach ($use in $uses) { $use | Should -Match '^[^@\s]+@[0-9a-f]{40}$' }
    }
}

Describe 'Get-FullReleaseVersion' {
    # The versions of the published full GitHub Releases. A v tag exists from the moment a
    # pre-release is published, and outlives a deleted release, so it cannot decide this.
    BeforeAll {
        # Answers each page in order, then an empty page, and records every path it was asked for.
        # Invoke-RestMethod returns a JSON array as ONE object, so each page is returned the same way.
        function Get-FakeReleaseApi {
            param([object[]] $Page)
            $pages = $Page
            $state = @{ Calls = [System.Collections.Generic.List[string]]::new() }
            $state.Api = {
                param($Path)
                $state.Calls.Add($Path)
                $number = [int] ($Path -replace '^.*[?&]page=([0-9]+).*$', '$1')
                if ($number -le $pages.Count) { Write-Output -NoEnumerate -InputObject @($pages[$number - 1] | ForEach-Object { [pscustomobject] $_ }) }
                else { Write-Output -NoEnumerate -InputObject @() }
            }.GetNewClosure()
            return $state
        }
    }

    It 'pages from 1 until a page returns no releases, and passes the repository into the path' {
        $fake = Get-FakeReleaseApi -Page @(
            , @(@{ tag_name = 'v8.1.0'; prerelease = $false; draft = $false })
            , @(@{ tag_name = 'v8.0.0'; prerelease = $false; draft = $false }, @{ tag_name = 'v0.7.0'; prerelease = $false; draft = $false })
        )
        @(Get-FullReleaseVersion -Repository 'o/r' -InvokeGitHubApi $fake.Api) | Should -Be @('8.1.0', '8.0.0', '0.7.0')
        $fake.Calls | Should -Be @(
            '/repos/o/r/releases?per_page=100&page=1'
            '/repos/o/r/releases?per_page=100&page=2'
            '/repos/o/r/releases?per_page=100&page=3'
        )
    }

    It 'leaves out pre-releases, drafts and tags that are not v tags, and strips the v' {
        $fake = Get-FakeReleaseApi -Page @(, @(
                @{ tag_name = 'v8.1.1'; prerelease = $true; draft = $false }
                @{ tag_name = 'v8.1.2'; prerelease = $false; draft = $true }
                @{ tag_name = 'dms-pre-8.1.1-alpha.0.5'; prerelease = $false; draft = $false }
                @{ tag_name = 'cs-pre-8.1.1-alpha.0.5'; prerelease = $false; draft = $false }
                @{ tag_name = 'v8.1.0'; prerelease = $false; draft = $false }
                @{ tag_name = 'v8.0.0'; prerelease = $false; draft = $false }
            ))
        @(Get-FullReleaseVersion -Repository 'o/r' -InvokeGitHubApi $fake.Api) | Should -Be @('8.1.0', '8.0.0')
    }

    It 'returns nothing when the repository has no releases' {
        $fake = Get-FakeReleaseApi -Page @()
        @(Get-FullReleaseVersion -Repository 'o/r' -InvokeGitHubApi $fake.Api) | Should -HaveCount 0
        $fake.Calls | Should -Be @('/repos/o/r/releases?per_page=100&page=1')
    }

    It 'lets an API failure propagate' {
        { Get-FullReleaseVersion -Repository 'o/r' -InvokeGitHubApi { throw 'API unreachable' } } | Should -Throw '*API unreachable*'
    }

    It 'reads through Invoke-GitHubApiGet by default' {
        Mock -ModuleName release-readiness Invoke-GitHubApiGet { Write-Output -NoEnumerate -InputObject @() }
        @(Get-FullReleaseVersion -Repository 'o/r') | Should -HaveCount 0
        Should -Invoke -ModuleName release-readiness Invoke-GitHubApiGet -Times 1 -Exactly -ParameterFilter { $Path -ceq '/repos/o/r/releases?per_page=100&page=1' }
    }
}

Describe 'Get-ReleaseImageTag' {
    # The release tag always; the floating X.Y only while no newer stable release is on its line.
    It 'returns the release version and its X.Y when it is the newest stable release of its line' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.0' -ReleasedVersion @('8.1.0', '8.2.0') | Should -Be @('8.2.0', '8.2')
    }

    It 'returns only the release version when a newer patch of the line is released' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.2.1') | Should -Be @('8.2.0')
    }

    It 'does not count a prerelease tag of the line as newer' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.2.1-beta1') | Should -Be @('8.2.0', '8.2')
    }

    It 'does not count a tag of another line as newer' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.3.0') | Should -Be @('8.2.0', '8.2')
    }

    It 'compares versions numerically, so 8.2.10 is newer than 8.2.9' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.9' -ReleasedVersion @('8.2.9', '8.2.10') | Should -Be @('8.2.9')
    }

    It 'does not count an older release as newer, so 8.2.9 does not take 8.2.10 off X.Y' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.10' -ReleasedVersion @('8.2.9', '8.2.10') | Should -Be @('8.2.10', '8.2')
    }

    It 'treats the stable release as newer than its own prerelease, so a prerelease gets no X.Y once the release is published' {
        Get-ReleaseImageTag -ReleaseVersion '8.1.0-beta2' -ReleasedVersion @('8.1.0-beta2', '8.1.0') | Should -Be @('8.1.0-beta2')
    }

    It 'ignores a released version that is not a semantic version' {
        Get-ReleaseImageTag -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', 'not-a-version', '8.2.x') | Should -Be @('8.2.0', '8.2')
    }

    It 'returns the newest newer stable version of the line, or nothing, from Get-NewerReleaseVersion' {
        Get-NewerReleaseVersion -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.2.1', '8.2.10', '8.2.2', '8.3.0', '8.2.11-beta1') | Should -Be '8.2.10'
        Get-NewerReleaseVersion -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.1.5') | Should -BeNullOrEmpty
    }
}

Describe 'Test-ReleaseImageOutcome with a newer release on the line' {
    BeforeAll {
        $script:digest = 'sha256:' + 'a' * 64
        $script:calls = [System.Collections.Generic.List[string]]::new()
        $script:images = @{}
        foreach ($image in (Get-ReleaseManifest).Images) {
            foreach ($ref in "$($image.Repository):$($image.PrereleasePrefix)8.2.0", "$($image.Repository):8.2.0", "$($image.Repository):8.2") {
                $script:images[$ref] = $script:digest
            }
        }
        $images = $script:images
        $calls = $script:calls
        $script:inspect = { param($Reference) $calls.Add($Reference); $images[$Reference] }.GetNewClosure()
    }

    It 'leaves the X.Y.Z rows as they are, passes the X.Y row naming the newer release, and never reads the X.Y tag' {
        $script:calls.Clear()
        $manifestImages = @((Get-ReleaseManifest).Images)
        $rows = @(Test-ReleaseImageOutcome -Image $manifestImages -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.2.1') -InspectImage $script:inspect)
        $rows | Should -HaveCount (3 * $manifestImages.Count)
        Get-Failed $rows | Should -BeNullOrEmpty
        foreach ($image in $manifestImages) {
            $row = $rows | Where-Object Item -eq "$($image.Repository):8.2"
            $row.Passed | Should -BeTrue
            $row.Expected | Should -Match 'v8\.2\.1'
            $row.Actual | Should -Match 'v8\.2\.1'
            $script:calls | Should -Not -Contain "$($image.Repository):8.2"
            $script:calls | Should -Contain "$($image.Repository):8.2.0"
            ($rows | Where-Object Item -eq "$($image.Repository):8.2.0").Expected | Should -Be "resolves to $($script:digest), the digest of $($image.Repository):$($image.PrereleasePrefix)8.2.0"
        }
    }

    It 'checks the X.Y row when the newer patch is a pre-release or a draft, which Get-FullReleaseVersion leaves out' {
        # 8.2.1 is a tag, so the old rule skipped X.Y; as a pre-release it is not a full release.
        $released = @(Get-FullReleaseVersion -Repository 'o/r' -InvokeGitHubApi {
                param($Path)
                if ($Path -like '*page=1') {
                    Write-Output -NoEnumerate -InputObject @(
                        [pscustomobject] @{ tag_name = 'v8.2.2'; prerelease = $false; draft = $true }
                        [pscustomobject] @{ tag_name = 'v8.2.1'; prerelease = $true; draft = $false }
                        [pscustomobject] @{ tag_name = 'v8.2.0'; prerelease = $false; draft = $false }
                    )
                }
                else { Write-Output -NoEnumerate -InputObject @() }
            })
        $script:calls.Clear()
        $manifestImages = @((Get-ReleaseManifest).Images)
        $rows = @(Test-ReleaseImageOutcome -Image $manifestImages -ReleaseVersion '8.2.0' -ReleasedVersion $released -InspectImage $script:inspect)
        Get-Failed $rows | Should -BeNullOrEmpty
        foreach ($image in $manifestImages) {
            $script:calls | Should -Contain "$($image.Repository):8.2"
            ($rows | Where-Object Item -eq "$($image.Repository):8.2").Expected | Should -Be "resolves to $($script:digest), the digest of $($image.Repository):$($image.PrereleasePrefix)8.2.0"
        }

        $wrong = @{} + $script:images
        $wrong["$($manifestImages[0].Repository):8.2"] = 'sha256:' + 'f' * 64
        $inspect = { param($Reference) $wrong[$Reference] }.GetNewClosure()
        $failed = Get-Failed (Test-ReleaseImageOutcome -Image $manifestImages -ReleaseVersion '8.2.0' -ReleasedVersion $released -InspectImage $inspect)
        $failed | Should -HaveCount 1
        $failed[0].Item | Should -Be "$($manifestImages[0].Repository):8.2"
    }

    It 'still fails a wrong X.Y digest when no newer release is on the line' {
        $script:calls.Clear()
        $manifestImages = @((Get-ReleaseManifest).Images)
        $wrong = @{} + $script:images
        $wrong["$($manifestImages[0].Repository):8.2"] = 'sha256:' + 'f' * 64
        $inspect = { param($Reference) $wrong[$Reference] }.GetNewClosure()
        $failed = Get-Failed (Test-ReleaseImageOutcome -Image $manifestImages -ReleaseVersion '8.2.0' -ReleasedVersion @('8.2.0', '8.3.0') -InspectImage $inspect)
        $failed | Should -HaveCount 1
        $failed[0].Item | Should -Be "$($manifestImages[0].Repository):8.2"
    }
}

Describe 'Invoke-ReleaseOutcome' {
    # The end of a release: the released images carry the digest of the pre-release images they were
    # promoted from, and every package is in the feed's Release view. The fakes are the readiness
    # ones; the feed fake answers for the Release view as the seam is told to.
    BeforeAll {
        $script:dmsRepository = 'edfialliance/ed-fi-api'
        $script:csRepository = 'edfialliance/ed-fi-api-configuration-service'

        # The state after a promotion: everything the readiness state has, and each release tag
        # pointing at the digest of its pre-release tag.
        function Get-FakeOutcomeState {
            $state = Get-FakeReleaseState -IncludeHeld
            foreach ($image in (Get-ReleaseManifest).Images) {
                foreach ($suffix in '8.1.0', '8.1') {
                    $state.Images["$($image.Repository):$suffix"] = $state.Images["$($image.Repository):$($image.PrereleasePrefix)8.1.0"]
                }
            }
            return $state
        }

        function Invoke-Outcome {
            param([hashtable] $State, [hashtable] $Variables = @{}, [string] $SourceRoot = $TestDrive)
            $seams = New-FakeSeams -State $State
            Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $SourceRoot -ServiceIndexUrl 'https://feed.example/index.json' `
                -DmsImage $script:dmsRepository -RepositoryVariables $Variables -InspectImage $seams.InspectImage `
                -TestPackageInView $seams.TestPackageInView -GetPackageVersion $seams.GetPackageVersion `
                -GetReleasedVersion { @('8.1.0') }
        }
    }

    Context 'with everything promoted' {
        BeforeAll {
            $script:state = Get-FakeOutcomeState
            $script:rows = @(Invoke-Outcome -State $script:state -Variables $script:bothVariables)
        }

        It 'passes every row' {
            Get-Failed $script:rows | Should -BeNullOrEmpty
        }

        It 'returns rows of exactly Category, Item, Expected, Actual and Passed' {
            foreach ($row in $script:rows) {
                ($row.PSObject.Properties.Name -join ',') | Should -Be 'Category,Item,Expected,Actual,Passed'
            }
        }

        It 'has the pre-release source and the X.Y.Z and X.Y tags of each image, and one row per package and required companion' {
            $manifest = Get-ReleaseManifest
            @($script:rows | Where-Object Category -eq 'Image').Count | Should -Be (3 * $manifest.Images.Count)
            $companionCount = @($manifest.Packages | Where-Object { $_.AttestationCompanion -ceq 'Required' }).Count
            @($script:rows | Where-Object Category -eq 'Feed').Count | Should -Be ($manifest.Packages.Count + $companionCount)
            @($script:rows.Category | Select-Object -Unique | Sort-Object) | Should -Be @('Feed', 'Image')
        }

        It 'names the Release view, and the digest each image tag is compared with' {
            ($script:rows | Where-Object { $_.Category -eq 'Feed' -and $_.Item -eq 'EdFi.Api' }).Expected | Should -Be '8.1.0 in the Release view'
            $row = $script:rows | Where-Object Item -eq "$($script:dmsRepository):8.1"
            $row.Expected | Should -Be "resolves to $($script:state.Images["$($script:dmsRepository):dms-pre-8.1.0"]), the digest of $($script:dmsRepository):dms-pre-8.1.0"
        }
    }

    Context 'image rows' {
        It 'fails only the row of the <Name> whose digest differs from its pre-release image' -ForEach @(
            @{ Name = 'DMS X.Y.Z tag'; Reference = 'edfialliance/ed-fi-api:8.1.0' }
            @{ Name = 'DMS X.Y tag'; Reference = 'edfialliance/ed-fi-api:8.1' }
            @{ Name = 'configuration service X.Y.Z tag'; Reference = 'edfialliance/ed-fi-api-configuration-service:8.1.0' }
            @{ Name = 'configuration service X.Y tag'; Reference = 'edfialliance/ed-fi-api-configuration-service:8.1' }
        ) {
            $state = Get-FakeOutcomeState
            $state.Images[$Reference] = 'sha256:' + 'f' * 64
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)
            $failed | Should -HaveCount 1
            $failed[0].Category | Should -Be 'Image'
            $failed[0].Item | Should -Be $Reference
            $failed[0].Actual | Should -Be ('sha256:' + 'f' * 64)
        }

        It 'fails only the row of a release tag the registry does not have' {
            $state = Get-FakeOutcomeState
            $state.Images.Remove('edfialliance/ed-fi-api:8.1.0')
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)
            $failed | Should -HaveCount 1
            $failed[0].Item | Should -Be 'edfialliance/ed-fi-api:8.1.0'
            $failed[0].Actual | Should -Be 'not found'
        }

        It 'fails the pre-release row and both release tags of an image whose pre-release tag cannot be read, and nothing else' {
            $state = Get-FakeOutcomeState
            $state.Images.Remove('edfialliance/ed-fi-api-configuration-service:cs-pre-8.1.0')
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)
            @($failed | ForEach-Object Item | Sort-Object) | Should -Be @(
                'edfialliance/ed-fi-api-configuration-service:8.1'
                'edfialliance/ed-fi-api-configuration-service:8.1.0'
                'edfialliance/ed-fi-api-configuration-service:cs-pre-8.1.0')
        }

        It 'compares the X.Y tag with the X.Y.Z pre-release tag, not with the floating pre-release tag' {
            $state = Get-FakeOutcomeState
            $state.Images['edfialliance/ed-fi-api:dms-pre-8.1'] = 'sha256:' + 'e' * 64
            Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables) | Should -BeNullOrEmpty
        }

        It 'becomes a failed row with the message when the registry cannot be read, and the other checks still run' {
            $state = Get-FakeOutcomeState
            $state.ImageThrows = 'ed-fi-api:8\.1$'
            $state.ImageThrowMessage = 'registry unreachable'
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)
            $failed | Should -HaveCount 1
            $failed[0].Item | Should -Be 'edfialliance/ed-fi-api:8.1'
            $failed[0].Actual | Should -Match 'registry unreachable'
        }

        It 'checks the image named by DmsImage' {
            $state = Get-FakeOutcomeState
            $seams = New-FakeSeams -State $state
            $fakeParameters = @{
                InspectImage       = $seams.InspectImage
                TestPackageInView  = $seams.TestPackageInView
                GetPackageVersion  = $seams.GetPackageVersion
                GetReleasedVersion = { @('8.1.0') }
            }
            $rows = @(Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $TestDrive -DmsImage 'example/other' -RepositoryVariables $script:bothVariables @fakeParameters)
            @(Get-Failed $rows | Where-Object Category -eq 'Image' | ForEach-Object Item) | Should -Contain 'example/other:8.1.0'
        }
    }

    Context 'newer releases of the line' {
        It 'passes the released versions through its seam, so the X.Y rows are skipped for a newer patch' {
            $state = Get-FakeOutcomeState
            $seams = New-FakeSeams -State $state
            $rows = @(Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $TestDrive -DmsImage $script:dmsRepository -RepositoryVariables $script:bothVariables -InspectImage $seams.InspectImage `
                    -TestPackageInView $seams.TestPackageInView -GetPackageVersion $seams.GetPackageVersion -GetReleasedVersion { @('8.1.0', '8.1.1') })
            Get-Failed $rows | Should -BeNullOrEmpty
            @($rows | Where-Object { $_.Category -eq 'Image' -and $_.Item -match ':8\.1$' } | Where-Object Expected -Match 'v8\.1\.1') | Should -HaveCount (Get-ReleaseManifest).Images.Count
        }
    }

    Context 'feed rows' {
        It 'fails only the row of a package that is not in the Release view' {
            $state = Get-FakeOutcomeState
            $state.Feed.Remove('EdFi.Api|8.1.0') | Out-Null
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)
            $failed | Should -HaveCount 1
            $failed[0].Category | Should -Be 'Feed'
            $failed[0].Item | Should -Be 'EdFi.Api'
            $failed[0].Actual | Should -BeExactly 'missing'
        }

        It 'fails a contract that is in the view only at the release version' {
            $state = Get-FakeOutcomeState
            $state.Feed.Remove('EdFi.Api.Plugins|1.1.0') | Out-Null
            $state.Feed.Add('EdFi.Api.Plugins|8.1.0')
            (Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)).Item | Should -Be 'EdFi.Api.Plugins'
        }

        It 'fails only the companion row of a SQL Server template whose attestation companion is not in the view' {
            $state = Get-FakeOutcomeState
            $state.Feed.Remove('EdFi.Api.Minimal.Template.MsSql.5.2.0.Attestation|8.1.0') | Out-Null
            (Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)).Item | Should -Be 'EdFi.Api.Minimal.Template.MsSql.5.2.0.Attestation'
        }

        It 'fails only the row of a package whose version cannot be derived and still checks everything else' {
            $state = Get-FakeOutcomeState
            $seams = New-FakeSeams -State $state
            $version = $seams.GetPackageVersion
            $throwing = { param($Package, $ReleaseVersion) if ($Package.Name -ceq 'EdFi.Api') { throw 'no version' }; & $version $Package $ReleaseVersion }.GetNewClosure()
            $rows = @(Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $TestDrive -DmsImage $script:dmsRepository -InspectImage $seams.InspectImage `
                    -TestPackageInView $seams.TestPackageInView -GetPackageVersion $throwing -RepositoryVariables $script:bothVariables -GetReleasedVersion { @('8.1.0') })
            $failed = Get-Failed $rows
            $failed | Should -HaveCount 1
            $failed[0].Item | Should -Be 'EdFi.Api'
            $failed[0].Actual | Should -Match 'could not be derived: no version'
        }

        It 'becomes a failed row when the feed cannot be read' {
            $state = Get-FakeOutcomeState
            $state.FeedThrows = '^EdFi\.Api$'
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $script:bothVariables)
            $failed | Should -HaveCount 1
            $failed[0].Actual | Should -Match 'feed unreachable'
        }

        It 'reads the released versions from Get-FullReleaseVersion of the running repository when no seam is given' {
            $saved = $env:GITHUB_REPOSITORY
            try {
                Mock -ModuleName release-readiness Get-FullReleaseVersion { @('8.1.0', '8.1.1') }
                $state = Get-FakeOutcomeState
                $seams = New-FakeSeams -State $state
                $env:GITHUB_REPOSITORY = 'example/running-repo'
                $rows = @(Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $TestDrive -DmsImage $script:dmsRepository -RepositoryVariables $script:bothVariables `
                        -InspectImage $seams.InspectImage -TestPackageInView $seams.TestPackageInView -GetPackageVersion $seams.GetPackageVersion)
                Get-Failed $rows | Should -BeNullOrEmpty
                @($rows | Where-Object { $_.Category -eq 'Image' -and $_.Item -match ':8\.1$' } | Where-Object Expected -Match 'v8\.1\.1') | Should -HaveCount (Get-ReleaseManifest).Images.Count
                Should -Invoke -ModuleName release-readiness Get-FullReleaseVersion -Times 1 -Exactly -ParameterFilter { $Repository -ceq 'example/running-repo' }

                $env:GITHUB_REPOSITORY = $null
                Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $TestDrive -DmsImage $script:dmsRepository -RepositoryVariables $script:bothVariables `
                    -InspectImage $seams.InspectImage -TestPackageInView $seams.TestPackageInView -GetPackageVersion $seams.GetPackageVersion | Out-Null
                Should -Invoke -ModuleName release-readiness Get-FullReleaseVersion -Times 1 -Exactly -ParameterFilter { $Repository -ceq 'Ed-Fi-Alliance-OSS/Data-Management-Service' }
            }
            finally {
                $env:GITHUB_REPOSITORY = $saved
            }
        }

        It 'reads the Release view of the feed anonymously when no seam is given, with the minute limit' {
            Mock -ModuleName release-readiness Test-PackageInView { $true }
            $state = Get-FakeOutcomeState
            $seams = New-FakeSeams -State $state
            $rows = @(Invoke-ReleaseOutcome -Tag $script:tag -SourceRoot $TestDrive -DmsImage $script:dmsRepository -RepositoryVariables $script:bothVariables `
                    -InspectImage $seams.InspectImage -GetPackageVersion $seams.GetPackageVersion -GetReleasedVersion { @('8.1.0') })
            Get-Failed $rows | Should -BeNullOrEmpty
            $packages = @((Get-ReleaseManifest).Packages)
            $lookups = $packages.Count + @($packages | Where-Object { $_.AttestationCompanion -ceq 'Required' }).Count
            Should -Invoke -ModuleName release-readiness Test-PackageInView -Times $lookups -Exactly -ParameterFilter {
                $ViewName -ceq 'Release' -and $ApiKey -ceq '' -and
                $ServiceIndexUrl -ceq 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json'
            }
        }
    }

    Context 'held packages' {
        # Readiness expects a held package like any other, and so does the outcome, so the two never
        # disagree about the same release.
        It 'fails the feed rows of each unpublished held template, naming the hold, when the variables are <Name>' -ForEach @(
            @{ Name = 'absent'; Variables = @{} }
            @{ Name = 'false'; Variables = @{ MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = 'false'; TEMPLATE_ATTESTATION_SIGNING_ENABLED = 'false' } }
        ) {
            $held = @((Get-ReleaseManifest).Packages | Where-Object { $_.PublicationHold.Count -gt 0 } | ForEach-Object Name)
            $state = Get-FakeReleaseState
            foreach ($image in (Get-ReleaseManifest).Images) {
                foreach ($suffix in '8.1.0', '8.1') { $state.Images["$($image.Repository):$suffix"] = $state.Images["$($image.Repository):$($image.PrereleasePrefix)8.1.0"] }
            }
            $held | Should -Not -BeNullOrEmpty
            $failed = Get-Failed (Invoke-Outcome -State $state -Variables $Variables)
            @($failed.Category | Select-Object -Unique) | Should -Be @('Feed')
            @($failed | ForEach-Object Item | Sort-Object) | Should -Be @($held | ForEach-Object { $_; "$_.Attestation" } | Sort-Object)
            foreach ($row in $failed) {
                $row.Actual | Should -Match "held until MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED and TEMPLATE_ATTESTATION_SIGNING_ENABLED are 'true'"
            }
        }

        It 'passes a held template that was published, whatever the variables say' {
            Get-Failed (Invoke-Outcome -State (Get-FakeOutcomeState) -Variables @{}) | Should -BeNullOrEmpty
        }

        It 'agrees with readiness about which feed rows of the same release fail, under <Name> variables' -ForEach @(
            @{ Name = 'absent'; Variables = @{}; Held = $false }
            @{ Name = 'true'; Variables = @{ MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED = 'true'; TEMPLATE_ATTESTATION_SIGNING_ENABLED = 'true' }; Held = $false }
            @{ Name = 'absent, with the held templates published'; Variables = @{}; Held = $true }
        ) {
            $state = if ($Held) { Get-FakeOutcomeState } else { Get-FakeReleaseState }
            foreach ($image in (Get-ReleaseManifest).Images) {
                foreach ($suffix in '8.1.0', '8.1') { $state.Images["$($image.Repository):$suffix"] = $state.Images["$($image.Repository):$($image.PrereleasePrefix)8.1.0"] }
            }
            $readiness = @(Get-Failed (Invoke-Readiness -State $state -Variables $Variables) | Where-Object Category -eq 'Feed')
            $outcome = @(Get-Failed (Invoke-Outcome -State $state -Variables $Variables) | Where-Object Category -eq 'Feed')
            @($outcome | ForEach-Object { "$($_.Item): $($_.Actual)" } | Sort-Object) | Should -Be @($readiness | ForEach-Object { "$($_.Item): $($_.Actual)" } | Sort-Object)
        }
    }
}

Describe 'Test-ReleaseOutcome.ps1' {
    BeforeAll {
        $script:outcomeScriptPath = Join-Path $script:repoRoot 'eng/ci/Test-ReleaseOutcome.ps1'

        function Invoke-OutcomeScriptInChild {
            param([hashtable] $State, [string] $Tag = $script:tag, [string] $SummaryPath)
            $stateFile = Join-Path $TestDrive "$([guid]::NewGuid()).json"
            $driver = Join-Path $TestDrive "$([guid]::NewGuid()).ps1"
            ($State | ConvertTo-Json -Depth 10) | Set-Content -LiteralPath $stateFile
            Set-Content -LiteralPath $driver -Value @"
`$ErrorActionPreference = 'Stop'
. '$($script:fakesPath)'
`$state = Get-Content -LiteralPath '$stateFile' -Raw | ConvertFrom-Json -AsHashtable
`$state.Feed = [System.Collections.Generic.List[string]]@(`$state.Feed)
`$seams = New-FakeSeams -State `$state
& '$($script:outcomeScriptPath)' -Tag '$Tag' -SourceRoot '$TestDrive' -RepositoryVariables @{} -InspectImage `$seams.InspectImage -TestPackageInView `$seams.TestPackageInView -GetPackageVersion `$seams.GetPackageVersion -GetReleasedVersion { @('8.1.0') }
exit `$LASTEXITCODE
"@
            $savedSummary = $env:GITHUB_STEP_SUMMARY
            $env:GITHUB_STEP_SUMMARY = $SummaryPath
            try {
                $output = & pwsh -NoProfile -File $driver 2>&1 | Out-String
                $exitCode = $LASTEXITCODE
            }
            finally { $env:GITHUB_STEP_SUMMARY = $savedSummary }
            return @{ ExitCode = $exitCode; Output = $output }
        }

        function Get-OutcomeState {
            $state = Get-FakeReleaseState -IncludeHeld
            foreach ($image in (Get-ReleaseManifest).Images) {
                foreach ($suffix in '8.1.0', '8.1') { $state.Images["$($image.Repository):$suffix"] = $state.Images["$($image.Repository):$($image.PrereleasePrefix)8.1.0"] }
            }
            return $state
        }
    }

    It 'prints each row on one line that opens with its verdict, exits 0 and writes the outcome summary when every row passes' {
        $summary = Join-Path $TestDrive 'outcome-pass.md'
        Set-Content -LiteralPath $summary -Value 'existing line'
        $result = Invoke-OutcomeScriptInChild -State (Get-OutcomeState) -SummaryPath $summary
        $result.ExitCode | Should -Be 0 -Because $result.Output
        $lines = @($result.Output -split '\r?\n' | Where-Object { $_ -ne '' })
        @($lines | Where-Object { $_ -notmatch '^(PASS|FAIL) ' -and $_ -notmatch '^All \d+ outcome checks passed\.$' }) | Should -BeNullOrEmpty
        $content = Get-Content -LiteralPath $summary -Raw
        $content | Should -Match 'existing line'
        $content | Should -Match '## Release outcome for v8\.1\.0'
        $content | Should -Not -Match '- \[ \] '
    }

    It 'exits 1 and marks the row in the summary when an image digest differs' {
        $summary = Join-Path $TestDrive 'outcome-fail.md'
        $state = Get-OutcomeState
        $state.Images['edfialliance/ed-fi-api:8.1'] = 'sha256:' + 'f' * 64
        $result = Invoke-OutcomeScriptInChild -State $state -SummaryPath $summary
        $result.ExitCode | Should -Be 1 -Because $result.Output
        $result.Output | Should -Match '(?m)^FAIL Image edfialliance/ed-fi-api:8\.1: '
        $result.Output | Should -Match '1 of \d+ outcome checks failed\.'
        (Get-Content -LiteralPath $summary -Raw) | Should -Match '- \[ \] .*ed-fi-api:8\.1:'
    }

    It 'refuses a tag that is not a release tag before checking anything' {
        $result = Invoke-OutcomeScriptInChild -State (Get-OutcomeState) -Tag 'dms-pre-8.1.0'
        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'dms-pre-8\.1\.0'
        $result.Output | Should -Not -Match '(?m)^(PASS|FAIL) '
    }
}

Describe 'the verify-release job of On Release' {
    # The last job of the release: it checks the outcome of every job before it and announces the
    # release. It publishes nothing, so it carries no environment and no publishing credential.
    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot 'WorkflowText.psm1')
        Import-Module (Join-Path $PSScriptRoot 'WorkflowExpression.psm1')
        $script:releasePath = Join-Path $script:repoRoot '.github/workflows/on-release.yml'

        # Workflow text with its comment lines removed, so a commented-out line can neither satisfy
        # nor break a check.
        function script:Remove-WorkflowComment([string] $Text) {
            (($Text -replace "`r`n", "`n") -split '\n' | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
        }

        $script:releaseCode = Remove-WorkflowComment (Get-Content -LiteralPath $script:releasePath -Raw)
        $script:jobIds = @([regex]::Matches($script:releaseCode.Substring($script:releaseCode.IndexOf("`njobs:`n")), '(?m)^  ([A-Za-z0-9_-]+):$') | ForEach-Object { $_.Groups[1].Value })
        $script:verifyId = 'verify-release'
        $script:job = Get-WorkflowJobText -Workflow $script:releaseCode -Id $script:verifyId
        $script:jobSteps = @(Get-WorkflowJobStep -Job $script:job)

        function script:Find-VerifyStep([string] $Pattern) { @($script:jobSteps | Where-Object { $_ -match $Pattern }) }
        function script:Get-VerifyStepIndex([string] $Pattern) {
            for ($i = 0; $i -lt $script:jobSteps.Count; $i++) { if ($script:jobSteps[$i] -match $Pattern) { return $i } }
            return -1
        }
    }

    It 'is the last job and needs every other job, so it runs only after all of them succeeded' {
        $script:jobIds[-1] | Should -Be $script:verifyId
        $others = @($script:jobIds | Where-Object { $_ -ne $script:verifyId })
        $others | Should -Contain 'delete-pre-releases'
        $others | Should -Contain 'promote-azure-artifact'
        $others | Should -Contain 'tag-dms-image'
        $others | Should -Contain 'tag-cs-image'
        @(Get-WorkflowJobNeed -Job $script:job | Sort-Object) | Should -Be @($others | Sort-Object)
        # No status function in the condition, so a failed or skipped need skips the job.
        $script:job | Should -Not -Match '(?m)^    if: .*(always|failure|cancelled)\(\)'
    }

    It 'is needed by no other job' {
        foreach ($id in @($script:jobIds | Where-Object { $_ -ne $script:verifyId })) {
            @(Get-WorkflowJobNeed -Job (Get-WorkflowJobText -Workflow $script:releaseCode -Id $id)) | Should -Not -Contain $script:verifyId
        }
    }

    It 'runs only for a v tag, as its siblings that act on the release do' {
        $gate = '(?m)^    if: \$\{\{ github\.ref_type == ''tag'' && startsWith\(github\.ref, ''refs/tags/v''\) \}\}$'
        $script:job | Should -Match $gate
        (Get-WorkflowJobText -Workflow $script:releaseCode -Id 'tag-dms-image') | Should -Match $gate
    }

    It 'validates the tag in its first step after the checkout, with the script its siblings use' {
        $validate = Get-VerifyStepIndex 'Assert-ReleaseRef'
        $validate | Should -Be (1 + (Get-VerifyStepIndex 'actions/checkout'))
        $run = Get-WorkflowStepRun -Step $script:jobSteps[$validate]
        $run | Should -Match 'Assert-ReleaseRef -ReleaseRef \$env:RELEASE_REF -Prefix v\s*$'
        $sibling = @(Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $script:releaseCode -Id 'tag-dms-image'))
        $siblingValidate = @($sibling | Where-Object { $_ -match 'Assert-ReleaseRef' })[0]
        $run | Should -BeExactly (Get-WorkflowStepRun -Step $siblingValidate)
    }

    It 'checks out the tag without persisting credentials' {
        $step = $script:jobSteps[(Get-VerifyStepIndex 'actions/checkout')]
        $step | Should -Match '(?m)^          ref: \$\{\{ github\.ref \}\}$'
        $step | Should -Match '(?m)^          persist-credentials: false$'
    }

    It 'holds read access to contents only' {
        $permissions = [regex]::Match($script:job, '(?m)^    permissions:\n(?<body>(?:      .*\n?)+)').Groups['body'].Value
        @($permissions -split '\n' | Where-Object { $_ } | ForEach-Object { $_.Trim() }) | Should -Be @('contents: read')
    }

    It 'binds no environment, so it can never reach the publishing credentials' {
        $script:job | Should -Not -Match '(?m)^\s+environment:'
    }

    It 'reads no secret but the workflow token and the Slack webhook, and runs no login' {
        $names = @([regex]::Matches($script:job, 'secrets\.([A-Za-z0-9_]+)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
        $names | Should -Be @('GITHUB_TOKEN', 'SLACK_WEBHOOK_URL')
        $script:job | Should -Not -Match 'ARTIFACTS_API_KEY|AZURE_ARTIFACTS_(USER_NAME|PERSONAL_ACCESS_TOKEN)|DOCKER_HUB|secrets\.inherit|toJSON\(secrets\)|docker/login-action'
    }

    It 'stops a stalled check after 15 minutes rather than the six-hour default' {
        $script:job | Should -Match '(?m)^    timeout-minutes: 15$'
    }

    It 'reads no ref, secret or variable in a run script except through env' {
        foreach ($step in $script:jobSteps) {
            Get-WorkflowStepRun -Step $step | Should -Not -Match '\$\{\{'
        }
    }

    It 'sets up dotnet before the check, which loads NuGet parsers from the SDK' {
        (Get-VerifyStepIndex 'actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68 # v6\.0\.0') | Should -BeLessThan (Get-VerifyStepIndex 'Test-ReleaseOutcome\.ps1')
        $script:job | Should -Match "dotnet-version: '10\.0\.x'"
    }

    It 'runs the outcome script over the tag''s tree with the hold variables, the image and the feed' {
        $steps = @(Find-VerifyStep 'Test-ReleaseOutcome\.ps1 @parameters')
        $steps | Should -HaveCount 1
        $step = $steps[0]
        $step | Should -Match '(?m)^          MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED: \$\{\{ vars\.MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED \}\}$'
        $step | Should -Match '(?m)^          TEMPLATE_ATTESTATION_SIGNING_ENABLED: \$\{\{ vars\.TEMPLATE_ATTESTATION_SIGNING_ENABLED \}\}$'
        $step | Should -Match '(?m)^          DMS_IMAGE: \$\{\{ vars\.IMAGE_NAME \}\}$'
        $script:releaseCode | Should -Match '(?m)^  ARTIFACTS_FEED_URL: \$\{\{ vars\.AZURE_ARTIFACTS_FEED_URL \}\}$'
        $run = Get-WorkflowStepRun -Step $step
        $run | Should -Match '(?m)^\./eng/ci/Test-ReleaseOutcome\.ps1 @parameters$'
        $run | Should -Match '(?m)^\s+Tag\s+= \$env:RELEASE_REF$'
        $run | Should -Match "(?m)^\s+SourceRoot\s+= '\.'$"
        $run | Should -Match '(?m)^\s+MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED\s+= \$env:MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED$'
        $run | Should -Match '(?m)^\s+TEMPLATE_ATTESTATION_SIGNING_ENABLED\s+= \$env:TEMPLATE_ATTESTATION_SIGNING_ENABLED$'
        $run | Should -Match "(?s)IsNullOrWhiteSpace\(\`$env:DMS_IMAGE\)\)\s*\{\s*\`$parameters\.DmsImage = \`$env:DMS_IMAGE\s*\}"
        $run | Should -Match "(?s)IsNullOrWhiteSpace\(\`$env:ARTIFACTS_FEED_URL\)\)\s*\{\s*\`$parameters\.ServiceIndexUrl = \`$env:ARTIFACTS_FEED_URL\s*\}"
    }

    It 'passes the workflow token to the outcome script, which reads the published releases with it' {
        $step = @(Find-VerifyStep 'Test-ReleaseOutcome\.ps1 @parameters')[0]
        $step | Should -Match '(?m)^          GITHUB_TOKEN: \$\{\{ secrets\.GITHUB_TOKEN \}\}$'
    }

    It 'announces the release through the pinned Slack action, last, with the webhook passed through with' {
        $steps = @(Find-VerifyStep 'slackapi/slack-github-action')
        $steps | Should -HaveCount 1
        (Get-VerifyStepIndex 'slackapi/slack-github-action') | Should -Be ($script:jobSteps.Count - 1)
        $step = $steps[0]
        $step | Should -Match 'uses: slackapi/slack-github-action@485a9d42d3a73031f12ec201c457e2162c45d02d # v2\.0\.0'
        $step | Should -Match '(?m)^          webhook: \$\{\{ secrets\.SLACK_WEBHOOK_URL \}\}$'
        $step | Should -Match 'Ed-Fi API \$\{\{ github\.ref_name \}\} released'
        $step | Should -Match 'actions/runs/\$\{\{ github\.run_id \}\}'
    }

    It 'posts to Slack only after a successful run in Ed-Fi-Alliance-OSS' {
        $step = @(Find-VerifyStep 'slackapi/slack-github-action')[0]
        $expression = [regex]::Match($step, '(?m)^        if: (?<e>.+)$').Groups['e'].Value
        $expression | Should -Match 'success\(\)'
        foreach ($case in @(
                @{ Status = 'success'; Owner = 'Ed-Fi-Alliance-OSS'; Posts = $true },
                @{ Status = 'failure'; Owner = 'Ed-Fi-Alliance-OSS'; Posts = $false },
                @{ Status = 'cancelled'; Owner = 'Ed-Fi-Alliance-OSS'; Posts = $false },
                @{ Status = 'success'; Owner = 'someone-else'; Posts = $false })) {
            $translated = $expression -replace 'success\(\)', ($case.Status -eq 'success' ? 'true' : 'false')
            $translated | Should -Not -Match 'always\(\)|failure\(\)|cancelled\(\)'
            Test-WorkflowExpression -Expression $translated -Run @{ 'github.repository_owner' = $case.Owner } | Should -Be $case.Posts
        }
        # Only the announcement step has a condition of its own.
        @($script:jobSteps | Where-Object { $_ -match '(?m)^        if: ' }) | Should -HaveCount 1
    }

    It 'pins every action to a full commit SHA' {
        $uses = @([regex]::Matches($script:job, '(?m)^\s+(?:- )?uses: (\S+)') | ForEach-Object { $_.Groups[1].Value })
        $uses.Count | Should -Be 3
        foreach ($use in $uses) { $use | Should -Match '^[^@\s]+@[0-9a-f]{40}$' }
    }
}
