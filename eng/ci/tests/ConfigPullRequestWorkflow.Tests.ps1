# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

Describe 'Configuration Service PR change detection and required checks' {
    BeforeAll {
        $script:repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
        $script:workflow = Get-Content (Join-Path $script:repoRoot '.github/workflows/on-config-pullrequest.yml') -Raw

        # Only Git is controlled. Execute the same Bash script the workflow invokes,
        # including event handling, diff failure behavior, and GITHUB_OUTPUT emission.
        function Invoke-ConfigDetection {
            param(
                [string[]] $ChangedFile = @(),
                [string] $EventName = 'pull_request',
                [string] $BaseSha = 'base-sha',
                [string] $FailCommand = ''
            )

            $caseDirectory = New-Item -ItemType Directory (Join-Path $TestDrive ([guid]::NewGuid()))
            $files = Join-Path $caseDirectory 'files.txt'
            $output = Join-Path $caseDirectory 'github-output.txt'
            Set-Content -LiteralPath $files -Value $ChangedFile
            $start = [Diagnostics.ProcessStartInfo]::new('bash')
            $start.UseShellExecute = $false
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            $start.ArgumentList.Add('-c')
            $start.ArgumentList.Add(@'
git() {
  if [[ "$1" == "$FAIL_COMMAND" ]]; then return 1; fi
  case "$1" in
    fetch) return 0 ;;
    diff) cat "$CHANGED_FILE_LIST" ;;
    *) return 2 ;;
  esac
}
export -f git
bash "$CLASSIFIER"
'@)
            $start.Environment['CLASSIFIER'] = Join-Path $script:repoRoot 'eng/ci/detect-config-changes.sh'
            $start.Environment['CHANGED_FILE_LIST'] = $files
            $start.Environment['FAIL_COMMAND'] = $FailCommand
            $start.Environment['GITHUB_OUTPUT'] = $output
            $start.Environment['GITHUB_EVENT_NAME'] = $EventName
            $start.Environment['GITHUB_BASE_REF'] = 'main'
            $start.Environment['GITHUB_SHA'] = 'head-sha'
            $start.Environment['MERGE_GROUP_BASE_SHA'] = $BaseSha
            $process = [Diagnostics.Process]::Start($start)
            try {
                $stdout = $process.StandardOutput.ReadToEnd()
                $stderr = $process.StandardError.ReadToEnd()
                $process.WaitForExit()
                [pscustomobject]@{
                    ExitCode = $process.ExitCode
                    Output = if (Test-Path $output) { Get-Content $output -Raw | ConvertFrom-StringData } else { @{} }
                    Diagnostics = "$stdout$stderr"
                }
            }
            finally { $process.Dispose() }
        }

        # Declarative wiring checks use job boundaries, as in the existing workflow tests.
        function Get-JobBlock([string] $Name) {
            $match = [regex]::Match($script:workflow, "(?ms)^  $([regex]::Escape($Name)):\r?\n.*?(?=^  [\w-]+:|\z)")
            if (-not $match.Success) { throw "Missing job: $Name" }
            $match.Value
        }

        function Invoke-ConfigGate([string] $PackageResult = 'success', [string] $UnitResult = 'success') {
            $job = Get-JobBlock 'config-ci-gate'
            $body = [regex]::Match($job, '(?ms)^        run: \|\r?\n(?<body>(?:          .*\r?\n|\r?\n)+)').Groups['body'].Value
            if ([string]::IsNullOrWhiteSpace($body)) { throw 'Missing gate script' }
            $oldNeeds = $env:NEEDS_JSON
            try {
                $env:NEEDS_JSON = @{
                    'verify-security-metadata-tools' = @{ result = $PackageResult }
                    'run-unit-tests' = @{ result = $UnitResult }
                } | ConvertTo-Json
                & ([scriptblock]::Create(($body -replace '(?m)^          ', '')))
            }
            finally { $env:NEEDS_JSON = $oldNeeds }
        }
    }

    It 'runs config checks for a PR changing only <Path>' -ForEach @(
        @{ Path = 'package-helpers.psm1' }
        @{ Path = 'build-config.ps1' }
        @{ Path = 'src/.editorconfig' }
        @{ Path = 'src/shared/EdFi.TimingAnalyzers/TimingAnalyzer.cs' }
        @{ Path = 'src/shared/EdFi.TimingAnalyzers/TimingAnalyzers.targets' }
        @{ Path = 'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/CommandHost.cs' }
        @{ Path = 'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools.Tests.Unit/Fixtures/OdsSecurityMetadata/representative.xml' }
        @{ Path = '.github/workflows/on-config-pullrequest.yml' }
        @{ Path = 'eng/verification/Test-SecurityMetadataToolsPackage.ps1' }
        @{ Path = 'eng/ci/detect-config-changes.sh' }
    ) {
        $result = Invoke-ConfigDetection -ChangedFile @($Path)
        $result.ExitCode | Should -Be 0 -Because $result.Diagnostics
        $result.Output.config_relevant | Should -BeExactly 'true'
        $result.Output.fresh_build_required | Should -BeExactly 'false'
    }

    It 'retains the unrelated PR skip for <Path>' -ForEach @(
        @{ Path = 'docs/README.md' }
        @{ Path = 'src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/Example.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend.Postgresql/Example.cs' }
        @{ Path = '' }
    ) {
        $result = Invoke-ConfigDetection -ChangedFile @($Path)
        $result.ExitCode | Should -Be 0
        $result.Output.config_relevant | Should -BeExactly 'false'
        $result.Output.fresh_build_required | Should -BeExactly 'false'
        $result.Output.mssql_template_relevant | Should -BeExactly 'false'
    }

    It 'selects only the MSSQL template checks for a DMS producer change to <Path>' -ForEach @(
        @{ Path = 'src/dms/Dockerfile' }
        @{ Path = 'src/dms/core/EdFi.DataManagementService.Core/Startup/EffectiveSchemaHashProvider.cs' }
        @{ Path = 'src/dms/core/EdFi.DataManagementService.Core.External/Example.cs' }
        @{ Path = 'src/dms/core/EdFi.DataManagementService.CustomValidation/Example.cs' }
        @{ Path = 'src/dms/core/EdFi.DataManagementService.Identity/Example.cs' }
        @{ Path = 'src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Example.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend.Cdc/Example.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/Example.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend/RelationalDocumentStoreRepository.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend.Plans/Example.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend.Ddl/CoreDdlEmitter.cs' }
        @{ Path = 'src/dms/backend/EdFi.DataManagementService.Backend.External/MssqlDocumentCachePhysicalSchema.cs' }
        @{ Path = 'src/dms/clis/EdFi.DataManagementService.SchemaTools/Provisioning/MssqlDatabaseProvisioner.cs' }
    ) {
        $result = Invoke-ConfigDetection -ChangedFile @($Path)
        $result.ExitCode | Should -Be 0 -Because $result.Diagnostics
        $result.Output.config_relevant | Should -BeExactly 'false'
        $result.Output.fresh_build_required | Should -BeExactly 'false'
        $result.Output.mssql_template_relevant | Should -BeExactly 'true'
    }

    It 'retains fresh image detection for <Path>' -ForEach @(
        @{ Path = 'src/Directory.Packages.props' }
        @{ Path = 'src/config/Dockerfile' }
        @{ Path = 'src/plugins/Directory.Build.props' }
        @{ Path = 'eng/docker-compose/local-config.compose.yml' }
    ) {
        $result = Invoke-ConfigDetection -ChangedFile @('docs/README.md', $Path)
        $result.ExitCode | Should -Be 0
        $result.Output.config_relevant | Should -BeExactly 'true'
        $result.Output.fresh_build_required | Should -BeExactly 'true'
    }

    It 'runs all checks for <EventName>, preserving its fresh-build decision' -ForEach @(
        @{ EventName = 'merge_group'; Fresh = 'false' }
        @{ EventName = 'workflow_dispatch'; Fresh = 'true' }
        @{ EventName = 'unmodeled-event'; Fresh = 'true' }
    ) {
        $result = Invoke-ConfigDetection -ChangedFile @('docs/README.md') -EventName $EventName
        $result.ExitCode | Should -Be 0
        $result.Output.config_relevant | Should -BeExactly 'true'
        $result.Output.fresh_build_required | Should -BeExactly $Fresh
    }

    It 'falls back to full checks when the merge diff is unavailable (<Reason>)' -ForEach @(
        @{ Reason = 'missing base'; Base = ''; Fail = '' }
        @{ Reason = 'git diff failure'; Base = 'base-sha'; Fail = 'diff' }
    ) {
        $result = Invoke-ConfigDetection -EventName 'merge_group' -BaseSha $Base -FailCommand $Fail
        $result.ExitCode | Should -Be 0
        $result.Output.config_relevant | Should -BeExactly 'true'
        $result.Output.fresh_build_required | Should -BeExactly 'true'
    }

    It 'fails detection instead of skipping checks when PR git <Command> fails' -ForEach @(
        @{ Command = 'fetch' }
        @{ Command = 'diff' }
    ) {
        $result = Invoke-ConfigDetection -FailCommand $Command
        $result.ExitCode | Should -Not -Be 0
        $result.Output.Count | Should -Be 0
    }

    It 'uses the tested detector in the workflow' {
        $job = Get-JobBlock 'detect-fresh-build-changes'
        $job | Should -Match 'run: bash eng/ci/detect-config-changes\.sh'
        $job | Should -Match 'MERGE_GROUP_BASE_SHA: \$\{\{ github\.event\.merge_group\.base_sha \}\}'
    }

    It 'builds CMS before unit tests on relevant PRs and merge groups, leaving shared tests to DMS' {
        $script:workflow | Should -Match '(?m)^  merge_group:\s+types:\s+- checks_requested$'
        $script:workflow | Should -Not -Match 'dotnet test .*EdFi\.TimingAnalyzers\.Tests\.Unit'
        $lines = (Get-JobBlock 'run-unit-tests') -split '\r?\n'
        $build = $lines.IndexOf('        run: ./build-config.ps1 Build -Configuration ${{ env.CONFIGURATION }}')
        $test = $lines.IndexOf('        run: ./build-config.ps1 UnitTest -Configuration ${{ env.CONFIGURATION }}')
        $build | Should -BeGreaterThan 0
        $lines[$build - 1] | Should -Be '      - name: Build'
        $test | Should -BeGreaterThan $build
        $lines | Should -Not -Match 'continue-on-error:'
    }

    It '<Job> consumes config relevance and is required by the gate' -ForEach @(
        @{ Job = 'verify-security-metadata-tools' }
        @{ Job = 'run-unit-tests' }
        @{ Job = 'run-e2e-tests' }
    ) {
        $block = Get-JobBlock $Job
        $block | Should -Match '(?m)^    needs: detect-fresh-build-changes$'
        $block | Should -Match "github.event_name != 'pull_request' \|\|\s+needs.detect-fresh-build-changes.outputs.config_relevant == 'true'"
        (Get-JobBlock 'config-ci-gate') | Should -Match "(?m)^      - $Job$"
    }

    It 'supplies both Upgrade811 admin connections to the general integration step' {
        $job = Get-JobBlock 'run-integration-tests'
        $step = [regex]::Match($job, '(?ms)^      - name: Run Integration Tests\r?\n.*?(?=^      - name:|\z)').Value
        ($step -cmatch '(?m)^          ConnectionStrings__PostgresAdmin: "Host=localhost;Port=5432;Username=postgres;Database=postgres"\r?$') |
            Should -BeTrue -Because 'PostgreSQL fixtures use the trust-authenticated service on localhost'
        ($step -cmatch '(?m)^          ConnectionStrings__MssqlAdmin: "Server=localhost,1433;.+') |
            Should -BeTrue -Because 'SQL Server fixtures use the SQL Server service on localhost'
    }

    It 'runs the DmsProvisioning category only in dedicated provisioning lanes' {
        (Get-JobBlock 'run-integration-tests') | Should -Match "build-config\.ps1 IntegrationTest .*-IntegrationTestFilter 'Category!=DmsProvisioning'"
        $postgres = Get-JobBlock 'run-dms-provisioning-integration-tests'
        $mssql = Get-JobBlock 'run-dms-provisioning-integration-tests-mssql'
        $postgres | Should -Match '--filter "Category=DmsProvisioning&Category!=DmsProvisioningCrossEngine"'
        $postgres | Should -Match 'DMS_PROVISIONING_TEST_PROJECT: .*Backend\.Postgresql\.Tests\.Integration\.csproj'
        $mssql | Should -Match 'DMS_PROVISIONING_TEST_PROJECT: .*Backend\.Mssql\.Tests\.Integration\.csproj'
        $mssql | Should -Match '(?m)^      - \*run-dms-provisioning-tests$'
        foreach ($lane in @('run-dms-provisioning-integration-tests', 'run-dms-provisioning-integration-tests-mssql', 'run-dms-provisioning-integration-tests-cross-engine')) {
            (Get-JobBlock 'event_file') | Should -Match "needs: \[.*\b$lane(?:,|\])"
            (Get-JobBlock 'config-ci-gate') | Should -Match "(?m)^      - $lane$"
        }
        $postgres | Should -Match '(?m)^    needs: detect-fresh-build-changes$'
        $postgres | Should -Match 'ConnectionStrings__PostgresqlDmsAdmin:'
        $postgres | Should -Match 'DMS_PROVISIONING_PSQL_PATH:'
        $postgres | Should -Not -Match 'build-cms-mssql-templates|ConnectionStrings__MssqlDmsAdmin'
        $mssql | Should -Match 'ConnectionStrings__MssqlDmsAdmin:'
        $mssql | Should -Match 'ConnectionStrings__MssqlAdmin:'
        $cmsAdmin = [regex]::Match($mssql, '(?m)^      ConnectionStrings__MssqlAdmin: (.+)$').Groups[1].Value
        $targetAdmin = [regex]::Match($mssql, '(?m)^      ConnectionStrings__MssqlDmsAdmin: (.+)$').Groups[1].Value
        ($cmsAdmin -ceq $targetAdmin) | Should -BeTrue -Because 'CMS fixtures must use the same isolated SQL test server'
        ($targetAdmin -match '^"Server=tcp:127\.0\.0\.1,1433;') | Should -BeTrue -Because 'managed physical admission requires an explicit TCP endpoint'
        $mssql | Should -Match 'DMS_PROVISIONING_MSSQL_STAGING_SERVER_PATH:'
        $mssql | Should -Match 'DMS_PROVISIONING_MSSQL_STAGING_PATH=\$staging" >> "\$GITHUB_ENV"'
    }

    It 'runs the cross-engine provisioning fixtures only in the lane that holds both engines' {
        $cross = Get-JobBlock 'run-dms-provisioning-integration-tests-cross-engine'
        $postgres = Get-JobBlock 'run-dms-provisioning-integration-tests'
        $mssql = Get-JobBlock 'run-dms-provisioning-integration-tests-mssql'
        $cross | Should -Match '--filter "Category=DmsProvisioningCrossEngine"'
        # The same category name the fixtures carry, so a rename cannot silently empty the lane.
        $cross | Should -Match 'DMS_PROVISIONING_TEST_PROJECTS: .*Backend\.Postgresql\.Tests\.Integration\.csproj;.*Backend\.Mssql\.Tests\.Integration\.csproj'
        $constant = Get-Content (Join-Path $script:repoRoot 'src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/DataStoreProvisioning/Packaging/DmsProvisioningLaneRequirement.cs') -Raw
        $constant | Should -Match 'CrossEngineCategory = "DmsProvisioningCrossEngine"'
        # Both single-engine lanes skip it: the PostgreSQL lane by its own filter, the MSSQL lane by
        # sharing that filter step.
        $postgres | Should -Match 'Category!=DmsProvisioningCrossEngine'
        $mssql | Should -Match '(?m)^      - \*run-dms-provisioning-tests$'
        foreach ($setting in @(
                'ConnectionStrings__PostgresqlDmsAdmin:', 'ConnectionStrings__MssqlDmsAdmin:', 'ConnectionStrings__MssqlAdmin:',
                'DMS_PROVISIONING_PSQL_PATH:', 'DMS_PROVISIONING_MSSQL_STAGING_SERVER_PATH:', 'POSTGRESQL_TEMPLATE_PACKAGE_VERSION:')) {
            $cross | Should -Match ([regex]::Escape($setting))
        }
        foreach ($step in @(
                'install-psql-dms-provisioning', 'download-postgresql-templates-dms-provisioning',
                'prepare-staging-dms-provisioning', 'start-sql-server-dms-provisioning',
                'download-mssql-templates-dms-provisioning', 'check-mssql-templates-dms-provisioning')) {
            $cross | Should -Match "(?m)^      - \*$step$"
            $workflow | Should -Match "(?m)^      - &$step$"
        }
        # Each engine's packages carry the hash their single-engine lane expects.
        $hashPattern = 'DMS_EXPECTED_EFFECTIVE_SCHEMA_HASH: "([0-9a-f]{64})"'
        $postgresHash = [regex]::Match($postgres, $hashPattern).Groups[1].Value
        $mssqlHash = [regex]::Match($mssql, $hashPattern).Groups[1].Value
        $postgresHash | Should -Not -BeNullOrEmpty
        $mssqlHash | Should -Not -BeNullOrEmpty
        $cross | Should -Match "DMS_EXPECTED_EFFECTIVE_SCHEMA_HASH_POSTGRESQL: `"$postgresHash`""
        $cross | Should -Match "DMS_EXPECTED_EFFECTIVE_SCHEMA_HASH_MSSQL: `"$mssqlHash`""
        $cross | Should -Match 'needs: \[detect-fresh-build-changes, build-cms-mssql-templates\]'
        $cross | Should -Match "needs.detect-fresh-build-changes.outputs.mssql_template_relevant == 'true'"
        # Both package sets land in one directory, with the PostgreSQL download first.
        $workflow.IndexOf('*download-postgresql-templates-dms-provisioning') | Should -BeLessThan $workflow.IndexOf('*check-mssql-templates-dms-provisioning')
    }

    It 'gives SQL Server read access to the staging directory through the runner group only' {
        $job = Get-JobBlock 'run-dms-provisioning-integration-tests-mssql'
        $job | Should -Match 'chmod 2750 "\$staging"'
        $job | Should -Match '--group-add "\$\(id -g\)"'
        $job | Should -Match '--volume "\$DMS_PROVISIONING_MSSQL_STAGING_PATH:\$DMS_PROVISIONING_MSSQL_STAGING_SERVER_PATH"'
    }

    It 'downloads the two released PostgreSQL templates pinned by SHA-256' {
        $job = Get-JobBlock 'run-dms-provisioning-integration-tests'
        $job | Should -Match '_packaging/EdFi%40Release/nuget/v3/index\.json'
        $pins = [regex]::Matches($job, '(?m)^\s+"EdFi\.Api\.(Minimal|Populated)\.Template\.(PostgreSql|MsSql)\.5\.2\.0" = "[0-9a-f]{64}"$')
        @($pins | ForEach-Object { "$($_.Groups[1].Value)/$($_.Groups[2].Value)" } | Sort-Object -Unique) |
            Should -Be @('Minimal/PostgreSql', 'Populated/PostgreSql')
        $job | Should -Match 'if \(\$actual -ne \$expected\[\$id\]\)'
    }

    It 'requires both native same-run MSSQL package builds before exercising live CMS restore' {
        $producer = Get-JobBlock 'build-cms-mssql-templates'
        $producer | Should -Match '(?m)^    needs: detect-fresh-build-changes$'
        $producer | Should -Match 'kind: \[Minimal, Populated\]'
        $producer | Should -Match 'bootstrap-local-dms\.ps1 -DatabaseEngine mssql'
        $producer | Should -Match 'Build-TemplateNuGetPackage'
        $producer | Should -Not -Match 'secrets\.|packages: write|id-token: write|contents: write'

        $consumer = Get-JobBlock 'run-dms-provisioning-integration-tests-mssql'
        $consumer | Should -Match 'needs: \[detect-fresh-build-changes, build-cms-mssql-templates\]'
        foreach ($job in @($producer, $consumer)) {
            $job | Should -Match "github.event_name != 'pull_request' \|\|\s+needs.detect-fresh-build-changes.outputs.config_relevant == 'true' \|\|\s+needs.detect-fresh-build-changes.outputs.mssql_template_relevant == 'true'"
        }
        (Get-JobBlock 'config-ci-gate') | Should -Match '(?m)^      - build-cms-mssql-templates$'
        $consumer | Should -Match 'pattern: cms-mssql-\*-template'
        $consumer | Should -Match 'Get-FileHash -Algorithm SHA256 .+\.Hash -cne \$expected'
        $consumer | Should -Match 'foreach \(\$kind in "Minimal", "Populated"\)'
    }

    It 'runs versioning and workflow tests plus the reusable local package smoke without publication' {
        $job = Get-JobBlock 'verify-security-metadata-tools'
        $job | Should -Match 'fetch-depth: 0'
        $job | Should -Match 'Get-VersionNumber -projectPrefix "cs"'
        $job | Should -Match 'eng/ci/tests/SecurityMetadataToolsVersioning.Tests.ps1'
        $job | Should -Match 'eng/ci/tests/ConfigPullRequestWorkflow.Tests.ps1'
        $job | Should -Match 'Test-SecurityMetadataToolsPackage.ps1 -AppVersion ''\$\{\{ steps.versions.outputs.dms-v \}\}'''
        $job | Should -Not -Match 'secrets\.|packages: write|id-token: write|\bPush\b|Invoke-Promote'
        (Get-JobBlock 'event_file') | Should -Match 'needs: \[.*verify-security-metadata-tools'
    }

    It 'keeps the upload scenario in the existing unfiltered CMS E2E lane' {
        $job = Get-JobBlock 'run-e2e-tests'
        $job | Should -Match './build-config.ps1 E2ETest '
        $job | Should -Not -Match '-E2ETestFilter'
        $feature = Get-Content (Join-Path $script:repoRoot 'src/config/tests/EdFi.DmsConfigurationService.Tests.E2E/Features/ClaimsManagement.feature') -Raw
        $feature | Should -Match '@SecurityMetadataTools\s+Scenario: 07 '
    }

    It 'runs only the bounded policy scenarios sequentially in <Job>' -ForEach @(
        @{ Job = 'run-e2e-tests'; Backend = 'postgresql'; Environment = './.env.config.e2e'; Expected = @('Hybrid/5.2', 'Hybrid/6.1', 'Filesystem/5.2', 'Upload/5.2', 'Drift/5.2') }
        @{ Job = 'run-e2e-tests-mssql'; Backend = 'mssql'; Environment = './.env.config.mssql.e2e'; Expected = @('Hybrid/5.2', 'Drift/5.2') }
    ) {
        $job = Get-JobBlock $Job
        $steps = @([regex]::Matches($job, '(?ms)^      - name: .*?(?=^      - name:|\z)') | ForEach-Object Value)
        $scenarios = @($steps | Where-Object { $_ -match 'run: >-\s+\./eng/docker-compose/tests/cms-isolation/Invoke-IsolatedConfigE2E.ps1' })
        $actual = @($scenarios | ForEach-Object {
            $_ | Should -Match "if: matrix.identityprovider == 'self-contained'"
            $_ | Should -Match '-SkipDockerBuild'
            $_ | Should -Match ('-EnvironmentFile ' + [regex]::Escape($Environment))
            $_ | Should -Not -Match 'continue-on-error|Start-Job|ForEach-Object.*-Parallel'
            $_ | Should -Match '-SecurityMetadataToolsScenario (\w+) -DataStandardVersion ([\d.]+)'
            $match = [regex]::Match($_, '-SecurityMetadataToolsScenario (\w+) -DataStandardVersion ([\d.]+)')
            "$($match.Groups[1].Value)/$($match.Groups[2].Value)"
        })
        $actual | Should -Be $Expected
        $tags = @($steps | Where-Object { $_ -match 'run: docker tag ed-fi-api-config-local:latest ed-fi-api-config-cms-e2e-isolated:latest' })
        $tags.Count | Should -Be 1
        $tags[0] | Should -Match "if: matrix.identityprovider == 'self-contained'"
        $teardown = @($steps | Where-Object { $_ -match '- name: Stop Ordinary Config Stack Before Isolated Policy Scenarios' })
        $teardown.Count | Should -Be 1
        $teardown[0] | Should -Match "if: matrix.identityprovider == 'self-contained'"
        $teardown[0] | Should -Match 'working-directory: eng/docker-compose'
        $teardown[0] | Should -Match ('run: ./start-local-config.ps1 -d -v -EnvironmentFile ' + [regex]::Escape($Environment))
        $job.IndexOf('./build-config.ps1 E2ETest') | Should -BeLessThan $job.IndexOf($teardown[0])
        $job.IndexOf($teardown[0]) | Should -BeLessThan $job.IndexOf($tags[0])
        $job.IndexOf($tags[0]) | Should -BeLessThan $job.IndexOf($scenarios[0])
        $upload = @($steps | Where-Object { $_ -match '- name: Upload Test Results' })
        $upload.Count | Should -Be 1
        $upload[0] | Should -Match 'if: always\(\)'
        $upload[0] | Should -Match ('name: E2E Test Results - ' + $Backend + ' - \$\{\{ matrix.identityprovider \}\}')
        $upload[0] | Should -Match ('TestResults/cms-isolation/' + $Backend + '/\*\*')
        $upload[0] | Should -Match '\*\*/\*\.trx'
        $upload[0] | Should -Not -Match 'overwrite: true'
        $logs = @($steps | Where-Object { $_ -match '- name: Upload Logs' })
        $logs.Count | Should -Be 1
        $logs[0] | Should -Match ('TestResults/cms-isolation/' + $Backend + '/\*\*/\*\.log')
    }

    It 'uses the PostgreSQL job release version source only for installed Drift' {
        $job = Get-JobBlock 'run-e2e-tests'
        $job | Should -Match 'uses: actions/checkout@[^\r\n]+\s+with:\s+(?:#[^\r\n]+\s+)?fetch-depth: 0'
        $job | Should -Match 'id: versions\s+run: \|\s+Import-Module ./package-helpers.psm1\s+Get-VersionNumber -projectPrefix "cs"'
        $job | Should -Match '-SecurityMetadataToolsScenario Drift -DataStandardVersion 5.2\s+-UseInstalledTool -AppVersion ''\$\{\{ steps.versions.outputs.dms-v \}\}'''
        [regex]::Matches($job, '-UseInstalledTool').Count | Should -Be 1
        (Get-JobBlock 'run-e2e-tests-mssql') | Should -Not -Match '-UseInstalledTool|-AppVersion'
        (Get-JobBlock 'run-e2e-tests-mssql') | Should -Match '-E2ETestFilter "TestCategory=MssqlRepresentative"'
        (Get-JobBlock 'run-e2e-tests-mssql-multitenant') | Should -Not -Match 'Invoke-IsolatedConfigE2E'
    }

    It 'requires launcher Pester tests to execute and pass (<Outcome>)' -ForEach @(
        @{ Outcome = 'passed'; Reject = $false }
        @{ Outcome = 'missing'; Reject = $true }
        @{ Outcome = 'zero'; Reject = $true }
        @{ Outcome = 'failed'; Reject = $true }
        @{ Outcome = 'skipped'; Reject = $true }
        @{ Outcome = 'container failure'; Reject = $true }
        @{ Outcome = 'block failure'; Reject = $true }
    ) {
        $job = Get-JobBlock 'run-parity-pester-tests'
        $step = [regex]::Match($job, '(?ms)^      - name: Run Isolated Config E2E Launcher Tests\r?\n.*?(?=^      - name:|\z)').Value
        $step | Should -Not -BeNullOrEmpty
        $body = [regex]::Match($step, '(?ms)^        run: \|\r?\n(?<body>.*)').Groups['body'].Value -replace '(?m)^          ', ''
        $script:launcherPesterResult = if ($Outcome -eq 'missing') { $null } else {
            [pscustomobject]@{
                TotalCount = $(if ($Outcome -eq 'zero') { 0 } else { 1 })
                FailedContainersCount = [int]($Outcome -eq 'container failure')
                FailedBlocksCount = [int]($Outcome -eq 'block failure')
                Tests = @([pscustomobject]@{ Result = $(switch ($Outcome) { 'skipped' { 'Skipped' }; 'failed' { 'Failed' }; default { 'Passed' } }) })
            }
        }
        Mock Invoke-Pester { $script:launcherPesterResult }
        $invoke = { & ([scriptblock]::Create($body)) }
        if ($Reject) { $invoke | Should -Throw '*did not all execute and pass*' }
        else { $invoke | Should -Not -Throw }
        Should -Invoke Invoke-Pester -Times 1 -Exactly -ParameterFilter {
            $Path -eq 'eng/docker-compose/tests/cms-isolation/Invoke-IsolatedConfigE2E.Tests.ps1' -and $PassThru
        }
    }

    It 'fails the actual aggregate gate when package validation is <Result>' -ForEach @(
        @{ Result = 'failure' }
        @{ Result = 'cancelled' }
    ) {
        { Invoke-ConfigGate -PackageResult $Result } | Should -Throw '*verify-security-metadata-tools*'
    }

    It 'fails the actual aggregate gate when the CMS build job fails' {
        $gate = (Get-JobBlock 'config-ci-gate') -split '\r?\n'
        $gate | Should -Contain '    if: always() && github.event.pull_request.draft != true'
        $gate | Should -Contain '          NEEDS_JSON: ${{ toJSON(needs) }}'
        { Invoke-ConfigGate -UnitResult 'failure' } | Should -Throw '*run-unit-tests (failure)*'
    }

    It 'accepts <Result> from the package job' -ForEach @(
        @{ Result = 'success' }
        @{ Result = 'skipped' }
    ) {
        { Invoke-ConfigGate -PackageResult $Result } | Should -Not -Throw
    }
}
