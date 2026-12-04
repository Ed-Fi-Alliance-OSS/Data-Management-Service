# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    Prepares a local environment for the managed data store demos. Run it before presenting; it is
    not part of the presentation.

.DESCRIPTION
    Uses the repository's own tooling to build the simplest supported configuration: PostgreSQL,
    the self-contained identity provider, single-tenant, everything in Docker.

      1. Starts the local stack (eng/docker-compose/bootstrap-local-dms.ps1) when it is not running,
         which needs the .NET 10 SDK on PATH. A fresh stack starts in bootstrap mode: job workers
         off, managed data stores off. Then binds the demo state file to this catalog with a marker
         vendor, or stops when the state file belongs to another catalog.
      2. Resolves the released Minimal and Populated PostgreSQL template packages one by one,
         downloading what is missing, and checks each against its pinned SHA-256 on every run before
         attesting it with a signing key generated for this demo (the documented operator path while
         the tracked trust policy lists no CI producer).
      3. Creates a separate, non-administrative PostgreSQL role for the runtime connection.
      4. Creates the education organization reader credential through the Configuration Service.
      5. Recreates only the Configuration Service container as an operational instance: workers on,
         the DMS reader configured, managed data stores and the provisioner enabled.
      6. Restarts the Ed-Fi API container so it loads the new reader claim set.
      7. Creates a populated data store from the Sample template through the managed endpoint, and
         an Ed-Fi API application assigned to it for the DMS-1441 before/after change.
      8. Refreshes that store's education organizations once, as an end-to-end readiness check.

    Every step is skipped when its result already exists, so the script is safe to run again, for
    example after 99-Cleanup.ps1 to create a new Sample store for the next rehearsal.

    Generated files live in .work/ beside this script, which is git-ignored. operational.env there
    holds local credentials and is the only place they are written; nothing is printed.

.PARAMETER PackageDirectory
    A directory holding one Minimal and one Populated PostgreSQL template .nupkg to use instead of
    the pinned released pair, for a checkout whose schema hash no longer matches that release. No
    release pin applies to these: you vouch for the bytes, and the script signs what it is given
    once both declare the deployment's schema hash. Pass it on every run, and empty
    .work/provisioning/artifacts before switching between the two sources.

.PARAMETER SkipStackStart
    Fail instead of starting the stack when it is not running.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Interactive preparation script; progress goes to the console.')]
[CmdletBinding()]
param(
    [string]$PackageDirectory = '',
    [switch]$SkipStackStart
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$composeDirectory = Join-Path $repositoryRoot 'eng/docker-compose'
$workDirectory = Join-Path $PSScriptRoot '.work'
$provisioningDirectory = Join-Path $workDirectory 'provisioning'   # mounted read-only into the Configuration Service
$artifactDirectory = Join-Path $provisioningDirectory 'artifacts'
$trustPolicyPath = Join-Path $provisioningDirectory 'trust/template-trust-policy.json'
$signerDirectory = Join-Path $workDirectory 'signer'               # private key; never mounted
$baseEnvironmentFile = Join-Path $workDirectory 'demo.env'
$operationalEnvironmentFile = Join-Path $workDirectory 'operational.env'
$overrideFile = Join-Path $PSScriptRoot 'config-service.demo.compose.yml'

$cmsContainer = 'ed-fi-api-config-service'
$dmsContainer = 'ed-fi-api'
$postgresContainer = 'dms-postgresql'
$runtimeRole = 'dms_demo_runtime'
$signerName = 'dms-demo-local'
$readerClaimSetName = 'EdOrgProjectionReader-Demo'
$mountPoint = '/var/lib/dms-demo-provisioning'

# The released PostgreSQL template pair, pinned exactly as the provisioning CI lane pins it
# (.github/workflows/on-config-pullrequest.yml). A changed package fails here, before it is signed.
$releasedPackageVersion = '8.1.0'
$releasedPackages = [ordered]@{
    'EdFi.Api.Minimal.Template.PostgreSql.5.2.0'   = 'bdc9142e730d2b28cbf7e4e821d26e6b74d6ad3d53ee069f528fcc4d52e67af2'
    'EdFi.Api.Populated.Template.PostgreSql.5.2.0' = '034c1c3e1051e56c5658a4feba13f9d7987a0240e3afa1b0da324c9db46f4d20'
}
$releaseFeed = 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi%40Release/nuget/v3/index.json'

Import-Module (Join-Path $PSScriptRoot 'DemoHelpers.psm1') -Force
Import-Module (Join-Path $repositoryRoot 'eng/Dms-Management.psm1') -Force
Import-Module (Join-Path $composeDirectory 'env-utility.psm1') -Force
Import-Module (Join-Path $repositoryRoot 'eng/DatabaseTemplates/Template-RestoreTrust.psm1') -Force

function Write-Phase {
    param([string]$Text)
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

function Test-ContainerRunning {
    param([string]$Name)
    $running = docker inspect --format '{{.State.Running}}' $Name 2>$null
    return ($LASTEXITCODE -eq 0 -and $running -eq 'true')
}

function Wait-ContainerHealthy {
    param([string]$Name, [int]$TimeoutSeconds = 300)
    $null = Wait-DemoCondition -Description "container '$Name' to report healthy" -TimeoutSeconds $TimeoutSeconds -Check {
        (docker inspect --format '{{.State.Health.Status}}' $Name 2>$null) -eq 'healthy'
    } -FailureHint "Run 'docker logs $Name'; startup messages name invalid settings without their values."
}

function Get-ContainerEnvironmentValue {
    param([string]$Container, [string]$Name)
    $entries = docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' $Container
    foreach ($entry in $entries) {
        if ($entry.StartsWith("$Name=", [System.StringComparison]::Ordinal)) { return $entry.Substring($Name.Length + 1) }
    }
    return ''
}

function Invoke-PostgresSql {
    <#
    .SYNOPSIS
        Runs SQL as the local container's superuser over its own socket and returns the output lines.
    #>
    param([string]$Sql, [string]$Database = 'postgres')
    # The SQL travels on standard input, so nothing it contains appears on a command line.
    $output = $Sql | docker exec -i $postgresContainer psql -U postgres -d $Database -X -tA -v ON_ERROR_STOP=1
    if ($LASTEXITCODE -ne 0) { throw "A PostgreSQL statement failed (psql exit code $LASTEXITCODE)." }
    # The comma keeps a one-line result an array, so callers can always index it.
    return , [string[]]@($output)
}

function Read-TemplateManifest {
    <#
    .SYNOPSIS
        Reads restore-manifest.json out of a template package without extracting anything else.
    #>
    param([string]$PackagePath)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.GetEntry('restore-manifest.json')
        if ($null -eq $entry) { throw "'$PackagePath' has no restore-manifest.json; it is not a restorable template package." }
        $reader = [System.IO.StreamReader]::new($entry.Open())
        try { return $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable }
        finally { $reader.Dispose() }
    }
    finally { $archive.Dispose() }
}

function Test-OperationalEnvironmentFile {
    <#
    .SYNOPSIS
        Whether an existing operational.env belongs to the running stack: its runtime role exists on
        this PostgreSQL server and this catalog issues a token for its reader credential.
    #>
    if (-not (Test-Path -LiteralPath $operationalEnvironmentFile)) { return $false }
    if ((Invoke-PostgresSql -Sql "select count(*) from pg_roles where rolname = '$runtimeRole';")[0] -ne '1') { return $false }

    $values = @{}
    foreach ($line in Get-Content -LiteralPath $operationalEnvironmentFile) {
        if ($line -match '^(?<name>[A-Z0-9_]+)=(?<value>.*)$') {
            $value = $Matches.value
            if ($value.Length -ge 2 -and $value.StartsWith("'") -and $value.EndsWith("'")) { $value = $value.Substring(1, $value.Length - 2).Replace("\'", "'") }
            $values[$Matches.name] = $value
        }
    }
    $response = Invoke-WebRequest -Method Post -Uri "$cmsUrl/connect/token" -SkipHttpErrorCheck -TimeoutSec 60 -Body @{
        client_id     = [string]$values['CONFIGURATION_SERVICE_DMS_EDORG_CLIENT_ID']
        client_secret = [string]$values['CONFIGURATION_SERVICE_DMS_EDORG_CLIENT_SECRET']
        grant_type    = 'client_credentials'
    }
    return ($response.StatusCode -eq 200)
}

function Write-OperationalEnvironmentFile {
    <#
    .SYNOPSIS
        Steps 3 to 5: creates the runtime role and the reader credential, and writes operational.env with every
        setting an operational Configuration Service with managed provisioning needs.
    #>
    # 3. The runtime credential DMS will use. CMS never substitutes the administrative connection,
    #    and creates no principal or grant itself. These server-wide read/write roles are a local
    #    shortcut, not a least-privilege recipe.
    $alphabet = 'abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789'
    $runtimePassword = -join ((1..40) | ForEach-Object { $alphabet[[System.Security.Cryptography.RandomNumberGenerator]::GetInt32($alphabet.Length)] })
    $null = Invoke-PostgresSql -Sql @"
\set role '$runtimeRole'
\set password '$runtimePassword'
select format('create role %I login', :'role') where not exists (select from pg_roles where rolname = :'role') \gexec
alter role :"role" password :'password';
grant pg_read_all_data, pg_write_all_data to :"role";
"@
    Write-Host "PostgreSQL role '$runtimeRole' is ready (non-superuser; password generated, not shown)."

    # 4. The reader credential: a claim set granting only Read on the projection service claim, and
    #    an application on it with no data stores and no education organizations.
    $projectionClaim = 'http://ed-fi.org/identity/claims/services/educationOrganizationProjection'
    $import = Invoke-DemoRequest -Method POST -Uri "$cmsUrl/v3/claimSets/import" -Token $token -Body @{
        claimSetName   = $readerClaimSetName
        resourceClaims = @(@{ name = 'educationOrganizationProjection'; claimName = $projectionClaim; actions = @(@{ name = 'Read'; enabled = $true }) })
    }
    if ($import.Status -notin 201, 409) {
        throw "Importing claim set '$readerClaimSetName' answered HTTP $($import.Status)$(Get-DemoProblemText -Response $import)."
    }
    $readerName = "DMS Demo EdOrg Reader $($state.environment.id)"
    $reader = Add-Application -CmsUrl $cmsUrl -AccessToken $token -VendorId $state.environment.vendorId -ApplicationName $readerName `
        -ClaimSetName $readerClaimSetName -EducationOrganizationIds @() -DataStoreIds @()
    $state.readerApplication = @{ id = $reader.Id; name = $readerName }
    Save-DemoState -State $state
    Write-Host "Created reader claim set '$readerClaimSetName' and application $($reader.Id) (key and secret not shown)."

    # 5. The settings an operational instance with managed provisioning needs, through the shipped
    #    Compose variables. Values holding '$' or spaces are single-quoted so Compose does not interpolate.
    $postgresPassword = [string]$environment['POSTGRES_PASSWORD']
    $settings = [ordered]@{
        CONFIGURATION_SERVICE_JOBS_WORKER_ENABLED                                             = 'true'
        CONFIGURATION_SERVICE_DMS_EDORG_BASE_URL                                              = $dmsUrlFromCms
        CONFIGURATION_SERVICE_DMS_EDORG_CLIENT_ID                                             = $reader.Key
        CONFIGURATION_SERVICE_DMS_EDORG_CLIENT_SECRET                                         = $reader.Secret
        CONFIGURATION_SERVICE_DATA_STORE_MANAGEMENT_ENABLED                                   = 'true'
        CONFIGURATION_SERVICE_DATA_STORE_RUNTIME_CONNECTION_STRING                            = "Host=$postgresContainer;Port=5432;Username=$runtimeRole;Password=$runtimePassword"
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_ENABLED                                = 'true'
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_PROVIDER                               = 'postgresql'
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_ADMIN_CONNECTION_STRING                = "Host=$postgresContainer;Port=5432;Username=postgres;Password=$postgresPassword;Database=postgres"
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_TRUST_POLICY_PATH                      = "$mountPoint/trust/template-trust-policy.json"
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_ARTIFACT_DIRECTORY                     = "$mountPoint/artifacts"
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_TEMPLATES_MINIMAL_PACKAGE_ID           = $minimal.packageId
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_TEMPLATES_MINIMAL_PACKAGE_VERSION      = $minimal.packageVersion
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_TEMPLATES_SAMPLE_PACKAGE_ID            = $populated.packageId
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_TEMPLATES_SAMPLE_PACKAGE_VERSION       = $populated.packageVersion
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_COMPATIBILITY_DATA_STANDARD_VERSION    = $minimal.dataStandardVersion
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_COMPATIBILITY_EFFECTIVE_SCHEMA_HASH    = $deployedHash
        CONFIGURATION_SERVICE_DMSDATASTOREPROVISIONING_COMPATIBILITY_PROJECTS_0               = $projects[0]
        # Read by config-service.demo.compose.yml: the second project, which the shipped file does not map, and the mount.
        DMS_DEMO_COMPATIBILITY_PROJECT_1                                                      = $projects[1]
        DMS_DEMO_PROVISIONING_DIRECTORY                                                       = $provisioningDirectory.Replace('\', '/')
    }
    $lines = @('# Generated by Prepare-DemoEnvironment.ps1 for the local demo stack. Holds local credentials; never commit.')
    foreach ($name in $settings.Keys) { $lines += "$name=$(ConvertTo-DotenvSafeEnvValue -Value ([string]$settings[$name]))" }
    Set-Content -LiteralPath $operationalEnvironmentFile -Value $lines -Encoding utf8
}

# ---------------------------------------------------------------------------------------------
Write-Phase '1. Local stack (PostgreSQL, Configuration Service, Ed-Fi API)'
# ---------------------------------------------------------------------------------------------
New-Item -ItemType Directory -Force -Path $workDirectory, $artifactDirectory, (Split-Path $trustPolicyPath), $signerDirectory | Out-Null

if ((Test-ContainerRunning $cmsContainer) -and (Test-ContainerRunning $dmsContainer) -and (Test-ContainerRunning $postgresContainer)) {
    Write-Host 'The stack is already running.'
}
elseif ($SkipStackStart) {
    throw "The local stack is not running and -SkipStackStart was given. Start it with eng/docker-compose/bootstrap-local-dms.ps1."
}
else {
    # The bootstrap publishes the schema tool with the .NET 10 SDK. Checked here so a missing SDK is
    # reported in one line now, not from inside the bootstrap several minutes in.
    $sdks = @(if (Get-Command dotnet -ErrorAction SilentlyContinue) { dotnet --list-sdks })
    if (@($sdks | Where-Object { $_ -match '^10\.' }).Count -eq 0) {
        $found = if ($sdks.Count -gt 0) { ($sdks | ForEach-Object { ($_ -split ' ')[0] }) -join ', ' } else { 'none ("dotnet" is not on PATH)' }
        throw "Starting the stack needs the .NET 10 SDK, and the 'dotnet' on PATH offers: $found. Install the .NET 10 SDK, or put a .NET 10 installation first on PATH (and point DOTNET_ROOT at it), then run this script again. Nothing was started."
    }

    # A copy of the tracked example, so the developer's own eng/docker-compose/.env is never read or changed.
    if (-not (Test-Path -LiteralPath $baseEnvironmentFile)) {
        Copy-Item -LiteralPath (Join-Path $composeDirectory '.env.example') -Destination $baseEnvironmentFile
    }
    Write-Host 'Starting the stack with bootstrap-local-dms.ps1 (the first run builds both images; allow 10 to 15 minutes)...'
    # In its own process: the bootstrap reloads modules this script also uses, which would unload them here.
    & pwsh -NoProfile -File (Join-Path $composeDirectory 'bootstrap-local-dms.ps1') -EnvironmentFile $baseEnvironmentFile -IdentityProvider self-contained
    if ($LASTEXITCODE -ne 0) { throw "bootstrap-local-dms.ps1 failed (exit code $LASTEXITCODE); its output above says why. Nothing else was changed." }
}
Wait-ContainerHealthy $cmsContainer
Wait-ContainerHealthy $dmsContainer

# The env file(s) the stack was started with. After this script has recreated the Configuration
# Service once, the label also lists operational.env, which is applied separately below.
$stackEnvironmentFiles = @((docker inspect --format '{{index .Config.Labels "com.docker.compose.project.environment_file"}}' $cmsContainer).Split(',') |
        Where-Object { $_ -and [System.IO.Path]::GetFullPath($_) -ne [System.IO.Path]::GetFullPath($operationalEnvironmentFile) })
$environment = ReadValuesFromEnvFile $stackEnvironmentFiles[0]
foreach ($required in @{ CONFIGURATION_SERVICE_IDENTITY_PROVIDER = 'self-contained'; CONFIGURATION_SERVICE_DATASTORE = 'postgresql'; CONFIGURATION_SERVICE_MULTI_TENANCY = 'false' }.GetEnumerator()) {
    if ([string]$environment[$required.Key] -ne $required.Value) {
        throw "This demo covers $($required.Key)=$($required.Value); the running stack has '$($environment[$required.Key])'."
    }
}

$cmsPort = Get-EnvValue -EnvValues $environment -Name 'CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS' -DefaultValue '8081'
$cmsPathBase = (Get-EnvValue -EnvValues $environment -Name 'CONFIGURATION_SERVICE_PATH_BASE' -DefaultValue '').Trim('/')
$dmsPort = Get-EnvValue -EnvValues $environment -Name 'DMS_HTTP_PORTS' -DefaultValue '8080'
$dmsPathBase = (Get-EnvValue -EnvValues $environment -Name 'PATH_BASE' -DefaultValue '').Trim('/')
$cmsUrl = "http://localhost:$cmsPort/$cmsPathBase".TrimEnd('/')
$dmsUrl = "http://localhost:$dmsPort/$dmsPathBase".TrimEnd('/')
$dmsUrlFromCms = "http://$($dmsContainer):$dmsPort/$dmsPathBase".TrimEnd('/')
$admin = Resolve-BootstrapAdminClient -EnvValues $environment

# The demos read this file. It is git-ignored because it carries the local administrator secret.
$configPath = Join-Path $PSScriptRoot 'demo-config.json'
if (-not (Test-Path -LiteralPath $configPath)) {
    $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'demo-config.example.json') -Raw | ConvertFrom-Json -AsHashtable
    $config.cmsBaseUrl = $cmsUrl
    $config.dmsBaseUrl = $dmsUrl
    $config.cmsAdminClientId = $admin.ClientId
    $config.cmsAdminClientSecret = $admin.ClientSecret
    $config.postgresContainerName = $postgresContainer
    $config | ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding utf8
    Write-Host "Wrote $configPath"
}
$config = Get-DemoConfig
$state = Get-DemoState
$token = Get-CmsAccessToken -Config $config

# Bind the state file to this catalog. Identifiers in it are only meaningful in the Configuration
# Service database they came from, and numeric ids repeat when that database is recreated. The
# binding is a marker vendor with a random name: state is trusted only while that vendor exists.
# The demo's applications are created under it, so they are recognizable as the demo's own.
if (Test-DemoStateFile) {
    Assert-DemoEnvironment -Config $config -State $state   # stale state stops here, with how to recover
    Write-Host "The demo state belongs to this catalog (environment $($state.environment.id))."
}
else {
    $environmentId = [guid]::NewGuid().ToString('N').Substring(0, 12)
    $company = "DMS Demo Environment $environmentId"
    $vendorId = Add-Vendor -CmsUrl $cmsUrl -AccessToken $token -Company $company `
        -ContactName 'Demo Presenter' -ContactEmailAddress 'demo@example.com' -NamespacePrefixes 'uri://ed-fi.org'
    $state.environment = @{ id = $environmentId; vendorId = $vendorId; company = $company }
    Save-DemoState -State $state
    Write-Host "Recorded this catalog as demo environment $environmentId (marker vendor $vendorId)."
}

# ---------------------------------------------------------------------------------------------
Write-Phase '2. Trusted template packages'
# ---------------------------------------------------------------------------------------------
$attestationSuffix = (Get-TemplateAttestationFileName -PackageFileName 'x').Substring(1)   # ".attestation.json"
if ($PackageDirectory) {
    # Explicitly supplied packages: no release pin applies, so the operator vouches for these bytes.
    # Each must still declare this deployment's schema hash (checked below) before it is signed, and
    # on every run the copy in the artifact directory must still equal the supplied file.
    $supplied = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.nupkg')
    if ($supplied.Count -ne 2) { throw "-PackageDirectory must hold exactly two template packages (one Minimal, one Populated); '$PackageDirectory' holds $($supplied.Count)." }
    foreach ($source in $supplied) {
        $target = Join-Path $artifactDirectory $source.Name
        if (-not (Test-Path -LiteralPath $target)) {
            Copy-Item -LiteralPath $source.FullName -Destination $target
            Write-Host "Copied supplied package $($source.Name)"
        }
        elseif ((Get-FileSha256Hex -Path $target) -ne (Get-FileSha256Hex -Path $source.FullName)) {
            throw "'$target' differs from the supplied '$($source.FullName)'. Nothing was signed. Empty '$artifactDirectory' to switch packages."
        }
    }
    $expectedPackageNames = @($supplied.Name)
}
else {
    # The pinned release pair. Each package is resolved on its own, so an interrupted earlier run is
    # completed, and each is checked against its pin on every run, cached or not, before anything is
    # signed. A download lands under a temporary name and takes its real name only once verified.
    $baseAddress = $null
    foreach ($id in $releasedPackages.Keys) {
        $file = Join-Path $artifactDirectory "$id.$releasedPackageVersion.nupkg"
        if (-not (Test-Path -LiteralPath $file)) {
            if ($null -eq $baseAddress) {
                $index = Invoke-RestMethod $releaseFeed
                $baseAddress = @($index.resources | Where-Object { $_.'@type' -like 'PackageBaseAddress*' })[0].'@id'
            }
            $lowerId = $id.ToLowerInvariant()
            $download = "$file.download"
            Invoke-WebRequest "$baseAddress$lowerId/$releasedPackageVersion/$lowerId.$releasedPackageVersion.nupkg" -OutFile $download
            $actual = Get-FileSha256Hex -Path $download
            if ($actual -ne $releasedPackages[$id]) {
                Remove-Item -LiteralPath $download
                throw "The download of $id $releasedPackageVersion has SHA-256 $actual; the pinned release is $($releasedPackages[$id]). Nothing was signed."
            }
            Move-Item -LiteralPath $download -Destination $file
            Write-Host "Downloaded $id $releasedPackageVersion"
        }
        $actual = Get-FileSha256Hex -Path $file
        if ($actual -ne $releasedPackages[$id]) {
            throw "'$file' has SHA-256 $actual; the pinned release is $($releasedPackages[$id]). Its bytes are not the released package, so nothing was signed. Delete that file and its '$attestationSuffix' file, then run this script again to download it."
        }
        Write-Host "Verified $id $releasedPackageVersion against its pinned SHA-256"
    }
    $expectedPackageNames = @($releasedPackages.Keys | ForEach-Object { "$_.$releasedPackageVersion.nupkg" })
}

# Nothing else may sit in the directory the provisioner is pointed at.
$unexpected = @(Get-ChildItem -LiteralPath $artifactDirectory -Filter '*.nupkg' | Where-Object { $expectedPackageNames -notcontains $_.Name })
if ($unexpected.Count -gt 0) {
    $mode = if ($PackageDirectory) { 'the supplied packages' } else { 'the pinned release pair; pass -PackageDirectory again if these were supplied on purpose' }
    throw "'$artifactDirectory' also holds $($unexpected.Name -join ', '), which is not part of $mode. Nothing was signed. Empty the directory to switch packages."
}

$packages = @{}
foreach ($file in Get-ChildItem -LiteralPath $artifactDirectory -Filter '*.nupkg') {
    $manifest = Read-TemplateManifest -PackagePath $file.FullName
    if ($manifest.databaseEngine -ne 'postgresql') { throw "'$($file.Name)' is a $($manifest.databaseEngine) package; this demo provisions PostgreSQL." }
    $packages[[string]$manifest.templateKind] = @{ File = $file; Manifest = $manifest }
}
if (-not ($packages.ContainsKey('Minimal') -and $packages.ContainsKey('Populated') -and $packages.Count -eq 2)) {
    throw "'$artifactDirectory' must hold exactly one Minimal and one Populated template package; found: $($packages.Keys -join ', ')."
}
$minimal = $packages.Minimal.Manifest
$populated = $packages.Populated.Manifest
$projects = @($minimal.projects)
if ($projects.Count -ne 2) {
    throw "config-service.demo.compose.yml maps exactly two Compatibility:Projects entries; these packages declare $($projects.Count) ($($projects -join ', ')). Adjust that file and this check together."
}

# The provisioner refuses a package that does not match the deployment, so check before enabling it.
$deployedHash = (Invoke-PostgresSql -Database $environment['POSTGRES_DB_NAME'] -Sql 'select "EffectiveSchemaHash" from dms."EffectiveSchema";')[0]
foreach ($manifest in $minimal, $populated) {
    if ($manifest.effectiveSchemaHash -ne $deployedHash) {
        throw "Package $($manifest.packageId) $($manifest.packageVersion) declares effective schema hash $($manifest.effectiveSchemaHash), but this Ed-Fi API deployment serves $deployedHash. Build matching packages (eng/docker-compose/README.md, 'Building a dev-signed package locally'), empty '$artifactDirectory', and pass -PackageDirectory."
    }
}
Write-Host "Packages match the deployment's effective schema hash ($deployedHash)."

# A signing key for this demo only. The Configuration Service reads one trust policy file and gets
# only the public half; the private key stays in .work/signer and is never mounted.
$signerKeyPath = Join-Path $signerDirectory "$signerName.pem"
if (-not (Test-Path -LiteralPath $signerKeyPath)) {
    $null = & (Join-Path $repositoryRoot 'eng/DatabaseTemplates/new-template-dev-trust.ps1') -Purpose Dev `
        -ProducerName $signerName -KeyDirectory $signerDirectory -LocalPolicyPath $trustPolicyPath 6>$null
    Write-Host "Created the demo signer '$signerName' and its trust policy."
}
# Only bytes verified above are signed. An existing attestation is kept only while it still verifies
# for those exact bytes under the demo's trust policy; otherwise it is written again.
$trustPolicy = Read-TemplateTrustPolicy -TrackedPolicyPath $trustPolicyPath
foreach ($package in $packages.Values) {
    $attestationPath = "$($package.File.FullName)$attestationSuffix"
    $packageSha256 = Get-FileSha256Hex -Path $package.File.FullName
    $trusted = (Test-Path -LiteralPath $attestationPath) -and (Test-TemplateAttestation -AttestationJson (Get-Content -LiteralPath $attestationPath -Raw) `
            -PackageSha256 $packageSha256 -ExpectedPackageId $package.Manifest.packageId -ExpectedPackageVersion $package.Manifest.packageVersion `
            -TrustPolicy $trustPolicy).IsTrusted
    if (-not $trusted) {
        New-TemplateAttestation -PackageId $package.Manifest.packageId -PackageVersion $package.Manifest.packageVersion `
            -PackageSha256 $packageSha256 -Producer $signerName -PrivateKeyPath $signerKeyPath |
            Set-Content -LiteralPath $attestationPath -Encoding utf8
        Write-Host "Attested $($package.File.Name)"
    }
}

# ---------------------------------------------------------------------------------------------
Write-Phase '3-5. Operational Configuration Service (workers, reader, managed data stores)'
# ---------------------------------------------------------------------------------------------
$isOperational = (Get-ContainerEnvironmentValue $cmsContainer 'JobSettings__WorkerEnabled') -eq 'true' -and
    (Get-ContainerEnvironmentValue $cmsContainer 'AppSettings__EnableDataStoreManagement') -eq 'true' -and
    (Get-ContainerEnvironmentValue $cmsContainer 'DmsDataStoreProvisioning__TrustPolicyPath').StartsWith($mountPoint)

if ($isOperational) {
    Write-Host 'The Configuration Service is already operational with managed data stores enabled.'
}
else {
    # An existing operational.env is reused only when it provably belongs to this stack: the runtime
    # role exists on this server and this catalog still accepts the reader credential in the file.
    # Reusing it matters, because a managed store's published connection is a snapshot that a new
    # password would strand. A file from another stack fails the test and is written again.
    if (Test-OperationalEnvironmentFile) {
        Write-Host "Reusing $operationalEnvironmentFile (this stack has its runtime role and accepts its reader credential)."
    }
    else {
        Write-OperationalEnvironmentFile
    }

    # Re-render only the Configuration Service from the Compose files and env file the stack was
    # started with, plus the demo's env file and override. Nothing else is recreated.
    $project = docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}' $cmsContainer
    $workingDirectory = docker inspect --format '{{index .Config.Labels "com.docker.compose.project.working_dir"}}' $cmsContainer
    $composeFiles = (docker inspect --format '{{index .Config.Labels "com.docker.compose.project.config_files"}}' $cmsContainer).Split(',')
    $composeArguments = @('compose', '-p', $project, '--project-directory', $workingDirectory)
    foreach ($file in $composeFiles) { $composeArguments += @('-f', $file) }
    $composeArguments += @('-f', $overrideFile)
    foreach ($file in $stackEnvironmentFiles) { $composeArguments += @('--env-file', $file) }
    $composeArguments += @('--env-file', $operationalEnvironmentFile, 'up', '--detach', '--no-deps', '--force-recreate', 'config')
    Write-Host 'Recreating the Configuration Service container as an operational instance...'
    & docker @composeArguments
    if ($LASTEXITCODE -ne 0) { throw "Recreating the Configuration Service failed (docker compose exit code $LASTEXITCODE)." }
    Wait-ContainerHealthy $cmsContainer

    # 6. DMS caches claim sets (600 s by default); a restart makes it load the reader's new claim set now.
    Write-Host 'Restarting the Ed-Fi API container so it loads the reader claim set...'
    docker restart $dmsContainer | Out-Null
    Wait-ContainerHealthy $dmsContainer
}

# Provisioning readiness is decided once at startup. A failed probe is logged as DMSPROV-<Code>
# (never with a secret) and makes every managed create answer 503 until the service restarts.
$notReady = @(docker logs $cmsContainer 2>&1 | Select-String -Pattern 'DMSPROV-' -SimpleMatch)
if ($notReady.Count -gt 0) {
    $notReady | Select-Object -First 10 | ForEach-Object { Write-Host "  $($_.Line)" -ForegroundColor Red }
    throw 'DMS data store provisioning is NotReady. Fix the probes named above (docs/OPERATIONS.md, "Readiness"), then restart the Configuration Service.'
}
$token = Get-CmsAccessToken -Config $config
$managed = Invoke-DemoRequest -Uri "$cmsUrl/v3/dataStores/manage" -Token $token
Assert-DemoStatus -Response $managed -Expected 200 -What 'Managed data store routes are enabled'

# The DMS-1440 demo creates its short-lived client under a reader application. A fresh environment
# recorded one above. When the state was set aside on a stack that was already operational, none is
# recorded, so one is created for the demo's own use (the service keeps the credential it has).
if (-not $state.ContainsKey('readerApplication')) {
    $readerName = "DMS Demo EdOrg Reader $($state.environment.id)"
    $reader = Add-Application -CmsUrl $cmsUrl -AccessToken $token -VendorId $state.environment.vendorId -ApplicationName $readerName `
        -ClaimSetName $readerClaimSetName -EducationOrganizationIds @() -DataStoreIds @()
    $state.readerApplication = @{ id = $reader.Id; name = $readerName }
    Save-DemoState -State $state
    Write-Host "Created reader application $($reader.Id) for the demos (key and secret not kept)."
}

# ---------------------------------------------------------------------------------------------
Write-Phase '7. Populated data store (Sample template) and its Ed-Fi API application'
# ---------------------------------------------------------------------------------------------
$sample = @($state.managedStores | Where-Object { $_.databaseTemplate -eq 'Sample' -and $_.tracking -eq 'live' }) | Select-Object -Last 1
if ($null -ne $sample) {
    # Reuse the recorded store only when the catalog confirms it is that store and it is Created.
    # Its tracking changes only on a confirmed Deleted or absent; anything unexpected stops here.
    $existing = Invoke-DemoRequest -Uri "$cmsUrl/v3/dataStores/manage/$($sample.manageId)" -Token $token -Quiet
    if ($existing.Status -eq 404) {
        $sample.tracking = 'absent'
    }
    elseif ($existing.Status -ne 200) {
        throw "Could not read the recorded Sample store: GET /v3/dataStores/manage/$($sample.manageId) answered HTTP $($existing.Status)$(Get-DemoProblemText -Response $existing). Nothing was changed."
    }
    elseif ($existing.Body.name -cne $sample.name) {
        throw (Get-DemoStaleStateMessage -Finding "Managed record $($sample.manageId) is '$($existing.Body.name)', not the recorded '$($sample.name)'.")
    }
    elseif ($existing.Body.status -eq 'Deleted') {
        $sample.tracking = 'deleted'
    }
    if ($sample.tracking -ne 'live' -or $existing.Body.status -ne 'Created') {
        Write-Host "The recorded Sample store '$($sample.name)' is $($sample.tracking -ne 'live' ? $sample.tracking : $existing.Body.status), not Created; creating a new one."
        Save-DemoState -State $state
        $sample = $null
    }
}
if ($null -eq $sample) {
    $name = "Demo Sample $((Get-Date).ToString('yyyyMMdd HHmmss'))"
    $accepted = Invoke-DemoRequest -Method POST -Uri "$cmsUrl/v3/dataStores/manage" -Token $token -Body @{ name = $name; databaseTemplate = 'Sample' }
    Assert-DemoStatus -Response $accepted -Expected 202 -What "Managed create of '$name'"
    $sample = @{
        manageId = [int]((Get-DemoHeader -Response $accepted -Name 'Location') -split '/')[-1]; name = $name
        databaseTemplate = 'Sample'; createJobId = [string]$accepted.Body.jobId; dataStoreId = $null; tracking = 'live'
    }
    $state.managedStores = @($state.managedStores) + $sample
    Save-DemoState -State $state

    $job = Wait-DemoJob -Config $config -JobId $sample.createJobId
    Assert-Demo -Condition ($job.status -eq 'Completed') -Message 'The Sample store was provisioned' -Hint "errorMessage: $($job.errorMessage)"
    $record = Invoke-DemoRequest -Uri "$cmsUrl/v3/dataStores/manage/$($sample.manageId)" -Token $token -Quiet
    $sample.dataStoreId = $record.Body.dataStoreId
    $sample.databaseName = $record.Body.databaseName
    Save-DemoState -State $state
}
Write-Host "Sample store: managed ID $($sample.manageId), data store ID $($sample.dataStoreId), database $($sample.databaseName)"

# Creating a store assigns no client to it. This application is what lets the DMS-1441 demo write
# one school through the Ed-Fi API; its claim set covers education organizations and descriptors only.
if (-not $sample.ContainsKey('dataApplicationId')) {
    # Recorded with its name, which is unique to this environment and store, so cleanup can prove
    # the id still means this application before deleting it.
    $applicationName = "DMS Demo Data Client $($state.environment.id)-$($sample.manageId)"
    $application = Add-Application -CmsUrl $cmsUrl -AccessToken $token -VendorId $state.environment.vendorId -ApplicationName $applicationName `
        -ClaimSetName ([string]$config.dataClaimSetName) -EducationOrganizationIds @() -DataStoreIds @([long]$sample.dataStoreId)
    $sample.dataApplicationId = $application.Id
    $state.applications = @($state.applications) + @{ id = $application.Id; name = $applicationName }
    Save-DemoState -State $state
    Write-Host "Created Ed-Fi API application $($application.Id) assigned to data store $($sample.dataStoreId) (key and secret not kept)."
}

# ---------------------------------------------------------------------------------------------
Write-Phase '8. Readiness check: one education organization refresh, end to end'
# ---------------------------------------------------------------------------------------------
# Proves the whole chain the demos rely on: worker, reader credential, DMS routing to the new
# database, and the runtime role's read access.
$refresh = Invoke-DemoRequest -Method POST -Uri "$cmsUrl/v3/dataStores/$($sample.dataStoreId)/edOrgs/refresh" -Token $token
Assert-DemoStatus -Response $refresh -Expected 202 -What 'Refresh request'
$job = Wait-DemoJob -Config $config -JobId ([string]$refresh.Body.jobId)
Assert-Demo -Condition ($job.status -eq 'Completed') -Message 'The refresh job completed' `
    -Hint "errorMessage: $($job.errorMessage) See EducationOrganizationTargetRefreshFailed in 'docker logs $cmsContainer'."

Write-Host ''
Write-Host 'The environment is ready. Present with 01 through 05, then 99-Cleanup.ps1 (README.md).' -ForegroundColor Green
