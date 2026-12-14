# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

[CmdLetBinding()]
<#
    .SYNOPSIS
        Automation script for running build operations from the command line.

    .DESCRIPTION
        Provides automation of the following tasks:

        * Clean: runs `dotnet clean`
        * Build: runs `dotnet build` with several implicit steps
          (clean, restore, inject version information).
        * UnitTest: executes NUnit tests in projects named `*.UnitTests`, which
          do not connect to a database.
        * E2ETest: executes NUnit tests in EdFi.DataManagementService.Tests.E2E, which
          runs the API in an isolated Docker environment and executes API Calls.
        * InstanceE2ETest: executes instance management E2E tests in
          EdFi.InstanceManagement.Tests.E2E, which require special setup with route
          qualifiers and multiple databases. Without -TestFilter the run excludes the
          identity plugin slice (Category!=instance-management-identity-plugin), which
          needs a plugin mounted into the DMS container; to run it, see the "Identity
          plugin slice" section of src/dms/tests/EdFi.InstanceManagement.Tests.E2E/README.md.
        * IntegrationTest: executes NUnit test in projects named `*.IntegrationTests`,
          which connect to a database.
        * BuildAndPublish: build and publish with `dotnet publish`
        * Package: builds NuGet packages. The DMS API application, SchemaTools, and DocumentCacheAdmin packages are packed at -DMSVersion; the custom-validation, plugin contract, and identity contract packages are packed at the version each declares in its own project and ignore -DMSVersion. The identity contract package is published like the others. Use -PackageTarget to build only one package.
        * Push: uploads a NuGet package to the NuGet feed.
        * DockerBuild: builds a Docker image from source code
        * DockerRun: runs the Docker image that was built from source code
        * Run: starts the application
        * StartEnvironment: starts the Docker environment for DMS
    .EXAMPLE
        .\build-dms.ps1 build -Configuration Release -Version "2.0" -BuildCounter 45

        Overrides the default build configuration (Debug) to build in release
        mode with assembly version 2.0.45.

    .EXAMPLE
        .\build-dms.ps1 unittest

        Output: test results displayed in the console and saved to XML files.

    .EXAMPLE
        .\build-dms.ps1 InstanceE2ETest -Configuration Release

        Starts Docker environment with route qualifiers, configures test databases,
        and runs instance management E2E tests. With no -TestFilter the identity plugin
        slice is excluded; see the "Identity plugin slice" section of
        src/dms/tests/EdFi.InstanceManagement.Tests.E2E/README.md to run it.

    .EXAMPLE
        .\build-dms.ps1 push -NuGetApiKey $env:nuget_key -PackageFile .\EdFi.Api.8.0.0.nupkg
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'False positive')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Build entry script intentionally writes operator progress and status output to the console.')]
param(
    # Command to execute, defaults to "Build".
    [string]
    [ValidateSet("Clean", "Restore", "Build", "BuildAndPublish", "UnitTest", "E2ETest", "InstanceE2ETest", "IntegrationTest", "Coverage", "Package", "Push", "DockerBuild", "DockerRun", "Run", "StartEnvironment")]
    $Command = "Build",

    # Assembly and package version number for the Data Management Service. The
    # current package number is configured in the build automation tool and
    # passed to this script.
    [string]
    $DMSVersion = "8.0.0",

    # .NET project build configuration, defaults to "Debug". Options are: Debug, Release.
    [string]
    [ValidateSet("Debug", "Release")]
    $Configuration = "Debug",

    # Selects which NuGet package(s) the Package command builds.
    [string]
    [ValidateSet("All", "Api", "SchemaTools", "CustomValidation", "DocumentCacheAdmin", "Plugins", "Identity")]
    $PackageTarget = "All",

    # When set, `dotnet restore` runs with `--locked-mode`, failing the build if a committed
    # packages.lock.json is out of sync. The release/publish build and the relational scheduled
    # build pass this so published packages come from the committed lock graph; the PR
    # `verify-lock-files` gate enforces lock consistency separately. Ordinary build/test jobs and
    # local builds leave it off (see docs/NUGET-LOCK-FILES.md).
    [switch]
    $LockedMode,

    [bool]
    $DryRun = $false,

    # Ed-Fi's official NuGet package feed for package download and distribution.
    [string]
    $EdFiNuGetFeed = "https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json",

    # API key for accessing the feed above. Only required with with the Push
    # command.
    [string]
    $NuGetApiKey,

    # Full path of a package file to push to the NuGet feed. Optional, only
    # applies with the Push command. If not set, then the script looks for a
    # NuGet package corresponding to the provided $DMSVersion and $BuildCounter.
    [string]
    $PackageFile,

    # Only required with local builds and testing.
    [switch]
    $IsLocalBuild,

    # Only required with E2E testing.
    [switch]
    $UsePublishedImage,

    # Only required with E2E testing.
    [switch]
    $SkipDockerBuild,

    # Run the E2E routes against compiled output that already exists instead of building it here.
    # Off by default, so the documented direct commands stay self-sufficient: E2ETest and
    # InstanceE2ETest provision their databases with CLIs built on demand, and InstanceE2ETest builds
    # its test project. CI sets it, because those jobs extract the shared build artifact first and
    # rebuilding it is the cost the artifact exists to remove.
    [switch]
    $UsePrebuiltOutput,

    # Opts into the seed phase after the stack starts. For StartEnvironment, forwarded to the
    # bootstrap wrapper so it uses the documented API-based seed path. E2ETest rejects this switch
    # because its database is reset and provisioned by provision-e2e-database.ps1 before tests run.
    [switch]
    $LoadSeedData,

    [switch] $EnableKafkaCdc,
    [string] $CdcSettingsPath,
    [string] $CdcBindingStatePath,

    # Database engine backing the stack. Used by StartEnvironment (forwarded to the bootstrap
    # wrapper) and by E2ETest (forwarded through the E2E orchestration to the engine-aware
    # start/configure/provision leaf scripts). When omitted it is normalized to postgresql, which is
    # behavior-compatible with the prior PostgreSQL-only flow.
    [string]
    [ValidateSet("postgresql", "mssql")]
    $DatabaseEngine,

    # Redirects the CMS (Configuration Service) database to a dedicated edfi_configurationservice
    # database instead of sharing the DMS datastore database. Used by StartEnvironment only,
    # forwarded unchanged to the bootstrap wrapper and on to the start script. Supported on both
    # database engines.
    [switch]
    $SeparateConfigDatabase,

    # Restore mode, StartEnvironment only: restores the DMS datastore from a trusted
    # database-template package of this kind before services start. Forwarded unchanged to the
    # bootstrap wrapper, which owns every restore-mode preflight and exclusion. build-dms adds
    # one refusal of its own: -LoadSeedData, because restore mode's supplemental seed needs a
    # -SeedTemplate or -SeedDataPath that build-dms does not expose.
    [string]
    [ValidateSet("Minimal", "Populated")]
    $RestoreTemplate,

    # Restore mode, StartEnvironment only: explicit local package source directory (must hold
    # exactly one matching template .nupkg plus its sibling attestation document). Normalized
    # against the caller's working directory before the wrapper is invoked from
    # eng/docker-compose, then forwarded unchanged; the wrapper enforces that it requires
    # -RestoreTemplate.
    [string]
    $PackageDirectory,

    # Identity provider type
    [string]
    [ValidateSet("keycloak", "self-contained")]
    $IdentityProvider="self-contained",

    # Environment file for docker-compose operations
    [string]
    $EnvironmentFile="./.env.e2e",

    # Optional E2E-only environment overlay. Its keys replace matching values from
    # -EnvironmentFile before data-standard and database-engine overlays are applied.
    [string]
    $EnvironmentOverlayFile,

    # Optional test filter for dotnet test operations. A leading @ on a category is stripped, also
    # inside | and parenthesized groups. E2E scenarios tagged @MssqlOnly or @PostgresqlOnly run on
    # one engine only, so each E2E lane excludes the other engine's tag:
    #   PostgreSQL shard:       (Category=@e2e-ci-shard-N)&(Category!=@MssqlOnly)
    #   PostgreSQL DS 6.1:      (Category=@StandardVersion-6_1)&(Category!=@MssqlOnly)
    #   Partition sizing:       (Category=@CursorPartitionSizing)&(Category!=@MssqlOnly)
    #   SQL Server:             (Category=@MssqlRepresentative|Category=@MssqlOnly)&(Category!=@PostgresqlOnly)
    #   SQL Server DS 6.1:      (Category=@StandardVersion-6_1)&(Category!=@PostgresqlOnly)
    [string]
    $TestFilter,

    # E2ETest with -IdentityProvider keycloak only: after the DMS E2E tests, while the stack is still up,
    # runs the Configuration Service's DMS projection reader against it (the reader project's
    # KeycloakReader category) and guards its TRX.
    [switch]
    $RunDmsProjectionReaderKeycloakE2E,

    # Optional Ed-Fi Data Standard version. Forwarded to the start scripts, which compose the
    # matching .env.ds<NN> overlay onto -EnvironmentFile. Omit for the default (DS 5.2).
    [string]
    [ValidateSet("5.2", "6.1")]
    $DataStandardVersion
)

# Check script-level bindings before imports or dispatch: even explicit false/empty CDC inputs
# must not silently enter a build command that cannot perform the CDC admission handoff.
$cdcParametersSupplied = @(
    foreach ($parameterName in @('EnableKafkaCdc', 'CdcSettingsPath', 'CdcBindingStatePath')) {
        if ($PSBoundParameters.ContainsKey($parameterName)) { "-$parameterName" }
    }
)
if ($Command -ne 'E2ETest' -and $cdcParametersSupplied.Count -gt 0) {
    throw "Command '$Command' does not support CDC parameters: $($cdcParametersSupplied -join ', '). These parameters require E2ETest. For initial bootstrap, use eng/docker-compose/bootstrap-local-dms.ps1 or bootstrap-published-dms.ps1 with their existing CDC inputs."
}

# The Keycloak reader run needs the single-tenant DMS E2E stack in Keycloak mode, so it is refused before
# anything starts for any other command or identity provider.
if ($RunDmsProjectionReaderKeycloakE2E -and ($Command -ne 'E2ETest' -or $IdentityProvider -ne 'keycloak')) {
    throw "-RunDmsProjectionReaderKeycloakE2E requires the E2ETest command with -IdentityProvider keycloak; got '$Command' with -IdentityProvider $IdentityProvider."
}
# Splatted into the E2ETest dispatch only when set, so a run without it dispatches exactly as before.
$keycloakReaderDispatchArguments = if ($RunDmsProjectionReaderKeycloakE2E) { @{ RunDmsProjectionReaderKeycloakE2E = $true } } else { @{} }

# Captured here (script scope) rather than at the point of use: $PSBoundParameters inside the
# Invoke-Main script block below reflects that block's own bindings, not this script's, so the
# ContainsKey check has to run in this scope while the top-level $PSBoundParameters is populated.
$dataStandardVersionSupplied = $PSBoundParameters.ContainsKey('DataStandardVersion')
# Whether -EnvironmentFile was supplied at the top level. InstanceE2ETest defaults to the route-context
# env file when omitted, so it must not inherit the standard suite's ./.env.e2e default.
$environmentFileSupplied = $PSBoundParameters.ContainsKey('EnvironmentFile')

$solutionRoot = "$PSScriptRoot/src/dms"
$defaultSolution = "$solutionRoot/EdFi.DataManagementService.sln"
$applicationRoot = "$solutionRoot/frontend"
$clisRoot = "$solutionRoot/clis"
$coreRoot = "$solutionRoot/core"
$projectName = "EdFi.DataManagementService.Frontend.AspNetCore"
$schemaDownloaderProjectName = "EdFi.DataManagementService.ApiSchemaDownloader"
$schemaToolsProjectName = "EdFi.DataManagementService.SchemaTools"
$documentCacheAdminProjectName = "EdFi.DataManagementService.DocumentCacheAdmin"
$packageName = "EdFi.Api"
$schemaToolsPackageName = "EdFi.Api.SchemaTools"
$customValidationPackageName = "EdFi.Api.CustomValidation"
$customValidationProjectName = "EdFi.DataManagementService.CustomValidation"
$pluginsPackageName = "EdFi.Api.Plugins"
$pluginsProjectName = "EdFi.Api.Plugins"
$pluginsRoot = "$PSScriptRoot/src/plugins"
$identityPackageName = "EdFi.Api.Identity"
# The InstanceE2ETest slice that needs a plugin mounted into the DMS container. An unfiltered
# InstanceE2ETest run excludes it, because its first step fails without the plugin environment file.
$instanceIdentityPluginExcludedFilter = "Category!=instance-management-identity-plugin"
$identityProjectName = "EdFi.DataManagementService.Identity"
$documentCacheAdminPackageName = "EdFi.Api.DocumentCacheAdmin"
$testResults = "$PSScriptRoot/TestResults"
#Coverage
$thresholdCoverage = 58
$coverageOutputFile = "coverage.cobertura.xml"
$targetDir = "coveragereport"

$maintainers = "Ed-Fi Alliance, LLC and contributors"

Import-Module -Name "$PSScriptRoot/eng/build-helpers.psm1" -Force
Import-Module -Name "$PSScriptRoot/eng/docker-compose/effective-schema-hash.psm1" -Force
Import-Module -Name "$PSScriptRoot/package-helpers.psm1" -Force
# The E2E setup wrappers' schema-settings guard and container-environment reader. This script calls
# both directly rather than through helpers of its own: its gated call sites pass the guard's -Enabled
# parameter, so there is one implementation, one name, and nothing defined here for a setup wrapper's
# own call to bind instead of the module's export.
#
# Without -Force, the same rule this module applies to its own nested imports: -Force removes a module
# before re-importing it and removal is session-wide, so an already-loaded instance is reused instead.
# This import can therefore only ADD command resolution, never take it away from a setup wrapper this
# script invokes in-process.
Import-Module -Name "$PSScriptRoot/eng/docker-compose/dms-schema-environment.psm1"

function DotNetClean {
    Invoke-Execute { dotnet clean $defaultSolution -c $Configuration --nologo -v minimal }
}

function Restore {
    Invoke-Execute {
        $restoreArgs = @()
        if ($LockedMode) { $restoreArgs += "--locked-mode" }
        dotnet restore $defaultSolution --verbosity:normal @restoreArgs
    }
}

function SetDMSAssemblyInfo {
    Invoke-Execute {
        $assembly_version = $DMSVersion

        Invoke-RegenerateFile "$solutionRoot/Directory.Build.props" @"
<Project>
    <!-- This file is generated by the build script. -->
    <PropertyGroup>
        <TreatWarningsAsErrors>True</TreatWarningsAsErrors>
        <ErrorLog>results.sarif,version=2.1</ErrorLog>
        <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
        <Product>Ed-Fi API</Product>
        <Authors>$maintainers</Authors>
        <Company>$maintainers</Company>
        <Copyright>Copyright © ${(Get-Date).year)} Ed-Fi Alliance</Copyright>
        <VersionPrefix>$assembly_version</VersionPrefix>
        <VersionSuffix></VersionSuffix>
    </PropertyGroup>
    <ItemGroup>
        <PackageReference Include="Microsoft.CodeAnalysis.CSharp.CodeStyle">
            <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
            <PrivateAssets>all</PrivateAssets>
        </PackageReference>
        <PackageReference Include="SonarAnalyzer.CSharp">
            <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
            <PrivateAssets>all</PrivateAssets>
        </PackageReference>
    </ItemGroup>
</Project>
"@
    }
}

function Compile {
    Invoke-Execute {

        dotnet build $defaultSolution -c $Configuration --nologo --no-restore
    }
}

function PublishApi {
    Invoke-Execute {
        $project = "$applicationRoot/$projectName/"
        $outputPath = "$project/publish"
        # --no-restore: reuse the restore from Invoke-Build (which honors -LockedMode) instead of
        # letting publish run a second, unlocked restore that would bypass the lock graph.
        dotnet publish $project -c $Configuration -o $outputPath --nologo --no-restore
    }
}

function PublishCliApiDownloader {
    Invoke-Execute {
        $schemaDownloaderProject = "$clisRoot/$schemaDownloaderProjectName/"
        $outputPath = "$schemaDownloaderProject/publish"
        dotnet publish $schemaDownloaderProject -c $Configuration -o $outputPath --nologo --no-restore
    }
}

function SetAuthenticationServiceURL {
    param (
        # E2E test directory
        [string]
        $E2EDirectory
    )
    if ($env:DMS_TOKEN_CONTRACT_PROXY_ACTIVE -eq "1") {
        # The launcher scopes AppSettings__AuthenticationService to the test process. Leave the
        # compiled settings intact so later prebuilt runs cannot inherit the removed proxy URL.
        return
    }
    $appSettingsPath = Join-Path -Path $E2EDirectory -ChildPath "appsettings.json"
    $json = Get-Content $appSettingsPath -Raw | ConvertFrom-Json
    if ($IdentityProvider -eq  "self-contained") {
        $json.AuthenticationService ="http://ed-fi-api-config:8081/connect/token"
    }
    else {
        $json.AuthenticationService = "http://dms-keycloak:8080/realms/edfi/protocol/openid-connect/token"
    }
    $json | ConvertTo-Json -Depth 32 | Set-Content $appSettingsPath
}

function Resolve-E2EEnvironmentFilePath {
    param(
        [string]
        $Path
    )

    if ([System.IO.Path]::IsPathRooted($Path)) {
        if (-not (Test-Path $Path)) {
            throw "Environment file not found: $Path"
        }

        return [System.IO.Path]::GetFullPath($Path)
    }

    $candidatePaths = @(
        $Path,
        (Join-Path (Get-Location) $Path),
        (Join-Path $PSScriptRoot $Path),
        (Join-Path (Join-Path $PSScriptRoot "eng/docker-compose") $Path)
    )

    foreach ($candidatePath in $candidatePaths) {
        if (Test-Path $candidatePath) {
            return [System.IO.Path]::GetFullPath([string](Resolve-Path $candidatePath))
        }
    }

    throw "Environment file not found: $Path"
}

function Get-E2ETestResultSuffix {
    param(
        [string]
        $TestFilter
    )

    $normalizedTestFilter = ConvertTo-NormalizedTestFilter -TestFilter $TestFilter

    if ([string]::IsNullOrWhiteSpace($TestFilter)) {
        return "e2e"
    }

    if ($normalizedTestFilter -match '(?i)\b(?:TestCategory|Category)\s*=\s*e2e-ci-shard-(\d+)\b') {
        return "e2e-shard-$($Matches[1])"
    }

    if ($normalizedTestFilter -match '(?i)\b(?:TestCategory|Category)\s*=\s*DocumentCacheHostedHappyPath\b') {
        return "e2e-document-cache"
    }

    return "filtered"
}

function ConvertTo-NormalizedTestFilter {
    param(
        [string]
        $TestFilter
    )

    if ([string]::IsNullOrWhiteSpace($TestFilter)) {
        return $TestFilter
    }

    $normalizedTestFilter = $TestFilter
    $normalizedTestFilter = $normalizedTestFilter -replace 'TestCategory\s*!=\s*@', 'TestCategory!='
    $normalizedTestFilter = $normalizedTestFilter -replace 'TestCategory\s*=\s*@', 'TestCategory='
    $normalizedTestFilter = $normalizedTestFilter -replace 'TestCategory\s*!~\s*@', 'TestCategory!~'
    $normalizedTestFilter = $normalizedTestFilter -replace 'TestCategory\s*~\s*@', 'TestCategory~'
    $normalizedTestFilter = $normalizedTestFilter -replace 'Category\s*!=\s*@', 'Category!='
    $normalizedTestFilter = $normalizedTestFilter -replace 'Category\s*=\s*@', 'Category='
    $normalizedTestFilter = $normalizedTestFilter -replace 'Category\s*!~\s*@', 'Category!~'
    $normalizedTestFilter = $normalizedTestFilter -replace 'Category\s*~\s*@', 'Category~'

    return $normalizedTestFilter
}

function Get-E2ETestEnvironmentContext {
    param(
        [string]
        $EnvironmentFile,

        [string]
        $EnvironmentOverlayFile,

        [string]
        $TestFilter,

        # Database engine backing the E2E stack. "postgresql" (default) or "mssql". An empty value
        # is normalized to postgresql so an omitted top-level -DatabaseEngine is behavior-compatible.
        [string]
        $DatabaseEngine = "postgresql",

        # Selects the DMS container name the test process targets, via Get-E2EStartupPhasePlan.
        # Compose names the container from the project and service unless a compose file sets
        # container_name, which only the local one does.
        [switch]
        $UsePublishedImage
    )

    $resolvedDatabaseEngine =
        if ([string]::IsNullOrWhiteSpace($DatabaseEngine)) { "postgresql" } else { $DatabaseEngine }

    $environmentFilePath = Resolve-E2EEnvironmentFilePath -Path $EnvironmentFile
    $originalEnvironmentFilePath = $environmentFilePath

    Import-Module -Name "$PSScriptRoot/eng/docker-compose/env-utility.psm1" -Force
    Import-Module -Name "$PSScriptRoot/eng/Dms-Management.psm1" -Force
    # Shared Compose-equivalent resolver so the E2E target database honours an ambient
    # E2E_DATABASE_NAME override exactly like provision-e2e-database.ps1's destructive reset does.
    Import-Module -Name "$PSScriptRoot/eng/docker-compose/database-safety.psm1" -Force

    # Single resolution point for the standard suite: compose an explicit feature overlay first,
    # then the data-standard overlay (.env.ds<NN>), then the database-engine overlay (.env.mssql).
    # Every downstream consumer - relational provisioning, configure, DMS startup, the test process,
    # and teardown - reads the one resolved file. With no feature overlay or -DataStandardVersion,
    # those steps return the input unchanged; for postgresql the engine step is also a no-op.
    if (-not [string]::IsNullOrWhiteSpace($EnvironmentOverlayFile)) {
        $environmentOverlayPath = Resolve-E2EEnvironmentFilePath -Path $EnvironmentOverlayFile
        $overlayFileName = [System.IO.Path]::GetFileName($environmentOverlayPath)
        $overlaySuffix = $overlayFileName -replace '^\.env\.?', ''
        if ([string]::IsNullOrWhiteSpace($overlaySuffix)) {
            $overlaySuffix = "overlay"
        }

        $derivedEnvironmentFileName = "$([System.IO.Path]::GetFileName($environmentFilePath)).$overlaySuffix"
        $derivedEnvironmentFilePath = Join-Path `
            (Join-Path "$PSScriptRoot/eng/docker-compose" ".derived") `
            $derivedEnvironmentFileName
        $environmentFilePath = New-DataStandardDerivedEnvFile `
            -BaseEnvironmentFile $environmentFilePath `
            -OverlayEnvironmentFile $environmentOverlayPath `
            -TargetPath $derivedEnvironmentFilePath
    }

    $environmentFilePath = Resolve-DataStandardEnvironmentFile `
        -DataStandardVersion $DataStandardVersion `
        -BaseEnvironmentFile $environmentFilePath `
        -DockerComposeRoot "$PSScriptRoot/eng/docker-compose"
    $environmentFilePath = Resolve-DatabaseEngineEnvironmentFile `
        -DatabaseEngine $resolvedDatabaseEngine `
        -BaseEnvironmentFile $environmentFilePath `
        -DockerComposeRoot "$PSScriptRoot/eng/docker-compose"

    $environmentValues = ReadValuesFromEnvFile $environmentFilePath
    # Resolve the E2E database name with Docker Compose precedence (an ambient process/shell value
    # wins over the env file), the same rule provision-e2e-database.ps1 applies before its
    # destructive reset - so the CMS data store, the test process, and the reset/provision phase
    # all target one database.
    $e2eDatabaseName = Get-ComposeResolvedEnvValue -EnvironmentValues $environmentValues -Name "E2E_DATABASE_NAME"

    if ([string]::IsNullOrWhiteSpace($e2eDatabaseName)) {
        throw "E2E_DATABASE_NAME must be set in '$environmentFilePath' or the process environment so the DMS E2E database can be reset and provisioned before tests run."
    }

    # The Snapshot derivative's database, provisioned with the same DDL as the primary and left empty.
    $e2eSnapshotDatabaseName = Get-ComposeResolvedEnvValue -EnvironmentValues $environmentValues -Name "E2E_SNAPSHOT_DATABASE_NAME"

    if ([string]::IsNullOrWhiteSpace($e2eSnapshotDatabaseName)) {
        throw "E2E_SNAPSHOT_DATABASE_NAME must be set in '$environmentFilePath' or the process environment so the DMS E2E snapshot derivative has a provisioned database."
    }

    if ($e2eSnapshotDatabaseName -eq $e2eDatabaseName) {
        throw "E2E_SNAPSHOT_DATABASE_NAME must differ from E2E_DATABASE_NAME; a snapshot pointing at the primary database cannot be told apart from it."
    }

    # Build the two opaque connection strings once from the resolved environment: host-side
    # admin/reset access and the Docker-network Configuration Service registration string. Both carry
    # the same custom credentials/ports/database from the resolved env. They contain secrets and are
    # never written to host output; they flow to the test process via Invoke-WithE2ETestProcessContext.
    $connectionStrings = New-E2EDataStoreConnectionStrings `
        -DatabaseEngine $resolvedDatabaseEngine `
        -EnvironmentValues $environmentValues `
        -DatabaseName $e2eDatabaseName

    # The same Docker-network registration form for the snapshot database. The test harness registers
    # it as the Snapshot derivative of the data store it creates, so the string has to be reachable
    # from the DMS container exactly like the primary one.
    $snapshotConnectionStrings = New-E2EDataStoreConnectionStrings `
        -DatabaseEngine $resolvedDatabaseEngine `
        -EnvironmentValues $environmentValues `
        -DatabaseName $e2eSnapshotDatabaseName

    # One decision point for the DMS container name, shared with the Docker phases: the restamp
    # harness copies the API schema out of that container and stops/starts it, so the name the test
    # process gets has to be the one Compose actually created.
    $startupPhasePlan = Get-E2EStartupPhasePlan `
        -DatabaseEngine $resolvedDatabaseEngine `
        -UsePublishedImage:$UsePublishedImage

    return [pscustomobject]@{
        EnvironmentFile = $environmentFilePath
        OriginalEnvironmentFile = $originalEnvironmentFilePath
        ShouldProvisionE2EDatabase = $true
        DataStoreDatabaseName = $e2eDatabaseName
        SnapshotDatabaseName = $e2eSnapshotDatabaseName
        DatabaseEngine = $resolvedDatabaseEngine
        DataStoreAdminConnectionString = $connectionStrings.AdminConnectionString
        DataStoreConnectionString = $connectionStrings.RegistrationConnectionString
        DataStoreSnapshotConnectionString = $snapshotConnectionStrings.RegistrationConnectionString
        DmsContainerName = $startupPhasePlan.DmsContainerName
        TestResultSuffix = Get-E2ETestResultSuffix -TestFilter $TestFilter
    }
}

function Invoke-WithE2ETestProcessContext {
    param(
        [pscustomobject]
        $E2ETestSettings,

        [scriptblock]
        $Action
    )

    # Capture existence independently from value for every variable this context mutates. PowerShell
    # retains empty and whitespace-valued environment variables (Test-Path Env:<name> is true), so a
    # value-only check would convert an existing empty/whitespace variable into an unset one on
    # restore. Existence + verbatim value preserves the unset-versus-valued distinction exactly.
    $previousDataStoreDatabaseNameExists = Test-Path Env:AppSettings__DataStoreDatabaseName
    $previousDataStoreDatabaseName = $env:AppSettings__DataStoreDatabaseName
    $previousDatabaseEngineExists = Test-Path Env:AppSettings__DatabaseEngine
    $previousDatabaseEngine = $env:AppSettings__DatabaseEngine
    $previousDataStoreAdminConnectionStringExists = Test-Path Env:AppSettings__DataStoreAdminConnectionString
    $previousDataStoreAdminConnectionString = $env:AppSettings__DataStoreAdminConnectionString
    $previousDataStoreConnectionStringExists = Test-Path Env:AppSettings__DataStoreConnectionString
    $previousDataStoreConnectionString = $env:AppSettings__DataStoreConnectionString
    $previousDataStoreSnapshotConnectionStringExists = Test-Path Env:AppSettings__DataStoreSnapshotConnectionString
    $previousDataStoreSnapshotConnectionString = $env:AppSettings__DataStoreSnapshotConnectionString
    $previousDmsContainerNameExists = Test-Path Env:AppSettings__DmsContainerName
    $previousDmsContainerName = $env:AppSettings__DmsContainerName
    $previousE2EEnvironmentFileExists = Test-Path Env:DMS_E2E_ENVIRONMENT_FILE
    $previousE2EEnvironmentFile = $env:DMS_E2E_ENVIRONMENT_FILE
    $previousNodeOptionsExists = Test-Path Env:NODE_OPTIONS
    $previousNodeOptions = $env:NODE_OPTIONS

    try {
        if ([string]::IsNullOrWhiteSpace($E2ETestSettings.DataStoreDatabaseName)) {
            throw "AppSettings__DataStoreDatabaseName must be set for the DMS E2E test process."
        }

        # The representation-restamp harness copies the API schema out of the DMS container and
        # stops/starts it by name, and the name differs by image mode. Fail here rather than let the
        # harness fall back to its local-image default and target a container that does not exist.
        if ([string]::IsNullOrWhiteSpace($E2ETestSettings.DmsContainerName)) {
            throw "AppSettings__DmsContainerName must be set for the DMS E2E test process."
        }

        $env:AppSettings__DataStoreDatabaseName = $E2ETestSettings.DataStoreDatabaseName
        $env:AppSettings__DmsContainerName = $E2ETestSettings.DmsContainerName
        # Engine and the two opaque connection strings for the C# harness (host-side admin/reset
        # access and the Docker-network registration string). The values contain secrets and are set
        # into the environment only; they are never written to host output.
        $env:AppSettings__DatabaseEngine = $E2ETestSettings.DatabaseEngine
        $env:AppSettings__DataStoreAdminConnectionString = $E2ETestSettings.DataStoreAdminConnectionString
        $env:AppSettings__DataStoreConnectionString = $E2ETestSettings.DataStoreConnectionString
        $env:AppSettings__DataStoreSnapshotConnectionString = $E2ETestSettings.DataStoreSnapshotConnectionString
        $env:DMS_E2E_ENVIRONMENT_FILE = $E2ETestSettings.EnvironmentFile
        Remove-Item Env:NODE_OPTIONS -ErrorAction SilentlyContinue
        & $Action
    }
    finally {
        # Restore each variable to its exact prior state: re-create with the verbatim prior value
        # (including empty/whitespace) when it existed, otherwise remove it.
        if ($previousDataStoreDatabaseNameExists) {
            $env:AppSettings__DataStoreDatabaseName = $previousDataStoreDatabaseName
        }
        else {
            Remove-Item Env:AppSettings__DataStoreDatabaseName -ErrorAction SilentlyContinue
        }

        if ($previousDatabaseEngineExists) {
            $env:AppSettings__DatabaseEngine = $previousDatabaseEngine
        }
        else {
            Remove-Item Env:AppSettings__DatabaseEngine -ErrorAction SilentlyContinue
        }

        if ($previousDataStoreAdminConnectionStringExists) {
            $env:AppSettings__DataStoreAdminConnectionString = $previousDataStoreAdminConnectionString
        }
        else {
            Remove-Item Env:AppSettings__DataStoreAdminConnectionString -ErrorAction SilentlyContinue
        }

        if ($previousDataStoreSnapshotConnectionStringExists) {
            $env:AppSettings__DataStoreSnapshotConnectionString = $previousDataStoreSnapshotConnectionString
        }
        else {
            Remove-Item Env:AppSettings__DataStoreSnapshotConnectionString -ErrorAction SilentlyContinue
        }
        if ($previousDataStoreConnectionStringExists) {
            $env:AppSettings__DataStoreConnectionString = $previousDataStoreConnectionString
        }
        else {
            Remove-Item Env:AppSettings__DataStoreConnectionString -ErrorAction SilentlyContinue
        }

        if ($previousDmsContainerNameExists) {
            $env:AppSettings__DmsContainerName = $previousDmsContainerName
        }
        else {
            Remove-Item Env:AppSettings__DmsContainerName -ErrorAction SilentlyContinue
        }

        if ($previousE2EEnvironmentFileExists) {
            $env:DMS_E2E_ENVIRONMENT_FILE = $previousE2EEnvironmentFile
        }
        else {
            Remove-Item Env:DMS_E2E_ENVIRONMENT_FILE -ErrorAction SilentlyContinue
        }

        if ($previousNodeOptionsExists) {
            $env:NODE_OPTIONS = $previousNodeOptions
        }
        else {
            Remove-Item Env:NODE_OPTIONS -ErrorAction SilentlyContinue
        }
    }
}

function Stop-DockerEnvironment {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end, so partial ShouldProcess support would create misleading no-op behavior.')]
    param(
        [string]
        $EnvironmentFilePath,

        [string]
        $IdentityProvider,

        [ValidateSet("postgresql", "mssql")]
        [string]
        $DatabaseEngine = "postgresql",

        [switch]
        $RemoveBootstrap,

        [switch]
        $UseEnvironmentFileSchemaSettings
    )

    Invoke-Execute {
        try {
            Push-Location "$PSScriptRoot/eng/docker-compose"
            # Both compose projects bind-mount the same .bootstrap workspace, and each primitive removes it
            # after its own successful down. Only the last down may remove it: otherwise this local down
            # deletes the workspace the dms-published project's DMS services are still bind-mounting, and a
            # failing published down leaves a stopped-but-not-torn-down stack with no workspace to retry
            # against. The published down below still performs the removal on the success path, because an
            # absent project's down exits 0.
            Invoke-WithDmsEnvironmentFileSchemaAuthority -Enabled:$UseEnvironmentFileSchemaSettings -Action {
                ./start-local-dms.ps1 -EnvironmentFile $EnvironmentFilePath -EnableConfig -IdentityProvider $IdentityProvider -DatabaseEngine $DatabaseEngine -d -v -RemoveBootstrap:$false
            }
            Invoke-WithDmsEnvironmentFileSchemaAuthority -Enabled:$UseEnvironmentFileSchemaSettings -Action {
                ./start-published-dms.ps1 -EnvironmentFile $EnvironmentFilePath -EnableConfig -IdentityProvider $IdentityProvider -DatabaseEngine $DatabaseEngine -d -v -RemoveBootstrap:$RemoveBootstrap
            }
        }
        finally {
            Pop-Location
        }
    }
}

function RunTests {
    param (
        # File search filter
        [string]
        $Filter,

        # Optional dotnet test filter
        [string]
        $TestFilter,

        # Optional suffix for trx output name
        [string]
        $ResultNameSuffix
    )

    # Unit tests are collected in one run so coverage can be measured across the whole set. Every
    # other filter runs assembly by assembly.
    if ($Filter.Equals("*.Tests.Unit")) {
        RunUnitTestsWithCoverage
        return
    }

    # @() because the pipeline hands back a bare FileInfo when exactly one assembly matches, and the
    # loop below has to be able to treat the result as a collection either way.
    $testAssemblies = @(
        Get-RequiredTestAssembly -SolutionRoot $solutionRoot -Filter $Filter -Configuration $Configuration |
            Sort-Object -Property { $_.Name.Length }
    )
    $normalizedTestFilter = ConvertTo-NormalizedTestFilter -TestFilter $TestFilter

    Write-Output "Tests Assemblies List"
    Write-Output $testAssemblies
    Write-Output "End Tests Assemblies List"

    if (-not [string]::IsNullOrWhiteSpace($normalizedTestFilter) -and $normalizedTestFilter -ne $TestFilter) {
        Write-Output "Normalized test filter for VSTest: '$TestFilter' -> '$normalizedTestFilter'"
    }

    if (-not (Test-Path $testResults)) {
        New-Item -ItemType Directory -Path $testResults -Force | Out-Null
    }

    $testAssemblies | ForEach-Object {
        Write-Output "Executing: dotnet test $($_)"

        $target = $_.FullName

        $fileNameNoExt = $_.Name.subString(0, $_.Name.length - 4)
        $trxFileName =
            if ([string]::IsNullOrWhiteSpace($ResultNameSuffix)) {
                "$fileNameNoExt.trx"
            }
            else {
                "$fileNameNoExt.$ResultNameSuffix.trx"
            }

        $trxFilePath = Join-Path $testResults $trxFileName

        # Set Query Handler for E2E tests
        if ($Filter -like "*E2E*") {
            $dirPath = Split-Path -parent $($_)
            SetAuthenticationServiceURL($dirPath)
        }

        $dotNetTestArguments = @(
            $target,
            "--no-build",
            "--no-restore",
            "-v",
            "normal",
            "--logger",
            "trx;LogFileName=$trxFilePath",
            "--logger",
            "console",
            "--nologo"
        )

        if (-not [string]::IsNullOrWhiteSpace($normalizedTestFilter)) {
            $dotNetTestArguments += @("--filter", $normalizedTestFilter)
        }

        Invoke-Execute {
            dotnet test @dotNetTestArguments
        }
    }
}

function RunUnitTestsWithCoverage {
    # One `dotnet test` over a generated solution filter covering every *.Tests.Unit project.
    #
    # What this replaces: each assembly was wrapped in coverlet.console, which rewrote every DLL in
    # that project's output directory on disk, ran the tests, then restored the directory - once per
    # assembly, accumulating into a coverage.json that grew each pass. The threshold was applied only
    # to whichever assembly happened to sort last by name length, and a failure in any assembly
    # aborted the run before the later ones executed. The collector instruments in-process instead,
    # the whole set runs even when one project fails, and the threshold is applied once to the merged
    # total.
    $unitTestProjects = @(
        Get-RequiredUnitTestProject -SolutionRoot $solutionRoot -Filter "*.Tests.Unit" |
            Sort-Object -Property Name
    )

    Write-Output "Unit Test Projects List"
    Write-Output $unitTestProjects
    Write-Output "End Unit Test Projects List"

    if (-not (Test-Path $testResults)) {
        New-Item -ItemType Directory -Path $testResults -Force | Out-Null
    }

    $collectorOutput = Join-Path $testResults "unit-coverage"
    $mergedOutput = Join-Path $testResults "unit-coverage-merged"

    foreach ($staleDirectory in @($collectorOutput, $mergedOutput)) {
        if (Test-Path $staleDirectory) {
            # A report left by an earlier run would otherwise be merged into this one's total.
            Remove-Item -LiteralPath $staleDirectory -Recurse -Force
        }
    }

    if (Test-Path $coverageOutputFile) {
        # Cleared up front so a run that fails before the merge cannot leave the previous run's
        # report behind, where the workflow's hashFiles check and Coverage would read it as this
        # run's result.
        Remove-Item -LiteralPath $coverageOutputFile -Force
    }

    $solutionFilterPath = Join-Path $testResults "dms-unit-tests.slnf"
    $solutionFilterContent = ConvertTo-SolutionFilterContent `
        -SolutionPath ([System.IO.Path]::GetRelativePath($testResults, $defaultSolution)) `
        -ProjectPath @(
            $unitTestProjects | ForEach-Object {
                [System.IO.Path]::GetRelativePath($solutionRoot, $_.FullName)
            }
        )

    # The filter is generated rather than tracked so it cannot drift from the projects on disk.
    [System.IO.File]::WriteAllText(
        $solutionFilterPath,
        $solutionFilterContent,
        [System.Text.UTF8Encoding]::new($false)
    )

    Invoke-Execute {
        dotnet test $solutionFilterPath `
            --configuration $Configuration `
            --no-build `
            --no-restore `
            --blame `
            --collect:"XPlat Code Coverage" `
            --settings "$PSScriptRoot/eng/ci/coverlet.runsettings" `
            --results-directory $collectorOutput `
            --logger "trx" `
            --logger "console" `
            --nologo
    }

    # A runtime datacollector failure does not fail dotnet test - that project's report just never
    # exists - and the merge below only fails when it finds zero reports, so the count is asserted
    # here to keep the threshold from being evaluated against a silently shifted total.
    Assert-CoverageReportPerProject `
        -CollectorOutputPath $collectorOutput `
        -ExpectedProjectName @($unitTestProjects | ForEach-Object { $_.Name })

    # Each switch and its value must be ONE argument. A `--` earlier in a native command's arguments
    # puts PowerShell's parser into a mode where `-name:"value"` is emitted as two arguments,
    # `-name:` and the value, and ReportGenerator then reports "No report files specified" for an
    # invocation that looks correct. Quoting the whole `-name:value` token is what keeps it together.
    #
    # The reports glob is single-level for the same reason Assert-CoverageReportPerProject only
    # counts first-level directories: the trx logger copies every report a second time, deeper,
    # under <trx name>/In/<machine>/, and a recursive ** would merge each report twice.
    Invoke-Execute {
        dotnet tool run reportgenerator -- `
            "-reports:$collectorOutput/*/coverage.cobertura.xml" `
            "-targetdir:$mergedOutput" `
            "-reporttypes:Cobertura"
    }

    # $coverageOutputFile is relative, so this lands beside the caller exactly where the previous
    # driver left it - which is what the workflow's hashFiles check and `build-dms.ps1 Coverage`
    # both look for.
    Copy-Item -LiteralPath (Join-Path $mergedOutput "Cobertura.xml") -Destination $coverageOutputFile -Force

    $measured = Assert-CoverageThreshold -Path $coverageOutputFile -Threshold $thresholdCoverage

    Write-Output "Coverage: line $($measured.LinePercentage)%, branch $($measured.BranchPercentage)% (threshold $($measured.Threshold)%)"
}

function UnitTests {
    Invoke-Execute { RunTests -Filter "*.Tests.Unit" }
}

function IntegrationTests {
    Invoke-Execute { RunTests -Filter "*.Tests.Integration" }
}

function Invoke-WithE2EIdentityEnvironment {
    param(
        [Parameter(Mandatory)]
        [string] $EnvironmentFile,

        [Parameter(Mandatory)]
        [ValidateSet("keycloak", "self-contained")]
        [string] $IdentityProvider,

        [Parameter(Mandatory)]
        [scriptblock] $Action
    )

    Import-Module -Name "$PSScriptRoot/eng/docker-compose/env-utility.psm1" -Force
    $environmentValues = ReadValuesFromEnvFile $EnvironmentFile
    $prefix = if ($IdentityProvider -eq "keycloak") { "KEYCLOAK" } else { "SELF_CONTAINED" }
    # Keycloak's issuer (DMS_JWT_AUTHORITY) differs from the in-network URL the Configuration
    # Service calls; self-contained uses one value for both.
    $configAuthorityKey = if ($IdentityProvider -eq "keycloak") { "CONFIGURATION_SERVICE_IDENTITY_AUTHORITY" } else { "DMS_JWT_AUTHORITY" }
    foreach ($key in 'OAUTH_TOKEN_ENDPOINT', 'DMS_JWT_AUTHORITY', 'DMS_JWT_METADATA_ADDRESS', $configAuthorityKey | Select-Object -Unique) {
        $sourceKey = "${prefix}_$key"
        if ([string]::IsNullOrWhiteSpace($environmentValues[$sourceKey])) {
            throw "Required identity setting '$sourceKey' is missing or blank in '$EnvironmentFile' for provider '$IdentityProvider'."
        }
    }
    # Match startup's provider-specific endpoint selection. Startup restores its temporary values;
    # tests that recreate DMS with Compose must receive the selected identity settings explicitly.
    $identityEnvironment = @{
        CONFIGURATION_SERVICE_IDENTITY_PROVIDER = $IdentityProvider
        OAUTH_TOKEN_ENDPOINT = $environmentValues["${prefix}_OAUTH_TOKEN_ENDPOINT"]
        DMS_JWT_AUTHORITY = $environmentValues["${prefix}_DMS_JWT_AUTHORITY"]
        DMS_JWT_METADATA_ADDRESS = $environmentValues["${prefix}_DMS_JWT_METADATA_ADDRESS"]
        CONFIGURATION_SERVICE_IDENTITY_AUTHORITY = $environmentValues["${prefix}_$configAuthorityKey"]
    }
    $previousEnvironment = @{}
    foreach ($name in $identityEnvironment.Keys) {
        $previousEnvironment[$name] = @{
            Exists = Test-Path -LiteralPath "Env:$name"
            Value = [Environment]::GetEnvironmentVariable($name)
        }
    }

    try {
        foreach ($name in $identityEnvironment.Keys) {
            Set-Item -LiteralPath "Env:$name" -Value $identityEnvironment[$name]
        }
        & $Action
    }
    finally {
        foreach ($name in $identityEnvironment.Keys) {
            $previous = $previousEnvironment[$name]
            if ($previous.Exists) {
                Set-Item -LiteralPath "Env:$name" -Value $previous.Value
            }
            else {
                Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
            }
        }
    }
}

function RunE2E {
    param(
        [string]
        $TestFilter,

        [pscustomobject]
        $E2ETestSettings,

        [Parameter(Mandatory)]
        [ValidateSet("keycloak", "self-contained")]
        [string] $IdentityProvider,

        # Runs the DMS projection reader's Keycloak fixture after the tests, in the same identity and
        # process context, while the stack is still up.
        [switch] $RunDmsProjectionReaderKeycloakE2E
    )

    # Run only the standard E2E tests, excluding instance management tests
    # Instance management tests require special setup (route qualifiers, additional databases)
    # and should be run separately using the instance management test scripts
    # DMS-1606 provider fixtures need a dedicated proxy + endpoint overlay. Keep them out of ordinary
    # local runs, including explicit full-suite filters. The launcher sets the marker only while
    # the proxy and endpoint overlay are active, and selects root/qualified cases explicitly.
    $effectiveTestFilter = $TestFilter
    if ($env:DMS_TOKEN_CONTRACT_PROXY_ACTIVE -ne '1') {
        $fixtureExclusions = '(Category!=@TokenContractProxy)&(Category!=@TokenContractQualified)'
        $effectiveTestFilter = if ([string]::IsNullOrWhiteSpace($TestFilter)) {
            $fixtureExclusions
        }
        else {
            "($TestFilter)&$fixtureExclusions"
        }
    }

    Invoke-WithE2EIdentityEnvironment -EnvironmentFile $E2ETestSettings.EnvironmentFile -IdentityProvider $IdentityProvider -Action {
        Invoke-WithE2ETestProcessContext -E2ETestSettings $E2ETestSettings -Action {
            Invoke-Execute {
                RunTests `
                    -Filter "EdFi.DataManagementService.Tests.E2E" `
                    -TestFilter $effectiveTestFilter `
                    -ResultNameSuffix $E2ETestSettings.TestResultSuffix
            }

            if ($RunDmsProjectionReaderKeycloakE2E) {
                Invoke-WithDmsProjectionReaderKeycloakContext -E2ETestSettings $E2ETestSettings -Action {
                    RunDmsProjectionReaderE2E -Keycloak
                }
            }
        }
    }
}

function Invoke-WithDmsProjectionReaderKeycloakContext {
    <#
    .SYNOPSIS
        Runs -Action with the KEYCLOAK_READER_E2E_* inputs of the DMS projection reader's Keycloak fixture, taken
        from the values this E2E run already uses: the DMS and Configuration Service host URLs and the
        Configuration Service admin client from the environment file (as the Instance reader run takes them), the
        DMS JWT authority the identity environment set as the expected issuer, and the engine and Docker-network
        data-store connection string the E2E test process receives. Each variable's prior state is restored.
        Values are secret-bearing and never written to output.
    #>
    param(
        [Parameter(Mandatory)]
        [pscustomobject]
        $E2ETestSettings,

        [Parameter(Mandatory)]
        [scriptblock]
        $Action
    )

    Import-Module -Name "$PSScriptRoot/eng/docker-compose/env-utility.psm1" -Force
    $environmentValues = ReadValuesFromEnvFile $E2ETestSettings.EnvironmentFile
    $identityClientSecrets = Resolve-IdentityClientSecretConfiguration -EnvValues $environmentValues

    $variables = [ordered]@{
        "KEYCLOAK_READER_E2E_DMS_BASE_URL"                 = [string](Resolve-DockerLocalDmsBaseUrl -EnvValues $environmentValues)
        "KEYCLOAK_READER_E2E_CONFIG_SERVICE_URL"           = [string](Resolve-CmsBaseUrl -EnvValues $environmentValues)
        "KEYCLOAK_READER_E2E_CONFIG_ADMIN_CLIENT_ID"       = "DmsConfigurationService"
        "KEYCLOAK_READER_E2E_CONFIG_ADMIN_CLIENT_SECRET"   = [string]$identityClientSecrets.DmsConfigurationServiceClientSecret
        "KEYCLOAK_READER_E2E_EXPECTED_ISSUER"              = [string]$env:DMS_JWT_AUTHORITY
        "KEYCLOAK_READER_E2E_DATABASE_ENGINE"              = [string]$E2ETestSettings.DatabaseEngine
        "KEYCLOAK_READER_E2E_DATA_STORE_CONNECTION_STRING" = [string]$E2ETestSettings.DataStoreConnectionString
    }

    $missing = @($variables.Keys | Where-Object { [string]::IsNullOrWhiteSpace($variables[$_]) })
    if ($missing.Count -gt 0) {
        throw "DMS projection reader Keycloak E2E inputs could not be resolved: $($missing -join ', ')."
    }

    $previousState = @{}
    foreach ($name in $variables.Keys) {
        $previousState[$name] = [pscustomobject]@{
            Existed = (Test-Path -LiteralPath "Env:$name")
            Value   = [System.Environment]::GetEnvironmentVariable($name)
        }
    }

    try {
        foreach ($name in $variables.Keys) {
            Set-Item -LiteralPath "Env:$name" -Value $variables[$name]
        }

        & $Action
    }
    finally {
        foreach ($name in $variables.Keys) {
            if ($previousState[$name].Existed) {
                Set-Item -LiteralPath "Env:$name" -Value $previousState[$name].Value
            }
            else {
                Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
            }
        }
    }
}

function Invoke-E2EDatabaseProvisioning {
    param(
        [pscustomobject]
        $E2ETestSettings
    )

    try {
        Push-Location "$PSScriptRoot/eng/docker-compose"
        $provisionOutput = @()
        # Provisioning otherwise restores and rebuilds ApiSchemaDownloader and SchemaTools - and
        # through SchemaTools' project references, Core and Backend.Ddl - inside every E2E job that
        # just downloaded exactly that output. Left on for a direct local run, which has no artifact
        # to reuse.
        ./provision-e2e-database.ps1 `
            -EnvironmentFile $E2ETestSettings.EnvironmentFile `
            -DatabaseEngine $E2ETestSettings.DatabaseEngine `
            -Configuration $Configuration `
            -UsePrebuiltTools:$UsePrebuiltOutput 6>&1 |
            Tee-Object -Variable provisionOutput |
            ForEach-Object { Write-Host ([string]$_) }

        $provisionedEffectiveSchemaHash = Get-EffectiveSchemaHashFromOutput -Output $provisionOutput

        if ([string]::IsNullOrWhiteSpace($provisionedEffectiveSchemaHash)) {
            throw "E2E database provisioning completed without reporting an effective schema hash."
        }

        # The Snapshot derivative's database gets the same generated DDL and is then left empty, so a
        # snapshot-routed read is distinguishable from a plain read. Its effective schema hash must
        # match the primary's, otherwise a snapshot request would fail fingerprint validation instead
        # of returning the empty result the scenarios assert.
        $snapshotProvisionOutput = @()
        ./provision-e2e-database.ps1 `
            -EnvironmentFile $E2ETestSettings.EnvironmentFile `
            -DatabaseEngine $E2ETestSettings.DatabaseEngine `
            -DatabaseName $E2ETestSettings.SnapshotDatabaseName `
            -Configuration $Configuration 6>&1 |
            Tee-Object -Variable snapshotProvisionOutput |
            ForEach-Object { Write-Host ([string]$_) }

        $snapshotEffectiveSchemaHash = Get-EffectiveSchemaHashFromOutput -Output $snapshotProvisionOutput

        if ($snapshotEffectiveSchemaHash -ne $provisionedEffectiveSchemaHash) {
            throw "E2E snapshot database provisioning reported effective schema hash '$snapshotEffectiveSchemaHash', which differs from the primary E2E database's '$provisionedEffectiveSchemaHash'."
        }

        return $provisionedEffectiveSchemaHash
    }
    finally {
        Pop-Location
    }
}

function Write-DmsSchemaContainerEnvironment {
    param(
        [hashtable]
        $EnvironmentValues
    )

    Write-Output "DMS container schema environment:"
    foreach ($key in @(
            "AppSettings__Datastore",
            "AppSettings__ApiSchema__UseCustomPath",
            "AppSettings__ApiSchema__Path",
            "SCHEMA_PACKAGES"
        )) {
        if ($EnvironmentValues.ContainsKey($key)) {
            Write-Output "  $key = $($EnvironmentValues[$key])"
        }
        else {
            Write-Output "  $key = <not set>"
        }
    }
}

function Get-DmsRuntimeEffectiveSchemaHash {
    param(
        [string]
        $ContainerName,

        [datetime]
        $LogsSinceUtc = [datetime]::MinValue
    )

    $dockerLogArguments = @("logs")

    if ($LogsSinceUtc -ne [datetime]::MinValue) {
        $dockerLogArguments += @("--since", $LogsSinceUtc.ToUniversalTime().ToString("o"))
    }

    $dockerLogArguments += $ContainerName
    $dmsLogs = @(& docker @dockerLogArguments 2>&1)

    if ($LASTEXITCODE -ne 0) {
        throw "Unable to read Docker logs for container '$ContainerName'."
    }

    return Get-EffectiveSchemaHashFromOutput -Output $dmsLogs
}

function Assert-DmsRuntimeSchemaMatchesProvisionedDatabase {
    param(
        [string]
        $ProvisionedEffectiveSchemaHash,

        [string]
        $ContainerName,

        [datetime]
        $LogsSinceUtc = [datetime]::MinValue
    )

    Write-Output "Validating DMS runtime effective schema before E2E tests..."

    # The single container-environment reader, exported by the module imported at the top of this
    # script. This function used to carry its own copy under a different name; the two parsed the
    # same 'docker inspect --format {{json .Config.Env}}' output the same way and both failed closed,
    # so the copy only gave the next fix somewhere to land unnoticed.
    $environmentValues = Get-DmsContainerEnvironment -ContainerName $ContainerName
    Write-DmsSchemaContainerEnvironment -EnvironmentValues $environmentValues

    $dmsRuntimeEffectiveSchemaHash = Get-DmsRuntimeEffectiveSchemaHash `
        -ContainerName $ContainerName `
        -LogsSinceUtc $LogsSinceUtc

    Write-Output "Provisioned E2E effective schema hash: $ProvisionedEffectiveSchemaHash"
    Write-Output "DMS runtime effective schema hash: $dmsRuntimeEffectiveSchemaHash"

    if ([string]::IsNullOrWhiteSpace($dmsRuntimeEffectiveSchemaHash)) {
        docker logs --tail 120 $ContainerName 2>&1
        throw "DMS container '$ContainerName' did not report an effective schema hash before E2E tests."
    }

    if ($dmsRuntimeEffectiveSchemaHash -ne $ProvisionedEffectiveSchemaHash) {
        docker logs --tail 120 $ContainerName 2>&1
        throw "E2E setup mismatch: database was provisioned with effective schema hash '$ProvisionedEffectiveSchemaHash' but DMS runtime expects '$dmsRuntimeEffectiveSchemaHash'."
    }
}

function Start-DockerEnvironment {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end, so partial ShouldProcess support would create misleading no-op behavior.')]
    param (
        [switch]
        $UsePublishedImage,

        [switch]
        $SkipDockerBuild,

        [string]
        $IdentityProvider="self-contained",

        [string]
        $ResolvedEnvironmentFile,

        [string]
        $DataStoreDatabaseName = "",

        # Database engine backing the stack. "postgresql" (default) or "mssql". Forwarded to the
        # engine-aware start/configure leaf scripts and to teardown/failure cleanup.
        [string]
        $DatabaseEngine = "postgresql",

        [switch]
        $UseEnvironmentFileSchemaSettings,

        # Start only infrastructure + Configuration Service (via start-local-dms.ps1 -InfraOnly) and
        # defer the DMS container start to after E2E database provisioning. Used for the SQL Server
        # local-image E2E path, where the generated relational DDL must exist before DMS starts.
        [switch]
        $DeferDmsStart
    )

    $resolvedDatabaseEngine =
        if ([string]::IsNullOrWhiteSpace($DatabaseEngine)) { "postgresql" } else { $DatabaseEngine }

    $environmentFilePath =
        if ([string]::IsNullOrWhiteSpace($ResolvedEnvironmentFile)) {
            # Standalone entry points that bypass Get-E2ETestEnvironmentContext compose the overlays
            # here too, in the same order (data standard then engine); otherwise the configure step
            # below would read the raw base env file while DMS started on the selected data standard /
            # engine. The engine-aware leaf scripts re-compose idempotently.
            Import-Module -Name "$PSScriptRoot/eng/docker-compose/env-utility.psm1" -Force
            $baseEnvironmentFilePath = Resolve-E2EEnvironmentFilePath -Path $EnvironmentFile
            $dataStandardResolvedPath = Resolve-DataStandardEnvironmentFile `
                -DataStandardVersion $DataStandardVersion `
                -BaseEnvironmentFile $baseEnvironmentFilePath `
                -DockerComposeRoot "$PSScriptRoot/eng/docker-compose"
            Resolve-DatabaseEngineEnvironmentFile `
                -DatabaseEngine $resolvedDatabaseEngine `
                -BaseEnvironmentFile $dataStandardResolvedPath `
                -DockerComposeRoot "$PSScriptRoot/eng/docker-compose"
        }
        else {
            # Already composed by Get-E2ETestEnvironmentContext; use as-is (no double-composition).
            $ResolvedEnvironmentFile
        }

    if (-not $SkipDockerBuild -and -not $UsePublishedImage) {
        Invoke-Step { DockerBuild }
    }

    Stop-DockerEnvironment `
        -EnvironmentFilePath $environmentFilePath `
        -IdentityProvider $IdentityProvider `
        -DatabaseEngine $resolvedDatabaseEngine `
        -RemoveBootstrap `
        -UseEnvironmentFileSchemaSettings:$UseEnvironmentFileSchemaSettings

    Invoke-Execute {
        try {
            Push-Location "$PSScriptRoot/eng/docker-compose"
            # Choose the startup script by image mode. start-local-dms.ps1 and start-published-dms.ps1
            # share the -InfraOnly/-DmsOnly phase contract, so the deferred sequence is identical.
            $startupScriptPath = if ($UsePublishedImage) { "./start-published-dms.ps1" } else { "./start-local-dms.ps1" }

            if ($DeferDmsStart) {
                # SQL Server (either image mode) requires the generated DDL before DMS starts: bring up
                # only infrastructure + Configuration Service now, then create the data store. DMS is
                # started after provisioning by Initialize-E2EDatabase -StartDmsAfterProvisioning
                # (mirrors setup-local-dms.ps1's InfraOnly -> configure -> provision -> DmsOnly sequence).
                Invoke-WithDmsEnvironmentFileSchemaAuthority -Enabled:$UseEnvironmentFileSchemaSettings -Action {
                    & $startupScriptPath -InfraOnly -EnvironmentFile $environmentFilePath -EnableConfig -IdentityProvider $IdentityProvider -DatabaseEngine $resolvedDatabaseEngine -AddExtensionSecurityMetadata
                }
                # Neither start-published-dms.ps1 -InfraOnly nor start-local-dms.ps1 -InfraOnly creates a
                # data store; create it explicitly for both image modes so provisioning and DMS startup
                # find the instance in CMS.
                ./configure-local-data-store.ps1 -EnvironmentFile $environmentFilePath -DataStoreDatabaseName $DataStoreDatabaseName -DatabaseEngine $resolvedDatabaseEngine
            }
            elseif ($UsePublishedImage) {
                # Published image, PostgreSQL: full start. start-published-dms.ps1 creates the data store
                # internally from -DataStoreDatabaseName.
                Invoke-WithDmsEnvironmentFileSchemaAuthority -Enabled:$UseEnvironmentFileSchemaSettings -Action {
                    & $startupScriptPath -EnvironmentFile $environmentFilePath -EnableConfig -IdentityProvider $IdentityProvider -DatabaseEngine $resolvedDatabaseEngine -AddExtensionSecurityMetadata -DataStoreDatabaseName $DataStoreDatabaseName
                }
            }
            else {
                # Local image, PostgreSQL: start-local-dms.ps1 is infrastructure-lifecycle-only as of
                # DMS-1153 and no longer accepts -LoadSeedData.
                #
                # This flow is intentionally outside the bootstrap-manifest contract: the
                # -RemoveBootstrap teardown above guarantees no manifest is staged, so the claims-ready
                # gate is skipped. The DMS container restarts until the configure step below lands the
                # data store (restart: unless-stopped).
                Invoke-WithDmsEnvironmentFileSchemaAuthority -Enabled:$UseEnvironmentFileSchemaSettings -Action {
                    & $startupScriptPath -EnvironmentFile $environmentFilePath -EnableConfig -IdentityProvider $IdentityProvider -DatabaseEngine $resolvedDatabaseEngine -AddExtensionSecurityMetadata
                }

                # start-local-dms.ps1 no longer creates a default data store (DMS-1153 de-scope);
                # create it explicitly so DMS startup finds an instance in CMS.
                ./configure-local-data-store.ps1 -EnvironmentFile $environmentFilePath -DataStoreDatabaseName $DataStoreDatabaseName -DatabaseEngine $resolvedDatabaseEngine
            }
        }
        finally {
            Pop-Location
        }
    }
}

function Start-BootstrapDockerEnvironment {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end, so partial ShouldProcess support would create misleading no-op behavior.')]
    param (
        [switch]
        $UsePublishedImage,

        [switch]
        $SkipDockerBuild,

        [switch]
        $LoadSeedData,

        # Forwarded to the bootstrap wrapper only when supplied, so the wrapper's own default
        # ("postgresql") governs when this is omitted. Validated against
        # ValidateSet("postgresql", "mssql") at the top-level parameter; left as a plain string
        # here so forwarding an unset (null) value from the caller does not trip validation.
        [string]
        $DatabaseEngine,

        [string]
        $IdentityProvider="self-contained",

        # Forwarded to the bootstrap wrapper unchanged; see the top-level parameter for semantics.
        [switch]
        $SeparateConfigDatabase,

        # Forwarded to the bootstrap wrapper only when the caller explicitly supplied it (see
        # $dataStandardVersionSupplied), so the wrapper's own default-composition behavior governs
        # when it is absent.
        [string]
        $DataStandardVersion,

        [switch]
        $DataStandardVersionSupplied,

        # Restore mode: forwarded to the bootstrap wrapper only when supplied; the wrapper owns
        # every restore-mode preflight and exclusion except the -LoadSeedData refusal below.
        # Plain strings so forwarding an unset value from the caller does not trip validation.
        [string]
        $RestoreTemplate,

        [string]
        $PackageDirectory
    )

    # The wrapper accepts restore plus -LoadSeedData only with an explicit -SeedTemplate or
    # -SeedDataPath, which StartEnvironment does not expose, so the combination could only fail
    # later. Refuse it here, before any image build, teardown, or bootstrap work.
    if (-not [string]::IsNullOrWhiteSpace($RestoreTemplate) -and $LoadSeedData) {
        throw "StartEnvironment does not support -RestoreTemplate with -LoadSeedData: restore mode's supplemental API seed needs an explicit -SeedTemplate or -SeedDataPath, which build-dms.ps1 does not expose. Run eng/docker-compose/bootstrap-local-dms.ps1 (or bootstrap-published-dms.ps1) with -RestoreTemplate, -LoadSeedData, and -SeedTemplate or -SeedDataPath, or omit -LoadSeedData. Nothing was built, stopped, or started."
    }

    $environmentFilePath = Resolve-E2EEnvironmentFilePath -Path $EnvironmentFile

    # Normalize -PackageDirectory against the CALLER's working directory now: the wrapper is
    # invoked from eng/docker-compose below, where a relative source path would resolve wrongly.
    if (-not [string]::IsNullOrWhiteSpace($PackageDirectory) -and -not [System.IO.Path]::IsPathRooted($PackageDirectory)) {
        $PackageDirectory = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $PackageDirectory))
    }

    $effectiveDatabaseEngine =
        if ([string]::IsNullOrWhiteSpace($DatabaseEngine)) {
            "postgresql"
        }
        else {
            $DatabaseEngine
        }

    $restoreModeRequested = (-not [string]::IsNullOrWhiteSpace($RestoreTemplate)) -or
        (-not [string]::IsNullOrWhiteSpace($PackageDirectory))

    # In restore mode the image build is handed to the wrapper, which runs it only after the
    # package is authenticated, staged, and cross-checked against the candidate workspace, so a
    # rejected package never triggers Docker activity. It runs from the caller's location, as
    # DockerBuild's relative src/dms path expects.
    $restoreImageBuild = $null
    if (-not $SkipDockerBuild -and -not $UsePublishedImage) {
        if ($restoreModeRequested) {
            $restoreImageBuildLocation = (Get-Location).Path
            $restoreImageBuild = {
                Push-Location -LiteralPath $restoreImageBuildLocation
                try {
                    Invoke-Step { DockerBuild }
                }
                finally {
                    Pop-Location
                }
            }
        }
        else {
            Invoke-Step { DockerBuild }
        }
    }

    # A restore-SHAPED invocation must NOT be preceded by this teardown: Stop-DockerEnvironment
    # delegates to start-*-dms.ps1 -d -v, which deletes the database volumes before the restore
    # package has been resolved, authenticated, staged, or cross-checked. Destroying data on the
    # strength of an unproven package is exactly what the restore branch's fail-closed ordering
    # exists to prevent, so the wrapper's own stop-proof sequence owns that decision instead: it
    # refuses a running stack without deleting volumes or workspaces.
    #
    # EITHER restore input suppresses the teardown, not just -RestoreTemplate. -PackageDirectory
    # alone is an invalid restore request, but the wrapper is what rejects it ("-PackageDirectory
    # requires -RestoreTemplate"), and that rejection happens after this point - so gating on
    # -RestoreTemplate alone still deleted the datastore for a mistyped restore command. Skipping
    # the teardown for both inputs keeps every restore-mode rule wrapper-owned; build-dms.ps1
    # stays thin and duplicates no validation.
    if (-not $restoreModeRequested) {
        Stop-DockerEnvironment `
            -EnvironmentFilePath $environmentFilePath `
            -IdentityProvider $IdentityProvider `
            -DatabaseEngine $effectiveDatabaseEngine
    }

    Invoke-Execute {
        try {
            Push-Location "$PSScriptRoot/eng/docker-compose"

            $bootstrapArgs = @{
                EnvironmentFile = $environmentFilePath
                EnableConfig = $true
                IdentityProvider = $IdentityProvider
                AddExtensionSecurityMetadata = $true
            }

            if ($LoadSeedData) {
                $bootstrapArgs.LoadSeedData = $true
            }

            if ($DatabaseEngine) {
                $bootstrapArgs.DatabaseEngine = $DatabaseEngine
            }

            if ($SeparateConfigDatabase) {
                $bootstrapArgs.SeparateConfigDatabase = $true
            }

            if ($DataStandardVersionSupplied) {
                $bootstrapArgs.DataStandardVersion = $DataStandardVersion
            }

            if (-not [string]::IsNullOrWhiteSpace($RestoreTemplate)) {
                $bootstrapArgs.RestoreTemplate = $RestoreTemplate
            }

            if (-not [string]::IsNullOrWhiteSpace($PackageDirectory)) {
                $bootstrapArgs.PackageDirectory = $PackageDirectory
            }

            if ($null -ne $restoreImageBuild) {
                $bootstrapArgs.RestoreImageBuild = $restoreImageBuild
            }

            Invoke-WithDmsEnvironmentFileSchemaAuthority -Action {
                if ($UsePublishedImage) {
                    ./bootstrap-published-dms.ps1 @bootstrapArgs
                }
                else {
                    ./bootstrap-local-dms.ps1 @bootstrapArgs
                }
            }
        }
        finally {
            Pop-Location
        }
    }
}

function Initialize-E2EDatabase {
    param(
        [pscustomobject]
        $E2ETestSettings,

        [switch]
        $UsePublishedImage,

        [string]
        $IdentityProvider = "self-contained",

        # When set, DMS was not started with the stack (Start-DockerEnvironment -DeferDmsStart). Start it
        # now via start-local-dms.ps1 -DmsOnly, after the relational schema is provisioned, instead of
        # restarting an already-running container. Used for the SQL Server local-image E2E path, which
        # requires the generated DDL before DMS starts (mirrors setup-local-dms.ps1's DmsOnly phase).
        [switch]
        $StartDmsAfterProvisioning
    )

    # Resolved once by Get-E2EStartupPhasePlan and carried on the context, so the restart target
    # here, the schema assertion below, and the name the test process exports cannot drift apart.
    $dmsContainerName = $E2ETestSettings.DmsContainerName

    $provisionedEffectiveSchemaHash = Invoke-E2EDatabaseProvisioning -E2ETestSettings $E2ETestSettings
    $dmsStartedAtUtc = [DateTime]::UtcNow.AddSeconds(-2)
    if ($StartDmsAfterProvisioning) {
        # DMS start was deferred so the generated SQL Server DDL exists first; start it now that the
        # relational schema is provisioned, using the image-appropriate startup script (both
        # start-local-dms.ps1 and start-published-dms.ps1 share the -DmsOnly phase). Reuses the same
        # environment file, engine, identity provider, and schema-settings gate as the -InfraOnly phase
        # in Start-DockerEnvironment.
        $startupScriptPath = if ($UsePublishedImage) { "./start-published-dms.ps1" } else { "./start-local-dms.ps1" }
        Invoke-Execute {
            try {
                Push-Location "$PSScriptRoot/eng/docker-compose"
                Invoke-WithDmsEnvironmentFileSchemaAuthority -Enabled:$E2ETestSettings.ShouldProvisionE2EDatabase -Action {
                    & $startupScriptPath -DmsOnly -EnvironmentFile $E2ETestSettings.EnvironmentFile -EnableConfig -IdentityProvider $IdentityProvider -DatabaseEngine $E2ETestSettings.DatabaseEngine -AddExtensionSecurityMetadata
                }
            }
            finally {
                Pop-Location
            }
        }
    }
    else {
        Restart-DmsContainer `
            -ContainerName $dmsContainerName `
            -Reason "discard cached datastore connection pools after E2E database reprovisioning"
    }
    Assert-DmsRuntimeSchemaMatchesProvisionedDatabase `
        -ProvisionedEffectiveSchemaHash $provisionedEffectiveSchemaHash `
        -ContainerName $dmsContainerName `
        -LogsSinceUtc $dmsStartedAtUtc
}

function E2ETests {
    param(
        [switch]
        $UsePublishedImage,

        [switch]
        $SkipDockerBuild,

        [switch]
        $LoadSeedData,

        [switch] $EnableKafkaCdc,
        [string] $CdcSettingsPath,
        [string] $CdcBindingStatePath,

        [string]
        $IdentityProvider="self-contained",

        [string]
        $TestFilter,

        [string]
        $EnvironmentOverlayFile,

        # Database engine backing the E2E stack. "postgresql" (default) or "mssql". Resolved once in
        # Get-E2ETestEnvironmentContext (empty is normalized to postgresql) and reused from the
        # returned context for every downstream step.
        [string]
        $DatabaseEngine = "postgresql",

        # Keycloak only (checked at script level): runs the DMS projection reader's Keycloak fixture after the
        # tests, inside RunE2E's identity and process context.
        [switch]
        $RunDmsProjectionReaderKeycloakE2E
    )

    # Passed on only when set, so a run without it calls RunE2E exactly as before.
    $keycloakReaderArguments = if ($RunDmsProjectionReaderKeycloakE2E) { @{ RunDmsProjectionReaderKeycloakE2E = $true } } else { @{} }

    if ($LoadSeedData) {
        throw "E2ETest -LoadSeedData is not supported after legacy backend removal. E2ETest resets and provisions E2E_DATABASE_NAME with provision-e2e-database.ps1 before tests run; use StartEnvironment -LoadSeedData or add a relational/API seed path instead."
    }

    $e2eTestSettings = Get-E2ETestEnvironmentContext `
        -EnvironmentFile $EnvironmentFile `
        -EnvironmentOverlayFile $EnvironmentOverlayFile `
        -TestFilter $TestFilter `
        -DatabaseEngine $DatabaseEngine `
        -UsePublishedImage:$UsePublishedImage

    Import-Module -Name "$PSScriptRoot/eng/docker-compose/e2e-cdc.psm1"
    if ($EnableKafkaCdc) {
        Invoke-Step {
            Invoke-E2ECdcSetup -EnvironmentFile $e2eTestSettings.EnvironmentFile `
                -OriginalEnvironmentFile $e2eTestSettings.OriginalEnvironmentFile `
                -DatabaseEngine $e2eTestSettings.DatabaseEngine -DatabaseName $e2eTestSettings.DataStoreDatabaseName `
                -SnapshotDatabaseName $e2eTestSettings.SnapshotDatabaseName `
                -CdcSettingsPath $CdcSettingsPath -CdcBindingStatePath $CdcBindingStatePath `
                -UsePublishedImage:$UsePublishedImage -SkipDockerBuild:$SkipDockerBuild `
                -Configuration $Configuration -UsePrebuiltTools:$UsePrebuiltOutput -IdentityProvider $IdentityProvider
        }
        Invoke-Step { RunE2E -TestFilter $TestFilter -E2ETestSettings $e2eTestSettings -IdentityProvider $IdentityProvider @keycloakReaderArguments }
        return
    }
    if ($CdcSettingsPath -or $CdcBindingStatePath) { throw 'CDC settings/state parameters require -EnableKafkaCdc.' }
    Assert-E2ECdcWorkspaceAvailable

    # Resolve the startup phase plan once (single decision point, unit-tested in
    # E2EEngineForwarding.Tests.ps1). SQL Server requires the generated relational DDL to exist before
    # DMS starts, so for MSSQL - in either image mode - start infrastructure + Configuration Service
    # only, configure the data store, provision the schema, then start DMS: the InfraOnly -> configure
    # -> provision -> DmsOnly sequence proven by setup-local-dms.ps1. PostgreSQL keeps its proven
    # full-stack start followed by a post-provisioning restart.
    Import-Module -Name "$PSScriptRoot/eng/Dms-Management.psm1" -Force
    $startupPlan = Get-E2EStartupPhasePlan -DatabaseEngine $e2eTestSettings.DatabaseEngine -UsePublishedImage:$UsePublishedImage
    $deferDmsStart = $startupPlan.DeferDmsStart

    Invoke-Step {
        Start-DockerEnvironment `
            -UsePublishedImage:$UsePublishedImage `
            -SkipDockerBuild:$SkipDockerBuild `
            -IdentityProvider $IdentityProvider `
            -ResolvedEnvironmentFile $e2eTestSettings.EnvironmentFile `
            -DataStoreDatabaseName $e2eTestSettings.DataStoreDatabaseName `
            -DatabaseEngine $e2eTestSettings.DatabaseEngine `
            -UseEnvironmentFileSchemaSettings:$e2eTestSettings.ShouldProvisionE2EDatabase `
            -DeferDmsStart:$deferDmsStart
    }

    Invoke-Step {
        Initialize-E2EDatabase `
            -E2ETestSettings $e2eTestSettings `
            -UsePublishedImage:$UsePublishedImage `
            -IdentityProvider $IdentityProvider `
            -StartDmsAfterProvisioning:$deferDmsStart
    }

    Invoke-Step { RunE2E -TestFilter $TestFilter -E2ETestSettings $e2eTestSettings -IdentityProvider $IdentityProvider @keycloakReaderArguments }
}

function Wait-ForConfigServiceAndClientRegistration {
    Write-Host "Waiting for Configuration Service and OpenIddict clients to be fully initialized..." -ForegroundColor Cyan
    $maxAttempts = 60
    $attempt = 0
    $ready = $false

    while (-not $ready -and $attempt -lt $maxAttempts) {
        $attempt++
        Write-Host "Checking if CMSAuthMetadataReadOnlyAccess client is registered (attempt $attempt/$maxAttempts)..." -ForegroundColor Yellow

        try {
            # Try to get a token using the CMSAuthMetadataReadOnlyAccess client
            $tokenEndpoint = "http://localhost:8081/connect/token"
            $body = @{
                client_id = "CMSAuthMetadataReadOnlyAccess"
                client_secret = "ValidClientSecret1234567890!Abcd"
                grant_type = "client_credentials"
                scope = "edfi_admin_api/authMetadata_readonly_access"
            }

            $response = Invoke-RestMethod -Uri $tokenEndpoint -Method Post -Body $body -ContentType "application/x-www-form-urlencoded" -ErrorAction Stop

            if ($response.access_token) {
                $ready = $true
                Write-Host "Configuration Service is ready and clients are registered!" -ForegroundColor Green
            }
        }
        catch {
            Write-Host "Configuration Service or clients not ready yet. Error: $($_.Exception.Message)" -ForegroundColor Yellow
        }

        if (-not $ready) {
            Start-Sleep -Seconds 2
        }
    }

    if (-not $ready) {
        throw "Configuration Service did not become ready with registered clients within the timeout period"
    }
}

function Restart-DmsContainer {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end, so partial ShouldProcess support would create misleading no-op behavior.')]
    param(
        [string]
        $ContainerName = "ed-fi-api",

        [string]
        $Reason = "refresh runtime state"
    )

    Write-Host "Restarting DMS container to $Reason..." -ForegroundColor Cyan

    docker restart $ContainerName

    Write-Host "Waiting for DMS to be ready..." -ForegroundColor Yellow
    Start-Sleep -Seconds 10

    # Wait for DMS health check
    $maxAttempts = 30
    $attempt = 0
    $ready = $false

    while (-not $ready -and $attempt -lt $maxAttempts) {
        $attempt++
        Write-Host "Checking DMS health (attempt $attempt/$maxAttempts)..." -ForegroundColor Yellow

        try {
            $response = Invoke-WebRequest -Uri "http://localhost:8080/health" -Method Get -TimeoutSec 5 -ErrorAction Stop
            if ($response.StatusCode -eq 200) {
                $ready = $true
                Write-Host "DMS is ready!" -ForegroundColor Green
            }
        }
        catch {
            Write-Host "DMS not ready yet" -ForegroundColor Yellow
        }

        if (-not $ready) {
            Start-Sleep -Seconds 2
        }
    }

    if (-not $ready) {
        throw "DMS container '$ContainerName' did not become ready within the timeout period"
    }
}

function Wait-ForPostgreSQL {
    Write-Host "Waiting for PostgreSQL to be ready..." -ForegroundColor Cyan
    $maxAttempts = 30
    $attempt = 0
    $ready = $false

    while (-not $ready -and $attempt -lt $maxAttempts) {
        $attempt++
        Write-Host "Checking PostgreSQL readiness (attempt $attempt/$maxAttempts)..." -ForegroundColor Yellow

        try {
            $null = docker exec dms-postgresql pg_isready -U postgres 2>&1
            if ($LASTEXITCODE -eq 0) {
                $ready = $true
                Write-Host "PostgreSQL is ready!" -ForegroundColor Green
            }
        }
        catch {
            Write-Host "PostgreSQL not ready yet: $_" -ForegroundColor Yellow
        }

        if (-not $ready) {
            Start-Sleep -Seconds 2
        }
    }

    if (-not $ready) {
        throw "PostgreSQL did not become ready within the timeout period"
    }
}

function Resolve-InstanceE2EBaseEnvironmentFile {
    <#
    .SYNOPSIS
    Resolves the Instance Management E2E base environment file, defaulting to the tracked
    route-context env file at the docker-compose root when no explicit file is supplied.

    .DESCRIPTION
    When -EnvironmentFile is empty (the InstanceE2ETest default), the tracked
    <docker-compose>/.env.routeContext.e2e is used so the documented repo-root entry point
    (./build-dms.ps1 InstanceE2ETest) works regardless of the caller's current working directory.
    An explicitly supplied path keeps the caller-relative (relative) or verbatim (absolute) contract
    of Resolve-LocalSettingsEnvironmentFile, whose repository-wide semantics are unchanged. A missing
    file fails fast.
    #>
    param(
        [string]
        $EnvironmentFile,

        [Parameter(Mandatory)]
        [string]
        $DockerComposeRoot
    )

    if ([string]::IsNullOrWhiteSpace($EnvironmentFile)) {
        $defaultRouteContextEnvironmentFile = Join-Path $DockerComposeRoot ".env.routeContext.e2e"
        if (-not (Test-Path -LiteralPath $defaultRouteContextEnvironmentFile -PathType Leaf)) {
            throw "Instance Management E2E default environment file not found: $defaultRouteContextEnvironmentFile"
        }
        return $defaultRouteContextEnvironmentFile
    }

    return Resolve-LocalSettingsEnvironmentFile -Path $EnvironmentFile -DockerComposeRoot $DockerComposeRoot
}

function Get-InstanceE2ETestEnvironmentContext {
    param(
        [string]
        $EnvironmentFile,

        # Database engine backing the Instance stack. "postgresql" (default) or "mssql". An empty
        # value is normalized to postgresql so an omitted top-level -DatabaseEngine is behavior-compatible.
        [string]
        $DatabaseEngine = "postgresql"
    )

    $resolvedDatabaseEngine =
        if ([string]::IsNullOrWhiteSpace($DatabaseEngine)) { "postgresql" } else { $DatabaseEngine }

    $dockerComposeRoot = "$PSScriptRoot/eng/docker-compose"
    Import-Module -Name "$dockerComposeRoot/env-utility.psm1" -Force
    Import-Module -Name "$dockerComposeRoot/database-safety.psm1" -Force
    Import-Module -Name "$PSScriptRoot/eng/Dms-Management.psm1" -Force

    # Single resolution point for the Instance suite: compose the data-standard overlay first, then the
    # database-engine overlay, so setup, provisioning, fixture registration, teardown, and the test
    # process all read the same resolved file. PostgreSQL and an omitted engine are behavior-compatible.
    $baseEnvironmentFile = Resolve-InstanceE2EBaseEnvironmentFile -EnvironmentFile $EnvironmentFile -DockerComposeRoot $dockerComposeRoot
    $resolvedEnvironmentFile = Resolve-DataStandardEnvironmentFile `
        -DataStandardVersion $DataStandardVersion `
        -BaseEnvironmentFile $baseEnvironmentFile `
        -DockerComposeRoot $dockerComposeRoot
    $resolvedEnvironmentFile = Resolve-DatabaseEngineEnvironmentFile `
        -DatabaseEngine $resolvedDatabaseEngine `
        -BaseEnvironmentFile $resolvedEnvironmentFile `
        -DockerComposeRoot $dockerComposeRoot
    $environmentValues = ReadValuesFromEnvFile $resolvedEnvironmentFile

    # Read the three route-context database names from the resolved environment; require three
    # non-empty distinct names and never fall back to a fixed name.
    $databaseNames = @(
        (Get-EnvValue -EnvValues $environmentValues -Name "INSTANCE_E2E_DATABASE_1_NAME"),
        (Get-EnvValue -EnvValues $environmentValues -Name "INSTANCE_E2E_DATABASE_2_NAME"),
        (Get-EnvValue -EnvValues $environmentValues -Name "INSTANCE_E2E_DATABASE_3_NAME")
    )

    for ($databaseIndex = 0; $databaseIndex -lt $databaseNames.Count; $databaseIndex++) {
        if ([string]::IsNullOrWhiteSpace($databaseNames[$databaseIndex])) {
            throw "INSTANCE_E2E_DATABASE_$($databaseIndex + 1)_NAME must be set in '$resolvedEnvironmentFile' so the Instance Management E2E route-context databases can be provisioned and registered."
        }
    }

    if (@($databaseNames | Sort-Object -Unique).Count -ne $databaseNames.Count) {
        throw "The three INSTANCE_E2E_DATABASE_*_NAME values must be distinct; got: $($databaseNames -join ', ')."
    }

    # Validate every route-context database name up front - safe characters, not a reserved system
    # database, and dedicated (never the primary or CMS database by name or by the database embedded
    # in the admin/CMS connection strings) - BEFORE any registration connection string is built and
    # BEFORE the setup script provisions anything, so an unsafe or shared name fails fast and can never
    # reach a DROP/CREATE. provision-e2e-database.ps1 re-checks each name when it provisions (defense in
    # depth); this is the earliest gate in the Instance flow. The file is first refused if Compose could
    # resolve a protected setting differently from the map the guard compares.
    Assert-UnambiguousProtectedDeclaration -EnvironmentFilePath $resolvedEnvironmentFile -EnvironmentValues $environmentValues
    foreach ($databaseName in $databaseNames) {
        Assert-E2EDatabaseIsDedicated `
            -EnvironmentValues $environmentValues `
            -EnvironmentFilePath $resolvedEnvironmentFile `
            -E2EDatabaseName $databaseName
    }

    # Docker-network registration connection string per database (dms-postgresql:5432 or
    # dms-mssql,1433), built once from the resolved credentials via the shared connection-string helper.
    # These carry secrets and are never written to host output.
    $registrationConnectionStrings = @(
        foreach ($databaseName in $databaseNames) {
            (New-E2EDataStoreConnectionStrings `
                    -DatabaseEngine $resolvedDatabaseEngine `
                    -EnvironmentValues $environmentValues `
                    -DatabaseName $databaseName).RegistrationConnectionString
        }
    )

    return [pscustomobject]@{
        EnvironmentFile               = $baseEnvironmentFile
        ResolvedEnvironmentFile       = $resolvedEnvironmentFile
        DatabaseEngine                = $resolvedDatabaseEngine
        DatabaseNames                 = $databaseNames
        RegistrationConnectionStrings = $registrationConnectionStrings
        EnvironmentValues             = $environmentValues
    }
}

function Register-InstanceE2EFixture {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end.')]
    param(
        [pscustomobject]
        $InstanceE2ESettings
    )

    Import-Module -Name "$PSScriptRoot/eng/docker-compose/env-utility.psm1" -Force
    Import-Module -Name "$PSScriptRoot/eng/Dms-Management.psm1" -Force

    $environmentValues = $InstanceE2ESettings.EnvironmentValues
    $cmsUrl = Resolve-CmsBaseUrl -EnvValues $environmentValues
    $bootstrapAdmin = Resolve-BootstrapAdminClient -EnvValues $environmentValues

    # Register the admin client (idempotent) and obtain a full-access token, mirroring
    # configure-local-data-store.ps1. Client id/secret and the token are never written to host output.
    Add-CmsClient `
        -CmsUrl $cmsUrl `
        -ClientId $bootstrapAdmin.ClientId `
        -ClientSecret $bootstrapAdmin.ClientSecret `
        -DisplayName "Instance E2E Fixture Administrator"
    $accessToken = Get-CmsToken `
        -CmsUrl $cmsUrl `
        -ClientId $bootstrapAdmin.ClientId `
        -ClientSecret $bootstrapAdmin.ClientSecret

    # Canonical fixture routes: three data stores under two tenants (255901/2024 and 255901/2025 under
    # Tenant_255901; 255902/2024 under Tenant_255902). Index maps to the resolved database/registration
    # string in $InstanceE2ESettings.
    $routeDefinitions = @(
        [pscustomobject]@{ TenantName = "Tenant_255901"; DistrictId = "255901"; SchoolYear = "2024"; Index = 0 },
        [pscustomobject]@{ TenantName = "Tenant_255901"; DistrictId = "255901"; SchoolYear = "2025"; Index = 1 },
        [pscustomobject]@{ TenantName = "Tenant_255902"; DistrictId = "255902"; SchoolYear = "2024"; Index = 2 }
    )
    $tenantOrder = @("Tenant_255901", "Tenant_255902")

    $tenants = @(
        foreach ($tenantName in $tenantOrder) {
            Add-Tenant -CmsUrl $cmsUrl -AccessToken $accessToken -TenantName $tenantName | Out-Null

            # Vendor Company is unique only within a tenant in CMS; each canonical fixture tenant
            # still registers a distinct, deterministic company name so the fixtures read clearly.
            $vendorId = Add-Vendor `
                -CmsUrl $cmsUrl `
                -AccessToken $accessToken `
                -Tenant $tenantName `
                -Company "Instance E2E Fixture Vendor $tenantName" `
                -NamespacePrefixes "uri://ed-fi.org"

            $tenantRoutes = @($routeDefinitions | Where-Object { $_.TenantName -eq $tenantName })

            # One structured route record per data store, capturing the CMS-assigned data-store id and
            # both route-context ids (districtId, schoolYear) alongside the resolved database name/index
            # this route is bound to. These records back the engine-neutral, non-secret route manifest.
            $routeRecords = @(
                foreach ($route in $tenantRoutes) {
                    $dataStoreId = Add-DataStore `
                        -CmsUrl $cmsUrl `
                        -AccessToken $accessToken `
                        -Tenant $tenantName `
                        -DataStoreType "District" `
                        -Name "Instance E2E $($route.DistrictId)/$($route.SchoolYear)" `
                        -ConnectionString $InstanceE2ESettings.RegistrationConnectionStrings[$route.Index] `
                        -DatabaseEngine $InstanceE2ESettings.DatabaseEngine

                    $districtContextId = Add-DataStoreContext -CmsUrl $cmsUrl -AccessToken $accessToken -Tenant $tenantName -DataStoreId $dataStoreId -ContextKey "districtId" -ContextValue $route.DistrictId
                    $schoolYearContextId = Add-DataStoreContext -CmsUrl $cmsUrl -AccessToken $accessToken -Tenant $tenantName -DataStoreId $dataStoreId -ContextKey "schoolYear" -ContextValue $route.SchoolYear

                    [pscustomobject]@{
                        TenantName          = $tenantName
                        DistrictId          = $route.DistrictId
                        SchoolYear          = $route.SchoolYear
                        DatabaseOrdinal     = $route.Index + 1
                        DatabaseName        = [string]$InstanceE2ESettings.DatabaseNames[$route.Index]
                        DataStoreId         = [long]$dataStoreId
                        DistrictContextId   = $districtContextId
                        SchoolYearContextId = $schoolYearContextId
                    }
                }
            )

            $dataStoreIds = @($routeRecords | ForEach-Object { $_.DataStoreId })
            $educationOrganizationIds = @($tenantRoutes | ForEach-Object { [long]$_.DistrictId } | Sort-Object -Unique)

            $application = Add-Application `
                -CmsUrl $cmsUrl `
                -AccessToken $accessToken `
                -Tenant $tenantName `
                -ApplicationName "Instance E2E $tenantName" `
                -ClaimSetName "E2E-NoFurtherAuthRequiredClaimSet" `
                -VendorId $vendorId `
                -EducationOrganizationIds $educationOrganizationIds `
                -DataStoreIds $dataStoreIds

            [pscustomobject]@{
                TenantName    = $tenantName
                VendorId      = $vendorId
                DataStoreIds  = $dataStoreIds
                Routes        = $routeRecords
                ApplicationId = $application.Id
                ClientKey     = $application.Key
                ClientSecret  = $application.Secret
            }
        }
    )

    # The endpoints and the Configuration Service system-admin credential the test processes use: the
    # DmsConfigurationService client the Reqnroll suite's SetupHooks authenticates as, with the secret the env
    # file registers it with. The DMS projection reader project (DMS-1440) provisions through them.
    $identityClientSecrets = Resolve-IdentityClientSecretConfiguration -EnvValues $environmentValues

    return [pscustomobject]@{
        Tenants                 = $tenants
        DataStoreIds            = @($tenants | ForEach-Object { $_.DataStoreIds } | ForEach-Object { $_ })
        ApplicationIds          = @($tenants | ForEach-Object { $_.ApplicationId })
        Routes                  = @($tenants | ForEach-Object { $_.Routes } | ForEach-Object { $_ })
        DmsBaseUrl              = Resolve-DockerLocalDmsBaseUrl -EnvValues $environmentValues
        ConfigServiceUrl        = $cmsUrl
        ConfigAdminClientId     = "DmsConfigurationService"
        ConfigAdminClientSecret = $identityClientSecrets.DmsConfigurationServiceClientSecret
    }
}

function Import-InstanceE2EProjectionReadClaimSet {
    <#
    .SYNOPSIS
        Imports, in one tenant, a claim set granting exactly Read on the DMS education organization projection claim,
        reads it back, and returns its id. CMS skips a claim missing from its hierarchy instead of rejecting the import,
        which would otherwise surface later as a 403 from DMS, so the export must show that one grant and nothing else.
    #>
    param(
        [Parameter(Mandatory)]
        [string]
        $CmsUrl,

        [Parameter(Mandatory)]
        [string]
        $AccessToken,

        [Parameter(Mandatory)]
        [string]
        $TenantName,

        [Parameter(Mandatory)]
        [string]
        $ClaimSetName
    )

    $projectionClaim = "http://ed-fi.org/identity/claims/services/educationOrganizationProjection"
    $headers = @{ Authorization = "Bearer $AccessToken"; Tenant = $TenantName }
    $body = ConvertTo-Json -Depth 6 -InputObject ([ordered]@{
            claimSetName   = $ClaimSetName
            resourceClaims = @(
                [ordered]@{
                    name      = "educationOrganizationProjection"
                    claimName = $projectionClaim
                    actions   = @([ordered]@{ name = "Read"; enabled = $true })
                }
            )
        })

    $imported = Invoke-WebRequest `
        -Uri ([uri]::new([uri]$CmsUrl, "v3/claimSets/import").AbsoluteUri) `
        -Method Post `
        -Headers $headers `
        -ContentType "application/json" `
        -Body $body
    $location = [string]($imported.Headers["Location"] | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($location)) {
        throw "Importing claim set '$ClaimSetName' in '$TenantName' returned no Location."
    }
    $claimSetId = [long]($location -split '/')[-1]

    $export = Invoke-Api `
        -BaseUrl $CmsUrl `
        -RelativeUrl "v3/claimSets/$claimSetId/export" `
        -Method Get `
        -ContentType "application/json" `
        -Headers $headers
    $grants = @(
        foreach ($resourceClaim in @($export.resourceClaims)) {
            foreach ($action in @($resourceClaim.actions)) {
                if ($action.enabled) { "$($resourceClaim.claimName)#$($action.name)" }
            }
        }
    )
    if ($grants.Count -ne 1 -or $grants[0] -ne "$projectionClaim#Read") {
        throw "Claim set '$ClaimSetName' in '$TenantName' must grant exactly Read on the projection claim; it grants: $($grants -join ', ')."
    }

    return $claimSetId
}

function Register-InstanceE2EEducationOrganizationReader {
    <#
    .SYNOPSIS
        Provisions the credential each fixture tenant's education organization refresh jobs read DMS with: a claim set
        granting only Read on the projection claim and an application on it with no data stores or education
        organizations, as docs/EDUCATION-ORGANIZATION-PROJECTION.md describes. Returns one record per tenant, in fixture
        order. The client secrets are never written to host output.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end.')]
    param(
        [pscustomobject]
        $InstanceE2ESettings,

        [pscustomobject]
        $Fixture
    )

    Import-Module -Name "$PSScriptRoot/eng/docker-compose/env-utility.psm1" -Force
    Import-Module -Name "$PSScriptRoot/eng/Dms-Management.psm1" -Force

    $environmentValues = $InstanceE2ESettings.EnvironmentValues
    $cmsUrl = Resolve-CmsBaseUrl -EnvValues $environmentValues
    $bootstrapAdmin = Resolve-BootstrapAdminClient -EnvValues $environmentValues
    $accessToken = Get-CmsToken `
        -CmsUrl $cmsUrl `
        -ClientId $bootstrapAdmin.ClientId `
        -ClientSecret $bootstrapAdmin.ClientSecret

    return @(
        foreach ($tenant in $Fixture.Tenants) {
            $tenantName = [string]$tenant.TenantName
            # The tenant name becomes part of a configuration key and a Compose interpolation, so it must stay plain.
            if ($tenantName -notmatch '^[A-Za-z0-9_]+$') {
                throw "Fixture tenant name '$tenantName' must contain only letters, digits and underscores."
            }

            # CMS claim set names are unique across tenants, so each tenant's has its own.
            $claimSetName = "EdOrgRefreshE2E$tenantName"
            $null = Import-InstanceE2EProjectionReadClaimSet `
                -CmsUrl $cmsUrl `
                -AccessToken $accessToken `
                -TenantName $tenantName `
                -ClaimSetName $claimSetName
            $application = Add-Application `
                -CmsUrl $cmsUrl `
                -AccessToken $accessToken `
                -Tenant $tenantName `
                -ApplicationName "Education Organization Refresh E2E $tenantName" `
                -ClaimSetName $claimSetName `
                -VendorId $tenant.VendorId `
                -EducationOrganizationIds @() `
                -DataStoreIds @()

            [pscustomobject]@{
                TenantName    = $tenantName
                ClaimSetName  = $claimSetName
                ApplicationId = $application.Id
                ClientId      = [string]$application.Key
                ClientSecret  = [string]$application.Secret
            }
        }
    )
}

function Get-InstanceE2EOperationalConfigServicePlan {
    <#
    .SYNOPSIS
        Describes the operational Configuration Service the Instance E2E stack is recreated as: job workers and the
        scheduler on, the DMS reader configured with each tenant's credential, and a one-minute refresh interval.

    .DESCRIPTION
        Returns three maps and the override file text:
          - ProcessVariables: set in the process while Compose renders the service. The shipped variables
            (CONFIGURATION_SERVICE_JOBS_*, CONFIGURATION_SERVICE_DMS_EDORG_BASE_URL) go through the shipped mappings in
            local-config.compose.yml, so this exercises them; the rest feed the override.
          - OverrideYaml: the settings that have no shipped variable (per-tenant credentials, whose names contain the
            tenant, and the refresh interval). It holds only ${VARIABLE:?} references, never a value, so no secret is
            written to disk.
          - ExpectedEnvironment: every container environment variable the recreation is meant to change, with its
            value. Any other environment difference from the bootstrap container is a defect
            Assert-ConfigServiceEnvironmentChange reports; it compares environment variables only, not the image,
            mounts or other container properties.
    #>
    param(
        [Parameter(Mandatory)]
        [object[]]
        $Readers,

        [Parameter(Mandatory)]
        [string]
        $DmsBaseUrl,

        [int]
        $RefreshIntervalMinutes = 1
    )

    $processVariables = [ordered]@{
        CONFIGURATION_SERVICE_JOBS_WORKER_ENABLED       = "true"
        CONFIGURATION_SERVICE_JOBS_SCHEDULER_ENABLED    = "true"
        CONFIGURATION_SERVICE_DMS_EDORG_BASE_URL        = $DmsBaseUrl
        INSTANCE_E2E_EDORG_REFRESH_INTERVAL_MINUTES     = [string]$RefreshIntervalMinutes
    }
    $expectedEnvironment = [ordered]@{
        JobSettings__WorkerEnabled                              = "true"
        JobSettings__SchedulerEnabled                           = "true"
        DmsEducationOrganizationProjectionSettings__DmsBaseUrl  = $DmsBaseUrl
        AppSettings__EdOrgsRefreshIntervalInMins                = [string]$RefreshIntervalMinutes
    }
    $overrideLines = [System.Collections.Generic.List[string]]::new()
    $overrideLines.Add("# Generated by build-dms.ps1 InstanceE2ETest. Values come from the process environment; none is stored here.")
    $overrideLines.Add("services:")
    $overrideLines.Add("  config:")
    $overrideLines.Add("    environment:")
    $overrideLines.Add('      AppSettings__EdOrgsRefreshIntervalInMins: ${INSTANCE_E2E_EDORG_REFRESH_INTERVAL_MINUTES:?set by build-dms.ps1}')

    for ($index = 0; $index -lt $Readers.Count; $index++) {
        $reader = $Readers[$index]
        $tenantName = [string]$reader.TenantName
        if ($tenantName -notmatch '^[A-Za-z0-9_]+$') {
            throw "Reader tenant name '$tenantName' must contain only letters, digits and underscores."
        }

        $ordinal = $index + 1
        foreach ($part in @(
                @{ Setting = "ClientId"; Variable = "INSTANCE_E2E_EDORG_TENANT_$($ordinal)_CLIENT_ID"; Value = [string]$reader.ClientId },
                @{ Setting = "ClientSecret"; Variable = "INSTANCE_E2E_EDORG_TENANT_$($ordinal)_CLIENT_SECRET"; Value = [string]$reader.ClientSecret }
            )) {
            $key = "DmsEducationOrganizationProjectionSettings__TenantCredentials__$($tenantName)__$($part.Setting)"
            $processVariables[$part.Variable] = $part.Value
            $expectedEnvironment[$key] = $part.Value
            $overrideLines.Add("      $($key): `${$($part.Variable):?set by build-dms.ps1}")
        }
    }

    return [pscustomobject]@{
        ProcessVariables    = $processVariables
        OverrideYaml        = ($overrideLines -join "`n") + "`n"
        ExpectedEnvironment = $expectedEnvironment
    }
}

function Assert-ConfigServiceEnvironmentChange {
    <#
    .SYNOPSIS
        Fails unless the recreated Configuration Service container's environment equals the bootstrap container's,
        except for exactly the expected settings, which must hold their expected values. The error names the settings
        that differ and never a value, because values include credentials and connection strings.
    #>
    param(
        [Parameter(Mandatory)]
        [System.Collections.IDictionary]
        $Before,

        [Parameter(Mandatory)]
        [System.Collections.IDictionary]
        $After,

        [Parameter(Mandatory)]
        [System.Collections.IDictionary]
        $Expected
    )

    # Copied into ordinal maps: the inputs may be hashtables, ordered dictionaries or generic dictionaries, which do not
    # share a key lookup method, and environment names are case-sensitive.
    $maps = foreach ($source in $Before, $After, $Expected) {
        $map = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::Ordinal)
        foreach ($key in @($source.Keys)) { $map[[string]$key] = [string]$source[$key] }
        , $map
    }
    $beforeMap, $afterMap, $expectedMap = $maps

    $names = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($map in $maps) { foreach ($key in $map.Keys) { [void]$names.Add($key) } }

    $notApplied = [System.Collections.Generic.List[string]]::new()
    $unexpected = [System.Collections.Generic.List[string]]::new()
    foreach ($name in $names) {
        if ($expectedMap.ContainsKey($name)) {
            if (-not $afterMap.ContainsKey($name) -or $afterMap[$name] -cne $expectedMap[$name]) {
                $notApplied.Add($name)
            }
        }
        elseif ($beforeMap.ContainsKey($name) -ne $afterMap.ContainsKey($name) -or
            ($beforeMap.ContainsKey($name) -and $beforeMap[$name] -cne $afterMap[$name])) {
            $unexpected.Add($name)
        }
    }

    $problems = @()
    if ($notApplied.Count -gt 0) {
        $problems += "not set as expected: $($notApplied -join ', ')"
    }
    if ($unexpected.Count -gt 0) {
        $problems += "changed unexpectedly: $($unexpected -join ', ')"
    }
    if ($problems.Count -gt 0) {
        throw "The recreated Configuration Service container's settings differ from the plan; $($problems -join '; ')."
    }
}

function Get-ContainerEnvironment {
    <#
    .SYNOPSIS
        Returns a container's configured environment as an ordinal dictionary. Values are secret-bearing and are never
        written to host output.
    #>
    param(
        [Parameter(Mandatory)]
        [string]
        $ContainerName
    )

    $json = docker inspect --format '{{json .Config.Env}}' $ContainerName
    if ($LASTEXITCODE -ne 0) {
        throw "Could not inspect container '$ContainerName' (exit code $LASTEXITCODE)."
    }

    $environment = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::Ordinal)
    foreach ($entry in @(ConvertFrom-Json -InputObject ($json -join "`n"))) {
        $separator = $entry.IndexOf('=')
        if ($separator -gt 0) {
            $environment[$entry.Substring(0, $separator)] = $entry.Substring($separator + 1)
        }
    }

    return $environment
}

function Enable-InstanceE2EOperationalConfigService {
    <#
    .SYNOPSIS
        Recreates the Instance E2E Configuration Service, which setup started in bootstrap (workers off), as an
        operational instance: workers and the scheduler on, the DMS reader configured with the tenants' credentials, and
        a one-minute refresh interval. Only the Configuration Service container is recreated.

    .DESCRIPTION
        Compose re-renders the service from the files recorded on the running container (the set setup composed it
        from), the resolved environment file, the plan's process variables and a generated override. The container's
        environment before and after must differ in exactly the planned settings. Returns the recreated container's
        environment and the refresh interval.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end.')]
    param(
        [pscustomobject]
        $InstanceE2ESettings,

        [object[]]
        $Readers,

        [int]
        $RefreshIntervalMinutes = 1
    )

    $containerName = "ed-fi-api-config-service"
    $labelsJson = docker inspect --format '{{json .Config.Labels}}' $containerName
    if ($LASTEXITCODE -ne 0) {
        throw "Could not inspect container '$containerName' (exit code $LASTEXITCODE)."
    }
    $labels = ConvertFrom-Json -InputObject ($labelsJson -join "`n")
    $project = [string]$labels.'com.docker.compose.project'
    $service = [string]$labels.'com.docker.compose.service'
    $workingDirectory = [string]$labels.'com.docker.compose.project.working_dir'
    $configFiles = @(([string]$labels.'com.docker.compose.project.config_files').Split(',') | Where-Object { $_ })
    if (-not $project -or -not $service -or -not $workingDirectory -or $configFiles.Count -eq 0) {
        throw "Container '$containerName' carries no Compose project labels; it was not started by Compose."
    }

    # The Configuration Service reaches DMS on the shared Docker network by the DMS host name and container port.
    $dmsPort = Get-ComposeResolvedEnvValue -EnvironmentValues $InstanceE2ESettings.EnvironmentValues -Name "DMS_HTTP_PORTS" -DefaultValue "8080"
    $plan = Get-InstanceE2EOperationalConfigServicePlan `
        -Readers $Readers `
        -DmsBaseUrl "http://ed-fi-api:$dmsPort/" `
        -RefreshIntervalMinutes $RefreshIntervalMinutes

    $before = Get-ContainerEnvironment -ContainerName $containerName
    $overrideFile = Join-Path ([System.IO.Path]::GetTempPath()) "dms-instance-e2e-operational-config-$([guid]::NewGuid().ToString('N')).yml"
    $previousState = @{}
    foreach ($name in $plan.ProcessVariables.Keys) {
        $previousState[$name] = [pscustomobject]@{
            Existed = (Test-Path -LiteralPath "Env:$name")
            Value   = [System.Environment]::GetEnvironmentVariable($name)
        }
    }

    Write-Host "Recreating the Configuration Service with job workers, the scheduler and the DMS reader on..." -ForegroundColor Cyan
    try {
        Set-Content -LiteralPath $overrideFile -Value $plan.OverrideYaml -NoNewline -Encoding utf8
        foreach ($name in $plan.ProcessVariables.Keys) {
            Set-Item -LiteralPath "Env:$name" -Value ([string]$plan.ProcessVariables[$name])
        }

        $composeArguments = @("compose", "-p", $project, "--project-directory", $workingDirectory)
        foreach ($file in $configFiles) { $composeArguments += @("-f", $file) }
        $composeArguments += @(
            "-f", $overrideFile,
            "--env-file", $InstanceE2ESettings.ResolvedEnvironmentFile,
            "up", "--detach", "--no-deps", "--force-recreate", $service
        )
        & docker @composeArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Recreating the Configuration Service failed (exit code $LASTEXITCODE)."
        }
    }
    finally {
        foreach ($name in $plan.ProcessVariables.Keys) {
            if ($previousState[$name].Existed) {
                Set-Item -LiteralPath "Env:$name" -Value $previousState[$name].Value
            }
            else {
                Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
            }
        }
        Remove-Item -LiteralPath $overrideFile -ErrorAction SilentlyContinue
    }

    $after = Get-ContainerEnvironment -ContainerName $containerName
    Assert-ConfigServiceEnvironmentChange -Before $before -After $after -Expected $plan.ExpectedEnvironment

    # A worker instance whose reader settings are invalid refuses to start, which this wait reports as a timeout; its
    # startup messages name the settings and never their values (docker logs ed-fi-api-config-service).
    Wait-ForConfigServiceAndClientRegistration

    return [pscustomobject]@{
        Environment            = $after
        RefreshIntervalMinutes = $RefreshIntervalMinutes
    }
}

function New-InstanceE2ECmsReadOnlyConnectionString {
    <#
    .SYNOPSIS
        Creates a login that can only read dmscs.Tenant, dmscs.JobSchedule and dmscs.Job in the Instance E2E
        Configuration Service database, and returns a host connection string for it. The test process uses it to find
        the refresh schedule and the jobs it enqueued, which no API lists. Secret-bearing: never written to host output.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Internal build orchestration helper; build-dms.ps1 does not expose -WhatIf end to end.')]
    param(
        [Parameter(Mandatory)]
        [pscustomobject]
        $InstanceE2ESettings,

        # The Configuration Service's own connection string, from its container; it names the database.
        [Parameter(Mandatory)]
        [string]
        $ConfigServiceConnectionString
    )

    $databaseEngine = [string]$InstanceE2ESettings.DatabaseEngine
    # Parsed directly: PowerShell adapts DbConnectionStringBuilder's entries as properties, which hides its Keys.
    $databaseMatch = [regex]::Match($ConfigServiceConnectionString, '(?i)(?:^|;)\s*(?:database|initial catalog)\s*=\s*([^;]*)')
    if (-not $databaseMatch.Success) {
        throw "The Configuration Service connection string names no database."
    }
    $database = $databaseMatch.Groups[1].Value.Trim()
    if ($database -notmatch '^[A-Za-z0-9_]+$') {
        throw "The Configuration Service database name must contain only letters, digits and underscores."
    }

    $login = "edorg_refresh_e2e_reader"
    $password = "E2e!" + [guid]::NewGuid().ToString("N")
    $container = if ($databaseEngine -eq "mssql") { "dms-mssql" } else { "dms-postgresql" }

    # The SQL travels on standard input, so the password never appears in a process argument list.
    if ($databaseEngine -eq "mssql") {
        $sql = @"
IF SUSER_ID(N'$login') IS NULL CREATE LOGIN [$login] WITH PASSWORD = N'$password', CHECK_POLICY = OFF;
ELSE ALTER LOGIN [$login] WITH PASSWORD = N'$password';
GO
USE [$database];
IF USER_ID(N'$login') IS NULL CREATE USER [$login] FOR LOGIN [$login];
GRANT SELECT ON dmscs.Tenant TO [$login];
GRANT SELECT ON dmscs.JobSchedule TO [$login];
GRANT SELECT ON dmscs.Job TO [$login];
GO
"@
        $sql | docker exec -i $container bash -c 'export SQLCMDPASSWORD="$MSSQL_SA_PASSWORD"; exec /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -i /dev/stdin' | Out-Null
    }
    else {
        $postgresUser = Get-ComposeResolvedEnvValue -EnvironmentValues $InstanceE2ESettings.EnvironmentValues -Name "POSTGRES_USER" -DefaultValue "postgres"
        # psql's \password command takes the new password as input, not as SQL: it computes the SCRAM verifier in the
        # client and sends only the verifier, so the password is in no statement text that the server could log. Run
        # without -t, psql has no terminal and reads the password twice from the next lines of standard input.
        $sql = @"
DO `$`$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '$login') THEN CREATE ROLE $login LOGIN; END IF;
END `$`$;
ALTER ROLE $login WITH LOGIN;
\password $login
$password
$password
ALTER ROLE $login SET default_transaction_read_only = on;
GRANT CONNECT ON DATABASE "$database" TO $login;
GRANT USAGE ON SCHEMA dmscs TO $login;
GRANT SELECT ON dmscs."Tenant", dmscs."JobSchedule", dmscs."Job" TO $login;
"@
        # \password writes its two prompts to standard error, so psql's output is shown only when it fails.
        $psqlOutput = $sql | docker exec -i $container psql -U $postgresUser -d $database -v ON_ERROR_STOP=1 -q 2>&1
        if ($LASTEXITCODE -ne 0) {
            $psqlOutput | ForEach-Object { Write-Host "$_" }
        }
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Creating the read-only Configuration Service database login failed (exit code $LASTEXITCODE)."
    }

    $hostPort = Get-InstanceE2EDatabaseHostPort -DatabaseEngine $databaseEngine

    if ($databaseEngine -eq "mssql") {
        return "Server=127.0.0.1,$hostPort;Database=$database;User Id=$login;Password=$password;TrustServerCertificate=true;"
    }
    return "Host=127.0.0.1;Port=$hostPort;Database=$database;Username=$login;Password=$password;"
}

function Get-InstanceE2EDatabaseHostPort {
    <#
    .SYNOPSIS
        Returns the host port the Instance E2E database server is published on at 127.0.0.1, for example 5435. The
        registered connection strings name the server as the Docker network reaches it; a test process on the host
        reaches it through this port.
    #>
    param(
        [Parameter(Mandatory)]
        [ValidateSet("postgresql", "mssql")]
        [string]
        $DatabaseEngine
    )

    $container = if ($DatabaseEngine -eq "mssql") { "dms-mssql" } else { "dms-postgresql" }
    $containerPort = if ($DatabaseEngine -eq "mssql") { "1433" } else { "5432" }
    $published = @(docker port $container $containerPort) | Where-Object { $_ -match '^127\.0\.0\.1:\d+$' } | Select-Object -First 1
    if (-not $published) {
        throw "Container '$container' publishes no 127.0.0.1 address for port $containerPort."
    }

    return [int](($published -split ':')[-1])
}

function Invoke-WithInstanceE2ETestProcessContext {
    param(
        [pscustomobject]
        $InstanceE2ESettings,

        [pscustomobject]
        $Fixture,

        [scriptblock]
        $Action
    )

    # Engine-neutral, non-secret route manifest: the exact tenant -> district/schoolYear -> database ->
    # data-store/route-context mapping the fixture created, as compact JSON. Contains no keys, secrets,
    # passwords, tokens, or connection strings, so it is safe for the test process to read and log.
    $routeManifestJson = ConvertTo-Json -Compress -Depth 5 -InputObject @(
        foreach ($route in $Fixture.Routes) {
            [ordered]@{
                tenant              = [string]$route.TenantName
                districtId          = [string]$route.DistrictId
                schoolYear          = [string]$route.SchoolYear
                databaseOrdinal     = [int]$route.DatabaseOrdinal
                databaseName        = [string]$route.DatabaseName
                dataStoreId         = [long]$route.DataStoreId
                districtContextId   = [long]$route.DistrictContextId
                schoolYearContextId = [long]$route.SchoolYearContextId
            }
        }
    )

    # Opaque environment variables the Instance suite's test process consumes. Names are stable and
    # engine-neutral. The connection-string values are the exact engine-correct Docker-network strings the
    # fixture registered (index-aligned to the database ordinals), so the C# consumers never re-derive
    # credentials, ports, host names, or connection-string syntax. Both the credential and connection-string
    # values carry secrets: they are set into the environment only and are never written to host output.
    $processVariables = [ordered]@{
        "INSTANCE_E2E_DATABASE_ENGINE"                 = [string]$InstanceE2ESettings.DatabaseEngine
        "INSTANCE_E2E_DATABASE_1_NAME"                 = [string]$InstanceE2ESettings.DatabaseNames[0]
        "INSTANCE_E2E_DATABASE_2_NAME"                 = [string]$InstanceE2ESettings.DatabaseNames[1]
        "INSTANCE_E2E_DATABASE_3_NAME"                 = [string]$InstanceE2ESettings.DatabaseNames[2]
        "INSTANCE_E2E_DATABASE_1_CONNECTION_STRING"    = [string]$InstanceE2ESettings.RegistrationConnectionStrings[0]
        "INSTANCE_E2E_DATABASE_2_CONNECTION_STRING"    = [string]$InstanceE2ESettings.RegistrationConnectionStrings[1]
        "INSTANCE_E2E_DATABASE_3_CONNECTION_STRING"    = [string]$InstanceE2ESettings.RegistrationConnectionStrings[2]
        "INSTANCE_E2E_ROUTE_MANIFEST"                  = [string]$routeManifestJson
        "INSTANCE_E2E_FIXTURE_TENANT_1_NAME"           = [string]$Fixture.Tenants[0].TenantName
        "INSTANCE_E2E_FIXTURE_TENANT_1_VENDOR_ID"      = [string]$Fixture.Tenants[0].VendorId
        "INSTANCE_E2E_FIXTURE_TENANT_1_APPLICATION_ID" = [string]$Fixture.Tenants[0].ApplicationId
        "INSTANCE_E2E_FIXTURE_TENANT_1_CLIENT_KEY"     = [string]$Fixture.Tenants[0].ClientKey
        "INSTANCE_E2E_FIXTURE_TENANT_1_CLIENT_SECRET"  = [string]$Fixture.Tenants[0].ClientSecret
        "INSTANCE_E2E_FIXTURE_TENANT_2_NAME"           = [string]$Fixture.Tenants[1].TenantName
        "INSTANCE_E2E_FIXTURE_TENANT_2_VENDOR_ID"      = [string]$Fixture.Tenants[1].VendorId
        "INSTANCE_E2E_FIXTURE_TENANT_2_APPLICATION_ID" = [string]$Fixture.Tenants[1].ApplicationId
        "INSTANCE_E2E_FIXTURE_TENANT_2_CLIENT_KEY"     = [string]$Fixture.Tenants[1].ClientKey
        "INSTANCE_E2E_FIXTURE_TENANT_2_CLIENT_SECRET"  = [string]$Fixture.Tenants[1].ClientSecret
        "INSTANCE_E2E_FIXTURE_DATASTORE_IDS"           = ($Fixture.DataStoreIds -join ",")
        "INSTANCE_E2E_DMS_BASE_URL"                    = [string]$Fixture.DmsBaseUrl
        "INSTANCE_E2E_CONFIG_SERVICE_URL"              = [string]$Fixture.ConfigServiceUrl
        "INSTANCE_E2E_CONFIG_ADMIN_CLIENT_ID"          = [string]$Fixture.ConfigAdminClientId
        "INSTANCE_E2E_CONFIG_ADMIN_CLIENT_SECRET"      = [string]$Fixture.ConfigAdminClientSecret
        # The operational Configuration Service: its refresh interval, and a connection that can only read the
        # tenant, schedule and job tables, which the scheduled-refresh test inspects. Secret-bearing.
        "INSTANCE_E2E_EDORG_REFRESH_INTERVAL_MINUTES"  = [string]$Fixture.EducationOrganizationRefreshIntervalMinutes
        "INSTANCE_E2E_CMS_READONLY_CONNECTION_STRING"  = [string]$Fixture.CmsReadOnlyConnectionString
        # The host port of the route databases' server, where the live refresh tests create scratch Configuration
        # Service databases with the route credentials.
        "INSTANCE_E2E_DATABASE_HOST_PORT"              = [string]$Fixture.DatabaseHostPort
    }

    # Capture existence independently from value (PowerShell retains empty/whitespace variables) so the
    # unset-versus-valued distinction is preserved on restore.
    $previousState = @{}
    foreach ($name in $processVariables.Keys) {
        $previousState[$name] = [pscustomobject]@{
            Existed = (Test-Path -LiteralPath "Env:$name")
            Value   = [System.Environment]::GetEnvironmentVariable($name)
        }
    }
    $previousNodeOptionsExists = Test-Path Env:NODE_OPTIONS
    $previousNodeOptions = $env:NODE_OPTIONS

    try {
        foreach ($name in $processVariables.Keys) {
            Set-Item -LiteralPath "Env:$name" -Value ([string]$processVariables[$name])
        }
        Remove-Item Env:NODE_OPTIONS -ErrorAction SilentlyContinue
        & $Action
    }
    finally {
        foreach ($name in $processVariables.Keys) {
            if ($previousState[$name].Existed) {
                Set-Item -LiteralPath "Env:$name" -Value $previousState[$name].Value
            }
            else {
                Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
            }
        }
        if ($previousNodeOptionsExists) {
            $env:NODE_OPTIONS = $previousNodeOptions
        }
        else {
            Remove-Item Env:NODE_OPTIONS -ErrorAction SilentlyContinue
        }
    }
}

function RunInstanceE2E {
    param (
        [string]
        $TestFilter,

        [string]
        $DatabaseEngine
    )

    # Run only the instance management E2E tests
    $testProject = "$solutionRoot/tests/EdFi.InstanceManagement.Tests.E2E/EdFi.InstanceManagement.Tests.E2E.csproj"
    # Decided from the caller's filter, before an empty one is replaced by the identity-plugin exclusion, so a
    # full run still runs the reader project.
    $runsDmsProjectionReader = Test-InstanceE2ERunsDmsProjectionReader `
        -NormalizedTestFilter (ConvertTo-NormalizedTestFilter -TestFilter $TestFilter)
    if ([string]::IsNullOrWhiteSpace($TestFilter)) {
        $TestFilter = $instanceIdentityPluginExcludedFilter
    }
    $normalizedTestFilter = ConvertTo-NormalizedTestFilter -TestFilter $TestFilter
    $resultNameSuffix =
        if ($normalizedTestFilter -match '(?i)\b(?:TestCategory|Category)\s*=\s*instance-management-ci-shard-(\d+)\b') {
            ".instance-shard-$($Matches[1])"
        }
        else {
            ""
        }
    $trxFile = "$testResults/EdFi.InstanceManagement.Tests.E2E$resultNameSuffix.trx"

    if (-not [string]::IsNullOrWhiteSpace($normalizedTestFilter) -and $normalizedTestFilter -ne $TestFilter) {
        Write-Output "Normalized test filter for VSTest: '$TestFilter' -> '$normalizedTestFilter'"
    }

    $dotNetTestArguments = @(
        $testProject,
        "--configuration",
        $Configuration,
        "--logger",
        "trx;LogFileName=$trxFile",
        "--logger",
        "console",
        "--verbosity",
        "normal",
        "--nologo"
    )

    if ($UsePrebuiltOutput) {
        # Unlike the other test paths this one builds by default, because it is the only test command
        # documented as a standalone run: it starts Docker, provisions the route-context databases and
        # runs the tests, with no prior build expected. CI extracted the shared build artifact first,
        # so there the build is pure duplication of the project and its whole reference graph.
        $dotNetTestArguments += @("--no-build", "--no-restore")
    }

    if (-not [string]::IsNullOrWhiteSpace($normalizedTestFilter)) {
        $dotNetTestArguments += @("--filter", $normalizedTestFilter)
    }

    # The reader project runs first: the Reqnroll suite's AfterTestRun hook deletes the suite-owned fixture
    # (applications, data stores, vendors) the reader project provisions against.
    if ($runsDmsProjectionReader) {
        RunDmsProjectionReaderE2E -DatabaseEngine $DatabaseEngine
    }

    Invoke-Execute {
        dotnet test @dotNetTestArguments
    }
}

function Test-InstanceE2ERunsDmsProjectionReader {
    <#
    .SYNOPSIS
        Whether an Instance E2E run also runs the DMS projection reader project (DMS-1440): a full run, or the
        run of shard 1, so each engine's CI lane runs it exactly once.
    #>
    param(
        [string]
        $NormalizedTestFilter
    )

    return [string]::IsNullOrWhiteSpace($NormalizedTestFilter) -or
        $NormalizedTestFilter -match '(?i)\b(?:TestCategory|Category)\s*=\s*instance-management-ci-shard-1\b'
}

function RunDmsProjectionReaderE2E {
    <#
    .SYNOPSIS
        Runs the Configuration Service's DMS projection reader project. It always builds and restores the
        project, even with -UsePrebuiltOutput: the shared CI build artifact holds only DMS output.

        By default it runs against the Instance stack, inside the same test-process context as the Reqnroll
        suite, with the project's Keycloak reader fixture filtered out. With -Keycloak it runs only that
        fixture (category KeycloakReader), against the single-tenant DMS E2E stack in Keycloak mode, with the
        inputs Invoke-WithDmsProjectionReaderKeycloakContext provides.
    #>
    param(
        [string]
        $DatabaseEngine,

        [switch]
        $Keycloak
    )

    $project = "$PSScriptRoot/src/config/tests/EdFi.DmsConfigurationService.Tests.DmsProjectionE2E/EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.csproj"
    $resultName = if ($Keycloak) { "keycloak" } else { $DatabaseEngine }
    $categoryFilter = if ($Keycloak) { "Category=KeycloakReader" } else { "Category!=KeycloakReader" }
    $trxFile = "$testResults/EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.$resultName.trx"
    Remove-Item -LiteralPath $trxFile -ErrorAction SilentlyContinue

    Invoke-Execute {
        dotnet test $project `
            --configuration $Configuration `
            --filter $categoryFilter `
            --logger "trx;LogFileName=$trxFile" `
            --logger console `
            --verbosity normal `
            --nologo
    }

    if ($Keycloak) {
        Assert-DmsProjectionReaderKeycloakTrxResults -TrxFile $trxFile
    }
    else {
        Assert-DmsProjectionReaderTrxResults -TrxFile $trxFile -MinimumLiveTests 54
    }
}

function Assert-DmsProjectionReaderKeycloakTrxResults {
    <#
    .SYNOPSIS
        Fails unless the Keycloak reader TRX exists, every test in it passed, and each named live test of the
        Keycloak fixture is present, under the project's Keycloak namespace, with outcome Passed. A run that
        selects the wrong category, or loses a case, cannot pass on a count alone.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseSingularNouns', '', Justification = 'Asserts over the test results one TRX file records; "results" names the TRX content, not a returned collection.')]
    param(
        [string]
        $TrxFile
    )

    $keycloakClassPrefix = "EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.Keycloak."
    $namedLiveTests = @(
        "It_resolves_the_production_reader",
        "It_sends_one_discovery_get_one_token_post_to_the_advertised_url_and_then_only_pages",
        "It_reads_every_page_with_a_token_keycloak_issued",
        "It_reads_the_seeded_hierarchy_with_its_parents",
        "It_refuses_a_resource_only_credential_at_the_page_stage"
    )

    if (-not (Test-Path -LiteralPath $TrxFile)) {
        throw "DMS projection reader Keycloak E2E wrote no results file at '$TrxFile'."
    }

    [xml]$trx = Get-Content -LiteralPath $TrxFile -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    if ($null -eq $counters) {
        throw "DMS projection reader Keycloak E2E results file '$TrxFile' has no counters."
    }

    $classByTestId = @{}
    foreach ($test in @($trx.TestRun.TestDefinitions.UnitTest)) {
        if ($null -ne $test) {
            $classByTestId[[string]$test.id] = [string]$test.TestMethod.className
        }
    }
    $passedNames = @(
        @($trx.TestRun.Results.UnitTestResult) | Where-Object {
            $null -ne $_ -and
            $_.outcome -eq "Passed" -and
            $classByTestId.ContainsKey([string]$_.testId) -and
            $classByTestId[[string]$_.testId].StartsWith($keycloakClassPrefix, [System.StringComparison]::Ordinal)
        } | ForEach-Object { [string]$_.testName }
    )
    $missing = @($namedLiveTests | Where-Object { $passedNames -notcontains $_ })
    $total = [int]$counters.total
    $passed = [int]$counters.passed
    Write-Output "DMS projection reader Keycloak E2E: $($namedLiveTests.Count - $missing.Count) of $($namedLiveTests.Count) named live tests passed."

    if ($missing.Count -gt 0) {
        throw "DMS projection reader Keycloak E2E must pass every named live test; not passed: $($missing -join ', ')."
    }

    if ($total -lt $namedLiveTests.Count -or $passed -ne $total) {
        throw "DMS projection reader Keycloak E2E must pass every test; it ran $total and passed $passed."
    }
}

function Assert-DmsProjectionReaderTrxResults {
    <#
    .SYNOPSIS
        Fails unless the reader project's TRX shows at least -MinimumLiveTests results from the live tests (the
        project's Live namespace, the only tests that reach DMS), every one of them passed, and every test of the
        project passed. The live results are counted on their own because the project also holds harness tests
        that need no stack: a run that discovers or selects no live test must not pass on harness tests alone. It
        also fails if any result comes from the project's Keycloak namespace, whose fixture never belongs to an
        Instance run.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseSingularNouns', '', Justification = 'Asserts over the test results one TRX file records; "results" names the TRX content, not a returned collection.')]
    param(
        [string]
        $TrxFile,

        [int]
        $MinimumLiveTests
    )

    $liveClassPrefix = "EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.Live."
    $keycloakClassPrefix = "EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.Keycloak."

    if (-not (Test-Path -LiteralPath $TrxFile)) {
        throw "DMS projection reader E2E wrote no results file at '$TrxFile'."
    }

    [xml]$trx = Get-Content -LiteralPath $TrxFile -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    if ($null -eq $counters) {
        throw "DMS projection reader E2E results file '$TrxFile' has no counters."
    }

    $classByTestId = @{}
    foreach ($test in @($trx.TestRun.TestDefinitions.UnitTest)) {
        if ($null -ne $test) {
            $classByTestId[[string]$test.id] = [string]$test.TestMethod.className
        }
    }
    $liveResults = @(
        @($trx.TestRun.Results.UnitTestResult) | Where-Object {
            $null -ne $_ -and
            $classByTestId.ContainsKey([string]$_.testId) -and
            $classByTestId[[string]$_.testId].StartsWith($liveClassPrefix, [System.StringComparison]::Ordinal)
        }
    )
    $keycloakResults = @(
        @($trx.TestRun.Results.UnitTestResult) | Where-Object {
            $null -ne $_ -and
            $classByTestId.ContainsKey([string]$_.testId) -and
            $classByTestId[[string]$_.testId].StartsWith($keycloakClassPrefix, [System.StringComparison]::Ordinal)
        }
    )
    $livePassed = @($liveResults | Where-Object { $_.outcome -eq "Passed" }).Count
    $total = [int]$counters.total
    $passed = [int]$counters.passed
    Write-Output "DMS projection reader E2E: $livePassed of $($liveResults.Count) live tests passed; $passed of $total tests passed."

    if ($keycloakResults.Count -gt 0) {
        throw "DMS projection reader E2E on the Instance stack must run no Keycloak reader test; it ran $($keycloakResults.Count)."
    }

    if ($liveResults.Count -lt $MinimumLiveTests -or $livePassed -ne $liveResults.Count) {
        throw "DMS projection reader E2E must run at least $MinimumLiveTests live tests and pass all of them; it ran $($liveResults.Count) and passed $livePassed."
    }

    if ($passed -ne $total) {
        throw "DMS projection reader E2E must pass every test; it ran $total and passed $passed."
    }
}

function InstanceE2ETests {
    param (
        [switch]
        $SkipDockerBuild,

        [string]
        $TestFilter,

        # Optional Ed-Fi Data Standard version forwarded to the instance setup script so the
        # route-context stack AND its database provisioning run on the requested version (e.g. 6.1).
        # Empty (the default) leaves the DS 5.2 behavior unchanged.
        [string]
        $DataStandardVersion,

        # Database engine backing the Instance stack. "postgresql" (default) or "mssql". Resolved and
        # normalized once in Get-InstanceE2ETestEnvironmentContext.
        [string]
        $DatabaseEngine = "postgresql",

        # Environment file. Empty (the default) resolves to the tracked route-context env file at the
        # docker-compose root regardless of the current working directory; an explicit relative path is
        # caller-relative and an explicit absolute path is used verbatim.
        [string]
        $EnvironmentFile = ""
    )

    # Instance management tests require route qualifiers and three explicitly provisioned route-context databases.
    Write-Host "Setting up instance management E2E tests..." -ForegroundColor Cyan

    # Resolve the environment/engine and the three route-context databases once. The setup script,
    # fixture registration, teardown, and the test process all consume this context.
    $instanceSettings = Get-InstanceE2ETestEnvironmentContext -EnvironmentFile $EnvironmentFile -DatabaseEngine $DatabaseEngine

    # Tear down any prior dms-local stack for the SAME engine and the SAME final resolved environment
    # BEFORE setup, so pre-clean composes the identical engine set that setup/registration consume and
    # setup never runs against a stale stack (a previous engine's containers/volumes or a leftover run).
    # Uses the shared, project-scoped teardown primitive (start-local-dms.ps1 -d -v), which removes only
    # the dms-local compose project plus the two known local images. When reusing built images
    # (-SkipDockerBuild) the images are kept; otherwise they are removed ahead of the rebuild the setup
    # performs. The base env file is retained only for the standalone teardown guidance.
    $dockerComposeRoot = "$PSScriptRoot/eng/docker-compose"
    Import-Module -Name "$dockerComposeRoot/e2e-teardown.psm1" -Force
    Invoke-Step {
        $null = Invoke-E2EEngineAwareTeardown `
            -DatabaseEngine $instanceSettings.DatabaseEngine `
            -EnvironmentFile $instanceSettings.ResolvedEnvironmentFile `
            -ComposeRoot $dockerComposeRoot `
            -SkipLocalImageRemoval:$SkipDockerBuild
    }

    $instanceSetupScript = "$solutionRoot/tests/EdFi.InstanceManagement.Tests.E2E/setup-local-dms.ps1"

    if (Test-Path $instanceSetupScript) {
        Write-Host "Starting Docker environment and route-context provisioning ($($instanceSettings.DatabaseEngine))..." -ForegroundColor Cyan
        # The setup script owns the deterministic order: InfraOnly/Config Service -> provision all three
        # route-context databases (generated engine-correct DDL) -> engine-dispatched schema verification
        # -> DmsOnly -> DMS health. The environment was already composed once here; pass both the base
        # file (for teardown guidance) and the resolved file (-ResolvedEnvironmentFile, used verbatim)
        # so the setup performs no second overlay composition.
        $setupParameters = @{
            DataStandardVersion     = $DataStandardVersion
            DatabaseEngine          = $instanceSettings.DatabaseEngine
            EnvironmentFile         = $instanceSettings.EnvironmentFile
            ResolvedEnvironmentFile = $instanceSettings.ResolvedEnvironmentFile
            # The three route-context provisioning calls the setup makes must not rebuild the CLIs
            # the shared build artifact already provided. Off for a direct local run, which is what
            # keeps this command self-sufficient.
            UsePrebuiltTools        = $UsePrebuiltOutput
        }
        if ($SkipDockerBuild) {
            $setupParameters.SkipDockerBuild = $true
        }
        Invoke-Execute {
            & $instanceSetupScript @setupParameters
        }
    }
    else {
        throw "Instance Management setup script not found at: $instanceSetupScript"
    }

    # Wait for the Configuration Service and its registered clients (DMS is already healthy after the
    # setup's DmsOnly phase).
    Invoke-Step { Wait-ForConfigServiceAndClientRegistration }

    # Suite-owned fixture: register the three engine-correct data stores, route contexts, tenants,
    # vendors, and applications in CMS.
    $instanceFixture = Register-InstanceE2EFixture -InstanceE2ESettings $instanceSettings

    # Setup started the Configuration Service in bootstrap (workers off), because its DMS reader credential can only be
    # created through the running service. Provision each tenant's reader credential, then recreate the service as an
    # operational instance (workers, scheduler and reader on, one-minute refresh interval), as an operator would.
    $educationOrganizationReaders = Register-InstanceE2EEducationOrganizationReader -InstanceE2ESettings $instanceSettings -Fixture $instanceFixture
    $operationalConfigService = Enable-InstanceE2EOperationalConfigService -InstanceE2ESettings $instanceSettings -Readers $educationOrganizationReaders
    $cmsReadOnlyConnectionString = New-InstanceE2ECmsReadOnlyConnectionString `
        -InstanceE2ESettings $instanceSettings `
        -ConfigServiceConnectionString $operationalConfigService.Environment["DatabaseSettings__DatabaseConnection"]
    $instanceFixture | Add-Member -NotePropertyName EducationOrganizationRefreshIntervalMinutes -NotePropertyValue $operationalConfigService.RefreshIntervalMinutes
    $instanceFixture | Add-Member -NotePropertyName CmsReadOnlyConnectionString -NotePropertyValue $cmsReadOnlyConnectionString
    $instanceFixture | Add-Member -NotePropertyName DatabaseHostPort -NotePropertyValue (Get-InstanceE2EDatabaseHostPort -DatabaseEngine $instanceSettings.DatabaseEngine)

    # Restart DMS exactly once AFTER registration so it picks up the registered route contexts, then
    # wait for DMS health (Restart-DmsContainer polls /health). There is no pre-registration or
    # per-store restart.
    Invoke-Step { Restart-DmsContainer -Reason "refresh route-context registrations after suite-owned Instance E2E fixture registration" }

    Write-Host "`nInstance E2E setup complete!" -ForegroundColor Green

    # Run the routed tests inside the Instance test-process context so they consume the fixture.
    Invoke-Step {
        Invoke-WithInstanceE2ETestProcessContext -InstanceE2ESettings $instanceSettings -Fixture $instanceFixture -Action {
            RunInstanceE2E -TestFilter $TestFilter -DatabaseEngine $instanceSettings.DatabaseEngine
        }
    }

    Write-Host "`nTests complete!" -ForegroundColor Green
}

function RunNuGetPack {
    param (
        [string]
        $ProjectPath,

        [string]
        $PackageVersion,

        [string]
        $nuspecPath
    )

    $copyrightYear = ${(Get-Date).year)}
    # NU5100 is the warning about DLLs outside of a "lib" folder. We're
    # deliberately using that pattern, therefore we bypass the
    # warning.
    Invoke-Execute {
        dotnet pack $ProjectPath `
            --no-build `
            --no-restore `
            --output $PSScriptRoot `
            -p:NuspecFile=$nuspecPath `
            -p:NuspecProperties="version=$PackageVersion;year=$copyrightYear" `
            /p:NoWarn=NU5100
    }
}

function BuildApiPackage {
    $mainPath = "$applicationRoot/$projectName"
    $projectPath = "$mainPath/$projectName.csproj"
    $nugetSpecPath = "$mainPath/publish/$projectName.nuspec"
    $expectedPackagePath = "$PSScriptRoot/$packageName.$DMSVersion.nupkg"

    if (Test-Path $expectedPackagePath) {
        Remove-Item -LiteralPath $expectedPackagePath -ErrorAction Stop
    }

    RunNuGetPack -ProjectPath $projectPath -PackageVersion $DMSVersion $nugetSpecPath

    if (-not (Test-Path $expectedPackagePath)) {
        throw "Expected API package was not created: $expectedPackagePath"
    }
}

function BuildSchemaToolsPackage {
    $projectPath = "$clisRoot/$schemaToolsProjectName/$schemaToolsProjectName.csproj"
    $expectedPackagePath = "$PSScriptRoot/$schemaToolsPackageName.$DMSVersion.nupkg"

    Write-Info "Building $schemaToolsPackageName package"

    Invoke-Execute {
        if (Test-Path $expectedPackagePath) {
            Remove-Item -LiteralPath $expectedPackagePath -ErrorAction Stop
        }

        dotnet pack $projectPath `
            -c $Configuration `
            --no-build `
            --no-restore `
            --output $PSScriptRoot `
            -p:PackageVersion=$DMSVersion

        if (-not (Test-Path $expectedPackagePath)) {
            throw "Expected SchemaTools package was not created: $expectedPackagePath"
        }
    }
}

function BuildCustomValidationPackage {
    $projectPath = "$coreRoot/$customValidationProjectName/$customValidationProjectName.csproj"

    # Deliberately NOT $DMSVersion, for the reason its sibling below records: the plugin loader's
    # newer-plugin-on-older-host preflight compares AssemblyVersions across contract packages, so a
    # contract's version must move with its public surface and only with it. The csproj declares
    # Version, AssemblyVersion and FileVersion, and this reads the same declaration the compiler does.
    $packageVersion = Get-CustomValidationContractVersion
    $expectedPackagePath = "$PSScriptRoot/$customValidationPackageName.$packageVersion.nupkg"

    Write-Info "Building $customValidationPackageName package version $packageVersion"

    Invoke-Execute {
        # The contract version is fixed for the life of a surface rather than moving with every
        # build, so a stale nupkg of the very same version is the normal state of a developer's
        # working copy rather than a rare collision, and the verification lane downstream would
        # happily assert against it.
        if (Test-Path $expectedPackagePath) {
            Remove-Item -LiteralPath $expectedPackagePath -ErrorAction Stop
        }

        # No -p:PackageVersion. A command-line global property overrides the csproj, so passing one
        # here would put the release version back on the package and make the existence check below
        # a restatement of an argument just passed in rather than an assertion.
        dotnet pack $projectPath `
            -c $Configuration `
            --no-build `
            --no-restore `
            --output $PSScriptRoot

        if (-not (Test-Path $expectedPackagePath)) {
            throw "Expected custom-validation package was not created: $expectedPackagePath"
        }
    }
}

function BuildPluginsPackage {
    $projectPath = "$pluginsRoot/$pluginsProjectName/$pluginsProjectName.csproj"

    # Deliberately NOT $DMSVersion, and this is the difference between this target and every other
    # one in this script. The plugin loader's newer-plugin-on-older-host preflight compares
    # AssemblyVersions across contract packages, so the contract's version must move with its public
    # surface and only with it. Under release-stamped versioning a vendor compiling against the 8.4
    # contract would be refused by an 8.3 host whose surface is identical, and the resulting error
    # would name two versions that differ in nothing the vendor can act on.
    $packageVersion = Get-PluginsContractVersion
    $expectedPackagePath = "$PSScriptRoot/$pluginsPackageName.$packageVersion.nupkg"

    Write-Info "Building $pluginsPackageName package version $packageVersion"

    Invoke-Execute {
        # Removing the exact expected path, not a wildcard sweep, and doing it before packing. The
        # contract version is fixed for the life of a surface rather than moving with every build,
        # so a stale nupkg of the very same version is the normal state of a developer's working
        # copy rather than a rare collision, and the verification lane downstream would happily
        # assert against it.
        if (Test-Path $expectedPackagePath) {
            Remove-Item -LiteralPath $expectedPackagePath -ErrorAction Stop
        }

        # No -p:PackageVersion. The project's own declared version decides, which is what makes the
        # existence check below a real assertion rather than a restatement of an argument just
        # passed in: if the project ever produced a different version, nothing would be at this path.
        dotnet pack $projectPath `
            -c $Configuration `
            --no-build `
            --no-restore `
            --output $PSScriptRoot

        if (-not (Test-Path $expectedPackagePath)) {
            throw "Expected plugin contract package was not created: $expectedPackagePath"
        }
    }
}

function BuildIdentityPackage {
    $projectPath = "$coreRoot/$identityProjectName/$identityProjectName.csproj"

    # Deliberately NOT $DMSVersion, same reasoning as BuildPluginsPackage above: this contract is
    # versioned on its own public surface independently of the DMS release, so the pack passes no
    # -p:PackageVersion and the project's own declared version decides.
    $packageVersion = Get-IdentityContractVersion -ProjectPath $projectPath
    $expectedPackagePath = "$PSScriptRoot/$identityPackageName.$packageVersion.nupkg"

    Write-Info "Building $identityPackageName package version $packageVersion"

    Invoke-Execute {
        # Removing the exact expected path, not a wildcard sweep, and doing it before packing. The
        # contract version is fixed for the life of a surface rather than moving with every build,
        # so a stale nupkg of the very same version is the normal state of a developer's working
        # copy rather than a rare collision, and the verification lane downstream would happily
        # assert against it.
        if (Test-Path $expectedPackagePath) {
            Remove-Item -LiteralPath $expectedPackagePath -ErrorAction Stop
        }

        # No -p:PackageVersion. The project's own declared version decides, which is what makes the
        # existence check below a real assertion rather than a restatement of an argument just
        # passed in: if the project ever produced a different version, nothing would be at this path.
        dotnet pack $projectPath `
            -c $Configuration `
            --no-build `
            --no-restore `
            --output $PSScriptRoot

        if (-not (Test-Path $expectedPackagePath)) {
            throw "Expected identity contract package was not created: $expectedPackagePath"
        }
    }
}

function BuildDocumentCacheAdminPackage {
    $projectPath = "$clisRoot/$documentCacheAdminProjectName/$documentCacheAdminProjectName.csproj"
    $expectedPackagePath = "$PSScriptRoot/$documentCacheAdminPackageName.$DMSVersion.nupkg"

    Write-Info "Building $documentCacheAdminPackageName package"

    Invoke-Execute {
        if (Test-Path $expectedPackagePath) {
            Remove-Item -LiteralPath $expectedPackagePath -ErrorAction Stop
        }

        $restoreArgs = @()
        if ($LockedMode) { $restoreArgs += "--locked-mode" }

        dotnet restore $projectPath --verbosity:normal @restoreArgs

        dotnet pack $projectPath `
            -c $Configuration `
            --no-restore `
            --output $PSScriptRoot `
            -p:PackageVersion=$DMSVersion

        if (-not (Test-Path $expectedPackagePath)) {
            throw "Expected DocumentCacheAdmin package was not created: $expectedPackagePath"
        }
    }
}

function BuildPackage {
    switch ($PackageTarget) {
        "All" {
            BuildApiPackage
            BuildSchemaToolsPackage
            BuildCustomValidationPackage
            BuildDocumentCacheAdminPackage
            BuildPluginsPackage
            BuildIdentityPackage
        }
        "Api" {
            BuildApiPackage
        }
        "SchemaTools" {
            BuildSchemaToolsPackage
        }
        "CustomValidation" {
            BuildCustomValidationPackage
        }
        "DocumentCacheAdmin" {
            BuildDocumentCacheAdminPackage
        }
        "Plugins" {
            BuildPluginsPackage
        }
        "Identity" {
            BuildIdentityPackage
        }
        default {
            throw "PackageTarget '$PackageTarget' is not recognized"
        }
    }
}

function Invoke-Build {
    Invoke-Step { DotNetClean }
    Invoke-Step { Restore }
    Invoke-Step { Compile }
}

function Invoke-SetAssemblyInfo {
    Write-Output "Setting Assembly Information"

    Invoke-Step { SetDMSAssemblyInfo }
}

function Invoke-Publish {
    Write-Output "Building Version ($DMSVersion)"

    Invoke-Step { PublishApi }
    Invoke-Step { PublishCliApiDownloader }
}

function Invoke-Clean {
    Invoke-Step { DotNetClean }
}

function Invoke-TestExecution {
    param (
        [ValidateSet("E2ETests", "UnitTests", "IntegrationTests",
            ErrorMessage = "Please specify a valid Test Type name from the list.",
            IgnoreCase = $true)]
        # File search filter
        [string]
        $Filter,

        [switch]
        $UsePublishedImage,

        [switch]
        $SkipDockerBuild,

        [switch]
        $LoadSeedData,

        [switch] $EnableKafkaCdc,
        [string] $CdcSettingsPath,
        [string] $CdcBindingStatePath,

        [string]
        $IdentityProvider="self-contained",

        [string]
        $TestFilter,

        [string]
        $EnvironmentOverlayFile,

        [string]
        $DatabaseEngine = "postgresql",

        [switch]
        $RunDmsProjectionReaderKeycloakE2E
    )
    # Passed on only when set, so a run without it calls E2ETests exactly as before.
    $keycloakReaderArguments = if ($RunDmsProjectionReaderKeycloakE2E) { @{ RunDmsProjectionReaderKeycloakE2E = $true } } else { @{} }
    switch ($Filter) {
        E2ETests { Invoke-Step { E2ETests -UsePublishedImage:$UsePublishedImage -SkipDockerBuild:$SkipDockerBuild -LoadSeedData:$LoadSeedData -IdentityProvider $IdentityProvider -TestFilter $TestFilter -EnvironmentOverlayFile $EnvironmentOverlayFile -DatabaseEngine $DatabaseEngine -EnableKafkaCdc:$EnableKafkaCdc -CdcSettingsPath $CdcSettingsPath -CdcBindingStatePath $CdcBindingStatePath @keycloakReaderArguments } }
        UnitTests { Invoke-Step { UnitTests } }
        IntegrationTests { Invoke-Step { IntegrationTests } }
        Default { "Unknown Test Type" }
    }
}

function Invoke-Coverage {
    # Whole-token quoting for the same reason as the unit-test merge above, and Invoke-Execute so a
    # ReportGenerator failure fails the command. Without the exit-code check this reported success
    # while writing no report at all, which is indistinguishable from a report nobody reads.
    Invoke-Execute {
        dotnet tool run reportgenerator -- `
            "-reports:$coverageOutputFile" `
            "-targetdir:$targetDir" `
            "-reporttypes:Html"
    }
}

function Invoke-BuildPackage {
    Invoke-Step { BuildPackage }
}

function PushPackage {
    Invoke-Execute {
        if (-not $NuGetApiKey) {
            throw "Cannot push a NuGet package without providing an API key in the `NuGetApiKey` argument."
        }

        if (-not $EdFiNuGetFeed) {
            throw "Cannot push a NuGet package without providing a feed in the `EdFiNuGetFeed` argument."
        }

        if (-not $PackageFile) {
            throw "PackageFile is required for Push because DMS produces multiple packages. Pass -PackageFile '<path-to-.nupkg>'."
        }

        if ($DryRun) {
            Write-Info "Dry run enabled, not pushing package."
        }
        else {
            Write-Info ("Pushing $PackageFile to $EdFiNuGetFeed")

            dotnet nuget push $PackageFile --api-key $NuGetApiKey --source $EdFiNuGetFeed
        }
    }
}

function Invoke-PushPackage {
    Invoke-Step { PushPackage }
}

$dockerTagBase = "local"
$dockerTagDMS = "$($dockerTagBase)/ed-fi-api"

function DockerBuild {
    $versionArgs = @()
    if (-not [string]::IsNullOrEmpty($DMSVersion))
    {
        # VERSION only. The image build deliberately does not stamp AssemblyVersion or FileVersion,
        # and nothing replaces that stamping; see the note above the publish step in src/dms/Dockerfile.
        # SetDMSAssemblyInfo is deliberately not called from here either: it regenerates the tracked
        # src/dms/Directory.Build.props, and this command is reached from E2ETest and StartEnvironment
        # on every local run that does not pass -SkipDockerBuild.
        $versionArgs += "--build-arg"
        $versionArgs += "VERSION=$DMSVersion"
    }

    Push-Location src/dms/
    &docker buildx build -t $dockerTagDMS -f Dockerfile . --build-context parentdir=../ @versionArgs
    Pop-Location
}

function DockerRun {
    &docker run --rm -p 8080:8080 --env-file ./src/dms/.env -d $dockerTagDMS
}

function Run {
    Push-Location src/dms
    try {
        dotnet run --no-build --no-restore --project ./frontend/EdFi.DataManagementService.Frontend.AspNetCore
    }
    finally {
        Pop-Location
    }
}

function Invoke-Restore {
    Invoke-Step { Restore }
}

Invoke-Main {
    if ($IsLocalBuild) {
        $nugetExePath = Install-NugetCli
        Set-Alias nuget $nugetExePath -Scope Global -Verbose
    }
    switch ($Command) {
        Clean { Invoke-Clean }
        Restore { Invoke-Restore }
        Build { Invoke-Build }
        BuildAndPublish {
            Invoke-SetAssemblyInfo
            Invoke-Build
            Invoke-Publish
        }
        UnitTest { Invoke-TestExecution UnitTests }
        E2ETest { Invoke-TestExecution E2ETests -UsePublishedImage:$UsePublishedImage -SkipDockerBuild:$SkipDockerBuild -LoadSeedData:$LoadSeedData -IdentityProvider $IdentityProvider -TestFilter $TestFilter -EnvironmentOverlayFile $EnvironmentOverlayFile -DatabaseEngine $DatabaseEngine -EnableKafkaCdc:$EnableKafkaCdc -CdcSettingsPath $CdcSettingsPath -CdcBindingStatePath $CdcBindingStatePath @keycloakReaderDispatchArguments }
        InstanceE2ETest {
            $instanceE2EArguments = @{
                SkipDockerBuild     = [bool]$SkipDockerBuild
                TestFilter          = $TestFilter
                DataStandardVersion = $DataStandardVersion
                DatabaseEngine      = $DatabaseEngine
            }
            # Only forward -EnvironmentFile when it was explicitly supplied; otherwise InstanceE2ETests
            # defaults to the route-context env file rather than the standard suite's ./.env.e2e default.
            if ($environmentFileSupplied) {
                $instanceE2EArguments.EnvironmentFile = $EnvironmentFile
            }
            Invoke-Step { InstanceE2ETests @instanceE2EArguments }
        }
        IntegrationTest { Invoke-TestExecution IntegrationTests }
        Coverage { Invoke-Coverage }
        Package { Invoke-BuildPackage }
        Push { Invoke-PushPackage }
        DockerBuild { Invoke-Step { DockerBuild } }
        DockerRun { Invoke-Step { DockerRun } }
        Run { Invoke-Step { Run } }
        StartEnvironment { Invoke-Step { Start-BootstrapDockerEnvironment -UsePublishedImage:$UsePublishedImage -SkipDockerBuild:$SkipDockerBuild -LoadSeedData:$LoadSeedData -DatabaseEngine $DatabaseEngine -SeparateConfigDatabase:$SeparateConfigDatabase -IdentityProvider $IdentityProvider -DataStandardVersion $DataStandardVersion -DataStandardVersionSupplied:$dataStandardVersionSupplied -RestoreTemplate $RestoreTemplate -PackageDirectory $PackageDirectory } }
        default { throw "Command '$Command' is not recognized" }
    }
}
