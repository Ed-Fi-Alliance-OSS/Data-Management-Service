# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    Shared body for the bootstrap-(local|published)-dms.ps1 thin wrappers.

.DESCRIPTION
    Both wrappers expose the same developer-facing parameter surface and share an
    identical implementation that only differs in which start script they sequence
    (start-local-dms.ps1 vs start-published-dms.ps1). This module is the single
    source of truth for that implementation; the entry scripts are thin dispatch
    shells that pass their bound parameters plus the target start script name.

    Direct invocation of load-dms-seed-data.ps1 remains supported and bypasses
    this module entirely.
#>

function Get-EffectiveBootstrapEnvFile {
    <#
    .SYNOPSIS
    Returns the env file to forward to the phase commands. When the sibling modules are present,
    materializes a per-run derived file for the wrapper path, forcing DMS startup database
    provisioning off. When -LoadSeedData is requested, also delegates to env-utility's
    Resolve-BootstrapDerivedEnv to apply the canonical seed profile (loose circuit-breaker). The
    user's base env file is left untouched.

    Wrapper-only convenience: this materialization is intentionally scoped to wrapper invocation
    so each phase command keeps its supplied env file authoritative (see
    `command-boundaries.md` Section 3 phase ownership and `02-api-seed-delivery.md` acceptance criteria
    for the disclosure to direct-invocation callers).

    The wrapper-argument Pester tests sandbox the wrapper + this module in a temp directory
    without the env-utility/manifest siblings; the Test-Path guard below makes the shim degrade
    gracefully to "return base env as-is" in that case.
    #>
    param(
        [string]$BaseEnvironmentFile,
        [switch]$LoadSeedDataRequested,

        # Override for flows that replace the active workspace mid-run (restore mode): the
        # default target lives inside .bootstrap, which the restore whole-tree commit deletes,
        # so the derived file must be materialized somewhere that survives the commit.
        [string]$DerivedTargetPath = ""
    )

    $BaseEnvironmentFile = Resolve-WrapperEnvironmentFilePath -BaseEnvironmentFile $BaseEnvironmentFile

    $envUtilityPath = Join-Path $PSScriptRoot "env-utility.psm1"
    $manifestPath   = Join-Path $PSScriptRoot "bootstrap-manifest.psm1"
    if (-not (Test-Path -LiteralPath $envUtilityPath) -or -not (Test-Path -LiteralPath $manifestPath)) {
        return $BaseEnvironmentFile
    }

    Import-Module $envUtilityPath -Force
    Import-Module $manifestPath -Force

    $derivedPath = if ([string]::IsNullOrWhiteSpace($DerivedTargetPath)) {
        Join-Path (Get-BootstrapRoot) ".env.derived"
    }
    else {
        $DerivedTargetPath
    }
    if ($LoadSeedDataRequested) {
        $result = Resolve-BootstrapDerivedEnv `
            -BaseEnvironmentFile $BaseEnvironmentFile `
            -DerivedTargetPath $derivedPath
        Write-Information "Bootstrap-derived env written: $derivedPath (FAILURE_RATIO=0.95)." -InformationAction Continue
        return $result
    }

    Write-DerivedEnvFile `
        -BaseEnvironmentFile $BaseEnvironmentFile `
        -TargetPath $derivedPath `
        -KeyOverrides @{}

    Write-Information "Bootstrap-derived env written: $derivedPath." -InformationAction Continue
    return $derivedPath
}

function Assert-WrapperStagedSchemaWorkspace {
    <#
    .SYNOPSIS
    Validates the staged schema handoff before the wrapper starts Docker services. The guard
    degrades only in isolated Pester sandboxes that intentionally copy the wrapper without
    its sibling helper modules.
    #>
    $workspaceModulePath = Join-Path $PSScriptRoot "bootstrap-schema-workspace.psm1"
    if (-not (Test-Path -LiteralPath $workspaceModulePath)) {
        return
    }

    Import-Module $workspaceModulePath -Force
    Resolve-BootstrapSchemaWorkspace | Out-Null
}

function Test-WrapperManifestClaimsStaged {
    <#
    .SYNOPSIS
    Returns $true only when the on-disk bootstrap manifest already carries BOTH the claims and
    seed sections, i.e. prepare-dms-claims.ps1 has completed for the staged workspace.

    The wrapper uses this to detect a schema-only manifest — one written by prepare-dms-schema.ps1
    without a following prepare-dms-claims.ps1 — so the staging phase can complete it before any
    Docker/Configuration Service side effects. Without this, the schema-only manifest passes Assert-WrapperStagedSchemaWorkspace
    (which validates the schema workspace only) and infrastructure starts; start-local-dms.ps1 then
    activates staged claims and runs the claims-ready gate, both of which require the claims/seed
    sections and throw after the stack is already up.

    Bare JSON parse keeps the wrapper independent of bootstrap-manifest.psm1 in sandboxed Pester
    invocations (mirrors the ApiSchemaPath preflight in Invoke-BootstrapWrapper). Property presence
    is tested via PSObject.Properties so the check is safe regardless of Set-StrictMode. A missing,
    empty, malformed, or unreadable manifest is reported as "claims not staged" so the staging phase
    runs prepare-dms-claims.ps1, which then surfaces the authoritative manifest error.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$ManifestPath
    )

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        return $false
    }

    try {
        $rawManifestContent = Get-Content -LiteralPath $ManifestPath -Raw -ErrorAction Stop
        if ([string]::IsNullOrWhiteSpace($rawManifestContent)) {
            return $false
        }

        $parsedManifest = $rawManifestContent | ConvertFrom-Json -ErrorAction Stop
        if ($null -eq $parsedManifest) {
            return $false
        }

        $claimsProperty = $parsedManifest.PSObject.Properties['claims']
        $seedProperty = $parsedManifest.PSObject.Properties['seed']
        return ($null -ne $claimsProperty -and $null -ne $claimsProperty.Value -and
                $null -ne $seedProperty -and $null -ne $seedProperty.Value)
    }
    catch {
        return $false
    }
}

function Get-WrapperManifestSchemaIdentity {
    <#
    .SYNOPSIS
    Reads the staged bootstrap manifest's schema.selectionMode, schema.selectedPackages, and
    schema.selectedExtensions - the schema-section fields that together identify which package set
    (if any) drove a Standard-mode staged workspace. Returns $null when the manifest is missing,
    empty, malformed, unreadable, or lacks schema.selectionMode.

    Bare JSON parse keeps this independent of bootstrap-manifest.psm1 in sandboxed Pester invocations
    (mirrors Test-WrapperManifestClaimsStaged). Property presence is tested via PSObject.Properties so
    the check is safe regardless of Set-StrictMode.
    #>
    param(
        [Parameter(Mandatory)]
        [string]
        $ManifestPath
    )

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        return $null
    }

    try {
        $rawManifestContent = Get-Content -LiteralPath $ManifestPath -Raw -ErrorAction Stop
        if ([string]::IsNullOrWhiteSpace($rawManifestContent)) {
            return $null
        }

        $parsedManifest = $rawManifestContent | ConvertFrom-Json -ErrorAction Stop
        if ($null -eq $parsedManifest) {
            return $null
        }

        $schemaProperty = $parsedManifest.PSObject.Properties['schema']
        if ($null -eq $schemaProperty -or $null -eq $schemaProperty.Value) {
            return $null
        }

        $selectionModeProperty = $schemaProperty.Value.PSObject.Properties['selectionMode']
        if ($null -eq $selectionModeProperty -or [string]::IsNullOrWhiteSpace([string]$selectionModeProperty.Value)) {
            return $null
        }

        # $null here (rather than an empty array) means the property is absent entirely. Extensions
        # remain useful diagnostics, but Standard-mode reuse is decided from selectedPackages so a
        # core-only package/version switch cannot pass through two matching empty extension sets.
        # The assignment is split into its own statement because PowerShell flattens an empty-array
        # branch value of a captured if/else expression to $null; a plain assignment does not.
        $selectedExtensionsProperty = $schemaProperty.Value.PSObject.Properties['selectedExtensions']
        $selectedExtensions = $null
        if ($null -ne $selectedExtensionsProperty -and $null -ne $selectedExtensionsProperty.Value) {
            $selectedExtensions = @($selectedExtensionsProperty.Value | ForEach-Object { [string]$_ })
        }

        # Same $null-vs-empty contract as selectedExtensions above. A Standard workspace staged
        # before selectedPackages was recorded is intentionally unverifiable and therefore stale;
        # the caller never falls back to the coarser extension-only identity.
        $selectedPackagesProperty = $schemaProperty.Value.PSObject.Properties['selectedPackages']
        $selectedPackages = $null
        if ($null -ne $selectedPackagesProperty -and $null -ne $selectedPackagesProperty.Value) {
            $selectedPackages = @($selectedPackagesProperty.Value | ForEach-Object { [string]$_ })
        }

        return [pscustomobject]@{
            SelectionMode      = [string]$selectionModeProperty.Value
            SelectedExtensions = $selectedExtensions
            SelectedPackages   = $selectedPackages
        }
    }
    catch {
        return $null
    }
}

function Get-WrapperEffectiveSchemaPackage {
    <#
    .SYNOPSIS
    Derives the package identity set ("<packageId>@<version>" per entry) declared by the effective
    env file's SCHEMA_PACKAGES value - the same identity strings prepare-dms-schema.ps1 records
    into schema.selectedPackages when its SCHEMA_PACKAGES-driven staging runs, so the two sides
    are directly comparable without downloading or hashing anything. Versions are the REQUESTED
    values as declared, and feed URLs deliberately do not participate: the same package id and
    version resolved from a different (or defaulted) feed is the same staged identity.

    Uses schema-package-utility.psm1 for the same quoted-JSON parsing as prepare-dms-schema.ps1.
    Missing SCHEMA_PACKAGES is the one non-error fallback: it resolves the exact catalog-pinned core
    identity that prepare-dms-schema.ps1 stages in direct standard mode. A present but malformed or
    empty value throws instead of becoming an empty expected set; otherwise malformed input could
    make a core-only stale workspace look current.
    #>
    param(
        [Parameter(Mandatory)]
        [string]
        $EnvironmentFile
    )

    if (-not (Test-Path -LiteralPath $EnvironmentFile -PathType Leaf)) {
        throw "Cannot validate staged schema packages because the effective environment file was not found: $EnvironmentFile"
    }

    $environmentFileContent = Get-Content -LiteralPath $EnvironmentFile -Raw -ErrorAction Stop
    if ($environmentFileContent -notmatch "(?m)^[ \t]*SCHEMA_PACKAGES[ \t]*=") {
        $catalogModulePath = Join-Path $PSScriptRoot "bootstrap-schema-catalog.psm1"
        if (-not (Test-Path -LiteralPath $catalogModulePath -PathType Leaf)) {
            throw "Cannot resolve the catalog-pinned core schema identity because '$catalogModulePath' was not found."
        }

        Import-Module $catalogModulePath -Force
        $corePackage = Get-StandardCorePackage
        return @("$($corePackage.Id)@$($corePackage.Version)")
    }

    $schemaPackageUtilityPath = Join-Path $PSScriptRoot "../schema-package-utility.psm1"
    if (-not (Test-Path -LiteralPath $schemaPackageUtilityPath -PathType Leaf)) {
        throw "Cannot validate SCHEMA_PACKAGES because '$schemaPackageUtilityPath' was not found."
    }
    Import-Module $schemaPackageUtilityPath -Force

    $schemaPackages = @(Get-SchemaPackagesFromEnvironmentFile -EnvironmentFilePath $EnvironmentFile)
    $corePackageIdPattern = '^EdFi\.DataStandard\d+\.ApiSchema$'
    $coreEntryCount = @($schemaPackages | Where-Object { ([string]$_.name) -match $corePackageIdPattern }).Count
    if ($coreEntryCount -ne 1) {
        throw "SCHEMA_PACKAGES in '$EnvironmentFile' must list exactly one core package (EdFi.DataStandard<NN>.ApiSchema). Found $coreEntryCount."
    }

    $expectedPackages = [System.Collections.Generic.List[string]]::new()
    $identitySet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($schemaPackage in $schemaPackages) {
        $packageName = [string]$schemaPackage.name
        $packageVersion = [string]$schemaPackage.version
        if ([string]::IsNullOrWhiteSpace($packageName) -or [string]::IsNullOrWhiteSpace($packageVersion)) {
            throw "SCHEMA_PACKAGES in '$EnvironmentFile' contains an entry without both name and version."
        }

        $identity = "$packageName@$packageVersion"
        if (-not $identitySet.Add($identity)) {
            throw "SCHEMA_PACKAGES in '$EnvironmentFile' contains duplicate package identity '$identity'."
        }

        $null = $expectedPackages.Add($identity)
    }

    return $expectedPackages.ToArray()
}

function Test-WrapperManifestSchemaPackagesCurrent {
    <#
    .SYNOPSIS
    Returns $true when the staged bootstrap manifest's recorded schema-package identity still
    matches the effective env file's SCHEMA_PACKAGES value, so the wrapper can safely reuse the
    staged schema workspace instead of re-running prepare-dms-schema.ps1.

    Standard-mode reuse always requires the exact schema.selectedPackages identity set recorded by
    prepare-dms-schema.ps1. This catches package-version bumps and core-package switches even when
    both extension sets are empty. A legacy Standard manifest without selectedPackages is rejected
    with the normal workspace-cleanup guidance; accepting it through an extension-only fallback
    would make core-only identity unverifiable.

    Only schema.selectionMode "Standard" (package-backed) manifests are compared: "ApiSchemaPath"
    (expert filesystem) manifests are not driven by SCHEMA_PACKAGES at all, so forcing a comparison
    against it would treat an intentional manual/expert override as a mismatch and discard a
    hand-staged workspace that may carry custom extensions. Those are always reported as matching
    (reuse as-is), consistent with the staging block's existing "reuse an already-staged workspace
    as-is" contract. Any other selectionMode is invalid and is reported as not matching.

    A missing, empty, malformed, or unreadable manifest, or one missing schema.selectionMode, is
    reported as "not matching". When a manifest is present, the wrapper then stops before any
    package download or Docker/Configuration Service side effect with the workspace-removal guidance.

    .PARAMETER ManifestPath
    Path to the staged bootstrap-manifest.json.

    .PARAMETER EnvironmentFile
    Path to the effective env file whose SCHEMA_PACKAGES value is the comparison target.
    #>
    param(
        [Parameter(Mandatory)]
        [string]
        $ManifestPath,

        [Parameter(Mandatory)]
        [string]
        $EnvironmentFile
    )

    $manifestSchemaIdentity = Get-WrapperManifestSchemaIdentity -ManifestPath $ManifestPath
    if ($null -eq $manifestSchemaIdentity) {
        return $false
    }

    if ($manifestSchemaIdentity.SelectionMode -eq "ApiSchemaPath") {
        return $true
    }
    if ($manifestSchemaIdentity.SelectionMode -ne "Standard") {
        return $false
    }

    $stagedPackages = @()
    if ($null -ne $manifestSchemaIdentity.SelectedPackages) {
        $stagedPackages = @($manifestSchemaIdentity.SelectedPackages)
    }
    if ($stagedPackages.Count -eq 0) {
        return $false
    }

    $expectedPackages = @(Get-WrapperEffectiveSchemaPackage -EnvironmentFile $EnvironmentFile)
    $stagedPackageSet = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase
    )
    foreach ($stagedPackage in $stagedPackages) {
        if ([string]::IsNullOrWhiteSpace([string]$stagedPackage) -or -not $stagedPackageSet.Add([string]$stagedPackage)) {
            return $false
        }
    }
    if ($stagedPackageSet.Count -ne $expectedPackages.Count) {
        return $false
    }

    foreach ($expectedPackage in $expectedPackages) {
        if (-not $stagedPackageSet.Contains($expectedPackage)) {
            return $false
        }
    }

    return $true
}

function Resolve-WrapperEnvironmentFilePath {
    <#
    .SYNOPSIS
    Resolves the base env file path using the same defaults as the shared resolver in
    env-utility.psm1: explicit path, else .env — seeded once from .env.example when absent.
    The seeding is replicated inline (not delegated) because the wrapper-argument Pester
    sandbox loads this module without its env-utility sibling.
    #>
    param(
        [string]$BaseEnvironmentFile
    )

    if ([string]::IsNullOrWhiteSpace($BaseEnvironmentFile)) {
        $defaultEnv = Join-Path $PSScriptRoot ".env"
        if (-not (Test-Path -LiteralPath $defaultEnv -PathType Leaf)) {
            $exampleEnv = Join-Path $PSScriptRoot ".env.example"
            if (Test-Path -LiteralPath $exampleEnv -PathType Leaf) {
                Copy-Item -LiteralPath $exampleEnv -Destination $defaultEnv
                Write-Information "No .env found; created $defaultEnv from .env.example. Edit it to customize local settings." -InformationAction Continue
            }
        }
        $BaseEnvironmentFile = $defaultEnv
    }
    elseif (-not [System.IO.Path]::IsPathRooted($BaseEnvironmentFile)) {
        $BaseEnvironmentFile = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $BaseEnvironmentFile))
    }

    return $BaseEnvironmentFile
}

function Resolve-WrapperIdentityProvider {
    <#
    .SYNOPSIS
    Resolves the identity provider used by BOTH the start and seed phases so a single wrapper
    invocation can't end up with infra started under one provider and seed authenticated under
    another. Order: explicit wrapper flag, effective env file's CONFIGURATION_SERVICE_IDENTITY_PROVIDER,
    "self-contained" fallback (matching the start scripts' default). Degrades to "self-contained"
    when the env-utility sibling module is unavailable (wrapper-argument Pester test sandbox).
    #>
    param(
        [string]$ExplicitProvider,
        [switch]$ExplicitProviderSupplied,
        [string]$EffectiveEnvironmentFile
    )

    $supported = @("keycloak", "self-contained")

    if ($ExplicitProviderSupplied -and -not [string]::IsNullOrWhiteSpace($ExplicitProvider)) {
        $provider = $ExplicitProvider.Trim().ToLowerInvariant()
        if ($supported -notcontains $provider) {
            throw "Unsupported identity provider '$ExplicitProvider'. Supported values: $($supported -join ', ')."
        }
        return $provider
    }

    $envUtilityPath = Join-Path $PSScriptRoot "env-utility.psm1"
    if (
        -not (Test-Path -LiteralPath $envUtilityPath) `
        -or [string]::IsNullOrWhiteSpace($EffectiveEnvironmentFile) `
        -or -not (Test-Path -LiteralPath $EffectiveEnvironmentFile)
    ) {
        return "self-contained"
    }

    Import-Module $envUtilityPath -Force
    $envValues = ReadValuesFromEnvFile -EnvironmentFile $EffectiveEnvironmentFile
    if ($envValues -is [System.Collections.IDictionary] -and $envValues.ContainsKey("CONFIGURATION_SERVICE_IDENTITY_PROVIDER")) {
        $envValue = [string]$envValues["CONFIGURATION_SERVICE_IDENTITY_PROVIDER"]
        if (-not [string]::IsNullOrWhiteSpace($envValue)) {
            $provider = $envValue.Trim().ToLowerInvariant()
            if ($supported -notcontains $provider) {
                throw "Unsupported identity provider '$envValue' (from env file). Supported values: $($supported -join ', ')."
            }
            return $provider
        }
    }
    return "self-contained"
}

function Resolve-WrapperSelectedDataStoreIds {
    <#
    .SYNOPSIS
    Extracts the configured data store ids from configure-local-data-store.ps1's
    structured result, preferring the documented SelectedDataStoreIds property and falling
    back to DataStoreIds. See command-boundaries.md Section 3.4.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseSingularNouns', '', Justification = 'Helper returns a collection of data store ids; the plural noun is the documented contract.')]
    param(
        [Parameter(Mandatory)]
        $ConfigureResult
    )

    if ($null -eq $ConfigureResult) {
        return [long[]]@()
    }

    foreach ($name in @("SelectedDataStoreIds", "DataStoreIds")) {
        if ($ConfigureResult -is [System.Collections.IDictionary]) {
            if ($ConfigureResult.Contains($name)) {
                $value = $ConfigureResult[$name]
                if ($null -ne $value) {
                    return [long[]]@($value)
                }
            }
            continue
        }

        $property = $ConfigureResult.PSObject.Properties[$name]
        if ($null -ne $property -and $null -ne $property.Value) {
            return [long[]]@($property.Value)
        }
    }

    throw "configure-local-data-store.ps1 result is missing SelectedDataStoreIds (and the DataStoreIds alias)."
}

function Resolve-WrapperSmokeTestSummary {
    <#
    .SYNOPSIS
    Formats the smoke-test credential summary from configure-local-data-store.ps1's structured
    result, once for a completed run and once for a run that fails after the credential was
    created. Both are built here, right after configure, so printing them later needs no import,
    environment read, validation, or formatting. Throws a value-free contract error when the result
    carries no usable SmokeTestCredential.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'ConfigureResult', Justification = 'ConfigureResult is read inside the $readProperty script block, which the analyzer does not track.')]
    param(
        [Parameter(Mandatory)]
        $ConfigureResult,

        [string]$DmsBaseUrl,

        # DMS prefixes its routes with the tenant only when its own multi-tenancy is enabled; the
        # result's tenant scopes the Configuration Service calls either way.
        [switch]$DmsMultiTenancy,

        [switch]$SelfContainedIdentity,

        # DMS runs in the IDE with its own AppSettings:MultiTenancy, which this run does not read, so
        # the completed summary states the value its target assumes.
        [switch]$IdeHostedDms
    )

    $readProperty = {
        param([string]$Name)
        if ($ConfigureResult -is [System.Collections.IDictionary]) {
            if ($ConfigureResult.Contains($Name)) { $ConfigureResult[$Name] }
        }
        elseif ($null -ne $ConfigureResult -and $null -ne $ConfigureResult.PSObject.Properties[$Name]) {
            $ConfigureResult.PSObject.Properties[$Name].Value
        }
    }

    $summaryArgs = @{
        Credential = & $readProperty "SmokeTestCredential"
        DmsBaseUrl = $DmsBaseUrl
        Tenant = if ($DmsMultiTenancy) { [string](& $readProperty "Tenant") } else { "" }
        RouteContexts = @(& $readProperty "RouteContexts")
        SelfContainedIdentity = $SelfContainedIdentity
    }

    try {
        $complete = @(Get-SmokeTestCredentialSummary @summaryArgs)
        if ($IdeHostedDms) {
            $complete += "IDE-hosted DMS: the target above assumes it runs with AppSettings:MultiTenancy=$(if ($DmsMultiTenancy) { 'true' } else { 'false' }), as DMS_MULTI_TENANCY resolves for this env file. This run does not read the IDE's configuration; set it to match, or the printed routes will not resolve."
        }
        return [pscustomobject]@{
            Complete = $complete
            Incomplete = @(Get-SmokeTestCredentialSummary @summaryArgs -Incomplete)
        }
    }
    catch {
        throw "configure-local-data-store.ps1 was run with -AddSmokeTestCredentials but returned no usable SmokeTestCredential; values are withheld."
    }
}

function Invoke-BootstrapWrapper {
    <#
    .SYNOPSIS
    Executes the bootstrap wrapper body: env-file resolution, infrastructure phase, optional
    seed phase. Targets the start script identified by -StartScriptName.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [ValidateSet("start-local-dms.ps1", "start-published-dms.ps1")]
        [string]$StartScriptName,

        [Switch]$LoadSeedData,

        [ValidateSet("Minimal", "Populated")]
        [string]$SeedTemplate,

        [string]$SeedDataPath,

        [string[]]$AdditionalNamespacePrefix = @(),

        [string]$EnvironmentFile,

        [ValidateSet("keycloak", "self-contained")]
        [string]$IdentityProvider,

        [Switch]$EnableKafkaUI,

        [Switch]$EnableKafkaCdc,
        [string]$CdcBindingStatePath,
        [string]$CdcSettingsPath,
        [string]$DataStoreDatabaseName,

        # Shared E2E composition preserves its already selected package surface and prepares
        # its separate snapshot before admission. Ordinary bootstrap keeps its defaults.
        [switch]$UseEnvironmentFileSchemaSettings,
        [Alias("RebuildLocalImages")]
        [switch]$Rebuild,
        [scriptblock]$BeforeCdcAdmission,
        [string]$OriginalEnvironmentFile,

        [Switch]$EnableSwaggerUI,

        [Switch]$EnableConfig,

        [Switch]$AddExtensionSecurityMetadata,

        # Test-only: stage the test-owned E2E claim sets. Forwarded to prepare-dms-claims.ps1, which
        # then always runs in the staging phase so a workspace staged without them is rejected before
        # infrastructure starts. Only the Kafka CDC E2E setup passes this.
        [Switch]$IncludeE2EClaimSets,

        [Switch]$NoDataStore,

        [Switch]$AddSmokeTestCredentials,

        [string]$SchoolYearRange = "",

        # IDE workflow: stop before DMS startup so the developer can launch DMS in an IDE debugger.
        # When combined with -DmsBaseUrl, after configure + provision the wrapper waits for the
        # IDE-hosted DMS to become healthy before returning (or optionally loading seed data).
        # Must not be forwarded to start-published-dms.ps1 (D5: IDE shapes are local-only).
        [Switch]$InfraOnly,

        # IDE workflow: base URL of an IDE-hosted DMS process to health-wait after infrastructure
        # startup, configure, and provision. Valid only with -InfraOnly; rejected without it.
        # The value is held locally and NOT forwarded to the initial start-script infra invocation;
        # it is forwarded only to the post-provision start-script health-wait invocation and,
        # when -LoadSeedData is also requested, to load-dms-seed-data.ps1.
        [string]$DmsBaseUrl,

        # Database engine for the DMS datastore ("postgresql" or "mssql"). Forwarded to the
        # configure phase and to the start phase, both of which understand -DatabaseEngine
        # regardless of whether the target is start-local-dms.ps1 or start-published-dms.ps1.
        [ValidateSet("postgresql", "mssql")]
        [string]$DatabaseEngine = "postgresql",

        # Redirects the CMS (Configuration Service) database to a dedicated
        # edfi_configurationservice database instead of sharing the DMS datastore database.
        # Forwarded to the start-script invocations below and to both datastore phases, because
        # each owns a different half of the same rule that the DMS datastore may not land in the
        # dedicated Configuration Service database: configure-local-data-store.ps1 judges a name it
        # is about to register, and provision-dms-schema.ps1 judges the database each selected
        # target actually resolves to - the only place a REUSED data store's stored connection
        # string is known. Supported on both database engines.
        [Switch]$SeparateConfigDatabase,

        # Data standard version for the local-bootstrap package surface. For
        # start-local-dms.ps1 the .env.bootstrap.<token> overlay is always composed onto the
        # base env file (DS 5.2, the default: core + TPDM; DS 6.1: core only) before any phase
        # reads it, so local bootstraps have a canonical package surface no matter what the base
        # env file's own SCHEMA_PACKAGES holds. For start-published-dms.ps1 the overlay is
        # composed ONLY when the caller explicitly supplies this parameter: published bootstraps
        # predate overlay composition, and composing unconditionally would silently replace a
        # custom base env file's SCHEMA_PACKAGES / DATABASE_TEMPLATE_PACKAGE values for published
        # workflows that never asked for a data-standard override. The default is declared here
        # as well as on the entry scripts because PowerShell defaults are not part of
        # $PSBoundParameters and would otherwise not reach this function. Deliberately NOT
        # forwarded to the start scripts: their -DataStandardVersion composes the shared
        # E2E-shaped .env.ds<NN> overlays (which add the Sample/Homograph test extensions) and
        # would override this surface.
        [ValidateSet("5.2", "6.1")]
        [string]$DataStandardVersion = "5.2",

        # Restore mode: restore the DMS datastore from a trusted database-template package of
        # this kind (Minimal or Populated) before services start. Mutually exclusive with
        # -InfraOnly, -NoDataStore, and -SchoolYearRange (one invocation = one route-unqualified
        # physical target), and combining -LoadSeedData turns it into the explicit supplemental
        # seed, which requires its own -SeedTemplate or -SeedDataPath. Refused with
        # -EnableKafkaCdc, with -IncludeE2EClaimSets (the candidate stages claims without them),
        # with -Rebuild, and, on PostgreSQL only, while POSTGRES_USE_TMPFS=true.
        [ValidateSet("Minimal", "Populated")]
        [string]$RestoreTemplate,

        # Restore mode: explicit local package source - a directory holding exactly one matching
        # template .nupkg and its sibling attestation document. Requires -RestoreTemplate.
        # Without it, restore mode resolves the package from the configured NuGet feed using
        # DATABASE_TEMPLATE_PACKAGE / DATABASE_TEMPLATE_NUGET_VERSION.
        [string]$PackageDirectory,

        # Restore mode: an image build (build-dms.ps1's DockerBuild step) run once the package is
        # authenticated, staged, and cross-checked, before the stop proof and any container
        # start, so a rejected package never triggers Docker activity. Requires -RestoreTemplate.
        [scriptblock]$RestoreImageBuild
    )

    $ErrorActionPreference = "Stop"

    # ValidateSet accepts any casing, but the restore manifest checks compare against the
    # canonical spellings case-sensitively, so every phase receives the canonical value.
    $DatabaseEngine = $DatabaseEngine.ToLowerInvariant()
    if (-not [string]::IsNullOrWhiteSpace($RestoreTemplate)) {
        $RestoreTemplate = if ($RestoreTemplate -ieq "Minimal") { "Minimal" } else { "Populated" }
    }

    # Restore mode and CDC bootstrap are mutually exclusive. A restore replaces the datastore
    # from a packaged artifact and deliberately skips the provision phase, but CDC enablement is
    # driven by that phase's authoritative provisioning receipt - so the combination would run the
    # ENTIRE destructive restore and only then fail on the missing receipt, after the target
    # database was already replaced. Rejected ahead of the CDC validation below so neither
    # feature's setup runs for a request that can never succeed.
    if ($EnableKafkaCdc -and $PSBoundParameters.ContainsKey('RestoreTemplate') -and -not [string]::IsNullOrWhiteSpace($RestoreTemplate)) {
        throw "-RestoreTemplate is not valid with -EnableKafkaCdc. A restore skips the provision phase that produces the CDC provisioning receipt; enable CDC on a bootstrap that provisions its own schema."
    }

    if ($EnableKafkaCdc) {
        if (-not $SeparateConfigDatabase -or $NoDataStore -or $SchoolYearRange -or $DmsBaseUrl -or
            [string]::IsNullOrWhiteSpace($CdcSettingsPath) -or
            $DataStoreDatabaseName -cnotmatch '^[a-z][a-z0-9_]{0,62}$') {
            throw 'CDC bootstrap requires -SeparateConfigDatabase, -CdcSettingsPath and a dedicated -DataStoreDatabaseName; NoDataStore, SchoolYearRange and DmsBaseUrl are unsupported.'
        }
        $CdcSettingsPath = [IO.Path]::GetFullPath($CdcSettingsPath)
        if (-not $CdcBindingStatePath) { $CdcBindingStatePath = Join-Path $PSScriptRoot '.cdc-state' }
        $CdcBindingStatePath = [IO.Path]::GetFullPath($CdcBindingStatePath)
        Import-Module (Join-Path $PSScriptRoot 'bootstrap-cdc.psm1') -Force
        $cdcSettings = Read-BootstrapCdcSettings -Path $CdcSettingsPath -DatabaseEngine $DatabaseEngine
        $cdcProject = if ($StartScriptName -eq 'start-local-dms.ps1') { 'dms-local' } else { 'dms-published' }
        $cdcOwnership = @{ Project = $cdcProject; DatabaseEngine = $DatabaseEngine; CmsPort = ([uri]$cdcSettings.ConfigurationServiceSettings.BaseUrl).Port }
        Assert-BootstrapCdcOfflineOwnership @cdcOwnership
    }
    elseif ($CdcSettingsPath) { throw '-CdcSettingsPath requires -EnableKafkaCdc.' }
    elseif ($CdcBindingStatePath) { $CdcBindingStatePath = [IO.Path]::GetFullPath($CdcBindingStatePath) }

    # Fail fast: IDE workflow shape parameter validation — runs before any phase invocation.
    # -DmsBaseUrl is only valid with -InfraOnly; reject it without -InfraOnly so a misuse
    # never reaches Docker or CMS state.
    $dmsBaseUrlSupplied = $PSBoundParameters.ContainsKey('DmsBaseUrl') -and -not [string]::IsNullOrWhiteSpace($DmsBaseUrl)
    if ($dmsBaseUrlSupplied -and -not $InfraOnly) {
        throw "-DmsBaseUrl requires -InfraOnly. Use: bootstrap-local-dms.ps1 -InfraOnly -DmsBaseUrl <url>"
    }

    # -LoadSeedData combined with -InfraOnly but WITHOUT -DmsBaseUrl is rejected because the
    # terminal pre-DMS shape has no running DMS process: seed delivery requires a healthy DMS
    # endpoint and there is none when the workflow stops before DMS startup.
    if ($LoadSeedData -and $InfraOnly -and -not $dmsBaseUrlSupplied) {
        throw "-LoadSeedData with -InfraOnly requires -DmsBaseUrl. The terminal pre-DMS shape stops before any DMS process is running; seed delivery requires a healthy DMS endpoint. Supply -DmsBaseUrl to enable the health-wait continuation and seed phase."
    }

    # Fail fast: validate -SchoolYearRange before any phase invocation. The format also gets parsed
    # again below for the seed phase; hoisting both the regex check and the StartYear <= EndYear
    # check here prevents a malformed or descending range from silently triggering Docker startup +
    # CMS state mutation before the late parse-time throw.
    if (-not [string]::IsNullOrWhiteSpace($SchoolYearRange)) {
        if ($SchoolYearRange -notmatch '^(\d{4})-(\d{4})$') {
            throw "Invalid -SchoolYearRange '$SchoolYearRange'. Expected StartYear-EndYear (e.g. 2024-2025)."
        }
        $rangeStartYear = [int]$Matches[1]
        $rangeEndYear = [int]$Matches[2]
        if ($rangeStartYear -gt $rangeEndYear) {
            throw "Invalid -SchoolYearRange '$SchoolYearRange'. StartYear ($rangeStartYear) must be less than or equal to EndYear ($rangeEndYear)."
        }
    }

    # $seedDataPathSupplied is read by the seed-flag preflights below and by the caller-CWD
    # path normalization that runs regardless of -LoadSeedData, so both predicates live at
    # function entry rather than inside the -LoadSeedData branch.
    $seedTemplateSupplied = $PSBoundParameters.ContainsKey('SeedTemplate') -and -not [string]::IsNullOrWhiteSpace($SeedTemplate)
    $seedDataPathSupplied = $PSBoundParameters.ContainsKey('SeedDataPath') -and -not [string]::IsNullOrWhiteSpace($SeedDataPath)

    # Fail fast: restore-mode parameter surface. Every exclusion rejects BEFORE any phase
    # invocation, so a known-bad restore request never reaches Docker, CMS, or the workspace.
    $restoreTemplateSupplied = $PSBoundParameters.ContainsKey('RestoreTemplate') -and -not [string]::IsNullOrWhiteSpace($RestoreTemplate)
    $packageDirectorySupplied = $PSBoundParameters.ContainsKey('PackageDirectory') -and -not [string]::IsNullOrWhiteSpace($PackageDirectory)
    if ($packageDirectorySupplied -and -not $restoreTemplateSupplied) {
        throw "-PackageDirectory requires -RestoreTemplate. The directory only selects WHERE the template package comes from; -RestoreTemplate Minimal|Populated selects the restore itself."
    }
    if ($null -ne $RestoreImageBuild -and -not $restoreTemplateSupplied) {
        throw "-RestoreImageBuild requires -RestoreTemplate. Outside restore mode nothing would run the image build."
    }
    if ($restoreTemplateSupplied) {
        if ($InfraOnly) {
            throw "-RestoreTemplate is not valid with -InfraOnly. A restore replaces the target datastore and then starts the full stack; the IDE pre-DMS shape is not supported in restore mode."
        }
        if ($NoDataStore) {
            throw "-RestoreTemplate is not valid with -NoDataStore. A restore's entire purpose is the datastore that -NoDataStore asks the configure phase to skip."
        }
        if (-not [string]::IsNullOrWhiteSpace($SchoolYearRange)) {
            throw "-RestoreTemplate is not valid with -SchoolYearRange. One restore invocation replaces exactly one route-unqualified physical target."
        }
        if ($IncludeE2EClaimSets) {
            throw "-RestoreTemplate is not valid with -IncludeE2EClaimSets. The restore candidate stages claims without the test-only E2E claim sets, so they would be silently dropped; stage them on a bootstrap that provisions its own schema."
        }
        # -Rebuild reaches only the -InfraOnly start, which in restore mode runs after the target
        # was replaced, so a failed image build would leave a restored target without CMS or DMS.
        if ($Rebuild) {
            throw "-RestoreTemplate is not valid with -Rebuild. A restore that needs an image build must run through build-dms.ps1 StartEnvironment with -RestoreTemplate, which builds the image after the package and candidate workspace are validated and before database preflight."
        }
        # The start scripts read POSTGRES_USE_TMPFS from the process environment only. With it,
        # the database lives in container memory, and the -InfraOnly start after the restore
        # recreates the db container (its POSTGRES_DB_NAME returns from the generated preflight
        # name to the target), so the restored target would be lost while provisioning is skipped.
        if ($DatabaseEngine -eq "postgresql" -and
            [string]::Equals($env:POSTGRES_USE_TMPFS, "true", [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "-RestoreTemplate is not valid with POSTGRES_USE_TMPFS=true. The PostgreSQL data directory would be in container memory, and the restored database would be lost when the stack restarts the database container after the restore. Clear POSTGRES_USE_TMPFS for restore runs."
        }
        if ($LoadSeedData -and -not ($seedTemplateSupplied -or $seedDataPathSupplied)) {
            throw "-LoadSeedData with -RestoreTemplate is the explicit supplemental seed and requires its own seed source (-SeedTemplate or -SeedDataPath). A bare -LoadSeedData is ambiguous in restore mode: the restored template already carries its data."
        }
    }

    # Pre-start seed preflights: catch mutually-exclusive seed-source flags and ApiSchemaPath combos
    # here so a known-bad -LoadSeedData invocation doesn't first spin up Docker + CMS state.
    # load-dms-seed-data.ps1's Read-SeedManifest / Assert-SeedSelectionInputs remain the authoritative
    # validators; the checks below are a fail-fast convenience.
    if ($LoadSeedData) {
        if ($seedTemplateSupplied -and $seedDataPathSupplied) {
            throw "-SeedTemplate and -SeedDataPath are mutually exclusive. Provide at most one."
        }

        # The schema/claims staging phase below guarantees a Standard-mode manifest exists before any
        # Docker or CMS state is created: when no workspace is staged it stages package-backed standard mode
        # from the effective SCHEMA_PACKAGES set (or the catalog core-only fallback when the env has no set),
        # for which -SeedTemplate is valid, so there is nothing to pre-validate. Only when a manifest
        # ALREADY exists (a manual/expert pre-stage flow) do the ApiSchemaPath seed-source rules apply;
        # they are checked here so a known-bad -LoadSeedData invocation fails fast before the start phase.
        $expectedManifest = Join-Path $PSScriptRoot ".bootstrap/bootstrap-manifest.json"
        # In restore mode the ACTIVE manifest is stale by definition - the run replaces it with a
        # candidate the prepare phases build in Standard mode (where both -SeedTemplate and
        # -SeedDataPath are valid) - so its selectionMode must not veto the supplemental seed.
        # load-dms-seed-data.ps1 remains the authoritative validator against the workspace that
        # actually exists when the seed phase runs.
        if ((Test-Path -LiteralPath $expectedManifest -PathType Leaf) -and -not $restoreTemplateSupplied) {
            # Bare JSON parse keeps the wrapper independent of bootstrap-manifest.psm1 in sandboxed
            # Pester invocations. Malformed/empty manifests defer to load-dms-seed-data.ps1's
            # Read-SeedManifest for the authoritative error rather than throwing here.
            $manifestSelectionMode = $null
            try {
                $rawManifestContent = Get-Content -LiteralPath $expectedManifest -Raw -ErrorAction Stop
                if (-not [string]::IsNullOrWhiteSpace($rawManifestContent)) {
                    $parsedManifest = $rawManifestContent | ConvertFrom-Json -ErrorAction Stop
                    if ($null -ne $parsedManifest -and $null -ne $parsedManifest.schema -and -not [string]::IsNullOrWhiteSpace([string]$parsedManifest.schema.selectionMode)) {
                        $manifestSelectionMode = [string]$parsedManifest.schema.selectionMode
                    }
                }
            }
            catch {
                $manifestSelectionMode = $null
            }

            if ($manifestSelectionMode -eq "ApiSchemaPath") {
                if ($seedTemplateSupplied) {
                    throw "Expert mode (bootstrap-manifest.schema.selectionMode=ApiSchemaPath) does not support -SeedTemplate. Provide -SeedDataPath instead."
                }
                if (-not $seedDataPathSupplied) {
                    throw "Expert mode (bootstrap-manifest.schema.selectionMode=ApiSchemaPath) requires -SeedDataPath. No built-in seed template is available in this mode."
                }
            }
        }
    }

    # Normalize -SeedDataPath against the caller's CWD before Push-Location $PSScriptRoot, so a
    # relative path supplied from any directory still resolves correctly. The Push-Location below
    # would otherwise reinterpret the relative path against eng/docker-compose/.
    if ($seedDataPathSupplied -and -not [System.IO.Path]::IsPathRooted($SeedDataPath)) {
        $SeedDataPath = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $SeedDataPath))
    }

    # Same caller-CWD normalization for -PackageDirectory: the restore package source must
    # resolve against the directory the operator invoked from, not eng/docker-compose/.
    if ($packageDirectorySupplied -and -not [System.IO.Path]::IsPathRooted($PackageDirectory)) {
        $PackageDirectory = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $PackageDirectory))
    }

    # Same caller-CWD normalization for -EnvironmentFile: Get-EffectiveBootstrapEnvFile's relative-
    # path fallback uses (Get-Location).Path, which becomes eng/docker-compose after Push-Location.
    # Without this, `bootstrap-local-dms.ps1 -EnvironmentFile eng/docker-compose/.env.e2e -LoadSeedData`
    # from the repo root would resolve to eng/docker-compose/eng/docker-compose/.env.e2e and the
    # derived-env materialization would fail before any phase starts.
    if ($PSBoundParameters.ContainsKey('EnvironmentFile') -and -not [string]::IsNullOrWhiteSpace($EnvironmentFile) -and -not [System.IO.Path]::IsPathRooted($EnvironmentFile)) {
        $EnvironmentFile = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $EnvironmentFile))
    }

    # Recover the original handoff before materializing environment overlays or staging schemas.
    # The controller alone decides whether its journal still permits initial enablement.
    $cdcRetry = $null
    if ($EnableKafkaCdc) {
        Import-Module (Join-Path $PSScriptRoot 'cdc-lifecycle.psm1')
        $cdcRetry = Get-CdcBootstrapRetryHandoff -Project $cdcProject -StatePath $CdcBindingStatePath -InputSettingsPath $CdcSettingsPath -DatabaseName $DataStoreDatabaseName
    }

    # -AddSmokeTestCredentials delivery state. The CMS returns the application secret only once, so
    # the summary is formatted right after configure and printed by the finally block below on every
    # return path, including a later phase failure. The formatter and the env helpers that resolve the
    # summary target are loaded here, before any phase runs, so a missing module fails while no
    # credential exists yet.
    $smokeTestSummary = $null
    $smokeTestSummaryBaseUrl = ""
    $smokeTestDmsMultiTenancy = $false
    $wrapperFailed = $false
    if ($AddSmokeTestCredentials) {
        Import-Module (Join-Path $PSScriptRoot "../smoke_test/modules/SmokeTest.psm1") -Force
        Import-Module (Join-Path $PSScriptRoot "env-utility.psm1") -Force
    }

    Push-Location $PSScriptRoot
    try {
        $baseEnvFile = Resolve-WrapperEnvironmentFilePath -BaseEnvironmentFile $EnvironmentFile
        # The caller-supplied (or default-resolved) file this run composes FROM, kept because
        # $baseEnvFile is reassigned to a derived path by each overlay step below. A printed
        # continuation that recomposes the same overlays must start here; handing it a derived file
        # would stack a second generation of them on top.
        $callerEnvFile = $baseEnvFile

        if ($null -ne $cdcRetry) {
            $original = if ($OriginalEnvironmentFile) { $OriginalEnvironmentFile } else { $callerEnvFile }
            if ($original -cne $cdcRetry.OriginalEnvironmentFile) {
                throw 'Initial CDC retry requires the original bootstrap environment file.'
            }
            $effectiveEnvFile = $cdcRetry.EnvironmentFile
            if ($PSBoundParameters.ContainsKey('IdentityProvider') -and $IdentityProvider -ine $cdcRetry.IdentityProvider) {
                throw 'Initial CDC retry IdentityProvider conflicts with the retained deployment.'
            }
            $resolvedIdentityProvider = $cdcRetry.IdentityProvider
            Assert-WrapperStagedSchemaWorkspace
        }
        else {
            # Data-standard selection: compose the LOCAL-BOOTSTRAP overlay (.env.bootstrap.<token>,
            # default DS 5.2) onto the base env before anything reads it, so identity resolution,
            # prepare, configure, provision, and the start phases all see the composed
            # SCHEMA_PACKAGES / data-standard settings from one canonical path. These bootstrap-scoped
            # overlays carry the minimal local surfaces (DS 5.2: core + TPDM; DS 6.1: core only) and
            # are deliberately distinct from the shared .env.ds<NN> overlays, whose E2E/SDK surfaces
            # include the Sample/Homograph test extensions required by CI. For the same reason
            # -DataStandardVersion is NOT forwarded to the start scripts below: they would re-compose
            # the shared overlay over this derived file and silently restore the E2E-shaped
            # SCHEMA_PACKAGES. The start phases receive the derived file through -EnvironmentFile
            # instead.
            #
            # start-local-dms.ps1 ALWAYS composes: local bootstraps are the canonical DS 5.2/6.1 entry
            # point and have no other source of a package surface. start-published-dms.ps1 composes
            # ONLY when the caller explicitly supplies -DataStandardVersion: published bootstraps
            # predate overlay composition and existing custom-base-env workflows rely on their own
            # SCHEMA_PACKAGES / DATABASE_TEMPLATE_PACKAGE values reaching every phase untouched.
            # Custom or extension schema sets remain expert -ApiSchemaPath territory either way.
            $composeDataStandardOverlay = ($StartScriptName -eq "start-local-dms.ps1") -or
                $PSBoundParameters.ContainsKey('DataStandardVersion')
            if ($composeDataStandardOverlay -and -not $UseEnvironmentFileSchemaSettings) {
                # env-utility is imported here because the wrapper's other imports live inside helper
                # functions that run after this block.
                Import-Module (Join-Path $PSScriptRoot "env-utility.psm1") -Force
                $baseEnvFile = Resolve-DataStandardEnvironmentFile `
                    -DataStandardVersion $DataStandardVersion `
                    -BaseEnvironmentFile $baseEnvFile `
                    -DockerComposeRoot $PSScriptRoot `
                    -OverlayPrefix ".env.bootstrap"
            }

            # Database engine selection: compose the MSSQL engine overlay (.env.mssql) onto the base
            # env whenever -DatabaseEngine mssql is requested, so identity resolution, the configure
            # phase (which always receives -DatabaseEngine), and the start phases all see
            # DMS_DATASTORE=mssql and the SQL Server connection strings from one canonical path.
            # Without this, the CMS data store could be provisioned for MSSQL while the DMS container
            # itself still starts on its postgresql default (local-dms.compose.yml AppSettings__Datastore
            # comes only from the env file). Applied AFTER the data-standard overlay above so
            # composition order is deterministic; the two overlays touch disjoint keys. Guarded for
            # the isolated wrapper-argument Pester fixtures, which sandbox the wrapper without the
            # env-utility sibling module.
            $envUtilityPathForEngineOverlay = Join-Path $PSScriptRoot "env-utility.psm1"
            if (Test-Path -LiteralPath $envUtilityPathForEngineOverlay) {
                Import-Module $envUtilityPathForEngineOverlay -Force

                # Composing the engine overlay is a SQL Server concern only, but the function returns the
                # base file unchanged for postgresql, so calling it either way keeps this to one path.
                # -SkipMssqlCmsDatabaseValidation is retained here for compatibility and is a documented
                # no-op: composition renders no database-NAME verdict on either engine.
                $baseEnvFile = Resolve-DatabaseEngineEnvironmentFile `
                    -DatabaseEngine $DatabaseEngine `
                    -BaseEnvironmentFile $baseEnvFile `
                    -DockerComposeRoot $PSScriptRoot `
                    -SkipMssqlCmsDatabaseValidation:$true
            }

            # Resolve identity provider once and forward the same value to both phases. This runs before
            # derived-env materialization so an unsupported env-file value fails without writing .env.derived.
            # The start
            # scripts default to "self-contained" and would otherwise diverge from the seed phase,
            # which resolves CONFIGURATION_SERVICE_IDENTITY_PROVIDER from the env file. Without this, a single
            # wrapper invocation could start infra under one provider and authenticate seeds under
            # another.
            $resolvedIdentityProvider = Resolve-WrapperIdentityProvider `
                -ExplicitProvider $IdentityProvider `
                -ExplicitProviderSupplied:($PSBoundParameters.ContainsKey('IdentityProvider')) `
                -EffectiveEnvironmentFile $baseEnvFile

            # The wrapper's own pre-resolution chain always represents a CMS-participating context (its
            # initial infra-start invocation below always includes CMS), so this story's own
            # topology-write sequence and validator run unconditionally here, for both engines. On SQL
            # Server they establish the topology the start script then verifies physically against the
            # running instance after readiness. Deliberately sequenced after identity resolution: that
            # check is the wrapper's documented earliest failure, and a topology error raised ahead of
            # it would mask an unsupported identity provider behind a database-name complaint.
            if (Test-Path -LiteralPath $envUtilityPathForEngineOverlay) {
                $baseEnvFile = Resolve-CmsDatabaseTopologyEnvironmentFile `
                    -BaseEnvironmentFile $baseEnvFile `
                    -DatabaseEngine $DatabaseEngine `
                    -SeparateConfigDatabase:$SeparateConfigDatabase `
                    -DockerComposeRoot $PSScriptRoot
                Confirm-CmsDatabaseTopologyAgreement -EnvironmentFile $baseEnvFile -DatabaseEngine $DatabaseEngine
            }

            # Resolve the effective env file. When seed loading is requested, materialize a derived env
            # with the bootstrap profile so the circuit breaker tolerates the bulk-load failure ratio.
            # Restore mode redirects the derived file OUT of the active .bootstrap: the whole-tree
            # commit replaces that tree mid-run, and the post-commit -InfraOnly/configure/-DmsOnly/
            # seed phases must not be handed a deleted path. The restore workspace is git-ignored
            # and outlives the commit; the outer finally removes the file at the end of the run.
            $effectiveEnvArguments = @{
                BaseEnvironmentFile   = $baseEnvFile
                LoadSeedDataRequested = $LoadSeedData
            }
            if ($restoreTemplateSupplied) {
                $effectiveEnvArguments.DerivedTargetPath = Join-Path $PSScriptRoot ".bootstrap-restore/derived/.env.restore-effective"
            }
            $effectiveEnvFile = Get-EffectiveBootstrapEnvFile @effectiveEnvArguments

            # Schema/claims staging phase. The standard happy path needs no manual pre-staging
            # (bootstrap-design.md Section 9.4.1): when no workspace is staged yet, stage standard mode from
            # the effective env's SCHEMA_PACKAGES value (core plus any listed extensions; catalog core-only
            # only when the env carries none) so a clean checkout runs `bootstrap-local-dms.ps1` with no
            # preceding prepare step. When a schema workspace is already staged (a manual/expert prepare
            # flow, or a prior run), it is reused as-is ONLY when it is still current for the effective
            # env's SCHEMA_PACKAGES (see Test-WrapperManifestSchemaPackagesCurrent below) rather than
            # unconditionally trusting a workspace that may still be bind-mounted into a running stack.
            # There is no -Extensions parameter; custom/unpublished schema sets are staged via expert
            # -ApiSchemaPath before invoking the wrapper (published extensions come from SCHEMA_PACKAGES).
            # prepare-dms-schema.ps1 owns fresh-workspace validation and staging. A package mismatch is
            # terminal in DMS-1255; the wrapper never overwrites a possibly bind-mounted workspace.
            #
            # Claims completion is staged whenever the manifest lacks the claims/seed sections: both after a
            # fresh schema stage above, and when a pre-existing manifest carries schema but not claims/seed
            # (prepare-dms-schema.ps1 was run without prepare-dms-claims.ps1). That schema-only state is
            # incomplete: it passes Assert-WrapperStagedSchemaWorkspace (schema-only validation) but
            # start-local-dms.ps1 then activates staged claims and runs the claims-ready gate, both of which
            # require claims/seed and would throw only after Docker/CMS startup. Completing it here keeps the
            # failure (if any) ahead of all infrastructure side effects. prepare-dms-claims.ps1 requires the
            # schema section + staged ApiSchema manifest (guaranteed by the schema stage) and is a guarded
            # rerun when the claims workspace already matches.
            $prepareSchemaScript = "$PSScriptRoot/prepare-dms-schema.ps1"
            $prepareClaimsScript = "$PSScriptRoot/prepare-dms-claims.ps1"
            $stagedManifestPath = Join-Path $PSScriptRoot ".bootstrap/bootstrap-manifest.json"
            $stagedManifestPresent = Test-Path -LiteralPath $stagedManifestPath -PathType Leaf

            if ($restoreTemplateSupplied) {
                # ---- Restore mode (D12): replace the datastore from a trusted template package. ----
                # The prepare phases still produce the workspace, but into a private CANDIDATE via the
                # root override - never over a possibly bind-mounted active tree - and the whole-tree
                # commit replaces .bootstrap only behind stop proofs. The DMS-1255 stale-workspace
                # fail-fast is therefore bypassed on this branch: restore mode IS the guarded
                # replacement, regenerating schema, claims, and seed state together.
                $bootstrapRestoreModulePath = Join-Path $PSScriptRoot "bootstrap-restore.psm1"
                if (Test-Path -LiteralPath $bootstrapRestoreModulePath) {
                    Import-Module $bootstrapRestoreModulePath -Force
                }
                # Sandboxed wrapper fixtures omit the module and provide the restore functions as
                # global recording stubs, the same idiom the docker stubs use.

                $composeProjectName = if ($StartScriptName -eq "start-published-dms.ps1") { "dms-published" } else { "dms-local" }
                $restoreEnvironmentValues = ReadValuesFromEnvFile -EnvironmentFile $effectiveEnvFile
                $restoreTargetDatabaseName = Resolve-RestoreTargetDatabaseName `
                    -EnvironmentFile $effectiveEnvFile `
                    -DatabaseEngine $DatabaseEngine
                $effectiveConfigDatabaseName = ""
                if ($SeparateConfigDatabase) {
                    # Same sequential, case-sensitive evaluation as the target and the topology
                    # validation: a case-variant key must not stand in for the CMS database.
                    $effectiveConfigDatabaseName = Get-SequentialEffectiveValue `
                        -Evaluation (Resolve-DotenvFileSequentially -Path $effectiveEnvFile) `
                        -Name "CONFIGURATION_SERVICE_DATABASE_NAME" `
                        -DefaultValue "edfi_configurationservice"
                }
                Assert-RestoreTargetDatabaseNameSafe `
                    -DatabaseEngine $DatabaseEngine `
                    -TargetDatabaseName $restoreTargetDatabaseName `
                    -SeparateConfigDatabase:$SeparateConfigDatabase `
                    -EffectiveConfigDatabaseName $effectiveConfigDatabaseName

                # The data store this run registers must name the database it restores, and
                # provisioning is skipped, so a -DataStoreDatabaseName other than the restore target
                # can never succeed. Refused here, in both topologies, before any package, workspace,
                # or Docker activity, instead of after the target has been replaced.
                if (-not [string]::IsNullOrEmpty($DataStoreDatabaseName) -and
                    -not [string]::Equals($DataStoreDatabaseName, $restoreTargetDatabaseName, [System.StringComparison]::Ordinal)) {
                    throw "-DataStoreDatabaseName names a different database than the restore target, so the data store would be registered against a database the restore did not populate. Nothing was restored. Rerun without -DataStoreDatabaseName (the restore target comes from POSTGRES_DB_NAME or MSSQL_DB_NAME), or with the same name. Both values are withheld."
                }

                # The MSSQL_SA_PASSWORD the start scripts resolve from this same env file (ambient
                # value first, then the file, then the default), so every restore helper,
                # including scratch cleanup, authenticates to the server the -DbOnly slice started.
                $restoreMssqlPassword = Get-ComposeResolvedEnvValue `
                    -EnvironmentValues $restoreEnvironmentValues `
                    -Name "MSSQL_SA_PASSWORD" `
                    -DefaultValue "abcdefgh1!"
                # Likewise the PostgreSQL administrator: postgresql.compose.yml initializes the container
                # with ${POSTGRES_USER:-postgres}, and no postgres role exists under an override,
                # so every restore helper and the preflight cleanup connect as this account.
                $restorePostgresUser = Get-ComposeResolvedEnvValue `
                    -EnvironmentValues $restoreEnvironmentValues `
                    -Name "POSTGRES_USER" `
                    -DefaultValue "postgres"

                $restorePackage = $null
                $restoreStage = $null
                $restoreCandidateDirectory = $null
                $restorePreflightDatabaseName = ""
                $restorePreflightEnvironmentPath = ""
                $restorePreflightAmbientOverride = $false
                $restoreCallerPostgresDbName = $null
                # Set before each -DbOnly start (a partial startup is still this run's) and cleared
                # once the slice is stopped or handed to -InfraOnly; the finally stops it otherwise.
                $restoreDbOnlySliceStarted = $false
                $restoreDbOnlyEnvironmentFile = ""
                $restoreSucceeded = $false
                try {
                    # Acquisition -> exact-bytes authentication -> immutable private staging with
                    # manifest/artifact validation (D3/D4). No Docker activity yet.
                    $findArguments = @{
                        EnvironmentValues = $restoreEnvironmentValues
                        RestoreTemplate   = $RestoreTemplate
                        DatabaseEngine    = $DatabaseEngine
                    }
                    if ($packageDirectorySupplied) { $findArguments.PackageDirectory = $PackageDirectory }
                    $restorePackage = Find-RestoreTemplatePackage @findArguments
                    $restoreTrust = Assert-TrustedRestorePackage -Package $restorePackage
                    $restoreStage = Initialize-RestorePackageStage `
                        -Package $restorePackage `
                        -AuthenticatedPackageSha256 $restoreTrust.PackageSha256 `
                        -Producer $restoreTrust.Producer `
                        -DatabaseEngine $DatabaseEngine `
                        -RestoreTemplate $RestoreTemplate

                    # Candidate workspace via the prepare phases under the root override (D5), then
                    # the package<->candidate cross-check (D9). Still no Docker activity.
                    # prepare-dms-schema.ps1 defaults its tool to DMS_SCHEMA_TOOL_PATH; the cross-check
                    # and the scratch inventory derivation get the same value, so all three run one
                    # tool (empty keeps the resolver's default discovery).
                    $restoreSchemaToolPath = $env:DMS_SCHEMA_TOOL_PATH
                    $restoreCandidate = New-RestoreCandidateWorkspace -EnvironmentFile $effectiveEnvFile
                    $restoreCandidateDirectory = $restoreCandidate.CandidateDirectory
                    $restoreCandidateFact = Invoke-RestoreCandidateCrossCheck `
                        -Manifest $restoreStage.Manifest `
                        -CandidateDirectory $restoreCandidateDirectory `
                        -DatabaseEngine $DatabaseEngine `
                        -StageDirectory $restoreStage.StageDirectory `
                        -SchemaToolPath $restoreSchemaToolPath

                    # The requested image build is the first Docker activity: every package and
                    # candidate check above has passed, and the stop proof stays next to -DbOnly.
                    if ($null -ne $RestoreImageBuild) {
                        & $RestoreImageBuild
                    }

                    # Stop proof #1 (D6): no container of either compose project may be running.
                    Assert-DmsComposeProjectStopped -ProjectName "dms-local"
                    Assert-DmsComposeProjectStopped -ProjectName "dms-published"

                    # Database-only slice with the preflight env (D7): fresh-volume initialization can
                    # only ever create the generated preflight database, never the selected target.
                    $restorePreflight = New-RestorePreflightEnvironment `
                        -EnvironmentFile $effectiveEnvFile `
                        -DatabaseEngine $DatabaseEngine `
                        -TargetDatabaseName $restoreTargetDatabaseName `
                        -PostgresUser $restorePostgresUser
                    $restorePreflightDatabaseName = $restorePreflight.PreflightDatabaseName
                    $restoreDbOnlyEnvironmentFile = $restorePreflight.EnvironmentFile
                    if ($restorePreflight.IsDerived) {
                        $restorePreflightEnvironmentPath = $restorePreflight.EnvironmentFile
                    }

                    $dbOnlyArgs = @{
                        DbOnly          = $true
                        EnvironmentFile = $restorePreflight.EnvironmentFile
                        DatabaseEngine  = $DatabaseEngine
                    }
                    # Compose gives an ambient POSTGRES_DB_NAME precedence over the env file, so the
                    # derived file alone cannot stop a fresh volume's init from creating the target.
                    # The generated name is the ambient value for both -DbOnly slices; the
                    # caller's value, or its absence, comes back in finally, before -InfraOnly.
                    if ($restorePreflight.IsDerived) {
                        $restoreCallerPostgresDbName = [System.Environment]::GetEnvironmentVariable("POSTGRES_DB_NAME")
                        $restorePreflightAmbientOverride = $true
                        $env:POSTGRES_DB_NAME = $restorePreflight.PreflightDatabaseName
                    }
                    $restoreDbOnlySliceStarted = $true
                    $global:LASTEXITCODE = 0
                    & "$PSScriptRoot/$StartScriptName" @dbOnlyArgs
                    if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                        throw "$StartScriptName -DbOnly (restore preflight) failed with exit code $LASTEXITCODE."
                    }
                    # The start script's readiness probe also accepts the socket-only server a fresh
                    # PostgreSQL volume initializes against; nothing touches the catalog until the
                    # permanent server accepts TCP connections.
                    if ($DatabaseEngine -eq "postgresql") {
                        Wait-RestorePostgresqlTcpReady -PostgresUser $restorePostgresUser
                    }

                    # Live, non-destructive target safety (D11 checks), then the scratch proof (D8).
                    Assert-RestoreTargetSafety `
                        -DatabaseEngine $DatabaseEngine `
                        -TargetDatabaseName $restoreTargetDatabaseName `
                        -Manifest $restoreStage.Manifest `
                        -SeparateConfigDatabase:$SeparateConfigDatabase `
                        -EffectiveConfigDatabaseName $effectiveConfigDatabaseName `
                        -MssqlPassword $restoreMssqlPassword `
                        -PostgresUser $restorePostgresUser
                    $restoreScratch = Invoke-RestoreScratchValidation `
                        -Stage $restoreStage `
                        -CandidateFact $restoreCandidateFact `
                        -RestoreTemplate $RestoreTemplate `
                        -DatabaseEngine $DatabaseEngine `
                        -SchemaToolPath $restoreSchemaToolPath `
                        -MssqlPassword $restoreMssqlPassword `
                        -PostgresUser $restorePostgresUser

                    # Drop the preflight database, stop the db-only slice, and re-prove the stop
                    # before the whole-tree workspace commit (D10 precondition). The drop is
                    # required: a failure stops here, before the commit and the replacement.
                    Remove-RestorePreflightDatabase -DatabaseEngine $DatabaseEngine -PreflightDatabaseName $restorePreflightDatabaseName -PostgresUser $restorePostgresUser -Required
                    # Stopped with the SAME compose shape that started the slice (database-only
                    # compose files + the preflight env file + this run's project), never a bare
                    # "docker compose -p <project> stop db", and never "down"/-v: nothing is removed.
                    Stop-RestoreDatabaseOnlySlice `
                        -ProjectName $composeProjectName `
                        -DatabaseEngine $DatabaseEngine `
                        -EnvironmentFile $restorePreflight.EnvironmentFile
                    $restoreDbOnlySliceStarted = $false
                    Assert-DmsComposeProjectStopped -ProjectName "dms-local"
                    Assert-DmsComposeProjectStopped -ProjectName "dms-published"

                    $null = Publish-RestoreCandidateWorkspace -CandidateDirectory $restoreCandidateDirectory
                    # The commit consumed the candidate (moved into place or discarded as identical);
                    # nothing remains for the finally to clean.
                    $restoreCandidateDirectory = $null

                    # Second db-only slice with the SAME preflight env, so compose does not recreate
                    # the container over an env difference; then the guarded destructive step, whose
                    # own first act re-runs the full target-safety gate.
                    $restoreDbOnlySliceStarted = $true
                    $global:LASTEXITCODE = 0
                    & "$PSScriptRoot/$StartScriptName" @dbOnlyArgs
                    if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                        throw "$StartScriptName -DbOnly (restore replacement) failed with exit code $LASTEXITCODE."
                    }
                    $null = Invoke-RestoreTargetReplacement `
                        -Stage $restoreStage `
                        -TargetDatabaseName $restoreTargetDatabaseName `
                        -PackageSourceIdentity $restoreScratch.PackageSourceIdentity `
                        -DatabaseEngine $DatabaseEngine `
                        -SeparateConfigDatabase:$SeparateConfigDatabase `
                        -EffectiveConfigDatabaseName $effectiveConfigDatabaseName `
                        -MssqlPassword $restoreMssqlPassword `
                        -PostgresUser $restorePostgresUser

                    # The generated preflight database is dropped BEFORE the real-env -InfraOnly below
                    # (argv-order asserted by tests); the finally repeats the drop best-effort only
                    # when a failure skips this line.
                    Remove-RestorePreflightDatabase -DatabaseEngine $DatabaseEngine -PreflightDatabaseName $restorePreflightDatabaseName -PostgresUser $restorePostgresUser
                    $restorePreflightDatabaseName = ""
                    # The running database is handed to the real-env -InfraOnly below only once the
                    # transient cleanup in finally has succeeded; until then this run still owns it.
                    $restoreSucceeded = $true
                }
                finally {
                    # Every cleanup step runs on its own, so one failure can neither skip the others
                    # nor replace the error that ended the run. Order: the transient database while
                    # the engine is still up, then (after a failure) the database-only slice this run
                    # started (same compose shape and env file; never "down", never volumes), then the
                    # transient files, the derived env file the stop needs, and the caller's
                    # environment. After a successful restore the slice is handed to -InfraOnly - unless
                    # the cleanup itself fails, in which case the run throws before -InfraOnly and stops
                    # the slice while its env file is still present.
                    $restoreCleanupFailures = [System.Collections.Generic.List[string]]::new()
                    if (-not [string]::IsNullOrWhiteSpace($restorePreflightDatabaseName)) {
                        try {
                            Remove-RestorePreflightDatabase -DatabaseEngine $DatabaseEngine -PreflightDatabaseName $restorePreflightDatabaseName -PostgresUser $restorePostgresUser
                        }
                        catch {
                            $restoreCleanupFailures.Add("dropping preflight database '$restorePreflightDatabaseName': $(($_.Exception.Message | Out-String).Trim())")
                        }
                    }
                    $stopOwnedSlice = {
                        try {
                            Stop-RestoreDatabaseOnlySlice `
                                -ProjectName $composeProjectName `
                                -DatabaseEngine $DatabaseEngine `
                                -EnvironmentFile $restoreDbOnlyEnvironmentFile
                        }
                        catch {
                            $restoreCleanupFailures.Add("stopping the $composeProjectName database-only slice: $(($_.Exception.Message | Out-String).Trim())")
                        }
                    }
                    if ($restoreDbOnlySliceStarted -and -not $restoreSucceeded) {
                        . $stopOwnedSlice
                        $restoreDbOnlySliceStarted = $false
                    }
                    # Candidate remnants exist only when the commit did not consume them.
                    if ($null -ne $restoreCandidateDirectory -and (Test-Path -LiteralPath $restoreCandidateDirectory)) {
                        try {
                            Remove-Item -LiteralPath $restoreCandidateDirectory -Recurse -Force -ErrorAction Stop
                        }
                        catch {
                            $restoreCleanupFailures.Add("removing restore candidate '$restoreCandidateDirectory': $(($_.Exception.Message | Out-String).Trim())")
                        }
                    }
                    if ($null -ne $restoreStage) {
                        try {
                            Remove-RestorePackageStage -StageDirectory $restoreStage.StageDirectory
                        }
                        catch {
                            $restoreCleanupFailures.Add("removing package stage '$($restoreStage.StageDirectory)': $(($_.Exception.Message | Out-String).Trim())")
                        }
                        # Releases the retained package bytes for the rest of the run.
                        $restoreStage = $null
                    }
                    # Only an HTTP-feed resolution returns a DownloadDirectory, which this run
                    # created; -PackageDirectory and directory-feed resolutions return none, so a
                    # caller-owned package directory is never removed here.
                    if ($null -ne $restorePackage -and -not [string]::IsNullOrWhiteSpace([string]$restorePackage.DownloadDirectory) -and
                        (Test-Path -LiteralPath $restorePackage.DownloadDirectory)) {
                        try {
                            Remove-Item -LiteralPath $restorePackage.DownloadDirectory -Recurse -Force -ErrorAction Stop
                        }
                        catch {
                            $restoreCleanupFailures.Add("removing package download '$($restorePackage.DownloadDirectory)': $(($_.Exception.Message | Out-String).Trim())")
                        }
                    }
                    # A successful restore whose cleanup failed throws before -InfraOnly: the slice it
                    # still owns is stopped now, while its env file is present.
                    if ($restoreDbOnlySliceStarted -and $restoreCleanupFailures.Count -gt 0) {
                        . $stopOwnedSlice
                        $restoreDbOnlySliceStarted = $false
                    }
                    # The derived preflight env file is a one-run transient consumed by the two
                    # -DbOnly slices and the cleanup stop above; removed on every path.
                    if (-not [string]::IsNullOrWhiteSpace($restorePreflightEnvironmentPath) -and (Test-Path -LiteralPath $restorePreflightEnvironmentPath)) {
                        try {
                            Remove-Item -LiteralPath $restorePreflightEnvironmentPath -Force -ErrorAction Stop
                        }
                        catch {
                            $restoreCleanupFailures.Add("removing preflight env file '$restorePreflightEnvironmentPath': $(($_.Exception.Message | Out-String).Trim())")
                            # The file that failed to go is still there for the stop.
                            if ($restoreDbOnlySliceStarted) {
                                . $stopOwnedSlice
                                $restoreDbOnlySliceStarted = $false
                            }
                        }
                    }
                    # An absent caller value is removed, not set to empty: PowerShell hands $null
                    # to SetEnvironmentVariable as an empty string.
                    if ($restorePreflightAmbientOverride) {
                        if ($null -eq $restoreCallerPostgresDbName) {
                            Remove-Item -LiteralPath Env:\POSTGRES_DB_NAME -ErrorAction SilentlyContinue
                        }
                        else {
                            $env:POSTGRES_DB_NAME = $restoreCallerPostgresDbName
                        }
                    }
                    if ($restoreCleanupFailures.Count -gt 0) {
                        $restoreCleanupText = $restoreCleanupFailures -join "; "
                        if ($restoreSucceeded) {
                            throw "The restore completed, but its transient cleanup did not: $restoreCleanupText. Remove what remains manually before rerunning."
                        }
                        # The failure that ended the run stays the error.
                        Write-Warning "Restore cleanup did not complete: $restoreCleanupText. Remove what remains manually."
                    }
                }
            }
            else {
            # A present Standard-mode manifest is reused only when its recorded full
            # "<packageId>@<version>" set still matches the effective env's SCHEMA_PACKAGES value
            # (Test-WrapperManifestSchemaPackagesCurrent).
            # Without this, a workspace staged for one Data Standard / package set could be reused
            # under a later invocation whose effective env selects a different one, with no error at
            # this decision point; the drift only surfaces after full stack startup, far from the
            # cause (e.g. database fingerprint validation rejecting every request against a database
            # provisioned from the stale workspace).
            $stagedManifestCurrent = $stagedManifestPresent -and
                (Test-WrapperManifestSchemaPackagesCurrent -ManifestPath $stagedManifestPath -EnvironmentFile $effectiveEnvFile)

            if ($stagedManifestPresent -and -not $stagedManifestCurrent) {
                $staleSchemaIdentity = Get-WrapperManifestSchemaIdentity -ManifestPath $stagedManifestPath
                $stalePackages = @()
                if ($null -ne $staleSchemaIdentity -and $null -ne $staleSchemaIdentity.SelectedPackages) {
                    $stalePackages = @($staleSchemaIdentity.SelectedPackages)
                }
                $effectivePackages = @(Get-WrapperEffectiveSchemaPackage -EnvironmentFile $effectiveEnvFile)
                $stagedDescription = if ($stalePackages.Count -gt 0) {
                    "staged packages [$($stalePackages -join ', ')]"
                }
                else {
                    "a staged Standard manifest without a complete selectedPackages identity"
                }
                $effectiveDescription = "effective packages [$($effectivePackages -join ', ')]"

                # DMS-1255 intentionally never deletes a workspace that may still be bind-mounted into
                # a running stack. Guarded replacement exists only on the restore branch above, which
                # proves the stack is stopped, removes the ENTIRE .bootstrap tree, and regenerates
                # schema, claims, and seed state together so a Data Standard / extension switch cannot
                # retain stale authorization metadata. Non-restore mismatches stay terminal.
                throw "Staged bootstrap schema workspace does not match the effective environment: $stagedDescription vs $effectiveDescription. Automatic replacement is intentionally not performed outside restore mode. Stop the stack and remove eng/docker-compose/.bootstrap before retrying. For local Docker, run: pwsh eng/docker-compose/bootstrap-local-dms.ps1 -d -v. Guarded replacement is available only via -RestoreTemplate, which regenerates schema, claims, and seed state together."
            }

            # Reset the native exit-code sentinel before each prepare invocation (same pattern as the
            # start/configure/provision phases below). prepare-dms-*.ps1 signal failure by throwing and may
            # run no native command, so a stale nonzero $LASTEXITCODE left by an earlier command in the
            # session would otherwise make a successful staging step throw a false "failed with exit code"
            # before infrastructure starts.
            if ((Test-Path -LiteralPath $prepareSchemaScript) -and -not $stagedManifestPresent) {
                $global:LASTEXITCODE = 0
                # Forward the same effective env file used by the other phases so standard-mode staging
                # can drive itself from its SCHEMA_PACKAGES value (core plus any extensions) instead of
                # the catalog-pinned core-only default. This keeps the staged workspace's effective schema
                # hash in sync with what the DMS container entrypoint resolves from the same env file.
                & $prepareSchemaScript -EnvironmentFile $effectiveEnvFile
                if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                    throw "prepare-dms-schema.ps1 failed with exit code $LASTEXITCODE."
                }
            }

            # -IncludeE2EClaimSets always reruns claims staging: a complete workspace staged without the
            # E2E claim sets would otherwise be reused silently, and its guarded rerun rejects it here.
            if ((Test-Path -LiteralPath $prepareClaimsScript) -and
                ($IncludeE2EClaimSets -or -not $stagedManifestPresent -or -not (Test-WrapperManifestClaimsStaged -ManifestPath $stagedManifestPath))) {
                $global:LASTEXITCODE = 0
                $prepareClaimsArgs = @{}
                if ($IncludeE2EClaimSets) {
                    $prepareClaimsArgs["IncludeE2EClaimSets"] = $true
                }
                & $prepareClaimsScript @prepareClaimsArgs
                if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                    throw "prepare-dms-claims.ps1 failed with exit code $LASTEXITCODE."
                }
            }
            }

            Assert-WrapperStagedSchemaWorkspace
        }

        if ($null -ne $cdcRetry) {
            $cdcHandoff = $cdcRetry
            $effectiveEnvFile = $cdcRetry.EnvironmentFile
            $configuredDataStoreIds = [long[]]@([long]$cdcRetry.Settings.Cdc.DataStoreId)
            $configured = @{ HasRouteQualifiedDataStores = $false }
            $provisionReceipts = @($cdcRetry.Receipt)
            Assert-BootstrapCdcOfflineOwnership @cdcOwnership -InfrastructureReady
        }
        else {
            # Where the printed smoke-test command points: the IDE-hosted DMS when one was named, a
            # placeholder for the IDE shape that has none yet, otherwise the Docker-hosted DMS from the
            # effective env. Resolved before infrastructure starts, while no credential exists yet.
            if ($AddSmokeTestCredentials) {
                $smokeTestEnvValues = ReadValuesFromEnvFile $effectiveEnvFile
                if ($dmsBaseUrlSupplied) {
                    $smokeTestSummaryBaseUrl = $DmsBaseUrl
                }
                elseif (-not $InfraOnly) {
                    $smokeTestSummaryBaseUrl = Resolve-DockerLocalDmsBaseUrl -EnvValues $smokeTestEnvValues
                }
                # DMS_MULTI_TENANCY, not CONFIGURATION_SERVICE_MULTI_TENANCY, decides whether DMS serves
                # tenant-prefixed routes. Resolved as Compose resolves it for the DMS container.
                $smokeTestDmsMultiTenancy = (Get-ComposeResolvedEnvValue -EnvironmentValues $smokeTestEnvValues -Name "DMS_MULTI_TENANCY") -eq "true"
                # A multi-tenant DMS serves only tenant-prefixed routes, so without a tenant the summary
                # has no route to print. Reject it before configure creates the credential.
                if ($smokeTestDmsMultiTenancy -and [string]::IsNullOrWhiteSpace((Get-ComposeResolvedEnvValue -EnvironmentValues $smokeTestEnvValues -Name "DMS_CONFIGURATION_SERVICE_TENANT"))) {
                    throw "-AddSmokeTestCredentials requires DMS_CONFIGURATION_SERVICE_TENANT when DMS_MULTI_TENANCY=true, because DMS then serves only tenant-qualified routes; no smoke test credential was created. Set DMS_CONFIGURATION_SERVICE_TENANT, or set DMS_MULTI_TENANCY=false."
                }

                # The summary formatter rejects a base URL with control characters. Reject it here, before
                # configure creates the credential, so the secret is never created without a way to print it.
                if ($smokeTestSummaryBaseUrl -match '\p{Cc}') {
                    throw "The DMS base URL for the -AddSmokeTestCredentials summary contains control characters; the value is withheld."
                }
            }

            if ($EnableKafkaCdc) {
                $cdcHandoff = New-BootstrapCdcHandoff -Settings $cdcSettings -InputSettingsPath $CdcSettingsPath -StatePath $CdcBindingStatePath -EnvironmentFile $effectiveEnvFile -Project $cdcProject -DatabaseName $DataStoreDatabaseName -IdentityProvider $resolvedIdentityProvider
                $cdcHandoff | Add-Member -NotePropertyName OriginalEnvironmentFile -NotePropertyValue $callerEnvFile -Force
                $cdcHandoff | Add-Member -NotePropertyName EnableKafkaUI -NotePropertyValue ([bool]$EnableKafkaUI) -Force
                $cdcHandoff | Add-Member -NotePropertyName EnableSwaggerUI -NotePropertyValue ([bool]$EnableSwaggerUI) -Force
                if ($OriginalEnvironmentFile) {
                    $cdcHandoff.OriginalEnvironmentFile = $OriginalEnvironmentFile
                }
            }

            # Prepare database/CMS prerequisites only for initial CDC. The controller starts Kafka
            # after the original deployment handoff is durable; early failure must not orphan it.
            $startArgs = @{
                IdentityProvider = $resolvedIdentityProvider
                InfraOnly = $true
                EnableConfig = $true
                SuppressWriterGuidance = $true
            }
            if ($EnableKafkaUI -and -not $EnableKafkaCdc) { $startArgs.EnableKafkaUI = $true }
            if ($EnableKafkaCdc) { $startArgs.CdcDatabaseInfrastructure = $true }
            if ($EnableSwaggerUI) { $startArgs.EnableSwaggerUI = $true }
            if ($AddExtensionSecurityMetadata) { $startArgs.AddExtensionSecurityMetadata = $true }
            $startArgs.DatabaseEngine = $DatabaseEngine
            if ($SeparateConfigDatabase) { $startArgs.SeparateConfigDatabase = $true }
            $startArgs.EnvironmentFile = $effectiveEnvFile
            # The wrapper owns every step after this initial infrastructure invocation, including configure,
            # provision, DMS startup or final IDE guidance. Suppress the start script's terminal phase guidance
            # for every wrapper shape so it never tells the operator to run steps the wrapper is about to run.
            # The local script's separate fresh-wrapper hint is also suppressed below because this run owns the
            # caller environment and data-standard values needed to print it correctly after provisioning.
            if ($StartScriptName -eq "start-local-dms.ps1") {
                $startArgs.SuppressWrapperContinuationGuidance = $true
                if ($Rebuild) { $startArgs.r = $true }
            }

            # Reset the native exit-code sentinel so the check below reflects only this start invocation and
            # not a stale value left by an earlier command. The start scripts signal failure by throwing;
            # docker-compose paths set a real exit code that overwrites this reset.
            $global:LASTEXITCODE = 0
            & "$PSScriptRoot/$StartScriptName" @startArgs
            if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                throw "$StartScriptName failed with exit code $LASTEXITCODE."
            }

            $configureScriptPath = "$PSScriptRoot/configure-local-data-store.ps1"
            $provisionScriptPath = "$PSScriptRoot/provision-dms-schema.ps1"
            if (-not (Test-Path -LiteralPath $configureScriptPath) -or -not (Test-Path -LiteralPath $provisionScriptPath)) {
                if ($EnableKafkaCdc) { throw 'CDC requires the configure and provision phase commands.' }
                # Isolated wrapper Pester fixtures copy only the wrapper and stub phase scripts. The
                # production checkout always has these siblings, so the real wrapper path continues
                # below through configure -> provision -> DMS-only -> seed.
                # The -InfraOnly branch bypasses configure/provision/DMS-only the same way it would in
                # production: if the siblings are absent this is a test sandbox, so just return early.
                if (-not $LoadSeedData) { return }

                $seedArgs = @{ IdentityProvider = $resolvedIdentityProvider }
                $seedArgs.EnvironmentFile = $effectiveEnvFile
                if ($PSBoundParameters.ContainsKey('SeedTemplate')) { $seedArgs.SeedTemplate = $SeedTemplate }
                if ($PSBoundParameters.ContainsKey('SeedDataPath')) { $seedArgs.SeedDataPath = $SeedDataPath }
                if ($AdditionalNamespacePrefix.Count -gt 0) { $seedArgs.AdditionalNamespacePrefix = $AdditionalNamespacePrefix }
                if (-not [string]::IsNullOrWhiteSpace($SchoolYearRange)) {
                    $seedArgs.SchoolYear = @($rangeStartYear..$rangeEndYear)
                }
                if ($dmsBaseUrlSupplied) { $seedArgs.DmsBaseUrl = $DmsBaseUrl }

                & "$PSScriptRoot/load-dms-seed-data.ps1" @seedArgs
                if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                    throw "load-dms-seed-data.ps1 failed with exit code $LASTEXITCODE."
                }
                return
            }

            $configureArgs = @{ EnvironmentFile = $effectiveEnvFile }
            if ($DataStoreDatabaseName) { $configureArgs.DataStoreDatabaseName = $DataStoreDatabaseName }
            if ($EnableKafkaCdc) { Assert-BootstrapCdcOfflineOwnership @cdcOwnership -InfrastructureReady }
            if ($NoDataStore) { $configureArgs.NoDataStore = $true }
            if ($AddSmokeTestCredentials) { $configureArgs.AddSmokeTestCredentials = $true }
            if (-not [string]::IsNullOrWhiteSpace($SchoolYearRange)) { $configureArgs.SchoolYearRange = $SchoolYearRange }
            $configureArgs.DatabaseEngine = $DatabaseEngine
            # The configure phase registers the DMS datastore, so it needs the same topology
            # declaration the start phase got: in separate mode the datastore must not land in the
            # dedicated Configuration Service database. Forwarded exactly as the start args are.
            if ($SeparateConfigDatabase) { $configureArgs.SeparateConfigDatabase = $true }
            # A separate-topology restore keeps the Configuration Service database, and with it any
            # data store an earlier run registered. Hand configure the target this restore resolved and
            # replaced, so it reuses that data store only after verifying its stored target (or creates
            # one when CMS holds none) instead of registering a duplicate. A shared-topology restore
            # replaced the database holding the CMS rows, so it registers as usual.
            if ($restoreTemplateSupplied -and $SeparateConfigDatabase) {
                $configureArgs.RestoreTargetDatabaseName = $restoreTargetDatabaseName
            }
            # Every restore, in both topologies, registers the database it replaced. Configure's
            # own env read is case-insensitive and could name another database; an explicit
            # -DataStoreDatabaseName was already proven equal to this target before the restore.
            if ($restoreTemplateSupplied) {
                $configureArgs.DataStoreDatabaseName = $restoreTargetDatabaseName
            }

            # configure-local-data-store.ps1 throws on failure (no exit code); clear any stale native exit code first.
            $global:LASTEXITCODE = 0
            $configurationResult = & "$PSScriptRoot/configure-local-data-store.ps1" @configureArgs
            $configureExitCode = $LASTEXITCODE
            $configurationResults = @($configurationResult)

            # Once configure has created the credential, its summary is cached before the output
            # contract below can throw, so the finally block prints it even when that contract fails.
            # Only one unambiguous credential-bearing result is used, and the checks still run.
            $smokeTestSummaryArgs = @{
                DmsBaseUrl = $smokeTestSummaryBaseUrl
                DmsMultiTenancy = $smokeTestDmsMultiTenancy
                SelfContainedIdentity = ($resolvedIdentityProvider -eq "self-contained")
                IdeHostedDms = [bool]$InfraOnly
            }
            if ($AddSmokeTestCredentials) {
                $credentialResults = @($configurationResults | Where-Object {
                        ($_ -is [System.Collections.IDictionary] -and $_.Contains("SmokeTestCredential")) -or
                        ($_ -isnot [System.Collections.IDictionary] -and $null -ne $_ -and $null -ne $_.PSObject.Properties["SmokeTestCredential"])
                    })
                if ($credentialResults.Count -eq 1) {
                    try {
                        $smokeTestSummary = Resolve-WrapperSmokeTestSummary -ConfigureResult $credentialResults[0] @smokeTestSummaryArgs
                    }
                    catch {
                        # An unusable credential is reported by the contract check below, after the
                        # exit-code and result-count checks, so their errors keep precedence.
                        $smokeTestSummary = $null
                    }
                }
            }

            if ($configureExitCode -is [int] -and $configureExitCode -ne 0) {
                throw "configure-local-data-store.ps1 failed with exit code $configureExitCode."
            }
            if ($configurationResults.Count -ne 1) {
                throw "configure-local-data-store.ps1 must return exactly one structured result object. Returned $($configurationResults.Count)."
            }
            $configured = $configurationResults[0]
            if ($AddSmokeTestCredentials -and $null -eq $smokeTestSummary) {
                # Throws the value-free contract error: the one result carries no usable credential.
                $smokeTestSummary = Resolve-WrapperSmokeTestSummary -ConfigureResult $configured @smokeTestSummaryArgs
            }
            $configuredDataStoreIds = [long[]]@(Resolve-WrapperSelectedDataStoreIds -ConfigureResult $configured)
            if ($EnableKafkaCdc -and ($configuredDataStoreIds.Count -ne 1 -or
                [string]$configuredDataStoreIds[0] -cne $cdcSettings.Cdc.DataStoreId)) {
                throw 'The configure phase selected a different target from the explicit CDC settings. No schema or CDC effects were authorized.'
            }

            if ($restoreTemplateSupplied) {
                # Restore mode NEVER provisions: the restored artifact already carries the complete,
                # scratch-validated schema and data, and ddl provisioning over it would at best be
                # redundant and at worst mutate a proven datastore.
            }
            else {
            $provisionArgs = @{
                EnvironmentFile = $effectiveEnvFile
                DataStoreId = $configuredDataStoreIds
                DatabaseEngine = $DatabaseEngine
            }
            # The provision phase is the boundary where a REUSED data store's stored connection string
            # becomes the real target database, so it needs the same topology declaration the configure
            # and start phases got. Forwarded exactly as the configure args are.
            if ($SeparateConfigDatabase) { $provisionArgs.SeparateConfigDatabase = $true }
            if ($CdcBindingStatePath) { $provisionArgs.CdcBindingStatePath = $CdcBindingStatePath }
            if ($EnableKafkaCdc) {
                Assert-BootstrapCdcOfflineOwnership @cdcOwnership -InfrastructureReady
                $provisionArgs.InitialCdcProvisioning = $true
                $provisionArgs.PrepareCdcProjectionPrerequisites = $true
                $provisionArgs.DeploymentKey = $cdcSettings.Cdc.DeploymentKey
                $provisionArgs.InstanceKey = $cdcSettings.Cdc.InstanceKey
                $provisionArgs.Generation = $cdcSettings.Cdc.Generation
            }

            # provision-dms-schema.ps1 throws on failure (no exit code); clear any stale native exit code first.
            $global:LASTEXITCODE = 0
            if ($CdcBindingStatePath) {
                $provisionReceipts = @(& "$PSScriptRoot/provision-dms-schema.ps1" @provisionArgs)
            }
            else { & "$PSScriptRoot/provision-dms-schema.ps1" @provisionArgs }
            if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                throw "provision-dms-schema.ps1 failed with exit code $LASTEXITCODE."
            }
            }
        }

        if ($EnableKafkaCdc) {
            if ($provisionReceipts.Count -ne 1) { throw 'CDC requires exactly one authoritative provisioning receipt.' }
            if ($null -eq $cdcRetry -and $null -ne $BeforeCdcAdmission) {
                & $BeforeCdcAdmission $effectiveEnvFile
            }
            Assert-BootstrapCdcOfflineOwnership @cdcOwnership -InfrastructureReady
            Invoke-BootstrapCdcEnable -Handoff $cdcHandoff -Receipt $provisionReceipts[0] -SelectedDataStoreIds $configuredDataStoreIds -StatePath $CdcBindingStatePath -ToolPath $env:DMS_SCHEMA_TOOL_PATH
            if ($EnableKafkaUI) { Invoke-BootstrapCdcKafkaUI -Handoff $cdcHandoff }
            Assert-BootstrapCdcOfflineOwnership @cdcOwnership -InfrastructureReady
            Write-Information 'CDC controller durably authorized writer publication. Local authorization is disabled; this is not ACL isolation evidence.' -InformationAction Continue
            Write-Information ("Inspect CDC: api-schema-tools cdc status --settings '" + $cdcHandoff.SettingsPath.Replace("'", "''") + "' --state-path '" + $CdcBindingStatePath.Replace("'", "''") + "' --json") -InformationAction Continue
            if ($InfraOnly) {
                Write-Information 'Offline preparation is complete. Launch IDE DMS with the DataManagement:DocumentCache target, Configuration Service access and staged schema settings from the supplied CDC settings. Use SchemaTools cdc status with the original state root to inspect continuity.' -InformationAction Continue
                return
            }
        }

        if ($InfraOnly) {
            # IDE workflow: infrastructure + configure + provision complete. The wrapper now branches:
            #
            #   Primary (terminal): -InfraOnly alone — print IDE guidance and stop. The developer
            #   launches DMS in an IDE debugger manually. No -DmsOnly invocation runs here.
            #
            #   Continuation: -InfraOnly -DmsBaseUrl <url> — after provision, invoke the start
            #   script again with -InfraOnly -DmsBaseUrl to trigger the health-wait. The value is
            #   intentionally NOT forwarded to the earlier infra invocation above (command-boundaries
            #   §3.3: start-local-dms.ps1 owns the health-wait; the wrapper holds the URL until now).
            if (-not $dmsBaseUrlSupplied) {
                # Terminal pre-DMS shape: IDE guidance was already printed by provision-dms-schema.ps1.
                # The caller launches DMS in their IDE and then manually runs seed or health-wait.
                # Terminal guidance contract (DMS-1153 AC): do NOT present a second
                # start-local-dms.ps1 run as a resume mechanism. The continuation shape is a
                # fresh wrapper invocation — there is no persisted stop/resume state. Because
                # this terminal run already created the data store, a follow-up wrapper run
                # must pass -NoDataStore so the configure phase reuses it instead of creating
                # a duplicate (verified live: a plain re-run creates a second data store).
                Write-Information "" -InformationAction Continue
                Write-Information "--- IDE Workflow: Pre-DMS preparation complete ---" -InformationAction Continue
                Write-Information "Infrastructure is running, schema is provisioned. Launch DMS in your IDE debugger." -InformationAction Continue
                Write-Information "Optional seed delivery once your IDE-hosted DMS is healthy:" -InformationAction Continue
                Write-Information "  load-dms-seed-data.ps1 -DmsBaseUrl <url> [...]" -InformationAction Continue
                Write-Information "For a wrapper-managed health-wait and seed (fresh wrapper run; -NoDataStore reuses the data store this run created):" -InformationAction Continue
                # The fresh run recomposes the environment from its own switches, so every part of this
                # run's execution state that composition depends on has to travel with the hint. The
                # topology declaration: without it the continuation would start a SHARED-mode stack over
                # a separate-mode one and undo the operator's selection. The engine: without it the
                # continuation defaults to PostgreSQL. The environment file: $callerEnvFile, the
                # caller-supplied (or default-resolved) base this run composed FROM - neither
                # $effectiveEnvFile nor the by-then-overlaid $baseEnvFile, both of which are derived paths
                # the fresh run would compose a second generation of overlays over. The data standard,
                # only when this run actually composed an overlay: the fresh run always recomposes one for
                # a local bootstrap and would otherwise fall back to the default version. The identity
                # provider, as RESOLVED here: an explicit provider outranks the environment file's own
                # CONFIGURATION_SERVICE_IDENTITY_PROVIDER, so a keycloak run over a self-contained environment would
                # otherwise advertise a continuation that silently switches providers.
                #
                # Emitted as a single-quoted PowerShell literal so a path with spaces stays one argument
                # and an embedded apostrophe is doubled instead of ending the quote.
                $continuationArgument = "-NoDataStore -DatabaseEngine $DatabaseEngine -EnvironmentFile '" + $callerEnvFile.Replace("'", "''") + "'"
                if ($composeDataStandardOverlay) {
                    $continuationArgument += " -DataStandardVersion $DataStandardVersion"
                }
                $continuationArgument += " -IdentityProvider $resolvedIdentityProvider"
                if ($SeparateConfigDatabase) {
                    $continuationArgument += " -SeparateConfigDatabase"
                }
                Write-Information "  bootstrap-local-dms.ps1 -InfraOnly -DmsBaseUrl <url> $continuationArgument [-LoadSeedData ...]" -InformationAction Continue
                Write-Information "  Note: -NoDataStore supports exactly one route-unqualified data store. If this run used" -InformationAction Continue
                Write-Information "  -SchoolYearRange (or created route-qualified data stores), do NOT re-run the wrapper:" -InformationAction Continue
                Write-Information "  re-supplying -SchoolYearRange tries to create these data stores again, and the Configuration Service rejects the repeated names with 400." -InformationAction Continue
                Write-Information "  Seed the data stores this run created directly once your IDE-hosted DMS is healthy:" -InformationAction Continue
                Write-Information "    load-dms-seed-data.ps1 -DmsBaseUrl <url> -SchoolYear <years...> [...]" -InformationAction Continue
                return
            }

            # Continuation shape: trigger the health-wait via start-local-dms.ps1 -InfraOnly -DmsBaseUrl.
            # -DmsBaseUrl is deliberately withheld from the first (infra) invocation above and only
            # forwarded here, after configure + provision are complete.
            $healthWaitArgs = @{
                IdentityProvider = $resolvedIdentityProvider
                InfraOnly = $true
                EnableConfig = $true
                EnvironmentFile = $effectiveEnvFile
                DmsBaseUrl = $DmsBaseUrl
            }
            if ($EnableKafkaUI) { $healthWaitArgs.EnableKafkaUI = $true }
            if ($EnableSwaggerUI) { $healthWaitArgs.EnableSwaggerUI = $true }
            if ($AddExtensionSecurityMetadata) { $healthWaitArgs.AddExtensionSecurityMetadata = $true }
            $healthWaitArgs.DatabaseEngine = $DatabaseEngine
            if ($SeparateConfigDatabase) { $healthWaitArgs.SeparateConfigDatabase = $true }

            & "$PSScriptRoot/$StartScriptName" @healthWaitArgs
            if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                throw "$StartScriptName -InfraOnly -DmsBaseUrl health-wait failed with exit code $LASTEXITCODE."
            }

            # Seed phase is wrapper-level opt-in; only runs in the continuation shape.
            if (-not $LoadSeedData) { return }

            $seedArgs = @{ IdentityProvider = $resolvedIdentityProvider }
            $seedArgs.EnvironmentFile = $effectiveEnvFile
            $seedArgs.DmsBaseUrl = $DmsBaseUrl
            if ($PSBoundParameters.ContainsKey('SeedTemplate')) { $seedArgs.SeedTemplate = $SeedTemplate }
            if ($PSBoundParameters.ContainsKey('SeedDataPath')) { $seedArgs.SeedDataPath = $SeedDataPath }
            if ($AdditionalNamespacePrefix.Count -gt 0) { $seedArgs.AdditionalNamespacePrefix = $AdditionalNamespacePrefix }

            if (-not [string]::IsNullOrWhiteSpace($SchoolYearRange)) {
                $seedArgs.SchoolYear = @($rangeStartYear..$rangeEndYear)
            }
            elseif (-not $configured.HasRouteQualifiedDataStores -and $configuredDataStoreIds.Count -eq 1) {
                $seedArgs.DataStoreId = [long[]]@([long]$configuredDataStoreIds[0])
            }

            & "$PSScriptRoot/load-dms-seed-data.ps1" @seedArgs
            if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
                throw "load-dms-seed-data.ps1 -InfraOnly continuation failed with exit code $LASTEXITCODE."
            }
            return
        }

        $dmsStartArgs = @{
            IdentityProvider = $resolvedIdentityProvider
            DmsOnly = $true
            EnvironmentFile = $effectiveEnvFile
        }
        if ($EnableKafkaUI) { $dmsStartArgs.EnableKafkaUI = $true }
        if ($EnableSwaggerUI) { $dmsStartArgs.EnableSwaggerUI = $true }
        if ($AddExtensionSecurityMetadata) { $dmsStartArgs.AddExtensionSecurityMetadata = $true }
        $dmsStartArgs.DatabaseEngine = $DatabaseEngine
        if ($SeparateConfigDatabase) { $dmsStartArgs.SeparateConfigDatabase = $true }
        if ($EnableKafkaCdc) {
            # DmsOnly must not select legacy Kafka or restart the worker through UI flags.
            $dmsStartArgs.Remove('EnableKafkaUI')
            $dmsStartArgs.CdcDmsComposeFile = $cdcHandoff.DmsComposePath
        }

        if ($EnableKafkaCdc) {
            Import-Module (Join-Path $PSScriptRoot 'cdc-lifecycle.psm1')
            Invoke-CdcAdmittedHost -Project $cdcProject -StartScript "$PSScriptRoot/$StartScriptName" -Parameters $dmsStartArgs
        }
        else { & "$PSScriptRoot/$StartScriptName" @dmsStartArgs }
        if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
            throw "$StartScriptName -DmsOnly failed with exit code $LASTEXITCODE."
        }

        # Seed phase is wrapper-level opt-in
        if (-not $LoadSeedData) { return }

        $seedArgs = @{ IdentityProvider = $resolvedIdentityProvider }
        $seedArgs.EnvironmentFile = $effectiveEnvFile
        if ($PSBoundParameters.ContainsKey('SeedTemplate')) { $seedArgs.SeedTemplate = $SeedTemplate }
        if ($PSBoundParameters.ContainsKey('SeedDataPath')) { $seedArgs.SeedDataPath = $SeedDataPath }
        if ($AdditionalNamespacePrefix.Count -gt 0) { $seedArgs.AdditionalNamespacePrefix = $AdditionalNamespacePrefix }

        # Reuse the validated range captured by the pre-Push-Location block above instead of
        # re-running the regex; both blocks share the same $SchoolYearRange parameter and the
        # earlier validation already guaranteed StartYear <= EndYear.
        if (-not [string]::IsNullOrWhiteSpace($SchoolYearRange)) {
            $seedArgs.SchoolYear = @($rangeStartYear..$rangeEndYear)
        }
        elseif (-not $configured.HasRouteQualifiedDataStores -and $configuredDataStoreIds.Count -eq 1) {
            $seedArgs.DataStoreId = [long[]]@([long]$configuredDataStoreIds[0])
        }

        & "$PSScriptRoot/load-dms-seed-data.ps1" @seedArgs
        if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {
            throw "load-dms-seed-data.ps1 failed with exit code $LASTEXITCODE."
        }
    }
    catch {
        $wrapperFailed = $true
        throw
    }
    finally {
        if ($restoreTemplateSupplied) {
            $restoreEffectiveEnvPath = Join-Path $PSScriptRoot ".bootstrap-restore/derived/.env.restore-effective"
            if (Test-Path -LiteralPath $restoreEffectiveEnvPath) {
                Remove-Item -LiteralPath $restoreEffectiveEnvPath -Force
            }
        }
        Pop-Location

        # The explicit operator-facing summary: success-stream output only, never a log statement.
        # Only the cached lines are written here - no import, environment read, validation, or
        # formatting - so a supported later failure still propagates unchanged.
        if ($null -ne $smokeTestSummary) {
            if ($wrapperFailed) {
                $smokeTestSummary.Incomplete
            }
            else {
                $smokeTestSummary.Complete
            }
        }
    }
}

Export-ModuleMember -Function Invoke-BootstrapWrapper, Resolve-WrapperSelectedDataStoreIds
