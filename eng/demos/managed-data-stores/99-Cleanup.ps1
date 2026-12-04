# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    Cleanup, and the last act of the DMS-1439 demo: asynchronous managed deletion.

.DESCRIPTION
    Deletes only what the demo state file records as created by this demo, and only after proving
    each record still means the same resource:

      - The state must belong to this Configuration Service catalog (its environment marker is
        checked first). Numeric identifiers repeat across catalogs, so stale state stops the script
        before anything is deleted.
      - A managed data store is deleted, through the managed lifecycle endpoint, only when the
        record with that id still has the recorded name and is Created.
      - An application or API client is deleted only when the resource with that id still has the
        recorded name.

    A record leaves the state only when its deletion or absence is confirmed. Any unexpected
    response stops the script with FAIL and leaves the record in place, so running it again retries.
    Pre-existing data stores are never touched, and no database is dropped by name.

    It does not stop the Docker stack; see README.md, "Clean up, rehearse, tear down".

.PARAMETER KeepSampleStore
    Delete only the Minimal stores, keeping the populated Sample store and its application, so the
    demos can be rehearsed again without running Prepare-DemoEnvironment.ps1.

.PARAMETER Pause
    Wait for Enter between steps while presenting.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console demo: the output is what the presenter shows.')]
[CmdletBinding()]
param(
    [switch]$KeepSampleStore,
    [switch]$Pause
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DemoHelpers.psm1') -Force

$config = Get-DemoConfig
$state = Get-DemoState
$cms = $config.cmsBaseUrl
$token = Get-CmsAccessToken -Config $config
Assert-DemoEnvironment -Config $config -State $state   # stale state stops here, before any delete
$manageUrl = "$cms/v3/dataStores/manage"

Start-Demo -Title 'Cleanup - DMS-1439 managed deletion of the stores this demo created' -Pause:$Pause
Write-DemoNote 'Deletion is the mirror image of creation: accepted with 202, carried out by a job, finished when the job says so.'

# Minimal stores first: the presentation continues from the store the DMS-1439 demo just looked at.
$stores = @($state.managedStores | Where-Object { $_.tracking -eq 'live' -and -not ($KeepSampleStore -and $_.databaseTemplate -eq 'Sample') } |
        Sort-Object { $_.databaseTemplate -eq 'Sample' })
if ($stores.Count -eq 0) { Write-Host "`n  Nothing to delete: the demo state records no live managed data store in scope." }

$showReservation = $true
foreach ($store in $stores) {
    $recordUrl = "$manageUrl/$($store.manageId)"

    # -----------------------------------------------------------------------------------------
    Write-DemoStep "Managed delete of '$($store.name)': DELETE /v3/dataStores/manage/$($store.manageId)"
    $record = Invoke-DemoRequest -Uri $recordUrl -Token $token -Quiet
    if ($record.Status -eq 404) {
        # Confirmed absence. A managed record is never purged, so this is recorded as absent, not deleted.
        Write-Host "  SKIP  This catalog has no managed record $($store.manageId); recorded as absent." -ForegroundColor Yellow
        $store.tracking = 'absent'
        Save-DemoState -State $state
        continue
    }
    Assert-DemoStatus -Response $record -Expected 200 -What "Reading managed record $($store.manageId) before deleting it" `
        -Hint 'The store stays recorded; run the cleanup again once the Configuration Service answers.'
    if ($record.Body.name -cne $store.name) {
        throw (Get-DemoStaleStateMessage -Finding "Managed record $($store.manageId) is '$($record.Body.name)', not the recorded '$($store.name)'.")
    }
    if ($record.Body.status -eq 'Deleted') {
        Write-Host '  SKIP  Already Deleted.' -ForegroundColor Yellow
        $store.tracking = 'deleted'
        Save-DemoState -State $state
        continue
    }
    if ($record.Body.status -ne 'Created') {
        Write-Host "  SKIP  Status is $($record.Body.status); only a Created store can be deleted. It stays recorded, for an operator to look at." -ForegroundColor Yellow
        continue
    }
    $dataStoreId = $record.Body.dataStoreId

    $accepted = Invoke-DemoRequest -Method DELETE -Uri $recordUrl -Token $token
    Assert-DemoStatus -Response $accepted -Expected 202 -What 'Managed delete' -Hint 'The store stays recorded; run the cleanup again to retry.'
    Write-DemoRecord -Object $accepted.Body -Names 'jobId', 'message'
    Assert-Demo -Condition ((Get-DemoHeader -Response $accepted -Name 'Location') -eq '') -Message 'A delete returns no Location; the job ID is in the body'
    $pending = Invoke-DemoRequest -Uri $recordUrl -Token $token -Quiet
    Write-Host "      status right after acceptance : $($pending.Body.status)"
    Write-DemoNote '202 does not mean the database is gone yet: PendingDelete -> DeleteInProgress -> Deleted.'

    $job = Wait-DemoJob -Config $config -JobId ([string]$accepted.Body.jobId)
    Assert-Demo -Condition ($job.status -eq 'Completed') -Message 'The delete job reached Completed' `
        -Hint "errorMessage: $($job.errorMessage). The store stays recorded; its status says whether it will retry (DeleteFailed) or not (DeleteError)."
    Write-DemoNote 'The worker checked the database carries this record''s ownership marker, closed other sessions, dropped it, then updated the catalog.'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'What remains after the delete'
    $tombstone = Invoke-DemoRequest -Uri $recordUrl -Token $token
    Assert-DemoStatus -Response $tombstone -Expected 200 -What 'Managed record'
    Write-DemoRecord -Object $tombstone.Body -Names 'id', 'name', 'status', 'databaseName', 'dataStoreId'
    Assert-Demo -Condition ($tombstone.Body.status -eq 'Deleted') -Message 'The managed record is kept as a Deleted tombstone, with its history'
    # Only now, with the deletion confirmed, does the store stop being tracked as live.
    $store.tracking = 'deleted'
    Save-DemoState -State $state

    $ordinary = Invoke-DemoRequest -Uri "$cms/v3/dataStores/$dataStoreId" -Token $token
    Assert-DemoStatus -Response $ordinary -Expected 404 -What "The ordinary registration $dataStoreId is gone"

    if ($showReservation) {
        $showReservation = $false
        Write-DemoStep 'The physical database name stays reserved'
        $again = Invoke-DemoRequest -Method POST -Uri $manageUrl -Token $token -Body @{ name = $store.name; databaseTemplate = $store.databaseTemplate }
        Assert-DemoStatus -Response $again -Expected 400 -What 'Creating the same name and template again'
        Write-Host "      $(@($again.Body.validationErrors.Values | ForEach-Object { $_ }) -join ' ')"
        Write-DemoNote 'Deliberate: a token or cached route for the deleted store must never reach a new database that reuses its name.'
        Write-DemoNote 'That is why each demo run generates a fresh name.'
    }
}

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Configuration Service records this demo created'
# Temporary API clients are always removed; a demo normally deletes its own, so this list is usually empty.
foreach ($client in @($state.apiClients)) {
    $outcome = Remove-DemoTrackedResource -Config $config -State $state -Kind apiClients -Record $client
    Assert-Demo -Condition ($outcome -in 'Deleted', 'Absent') -Message "Temporary API client $($client.id) ('$($client.name)'): $outcome" `
        -Hint 'It stays recorded; run the cleanup again to retry.'
}
if (-not $KeepSampleStore) {
    foreach ($application in @($state.applications)) {
        $outcome = Remove-DemoTrackedResource -Config $config -State $state -Kind applications -Record $application
        Assert-Demo -Condition ($outcome -in 'Deleted', 'Absent') -Message "Ed-Fi API application $($application.id) ('$($application.name)'): $outcome" `
            -Hint 'It stays recorded; run the cleanup again to retry.'
    }
}
if (@($state.apiClients).Count + @($state.applications).Count -eq 0) { Write-Host '      Nothing is left recorded.' }
Write-DemoNote 'Kept on purpose: the environment marker vendor, the reader claim set and application (the running Configuration Service uses that credential), and the runtime role.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'The managed collection now'
$collection = Invoke-DemoRequest -Uri $manageUrl -Token $token
Assert-DemoStatus -Response $collection -Expected 200 -What 'Managed collection'
Write-DemoTable -Rows $collection.Body -Columns 'id', 'name', 'status', 'databaseTemplate', 'dataStoreId'
Write-DemoNote 'Tombstones are history: there is no purge endpoint, and a Deleted record keeps the identifiers it had.'

Complete-Demo
