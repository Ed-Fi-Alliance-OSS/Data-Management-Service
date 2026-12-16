# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Guardrails for the CI-budget wiring in .github/workflows/on-dms-pullrequest.yml.
#
# The classification behind these decisions is exercised directly by DmsChangeCategories.Tests.ps1.
# What is left here is the wiring itself - which trigger types fire, which jobs consume which
# output, and whether the aggregate gate still reports - and that wiring has no runtime seam: it is
# declarative YAML evaluated by GitHub, so a mistake shows up as a lane that silently never runs
# behind a green required check. For build staging and the aggregate gate we also run the steps'
# PowerShell against controlled inputs.
#
# No YAML parser is available in this lane, so (following DmsPullRequestMssqlWorkflow.Tests.ps1)
# named blocks are extracted by their two-space job key and invariants are asserted inside them.

# The jobs that consume the shared build artifact: ten that each ran their own solution build before
# it landed, plus the identity plugin lane, which consumed it from the start.
# Declared at file scope rather than in BeforeAll because Pester binds -ForEach during discovery,
# which happens before any BeforeAll body has run.
$buildOutputConsumer = @(
    @{ JobName = 'run-unit-tests' }
    @{ JobName = 'run-e2e-tests' }
    @{ JobName = 'run-e2e-tests-ds61' }
    @{ JobName = 'run-e2e-tests-partition-sizing' }
    @{ JobName = 'run-e2e-tests-mssql' }
    @{ JobName = 'run-e2e-tests-mssql-ds61' }
    @{ JobName = 'run-instance-management-e2e-tests' }
    @{ JobName = 'run-instance-management-e2e-tests-mssql' }
    @{ JobName = 'run-instance-management-identity-plugin-e2e-tests' }
    @{ JobName = 'build-and-start-dms' }
    # Also a producer: it stages the much smaller dms-integration-test-assemblies for the eight
    # integration lanes. It is a consumer all the same - the five projects it used to compile are in
    # the solution the shared build already builds.
    @{ JobName = 'build-integration-test-assemblies' }
)

Describe "on-dms-pullrequest.yml CI budget wiring" {
    BeforeAll {
        $script:workflowPath = [System.IO.Path]::GetFullPath(
            (Join-Path $PSScriptRoot "../../../.github/workflows/on-dms-pullrequest.yml")
        )
        $script:lines = (Get-Content -LiteralPath $script:workflowPath -Raw) -split "\r?\n"

        $script:buildScriptPath = [System.IO.Path]::GetFullPath(
            (Join-Path $PSScriptRoot "../../../build-dms.ps1")
        )

        function Get-JobBlock {
            # Text of a top-level job (two-space key) up to the next top-level job key or EOF.
            param([Parameter(Mandatory)] [string] $JobName)

            $startIndex = -1
            for ($i = 0; $i -lt $script:lines.Count; $i++) {
                if ($script:lines[$i] -match "^  $([regex]::Escape($JobName)):\s*$") {
                    $startIndex = $i
                    break
                }
            }
            if ($startIndex -lt 0) {
                return $null
            }

            $endIndex = $script:lines.Count
            for ($j = $startIndex + 1; $j -lt $script:lines.Count; $j++) {
                if ($script:lines[$j] -match '^  [A-Za-z0-9_-]+:\s*$') {
                    $endIndex = $j
                    break
                }
            }

            return ($script:lines[$startIndex..($endIndex - 1)] -join "`n")
        }

        function Get-JobIfCondition {
            # The job-level `if:` flattened to one line, so a folded scalar and an inline condition
            # are compared the same way. Job keys sit at two spaces, so the job's own `if:` is the
            # first four-space one in the block; a step's `if:` is indented further and never wins.
            param([Parameter(Mandatory)] [string] $JobName)

            $block = Get-JobBlock -JobName $JobName
            if ($null -eq $block) {
                throw "Job '$JobName' was not found in $script:workflowPath."
            }

            $blockLines = $block -split "`n"
            for ($i = 0; $i -lt $blockLines.Count; $i++) {
                if ($blockLines[$i] -notmatch '^    if:\s*(.*)$') {
                    continue
                }

                $inline = $Matches[1].Trim()
                if ($inline -notin @('>-', '>', '|', '|-')) {
                    return $inline
                }

                $continuation = @()
                for ($j = $i + 1; $j -lt $blockLines.Count; $j++) {
                    if ([string]::IsNullOrWhiteSpace($blockLines[$j])) {
                        continue
                    }
                    if ($blockLines[$j] -notmatch '^      \S') {
                        break
                    }
                    $continuation += $blockLines[$j].Trim()
                }

                return ($continuation -join ' ')
            }

            # A job with no condition at all. Distinct from a job whose condition is empty text,
            # and the correct answer for "does this job gate itself?" either way.
            return ''
        }

        function Get-GateDependency {
            # The dash-list entries under dms-ci-gate's needs:.
            $gateLines = (Get-JobBlock 'dms-ci-gate') -split "`n"
            $needs = @()
            $inNeeds = $false

            foreach ($line in $gateLines) {
                if ($line -match '^    needs:\s*$') {
                    $inNeeds = $true
                    continue
                }
                if (-not $inNeeds) {
                    continue
                }
                if ($line -match '^      - (\S+)\s*$') {
                    $needs += $Matches[1]
                    continue
                }
                break
            }

            return $needs
        }

        function Get-DefinedJob {
            # Every top-level job key. Scanning starts after the jobs: key because the trigger
            # types under on: sit at the same two-space indent and would otherwise count as jobs.
            $jobsIndex = [array]::FindIndex($script:lines, [Predicate[string]] { $args[0] -match '^jobs:\s*$' })
            if ($jobsIndex -lt 0) {
                throw "Could not locate the jobs: key in $script:workflowPath."
            }

            return @(
                $script:lines[($jobsIndex + 1)..($script:lines.Count - 1)] |
                    Where-Object { $_ -match '^  ([A-Za-z0-9_-]+):\s*$' } |
                    ForEach-Object { ($_ -replace '^\s+', '') -replace ':\s*$', '' }
            )
        }

        function Get-TriggerBlock {
            # Everything from the `on:` key to the `jobs:` key.
            $startIndex = [array]::FindIndex($script:lines, [Predicate[string]] { $args[0] -match '^on:\s*$' })
            $endIndex = [array]::FindIndex($script:lines, [Predicate[string]] { $args[0] -match '^jobs:\s*$' })

            if ($startIndex -lt 0 -or $endIndex -lt 0) {
                throw "Could not locate the on:/jobs: boundary in $script:workflowPath."
            }

            return ($script:lines[$startIndex..($endIndex - 1)] -join "`n")
        }

        function Get-PullRequestTriggerType {
            # The list items under `pull_request:` -> `types:`.
            $triggerLines = (Get-TriggerBlock) -split "`n"
            $types = @()
            $inTypes = $false

            for ($i = 0; $i -lt $triggerLines.Count; $i++) {
                if ($triggerLines[$i] -match '^    types:\s*$') {
                    $inTypes = $true
                    continue
                }

                if (-not $inTypes) {
                    continue
                }

                if ($triggerLines[$i] -match '^      - (\S+)\s*$') {
                    $types += $Matches[1]
                    continue
                }

                break
            }

            return $types
        }

        function Get-JobNeed {
            # The job-level `needs:`, whether written inline (`needs: a`, `needs: [a, b]`) or as a
            # block sequence.
            param([Parameter(Mandatory)] [string] $JobName)

            $block = Get-JobBlock -JobName $JobName
            if ($null -eq $block) {
                throw "Job '$JobName' was not found in $script:workflowPath."
            }

            $blockLines = $block -split "`n"
            for ($i = 0; $i -lt $blockLines.Count; $i++) {
                if ($blockLines[$i] -notmatch '^    needs:\s*(.*)$') {
                    continue
                }

                $inline = $Matches[1].Trim()
                if (-not [string]::IsNullOrWhiteSpace($inline)) {
                    return @(
                        ($inline.Trim('[', ']') -split ',') |
                            ForEach-Object { $_.Trim() } |
                            Where-Object { $_ }
                    )
                }

                $names = @()
                for ($j = $i + 1; $j -lt $blockLines.Count; $j++) {
                    if ([string]::IsNullOrWhiteSpace($blockLines[$j])) {
                        continue
                    }
                    if ($blockLines[$j] -match '^      \[?\s*$') {
                        continue
                    }
                    if ($blockLines[$j] -match '^      -?\s*([A-Za-z0-9_-]+),?\s*$') {
                        $names += $Matches[1]
                        continue
                    }
                    break
                }

                return $names
            }

            return @()
        }

        $script:promotedLane = @(
            @{ JobName = 'run-backend-mssql-integration-tests'; Category = 'backend_mssql_relevant' }
            @{ JobName = 'run-dms-api-mssql-integration-tests'; Category = 'dms_api_relevant' }
            @{ JobName = 'run-dms-api-postgresql-integration-tests'; Category = 'dms_api_relevant' }
            @{ JobName = 'run-backend-cdc-integration-tests'; Category = 'cdc_relevant' }
            @{ JobName = 'run-schematools-postgresql-integration-tests'; Category = 'schematools_relevant' }
            @{ JobName = 'run-schematools-mssql-integration-tests'; Category = 'schematools_relevant' }
        )

        function Get-StepChunk {
            # The job's steps as ordered text chunks, split on the six-space `- ` step markers. Order
            # matters here as much as presence: a download step that lands after the step consuming
            # the build output is present and still useless.
            param([Parameter(Mandatory)] [string] $JobName)

            $block = Get-JobBlock -JobName $JobName
            if ($null -eq $block) {
                throw "Job '$JobName' was not found in $script:workflowPath."
            }

            $blockLines = $block -split "`n"
            $stepsIndex = -1
            for ($i = 0; $i -lt $blockLines.Count; $i++) {
                if ($blockLines[$i] -match '^    steps:\s*$') {
                    $stepsIndex = $i
                    break
                }
            }

            if ($stepsIndex -lt 0) {
                throw "Job '$JobName' has no steps: block in $script:workflowPath."
            }

            $chunks = [System.Collections.Generic.List[string]]::new()
            $current = $null

            for ($i = $stepsIndex + 1; $i -lt $blockLines.Count; $i++) {
                if ($blockLines[$i] -match '^      - ') {
                    if ($null -ne $current) {
                        $chunks.Add($current -join "`n")
                    }
                    $current = @($blockLines[$i])
                    continue
                }

                if ($null -ne $current) {
                    $current += $blockLines[$i]
                }
            }

            if ($null -ne $current) {
                $chunks.Add($current -join "`n")
            }

            return $chunks.ToArray()
        }

        function Get-StepScript([string] $JobName, [string] $StepName) {
            $step = @(Get-StepChunk $JobName | Where-Object { $_ -match "(?m)^      - name: $([regex]::Escape($StepName))$" })
            $step | Should -HaveCount 1
            $body = [regex]::Match($step[0], '(?ms)^        run: \|\n(?<body>.+)').Groups['body'].Value
            $body | Should -Not -BeNullOrEmpty
            $body = $body.Replace('${{ env.CONFIGURATION }}', 'Release')
            [scriptblock]::Create(($body -replace '(?m)^          ', ''))
        }
    }

    Context "Pull request trigger types" {
        It "declares exactly the three default types plus the two draft transitions" {
            # Declaring types replaces the default set outright. Dropping synchronize would stop CI
            # running on new pushes; omitting ready_for_review would leave a pull request opened as a
            # draft permanently unvalidated once marked ready. converted_to_draft is the cost side of
            # the same gate: with cancel-in-progress concurrency, converting cancels the in-flight run
            # and the replacement skips every job.
            @(Get-PullRequestTriggerType) | Sort-Object |
                Should -Be @('converted_to_draft', 'opened', 'ready_for_review', 'reopened', 'synchronize')
        }

        It "still restricts the trigger to pull requests targeting main" {
            (Get-TriggerBlock) | Should -Match '(?m)^      - main\s*$'
        }
    }

    Context "The detector outputs" {
        It "still declares the two pre-existing outputs" {
            $block = Get-JobBlock 'detect-fresh-build-changes'

            $block | Should -Match '(?m)^      fresh_build_required:\s*\$\{\{\s*steps\.detect\.outputs\.fresh_build_required\s*\}\}\s*$'
            $block | Should -Match '(?m)^      dms_relevant:\s*\$\{\{\s*steps\.detect\.outputs\.dms_relevant\s*\}\}\s*$'
        }
    }

    Context "Path-promoted integration lanes" {
        It "<JobName> gates on <Category>" -ForEach @(
            @{ JobName = 'run-backend-mssql-integration-tests'; Category = 'backend_mssql_relevant' }
            @{ JobName = 'run-dms-api-mssql-integration-tests'; Category = 'dms_api_relevant' }
            @{ JobName = 'run-dms-api-postgresql-integration-tests'; Category = 'dms_api_relevant' }
            @{ JobName = 'run-backend-cdc-integration-tests'; Category = 'cdc_relevant' }
            @{ JobName = 'run-schematools-postgresql-integration-tests'; Category = 'schematools_relevant' }
            @{ JobName = 'run-schematools-mssql-integration-tests'; Category = 'schematools_relevant' }
        ) {
            Get-JobIfCondition -JobName $JobName |
                Should -Match "needs\.detect-fresh-build-changes\.outputs\.$Category == 'true'"
        }

        It "<JobName> still runs the full suite for non-pull_request events" -ForEach @(
            @{ JobName = 'run-backend-mssql-integration-tests' }
            @{ JobName = 'run-dms-api-mssql-integration-tests' }
            @{ JobName = 'run-dms-api-postgresql-integration-tests' }
            @{ JobName = 'run-backend-cdc-integration-tests' }
            @{ JobName = 'run-schematools-postgresql-integration-tests' }
            @{ JobName = 'run-schematools-mssql-integration-tests' }
        ) {
            Get-JobIfCondition -JobName $JobName | Should -Match "github\.event_name != 'pull_request'"
        }

        It "<JobName> needs both the detector and the assembly build" -ForEach @(
            @{ JobName = 'run-backend-mssql-integration-tests' }
            @{ JobName = 'run-dms-api-mssql-integration-tests' }
            @{ JobName = 'run-dms-api-postgresql-integration-tests' }
            @{ JobName = 'run-backend-cdc-integration-tests' }
            @{ JobName = 'run-schematools-postgresql-integration-tests' }
            @{ JobName = 'run-schematools-mssql-integration-tests' }
        ) {
            # The detector supplies the category output; without it in needs the expression reads
            # empty and the lane never runs. build-integration-test-assemblies supplies the test
            # assemblies.
            $needs = Get-JobNeed -JobName $JobName

            $needs | Should -Contain 'detect-fresh-build-changes'
            $needs | Should -Contain 'build-integration-test-assemblies'
        }

        It "leaves Backend PostgreSQL Integration unpromoted" {
            # Deliberately out of scope: PostgreSQL is the default engine, so this is the lane most
            # likely to catch a shared-backend regression at pull request time.
            Get-JobIfCondition -JobName 'run-backend-postgresql-integration-tests' |
                Should -Not -Match 'outputs\.(backend_mssql|dms_api|schematools|cdc)_relevant'
        }

        It "leaves the other integration lanes unpromoted" -ForEach @(
            @{ JobName = 'run-schematools-cli-integration-tests' }
            @{ JobName = 'run-cli-integration-tests' }
        ) {
            Get-JobIfCondition -JobName $JobName |
                Should -Not -Match 'outputs\.(backend_mssql|dms_api|schematools|cdc)_relevant'
        }

        It "declares every category output the workflow consumes" {
            # An output referenced but not declared evaluates to the empty string, never equals
            # 'true', and silently skips its lane on every pull request forever. This is the one
            # mistake in this design that no test of the classifier could catch.
            $consumed = @(
                [regex]::Matches(
                    ($script:lines -join "`n"),
                    'needs\.detect-fresh-build-changes\.outputs\.([A-Za-z0-9_]+)'
                ) | ForEach-Object { $_.Groups[1].Value }
            ) | Sort-Object -Unique

            $declared = @(
                ((Get-JobBlock 'detect-fresh-build-changes') -split "`n") |
                    Where-Object { $_ -match '^      ([A-Za-z0-9_]+):\s*\$\{\{' } |
                    ForEach-Object { [regex]::Match($_, '^      ([A-Za-z0-9_]+):').Groups[1].Value }
            ) | Sort-Object -Unique

            $consumed.Count | Should -BeGreaterThan 0

            foreach ($name in $consumed) {
                $declared | Should -Contain $name
            }
        }
    }

    Context "Draft pull requests run no jobs" {
        It "skips the detector on a draft" {
            # The detector is the root every other job needs, directly or transitively. merge_group
            # and workflow_dispatch carry no pull_request, so the comparison is true for them.
            Get-JobIfCondition -JobName 'detect-fresh-build-changes' |
                Should -Be 'github.event.pull_request.draft != true'
        }

        It "every job skips on a draft" {
            # A job skips on a draft when its own condition carries the draft check, or when it needs
            # a job that skips and has no status function (always(), failure(), cancelled()) to
            # override that inherited skip. A job with a status function must carry the check itself.
            $draftCheck = 'github.event.pull_request.draft != true'
            $skipsOnDraft = @{}

            function Test-SkipsOnDraft {
                param([Parameter(Mandatory)] [string] $JobName)

                if ($skipsOnDraft.ContainsKey($JobName)) {
                    return $skipsOnDraft[$JobName]
                }

                $condition = Get-JobIfCondition -JobName $JobName
                $result = $false

                if ($condition.Contains($draftCheck)) {
                    $result = $true
                }
                elseif ($condition -notmatch '\b(always|failure|cancelled)\(\)') {
                    foreach ($need in (Get-JobNeed -JobName $JobName)) {
                        if (Test-SkipsOnDraft -JobName $need) {
                            $result = $true
                            break
                        }
                    }
                }

                $skipsOnDraft[$JobName] = $result
                return $result
            }

            $definedJob = Get-DefinedJob
            $definedJob.Count | Should -BeGreaterThan 0

            foreach ($job in $definedJob) {
                Test-SkipsOnDraft -JobName $job | Should -BeTrue -Because "job '$job' must not run on a draft pull request"
            }
        }
    }

    Context "The expensive roots stay DMS-gated" {
        It "<JobName> keeps its DMS-relevance gate" -ForEach @(
            @{ JobName = 'build-ci-docker-images' }
            @{ JobName = 'build-integration-test-assemblies' }
            @{ JobName = 'verify-dms-packages' }
            @{ JobName = 'run-cli-integration-tests' }
            @{ JobName = 'test-timing-summary' }
        ) {
            Get-JobIfCondition -JobName $JobName |
                Should -Match "needs\.detect-fresh-build-changes\.outputs\.dms_relevant == 'true'"
        }

        It "<JobName> still runs the full suite for non-pull_request events" -ForEach @(
            @{ JobName = 'build-ci-docker-images' }
            @{ JobName = 'build-integration-test-assemblies' }
            @{ JobName = 'verify-dms-packages' }
            @{ JobName = 'run-cli-integration-tests' }
            @{ JobName = 'test-timing-summary' }
        ) {
            # The merge queue is the recovery path for everything skipped at PR time, so no gate may
            # ever apply to merge_group or workflow_dispatch.
            Get-JobIfCondition -JobName $JobName |
                Should -Match "github\.event_name != 'pull_request'"
        }
    }

    Context "CDC documentation uses the existing Contract job" {
        It "gates only on CDC relevance for pull requests and always runs for other events" {
            Get-JobIfCondition -JobName 'run-cdc-qualification' |
                Should -Be "github.event_name != 'pull_request' || needs.detect-fresh-build-changes.outputs.cdc_relevant == 'true'"
            # A docs-only PR skips the shared build and Bootstrap Pester jobs. Neither may be a
            # dependency that would cause GitHub to skip Contract despite its relevance flag.
            @(Get-JobNeed -JobName 'run-cdc-qualification') | Should -Be @('detect-fresh-build-changes')
        }

        It "selects Contract for a checked document alone but not unrelated documentation" {
            Import-Module (Join-Path $PSScriptRoot '../dms-change-categories.psm1') -Force
            try {
                $checked = Get-DmsChangeCategory -EventName 'pull_request' -ChangedFile @('reference/cdc-documentation/operations-runbook.md')
                $unrelated = Get-DmsChangeCategory -EventName 'pull_request' -ChangedFile @('reference/cdc-documentation/notes.md')
                $checked.cdc_relevant | Should -BeTrue
                $checked.dms_relevant | Should -BeFalse
                $unrelated.cdc_relevant | Should -BeFalse
                $unrelated.dms_relevant | Should -BeFalse
            }
            finally {
                Remove-Module dms-change-categories -Force
            }
        }

        It "invokes the shared Contract runner that owns CLI and wrapper documentation reports" {
            Get-JobBlock -JobName 'run-cdc-qualification' |
                Should -Match 'eng/ci/Invoke-CdcQualification\.ps1 -Lane Contract -ResultsDirectory '
        }
    }

    Context "The document-embed check runs where the drift it refuses can happen" {
        It "gates on document_embeds_relevant and not on dms_relevant" {
            # dms_relevant excludes docs/, so gating this job on it would skip the one pull request
            # shape the check exists for: a documentation-only edit to an embedded Compose recipe.
            $condition = Get-JobIfCondition -JobName 'verify-document-embeds'

            $condition | Should -Match "needs\.detect-fresh-build-changes\.outputs\.document_embeds_relevant == 'true'"
            $condition | Should -Not -Match 'dms_relevant'
        }

        It "still runs the full check for non-pull_request events" {
            Get-JobIfCondition -JobName 'verify-document-embeds' |
                Should -Match "github\.event_name != 'pull_request'"
        }

        It "runs the shared runner rather than a second copy of the document table" {
            # eng/verification/Invoke-DocumentEmbedChecks.ps1 is the single statement of which
            # documents are checked, and the Pester suite and the classifier's tests read the same
            # one. A job that named documents inline here would be a third copy free to drift.
            Get-JobBlock -JobName 'verify-document-embeds' |
                Should -Match 'eng/verification/Invoke-DocumentEmbedChecks\.ps1'
        }

        It "needs no build, no container and no module install" {
            # The whole reason this is a separate job from Verify DMS Packages. If it acquires a
            # build it stops being affordable on every documentation pull request and the gap it
            # closes will be re-opened by gating it again.
            $block = Get-JobBlock -JobName 'verify-document-embeds'

            $block | Should -Not -Match 'dotnet '
            $block | Should -Not -Match 'Install-Module'
            $block | Should -Not -Match 'docker '
        }
    }

    Context "The aggregate gate reports on every ready pull request" {
        It "requires the repository-wide CSharpier check" {
            Get-GateDependency | Should -Contain 'check-csharpier'
        }

        It "runs whatever its dependencies did, except on a draft" {
            # dms-ci-gate is the merge queue's required check. It has to run and report even when
            # every dependency skipped, which is the docs-only case. A draft cannot be merged or
            # enqueued, and ready_for_review re-runs the workflow, so the gate reports then.
            Get-JobIfCondition -JobName 'dms-ci-gate' |
                Should -Be 'always() && github.event.pull_request.draft != true'
        }

        It "still counts an intentional skip as a pass" {
            # This is what makes the docs-only skip safe: skipped dependencies must not fail the gate.
            Get-JobBlock 'dms-ci-gate' | Should -Match "\`$result -ne 'success' -and \`$result -ne 'skipped'"
        }

        It "fails when <FailedJob> fails" -ForEach @(
            @{ FailedJob = 'build-dms-solution'; Build = 'failure'; Unit = 'skipped' }
            @{ FailedJob = 'run-unit-tests'; Build = 'success'; Unit = 'failure' }
        ) {
            Get-GateDependency | Should -Contain $FailedJob
            (Get-JobBlock 'dms-ci-gate') -split "`n" | Should -Contain '          NEEDS_JSON: ${{ toJSON(needs) }}'
            $gate = Get-StepScript 'dms-ci-gate' 'Verify all required jobs succeeded'
            $oldNeeds = $env:NEEDS_JSON
            try {
                $env:NEEDS_JSON = @{
                    'build-dms-solution' = @{ result = $Build }
                    'run-unit-tests' = @{ result = $Unit }
                } | ConvertTo-Json
                { & $gate } | Should -Throw "*$FailedJob (failure)*"
            }
            finally { $env:NEEDS_JSON = $oldNeeds }
        }

        It "depends only on jobs that exist" {
            # A dependency naming a job that is not defined makes the whole workflow invalid, and a
            # renamed job silently dropping out of the gate would make the gate green while its
            # lane never ran.
            $needs = Get-GateDependency
            $needs.Count | Should -BeGreaterThan 0

            $definedJob = Get-DefinedJob

            foreach ($dependency in $needs) {
                $definedJob | Should -Contain $dependency
            }
        }

        It "depends on every job that is not deliberately non-blocking" {
            # The inverse of the subset check above, which cannot catch a lane dropped from needs:
            # the gate would stay green while that lane failed. Every defined job must be a gate
            # dependency unless it is on this deliberate exclusion list.
            $nonBlockingJob = @(
                # Qualification lane: runs only on workflow_dispatch, never on a pull request or in
                # the merge queue.
                'run-backend-cdc-connector-template-smoke-tests'
                # Informational reporting; the workflow deliberately omits these so they can never
                # block a merge.
                'test-timing-summary'
                'event_file'
                # The gate cannot depend on itself.
                'dms-ci-gate'
            )

            $needs = Get-GateDependency

            foreach ($job in (Get-DefinedJob | Where-Object { $_ -notin $nonBlockingJob })) {
                $needs | Should -Contain $job -Because "job '$job' must fail the gate when it fails"
            }
        }
    }

    Context "One shared solution build feeds every build consumer" {
        It "build-dms-solution exists and uploads the dms-build-output artifact" {
            $block = Get-JobBlock -JobName 'build-dms-solution'

            $block | Should -Not -BeNullOrEmpty
            $block | Should -Match 'actions/upload-artifact'
            $block | Should -Match 'name: dms-build-output'
            # An empty artifact has to fail the producer rather than fail nine consumers later with
            # a confusing missing-assembly error.
            $block | Should -Match 'if-no-files-found: error'
        }

        It "the producer ships a tar archive rather than a directory tree" {
            # The artifact carries files that have to arrive executable - Playwright's
            # .playwright/node/*/node, which the driver spawns, and the apphost beside each
            # executable project. upload-artifact zips a directory path, and the zip handoff drops
            # Unix mode bits: everything lands 755/644. Nothing in a --no-build consumer re-applies
            # them, so a directory upload produces an artifact that downloads cleanly and then fails
            # at run time with permission denied. tar records the modes and carries them through.
            $block = Get-JobBlock -JobName 'build-dms-solution'

            # -C <staged root> . archives the directory's contents, dotfiles included, so the
            # .playwright tree needs no separate opt-in the way include-hidden-files was.
            $block | Should -Match 'tar -czf [^\r\n]*dms-build-output\.tar\.gz -C [^\r\n]*dms-build-output \.'
            $block | Should -Match 'path: [^\r\n]*dms-build-output\.tar\.gz'
            # Re-compressing an already gzipped archive costs minutes on a multi-gigabyte tree and
            # buys nothing.
            $block | Should -Match 'compression-level: 0'
        }

        It "<Job> runs on relevant PRs, merge groups and manual runs" -ForEach @(
            @{ Job = 'build-dms-solution' }
            @{ Job = 'run-unit-tests' }
        ) {
            Get-TriggerBlock | Should -Match '(?m)^  merge_group:\s+types:\s+- checks_requested$'
            Get-TriggerBlock | Should -Match '(?m)^  workflow_dispatch:$'
            Get-JobNeed $Job | Should -Contain 'detect-fresh-build-changes'
            Get-JobIfCondition $Job |
                Should -Be "github.event_name != 'pull_request' || needs.detect-fresh-build-changes.outputs.dms_relevant == 'true'"
        }

        It "builds before staging and leaves timing analyzer tests to UnitTest" {
            @($script:lines -match 'dotnet\s+test\b.*EdFi\.TimingAnalyzers\.Tests\.Unit') | Should -BeNullOrEmpty
            @($script:lines -match 'build-dms\.ps1 UnitTest\b') | Should -HaveCount 1
            $steps = [string[]](Get-StepChunk 'build-dms-solution')
            $build = [array]::FindIndex($steps, [Predicate[string]] { $args[0] -match 'run: \./build-dms\.ps1 Build\b' })
            $stage = [array]::FindIndex($steps, [Predicate[string]] { $args[0] -match 'name: Stage DMS Build Output' })
            $build | Should -BeGreaterThan -1
            $stage | Should -BeGreaterThan $build
            $steps[$build] -split "`n" | Should -Contain '        run: ./build-dms.ps1 Build -Configuration ${{ env.CONFIGURATION }}'
            $steps[$build,$stage] | Should -Not -Match '(?m)^        if:'
            Get-JobBlock 'build-dms-solution' | Should -Not -Match 'continue-on-error:'
        }

        It "restores locked packages before extraction, runs UnitTest and reports all TRX files" {
            $steps = [string[]](Get-StepChunk 'run-unit-tests')
            $restore = [array]::FindIndex($steps, [Predicate[string]] {
                $args[0] -match 'run: dotnet restore \./src/dms/EdFi\.DataManagementService\.sln --locked-mode'
            })
            $extract = [array]::FindIndex($steps, [Predicate[string]] { $args[0] -match 'tar -xzpf' })
            $unitIndex = [array]::FindIndex($steps, [Predicate[string]] { $args[0] -match 'run: \./build-dms\.ps1 UnitTest\b' })
            $report = [array]::FindIndex($steps, [Predicate[string]] { $args[0] -match 'uses: dorny/test-reporter' })
            $restore | Should -BeGreaterThan -1
            $extract | Should -BeGreaterThan $restore
            $unitIndex | Should -BeGreaterThan $extract
            $report | Should -BeGreaterThan $unitIndex
            $steps[$unitIndex] -split "`n" | Should -Contain '        run: ./build-dms.ps1 UnitTest -Configuration ${{ env.CONFIGURATION }}'
            $steps[$unitIndex] | Should -Not -Match '(?m)^        if:'
            $steps[$report] | Should -Match 'name: Unit Tests'
            $steps[$report] | Should -Match 'path: "\*\*/\*\.trx"'
            $steps[$report] | Should -Match 'reporter: dotnet-trx'
            $steps[$report] | Should -Match 'if: \(success\(\) \|\| failure\(\)\)'
            Get-JobBlock 'run-unit-tests' | Should -Not -Match 'continue-on-error:'
        }

        Context "Stage DMS Build Output" {
            BeforeAll {
                $script:stageOutput = Get-StepScript 'build-dms-solution' 'Stage DMS Build Output'
            }

            BeforeEach {
                $service = 'src/dms/tests/Service.Tests.Unit'
                $shared = 'src/shared/EdFi.TimingAnalyzers.Tests.Unit'
                $serviceDll = "$service/bin/Release/net10.0/Service.Tests.Unit.dll"
                $testDll = "$shared/bin/Release/net10.0/EdFi.TimingAnalyzers.Tests.Unit.dll"
                $expected = @(
                    $serviceDll
                    "$service/obj/project.assets.json"
                    $testDll
                    "$shared/bin/Release/net10.0/EdFi.TimingAnalyzers.dll"
                    "$shared/bin/Release/net10.0/fr/Microsoft.CodeAnalysis.resources.dll"
                    "$shared/obj/project.assets.json"
                    "$shared/obj/project.nuget.cache"
                    "$shared/obj/EdFi.TimingAnalyzers.Tests.Unit.csproj.nuget.g.props"
                    "$shared/obj/EdFi.TimingAnalyzers.Tests.Unit.csproj.nuget.g.targets"
                )
                $excluded = @(
                    "$shared/obj/Release/project.assets.json"
                    "$shared/obj/extra.txt"
                    $testDll.Replace('Release', 'Debug')
                    'src/shared/Other/bin/Release/net10.0/Other.dll'
                )
                Push-Location $TestDrive
                foreach ($path in $expected + $excluded) {
                    New-Item -ItemType File -Path $path -Force | Out-Null
                }
            }
            AfterEach { Pop-Location }

            It "stages both output trees and only top-level restore markers at repository-relative paths" {
                & $script:stageOutput
                $root = (Resolve-Path 'TestArtifacts/dms-build-output').Path
                Get-ChildItem -LiteralPath $root -Recurse -File -Force |
                    ForEach-Object { [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/') } |
                    Sort-Object | Should -Be ($expected | Sort-Object)
            }

            It "rejects a missing analyzer test assembly even when its dependencies exist" {
                Remove-Item -LiteralPath $testDll
                { & $script:stageOutput } | Should -Throw '*EdFi.TimingAnalyzers.Tests.Unit.dll*'
            }

            It "rejects missing service binaries even with restore markers and shared output" {
                Remove-Item -LiteralPath $serviceDll
                { & $script:stageOutput } | Should -Throw '*No build output*src/dms*'
            }
        }

        It "<JobName> depends on build-dms-solution" -ForEach $buildOutputConsumer {
            Get-JobNeed -JobName $JobName | Should -Contain 'build-dms-solution'
        }

        It "<JobName> downloads dms-build-output" -ForEach $buildOutputConsumer {
            $block = Get-JobBlock -JobName $JobName

            $block | Should -Match 'actions/download-artifact'
            $block | Should -Match 'name: dms-build-output'
        }

        It "<JobName> no longer runs its own solution build" -ForEach $buildOutputConsumer {
            # Anchored on the run line rather than the step name, so renaming a step cannot hide a
            # build that is still happening.
            $block = Get-JobBlock -JobName $JobName

            $block | Should -Not -Match 'build-dms\.ps1 Build'
        }

        It "<JobName> compiles nothing of its own" -ForEach $buildOutputConsumer {
            # Wider than the solution-build check above, because a consumer can recompile without
            # ever naming build-dms.ps1: a bare `dotnet test <project>` builds that project and its
            # whole ProjectReference graph. The producer stages bin only, so such a step has no
            # intermediate output to reuse and pays close to a full compile - exactly the redundancy
            # the shared artifact exists to remove. Scoped to the consumer set: the artifact
            # producers and the jobs that build only their own matrix project are supposed to build.
            $chunks = [string[]] (Get-StepChunk -JobName $JobName)

            $compiling = @(
                $chunks | Where-Object {
                    # Judged on non-comment lines only: a step whose explanatory comment names
                    # --no-build would otherwise satisfy the guard with the real argument deleted.
                    $code = (($_ -split "\r?\n") | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"

                    $code -match 'dotnet (test|build|run|publish)\b' -and $code -notmatch '--no-build'
                }
            )

            $compiling | Should -BeNullOrEmpty
        }

        It "<JobName> extracts the archive with permissions preserved" -ForEach $buildOutputConsumer {
            # -p rather than relying on the runner's umask: umask 022 happens to leave the execute
            # bit alone, but that is a property of the runner image, not of the handoff, and this
            # artifact's correctness rests on the execute bit surviving.
            $block = Get-JobBlock -JobName $JobName

            $block | Should -Match 'tar -xzpf [^\r\n]*dms-build-output\.tar\.gz'
        }

        It "<JobName> extracts the artifact before the first step needing compiled output" -ForEach $buildOutputConsumer {
            # Ordering is asserted against the extract, not the download: an artifact that has been
            # downloaded but not unpacked is exactly as useless as one that never arrived.
            $chunks = [string[]] (Get-StepChunk -JobName $JobName)

            $downloadIndex = [array]::FindIndex(
                $chunks, [Predicate[string]] { $args[0] -match 'name: dms-build-output' }
            )
            $extractIndex = [array]::FindIndex(
                $chunks, [Predicate[string]] { $args[0] -match 'tar -xzpf' }
            )
            $firstUseIndex = [array]::FindIndex(
                $chunks,
                [Predicate[string]] {
                    $args[0] -match 'build-dms\.ps1 (UnitTest|E2ETest|InstanceE2ETest)' -or
                    $args[0] -match 'preflight-dms-schema-compile\.ps1' -or
                    # The integration-assembly producer's first use of compiled output is the copy
                    # that builds its own artifact, not a test command.
                    $args[0] -match 'Stage Integration Test Assemblies'
                }
            )

            $downloadIndex | Should -BeGreaterThan -1
            $extractIndex | Should -BeGreaterThan -1
            $firstUseIndex | Should -BeGreaterThan -1
            $downloadIndex | Should -BeLessThan $extractIndex
            $extractIndex | Should -BeLessThan $firstUseIndex
        }

        It "only the producer runs a solution build, with no inert -IdentityProvider" {
            # -IdentityProvider never affected Build; it was carried along by copy-paste and is
            # removed with the deleted steps. The producer is the one remaining Build call site.
            $buildLines = @($script:lines | Where-Object { $_ -match 'build-dms\.ps1 Build\b' })

            $buildLines.Count | Should -Be 1
            $buildLines[0] | Should -Not -Match '-IdentityProvider'
            (Get-JobBlock -JobName 'build-dms-solution') | Should -Match 'build-dms\.ps1 Build'
        }

        It "the aggregate gate waits on the producer" {
            Get-JobNeed -JobName 'dms-ci-gate' | Should -Contain 'build-dms-solution'
        }

        It "build-integration-test-assemblies still publishes its own artifact" {
            # It consumes the shared build like every other consumer - the assertions for that come
            # from the consumer list above - but it stays a producer too. The eight integration lanes
            # download this much smaller artifact, and coupling them to the full build output instead
            # would undo that.
            $block = Get-JobBlock -JobName 'build-integration-test-assemblies'

            $block | Should -Match 'name: dms-integration-test-assemblies'
            $block | Should -Match 'Stage Integration Test Assemblies'
        }

        It "E2E provisioning reuses the artifact rather than rebuilding the CLIs" {
            # provision-e2e-database.ps1 runs ApiSchemaDownloader and SchemaTools through dotnet run,
            # which builds by default. It stays self-sufficient for the local setup scripts that call
            # it directly, so the opt-in has to come from the build path - and this is the only
            # caller that can promise compiled output, whether from a local build or the artifact.
            # Asserted here because it is the shared-artifact contract that makes the opt-in correct;
            # the script's own behaviour is owned by the docker-compose tests.
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw

            $buildScript | Should -Match '(?s)function Invoke-E2EDatabaseProvisioning.*?-UsePrebuiltTools:\$UsePrebuiltOutput'
        }

        It "instance E2E provisioning reuses the artifact rather than rebuilding the CLIs" {
            # The instance lanes reach provisioning through their own setup script rather than
            # Invoke-E2EDatabaseProvisioning, so the DMS-route opt-in above does not cover them and
            # they would otherwise keep rebuilding. Both halves are pinned here because both are the
            # same shared-artifact contract.
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw

            $buildScript | Should -Match '(?s)\$setupParameters = @\{.*?UsePrebuiltTools\s*=\s*\$UsePrebuiltOutput'
        }

        It "reusing prebuilt output is opt-in, so the documented local commands still build" {
            # build-dms.ps1 InstanceE2ETest is documented as a standalone command that starts Docker,
            # provisions and runs the tests. On main it needed no prior host build, and it must not
            # start needing one: only the CI callers, which have just extracted the shared artifact,
            # opt out of building.
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw

            $buildScript | Should -Match '\[switch\]\s*\r?\n?\s*\$UsePrebuiltOutput'
            $buildScript | Should -Match '(?s)function RunInstanceE2E.*?if \(\$UsePrebuiltOutput\).*?--no-build'
        }

        It "every CI E2E call site opts into prebuilt output" {
            # The other half of the contract above. With the switch defaulting off, a call site that
            # forgets it silently goes back to rebuilding after downloading the artifact - which is
            # exactly the defect this replaced, so it is asserted at every call site rather than once.
            # Anchored on the ./ path so the three `throw "build-dms.ps1 E2ETest failed ..."` message
            # strings in the MSSQL lanes are not counted as call sites.
            $e2eInvocation = @(
                $script:lines | Where-Object { $_ -match '\./build-dms\.ps1 (E2ETest|InstanceE2ETest)\b' }
            )

            $e2eInvocation.Count | Should -Be 8

            foreach ($invocation in $e2eInvocation) {
                $invocation | Should -Match '-UsePrebuiltOutput'
            }
        }

        It "no build-dms.ps1 test path rebuilds what the artifact already provides" {
            # The workflow guard above sees only commands written in the workflow. Consumers reach
            # their tests through build-dms.ps1, so a test path that omits --no-build there
            # recompiles just as surely and is invisible to a YAML scan. Asserted per function so a
            # fourth test path added later cannot inherit a pass from its siblings.
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw
            $functionBlock = [regex]::Split($buildScript, '(?m)^function ') |
                Select-Object -Skip 1 |
                # Anchored at the start of a line so a comment or a Write-Output that merely names
                # the command is not mistaken for one, which the parameter documentation above the
                # functions and the two explanatory comments inside them would otherwise trip.
                Where-Object { $_ -match '(?m)^\s*dotnet test\b' }

            $functionBlock | Should -Not -BeNullOrEmpty

            foreach ($block in $functionBlock) {
                $name = ($block -split '\s', 2)[0]

                # The DMS projection reader project (DMS-1440) lives in the Configuration Service
                # solution, which the shared artifact does not contain, so building it rebuilds
                # nothing the artifact provides. The exemption is held to exactly that project.
                if ($name -eq 'RunDmsProjectionReaderE2E') {
                    ([regex]::Matches($block, '(?m)^\s*dotnet test\b')).Count | Should -Be 1
                    $block | Should -Match '\$project = "\$PSScriptRoot/src/config/tests/EdFi\.DmsConfigurationService\.Tests\.DmsProjectionE2E/EdFi\.DmsConfigurationService\.Tests\.DmsProjectionE2E\.csproj"'
                    $block | Should -Match '(?m)^\s*dotnet test \$project\b'
                    continue
                }

                # The invocation and the flags can be separated by an argument array, so the
                # function body as a whole is the unit, not the command line.
                $block | Should -Match '--no-build' -Because "$name invokes dotnet test"
                $block | Should -Match '--no-restore' -Because "$name invokes dotnet test"
            }
        }

        It "exempts only the DMS projection reader project from reusing the artifact" {
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw
            $withoutPrebuiltFlags = [regex]::Split($buildScript, '(?m)^function ') |
                Select-Object -Skip 1 |
                Where-Object { $_ -match '(?m)^\s*dotnet test\b' -and $_ -notmatch '--no-restore' } |
                ForEach-Object { ($_ -split '\s', 2)[0] }

            $withoutPrebuiltFlags | Should -Be @('RunDmsProjectionReaderE2E')
        }
    }

    Context "The DMS projection reader Keycloak run belongs to the Keycloak SQL Server entry only (DMS-1440)" {
        # The switch is honored only with -IdentityProvider keycloak, so the workflow must add it for that
        # matrix entry alone; and a run that silently skipped the reader would only skip its upload, so the
        # entry also fails on a missing guard line.
        BeforeAll {
            $script:mssqlBlock = Get-JobBlock -JobName 'run-e2e-tests-mssql'
        }

        It "adds -RunDmsProjectionReaderKeycloakE2E only through the keycloak matrix expression on the E2E line" {
            $runLine = @($script:mssqlBlock -split "`n" | Where-Object { $_ -match '\./build-dms\.ps1 E2ETest\b' })

            $runLine.Count | Should -Be 1
            $runLine[0] | Should -Match ([regex]::Escape(
                    "`${{ matrix.identityprovider == 'keycloak' && '-RunDmsProjectionReaderKeycloakE2E' || '' }}"
                ))
            @($script:lines | Where-Object { $_ -match 'RunDmsProjectionReaderKeycloakE2E' }).Count | Should -Be 1 `
                -Because "no other lane runs the Keycloak reader fixture"
        }

        It "fails the keycloak entry, after sanitization, when the setup log lacks the guard line the build script prints" {
            $guardStep = [regex]::Match(
                $script:mssqlBlock,
                "(?ms)^      - name: Require the DMS Projection Reader Keycloak E2E Guard\s*$.*?(?=^      - name:)"
            ).Value
            $guardStep | Should -Not -BeNullOrEmpty
            $guardStep | Should -Match ([regex]::Escape(
                    "if: matrix.identityprovider == 'keycloak' && steps.e2e.outcome == 'success' && steps.sanitize.outcome == 'success'"
                ))
            $guardStep | Should -Match ([regex]::Escape("'DMS projection reader Keycloak E2E: '"))
            $guardStep | Should -Match 'throw '
            $guardStep | Should -Match ([regex]::Escape('Write-Host $guardLine.Line')) `
                -Because "a successful job uploads no setup log, so the sanitized guard line is the evidence the run kept"

            (Get-Content -LiteralPath $script:buildScriptPath -Raw) |
                Should -Match ([regex]::Escape('Write-Output "DMS projection reader Keycloak E2E: ')) `
                    -Because "the step searches for the line the Keycloak TRX guard prints"
            $script:mssqlBlock.IndexOf('id: sanitize') |
                Should -BeLessThan $script:mssqlBlock.IndexOf('Require the DMS Projection Reader Keycloak E2E Guard')
        }

        It "uploads the Keycloak reader TRX only after sanitization succeeded" {
            $uploadStep = [regex]::Match(
                $script:mssqlBlock,
                "(?ms)^      - name: Upload DMS Projection Reader Keycloak E2E Results\s*$.*?(?=^      - name:)"
            ).Value
            $uploadStep | Should -Match ([regex]::Escape("steps.sanitize.outcome == 'success'"))
            $uploadStep | Should -Match ([regex]::Escape(
                    "path: TestResults/EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.keycloak.trx"
                ))
        }
    }

    Context "Package verification is deliberately not a shared-build consumer" {
        # It is the one job DMS-1474 counts among the redundant solution builds that does not become
        # a consumer, so the decision is pinned here rather than left as an omission from the
        # consumer list. The last two assertions carry the reason, so that if the ground it rests on
        # moves, this fails and forces the exclusion to be decided again instead of inherited.

        It "runs BuildAndPublish rather than the shared Build target" {
            $block = Get-JobBlock -JobName 'verify-dms-packages'

            $block | Should -Match 'build-dms\.ps1 BuildAndPublish'
            $block | Should -Not -Match 'build-dms\.ps1 Build\b'
        }

        It "neither needs nor downloads the shared build output" {
            Get-JobNeed -JobName 'verify-dms-packages' | Should -Not -Contain 'build-dms-solution'
            (Get-JobBlock -JobName 'verify-dms-packages') | Should -Not -Match 'name: dms-build-output'
        }

        It "states in the workflow why it is excluded" {
            $block = Get-JobBlock -JobName 'verify-dms-packages'

            $block | Should -Match 'dms-build-output'
            $block | Should -Match 'version-stamp'
        }

        It "BuildAndPublish still stamps the version before it compiles" {
            # The shared producer runs the plain Build target, so its assemblies carry the version in
            # the tracked props file. This job's packages must carry the release version instead, and
            # only the stamping step ahead of the compile puts it there.
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw

            $buildScript | Should -Match 'BuildAndPublish \{[^}]*Invoke-SetAssemblyInfo[^}]*Invoke-Build'
        }

        It "version stamping rewrites the props file that governs the shared build" {
            $buildScript = Get-Content -LiteralPath $script:buildScriptPath -Raw

            $buildScript | Should -Match 'function SetDMSAssemblyInfo'
            $buildScript | Should -Match 'Directory\.Build\.props'
            $buildScript | Should -Match '<VersionPrefix>'
        }
    }
}
