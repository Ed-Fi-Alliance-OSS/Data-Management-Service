# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# DMS-1019: the benchmark comparison wrapper's exit contract and orchestration, with every
# external effect (git, docker, dotnet, the overlay copy, the collector, host facts, the host
# lock and the clock) mocked. No database, Docker or Windows host is needed.

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '../BenchmarkComparison.psm1') -Force

    $script:Reference = 'df7e23425beef2de46fa98b3b5b48578cb2d3692'
    $script:Other = 'c' * 40
    $script:Harness = 'd' * 40
    $script:Digest = 'sha256:77f585114c32fbca283dc835b0596f4e52b51b4c6662d7810b2f4084f60a1873'
    $script:ProfileFile = Join-Path $PSScriptRoot '../../../src/dms/tests/EdFi.DataManagementService.Performance.Harness/Configuration/benchmark-profile.json'
    $script:Write = 'student-put-collection-update'
    $script:Read = 'traditional-offset-deep/25'
    $script:Metrics = @('host-cpu-percent', 'host-available-mb', 'db-cpu-percent', 'db-memory-percent', 'db-block-io-bytes')
    $script:SavedPg = $env:ConnectionStrings__DatabaseConnection
    $script:SavedMssql = $env:ConnectionStrings__MssqlAdmin
    $env:ConnectionStrings__DatabaseConnection = 'Host=elsewhere;Port=1;Username=u;Password=p;Database=d'
    $env:ConnectionStrings__MssqlAdmin = 'Server=elsewhere,1;User Id=sa;Password=p'

    # Returns the exit code, or with -Outcome the whole { ExitCode; InvocationDirectory } object.
    function script:Invoke-Comparison {
        param([hashtable] $Parameters = @{}, [switch] $Outcome)
        $arguments = @{
            BaselineCommit   = $script:Reference
            Provider         = 'postgresql'
            ResultsDirectory = $script:Results
            WorktreeRoot     = $script:WorktreeRoot
            SourceRoot       = $script:SourceRoot
            Pairs            = 2
            Purpose          = 'Calibration'
        }
        foreach ($key in $Parameters.Keys) { $arguments[$key] = $Parameters[$key] }
        $result = Invoke-BenchmarkComparison @arguments
        return $Outcome ? $result : $result.ExitCode
    }

    function script:Get-SideCall {
        return @($script:DotnetCalls | Where-Object { $_.Arguments -match 'BenchmarkSideRun' })
    }

    function script:Get-RunPlan {
        $plan = Get-ChildItem -Path $script:Results -Recurse -Filter 'run-plan.json' | Select-Object -First 1
        return Get-Content -Raw -LiteralPath $plan.FullName | ConvertFrom-Json
    }

    function script:New-HostFact {
        return [ordered]@{
            osFamily = 'Windows'; architecture = 'x64'; osBuild = '10.0.26300'; powerPlan = 'High performance'
            acPowerOnline = $true; dockerVersion = '29.0.0'; dockerVmCpus = 8; dockerVmMemoryBytes = 16000000000
            databaseCpuLimit = [decimal]8; databaseMemoryLimitBytes = 16000000000; storageMountType = 'volume'
            competingHarnessProcess = $false; otherProviderContainerRunning = $false
        }
    }

    function script:New-Sample {
        param([DateTime] $Stamp, [string[]] $Metric = $script:Metrics)
        return @($Metric | ForEach-Object { [pscustomobject]@{ TimestampUtc = $Stamp; Phase = 'side'; Metric = $_ } })
    }
}

AfterAll {
    $env:ConnectionStrings__DatabaseConnection = $script:SavedPg
    $env:ConnectionStrings__MssqlAdmin = $script:SavedMssql
    Remove-Module BenchmarkComparison -Force -ErrorAction SilentlyContinue
}

Describe 'Invoke-BenchmarkComparison' {
    BeforeEach {
        $script:SourceRoot = Join-Path $TestDrive "source-$([guid]::NewGuid().ToString('N'))"
        $script:Results = Join-Path $TestDrive "results-$([guid]::NewGuid().ToString('N'))"
        $script:WorktreeRoot = Join-Path $TestDrive "worktrees-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $script:SourceRoot | Out-Null

        $script:BenchmarkProfile = Get-Content -Raw -LiteralPath $script:ProfileFile | ConvertFrom-Json
        # The cases start from the profile as it stood before qualification (provisional 10%
        # thresholds, no factors, no fingerprints) and set what each one needs, so they don't
        # depend on the calibrated values the committed profile carries.
        $script:BenchmarkProfile.profileVersion = '0.3.0'
        # The orchestration cases run a few mocked pairs; the pair floor has its own cases,
        # which set the calibrated count back.
        $script:BenchmarkProfile.comparison.pairs = 1
        foreach ($profileProvider in 'postgresql', 'mssql') {
            $thresholds = $script:BenchmarkProfile.comparison.p50Thresholds.$profileProvider
            foreach ($profileScenario in @($thresholds.PSObject.Properties.Name)) { $thresholds.$profileScenario = 0.10 }
            $factors = $script:BenchmarkProfile.detection.injectionFactors.$profileProvider
            foreach ($profileScenario in @($factors.PSObject.Properties.Name)) { $factors.$profileScenario = $null }
            $script:BenchmarkProfile.environment.qualifiedEnvironments.$profileProvider = $null
        }
        $script:Clock = [DateTime]::new(2026, 11, 23, 12, 0, 0, [DateTimeKind]::Utc)
        $script:DotnetCalls = [Collections.Generic.List[object]]::new()
        $script:DirtySource = $false
        $script:PreFloor = @()
        $script:BuildExit = 0
        $script:SideExits = @{}
        $script:ReportExit = 0
        $script:WriteComparisonJson = $true
        $script:ComparisonResult = 'acceptable'
        $script:ComparisonExit = 0
        $script:ImageDigest = $script:Digest
        $script:StorageExecExit = 0
        $script:AddedWorktrees = [Collections.Generic.List[string]]::new()
        $script:RemovedWorktrees = [Collections.Generic.List[string]]::new()
        $script:WorktreeRemoveExit = 0
        $script:CollectorReady = $true
        $script:SampleCalls = 0
        $script:SideExitAt = $null
        $script:StopCalls = [Collections.Generic.List[object]]::new()

        Mock -ModuleName BenchmarkComparison Write-Host { }
        # The stream stands in for the lock file; a disposed one reports CanRead false.
        $script:Lock = $null
        Mock -ModuleName BenchmarkComparison Open-BenchmarkHostLock { $script:Lock = [IO.MemoryStream]::new(); $script:Lock }
        # The source profile hashes to 'a' * 64, a worktree's checked-out copy to 'b' * 64.
        Mock -ModuleName BenchmarkComparison Read-BenchmarkProfile {
            $sha = $Path.StartsWith($script:SourceRoot) ? 'a' * 64 : 'b' * 64
            [pscustomobject]@{ Profile = $script:BenchmarkProfile; Sha256 = $sha }
        }
        Mock -ModuleName BenchmarkComparison Get-BenchmarkUtcNow { $script:Clock }
        Mock -ModuleName BenchmarkComparison Wait-BenchmarkDelay { $script:Clock = $script:Clock.AddSeconds($Seconds) }
        Mock -ModuleName BenchmarkComparison Copy-HarnessOverlay { }
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkGit {
            $result = { param($ExitCode, $Output) [pscustomobject]@{ ExitCode = $ExitCode; Output = @($Output); Error = @() } }
            switch ($ArgumentList[0]) {
                'status' {
                    if ($Repository -eq $script:SourceRoot) {
                        return & $result 0 ($script:DirtySource ? @(' M src/dms/tests/EdFi.DataManagementService.Performance.Harness/Edited.cs') : @())
                    }
                    # A worktree: dirty only inside the overlay.
                    return & $result 0 @(' M src/dms/tests/EdFi.DataManagementService.Performance.Harness/Results/X.cs')
                }
                'rev-parse' {
                    if ($ArgumentList[1] -eq 'HEAD') {
                        $commit = @($script:Reference, $script:Other) | Where-Object { $Repository.EndsWith($_.Substring(0, 12)) }
                        return & $result 0 $commit
                    }
                    $name = $ArgumentList[2] -replace '\^\{commit\}$', ''
                    if ($name -eq 'HEAD') { return & $result 0 $script:Harness }
                    if ($name -match '^[0-9a-f]{40}$') { return & $result 0 $name }
                    return & $result 128 "fatal: bad revision '$name'"
                }
                'merge-base' { return & $result ($ArgumentList[3] -in $script:PreFloor ? 1 : 0) @() }
                'worktree' {
                    if ($ArgumentList[1] -eq 'remove') {
                        $script:RemovedWorktrees.Add($ArgumentList[3])
                        return & $result $script:WorktreeRemoveExit @()
                    }
                    $script:AddedWorktrees.Add($ArgumentList[3])
                    New-Item -ItemType Directory -Force -Path $ArgumentList[3] | Out-Null
                    return & $result 0 @()
                }
            }
            return & $result 0 @()
        }
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkDocker {
            if ($ArgumentList[0] -eq 'exec') {
                return [pscustomobject]@{ ExitCode = $script:StorageExecExit; Output = @('/var/lib/postgresql/data/pg_wal') }
            }
            $format = $ArgumentList[-1]
            $output = switch -Wildcard ($format) {
                '{{.Config.Image}}' { 'postgres:18.6-alpine' }
                '{{.Image}}' { 'sha256:' + ('e' * 64) }
                '{{index .RepoDigests 0}}' { "postgres@$($script:ImageDigest)" }
                '{{json .NetworkSettings.Ports}}' { '{"5432/tcp":[{"HostIp":"0.0.0.0","HostPort":"5432"}],"1433/tcp":[{"HostIp":"127.0.0.1","HostPort":"1433"}]}' }
                default { '' }
            }
            [pscustomobject]@{ ExitCode = 0; Output = @($output) }
        }
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkDotnet {
            $call = [pscustomobject]@{ Arguments = $ArgumentList -join ' '; Environment = $Environment ? $Environment.Clone() : @{}; LogPath = $LogPath; Clock = $script:Clock }
            $script:DotnetCalls.Add($call)
            if ($ArgumentList[0] -eq 'build') { return $script:BuildExit }
            if ($call.Arguments -match 'BenchmarkSideRun') {
                $script:SideExitAt = $script:Clock
                $index = @($script:DotnetCalls | Where-Object { $_.Arguments -match 'BenchmarkSideRun' }).Count
                return $script:SideExits.ContainsKey($index) ? $script:SideExits[$index] : 0
            }
            if ($script:WriteComparisonJson) {
                $directory = $Environment['PERF_BENCHMARK_DIR']
                [IO.File]::WriteAllText((Join-Path $directory 'comparison.json'), (@{ result = $script:ComparisonResult; exitCode = $script:ComparisonExit } | ConvertTo-Json))
                [IO.File]::WriteAllText((Join-Path $directory 'comparison.md'), "# Benchmark comparison`n")
            }
            return $script:ReportExit
        }
        Mock -ModuleName BenchmarkComparison Start-BenchmarkCollector { [pscustomobject]@{ SideDirectory = $SideDirectory } }
        Mock -ModuleName BenchmarkComparison Wait-BenchmarkCollectorReady { $script:CollectorReady }
        Mock -ModuleName BenchmarkComparison Set-BenchmarkCollectorPhase { }
        Mock -ModuleName BenchmarkComparison Get-BenchmarkCollectorSample {
            $script:SampleCalls++
            New-Sample -Stamp $script:Clock.AddSeconds(1)
        }
        Mock -ModuleName BenchmarkComparison Stop-BenchmarkCollector {
            $script:StopCalls.Add([pscustomobject]@{ SampleCalls = $script:SampleCalls; Clock = $script:Clock })
        }
        Mock -ModuleName BenchmarkComparison Get-BenchmarkHostFact { New-HostFact }
        Mock -ModuleName BenchmarkComparison Get-BenchmarkCompetitionFact {
            [ordered]@{ competingHarnessProcess = $false; otherProviderContainerRunning = $false }
        }
    }

    Context 'Setup failures return 1 and run no side' {
        It 'Given the host lock is held' {
            Mock -ModuleName BenchmarkComparison Open-BenchmarkHostLock { throw 'Another benchmark run holds the host lock.' }

            $result = Invoke-Comparison -Outcome
            $result.ExitCode | Should -Be 1
            # No directory of its own, so the entry script leaves its transcript where it is.
            $result.InvocationDirectory | Should -BeNullOrEmpty
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given a dirty harness source' {
            $script:DirtySource = $true

            Invoke-Comparison | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given a commit that does not resolve to 40-hex' {
            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = 'no-such-branch' } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given an unapproved baseline' {
            Invoke-Comparison @{ Purpose = 'Candidate'; BaselineCommit = $script:Other; CandidateCommit = $script:Other } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given a pre-floor commit' {
            $script:PreFloor = @($script:Other)

            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given an -InjectSlowdown entry with <Name>' -ForEach @(
            @{ Name = 'a misspelled scenario id'; Injection = 'student-put-colection-update=1.2' }
            @{ Name = 'an empty scenario id'; Injection = '=1.2' }
            @{ Name = 'a scenario id in the wrong case'; Injection = 'Student-Put-Collection-Update=1.2' }
        ) {
            $result = Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other; InjectSlowdown = $Injection } -Outcome

            $result.ExitCode | Should -Be 1
            $result.InvocationDirectory | Should -BeNullOrEmpty
            $script:DotnetCalls | Should -BeNullOrEmpty
            Should -Invoke -ModuleName BenchmarkComparison Write-Host -ParameterFilter { "$Object" -match 'unknown scenario' }
        }

        It 'Given a build failure' {
            $script:BuildExit = 1

            Invoke-Comparison | Should -Be 1
            Get-SideCall | Should -BeNullOrEmpty
            @($script:DotnetCalls).Count | Should -Be 1
        }

        It 'Given a digest mismatch' {
            $script:ImageDigest = 'sha256:' + ('f' * 64)

            Invoke-Comparison | Should -Be 1
            Get-SideCall | Should -BeNullOrEmpty
        }

        It 'Given the container''s storage paths cannot be read' {
            $script:StorageExecExit = 1

            Invoke-Comparison | Should -Be 1
            Get-SideCall | Should -BeNullOrEmpty
        }

        It 'Given a missing connection-string template' {
            $saved = $env:ConnectionStrings__DatabaseConnection
            $env:ConnectionStrings__DatabaseConnection = ''
            try {
                Invoke-Comparison | Should -Be 1
            }
            finally {
                $env:ConnectionStrings__DatabaseConnection = $saved
            }
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given an existing non-empty invocation directory' {
            $existing = Join-Path $script:Results "postgresql-Calibration-20261123T120000Z-$($script:Reference.Substring(0, 8))"
            New-Item -ItemType Directory -Force -Path $existing | Out-Null
            Set-Content -LiteralPath (Join-Path $existing 'run-plan.json') -Value '{}'

            Invoke-Comparison | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }
    }

    Context 'Purpose rules' {
        It 'Given <Purpose> with a candidate other than the approved reference' -ForEach @(
            @{ Purpose = 'Calibration' }, @{ Purpose = 'Sizing' }, @{ Purpose = 'Repeatability' },
            @{ Purpose = 'Detection' }, @{ Purpose = 'BoundaryProbe' }
        ) {
            Invoke-Comparison @{ Purpose = $Purpose; CandidateCommit = $script:Other; Pairs = 5; InjectSlowdown = $Purpose -eq 'Sizing' ? "$script:Write=0.2" : '' } |
                Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given <Purpose> with injection' -ForEach @(@{ Purpose = 'Calibration' }, @{ Purpose = 'Repeatability' }) {
            Invoke-Comparison @{ Purpose = $Purpose; Pairs = 5; InjectSlowdown = "$script:Write=0.2" } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given <Purpose> with -Pairs 4' -ForEach @(@{ Purpose = 'Repeatability' }, @{ Purpose = 'Detection' }) {
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Write = 0.3
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Read = 0.25

            Invoke-Comparison @{ Purpose = $Purpose; Pairs = 4 } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given <Purpose> with fewer pairs than the thresholds are calibrated for (Smoke <Smoke>)' -ForEach @(
            @{ Purpose = 'Candidate'; Smoke = $false }
            @{ Purpose = 'Calibration'; Smoke = $false }
            @{ Purpose = 'Sizing'; Smoke = $false }
            @{ Purpose = 'BoundaryProbe'; Smoke = $false }
            @{ Purpose = 'Detection'; Smoke = $true }
        ) {
            # One same-build PostgreSQL pair measured +11.08% on the write against a 5% threshold
            # calibrated for the median of five.
            $script:BenchmarkProfile.comparison.pairs = 5
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Write = 0.3
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Read = 0.25
            $parameters = @{ Purpose = $Purpose; Pairs = 4; Smoke = $Smoke }
            if ($Purpose -eq 'Candidate') { $parameters.CandidateCommit = $script:Other }
            if ($Purpose -eq 'Sizing') { $parameters.InjectSlowdown = "$script:Write=0.2" }

            $outcome = Invoke-Comparison $parameters -Outcome

            $outcome.ExitCode | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given a smoke <Purpose> with one pair, it rehearses' -ForEach @(@{ Purpose = 'Candidate' }, @{ Purpose = 'Calibration' }) {
            $script:BenchmarkProfile.comparison.pairs = 5
            $parameters = @{ Purpose = $Purpose; Pairs = 1; Smoke = $true }
            if ($Purpose -eq 'Candidate') { $parameters.CandidateCommit = $script:Other }

            Invoke-Comparison $parameters | Should -Be 0
        }

        It 'Given Candidate with the calibrated pair count' {
            $script:BenchmarkProfile.comparison.pairs = 5

            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other; Pairs = 5 } | Should -Be 0
        }

        It 'Given Sizing without -InjectSlowdown' {
            Invoke-Comparison @{ Purpose = 'Sizing' } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given Detection with null factors in the profile' {
            Invoke-Comparison @{ Purpose = 'Detection'; Pairs = 5 } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given <Purpose> with a hand-supplied -InjectSlowdown' -ForEach @(@{ Purpose = 'Detection' }, @{ Purpose = 'BoundaryProbe' }) {
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Write = 0.3
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Read = 0.25

            Invoke-Comparison @{ Purpose = $Purpose; Pairs = 5; InjectSlowdown = "$script:Write=0.3" } | Should -Be 1
            $script:DotnetCalls | Should -BeNullOrEmpty
        }

        It 'Given Detection, the factors come from the frozen profile and reach candidate sides only' {
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Write = 0.3
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Read = 0.25

            Invoke-Comparison @{ Purpose = 'Detection'; Pairs = 5 } | Should -Be 0

            $plan = Get-RunPlan
            $plan.injection.$script:Write | Should -Be 0.3
            $plan.injection.$script:Read | Should -Be 0.25
            $candidate = @(Get-SideCall | Where-Object { $_.Environment['PERF_BENCHMARK_ROLE'] -eq 'candidate' })
            $candidate.Count | Should -Be 5
            $candidate | ForEach-Object { $_.Environment['PERF_INJECT_SLOWDOWN'] | Should -Be "$script:Write=0.3;$script:Read=0.25" }
        }

        It 'Given BoundaryProbe, factor x threshold / target is recorded' {
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Write = 0.3
            $script:BenchmarkProfile.detection.injectionFactors.postgresql.$script:Read = 0.25

            Invoke-Comparison @{ Purpose = 'BoundaryProbe'; Pairs = 2 } | Should -Be 0

            $plan = Get-RunPlan
            # 0.3 x 0.10 / 0.20 and 0.25 x 0.10 / 0.20
            $plan.injection.$script:Write | Should -Be 0.15
            $plan.injection.$script:Read | Should -Be 0.125
        }

        It 'Given a smoke Detection, the smokeWorkload factors drive both scenarios' {
            Invoke-Comparison @{ Purpose = 'Detection'; Pairs = 5; Smoke = $true } | Should -Be 0

            $plan = Get-RunPlan
            $plan.smoke | Should -BeTrue
            $plan.injection.$script:Write | Should -Be 1.0
            $plan.injection.$script:Read | Should -Be 1.0
            Get-SideCall | ForEach-Object { $_.Environment['PERF_BENCHMARK_WORKLOAD'] | Should -Be 'smokeWorkload' }
        }
    }

    Context 'The run' {
        It 'Given three pairs, the plan alternates and injection reaches candidate sides only' {
            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other; Pairs = 3; InjectSlowdown = "$script:Write=0.4" } |
                Should -Be 0

            $plan = Get-RunPlan
            @($plan.order | ForEach-Object { "$($_.pair)$($_.role[0])$($_.position)" }) |
                Should -Be @('1b1', '1c2', '2c1', '2b2', '3b1', '3c2')
            $plan.runId | Should -Match '^run-[0-9a-f]{32}$'
            $plan.harnessCommit | Should -Be $script:Harness
            # The hash of the bytes the sides load: the baseline worktree's checked-out profile.
            $plan.profileSha256 | Should -Be ('b' * 64)
            Should -Invoke -ModuleName BenchmarkComparison Read-BenchmarkProfile -ParameterFilter {
                $Path -like "$script:WorktreeRoot*$($script:Reference.Substring(0, 12))*"
            }
            Should -Invoke -ModuleName BenchmarkComparison Copy-HarnessOverlay -Times 2 -Exactly -ParameterFilter {
                $Commit -eq $script:Harness
            }

            $sides = Get-SideCall
            @($sides | ForEach-Object { "$($_.Environment['PERF_BENCHMARK_PAIR'])$($_.Environment['PERF_BENCHMARK_ROLE'][0])" }) |
                Should -Be @('1b', '1c', '2c', '2b', '3b', '3c')
            foreach ($side in $sides) {
                $candidate = $side.Environment['PERF_BENCHMARK_ROLE'] -eq 'candidate'
                $side.Environment['PERF_INJECT_SLOWDOWN'] | Should -Be ($candidate ? "$script:Write=0.4" : '')
                $side.Environment['PERF_BENCHMARK_RUN_ID'] | Should -Be $plan.runId
                $side.Arguments | Should -Match ([regex]::Escape(($candidate ? $script:Other : $script:Reference).Substring(0, 12)))
                $side.Environment['ConnectionStrings__DatabaseConnection'] -split ';' | Should -Contain 'host=localhost'
                $side.Environment['ConnectionStrings__DatabaseConnection'] -split ';' | Should -Contain 'port=5432'
            }
            @($script:DotnetCalls | Where-Object { $_.Arguments -like 'build*' }).Count | Should -Be 2
        }

        It 'Given relative -ResultsDirectory and -WorktreeRoot under a location other than the process directory, both resolve against that location' {
            # Set-Location never moves the process directory, which [IO.File] and git -C use, so
            # a relative path used to reach the run-plan write unresolved and fail after the builds.
            $location = New-Item -ItemType Directory -Path (Join-Path $TestDrive "location-$([guid]::NewGuid().ToString('N'))")
            Push-Location -LiteralPath $location.FullName
            try {
                # As PowerShell spells it (TEMP may be an 8.3 path).
                $script:Location = $PWD.ProviderPath
                [Environment]::CurrentDirectory | Should -Not -Be $script:Location
                $result = Invoke-Comparison -Outcome @{ ResultsDirectory = 'relative-results'; WorktreeRoot = 'relative-worktrees' }
            }
            finally {
                Pop-Location
            }

            $result.ExitCode | Should -Be 0
            $result.InvocationDirectory | Should -BeLike (Join-Path -Path $script:Location -ChildPath 'relative-results' -AdditionalChildPath '*')
            Join-Path $result.InvocationDirectory 'run-plan.json' | Should -Exist
            $script:AddedWorktrees.Count | Should -Be 1
            Split-Path $script:AddedWorktrees[0] -Parent | Should -Be (Join-Path -Path $script:Location -ChildPath 'relative-worktrees')
            Split-Path $script:AddedWorktrees[0] -Leaf | Should -Match "^[0-9a-f]{8}-$($script:Reference.Substring(0, 12))$"
        }

        It 'Given two runs of two commits, each run creates its own worktrees and removes them at the end' {
            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other } | Should -Be 0
            $first = @($script:AddedWorktrees)
            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other } | Should -Be 0

            $first.Count | Should -Be 2
            $script:AddedWorktrees.Count | Should -Be 4
            @($script:AddedWorktrees | Sort-Object -Unique).Count | Should -Be 4
            $script:RemovedWorktrees | Should -Be $script:AddedWorktrees
        }

        It 'Given two runs of the same commits, each keeps its own build logs, named by run id and commit' {
            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other } | Should -Be 0
            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other } | Should -Be 0

            $logs = @($script:DotnetCalls | Where-Object { $_.Arguments -like 'build*' } | ForEach-Object { $_.LogPath })
            $logs.Count | Should -Be 4
            @($logs | Sort-Object -Unique).Count | Should -Be 4
            $logs | ForEach-Object { Split-Path $_ -Parent | Should -Be $script:Results }
            $expected = foreach ($plan in Get-ChildItem -Path $script:Results -Recurse -Filter 'run-plan.json') {
                $runId = (Get-Content -Raw -LiteralPath $plan.FullName | ConvertFrom-Json).runId
                foreach ($commit in $script:Reference, $script:Other) {
                    "build-$($runId.Substring(4, 8))-$($commit.Substring(0, 12)).log"
                }
            }
            @($logs | ForEach-Object { Split-Path $_ -Leaf } | Sort-Object) | Should -Be @($expected | Sort-Object)
        }

        It 'Given <Name>, the host lock is released' -ForEach @(
            @{ Name = 'a successful run'; Break = {}; Expected = 0 }
            @{ Name = 'a setup failure after the lock'; Break = { $script:DirtySource = $true }; Expected = 1 }
            @{ Name = 'a failed side'; Break = { $script:SideExits = @{ 1 = 1 }; $script:ComparisonResult = 'invalid'; $script:ComparisonExit = 2 }; Expected = 2 }
        ) {
            . $Break

            Invoke-Comparison | Should -Be $Expected
            $script:Lock | Should -Not -BeNullOrEmpty
            $script:Lock.CanRead | Should -BeFalse
        }

        It 'Given setup fails after creating the worktrees (<Name>), it removes them' -ForEach @(
            @{ Name = 'a digest mismatch'; Break = { $script:ImageDigest = 'sha256:' + ('f' * 64) } }
            @{ Name = 'unreadable storage paths'; Break = { $script:StorageExecExit = 1 } }
            @{ Name = 'a failed build'; Break = { $script:BuildExit = 1 } }
        ) {
            . $Break

            Invoke-Comparison @{ Purpose = 'Candidate'; CandidateCommit = $script:Other } | Should -Be 1
            $script:AddedWorktrees.Count | Should -BeGreaterThan 0
            $script:RemovedWorktrees | Should -Be $script:AddedWorktrees
        }

        It 'Given a failed side, the worktrees are still removed after the comparison' {
            $script:SideExits = @{ 1 = 1 }
            $script:ComparisonResult = 'invalid'
            $script:ComparisonExit = 2

            Invoke-Comparison | Should -Be 2
            $script:RemovedWorktrees | Should -Be $script:AddedWorktrees
        }

        It 'Given a worktree that cannot be removed, the outcome stands and the command to remove it is printed' {
            $script:WorktreeRemoveExit = 1

            Invoke-Comparison | Should -Be 0
            Should -Invoke -ModuleName BenchmarkComparison Write-Host -ParameterFilter { "$Object" -like '*git worktree remove --force*' }
        }

        It 'Given a side process that fails, the loop stops and the comparison still decides (2)' {
            $script:SideExits = @{ 2 = 1 }
            $script:ComparisonResult = 'invalid'
            $script:ComparisonExit = 2

            Invoke-Comparison @{ Pairs = 3 } | Should -Be 2
            @(Get-SideCall).Count | Should -Be 2
            $script:DotnetCalls[-1].Arguments | Should -Match 'Given_BenchmarkComparisonRun'
        }

        It 'Given the final side process fails after writing its evidence, its environment.json records the exit code' {
            # Two pairs run 1b, 1c, 2c, 2b: the fourth side is the last one, so no later side
            # goes missing and only the recorded exit code lets the comparison see the failure.
            $script:SideExits = @{ 4 = 1 }

            Invoke-Comparison | Out-Null
            @(Get-SideCall).Count | Should -Be 4

            $recorded = @{}
            foreach ($file in Get-ChildItem -Path $script:Results -Recurse -Filter 'environment.json') {
                $environment = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json
                $recorded["$($environment.pair)$($environment.role[0])"] = $environment.sideExitCode
            }
            $recorded['2b'] | Should -Be 1
            foreach ($side in @('1b', '1c', '2c')) { $recorded[$side] | Should -Be 0 }
        }

        It 'Given the comparison step fails' {
            $script:ReportExit = 1

            Invoke-Comparison | Should -Be 1
        }

        It 'Given comparison.json is missing' {
            $script:WriteComparisonJson = $false

            Invoke-Comparison | Should -Be 1
        }

        It 'Given a valid comparison with a suspected regression' {
            $script:ComparisonResult = 'suspected-regression'

            $result = Invoke-Comparison -Outcome
            @($result).Count | Should -Be 1
            $result.ExitCode | Should -Be 0
            $result.ExitCode | Should -BeOfType [int]
            $plan = Get-ChildItem -Path $script:Results -Recurse -Filter 'run-plan.json'
            $result.InvocationDirectory | Should -Be $plan.DirectoryName
        }

        It 'Given an invalid comparison' {
            $script:ComparisonResult = 'invalid'
            $script:ComparisonExit = 2

            Invoke-Comparison | Should -Be 2
        }

        It 'Given the collector never becomes ready, the side fails and the run returns 2' {
            $script:CollectorReady = $false
            $script:ComparisonResult = 'invalid'
            $script:ComparisonExit = 2

            Invoke-Comparison | Should -Be 2
            Get-SideCall | Should -BeNullOrEmpty
            $script:StopCalls.Count | Should -Be 1
            $script:DotnetCalls[-1].Arguments | Should -Match 'Given_BenchmarkComparisonRun'
        }

        It 'Given a retry after a partial failure, it gets its own directory and run id and leaves the first untouched' {
            $script:SideExits = @{ 1 = 1 }
            Invoke-Comparison | Should -Be 0
            $first = Get-ChildItem -LiteralPath $script:Results -Directory
            $firstFiles = @{}
            Get-ChildItem -LiteralPath $first.FullName -Recurse -File |
                ForEach-Object { $firstFiles[$_.FullName] = (Get-FileHash -LiteralPath $_.FullName).Hash }
            $firstRunId = (Get-Content -Raw (Join-Path $first.FullName 'run-plan.json') | ConvertFrom-Json).runId

            $script:SideExits = @{}
            $script:DotnetCalls.Clear()
            Invoke-Comparison | Should -Be 0

            $second = Get-ChildItem -LiteralPath $script:Results -Directory | Where-Object FullName -NE $first.FullName
            @($second).Count | Should -Be 1
            (Get-Content -Raw (Join-Path $second.FullName 'run-plan.json') | ConvertFrom-Json).runId | Should -Not -Be $firstRunId
            $script:DotnetCalls[-1].Environment['PERF_BENCHMARK_DIR'] | Should -Be $second.FullName
            Get-SideCall | ForEach-Object { $_.Environment['PERF_RESULTS_DIR'] | Should -BeLike "$($second.FullName)*" }
            foreach ($file in $firstFiles.Keys) {
                (Get-FileHash -LiteralPath $file).Hash | Should -Be $firstFiles[$file]
            }
            @(Get-ChildItem -LiteralPath $first.FullName -Recurse -File).Count | Should -Be $firstFiles.Count
        }

        It 'Given the side writes environment.json with its phases' {
            Invoke-Comparison @{ Pairs = 1 } | Should -Be 0

            $environment = Get-ChildItem -LiteralPath $script:Results -Recurse -Filter 'environment.json' | Select-Object -First 1 |
                ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName | ConvertFrom-Json }
            $environment.schemaVersion | Should -Be 'benchmark-environment 1.0.0'
            @($environment.phases.name) | Should -Be @('settle', 'idle', 'side')
            $environment.trailingSampleTimeout | Should -BeFalse
            $environment.storageMountType | Should -Be 'volume'
        }

        It 'Given <Fact> turns true only while a side runs, that side records it' -ForEach @(
            @{ Fact = 'competingHarnessProcess' }
            @{ Fact = 'otherProviderContainerRunning' }
        ) {
            # Pair 1's baseline runs first, so the first competition check is its check after
            # the side exits; the host facts are read once per side, before it.
            $script:AppearingFact = $Fact
            $script:HostFactCalls = 0
            $script:CompetitionCalls = 0
            Mock -ModuleName BenchmarkComparison Get-BenchmarkHostFact {
                $script:HostFactCalls++
                New-HostFact
            }
            Mock -ModuleName BenchmarkComparison Get-BenchmarkCompetitionFact {
                $script:CompetitionCalls++
                $facts = [ordered]@{ competingHarnessProcess = $false; otherProviderContainerRunning = $false }
                if ($script:CompetitionCalls -eq 1) { $facts[$script:AppearingFact] = $true }
                $facts
            }

            Invoke-Comparison @{ Pairs = 1 } | Should -Be 0

            $script:HostFactCalls | Should -Be 2
            $script:CompetitionCalls | Should -Be 2
            $recorded = @{}
            foreach ($file in Get-ChildItem -Path $script:Results -Recurse -Filter 'environment.json') {
                $environment = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json
                $recorded[$environment.role] = $environment
            }
            $recorded['baseline'].$Fact | Should -BeTrue
            $recorded['candidate'].$Fact | Should -BeFalse
            # The other facts keep their pre-side values.
            $recorded['baseline'].storageMountType | Should -Be 'volume'
        }

        It 'Given a host probe whose answer is discarded fails after the side, the side still passes and the run goes on' {
            # Only the two competition facts are read again after a side, so a failure in any
            # other probe (here the battery query, inside the full host-fact refresh) after the
            # collector stops must never reach it.
            $script:CollectorRunning = $false
            Mock -ModuleName BenchmarkComparison Start-BenchmarkCollector {
                $script:CollectorRunning = $true
                [pscustomobject]@{ SideDirectory = $SideDirectory }
            }
            Mock -ModuleName BenchmarkComparison Stop-BenchmarkCollector { $script:CollectorRunning = $false }
            Mock -ModuleName BenchmarkComparison Get-BenchmarkHostFact {
                if (-not $script:CollectorRunning) { throw 'The Win32_Battery query failed.' }
                New-HostFact
            }

            Invoke-Comparison @{ Pairs = 1 } | Should -Be 0

            @(Get-SideCall).Count | Should -Be 2
            $files = @(Get-ChildItem -Path $script:Results -Recurse -Filter 'environment.json')
            $files.Count | Should -Be 2
            foreach ($file in $files) {
                $environment = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json
                @($environment.phases.name) | Should -Be @('settle', 'idle', 'side')
                $environment.sideExitCode | Should -Be 0
            }
        }

        It 'Given the post-side competition check cannot answer, the side fails without an exit code and the run stops' {
            Mock -ModuleName BenchmarkComparison Get-BenchmarkCompetitionFact { throw 'docker ps failed with exit code 1.' }

            Invoke-Comparison @{ Pairs = 1 } | Out-Null

            @(Get-SideCall).Count | Should -Be 1
            $environment = Get-ChildItem -Path $script:Results -Recurse -Filter 'environment.json' | Select-Object -First 1 |
                ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName | ConvertFrom-Json }
            $environment.sideExitCode | Should -BeNullOrEmpty
            $environment.phases | Should -BeNullOrEmpty
        }

        It 'Given any caller environment, every side clears PERF_ALLOW_DIRTY_PREFIXES and PERF_ALLOW_CI' {
            # '' removes the variable for the side process, so a value left in the operator's
            # shell cannot widen the side's dirty-path guard.
            Invoke-Comparison | Should -Be 0

            $sides = @(Get-SideCall)
            $sides.Count | Should -Be 4
            foreach ($side in $sides) {
                foreach ($name in 'PERF_ALLOW_DIRTY_PREFIXES', 'PERF_ALLOW_CI') {
                    $side.Environment.ContainsKey($name) | Should -BeTrue -Because "$name must be set for the side"
                    $side.Environment[$name] | Should -BeExactly ''
                }
            }
        }
    }

    Context 'Provider and purpose spelling' {
        # The report accepts only the canonical tokens, so the plan must never carry the
        # spelling the run was invoked with.
        It 'Given -Provider <Provider> -Purpose <Purpose>, the run uses <Expected>' -ForEach @(
            @{ Provider = 'pgsql'; Purpose = 'Calibration'; Expected = 'postgresql Calibration' }
            @{ Provider = 'PostgreSQL'; Purpose = 'calibration'; Expected = 'postgresql Calibration' }
            @{ Provider = 'PGSQL'; Purpose = 'CALIBRATION'; Expected = 'postgresql Calibration' }
        ) {
            Invoke-Comparison @{ Provider = $Provider; Purpose = $Purpose } | Should -Be 0

            $plan = Get-RunPlan
            "$($plan.provider) $($plan.purpose)" | Should -BeExactly $Expected
            (Get-ChildItem -LiteralPath $script:Results -Directory).Name | Should -BeLikeExactly 'postgresql-Calibration-*'
        }

        It 'Given the entry script, its Provider and Purpose accept exactly what the module accepts' {
            $script = Get-Command (Join-Path $PSScriptRoot '../invoke-benchmark-comparison.ps1')
            $module = Get-Command Invoke-BenchmarkComparison
            $accepted = { param($command, $name) @($command.Parameters[$name].Attributes | Where-Object { $_ -is [ValidateSet] }).ValidValues }
            foreach ($name in 'Provider', 'Purpose') {
                & $accepted $script $name | Should -Be (& $accepted $module $name)
            }
            & $accepted $script 'Provider' | Should -Contain 'pgsql'
        }
    }

    Context 'Trailing samples' {
        It 'Given the side exits before the next collector sample, the collector stops only once every metric has one' {
            Mock -ModuleName BenchmarkComparison Get-BenchmarkCollectorSample {
                $script:SampleCalls++
                # Host samples arrive right after the exit; Docker's only on the third poll.
                $late = $script:SampleCalls -ge 3 ? $script:Metrics : @('host-cpu-percent', 'host-available-mb')
                @(New-Sample -Stamp $script:SideExitAt.AddSeconds(-1)) + @(New-Sample -Stamp $script:SideExitAt.AddSeconds(0.2) -Metric $late)
            }

            Invoke-Comparison @{ Pairs = 1; Purpose = 'Calibration' } | Out-Null

            # Pair 1 baseline first: its three polls, then the stop.
            $script:StopCalls[0].SampleCalls | Should -Be 3
            $script:StopCalls.Count | Should -Be 2
        }

        It 'Given a trailing sample never arrives, the collector stops at the 10 s bound and the timeout is recorded' {
            Mock -ModuleName BenchmarkComparison Get-BenchmarkCollectorSample {
                $script:SampleCalls++
                @(New-Sample -Stamp $script:SideExitAt.AddSeconds(-1)) +
                @(New-Sample -Stamp $script:SideExitAt.AddSeconds(0.2) -Metric @('host-cpu-percent', 'host-available-mb'))
            }

            Invoke-Comparison @{ Pairs = 1; Purpose = 'Calibration' } | Out-Null

            $script:StopCalls.Count | Should -Be 2
            $waited = ($script:StopCalls[0].Clock - $script:DotnetCalls.Where({ $_.Arguments -match 'BenchmarkSideRun' })[0].Clock).TotalSeconds
            $waited | Should -BeGreaterOrEqual 10
            $waited | Should -BeLessThan 11
            $environment = Get-ChildItem -LiteralPath $script:Results -Recurse -Filter 'environment.json' |
                Where-Object FullName -Match 'baseline' | ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName | ConvertFrom-Json }
            $environment.trailingSampleTimeout | Should -BeTrue
            @($environment.missingTrailingMetrics) | Should -Be @('db-cpu-percent', 'db-memory-percent', 'db-block-io-bytes')
        }
    }
}

Describe 'invoke-benchmark-comparison.ps1' {
    # The committed entry script runs in a child pwsh beside a stub module, so only its own
    # transcript handling is under test.
    BeforeEach {
        $script:Entry = Join-Path $TestDrive "entry-$([guid]::NewGuid().ToString('N'))"
        $script:EntryResults = Join-Path $TestDrive "results-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $script:Entry | Out-Null
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../invoke-benchmark-comparison.ps1') -Destination $script:Entry
    }

    It 'Given another comparison holds the host lock and writes its plan meanwhile, the rejected transcript stays out of its directory' {
        # The stub is the rejected invocation: while it fails setup, the lock holder writes its
        # run plan, after this invocation's transcript started.
        Set-Content -LiteralPath (Join-Path $script:Entry 'BenchmarkComparison.psm1') -Value @'
function Invoke-BenchmarkComparison {
    param($ResultsDirectory)
    $other = New-Item -ItemType Directory -Force -Path (Join-Path $ResultsDirectory 'postgresql-Calibration-other')
    Set-Content -LiteralPath (Join-Path $other.FullName 'run-plan.json') -Value '{}'
    Write-Host 'Setup failed; no side ran: Another benchmark run holds the host lock.'
    [pscustomobject]@{ ExitCode = 1; InvocationDirectory = $null }
}
'@

        & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $script:Entry 'invoke-benchmark-comparison.ps1') `
            -BaselineCommit ('a' * 40) -Provider postgresql -ResultsDirectory $script:EntryResults | Out-Null

        $LASTEXITCODE | Should -Be 1
        Join-Path $script:EntryResults 'postgresql-Calibration-other/wrapper.log' | Should -Not -Exist
        $transcripts = @(Get-ChildItem -LiteralPath $script:EntryResults -Filter 'wrapper-*.log')
        $transcripts.Count | Should -Be 1
        $transcripts[0].Name | Should -Match '^wrapper-\d{8}T\d{6}Z-[0-9a-f]{8}\.log$'
        Get-Content -Raw -LiteralPath $transcripts[0].FullName | Should -Match 'holds the host lock'
    }

    It 'Given -Provider pgsql and a run that named its directory, the transcript becomes its wrapper.log' {
        Set-Content -LiteralPath (Join-Path $script:Entry 'BenchmarkComparison.psm1') -Value @'
function Invoke-BenchmarkComparison {
    param($ResultsDirectory, $Provider)
    $own = New-Item -ItemType Directory -Force -Path (Join-Path $ResultsDirectory 'postgresql-Calibration-own')
    Write-Host "Ran provider $Provider"
    [pscustomobject]@{ ExitCode = 2; InvocationDirectory = $own.FullName }
}
'@

        & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File (Join-Path $script:Entry 'invoke-benchmark-comparison.ps1') `
            -BaselineCommit ('a' * 40) -Provider pgsql -ResultsDirectory $script:EntryResults | Out-Null

        $LASTEXITCODE | Should -Be 2
        $log = Join-Path $script:EntryResults 'postgresql-Calibration-own/wrapper.log'
        $log | Should -Exist
        Get-Content -Raw -LiteralPath $log | Should -Match 'Ran provider pgsql'
        Get-ChildItem -LiteralPath $script:EntryResults -Filter 'wrapper-*.log' | Should -BeNullOrEmpty
    }
}

Describe 'Get-BenchmarkHostFact' {
    # Every external effect is mocked; the parsing, the filters and the fallbacks run.
    BeforeEach {
        $script:PowerScheme = 'Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)'
        $script:Batteries = @()
        $script:Processes = @()
        $script:OtherRunning = $false
        $script:HostConfigJson = '{"Memory":0,"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":""}'
        $script:VolumeInspectExit = 0
        $script:PsExit = 0

        Mock -ModuleName BenchmarkComparison Get-BenchmarkActivePowerScheme { $script:PowerScheme }
        Mock -ModuleName BenchmarkComparison Get-BenchmarkBattery { $script:Batteries }
        Mock -ModuleName BenchmarkComparison Get-BenchmarkProcess { $script:Processes }
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkDocker {
            $answer = { param($ExitCode, $Output) [pscustomobject]@{ ExitCode = $ExitCode; Output = @($Output) } }
            switch ($ArgumentList[0]) {
                'info' { return & $answer 0 '16 16768901120' }
                'version' { return & $answer 0 '29.0.0' }
                'ps' { return & $answer $script:PsExit ($script:OtherRunning ? 'dms-mssql-integration-2025' : @()) }
                'volume' { return & $answer $script:VolumeInspectExit ($script:VolumeInspectExit -eq 0 ? '{"Driver":"local","Options":null}' : @()) }
                'inspect' {
                    if ($ArgumentList[-1] -eq '{{json .Mounts}}') {
                        return & $answer 0 '[{"Type":"volume","Name":"pgdata","Destination":"/var/lib/postgresql/data"}]'
                    }
                    return & $answer 0 $script:HostConfigJson
                }
            }
            throw "Unexpected docker call: $ArgumentList"
        }

        function script:Get-TestHostFact {
            InModuleScope BenchmarkComparison {
                Get-BenchmarkHostFact -ContainerName 'dms-postgresql' -OtherContainerName 'dms-mssql-integration-2025' `
                    -StoragePath @('/var/lib/postgresql/data')
            }
        }
    }

    It 'Given a quiet host, it parses powercfg and docker info and falls back to the VM memory' {
        $facts = Get-TestHostFact

        $facts.powerPlan | Should -Be 'Balanced'
        $facts.acPowerOnline | Should -BeTrue
        $facts.dockerVmCpus | Should -Be 16
        $facts.dockerVmMemoryBytes | Should -Be 17179869184
        $facts.databaseMemoryLimitBytes | Should -Be 17179869184
        $facts.storageMountType | Should -Be 'volume'
        $facts.competingHarnessProcess | Should -BeFalse
        $facts.otherProviderContainerRunning | Should -BeFalse
    }

    It 'Given another process running the harness, it records a competing process' {
        $script:Processes = @([pscustomobject]@{ ProcessId = $PID + 1; CommandLine = 'dotnet test EdFi.DataManagementService.Performance.Harness.csproj' })

        (Get-TestHostFact).competingHarnessProcess | Should -BeTrue
    }

    It 'Given only this process mentions the harness, it records no competing process' {
        $script:Processes = @([pscustomobject]@{ ProcessId = $PID; CommandLine = 'pwsh invoke-benchmark-comparison.ps1 Performance.Harness' })

        (Get-TestHostFact).competingHarnessProcess | Should -BeFalse
    }

    It 'Given the other provider''s container running, it records it' {
        $script:OtherRunning = $true

        (Get-TestHostFact).otherProviderContainerRunning | Should -BeTrue
    }

    It 'Given batteries with status <Status>, AC power is <Expected>' -ForEach @(
        @{ Status = @(2); Expected = $true }
        @{ Status = @(1, 2); Expected = $true }
        @{ Status = @(3); Expected = $true }
        @{ Status = @(6); Expected = $true }
        @{ Status = @(7); Expected = $true }
        @{ Status = @(8); Expected = $true }
        @{ Status = @(9); Expected = $true }
        @{ Status = @(1, 6); Expected = $true }
        @{ Status = @(1); Expected = $false }
        @{ Status = @(4); Expected = $false }
        @{ Status = @(5); Expected = $false }
        @{ Status = @(11); Expected = $false }
    ) {
        $script:Batteries = @($Status | ForEach-Object { [pscustomobject]@{ BatteryStatus = $_ } })

        (Get-TestHostFact).acPowerOnline | Should -Be $Expected
    }

    It 'Given a container memory limit, it records that limit' {
        $script:HostConfigJson = '{"Memory":6442450944,"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":""}'

        (Get-TestHostFact).databaseMemoryLimitBytes | Should -Be 6442450944
    }

    It 'Given a volume docker cannot inspect, the storage is custom-volume' {
        $script:VolumeInspectExit = 1

        (Get-TestHostFact).storageMountType | Should -Be 'custom-volume'
    }

    It 'Given docker ps fails, it throws instead of recording the other container as stopped' {
        $script:PsExit = 1

        { Get-TestHostFact } | Should -Throw -ExpectedMessage "*docker ps failed*dms-mssql-integration-2025*"
    }
}

Describe 'Host CIM probes' {
    # A global function shadows the Get-CimInstance cmdlet inside the module, and it also exists
    # where the cmdlet does not (Linux CI). It fails the way a broken WMI query does: with a
    # non-terminating error and no rows, which an empty answer would read as "on AC power" or
    # "no competing process".
    BeforeAll {
        function global:Get-CimInstance {
            [CmdletBinding()]
            param([string] $ClassName)
            Write-Error "The CIM query for $ClassName failed."
        }
    }

    AfterAll {
        Remove-Item -Path Function:Get-CimInstance -ErrorAction Ignore
    }

    It 'Given the <Probe> query fails, it throws' -ForEach @(
        @{ Probe = 'Get-BenchmarkBattery'; Class = 'Win32_Battery' }
        @{ Probe = 'Get-BenchmarkProcess'; Class = 'Win32_Process' }
    ) {
        { InModuleScope BenchmarkComparison -Parameters @{ Probe = $Probe } { & $Probe } } |
            Should -Throw -ExpectedMessage "The CIM query for $Class failed."
    }
}

Describe 'Copy-HarnessOverlay' {
    # Real git in TestDrive: a repository whose harness directory is committed beside an
    # ignored file, and a worktree of it with a stale file in that directory.
    BeforeAll {
        function script:Invoke-TestGit {
            param([string] $Repository, [Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
            $output = git -C $Repository -c user.name=test -c user.email=test@example.invalid -c core.autocrlf=false -c commit.gpgsign=false @Arguments 2>&1
            if ($LASTEXITCODE -ne 0) { throw "git $Arguments failed: $output" }
        }
    }

    It 'Given an ignored file in the source and a stale file in the worktree, only the committed files arrive' {
        $prefix = 'src/dms/tests/EdFi.DataManagementService.Performance.Harness'
        $source = Join-Path $TestDrive "overlay-source-$([guid]::NewGuid().ToString('N'))"
        $harness = Join-Path $source $prefix
        New-Item -ItemType Directory -Force -Path $harness | Out-Null
        Invoke-TestGit $source init --quiet
        Set-Content -LiteralPath (Join-Path $source '.gitignore') -Value '*.user'
        Set-Content -LiteralPath (Join-Path $harness 'Committed.cs') -Value 'committed'
        Invoke-TestGit $source add --all
        Invoke-TestGit $source commit --quiet -m harness
        $commit = (git -C $source rev-parse HEAD).Trim()
        Set-Content -LiteralPath (Join-Path $harness 'X.csproj.user') -Value 'ignored'
        $worktree = Join-Path $TestDrive "overlay-wt-$([guid]::NewGuid().ToString('N'))"
        Invoke-TestGit $source worktree add --quiet --detach $worktree HEAD
        Set-Content -LiteralPath (Join-Path $worktree "$prefix/Stale.cs") -Value 'stale'

        InModuleScope BenchmarkComparison -Parameters @{ Worktree = $worktree; Commit = $commit } {
            Copy-HarnessOverlay -Worktree $Worktree -Commit $Commit
        }

        Join-Path $worktree "$prefix/Committed.cs" | Should -Exist
        Join-Path $worktree "$prefix/X.csproj.user" | Should -Not -Exist
        Join-Path $worktree "$prefix/Stale.cs" | Should -Not -Exist
    }

    It 'Given a commit git cannot check out, the failure names what git reported' {
        $prefix = 'src/dms/tests/EdFi.DataManagementService.Performance.Harness'
        $source = Join-Path $TestDrive "overlay-bad-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Force -Path (Join-Path $source $prefix) | Out-Null
        Invoke-TestGit $source init --quiet
        Set-Content -LiteralPath (Join-Path $source "$prefix/Committed.cs") -Value 'committed'
        Invoke-TestGit $source add --all
        Invoke-TestGit $source commit --quiet -m harness

        { InModuleScope BenchmarkComparison -Parameters @{ Worktree = $source } {
                Copy-HarnessOverlay -Worktree $Worktree -Commit ('0' * 40)
            } } | Should -Throw -ExpectedMessage "*harness overlay from $('0' * 40) failed: *$('0' * 40)*"
    }
}

Describe 'Git output with warnings on stderr' {
    # Real git in TestDrive. Git writes traces and warnings to stderr even when it succeeds, so
    # the clean-tree checks and the commit lookup must read standard output only.
    BeforeAll {
        $script:GitRepo = Join-Path $TestDrive "stderr-$([guid]::NewGuid().ToString('N'))"
        $harnessDirectory = Join-Path $script:GitRepo 'src/dms/tests/EdFi.DataManagementService.Performance.Harness'
        New-Item -ItemType Directory -Force -Path $harnessDirectory | Out-Null
        function script:Invoke-StderrGit {
            param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
            $output = git -C $script:GitRepo -c user.name=test -c user.email=test@example.invalid -c core.autocrlf=false -c commit.gpgsign=false @Arguments 2>&1
            if ($LASTEXITCODE -ne 0) { throw "git $Arguments failed: $output" }
        }
        Invoke-StderrGit init --quiet
        Set-Content -LiteralPath (Join-Path $harnessDirectory 'Committed.cs') -Value 'first'
        Invoke-StderrGit add --all
        Invoke-StderrGit commit --quiet -m first
        Set-Content -LiteralPath (Join-Path $harnessDirectory 'Committed.cs') -Value 'second'
        Invoke-StderrGit add --all
        Invoke-StderrGit commit --quiet -m second
        $script:GitHead = (git -C $script:GitRepo rev-parse HEAD).Trim()
        # One name for a branch and a lightweight tag on different commits: git resolves it to
        # the tag and warns that the name is ambiguous.
        Invoke-StderrGit branch amb HEAD~1
        Invoke-StderrGit update-ref refs/tags/amb HEAD
    }

    Context 'With GIT_TRACE set' {
        BeforeEach {
            $script:SavedTrace = $env:GIT_TRACE
            $env:GIT_TRACE = '1'
        }

        AfterEach {
            $env:GIT_TRACE = $script:SavedTrace
        }

        It 'Given a trace on stderr, the commit lookup still resolves HEAD' {
            InModuleScope BenchmarkComparison -Parameters @{ Repository = $script:GitRepo } {
                Resolve-BenchmarkCommit -Repository $Repository -Commit 'HEAD'
            } | Should -Be $script:GitHead
        }

        It 'Given a trace on stderr, <Check> still finds a clean repository clean' -ForEach @(
            @{ Check = 'Assert-BenchmarkCleanSource'; Parameter = 'SourceRoot' }
            @{ Check = 'Assert-BenchmarkCleanOverlay'; Parameter = 'Worktree' }
        ) {
            { InModuleScope BenchmarkComparison -Parameters @{ Check = $Check; Arguments = @{ $Parameter = $script:GitRepo } } {
                    & $Check @Arguments
                } } | Should -Not -Throw
        }
    }

    It 'Given an ambiguous refname, git warns on stderr and the commit still resolves' {
        $result = InModuleScope BenchmarkComparison -Parameters @{ Repository = $script:GitRepo } {
            Invoke-BenchmarkGit -Repository $Repository -ArgumentList @('rev-parse', '--verify', 'amb^{commit}')
        }
        $result.Error -join ' ' | Should -Match 'ambiguous'
        $result.Output | Should -Be @($script:GitHead)

        InModuleScope BenchmarkComparison -Parameters @{ Repository = $script:GitRepo } {
            Resolve-BenchmarkCommit -Repository $Repository -Commit 'amb'
        } | Should -Be $script:GitHead
    }
}

Describe 'Module error preference' {
    It 'Given a cmdlet fails inside the module, the module stops instead of continuing' {
        { InModuleScope BenchmarkComparison -Parameters @{ Path = (Join-Path $TestDrive 'missing-item') } {
                Remove-Item -LiteralPath $Path
                'continued'
            } } | Should -Throw -ExpectedMessage '*missing-item*'
    }

    It 'Given PSNativeCommandUseErrorActionPreference is on globally, a failing git still returns its exit code' {
        $saved = $global:PSNativeCommandUseErrorActionPreference
        $global:PSNativeCommandUseErrorActionPreference = $true
        try {
            $result = InModuleScope BenchmarkComparison -Parameters @{ Repository = $TestDrive } {
                Invoke-BenchmarkGit -Repository $Repository -ArgumentList @('rev-parse', '--verify', 'definitely-not-a-ref')
            }
        }
        finally {
            $global:PSNativeCommandUseErrorActionPreference = $saved
        }

        $result.ExitCode | Should -Not -Be 0
    }
}

Describe 'Required PowerShell version' {
    # Before 7.2, $ErrorActionPreference = 'Stop' also applies to a native command's stderr
    # redirected with 2>&1 (Invoke-BenchmarkGit, Invoke-BenchmarkDotnet), so the first warning
    # git or dotnet writes would end the run.
    It 'Given <File>, it requires PowerShell 7.2 or later' -ForEach @(
        @{ File = 'BenchmarkComparison.psm1' }
        @{ File = 'invoke-benchmark-comparison.ps1' }
    ) {
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot "../$File"), [ref]$null, [ref]$null)

        $ast.ScriptRequirements.RequiredPSVersion | Should -BeGreaterOrEqual ([version]'7.2')
    }
}

Describe 'Host lock in the other harness wrappers' {
    # Each wrapper runs in a child pwsh whose ProgramData points at a directory where this
    # process holds the lock file open (or, with -NoProgramData, with ProgramData removed and
    # the temp directory pointing at a directory where it holds the lock). The child clears the
    # connection-string variables, so a wrapper that skipped the lock would fail on those
    # instead, and stubs dotnet to record each call in a marker file.
    BeforeAll {
        $script:LockRoot = Join-Path $TestDrive 'programdata'
        New-Item -ItemType Directory -Force -Path (Join-Path $script:LockRoot 'EdFi') | Out-Null
        $script:HeldLock = [IO.File]::Open((Join-Path $script:LockRoot 'EdFi/dms-benchmark.lock'),
            [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Read, [IO.FileShare]::None)
        $script:TempRoot = Join-Path $TestDrive 'temp'
        New-Item -ItemType Directory -Force -Path $script:TempRoot | Out-Null
        $script:DotnetMarker = Join-Path $TestDrive 'dotnet-called'

        function script:Get-LockEnvironment([switch] $NoProgramData, [string] $TempRoot = $script:TempRoot) {
            return $NoProgramData `
                ? "Remove-Item Env:ProgramData -ErrorAction Ignore; `$env:TMPDIR = '$TempRoot'; `$env:TMP = '$TempRoot'; `$env:TEMP = '$TempRoot'; " `
                : "`$env:ProgramData = '$script:LockRoot'; "
        }

        function script:Invoke-Wrapper([string] $Name, [string] $Arguments, [switch] $NoProgramData) {
            $command = (Get-LockEnvironment -NoProgramData:$NoProgramData) +
            'Remove-Item Env:ConnectionStrings__DatabaseConnection, Env:ConnectionStrings__MssqlAdmin -ErrorAction Ignore; ' +
            "function dotnet { Add-Content -LiteralPath '$script:DotnetMarker' -Value (`$args -join ' '); `$global:LASTEXITCODE = 0 }; " +
            "& '$(Join-Path $PSScriptRoot "../$Name")' $Arguments"
            $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -Command $command 2>&1 | Out-String
            return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
        }
    }

    BeforeEach {
        Remove-Item -LiteralPath $script:DotnetMarker -ErrorAction Ignore
    }

    AfterAll {
        $script:HeldLock.Dispose()
    }

    It 'Given the lock is held, the paging-baseline wrapper fails before creating its worktree' {
        $worktree = Join-Path $TestDrive 'wt'

        $result = Invoke-Wrapper 'invoke-traditional-baseline.ps1' "-Provider postgresql -ResultsDirectory '$TestDrive' -WorktreePath '$worktree'"

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'holds the host lock'
        $worktree | Should -Not -Exist
    }

    It 'Given the lock is held, the final-gate wrapper fails' {
        $result = Invoke-Wrapper 'invoke-final-gate.ps1' "-Provider postgresql -ResultsDirectory '$TestDrive'"

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'holds the host lock'
    }

    It 'Given the lock is held, a report-only final gate fails before building' {
        $result = Invoke-Wrapper 'invoke-final-gate.ps1' "-ReportOnly -ReportDirectory '$(Join-Path $TestDrive 'report')'"

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'holds the host lock'
        $script:DotnetMarker | Should -Not -Exist
    }

    It 'Given the <Name> wrapper fails after taking a free lock, the same shell can take the lock again' -ForEach @(
        @{ Name = 'paging-baseline'; Script = 'invoke-traditional-baseline.ps1'; Arguments = "-Provider postgresql -ResultsDirectory '{0}' -WorktreePath '{0}/wt'" }
        @{ Name = 'final-gate'; Script = 'invoke-final-gate.ps1'; Arguments = "-Provider postgresql -ResultsDirectory '{0}'" }
    ) {
        # A free lock of its own, then the wrapper and a second open in one process: a lock the
        # wrapper leaked would still be held there, and a process exit would hide the leak.
        $root = Join-Path $TestDrive "free-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Force -Path $root | Out-Null
        $command = "`$env:ProgramData = '$root'; " +
        'Remove-Item Env:ConnectionStrings__DatabaseConnection, Env:ConnectionStrings__MssqlAdmin -ErrorAction Ignore; ' +
        "function dotnet { `$global:LASTEXITCODE = 0 }; " +
        "try { & '$(Join-Path $PSScriptRoot "../$Script")' $($Arguments -f $root) } catch { `"wrapper failed: `$_`" }; " +
        "Import-Module '$(Join-Path $PSScriptRoot '../BenchmarkComparison.psm1')' -Force; " +
        '$again = Open-BenchmarkHostLock; "lock taken again"; $again.Dispose()'
        $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -Command $command 2>&1 | Out-String

        # The wrapper got past the lock: it failed on a later precondition.
        $output | Should -Match 'wrapper failed: .*(must be set|dirty or untracked)'
        $output | Should -Match 'lock taken again'
        $output | Should -Not -Match 'holds the host lock'
    }

    Context 'Without ProgramData (Linux and macOS)' {
        It 'Given the lock in the temp directory is held, the final-gate wrapper fails on the lock' {
            $held = [IO.File]::Open((Join-Path $script:TempRoot 'dms-benchmark.lock'),
                [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Read, [IO.FileShare]::None)
            try {
                $result = Invoke-Wrapper 'invoke-final-gate.ps1' "-Provider postgresql -ResultsDirectory '$TestDrive'" -NoProgramData
            }
            finally {
                $held.Dispose()
            }

            $result.ExitCode | Should -Not -Be 0
            $result.Output | Should -Match 'holds the host lock'
            $result.Output | Should -Not -Match 'because it is null'
            $script:DotnetMarker | Should -Not -Exist
        }

        It 'Given the lock is free, it is opened directly in the temp directory' {
            $tempRoot = Join-Path $TestDrive 'free-temp'
            New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
            $command = (Get-LockEnvironment -NoProgramData -TempRoot $tempRoot) +
            "Import-Module '$(Join-Path $PSScriptRoot '../BenchmarkComparison.psm1')' -Force; " +
            '$lock = Open-BenchmarkHostLock; $lock.Name; $lock.Dispose()'
            $output = & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -Command $command 2>&1 | Out-String

            $LASTEXITCODE | Should -Be 0
            [IO.Path]::GetFullPath($output.Trim()) | Should -Be ([IO.Path]::GetFullPath((Join-Path $tempRoot 'dms-benchmark.lock')))
        }
    }
}

Describe 'Get-BenchmarkStorageMountType' {
    BeforeAll {
        # Shaped like `docker volume inspect --format '{{json .}}'`. A default volume reports
        # null options (Docker 29.9.3); the tmpfs options are those `docker volume create
        # --opt type=tmpfs --opt device=tmpfs --opt o=size=64m` records.
        function ConvertTo-TestVolume([string] $Driver = 'local', [string] $Options = 'null') {
            return "{""Driver"":""$Driver"",""Options"":$Options}" | ConvertFrom-Json
        }
        $script:TmpfsOptions = '{"device":"tmpfs","o":"size=64m","type":"tmpfs"}'
        $script:BindOptions = '{"device":"/mnt/host/pgdata","o":"bind","type":"none"}'
        $script:Defaults = @{ pgdata = (ConvertTo-TestVolume); wal = (ConvertTo-TestVolume); backup = (ConvertTo-TestVolume); mssql = (ConvertTo-TestVolume) }
    }

    It 'Given a named volume above the data path' {
        $mounts = '[{"Type":"volume","Name":"pgdata","Destination":"/var/lib/postgresql"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults -StoragePath '/var/lib/postgresql/18/docker' | Should -Be 'volume'
    }

    It 'Given a bind mount at the data path' {
        $mounts = '[{"Type":"bind","Destination":"/var/opt/mssql"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -StoragePath '/var/opt/mssql' | Should -Be 'bind'
    }

    It 'Given a tmpfs over the data path' {
        $tmpfs = '{"/var/lib/postgresql/data":""}' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts @() -Tmpfs $tmpfs -StoragePath '/var/lib/postgresql/data' | Should -Be 'tmpfs'
    }

    It 'Given no mount covering the data path' {
        $mounts = '[{"Type":"volume","Name":"backup","Destination":"/backups"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults -StoragePath '/var/opt/mssql' | Should -Be 'container'
    }

    It 'Given a bind mount at the data path with a named volume nested inside it' {
        $mounts = '[{"Type":"bind","Destination":"/pgdata"},{"Type":"volume","Name":"wal","Destination":"/pgdata/pg_wal"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults -StoragePath '/pgdata' | Should -Be 'mixed'
    }

    It 'Given only a named volume nested inside the data path' {
        $mounts = '[{"Type":"volume","Name":"wal","Destination":"/pgdata/pg_wal"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults -StoragePath '/pgdata' | Should -Be 'mixed'
    }

    It 'Given a tmpfs nested inside a volume-backed data path' {
        $mounts = '[{"Type":"volume","Name":"pgdata","Destination":"/var/lib/postgresql"}]' | ConvertFrom-Json
        $tmpfs = '{"/var/lib/postgresql/18/docker/pg_stat_tmp":""}' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $tmpfs -Volumes $script:Defaults -StoragePath '/var/lib/postgresql/18/docker' | Should -Be 'mixed'
    }

    It 'Given a named volume above the data path and another nested inside it' {
        $mounts = '[{"Type":"volume","Name":"mssql","Destination":"/var/opt/mssql"},{"Type":"volume","Name":"backup","Destination":"/var/opt/mssql/backup/"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults -StoragePath '/var/opt/mssql' | Should -Be 'volume'
    }

    It 'Given a sibling path that only shares the data path as a prefix' {
        $mounts = '[{"Type":"volume","Name":"mssql","Destination":"/var/opt/mssql"},{"Type":"bind","Destination":"/var/opt/mssql-extra"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults -StoragePath '/var/opt/mssql' | Should -Be 'volume'
    }

    It 'Given a volume at the data path backed by <Name>, it records <Expected>' -ForEach @(
        @{ Name = 'tmpfs driver options'; Driver = 'local'; Options = '{"device":"tmpfs","o":"size=64m","type":"tmpfs"}'; Expected = 'tmpfs' }
        @{ Name = 'a bind through driver options'; Driver = 'local'; Options = '{"device":"/mnt/host/pgdata","o":"bind","type":"none"}'; Expected = 'custom-volume' }
        @{ Name = 'another driver'; Driver = 'rexray'; Options = 'null'; Expected = 'custom-volume' }
        @{ Name = 'the local driver with empty options'; Driver = 'local'; Options = '{}'; Expected = 'volume' }
    ) {
        # The container's own mount record is identical for all of them (checked live).
        $mounts = '[{"Type":"volume","Name":"pgdata","Driver":"local","Destination":"/var/lib/postgresql"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes @{ pgdata = (ConvertTo-TestVolume $Driver $Options) } -StoragePath '/var/lib/postgresql/18/docker' |
            Should -Be $Expected
    }

    It 'Given a volume whose inspect is unavailable' {
        $mounts = '[{"Type":"volume","Name":"pgdata","Destination":"/var/lib/postgresql"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes @{} -StoragePath '/var/lib/postgresql/18/docker' | Should -Be 'custom-volume'
    }

    It 'Given a default volume with a tmpfs-backed volume nested inside the data path' {
        $mounts = '[{"Type":"volume","Name":"pgdata","Destination":"/var/lib/postgresql"},{"Type":"volume","Name":"wal","Destination":"/var/lib/postgresql/18/docker/pg_wal"}]' | ConvertFrom-Json
        $volumes = @{ pgdata = (ConvertTo-TestVolume); wal = (ConvertTo-TestVolume 'local' $script:TmpfsOptions) }
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $volumes -StoragePath '/var/lib/postgresql/18/docker' | Should -Be 'mixed'
    }

    It 'Given PostgreSQL''s WAL outside a volume-backed data directory on <Name>, it records <Expected>' -ForEach @(
        @{ Name = 'another default volume'; Mounts = '[{"Type":"volume","Name":"wal","Destination":"/pgwal"}]'; Tmpfs = $null; Expected = 'volume' }
        @{ Name = 'a tmpfs'; Mounts = '[]'; Tmpfs = '{"/pgwal":""}'; Expected = 'mixed' }
        @{ Name = 'a bind mount'; Mounts = '[{"Type":"bind","Destination":"/pgwal"}]'; Tmpfs = $null; Expected = 'mixed' }
        @{ Name = 'the container layer'; Mounts = '[]'; Tmpfs = $null; Expected = 'mixed' }
    ) {
        # POSTGRES_INITDB_WALDIR=/pgwal links pg_wal there (checked live on the pinned image).
        $mounts = @('[{"Type":"volume","Name":"pgdata","Destination":"/var/lib/postgresql"}]' | ConvertFrom-Json) + @($Mounts | ConvertFrom-Json)
        $type = Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs ($Tmpfs ? ($Tmpfs | ConvertFrom-Json) : $null) -Volumes $script:Defaults `
            -StoragePath '/var/lib/postgresql/18/docker', '/pgwal'
        $type | Should -Be $Expected
    }

    It 'Given SQL Server database files outside a volume-backed /var/opt/mssql on a tmpfs' {
        # MSSQL_DATA_DIR=/sqldata and MSSQL_LOG_DIR=/sqllog put new databases there (checked live).
        $mounts = '[{"Type":"volume","Name":"mssql","Destination":"/var/opt/mssql"}]' | ConvertFrom-Json
        $tmpfs = '{"/sqldata":"","/sqllog":""}' | ConvertFrom-Json
        $type = Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $tmpfs -Volumes $script:Defaults `
            -StoragePath '/var/opt/mssql', '/var/opt/mssql/data/master.mdf', '/sqldata/', '/sqldata/probe.mdf', '/sqllog/probe_log.ldf'
        $type | Should -Be 'mixed'
    }

    It 'Given SQL Server database files all inside a volume-backed /var/opt/mssql' {
        $mounts = '[{"Type":"volume","Name":"mssql","Destination":"/var/opt/mssql"}]' | ConvertFrom-Json
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $null -Volumes $script:Defaults `
            -StoragePath '/var/opt/mssql', '/var/opt/mssql/data/', '/var/opt/mssql/data/master.mdf', '/var/opt/mssql/data/mastlog.ldf' |
            Should -Be 'volume'
    }

    It 'Given generated layouts, it records one type exactly when every path the database stores files in has that backing' {
        # The oracle backs each probe path (every storage path and every mount destination
        # below one) by its deepest covering mount, independently of the helper's base-and-nested
        # rule: the helper must name a type exactly when all probes share it, else 'mixed'.
        # Half the cases also store files outside the data directory, as an external WAL does:
        # the server reports $dataPath/pg_wal, a link to /pgwal, so the paths reach the classifier
        # through Get-BenchmarkStoragePath's shared resolver, and the oracle backs the link's target.
        $dataPath = '/var/lib/postgresql/data'
        $places = @('/var/lib', '/var/lib/postgresql', $dataPath, "$dataPath/pg_wal", "$dataPath/pg_wal/archive",
            "$dataPath/base", "$dataPath-extra", '/backups', '/pgwal', '/pgwal/archive')
        $kinds = @(
            @{ Mount = 'volume'; Driver = 'local'; Options = 'null'; Backing = 'volume' }
            @{ Mount = 'volume'; Driver = 'local'; Options = $script:TmpfsOptions; Backing = 'tmpfs' }
            @{ Mount = 'volume'; Driver = 'local'; Options = $script:BindOptions; Backing = 'custom-volume' }
            @{ Mount = 'volume'; Driver = 'rexray'; Options = 'null'; Backing = 'custom-volume' }
            @{ Mount = 'volume'; Driver = $null; Backing = 'custom-volume' }
            @{ Mount = 'bind'; Backing = 'bind' }
            @{ Mount = 'tmpfs'; Backing = 'tmpfs' }
        )
        $script:PropertyRead = @()
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkDocker {
            if ($ArgumentList[1] -eq '-e') { return [pscustomobject]@{ ExitCode = 0; Output = $script:PropertyRead } }
            [pscustomobject]@{ ExitCode = 0; Output = @($ArgumentList | Select-Object -Skip 6 | ForEach-Object { $_.EndsWith('/pg_wal') ? '/pgwal' : $_ }) }
        }
        $random = [Random]::new(1019)
        for ($case = 0; $case -lt 400; $case++) {
            $count = $random.Next(1, 5)
            $chosen = @($places | Sort-Object { $random.Next() } | Select-Object -First $count)
            $mounts = [Collections.Generic.List[object]]::new()
            $tmpfs = [ordered]@{}
            $volumes = @{}
            $layout = [Collections.Generic.List[object]]::new()
            for ($index = 0; $index -lt $chosen.Count; $index++) {
                $kind = $kinds[$random.Next($kinds.Count)]
                $destination = $chosen[$index] + ($random.Next(2) -eq 0 ? '' : '/')
                if ($kind.Mount -eq 'tmpfs') {
                    $tmpfs[$destination] = ''
                }
                else {
                    $mounts.Add([pscustomobject]@{ Type = $kind.Mount; Name = "v$index"; Destination = $destination })
                    if ($kind.Mount -eq 'volume' -and $kind.Driver) {
                        $volumes["v$index"] = ConvertTo-TestVolume $kind.Driver $kind.Options
                    }
                }
                $layout.Add([pscustomobject]@{ Destination = $chosen[$index]; Backing = $kind.Backing })
            }

            $storage = $random.Next(2) -eq 0 ? @($dataPath) : @($dataPath, '/pgwal')
            $probes = @($storage) + @($layout | ForEach-Object Destination | Where-Object {
                    $destination = $_
                    @($storage | Where-Object { $destination.StartsWith("$_/") }).Count -gt 0
                })
            $backings = @($probes | ForEach-Object {
                    $probe = $_
                    $covering = @($layout | Where-Object { $probe -eq $_.Destination -or $probe.StartsWith("$($_.Destination)/") } |
                            Sort-Object { $_.Destination.Length } -Descending)
                    $covering.Count -gt 0 ? $covering[0].Backing : 'container'
                } | Sort-Object -Unique)
            $expected = $backings.Count -eq 1 ? $backings[0] : 'mixed'

            $described = (($layout | ForEach-Object { "$($_.Backing)@$($_.Destination)" }) -join ', ') + "; storage $($storage -join ', ')"
            $script:PropertyRead = $storage.Count -eq 1 ? @($dataPath) : @($dataPath, "$dataPath/pg_wal")
            $resolved = Get-BenchmarkStoragePath -ContainerName 'pg' -ConnectionString 'Host=x;Username=u;Password=p'
            $resolved | Should -Be $storage
            $type = Get-BenchmarkStorageMountType -Mounts $mounts.ToArray() -Tmpfs ($tmpfs.Count -gt 0 ? [pscustomobject]$tmpfs : $null) `
                -Volumes $volumes -StoragePath $resolved
            $type | Should -Be $expected -Because "layout $described"
        }
    }
}

Describe 'Get-BenchmarkStoragePath' {
    BeforeEach {
        # The read (docker exec -e <password variable> ...) returns ReadResult; the shared
        # resolver (docker exec <container> sh -c <loop> sh <paths...>) maps each raw path through
        # Links, like readlink -f, and answers with ResolveExit.
        $script:ExecCalls = [Collections.Generic.List[object]]::new()
        $script:ReadResult = [pscustomobject]@{ ExitCode = 0; Output = @() }
        $script:Links = @{}
        $script:ResolveExit = 0
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkDocker {
            $script:ExecCalls.Add([pscustomobject]@{ Arguments = $ArgumentList; PgPassword = $env:PGPASSWORD; SqlPassword = $env:SQLCMDPASSWORD })
            if ($ArgumentList[1] -eq '-e') {
                return $script:ReadResult
            }
            $targets = @($ArgumentList | Select-Object -Skip 6 | ForEach-Object { $script:Links.ContainsKey($_) ? $script:Links[$_] : $_ })
            [pscustomobject]@{ ExitCode = $script:ResolveExit; Output = $script:ResolveExit -eq 0 ? $targets : @() }
        }

        function script:Assert-Resolver($Call, [string] $Container, [string[]] $Raw) {
            $Call.Arguments[0..3] | Should -Be @('exec', $Container, 'sh', '-c')
            # readlink -f each path; one that does not exist as written takes the single entry in
            # its directory matching it ignoring case (SQL Server's msdb files), else exit 4.
            $Call.Arguments[4] | Should -Match 'readlink -f "\$p"\) \|\| exit 4.*grep -i -x -F.*= 1 \] \|\| exit 4.*\[ -e "\$r" \] \|\| exit 4'
            $Call.Arguments[5] | Should -Be 'sh'
            @($Call.Arguments | Select-Object -Skip 6) | Should -Be $Raw
        }
    }

    It 'Given PostgreSQL, it asks the server for its data directory and keeps the password off the command line' {
        # A server started with -D /alt/data, its WAL linked to /pgwal and one tablespace;
        # PGDATA is never read.
        $script:ReadResult = [pscustomobject]@{ ExitCode = 0; Output = @('/alt/data', '/alt/data/pg_wal', '/alt/data/pg_tblspc/16384', '') }
        $script:Links = @{ '/alt/data/pg_wal' = '/pgwal'; '/alt/data/pg_tblspc/16384' = '/tblspc' }
        $env:PGPASSWORD = 'unrelated'
        try {
            $paths = Get-BenchmarkStoragePath -ContainerName 'pg' -ConnectionString 'Host=x;Port=1;Username=bench;Password=S3cret#1;Database=d'
            $env:PGPASSWORD | Should -Be 'unrelated'
        }
        finally {
            $env:PGPASSWORD = $null
        }

        $paths | Should -Be @('/alt/data', '/pgwal', '/tblspc')
        $script:ExecCalls.Count | Should -Be 2
        $call = $script:ExecCalls[0]
        $call.PgPassword | Should -Be 'S3cret#1'
        $call.Arguments | Should -Not -Contain 'S3cret#1'
        # One script argument: sh -c <script> sh <user>, so the user arrives as $1.
        $call.Arguments.Count | Should -Be 9
        $call.Arguments[0..5] | Should -Be @('exec', '-e', 'PGPASSWORD', 'pg', 'sh', '-c')
        $call.Arguments[6] | Should -Match 'psql .*-U "\$1" .*SHOW data_directory.*pg_wal.*pg_tblspc'
        # The read lists raw paths only; resolving them is the shared step's job.
        $call.Arguments[6] | Should -Not -Match 'readlink'
        $call.Arguments[7..8] | Should -Be @('sh', 'bench')
        Assert-Resolver -Call $script:ExecCalls[1] -Container 'pg' -Raw @('/alt/data', '/alt/data/pg_wal', '/alt/data/pg_tblspc/16384')
        $script:ExecCalls[1].PgPassword | Should -Not -Be 'S3cret#1'
    }

    It 'Given SQL Server, it reads the file paths with the SQL login and resolves them with /var/opt/mssql' {
        $script:ReadResult = [pscustomobject]@{ ExitCode = 0; Output = @('/sqldata/', '/sqllog/', '/var/opt/mssql/data/master.mdf') }
        $env:SQLCMDPASSWORD = 'unrelated'
        try {
            $paths = Get-BenchmarkStoragePath -ContainerName 'sql' -Mssql `
                -ConnectionString 'Server=x,1;User Id=bench;Password=S3cret#1;TrustServerCertificate=true'
            $env:SQLCMDPASSWORD | Should -Be 'unrelated'
        }
        finally {
            $env:SQLCMDPASSWORD = $null
        }

        $paths | Should -Be @('/var/opt/mssql', '/sqldata/', '/sqllog/', '/var/opt/mssql/data/master.mdf')
        $script:ExecCalls.Count | Should -Be 2
        $call = $script:ExecCalls[0]
        $call.SqlPassword | Should -Be 'S3cret#1'
        $call.Arguments | Should -Not -Contain 'S3cret#1'
        ($call.Arguments -join ' ') | Should -Match '^exec -e SQLCMDPASSWORD sql /opt/mssql-tools18/bin/sqlcmd .*-U bench .*-w 65535 .*sys\.master_files'
        Assert-Resolver -Call $script:ExecCalls[1] -Container 'sql' -Raw @('/var/opt/mssql', '/sqldata/', '/sqllog/', '/var/opt/mssql/data/master.mdf')
        $script:ExecCalls[1].SqlPassword | Should -Not -Be 'S3cret#1'
    }

    It 'Given a SQL Server data file behind a symlink in the volume, the storage is classified by its target' {
        # MSSQL_DATA_DIR=/var/opt/mssql/fast, a link inside the volume to a tmpfs at /mnt/fast:
        # the server reports the link's path, which alone classifies as the volume.
        $script:ReadResult = [pscustomobject]@{ ExitCode = 0; Output = @('/var/opt/mssql/data/master.mdf', '/var/opt/mssql/fast/', '/var/opt/mssql/fast/edfi.mdf') }
        $script:Links = @{ '/var/opt/mssql/fast/' = '/mnt/fast'; '/var/opt/mssql/fast/edfi.mdf' = '/mnt/fast/edfi.mdf' }
        $mounts = '[{"Type":"volume","Name":"mssql","Destination":"/var/opt/mssql"}]' | ConvertFrom-Json
        $tmpfs = '{"/mnt/fast":""}' | ConvertFrom-Json
        $volumes = @{ mssql = ('{"Driver":"local","Options":null}' | ConvertFrom-Json) }
        $raw = @('/var/opt/mssql', '/var/opt/mssql/data/master.mdf', '/var/opt/mssql/fast/', '/var/opt/mssql/fast/edfi.mdf')
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $tmpfs -Volumes $volumes -StoragePath $raw | Should -Be 'volume'

        $paths = Get-BenchmarkStoragePath -ContainerName 'sql' -Mssql -ConnectionString 'Server=x;User Id=sa;Password=p'

        $paths | Should -Be @('/var/opt/mssql', '/var/opt/mssql/data/master.mdf', '/mnt/fast', '/mnt/fast/edfi.mdf')
        Get-BenchmarkStorageMountType -Mounts $mounts -Tmpfs $tmpfs -Volumes $volumes -StoragePath $paths | Should -Be 'mixed'
    }

    It 'Given <Name>, it throws' -ForEach @(
        @{ Name = 'a failed docker exec'; Result = [pscustomobject]@{ ExitCode = 3; Output = @() }; Mssql = $false; Connection = 'Host=x;Username=u;Password=p' }
        @{ Name = 'a failed read with a path printed'; Result = [pscustomobject]@{ ExitCode = 1; Output = @('/pgwal') }; Mssql = $false; Connection = 'Host=x;Username=u;Password=p' }
        @{ Name = 'no path in the output'; Result = [pscustomobject]@{ ExitCode = 0; Output = @('', 'Msg 18456') }; Mssql = $true; Connection = 'Server=x;User Id=sa;Password=p' }
        # sqlcmd's default 80-column wrapping: the first fragment alone would classify as the volume.
        @{ Name = 'a path wrapped across lines'; Result = [pscustomobject]@{ ExitCode = 0; Output = @('/var/opt/mssql/data/master.mdf', '/var/opt/mssql/data/a_rather_long_directory_name_for_the_be', 'nchmark_database_files/probe.mdf') }; Mssql = $true; Connection = 'Server=x;User Id=sa;Password=p' }
        @{ Name = 'a SQL Server connection string without a login'; Result = [pscustomobject]@{ ExitCode = 0; Output = @('/sqldata/') }; Mssql = $true; Connection = 'Server=x;Integrated Security=true' }
        @{ Name = 'a PostgreSQL connection string without a password'; Result = [pscustomobject]@{ ExitCode = 0; Output = @('/data') }; Mssql = $false; Connection = 'Host=x;Username=u' }
    ) {
        $script:ReadResult = $Result

        { Get-BenchmarkStoragePath -ContainerName 'db' -ConnectionString $Connection -Mssql:$Mssql } |
            Should -Throw '*stores its database files*'
        # A relative fragment never reaches the resolver, which would turn it into a real path.
        @($script:ExecCalls | Where-Object { $_.Arguments[1] -ne '-e' }).Count | Should -Be 0
    }

    It 'Given a path the resolver cannot resolve on <Provider>, it throws' -ForEach @(
        @{ Provider = 'PostgreSQL'; Mssql = $false; Connection = 'Host=x;Username=u;Password=p'; Output = @('/data', '/data/pg_wal') }
        @{ Provider = 'SQL Server'; Mssql = $true; Connection = 'Server=x;User Id=sa;Password=p'; Output = @('/var/opt/mssql/fast/edfi.mdf') }
    ) {
        # A dangling or missing link: the resolver exits 4.
        $script:ReadResult = [pscustomobject]@{ ExitCode = 0; Output = $Output }
        $script:ResolveExit = 4

        { Get-BenchmarkStoragePath -ContainerName 'db' -ConnectionString $Connection -Mssql:$Mssql } |
            Should -Throw '*every path must resolve*'
    }

    It 'Given a resolver that returns fewer paths than it was given, it throws' {
        $script:ReadResult = [pscustomobject]@{ ExitCode = 0; Output = @('/data', '/data/pg_wal') }
        Mock -ModuleName BenchmarkComparison Invoke-BenchmarkDocker {
            $ArgumentList[1] -eq '-e' ? $script:ReadResult : [pscustomobject]@{ ExitCode = 0; Output = @('/data') }
        }

        { Get-BenchmarkStoragePath -ContainerName 'db' -ConnectionString 'Host=x;Username=u;Password=p' } |
            Should -Throw '*every path must resolve*'
    }
}

Describe 'Get-BenchmarkDatabaseCpuLimit' {
    # Shaped like `docker inspect --format '{{json .HostConfig}}'` on an 8-CPU Docker VM.
    It 'Given <Name>, it records <Expected> CPUs' -ForEach @(
        @{ Name = 'an unrestricted container'; HostConfig = '{"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":""}'; Expected = 8 }
        @{ Name = '--cpus 2'; HostConfig = '{"NanoCpus":2000000000,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":""}'; Expected = 2 }
        @{ Name = 'a 50 ms quota per 100 ms pinned to one CPU'; HostConfig = '{"NanoCpus":0,"CpuQuota":50000,"CpuPeriod":100000,"CpusetCpus":"0"}'; Expected = 0.5 }
        @{ Name = 'a quota with the default period'; HostConfig = '{"NanoCpus":0,"CpuQuota":300000,"CpuPeriod":0,"CpusetCpus":""}'; Expected = 3 }
        @{ Name = '--cpuset-cpus 0-3,6'; HostConfig = '{"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":"0-3,6"}'; Expected = 5 }
        @{ Name = 'overlapping --cpuset-cpus 0-3,2-5'; HostConfig = '{"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":"0-3,2-5"}'; Expected = 6 }
    ) {
        $config = $HostConfig | ConvertFrom-Json
        Get-BenchmarkDatabaseCpuLimit -HostConfig $config -VmCpus 8 | Should -Be ([decimal]$Expected)
    }
}

Describe 'Get-BenchmarkDockerVmMemory' {
    It 'Given MemTotal <MemTotal>, it records <Expected>' -ForEach @(
        # The same 16 GB WSL2 allocation before and after a Docker restart (DMS-1019).
        @{ MemTotal = 16768901120; Expected = 17179869184 }
        @{ MemTotal = 16768909312; Expected = 17179869184 }
        @{ MemTotal = 12884901888; Expected = 12884901888 }
        @{ MemTotal = 8321499136; Expected = 8589934592 }
    ) {
        Get-BenchmarkDockerVmMemory -MemTotalBytes $MemTotal | Should -Be $Expected
    }

    It 'Given a 12 GB allocation against a 16 GB one, the recorded memory differs' {
        Get-BenchmarkDockerVmMemory -MemTotalBytes 12568901120 | Should -Not -Be (Get-BenchmarkDockerVmMemory -MemTotalBytes 16768901120)
    }
}

Describe 'Get-BenchmarkDatabaseCpuset' {
    It 'Given <CpusetCpus>, it records <Expected>' -ForEach @(
        @{ CpusetCpus = ''; Expected = '' }
        @{ CpusetCpus = '0-3'; Expected = '0,1,2,3' }
        @{ CpusetCpus = '3,2,1,0'; Expected = '0,1,2,3' }
        @{ CpusetCpus = '0-3,2-5'; Expected = '0,1,2,3,4,5' }
        @{ CpusetCpus = ' 10,8-9 '; Expected = '8,9,10' }
    ) {
        Get-BenchmarkDatabaseCpuset -CpusetCpus $CpusetCpus | Should -Be $Expected
    }

    It 'Given two pins of the same size on different CPUs, the limits match but the sets do not' {
        $first = '{"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":"0-3"}' | ConvertFrom-Json
        $second = '{"NanoCpus":0,"CpuQuota":0,"CpuPeriod":0,"CpusetCpus":"4-7"}' | ConvertFrom-Json

        Get-BenchmarkDatabaseCpuLimit -HostConfig $second -VmCpus 8 | Should -Be (Get-BenchmarkDatabaseCpuLimit -HostConfig $first -VmCpus 8)
        Get-BenchmarkDatabaseCpuset -CpusetCpus $second.CpusetCpus | Should -Not -Be (Get-BenchmarkDatabaseCpuset -CpusetCpus $first.CpusetCpus)
    }
}
