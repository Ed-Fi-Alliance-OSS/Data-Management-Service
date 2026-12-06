# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

Describe 'Weekend build failure notifications' {
    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot 'WorkflowText.psm1') -Force
        $script:formatter = Join-Path $PSScriptRoot '../Get-WeekendBuildFailureMessage.ps1'
        $workflow = Get-Content (Join-Path $PSScriptRoot '../../../.github/workflows/dms-weekend-build.yml') -Raw
        $script:notify = Get-WorkflowJobText -Workflow $workflow -Id 'notify-results'
        $script:run = @{ Branch = 'main'; RunNumber = 13; Attempt = 1; RunUrl = 'https://github.com/example/repo/actions/runs/42' }
    }

    BeforeEach {
        $names = @(
            'Build DMS with Visual Studio MSBuild', 'Build and Run Tests (keycloak)', 'Build and Run Tests (self-contained)',
            'Build and Start DMS, Download OpenAPI Specs', 'Validate Resources Spec', 'Validate Descriptors Spec',
            'Validate Discovery Spec', 'Notify Results'
        )
        $jobs = foreach ($name in $names) {
            @{ name = $name; conclusion = 'success'; steps = @(); html_url = "$($script:run.RunUrl)/job/$($names.IndexOf($name) + 1)" }
        }
        $jobs[-1].conclusion = $null # The notifier itself is still running.
    }

    It 'names the MSBuild failure, links the first failed step and counts only build jobs' {
        $jobs[0].conclusion = 'failure'
        $jobs[0].steps = @(
            @{ number = 3; name = 'Cache'; conclusion = 'success' }
            @{ number = 4; name = 'Build DMS solution with Visual Studio MSBuild'; conclusion = 'failure' }
            @{ number = 5; name = 'Cleanup'; conclusion = 'failure' }
        )
        $message = & $script:formatter @script:run -Jobs $jobs
        $lines = $message -split "`n"
        $lines[0] | Should -Be ':x: *DMS Weekend Build failed - Visual Studio MSBuild*'
        $lines[1] | Should -Be 'main | Run #13 | 6 of 7 jobs passed'
        $lines[2] | Should -Be "<$($jobs[0].html_url)#step:4:1|Build DMS solution with Visual Studio MSBuild>"
        $lines[-1] | Should -Be "<$($script:run.RunUrl)|View full run>"
        $message | Should -Match 'Passed: .*keycloak tests, self-contained tests'
    }

    It 'distinguishes a failed startup step from its three skipped validators' {
        $jobs[3].conclusion = 'failure'
        $jobs[3].steps = @(@{ number = 8; name = 'Start DMS Docker'; conclusion = 'failure' })
        foreach ($job in $jobs[4..6]) { $job.conclusion = 'skipped' }
        $message = & $script:formatter @script:run -Jobs $jobs
        $message | Should -Match '3 passed [|] 1 failed [|] 3 skipped'
        $message | Should -Match '#step:8:1\|Start DMS Docker>'
        $message | Should -Match 'Skipped \(OpenAPI specs unavailable\): Resources spec, Descriptors spec, Discovery spec'
    }

    It 'gives each failed matrix job its own link, including a job without step details' {
        $jobs[1].conclusion = 'failure'
        $jobs[1].steps = @(@{ number = 7; name = 'Run <E2E> & unit tests'; conclusion = 'failure' })
        $jobs[2].conclusion = 'timed_out'
        $message = & $script:formatter @script:run -Attempt 2 -Jobs $jobs[1, 2, 7]
        $lines = $message -split "`n"
        $lines[0] | Should -Be ':x: *DMS Weekend Build failed - 2 jobs*'
        $lines[1] | Should -Be 'main | Run #13, attempt 2 | 0 of 2 jobs passed'
        $lines[2] | Should -Be "<$($jobs[1].html_url)#step:7:1|keycloak tests - Run &lt;E2E&gt; &amp; unit tests>"
        $lines[3] | Should -Be "<$($jobs[2].html_url)|self-contained tests>"
    }

    It 'keeps the scheduled failure alert reachable when startup fails or job details are unavailable' {
        Get-WorkflowJobNeed $script:notify | Should -Contain 'build-and-start-dms'
        $script:notify | Should -Match "if: always\(\) && github.event_name == 'schedule' && github.repository_owner == 'Ed-Fi-Alliance-OSS'"
        $steps = Get-WorkflowJobStep $script:notify
        $summary = $steps -match 'id: summary'
        $summary | Should -Match '/attempts/\$env:GITHUB_RUN_ATTEMPT/jobs'
        $failure = $steps -match 'name: Notify Slack on failure'
        $failure | Should -Match "if: always\(\) && contains\(needs\.\*\.result, 'failure'\)"
        $failure | Should -Match 'steps\.summary\.outputs\.text \|\| .*View run #'
        { & $script:formatter @script:run -Jobs $jobs } | Should -Throw '*did not return the failed job*'
    }
}
