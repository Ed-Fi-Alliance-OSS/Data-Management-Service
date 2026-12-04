# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    DMS-1441 demo: education organization refresh jobs and the tenant aggregate.

.DESCRIPTION
    Shows the published snapshot in the tenant aggregate, makes one controlled change in the
    disposable Sample store through the Ed-Fi API (a new school), and shows that the snapshot
    changes only when a refresh job has read the projection again. Ends with a refresh of every
    data store in the tenant.

.PARAMETER SkipDataChange
    Do not create the school; refresh and show the aggregate only.

.PARAMETER Pause
    Wait for Enter between steps while presenting.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console demo: the output is what the presenter shows.')]
[CmdletBinding()]
param(
    [switch]$SkipDataChange,
    [switch]$Pause
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DemoHelpers.psm1') -Force

$config = Get-DemoConfig
$state = Get-DemoState
$cms = $config.cmsBaseUrl
$token = Get-CmsAccessToken -Config $config
Assert-DemoEnvironment -Config $config -State $state   # the state must describe this catalog
$sample = Get-DemoManagedStore -State $state -Template Sample
$dataStoreId = $sample.dataStoreId
$aggregateUrl = "$cms/v3/tenants/$($config.tenantName)/dataStores/edOrgs"
$organizationColumns = 'educationOrganizationId', 'nameOfInstitution', 'discriminator', 'parentId'

function Get-TenantAggregate {
    # Returns the aggregate and the Sample store's entry in it.
    $response = Invoke-DemoRequest -Uri $aggregateUrl -Token $token
    Assert-DemoStatus -Response $response -Expected 200 -What 'Tenant aggregate'
    $entry = $response.Body.dataStores | Where-Object { $_.id -eq $dataStoreId }
    $organizations = if ($entry) { @($entry.educationOrganizations) } else { @() }
    return @{ Body = $response.Body; Sample = $entry; Organizations = $organizations }
}

Start-Demo -Title 'DMS-1441 - Education organization refresh and the tenant aggregate' -Pause:$Pause
Write-DemoNote 'A refresh job reads one data store''s projection (DMS-1440) through the Ed-Fi API and publishes it as that store''s snapshot.'
Write-DemoNote 'The tenant aggregate serves the published snapshots. It never reads DMS while answering.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep "The tenant aggregate: GET /v3/tenants/$($config.tenantName)/dataStores/edOrgs"
$before = Get-TenantAggregate
$summary = foreach ($entry in $before.Body.dataStores) {
    @{
        id = $entry.id; dataStoreManageId = $entry.dataStoreManageId; name = $entry.name; status = $entry.status
        databaseTemplate = $entry.databaseTemplate; educationOrganizations = @($entry.educationOrganizations).Count
    }
}
Write-DemoTable -Rows @($summary) -Columns 'id', 'dataStoreManageId', 'name', 'status', 'databaseTemplate', 'educationOrganizations'
Assert-Demo -Condition ($before.Body.name -eq $config.tenantName) -Message "The aggregate is for tenant '$($config.tenantName)' (the only tenant in single-tenant mode)"
Assert-Demo -Condition ($null -ne $before.Sample) -Message "It includes the Sample store (data store $dataStoreId) with its management record"
Write-Host ''
Write-DemoTable -Rows $before.Organizations -Columns $organizationColumns
Write-DemoNote 'A store that no refresh has published yet shows no education organizations: creating a store does not refresh it.'
Write-DemoNote 'Tenant selection is routing and partitioning, not authorization: any caller with the scope can read any tenant.'

# ---------------------------------------------------------------------------------------------
$newSchoolId = $null
if (-not $SkipDataChange) {
    Write-DemoStep 'A controlled change: create a school in the Sample store through the Ed-Fi API'
    $discovery = Invoke-DemoRequest -Uri "$($config.dmsBaseUrl)/" -Quiet
    $district = @($before.Organizations | Where-Object { $_.discriminator -eq 'edfi.LocalEducationAgency' })[0]
    Assert-Demo -Condition ($null -ne $district) -Message 'The published snapshot has a local education agency to attach the school to' `
        -Hint 'Run 01-DMS-1437-Durable-Jobs.ps1 (or Prepare-DemoEnvironment.ps1) so the Sample store has been refreshed once.'

    # A new identifier under the district's own range, and a name that shows when it was made.
    $taken = @($before.Organizations | ForEach-Object { $_.educationOrganizationId })
    do { $newSchoolId = [long]$district.educationOrganizationId * 1000 + (Get-Random -Minimum 200 -Maximum 999) } while ($taken -contains $newSchoolId)
    $school = @{
        schoolId                        = $newSchoolId
        nameOfInstitution               = "Demo Day School $((Get-Date).ToString('HHmmss'))"
        localEducationAgencyReference   = @{ localEducationAgencyId = $district.educationOrganizationId }
        educationOrganizationCategories = @(@{ educationOrganizationCategoryDescriptor = 'uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School' })
        gradeLevels                     = @(@{ gradeLevelDescriptor = 'uri://ed-fi.org/GradeLevelDescriptor#Ninth grade' })
    }

    # Creating a store assigned no client to it. Preparation created an application for this store;
    # this run uses a short-lived client of it, whose key and secret are never printed or stored.
    $client = New-DemoApiClient -Config $config -State $state -ApplicationId $sample.dataApplicationId -Name 'Demo data writer' -DataStoreIds @($dataStoreId)
    try {
        $apiToken = Get-DmsAccessToken -TokenUrl $discovery.Body.urls.oauth -ClientId $client.Key -ClientSecret $client.Secret
        # The Ed-Fi API routes from its own cached copy of the data store catalog, so a registration
        # the Configuration Service just published can be briefly unknown to it. Wait for that, bounded.
        $created = Wait-DemoCondition -Description "the Ed-Fi API to route a request to data store $dataStoreId" `
            -TimeoutSeconds ([int]$config.readinessTimeoutSeconds) -Check {
                $attempt = Invoke-DemoRequest -Method POST -Uri "$($discovery.Body.urls.dataManagementApi)/ed-fi/schools" -Token $apiToken -Body $school
                if ($attempt.Status -notin 404, 503) { $attempt }
            } -FailureHint "The Ed-Fi API reloads its catalog on the first request after CacheSettings:DataStoreCacheExpirationSeconds (600 s by default); 'docker restart ed-fi-api' reloads it now."
    }
    finally {
        Remove-DemoApiClient -Config $config -State $state -Id $client.Id
    }
    Assert-DemoStatus -Response $created -Expected 201 -What "POST /data/ed-fi/schools ($newSchoolId, '$($school.nameOfInstitution)')" `
        -Hint 'The runtime role needs write access to the store, and the application must be assigned to it.'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'The published snapshot has not changed'
    $unchanged = Get-TenantAggregate
    if (@($unchanged.Organizations | Where-Object { $_.educationOrganizationId -eq $newSchoolId }).Count -eq 0) {
        Assert-Demo -Condition ($unchanged.Organizations.Count -eq $before.Organizations.Count) `
            -Message "The aggregate still shows $($before.Organizations.Count) organizations; the new school is in DMS but not yet published"
    }
    else {
        Write-Host '  NOTE  A scheduled refresh ran between the two requests and already published the school.' -ForegroundColor Yellow
    }
    Write-DemoNote 'This is the consistency model: the aggregate is as fresh as the last successful refresh of that store, not live.'
}

# ---------------------------------------------------------------------------------------------
Write-DemoStep "Refresh one data store: POST /v3/dataStores/$dataStoreId/edOrgs/refresh"
$refreshOne = Invoke-DemoRequest -Method POST -Uri "$cms/v3/dataStores/$dataStoreId/edOrgs/refresh" -Token $token
Assert-DemoStatus -Response $refreshOne -Expected 202 -What 'Refresh-one request'
Write-DemoRecord -Object $refreshOne.Body -Names 'jobId', 'message'
$job = Wait-DemoJob -Config $config -JobId ([string]$refreshOne.Body.jobId)
Assert-Demo -Condition ($job.status -eq 'Completed') -Message 'The refresh job reached Completed' -Hint "errorMessage: $($job.errorMessage)"
Write-DemoNote 'The job took a lease on the store, read every page of the projection, and replaced the snapshot in one publication.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'The tenant aggregate after the refresh'
$after = Get-TenantAggregate
Write-DemoTable -Rows $after.Organizations -Columns $organizationColumns
if ($newSchoolId) {
    $published = @($after.Organizations | Where-Object { $_.educationOrganizationId -eq $newSchoolId })
    Assert-Demo -Condition ($published.Count -eq 1) -Message "The new school $newSchoolId is now in the published snapshot"
    Assert-Demo -Condition ($published[0].parentId -eq $district.educationOrganizationId) `
        -Message "Its parentId is its local education agency ($($district.educationOrganizationId))"
}
else {
    Assert-Demo -Condition ($after.Organizations.Count -gt 0) -Message 'The Sample store has a published snapshot'
}

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Refresh every data store of the tenant: POST /v3/dataStores/edOrgs/refresh'
$refreshAll = Invoke-DemoRequest -Method POST -Uri "$cms/v3/dataStores/edOrgs/refresh" -Token $token
Assert-DemoStatus -Response $refreshAll -Expected 202 -What 'Refresh-all request'
Write-DemoRecord -Object $refreshAll.Body -Names 'jobId', 'message'
$jobAll = Wait-DemoJob -Config $config -JobId ([string]$refreshAll.Body.jobId)
Assert-Demo -Condition ($jobAll.status -eq 'Completed') -Message 'One job refreshed every data store of the tenant' `
    -Hint "errorMessage: $($jobAll.errorMessage) Error here means 'not confirmed complete': stores that were read are published, the others keep their previous snapshot."
Write-DemoNote 'One job, one data store at a time. A store that fails keeps its previous complete snapshot; the others are still published.'
Write-DemoNote 'In that case the job ends in Error with EdOrgRefreshIncomplete and a fixed message listing the problem categories.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Routes that are deliberately not part of the API'
$notMapped = Invoke-DemoRequest -Uri "$cms/v3/dataStores/edOrgs" -Token $token
Assert-DemoStatus -Response $notMapped -Expected 404 -What 'GET /v3/dataStores/edOrgs'
Write-DemoNote 'Education organizations are read per tenant, through the aggregate above; there is no per-data-store GET.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'What runs without anyone asking'
Write-DemoNote 'Each tenant has one refresh schedule: every AppSettings:EdOrgsRefreshIntervalInMins (default 60) it queues a refresh of all its stores.'
Write-DemoNote 'A due occurrence is skipped while the previous scheduled refresh is still running, and missed occurrences are not replayed.'
Write-DemoNote 'Manual and scheduled refreshes can overlap; per-store leases serialize them, so an older read never replaces a newer snapshot.'

Complete-Demo
