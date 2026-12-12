# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '../release-classification.psm1') -Force
    $script:entryScript = Join-Path $PSScriptRoot '../Write-PrereleaseClassification.ps1'

    # A real remote with the two tag shapes the repository carries: v8.0.0 is lightweight, as every
    # recent v tag is, and v0.2.0 is annotated, which ls-remote lists twice (the tag and its peeled
    # commit). Signing is switched off because a developer's global config may require it.
    $script:root = Join-Path ([System.IO.Path]::GetTempPath()) "release-classification-$([guid]::NewGuid().ToString('N'))"
    $script:remote = Join-Path $script:root 'remote.git'
    $work = Join-Path $script:root 'work'
    $git = @('-c', 'user.name=Test', '-c', 'user.email=test@example.com', '-c', 'commit.gpgsign=false', '-c', 'tag.gpgsign=false')
    git init -q --bare $script:remote
    git init -q $work
    git -C $work @git commit -q --allow-empty -m 'first'
    git -C $work @git tag v8.0.0
    git -C $work @git tag v8.1.0-beta.0.1
    git -C $work @git tag -a v0.2.0 -m 'annotated'
    git -C $work push -q $script:remote --tags
}

AfterAll {
    Remove-Item -LiteralPath $script:root -Recurse -Force -ErrorAction SilentlyContinue
}

Describe 'Get-PrereleaseVersion' {
    It 'returns the version a <ref> prerelease names' -ForEach @(
        @{ Ref = 'dms-pre-8.1.0-beta.0.1.3'; Version = '8.1.0-beta.0.1.3' }
        @{ Ref = 'cs-pre-8.0.1-alpha.0.204'; Version = '8.0.1-alpha.0.204' }
    ) {
        Get-PrereleaseVersion -ReleaseRef $Ref | Should -BeExactly $Version
    }

    It 'returns nothing for <ref>, which is not a DMS or Configuration Service prerelease' -ForEach @(
        @{ Ref = 'v8.1.0-beta.0.1' }
        @{ Ref = 'dms-v8.1.0' }
        @{ Ref = 'dms-pre-' }
        @{ Ref = 'DMS-pre-8.0.0' }
    ) {
        Get-PrereleaseVersion -ReleaseRef $Ref | Should -BeNullOrEmpty
    }
}

Describe 'Get-ReleaseTagVersion' {
    It 'lists every v tag once, peeling annotated tags' {
        @(Get-ReleaseTagVersion -Remote $script:remote | Sort-Object) | Should -Be @('0.2.0', '8.0.0', '8.1.0-beta.0.1')
    }

    It 'fails closed when the remote cannot be read' {
        # Answering "not tagged" here would move the pre image to a release build and skip its
        # release assets, so an unreadable remote must stop the run instead.
        { Get-ReleaseTagVersion -Remote (Join-Path $script:root 'missing.git') } | Should -Throw '*Could not list the v tags*'
    }
}

Describe 'Test-TaggedReleaseBuild' {
    BeforeAll {
        $script:tagged = @(Get-ReleaseTagVersion -Remote $script:remote)
    }

    It 'treats <ref> as a tagged release build' -ForEach @(
        @{ Ref = 'dms-pre-8.1.0-beta.0.1' }
        @{ Ref = 'cs-pre-8.1.0-beta.0.1' }
        @{ Ref = 'dms-pre-8.0.0' }
        @{ Ref = 'cs-pre-0.2.0' }
    ) {
        Test-TaggedReleaseBuild -ReleaseRef $Ref -TaggedVersion $script:tagged | Should -BeTrue
    }

    It 'treats <ref> as an ordinary main build' -ForEach @(
        # A merge after a beta tag: no "alpha" in it, and still not a release.
        @{ Ref = 'dms-pre-8.1.0-beta.0.1.3' }
        @{ Ref = 'cs-pre-8.1.0-beta.0.1.3' }
        @{ Ref = 'dms-pre-8.0.1-alpha.0.204' }
        # A prefix of a tagged version is a different version.
        @{ Ref = 'dms-pre-8.0' }
    ) {
        Test-TaggedReleaseBuild -ReleaseRef $Ref -TaggedVersion $script:tagged | Should -BeFalse
    }

    It 'refuses a ref that is not a DMS or Configuration Service prerelease' {
        { Test-TaggedReleaseBuild -ReleaseRef 'v8.1.0-beta.0.1' -TaggedVersion $script:tagged } | Should -Throw '*not a dms-pre- or cs-pre- prerelease*'
    }
}

Describe 'Test-DeletablePrerelease' {
    BeforeAll {
        $script:tagged = @(Get-ReleaseTagVersion -Remote $script:remote)
    }

    It 'deletes <ref>, an ordinary main build' -ForEach @(
        @{ Ref = 'dms-pre-8.1.0-beta.0.1.3' }
        @{ Ref = 'cs-pre-8.1.0-beta.0.1.2' }
        @{ Ref = 'dms-pre-8.0.1-alpha.0.204' }
    ) {
        Test-DeletablePrerelease -ReleaseRef $Ref -Prerelease $true -TaggedVersion $script:tagged | Should -BeTrue
    }

    It 'keeps <ref>, <case>' -ForEach @(
        @{ Ref = 'dms-pre-8.1.0-beta.0.1'; Prerelease = $true; Case = 'the build for a prerelease v tag' }
        @{ Ref = 'cs-pre-8.0.0'; Prerelease = $true; Case = 'the build for a final v tag' }
        @{ Ref = 'v8.1.0-beta.0.1'; Prerelease = $true; Case = 'the v release itself' }
        @{ Ref = '0.2.1-alpha.0.9'; Prerelease = $true; Case = 'a prerelease from before the dms-pre- and cs-pre- prefixes' }
        @{ Ref = 'dms-pre-8.0.1-alpha.0.7'; Prerelease = $false; Case = 'which is not marked as a prerelease' }
    ) {
        Test-DeletablePrerelease -ReleaseRef $Ref -Prerelease $Prerelease -TaggedVersion $script:tagged | Should -BeFalse
    }

    It 'refuses to decide when no v tags were read, before looking at the release' {
        # The cleanup always runs where v tags exist, so an empty list means the read went wrong.
        # Deleting on it would also remove every tagged build's prerelease and git tag, which the
        # cleanup never deletes, so the first call stops the run before anything is deleted.
        { Test-DeletablePrerelease -ReleaseRef 'v8.1.0' -Prerelease $false -TaggedVersion @() } | Should -Throw '*No v tags*'
    }
}

Describe 'Prerelease cleanup' {
    BeforeAll {
        $script:repository = 'example/repo'
        $script:taggedVersion = @('0.2.0', '8.0.0', '8.1.0-beta.0.1')

        # A GitHub that pages releases newest first, so deleting a release moves every later one up a
        # page. Each delete is recorded; Gone404 names are removed and then answered with the 404
        # that Invoke-RestMethod throws, as when another run got there first, Fail500 names are
        # refused once, and Fail422 tag names are refused once as a rule violation, a 422 that is not an
        # already-deleted tag.
        function script:New-FakeGitHub {
            $keptCycle = @(
                @{ Tag = 'dms-pre-8.0.0'; Prerelease = $true }
                @{ Tag = 'cs-pre-8.0.0'; Prerelease = $true }
                @{ Tag = 'dms-pre-8.1.0-beta.0.1'; Prerelease = $true }
                @{ Tag = 'cs-pre-8.1.0-beta.0.1'; Prerelease = $true }
                @{ Tag = 'v8.0.0'; Prerelease = $false }
            )
            $deletableCycle = @('dms-pre-8.0.1-alpha.0.{0}', 'cs-pre-8.0.1-alpha.0.{0}', 'dms-pre-8.1.0-beta.0.1.{0}')

            $releases = [System.Collections.Generic.List[object]]::new()
            $tags = [System.Collections.Generic.List[string]]::new()
            $keptReleases = [System.Collections.Generic.List[string]]::new()
            $deletableReleases = [System.Collections.Generic.List[string]]::new()
            for ($i = 1; $i -le 250; $i++) {
                if ($i % 10 -eq 0) {
                    $kept = $keptCycle[($i / 10) % $keptCycle.Count]
                    $name = $kept.Tag
                    $prerelease = $kept.Prerelease
                    # A tag names one release, so a repeat of a kept shape is a main build not marked as a prerelease.
                    if ($keptReleases -contains $name) { $name = "dms-pre-8.0.1-alpha.0.kept$i"; $prerelease = $false }
                    $keptReleases.Add($name)
                } else {
                    $name = $deletableCycle[$i % $deletableCycle.Count] -f $i
                    $prerelease = $true
                    $deletableReleases.Add($name)
                }
                $releases.Add([pscustomobject]@{ tag_name = $name; prerelease = $prerelease; url = "https://api.github.com/repos/example/repo/releases/$i" })
                if ($name -match '^(dms|cs)-pre-') { $tags.Add($name) }
            }

            $deletableOrphans = 1..60 | ForEach-Object { "dms-pre-8.0.1-alpha.0.9{0:000}" -f $_ }
            $keptOrphans = @('dms-pre-0.2.0', 'cs-pre-0.2.0')
            foreach ($t in @($deletableOrphans) + $keptOrphans) { $tags.Add($t) }

            $state = @{
                Releases = $releases
                Tags = $tags
                Deleted = [System.Collections.Generic.List[string]]::new()
                Gone404 = [System.Collections.Generic.HashSet[string]]::new()
                Fail500 = [System.Collections.Generic.HashSet[string]]::new()
                Fail422 = [System.Collections.Generic.HashSet[string]]::new()
                DeletableReleases = $deletableReleases
                KeptReleases = $keptReleases
                DeletableOrphans = @($deletableOrphans)
                KeptOrphans = $keptOrphans
            }

            # The error Invoke-RestMethod throws: an ErrorRecord around an HttpResponseException, with the
            # response body in ErrorDetails.Message and nothing of it in the exception message.
            $apiError = {
                param([int]$Status, [string]$Message)
                $response = [System.Net.Http.HttpResponseMessage]::new([System.Net.HttpStatusCode]$Status)
                $exception = [Microsoft.PowerShell.Commands.HttpResponseException]::new("Response status code does not indicate success: $Status.", $response)
                $record = [System.Management.Automation.ErrorRecord]::new($exception, 'WebCmdletWebResponseException', [System.Management.Automation.ErrorCategory]::InvalidOperation, $null)
                $record.ErrorDetails = [System.Management.Automation.ErrorDetails]::new((@{ message = $Message; documentation_url = 'https://docs.github.com/rest' } | ConvertTo-Json -Compress))
                $record
            }

            $state.ListReleases = {
                param($Repository, $Page)
                if ($Repository -cne 'example/repo') { throw "Unexpected repository $Repository" }
                @($state.Releases | Select-Object -Skip (($Page - 1) * 100) -First 100)
            }.GetNewClosure()
            $state.ListTags = {
                param($Remote)
                if ($Remote -cne 'origin') { throw "Unexpected remote $Remote" }
                [string[]]@($state.Tags)
            }.GetNewClosure()
            $state.DeleteRelease = {
                param($Url)
                $release = $state.Releases | Where-Object { $_.url -ceq $Url } | Select-Object -First 1
                $name = if ($release) { $release.tag_name } else { $Url }
                if ($state.Fail500.Remove($name)) { throw "Server Error deleting release $name" }
                $state.Deleted.Add("release:$name")
                if ($release) { [void]$state.Releases.Remove($release) }
                if (-not $release -or $state.Gone404.Contains($name)) { throw (& $apiError 404 'Not Found') }
            }.GetNewClosure()
            $state.DeleteTag = {
                param($Repository, $Name)
                if ($Repository -cne 'example/repo') { throw "Unexpected repository $Repository" }
                if ($state.Fail500.Remove("tag:$Name")) { throw "Server Error deleting tag $Name" }
                if ($state.Fail422.Remove("tag:$Name")) { throw (& $apiError 422 'Repository rule violations found') }
                $state.Deleted.Add("tag:$Name")
                $existed = $state.Tags.Remove($Name)
                # A tag that is already gone is a 422 with this message; the API sometimes answers 404 instead.
                if (-not $existed) { throw (& $apiError 422 'Reference does not exist') }
                if ($state.Gone404.Contains("tag:$Name")) { throw (& $apiError 404 'Not Found') }
            }.GetNewClosure()
            return $state
        }

        function script:Invoke-CleanupAgainst($Gh, [string[]]$TaggedVersion = $script:taggedVersion) {
            Invoke-PrereleaseCleanup -Repository $script:repository -Remote origin -TaggedVersion $TaggedVersion `
                -ListReleases $Gh.ListReleases -ListTags $Gh.ListTags -DeleteRelease $Gh.DeleteRelease -DeleteTag $Gh.DeleteTag `
                -InformationAction SilentlyContinue
        }
    }

    Context 'Get-PrereleaseCleanupPlan' {
        BeforeAll {
            $script:gh = script:New-FakeGitHub
            $script:plan = Get-PrereleaseCleanupPlan -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                -ListReleases $script:gh.ListReleases -ListTags $script:gh.ListTags
        }

        It 'reads more than two pages of releases' {
            $script:gh.Releases.Count | Should -BeGreaterThan 200
        }

        It 'plans every deletable release across every page and no kept one' {
            @($script:plan.Release.Tag) | Sort-Object | Should -Be @($script:gh.DeletableReleases | Sort-Object)
        }

        It 'plans the deletable orphan tags, those with no release, and no kept one' {
            @($script:plan.OrphanTag) | Sort-Object | Should -Be @($script:gh.DeletableOrphans | Sort-Object)
        }

        It 'deletes nothing while it plans' {
            $script:gh.Deleted.Count | Should -Be 0
        }

        It 'refuses to plan when no v tags were read' {
            { Get-PrereleaseCleanupPlan -Repository $script:repository -Remote origin -TaggedVersion @() `
                    -ListReleases $script:gh.ListReleases -ListTags $script:gh.ListTags } | Should -Throw '*No v tags*'
        }
    }

    Context 'Get-PrereleaseCleanupPlan reading releases from the GitHub API' {
        BeforeAll {
            # Invoke-RestMethod writes a JSON array as one object, not one object per release. GitHub
            # answers a page past the last one with an empty array, and any page past the 10000th
            # release with a 422. The mock answers the same way, over the fake's releases.
            $script:apiGh = script:New-FakeGitHub
            $script:pagesRead = [System.Collections.Generic.List[int]]::new()
            Mock -ModuleName release-classification Invoke-RestMethod {
                $page = [int][regex]::Match($Uri, '[?&]page=(\d+)').Groups[1].Value
                $script:pagesRead.Add($page)
                if ($page -gt 100) {
                    throw 'Response status code does not indicate success: 422 (Only the first 10000 results are available.).'
                }
                Write-Output -NoEnumerate -InputObject ([object[]]@($script:apiGh.Releases | Select-Object -Skip (($page - 1) * 100) -First 100))
            } -ParameterFilter { $Method -eq 'Get' -and $Uri -like 'https://api.github.com/repos/example/repo/releases?per_page=100&page=*' }

            $script:apiPlan = Get-PrereleaseCleanupPlan -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                -ListTags $script:apiGh.ListTags
        }

        It 'plans each deletable release by its own tag' {
            @($script:apiPlan.Release.Tag) | Sort-Object | Should -Be @($script:apiGh.DeletableReleases | Sort-Object)
        }

        It 'stops at the first empty page' {
            @($script:pagesRead) | Should -Be @(1, 2, 3, 4)
        }
    }

    Context 'Invoke-PrereleaseCleanup' {
        It 'deletes every deletable release, its tag and every deletable orphan tag, and touches nothing else' {
            $gh = script:New-FakeGitHub

            script:Invoke-CleanupAgainst $gh | Out-Null

            $expected = @(
                $gh.DeletableReleases | ForEach-Object { "release:$_"; "tag:$_" }
                $gh.DeletableOrphans | ForEach-Object { "tag:$_" }
            )
            @($gh.Deleted | Sort-Object) | Should -Be @($expected | Sort-Object)
            @($gh.Releases.tag_name | Where-Object { $gh.DeletableReleases -contains $_ }) | Should -BeNullOrEmpty
            @($gh.Tags | Where-Object { ($gh.DeletableReleases + $gh.DeletableOrphans) -contains $_ }) | Should -BeNullOrEmpty
            foreach ($kept in $gh.KeptReleases) { $gh.Releases.tag_name | Should -Contain $kept }
            foreach ($kept in $gh.KeptOrphans) { $gh.Tags | Should -Contain $kept }
        }

        It 'deletes a release before its tag' {
            $gh = script:New-FakeGitHub

            script:Invoke-CleanupAgainst $gh | Out-Null

            $first = $gh.DeletableReleases[0]
            $gh.Deleted.IndexOf("release:$first") | Should -BeLessThan $gh.Deleted.IndexOf("tag:$first")
        }

        It 'deletes nothing on a second run' {
            $gh = script:New-FakeGitHub
            script:Invoke-CleanupAgainst $gh | Out-Null
            $gh.Deleted.Clear()

            script:Invoke-CleanupAgainst $gh | Out-Null

            $gh.Deleted.Count | Should -Be 0
        }

        It 'logs a Deleting record for every release, release tag and orphan tag it deletes' {
            $gh = script:New-FakeGitHub

            Invoke-PrereleaseCleanup -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                -ListReleases $gh.ListReleases -ListTags $gh.ListTags -DeleteRelease $gh.DeleteRelease -DeleteTag $gh.DeleteTag `
                -InformationAction SilentlyContinue -InformationVariable log | Out-Null

            $messages = @($log | ForEach-Object { "$($_.MessageData)" })
            $messages.Count | Should -Be $gh.Deleted.Count
            foreach ($name in $gh.DeletableReleases) {
                $messages | Should -Contain "Deleting pre-release $name"
                $messages | Should -Contain "Deleting pre-release tag $name"
            }
            foreach ($name in $gh.DeletableOrphans) { $messages | Should -Contain "Deleting orphan tag $name" }
        }

        It 'logs an Already deleted record for an item that was already gone' {
            $gh = script:New-FakeGitHub
            $release = $gh.DeletableReleases[0]
            $orphan = $gh.DeletableOrphans[0]
            [void]$gh.Gone404.Add($release)
            [void]$gh.Gone404.Add("tag:$orphan")

            Invoke-PrereleaseCleanup -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                -ListReleases $gh.ListReleases -ListTags $gh.ListTags -DeleteRelease $gh.DeleteRelease -DeleteTag $gh.DeleteTag `
                -InformationAction SilentlyContinue -InformationVariable log | Out-Null

            $messages = @($log | ForEach-Object { "$($_.MessageData)" })
            $messages | Should -Contain "Already deleted pre-release $release"
            $messages | Should -Contain "Already deleted orphan tag $orphan"
            @($messages | Where-Object { $_ -like 'Already deleted*' }).Count | Should -Be 2
        }

        It 'treats a tag that no longer exists, a 422 Reference does not exist, as already deleted' {
            $gh = script:New-FakeGitHub
            $first = $gh.DeletableReleases[0]
            $orphan = $gh.DeletableOrphans[0]
            $listThenRace = {
                param($Remote)
                $snapshot = @(& $gh.ListTags $Remote)
                [void]$gh.Tags.Remove($first)
                [void]$gh.Tags.Remove($orphan)
                $snapshot
            }.GetNewClosure()

            Invoke-PrereleaseCleanup -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                -ListReleases $gh.ListReleases -ListTags $listThenRace -DeleteRelease $gh.DeleteRelease -DeleteTag $gh.DeleteTag `
                -InformationAction SilentlyContinue -InformationVariable log | Out-Null

            $messages = @($log | ForEach-Object { "$($_.MessageData)" })
            $messages | Should -Contain "Already deleted pre-release tag $first"
            $messages | Should -Contain "Already deleted orphan tag $orphan"
            @($gh.Tags | Where-Object { ($gh.DeletableReleases + $gh.DeletableOrphans) -contains $_ }) | Should -BeNullOrEmpty
        }

        It 'stops at a 422 that is not Reference does not exist, names the tag, and finishes on a rerun' {
            $gh = script:New-FakeGitHub
            $victim = $gh.DeletableOrphans[3]
            [void]$gh.Fail422.Add("tag:$victim")

            { script:Invoke-CleanupAgainst $gh | Out-Null } | Should -Throw "*$victim*"
            $gh.Tags | Should -Contain $victim

            { script:Invoke-CleanupAgainst $gh | Out-Null } | Should -Not -Throw
            $gh.Tags | Should -Not -Contain $victim
        }

        It 'succeeds when some deletes answer 404 because the item is already gone' {
            $gh = script:New-FakeGitHub
            [void]$gh.Gone404.Add($gh.DeletableReleases[0])
            [void]$gh.Gone404.Add("tag:$($gh.DeletableReleases[1])")
            [void]$gh.Gone404.Add("tag:$($gh.DeletableOrphans[0])")

            { script:Invoke-CleanupAgainst $gh | Out-Null } | Should -Not -Throw

            @($gh.Releases.tag_name | Where-Object { $gh.DeletableReleases -contains $_ }) | Should -BeNullOrEmpty
            @($gh.Tags | Where-Object { ($gh.DeletableReleases + $gh.DeletableOrphans) -contains $_ }) | Should -BeNullOrEmpty
        }

        It 'treats a release or tag that another run deleted after the snapshot as done' {
            $gh = script:New-FakeGitHub
            $first = $gh.DeletableReleases[0]
            $orphan = $gh.DeletableOrphans[0]
            # The listing is the snapshot; once it ends, another run removes one release and one orphan tag.
            $listThenRace = {
                param($Repository, $Page)
                $items = @(& $gh.ListReleases $Repository $Page)
                if ($items.Count -eq 0) {
                    [void]$gh.Releases.RemoveAll([Predicate[object]] { param($r) $r.tag_name -ceq $first })
                    [void]$gh.Tags.Remove($orphan)
                }
                $items
            }.GetNewClosure()

            { Invoke-PrereleaseCleanup -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                    -ListReleases $listThenRace -ListTags $gh.ListTags -DeleteRelease $gh.DeleteRelease -DeleteTag $gh.DeleteTag `
                    -InformationAction SilentlyContinue | Out-Null } | Should -Not -Throw

            @($gh.Releases.tag_name | Where-Object { $gh.DeletableReleases -contains $_ }) | Should -BeNullOrEmpty
            @($gh.Tags | Where-Object { ($gh.DeletableReleases + $gh.DeletableOrphans) -contains $_ }) | Should -BeNullOrEmpty
        }

        It 'never takes the tag of a release created during the plan for an orphan' {
            $gh = script:New-FakeGitHub
            $created = 'dms-pre-8.0.1-alpha.0.5001'
            # A merge creates the pre-release and its tag in one call, here as the release listing ends.
            $listThenMerge = {
                param($Repository, $Page)
                $items = @(& $gh.ListReleases $Repository $Page)
                if ($items.Count -eq 0) {
                    $gh.Releases.Add([pscustomobject]@{ tag_name = $created; prerelease = $true; url = 'https://api.github.com/repos/example/repo/releases/5001' })
                    $gh.Tags.Add($created)
                }
                $items
            }.GetNewClosure()

            $plan = Get-PrereleaseCleanupPlan -Repository $script:repository -Remote origin -TaggedVersion $script:taggedVersion `
                -ListReleases $listThenMerge -ListTags $gh.ListTags

            $plan.OrphanTag | Should -Not -Contain $created
        }

        It 'stops at a failure other than 404, names the item, and finishes on a rerun' {
            $gh = script:New-FakeGitHub
            $victim = $gh.DeletableReleases[5]
            [void]$gh.Fail500.Add($victim)

            { script:Invoke-CleanupAgainst $gh | Out-Null } | Should -Throw "*$victim*"
            @($gh.Releases.tag_name) | Should -Contain $victim

            { script:Invoke-CleanupAgainst $gh | Out-Null } | Should -Not -Throw
            @($gh.Releases.tag_name | Where-Object { $gh.DeletableReleases -contains $_ }) | Should -BeNullOrEmpty
            @($gh.Tags | Where-Object { ($gh.DeletableReleases + $gh.DeletableOrphans) -contains $_ }) | Should -BeNullOrEmpty
        }

        It 'deletes nothing when no v tags were read' {
            $gh = script:New-FakeGitHub

            { script:Invoke-CleanupAgainst $gh -TaggedVersion @() | Out-Null } | Should -Throw '*No v tags*'

            $gh.Deleted.Count | Should -Be 0
        }
    }

    Context 'the delete loop in on-release.yml before the snapshot' {
        It 'leaves deletable releases and tags behind against the same fake' {
            $gh = script:New-FakeGitHub

            # The loop as on-release.yml ran it: delete while paging, never look at tags without a release.
            $page = 1
            do {
                $list = @(& $gh.ListReleases $script:repository $page)
                foreach ($release in $list) {
                    if (Test-DeletablePrerelease -ReleaseRef $release.tag_name -Prerelease $release.prerelease -TaggedVersion $script:taggedVersion) {
                        & $gh.DeleteRelease $release.url
                        & $gh.DeleteTag $script:repository $release.tag_name
                    }
                }
                $page += 1
            } while ($list.Count -gt 0)

            $leftReleases = @($gh.Releases.tag_name | Where-Object { $gh.DeletableReleases -contains $_ })
            $leftOrphans = @($gh.Tags | Where-Object { $gh.DeletableOrphans -contains $_ })
            $leftReleases.Count | Should -BeGreaterThan 0
            $leftOrphans.Count | Should -Be $gh.DeletableOrphans.Count
        }
    }
}

Describe 'Write-PrereleaseClassification' {
    It 'appends tagged-release=<expected> for <ref> to the output file' -ForEach @(
        @{ Ref = 'dms-pre-8.1.0-beta.0.1'; Expected = 'true' }
        @{ Ref = 'dms-pre-8.1.0-beta.0.1.3'; Expected = 'false' }
    ) {
        $outputPath = Join-Path $script:root "output-$([guid]::NewGuid().ToString('N')).txt"
        Set-Content -LiteralPath $outputPath -Value 'PRE_EXISTING=kept'

        & $script:entryScript -ReleaseRef $Ref -Remote $script:remote -OutputPath $outputPath | Out-Null

        Get-Content -LiteralPath $outputPath | Should -Be @('PRE_EXISTING=kept', "tagged-release=$Expected")
    }

    It 'echoes the decision so it can be read out of the job log' {
        $written = & $script:entryScript -ReleaseRef 'cs-pre-8.1.0-beta.0.1.3' -Remote $script:remote -OutputPath ''

        $written | Should -Contain 'tagged-release=false'
    }
}

Describe 'Prerelease classification workflow wiring' {
    BeforeAll {
        $workflows = Join-Path $PSScriptRoot '../../../.github/workflows'
        $script:prerelease = Get-Content (Join-Path $workflows 'on-prerelease.yml') -Raw
        $script:release = Get-Content (Join-Path $workflows 'on-release.yml') -Raw
        $script:dmsPullRequest = Get-Content (Join-Path $workflows 'on-dms-pullrequest.yml') -Raw
        function script:Get-Job([string]$Workflow, [string]$Name) {
            [regex]::Match($Workflow, "(?ms)^  ${Name}:.*?(?=^  \S|\z)").Value
        }
        $script:classify = script:Get-Job $script:prerelease 'classify-release'
    }

    It 'classifies a DMS or Configuration Service prerelease in a job of its own' {
        $script:classify | Should -Not -BeNullOrEmpty
        $script:classify | Should -Match "if: \`$\{\{ startsWith\(github\.event\.release\.tag_name, 'dms-'\) \|\| startsWith\(github\.event\.release\.tag_name, 'cs-'\) \}\}"
        $script:classify | Should -Match 'tagged-release: \$\{\{ steps\.classify\.outputs\.tagged-release \}\}'
        $script:classify | Should -Match 'uses: actions/checkout@[0-9a-f]{40} # v'
    }

    It 'runs the classifier in pwsh with no expression interpolated into the script body' {
        $step = [regex]::Match($script:classify, '(?ms)      - name: Classify the release.*?(?=\r?\n\r?\n|\z)').Value

        $step | Should -Match '(?m)^        id: classify$'
        $step | Should -Match 'shell: pwsh'
        $step | Should -Match 'eng/ci/Write-PrereleaseClassification\.ps1 -ReleaseRef \$env:REF'
        $step | Should -Not -Match '\$\{\{'
    }

    It 'gates <job> on the classification rather than on the word alpha' -ForEach @(
        @{ Job = 'attach-dms-artifacts-to-release'; Prefix = 'dms-' }
        @{ Job = 'attach-dms-host-assembly-manifest'; Prefix = 'dms-' }
        @{ Job = 'attach-cs-artifacts-to-release'; Prefix = 'cs-' }
    ) {
        $text = script:Get-Job $script:prerelease $Job

        $text | Should -Match '(?m)^      - classify-release$'
        $text | Should -Match "if: \`$\{\{ startsWith\(github\.event\.release\.tag_name, '$Prefix'\) && needs\.classify-release\.outputs\.tagged-release == 'true' \}\}"
        $text | Should -Not -Match 'alpha'
    }

    It 'hands the classification to <job>, which picks the image tags from it' -ForEach @(
        @{ Job = 'docker-publish-dms' }
        @{ Job = 'docker-publish-cs' }
    ) {
        $text = script:Get-Job $script:prerelease $Job

        $text | Should -Match '(?m)^      - classify-release$'
        $text | Should -Match 'TAGGED_RELEASE: \$\{\{ needs\.classify-release\.outputs\.tagged-release \}\}'
    }

    It 'leaves no decision in the prerelease workflow keyed on the word alpha' {
        $script:prerelease | Should -Not -Match "contains\(github\.event\.release\.tag_name, 'alpha'\)"
        $script:prerelease | Should -Not -Match '=~ "alpha"'
    }

    It 'deletes ordinary main-build prereleases at a final release by the same rule' {
        $cleanup = script:Get-Job $script:release 'delete-pre-releases'
        $step = [regex]::Match($cleanup, '(?ms)      - name: Delete other pre-releases and their tags.*?(?=\r?\n\r?\n|\z)').Value

        $step | Should -Not -BeNullOrEmpty
        $step | Should -Match 'shell: pwsh'
        $step | Should -Match "Import-Module \./eng/ci/release-classification\.psm1"
        $step | Should -Match '\$taggedVersion = @\(Get-ReleaseTagVersion -Remote origin\)'
        # The decision and the order (read everything, then delete) are the module's, which the cases
        # above test; the workflow only asks, and asks for each deletion to reach the log.
        $step | Should -Match '(?m)^\s+Invoke-PrereleaseCleanup -Repository \$env:GITHUB_REPOSITORY -Remote origin -TaggedVersion \$taggedVersion -InformationAction Continue\s*$'
        $step | Should -Not -Match 'Invoke-RestMethod|Test-DeletablePrerelease|\$page|\$_\.prerelease|-pre-\*-alpha\*'
    }

    It 'gives the cleanup step the token only through env and no expression in the script' {
        $cleanup = script:Get-Job $script:release 'delete-pre-releases'
        $step = [regex]::Match($cleanup, '(?ms)      - name: Delete other pre-releases and their tags.*?(?=\r?\n\r?\n|\z)').Value

        $step | Should -Match '(?ms)        env:\r?\n          GITHUB_TOKEN: \$\{\{ secrets\.GITHUB_TOKEN \}\}\r?\n        run: \|'
        $runBody = $step.Substring($step.IndexOf('run: |'))
        $runBody | Should -Not -Match '\$\{\{'
        $runBody | Should -Not -Match '\$token|GITHUB_TOKEN'
    }

    It 'runs these tests in the DMS pull request Pester lane' {
        $script:dmsPullRequest | Should -Match '"eng/ci/tests/PrereleaseClassification\.Tests\.ps1"'
    }
}
