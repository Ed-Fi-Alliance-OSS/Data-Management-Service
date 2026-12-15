# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Pester stubs intentionally keep production-compatible signatures.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseSingularNouns', '', Justification = 'Pester stubs intentionally shadow production plural-noun helpers.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', '', Justification = 'Pester stubs accept the production -MssqlPassword parameter and record fake test values.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingUsernameAndPasswordParams', '', Justification = 'Pester stubs accept the production -MssqlPassword and -PostgresUser parameters and record fake test values.')]
param()

# Exact workspace ownership, recorded at creation. Fixtures below stage copies of repository
# scripts and modules inside temp workspaces this run creates, and EXECUTING a staged script
# imports env-utility (and siblings) from the staged path - module-table instances that outlive
# the deleted workspace and break any later suite in the same session that binds -ModuleName
# mocks. The file-level cleanup at the bottom may unload ONLY module instances rooted beneath a
# workspace this same run created and recorded through this registrar. Nothing else establishes
# ownership: not a directory-name prefix, not a module name, not living under the system temp
# directory - a caller-owned module beneath a lookalike-named directory is not this file's to
# touch, and the whole-file lifecycle tests at the bottom pin exactly that.
BeforeAll {
    $script:ownedWorkspaceRoot = [System.Collections.Generic.List[string]]::new()
    function script:Register-OwnedWorkspaceRoot {
        param([Parameter(Mandatory)] [string]$Path)
        $script:ownedWorkspaceRoot.Add([System.IO.Path]::GetFullPath($Path))
    }
}

Describe "DMS-1153 bootstrap entry-point and IDE workflow" {
    BeforeAll {
        $script:sourceRepoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../.."))
        $script:sourceDockerComposeRoot = Join-Path $script:sourceRepoRoot "eng/docker-compose"

        function script:Get-DeclaredScriptParameters {
            param(
                [string]$Path
            )

            $tokens = $null
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
            if ($errors.Count -gt 0) {
                throw "Failed to parse $Path"
            }

            return @(
                $ast.ParamBlock.Parameters |
                    ForEach-Object { $_.Name.VariablePath.UserPath } |
                    Select-Object -Unique
            )
        }

        function script:New-TestDirectory {
            $path = Join-Path ([System.IO.Path]::GetTempPath()) "dms-1153-$([Guid]::NewGuid().ToString('N'))"
            New-Item -ItemType Directory -Path $path -Force | Out-Null
            # Recorded before any staged code can import from it: this exact root is what the
            # file-level cleanup is allowed to unload module instances from.
            Register-OwnedWorkspaceRoot -Path $path
            return $path
        }

        function script:Copy-DockerComposeFile {
            param(
                [string]$FileName,
                [string]$Destination
            )
            Copy-Item -LiteralPath (Join-Path $script:sourceDockerComposeRoot $FileName) -Destination $Destination
            if ($FileName -in @('start-local-dms.ps1', 'start-published-dms.ps1')) {
                # These fixtures exercise ordinary startup/teardown with no retained CDC deployment.
                # CDC deployment discovery and governance have their own production-module suite.
                @'
function Test-CdcInfrastructureInvocation { return $false }
function Test-CdcDeployment { param($Project) return $false }
function Assert-CdcUnregisteredInfrastructure { param($Project) }
function Test-CdcBootstrapWorkspaceProtected { param($BootstrapRoot) return $false }
Export-ModuleMember -Function Test-CdcInfrastructureInvocation, Test-CdcDeployment, Assert-CdcUnregisteredInfrastructure, Test-CdcBootstrapWorkspaceProtected
'@ | Set-Content -LiteralPath (Join-Path $Destination 'cdc-lifecycle.psm1')
            }
        }

        function script:New-IsolatedBootstrapRepo {
            $repoRoot = New-TestDirectory
            $dockerComposeRoot = Join-Path $repoRoot "eng/docker-compose"
            $engRoot = Join-Path $repoRoot "eng"
            New-Item -ItemType Directory -Path $dockerComposeRoot -Force | Out-Null
            New-Item -ItemType Directory -Path $engRoot -Force | Out-Null

            foreach ($fileName in @(
                "bootstrap-wrapper.psm1",
                "bootstrap-local-dms.ps1",
                "bootstrap-published-dms.ps1",
                "bootstrap-schema-catalog.psm1",
                # The wrapper always composes the local-bootstrap data-standard overlay
                # (default 5.2) onto the base env via env-utility, so every wrapper
                # invocation needs the utility module and the overlay files.
                "env-utility.psm1",
                # The real start scripts (copied into this fixture by contexts that run them)
                # import the shared Compose-equivalent resolver from this module.
                "database-safety.psm1",
                ".env.bootstrap.ds52",
                ".env.bootstrap.ds61",
                # A -DatabaseEngine mssql wrapper run composes this engine overlay onto the base
                # env before any phase command, so the fixture needs it to reach the phase scripts.
                ".env.mssql"
            )) {
                Copy-DockerComposeFile -FileName $fileName -Destination $dockerComposeRoot
            }
            Copy-Item `
                -LiteralPath (Join-Path $script:sourceRepoRoot "eng/schema-package-utility.psm1") `
                -Destination (Join-Path $engRoot "schema-package-utility.psm1")

            # The wrapper formats the -AddSmokeTestCredentials summary with the real smoke-test module,
            # imported from its repository-relative path; that module imports Dms-Management.psm1.
            $smokeModuleRoot = Join-Path $engRoot "smoke_test/modules"
            New-Item -ItemType Directory -Path $smokeModuleRoot -Force | Out-Null
            Copy-Item -LiteralPath (Join-Path $script:sourceRepoRoot "eng/smoke_test/modules/SmokeTest.psm1") -Destination $smokeModuleRoot
            Copy-Item -LiteralPath (Join-Path $script:sourceRepoRoot "eng/Dms-Management.psm1") -Destination $engRoot

            $envFile = Join-Path $dockerComposeRoot ".env.example"
            @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
"@ | Set-Content -LiteralPath $envFile -Encoding utf8

            return [pscustomobject]@{
                RepoRoot         = $repoRoot
                DockerComposeRoot = $dockerComposeRoot
                BootstrapRoot    = Join-Path $dockerComposeRoot ".bootstrap"
                EnvFile          = $envFile
                WrapperScript    = Join-Path $dockerComposeRoot "bootstrap-local-dms.ps1"
                PublishedWrapperScript = Join-Path $dockerComposeRoot "bootstrap-published-dms.ps1"
            }
        }

        function script:New-BootstrapManifestFile {
            param(
                [Parameter(Mandatory)]
                [string]$DockerComposeRoot
            )

            $bootstrapRoot = Join-Path $DockerComposeRoot ".bootstrap"
            New-Item -ItemType Directory -Path $bootstrapRoot -Force | Out-Null

            $manifest = [ordered]@{
                version = 1
                schema  = [ordered]@{
                    selectionMode       = "ApiSchemaPath"
                    selectedExtensions  = @()
                    effectiveSchemaHash = "abc123"
                    workspaceFingerprint = "0000000000000000000000000000000000000000000000000000000000000000"
                    apiSchemaManifestPath = "ApiSchema/bootstrap-api-schema-manifest.json"
                }
                claims  = [ordered]@{
                    mode                      = "Embedded"
                    directory                 = "claims"
                    fingerprint               = "def456"
                    expectedVerificationChecks = @()
                }
                seed    = [ordered]@{
                    extensionNamespacePrefixes = @()
                }
            }
            $manifestPath = Join-Path $bootstrapRoot "bootstrap-manifest.json"
            $manifest | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $manifestPath -Encoding utf8
            return $manifestPath
        }

        # ---------------------------------------------------------------------------
        # Call-recording stub factory: writes one line per phase invocation with all
        # bound parameters in a machine-readable key=value format.
        # ---------------------------------------------------------------------------
        function script:New-RecordingStartScript {
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath,

                # When supplied, each invocation also records the forwarded engine and
                # -SeparateConfigDatabase state to this separate file. Deliberately not the shared
                # call log: several tests assert that log's exact line count and ordering.
                [string]$ForwardLogPath,

                [ValidateSet("start-local-dms.ps1", "start-published-dms.ps1")]
                [string]$FileName = "start-local-dms.ps1"
            )

            $scriptPath = Join-Path $Directory $FileName
            $forwardRecording = if ([string]::IsNullOrWhiteSpace($ForwardLogPath)) {
                ""
            }
            else {
                "Add-Content -LiteralPath '$ForwardLogPath' -Value `"`$label engine=`$DatabaseEngine separate=`$(`$SeparateConfigDatabase.IsPresent)`""
            }
            @"
param(
    [switch] `$InfraOnly,
    [switch] `$DmsOnly,
    [switch] `$r,
    [switch] `$EnableConfig,
    [switch] `$SuppressWriterGuidance,
    [string] `$EnvironmentFile,
    [string] `$IdentityProvider,
    [string] `$DmsBaseUrl,
    [string] `$DatabaseEngine,
    [switch] `$SeparateConfigDatabase,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
`$hasDmsBaseUrl = `$PSBoundParameters.ContainsKey('DmsBaseUrl') -and -not [string]::IsNullOrWhiteSpace(`$DmsBaseUrl)
`$label = if (`$InfraOnly -and `$hasDmsBaseUrl) { "start-infra-healthwait" }
          elseif (`$InfraOnly) { "start-infra" }
          elseif (`$DmsOnly)  { "start-dms" }
          else                { "start-legacy" }
Add-Content -LiteralPath '$CallLogPath' -Value "`$label DmsBaseUrl=`$DmsBaseUrl rebuild=`$(`$r.IsPresent) writerGuidanceSuppressed=`$(`$SuppressWriterGuidance.IsPresent)"
if (`$InfraOnly -and -not `$hasDmsBaseUrl -and -not `$SuppressWriterGuidance) {
    Write-Output "Infrastructure phase complete. DMS service was not started."
}
$forwardRecording
"@ | Set-Content -LiteralPath $scriptPath -Encoding utf8
            return $scriptPath
        }

        function script:New-RecordingConfigureScript {
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath,

                [long[]]$DataStoreIds = @(42),

                # Shape of the returned result, mirroring configure-local-data-store.ps1: a tenant,
                # school-year route contexts for data stores 101/2024 and 102/2025, and - like the real
                # phase - a synthetic SmokeTestCredential only when -AddSmokeTestCredentials is bound,
                # unless -OmitSmokeTestCredential models a phase that breaks that contract.
                [string]$Tenant = "",

                [switch]$SchoolYearContexts,

                [switch]$OmitSmokeTestCredential,

                # Writes a stray success-stream value before the result, breaking the one-result contract.
                [switch]$ExtraOutput
            )

            $idsJson = ($DataStoreIds | ForEach-Object { "[long]$_" }) -join ', '
            $extraOutputLine = if ($ExtraOutput) { "'stray-configure-output'" } else { "" }
            $routeContexts = if ($SchoolYearContexts) {
                "@([pscustomobject]@{ DataStoreId = [long]101; ContextKey = 'schoolYear'; ContextValue = '2024' }, [pscustomobject]@{ DataStoreId = [long]102; ContextKey = 'schoolYear'; ContextValue = '2025' })"
            }
            else {
                "@()"
            }
            $smokeCredentialCondition = if ($OmitSmokeTestCredential) { "`$false" } else { "`$AddSmokeTestCredentials" }
            $scriptPath = Join-Path $Directory "configure-local-data-store.ps1"
            @"
param(
    [string] `$EnvironmentFile,
    [switch] `$NoDataStore,
    [switch] `$AddSmokeTestCredentials,
    [string] `$SchoolYearRange,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$CallLogPath' -Value "configure smoke=`$AddSmokeTestCredentials"
$extraOutputLine
`$result = [pscustomobject]@{
    DataStoreIds              = [long[]] @($idsJson)
    SelectedDataStoreIds      = [long[]] @($idsJson)
    RouteContexts             = $routeContexts
    Tenant                    = '$Tenant'
    SchoolYears               = [int[]] @()
    HasRouteQualifiedDataStores = `$$([bool]$SchoolYearContexts)
}
if ($smokeCredentialCondition) {
    `$result | Add-Member -NotePropertyName SmokeTestCredential -NotePropertyValue ([pscustomobject][ordered]@{ Key = 'SYNTH-KEY-1292'; Secret = 'SYNTH`$SECRET-1292'; ApplicationName = 'Smoke Test Application' })
}
`$result
"@ | Set-Content -LiteralPath $scriptPath -Encoding utf8
            return $scriptPath
        }

        function script:New-RecordingProvisionScript {
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath,

                # When supplied, the bound -DatabaseEngine is recorded to this separate file.
                # Deliberately not the shared call log: several tests assert that log's exact line
                # count and ordering, so adding a line there would break them.
                [string]$EngineLogPath,

                # When supplied, the bound -SeparateConfigDatabase state is recorded to this separate
                # file, for the same reason the engine log is kept out of the shared call log.
                [string]$ForwardLogPath
            )

            $scriptPath = Join-Path $Directory "provision-dms-schema.ps1"
            $engineRecording = if ([string]::IsNullOrWhiteSpace($EngineLogPath)) {
                ""
            }
            else {
                "Add-Content -LiteralPath '$EngineLogPath' -Value `"provision-engine=`$DatabaseEngine`""
            }
            $forwardRecording = if ([string]::IsNullOrWhiteSpace($ForwardLogPath)) {
                ""
            }
            else {
                "Add-Content -LiteralPath '$ForwardLogPath' -Value `"provision separate=`$(`$SeparateConfigDatabase.IsPresent)`""
            }
            @"
param(
    [string] `$EnvironmentFile,
    [long[]] `$DataStoreId,
    [string] `$DatabaseEngine,
    [switch] `$SeparateConfigDatabase,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$CallLogPath' -Value "provision"
$engineRecording
$forwardRecording
"@ | Set-Content -LiteralPath $scriptPath -Encoding utf8
            return $scriptPath
        }

        function script:New-RecordingSeedScript {
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath
            )

            $scriptPath = Join-Path $Directory "load-dms-seed-data.ps1"
            @"
param(
    [string] `$EnvironmentFile,
    [string] `$DmsBaseUrl,
    [string] `$IdentityProvider,
    [long[]] `$DataStoreId,
    [int[]]  `$SchoolYear,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$CallLogPath' -Value "seed DmsBaseUrl=`$DmsBaseUrl"
"@ | Set-Content -LiteralPath $scriptPath -Encoding utf8
            return $scriptPath
        }

        function script:New-SchemaOnlyBootstrapManifestFile {
            # A manifest written by prepare-dms-schema.ps1 alone: schema section present, no
            # claims/seed. Models the incomplete state the wrapper must complete before infrastructure.
            param(
                [Parameter(Mandatory)]
                [string]$DockerComposeRoot
            )

            $bootstrapRoot = Join-Path $DockerComposeRoot ".bootstrap"
            New-Item -ItemType Directory -Path $bootstrapRoot -Force | Out-Null

            $overlayContent = Get-Content -LiteralPath (Join-Path $DockerComposeRoot ".env.bootstrap.ds52") -Raw
            $packagesJson = [regex]::Match(
                $overlayContent,
                "(?ms)^[ \t]*SCHEMA_PACKAGES='(?<value>\[.*?\])'"
            ).Groups["value"].Value
            $selectedPackages = @(
                ($packagesJson | ConvertFrom-Json) |
                    ForEach-Object { "$($_.name)@$($_.version)" }
            )

            $manifest = [ordered]@{
                version = 1
                schema  = [ordered]@{
                    selectionMode        = "Standard"
                    selectedExtensions   = @("tpdm")
                    selectedPackages     = $selectedPackages
                    effectiveSchemaHash  = "abc123"
                    workspaceFingerprint = "0000000000000000000000000000000000000000000000000000000000000000"
                    apiSchemaManifestPath = "ApiSchema/bootstrap-api-schema-manifest.json"
                }
            }
            $manifestPath = Join-Path $bootstrapRoot "bootstrap-manifest.json"
            $manifest | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $manifestPath -Encoding utf8
            return $manifestPath
        }

        function script:New-RecordingPrepareScripts {
            # Call-recording stubs for the two staging phase scripts: each appends a single line so
            # tests can assert which staging phases ran and in what order relative to the start phase.
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath
            )

            @"
param([Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$CallLogPath' -Value "prepare-schema"
"@ | Set-Content -LiteralPath (Join-Path $Directory "prepare-dms-schema.ps1") -Encoding utf8

            @"
param([Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$CallLogPath' -Value "prepare-claims"
"@ | Set-Content -LiteralPath (Join-Path $Directory "prepare-dms-claims.ps1") -Encoding utf8
        }

        function script:New-RecordingTeardownStartScript {
            # Call-recording start-local-dms.ps1 stub for teardown delegation tests. Captures the
            # teardown-relevant switches/values as an explicit key=value line so a test can tell
            # RemoveBootstrap=True apart from RemoveBootstrap=False (switch defaults to False when
            # the caller omits it). Anything outside the forwarded whitelist lands in the trailing
            # Rest= field via ValueFromRemainingArguments, so a test can assert excluded options
            # (seed, configure, IDE, -DataStandardVersion) never reach teardown. FailureMessage
            # models a failed teardown (the real start scripts throw when compose down fails) so
            # the entry script's error propagation can be exercised.
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath,

                [string]$FailureMessage
            )

            $failureStatement = if ($FailureMessage) { "throw '$FailureMessage'" } else { "" }
            $scriptPath = Join-Path $Directory "start-local-dms.ps1"
            @"
param(
    [switch] `$d,
    [switch] `$v,
    [switch] `$RemoveBootstrap,
    [string] `$EnvironmentFile,
    [string] `$IdentityProvider,
    [switch] `$EnableKafkaUI,
    [switch] `$EnableSwaggerUI,
    [string] `$DatabaseEngine,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$CallLogPath' -Value "teardown d=`$d v=`$v RemoveBootstrap=`$RemoveBootstrap EnvironmentFile=`$EnvironmentFile IdentityProvider=`$IdentityProvider EnableKafkaUI=`$EnableKafkaUI EnableSwaggerUI=`$EnableSwaggerUI DatabaseEngine=`$DatabaseEngine Rest=`$Rest"
$failureStatement
"@ | Set-Content -LiteralPath $scriptPath -Encoding utf8
            return $scriptPath
        }

        function script:Install-RestoreSequencingStub {
            # Global recording stubs for every bootstrap-restore function the wrapper's restore
            # branch calls, plus docker. The sandboxed fixture omits bootstrap-restore.psm1, so
            # the wrapper's guarded import is skipped and these globals resolve instead - the
            # same idiom as the docker stubs elsewhere in this file. Each stub appends one line
            # to the shared call log (a single ordered timeline with the phase-script stubs) and
            # returns canned data; names listed in -ThrowAt throw AFTER logging.
            param(
                [Parameter(Mandatory)]
                [string]$LogPath,

                [Parameter(Mandatory)]
                [string]$FixtureRoot,

                [string]$DockerComposeRoot = "",

                [string[]]$ThrowAt = @(),

                # The DownloadDirectory the package stub reports, as an HTTP-feed resolution does.
                [string]$DownloadDirectory = ""
            )

            $log = $LogPath
            # The MSSQL password each database helper receives goes to a side log, so the ordered
            # call log the sequencing tests match line by line stays unchanged.
            $passwordLog = "$LogPath.passwords"
            # Likewise the PostgreSQL administrator each helper, including preflight cleanup, receives.
            $postgresUserLog = "$LogPath.postgres-users"
            $packageDownloadDirectory = if ([string]::IsNullOrWhiteSpace($DownloadDirectory)) { $null } else { $DownloadDirectory }
            $root = $FixtureRoot
            $activeBootstrapRoot = if ([string]::IsNullOrWhiteSpace($DockerComposeRoot)) { "" } else { Join-Path $DockerComposeRoot ".bootstrap" }
            $throwSet = $ThrowAt
            $stubThrow = { param($name) if ($throwSet -contains $name) { throw "injected $name failure" } }.GetNewClosure()

            Set-Item function:global:Resolve-RestoreTargetDatabaseName {
                param($EnvironmentFile, $DatabaseEngine)
                Add-Content -LiteralPath $log -Value "restore:resolve-target engine=$DatabaseEngine"
                & $stubThrow "Resolve-RestoreTargetDatabaseName"
                "edfi_datamanagementservice"
            }.GetNewClosure()
            Set-Item function:global:Assert-RestoreTargetDatabaseNameSafe {
                param($DatabaseEngine, $TargetDatabaseName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName)
                Add-Content -LiteralPath $log -Value "restore:name-safety target=$TargetDatabaseName"
                & $stubThrow "Assert-RestoreTargetDatabaseNameSafe"
            }.GetNewClosure()
            Set-Item function:global:Find-RestoreTemplatePackage {
                param($EnvironmentValues, $RestoreTemplate, $DatabaseEngine, $PackageDirectory)
                Add-Content -LiteralPath $log -Value "restore:find template=$RestoreTemplate packagedir=[$PackageDirectory]"
                & $stubThrow "Find-RestoreTemplatePackage"
                [pscustomobject]@{ PackageId = "Test.Pkg"; PackageVersion = "1.0"; DataStandardVersion = "5.2.0"; PackagePath = "p"; DownloadDirectory = $packageDownloadDirectory }
            }.GetNewClosure()
            Set-Item function:global:Get-RestorePackageSha256 {
                param($Package)
                Add-Content -LiteralPath $log -Value "restore:hash"
                & $stubThrow "Get-RestorePackageSha256"
                ("aa" * 32)
            }.GetNewClosure()
            Set-Item function:global:Initialize-RestorePackageStage {
                param($Package, $PackageSha256, $DatabaseEngine, $RestoreTemplate)
                Add-Content -LiteralPath $log -Value "restore:stage"
                & $stubThrow "Initialize-RestorePackageStage"
                [pscustomobject]@{ StageDirectory = (Join-Path $root "stage"); PackagePath = "p"; PackageSha256 = ("aa" * 32); Manifest = [pscustomobject]@{ artifactSha256 = ("aa" * 32) }; ManifestPath = "m"; ArtifactPath = "a"; ArtifactSha256 = ("aa" * 32) }
            }.GetNewClosure()
            Set-Item function:global:New-RestoreCandidateWorkspace {
                param($EnvironmentFile)
                Add-Content -LiteralPath $log -Value "restore:candidate"
                & $stubThrow "New-RestoreCandidateWorkspace"
                $candidateDirectory = Join-Path $root "restore-candidate"
                New-Item -ItemType Directory -Path $candidateDirectory -Force | Out-Null
                [pscustomobject]@{ CandidateDirectory = $candidateDirectory; CandidateManifestPath = (Join-Path $candidateDirectory "bootstrap-manifest.json") }
            }.GetNewClosure()
            Set-Item function:global:Invoke-RestoreCandidateCrossCheck {
                param($Manifest, $CandidateDirectory, $DatabaseEngine, $StageDirectory)
                Add-Content -LiteralPath $log -Value "restore:crosscheck"
                & $stubThrow "Invoke-RestoreCandidateCrossCheck"
                [pscustomobject]@{ EffectiveSchemaHash = "h"; ApiSchemaFormatVersion = "1"; SelectedExtensions = @(); CoreProjectEndpointName = "ed-fi"; SchemaFilePaths = @() }
            }.GetNewClosure()
            Set-Item function:global:Assert-DmsComposeProjectStopped {
                param($ProjectName)
                Add-Content -LiteralPath $log -Value "restore:stop-proof project=$ProjectName"
                & $stubThrow "Assert-DmsComposeProjectStopped"
            }.GetNewClosure()
            Set-Item function:global:New-RestorePreflightEnvironment {
                param($EnvironmentFile, $DatabaseEngine, $TargetDatabaseName, $PostgresUser)
                Add-Content -LiteralPath $log -Value "restore:preflight-env"
                Add-Content -LiteralPath $postgresUserLog -Value "preflight-env user=[$PostgresUser]"
                & $stubThrow "New-RestorePreflightEnvironment"
                $preflightEnvironmentPath = Join-Path $root "preflight.env"
                Set-Content -LiteralPath $preflightEnvironmentPath -Value "POSTGRES_DB_NAME=edfi_dms_restore_preflight_0123456789ab" -Encoding utf8
                [pscustomobject]@{ EnvironmentFile = $preflightEnvironmentPath; PreflightDatabaseName = "edfi_dms_restore_preflight_0123456789ab"; IsDerived = $true }
            }.GetNewClosure()
            Set-Item function:global:Wait-RestorePostgresqlTcpReady {
                param($PostgresUser, $ContainerName)
                Add-Content -LiteralPath $log -Value "restore:tcp-ready"
                Add-Content -LiteralPath $postgresUserLog -Value "tcp-ready user=[$PostgresUser]"
                & $stubThrow "Wait-RestorePostgresqlTcpReady"
            }.GetNewClosure()
            Set-Item function:global:Assert-RestoreTargetSafety {
                param($DatabaseEngine, $TargetDatabaseName, $Manifest, $ContainerName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName, $MssqlPassword, $PostgresUser)
                Add-Content -LiteralPath $log -Value "restore:target-safety"
                Add-Content -LiteralPath $passwordLog -Value "target-safety password=[$MssqlPassword]"
                Add-Content -LiteralPath $postgresUserLog -Value "target-safety user=[$PostgresUser]"
                & $stubThrow "Assert-RestoreTargetSafety"
            }.GetNewClosure()
            Set-Item function:global:Invoke-RestoreScratchValidation {
                param($Stage, $CandidateFact, $RestoreTemplate, $DatabaseEngine, $MssqlPassword, $PostgresUser)
                Add-Content -LiteralPath $log -Value "restore:scratch template=$RestoreTemplate"
                Add-Content -LiteralPath $passwordLog -Value "scratch password=[$MssqlPassword]"
                Add-Content -LiteralPath $postgresUserLog -Value "scratch user=[$PostgresUser]"
                & $stubThrow "Invoke-RestoreScratchValidation"
                [pscustomobject]@{ PackageSourceIdentity = "11111111-1111-1111-1111-111111111111"; ScratchFacts = $null; ProjectSchemaNames = @("edfi") }
            }.GetNewClosure()
            Set-Item function:global:Remove-RestorePreflightDatabase {
                param($DatabaseEngine, $PreflightDatabaseName, $ContainerName, $PostgresUser)
                Add-Content -LiteralPath $log -Value "restore:preflight-drop name=[$PreflightDatabaseName]"
                Add-Content -LiteralPath $postgresUserLog -Value "preflight-drop user=[$PostgresUser]"
                & $stubThrow "Remove-RestorePreflightDatabase"
            }.GetNewClosure()
            Set-Item function:global:Stop-RestoreDatabaseOnlySlice {
                param($ProjectName, $DatabaseEngine, $EnvironmentFile)
                # Records the full shape so tests can prove the slice is stopped with the same
                # compose files/env file it was started with - never a bare compose call.
                $composeFiles = if ($DatabaseEngine -eq "mssql") { "mssql.compose.yml" } else { "postgresql.compose.yml" }
                Add-Content -LiteralPath $log -Value "restore:stop-db project=$ProjectName engine=$DatabaseEngine env=[$EnvironmentFile] files=[$composeFiles]"
                & $stubThrow "Stop-RestoreDatabaseOnlySlice"
            }.GetNewClosure()
            Set-Item function:global:Publish-RestoreCandidateWorkspace {
                param($CandidateDirectory)
                Add-Content -LiteralPath $log -Value "restore:publish"
                & $stubThrow "Publish-RestoreCandidateWorkspace"
                # Model the REAL whole-tree commit: the entire active .bootstrap tree is removed
                # and the candidate moves into place - so anything the wrapper left inside the
                # active tree (e.g. a derived env file) is genuinely gone afterwards.
                if (-not [string]::IsNullOrWhiteSpace($activeBootstrapRoot)) {
                    if (Test-Path -LiteralPath $activeBootstrapRoot) {
                        Remove-Item -LiteralPath $activeBootstrapRoot -Recurse -Force
                    }
                    if (Test-Path -LiteralPath $CandidateDirectory) {
                        Move-Item -LiteralPath $CandidateDirectory -Destination $activeBootstrapRoot
                    }
                }
                elseif (Test-Path -LiteralPath $CandidateDirectory) {
                    Remove-Item -LiteralPath $CandidateDirectory -Recurse -Force
                }
                [pscustomobject]@{ Replaced = $true; ActiveBootstrapRoot = $activeBootstrapRoot }
            }.GetNewClosure()
            Set-Item function:global:Invoke-RestoreTargetReplacement {
                param($Stage, $TargetDatabaseName, $PackageSourceIdentity, $DatabaseEngine, $ContainerName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName, $MssqlPassword, $PostgresUser)
                Add-Content -LiteralPath $log -Value "restore:replacement package-identity=$PackageSourceIdentity"
                Add-Content -LiteralPath $passwordLog -Value "replacement password=[$MssqlPassword]"
                Add-Content -LiteralPath $postgresUserLog -Value "replacement user=[$PostgresUser]"
                & $stubThrow "Invoke-RestoreTargetReplacement"
                [pscustomobject]@{ TargetDatabaseName = $TargetDatabaseName; RestoredSourceIdentity = "33333333-3333-3333-3333-333333333333" }
            }.GetNewClosure()
            Set-Item function:global:Remove-RestorePackageStage {
                param($StageDirectory)
                Add-Content -LiteralPath $log -Value "restore:remove-stage"
                & $stubThrow "Remove-RestorePackageStage"
            }.GetNewClosure()
            Set-Item function:global:docker {
                Add-Content -LiteralPath $log -Value "docker $($args -join ' ')"
                $global:LASTEXITCODE = 0
            }.GetNewClosure()
        }

        function script:Remove-RestoreSequencingStub {
            foreach ($stubName in @(
                "Resolve-RestoreTargetDatabaseName", "Assert-RestoreTargetDatabaseNameSafe",
                "Find-RestoreTemplatePackage", "Get-RestorePackageSha256",
                "Initialize-RestorePackageStage", "New-RestoreCandidateWorkspace",
                "Invoke-RestoreCandidateCrossCheck", "Assert-DmsComposeProjectStopped",
                "New-RestorePreflightEnvironment", "Wait-RestorePostgresqlTcpReady",
                "Assert-RestoreTargetSafety",
                "Invoke-RestoreScratchValidation", "Remove-RestorePreflightDatabase",
                "Stop-RestoreDatabaseOnlySlice",
                "Publish-RestoreCandidateWorkspace", "Invoke-RestoreTargetReplacement",
                "Remove-RestorePackageStage", "docker"
            )) {
                # Function: removal paths use the visible name without a scope qualifier.
                Remove-Item -LiteralPath "Function:\$stubName" -ErrorAction SilentlyContinue
            }
        }

        function script:New-RestoreStartScriptStub {
            # A start-script stub that understands -DbOnly (the shared recording stub predates
            # it) and records the shape plus the environment file each invocation received.
            param(
                [Parameter(Mandatory)]
                [string]$Directory,

                [Parameter(Mandatory)]
                [string]$CallLogPath,

                [string]$StartScriptName = "start-local-dms.ps1"
            )

            $scriptPath = Join-Path $Directory $StartScriptName
            @"
param(
    [switch] `$InfraOnly,
    [switch] `$DmsOnly,
    [switch] `$DbOnly,
    [switch] `$EnableConfig,
    [string] `$EnvironmentFile,
    [string] `$IdentityProvider,
    [string] `$DmsBaseUrl,
    [string] `$DatabaseEngine,
    [switch] `$SeparateConfigDatabase,
    [switch] `$SuppressWrapperContinuationGuidance,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
`$label = if (`$DbOnly) { "start-db-only" }
          elseif (`$InfraOnly) { "start-infra" }
          elseif (`$DmsOnly) { "start-dms" }
          else { "start-legacy" }
if (-not [string]::IsNullOrWhiteSpace(`$EnvironmentFile) -and -not (Test-Path -LiteralPath `$EnvironmentFile)) {
    throw "start stub: environment file does not exist: `$EnvironmentFile"
}
Add-Content -LiteralPath '$CallLogPath' -Value "`$label env=`$EnvironmentFile"
"@ | Set-Content -LiteralPath $scriptPath -Encoding utf8
            return $scriptPath
        }

        function script:Set-TestAmbientVariable {
            # Sets a process environment variable, or removes it for $null: PowerShell hands $null
            # to SetEnvironmentVariable as an empty string, which would leave the key present.
            param(
                [Parameter(Mandatory)]
                [string]$Name,

                # Untyped: a [string] parameter would turn $null into "" as well.
                [AllowNull()]
                $Value
            )

            if ($null -eq $Value) {
                Remove-Item -LiteralPath "Env:\$Name" -ErrorAction SilentlyContinue
            }
            else {
                Set-Item -LiteralPath "Env:\$Name" -Value $Value
            }
        }

        function script:Get-RestoreLogIndex {
            param(
                [Parameter(Mandatory)]
                [string[]]$Log,

                [Parameter(Mandatory)]
                [string]$Pattern,

                [int]$Occurrence = 1
            )

            $seen = 0
            for ($lineIndex = 0; $lineIndex -lt $Log.Count; $lineIndex++) {
                if ($Log[$lineIndex] -like $Pattern) {
                    $seen++
                    if ($seen -eq $Occurrence) { return $lineIndex }
                }
            }
            return -1
        }

        function script:Invoke-TeardownDelegation {
            # Drives the wrapper teardown path with every phase stub recording, asserts the run
            # short-circuited to exactly one start-local-dms.ps1 delegation (no staging, configure,
            # provision, or seed phase), and returns that single delegation log line so the caller can
            # make the flag-specific assertions (v, RemoveBootstrap, forwarded compose-shape options).
            param(
                [Parameter(Mandatory)]
                [string]$CallLogName,

                [switch]$v
            )

            $callLog = Join-Path $script:repo.RepoRoot $CallLogName
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingTeardownStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            if ($v) {
                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -d -v
            }
            else {
                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -d
            }

            $log = @(Get-Content -LiteralPath $callLog)

            $log.Count | Should -Be 1 -Because "teardown must short-circuit to a single start-local-dms.ps1 delegation"
            $log[0] | Should -Match "^teardown "
            $log | Where-Object { $_ -like "prepare-*" } | Should -BeNullOrEmpty
            $log | Where-Object { $_ -like "configure*" } | Should -BeNullOrEmpty
            $log | Where-Object { $_ -like "provision*" } | Should -BeNullOrEmpty
            $log | Where-Object { $_ -like "seed*" }      | Should -BeNullOrEmpty

            return $log[0]
        }

        function script:Invoke-RealStartScriptTeardown {
            # Runs a REAL start script's teardown branch (`-d -v -RemoveBootstrap`, or plain `-d`
            # with -StopOnly) with `docker` shadowed by a call-recording function. The stub sets
            # $global:LASTEXITCODE the same way a native docker call would, so the script's
            # post-down failure check sees the configured compose outcome. Returns the terminating
            # error the script raised (null on success).
            param(
                [Parameter(Mandatory)]
                [string]$StartScriptName,

                [Parameter(Mandatory)]
                [string]$DockerLogPath,

                [int]$DockerExitCode = 0,

                [switch]$StopOnly
            )

            $stub = {
                Add-Content -LiteralPath $DockerLogPath -Value (@($args | ForEach-Object { $_ }) -join ' ')
                $global:LASTEXITCODE = $DockerExitCode
            }.GetNewClosure()
            Set-Item -Path function:script:docker -Value $stub

            $teardownArgs = @{ d = $true }
            if (-not $StopOnly) {
                $teardownArgs.v = $true
                $teardownArgs.RemoveBootstrap = $true
            }
            try {
                $teardownError = $null
                try {
                    & (Join-Path $script:repo.DockerComposeRoot $StartScriptName) `
                        -EnvironmentFile $script:repo.EnvFile `
                        @teardownArgs |
                        Out-Null
                }
                catch {
                    $teardownError = $_
                }

                return [pscustomobject]@{
                    Error = $teardownError
                }
            }
            finally {
                Remove-Item -Path function:script:docker -Force -ErrorAction SilentlyContinue
            }
        }
    }

    BeforeEach {
        $script:repo = New-IsolatedBootstrapRepo
    }

    AfterEach {
        if ($null -ne $script:repo) {
            Get-Module bootstrap-wrapper, bootstrap-manifest, bootstrap-claims-gate, env-utility, SmokeTest, Dms-Management -All |
                Where-Object { $_.Path -like "$($script:repo.RepoRoot)*" } |
                Remove-Module -Force -ErrorAction SilentlyContinue
        }

        if ($null -ne $script:repo -and (Test-Path -LiteralPath $script:repo.RepoRoot)) {
            Remove-Item -LiteralPath $script:repo.RepoRoot -Recurse -Force
        }
    }

    Context "ordinary DmsOnly dependency startup" {
        BeforeEach {
            foreach ($fileName in @('start-local-dms.ps1', 'start-published-dms.ps1',
                'bootstrap-manifest.psm1', 'bootstrap-claims-gate.psm1')) {
                Copy-DockerComposeFile -FileName $fileName -Destination $script:repo.DockerComposeRoot
            }
            $script:dockerCommands = [Collections.Generic.List[string]]::new()
            $recordedCommands = $script:dockerCommands
            $stub = {
                $recordedCommands.Add((@($args | ForEach-Object { $_ }) -join ' '))
                $global:LASTEXITCODE = 0
                if ($args[0] -eq 'network') { return 'existing-network' }
            }.GetNewClosure()
            Set-Item function:script:docker -Value $stub
            Mock Invoke-WebRequest { @{ StatusCode = 200 } }
        }
        AfterEach { Remove-Item function:script:docker -Force -ErrorAction SilentlyContinue }

        It 'allows dependencies and preserves peers for <flavor> DmsOnly (Swagger=<swagger>)' -ForEach @(
            @{ flavor = 'local'; swagger = $false }, @{ flavor = 'published'; swagger = $false },
            @{ flavor = 'local'; swagger = $true }, @{ flavor = 'published'; swagger = $true }
        ) {
            & (Join-Path $script:repo.DockerComposeRoot "start-$flavor-dms.ps1") `
                -EnvironmentFile $script:repo.EnvFile -DmsOnly -EnableSwaggerUI:$swagger | Out-Null

            $commands = @($script:dockerCommands | Where-Object { $_ -like 'compose *' })
            $commands.Count | Should -Be 1
            $services = if ($swagger) { 'dms swagger-ui' } else { 'dms' }
            $commands[0] | Should -Match "-p dms-$flavor up --detach $services$"
            $commands[0] | Should -Not -Match '--no-deps|--remove-orphans'
            Should -Invoke Invoke-WebRequest -Times 1 -Exactly
        }
    }

    # =========================================================================
    # R1 - start-local-dms.ps1 parameter surface (DmsBaseUrl added; old flags gone)
    # =========================================================================
    Context "start-local-dms.ps1 parameter surface" {
        It "declares -DmsBaseUrl" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            )
            $params | Should -Contain "DmsBaseUrl"
        }

        It "rejects -DmsBaseUrl without -InfraOnly at the param-parse level" {
            # The script throws before any Docker or module activity when DmsBaseUrl is
            # provided without InfraOnly, so we can dot-source the param block to exercise
            # the early validation path. We inject a stub for the modules it would load.
            # Extract only the early validation block (before module imports) as a scriptblock
            # by checking the raw script for the throw pattern, then verify it via a temp
            # wrapper that calls the script with invalid args.
            $startScript = Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            {
                & $startScript -DmsBaseUrl "http://localhost:8080"
            } | Should -Throw "*-DmsBaseUrl requires -InfraOnly*"
        }

        It "rejects -DmsBaseUrl with -DmsOnly at the param-parse level" {
            $startScript = Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            {
                & $startScript -DmsOnly -DmsBaseUrl "http://localhost:8080"
            } | Should -Throw "*-DmsBaseUrl is not valid with -DmsOnly*"
        }
    }

    # =========================================================================
    # R2 - bootstrap-local-dms.ps1 and bootstrap-published-dms.ps1 param surfaces
    # =========================================================================
    Context "wrapper entry-script parameter surfaces" {
        It "bootstrap-local-dms.ps1 declares -InfraOnly, -DmsBaseUrl, and -Rebuild" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-local-dms.ps1"
            )
            $params | Should -Contain "InfraOnly"
            $params | Should -Contain "DmsBaseUrl"
            $params | Should -Contain "Rebuild"
        }

        It "bootstrap-local-dms.ps1 exposes -r as the public alias for -Rebuild" {
            $tokens = $null
            $errors = $null
            $scriptPath = Join-Path $script:sourceDockerComposeRoot "bootstrap-local-dms.ps1"
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                $scriptPath,
                [ref]$tokens,
                [ref]$errors
            )
            if ($errors.Count -gt 0) {
                throw "Failed to parse $scriptPath"
            }

            $rebuildParameter = $ast.ParamBlock.Parameters |
                Where-Object { $_.Name.VariablePath.UserPath -eq "Rebuild" }
            $aliases = @(
                $rebuildParameter.Attributes |
                    Where-Object { $_.TypeName.Name -eq "Alias" } |
                    ForEach-Object { $_.PositionalArguments.Value }
            )

            $aliases | Should -Contain "r"
        }

        It "bootstrap-published-dms.ps1 does not declare -InfraOnly or -DmsBaseUrl" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-published-dms.ps1"
            )
            $params | Should -Not -Contain "InfraOnly"
            $params | Should -Not -Contain "DmsBaseUrl"
        }
    }

    # =========================================================================
    # R3 - Wrapper rejects -DmsBaseUrl without -InfraOnly
    # =========================================================================
    Context "wrapper IDE workflow fail-fast validation" {
        It "rejects -DmsBaseUrl without -InfraOnly before any phase invocation" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            {
                & $script:repo.WrapperScript `
                    -EnvironmentFile $script:repo.EnvFile `
                    -DmsBaseUrl "http://localhost:8080"
            } | Should -Throw "*-DmsBaseUrl requires -InfraOnly*"

            # No phase script should have been called
            Test-Path -LiteralPath $callLog | Should -BeFalse
        }

        It "rejects -LoadSeedData with -InfraOnly but without -DmsBaseUrl" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null

            {
                & $script:repo.WrapperScript `
                    -EnvironmentFile $script:repo.EnvFile `
                    -InfraOnly `
                    -LoadSeedData `
                    -SeedDataPath $script:repo.DockerComposeRoot
            } | Should -Throw "*-LoadSeedData with -InfraOnly requires -DmsBaseUrl*"
        }
    }

    Context "normal local wrapper startup controls" {
        It "forwards explicit rebuild only to the initial infrastructure startup and suppresses its terminal guidance" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-rebuild.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -Rebuild `
                *>&1 | Out-String

            $log = @(Get-Content -LiteralPath $callLog)
            $log | Should -Contain "start-infra DmsBaseUrl= rebuild=True writerGuidanceSuppressed=True"
            $log | Should -Contain "start-dms DmsBaseUrl= rebuild=False writerGuidanceSuppressed=False"
            $output | Should -Not -Match "Infrastructure phase complete\. DMS service was not started\."
        }

        It "does not rebuild by default, suppresses initial terminal guidance, and reaches DMS-only startup" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-default-start.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                *>&1 | Out-String

            $log = @(Get-Content -LiteralPath $callLog)
            $log | Should -Contain "start-infra DmsBaseUrl= rebuild=False writerGuidanceSuppressed=True"
            $log | Should -Contain "start-dms DmsBaseUrl= rebuild=False writerGuidanceSuppressed=False"
            $output | Should -Not -Match "Infrastructure phase complete\. DMS service was not started\."
        }

        It "suppresses initial terminal guidance before published DMS startup" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-published-start.txt"
            New-RecordingStartScript `
                -Directory $script:repo.DockerComposeRoot `
                -CallLogPath $callLog `
                -FileName "start-published-dms.ps1" | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $output = & $script:repo.PublishedWrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                *>&1 | Out-String

            $log = @(Get-Content -LiteralPath $callLog)
            $log | Should -Contain "start-infra DmsBaseUrl= rebuild=False writerGuidanceSuppressed=True"
            $log | Should -Contain "start-dms DmsBaseUrl= rebuild=False writerGuidanceSuppressed=False"
            $output | Should -Not -Match "Infrastructure phase complete\. DMS service was not started\."
        }
    }

    # =========================================================================
    # R4 - Wrapper -InfraOnly shape: configure + provision, no -DmsOnly, IDE guidance
    # =========================================================================
    Context "wrapper -InfraOnly pre-DMS terminal shape" {
        BeforeAll {
            # The start script's continuation-fragment builder, lifted from the real file so the rows
            # below exercise production text rather than a copy. Dot-sourcing start-local-dms.ps1 is not
            # an option - it is a straight-line script that would start Docker - so the single function
            # is extracted, the same way this suite reaches other in-script helpers.
            function script:Get-ScriptFunctionText {
                param(
                    [Parameter(Mandatory)] [string]$ScriptPath,
                    [Parameter(Mandatory)] [string]$FunctionName
                )

                $tokens = $null
                $parseErrors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$parseErrors)
                if ($parseErrors.Count -gt 0) { throw "Failed to parse $ScriptPath" }
                $functionAst = $ast.FindAll(
                    { param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $FunctionName },
                    $true) | Select-Object -First 1
                if ($null -eq $functionAst) { throw "Function '$FunctionName' was not found in '$ScriptPath'." }
                return $functionAst.Extent.Text
            }

            . ([scriptblock]::Create((Get-ScriptFunctionText `
                -ScriptPath (Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1") `
                -FunctionName "Get-ContinuationCommandArgument")))
            Set-Alias -Name Get-StartScriptContinuationArgument -Value Get-ContinuationCommandArgument -Scope Script

            # The whole terminal guidance block, also lifted from the real file, so every command it would
            # print can be collected. Reaching it by actually running the script is not possible in a unit
            # test: the -InfraOnly path first waits on SQL Server readiness through a native docker exec
            # and then on a real CMS /health endpoint, both from inside the script itself.
            . ([scriptblock]::Create((Get-ScriptFunctionText `
                -ScriptPath (Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1") `
                -FunctionName "Get-InfraOnlyTerminalGuidance")))

            # Every bootstrap-local-dms.ps1 continuation command in a block of guidance lines, reduced to
            # the bindable argument text: everything after the "-DmsBaseUrl <url>" placeholder and before
            # the "[-LoadSeedData ...]" decoration, both illustrative rather than bindable.
            function script:Get-PrintedWrapperContinuationArgumentList {
                [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseSingularNouns', '', Justification = 'Returns the collection of continuation arguments found; the plural noun reflects the return shape.')]
                # Guidance blocks contain blank spacer lines, which a [string[]] parameter rejects by
                # default; both allowances are needed to pass a block through verbatim.
                param([Parameter(Mandatory)] [AllowEmptyCollection()] [AllowEmptyString()] [string[]]$Line)

                return @(
                    foreach ($candidate in $Line) {
                        if ($candidate -match 'bootstrap-local-dms\.ps1\s+-InfraOnly\s+-DmsBaseUrl\s+<url>') {
                            $afterPlaceholder = ($candidate -split '-DmsBaseUrl\s+<url>\s*', 2)[1]
                            ($afterPlaceholder -replace '\[\-LoadSeedData[^\]]*\]\s*$', '').Trim()
                        }
                    }
                )
            }

            # A parameter block standing in for the continuation targets, so an emitted fragment is
            # proven to BIND - one argument per value, original characters intact - instead of merely
            # appearing in the text. The parameter names and types mirror the real scripts'; a separate
            # row asserts those scripts actually declare them.
            function script:New-ContinuationArgumentRecorder {
                param([Parameter(Mandatory)] [string]$Directory)

                $path = Join-Path $Directory "continuation-argument-recorder.ps1"
                @'
param(
    [ValidateSet("postgresql", "mssql")]
    [string]$DatabaseEngine = "postgresql",
    [string]$EnvironmentFile = "",
    [string]$DataStandardVersion = "",
    [string]$IdentityProvider = "",
    [Switch]$NoDataStore,
    [Switch]$SeparateConfigDatabase
)

[pscustomobject]@{
    DatabaseEngine = $DatabaseEngine
    EnvironmentFile = $EnvironmentFile
    DataStandardVersion = $DataStandardVersion
    IdentityProvider = $IdentityProvider
    NoDataStore = $NoDataStore.IsPresent
    SeparateConfigDatabase = $SeparateConfigDatabase.IsPresent
} | ConvertTo-Json -Compress
'@ | Set-Content -LiteralPath $path -Encoding utf8
                return $path
            }

            function script:Invoke-BoundContinuationArgument {
                param(
                    [Parameter(Mandatory)] [string]$RecorderPath,
                    [Parameter(Mandatory)] [string]$ArgumentText
                )

                # The fragment is parsed and bound by PowerShell itself, which is the whole point: a path
                # that lost its quoting would bind as two arguments (or fail) here rather than pass.
                $quotedRecorder = "'" + $RecorderPath.Replace("'", "''") + "'"
                return & ([scriptblock]::Create("& $quotedRecorder $ArgumentText")) | ConvertFrom-Json
            }

            function script:Get-PrintedWrapperContinuationArgument {
                <#
                .SYNOPSIS
                The single fresh-run continuation command the supplied output must contain, reduced to its
                bindable argument text. Throws when the output carries none, or more than one - two
                continuation commands in one transcript is itself the defect, since they can disagree
                about the environment to compose from.
                #>
                param([Parameter(Mandatory)] [string]$Output)

                $arguments = @(Get-PrintedWrapperContinuationArgumentList -Line ($Output -split "`r?`n"))
                if ($arguments.Count -eq 0) {
                    throw "The output printed no fresh-run continuation command."
                }
                if ($arguments.Count -gt 1) {
                    throw "The output printed $($arguments.Count) fresh-run continuation commands; exactly one may appear. Found: $($arguments -join ' || ')"
                }

                return $arguments[0]
            }
        }

        It "runs configure and provision without printing the initial phase guidance, does not invoke -DmsOnly start, and prints IDE guidance" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                *>&1 | Out-String

            $log = @(Get-Content -LiteralPath $callLog)

            # configure and provision must appear
            $log | Should -Contain "configure smoke=False"
            $log | Should -Contain "provision"
            $log | Should -Contain "start-infra DmsBaseUrl= rebuild=False writerGuidanceSuppressed=True"

            # -DmsOnly start must NOT appear
            $log | Where-Object { $_ -like "start-dms*" } | Should -BeNullOrEmpty

            # seed must NOT be invoked (no -LoadSeedData)
            $log | Where-Object { $_ -like "seed*" } | Should -BeNullOrEmpty

            # IDE guidance must mention appsettings or DmsBaseUrl workflow hint
            $output | Should -Match "(?i)(appsettings|DmsBaseUrl|IDE)"
            $output | Should -Not -Match "Infrastructure phase complete\. DMS service was not started\." -Because "the wrapper has not yet configured or provisioned the data store when its initial infrastructure phase returns"

            # AC: terminal output must not present a second start-local-dms.ps1 run as a resume
            # mechanism; the fresh wrapper continuation invocation is the supported follow-up.
            $output | Should -Not -Match "start-local-dms\.ps1\s+-InfraOnly\s+-DmsBaseUrl" -Because "terminal guidance must not present a second start-local-dms.ps1 run as a resume mechanism (DMS-1153 AC)"

            # The follow-up wrapper hint must carry -NoDataStore: the terminal run already created
            # the data store, and a plain wrapper re-run creates a duplicate (verified live).
            $output | Should -Match "bootstrap-local-dms\.ps1\s+-InfraOnly\s+-DmsBaseUrl\s+<url>\s+-NoDataStore" -Because "the continuation hint must reuse the data store the terminal run created, not duplicate it"

            # Shared mode must not advertise a topology switch it was not started with.
            $output | Should -Not -Match "-NoDataStore\s+-SeparateConfigDatabase" -Because "the hint records the topology this run actually used"
        }

        It "carries -SeparateConfigDatabase on the continuation hint when the run is separate-topology" {
            # A fresh wrapper run recomposes the environment from its own switches, so a hint that
            # drops the declaration continues a separate-mode stack in SHARED mode and undoes the
            # operator's selection.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-sep-guidance.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -SeparateConfigDatabase `
                *>&1 | Out-String

            $output | Should -Match "bootstrap-local-dms\.ps1\s+-InfraOnly\s+-DmsBaseUrl\s+<url>\s+-NoDataStore\b[^\r\n]*\s-SeparateConfigDatabase" -Because "the continuation must reuse the data store AND keep the topology the stack was started with"
        }

        It "forwards -DatabaseEngine to the provision phase (DMS-1270 Phase 1b)" {
            # Invoke-BootstrapWrapper builds $provisionArgs by hand rather than splatting
            # $PSBoundParameters, and originally omitted DatabaseEngine - so an mssql wrapper run
            # provisioned the DMS relational schema with the provision script's postgresql default.
            # Asserted through the recording stub's own parameter binding, so the value has to
            # survive the whole wrapper -> phase-script boundary rather than merely appear in a
            # hashtable.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-engine.txt"
            $engineLog = Join-Path $script:repo.RepoRoot "engine-log.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -EngineLogPath $engineLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DatabaseEngine mssql `
                *>&1 | Out-Null

            @(Get-Content -LiteralPath $callLog) | Should -Contain "provision"
            @(Get-Content -LiteralPath $engineLog) | Should -Contain "provision-engine=mssql" -Because "the provision phase must receive the engine the wrapper was invoked with, not its own default"
        }

        It "forwards the default -DatabaseEngine to the provision phase" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-engine-default.txt"
            $engineLog = Join-Path $script:repo.RepoRoot "engine-log-default.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -EngineLogPath $engineLog | Out-Null

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly *>&1 | Out-Null

            @(Get-Content -LiteralPath $engineLog) | Should -Contain "provision-engine=postgresql"
        }

        # DMS-1270 Phase 3: -SeparateConfigDatabase is forwarded unchanged from the public wrapper to
        # the start script, on both engines. Asserted through the recording stub's own parameter
        # binding, so the switch has to survive the wrapper -> start-script boundary rather than
        # merely appear in a hashtable.
        It "forwards -SeparateConfigDatabase to the start script for <_>" -ForEach @('postgresql', 'mssql') {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-sep-$_.txt"
            $forwardLog = Join-Path $script:repo.RepoRoot "forward-log-sep-$_.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -ForwardLogPath $forwardLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DatabaseEngine $_ `
                -SeparateConfigDatabase `
                *>&1 | Out-Null

            $forwarded = @(Get-Content -LiteralPath $forwardLog)
            $forwarded | Should -Contain "start-infra engine=$_ separate=True" -Because "the start script must receive both the engine and the topology switch the wrapper was invoked with"
        }

        It "does not forward -SeparateConfigDatabase when it was not requested, for <_>" -ForEach @('postgresql', 'mssql') {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-nosep-$_.txt"
            $forwardLog = Join-Path $script:repo.RepoRoot "forward-log-nosep-$_.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -ForwardLogPath $forwardLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DatabaseEngine $_ `
                *>&1 | Out-Null

            @(Get-Content -LiteralPath $forwardLog) | Should -Contain "start-infra engine=$_ separate=False" -Because "shared mode must remain the default all the way through the wrapper"
        }

        It "runs configure and provision to completion with -SeparateConfigDatabase requested" {
            # Both datastore phases receive the switch, because each enforces one half of the same
            # rule: configure judges a name it is about to register (that forwarding is pinned in
            # BootstrapSchemaDeploymentSafety.Tests.ps1, whose stub binds the switch by name), and
            # provision judges the database each selected target resolves to - the only place a
            # REUSED data store's stored connection string is known. What this row adds is that the
            # whole -InfraOnly chain still completes with the switch requested, reaching both phases.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-sep-phases.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly -SeparateConfigDatabase *>&1 | Out-Null } |
                Should -Not -Throw

            $log = @(Get-Content -LiteralPath $callLog)
            $log | Should -Contain "configure smoke=False"
            $log | Should -Contain "provision"
        }

        It "forwards -SeparateConfigDatabase to the provision phase for <_>" -ForEach @('postgresql', 'mssql') {
            # Asserted through the recording stub's own parameter binding, so the switch has to
            # survive the wrapper -> provision-script boundary rather than merely appear in a
            # hashtable. Without it the phase cannot judge a REUSED data store's stored target and
            # would deploy the DMS schema into the dedicated Configuration Service database.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-prov-sep-$_.txt"
            $forwardLog = Join-Path $script:repo.RepoRoot "forward-log-prov-sep-$_.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -ForwardLogPath $forwardLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DatabaseEngine $_ `
                -SeparateConfigDatabase `
                *>&1 | Out-Null

            @(Get-Content -LiteralPath $forwardLog) | Should -Contain "provision separate=True"
        }

        It "does not forward -SeparateConfigDatabase to the provision phase when it was not requested, for <_>" -ForEach @('postgresql', 'mssql') {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-prov-nosep-$_.txt"
            $forwardLog = Join-Path $script:repo.RepoRoot "forward-log-prov-nosep-$_.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -ForwardLogPath $forwardLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DatabaseEngine $_ `
                *>&1 | Out-Null

            @(Get-Content -LiteralPath $forwardLog) | Should -Contain "provision separate=False" -Because "shared mode must remain the default all the way through the wrapper"
        }

        It "start-local-dms.ps1 -InfraOnly guidance builds every command it emits from a continuation argument fragment" {
            # The manual continuation is where this run's state cannot be inferred: the topology marker
            # lives in the derived file this start wrote, and the engine and environment file are pure
            # invocation state. Printing part of it on some commands and not others leaves the rest
            # unable to refuse the dedicated Configuration Service database, or continuing on the
            # PostgreSQL default and the default environment. Each emitted command therefore
            # interpolates a fragment rather than carrying its own hand-written switch list, which is
            # what keeps the separate-mode and shared-mode wording from drifting apart; what the
            # fragment actually resolves to is bound, not matched, in the rows below.
            $startContent = Get-Content -LiteralPath (Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1") -Raw

            $startContent | Should -Match '\$lines\.Add\("  1\. configure-local-data-store\.ps1 \$phaseContinuationArgument'
            $startContent | Should -Match '\$lines\.Add\("  2\. provision-dms-schema\.ps1 \$phaseContinuationArgument'
            $startContent | Should -Match '\$lines\.Add\("  bootstrap-local-dms\.ps1 -InfraOnly -DmsBaseUrl <url> \$wrapperContinuationArgument'
            $startContent | Should -Not -Match '(configure-local-data-store|provision-dms-schema|bootstrap-local-dms)\.ps1[^"\n]* -SeparateConfigDatabase' -Because "no emitted command may hand-write the topology switch alongside the fragment that already carries it"
        }

        It "the start script's own terminal guidance carries this run's full state on every command it emits" {
            # The real production function, lifted from the real file. The phase commands must continue from
            # the COMPOSED environment while the fresh-wrapper command must name the operator's BASE file -
            # the distinction that was wrong when a wrapper-supplied derived path was printed as a base one.
            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $guidance = @(Get-InfraOnlyTerminalGuidance `
                -DatabaseEngine "mssql" `
                -EffectiveEnvironmentFile "/repo/eng/docker-compose/.derived/.env.custom.mssql.topology" `
                -BaseEnvironmentFile "/repo/eng/docker-compose/.env.custom" `
                -DataStandardVersion "6.1" `
                -SeparateConfigDatabase)

            foreach ($scriptName in @("configure-local-data-store.ps1", "provision-dms-schema.ps1")) {
                $line = @($guidance | Where-Object { $_ -match [regex]::Escape($scriptName) }) | Select-Object -First 1
                $line | Should -Not -BeNullOrEmpty
                $argumentText = ($line -split [regex]::Escape($scriptName), 2)[1] -replace '\(.*\)\s*$', ''
                $bound = Invoke-BoundContinuationArgument -RecorderPath $recorder -ArgumentText $argumentText.Trim()

                $bound.DatabaseEngine | Should -Be "mssql"
                $bound.EnvironmentFile | Should -Be "/repo/eng/docker-compose/.derived/.env.custom.mssql.topology" -Because "$scriptName continues from the environment this run already composed"
                $bound.SeparateConfigDatabase | Should -BeTrue
            }

            $wrapperArguments = @(Get-PrintedWrapperContinuationArgumentList -Line $guidance)
            $wrapperArguments.Count | Should -Be 1 -Because "exactly one fresh-wrapper command may be advertised"
            $boundWrapper = Invoke-BoundContinuationArgument -RecorderPath $recorder -ArgumentText $wrapperArguments[0]
            $boundWrapper.DatabaseEngine | Should -Be "mssql"
            $boundWrapper.EnvironmentFile | Should -Be "/repo/eng/docker-compose/.env.custom" -Because "a fresh wrapper run recomposes its overlays from the operator's base file"
            $boundWrapper.DataStandardVersion | Should -Be "6.1" -Because "the wrapper always recomposes a data-standard overlay and would otherwise fall back to the default"
            $boundWrapper.SeparateConfigDatabase | Should -BeTrue
        }

        It "the start-script fresh-wrapper command carries the RESOLVED identity provider, and the phase commands do not: <Name>" -ForEach @(
            @{ Name = "separate topology, explicit keycloak over a self-contained environment"; Provider = "keycloak"; Separate = $true }
            @{ Name = "shared topology, explicit keycloak over a self-contained environment"; Provider = "keycloak"; Separate = $false }
            @{ Name = "shared topology, resolved self-contained"; Provider = "self-contained"; Separate = $false }
        ) {
            # An explicit -IdentityProvider outranks the environment file's own
            # CONFIGURATION_SERVICE_IDENTITY_PROVIDER, so a keycloak run whose environment says self-contained would
            # advertise a continuation that silently switches providers. The environment file named here
            # deliberately represents the self-contained value, so the provider can only have come from
            # this run's resolution.
            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $guidance = @(Get-InfraOnlyTerminalGuidance `
                -DatabaseEngine "mssql" `
                -EffectiveEnvironmentFile "/repo/eng/docker-compose/.derived/.env.self-contained.mssql" `
                -BaseEnvironmentFile "/repo/eng/docker-compose/.env.self-contained" `
                -DataStandardVersion "6.1" `
                -IdentityProvider $Provider `
                -SeparateConfigDatabase:$Separate)

            $wrapperArguments = @(Get-PrintedWrapperContinuationArgumentList -Line $guidance)
            $wrapperArguments.Count | Should -Be 1 -Because "exactly one fresh-wrapper command may be advertised"
            ([regex]::Matches($wrapperArguments[0], '-IdentityProvider\b')).Count |
                Should -Be 1 -Because "the resolved provider appears exactly once, not zero times and not duplicated"

            $bound = Invoke-BoundContinuationArgument -RecorderPath $recorder -ArgumentText $wrapperArguments[0]
            $bound.IdentityProvider | Should -Be $Provider -Because "following the hint must keep the provider this run resolved"
            $bound.DatabaseEngine | Should -Be "mssql" -Because "the other preserved state is unaffected"
            $bound.EnvironmentFile | Should -Be "/repo/eng/docker-compose/.env.self-contained"
            $bound.DataStandardVersion | Should -Be "6.1"
            $bound.SeparateConfigDatabase | Should -Be $Separate

            # configure-local-data-store.ps1 and provision-dms-schema.ps1 do not declare the parameter,
            # so a hint that offered it would not bind at all.
            foreach ($scriptName in @("configure-local-data-store.ps1", "provision-dms-schema.ps1")) {
                $line = @($guidance | Where-Object { $_ -match [regex]::Escape($scriptName) }) | Select-Object -First 1
                $line | Should -Not -BeNullOrEmpty
                $line | Should -Not -Match '-IdentityProvider' -Because "$scriptName does not accept -IdentityProvider"
            }
        }

        It "neither phase script declares -IdentityProvider, so the phase commands must never offer it" {
            # The reason the previous row's negative assertion matters, stated against the real parameter
            # surfaces rather than assumed.
            foreach ($scriptName in @("configure-local-data-store.ps1", "provision-dms-schema.ps1")) {
                (Get-DeclaredScriptParameters -Path (Join-Path $script:sourceDockerComposeRoot $scriptName)) |
                    Should -Not -Contain "IdentityProvider" -Because "$scriptName has no such parameter to bind"
            }
            # And the command that DOES receive it accepts it.
            (Get-DeclaredScriptParameters -Path (Join-Path $script:sourceDockerComposeRoot "bootstrap-local-dms.ps1")) |
                Should -Contain "IdentityProvider"
        }

        It "the wrapper's own terminal continuation carries the resolved identity provider exactly once" {
            # The wrapper-owned half: an explicit -IdentityProvider is resolved by the wrapper and must
            # travel on the single hint it prints, over an environment file whose own value differs.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-identity-hint.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            # The fixture env declares self-contained; the run explicitly requests keycloak.
            $customEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.custom-identity-hint"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $customEnvFile -Encoding utf8
            @(Get-Content -LiteralPath $customEnvFile) |
                Should -Contain "CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained" -Because "the conflict this row is about must actually exist in the environment"

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $customEnvFile `
                -InfraOnly `
                -DatabaseEngine mssql `
                -IdentityProvider keycloak `
                -SeparateConfigDatabase `
                *>&1 | Out-String

            $argumentText = Get-PrintedWrapperContinuationArgument -Output $output
            ([regex]::Matches($argumentText, '-IdentityProvider\b')).Count | Should -Be 1

            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $bound = Invoke-BoundContinuationArgument -RecorderPath $recorder -ArgumentText $argumentText
            $bound.IdentityProvider | Should -Be "keycloak" -Because "the wrapper resolved keycloak, not the environment file's self-contained"
            $bound.DatabaseEngine | Should -Be "mssql"
            $bound.EnvironmentFile | Should -Be $customEnvFile
            $bound.SeparateConfigDatabase | Should -BeTrue
            $bound.NoDataStore | Should -BeTrue
        }

        It "the wrapper's terminal continuation carries the environment-derived provider when none is explicit" {
            # Shared-topology control with no explicit provider: the hint still names what the run
            # resolved, so following it cannot drift to a different default.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-identity-hint-default.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                *>&1 | Out-String

            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $bound = Invoke-BoundContinuationArgument `
                -RecorderPath $recorder `
                -ArgumentText (Get-PrintedWrapperContinuationArgument -Output $output)

            $bound.IdentityProvider | Should -Be "self-contained" -Because "the environment file's own value is what this run resolved"
            $bound.SeparateConfigDatabase | Should -BeFalse
        }

        It "the start script emits NO fresh-wrapper command when the wrapper owns the workflow, but keeps the phase commands" {
            # Inside a wrapper-owned run this script is handed an already-derived -EnvironmentFile and is
            # deliberately not given the wrapper's -DataStandardVersion, so it cannot describe the input a
            # fresh wrapper run would compose from. The wrapper prints that command instead.
            $guidance = @(Get-InfraOnlyTerminalGuidance `
                -DatabaseEngine "mssql" `
                -EffectiveEnvironmentFile "/repo/eng/docker-compose/.derived/.env.custom.mssql.topology" `
                -BaseEnvironmentFile "/repo/eng/docker-compose/.derived/.env.custom.mssql.topology" `
                -SeparateConfigDatabase `
                -SuppressWrapperContinuationGuidance)

            @(Get-PrintedWrapperContinuationArgumentList -Line $guidance).Count |
                Should -Be 0 -Because "the wrapper owns this hint and holds the state needed to build it"
            $guidance | Should -Contain "Infrastructure phase complete. DMS service was not started." -Because "direct InfraOnly guidance remains available for manual phase execution"
            $guidance -join "`n" | Should -Not -Match "wrapper-managed health-wait" -Because "the preamble must go with the command it introduces"
            $guidance -join "`n" | Should -Match "configure-local-data-store\.ps1" -Because "the manual phase next-steps are unaffected"
            $guidance -join "`n" | Should -Match "provision-dms-schema\.ps1"
        }

        It "a wrapper run with a custom base env, a non-default data standard, MSSQL and separate topology advertises exactly one continuation, bound to that state" {
            # End to end over the pair that produced the contradiction: the wrapper suppresses the start
            # script's hint (recorded from the real forwarded argument) and prints its own, and the whole
            # transcript is then searched for EVERY bootstrap-local-dms.ps1 continuation. More than one, or
            # one that binds to a derived path / the default data standard, fails here.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-single-hint.txt"
            $suppressLog = Join-Path $script:repo.RepoRoot "suppress-log.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            # The recording start script accepts remaining arguments; record whether the suppression switch
            # actually arrived, so the wrapper's half of the contract is asserted and not assumed.
            $startScriptPath = Join-Path $script:repo.DockerComposeRoot "start-local-dms.ps1"
            Add-Content -LiteralPath $startScriptPath -Value "Add-Content -LiteralPath '$suppressLog' -Value `"suppress=`$(`$Rest -contains '-SuppressWrapperContinuationGuidance')`""

            $customEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.custom-single-hint"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $customEnvFile -Encoding utf8

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $customEnvFile `
                -InfraOnly `
                -DatabaseEngine mssql `
                -DataStandardVersion "6.1" `
                -SeparateConfigDatabase `
                *>&1 | Out-String

            @(Get-Content -LiteralPath $suppressLog) |
                Should -Contain "suppress=True" -Because "the wrapper must tell the start script it owns the fresh-wrapper hint"

            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            # Throws when the transcript carries zero or more than one continuation command.
            $bound = Invoke-BoundContinuationArgument `
                -RecorderPath $recorder `
                -ArgumentText (Get-PrintedWrapperContinuationArgument -Output $output)

            $bound.DatabaseEngine | Should -Be "mssql"
            $bound.EnvironmentFile | Should -Be $customEnvFile -Because "the surviving hint names the caller-supplied base file, not a derived one"
            $bound.DataStandardVersion | Should -Be "6.1" -Because "the selected data standard must survive into the continuation"
            $bound.SeparateConfigDatabase | Should -BeTrue
            $bound.NoDataStore | Should -BeTrue -Because "the terminal run already created the data store"
        }

        It "the emitted continuation fragment BINDS to this run's engine, environment file, and topology: <Name>" -ForEach @(
            @{ Name = "MSSQL + custom environment + separate topology"; Engine = "mssql"; Separate = $true;  EnvPath = "/tmp/custom/.env.mssql-sep" }
            @{ Name = "MSSQL + custom environment + shared topology";   Engine = "mssql"; Separate = $false; EnvPath = "/tmp/custom/.env.mssql-shared" }
            @{ Name = "PostgreSQL + custom environment";                Engine = "postgresql"; Separate = $false; EnvPath = "/tmp/custom/.env.pg" }
            @{ Name = "environment path containing spaces";             Engine = "mssql"; Separate = $true;  EnvPath = "/tmp/my custom dir/.env file" }
            @{ Name = "environment path containing an apostrophe";      Engine = "mssql"; Separate = $true;  EnvPath = "/tmp/o'brien's env/.env" }
        ) {
            # Substring matching cannot tell a quoted path that survives argument binding from one that
            # splits into two arguments or terminates its own quote, so the fragment is EXECUTED against a
            # parameter block and the bound values are what is asserted.
            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $argumentText = Get-StartScriptContinuationArgument `
                -DatabaseEngine $Engine `
                -EnvironmentFile $EnvPath `
                -SeparateConfigDatabase:$Separate

            $bound = Invoke-BoundContinuationArgument -RecorderPath $recorder -ArgumentText $argumentText

            $bound.DatabaseEngine | Should -Be $Engine -Because "the continuation must run on the engine this run used, not the postgresql default"
            $bound.EnvironmentFile | Should -Be $EnvPath -Because "the path must arrive as ONE argument with its original characters"
            $bound.SeparateConfigDatabase | Should -Be $Separate -Because "the topology declaration travels only when this run declared it"
        }

        It "every parameter the start-script continuation fragment emits exists on both phase scripts it is printed for" {
            # A fragment that binds against a stand-in proves nothing if the real phase scripts do not
            # accept those parameters. Both phases are checked, since the same fragment is printed for
            # each.
            $argumentText = Get-StartScriptContinuationArgument `
                -DatabaseEngine "mssql" `
                -EnvironmentFile "/tmp/.env" `
                -SeparateConfigDatabase

            $emittedParameters = @(
                [regex]::Matches($argumentText, '(?<=\s|^)-(?<Name>[A-Za-z][A-Za-z0-9]*)') |
                    ForEach-Object { $_.Groups["Name"].Value }
            )
            $emittedParameters | Should -Not -BeNullOrEmpty

            foreach ($scriptName in @("configure-local-data-store.ps1", "provision-dms-schema.ps1")) {
                $declared = Get-DeclaredScriptParameters -Path (Join-Path $script:sourceDockerComposeRoot $scriptName)
                foreach ($parameterName in $emittedParameters) {
                    $declared | Should -Contain $parameterName -Because "$scriptName must be able to bind -$parameterName as printed"
                }
            }
        }

        It "the wrapper continuation hint it actually prints BINDS to the run's engine and base environment file, for <_>" -ForEach @('postgresql', 'mssql') {
            # The real emitted line, not a reconstruction: the wrapper is run against a custom
            # environment file and the printed command is lifted out of its own output and bound.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-hint-bind-$_.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $customEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.custom-hint-$_"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $customEnvFile -Encoding utf8

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $customEnvFile `
                -InfraOnly `
                -DatabaseEngine $_ `
                -SeparateConfigDatabase `
                *>&1 | Out-String

            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $bound = Invoke-BoundContinuationArgument `
                -RecorderPath $recorder `
                -ArgumentText (Get-PrintedWrapperContinuationArgument -Output $output)

            $bound.DatabaseEngine | Should -Be $_ -Because "following the hint must recompose the engine this run used"
            $bound.EnvironmentFile | Should -Be $customEnvFile -Because "the fresh run recomposes its overlays from the BASE file this run composed from, not a derived one and not the default"
            $bound.NoDataStore | Should -BeTrue -Because "the terminal run already created the data store"
            $bound.SeparateConfigDatabase | Should -BeTrue
        }

        It "the wrapper continuation hint does not advertise -SeparateConfigDatabase for a shared-mode run, but still binds engine and environment" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-hint-bind-shared.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $customEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.custom-hint-shared"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $customEnvFile -Encoding utf8

            $output = & $script:repo.WrapperScript `
                -EnvironmentFile $customEnvFile `
                -InfraOnly `
                -DatabaseEngine mssql `
                *>&1 | Out-String

            $recorder = New-ContinuationArgumentRecorder -Directory $script:repo.RepoRoot
            $bound = Invoke-BoundContinuationArgument `
                -RecorderPath $recorder `
                -ArgumentText (Get-PrintedWrapperContinuationArgument -Output $output)

            $bound.SeparateConfigDatabase | Should -BeFalse -Because "the hint records the topology this run actually used"
            $bound.DatabaseEngine | Should -Be "mssql" -Because "shared mode carries the engine too"
            $bound.EnvironmentFile | Should -Be $customEnvFile
        }

        It "start-local-dms.ps1 terminal guidance block does not print a second start run as a resume mechanism" {
            # Static companion to the wrapper output assertion above: the start script's own
            # -InfraOnly terminal guidance (Write-Output lines) must not suggest re-running
            # start-local-dms.ps1 with -DmsBaseUrl. Help-text documentation of the -DmsBaseUrl
            # parameter surface (.DESCRIPTION/.PARAMETER) is allowed; runtime guidance is not.
            $startContent = Get-Content -LiteralPath (Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1") -Raw
            $startContent | Should -Not -Match 'Write-Output\s+"[^"\n]*start-local-dms\.ps1\s+-InfraOnly\s+-DmsBaseUrl' -Because "the -InfraOnly terminal guidance must not present a second start-local-dms.ps1 run as a resume mechanism (DMS-1153 AC)"
        }

        It "-InfraOnly -AddSmokeTestCredentials works without -DmsBaseUrl and forwards smoke flag to configure phase" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            # Must not throw - -AddSmokeTestCredentials with -InfraOnly (no -DmsBaseUrl) is valid
            { & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -AddSmokeTestCredentials } | Should -Not -Throw

            $log = @(Get-Content -LiteralPath $callLog)

            # smoke flag forwarded to configure, not to start
            $log | Should -Contain "configure smoke=True"

            # start-infra invocation must NOT carry any DmsBaseUrl
            $startLine = $log | Where-Object { $_ -like "start-infra*" } | Select-Object -First 1
            $startLine | Should -Match "DmsBaseUrl= rebuild="
        }
    }

    # =========================================================================
    # R4b - Wrapper schema/claims staging phase (claims-completion before infra)
    #   A schema-only manifest (prepare-dms-schema.ps1 run without prepare-dms-claims.ps1)
    #   is an incomplete bootstrap state: start-local-dms.ps1 activates staged claims and runs
    #   the claims-ready gate, both of which require the claims/seed sections. The wrapper must
    #   complete the claims staging BEFORE any infrastructure side effects rather than letting
    #   the gate throw after Docker/CMS startup.
    # =========================================================================
    Context "wrapper schema/claims staging phase" {
        It "stages schema then claims before infrastructure when no manifest exists" {
            $callLog = Join-Path $script:repo.RepoRoot "call-log-stage-fresh.txt"
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly

            $log = @(Get-Content -LiteralPath $callLog)

            $schemaIndex = [array]::IndexOf($log, "prepare-schema")
            $claimsIndex = [array]::IndexOf($log, "prepare-claims")
            $startIndex  = [array]::IndexOf($log, ($log | Where-Object { $_ -like "start-infra*" } | Select-Object -First 1))

            $schemaIndex | Should -BeGreaterOrEqual 0 -Because "a clean checkout must stage the core schema"
            $claimsIndex | Should -BeGreaterThan $schemaIndex -Because "claims stage after schema"
            $startIndex  | Should -BeGreaterThan $claimsIndex -Because "all staging must run before infrastructure starts"
        }

        It "completes a schema-only manifest by staging claims (not schema) before infrastructure starts" {
            New-SchemaOnlyBootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-stage-claims.txt"
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly

            $log = @(Get-Content -LiteralPath $callLog)

            # Schema is already staged; only the claims completion runs.
            $log | Should -Not -Contain "prepare-schema" -Because "an already-staged schema must not be re-staged"
            $log | Should -Contain "prepare-claims" -Because "the missing claims/seed sections must be completed"

            # The claims completion must run BEFORE any infrastructure side effect.
            $claimsIndex = [array]::IndexOf($log, "prepare-claims")
            $startIndex  = [array]::IndexOf($log, ($log | Where-Object { $_ -like "start-infra*" } | Select-Object -First 1))
            $startIndex | Should -BeGreaterThan $claimsIndex -Because "claims completion must precede infrastructure startup"
        }

        It "does not false-fail claims staging when a stale nonzero \$LASTEXITCODE lingers from the session" {
            # Regression: prepare-dms-claims.ps1 signals failure by throwing and runs no native command,
            # so a nonzero $LASTEXITCODE left by an earlier command in the session must NOT be read as a
            # staging failure. The wrapper resets the sentinel before each prepare invocation.
            New-SchemaOnlyBootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-stale-exit.txt"
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            # Simulate a prior native-command failure lingering in the PowerShell session.
            $global:LASTEXITCODE = 99

            { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly } |
                Should -Not -Throw -Because "a stale exit code must not be mistaken for a prepare-dms-claims.ps1 failure"

            @(Get-Content -LiteralPath $callLog) | Should -Contain "prepare-claims" -Because "claims completion must still run and succeed"
        }

        It "reuses a complete manifest as-is and does not re-stage schema or claims" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-stage-complete.txt"
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly

            $log = @(Get-Content -LiteralPath $callLog)

            $log | Should -Not -Contain "prepare-schema" -Because "a complete manifest must be reused as-is"
            $log | Should -Not -Contain "prepare-claims" -Because "a complete manifest must be reused as-is"
            $log | Where-Object { $_ -like "start-infra*" } | Should -Not -BeNullOrEmpty -Because "the start phase still runs"
        }

        Context "with -IncludeE2EClaimSets" {
            BeforeEach {
                # The complete manifest models a workspace a previous run staged; the recording claims
                # script stands in for prepare-dms-claims.ps1, whose own fingerprint rejection of a
                # workspace staged without the switch is covered by BootstrapSchemaAndSecuritySelection.
                New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
                $script:callLog = Join-Path $script:repo.RepoRoot "call-log-e2e-claims.txt"
                New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $script:callLog
                New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:callLog | Out-Null
                New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:callLog | Out-Null
                New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:callLog | Out-Null
                Import-Module (Join-Path $script:repo.DockerComposeRoot "bootstrap-wrapper.psm1") -Force

                function script:Set-RecordingE2EPrepareClaimsScript {
                    param([string]$FailureMessage)

                    $failure = if ($FailureMessage) { "if (`$IncludeE2EClaimSets) { throw '$FailureMessage' }" } else { "" }
                    @"
param([switch] `$IncludeE2EClaimSets, [Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$($script:callLog)' -Value "prepare-claims IncludeE2EClaimSets=`$IncludeE2EClaimSets"
$failure
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "prepare-dms-claims.ps1") -Encoding utf8
                }
            }

            It "reruns claims staging with the switch even though the manifest already carries claims" {
                Set-RecordingE2EPrepareClaimsScript

                Invoke-BootstrapWrapper -StartScriptName "start-local-dms.ps1" -EnvironmentFile $script:repo.EnvFile -InfraOnly -IncludeE2EClaimSets

                $log = @(Get-Content -LiteralPath $script:callLog)
                $log | Should -Contain "prepare-claims IncludeE2EClaimSets=True"
                $claimsIndex = [array]::IndexOf($log, "prepare-claims IncludeE2EClaimSets=True")
                $startIndex = [array]::IndexOf($log, ($log | Where-Object { $_ -like "start-infra*" } | Select-Object -First 1))
                $startIndex | Should -BeGreaterThan $claimsIndex -Because "the matching E2E workspace is reused and startup proceeds"
            }

            It "throws the workspace-mismatch error before any start script runs when the staged workspace lacks the E2E claim sets" {
                Set-RecordingE2EPrepareClaimsScript -FailureMessage "Existing staged bootstrap workspace differs from requested inputs. Diverging field: claims fingerprint mismatch."

                { Invoke-BootstrapWrapper -StartScriptName "start-local-dms.ps1" -EnvironmentFile $script:repo.EnvFile -InfraOnly -IncludeE2EClaimSets } |
                    Should -Throw -ExpectedMessage "*claims fingerprint mismatch*"

                $log = @(Get-Content -LiteralPath $script:callLog)
                $log | Should -Contain "prepare-claims IncludeE2EClaimSets=True"
                @($log | Where-Object { $_ -like "start-*" }) | Should -BeNullOrEmpty -Because "the mismatch must surface before infrastructure starts"
            }

            It "keeps the skip-when-staged behavior without the switch" {
                Set-RecordingE2EPrepareClaimsScript

                Invoke-BootstrapWrapper -StartScriptName "start-local-dms.ps1" -EnvironmentFile $script:repo.EnvFile -InfraOnly

                $log = @(Get-Content -LiteralPath $script:callLog)
                @($log | Where-Object { $_ -like "prepare-claims*" }) | Should -BeNullOrEmpty
                $log | Where-Object { $_ -like "start-infra*" } | Should -Not -BeNullOrEmpty
            }

            It "forwards no switch to prepare-dms-claims.ps1 when staging a fresh workspace without it" {
                Remove-Item -LiteralPath (Join-Path $script:repo.DockerComposeRoot ".bootstrap") -Recurse -Force
                Set-RecordingE2EPrepareClaimsScript

                Invoke-BootstrapWrapper -StartScriptName "start-local-dms.ps1" -EnvironmentFile $script:repo.EnvFile -InfraOnly

                @(Get-Content -LiteralPath $script:callLog) | Should -Contain "prepare-claims IncludeE2EClaimSets=False"
            }
        }
    }

    Context 'wrapper schema staging failure' {
        It 'stops staging before downstream phases when acquisition fails for <Entry> (InfraOnly=<InfraOnly>)' -ForEach @(
            @{ Entry = 'local'; InfraOnly = $true }
            @{ Entry = 'local'; InfraOnly = $false }
            @{ Entry = 'published'; InfraOnly = $false }
        ) {
            $callLog = Join-Path $script:repo.RepoRoot 'call-log-schema-tool-publish-failure.txt'
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            @"
param([Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$callLog' -Value 'prepare-schema'
throw 'Schema tool acquisition failed'
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot 'prepare-dms-schema.ps1') -Encoding utf8

            $entryScript = if ($Entry -eq 'published') { $script:repo.PublishedWrapperScript } else { $script:repo.WrapperScript }
            $failure = $null
            try {
                if ($Entry -eq 'local' -and $InfraOnly) { & $entryScript -EnvironmentFile $script:repo.EnvFile -InfraOnly }
                else { & $entryScript -EnvironmentFile $script:repo.EnvFile }
            }
            catch { $failure = $_.Exception.Message }

            $failure | Should -Be 'Schema tool acquisition failed'
            @(Get-Content -LiteralPath $callLog) | Should -Be @('prepare-schema')
        }
    }

    # =========================================================================
    # DMS-1271 restore-candidate isolation: a non-restore wrapper run resolves
    # the ACTIVE .bootstrap root everywhere - no phase ever receives a
    # .bootstrap-restore path in its argv or sees DMS_BOOTSTRAP_ROOT_OVERRIDE.
    # =========================================================================
    Context "restore-candidate isolation on non-restore wrapper runs" {
        BeforeEach {
            $script:isolationLog = Join-Path $script:repo.RepoRoot "call-log-override-isolation.txt"
            # Stubs with NO param block: every argument the wrapper passes lands verbatim in
            # $args, so the recorded line is the full argv - exactly what the isolation claim is
            # about. The configure stub still returns the result object the wrapper consumes.
            foreach ($stubName in @(
                "prepare-dms-schema.ps1",
                "prepare-dms-claims.ps1",
                "start-local-dms.ps1",
                "configure-local-data-store.ps1",
                "provision-dms-schema.ps1",
                "load-dms-seed-data.ps1"
            )) {
                $resultStatement = if ($stubName -eq "configure-local-data-store.ps1") {
                    "[pscustomobject]@{ DataStoreIds = [long[]]@([long]42); SelectedDataStoreIds = [long[]]@([long]42); RouteContexts = @(); Tenant = ''; SchoolYears = [int[]]@(); HasRouteQualifiedDataStores = `$false }"
                }
                else {
                    ""
                }
                @"
Add-Content -LiteralPath '$script:isolationLog' -Value "$stubName args=[`$(`$args -join ' ')] override=[`$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
$resultStatement
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot $stubName) -Encoding utf8
            }
        }

        It "no phase argv references .bootstrap-restore and the override variable is never set, across staging and full runs" {
            Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue

            # Run 1: fresh checkout - exercises the prepare (staging) phases.
            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly

            # Run 2: complete manifest with seed loading - exercises start, configure,
            # provision, and seed.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DmsBaseUrl "http://localhost:8080" `
                -LoadSeedData `
                -SeedDataPath $script:repo.DockerComposeRoot

            $log = @(Get-Content -LiteralPath $script:isolationLog)

            # Every phase script must have been exercised at least once across the two runs, or
            # the isolation claim would be vacuous for the missing phase.
            foreach ($phaseName in @(
                "prepare-dms-schema.ps1",
                "prepare-dms-claims.ps1",
                "start-local-dms.ps1",
                "configure-local-data-store.ps1",
                "provision-dms-schema.ps1",
                "load-dms-seed-data.ps1"
            )) {
                $log | Where-Object { $_ -like "$phaseName *" } |
                    Should -Not -BeNullOrEmpty -Because "phase '$phaseName' must be exercised by the two runs"
            }

            foreach ($line in $log) {
                $line.Contains(".bootstrap-restore") | Should -BeFalse -Because "no phase argv may reference a restore-candidate path: $line"
                $line | Should -BeLike "*override=[[]]" -Because "no phase may run with DMS_BOOTSTRAP_ROOT_OVERRIDE set: $line"
            }
        }
    }

    # =========================================================================
    # DMS-1271 restore-mode parameter surface (D1): -RestoreTemplate and
    # -PackageDirectory on both entry wrappers, every exclusion failing before
    # any phase invocation.
    # =========================================================================
    Context "restore-mode parameter surface" {
        BeforeEach {
            # Recording stubs for every phase: the exclusion matrix must reject BEFORE any of
            # these is invoked, so the call log must stay nonexistent.
            $script:restoreSurfaceLog = Join-Path $script:repo.RepoRoot "call-log-restore-surface.txt"
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog | Out-Null
        }

        It "both entry scripts declare -RestoreTemplate and -PackageDirectory with help text" {
            foreach ($entryScriptName in @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1")) {
                $entryScriptPath = Join-Path $script:sourceDockerComposeRoot $entryScriptName
                $declaredParameters = Get-DeclaredScriptParameters -Path $entryScriptPath
                $declaredParameters | Should -Contain "RestoreTemplate" -Because "$entryScriptName must declare -RestoreTemplate"
                $declaredParameters | Should -Contain "PackageDirectory" -Because "$entryScriptName must declare -PackageDirectory"

                $entryScriptContent = Get-Content -LiteralPath $entryScriptPath -Raw
                $entryScriptContent.Contains(".PARAMETER RestoreTemplate") | Should -BeTrue -Because "$entryScriptName must document -RestoreTemplate"
                $entryScriptContent.Contains(".PARAMETER PackageDirectory") | Should -BeTrue -Because "$entryScriptName must document -PackageDirectory"
            }
        }

        It "documents restore as manifest and hash verification of one template .nupkg, with no signing language, in <_>" -ForEach @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1") {
            $entryScriptContent = (Get-Content -LiteralPath (Join-Path $script:sourceDockerComposeRoot $_) -Raw) -replace '\s+', ' '
            $entryScriptContent | Should -Match 'a directory holding exactly one matching template \.nupkg\. Requires -RestoreTemplate'
            $entryScriptContent | Should -Not -Match '(?i)attest|trusted database-template|authenticated'
            if ($_ -eq "bootstrap-local-dms.ps1") {
                $entryScriptContent | Should -Match "once the package's manifest and hashes are verified, staged, and cross-checked"
            }
        }

        It "rejects <Name> before any phase invocation" -ForEach @(
            @{ Name = "-RestoreTemplate with -InfraOnly"; Arguments = @{ RestoreTemplate = "Minimal"; InfraOnly = $true }; Expected = "*-RestoreTemplate is not valid with -InfraOnly*" }
            @{ Name = "-RestoreTemplate with -NoDataStore"; Arguments = @{ RestoreTemplate = "Minimal"; NoDataStore = $true }; Expected = "*-RestoreTemplate is not valid with -NoDataStore*" }
            @{ Name = "-RestoreTemplate with -SchoolYearRange"; Arguments = @{ RestoreTemplate = "Populated"; SchoolYearRange = "2024-2025" }; Expected = "*-RestoreTemplate is not valid with -SchoolYearRange*" }
            @{ Name = "a bare -LoadSeedData with -RestoreTemplate"; Arguments = @{ RestoreTemplate = "Populated"; LoadSeedData = $true }; Expected = "*requires its own seed source*bare -LoadSeedData is ambiguous*" }
            @{ Name = "-PackageDirectory without -RestoreTemplate"; Arguments = @{ PackageDirectory = "C:\\packages" }; Expected = "*-PackageDirectory requires -RestoreTemplate*" }
            @{ Name = "-RestoreImageBuild without -RestoreTemplate"; Arguments = @{ RestoreImageBuild = { throw "the image build must not run" } }; Expected = "*-RestoreImageBuild requires -RestoreTemplate*" }
            @{ Name = "-PackageDirectory and -RestoreImageBuild without -RestoreTemplate"; Arguments = @{ PackageDirectory = "C:\\packages"; RestoreImageBuild = { throw "the image build must not run" } }; Expected = "*-PackageDirectory requires -RestoreTemplate*" }
            @{ Name = "-RestoreTemplate with -EnableKafkaCdc"; Arguments = @{ RestoreTemplate = "Minimal"; EnableKafkaCdc = $true }; Expected = "*-RestoreTemplate is not valid with -EnableKafkaCdc*" }
        ) {
            $invocationArguments = $Arguments
            { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile @invocationArguments } |
                Should -Throw $Expected

            $script:restoreSurfaceLog | Should -Not -Exist -Because "every restore-mode exclusion must reject before any phase runs"
        }

        It "rejects -RestoreTemplate with -IncludeE2EClaimSets on <_> before any phase invocation" -ForEach @("start-local-dms.ps1", "start-published-dms.ps1") {
            # -IncludeE2EClaimSets is a test-only Invoke-BootstrapWrapper switch (neither entry script
            # declares it), so the wrapper function is called directly. The restore candidate stages
            # claims without it, so accepting the pair would silently drop the E2E claim sets.
            Import-Module (Join-Path $script:repo.DockerComposeRoot "bootstrap-wrapper.psm1") -Force

            { Invoke-BootstrapWrapper -StartScriptName $_ -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal -IncludeE2EClaimSets } |
                Should -Throw "*-RestoreTemplate is not valid with -IncludeE2EClaimSets*"

            $script:restoreSurfaceLog | Should -Not -Exist -Because "the exclusion must reject before any phase runs"
            Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore" | Should -Not -Exist -Because "no restore candidate workspace may be created"
        }

        It "rejects -RestoreTemplate with -Rebuild before package staging, the image build, or any start" {
            # -Rebuild reaches only the -InfraOnly start, which in restore mode follows the target
            # replacement; an image build for a restore belongs to build-dms.ps1's RestoreImageBuild.
            Copy-DockerComposeFile -FileName "bootstrap-local-dms.ps1" -Destination $script:repo.DockerComposeRoot
            $entryScript = Join-Path $script:repo.DockerComposeRoot "bootstrap-local-dms.ps1"
            New-RestoreStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog
            Install-RestoreSequencingStub -LogPath $script:restoreSurfaceLog -FixtureRoot $script:repo.RepoRoot
            $imageBuildMarker = Join-Path $script:repo.RepoRoot "restore-image-build-ran.txt"
            $imageBuild = [scriptblock]::Create("Set-Content -LiteralPath '$imageBuildMarker' -Value ran")
            try {
                { & $entryScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal -PackageDirectory $script:repo.RepoRoot -Rebuild -RestoreImageBuild $imageBuild } |
                    Should -Throw "*-RestoreTemplate is not valid with -Rebuild*build-dms.ps1 StartEnvironment*"
            }
            finally {
                Remove-RestoreSequencingStub
            }

            $script:restoreSurfaceLog | Should -Not -Exist -Because "no start script, phase, or restore step may run"
            $imageBuildMarker | Should -Not -Exist -Because "the restore image build callback must not run"
            Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore" | Should -Not -Exist -Because "no restore candidate workspace may be created"
        }

        It "rejects a PostgreSQL restore under POSTGRES_USE_TMPFS on <_> before any phase, and does not reject SQL Server" -ForEach @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1") {
            # The start scripts mount PostgreSQL's data directory as tmpfs when POSTGRES_USE_TMPFS is
            # true in the process environment, and the -InfraOnly start after the restore recreates
            # the db container, so the restored target would be lost. SQL Server never uses it.
            Copy-DockerComposeFile -FileName $_ -Destination $script:repo.DockerComposeRoot
            $entryScript = Join-Path $script:repo.DockerComposeRoot $_
            New-RestoreStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog -StartScriptName ($_ -replace "^bootstrap-", "start-")
            Install-RestoreSequencingStub -LogPath $script:restoreSurfaceLog -FixtureRoot $script:repo.RepoRoot
            $callerTmpfs = [System.Environment]::GetEnvironmentVariable("POSTGRES_USE_TMPFS")
            try {
                $env:POSTGRES_USE_TMPFS = "True"

                { & $entryScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal -PackageDirectory $script:repo.RepoRoot } |
                    Should -Throw "*-RestoreTemplate is not valid with POSTGRES_USE_TMPFS=true*"
                $script:restoreSurfaceLog | Should -Not -Exist -Because "the exclusion must reject before any phase or restore step runs"
                Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore" | Should -Not -Exist -Because "no restore candidate workspace may be created"

                & $entryScript -EnvironmentFile $script:repo.EnvFile -DatabaseEngine mssql -RestoreTemplate Minimal -PackageDirectory $script:repo.RepoRoot
                @(Get-Content -LiteralPath $script:restoreSurfaceLog | Where-Object { $_ -like "restore:find template=Minimal*" }) |
                    Should -Not -BeNullOrEmpty -Because "a SQL Server restore does not depend on POSTGRES_USE_TMPFS"
            }
            finally {
                if ($null -eq $callerTmpfs) {
                    Remove-Item -LiteralPath Env:\POSTGRES_USE_TMPFS -ErrorAction SilentlyContinue
                }
                else {
                    $env:POSTGRES_USE_TMPFS = $callerTmpfs
                }
                Remove-RestoreSequencingStub
            }
        }

        It "forwards -RestoreTemplate and -PackageDirectory to Invoke-BootstrapWrapper on <_>" -ForEach @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1") {
            # A valid restore request passes every exclusion and runs the restore pipeline with
            # the forwarded values - proof they arrived at Invoke-BootstrapWrapper.
            Copy-DockerComposeFile -FileName $_ -Destination $script:repo.DockerComposeRoot
            $entryScript = Join-Path $script:repo.DockerComposeRoot $_
            New-RestoreStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreSurfaceLog -StartScriptName ($_ -replace "^bootstrap-", "start-")
            Install-RestoreSequencingStub -LogPath $script:restoreSurfaceLog -FixtureRoot $script:repo.RepoRoot
            try {
                & $entryScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal -PackageDirectory $script:repo.RepoRoot

                $log = @(Get-Content -LiteralPath $script:restoreSurfaceLog)
                @($log | Where-Object { $_ -like "restore:find template=Minimal packagedir=[[]$($script:repo.RepoRoot)]" }) |
                    Should -Not -BeNullOrEmpty -Because "the forwarded restore selection must reach the acquisition step"
            }
            finally {
                Remove-RestoreSequencingStub
            }
        }
    }

    # =========================================================================
    # DMS-1271 restore-mode sequencing (D12): the authoritative order, provision
    # skipped, preflight drop before the real-env -InfraOnly, cleanup on failure.
    # =========================================================================
    Context "restore-mode sequencing" {
        BeforeAll {
            function script:Install-RealRestoreCandidateAndTarget {
                # Replaces two recording stubs with the REAL functions: New-RestoreCandidateWorkspace
                # (it sets DMS_BOOTSTRAP_ROOT_OVERRIDE, builds the candidate, and clears the override)
                # and Resolve-RestoreTargetDatabaseName. Both run inside a privately imported copy of
                # the source module. The copy is prefixed, so none of its other exports shadow the
                # remaining stubs. The prepare phases are stubs that record the override they see and
                # write the candidate manifest through it. Every compose-shaped call (docker, the stop
                # proofs, the database-only stop) is re-stubbed to record the override as well.
                # Returns the module so the caller can remove it.
                param(
                    [Parameter(Mandatory)]
                    [string]$LogPath,

                    [Parameter(Mandatory)]
                    [string]$DockerComposeRoot
                )

                $realModule = Import-Module (Join-Path $script:sourceDockerComposeRoot "bootstrap-restore.psm1") -Force -PassThru -Prefix RealT1
                $log = $LogPath
                $workspaceRoot = Join-Path $DockerComposeRoot ".bootstrap-restore"
                $fixtureManifestModule = Join-Path $DockerComposeRoot "bootstrap-manifest.psm1"
                $schemaStub = Join-Path $DockerComposeRoot "t1-prepare-dms-schema.ps1"
                $claimsStub = Join-Path $DockerComposeRoot "t1-prepare-dms-claims.ps1"
                @"
param([string]`$EnvironmentFile)
Add-Content -LiteralPath '$log' -Value "candidate-prepare-schema override=[`$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
New-Item -ItemType Directory -Path `$env:DMS_BOOTSTRAP_ROOT_OVERRIDE -Force | Out-Null
Set-Content -LiteralPath (Join-Path `$env:DMS_BOOTSTRAP_ROOT_OVERRIDE 'bootstrap-manifest.json') -Value '{"version":1}'
"@ | Set-Content -LiteralPath $schemaStub -Encoding utf8
                @"
Add-Content -LiteralPath '$log' -Value "candidate-prepare-claims override=[`$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
"@ | Set-Content -LiteralPath $claimsStub -Encoding utf8

                Set-Item function:global:New-RestoreCandidateWorkspace {
                    param($EnvironmentFile)
                    Add-Content -LiteralPath $log -Value "restore:candidate"
                    try {
                        & $realModule {
                            param($candidateEnvironmentFile, $candidateWorkspaceRoot, $schemaScriptPath, $claimsScriptPath, $fixtureActiveRoot)
                            New-RestoreCandidateWorkspace `
                                -EnvironmentFile $candidateEnvironmentFile `
                                -WorkspaceRoot $candidateWorkspaceRoot `
                                -PrepareSchemaScriptPath $schemaScriptPath `
                                -PrepareClaimsScriptPath $claimsScriptPath `
                                -ActiveBootstrapRoot $fixtureActiveRoot
                        } $EnvironmentFile $workspaceRoot $schemaStub $claimsStub (Join-Path $DockerComposeRoot ".bootstrap")
                    }
                    finally {
                        # Test plumbing only. Production's finally re-imports the bootstrap-manifest
                        # module that sits beside the real module, which is the source tree's copy.
                        # Point the session back at this fixture's copy so later phases resolve the
                        # fixture workspace.
                        Import-Module $fixtureManifestModule -Force -Global
                    }
                }.GetNewClosure()
                Set-Item function:global:Resolve-RestoreTargetDatabaseName {
                    param($EnvironmentFile, $DatabaseEngine)
                    # Forwards exactly what the wrapper passed, so the trace records the real
                    # resolver's answer to the wrapper's own input.
                    $resolverArguments = $PSBoundParameters
                    $target = & $realModule {
                        param($arguments)
                        Resolve-RestoreTargetDatabaseName @arguments
                    } $resolverArguments
                    Add-Content -LiteralPath $log -Value "restore:resolve-target engine=$DatabaseEngine target=$target"
                    $target
                }.GetNewClosure()
                Set-Item function:global:docker {
                    Add-Content -LiteralPath $log -Value "docker $($args -join ' ') override=[$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
                    $global:LASTEXITCODE = 0
                }.GetNewClosure()
                Set-Item function:global:Assert-DmsComposeProjectStopped {
                    param($ProjectName)
                    Add-Content -LiteralPath $log -Value "restore:stop-proof project=$ProjectName override=[$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
                }.GetNewClosure()
                Set-Item function:global:Stop-RestoreDatabaseOnlySlice {
                    param($ProjectName, $DatabaseEngine, $EnvironmentFile)
                    Add-Content -LiteralPath $log -Value "restore:stop-db project=$ProjectName engine=$DatabaseEngine override=[$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
                }.GetNewClosure()
                # Records the target the destructive step receives, not only the identity.
                Set-Item function:global:Invoke-RestoreTargetReplacement {
                    param($Stage, $TargetDatabaseName, $PackageSourceIdentity, $DatabaseEngine, $ContainerName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName)
                    Add-Content -LiteralPath $log -Value "restore:replacement target=$TargetDatabaseName package-identity=$PackageSourceIdentity"
                    [pscustomobject]@{ TargetDatabaseName = $TargetDatabaseName; RestoredSourceIdentity = "33333333-3333-3333-3333-333333333333" }
                }.GetNewClosure()
                return $realModule
            }

            function script:New-OverrideRecordingStartScriptStub {
                # The restore start-script stub (-DbOnly aware) that also records the root override
                # each invocation sees: every start script runs docker compose in production.
                param(
                    [Parameter(Mandatory)]
                    [string]$Directory,

                    [Parameter(Mandatory)]
                    [string]$CallLogPath
                )

                @"
param(
    [switch] `$InfraOnly,
    [switch] `$DmsOnly,
    [switch] `$DbOnly,
    [switch] `$EnableConfig,
    [string] `$EnvironmentFile,
    [string] `$IdentityProvider,
    [string] `$DmsBaseUrl,
    [string] `$DatabaseEngine,
    [switch] `$SeparateConfigDatabase,
    [switch] `$SuppressWrapperContinuationGuidance,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
`$label = if (`$DbOnly) { "start-db-only" }
          elseif (`$InfraOnly) { "start-infra" }
          elseif (`$DmsOnly) { "start-dms" }
          else { "start-legacy" }
if (-not [string]::IsNullOrWhiteSpace(`$EnvironmentFile) -and -not (Test-Path -LiteralPath `$EnvironmentFile)) {
    throw "start stub: environment file does not exist: `$EnvironmentFile"
}
Add-Content -LiteralPath '$CallLogPath' -Value "`$label env=`$EnvironmentFile override=[`$env:DMS_BOOTSTRAP_ROOT_OVERRIDE]"
"@ | Set-Content -LiteralPath (Join-Path $Directory "start-local-dms.ps1") -Encoding utf8
            }

            # The complete D12 order of one restore run, as patterns (with occurrences) over the
            # override-recording log: both stop-proof pairs, both -DbOnly starts, both preflight drops.
            $script:repeatedRestoreOrder = @(
                @{ Pattern = "restore:resolve-target*" }
                @{ Pattern = "restore:name-safety*" }
                @{ Pattern = "restore:find template=Minimal*" }
                @{ Pattern = "restore:hash" }
                @{ Pattern = "restore:stage" }
                @{ Pattern = "restore:candidate" }
                @{ Pattern = "candidate-prepare-schema*" }
                @{ Pattern = "candidate-prepare-claims*" }
                @{ Pattern = "restore:crosscheck" }
                @{ Pattern = "restore:stop-proof project=dms-local*" }
                @{ Pattern = "restore:stop-proof project=dms-published*" }
                @{ Pattern = "start-db-only env=*preflight.env override=*" }
                @{ Pattern = "restore:target-safety" }
                @{ Pattern = "restore:scratch template=Minimal" }
                @{ Pattern = "restore:preflight-drop name=[[]edfi_dms_restore_preflight_*" }
                @{ Pattern = "restore:stop-db project=dms-local*" }
                @{ Pattern = "restore:stop-proof project=dms-local*"; Occurrence = 2 }
                @{ Pattern = "restore:stop-proof project=dms-published*"; Occurrence = 2 }
                @{ Pattern = "restore:publish" }
                @{ Pattern = "start-db-only env=*preflight.env override=*"; Occurrence = 2 }
                @{ Pattern = "restore:replacement target=edfi_dms_repeat_target package-identity=11111111-1111-1111-1111-111111111111" }
                @{ Pattern = "restore:preflight-drop name=[[]edfi_dms_restore_preflight_*"; Occurrence = 2 }
                @{ Pattern = "start-infra env=*" }
                @{ Pattern = "configure*" }
                @{ Pattern = "start-dms env=*" }
            )
        }

        BeforeEach {
            $script:restoreLog = Join-Path $script:repo.RepoRoot "call-log-restore-sequencing.txt"
            # With bootstrap-manifest present, Get-EffectiveBootstrapEnvFile materializes REAL
            # derived env files - the production behavior whose survival across the whole-tree
            # commit these tests pin.
            Copy-DockerComposeFile -FileName "bootstrap-manifest.psm1" -Destination $script:repo.DockerComposeRoot
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            New-RestoreStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog | Out-Null
            @"
Add-Content -LiteralPath '$script:restoreLog' -Value "seed args=[`$(`$args -join ' ')]"
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "load-dms-seed-data.ps1") -Encoding utf8
        }

        AfterEach {
            Remove-RestoreSequencingStub
        }

        It "runs the D12 order: no Docker before the cross-check, both -DbOnly slices on the preflight env, preflight drop before the real-env -InfraOnly, and NO provision" {
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal

            $log = @(Get-Content -LiteralPath $script:restoreLog)

            # The authoritative order, asserted as strictly increasing indices.
            $orderedPatterns = @(
                "restore:name-safety*",
                "restore:find template=Minimal*",
                "restore:hash",
                "restore:stage",
                "restore:candidate",
                "restore:crosscheck",
                "restore:stop-proof project=dms-local",
                "restore:stop-proof project=dms-published",
                "start-db-only env=*preflight.env",
                "restore:tcp-ready",
                "restore:target-safety",
                "restore:scratch template=Minimal",
                "restore:preflight-drop name=[[]edfi_dms_restore_preflight_*",
                "restore:stop-db project=dms-local*",
                "restore:publish",
                "restore:replacement package-identity=11111111-1111-1111-1111-111111111111",
                "start-infra env=*",
                "configure*",
                "start-dms env=*"
            )
            $previousIndex = -1
            foreach ($pattern in $orderedPatterns) {
                $currentIndex = Get-RestoreLogIndex -Log $log -Pattern $pattern
                $currentIndex | Should -BeGreaterThan $previousIndex -Because "'$pattern' must appear after the previous step"
                $previousIndex = $currentIndex
            }

            # The TCP readiness gate runs once, between the first -DbOnly and the first catalog read.
            @($log | Where-Object { $_ -eq "restore:tcp-ready" }).Count | Should -Be 1
            Get-RestoreLogIndex -Log $log -Pattern "restore:tcp-ready" |
                Should -BeLessThan (Get-RestoreLogIndex -Log $log -Pattern "start-db-only*" -Occurrence 2)

            # No Docker activity of any kind before the cross-check completes: nothing in the
            # log prefix ahead of it may be a start-script invocation, a raw docker call, or the
            # container-lifecycle steps. Asserted over the slice rather than by first-index, so
            # the claim holds whether or not such a line exists anywhere at all.
            $crossCheckIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:crosscheck"
            $crossCheckIndex | Should -BeGreaterThan -1
            @($log[0..($crossCheckIndex - 1)] | Where-Object {
                    $_ -like "start-*" -or $_ -like "docker *" -or $_ -like "restore:stop-db*" -or $_ -like "restore:stop-proof*"
                }) | Should -BeNullOrEmpty -Because "acquisition, staging, and the cross-check must all complete before any container is touched"

            # Both -DbOnly slices run on the SAME preflight env; the real -InfraOnly does not.
            $dbOnlyLines = @($log | Where-Object { $_ -like "start-db-only*" })
            $dbOnlyLines.Count | Should -Be 2
            foreach ($dbOnlyLine in $dbOnlyLines) { $dbOnlyLine | Should -BeLike "*preflight.env" }
            # The post-publish phases run on the restore-effective derived env, which lives in
            # the restore workspace so the whole-tree commit (the publish stub really removes
            # and replaces active .bootstrap, and the start stub throws on a missing env file)
            # cannot delete it out from under them.
            @($log | Where-Object { $_ -like "start-infra *" })[0] | Should -BeLike "*.env.restore-effective"

            # The second -DbOnly slice comes after the publish, the replacement after that, and
            # the SECOND preflight drop lands between the replacement and the real -InfraOnly.
            $publishIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:publish"
            $secondDbOnlyIndex = Get-RestoreLogIndex -Log $log -Pattern "start-db-only*" -Occurrence 2
            $replacementIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:replacement*"
            $secondPreflightDropIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:preflight-drop*" -Occurrence 2
            $infraIndex = Get-RestoreLogIndex -Log $log -Pattern "start-infra *"
            $secondDbOnlyIndex | Should -BeGreaterThan $publishIndex
            $replacementIndex | Should -BeGreaterThan $secondDbOnlyIndex
            $secondPreflightDropIndex | Should -BeGreaterThan $replacementIndex
            $infraIndex | Should -BeGreaterThan $secondPreflightDropIndex

            # Two stop-proof PAIRS: before the first -DbOnly and again before the commit.
            @($log | Where-Object { $_ -like "restore:stop-proof*" }).Count | Should -Be 4
            $secondStopProofPairIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:stop-proof project=dms-local" -Occurrence 2
            $secondStopProofPairIndex | Should -BeGreaterThan (Get-RestoreLogIndex -Log $log -Pattern "restore:stop-db project=dms-local*")
            $publishIndex | Should -BeGreaterThan $secondStopProofPairIndex

            # The database-only slice is stopped with the SAME shape it was started with: this
            # run's project, the preflight env file, and the engine's database-only compose file.
            # Nothing removes volumes: no "down" and no -v anywhere in the restore branch.
            $stopDbLine = $log[(Get-RestoreLogIndex -Log $log -Pattern "restore:stop-db*")]
            $stopDbLine | Should -BeLike "*project=dms-local engine=postgresql*"
            $stopDbLine | Should -BeLike "*env=[[]*preflight.env]*"
            $stopDbLine | Should -BeLike "*files=[[]postgresql.compose.yml]*"
            $wrapperSource = Get-Content -LiteralPath (Join-Path $script:sourceDockerComposeRoot "bootstrap-wrapper.psm1") -Raw
            # No bare compose invocation survives anywhere in the wrapper: every remaining
            # mention is commentary. (The helper's own argv contract - stop/db only, carrying the
            # database-only compose files and the preflight env file, never down and never -v -
            # is pinned by the Stop-RestoreDatabaseOnlySlice unit tests against the real module.)
            $wrapperSource | Should -Not -Match '(?m)^\s*docker compose'
            $wrapperSource.Contains("Stop-RestoreDatabaseOnlySlice") | Should -BeTrue

            # Restore mode NEVER provisions, never runs the prepare scripts against the active
            # workspace, and cleans the package stage in finally.
            $log | Should -Not -Contain "provision"
            @($log | Where-Object { $_ -like "prepare-*" }) | Should -BeNullOrEmpty
            $log | Should -Contain "restore:remove-stage"

            # Both derived transients are one-run state: the preflight env is removed by the
            # restore branch's finally, the restore-effective env at the end of the run.
            Test-Path -LiteralPath (Join-Path $script:repo.RepoRoot "preflight.env") | Should -BeFalse
            Test-Path -LiteralPath (Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore/derived/.env.restore-effective") | Should -BeFalse
        }

        It "never runs compose or docker while the real candidate build's root override is set, which both prepare phases see" {
            New-OverrideRecordingStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            try {
                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal

                $log = @(Get-Content -LiteralPath $script:restoreLog)
                $workspaceRoot = Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore"

                # The recorder demonstrably sees the override: both prepare phases ran under it, and
                # it pointed at the candidate the real helper created.
                $prepareLines = @($log | Where-Object { $_ -like "candidate-prepare-*" })
                $prepareLines.Count | Should -Be 2
                $prepareLines[0] | Should -BeLike "candidate-prepare-schema override=[[]$workspaceRoot*candidate-*]"
                $prepareLines[1] | Should -BeLike "candidate-prepare-claims override=[[]$workspaceRoot*candidate-*]"

                # Every compose-shaped call of the run recorded the override unset.
                $composeLines = @($log | Where-Object {
                        $_ -like "start-*" -or $_ -like "docker *" -or $_ -like "restore:stop-proof*" -or $_ -like "restore:stop-db*"
                    })
                @($composeLines | Where-Object { $_ -like "start-db-only*" }).Count | Should -Be 2
                @($composeLines | Where-Object { $_ -like "start-infra*" }).Count | Should -Be 1
                @($composeLines | Where-Object { $_ -like "start-dms*" }).Count | Should -Be 1
                @($composeLines | Where-Object { $_ -like "restore:stop-proof*" }).Count | Should -Be 4
                @($composeLines | Where-Object { $_ -like "restore:stop-db*" }).Count | Should -Be 1
                @($composeLines | Where-Object { $_ -notlike "* override=[[]]" }) |
                    Should -BeNullOrEmpty -Because "no compose or docker invocation may run while DMS_BOOTSTRAP_ROOT_OVERRIDE is set"

                # Both prepare phases ran before the first compose-shaped call.
                $lastPrepareIndex = Get-RestoreLogIndex -Log $log -Pattern "candidate-prepare-*" -Occurrence 2
                $firstComposeIndex = [array]::IndexOf($log, $composeLines[0])
                $firstComposeIndex | Should -BeGreaterThan $lastPrepareIndex

                # The override does not outlive the run, and the committed workspace is the real
                # helper's candidate.
                Test-Path Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE | Should -BeFalse
                @(Get-ChildItem -LiteralPath $workspaceRoot -Directory -Filter "candidate-*" -ErrorAction SilentlyContinue) | Should -BeNullOrEmpty
                Join-Path $script:repo.BootstrapRoot "bootstrap-manifest.json" | Should -Exist
            }
            finally {
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "runs the DMS_SCHEMA_TOOL_PATH tool the candidate prepare phase sees in the real cross-check and hands it to scratch validation" {
            # An external tool outside every default discovery location. The candidate schema stub
            # writes a complete candidate, so the REAL cross-check reads it and runs the tool.
            $externalTool = Join-Path $script:repo.RepoRoot "external-tools/api-schema-tools.ps1"
            New-Item -ItemType Directory -Path (Split-Path -Parent $externalTool) -Force | Out-Null
            @"
Add-Content -LiteralPath '$script:restoreLog' -Value "external-tool `$(`$args[0]) `$(`$args[1])"
`$outputDirectory = `$args[[array]::IndexOf(`$args, '--output') + 1]
New-Item -ItemType Directory -Path `$outputDirectory -Force | Out-Null
Set-Content -LiteralPath (Join-Path `$outputDirectory 'ddl.manifest.json') -Value '{"relational_mapping_version":"v-external"}'
exit 0
"@ | Set-Content -LiteralPath $externalTool -Encoding utf8

            New-OverrideRecordingStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            @"
param([string]`$EnvironmentFile)
Add-Content -LiteralPath '$script:restoreLog' -Value "candidate-prepare-schema tool=[`$env:DMS_SCHEMA_TOOL_PATH]"
`$schemaDirectory = Join-Path `$env:DMS_BOOTSTRAP_ROOT_OVERRIDE 'ApiSchema/schemas/Ed-Fi'
New-Item -ItemType Directory -Path `$schemaDirectory -Force | Out-Null
Set-Content -LiteralPath (Join-Path `$schemaDirectory 'ApiSchema.json') -Value '{}'
Set-Content -LiteralPath (Join-Path `$env:DMS_BOOTSTRAP_ROOT_OVERRIDE 'ApiSchema/bootstrap-api-schema-manifest.json') -Value '{"version":1,"projects":[{"projectEndpointName":"ed-fi","isExtensionProject":false,"schemaPath":"schemas/Ed-Fi/ApiSchema.json"}]}'
Set-Content -LiteralPath (Join-Path `$env:DMS_BOOTSTRAP_ROOT_OVERRIDE 'bootstrap-manifest.json') -Value '{"version":1,"schema":{"dataStandardVersion":"5.2.0","apiSchemaFormatVersion":"1.0.0","effectiveSchemaHash":"$("ab" * 32)","apiSchemaManifestPath":"ApiSchema/bootstrap-api-schema-manifest.json","selectedExtensions":[]}}'
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "t1-prepare-dms-schema.ps1") -Encoding utf8

            $log = $script:restoreLog
            $stageDirectory = Join-Path $script:repo.RepoRoot "stage"
            Set-Item function:global:Initialize-RestorePackageStage {
                param($Package, $PackageSha256, $DatabaseEngine, $RestoreTemplate)
                Add-Content -LiteralPath $log -Value "restore:stage"
                New-Item -ItemType Directory -Path $stageDirectory -Force | Out-Null
                [pscustomobject]@{
                    StageDirectory = $stageDirectory
                    Manifest       = [pscustomobject]@{
                        databaseEngine = "postgresql"; documentJsonColumnType = "jsonb"; dataStandardVersion = "5.2.0"
                        apiSchemaFormatVersion = "1.0.0"; effectiveSchemaHash = ("ab" * 32); relationalMappingVersion = "v-external"; projects = @("edfi")
                    }
                }
            }.GetNewClosure()
            Set-Item function:global:Invoke-RestoreCandidateCrossCheck {
                param($Manifest, $CandidateDirectory, $DatabaseEngine, $StageDirectory, $SchemaToolPath)
                Add-Content -LiteralPath $log -Value "restore:crosscheck"
                $crossCheckArguments = $PSBoundParameters
                & $realModule { param($arguments) Invoke-RestoreCandidateCrossCheck @arguments } $crossCheckArguments
            }.GetNewClosure()
            Set-Item function:global:Invoke-RestoreScratchValidation {
                param($Stage, $CandidateFact, $RestoreTemplate, $DatabaseEngine, $SchemaToolPath, $MssqlPassword, $PostgresUser)
                Add-Content -LiteralPath $log -Value "restore:scratch tool=[$SchemaToolPath] schema-files=[$(@($CandidateFact.SchemaFilePaths).Count)]"
                [pscustomobject]@{ PackageSourceIdentity = "11111111-1111-1111-1111-111111111111"; ScratchFacts = $null; ProjectSchemaNames = @("edfi") }
            }.GetNewClosure()

            $callerToolPath = [System.Environment]::GetEnvironmentVariable("DMS_SCHEMA_TOOL_PATH")
            $env:DMS_SCHEMA_TOOL_PATH = $externalTool
            try {
                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal

                $lines = @(Get-Content -LiteralPath $script:restoreLog)
                @($lines | Where-Object { $_ -like "candidate-prepare-schema *" }) | Should -Be @("candidate-prepare-schema tool=[$externalTool]")
                @($lines | Where-Object { $_ -like "external-tool *" }) |
                    Should -Be @("external-tool ddl emit") -Because "the cross-check must run the configured tool, not a default-discovered build"
                @($lines | Where-Object { $_ -like "restore:scratch *" }) |
                    Should -Be @("restore:scratch tool=[$externalTool] schema-files=[1]") -Because "the scratch inventory derivation must receive the configured tool"
                Get-RestoreLogIndex -Log $lines -Pattern "restore:replacement*" | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "external-tool *")
            }
            finally {
                if ($null -eq $callerToolPath) {
                    Remove-Item Env:\DMS_SCHEMA_TOOL_PATH -ErrorAction SilentlyContinue
                }
                else {
                    $env:DMS_SCHEMA_TOOL_PATH = $callerToolPath
                }
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "restores twice in a row into the same configured target, each run the full D12 sequence, neither provisioning" {
            # A non-default target name, so a run that fell back to the default would show.
            $repeatEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.repeat-target"
            @(Get-Content -LiteralPath $script:repo.EnvFile) -replace '^POSTGRES_DB_NAME=.*$', 'POSTGRES_DB_NAME=edfi_dms_repeat_target' |
                Set-Content -LiteralPath $repeatEnvFile -Encoding utf8
            New-OverrideRecordingStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            try {
                & $script:repo.WrapperScript -EnvironmentFile $repeatEnvFile -RestoreTemplate Minimal
                $firstRunLength = @(Get-Content -LiteralPath $script:restoreLog).Count

                # The second invocation meets the workspace the first one committed.
                Join-Path $script:repo.BootstrapRoot "bootstrap-manifest.json" | Should -Exist

                & $script:repo.WrapperScript -EnvironmentFile $repeatEnvFile -RestoreTemplate Minimal

                $log = @(Get-Content -LiteralPath $script:restoreLog)
                $log.Count | Should -BeGreaterThan $firstRunLength
                $runs = @(
                    [pscustomobject]@{ Name = "first"; Lines = @($log[0..($firstRunLength - 1)]) }
                    [pscustomobject]@{ Name = "second"; Lines = @($log[$firstRunLength..($log.Count - 1)]) }
                )
                foreach ($run in $runs) {
                    $lines = [string[]]$run.Lines
                    @($lines | Where-Object { $_ -like "restore:resolve-target*" }) |
                        Should -Be @("restore:resolve-target engine=postgresql target=edfi_dms_repeat_target") -Because "the $($run.Name) run resolves the configured target"
                    @($lines | Where-Object { $_ -like "restore:name-safety*" }) |
                        Should -Be @("restore:name-safety target=edfi_dms_repeat_target") -Because "the $($run.Name) run checks that same target"

                    $previousIndex = -1
                    foreach ($step in $script:repeatedRestoreOrder) {
                        $occurrence = if ($step.ContainsKey("Occurrence")) { $step.Occurrence } else { 1 }
                        $currentIndex = Get-RestoreLogIndex -Log $lines -Pattern $step.Pattern -Occurrence $occurrence
                        $currentIndex | Should -BeGreaterThan $previousIndex -Because "in the $($run.Name) run, '$($step.Pattern)' (occurrence $occurrence) must appear after the previous step"
                        $previousIndex = $currentIndex
                    }
                    @($lines | Where-Object { $_ -like "restore:stop-proof*" }).Count | Should -Be 4 -Because "the $($run.Name) run proves the stop twice for both projects"
                    @($lines | Where-Object { $_ -like "start-db-only*" }).Count | Should -Be 2 -Because "the $($run.Name) run restarts the database once for scratch and once for the replacement"

                    @($lines | Where-Object { $_ -like "restore:replacement*" }) |
                        Should -Be @("restore:replacement target=edfi_dms_repeat_target package-identity=11111111-1111-1111-1111-111111111111") -Because "the $($run.Name) run replaces exactly the configured target, once"
                    @($lines | Where-Object { $_ -eq "restore:publish" }).Count | Should -Be 1
                    $lines | Should -Not -Contain "provision" -Because "the $($run.Name) run must not provision"
                    $lines | Should -Contain "restore:remove-stage"
                }

                @(Get-ChildItem -LiteralPath (Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore") -Directory -Filter "candidate-*" -ErrorAction SilentlyContinue) | Should -BeNullOrEmpty
                Test-Path -LiteralPath (Join-Path $script:repo.RepoRoot "preflight.env") | Should -BeFalse
                Test-Path -LiteralPath (Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore/derived/.env.restore-effective") | Should -BeFalse
                Test-Path Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE | Should -BeFalse
            }
            finally {
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "replaces and registers the database Compose selects when a case-distinct alias would redirect a case-insensitive read" {
            # RESTORE_DB and restore_db are distinct dotenv identifiers, and Compose resolves
            # POSTGRES_DB_NAME=${RESTORE_DB} against the declarations before it: 'chosen'. A
            # case-insensitive table merges the two and selects 'unrelated'. The env file goes
            # through the real effective-env pipeline and the real resolver. Shared topology:
            # configure's own env read is case-insensitive, so it must be handed the target.
            @"
param(
    [string] `$DataStoreDatabaseName,
    [string] `$RestoreTargetDatabaseName,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$script:restoreLog' -Value "configure dataStore=[`$DataStoreDatabaseName] restoreTarget=[`$RestoreTargetDatabaseName]"
[pscustomobject]@{ DataStoreIds = [long[]] @(42); SelectedDataStoreIds = [long[]] @(42); RouteContexts = @(); Tenant = ''; SchoolYears = [int[]] @(); HasRouteQualifiedDataStores = `$false }
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "configure-local-data-store.ps1") -Encoding utf8
            $aliasEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.case-alias"
            $aliasLines = foreach ($line in @(Get-Content -LiteralPath $script:repo.EnvFile)) {
                if ($line -match '^POSTGRES_DB_NAME=') {
                    "RESTORE_DB=chosen"
                    "restore_db=unrelated"
                    'POSTGRES_DB_NAME=${RESTORE_DB}'
                }
                else {
                    $line
                }
            }
            $aliasLines | Set-Content -LiteralPath $aliasEnvFile -Encoding utf8
            New-OverrideRecordingStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            try {
                & $script:repo.WrapperScript -EnvironmentFile $aliasEnvFile -RestoreTemplate Minimal

                $lines = @(Get-Content -LiteralPath $script:restoreLog)
                @($lines | Where-Object { $_ -like "restore:resolve-target*" }) |
                    Should -Be @("restore:resolve-target engine=postgresql target=chosen")
                @($lines | Where-Object { $_ -like "restore:name-safety*" }) |
                    Should -Be @("restore:name-safety target=chosen")
                @($lines | Where-Object { $_ -like "restore:replacement*" }) |
                    Should -Be @("restore:replacement target=chosen package-identity=11111111-1111-1111-1111-111111111111") -Because "the destructive step must replace the database Compose selects"
                @($lines | Where-Object { $_ -like "configure *" }) |
                    Should -Be @("configure dataStore=[chosen] restoreTarget=[]") -Because "the data store must be registered against the database the restore replaced"
                @($lines | Where-Object { $_ -like "*unrelated*" }) | Should -BeNullOrEmpty
            }
            finally {
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "separate topology: the CMS exclusion receives the Configuration Service database Compose selects, not a case-variant key" {
            # Separate topology rewrites the declared CONFIGURATION_SERVICE_DATABASE_NAME (the .env.example
            # shape) to edfi_configurationservice in place. The later lowercase
            # configuration_service_database_name is a different dotenv key that survives that pipeline; a
            # case-insensitive table would hand it to the exclusion.
            $cmsAliasEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.cms-case-alias"
            @(Get-Content -LiteralPath $script:repo.EnvFile) + @('CONFIGURATION_SERVICE_DATABASE_NAME=${POSTGRES_DB_NAME}', "configuration_service_database_name=unrelated_cms") |
                Set-Content -LiteralPath $cmsAliasEnvFile -Encoding utf8
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $log = $script:restoreLog
            Set-Item function:global:Assert-RestoreTargetDatabaseNameSafe {
                param($DatabaseEngine, $TargetDatabaseName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName)
                Add-Content -LiteralPath $log -Value "restore:name-safety separate=$($SeparateConfigDatabase.IsPresent) cms=[$EffectiveConfigDatabaseName]"
            }.GetNewClosure()
            Set-Item function:global:Assert-RestoreTargetSafety {
                param($DatabaseEngine, $TargetDatabaseName, $Manifest, $ContainerName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName, $MssqlPassword)
                Add-Content -LiteralPath $log -Value "restore:target-safety separate=$($SeparateConfigDatabase.IsPresent) cms=[$EffectiveConfigDatabaseName]"
            }.GetNewClosure()
            Set-Item function:global:Invoke-RestoreTargetReplacement {
                param($Stage, $TargetDatabaseName, $PackageSourceIdentity, $DatabaseEngine, $ContainerName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName, $MssqlPassword)
                Add-Content -LiteralPath $log -Value "restore:replacement separate=$($SeparateConfigDatabase.IsPresent) cms=[$EffectiveConfigDatabaseName]"
                [pscustomobject]@{ TargetDatabaseName = $TargetDatabaseName; RestoredSourceIdentity = "33333333-3333-3333-3333-333333333333" }
            }.GetNewClosure()

            & $script:repo.WrapperScript -EnvironmentFile $cmsAliasEnvFile -SeparateConfigDatabase -RestoreTemplate Minimal

            $lines = @(Get-Content -LiteralPath $script:restoreLog)
            $cmsLines = @($lines | Where-Object { $_ -like "*cms=*" })
            $cmsLines | Should -Be @(
                "restore:name-safety separate=True cms=[edfi_configurationservice]"
                "restore:target-safety separate=True cms=[edfi_configurationservice]"
                "restore:replacement separate=True cms=[edfi_configurationservice]"
            )
        }

        It "SQL Server separate topology: refuses MSSQL_DB_NAME=<Target> while an ambient CONFIGURATION_SERVICE_DATABASE_NAME names another database, before any candidate, Docker, or target work" -ForEach @(
            @{ Target = "edfi_configurationservice" }
            @{ Target = "EDFI_ConfigurationService" }
        ) {
            # The SQL Server separate topology's CMS database is edfi_configurationservice; the
            # check that enforces it runs only at the CMS-participating start, after restore. An
            # ambient override moves the effective CMS name the exclusion compares against, so
            # only the fixed name keeps the real CMS database out of reach.
            # MSSQL_DB_NAME comes from the engine overlay the wrapper composes onto the base env
            # (this fixture is per-test, so its copy is edited in place).
            $mssqlOverlay = Join-Path $script:repo.DockerComposeRoot ".env.mssql"
            $overlayLines = @(Get-Content -LiteralPath $mssqlOverlay)
            @($overlayLines | Where-Object { $_ -clike "MSSQL_DB_NAME=*" }) | Should -HaveCount 1
            $overlayLines -creplace '^MSSQL_DB_NAME=.*$', "MSSQL_DB_NAME=$Target" | Set-Content -LiteralPath $mssqlOverlay -Encoding utf8
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            $log = $script:restoreLog
            # The real guard, logging what the wrapper hands it.
            Set-Item function:global:Assert-RestoreTargetDatabaseNameSafe {
                param($DatabaseEngine, $TargetDatabaseName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName)
                Add-Content -LiteralPath $log -Value "restore:name-safety target=$TargetDatabaseName cms=[$EffectiveConfigDatabaseName]"
                $guardArguments = $PSBoundParameters
                & $realModule { param($arguments) Assert-RestoreTargetDatabaseNameSafe @arguments } $guardArguments
            }.GetNewClosure()
            $savedAmbient = [System.Environment]::GetEnvironmentVariable("CONFIGURATION_SERVICE_DATABASE_NAME")
            $env:CONFIGURATION_SERVICE_DATABASE_NAME = "ambient_cms"
            try {
                { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -DatabaseEngine mssql -SeparateConfigDatabase -RestoreTemplate Minimal } |
                    Should -Throw "The restore target database resolves to 'edfi_configurationservice', the dedicated Configuration Service database the SQL Server separate topology selected by -SeparateConfigDatabase uses. Restore never replaces a separate Configuration Service database."

                # The refusal is the parameter-time check: nothing after it ran - no package work,
                # candidate, stop proof, Docker command, database-only start, or replacement.
                @(Get-Content -LiteralPath $script:restoreLog) | Should -Be @(
                    "restore:resolve-target engine=mssql target=$Target"
                    "restore:name-safety target=$Target cms=[ambient_cms]"
                )
                # No candidate and no active workspace: only the (emptied) derived-env directory the
                # wrapper's env resolution uses remains.
                $restoreRoot = Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore"
                @(Get-ChildItem -LiteralPath $restoreRoot -Recurse -Force -File -ErrorAction SilentlyContinue) | Should -HaveCount 0
                @(Get-ChildItem -LiteralPath $restoreRoot -Force -Directory -ErrorAction SilentlyContinue | ForEach-Object Name) | Should -Be @("derived")
                Test-Path -LiteralPath (Join-Path $script:repo.DockerComposeRoot ".bootstrap") | Should -BeFalse
            }
            finally {
                if ($null -eq $savedAmbient) { Remove-Item Env:\CONFIGURATION_SERVICE_DATABASE_NAME -ErrorAction SilentlyContinue }
                else { $env:CONFIGURATION_SERVICE_DATABASE_NAME = $savedAmbient }
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "PostgreSQL: the preflight drop before the commit is required, the later drops are not (<Case>)" -ForEach @(
            @{ Case = "drop succeeds"; FailRequired = $false }
            @{ Case = "required drop fails"; FailRequired = $true }
        ) {
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $log = $script:restoreLog
            $failRequired = $FailRequired
            Set-Item function:global:Remove-RestorePreflightDatabase {
                param($DatabaseEngine, $PreflightDatabaseName, $ContainerName, [switch]$Required)
                Add-Content -LiteralPath $log -Value "restore:preflight-drop name=[$PreflightDatabaseName] required=$($Required.IsPresent)"
                if ($Required -and $failRequired) { throw "injected required preflight cleanup failure" }
            }.GetNewClosure()

            $run = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal }
            if ($FailRequired) {
                $run | Should -Throw "*injected required preflight cleanup failure*"
            }
            else {
                & $run
            }

            $lines = @(Get-Content -LiteralPath $script:restoreLog)
            $dropLines = @($lines | Where-Object { $_ -like "restore:preflight-drop*" })
            $preflightName = "edfi_dms_restore_preflight_0123456789ab"
            if ($FailRequired) {
                # The scratch proof passed, but its required cleanup did not: nothing publishes the
                # candidate, replaces the target, or starts CMS. The finally repeats the drop
                # best-effort, then stops the slice this run started.
                $dropLines | Should -Be @("restore:preflight-drop name=[$preflightName] required=True", "restore:preflight-drop name=[$preflightName] required=False")
                Get-RestoreLogIndex -Log $lines -Pattern "restore:preflight-drop*" | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:scratch template=Minimal")
                @($lines | Where-Object { $_ -like "restore:stop-db*" }).Count | Should -Be 1
                Get-RestoreLogIndex -Log $lines -Pattern "restore:stop-db*" | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:preflight-drop*" -Occurrence 2)
                $lines | Should -Not -Contain "restore:publish"
                @($lines | Where-Object { $_ -like "restore:replacement*" }) | Should -BeNullOrEmpty
                @($lines | Where-Object { $_ -like "start-infra*" }) | Should -BeNullOrEmpty
                $lines | Should -Contain "restore:remove-stage"
            }
            else {
                # Required before the commit; after the replacement the database is already gone,
                # so that repeat stays best-effort, and the finally has nothing left to drop.
                $dropLines | Should -Be @("restore:preflight-drop name=[$preflightName] required=True", "restore:preflight-drop name=[$preflightName] required=False")
                Get-RestoreLogIndex -Log $lines -Pattern "restore:publish" | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:preflight-drop*")
                Get-RestoreLogIndex -Log $lines -Pattern "restore:preflight-drop*" -Occurrence 2 | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:replacement*")
            }
        }

        It "targets the dms-published compose project for the published wrapper" {
            Copy-DockerComposeFile -FileName "bootstrap-published-dms.ps1" -Destination $script:repo.DockerComposeRoot
            New-RestoreStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog -StartScriptName "start-published-dms.ps1" | Out-Null
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot

            & (Join-Path $script:repo.DockerComposeRoot "bootstrap-published-dms.ps1") -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal

            @(Get-Content -LiteralPath $script:restoreLog) | Where-Object { $_ -like "restore:stop-db project=dms-published *" } |
                Should -Not -BeNullOrEmpty
        }

        It "forwards the explicit supplemental seed after the restored stack is up" {
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Populated -LoadSeedData -SeedTemplate Populated

            $log = @(Get-Content -LiteralPath $script:restoreLog)
            $seedIndex = Get-RestoreLogIndex -Log $log -Pattern "seed args=*"
            $seedIndex | Should -BeGreaterThan (Get-RestoreLogIndex -Log $log -Pattern "start-dms env=*")
            $log[$seedIndex] | Should -BeLike "*-SeedTemplate*Populated*"
            $log | Should -Not -Contain "provision"
        }

        It "an injected failure at the target replacement still drops the preflight database (finally) and never reaches -InfraOnly" {
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt @("Invoke-RestoreTargetReplacement")

            { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal } |
                Should -Throw "*injected Invoke-RestoreTargetReplacement failure*"

            $log = @(Get-Content -LiteralPath $script:restoreLog)
            $replacementIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:replacement*"
            $finalPreflightDropIndex = Get-RestoreLogIndex -Log $log -Pattern "restore:preflight-drop*" -Occurrence 2
            $finalPreflightDropIndex | Should -BeGreaterThan $replacementIndex -Because "the finally must still drop the preflight database"
            @($log | Where-Object { $_ -like "start-infra *" }) | Should -BeNullOrEmpty
            $log | Should -Contain "restore:remove-stage"
            Test-Path -LiteralPath (Join-Path $script:repo.RepoRoot "preflight.env") | Should -BeFalse
            Test-Path -LiteralPath (Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore/derived/.env.restore-effective") | Should -BeFalse
        }

        It "a failure before any Docker activity cleans the stage and runs nothing docker-shaped" {
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt @("Invoke-RestoreCandidateCrossCheck")

            { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal } |
                Should -Throw "*injected Invoke-RestoreCandidateCrossCheck failure*"

            $log = @(Get-Content -LiteralPath $script:restoreLog)
            @($log | Where-Object { $_ -like "start-*" -or $_ -like "docker *" -or $_ -like "restore:stop-proof*" }) | Should -BeNullOrEmpty
            $log | Should -Contain "restore:remove-stage"
            # The candidate remnant is removed by the wrapper's finally (the stub created a real
            # directory the publish step never consumed).
            Test-Path -LiteralPath (Join-Path $script:repo.RepoRoot "restore-candidate") | Should -BeFalse
        }

        It "build-dms StartEnvironment without -SkipDockerBuild: <Case>" -ForEach @(
            @{ Case = "an unreadable package is refused before the image build"; Arguments = @{ RestoreTemplate = "Minimal" }; ThrowAt = @("Get-RestorePackageSha256"); Expected = "*injected Get-RestorePackageSha256 failure*"; Reached = "restore:hash" }
            @{ Case = "a staging or manifest/artifact failure is refused before the image build"; Arguments = @{ RestoreTemplate = "Minimal" }; ThrowAt = @("Initialize-RestorePackageStage"); Expected = "*injected Initialize-RestorePackageStage failure*"; Reached = "restore:stage" }
            @{ Case = "a package/candidate mismatch is refused before the image build"; Arguments = @{ RestoreTemplate = "Minimal" }; ThrowAt = @("Invoke-RestoreCandidateCrossCheck"); Expected = "*injected Invoke-RestoreCandidateCrossCheck failure*"; Reached = "restore:crosscheck" }
            @{ Case = "-PackageDirectory without -RestoreTemplate is refused before the image build"; Arguments = @{}; ThrowAt = @(); Expected = "*-PackageDirectory requires -RestoreTemplate*"; Reached = $null }
            @{ Case = "an accepted package builds once, after the cross-check and before the stop proof and every start"; Arguments = @{ RestoreTemplate = "Minimal" }; ThrowAt = @(); Expected = $null; Reached = $null }
        ) {
            # The real Start-BootstrapDockerEnvironment, extracted from build-dms.ps1 into the
            # fixture root, so its $PSScriptRoot/eng/docker-compose is this fixture's real entry
            # script and wrapper. Invoke-Step and Invoke-Execute are the real build helpers;
            # DockerBuild and the teardown record into the restore stubs' ordered log.
            $tokens = $null
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $script:sourceRepoRoot "build-dms.ps1"), [ref]$tokens, [ref]$parseErrors)
            $parseErrors | Should -BeNullOrEmpty
            $functionAst = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq "Start-BootstrapDockerEnvironment"
            }, $true)
            $functionAst | Should -Not -BeNullOrEmpty
            $functionPath = Join-Path $script:repo.RepoRoot "start-bootstrap-docker-environment.ps1"
            Set-Content -LiteralPath $functionPath -Value $functionAst.Extent.Text -Encoding utf8
            . $functionPath

            $log = $script:restoreLog
            # build-dms.ps1's script parameter, read by the extracted function.
            Set-Variable -Name EnvironmentFile -Value $script:repo.EnvFile
            function Resolve-E2EEnvironmentFilePath { param([string]$Path) $Path }
            Set-Item -Path function:Stop-DockerEnvironment -Value { Add-Content -LiteralPath $log -Value "build-dms:teardown" }.GetNewClosure()
            function Invoke-WithDmsEnvironmentFileSchemaAuthority { param([scriptblock]$Action) & $Action }
            function DockerBuild { Add-Content -LiteralPath $log -Value "build-dms:docker-build cwd=$((Get-Location).Path)" }
            $buildHelpers = Import-Module (Join-Path $script:sourceRepoRoot "eng/build-helpers.psm1") -Force -PassThru

            Install-RestoreSequencingStub -LogPath $log -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt $ThrowAt
            $invocationArguments = $Arguments
            Push-Location -LiteralPath $script:repo.RepoRoot
            try {
                $callerLocation = (Get-Location).Path
                $run = { Start-BootstrapDockerEnvironment -DatabaseEngine postgresql -PackageDirectory $script:repo.RepoRoot @invocationArguments }
                if ($null -ne $Expected) {
                    $run | Should -Throw $Expected
                }
                else {
                    & $run
                }
            }
            finally {
                Pop-Location
                Remove-Module $buildHelpers -Force
            }

            $lines = @(Get-Content -LiteralPath $log -ErrorAction SilentlyContinue)
            $lines | Should -Not -Contain "build-dms:teardown" -Because "restore mode never tears down before the package is proven"
            $buildLines = @($lines | Where-Object { $_ -like "build-dms:docker-build*" })
            if ($null -ne $Expected) {
                if ($null -ne $Reached) {
                    $lines | Should -Contain $Reached -Because "the run must reach the rejecting gate"
                }
                $buildLines | Should -BeNullOrEmpty -Because "a rejected restore input must not build an image"
                @($lines | Where-Object { $_ -like "start-*" -or $_ -like "docker *" -or $_ -like "restore:stop-proof*" }) |
                    Should -BeNullOrEmpty -Because "a rejected restore input must not touch Docker"
            }
            else {
                $buildLines | Should -Be @("build-dms:docker-build cwd=$callerLocation") -Because "the requested build runs exactly once, from the caller's location"
                $buildIndex = Get-RestoreLogIndex -Log $lines -Pattern "build-dms:docker-build*"
                $buildIndex | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:crosscheck")
                @($lines[0..($buildIndex - 1)] | Where-Object { $_ -like "start-*" -or $_ -like "docker *" -or $_ -like "restore:stop-*" }) |
                    Should -BeNullOrEmpty -Because "nothing Docker-shaped may precede the build"
                Get-RestoreLogIndex -Log $lines -Pattern "restore:stop-proof project=dms-local" | Should -BeGreaterThan $buildIndex
                Get-RestoreLogIndex -Log $lines -Pattern "start-db-only*" | Should -BeGreaterThan $buildIndex
                Get-RestoreLogIndex -Log $lines -Pattern "start-dms env=*" | Should -BeGreaterThan $buildIndex
            }
        }

        It "<Engine>: a scratch-validation failure leaves the existing target and active workspace untouched, removes every transient, and starts neither CMS nor DMS" -ForEach @(
            @{ Engine = "postgresql" }
            @{ Engine = "mssql" }
        ) {
            # Wrapper behavior only. The scratch step is a recording stub that throws, so this
            # proves what the wrapper does around a scratch failure. The scratch function's own
            # cleanup is covered by the Invoke-RestoreScratchValidation suite.

            # An existing active workspace from an earlier bootstrap, with nested content.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $activeRoot = $script:repo.BootstrapRoot
            New-Item -ItemType Directory -Path (Join-Path $activeRoot "ApiSchema") -Force | Out-Null
            New-Item -ItemType Directory -Path (Join-Path $activeRoot "claims") -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $activeRoot "ApiSchema/bootstrap-api-schema-manifest.json") -Value '{"existing":"schema"}' -Encoding utf8
            Set-Content -LiteralPath (Join-Path $activeRoot "claims/claims.json") -Value '{"existing":"claims"}' -Encoding utf8
            $snapshotActiveTree = {
                Get-ChildItem -LiteralPath $activeRoot -Recurse -Force | Sort-Object FullName | ForEach-Object {
                    $relativePath = [IO.Path]::GetRelativePath($activeRoot, $_.FullName).Replace('\', '/')
                    if ($_.PSIsContainer) { "dir $relativePath" }
                    else { "file $relativePath $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" }
                }
            }.GetNewClosure()
            $activeTreeBefore = @(& $snapshotActiveTree)
            $activeTreeBefore.Count | Should -Be 5

            New-OverrideRecordingStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt @("Invoke-RestoreScratchValidation")
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            # The two database-touching calls around the scratch step record the engine and the
            # database they act on, so the trace shows which database each one touched.
            $log = $script:restoreLog
            Set-Item function:global:Assert-RestoreTargetSafety {
                param($DatabaseEngine, $TargetDatabaseName, $Manifest, $ContainerName, [switch]$SeparateConfigDatabase, $EffectiveConfigDatabaseName)
                Add-Content -LiteralPath $log -Value "restore:target-safety engine=$DatabaseEngine target=$TargetDatabaseName"
            }.GetNewClosure()
            Set-Item function:global:Remove-RestorePreflightDatabase {
                param($DatabaseEngine, $PreflightDatabaseName, $ContainerName)
                Add-Content -LiteralPath $log -Value "restore:preflight-drop engine=$DatabaseEngine name=[$PreflightDatabaseName]"
            }.GetNewClosure()
            try {
                { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -DatabaseEngine $Engine -RestoreTemplate Minimal } |
                    Should -Throw "*injected Invoke-RestoreScratchValidation failure*"

                $lines = @(Get-Content -LiteralPath $script:restoreLog)

                # The complete trace: the D12 order up to the scratch step, then only the cleanup:
                # the preflight drop while the engine is up, then the stop of the database-only
                # slice this run started, then the stage. Nothing re-proves the stop, publishes,
                # restarts the database, replaces the target, or starts CMS (-InfraOnly, configure)
                # or DMS.
                $expectedTrace = @(
                    "restore:resolve-target engine=$Engine target=edfi_datamanagementservice"
                    "restore:name-safety target=edfi_datamanagementservice"
                    "restore:find template=Minimal*"
                    "restore:hash"
                    "restore:stage"
                    "restore:candidate"
                    "candidate-prepare-schema override=*"
                    "candidate-prepare-claims override=*"
                    "restore:crosscheck"
                    "restore:stop-proof project=dms-local override=[[]]"
                    "restore:stop-proof project=dms-published override=[[]]"
                    "restore:preflight-env"
                    "start-db-only env=*preflight.env override=[[]]"
                    # The TCP readiness gate is PostgreSQL-only; MSSQL goes straight to the catalog.
                    if ($Engine -eq "postgresql") { "restore:tcp-ready" }
                    "restore:target-safety engine=$Engine target=edfi_datamanagementservice"
                    "restore:scratch template=Minimal"
                    "restore:preflight-drop engine=$Engine name=[[]edfi_dms_restore_preflight_0123456789ab]"
                    "restore:stop-db project=dms-local engine=$Engine override=[[]]"
                    "restore:remove-stage"
                )
                $lines.Count | Should -Be $expectedTrace.Count -Because "the run must stop at the scratch failure: [$($lines -join ' | ')]"
                for ($lineIndex = 0; $lineIndex -lt $expectedTrace.Count; $lineIndex++) {
                    $lines[$lineIndex] | Should -BeLike $expectedTrace[$lineIndex] -Because "trace line $lineIndex"
                }
                $lines | Should -Not -Contain "restore:publish"
                @($lines | Where-Object { $_ -like "restore:replacement*" }) | Should -BeNullOrEmpty
                @($lines | Where-Object { $_ -like "start-*" }).Count | Should -Be 1 -Because "only the preflight database slice may start"

                # The existing target is named only by the resolver and the two safety checks.
                # The one database the run dropped is the generated preflight database.
                @($lines | Where-Object { $_ -like "*edfi_datamanagementservice*" }).Count | Should -Be 3

                # The active workspace is byte-for-byte what it was before the run.
                @(& $snapshotActiveTree) | Should -Be $activeTreeBefore

                # Every transient is gone: the real candidate the prepare phases wrote, the
                # preflight env file, the restore-effective env file, and the root override.
                $workspaceRoot = Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore"
                $lines[6] | Should -BeLike "candidate-prepare-schema override=[[]$workspaceRoot*candidate-*]"
                $candidateDirectory = $lines[6].Substring("candidate-prepare-schema override=[".Length).TrimEnd("]")
                Test-Path -LiteralPath $candidateDirectory | Should -BeFalse
                @(Get-ChildItem -LiteralPath $workspaceRoot -Directory -Filter "candidate-*" -ErrorAction SilentlyContinue) | Should -BeNullOrEmpty
                Test-Path -LiteralPath (Join-Path $script:repo.RepoRoot "preflight.env") | Should -BeFalse
                Test-Path -LiteralPath (Join-Path $workspaceRoot "derived/.env.restore-effective") | Should -BeFalse
                Test-Path Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE | Should -BeFalse
            }
            finally {
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "a failure <Case> runs every cleanup step and keeps the original error" -ForEach @(
            @{ Case = "in scratch validation, with failing cleanup steps"; ThrowAt = @("Invoke-RestoreScratchValidation", "Remove-RestorePreflightDatabase", "Remove-RestorePackageStage"); StartFails = $false; Expected = "*injected Invoke-RestoreScratchValidation failure*"; StopExpected = $true }
            @{ Case = "while the database-only slice starts"; ThrowAt = @(); StartFails = $true; Expected = "*-DbOnly (restore preflight) failed with exit code 7*"; StopExpected = $true }
            @{ Case = "in the target replacement"; ThrowAt = @("Invoke-RestoreTargetReplacement"); StartFails = $false; Expected = "*injected Invoke-RestoreTargetReplacement failure*"; StopExpected = $true }
            @{ Case = "in the first stop proof, before any database starts"; ThrowAt = @("Assert-DmsComposeProjectStopped"); StartFails = $false; Expected = "*injected Assert-DmsComposeProjectStopped failure*"; StopExpected = $false }
        ) {
            if ($StartFails) {
                # A partial startup: the start script records the attempt, then fails.
                @"
param([switch] `$DbOnly, [string] `$EnvironmentFile, [Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$script:restoreLog' -Value "start-db-only env=`$EnvironmentFile"
exit 7
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "start-local-dms.ps1") -Encoding utf8
            }
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt $ThrowAt
            $log = $script:restoreLog
            $preflightEnvironmentPath = Join-Path $script:repo.RepoRoot "preflight.env"
            # The stop records whether the env file it was handed still existed: it must run first.
            Set-Item function:global:Stop-RestoreDatabaseOnlySlice {
                param($ProjectName, $DatabaseEngine, $EnvironmentFile)
                Add-Content -LiteralPath $log -Value "restore:stop-db project=$ProjectName env=[$EnvironmentFile] env-exists=$(Test-Path -LiteralPath $EnvironmentFile)"
            }.GetNewClosure()

            $thrown = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal 3>$null } | Should -Throw -PassThru
            $thrown.Exception.Message | Should -BeLike $Expected

            $lines = @(Get-Content -LiteralPath $script:restoreLog)
            $stopLines = @($lines | Where-Object { $_ -like "restore:stop-db*" })
            if ($StopExpected) {
                # The cleanup stop is the last stop and uses the env file the slice started with.
                $stopLines[-1] | Should -Be "restore:stop-db project=dms-local env=[$preflightEnvironmentPath] env-exists=True"
                Get-RestoreLogIndex -Log $lines -Pattern "restore:stop-db*" -Occurrence $stopLines.Count |
                    Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:preflight-drop*" -Occurrence @($lines | Where-Object { $_ -like "restore:preflight-drop*" }).Count)
            }
            else {
                $stopLines | Should -BeNullOrEmpty -Because "no database-only slice was started, so none may be stopped"
                @($lines | Where-Object { $_ -like "start-*" }) | Should -BeNullOrEmpty
            }
            # The stage is removed even when an earlier cleanup step failed, the env file is gone
            # afterwards, and nothing reached CMS or DMS.
            $lines | Should -Contain "restore:remove-stage"
            Test-Path -LiteralPath $preflightEnvironmentPath | Should -BeFalse
            @($lines | Where-Object { $_ -like "start-infra*" -or $_ -like "start-dms*" }) | Should -BeNullOrEmpty
        }

        It "a PostgreSQL TCP readiness failure after the first -DbOnly authorizes no safety, scratch, publication, replacement, or CMS/DMS work, and still runs the cleanup" {
            # The socket-default readiness probe in the start script already passed (the -DbOnly
            # stub exits 0); the TCP gate then fails, as it does while a fresh volume's
            # socket-only initialization server is still up.
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt @("Wait-RestorePostgresqlTcpReady")
            $log = $script:restoreLog
            $preflightEnvironmentPath = Join-Path $script:repo.RepoRoot "preflight.env"
            Set-Item function:global:Stop-RestoreDatabaseOnlySlice {
                param($ProjectName, $DatabaseEngine, $EnvironmentFile)
                Add-Content -LiteralPath $log -Value "restore:stop-db project=$ProjectName env=[$EnvironmentFile] env-exists=$(Test-Path -LiteralPath $EnvironmentFile)"
            }.GetNewClosure()

            $thrown = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal 3>$null } | Should -Throw -PassThru
            $thrown.Exception.Message | Should -BeLike "*injected Wait-RestorePostgresqlTcpReady failure*"

            $lines = @(Get-Content -LiteralPath $script:restoreLog)
            Get-RestoreLogIndex -Log $lines -Pattern "restore:tcp-ready" |
                Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "start-db-only*")
            @($lines | Where-Object { $_ -like "start-db-only*" }).Count | Should -Be 1
            foreach ($forbiddenPattern in @("restore:target-safety*", "restore:scratch*", "restore:publish*", "restore:replacement*", "start-infra*", "configure*", "start-dms*")) {
                @($lines | Where-Object { $_ -like $forbiddenPattern }) | Should -BeNullOrEmpty -Because "'$forbiddenPattern' must not run after a failed TCP readiness gate"
            }

            # The existing cleanup: preflight drop, then the stop of the slice this run started
            # with the env file it started with, then the stage; the env file is gone afterwards.
            $preflightDropIndex = Get-RestoreLogIndex -Log $lines -Pattern "restore:preflight-drop name=[[]edfi_dms_restore_preflight_0123456789ab]"
            $stopIndex = Get-RestoreLogIndex -Log $lines -Pattern "restore:stop-db*"
            $preflightDropIndex | Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:tcp-ready")
            $stopIndex | Should -BeGreaterThan $preflightDropIndex
            $lines[$stopIndex] | Should -Be "restore:stop-db project=dms-local env=[$preflightEnvironmentPath] env-exists=True"
            Get-RestoreLogIndex -Log $lines -Pattern "restore:remove-stage" | Should -BeGreaterThan $stopIndex
            Test-Path -LiteralPath $preflightEnvironmentPath | Should -BeFalse
        }

        It "a successful restore whose transient cleanup fails stops the database-only slice it still owns and never reaches -InfraOnly" {
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt @("Remove-RestorePackageStage")
            $log = $script:restoreLog
            $preflightEnvironmentPath = Join-Path $script:repo.RepoRoot "preflight.env"
            Set-Item function:global:Stop-RestoreDatabaseOnlySlice {
                param($ProjectName, $DatabaseEngine, $EnvironmentFile)
                Add-Content -LiteralPath $log -Value "restore:stop-db project=$ProjectName env=[$EnvironmentFile] env-exists=$(Test-Path -LiteralPath $EnvironmentFile)"
            }.GetNewClosure()

            $thrown = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal 3>$null } | Should -Throw -PassThru
            $thrown.Exception.Message | Should -BeLike "The restore completed, but its transient cleanup did not:*injected Remove-RestorePackageStage failure*"

            $lines = @(Get-Content -LiteralPath $script:restoreLog)
            $stopLines = @($lines | Where-Object { $_ -like "restore:stop-db*" })
            $stopLines.Count | Should -Be 2 -Because "the slice is stopped once before the commit and once by the failed cleanup"
            $stopLines[1] | Should -Be "restore:stop-db project=dms-local env=[$preflightEnvironmentPath] env-exists=True"
            Get-RestoreLogIndex -Log $lines -Pattern "restore:stop-db*" -Occurrence 2 |
                Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:remove-stage")
            Get-RestoreLogIndex -Log $lines -Pattern "restore:remove-stage" |
                Should -BeGreaterThan (Get-RestoreLogIndex -Log $lines -Pattern "restore:replacement*")
            Test-Path -LiteralPath $preflightEnvironmentPath | Should -BeFalse -Because "the env file is removed after the stop that needs it"
            @($lines | Where-Object { $_ -like "start-infra*" -or $_ -like "start-dms*" -or $_ -like "configure*" }) | Should -BeNullOrEmpty
        }

        It "a workspace publication failure restores the previous workspace, removes the candidate, and never reaches the target or CMS" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $activeRoot = $script:repo.BootstrapRoot
            Set-Content -LiteralPath (Join-Path $activeRoot "previous-marker.txt") -Value "previous workspace" -Encoding utf8
            $snapshotActiveTree = {
                Get-ChildItem -LiteralPath $activeRoot -Recurse -Force | Sort-Object FullName | ForEach-Object {
                    $relativePath = [IO.Path]::GetRelativePath($activeRoot, $_.FullName).Replace('\', '/')
                    if ($_.PSIsContainer) { "dir $relativePath" }
                    else { "file $relativePath $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" }
                }
            }.GetNewClosure()
            $activeTreeBefore = @(& $snapshotActiveTree)

            New-OverrideRecordingStartScriptStub -Directory $script:repo.DockerComposeRoot -CallLogPath $script:restoreLog
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            $realModule = Install-RealRestoreCandidateAndTarget -LogPath $script:restoreLog -DockerComposeRoot $script:repo.DockerComposeRoot
            # The REAL whole-tree commit against this fixture's workspace, with the candidate's
            # rename into place failing.
            & $realModule {
                Set-Item function:script:Move-Item {
                    param($LiteralPath, $Destination)
                    if ($LiteralPath -like "*candidate-*") { throw "injected publication failure" }
                    Microsoft.PowerShell.Management\Move-Item -LiteralPath $LiteralPath -Destination $Destination
                }
            }
            $log = $script:restoreLog
            Set-Item function:global:Publish-RestoreCandidateWorkspace {
                param($CandidateDirectory)
                Add-Content -LiteralPath $log -Value "restore:publish"
                & $realModule { param($candidate, $active) Publish-RestoreCandidateWorkspace -CandidateDirectory $candidate -ActiveBootstrapRoot $active } $CandidateDirectory $activeRoot
            }.GetNewClosure()
            try {
                { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal } |
                    Should -Throw "*Publishing the restore candidate failed: injected publication failure The previous bootstrap workspace was restored and the restore target was not touched.*"

                @(& $snapshotActiveTree) | Should -Be $activeTreeBefore
                $workspaceRoot = Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore"
                @(Get-ChildItem -LiteralPath $workspaceRoot -Directory -Filter "candidate-*" -ErrorAction SilentlyContinue) | Should -BeNullOrEmpty -Because "the wrapper's cleanup removes the unpublished candidate"
                @(Get-ChildItem -LiteralPath $workspaceRoot -Directory -Filter "previous-*" -ErrorAction SilentlyContinue) | Should -BeNullOrEmpty

                $lines = @(Get-Content -LiteralPath $script:restoreLog)
                $lines | Should -Contain "restore:publish"
                @($lines | Where-Object { $_ -like "restore:replacement*" }) | Should -BeNullOrEmpty
                @($lines | Where-Object { $_ -like "start-db-only*" }).Count | Should -Be 1 -Because "the second database-only slice never starts"
                @($lines | Where-Object { $_ -like "restore:stop-db*" }).Count | Should -Be 1 -Because "the slice was already stopped before the commit"
                @($lines | Where-Object { $_ -like "start-infra*" -or $_ -like "start-dms*" -or $_ -like "configure*" }) | Should -BeNullOrEmpty
            }
            finally {
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
                Remove-Item Env:\DMS_BOOTSTRAP_ROOT_OVERRIDE -ErrorAction SilentlyContinue
            }
        }

        It "bypasses the stale-workspace fail-fast in restore mode, while non-restore keeps the reworded terminal error" {
            # A Standard manifest whose recorded packages can never match the effective env.
            $bootstrapRoot = Join-Path $script:repo.DockerComposeRoot ".bootstrap"
            New-Item -ItemType Directory -Path $bootstrapRoot -Force | Out-Null
            [ordered]@{
                version = 1
                schema  = [ordered]@{
                    selectionMode         = "Standard"
                    selectedExtensions    = @()
                    selectedPackages      = @("Bogus.Package@0.0.1")
                    effectiveSchemaHash   = "abc123"
                    workspaceFingerprint  = ("0" * 64)
                    apiSchemaManifestPath = "ApiSchema/bootstrap-api-schema-manifest.json"
                }
            } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $bootstrapRoot "bootstrap-manifest.json") -Encoding utf8

            { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly } |
                Should -Throw "*Automatic replacement is intentionally not performed outside restore mode*-RestoreTemplate*"
            $script:restoreLog | Should -Not -Exist

            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal
            @(Get-Content -LiteralPath $script:restoreLog) | Where-Object { $_ -like "restore:find*" } |
                Should -Not -BeNullOrEmpty -Because "restore mode owns guarded replacement and must proceed past the stale workspace"
        }

        It "does not let a stale ACTIVE expert-mode manifest veto the restore-mode supplemental seed" {
            # The active workspace is ApiSchemaPath (expert) - about to be REPLACED by a
            # Standard-mode candidate, so its selectionMode must not reject -SeedTemplate.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Populated -LoadSeedData -SeedTemplate Populated

            $log = @(Get-Content -LiteralPath $script:restoreLog)
            $log | Where-Object { $_ -like "seed args=*-SeedTemplate*Populated*" } | Should -Not -BeNullOrEmpty
        }

        It "hands configure the resolved restore target only for a separate-topology restore (<case>)" -ForEach @(
            @{ Case = "restore, separate"; Restore = $true; Separate = $true; Expected = "configure separate=True restoreTarget=[[]edfi_datamanagementservice]" }
            @{ Case = "restore, shared"; Restore = $true; Separate = $false; Expected = "configure separate=False restoreTarget=[[]]" }
            @{ Case = "no restore, separate"; Restore = $false; Separate = $true; Expected = "configure separate=True restoreTarget=[[]]" }
        ) {
            # A shared-topology restore replaced the database that held the CMS rows, so it registers
            # as usual; only a separate-topology restore keeps a Configuration Service database whose
            # data store must be verified before reuse.
            @"
param(
    [switch] `$SeparateConfigDatabase,
    [string] `$RestoreTargetDatabaseName,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$script:restoreLog' -Value "configure separate=`$(`$SeparateConfigDatabase.IsPresent) restoreTarget=[`$RestoreTargetDatabaseName]"
[pscustomobject]@{ DataStoreIds = [long[]] @(42); SelectedDataStoreIds = [long[]] @(42); RouteContexts = @(); Tenant = ''; SchoolYears = [int[]] @(); HasRouteQualifiedDataStores = `$false }
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "configure-local-data-store.ps1") -Encoding utf8

            $wrapperArguments = @{ EnvironmentFile = $script:repo.EnvFile }
            if ($Separate) { $wrapperArguments.SeparateConfigDatabase = $true }
            if ($Restore) {
                Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
                $wrapperArguments.RestoreTemplate = "Minimal"
            }
            else {
                New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            }

            & $script:repo.WrapperScript @wrapperArguments

            @(Get-Content -LiteralPath $script:restoreLog) | Where-Object { $_ -like "configure *" } | Should -BeLike $Expected
        }

        It "PostgreSQL: an ambient POSTGRES_DB_NAME never reaches the database-only slice, and the caller's value comes back (<Case>)" -ForEach @(
            @{ Case = "ambient target, success"; Ambient = "edfi_ambient_target"; ThrowAt = @(); DbOnlyStarts = 2 }
            @{ Case = "ambient target, scratch failure"; Ambient = "edfi_ambient_target"; ThrowAt = @("Invoke-RestoreScratchValidation"); DbOnlyStarts = 1 }
            @{ Case = "ambient target, replacement failure"; Ambient = "edfi_ambient_target"; ThrowAt = @("Invoke-RestoreTargetReplacement"); DbOnlyStarts = 2 }
            @{ Case = "no ambient value, success"; Ambient = $null; ThrowAt = @(); DbOnlyStarts = 2 }
        ) {
            # Compose gives the process environment precedence over --env-file, so what the
            # start script's compose run sees is the ambient value recorded here.
            @"
param(
    [switch] `$InfraOnly,
    [switch] `$DmsOnly,
    [switch] `$DbOnly,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
`$label = if (`$DbOnly) { "start-db-only" } elseif (`$InfraOnly) { "start-infra" } elseif (`$DmsOnly) { "start-dms" } else { "start-legacy" }
Add-Content -LiteralPath '$script:restoreLog' -Value "`$label ambient=[`$env:POSTGRES_DB_NAME]"
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "start-local-dms.ps1") -Encoding utf8
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt $ThrowAt
            $log = $script:restoreLog
            Set-Item function:global:Stop-RestoreDatabaseOnlySlice {
                param($ProjectName, $DatabaseEngine, $EnvironmentFile)
                Add-Content -LiteralPath $log -Value "restore:stop-db ambient=[$env:POSTGRES_DB_NAME]"
            }.GetNewClosure()

            $callerValue = [System.Environment]::GetEnvironmentVariable("POSTGRES_DB_NAME")
            Set-TestAmbientVariable -Name POSTGRES_DB_NAME -Value $Ambient
            try {
                $run = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal }
                if ($ThrowAt.Count -gt 0) {
                    $run | Should -Throw "*injected $($ThrowAt[0]) failure*"
                }
                else {
                    & $run
                }

                [System.Environment]::GetEnvironmentVariable("POSTGRES_DB_NAME") | Should -Be $Ambient -Because "the caller's process environment is restored on every exit path"

                $lines = @(Get-Content -LiteralPath $script:restoreLog)
                $dbOnlyLines = @($lines | Where-Object { $_ -like "start-db-only*" })
                $dbOnlyLines.Count | Should -Be $DbOnlyStarts
                foreach ($dbOnlyLine in $dbOnlyLines) {
                    $dbOnlyLine | Should -Be "start-db-only ambient=[edfi_dms_restore_preflight_0123456789ab]" -Because "fresh-volume init must only ever see the generated preflight name"
                }
                foreach ($stopLine in @($lines | Where-Object { $_ -like "restore:stop-db*" })) {
                    $stopLine | Should -Be "restore:stop-db ambient=[edfi_dms_restore_preflight_0123456789ab]"
                }
                if ($ThrowAt.Count -eq 0) {
                    @($lines | Where-Object { $_ -like "start-infra*" }) | Should -Be @("start-infra ambient=[$Ambient]") -Because "the post-restore phases run on the caller's environment"
                }
            }
            finally {
                Set-TestAmbientVariable -Name POSTGRES_DB_NAME -Value $callerValue
            }
        }

        It "<Topology> topology: <Case>" -ForEach @(
            @{ Topology = "shared"; Case = "a different -DataStoreDatabaseName is refused before any package, workspace, or Docker activity"; Separate = $false; Name = "other_db"; Refused = $true; Expected = "" }
            @{ Topology = "shared"; Case = "the same -DataStoreDatabaseName restores and registers that target"; Separate = $false; Name = "edfi_datamanagementservice"; Refused = $false; Expected = "configure dataStore=[[]edfi_datamanagementservice] restoreTarget=[[]]" }
            @{ Topology = "shared"; Case = "no -DataStoreDatabaseName restores and registers the environment target"; Separate = $false; Name = ""; Refused = $false; Expected = "configure dataStore=[[]edfi_datamanagementservice] restoreTarget=[[]]" }
            @{ Topology = "separate"; Case = "a different -DataStoreDatabaseName is refused before any package, workspace, or Docker activity"; Separate = $true; Name = "other_db"; Refused = $true; Expected = "" }
            @{ Topology = "separate"; Case = "the same -DataStoreDatabaseName restores and hands configure that target"; Separate = $true; Name = "edfi_datamanagementservice"; Refused = $false; Expected = "configure dataStore=[[]edfi_datamanagementservice] restoreTarget=[[]edfi_datamanagementservice]" }
            @{ Topology = "separate"; Case = "no -DataStoreDatabaseName restores and hands configure the environment target"; Separate = $true; Name = ""; Refused = $false; Expected = "configure dataStore=[[]edfi_datamanagementservice] restoreTarget=[[]edfi_datamanagementservice]" }
        ) {
            @"
param(
    [string] `$DataStoreDatabaseName,
    [string] `$RestoreTargetDatabaseName,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$script:restoreLog' -Value "configure dataStore=[`$DataStoreDatabaseName] restoreTarget=[`$RestoreTargetDatabaseName]"
[pscustomobject]@{ DataStoreIds = [long[]] @(42); SelectedDataStoreIds = [long[]] @(42); RouteContexts = @(); Tenant = ''; SchoolYears = [int[]] @(); HasRouteQualifiedDataStores = `$false }
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "configure-local-data-store.ps1") -Encoding utf8
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot

            $wrapperArguments = @{ EnvironmentFile = $script:repo.EnvFile; RestoreTemplate = "Minimal" }
            if ($Separate) { $wrapperArguments.SeparateConfigDatabase = $true }
            if (-not [string]::IsNullOrEmpty($Name)) { $wrapperArguments.DataStoreDatabaseName = $Name }

            if ($Refused) {
                $thrown = { & $script:repo.WrapperScript @wrapperArguments } | Should -Throw -PassThru
                $thrown.Exception.Message | Should -BeLike "*-DataStoreDatabaseName names a different database than the restore target*Nothing was restored*"
                $thrown.Exception.Message | Should -Not -BeLike "*$Name*" -Because "both database names are withheld"

                $lines = @(Get-Content -LiteralPath $script:restoreLog)
                $lines | Should -Be @("restore:resolve-target engine=postgresql", "restore:name-safety target=edfi_datamanagementservice") -Because "nothing after target resolution may run: no package, workspace, Docker, or replacement"
            }
            else {
                & $script:repo.WrapperScript @wrapperArguments

                $lines = @(Get-Content -LiteralPath $script:restoreLog)
                @($lines | Where-Object { $_ -like "restore:replacement*" }).Count | Should -Be 1
                @($lines | Where-Object { $_ -like "configure *" }) | Should -BeLike $Expected
            }
        }

        It "mssql: the MSSQL password reaches every restore database helper (<Case>)" -ForEach @(
            @{ Case = "set only in the environment file"; FileValue = "Env_File_Only1!"; Ambient = $null; Expected = "Env_File_Only1!" }
            @{ Case = "ambient value wins over the environment file"; FileValue = "Env_File_Only1!"; Ambient = "Ambient_Wins2!"; Expected = "Ambient_Wins2!" }
            @{ Case = "set nowhere, the documented default"; FileValue = $null; Ambient = $null; Expected = "abcdefgh1!" }
        ) {
            $passwordEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.restore-password"
            # A custom SQL Server env file: the engine overlay keeps its authored MSSQL credentials
            # only when the file itself declares the mssql datastore.
            $envLines = @(Get-Content -LiteralPath $script:repo.EnvFile) + @("DMS_DATASTORE=mssql")
            if ($null -ne $FileValue) { $envLines += "MSSQL_SA_PASSWORD=$FileValue" }
            $envLines | Set-Content -LiteralPath $passwordEnvFile -Encoding utf8
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot

            $callerValue = [System.Environment]::GetEnvironmentVariable("MSSQL_SA_PASSWORD")
            Set-TestAmbientVariable -Name MSSQL_SA_PASSWORD -Value $Ambient
            try {
                & $script:repo.WrapperScript -EnvironmentFile $passwordEnvFile -DatabaseEngine mssql -RestoreTemplate Minimal
                [System.Environment]::GetEnvironmentVariable("MSSQL_SA_PASSWORD") | Should -Be $Ambient -Because "the wrapper must not mutate the process environment"
            }
            finally {
                Set-TestAmbientVariable -Name MSSQL_SA_PASSWORD -Value $callerValue
            }

            @(Get-Content -LiteralPath "$script:restoreLog.passwords") | Should -Be @(
                "target-safety password=[$Expected]"
                "scratch password=[$Expected]"
                "replacement password=[$Expected]"
            )
        }

        It "canonicalizes -DatabaseEngine <Engine> -RestoreTemplate <Template> before any restore phase, so the package's canonical manifest matches" -ForEach @(
            @{ Engine = "PostgreSQL"; Template = "minimal"; CanonicalEngine = "postgresql"; CanonicalTemplate = "Minimal" }
            @{ Engine = "POSTGRESQL"; Template = "POPULATED"; CanonicalEngine = "postgresql"; CanonicalTemplate = "Populated" }
            @{ Engine = "MSSQL"; Template = "mInImAl"; CanonicalEngine = "mssql"; CanonicalTemplate = "Minimal" }
            @{ Engine = "MsSql"; Template = "populated"; CanonicalEngine = "mssql"; CanonicalTemplate = "Populated" }
        ) {
            $engineEnvFile = $script:repo.EnvFile
            if ($CanonicalEngine -ceq "mssql") {
                $engineEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.restore-casing"
                @(Get-Content -LiteralPath $script:repo.EnvFile) + @("DMS_DATASTORE=mssql") | Set-Content -LiteralPath $engineEnvFile -Encoding utf8
            }
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
            # The staging stub runs the REAL request check against the manifest a producer writes,
            # whose engine and template kind are always the canonical spellings.
            $realModule = Import-Module (Join-Path $script:sourceDockerComposeRoot "bootstrap-restore.psm1") -Force -PassThru -Prefix RealCasing
            try {
                $log = $script:restoreLog
                $root = $script:repo.RepoRoot
                $manifest = [pscustomobject]@{ databaseEngine = $CanonicalEngine; templateKind = $CanonicalTemplate; dataStandardVersion = "5.2.0"; artifactSha256 = ("aa" * 32) }
                Set-Item function:global:Initialize-RestorePackageStage {
                    param($Package, $PackageSha256, $DatabaseEngine, $RestoreTemplate)
                    Add-Content -LiteralPath $log -Value "restore:stage engine=$DatabaseEngine template=$RestoreTemplate"
                    & $realModule {
                        param($stagedManifest, $engine, $template)
                        Assert-RestoreManifestMatchesRequest -Manifest $stagedManifest -RestoreTemplate $template -DataStandardVersion "5.2.0"
                    } $manifest $DatabaseEngine $RestoreTemplate
                    [pscustomobject]@{ StageDirectory = (Join-Path $root "stage"); PackagePath = "p"; PackageSha256 = ("aa" * 32); Manifest = $manifest; ManifestPath = "m"; ArtifactPath = "a"; ArtifactSha256 = ("aa" * 32) }
                }.GetNewClosure()

                & $script:repo.WrapperScript -EnvironmentFile $engineEnvFile -DatabaseEngine $Engine -RestoreTemplate $Template
            }
            finally {
                Remove-Module -ModuleInfo $realModule -Force -ErrorAction SilentlyContinue
            }

            # Every phase saw the canonical spellings (compared case-sensitively), and the run
            # reached DMS startup.
            $lines = @(Get-Content -LiteralPath $script:restoreLog)
            $lines -ccontains "restore:resolve-target engine=$CanonicalEngine" | Should -BeTrue
            $lines -ccontains "restore:find template=$CanonicalTemplate packagedir=[]" | Should -BeTrue
            $lines -ccontains "restore:stage engine=$CanonicalEngine template=$CanonicalTemplate" | Should -BeTrue
            $lines -ccontains "restore:scratch template=$CanonicalTemplate" | Should -BeTrue
            @($lines | Where-Object { $_ -clike "restore:stop-db project=dms-local engine=$CanonicalEngine *" }) | Should -HaveCount 1
            @($lines | Where-Object { $_ -like "start-dms env=*" }) | Should -HaveCount 1
        }

        It "postgresql: the PostgreSQL administrator reaches every restore database helper and the preflight cleanup (<Case>)" -ForEach @(
            @{ Case = "set only in the environment file"; FileValue = "dmsadmin"; Ambient = $null; ThrowAt = @(); Expected = "dmsadmin" }
            @{ Case = "ambient value wins over the environment file"; FileValue = "dmsadmin"; Ambient = "ambientadmin"; ThrowAt = @(); Expected = "ambientadmin" }
            @{ Case = "set nowhere, the documented default"; FileValue = $null; Ambient = $null; ThrowAt = @(); Expected = "postgres" }
            @{ Case = "scratch failure, cleanup only"; FileValue = "dmsadmin"; Ambient = $null; ThrowAt = @("Invoke-RestoreScratchValidation"); Expected = "dmsadmin" }
        ) {
            $userEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.restore-postgres-user"
            $envLines = @(Get-Content -LiteralPath $script:repo.EnvFile | Where-Object { $_ -notlike "POSTGRES_USER=*" })
            if ($null -ne $FileValue) { $envLines += "POSTGRES_USER=$FileValue" }
            $envLines | Set-Content -LiteralPath $userEnvFile -Encoding utf8
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt $ThrowAt

            $callerValue = [System.Environment]::GetEnvironmentVariable("POSTGRES_USER")
            Set-TestAmbientVariable -Name POSTGRES_USER -Value $Ambient
            try {
                $run = { & $script:repo.WrapperScript -EnvironmentFile $userEnvFile -RestoreTemplate Minimal }
                if ($ThrowAt.Count -gt 0) {
                    $run | Should -Throw "*injected $($ThrowAt[0]) failure*"
                }
                else {
                    & $run
                }
                [System.Environment]::GetEnvironmentVariable("POSTGRES_USER") | Should -Be $Ambient -Because "the wrapper must not mutate the process environment"
            }
            finally {
                Set-TestAmbientVariable -Name POSTGRES_USER -Value $callerValue
            }

            $expectedLines = if ($ThrowAt.Count -gt 0) {
                # The scratch failure leaves only the finally's best-effort preflight drop.
                @("preflight-env user=[$Expected]", "tcp-ready user=[$Expected]", "target-safety user=[$Expected]", "scratch user=[$Expected]", "preflight-drop user=[$Expected]")
            }
            else {
                @("preflight-env user=[$Expected]", "tcp-ready user=[$Expected]", "target-safety user=[$Expected]", "scratch user=[$Expected]", "preflight-drop user=[$Expected]", "replacement user=[$Expected]", "preflight-drop user=[$Expected]")
            }
            @(Get-Content -LiteralPath "$script:restoreLog.postgres-users") | Should -Be $expectedLines
        }

        It "removes the download directory an HTTP-feed resolution created (<Case>)" -ForEach @(
            @{ Case = "successful restore"; ThrowAt = @() }
            @{ Case = "package hash failure after resolution"; ThrowAt = @("Get-RestorePackageSha256") }
            @{ Case = "scratch failure"; ThrowAt = @("Invoke-RestoreScratchValidation") }
        ) {
            $downloadDirectory = Join-Path $script:repo.DockerComposeRoot ".bootstrap-restore/download-0123456789abcdef0123456789abcdef"
            New-Item -ItemType Directory -Path $downloadDirectory -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $downloadDirectory "Test.Pkg.1.0.nupkg") -Value "package bytes"
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt $ThrowAt -DownloadDirectory $downloadDirectory

            $run = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal }
            if ($ThrowAt.Count -gt 0) {
                $run | Should -Throw "*injected $($ThrowAt[0]) failure*"
            }
            else {
                & $run
            }

            Test-Path -LiteralPath $downloadDirectory | Should -BeFalse
        }

        It "never removes a caller-owned -PackageDirectory, on success or failure, and a failed resolution cleans up safely (<Case>)" -ForEach @(
            @{ Case = "successful restore"; ThrowAt = @(); Expected = "" }
            @{ Case = "scratch failure"; ThrowAt = @("Invoke-RestoreScratchValidation"); Expected = "*injected Invoke-RestoreScratchValidation failure*" }
            @{ Case = "resolution failure"; ThrowAt = @("Find-RestoreTemplatePackage"); Expected = "*injected Find-RestoreTemplatePackage failure*" }
        ) {
            $packageDirectory = Join-Path $script:repo.RepoRoot "caller-packages"
            New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $packageDirectory "Test.Pkg.1.0.nupkg") -Value "package bytes"
            Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot -ThrowAt $ThrowAt

            $run = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -RestoreTemplate Minimal -PackageDirectory $packageDirectory }
            if ($ThrowAt.Count -gt 0) {
                # The resolution failure must surface as itself, not as a cleanup error.
                $run | Should -Throw $Expected
            }
            else {
                & $run
            }

            @(Get-ChildItem -LiteralPath $packageDirectory -File | ForEach-Object { $_.Name } | Sort-Object) |
                Should -Be @("Test.Pkg.1.0.nupkg")
        }

        Context "separate-topology restore through the REAL configure phase" {
            # Regression for the DMS-1271 L1 r3 failure: a -SeparateConfigDatabase restore onto a stack
            # that had run before kept the Configuration Service database, configure registered the
            # default data store a second time, and CMS rejected the duplicate name (400). The real
            # configure-local-data-store.ps1 runs here behind the restore-sequencing stubs; CMS is
            # replaced by GLOBAL ALIASES, which win over the functions configure's module imports
            # define (command precedence resolves aliases first), so each CMS call is recorded.
            BeforeAll {
                function script:New-WrapperReuseCipherText {
                    param([Parameter(Mandatory)] [string]$PlainText)

                    # The envelope a current CMS returns: marker "EdFi.CS.Envelope", version 1, nonce (12),
                    # tag (16), then AES-256-GCM cipher text of the PKCS7-padded UTF-8 text, with marker and
                    # version as associated data, under an HKDF-SHA256 key derived from the key material.
                    $keyMaterial = [System.Text.Encoding]::UTF8.GetBytes("TestEncryptionKey123456789012345678901234567890".PadRight(32, [char]'0').Substring(0, 32))
                    $envelopeKey = [System.Security.Cryptography.HKDF]::DeriveKey(
                        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
                        $keyMaterial,
                        32,
                        [byte[]]::new(0),
                        [System.Text.Encoding]::ASCII.GetBytes("EdFi.ConnectionString.AES-256-GCM.v1"))
                    $plainTextBytes = [System.Text.Encoding]::UTF8.GetBytes($PlainText)
                    $paddingLength = 16 - ($plainTextBytes.Length % 16)
                    $padded = [byte[]]($plainTextBytes + [byte[]](@([byte]$paddingLength) * $paddingLength))
                    $header = [byte[]]([System.Text.Encoding]::ASCII.GetBytes("EdFi.CS.Envelope") + [byte[]]@(1))
                    $nonce = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(12)
                    $tag = [byte[]]::new(16)
                    $cipherText = [byte[]]::new($padded.Length)
                    $aesGcm = [System.Security.Cryptography.AesGcm]::new($envelopeKey, 16)
                    try {
                        $aesGcm.Encrypt($nonce, $padded, $cipherText, $tag, $header)
                    }
                    finally {
                        $aesGcm.Dispose()
                    }
                    return [Convert]::ToBase64String([byte[]]($header + $nonce + $tag + $cipherText))
                }

                $script:wrapperReuseStubNames = @("Add-CmsClient", "Get-CmsToken", "Get-DataStore", "Add-DataStore", "Invoke-Api", "Assert-MssqlTopologyPhysicalConsistency")

                function script:Install-WrapperReuseCmsStub {
                    param(
                        [Parameter(Mandatory)]
                        [string]$LogPath,

                        [object[]]$DataStores = @()
                    )

                    $log = $LogPath
                    $stores = @($DataStores)
                    Set-Item function:global:WrapperReuseStub-AddCmsClient { Add-Content -LiteralPath $log -Value "cms:add-client" }.GetNewClosure()
                    Set-Item function:global:WrapperReuseStub-GetCmsToken { "token" }
                    Set-Item function:global:WrapperReuseStub-GetDataStore {
                        param($CmsUrl, $AccessToken, $Offset, $Limit, $Tenant)
                        Add-Content -LiteralPath $log -Value "cms:list-data-stores limit=$Limit"
                        $stores
                    }.GetNewClosure()
                    Set-Item function:global:WrapperReuseStub-AddDataStore {
                        Add-Content -LiteralPath $log -Value "cms:add-data-store"
                        9001
                    }.GetNewClosure()
                    Set-Item function:global:WrapperReuseStub-InvokeApi { Add-Content -LiteralPath $log -Value "cms:invoke-api $($args -join ' ')" }.GetNewClosure()
                    Set-Item function:global:WrapperReuseStub-AssertMssqlTopologyPhysicalConsistency { Add-Content -LiteralPath $log -Value "cms:mssql-topology-authority" }.GetNewClosure()
                    foreach ($name in $script:wrapperReuseStubNames) {
                        Set-Alias -Name $name -Value ("WrapperReuseStub-" + $name.Replace("-", "")) -Scope Global -Force
                    }
                }

                function script:Remove-WrapperReuseCmsStub {
                    # Remove-Alias -Scope Global, not Remove-Item "alias:global:<name>": the provider path
                    # form silently leaves a global alias in place, and a surviving alias would shadow the
                    # CMS functions of every later suite in the same process (the CI lane runs one process).
                    foreach ($name in $script:wrapperReuseStubNames) {
                        Remove-Alias -Name $name -Scope Global -Force -ErrorAction SilentlyContinue
                        Remove-Item -LiteralPath ("Function:\WrapperReuseStub-" + $name.Replace("-", "")) -Force -ErrorAction SilentlyContinue
                    }
                    $survivors = @($script:wrapperReuseStubNames | Where-Object { Get-Alias -Name $_ -Scope Global -ErrorAction SilentlyContinue })
                    if ($survivors.Count -gt 0) {
                        throw "Wrapper reuse CMS stub aliases survived cleanup: $($survivors -join ', ')."
                    }
                }

                function script:Install-RealConfigurePhase {
                    Copy-DockerComposeFile -FileName "configure-local-data-store.ps1" -Destination $script:repo.DockerComposeRoot
                    Copy-Item -LiteralPath (Join-Path $script:sourceRepoRoot "eng/Dms-Management.psm1") -Destination (Join-Path $script:repo.RepoRoot "eng/Dms-Management.psm1")
                }

                function script:New-WrapperReuseDataStore {
                    param(
                        [Parameter(Mandatory)]
                        [string]$Engine,

                        [string]$DatabaseName = "edfi_datamanagementservice"
                    )

                    $plainText = if ($Engine -eq "mssql") {
                        "Server=dms-mssql,1433;Database=$DatabaseName;User Id=sa;Password=abcdefgh1!;TrustServerCertificate=true"
                    }
                    else {
                        "host=dms-postgresql;port=5432;username=postgres;password=secret-pass;database=$DatabaseName"
                    }
                    $provider = if ($Engine -eq "mssql") { "sqlserver" } else { "postgresql" }
                    return [pscustomobject]@{
                        id = 77
                        name = "Local Development Data Store"
                        dataStoreType = "Development"
                        connectionString = (New-WrapperReuseCipherText -PlainText $plainText)
                        provider = $provider
                        dataStoreContexts = @()
                    }
                }
            }

            AfterEach {
                Remove-WrapperReuseCmsStub
                Get-Module Dms-Management, database-safety |
                    Where-Object { $_.Path -like "$($script:repo.RepoRoot)*" } |
                    Remove-Module -Force -ErrorAction SilentlyContinue
            }

            It "reuses the surviving data store with its id, registers nothing, never provisions, and seeds that id (<engine>)" -ForEach @(
                @{ Engine = "postgresql" }
                @{ Engine = "mssql" }
            ) {
                Install-RealConfigurePhase
                Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
                Install-WrapperReuseCmsStub -LogPath $script:restoreLog -DataStores @(New-WrapperReuseDataStore -Engine $Engine)
                # Binds -DataStoreId so the recorded ids are values, not the array's type name.
                @"
param([long[]] `$DataStoreId, [Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$script:restoreLog' -Value "seed ids=[`$(`$DataStoreId -join ',')]"
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "load-dms-seed-data.ps1") -Encoding utf8

                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -DatabaseEngine $Engine -SeparateConfigDatabase -RestoreTemplate Minimal -LoadSeedData -SeedTemplate Minimal

                $log = @(Get-Content -LiteralPath $script:restoreLog)
                $orderedPatterns = @(
                    "restore:replacement*",
                    "start-infra env=*",
                    "cms:add-client",
                    "cms:list-data-stores limit=500",
                    "start-dms env=*",
                    "seed ids=*"
                )
                $previousIndex = -1
                foreach ($pattern in $orderedPatterns) {
                    $currentIndex = Get-RestoreLogIndex -Log $log -Pattern $pattern
                    $currentIndex | Should -BeGreaterThan $previousIndex -Because "'$pattern' must follow the previous step"
                    $previousIndex = $currentIndex
                }
                $log | Should -Not -Contain "cms:add-data-store" -Because "a second registration under the same name is what CMS rejected"
                @($log | Where-Object { $_ -like "cms:invoke-api*" }) | Should -BeNullOrEmpty -Because "the registration is reused as-is, never updated"
                $log | Should -Not -Contain "provision" -Because "restore mode never provisions, reused data store or not"
                $log | Should -Contain "seed ids=[77]" -Because "the seed targets the reused data store's existing id"
            }

            It "keeps a surviving data store for another database and registers the restored target beside it, seeding only the new id (<engine>)" -ForEach @(
                @{ Engine = "postgresql" }
                @{ Engine = "mssql" }
            ) {
                # Repeated single-target restores: another target's registration survives in the
                # dedicated CMS database and must be neither refused, reused, nor changed.
                Install-RealConfigurePhase
                Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
                Install-WrapperReuseCmsStub -LogPath $script:restoreLog -DataStores @(New-WrapperReuseDataStore -Engine $Engine -DatabaseName "edfi_other")
                @"
param([long[]] `$DataStoreId, [Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$script:restoreLog' -Value "seed ids=[`$(`$DataStoreId -join ',')]"
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "load-dms-seed-data.ps1") -Encoding utf8

                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -DatabaseEngine $Engine -SeparateConfigDatabase -RestoreTemplate Minimal -LoadSeedData -SeedTemplate Minimal

                $log = @(Get-Content -LiteralPath $script:restoreLog)
                (Get-RestoreLogIndex -Log $log -Pattern "cms:add-data-store") |
                    Should -BeGreaterThan (Get-RestoreLogIndex -Log $log -Pattern "cms:list-data-stores limit=500")
                @($log | Where-Object { $_ -like "cms:invoke-api*" }) | Should -BeNullOrEmpty -Because "the other target's registration is neither updated nor deleted"
                $log | Should -Contain "seed ids=[9001]" -Because "only the restored target's new data store is handed on"
                @($log | Where-Object { $_ -like "start-dms*" }) | Should -Not -BeNullOrEmpty
                $log | Should -Not -Contain "provision"
            }

            It "refuses a surviving data store it cannot tell apart from the restored target after the restore, before DMS starts (<engine>)" -ForEach @(
                @{ Engine = "postgresql" }
                @{ Engine = "mssql" }
            ) {
                Install-RealConfigurePhase
                Install-RestoreSequencingStub -LogPath $script:restoreLog -FixtureRoot $script:repo.RepoRoot -DockerComposeRoot $script:repo.DockerComposeRoot
                # A letter-case variant of the restored target's name may be the same database.
                Install-WrapperReuseCmsStub -LogPath $script:restoreLog -DataStores @(New-WrapperReuseDataStore -Engine $Engine -DatabaseName "EDFI_DataManagementService")

                $thrown = { & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -DatabaseEngine $Engine -SeparateConfigDatabase -RestoreTemplate Minimal } |
                    Should -Throw -PassThru
                $thrown.Exception.Message | Should -BeLike "*cannot reuse Configuration Service data store id=77*differs from the restored target database only in letter case*This check runs after the restore replaced the target database*"

                $log = @(Get-Content -LiteralPath $script:restoreLog)
                # The replacement already happened: this refusal does not carry scratch validation's
                # guarantee that the target is untouched.
                (Get-RestoreLogIndex -Log $log -Pattern "restore:replacement*") |
                    Should -BeLessThan (Get-RestoreLogIndex -Log $log -Pattern "cms:list-data-stores*")
                @($log | Where-Object { $_ -like "start-dms*" }) | Should -BeNullOrEmpty
                $log | Should -Not -Contain "cms:add-data-store"
                $log | Should -Not -Contain "provision"
            }
        }
    }

    # =========================================================================
    # R5 - Wrapper -InfraOnly -DmsBaseUrl: call-graph proof
    #   Story Req 2: first start invocation has -InfraOnly but NOT -DmsBaseUrl;
    #   second (health-wait) start invocation carries -DmsBaseUrl;
    #   order: start-infra -> configure -> provision -> start-infra-healthwait
    # =========================================================================
    Context "wrapper -InfraOnly -DmsBaseUrl call-graph ordering" {
        It "first start invocation does not carry -DmsBaseUrl; health-wait invocation carries it AFTER provision" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-healthwait.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DmsBaseUrl "http://localhost:8080"

            $log = @(Get-Content -LiteralPath $callLog)

            # Exactly four entries: start-infra, configure, provision, start-infra-healthwait
            $log.Count | Should -Be 4

            # Order: [0]=start-infra, [1]=configure, [2]=provision, [3]=start-infra-healthwait
            $log[0] | Should -Match "^start-infra "
            $log[1] | Should -Match "^configure "
            $log[2] | Should -Be "provision"
            $log[3] | Should -Match "^start-infra-healthwait "

            # First start invocation must NOT carry a DmsBaseUrl
            $log[0] | Should -Match "DmsBaseUrl= rebuild="

            # Health-wait invocation must carry the DmsBaseUrl
            $log[3] | Should -Match "DmsBaseUrl=http://localhost:8080"
        }

        It "with -LoadSeedData, -DmsBaseUrl is forwarded to seed phase after health-wait" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-seed.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -InfraOnly `
                -DmsBaseUrl "http://localhost:8080" `
                -LoadSeedData `
                -SeedDataPath $script:repo.DockerComposeRoot

            $log = @(Get-Content -LiteralPath $callLog)

            # Five entries: start-infra, configure, provision, start-infra-healthwait, seed
            $log.Count | Should -Be 5

            # Seed line must carry DmsBaseUrl
            $log[4] | Should -Match "^seed "
            $log[4] | Should -Match "DmsBaseUrl=http://localhost:8080"

            # Seed runs AFTER the health-wait (order enforced by position)
            $provisionIndex = [array]::IndexOf($log, "provision")
            $healthWaitIndex = $log.IndexOf(($log | Where-Object { $_ -like "start-infra-healthwait*" }))
            $seedIndex = $log.IndexOf(($log | Where-Object { $_ -like "seed*" }))
            $healthWaitIndex | Should -BeGreaterThan $provisionIndex
            $seedIndex | Should -BeGreaterThan $healthWaitIndex
        }
    }

    # =========================================================================
    # DMS-1292 - -AddSmokeTestCredentials delivery. The CMS returns the smoke application's secret
    #   once; configure returns it in its structured result, and the wrapper must print the
    #   operator summary exactly once at the end of every run that created it - including runs a
    #   later phase fails - on the success stream only.
    # =========================================================================
    Context "smoke-test credential delivery (DMS-1292)" {
        BeforeAll {
            $script:syntheticSmokeKey = 'SYNTH-KEY-1292'
            $script:syntheticSmokeSecret = 'SYNTH$SECRET-1292'
            $script:smokeSummaryHeader = "--- Smoke test credentials ---"
            $script:smokeIncompleteHeader = "--- Smoke test credentials (created before the failure; the stack is NOT ready) ---"
            $script:smokePlaceholderLine = "Replace <dms-base-url> with the IDE-hosted DMS URL once it is healthy."
            function script:Get-IdeTenancyLine {
                param([string]$Value)
                "IDE-hosted DMS: the target above assumes it runs with AppSettings:MultiTenancy=$Value, as DMS_MULTI_TENANCY resolves for this env file. This run does not read the IDE's configuration; set it to match, or the printed routes will not resolve."
            }

            # Runs an entry script with every stream merged, collecting items as they arrive so the
            # output written before a terminating error (the summary) is kept along with the error.
            function script:Invoke-WrapperCapture {
                param([string]$ScriptPath, [hashtable]$Arguments)

                $collected = [System.Collections.Generic.List[object]]::new()
                $caught = $null
                try {
                    & $ScriptPath @Arguments *>&1 | ForEach-Object { $collected.Add($_) }
                }
                catch {
                    $caught = $_
                }

                $items = $collected.ToArray()
                return [pscustomobject]@{
                    Items = $items
                    Strings = @($items | Where-Object { $_ -is [string] })
                    Records = @($items | Where-Object { $_ -isnot [string] })
                    Error = $caught
                }
            }

            # The summary block: from its header to the end of the success strings. Asserts the header
            # appears exactly once, which also proves nothing follows a second copy.
            function script:Get-SummaryBlock {
                param([string[]]$Strings, [string]$Header)

                $headerIndexes = @(for ($i = 0; $i -lt $Strings.Count; $i++) { if ($Strings[$i] -like "--- Smoke test credentials*") { $i } })
                $headerIndexes.Count | Should -Be 1 -Because "the summary must be printed exactly once"
                $Strings[$headerIndexes[0]] | Should -BeExactly $Header
                return @($Strings[$headerIndexes[0]..($Strings.Count - 1)])
            }

            # Sets or removes the ambient DMS_MULTI_TENANCY. A $null passed to SetEnvironmentVariable
            # arrives as an empty string, which leaves the variable defined and, under Compose
            # precedence, overrides the env file; removal restores the unset state exactly.
            function script:Set-AmbientDmsMultiTenancy {
                param([AllowNull()]$Value)

                if ($null -eq $Value) {
                    Remove-Item -Path Env:DMS_MULTI_TENANCY -ErrorAction SilentlyContinue
                }
                else {
                    Set-Item -Path Env:DMS_MULTI_TENANCY -Value $Value
                }
            }

            function script:Get-CommandArgument {
                param([string]$Line)

                $tokens = $null
                $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseInput($Line.Trim(), [ref]$tokens, [ref]$errors)
                $errors.Count | Should -Be 0
                $command = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true)
                $arguments = @{}
                $elements = @($command.CommandElements)
                for ($i = 1; $i -lt $elements.Count - 1; $i++) {
                    if ($elements[$i] -is [System.Management.Automation.Language.CommandParameterAst]) {
                        $elements[$i + 1].StringConstantType | Should -Be 'SingleQuoted'
                        $arguments[$elements[$i].ParameterName] = $elements[$i + 1].Value
                    }
                }
                return $arguments
            }

            function script:Assert-NoCredentialLeak {
                param([object[]]$Records, [hashtable]$FilesBefore)

                foreach ($record in $Records) {
                    $text = $record | Out-String
                    $text | Should -Not -Match ([regex]::Escape($script:syntheticSmokeKey))
                    $text | Should -Not -Match ([regex]::Escape($script:syntheticSmokeSecret))
                }

                # Files this run created or modified; the staged configure stand-in embeds the synthetic
                # credential by design and is excluded by being in the baseline. -Force enumerates the
                # dot-prefixed .bootstrap tree on Linux.
                $changed = @(
                    Get-ChildItem -LiteralPath $script:repo.RepoRoot -Recurse -File -Force |
                        Where-Object { -not $FilesBefore.ContainsKey($_.FullName) -or $FilesBefore[$_.FullName] -ne (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
                )
                # This fixture has no bootstrap-manifest.psm1, so the run's effective env is the composed
                # data-standard overlay under the dot-prefixed .derived directory rather than
                # .bootstrap/.env.derived.
                @($changed | Where-Object { $_.Directory.Name -eq ".derived" }).Count | Should -BeGreaterThan 0 -Because "the run's derived env files must be among the scanned files, or the scan is vacuous"
                foreach ($file in $changed) {
                    Select-String -LiteralPath $file.FullName -SimpleMatch -Pattern $script:syntheticSmokeKey, $script:syntheticSmokeSecret |
                        Should -BeNullOrEmpty -Because "'$($file.FullName)' was written by this run"
                }
            }

            function script:Get-RepoFileSnapshot {
                $snapshot = @{}
                foreach ($file in @(Get-ChildItem -LiteralPath $script:repo.RepoRoot -Recurse -File -Force)) {
                    $snapshot[$file.FullName] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
                }
                return $snapshot
            }

            # A phase script that records its call and then fails with a specific exception type, so the
            # error the wrapper rethrows can be compared by identity with a no-flag control run.
            function script:New-FailingPhaseScript {
                param([string]$FileName, [string]$CallLogPath, [string]$Message, [switch]$OnlyWhenDmsOnly)

                $condition = if ($OnlyWhenDmsOnly) { "`$PSBoundParameters.ContainsKey('DmsOnly')" } else { "`$true" }
                @"
param([switch] `$DmsOnly, [switch] `$InfraOnly, [Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$CallLogPath' -Value "$FileName dmsOnly=`$DmsOnly"
if ($condition) { throw [System.IO.InvalidDataException]::new('$Message') }
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot $FileName) -Encoding utf8
            }
        }

        It "prints the summary once, last, with the Docker DMS command, for a <Wrapper> run" -ForEach @(
            @{ Wrapper = "local"; StartScript = "start-local-dms.ps1"; Entry = "WrapperScript" }
            @{ Wrapper = "published"; StartScript = "start-published-dms.ps1"; Entry = "PublishedWrapperScript" }
        ) {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-$Wrapper.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -FileName $StartScript | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $before = Get-RepoFileSnapshot

            # Verbose and Debug are enabled so a credential written to either stream would be captured.
            $run = Invoke-WrapperCapture -ScriptPath $script:repo.$Entry -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true; Verbose = $true; Debug = $true }

            $run.Error | Should -BeNullOrEmpty
            @(Get-Content -LiteralPath $callLog) | Should -Contain "start-dms DmsBaseUrl= rebuild=False writerGuidanceSuppressed=False"
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $summary | Should -Contain "Key:         SYNTH-KEY-1292"
            $summary | Should -Contain 'Secret:      SYNTH$SECRET-1292'
            $setLocation = Get-CommandArgument -Line ($summary | Where-Object { $_ -like "*Set-Location*" })
            $setLocation["LiteralPath"] | Should -BeExactly ([System.IO.Path]::GetFullPath((Join-Path $script:repo.RepoRoot "eng/smoke_test")))
            $command = Get-CommandArgument -Line ($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" })
            $command["BaseUrl"] | Should -BeExactly "http://localhost:18080"
            $command["OAuthUrl"] | Should -BeExactly "http://localhost:18080/oauth/token"
            $command["Key"] | Should -BeExactly $script:syntheticSmokeKey
            $command["Secret"] | Should -BeExactly $script:syntheticSmokeSecret
            $summary[-1] | Should -BeLike "Self-contained identity: set CONFIGURATION_SERVICE_IDENTITY_BEARER_TOKEN_PER_CLIENT_LIMIT=-1*"
            Assert-NoCredentialLeak -Records $run.Records -FilesBefore $before
        }

        It "prints a placeholder summary after the IDE guidance for the -InfraOnly terminal shape" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-infraonly.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $before = Get-RepoFileSnapshot

            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile; InfraOnly = $true; AddSmokeTestCredentials = $true; Verbose = $true; Debug = $true }

            $run.Error | Should -BeNullOrEmpty
            @(Get-Content -LiteralPath $callLog) | Where-Object { $_ -like "start-dms*" } | Should -BeNullOrEmpty
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $command = Get-CommandArgument -Line ($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" })
            $command["BaseUrl"] | Should -BeExactly "<dms-base-url>"
            $summary | Should -Contain $script:smokePlaceholderLine
            $summary[-1] | Should -BeExactly (Get-IdeTenancyLine -Value "false")
            $guidanceIndex = [array]::FindIndex($run.Items, [Predicate[object]] { param($item) "$item" -like "*IDE Workflow: Pre-DMS preparation complete*" })
            $headerIndex = [array]::IndexOf($run.Items, $script:smokeSummaryHeader)
            $guidanceIndex | Should -BeGreaterOrEqual 0
            $headerIndex | Should -BeGreaterThan $guidanceIndex -Because "the summary comes after the IDE next-step guidance"
            Assert-NoCredentialLeak -Records $run.Records -FilesBefore $before
        }

        It "points the summary at the IDE-hosted DMS for -InfraOnly -DmsBaseUrl (LoadSeedData=<LoadSeedData>)" -ForEach @(
            @{ LoadSeedData = $false }, @{ LoadSeedData = $true }
        ) {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-healthwait.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $arguments = @{ EnvironmentFile = $script:repo.EnvFile; InfraOnly = $true; DmsBaseUrl = "http://localhost:5198"; AddSmokeTestCredentials = $true }
            if ($LoadSeedData) {
                $arguments.LoadSeedData = $true
                $arguments.SeedDataPath = $script:repo.DockerComposeRoot
            }

            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments $arguments

            $run.Error | Should -BeNullOrEmpty
            @(@(Get-Content -LiteralPath $callLog) | Where-Object { $_ -like "seed*" }).Count | Should -Be ([int]$LoadSeedData)
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $command = Get-CommandArgument -Line ($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" })
            $command["BaseUrl"] | Should -BeExactly "http://localhost:5198"
            $command["Secret"] | Should -BeExactly $script:syntheticSmokeSecret
            $summary | Should -Not -Contain $script:smokePlaceholderLine
            $summary[-1] | Should -BeExactly (Get-IdeTenancyLine -Value "false")
        }

        It "states the AppSettings:MultiTenancy=true assumption for tenant-qualified IDE routes with -InfraOnly -DmsBaseUrl" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-ide-tenant.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -Tenant "tenant-a" | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $ideMultiTenantEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.ide-multitenant"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $ideMultiTenantEnvFile -Encoding utf8
            # The real configure phase reports the tenant it read from this env file.
            Add-Content -LiteralPath $ideMultiTenantEnvFile -Value @("DMS_MULTI_TENANCY=true", "DMS_CONFIGURATION_SERVICE_TENANT=tenant-a")

            $savedAmbient = [Environment]::GetEnvironmentVariable("DMS_MULTI_TENANCY")
            try {
                Set-AmbientDmsMultiTenancy -Value $null
                $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $ideMultiTenantEnvFile; InfraOnly = $true; DmsBaseUrl = "http://localhost:5198"; AddSmokeTestCredentials = $true }
            }
            finally {
                Set-AmbientDmsMultiTenancy -Value $savedAmbient
            }

            $run.Error | Should -BeNullOrEmpty
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $summary | Should -Contain "DMS base:    http://localhost:5198/tenant-a"
            $summary | Should -Contain "Token URL:   http://localhost:5198/tenant-a/oauth/token"
            $summary[-1] | Should -BeExactly (Get-IdeTenancyLine -Value "true")
        }

        It "prints the summary after the seed phase of a Docker-hosted run" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-seed.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            @"
param([Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$callLog' -Value 'seed'
Write-Output 'seed-phase-output'
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "load-dms-seed-data.ps1") -Encoding utf8

            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile; LoadSeedData = $true; SeedDataPath = $script:repo.DockerComposeRoot; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $seedIndex = [array]::IndexOf($run.Strings, "seed-phase-output")
            $headerIndex = [array]::IndexOf($run.Strings, $script:smokeSummaryHeader)
            $seedIndex | Should -BeGreaterOrEqual 0
            $headerIndex | Should -BeGreaterThan $seedIndex
            (Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader) | Should -Contain 'Secret:      SYNTH$SECRET-1292'
        }

        It "prints tenant-qualified target lines and no command for a tenant-only result when DMS multi-tenancy is enabled (<Case>)" -ForEach @(
            @{ Case = "env file"; FileLine = "DMS_MULTI_TENANCY=true"; Ambient = $null }
            @{ Case = "quoted env-file value"; FileLine = 'DMS_MULTI_TENANCY="true"'; Ambient = $null }
            @{ Case = "ambient value over env-file false"; FileLine = "DMS_MULTI_TENANCY=false"; Ambient = "true" }
        ) {
            # Compose resolves DMS_MULTI_TENANCY with the ambient value first and strips quotes, so the
            # summary must follow the value the DMS container actually receives.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-tenant.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -Tenant "tenant-a" | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $dmsMultiTenantEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.dms-multitenant"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $dmsMultiTenantEnvFile -Encoding utf8
            # The real configure phase reports the tenant it read from this env file.
            Add-Content -LiteralPath $dmsMultiTenantEnvFile -Value @($FileLine, "DMS_CONFIGURATION_SERVICE_TENANT=tenant-a")

            $savedAmbient = [Environment]::GetEnvironmentVariable("DMS_MULTI_TENANCY")
            try {
                Set-AmbientDmsMultiTenancy -Value $Ambient
                $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $dmsMultiTenantEnvFile; AddSmokeTestCredentials = $true }
            }
            finally {
                Set-AmbientDmsMultiTenancy -Value $savedAmbient
            }

            $run.Error | Should -BeNullOrEmpty
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $summary | Should -Contain "Tenant:      tenant-a"
            $summary | Should -Contain "DMS base:    http://localhost:18080/tenant-a"
            $summary | Should -Contain "Token URL:   http://localhost:18080/tenant-a/oauth/token"
            @($summary | Where-Object { $_ -like "Data store *" -or $_ -like "*Invoke-NonDestructiveApiTests.ps1*" }) | Should -BeNullOrEmpty
        }

        It "prints the unqualified runnable command for a tenant-only result when DMS multi-tenancy is disabled (<Case>)" -ForEach @(
            @{ Case = "unset"; FileLine = $null; Ambient = $null }
            @{ Case = "ambient value over env-file true"; FileLine = "DMS_MULTI_TENANCY=true"; Ambient = "false" }
        ) {
            # The configure result carries the CMS tenant, but DMS registers tenant-prefixed routes only
            # when its own multi-tenancy (DMS_MULTI_TENANCY) is enabled.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-tenant-dms-single.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -Tenant "tenant-a" | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $envFile = $script:repo.EnvFile
            if ($FileLine) {
                $envFile = Join-Path $script:repo.DockerComposeRoot ".env.dms-single"
                Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $envFile -Encoding utf8
                Add-Content -LiteralPath $envFile -Value $FileLine
            }

            $savedAmbient = [Environment]::GetEnvironmentVariable("DMS_MULTI_TENANCY")
            try {
                Set-AmbientDmsMultiTenancy -Value $Ambient
                $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $envFile; AddSmokeTestCredentials = $true }
            }
            finally {
                Set-AmbientDmsMultiTenancy -Value $savedAmbient
            }

            $run.Error | Should -BeNullOrEmpty
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $command = Get-CommandArgument -Line ($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" })
            $command["BaseUrl"] | Should -BeExactly "http://localhost:18080"
            $command["OAuthUrl"] | Should -BeExactly "http://localhost:18080/oauth/token"
            @($summary | Where-Object { $_ -like "*tenant-a*" }) | Should -BeNullOrEmpty
        }

        It "prints the DMS port Compose publishes when the shell sets DMS_HTTP_PORTS over the env file" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-port.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $savedAmbient = [Environment]::GetEnvironmentVariable("DMS_HTTP_PORTS")
            try {
                Set-Item -Path Env:DMS_HTTP_PORTS -Value "19090"
                $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }
            }
            finally {
                if ($null -eq $savedAmbient) { Remove-Item -Path Env:DMS_HTTP_PORTS -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_HTTP_PORTS -Value $savedAmbient }
            }

            $run.Error | Should -BeNullOrEmpty
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $command = Get-CommandArgument -Line ($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" })
            $command["BaseUrl"] | Should -BeExactly "http://localhost:19090" -Because "the env file says 18080, but Compose gives the shell value precedence"
            $command["OAuthUrl"] | Should -BeExactly "http://localhost:19090/oauth/token"
        }

        It "lists each school-year data store's route context, with no command or school-year URL, for a <Wrapper> run" -ForEach @(
            @{ Wrapper = "local"; StartScript = "start-local-dms.ps1"; Entry = "WrapperScript" }
            @{ Wrapper = "published"; StartScript = "start-published-dms.ps1"; Entry = "PublishedWrapperScript" }
        ) {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-schoolyear-$Wrapper.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -FileName $StartScript | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -DataStoreIds @(101, 102) -SchoolYearContexts | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $run = Invoke-WrapperCapture -ScriptPath $script:repo.$Entry -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeSummaryHeader
            $summary | Should -Contain "Key:         SYNTH-KEY-1292"
            $summary | Should -Contain 'Secret:      SYNTH$SECRET-1292'
            $summary | Should -Contain "Data store 101 route contexts: schoolYear=2024"
            $summary | Should -Contain "Data store 102 route contexts: schoolYear=2025"
            $summary | Should -Contain "No DMS base or token URL is printed for these contexts: the route depends on the target DMS configuration (AppSettings:RouteQualifierSegments, ROUTE_QUALIFIER_SEGMENTS in Compose). When it lists these keys, the DMS base is http://localhost:18080 followed by the context values in that order, and the token URL is that base plus /oauth/token."
            @($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" -or $_ -like "*/2024*" -or $_ -like "*/2025*" }) | Should -BeNullOrEmpty
        }

        It "prints no summary without the flag, including after a flagged run in the same session" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-unflagged.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $flagged = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }
            $unflagged = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile }

            $flagged.Error | Should -BeNullOrEmpty
            $unflagged.Error | Should -BeNullOrEmpty
            Get-SummaryBlock -Strings $flagged.Strings -Header $script:smokeSummaryHeader | Out-Null
            @($unflagged.Items | Where-Object { "$_" -like "*Smoke test credentials*" -or "$_" -like "*SYNTH*" }) | Should -BeNullOrEmpty
            @(Get-Content -LiteralPath $callLog) | Where-Object { $_ -like "configure*" } | Should -Be @("configure smoke=True", "configure smoke=False")
        }

        It "stops before provisioning, without a summary, when configure returns no credential" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-contract.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -OmitSmokeTestCredential | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeExactly "configure-local-data-store.ps1 was run with -AddSmokeTestCredentials but returned no usable SmokeTestCredential; values are withheld."
            $log = @(Get-Content -LiteralPath $callLog)
            $log | Should -Contain "configure smoke=True"
            $log | Should -Not -Contain "provision"
            @($run.Items | Where-Object { "$_" -like "*Smoke test credentials*" }) | Should -BeNullOrEmpty
        }

        It "still rejects extra configure output, but prints the incomplete summary of the one credential it carried" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-extra-output.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -ExtraOutput | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $arguments = @{ EnvironmentFile = $script:repo.EnvFile; Verbose = $true; Debug = $true }

            $before = Get-RepoFileSnapshot
            $control = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments $arguments
            $flaggedArguments = $arguments.Clone()
            $flaggedArguments.AddSmokeTestCredentials = $true
            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments $flaggedArguments

            $contractError = "configure-local-data-store.ps1 must return exactly one structured result object. Returned 2."
            $control.Error.Exception.Message | Should -BeExactly $contractError
            $run.Error.Exception.Message | Should -BeExactly $contractError -Because "the contract failure stays the reported error"
            $run.Error.FullyQualifiedErrorId | Should -BeExactly $control.Error.FullyQualifiedErrorId
            @(Get-Content -LiteralPath $callLog) | Should -Not -Contain "provision"
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeIncompleteHeader
            $summary | Should -Contain "Key:         SYNTH-KEY-1292"
            $summary | Should -Contain 'Secret:      SYNTH$SECRET-1292'
            ($run.Error | Out-String) + $run.Error.Exception.ToString() | Should -Not -Match 'SYNTH'
            Assert-NoCredentialLeak -Records $run.Records -FilesBefore $before
        }

        It "rejects a summary base URL with control characters before configure creates any credential" {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-bad-base.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments @{ EnvironmentFile = $script:repo.EnvFile; InfraOnly = $true; DmsBaseUrl = "http://localhost:5198`n"; AddSmokeTestCredentials = $true }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeExactly "The DMS base URL for the -AddSmokeTestCredentials summary contains control characters; the value is withheld."
            Test-Path -LiteralPath $callLog | Should -BeFalse -Because "no phase - in particular not configure, which creates the credential - may run"
            @($run.Items | Where-Object { "$_" -like "*Smoke test credentials*" -or "$_" -like "*SmokeTestCredential*" }) | Should -BeNullOrEmpty
        }

        It "rejects DMS multi-tenancy without a tenant before configure creates any credential, for a <Wrapper> run (<Case>)" -ForEach @(
            @{ Wrapper = "local"; StartScript = "start-local-dms.ps1"; Entry = "WrapperScript"; Case = "env-file tenant absent"
                FileLines = @("DMS_MULTI_TENANCY=true"); AmbientTenant = $null }
            @{ Wrapper = "published"; StartScript = "start-published-dms.ps1"; Entry = "PublishedWrapperScript"; Case = "env-file tenant whitespace"
                FileLines = @("DMS_MULTI_TENANCY=true", 'DMS_CONFIGURATION_SERVICE_TENANT="   "'); AmbientTenant = $null }
            # An env-file-only check would accept tenant-a; Compose gives the blank shell value precedence.
            @{ Wrapper = "local"; StartScript = "start-local-dms.ps1"; Entry = "WrapperScript"; Case = "ambient whitespace over env-file tenant"
                FileLines = @("DMS_MULTI_TENANCY=true", "DMS_CONFIGURATION_SERVICE_TENANT=tenant-a"); AmbientTenant = "   " }
        ) {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-no-tenant.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog -FileName $StartScript | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            $noTenantEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.dms-multitenant-no-tenant"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $noTenantEnvFile -Encoding utf8
            Add-Content -LiteralPath $noTenantEnvFile -Value $FileLines

            $savedMultiTenancy = [Environment]::GetEnvironmentVariable("DMS_MULTI_TENANCY")
            $savedTenant = [Environment]::GetEnvironmentVariable("DMS_CONFIGURATION_SERVICE_TENANT")
            try {
                Set-AmbientDmsMultiTenancy -Value $null
                if ($null -eq $AmbientTenant) { Remove-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -Value $AmbientTenant }
                $run = Invoke-WrapperCapture -ScriptPath $script:repo.$Entry -Arguments @{ EnvironmentFile = $noTenantEnvFile; AddSmokeTestCredentials = $true }
            }
            finally {
                Set-AmbientDmsMultiTenancy -Value $savedMultiTenancy
                if ($null -eq $savedTenant) { Remove-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -Value $savedTenant }
            }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeExactly "-AddSmokeTestCredentials requires DMS_CONFIGURATION_SERVICE_TENANT when DMS_MULTI_TENANCY=true, because DMS then serves only tenant-qualified routes; no smoke test credential was created. Set DMS_CONFIGURATION_SERVICE_TENANT, or set DMS_MULTI_TENANCY=false."
            Test-Path -LiteralPath $callLog | Should -BeFalse -Because "no phase - in particular not configure, which creates the credential - may run"
            @($run.Items | Where-Object { "$_" -like "*Smoke test credentials*" -or "$_" -like "*SYNTH*" }) | Should -BeNullOrEmpty
        }

        It "prints the incomplete summary and rethrows the original error when <Phase> fails later" -ForEach @(
            @{ Phase = "provision"; FileName = "provision-dms-schema.ps1"; DmsOnly = $false; Seed = $false }
            @{ Phase = "DMS startup"; FileName = "start-local-dms.ps1"; DmsOnly = $true; Seed = $false }
            @{ Phase = "seed"; FileName = "load-dms-seed-data.ps1"; DmsOnly = $false; Seed = $true }
        ) {
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-smoke-failure.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-FailingPhaseScript -FileName $FileName -CallLogPath $callLog -Message "$Phase boom" -OnlyWhenDmsOnly:$DmsOnly
            $arguments = @{ EnvironmentFile = $script:repo.EnvFile; Verbose = $true; Debug = $true }
            if ($Seed) {
                $arguments.LoadSeedData = $true
                $arguments.SeedDataPath = $script:repo.DockerComposeRoot
            }

            # Baseline before both runs: the control run writes the derived env file first, and the
            # flagged run may rewrite it with identical content.
            $before = Get-RepoFileSnapshot
            $control = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments $arguments
            $flaggedArguments = $arguments.Clone()
            $flaggedArguments.AddSmokeTestCredentials = $true
            $run = Invoke-WrapperCapture -ScriptPath $script:repo.WrapperScript -Arguments $flaggedArguments

            $control.Error | Should -Not -BeNullOrEmpty
            @($control.Items | Where-Object { "$_" -like "*Smoke test credentials*" }) | Should -BeNullOrEmpty
            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception | Should -BeOfType [System.IO.InvalidDataException]
            $run.Error.Exception.Message | Should -BeExactly "$Phase boom"
            $run.Error.FullyQualifiedErrorId | Should -BeExactly $control.Error.FullyQualifiedErrorId
            $run.Error.Exception.GetType() | Should -Be $control.Error.Exception.GetType()
            $summary = Get-SummaryBlock -Strings $run.Strings -Header $script:smokeIncompleteHeader
            $summary | Should -Contain "Key:         SYNTH-KEY-1292"
            $summary | Should -Contain 'Secret:      SYNTH$SECRET-1292'
            @($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" }) | Should -BeNullOrEmpty
            # The error itself must not carry the credential.
            ($run.Error | Out-String) + $run.Error.Exception.ToString() | Should -Not -Match 'SYNTH'
            Assert-NoCredentialLeak -Records $run.Records -FilesBefore $before
        }
    }

    # =========================================================================
    # DMS-1292 - direct start-published-dms.ps1 -AddSmokeTestCredentials. Runs the REAL start script
    #   with docker, Start-Sleep and the identity setup script stubbed and the Configuration Service
    #   calls answered by a recording Dms-Management.psm1 stand-in, so the real SmokeTest.psm1 creates
    #   and formats the credential. The application must be created after the data stores, for the
    #   data stores this run registered, in the configured tenant, and its summary printed.
    # =========================================================================
    Context "direct published start smoke-test credentials (DMS-1292)" {
        BeforeEach {
            foreach ($fileName in @('start-published-dms.ps1', 'bootstrap-manifest.psm1', 'bootstrap-claims-gate.psm1')) {
                Copy-DockerComposeFile -FileName $fileName -Destination $script:repo.DockerComposeRoot
            }
            $script:cmsCallLog = Join-Path $script:repo.RepoRoot "cms-calls.txt"
            @"
param([Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$($script:cmsCallLog)' -Value 'setup-openiddict'
`$global:LASTEXITCODE = 0
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "setup-openiddict.ps1") -Encoding utf8

            # Configuration Service stand-in, replacing the staged Dms-Management.psm1 that both the start
            # script and SmokeTest.psm1 import. It records what each call received - never a credential -
            # and fails data-store creation when the fail-datastore marker exists.
            @"
function Write-StubCall { param([string]`$Line) Add-Content -LiteralPath '$($script:cmsCallLog)' -Value `$Line }
function Add-CmsClient { param(`$CmsUrl, `$ClientId) Write-StubCall "Add-CmsClient `$ClientId" }
function Get-CmsToken { 'token' }
function Add-Tenant { param(`$CmsUrl, `$AccessToken, `$TenantName) Write-StubCall "Add-Tenant `$TenantName"; [long]1 }
function ConvertTo-PostgresCredential { param(`$UserName, `$Secret) [pscredential]::new(`$UserName, (ConvertTo-SecureString 'stub' -AsPlainText -Force)) }
function New-DataStoreConnectionString { 'stub-connection-string' }
function Add-DataStore {
    param(`$CmsUrl, `$AccessToken, `$Name, `$Tenant)
    Write-StubCall "Add-DataStore tenant=`$Tenant"
    if (Test-Path -LiteralPath '$(Join-Path $script:repo.RepoRoot "fail-datastore")') { throw 'data store rejected' }
    [long]303
}
function Add-DmsSchoolYearInstances {
    param(`$CmsUrl, `$AccessToken, `$StartYear, `$EndYear, `$Tenant)
    Write-StubCall "Add-DmsSchoolYearInstances `$StartYear-`$EndYear tenant=`$Tenant"
    @([pscustomobject]@{ DataStoreId = [long]101; Year = 2024 }, [pscustomobject]@{ DataStoreId = [long]102; Year = 2025 })
}
function Get-DataStore {
    param(`$CmsUrl, `$AccessToken, `$Tenant)
    Write-StubCall "Get-DataStore tenant=`$Tenant"
    # The schoolyear-datastore marker lists an existing year-qualified store first, as CMS returns it.
    if (Test-Path -LiteralPath '$(Join-Path $script:repo.RepoRoot "schoolyear-datastore")') {
        return @(
            [pscustomobject]@{ id = [long]88; dataStoreContexts = @([pscustomobject]@{ id = 1; dataStoreId = 88; contextKey = 'schoolYear'; contextValue = '2024' }) },
            [pscustomobject]@{ id = [long]89; dataStoreContexts = @([pscustomobject]@{ id = 2; dataStoreId = 89; contextKey = 'schoolYear'; contextValue = '2025' }) }
        )
    }
    # The district-datastore marker lists a store qualified by districtId only.
    if (Test-Path -LiteralPath '$(Join-Path $script:repo.RepoRoot "district-datastore")') {
        return @([pscustomobject]@{ id = [long]66; dataStoreContexts = @([pscustomobject]@{ id = 3; dataStoreId = 66; contextKey = 'districtId'; contextValue = '255901' }) })
    }
    @([pscustomobject]@{ id = [long]77 })
}
function Find-CmsVendorByCompany { `$null }
function Add-Vendor { [long]9 }
function Add-Application {
    param(`$CmsUrl, `$ApplicationName, `$VendorId, `$DataStoreIds, `$Tenant)
    Write-StubCall "Add-Application ids=`$(`$DataStoreIds -join ',') tenant=`$Tenant"
    @{ Id = [long]5; Key = 'SYNTH-KEY-1292'; Secret = 'SYNTH`$SECRET-1292' }
}
Export-ModuleMember -Function *
"@ | Set-Content -LiteralPath (Join-Path $script:repo.RepoRoot "eng/Dms-Management.psm1") -Encoding utf8

            $script:dockerCommands = [Collections.Generic.List[string]]::new()
            $recordedCommands = $script:dockerCommands
            $stub = {
                $recordedCommands.Add((@($args | ForEach-Object { $_ }) -join ' '))
                $global:LASTEXITCODE = 0
                if ($args[0] -eq 'network') { return 'dms' }
            }.GetNewClosure()
            Set-Item function:script:docker -Value $stub
            Mock Start-Sleep { }

            # The start script writes these into the process environment and does not restore them.
            $script:startScriptEnvironmentNames = @('CONFIGURATION_SERVICE_IDENTITY_PROVIDER', 'OAUTH_TOKEN_ENDPOINT', 'DMS_JWT_AUTHORITY', 'DMS_JWT_METADATA_ADDRESS', 'CONFIGURATION_SERVICE_IDENTITY_AUTHORITY')
            $script:startScriptEnvironment = @{}
            foreach ($name in $script:startScriptEnvironmentNames) {
                $script:startScriptEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            }

            $script:multiTenantEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.multitenant"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $script:multiTenantEnvFile -Encoding utf8
            Add-Content -LiteralPath $script:multiTenantEnvFile -Value @("CONFIGURATION_SERVICE_MULTI_TENANCY=true", "DMS_CONFIGURATION_SERVICE_TENANT=tenant-a")
            # The same tenant with DMS multi-tenancy enabled too, so DMS serves tenant-prefixed routes.
            $script:dmsMultiTenantEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.dms-multitenant"
            Get-Content -LiteralPath $script:multiTenantEnvFile | Set-Content -LiteralPath $script:dmsMultiTenantEnvFile -Encoding utf8
            Add-Content -LiteralPath $script:dmsMultiTenantEnvFile -Value "DMS_MULTI_TENANCY=true"

            function script:Invoke-StartPublishedCapture {
                param([hashtable]$Arguments)

                $collected = [System.Collections.Generic.List[object]]::new()
                $caught = $null
                try {
                    & (Join-Path $script:repo.DockerComposeRoot "start-published-dms.ps1") @Arguments *>&1 | ForEach-Object { $collected.Add($_) }
                }
                catch {
                    $caught = $_
                }
                $items = $collected.ToArray()
                return [pscustomobject]@{
                    Strings = @($items | Where-Object { $_ -is [string] })
                    Records = @($items | Where-Object { $_ -isnot [string] })
                    Error = $caught
                    CmsCalls = @(if (Test-Path -LiteralPath $script:cmsCallLog) { Get-Content -LiteralPath $script:cmsCallLog })
                }
            }

            function script:Get-StartPublishedSummary {
                param([string[]]$Strings)

                $headerIndexes = @(for ($i = 0; $i -lt $Strings.Count; $i++) { if ($Strings[$i] -like "--- Smoke test credentials*") { $i } })
                $headerIndexes.Count | Should -Be 1 -Because "the summary must be printed exactly once"
                $headerIndexes[0] | Should -BeGreaterThan 0
                $Strings[$headerIndexes[0] - 1] | Should -BeExactly "Direct start does not provision the DMS schema; the database must already be provisioned (provision-dms-schema.ps1), or use bootstrap-published-dms.ps1."
                return @($Strings[$headerIndexes[0]..($Strings.Count - 1)])
            }
        }

        AfterEach {
            Remove-Item function:script:docker -Force -ErrorAction SilentlyContinue
            # A $null passed to SetEnvironmentVariable arrives as an empty string and leaves the variable
            # defined, which later suites read as a pre-existing value; remove what was originally unset.
            foreach ($name in $script:startScriptEnvironmentNames) {
                if ($null -eq $script:startScriptEnvironment[$name]) {
                    Remove-Item -Path "Env:$name" -ErrorAction SilentlyContinue
                }
                else {
                    [Environment]::SetEnvironmentVariable($name, $script:startScriptEnvironment[$name])
                }
            }
        }

        It "creates the credential after the default data store, for that store and the tenant, and prints the tenant summary" {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:dmsMultiTenantEnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $dataStoreIndex = [array]::IndexOf($run.CmsCalls, "Add-DataStore tenant=tenant-a")
            $applicationIndex = [array]::IndexOf($run.CmsCalls, "Add-Application ids=303 tenant=tenant-a")
            $dataStoreIndex | Should -BeGreaterOrEqual 0
            $applicationIndex | Should -BeGreaterThan $dataStoreIndex -Because "the application must be created after the data store it is associated with"
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "Key:         SYNTH-KEY-1292"
            $summary | Should -Contain 'Secret:      SYNTH$SECRET-1292'
            $summary | Should -Contain "Tenant:      tenant-a"
            $summary | Should -Contain "DMS base:    http://localhost:18080/tenant-a"
            $summary | Should -Contain "Token URL:   http://localhost:18080/tenant-a/oauth/token"
            @($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" -or $_ -like "Data store *" }) | Should -BeNullOrEmpty
            $run.Strings | Should -Not -Contain "Credential values were returned to the caller and were not written to logs."
        }

        It "keeps the CMS tenant for the credential but prints the unqualified command when DMS multi-tenancy is disabled" {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:multiTenantEnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Add-Application ids=303 tenant=tenant-a"
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "  ./Invoke-NonDestructiveApiTests.ps1 -BaseUrl 'http://localhost:18080' -OAuthUrl 'http://localhost:18080/oauth/token' -Key 'SYNTH-KEY-1292' -Secret 'SYNTH`$SECRET-1292'"
            @($summary | Where-Object { $_ -like "*tenant-a*" }) | Should -BeNullOrEmpty
        }

        It "prints the runnable command for a single-tenant default run" {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Add-Application ids=303 tenant="
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "  Set-Location -LiteralPath '$([System.IO.Path]::GetFullPath((Join-Path $script:repo.RepoRoot 'eng/smoke_test')))'"
            $summary | Should -Contain "  ./Invoke-NonDestructiveApiTests.ps1 -BaseUrl 'http://localhost:18080' -OAuthUrl 'http://localhost:18080/oauth/token' -Key 'SYNTH-KEY-1292' -Secret 'SYNTH`$SECRET-1292'"
            $summary[-1] | Should -BeLike "Self-contained identity:*"
        }

        It "prints the DMS port Compose publishes when the shell sets DMS_HTTP_PORTS over the env file" {
            $savedAmbient = [Environment]::GetEnvironmentVariable("DMS_HTTP_PORTS")
            try {
                Set-Item -Path Env:DMS_HTTP_PORTS -Value "19090"
                $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }
            }
            finally {
                if ($null -eq $savedAmbient) { Remove-Item -Path Env:DMS_HTTP_PORTS -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_HTTP_PORTS -Value $savedAmbient }
            }

            $run.Error | Should -BeNullOrEmpty
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "  ./Invoke-NonDestructiveApiTests.ps1 -BaseUrl 'http://localhost:19090' -OAuthUrl 'http://localhost:19090/oauth/token' -Key 'SYNTH-KEY-1292' -Secret 'SYNTH`$SECRET-1292'" -Because "the env file says 18080, but Compose gives the shell value precedence"
        }

        It "creates the credential for every school-year data store this run registered" {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile; SchoolYearRange = "2024-2025"; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Add-DmsSchoolYearInstances 2024-2025 tenant="
            $run.CmsCalls | Should -Contain "Add-Application ids=101,102 tenant="
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "Data store 101 route contexts: schoolYear=2024"
            $summary | Should -Contain "Data store 102 route contexts: schoolYear=2025"
            @($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" -or $_ -like "*/2024*" -or $_ -like "*/2025*" }) | Should -BeNullOrEmpty
        }

        It "keeps the tenant-scoped first-data-store fallback with -NoDataStore" {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:dmsMultiTenantEnvFile; NoDataStore = $true; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            @($run.CmsCalls | Where-Object { $_ -like "Add-DataStore*" -or $_ -like "Add-DmsSchoolYearInstances*" }) | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Get-DataStore tenant=tenant-a"
            $run.CmsCalls | Should -Contain "Add-Application ids=77 tenant=tenant-a"
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "Tenant:      tenant-a"
            @($summary | Where-Object { $_ -like "Data store *" }) | Should -BeNullOrEmpty
        }

        It "lists the selected existing school-year data store's route context, with no command or URL, with -NoDataStore" {
            "" | Set-Content -LiteralPath (Join-Path $script:repo.RepoRoot "schoolyear-datastore")
            $schoolYearEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.schoolyear"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $schoolYearEnvFile -Encoding utf8
            Add-Content -LiteralPath $schoolYearEnvFile -Value "ROUTE_QUALIFIER_SEGMENTS=schoolYear"

            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $schoolYearEnvFile; NoDataStore = $true; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            @($run.CmsCalls | Where-Object { $_ -like "Add-DataStore*" -or $_ -like "Add-DmsSchoolYearInstances*" }) | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Add-Application ids=88 tenant="
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "Data store 88 route contexts: schoolYear=2024"
            $summary | Should -Contain "Tenant- or route-qualified smoke runs have not been validated with the smoke console; pass the matching DMS base as -BaseUrl and the token URL as -OAuthUrl."
            @($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" -or $_ -like "*schoolYear=2025*" -or $_ -like "*/2024*" -or $_ -like "DMS base:*" }) | Should -BeNullOrEmpty
        }

        It "lists a selected districtId-qualified data store's context, with no command or URL, with -NoDataStore" {
            "" | Set-Content -LiteralPath (Join-Path $script:repo.RepoRoot "district-datastore")
            $districtEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.district"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $districtEnvFile -Encoding utf8
            Add-Content -LiteralPath $districtEnvFile -Value "ROUTE_QUALIFIER_SEGMENTS=districtId"

            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $districtEnvFile; NoDataStore = $true; AddSmokeTestCredentials = $true }

            $run.Error | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Add-Application ids=66 tenant="
            $summary = Get-StartPublishedSummary -Strings $run.Strings
            $summary | Should -Contain "Data store 66 route contexts: districtId=255901"
            @($summary | Where-Object { $_ -like "*Invoke-NonDestructiveApiTests.ps1*" -or $_ -like "*school year*" -or $_ -like "*/255901*" -or $_ -like "DMS base:*" }) | Should -BeNullOrEmpty
        }

        It "creates no credential and prints no summary without the flag" {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile }

            $run.Error | Should -BeNullOrEmpty
            $run.CmsCalls | Should -Contain "Add-DataStore tenant="
            @($run.CmsCalls | Where-Object { $_ -like "Add-Application*" }) | Should -BeNullOrEmpty
            @($run.Strings | Where-Object { $_ -like "*Smoke test credentials*" -or $_ -like "*SYNTH*" }) | Should -BeNullOrEmpty
        }

        It "rejects a DMS base URL with control characters before creating the credential" {
            $badBaseEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.badbase"
            Get-Content -LiteralPath $script:repo.EnvFile | Where-Object { $_ -notlike "DMS_HTTP_PORTS=*" } | Set-Content -LiteralPath $badBaseEnvFile -Encoding utf8
            Add-Content -LiteralPath $badBaseEnvFile -Value "DMS_HTTP_PORTS=18080$([char]7)"

            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $badBaseEnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeExactly "The DMS base URL for the -AddSmokeTestCredentials summary contains control characters; the value is withheld."
            @($run.CmsCalls | Where-Object { $_ -like "Add-Application*" }) | Should -BeNullOrEmpty
        }

        It "rejects DMS multi-tenancy without a tenant before creating the credential (<Case>)" -ForEach @(
            @{ Case = "env-file tenant absent"; FileLines = @("DMS_MULTI_TENANCY=true"); AmbientTenant = $null }
            # An env-file-only check would accept tenant-a; Compose gives the blank shell value precedence.
            @{ Case = "ambient whitespace over env-file tenant"; FileLines = @("DMS_MULTI_TENANCY=true", "DMS_CONFIGURATION_SERVICE_TENANT=tenant-a"); AmbientTenant = "   " }
        ) {
            $noTenantEnvFile = Join-Path $script:repo.DockerComposeRoot ".env.dms-multitenant-no-tenant"
            Get-Content -LiteralPath $script:repo.EnvFile | Set-Content -LiteralPath $noTenantEnvFile -Encoding utf8
            Add-Content -LiteralPath $noTenantEnvFile -Value $FileLines

            $savedMultiTenancy = [Environment]::GetEnvironmentVariable("DMS_MULTI_TENANCY")
            $savedTenant = [Environment]::GetEnvironmentVariable("DMS_CONFIGURATION_SERVICE_TENANT")
            try {
                Remove-Item -Path Env:DMS_MULTI_TENANCY -ErrorAction SilentlyContinue
                if ($null -eq $AmbientTenant) { Remove-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -Value $AmbientTenant }
                $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $noTenantEnvFile; AddSmokeTestCredentials = $true }
            }
            finally {
                if ($null -eq $savedMultiTenancy) { Remove-Item -Path Env:DMS_MULTI_TENANCY -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_MULTI_TENANCY -Value $savedMultiTenancy }
                if ($null -eq $savedTenant) { Remove-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -ErrorAction SilentlyContinue }
                else { Set-Item -Path Env:DMS_CONFIGURATION_SERVICE_TENANT -Value $savedTenant }
            }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeExactly "-AddSmokeTestCredentials requires DMS_CONFIGURATION_SERVICE_TENANT when DMS_MULTI_TENANCY=true, because DMS then serves only tenant-qualified routes; no smoke test credential was created. Set DMS_CONFIGURATION_SERVICE_TENANT, or set DMS_MULTI_TENANCY=false."
            $run.CmsCalls | Should -Contain "Add-DataStore tenant=" -Because "the run must reach the credential step, or the absence below proves nothing"
            @($run.CmsCalls | Where-Object { $_ -like "Add-Application*" -or $_ -like "Get-DataStore*" }) | Should -BeNullOrEmpty -Because "no smoke application may be created"
            @($run.Strings | Where-Object { $_ -like "*Smoke test credentials*" -or $_ -like "*SYNTH*" -or $_ -like "Creating smoke test credentials*" }) | Should -BeNullOrEmpty
        }

        It "creates no orphan application when data-store registration fails" {
            "" | Set-Content -LiteralPath (Join-Path $script:repo.RepoRoot "fail-datastore")

            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeLike "Failed to create data store(s): *data store rejected*"
            @($run.CmsCalls | Where-Object { $_ -like "Add-Application*" }) | Should -BeNullOrEmpty
        }

        It "creates no credential for an unrelated data store when a malformed -SchoolYearRange registers none (-NoDataStore:<NoDataStore>)" -ForEach @(
            # The range only warns, so the credential guard is what stops the run.
            @{ NoDataStore = $false; RangeWarnings = 1
                Message = "No data store was registered by this run, so -AddSmokeTestCredentials has none to associate the smoke test credential with; no credential was created. Check -SchoolYearRange (format: StartYear-EndYear)." }
            # The parameter check rejects the combination before any registration or the guard.
            @{ NoDataStore = $true; RangeWarnings = 0
                Message = "Parameters -NoDataStore and -SchoolYearRange are mutually exclusive. Use -NoDataStore for manual data store creation, or use -SchoolYearRange to auto-create data stores." }
        ) {
            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile; SchoolYearRange = "2025"; NoDataStore = $NoDataStore; AddSmokeTestCredentials = $true }

            $run.Error | Should -Not -BeNullOrEmpty
            $run.Error.Exception.Message | Should -BeExactly $Message
            @($run.Records | Where-Object { $_ -is [System.Management.Automation.WarningRecord] -and $_.Message -like "Invalid SchoolYearRange format*" }) | Should -HaveCount $RangeWarnings
            @($run.CmsCalls | Where-Object { $_ -like "Add-DataStore*" -or $_ -like "Add-DmsSchoolYearInstances*" }) | Should -BeNullOrEmpty
            @($run.CmsCalls | Where-Object { $_ -like "Get-DataStore*" -or $_ -like "Add-Application*" }) | Should -BeNullOrEmpty -Because "the first-data-store fallback must not run"
            @($run.Strings | Where-Object { $_ -like "*Smoke test credentials*" -or $_ -like "*SYNTH*" -or $_ -like "Creating smoke test credentials*" }) | Should -BeNullOrEmpty
        }

        It "keeps the credential off every non-success stream and out of files the run writes" {
            $before = @{}
            foreach ($file in @(Get-ChildItem -LiteralPath $script:repo.RepoRoot -Recurse -File -Force)) {
                $before[$file.FullName] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            }

            $run = Invoke-StartPublishedCapture -Arguments @{ EnvironmentFile = $script:repo.EnvFile; AddSmokeTestCredentials = $true; Verbose = $true; Debug = $true }

            $run.Error | Should -BeNullOrEmpty
            Get-StartPublishedSummary -Strings $run.Strings | Should -Contain 'Secret:      SYNTH$SECRET-1292'
            $run.Records.Count | Should -BeGreaterThan 0 -Because "the start script's diagnostics must have been captured, or the check proves nothing"
            foreach ($record in $run.Records) {
                $text = $record | Out-String
                $text | Should -Not -Match 'SYNTH-KEY-1292'
                $text | Should -Not -Match ([regex]::Escape('SYNTH$SECRET-1292'))
            }
            $changed = @(
                Get-ChildItem -LiteralPath $script:repo.RepoRoot -Recurse -File -Force |
                    Where-Object { -not $before.ContainsKey($_.FullName) -or $before[$_.FullName] -ne (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
            )
            @($changed | Where-Object { $_.FullName -eq $script:cmsCallLog }).Count | Should -Be 1 -Because "the run's own call log must be among the scanned files, or the scan is vacuous"
            foreach ($file in $changed) {
                Select-String -LiteralPath $file.FullName -SimpleMatch -Pattern 'SYNTH-KEY-1292', 'SYNTH$SECRET-1292' |
                    Should -BeNullOrEmpty -Because "'$($file.FullName)' was written by this run"
            }
        }
    }

    # =========================================================================
    # R6 - Config Service always included (DMS-1153 bootstrap entry-point spec)
    #   Per the spec, every non-teardown bootstrap run starts Config Service,
    #   including keycloak-backed runs. -EnableConfig is retained for backward
    #   compatibility only and is no longer a meaningful opt-out.
    # =========================================================================
    Context "Config Service always included in compose set" {
        It "start-local-dms.ps1 includes local-config.compose.yml for every non-DbOnly compose set" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            # Config Service is unconditional within the full application compose set. The
            # outer databaseOnlyStartup guard keeps the dedicated database diagnostic isolated.
            $startScript | Should -Match '\$files\s*\+=\s*@\("-f",\s*"local-config\.compose\.yml"\)'
            $startScript | Should -Match '(?s)if \(-not \$databaseOnlyStartup\) \{.*?\$files\s*\+=\s*@\("-f",\s*"local-config\.compose\.yml"\)'

            # There must be no feature-switch guard wrapping the local-config.compose.yml inclusion.
            $startScript | Should -Not -Match 'if\s*\([^)]*EnableConfig[^)]*\)[^{]*\{[^}]*local-config\.compose\.yml' -Because "local-config.compose.yml must be included unconditionally, not gated on -EnableConfig"
            $startScript | Should -Not -Match 'if\s*\(\$EnableConfig\s*-or' -Because "the old conditional guard must have been removed"
        }

        It "start-local-dms.ps1 retains -EnableConfig parameter for backward compatibility" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            )
            $params | Should -Contain "EnableConfig" -Because "-EnableConfig must be retained for backward compatibility even though it is no longer a meaningful opt-out"
        }

        It "start-published-dms.ps1 includes published-config.compose.yml when bootstrap mode is active" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-published-dms.ps1"
            ) -Raw

            # The condition is computed once into $cmsIncludedInComposeSet and shared with the
            # CMS-participation gate, so the two cannot drift; assert the inclusion is gated on that
            # single source and that the source's definition still carries $bootstrapMode. Behavioral
            # coverage of each disjunct lives in CmsDatabaseTopology.Tests.ps1, which runs the script
            # and inspects the compose file set it actually builds.
            $startScript | Should -Match '(?s)if \(\$cmsIncludedInComposeSet\)\s*\{[^}]*?\$files \+= @\("-f", "published-config\.compose\.yml"\)' -Because "published bootstrap starts must include the Configuration Service compose file so staged claims mount with DMS ApiSchema"
            $startScript | Should -Match '\$cmsIncludedInComposeSet = [^\r\n]*\$bootstrapMode'
        }

        It "start-published-dms.ps1 keeps non-bootstrap keycloak published-config.compose.yml opt-in behavior" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-published-dms.ps1"
            ) -Raw

            $definitionMatch = [regex]::Match(
                $startScript,
                '\$cmsIncludedInComposeSet = (?<condition>[^\r\n]+)'
            )
            $definitionMatch.Success | Should -BeTrue

            $condition = $definitionMatch.Groups["condition"].Value
            $condition | Should -Be '$EnableConfig -or $InfraOnly -or $IdentityProvider -eq "self-contained" -or $bootstrapMode -or $SeparateConfigDatabase -or $d'
            $condition | Should -Not -Match "keycloak" -Because "non-bootstrap keycloak published starts remain opt-in through -EnableConfig"
        }
    }

    Context "MSSQL datastore engine compose selection and runtime isolation (DMS-1238, DMS-1279)" {
        It "isolates the SQL Server 2025 runtime from legacy SQL Server volumes (DMS-1279)" {
            $mssqlCompose = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "mssql.compose.yml"
            ) -Raw

            $mssqlCompose | Should -Match '(?m)^\s*image:\s*\$\{MSSQL_IMAGE:-mcr\.microsoft\.com/mssql/server:2025-latest\}\s*$'
            $mssqlCompose | Should -Match '(?m)^\s*-\s*dms-mssql-2025:/var/opt/mssql\s*$'
            $mssqlCompose | Should -Not -Match '(?m)^\s*-\s*dms-mssql:/var/opt/mssql\s*$'
            $mssqlCompose | Should -Match '(?m)^  dms-mssql-2025:\s*$'
        }

        It "start-local-dms.ps1 declares a -DatabaseEngine parameter validated to postgresql/mssql" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            )
            $params | Should -Contain "DatabaseEngine"

            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw
            $startScript | Should -Match '\[ValidateSet\("postgresql",\s*"mssql"\)\]'
        }

        It "start-local-dms.ps1 exposes -Rebuild as an alias for -r" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            $startScript | Should -Match '\[Alias\("Rebuild"\)\]\s*\[Switch\]\s*\$r'
        }

        It "start-local-dms.ps1 swaps the database compose file by engine (single db service)" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            # postgresql.compose.yml and mssql.compose.yml both define the "db" service that local-config.compose.yml
            # gates on (depends_on: db: service_healthy), so exactly one of them may join the
            # compose set: SQL Server hosts the whole stack on the mssql path (DMS-1243 CMS
            # SQL Server backend), and no PostgreSQL container runs.
            $startScript | Should -Match '\$databaseComposeFile = if \(\$DatabaseEngine -eq "mssql"\) \{ "mssql\.compose\.yml" \} else \{ "postgresql\.compose\.yml" \}'
            $startScript | Should -Match '\$files\s*=\s*@\(\s*"-f",\s*\$databaseComposeFile'
            $startScript | Should -Not -Match '\$files \+= @\("-f", "mssql\.compose\.yml"\)'
        }

        It "start-local-dms.ps1 passes engine-aware database parameters to every setup-openiddict.ps1 call" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            # On SQL Server the OpenIddict stores live in the CMS database (the shared DMS
            # datastore in shared mode, or the dedicated Configuration Service database in
            # separate mode; created by -InitDb when missing); every invocation must splat the
            # shared engine-aware parameters, tracking the CMS topology seam via
            # CONFIGURATION_SERVICE_DATABASE_NAME rather than always targeting the DMS datastore.
            $startScript | Should -Match 'DbType = "MSSQL"; DbUser = "sa"; DbPort = "ENV:MSSQL_PORT"; DbName = "ENV:CONFIGURATION_SERVICE_DATABASE_NAME"'
            $openiddictCalls = [regex]::Matches($startScript, '(?m)^.*\./setup-openiddict\.ps1 .*$')
            $openiddictCalls.Count | Should -BeGreaterThan 0
            foreach ($call in $openiddictCalls) {
                $call.Value | Should -Match '@identityDbParams'
            }
        }

        It "start-local-dms.ps1 gates Kafka on the PostgreSQL engine (no Debezium CDC on the MSSQL path)" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            $startScript | Should -Match 'if \(\$enableKafkaInfrastructure -and \$DatabaseEngine -eq "postgresql"\)\s*\{[^}]*\$files \+= @\("-f", "kafka\.compose\.yml"\)'
        }

        It "start-local-dms.ps1 permits MSSQL Kafka UI only through the explicit CDC infrastructure path" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            $startScript | Should -Match 'if \(\$EnableKafkaUI -and \(\$DatabaseEngine -eq "postgresql" -or \$CdcKafkaInfrastructure\)\)\s*\{[^}]*up \$upArgs kafka-ui'
            $startScript | Should -Match 'elseif \(\$EnableKafkaUI -and \$DatabaseEngine -eq "mssql"\)\s*\{[^}]*Skipping Kafka UI'
        }

        It "start-local-dms.ps1 composes the MSSQL engine overlay after the data-standard overlay and before reading env values" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            $dataStandardIndex = $startScript.IndexOf('$EnvironmentFile = Resolve-DataStandardEnvironmentFile')
            $engineIndex = $startScript.IndexOf('$EnvironmentFile = Resolve-DatabaseEngineEnvironmentFile')
            $readValuesIndex = $startScript.IndexOf('$envValues = ReadValuesFromEnvFile $EnvironmentFile')

            $dataStandardIndex | Should -BeGreaterThan -1
            $engineIndex | Should -BeGreaterThan $dataStandardIndex
            $readValuesIndex | Should -BeGreaterThan $engineIndex

            $startScript | Should -Match 'Resolve-DatabaseEngineEnvironmentFile -DatabaseEngine \$DatabaseEngine -BaseEnvironmentFile \$EnvironmentFile -DockerComposeRoot \$PSScriptRoot'
        }

        It "start-local-dms.ps1 falls back to shared local-settings env resolution when -EnvironmentFile is omitted" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            ) -Raw

            # A clean checkout has no hand-created .env; the documented teardown
            # (start-local-dms.ps1 -DatabaseEngine mssql -d -v) and other direct invocations
            # must resolve through the shared resolver (which seeds .env from the tracked
            # .env.example) instead of throwing on ./.env.
            $startScript | Should -Match 'Resolve-LocalSettingsEnvironmentFile -Path "" -DockerComposeRoot \$PSScriptRoot'
            $startScript | Should -Not -Match '\$EnvironmentFile = "\./\.env"'
        }
    }

    Context "Bootstrap -DataStandardVersion local surface selection" {
        It "bootstrap entry points declare -DataStandardVersion validated to 5.2/6.1 defaulting to 5.2" {
            foreach ($name in @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1")) {
                $params = Get-DeclaredScriptParameters -Path (
                    Join-Path $script:sourceDockerComposeRoot $name
                )
                $params | Should -Contain "DataStandardVersion"

                $source = Get-Content -LiteralPath (
                    Join-Path $script:sourceDockerComposeRoot $name
                ) -Raw
                $source | Should -Match '\[ValidateSet\("5\.2",\s*"6\.1"\)\]\s*\[string\]\$DataStandardVersion = "5\.2"'
            }
        }

        It "the wrapper declares the same validated 5.2 default (defaults do not cross PSBoundParameters)" {
            $wrapperSource = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-wrapper.psm1"
            ) -Raw

            $wrapperSource | Should -Match '\[ValidateSet\("5\.2",\s*"6\.1"\)\]\s*\[string\]\$DataStandardVersion = "5\.2"'
        }

        It "the wrapper composes the local-bootstrap overlay into the gitignored .derived directory" {
            $wrapperSource = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-wrapper.psm1"
            ) -Raw

            # env-utility must be imported inside the composition block: the wrapper's other
            # env-utility imports live inside helper functions that run AFTER this block.
            $wrapperSource | Should -Match '(?s)Import-Module \(Join-Path \$PSScriptRoot "env-utility\.psm1"\) -Force\s*\$baseEnvFile = Resolve-DataStandardEnvironmentFile'
            $wrapperSource | Should -Match '-DataStandardVersion \$DataStandardVersion'
            $wrapperSource | Should -Match '-OverlayPrefix "\.env\.bootstrap"'
        }

        It "the wrapper gates overlay composition to always-on for start-local-dms.ps1 and explicit-only for start-published-dms.ps1" {
            $wrapperSource = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-wrapper.psm1"
            ) -Raw

            $wrapperSource | Should -Match '\$composeDataStandardOverlay\s*=\s*\(\$StartScriptName\s+-eq\s+"start-local-dms\.ps1"\)\s*-or\s*\r?\n\s*\$PSBoundParameters\.ContainsKey\(''DataStandardVersion''\)'
            $wrapperSource | Should -Match '(?s)if \(\$composeDataStandardOverlay -and -not \$UseEnvironmentFileSchemaSettings\)\s*\{.*?Resolve-DataStandardEnvironmentFile'
        }

        It "the wrapper never forwards -DataStandardVersion to a start script" {
            # The start scripts' own -DataStandardVersion composes the SHARED .env.ds<NN> overlays
            # (E2E/SDK surfaces including Sample/Homograph); forwarding it would re-compose that
            # surface over the local-bootstrap derived env. The start phases must receive the
            # derived file via -EnvironmentFile only.
            $wrapperSource = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-wrapper.psm1"
            ) -Raw

            $wrapperSource | Should -Not -Match '(startArgs|healthWaitArgs|dmsStartArgs)\.DataStandardVersion'
            $wrapperSource | Should -Not -Match '(startArgs|healthWaitArgs|dmsStartArgs)\["DataStandardVersion"\]'
        }

        It "local-bootstrap overlays carry the minimal surfaces: DS 5.2 core+TPDM, DS 6.1 core only" {
            $ds52Overlay = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot ".env.bootstrap.ds52"
            ) -Raw
            $ds61Overlay = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot ".env.bootstrap.ds61"
            ) -Raw

            $ds52Names = @([regex]::Matches($ds52Overlay, '"name":"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
            $ds52Names | Should -Be @("EdFi.DataStandard52.ApiSchema", "EdFi.DataStandard52.TPDM.ApiSchema")

            $ds61Names = @([regex]::Matches($ds61Overlay, '"name":"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
            $ds61Names | Should -Be @("EdFi.DataStandard61.ApiSchema")

            $ds52Overlay | Should -Match '(?m)^CONFIGURATION_SERVICE_DATA_STANDARD_VERSION=5\.2$'
            $ds61Overlay | Should -Match '(?m)^CONFIGURATION_SERVICE_DATA_STANDARD_VERSION=6\.1$'

            # Single-line SCHEMA_PACKAGES keeps overlay composition trivial (base multi-line block
            # is removed wholesale before the overlay is appended).
            $ds52SchemaLines = @($ds52Overlay -split "`n" | Where-Object { $_ -match "^SCHEMA_PACKAGES=" })
            $ds52SchemaLines.Count | Should -Be 1
            $ds52SchemaLines[0] | Should -Match "\]'\s*$"
            $ds61SchemaLines = @($ds61Overlay -split "`n" | Where-Object { $_ -match "^SCHEMA_PACKAGES=" })
            $ds61SchemaLines.Count | Should -Be 1
            $ds61SchemaLines[0] | Should -Match "\]'\s*$"
        }
    }

    Context "Bootstrap -DataStandardVersion overlay composition gating per entry point" {
        BeforeAll {
            Import-Module (Join-Path $script:sourceDockerComposeRoot "env-utility.psm1") -Force

            # Builds an isolated repo carrying only the named wrapper entry script, its shared
            # wrapper module, and the composition prerequisites (env-utility + bootstrap overlays).
            # The stubbed start script copies whatever -EnvironmentFile the wrapper forwards to it
            # so the test can inspect the effective env file's composed (or uncomposed) contents.
            # No configure/provision/prepare siblings are staged, so the wrapper's isolated-fixture
            # degrade path returns immediately after this single start invocation (mirrors the
            # BootstrapSeedDelivery.Tests.ps1 published-wrapper fixtures).
            function script:New-CompositionProbeRepo {
                param(
                    [Parameter(Mandatory)]
                    [ValidateSet("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1")]
                    [string]$WrapperEntryScriptName,

                    [Parameter(Mandatory)]
                    [string]$BaseSchemaPackagesValue
                )

                $repoRoot = New-TestDirectory
                $dockerComposeRoot = Join-Path $repoRoot "eng/docker-compose"
                New-Item -ItemType Directory -Path $dockerComposeRoot -Force | Out-Null

                foreach ($fileName in @(
                    "bootstrap-wrapper.psm1",
                    $WrapperEntryScriptName,
                    "env-utility.psm1",
                    # env-utility.psm1 imports this at module load, so any isolated copy needs it too.
                    "database-safety.psm1",
                    ".env.bootstrap.ds52",
                    ".env.bootstrap.ds61"
                )) {
                    Copy-DockerComposeFile -FileName $fileName -Destination $dockerComposeRoot
                }

                $envFile = Join-Path $dockerComposeRoot ".env.example"
                @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
SCHEMA_PACKAGES='$BaseSchemaPackagesValue'
"@ | Set-Content -LiteralPath $envFile -Encoding utf8

                $capturedEnvPath = Join-Path $repoRoot "captured.env"
                $startScriptName = $WrapperEntryScriptName -replace '^bootstrap-', 'start-'
                @"
param(
    [string] `$EnvironmentFile,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Copy-Item -LiteralPath `$EnvironmentFile -Destination '$capturedEnvPath' -Force
"@ | Set-Content -LiteralPath (Join-Path $dockerComposeRoot $startScriptName) -Encoding utf8

                return [pscustomobject]@{
                    RepoRoot        = $repoRoot
                    WrapperScript   = Join-Path $dockerComposeRoot $WrapperEntryScriptName
                    CapturedEnvPath = $capturedEnvPath
                }
            }
        }

        AfterEach {
            if ($null -ne $script:compositionProbeRepo -and (Test-Path -LiteralPath $script:compositionProbeRepo.RepoRoot)) {
                Remove-Item -LiteralPath $script:compositionProbeRepo.RepoRoot -Recurse -Force
            }
            $script:compositionProbeRepo = $null
        }

        # ModuleOwnershipProbe: the whole-file ownership children run exactly this test, because
        # it provably exercises the staged-import lifecycle - New-CompositionProbeRepo creates a
        # recorded workspace, stages env-utility.psm1/database-safety.psm1/bootstrap-wrapper.psm1
        # into it, and executing the staged wrapper imports those modules FROM the staged path.
        It "bootstrap-local-dms.ps1 composes the overlay by default, overriding a custom base SCHEMA_PACKAGES" -Tag "ModuleOwnershipProbe" {
            $script:compositionProbeRepo = New-CompositionProbeRepo `
                -WrapperEntryScriptName "bootstrap-local-dms.ps1" `
                -BaseSchemaPackagesValue '[{"name":"Custom.Base.Package","version":"9.9.9"}]'

            & $script:compositionProbeRepo.WrapperScript

            $capturedValues = ReadValuesFromEnvFile $script:compositionProbeRepo.CapturedEnvPath
            $capturedValues["CONFIGURATION_SERVICE_DATA_STANDARD_VERSION"] | Should -Be "5.2"
            $capturedValues["SCHEMA_PACKAGES"] | Should -BeLike "*EdFi.DataStandard52.ApiSchema*"
            $capturedValues["SCHEMA_PACKAGES"] | Should -Not -BeLike "*Custom.Base.Package*" -Because "the local entry point always composes the default overlay over a custom base SCHEMA_PACKAGES"
        }

        It "bootstrap-published-dms.ps1 composes the overlay when -DataStandardVersion is explicitly supplied" {
            $script:compositionProbeRepo = New-CompositionProbeRepo `
                -WrapperEntryScriptName "bootstrap-published-dms.ps1" `
                -BaseSchemaPackagesValue '[{"name":"Custom.Base.Package","version":"9.9.9"}]'

            & $script:compositionProbeRepo.WrapperScript -DataStandardVersion "6.1"

            $capturedValues = ReadValuesFromEnvFile $script:compositionProbeRepo.CapturedEnvPath
            $capturedValues["CONFIGURATION_SERVICE_DATA_STANDARD_VERSION"] | Should -Be "6.1"
            $capturedValues["SCHEMA_PACKAGES"] | Should -BeLike "*EdFi.DataStandard61.ApiSchema*"
            $capturedValues["SCHEMA_PACKAGES"] | Should -Not -BeLike "*Custom.Base.Package*" -Because "an explicit -DataStandardVersion composes the overlay even on the published entry point"
        }

        It "bootstrap-published-dms.ps1 does not compose the overlay and leaves a custom base SCHEMA_PACKAGES untouched when -DataStandardVersion is omitted" {
            $script:compositionProbeRepo = New-CompositionProbeRepo `
                -WrapperEntryScriptName "bootstrap-published-dms.ps1" `
                -BaseSchemaPackagesValue '[{"name":"Custom.Base.Package","version":"9.9.9"}]'

            & $script:compositionProbeRepo.WrapperScript

            $capturedValues = ReadValuesFromEnvFile $script:compositionProbeRepo.CapturedEnvPath
            $capturedValues.ContainsKey("CONFIGURATION_SERVICE_DATA_STANDARD_VERSION") | Should -BeFalse -Because "no overlay was composed, so no overlay-only key was introduced"
            $capturedValues["SCHEMA_PACKAGES"] | Should -BeLike "*Custom.Base.Package*" -Because "omitting -DataStandardVersion on the published entry point must leave the base env file's own SCHEMA_PACKAGES driving the run"
        }
    }

    Context "MSSQL engine overlay composition via the wrapper (DMS-1238)" {
        BeforeAll {
            Import-Module (Join-Path $script:sourceDockerComposeRoot "env-utility.psm1") -Force

            # Same isolated-fixture shape as the -DataStandardVersion composition probe above: a
            # stubbed start-local-dms.ps1 copies whatever -EnvironmentFile the wrapper forwards to
            # it so the test can inspect the effective (composed) env file's contents.
            function script:New-EngineOverlayProbeRepo {
                $repoRoot = New-TestDirectory
                $dockerComposeRoot = Join-Path $repoRoot "eng/docker-compose"
                New-Item -ItemType Directory -Path $dockerComposeRoot -Force | Out-Null

                foreach ($fileName in @(
                    "bootstrap-wrapper.psm1",
                    "bootstrap-local-dms.ps1",
                    "env-utility.psm1",
                    # env-utility.psm1 imports this at module load, so any isolated copy needs it too.
                    "database-safety.psm1",
                    ".env.bootstrap.ds52",
                    ".env.bootstrap.ds61",
                    ".env.mssql"
                )) {
                    Copy-DockerComposeFile -FileName $fileName -Destination $dockerComposeRoot
                }

                $envFile = Join-Path $dockerComposeRoot ".env.example"
                @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
DMS_DATASTORE=postgresql
SCHEMA_PACKAGES='[{"version":"1.0.335","name":"EdFi.DataStandard52.ApiSchema"},{"version":"1.0.335","name":"EdFi.DataStandard52.TPDM.ApiSchema"}]'
"@ | Set-Content -LiteralPath $envFile -Encoding utf8

                $capturedEnvPath = Join-Path $repoRoot "captured.env"
                @"
param(
    [string] `$EnvironmentFile,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Copy-Item -LiteralPath `$EnvironmentFile -Destination '$capturedEnvPath' -Force
"@ | Set-Content -LiteralPath (Join-Path $dockerComposeRoot "start-local-dms.ps1") -Encoding utf8

                return [pscustomobject]@{
                    RepoRoot        = $repoRoot
                    WrapperScript   = Join-Path $dockerComposeRoot "bootstrap-local-dms.ps1"
                    CapturedEnvPath = $capturedEnvPath
                }
            }
        }

        AfterEach {
            if ($null -ne $script:engineOverlayProbeRepo -and (Test-Path -LiteralPath $script:engineOverlayProbeRepo.RepoRoot)) {
                Remove-Item -LiteralPath $script:engineOverlayProbeRepo.RepoRoot -Recurse -Force
            }
            $script:engineOverlayProbeRepo = $null
        }

        It "bootstrap-local-dms.ps1 -DatabaseEngine mssql composes DMS_DATASTORE=mssql and the SQL Server admin connection string onto the effective env" {
            $script:engineOverlayProbeRepo = New-EngineOverlayProbeRepo

            & $script:engineOverlayProbeRepo.WrapperScript -DatabaseEngine mssql

            $capturedValues = ReadValuesFromEnvFile $script:engineOverlayProbeRepo.CapturedEnvPath
            $capturedValues["DMS_DATASTORE"] | Should -Be "mssql"
            $capturedValues["DATABASE_CONNECTION_STRING_ADMIN"] | Should -Match "^Server=dms-mssql;"
            $capturedValues["MSSQL_SA_PASSWORD"] | Should -Not -BeNullOrEmpty

            # The data-standard overlay (always composed for the local entry point) must still take
            # effect: the two overlays touch disjoint keys and must not clobber one another.
            $capturedValues["CONFIGURATION_SERVICE_DATA_STANDARD_VERSION"] | Should -Be "5.2"
            $capturedValues["SCHEMA_PACKAGES"] | Should -BeLike "*EdFi.DataStandard52.ApiSchema*"
        }

        It "bootstrap-local-dms.ps1 without -DatabaseEngine (postgresql default) composes nothing new" {
            $script:engineOverlayProbeRepo = New-EngineOverlayProbeRepo

            & $script:engineOverlayProbeRepo.WrapperScript

            $capturedValues = ReadValuesFromEnvFile $script:engineOverlayProbeRepo.CapturedEnvPath
            $capturedValues["DMS_DATASTORE"] | Should -Be "postgresql"
            $capturedValues.ContainsKey("MSSQL_SA_PASSWORD") | Should -BeFalse -Because "the postgresql engine (default) must not introduce any MSSQL-only keys"
            $capturedValues.ContainsKey("DATABASE_CONNECTION_STRING") | Should -BeFalse
        }
    }

    Context "Published InfraOnly claims-ready gate" {
        It "start-published-dms.ps1 imports and runs the claims-ready gate after CMS auth metadata setup" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-published-dms.ps1"
            ) -Raw

            $startScript | Should -Match 'Import-Module \(Join-Path \$PSScriptRoot "bootstrap-claims-gate\.psm1"\) -Force'

            $infraStart = $startScript.IndexOf('if ($InfraOnly) {')
            $infraStart | Should -BeGreaterThan -1
            $infraComplete = $startScript.IndexOf(
                'Write-Output "Infrastructure phase complete. DMS service was not started."',
                $infraStart
            )
            $infraComplete | Should -BeGreaterThan $infraStart
            $infraBlock = $startScript.Substring($infraStart, $infraComplete - $infraStart)

            $healthIndex = $infraBlock.IndexOf('Write-Output "Configuration Service is healthy."')
            $authMetadataClientIndex = $infraBlock.IndexOf('CMSAuthMetadataReadOnlyAccess')
            $gateIndex = $infraBlock.IndexOf('Test-CmsClaimsReady')

            $healthIndex | Should -BeGreaterThan -1
            $authMetadataClientIndex | Should -BeGreaterThan -1
            $gateIndex | Should -BeGreaterThan $healthIndex
            $gateIndex | Should -BeGreaterThan $authMetadataClientIndex

            $infraBlock | Should -Match 'if \(\$bootstrapManifestPresent\)\s*\{[\s\S]*?Test-CmsClaimsReady'
            $infraBlock | Should -Match '-EnvironmentFile \$EnvironmentFile'
            $infraBlock | Should -Match '-IdentityProvider \$IdentityProvider'
        }

        It "start-published-dms.ps1 skips the claims-ready gate with an informational message on no-manifest InfraOnly runs" {
            $startScript = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "start-published-dms.ps1"
            ) -Raw

            $infraStart = $startScript.IndexOf('if ($InfraOnly) {')
            $infraComplete = $startScript.IndexOf(
                'Write-Output "Infrastructure phase complete. DMS service was not started."',
                $infraStart
            )
            $infraBlock = $startScript.Substring($infraStart, $infraComplete - $infraStart)

            $infraBlock | Should -Match 'else\s*\{[\s\S]*?Write-Information "Claims gate: no bootstrap manifest present; skipping claims-ready check on no-bootstrap run\." -InformationAction Continue'
        }
    }

    # =========================================================================
    # DMS-1272 - bootstrap-local-dms.ps1 teardown delegation
    #   The turnkey entry point stops the stack (-d) and optionally deletes
    #   volumes + removes the .bootstrap workspace (-d -v) by delegating to
    #   start-local-dms.ps1, short-circuiting before any staging/configure/
    #   provision/DMS/seed orchestration. start-local-dms.ps1 still owns
    #   -d/-v/-RemoveBootstrap; the published wrapper gains no teardown flags
    #   (local-only).
    # =========================================================================
    Context "bootstrap-local-dms.ps1 teardown parameter surface (DMS-1272)" {
        It "bootstrap-local-dms.ps1 declares -d and -v" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-local-dms.ps1"
            )
            $params | Should -Contain "d"
            $params | Should -Contain "v"
        }

        It "bootstrap-published-dms.ps1 declares -d and -v for governed deployment teardown" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-published-dms.ps1"
            )
            $params | Should -Contain "d"
            $params | Should -Contain "v"
        }

        It "start-local-dms.ps1 still owns -d, -v, and -RemoveBootstrap" {
            $params = Get-DeclaredScriptParameters -Path (
                Join-Path $script:sourceDockerComposeRoot "start-local-dms.ps1"
            )
            $params | Should -Contain "d"
            $params | Should -Contain "v"
            $params | Should -Contain "RemoveBootstrap"
        }
    }

    Context "bootstrap-local-dms.ps1 teardown delegation call-graph (DMS-1272)" {
        It "-d delegates to start-local-dms.ps1 -d and runs no staging/configure/provision/seed phase" {
            $delegation = Invoke-TeardownDelegation -CallLogName "call-log-teardown-d.txt"

            $delegation | Should -Match "d=True"
            $delegation | Should -Match "v=False"
            $delegation | Should -Match "RemoveBootstrap=False" -Because "-d alone must not remove the .bootstrap workspace"
        }

        It "-d -v delegates to start-local-dms.ps1 with -v and -RemoveBootstrap, running no other phase" {
            $delegation = Invoke-TeardownDelegation -CallLogName "call-log-teardown-dv.txt" -v

            $delegation | Should -Match "d=True"
            $delegation | Should -Match "v=True"
            $delegation | Should -Match "RemoveBootstrap=True" -Because "-d -v must remove the .bootstrap workspace via delegation"
        }

        It "-d propagates the failure when the start-local-dms.ps1 teardown delegation throws" {
            $callLog = Join-Path $script:repo.RepoRoot "call-log-teardown-exit.txt"
            New-RecordingTeardownStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog `
                -FailureMessage "Failed to shut down Docker environment. Exit code 3" | Out-Null

            {
                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -d
            } | Should -Throw "*Failed to shut down Docker environment. Exit code 3*"

            # The delegation must have run and recorded before it threw.
            (@(Get-Content -LiteralPath $callLog))[0] | Should -Match "^teardown "
        }

        It "-d forwards the teardown-relevant compose-shape options to start-local-dms.ps1" {
            $callLog = Join-Path $script:repo.RepoRoot "call-log-teardown-forward.txt"
            New-RecordingTeardownStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -IdentityProvider self-contained `
                -EnableKafkaUI `
                -EnableSwaggerUI `
                -DatabaseEngine mssql `
                -d

            $log = @(Get-Content -LiteralPath $callLog)

            $log.Count | Should -Be 1
            $log[0] | Should -Match "IdentityProvider=self-contained"
            $log[0] | Should -Match "EnableKafkaUI=True"
            $log[0] | Should -Match "EnableSwaggerUI=True"
            $log[0] | Should -Match "DatabaseEngine=mssql"
            $log[0] | Should -Match ([regex]::Escape("EnvironmentFile=$($script:repo.EnvFile)"))
        }

        It "-d forwards only the compose-shape whitelist; every other declared option stays behind" {
            # Guards the teardown forwarding whitelist. Options that do not change the compose-file set
            # must never reach the delegation; the stub records anything outside the whitelist in Rest=,
            # so an accidental addition to the forwarding loop surfaces here instead of passing silently.
            $forwarded = @('EnvironmentFile', 'IdentityProvider', 'EnableKafkaUI', 'EnableSwaggerUI', 'DatabaseEngine')
            $excluded = @(
                'LoadSeedData', 'SeedTemplate', 'SeedDataPath', 'AdditionalNamespacePrefix',
                'SchoolYearRange', 'DataStandardVersion', 'InfraOnly', 'DmsBaseUrl',
                'EnableConfig', 'AddExtensionSecurityMetadata', 'NoDataStore', 'AddSmokeTestCredentials', 'Rebuild',
                # -SeparateConfigDatabase changes which database CMS targets, never which compose
                # files a teardown must cover: local-config.compose.yml is unconditional in
                # start-local-dms.ps1's compose set. So it is excluded, like the other
                # non-compose-shaping options.
                'SeparateConfigDatabase', 'DataStoreDatabaseName',
                # The restore image build never shapes the compose-file set either.
                'RestoreImageBuild'
            )
            $rejectedCdc = @('EnableKafkaCdc', 'CdcSettingsPath', 'CdcBindingStatePath')
            # -d with a restore input is refused outright (see "teardown combined with restore inputs").
            $rejectedRestore = @('RestoreTemplate', 'PackageDirectory')

            # Completeness guard: every parameter the entry script declares must be classified here
            # as a teardown switch, forwarded, or excluded (and bound below), so a new parameter
            # fails this assertion and forces an explicit forwarding decision.
            $declared = Get-DeclaredScriptParameters -Path $script:repo.WrapperScript
            ($declared | Sort-Object) | Should -Be ((@('d', 'v') + $forwarded + $excluded + $rejectedCdc + $rejectedRestore) | Sort-Object)

            # Binds every excluded parameter (the teardown short-circuit returns before the wrapper's
            # option-validation rules run, so all of them can be bound in one invocation); an unbound
            # option would slip through the forwarding loop's ContainsKey gate unnoticed.
            $callLog = Join-Path $script:repo.RepoRoot "call-log-teardown-no-overforward.txt"
            New-RecordingTeardownStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript `
                -EnvironmentFile $script:repo.EnvFile `
                -LoadSeedData `
                -SeedTemplate Minimal `
                -SeedDataPath (Join-Path $script:repo.RepoRoot "seed-data") `
                -AdditionalNamespacePrefix "uri://example.org" `
                -SchoolYearRange "2025-2026" `
                -DataStandardVersion 6.1 `
                -InfraOnly `
                -DmsBaseUrl "http://localhost:5198" `
                -EnableConfig `
                -AddExtensionSecurityMetadata `
                -NoDataStore `
                -AddSmokeTestCredentials `
                -Rebuild `
                -SeparateConfigDatabase `
                -DataStoreDatabaseName ignored_by_teardown `
                -RestoreImageBuild { throw "teardown must not run the restore image build" } `
                -d

            $log = @(Get-Content -LiteralPath $callLog)

            $log.Count | Should -Be 1
            $log[0] | Should -Match 'Rest=$' -Because "no argument outside the compose-shape whitelist may reach start-local-dms.ps1 teardown"
        }
    }

    Context "bootstrap-local-dms.ps1 teardown fail-fast validation (DMS-1272)" {
        It "-v without -d is rejected before any phase or delegation runs" {
            $callLog = Join-Path $script:repo.RepoRoot "call-log-teardown-v-only.txt"
            New-RecordingPrepareScripts -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog
            New-RecordingTeardownStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            {
                & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -v
            } | Should -Throw "*-v requires -d*"

            Test-Path -LiteralPath $callLog | Should -BeFalse -Because "no phase or teardown delegation may run when -v is supplied without -d"
        }
    }

    Context "teardown combined with restore inputs (DMS-1271)" {
        It "<Entry> <Label> is refused before teardown or retained-CDC lifecycle dispatch" -ForEach @(
            foreach ($entry in @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1")) {
                @{ Entry = $entry; Label = "-d -RestoreTemplate"; Arguments = @{ d = $true; RestoreTemplate = "Minimal" } }
                @{ Entry = $entry; Label = "-d -PackageDirectory"; Arguments = @{ d = $true; PackageDirectory = "packages" } }
                @{ Entry = $entry; Label = "-d -v -RestoreTemplate -PackageDirectory"; Arguments = @{ d = $true; v = $true; RestoreTemplate = "Populated"; PackageDirectory = "packages" } }
            }
        ) {
            $entryScript = Join-Path $script:repo.DockerComposeRoot $Entry
            $project = if ($Entry -eq "bootstrap-local-dms.ps1") { "dms-local" } else { "dms-published" }
            $callLog = Join-Path $script:repo.RepoRoot "call-log-teardown-restore.txt"

            # Every destructive path records instead of acting: the start script's teardown and the
            # retained-CDC lifecycle that a recorded deployment would otherwise dispatch to.
            @"
param([Parameter(ValueFromRemainingArguments = `$true)] `$Rest)
Add-Content -LiteralPath '$callLog' -Value "teardown `$Rest"
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot ($Entry -replace "^bootstrap-", "start-")) -Encoding utf8
            @"
function Invoke-CdcDeploymentLifecycle { param(`$Project, `$StartScript, `$Parameters) Add-Content -LiteralPath '$callLog' -Value "cdc-lifecycle `$Project" }
Export-ModuleMember -Function Invoke-CdcDeploymentLifecycle
"@ | Set-Content -LiteralPath (Join-Path $script:repo.DockerComposeRoot "cdc-lifecycle.psm1") -Encoding utf8
            $deploymentRoot = Join-Path $script:repo.DockerComposeRoot ".cdc-deployments"
            New-Item -ItemType Directory -Path $deploymentRoot -Force | Out-Null

            $arguments = @{ EnvironmentFile = $script:repo.EnvFile } + $Arguments
            if ($arguments.ContainsKey("PackageDirectory")) {
                $arguments.PackageDirectory = Join-Path $script:repo.RepoRoot $arguments.PackageDirectory
            }

            # Without a retained deployment the plain teardown branch would run.
            { & $entryScript @arguments } | Should -Throw "*-d cannot be combined with -RestoreTemplate or -PackageDirectory*"
            Test-Path -LiteralPath $callLog | Should -BeFalse -Because "no teardown may run for a combined teardown and restore request"

            # With a retained deployment the CDC lifecycle dispatch would run.
            Set-Content -LiteralPath (Join-Path $deploymentRoot "$project.json") -Value "{}"
            { & $entryScript @arguments } | Should -Throw "*-d cannot be combined with -RestoreTemplate or -PackageDirectory*"
            Test-Path -LiteralPath $callLog | Should -BeFalse -Because "no retained-CDC lifecycle may be dispatched for a combined teardown and restore request"
        }
    }

    Context "bootstrap-local-dms.ps1 explicit -Switch:`$false teardown binding (DMS-1272)" {
        It "-d:`$false takes the start path and does not reach the wrapper as an undeclared parameter" {
            # An explicit -d:$false / -v:$false binds the switch into $PSBoundParameters without tripping
            # the teardown short-circuit, so the start path is reached with the switches still bound. The
            # entry script must strip both before splatting to Invoke-BootstrapWrapper, which declares
            # neither; an unstripped -d/-v would crash the wrapper on parameter binding before any phase.
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
            $callLog = Join-Path $script:repo.RepoRoot "call-log-d-false.txt"
            New-RecordingStartScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingConfigureScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingProvisionScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null
            New-RecordingSeedScript -Directory $script:repo.DockerComposeRoot -CallLogPath $callLog | Out-Null

            & $script:repo.WrapperScript -EnvironmentFile $script:repo.EnvFile -InfraOnly -d:$false -v:$false

            $log = @(Get-Content -LiteralPath $callLog)

            # The start path ran (configure + provision), proving -d:$false did not short-circuit to
            # teardown and that -d/-v were stripped before the wrapper splat (an unstripped -d throws
            # on binding, leaving the log empty).
            $log | Should -Contain "configure smoke=False"
            $log | Should -Contain "provision"
        }
    }

    # =========================================================================
    # DMS-1272 - start-script teardown failure handling
    #   A failed `docker compose down` must throw before any .bootstrap
    #   workspace removal: a failed down can leave services running against the
    #   bind-mounted schema and claims, and a silent exit reads as success to
    #   direct/CI teardown consumers and to the bootstrap wrapper, which relies
    #   on the thrown error propagating. These tests run the REAL start scripts
    #   against a stubbed docker.
    # =========================================================================
    Context "start-script teardown failure handling (DMS-1272)" {
        BeforeEach {
            foreach ($fileName in @(
                "start-local-dms.ps1",
                "start-published-dms.ps1",
                "bootstrap-manifest.psm1",
                "bootstrap-claims-gate.psm1"
            )) {
                Copy-DockerComposeFile -FileName $fileName -Destination $script:repo.DockerComposeRoot
            }
            New-BootstrapManifestFile -DockerComposeRoot $script:repo.DockerComposeRoot | Out-Null
        }

        It "start-local-dms.ps1 throws and preserves the workspace when compose down fails" {
            $dockerLog = Join-Path $script:repo.RepoRoot "docker-log-local-fail.txt"

            $result = Invoke-RealStartScriptTeardown -StartScriptName "start-local-dms.ps1" -DockerLogPath $dockerLog -DockerExitCode 7

            $log = @(Get-Content -LiteralPath $dockerLog)
            $log | Should -HaveCount 1 -Because "teardown must issue exactly one docker compose invocation"
            $log[0] | Should -Match '-p dms-local down --remove-orphans -v$'
            Test-Path -LiteralPath $script:repo.BootstrapRoot | Should -BeTrue -Because "a failed down can leave services running against the bind-mounted workspace"
            $result.Error | Should -Not -BeNullOrEmpty -Because "a failed down must fail loudly for direct/CI teardown consumers"
            $result.Error.Exception.Message | Should -Match 'Failed to shut down Docker environment\. Exit code 7'
        }

        It "start-local-dms.ps1 still removes the workspace when compose down succeeds" {
            $dockerLog = Join-Path $script:repo.RepoRoot "docker-log-local-ok.txt"

            $result = Invoke-RealStartScriptTeardown -StartScriptName "start-local-dms.ps1" -DockerLogPath $dockerLog -DockerExitCode 0

            @(Get-Content -LiteralPath $dockerLog)[0] | Should -Match '-p dms-local down --remove-orphans -v$'
            Test-Path -LiteralPath $script:repo.BootstrapRoot | Should -BeFalse -Because "a clean -d -v -RemoveBootstrap teardown must remove the workspace"
            $result.Error | Should -BeNullOrEmpty
        }

        It "start-local-dms.ps1 throws on a plain -d stop when compose down fails" {
            # Pins the throw on the volume-less branch too: the bootstrap wrapper's -d delegation
            # has no exit-code check of its own, so it relies on this error to propagate.
            $dockerLog = Join-Path $script:repo.RepoRoot "docker-log-local-stop-fail.txt"

            $result = Invoke-RealStartScriptTeardown -StartScriptName "start-local-dms.ps1" -DockerLogPath $dockerLog -DockerExitCode 7 -StopOnly

            @(Get-Content -LiteralPath $dockerLog)[0] | Should -Match '-p dms-local down --remove-orphans$'
            $result.Error | Should -Not -BeNullOrEmpty -Because "a failed down must fail loudly for direct/CI teardown consumers"
            $result.Error.Exception.Message | Should -Match 'Failed to shut down Docker environment\. Exit code 7'
        }

        It "start-published-dms.ps1 throws and preserves the workspace when compose down fails" {
            $dockerLog = Join-Path $script:repo.RepoRoot "docker-log-published-fail.txt"

            $result = Invoke-RealStartScriptTeardown -StartScriptName "start-published-dms.ps1" -DockerLogPath $dockerLog -DockerExitCode 7

            $log = @(Get-Content -LiteralPath $dockerLog)
            $log | Should -HaveCount 1 -Because "teardown must issue exactly one docker compose invocation"
            $log[0] | Should -Match '-p dms-published down --remove-orphans -v$'
            Test-Path -LiteralPath $script:repo.BootstrapRoot | Should -BeTrue -Because "a failed down can leave services running against the bind-mounted workspace"
            $result.Error | Should -Not -BeNullOrEmpty -Because "a failed down must fail loudly for direct/CI teardown consumers"
            $result.Error.Exception.Message | Should -Match 'Failed to shut down Docker environment\. Exit code 7'
        }

        It "start-published-dms.ps1 still removes the workspace when compose down succeeds" {
            $dockerLog = Join-Path $script:repo.RepoRoot "docker-log-published-ok.txt"

            $result = Invoke-RealStartScriptTeardown -StartScriptName "start-published-dms.ps1" -DockerLogPath $dockerLog -DockerExitCode 0

            @(Get-Content -LiteralPath $dockerLog)[0] | Should -Match '-p dms-published down --remove-orphans -v$'
            Test-Path -LiteralPath $script:repo.BootstrapRoot | Should -BeFalse -Because "a clean -d -v -RemoveBootstrap teardown must remove the workspace"
            $result.Error | Should -BeNullOrEmpty
        }
    }

    # =========================================================================
    # DMS-1238 - -DatabaseEngine parameter surface and unconditional forwarding across both
    # start scripts. mssql.compose.yml is no longer a local-only tier: both bootstrap entry points
    # accept -DatabaseEngine, and the wrapper forwards it to whichever start script it targets
    # without gating on StartScriptName.
    # =========================================================================
    Context "Bootstrap -DatabaseEngine parameter surface and forwarding across both start scripts (DMS-1238)" {
        BeforeAll {
            # Isolated fixture proving forwarding directly: a stub start script declares its own
            # -DatabaseEngine parameter and records the bound value, so the assertion does not
            # depend on inspecting the wrapper's own source. Mirrors New-EngineOverlayProbeRepo's
            # shape (env-utility + bootstrap overlays are unused here but keep the fixture valid
            # for either wrapper entry script without a second variant).
            function script:New-DatabaseEngineForwardingProbeRepo {
                param(
                    [Parameter(Mandatory)]
                    [ValidateSet("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1")]
                    [string]$WrapperEntryScriptName
                )

                $repoRoot = New-TestDirectory
                $dockerComposeRoot = Join-Path $repoRoot "eng/docker-compose"
                New-Item -ItemType Directory -Path $dockerComposeRoot -Force | Out-Null

                foreach ($fileName in @(
                    "bootstrap-wrapper.psm1",
                    $WrapperEntryScriptName,
                    "env-utility.psm1",
                    # env-utility.psm1 imports this at module load, so any isolated copy needs it too.
                    "database-safety.psm1",
                    ".env.bootstrap.ds52",
                    ".env.bootstrap.ds61",
                    ".env.mssql"
                )) {
                    Copy-DockerComposeFile -FileName $fileName -Destination $dockerComposeRoot
                }

                $envFile = Join-Path $dockerComposeRoot ".env.example"
                @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
"@ | Set-Content -LiteralPath $envFile -Encoding utf8

                $callLog = Join-Path $repoRoot "call-log.txt"
                $startScriptName = $WrapperEntryScriptName -replace '^bootstrap-', 'start-'
                @"
param(
    [string] `$EnvironmentFile,
    [string] `$DatabaseEngine,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$callLog' -Value "start DatabaseEngine=`$DatabaseEngine"
"@ | Set-Content -LiteralPath (Join-Path $dockerComposeRoot $startScriptName) -Encoding utf8

                return [pscustomobject]@{
                    RepoRoot      = $repoRoot
                    WrapperScript = Join-Path $dockerComposeRoot $WrapperEntryScriptName
                    CallLog       = $callLog
                }
            }
        }

        AfterEach {
            if ($null -ne $script:databaseEngineForwardingRepo -and (Test-Path -LiteralPath $script:databaseEngineForwardingRepo.RepoRoot)) {
                Remove-Item -LiteralPath $script:databaseEngineForwardingRepo.RepoRoot -Recurse -Force
            }
            $script:databaseEngineForwardingRepo = $null
        }

        It "bootstrap-local-dms.ps1 and bootstrap-published-dms.ps1 both declare -DatabaseEngine validated to postgresql/mssql defaulting to postgresql" {
            foreach ($name in @("bootstrap-local-dms.ps1", "bootstrap-published-dms.ps1")) {
                $params = Get-DeclaredScriptParameters -Path (
                    Join-Path $script:sourceDockerComposeRoot $name
                )
                $params | Should -Contain "DatabaseEngine"

                $source = Get-Content -LiteralPath (
                    Join-Path $script:sourceDockerComposeRoot $name
                ) -Raw
                $source | Should -Match '\[ValidateSet\("postgresql",\s*"mssql"\)\]\s*\[string\]\$DatabaseEngine = "postgresql"'
            }
        }

        It "the wrapper forwards -DatabaseEngine to the start, health-wait, and DMS-start phases unconditionally, regardless of StartScriptName" {
            $wrapperSource = Get-Content -LiteralPath (
                Join-Path $script:sourceDockerComposeRoot "bootstrap-wrapper.psm1"
            ) -Raw

            # mssql.compose.yml is no longer a local-only tier, so there must be no gating variable
            # deciding forwarding by StartScriptName.
            $wrapperSource | Should -Not -Match "startScriptSupportsDatabaseEngine"
            $wrapperSource | Should -Match '(?m)^\s*\$startArgs\.DatabaseEngine\s*=\s*\$DatabaseEngine\s*$'
            $wrapperSource | Should -Match '(?m)^\s*\$healthWaitArgs\.DatabaseEngine\s*=\s*\$DatabaseEngine\s*$'
            $wrapperSource | Should -Match '(?m)^\s*\$dmsStartArgs\.DatabaseEngine\s*=\s*\$DatabaseEngine\s*$'
        }

        It "bootstrap-local-dms.ps1 forwards -DatabaseEngine mssql to start-local-dms.ps1" {
            $script:databaseEngineForwardingRepo = New-DatabaseEngineForwardingProbeRepo -WrapperEntryScriptName "bootstrap-local-dms.ps1"

            & $script:databaseEngineForwardingRepo.WrapperScript -DatabaseEngine mssql

            $log = @(Get-Content -LiteralPath $script:databaseEngineForwardingRepo.CallLog)
            $log | Should -Contain "start DatabaseEngine=mssql"
        }

        It "bootstrap-published-dms.ps1 forwards -DatabaseEngine mssql to start-published-dms.ps1" {
            $script:databaseEngineForwardingRepo = New-DatabaseEngineForwardingProbeRepo -WrapperEntryScriptName "bootstrap-published-dms.ps1"

            & $script:databaseEngineForwardingRepo.WrapperScript -DatabaseEngine mssql

            $log = @(Get-Content -LiteralPath $script:databaseEngineForwardingRepo.CallLog)
            $log | Should -Contain "start DatabaseEngine=mssql"
        }
    }

    # =========================================================================
    # -DbOnly parameter surface and mutual exclusivity: both start scripts start only the
    # database container (a slice for diagnostics and for other tooling to sequence a
    # database-only startup around) and reject combination with -InfraOnly/-DmsOnly.
    # =========================================================================
    Context "Bootstrap -DbOnly parameter surface and mutual exclusivity" {
        BeforeAll {
            # Isolated fixture carrying only what the target start script needs to reach its own
            # -DbOnly/-InfraOnly/-DmsOnly mutual-exclusion guard. Its deliberately malformed
            # bootstrap manifest proves DbOnly bypasses workspace validation before reaching that
            # guard, without any Docker or CMS side effect.
            function script:New-StartScriptGuardRepo {
                param(
                    [Parameter(Mandatory)]
                    [ValidateSet("start-local-dms.ps1", "start-published-dms.ps1")]
                    [string]$StartScriptName,

                    # The -DbOnly guards are reached with the default fixture because database-only
                    # startup deliberately bypasses bootstrap activation and identity parsing, so the
                    # malformed manifest and invalid identity values below prove that bypass. Shape
                    # guards that do NOT involve -DbOnly (e.g. -InfraOnly with -DmsOnly) sit after
                    # manifest processing and identity resolution, so reaching them needs a fixture
                    # where both succeed: this switch supplies valid identity settings and stages no
                    # bootstrap workspace at all. Every Docker invocation still lies beyond the guard.
                    [switch]$AllowApplicationStartup
                )

                $repoRoot = New-TestDirectory
                $dockerComposeRoot = Join-Path $repoRoot "eng/docker-compose"
                New-Item -ItemType Directory -Path $dockerComposeRoot -Force | Out-Null

                foreach ($fileName in @(
                    $StartScriptName,
                    "bootstrap-manifest.psm1",
                    "bootstrap-claims-gate.psm1",
                    "env-utility.psm1",
                    # Both start scripts import the shared Compose-equivalent resolver.
                    "database-safety.psm1"
                )) {
                    Copy-DockerComposeFile -FileName $fileName -Destination $dockerComposeRoot
                }

                $envFile = Join-Path $dockerComposeRoot ".env.guard"
                if ($AllowApplicationStartup) {
                    @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
"@ | Set-Content -LiteralPath $envFile -Encoding utf8
                }
                else {
                    @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=unsupported-for-db-only
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
# Deliberately invalid application-only settings. DbOnly parameter guards must still be reached,
# proving the database slice does not parse identity configuration before returning.
CONFIGURATION_SERVICE_IDENTITY_CLIENT_SECRET_MINIMUM_LENGTH=not-an-integer
"@ | Set-Content -LiteralPath $envFile -Encoding utf8

                    $bootstrapRoot = Join-Path $dockerComposeRoot ".bootstrap"
                    New-Item -ItemType Directory -Path $bootstrapRoot -Force | Out-Null
                    Set-Content -LiteralPath (Join-Path $bootstrapRoot "bootstrap-manifest.json") -Value '{ malformed' -NoNewline
                }

                return [pscustomobject]@{
                    RepoRoot    = $repoRoot
                    StartScript = Join-Path $dockerComposeRoot $StartScriptName
                    EnvFile     = $envFile
                }
            }
        }

        It "start-local-dms.ps1 and start-published-dms.ps1 both declare -DbOnly" {
            foreach ($name in @("start-local-dms.ps1", "start-published-dms.ps1")) {
                $params = Get-DeclaredScriptParameters -Path (
                    Join-Path $script:sourceDockerComposeRoot $name
                )
                $params | Should -Contain "DbOnly"
            }
        }

        It "both start scripts bypass bootstrap activation and manifest inspection for database-only startup" {
            foreach ($name in @("start-local-dms.ps1", "start-published-dms.ps1")) {
                $source = Get-Content -LiteralPath (
                    Join-Path $script:sourceDockerComposeRoot $name
                ) -Raw

                $source | Should -Match '\$databaseOnlyStartup\s*=\s*\$DbOnly\s*-and\s*-not\s*\$d'
                $source | Should -Match '(?s)if \(-not \$databaseOnlyStartup\) \{.*?Import-Module .*?bootstrap-manifest\.psm1.*?bootstrap-claims-gate\.psm1'
                $source | Should -Match '(?s)\$bootstrapMode\s*=\s*\$false.*?\$bootstrapManifestPresent\s*=\s*\$false.*?if \(-not \$databaseOnlyStartup\) \{.*?Invoke-BootstrapStartupConfiguration.*?Get-BootstrapRoot'
                $source | Should -Match '(?s)\$envValues\s*=\s*ReadValuesFromEnvFile.*?if \(-not \$databaseOnlyStartup\) \{.*?Resolve-IdentityClientSecretConfiguration'
                $source | Should -Match 'Resolve-DatabaseEngineEnvironmentFile[^\r\n]*-SkipMssqlCmsDatabaseValidation:\(\$databaseOnlyStartup -or \$d -or \$SeparateConfigDatabase\)' -Because "the non-participating call site keeps recording which shapes declined the CMS seam, even though the switch is now a documented no-op"
            }
        }

        It "both start scripts keep application and bootstrap compose files out of database-only startup" {
            foreach ($case in @(
                @{ Name = "start-local-dms.ps1"; ApplicationFile = "local-dms.compose.yml"; ConfigFile = "local-config.compose.yml" },
                @{ Name = "start-published-dms.ps1"; ApplicationFile = "published-dms.compose.yml"; ConfigFile = "published-config.compose.yml" }
            )) {
                $source = Get-Content -LiteralPath (
                    Join-Path $script:sourceDockerComposeRoot $case.Name
                ) -Raw
                $applicationComposeFileIndex = $source.IndexOf('"' + $case.ApplicationFile + '"')
                $applicationComposeGuardIndex = $source.LastIndexOf(
                    'if (-not $databaseOnlyStartup) {',
                    $applicationComposeFileIndex
                )

                $applicationComposeFileIndex | Should -BeGreaterThan -1
                $applicationComposeGuardIndex | Should -BeGreaterThan -1
                $applicationComposeFileIndex | Should -BeGreaterThan $applicationComposeGuardIndex
                $source.IndexOf('"' + $case.ConfigFile + '"', $applicationComposeGuardIndex) |
                    Should -BeGreaterThan $applicationComposeGuardIndex
                $source.IndexOf('"bootstrap-dms.yml"', $applicationComposeGuardIndex) |
                    Should -BeGreaterThan $applicationComposeGuardIndex
                $source | Should -Match 'docker compose \$files --env-file \$EnvironmentFile -p dms-(?:local|published) up \$upArgs db'
                $source | Should -Match '(?s)\$upArgs\s*=\s*@\("--detach"\).*?if \(-not \$databaseOnlyStartup -and -not \$DmsOnly -and -not \$CdcDatabaseInfrastructure\) \{.*?\$upArgs\s*\+=\s*"--remove-orphans"' -Because "DbOnly, DmsOnly, and managed database/CMS preparation must preserve running peer containers omitted from their reduced compose sets"
            }
        }

        It "start-local-dms.ps1 and start-published-dms.ps1 both reject -DbOnly with -InfraOnly at the param-parse level" {
            foreach ($name in @("start-local-dms.ps1", "start-published-dms.ps1")) {
                $guardRepo = New-StartScriptGuardRepo -StartScriptName $name
                try {
                    {
                        & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -DbOnly -InfraOnly
                    } | Should -Throw "*-DbOnly is mutually exclusive with -InfraOnly and -DmsOnly*"

                    # DMS-1270: introducing -SeparateConfigDatabase must not weaken or reorder the
                    # existing diagnostic for an invalid shape combination.
                    {
                        & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -DbOnly -InfraOnly -SeparateConfigDatabase
                    } | Should -Throw "*-DbOnly is mutually exclusive with -InfraOnly and -DmsOnly*"
                }
                finally {
                    Remove-Item -LiteralPath $guardRepo.RepoRoot -Recurse -Force
                }
            }
        }

        It "start-local-dms.ps1 and start-published-dms.ps1 both reject -DbOnly with -DmsOnly at the param-parse level" {
            foreach ($name in @("start-local-dms.ps1", "start-published-dms.ps1")) {
                $guardRepo = New-StartScriptGuardRepo -StartScriptName $name
                try {
                    {
                        & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -DbOnly -DmsOnly
                    } | Should -Throw "*-DbOnly is mutually exclusive with -InfraOnly and -DmsOnly*"

                    # DMS-1270: same diagnostic with the topology switch present.
                    {
                        & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -DbOnly -DmsOnly -SeparateConfigDatabase
                    } | Should -Throw "*-DbOnly is mutually exclusive with -InfraOnly and -DmsOnly*"
                }
                finally {
                    Remove-Item -LiteralPath $guardRepo.RepoRoot -Recurse -Force
                }
            }
        }

        It "start-local-dms.ps1 and start-published-dms.ps1 both reject -InfraOnly with -DmsOnly, with and without -SeparateConfigDatabase" {
            # This combination's guard sits after bootstrap activation and identity resolution, so it
            # needs the fixture variant where both succeed. Introducing -SeparateConfigDatabase must
            # not weaken, reorder, or re-word the existing diagnostic for an invalid shape - the switch
            # widens the CMS compose set, which is exactly the kind of change that could plausibly
            # short-circuit ahead of a shape check.
            #
            # Reaching this guard means the identity block above it has already run, and that block
            # publishes identity settings into the AMBIENT process environment for Compose to
            # interpolate. Left behind, those values would silently change the outcome of any later
            # Compose-precedence-sensitive test in the same session, so the whole environment is
            # snapshotted and restored around these invocations. Added variables are removed with
            # Remove-Item rather than set to $null, which on some platforms leaves an empty variable
            # rather than truly unsetting it.
            $environmentBefore = @{}
            foreach ($entry in [System.Environment]::GetEnvironmentVariables().GetEnumerator()) {
                $environmentBefore[[string]$entry.Key] = [string]$entry.Value
            }
            try {
                foreach ($name in @("start-local-dms.ps1", "start-published-dms.ps1")) {
                    $guardRepo = New-StartScriptGuardRepo -StartScriptName $name -AllowApplicationStartup
                    try {
                        {
                            & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -InfraOnly -DmsOnly
                        } | Should -Throw "*-InfraOnly and -DmsOnly are mutually exclusive*"

                        {
                            & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -InfraOnly -DmsOnly -SeparateConfigDatabase
                        } | Should -Throw "*-InfraOnly and -DmsOnly are mutually exclusive*"
                    }
                    finally {
                        Remove-Item -LiteralPath $guardRepo.RepoRoot -Recurse -Force
                    }
                }
            }
            finally {
                foreach ($currentName in @([System.Environment]::GetEnvironmentVariables().Keys | ForEach-Object { [string]$_ })) {
                    if (-not $environmentBefore.ContainsKey($currentName)) {
                        Remove-Item -LiteralPath "Env:\$currentName" -ErrorAction SilentlyContinue
                    }
                }
                foreach ($entry in $environmentBefore.GetEnumerator()) {
                    if ([System.Environment]::GetEnvironmentVariable($entry.Key) -ne $entry.Value) {
                        [System.Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
                    }
                }
            }
        }

        It "start-local-dms.ps1 rejects -DbOnly with -r before any Docker activity" {
            $guardRepo = New-StartScriptGuardRepo -StartScriptName "start-local-dms.ps1"
            try {
                { & $guardRepo.StartScript -EnvironmentFile $guardRepo.EnvFile -DbOnly -r } |
                    Should -Throw "*-r/-Rebuild is not valid with -DbOnly*"
            }
            finally {
                Remove-Item -LiteralPath $guardRepo.RepoRoot -Recurse -Force
            }
        }
    }

    # =========================================================================
    # build-dms.ps1 StartEnvironment forwarding: -DatabaseEngine forwards only when supplied
    # (the bootstrap wrapper's own default governs when it is omitted); -DataStandardVersion
    # forwards only when the caller explicitly supplied it (captured at script scope as
    # $dataStandardVersionSupplied, before Invoke-Main, since PSBoundParameters inside the
    # Invoke-Main script block reflects that block's own bindings, not the top-level script's).
    # =========================================================================
    Context "build-dms.ps1 StartEnvironment forwarding (-DatabaseEngine, -DataStandardVersion)" {
        It "declares -DatabaseEngine validated to postgresql/mssql and -DataStandardVersion validated to 5.2/6.1" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '\[ValidateSet\("postgresql",\s*"mssql"\)\]\s*\$DatabaseEngine,'
            $buildScript | Should -Match '\[ValidateSet\("5\.2",\s*"6\.1"\)\]\s*\$DataStandardVersion\r?\n\)'
        }

        It "captures whether -DataStandardVersion was supplied at script scope, before Invoke-Main" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $suppliedIndex = $buildScript.IndexOf(
                '$dataStandardVersionSupplied = $PSBoundParameters.ContainsKey(''DataStandardVersion'')'
            )
            $invokeMainIndex = $buildScript.IndexOf('Invoke-Main {')

            $suppliedIndex | Should -BeGreaterThan -1
            $invokeMainIndex | Should -BeGreaterThan $suppliedIndex -Because "PSBoundParameters inside the Invoke-Main script block reflects that block's own bindings, not the top-level script's"
        }

        It "the StartEnvironment command forwards -DatabaseEngine, -DataStandardVersion, and the supplied-gate switch to Start-BootstrapDockerEnvironment" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match 'StartEnvironment \{ Invoke-Step \{ Start-BootstrapDockerEnvironment -UsePublishedImage:\$UsePublishedImage -SkipDockerBuild:\$SkipDockerBuild -LoadSeedData:\$LoadSeedData -DatabaseEngine \$DatabaseEngine -SeparateConfigDatabase:\$SeparateConfigDatabase -IdentityProvider \$IdentityProvider -DataStandardVersion \$DataStandardVersion -DataStandardVersionSupplied:\$dataStandardVersionSupplied -RestoreTemplate \$RestoreTemplate -PackageDirectory \$PackageDirectory \} \}'
        }

        It "Start-BootstrapDockerEnvironment forwards -SeparateConfigDatabase to the bootstrap wrapper only when requested" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '(?s)if \(\$SeparateConfigDatabase\) \{\s*\$bootstrapArgs\.SeparateConfigDatabase = \$true\s*\}'
        }

        It "Start-BootstrapDockerEnvironment forwards -DatabaseEngine to the bootstrap wrapper only when supplied" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '(?s)if \(\$DatabaseEngine\) \{\s*\$bootstrapArgs\.DatabaseEngine = \$DatabaseEngine\s*\}'
        }

        It "Start-BootstrapDockerEnvironment forwards the effective database engine to teardown" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '(?s)\$effectiveDatabaseEngine\s*=.*?if \(\[string\]::IsNullOrWhiteSpace\(\$DatabaseEngine\)\).*?"postgresql"'
            $buildScript | Should -Match '(?s)Stop-DockerEnvironment\s+`\s*-EnvironmentFilePath \$environmentFilePath\s+`\s*-IdentityProvider \$IdentityProvider\s+`\s*-DatabaseEngine \$effectiveDatabaseEngine'
            $buildScript | Should -Match '(?s)function Stop-DockerEnvironment.*?\[ValidateSet\("postgresql", "mssql"\)\].*?\$DatabaseEngine = "postgresql"'
            $buildScript | Should -Match 'start-local-dms\.ps1 .*?-DatabaseEngine \$DatabaseEngine -d -v'
            $buildScript | Should -Match 'start-published-dms\.ps1 .*?-DatabaseEngine \$DatabaseEngine -d -v'
        }

        It "Start-BootstrapDockerEnvironment forwards -DataStandardVersion to the bootstrap wrapper only when the caller explicitly supplied it" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '(?s)if \(\$DataStandardVersionSupplied\) \{\s*\$bootstrapArgs\.DataStandardVersion = \$DataStandardVersion\s*\}'
        }

        It "declares -RestoreTemplate validated to Minimal/Populated and a plain -PackageDirectory" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '\[ValidateSet\("Minimal",\s*"Populated"\)\]\s*\$RestoreTemplate,'
            $buildScript | Should -Match '\[string\]\s*\$PackageDirectory,'
        }

        It "Start-BootstrapDockerEnvironment forwards -RestoreTemplate and -PackageDirectory to the bootstrap wrapper only when supplied" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $buildScript | Should -Match '(?s)if \(-not \[string\]::IsNullOrWhiteSpace\(\$RestoreTemplate\)\) \{\s*\$bootstrapArgs\.RestoreTemplate = \$RestoreTemplate\s*\}'
            $buildScript | Should -Match '(?s)if \(-not \[string\]::IsNullOrWhiteSpace\(\$PackageDirectory\)\) \{\s*\$bootstrapArgs\.PackageDirectory = \$PackageDirectory\s*\}'
        }

        It "skips the pre-wrapper Stop-DockerEnvironment in restore mode, so no volume is deleted before the package is proven" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $functionIndex = $buildScript.IndexOf("function Start-BootstrapDockerEnvironment")
            $functionIndex | Should -BeGreaterThan -1
            $functionBody = $buildScript.Substring($functionIndex)

            # The teardown call must be guarded by the restore-mode predicate, not unconditional:
            # Stop-DockerEnvironment delegates to start-*-dms.ps1 -d -v, which deletes the database
            # volumes - unacceptable before the restore package is resolved, verified, staged,
            # and cross-checked. The predicate covers BOTH restore inputs, so a mistyped
            # -PackageDirectory-only request cannot delete data before the wrapper rejects it.
            $functionBody | Should -Match '(?s)\$restoreModeRequested = \(-not \[string\]::IsNullOrWhiteSpace\(\$RestoreTemplate\)\) -or\s+\(-not \[string\]::IsNullOrWhiteSpace\(\$PackageDirectory\)\)'
            $functionBody | Should -Match '(?s)if \(-not \$restoreModeRequested\) \{\s*Stop-DockerEnvironment\s'

            # Non-restore StartEnvironment keeps the teardown: the guarded call is the ONLY
            # Stop-DockerEnvironment invocation in this function, and it still forwards the same
            # environment file, identity provider, and effective engine.
            ([regex]::Matches($functionBody.Substring(0, $functionBody.IndexOf("function Initialize-E2EDatabase")), "Stop-DockerEnvironment ``")).Count |
                Should -Be 1
            $functionBody | Should -Match '(?s)Stop-DockerEnvironment\s+`\s*-EnvironmentFilePath \$environmentFilePath\s+`\s*-IdentityProvider \$IdentityProvider\s+`\s*-DatabaseEngine \$effectiveDatabaseEngine'
        }

        It "no restore-shaped invocation invokes Stop-DockerEnvironment, non-restore does (behavioral, AST-extracted)" {
            # Stronger than a text assertion: extract the real function from build-dms.ps1, define
            # it in this session with recording stubs for its collaborators, and call it both ways.
            # Invoke-Execute is stubbed to a no-op so the wrapper invocation itself is skipped -
            # the only decision under test is whether the volume-deleting teardown runs.
            $buildScriptPath = Join-Path $script:sourceRepoRoot "build-dms.ps1"
            $tokens = $null
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($buildScriptPath, [ref]$tokens, [ref]$parseErrors)
            $parseErrors | Should -BeNullOrEmpty
            $functionAst = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq "Start-BootstrapDockerEnvironment"
            }, $true)
            $functionAst | Should -Not -BeNullOrEmpty

            $probePath = Join-Path $script:repo.RepoRoot "start-bootstrap-teardown-probe.ps1"
            @(
                "param([string]`$Mode)"
                "`$EnvironmentFile = 'probe.env'"
                "function Resolve-E2EEnvironmentFilePath { param([string]`$Path) 'resolved.env' }"
                "function Stop-DockerEnvironment { param(`$EnvironmentFilePath, `$IdentityProvider, `$DatabaseEngine) Write-Output 'STOP-DOCKER-ENVIRONMENT-CALLED' }"
                "function Invoke-Step { param(`$Block) Write-Output 'INVOKE-STEP-CALLED' }"
                "function Invoke-Execute { param(`$Block) Write-Output 'INVOKE-EXECUTE-CALLED' }"
                $functionAst.Extent.Text
                "if (`$Mode -eq 'restore') {"
                "    Start-BootstrapDockerEnvironment -SkipDockerBuild -DatabaseEngine postgresql -RestoreTemplate Minimal"
                "} elseif (`$Mode -eq 'packagedir') {"
                "    Start-BootstrapDockerEnvironment -SkipDockerBuild -DatabaseEngine postgresql -PackageDirectory 'C:\packages'"
                "} else {"
                "    Start-BootstrapDockerEnvironment -SkipDockerBuild -DatabaseEngine postgresql"
                "}"
            ) -join "`n" | Set-Content -LiteralPath $probePath -Encoding utf8

            $restoreOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode restore 2>&1)
            $LASTEXITCODE | Should -Be 0
            $restoreOutput | Should -Not -Contain "STOP-DOCKER-ENVIRONMENT-CALLED" -Because "restore mode must not delete volumes before the package is proven"
            $restoreOutput | Should -Contain "INVOKE-EXECUTE-CALLED" -Because "restore mode must still reach the wrapper invocation"

            # -PackageDirectory alone is an INVALID restore request, but the wrapper owns that
            # rejection - so build-dms must still not delete the datastore on the way there.
            $packageDirectoryOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode packagedir 2>&1)
            $LASTEXITCODE | Should -Be 0
            $packageDirectoryOutput | Should -Not -Contain "STOP-DOCKER-ENVIRONMENT-CALLED" -Because "a mistyped restore request must not delete volumes before the wrapper rejects it"
            $packageDirectoryOutput | Should -Contain "INVOKE-EXECUTE-CALLED" -Because "the invocation must still reach the wrapper, which owns the rejection"

            $plainOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode plain 2>&1)
            $LASTEXITCODE | Should -Be 0
            $plainOutput | Should -Contain "STOP-DOCKER-ENVIRONMENT-CALLED" -Because "non-restore StartEnvironment keeps its pre-start teardown"
            $plainOutput | Should -Contain "INVOKE-EXECUTE-CALLED"
        }

        It "without -SkipDockerBuild, a non-restore run builds before the teardown and the wrapper, and a restore-shaped run leaves the build to the wrapper (behavioral, AST-extracted)" {
            # Same extraction as above, but Invoke-Step runs its block, so DockerBuild records when
            # build-dms itself builds. The restore-mode build order through the real wrapper is
            # covered in the restore-mode sequencing context.
            $buildScriptPath = Join-Path $script:sourceRepoRoot "build-dms.ps1"
            $tokens = $null
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($buildScriptPath, [ref]$tokens, [ref]$parseErrors)
            $parseErrors | Should -BeNullOrEmpty
            $functionAst = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq "Start-BootstrapDockerEnvironment"
            }, $true)
            $functionAst | Should -Not -BeNullOrEmpty

            $probePath = Join-Path $script:repo.RepoRoot "start-bootstrap-build-probe.ps1"
            @(
                "param([string]`$Mode)"
                "`$EnvironmentFile = 'probe.env'"
                "function Resolve-E2EEnvironmentFilePath { param([string]`$Path) 'resolved.env' }"
                "function Stop-DockerEnvironment { param(`$EnvironmentFilePath, `$IdentityProvider, `$DatabaseEngine) Write-Output 'STOP-DOCKER-ENVIRONMENT-CALLED' }"
                "function DockerBuild { Write-Output 'DOCKER-BUILD-CALLED' }"
                "function Invoke-Step { param(`$Block) & `$Block }"
                "function Invoke-Execute { param(`$Block) Write-Output 'INVOKE-EXECUTE-CALLED' }"
                $functionAst.Extent.Text
                "if (`$Mode -eq 'restore') {"
                "    Start-BootstrapDockerEnvironment -DatabaseEngine postgresql -RestoreTemplate Minimal"
                "} elseif (`$Mode -eq 'packagedir') {"
                "    Start-BootstrapDockerEnvironment -DatabaseEngine postgresql -PackageDirectory 'C:\packages'"
                "} else {"
                "    Start-BootstrapDockerEnvironment -DatabaseEngine postgresql"
                "}"
            ) -join "`n" | Set-Content -LiteralPath $probePath -Encoding utf8

            $plainOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode plain 2>&1)
            $LASTEXITCODE | Should -Be 0
            $plainOutput | Should -Be @("DOCKER-BUILD-CALLED", "STOP-DOCKER-ENVIRONMENT-CALLED", "INVOKE-EXECUTE-CALLED") -Because "non-restore StartEnvironment still builds, then tears down, then starts"

            foreach ($mode in @("restore", "packagedir")) {
                $restoreOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode $mode 2>&1)
                $LASTEXITCODE | Should -Be 0
                $restoreOutput | Should -Be @("INVOKE-EXECUTE-CALLED") -Because "a restore-shaped run ($mode) must not build before the wrapper has checked the package"
            }
        }

        It "refuses -RestoreTemplate with -LoadSeedData before any build, teardown, or bootstrap work, and keeps plain -LoadSeedData (behavioral, AST-extracted)" {
            # StartEnvironment exposes neither -SeedTemplate nor -SeedDataPath, which the wrapper
            # requires for a restore-mode seed, so the combination is refused up front.
            $buildScriptPath = Join-Path $script:sourceRepoRoot "build-dms.ps1"
            $tokens = $null
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($buildScriptPath, [ref]$tokens, [ref]$parseErrors)
            $parseErrors | Should -BeNullOrEmpty
            $functionAst = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq "Start-BootstrapDockerEnvironment"
            }, $true)
            $functionAst | Should -Not -BeNullOrEmpty

            $probePath = Join-Path $script:repo.RepoRoot "start-bootstrap-restore-seed-probe.ps1"
            @(
                "param([string]`$Mode)"
                "`$EnvironmentFile = 'probe.env'"
                "function Resolve-E2EEnvironmentFilePath { param([string]`$Path) Write-Host 'RESOLVE-ENVIRONMENT-CALLED'; 'resolved.env' }"
                "function Stop-DockerEnvironment { param(`$EnvironmentFilePath, `$IdentityProvider, `$DatabaseEngine) Write-Output 'STOP-DOCKER-ENVIRONMENT-CALLED' }"
                "function DockerBuild { Write-Output 'DOCKER-BUILD-CALLED' }"
                "function Invoke-Step { param(`$Block) & `$Block }"
                "function Invoke-Execute { param(`$Block) Write-Output 'INVOKE-EXECUTE-CALLED' }"
                $functionAst.Extent.Text
                "try {"
                "    if (`$Mode -eq 'local') {"
                "        Start-BootstrapDockerEnvironment -DatabaseEngine postgresql -RestoreTemplate Minimal -LoadSeedData"
                "    } elseif (`$Mode -eq 'published') {"
                "        Start-BootstrapDockerEnvironment -UsePublishedImage -DatabaseEngine mssql -RestoreTemplate Populated -PackageDirectory 'C:\packages' -LoadSeedData"
                "    } else {"
                "        Start-BootstrapDockerEnvironment -DatabaseEngine postgresql -LoadSeedData"
                "    }"
                "} catch {"
                "    Write-Output `"REFUSED: `$(`$_.Exception.Message)`""
                "    exit 7"
                "}"
            ) -join "`n" | Set-Content -LiteralPath $probePath -Encoding utf8

            foreach ($mode in @("local", "published")) {
                $refusedOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode $mode 2>&1)
                $LASTEXITCODE | Should -Be 7
                $refusedOutput | Should -Be @(
                    "REFUSED: StartEnvironment does not support -RestoreTemplate with -LoadSeedData: restore mode's supplemental API seed needs an explicit -SeedTemplate or -SeedDataPath, which build-dms.ps1 does not expose. Run eng/docker-compose/bootstrap-local-dms.ps1 (or bootstrap-published-dms.ps1) with -RestoreTemplate, -LoadSeedData, and -SeedTemplate or -SeedDataPath, or omit -LoadSeedData. Nothing was built, stopped, or started."
                ) -Because "the $mode refusal precedes environment resolution, the image build, the teardown, and the wrapper"
            }

            $seedOutput = @(& pwsh -NoProfile -NonInteractive -File $probePath -Mode seed 2>&1)
            $LASTEXITCODE | Should -Be 0
            $seedOutput | Should -Be @("RESOLVE-ENVIRONMENT-CALLED", "DOCKER-BUILD-CALLED", "STOP-DOCKER-ENVIRONMENT-CALLED", "INVOKE-EXECUTE-CALLED") -Because "a non-restore -LoadSeedData run keeps its build, teardown, and wrapper invocation"
        }

        It "normalizes -PackageDirectory against the caller's CWD before the eng/docker-compose Push-Location" {
            $buildScript = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "build-dms.ps1"
            ) -Raw

            $functionIndex = $buildScript.IndexOf("function Start-BootstrapDockerEnvironment")
            $functionIndex | Should -BeGreaterThan -1
            $functionBody = $buildScript.Substring($functionIndex)
            $normalizationIndex = $functionBody.IndexOf('$PackageDirectory = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $PackageDirectory))')
            $pushLocationIndex = $functionBody.IndexOf('Push-Location "$PSScriptRoot/eng/docker-compose"')

            $normalizationIndex | Should -BeGreaterThan -1
            $pushLocationIndex | Should -BeGreaterThan $normalizationIndex -Because "a relative package source must resolve against the operator's CWD, not eng/docker-compose"
        }
    }

    Context "public entry-point -SeparateConfigDatabase surface and published-wrapper forwarding (DMS-1270 Phase 3)" {
        BeforeAll {
            # Isolated published-wrapper fixture, modeled on New-CompositionProbeRepo: only the
            # published entry script, the shared wrapper module, and the composition prerequisites
            # are staged, so the wrapper's isolated-fixture degrade path returns right after the
            # single start invocation. The stubbed start-published-dms.ps1 records the engine and
            # -SeparateConfigDatabase state it was bound with, so these tests prove the switch
            # survives the public-wrapper -> start-script boundary rather than merely appearing in
            # a hashtable.
            function script:New-PublishedForwardProbeRepo {
                $repoRoot = New-TestDirectory
                $dockerComposeRoot = Join-Path $repoRoot "eng/docker-compose"
                New-Item -ItemType Directory -Path $dockerComposeRoot -Force | Out-Null

                foreach ($fileName in @(
                    "bootstrap-wrapper.psm1",
                    "bootstrap-published-dms.ps1",
                    "env-utility.psm1",
                    "database-safety.psm1",
                    ".env.bootstrap.ds52",
                    ".env.bootstrap.ds61",
                    # A -DatabaseEngine mssql wrapper run composes this engine overlay onto the base
                    # env before any phase command, so the fixture needs it to reach the start stub.
                    ".env.mssql"
                )) {
                    Copy-DockerComposeFile -FileName $fileName -Destination $dockerComposeRoot
                }

                $envFile = Join-Path $dockerComposeRoot ".env.example"
                @"
POSTGRES_PASSWORD=secret-pass
POSTGRES_DB_NAME=edfi_datamanagementservice
POSTGRES_PORT=5544
CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS=18081
DMS_HTTP_PORTS=18080
CONFIGURATION_SERVICE_IDENTITY_PROVIDER=self-contained
CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY=TestEncryptionKey123456789012345678901234567890
SCHEMA_PACKAGES='[{"name":"Custom.Base.Package","version":"9.9.9"}]'
"@ | Set-Content -LiteralPath $envFile -Encoding utf8

                $forwardLogPath = Join-Path $repoRoot "forward.log"
                @"
param(
    [string] `$EnvironmentFile,
    [string] `$IdentityProvider,
    [string] `$DatabaseEngine,
    [switch] `$SeparateConfigDatabase,
    [Parameter(ValueFromRemainingArguments = `$true)] `$Rest
)
Add-Content -LiteralPath '$forwardLogPath' -Value "engine=`$DatabaseEngine separate=`$(`$SeparateConfigDatabase.IsPresent)"
"@ | Set-Content -LiteralPath (Join-Path $dockerComposeRoot "start-published-dms.ps1") -Encoding utf8

                return [pscustomobject]@{
                    RepoRoot       = $repoRoot
                    WrapperScript  = Join-Path $dockerComposeRoot "bootstrap-published-dms.ps1"
                    ForwardLogPath = $forwardLogPath
                }
            }
        }

        AfterEach {
            if ($null -ne $script:publishedForwardRepo -and (Test-Path -LiteralPath $script:publishedForwardRepo.RepoRoot)) {
                Remove-Item -LiteralPath $script:publishedForwardRepo.RepoRoot -Recurse -Force
            }
            $script:publishedForwardRepo = $null
        }

        # The load-bearing surface check for all three public entry points: parses each script's
        # top-level param block from the AST, so removing the public declaration fails here even if
        # internal references to the variable remain (which the text-matching forwarding tests
        # elsewhere would not notice).
        It "declares -SeparateConfigDatabase on its public parameter surface: <_>" -ForEach @(
            'eng/docker-compose/bootstrap-local-dms.ps1',
            'eng/docker-compose/bootstrap-published-dms.ps1',
            'build-dms.ps1'
        ) {
            $params = Get-DeclaredScriptParameters -Path (Join-Path $script:sourceRepoRoot $_)
            $params | Should -Contain "SeparateConfigDatabase" -Because "the switch is part of this entry point's public contract (DMS-1270 Phase 3)"
        }

        It "bootstrap-published-dms.ps1 forwards -SeparateConfigDatabase to the start script for <_>" -ForEach @('postgresql', 'mssql') {
            $script:publishedForwardRepo = New-PublishedForwardProbeRepo

            & $script:publishedForwardRepo.WrapperScript -DatabaseEngine $_ -SeparateConfigDatabase *>&1 | Out-Null

            @(Get-Content -LiteralPath $script:publishedForwardRepo.ForwardLogPath) |
                Should -Contain "engine=$_ separate=True" -Because "the start script must receive both the engine and the topology switch the public wrapper was invoked with"
        }

        It "bootstrap-published-dms.ps1 does not forward -SeparateConfigDatabase when it was not requested, for <_>" -ForEach @('postgresql', 'mssql') {
            $script:publishedForwardRepo = New-PublishedForwardProbeRepo

            & $script:publishedForwardRepo.WrapperScript -DatabaseEngine $_ *>&1 | Out-Null

            @(Get-Content -LiteralPath $script:publishedForwardRepo.ForwardLogPath) |
                Should -Contain "engine=$_ separate=False" -Because "shared mode must remain the default all the way through the public wrapper"
        }
    }

    Context "getting-started local bootstrap guidance (DMS-1427)" {
        BeforeAll {
            $script:gettingStarted = Get-Content -LiteralPath (
                Join-Path $script:sourceRepoRoot "GETTING_STARTED.md"
            ) -Raw
        }

        It "documents the normal wrapper and explicit local-image rebuild commands" {
            $script:gettingStarted | Should -Match 'bootstrap-local-dms\.ps1'
            $script:gettingStarted | Should -Match 'bootstrap-local-dms\.ps1\s+-Rebuild'
            $script:gettingStarted | Should -Match '(?is)`-Rebuild`.{0,100}`-r`\s+alias'
        }

        It "documents the Discovery-to-DMS HTTP Basic token flow" {
            $script:gettingStarted | Should -Match '(?i)Discovery'
            $script:gettingStarted | Should -Match '(?i)urls\.oauth'
            $script:gettingStarted | Should -Match '(?i)Authorization:\s*Basic'
            $script:gettingStarted | Should -Match 'grant_type=client_credentials'
            $script:gettingStarted | Should -Match '(?i)not combined with a Basic\s+header'
        }

    }
}

# Unload exactly the module instances staged under the workspaces THIS run created and
# recorded - the roots in $script:ownedWorkspaceRoot - and nothing else. Containment respects
# directory boundaries (exact root, or root plus a separator), so a lookalike sibling such as
# '<owned-root>-other' or a caller's own 'dms-1153-*' directory never matches. The staged
# instances are usually NESTED inside a staged wrapper module, so enumeration must be
# Get-Module -All. Cleanup failure is loud: owned residue fails this suite with the surviving
# paths named, because later suites that bind -ModuleName mocks would otherwise fail on state
# this file left behind.
AfterAll {
    $ownedRoots = @($script:ownedWorkspaceRoot | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    # Windows paths compare case-insensitively; elsewhere they do not.
    $pathComparison = if ($IsWindows) { [System.StringComparison]::OrdinalIgnoreCase } else { [System.StringComparison]::Ordinal }
    function Test-PathWithinOwnedRoot {
        param([string]$CandidatePath)
        if ([string]::IsNullOrEmpty($CandidatePath) -or -not [System.IO.Path]::IsPathRooted($CandidatePath)) { return $false }
        $canonical = [System.IO.Path]::GetFullPath($CandidatePath)
        foreach ($root in $ownedRoots) {
            if ([string]::Equals($canonical, $root, $pathComparison)) { return $true }
            if ($canonical.StartsWith($root + [System.IO.Path]::DirectorySeparatorChar, $pathComparison)) { return $true }
        }
        return $false
    }
    foreach ($module in @(Get-Module -All)) {
        if (Test-PathWithinOwnedRoot -CandidatePath ([string]$module.Path)) {
            $module | Remove-Module -Force -ErrorAction SilentlyContinue
        }
    }
    $ownedResidue = @(Get-Module -All | Where-Object { Test-PathWithinOwnedRoot -CandidatePath ([string]$_.Path) })
    if ($ownedResidue.Count -gt 0) {
        $residueList = @($ownedResidue | ForEach-Object { "'$($_.Path)'" }) -join ", "
        throw "BootstrapEntryPointWorkflow.Tests.ps1 cleanup: module instances staged under this run's own recorded workspaces survived removal ($residueList). Refusing to hand the session back dirty."
    }
}

Describe "whole-file module-table ownership (post-Invoke-Pester, isolated children)" {
    # Both halves of the exact-ownership invariant, proven AFTER Invoke-Pester returns: owned
    # staged instances are gone, and a caller-owned module beneath a LOOKALIKE-named directory
    # survives untouched. The children exclude this tag, so there is no recursion; launches go
    # through the resolved PowerShell launcher, including dotnet-tool installations.

    BeforeAll {
        $script:ownershipChildWork = Join-Path ([System.IO.Path]::GetTempPath()) "dms-1153-ownership-child-$([Guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $script:ownershipChildWork -Force | Out-Null
    }

    AfterAll {
        Remove-Item -LiteralPath $script:ownershipChildWork -Recurse -Force -ErrorAction SilentlyContinue
    }

    It "a caller-owned module beneath a lookalike dms-1153-* directory survives the complete file lifecycle" -Tag "WholeFileModuleOwnership" {
        # The review-measured regression this pins: a cleanup that inferred ownership from the
        # directory-name prefix deleted exactly this module while the suite stayed green.
        $childScript = Join-Path $script:ownershipChildWork "lookalike-survival.ps1"
        @(
            "`$callerRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('dms-1153-callerowned-' + [Guid]::NewGuid().ToString('N'))",
            "New-Item -ItemType Directory -Path `$callerRoot -Force | Out-Null",
            "`$callerModulePath = Join-Path `$callerRoot 'CallerOwned.psm1'",
            "Set-Content -LiteralPath `$callerModulePath -Value 'function Get-CallerOwnedSentinel { ''caller-owned'' }'",
            "Import-Module `$callerModulePath -Force",
            "try {",
            "    `$result = Invoke-Pester -Path '$PSCommandPath' -TagFilter 'ModuleOwnershipProbe' -ExcludeTagFilter 'WholeFileModuleOwnership' -Output None -PassThru",
            "    `$survivor = @(Get-Module -Name CallerOwned -All)",
            "    `$command = Get-Command Get-CallerOwnedSentinel -ErrorAction SilentlyContinue",
            "    [pscustomobject]@{",
            "        Failed = `$result.FailedCount",
            "        PassedCount = `$result.PassedCount",
            "        PassedName = @(`$result.Passed | ForEach-Object { `$_.ExpandedPath }) -join ';'",
            "        SurvivorCount = `$survivor.Count",
            "        SurvivorPath = @(`$survivor | ForEach-Object { `$_.Path }) -join ';'",
            "        ExpectedPath = `$callerModulePath",
            "        ExportsSentinel = (`$survivor.Count -eq 1 -and `$survivor[0].ExportedCommands.ContainsKey('Get-CallerOwnedSentinel'))",
            "        SentinelOutput = if (`$command) { Get-CallerOwnedSentinel } else { 'command-gone' }",
            "    } | ConvertTo-Json -Compress",
            "}",
            "finally { Remove-Item -LiteralPath `$callerRoot -Recurse -Force -ErrorAction SilentlyContinue }"
        ) -join "`n" | Set-Content -LiteralPath $childScript

        $childState = (& ((Get-Command pwsh -CommandType Application | Select-Object -First 1).Source) -NoProfile -File $childScript | Select-Object -Last 1) | ConvertFrom-Json
        # Execution proof first: the probe must have RUN and PASSED - discovery counts prove
        # nothing, and a probe that never reached its staged import would make survival vacuous.
        $childState.Failed | Should -Be 0 -Because "the staged-import probe must complete cleanly around the caller's module"
        $childState.PassedCount | Should -Be 1 -Because "exactly the one tagged staged-import probe runs in the child"
        $childState.PassedName | Should -BeLike "*composes the overlay by default, overriding a custom base SCHEMA_PACKAGES*" -Because "the passing test must be the staged-import probe itself"
        $childState.SurvivorCount | Should -Be 1 -Because "a lookalike directory name establishes no ownership; the caller's module is not this file's to remove"
        $childState.SurvivorPath | Should -Be $childState.ExpectedPath -Because "the surviving instance must be the caller's own, at its own path"
        $childState.ExportsSentinel | Should -BeTrue
        $childState.SentinelOutput | Should -Be 'caller-owned'
    }

    It "removes every module instance beneath the exact roots this run created" -Tag "WholeFileModuleOwnership" {
        # The other half: after the run, no NEW module instance rooted under the temp root -
        # where every workspace this run creates lives - may survive. New instances elsewhere
        # (repository modules, engine modules the run loads lazily) are legitimate. The temp
        # filter is a DETECTION oracle in a controlled clean child, never an ownership rule,
        # and the before/after set difference makes this fail even if the in-file cleanup
        # postcondition is deleted outright.
        $childScript = Join-Path $script:ownershipChildWork "own-removal.ps1"
        @(
            "`$before = @{}",
            "foreach (`$m in @(Get-Module -All)) { if (`$m.Path) { `$before[[string]`$m.Path] = `$true } }",
            "`$result = Invoke-Pester -Path '$PSCommandPath' -TagFilter 'ModuleOwnershipProbe' -ExcludeTagFilter 'WholeFileModuleOwnership' -Output None -PassThru",
            "`$comparison = if (`$IsWindows) { [System.StringComparison]::OrdinalIgnoreCase } else { [System.StringComparison]::Ordinal }",
            "`$tempRoot = [System.IO.Path]::GetTempPath()",
            "`$newResidue = @(Get-Module -All | Where-Object {",
            "    `$p = [string]`$_.Path",
            "    `$p -and [System.IO.Path]::IsPathRooted(`$p) -and -not `$before.ContainsKey(`$p) -and",
            "    ([System.IO.Path]::GetFullPath(`$p)).StartsWith(`$tempRoot, `$comparison)",
            "})",
            "[pscustomobject]@{",
            "    Failed = `$result.FailedCount",
            "    PassedCount = `$result.PassedCount",
            "    PassedName = @(`$result.Passed | ForEach-Object { `$_.ExpandedPath }) -join ';'",
            "    ResidueCount = `$newResidue.Count",
            "    ResiduePath = @(`$newResidue | ForEach-Object { `$_.Path }) -join ';'",
            "} | ConvertTo-Json -Compress"
        ) -join "`n" | Set-Content -LiteralPath $childScript

        $childState = (& ((Get-Command pwsh -CommandType Application | Select-Object -First 1).Source) -NoProfile -File $childScript | Select-Object -Last 1) | ConvertFrom-Json
        # Execution proof first: the residue check is meaningful only if the staged-import probe
        # really ran and passed - a run that never imported a staged module has nothing to clean.
        $childState.Failed | Should -Be 0 -Because "the staged-import probe must complete cleanly"
        $childState.PassedCount | Should -Be 1 -Because "exactly the one tagged staged-import probe runs in the child"
        $childState.PassedName | Should -BeLike "*composes the overlay by default, overriding a custom base SCHEMA_PACKAGES*" -Because "the passing test must be the staged-import probe itself"
        $childState.ResidueCount | Should -Be 0 -Because "every instance staged under this run's recorded workspaces must be unloaded before the file hands the session back (residue: $($childState.ResiduePath))"
    }
}
