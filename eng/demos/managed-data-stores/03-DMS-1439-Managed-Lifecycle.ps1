# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    DMS-1439 demo: the managed data store lifecycle exposed by the Management API.

.DESCRIPTION
    Reuses the Minimal store 02-DMS-1438-Template-Provisioning.ps1 created. Shows the managed reads,
    the lifecycle state and its link to the ordinary routing registration, a duplicate create being
    refused, and the guard that keeps the ordinary API from deleting a managed registration.

    The managed delete itself is the last act of the presentation: 99-Cleanup.ps1.

.PARAMETER Pause
    Wait for Enter between steps while presenting.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console demo: the output is what the presenter shows.')]
[CmdletBinding()]
param([switch]$Pause)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DemoHelpers.psm1') -Force

$config = Get-DemoConfig
$state = Get-DemoState
$cms = $config.cmsBaseUrl
$token = Get-CmsAccessToken -Config $config
Assert-DemoEnvironment -Config $config -State $state   # the state must describe this catalog
$store = Get-DemoManagedStore -State $state -Template Minimal
$manageUrl = "$cms/v3/dataStores/manage"

Start-Demo -Title 'DMS-1439 - Managed data store lifecycle' -Pause:$Pause
Write-DemoNote 'DMS-1439 connects the two earlier pieces: an endpoint accepts the request, a DMS-1437 job runs the DMS-1438 provisioner,'
Write-DemoNote 'and on success the Configuration Service publishes an ordinary data store registration that the Ed-Fi API routes by.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'The managed collection: GET /v3/dataStores/manage'
$collection = Invoke-DemoRequest -Uri $manageUrl -Token $token
Assert-DemoStatus -Response $collection -Expected 200 -What 'Managed collection'
Write-DemoTable -Rows $collection.Body -Columns 'id', 'name', 'status', 'databaseTemplate', 'dataStoreId'
Assert-Demo -Condition (@($collection.Body | Where-Object { $_.id -eq $store.manageId }).Count -eq 1) `
    -Message "The collection includes the store created in the previous demo (managed ID $($store.manageId))"
Write-DemoNote 'Defaults: newest first, 25 per page. Deleted records stay in this list as tombstones.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep "One managed record: GET /v3/dataStores/manage/$($store.manageId)"
$record = Invoke-DemoRequest -Uri "$manageUrl/$($store.manageId)" -Token $token
Assert-DemoStatus -Response $record -Expected 200 -What 'Managed record'
$fields = 'id', 'name', 'dataStoreId', 'dataStoreName', 'status', 'databaseTemplate', 'databaseName', 'lastRefreshed', 'lastModifiedDate'
Write-DemoRecord -Object $record.Body -Names $fields
Assert-Demo -Condition ((@($record.Body.Keys) | Sort-Object) -join ',' -eq (($fields | Sort-Object) -join ',')) `
    -Message 'The record has exactly nine public fields (no credentials, ownership identity or job linkage)'
Assert-Demo -Condition ($record.Body.status -eq 'Created') -Message 'Lifecycle state is Created'
Write-DemoNote 'Create: PendingCreate -> CreateInProgress -> Created. Retryable failure: CreateFailed. Terminal failure: CreateError.'
Write-DemoNote 'Delete: Created -> PendingDelete -> DeleteInProgress -> Deleted. Likewise DeleteFailed and DeleteError.'
Write-DemoNote 'lastRefreshed and lastModifiedDate are lifecycle timestamps; lastRefreshed is not an education organization refresh time.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Three different identifiers'
Write-Host "      managed record : $($store.manageId)   /v3/dataStores/manage/$($store.manageId)   (the lifecycle)"
Write-Host "      data store     : $($record.Body.dataStoreId)   /v3/dataStores/$($record.Body.dataStoreId)   (the ordinary routing registration)"
Write-Host "      create job     : $($store.createJobId)   /v3/jobs/{jobId}"
Write-DemoNote 'The 202 Location was the managed record. The job ID came from the response body. Applications are assigned the data store ID.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'A duplicate create is refused before anything is queued'
$duplicateName = $store.name.ToUpperInvariant()
Write-Host "      name : $duplicateName   (the same name in upper case)"
$duplicate = Invoke-DemoRequest -Method POST -Uri $manageUrl -Token $token -Body @{ name = $duplicateName; databaseTemplate = 'Minimal' }
Assert-DemoStatus -Response $duplicate -Expected 400 -What 'Duplicate managed create'
Write-Host "      $(@($duplicate.Body.validationErrors.Values | ForEach-Object { $_ }) -join ' ')"
$after = Invoke-DemoRequest -Uri $manageUrl -Token $token -Quiet
Assert-Demo -Condition (@($after.Body).Count -eq @($collection.Body).Count) -Message 'No managed record was added: no job, no physical work'
Write-DemoNote 'Names are compared trimmed and ASCII case-insensitively, per tenant. The derived physical database name is reserved as well.'

# ---------------------------------------------------------------------------------------------
$dataStoreId = $record.Body.dataStoreId
Write-DemoStep "The ordinary API cannot delete a managed registration: DELETE /v3/dataStores/$dataStoreId"
$ordinaryDelete = Invoke-DemoRequest -Method DELETE -Uri "$cms/v3/dataStores/$dataStoreId" -Token $token
Assert-DemoStatus -Response $ordinaryDelete -Expected 409 -What 'Ordinary delete of a managed registration'
Write-DemoRecord -Object $ordinaryDelete.Body -Names 'title', 'detail'
Assert-Demo -Condition ([string]$ordinaryDelete.Body.detail).Contains("/v3/dataStores/manage/$($store.manageId)") `
    -Message 'The 409 points at the managed record to use instead'

$stillThere = Invoke-DemoRequest -Uri "$cms/v3/dataStores/$dataStoreId" -Token $token
Assert-DemoStatus -Response $stillThere -Expected 200 -What 'The ordinary registration is untouched'
Write-DemoNote 'An ordinary delete only removes metadata. For a managed store that would orphan a physical database, so it is refused; PUT is refused the same way.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Still to come'
Write-DemoNote 'The managed DELETE is asynchronous too. It runs in 99-Cleanup.ps1, after the demos that still need these stores.'
Write-DemoNote 'PostgreSQL and SQL Server targets are both implemented; this environment demonstrates PostgreSQL.'

Complete-Demo
