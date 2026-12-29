# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7.2

# A benchmark comparison builds the committed harness directory inside a worktree of the approved
# reference commit. The solution build cannot notice when the harness starts to need code that the
# reference lacks, so this builds that overlay with the real git and dotnet. Like the comparison
# itself, it takes the harness from HEAD: uncommitted harness changes are not tested.

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '../BenchmarkComparison.psm1') -Force
}

AfterAll {
    Remove-Module BenchmarkComparison -Force -ErrorAction SilentlyContinue
}

Describe 'The harness overlay on the approved reference' {
    BeforeAll {
        $script:SourceRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
        $script:Worktree = Join-Path $TestDrive 'reference'
        $script:BuildLog = Join-Path $TestDrive 'build.log'
    }

    AfterAll {
        InModuleScope BenchmarkComparison -Parameters @{ SourceRoot = $script:SourceRoot; Worktree = $script:Worktree } {
            if (Test-Path -LiteralPath $Worktree) {
                Remove-BenchmarkWorktree -SourceRoot $SourceRoot -Path $Worktree
            }
        }
    }

    It 'Given the committed harness, it builds' {
        $exitCode = InModuleScope BenchmarkComparison -Parameters @{ SourceRoot = $script:SourceRoot; Worktree = $script:Worktree; BuildLog = $script:BuildLog } {
            $reference = (Read-BenchmarkProfile -Path (Join-Path $SourceRoot $script:ProfilePath)).Profile.approvedReferenceCommit
            # CI checks out one commit only.
            if ((Invoke-BenchmarkGit -Repository $SourceRoot -ArgumentList @('cat-file', '-e', "$reference^{commit}")).ExitCode -ne 0) {
                $fetch = Invoke-BenchmarkGit -Repository $SourceRoot -ArgumentList @('fetch', '--no-tags', '--depth', '1', 'origin', $reference)
                if ($fetch.ExitCode -ne 0) {
                    throw "Fetching the approved reference $reference failed: $($fetch.Error -join ' ')"
                }
            }
            $add = Invoke-BenchmarkGit -Repository $SourceRoot -ArgumentList @('worktree', 'add', '--detach', $Worktree, $reference)
            if ($add.ExitCode -ne 0) {
                throw "Creating the worktree of $reference failed: $($add.Error -join ' ')"
            }
            Copy-HarnessOverlay -Worktree $Worktree -Commit (Resolve-BenchmarkCommit -Repository $SourceRoot -Commit 'HEAD')
            Assert-BenchmarkCleanOverlay -Worktree $Worktree

            # The reference pins the package versions of its day. An advisory published since then
            # says nothing about whether the harness still compiles, so it must not fail this test.
            Invoke-BenchmarkDotnet -LogPath $BuildLog -Environment @{ NuGetAudit = 'false' } `
                -ArgumentList @('build', (Join-Path $Worktree $script:HarnessProject), '-c', 'Release')
        }

        $errors = @(Get-Content -LiteralPath $script:BuildLog | Where-Object { $_ -match '\berror\b' } | Select-Object -Unique -First 10)
        $exitCode | Should -Be 0 -Because "the comparison must build its approved reference: $($errors -join [Environment]::NewLine)"
    }
}
