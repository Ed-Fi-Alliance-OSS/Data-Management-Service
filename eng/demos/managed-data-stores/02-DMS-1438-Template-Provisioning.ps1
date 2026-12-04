# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    DMS-1438 demo: the runtime provisioner restores a trusted database template.

.DESCRIPTION
    The provisioner is an internal capability with no endpoint of its own. This demo reaches it the
    way production does, through the managed-create endpoint DMS-1439 added: it creates a uniquely
    named, disposable data store from the Minimal template and shows the database it produced.

    An API result shows the integrated provisioning path working. It does not, on its own, prove
    each internal safety check; those are covered by the provisioner's own test suites.

.PARAMETER VerifyDatabase
    Also look at the new database with read-only queries through `docker exec` on the local
    PostgreSQL container (postgresContainerName in demo-config.json).

.PARAMETER Pause
    Wait for Enter between steps while presenting.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console demo: the output is what the presenter shows.')]
[CmdletBinding()]
param(
    [switch]$VerifyDatabase,
    [switch]$Pause
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DemoHelpers.psm1') -Force

$config = Get-DemoConfig
$state = Get-DemoState
$cms = $config.cmsBaseUrl
$token = Get-CmsAccessToken -Config $config
Assert-DemoEnvironment -Config $config -State $state   # the state must describe this catalog

Start-Demo -Title 'DMS-1438 - Trusted template provisioning (through the DMS-1439 managed-create endpoint)' -Pause:$Pause
Write-DemoNote 'DMS-1438 is the engine: restore a signed template package into a new database, and safely drop a database it owns.'
Write-DemoNote 'It has no endpoint. POST /v3/dataStores/manage (DMS-1439) queues a DMS-1437 job whose handler calls it.'

# ---------------------------------------------------------------------------------------------
# Deleted names stay reserved, so every run needs a fresh name: letters, digits, spaces, underscores.
$name = "Demo Minimal $((Get-Date).ToString('yyyyMMdd HHmmss'))"

Write-DemoStep "Request a data store from the Minimal template: POST /v3/dataStores/manage"
Write-Host "      name             : $name"
Write-Host '      databaseTemplate : Minimal'
$accepted = Invoke-DemoRequest -Method POST -Uri "$cms/v3/dataStores/manage" -Token $token `
    -Body @{ name = $name; databaseTemplate = 'Minimal' }
Assert-DemoStatus -Response $accepted -Expected 202 -What 'Managed create' `
    -Hint '400 "disabled" or 503 "unavailable" means provisioning is not configured or not Ready; see README.md, "Prepare the environment".'

$jobId = [string]$accepted.Body.jobId
$recordUrl = Get-DemoHeader -Response $accepted -Name 'Location'
$manageId = [int]($recordUrl -split '/')[-1]
Write-DemoRecord -Object ($accepted.Body + @{ 'Location header' = $recordUrl }) -Names 'jobId', 'message', 'Location header'
Assert-Demo -Condition ($recordUrl -match '/v3/dataStores/manage/\d+$') -Message 'Location identifies the managed record, not the job'

# Recorded before anything else can fail, so 99-Cleanup.ps1 always knows about this store.
$store = @{ manageId = $manageId; name = $name; databaseTemplate = 'Minimal'; createJobId = $jobId; dataStoreId = $null; tracking = 'live' }
$state.managedStores = @($state.managedStores) + $store
Save-DemoState -State $state

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'The managed record right after acceptance'
$record = Invoke-DemoRequest -Uri $recordUrl -Token $token
Assert-DemoStatus -Response $record -Expected 200 -What 'Managed record'
Write-DemoRecord -Object $record.Body -Names 'id', 'status', 'dataStoreId', 'databaseName'
Write-DemoNote 'Nothing is linked yet: the database name and the routing registration appear only when provisioning has finished.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Wait for the provisioning job (poll with the jobId from the response body)'
$job = Wait-DemoJob -Config $config -JobId $jobId
Assert-Demo -Condition ($job.status -eq 'Completed') -Message 'The create job reached Completed' `
    -Hint "errorMessage: $($job.errorMessage). The managed record's status says whether it will retry (CreateFailed) or not (CreateError)."
Write-DemoNote 'In that time the worker: copied the allowlisted package, verified its signed attestation against the trust policy,'
Write-DemoNote 'checked its manifest against the deployment (Data Standard, schema hash, projects), restored it under a staging name,'
Write-DemoNote 'validated schema, inventory and security state there, renamed it to the target, and wrote its ownership marker last.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'The provisioned result'
$record = Invoke-DemoRequest -Uri $recordUrl -Token $token
Assert-DemoStatus -Response $record -Expected 200 -What 'Managed record'
Write-DemoRecord -Object $record.Body -Names 'id', 'name', 'status', 'databaseTemplate', 'databaseName', 'dataStoreId', 'dataStoreName'
Assert-Demo -Condition ($record.Body.status -eq 'Created') -Message 'The managed record is Created'
Assert-Demo -Condition ([string]$record.Body.databaseName).StartsWith('EdFi_Ods_') -Message 'The physical database name is derived, with the EdFi_Ods_ prefix'

$store.dataStoreId = $record.Body.dataStoreId
$store.databaseName = $record.Body.databaseName
Save-DemoState -State $state

# ---------------------------------------------------------------------------------------------
Write-DemoStep "The linked ordinary registration: GET /v3/dataStores/$($store.dataStoreId)"
$ordinary = Invoke-DemoRequest -Uri "$cms/v3/dataStores/$($store.dataStoreId)" -Token $token
Assert-DemoStatus -Response $ordinary -Expected 200 -What 'Ordinary data store'
# Only these members are shown; the registration's connection string is deliberately not printed.
Write-DemoRecord -Object $ordinary.Body -Names 'id', 'name', 'dataStoreType'
Write-DemoNote 'This ordinary row is what the Ed-Fi API routes by. It was published with a separate runtime credential, never the admin one.'
Write-DemoNote 'Created means provisioned and published. It does not create client assignments, grant runtime permissions or refresh education organizations.'

# ---------------------------------------------------------------------------------------------
if ($VerifyDatabase) {
    Write-DemoStep "Optional: read-only look at database '$($store.databaseName)'"
    $container = [string]$config.postgresContainerName
    $query = @'
select 'tables in schema edfi     : ' || count(*) from information_schema.tables where table_schema = 'edfi'
union all select 'effective schema hash     : ' || left("EffectiveSchemaHash", 12) || '...' from dms."EffectiveSchema"
union all select 'ownership marker present  : ' || (count(*) = 1) from dms."DataStoreIdentity"
union all select 'schools in a Minimal store: ' || count(*) from edfi."School";
'@
    $output = $query | docker exec -i $container psql -U postgres -d $store.databaseName -X -tA -v ON_ERROR_STOP=1 2>&1
    Assert-Demo -Condition ($LASTEXITCODE -eq 0) -Message 'The database exists and answers read-only queries' -Hint ($output -join ' ')
    $output | ForEach-Object { Write-Host "      $_" }
    Write-DemoNote 'The ownership marker itself is not shown. It is the only proof a database belongs to its managed record; a matching name is never enough.'
}

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'The other template: Sample'
$sample = Get-DemoManagedStore -State $state -Template Sample
$sampleRecord = Invoke-DemoRequest -Uri "$cms/v3/dataStores/manage/$($sample.manageId)" -Token $token
Assert-DemoStatus -Response $sampleRecord -Expected 200 -What 'Sample managed record'
Write-DemoRecord -Object $sampleRecord.Body -Names 'id', 'name', 'status', 'databaseTemplate', 'databaseName', 'dataStoreId'
Write-DemoNote 'databaseTemplate "Sample" selects the populated template package. This store was created the same way during preparation; the later demos read its data.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Safety checks behind this result (explained, not individually proven by this run)'
Write-DemoNote 'Artifact validation: only allowlisted packages whose exact bytes carry a valid attestation from a trusted producer; no unsigned mode.'
Write-DemoNote 'Protected targets: system databases, the Configuration Service database and operator-listed names can never be created over or dropped.'
Write-DemoNote 'Ownership: a database is reconciled or dropped only when it carries the identity recorded for its managed record.'
Write-DemoNote 'PostgreSQL and SQL Server are both implemented; this environment runs the PostgreSQL adapter.'

Complete-Demo
