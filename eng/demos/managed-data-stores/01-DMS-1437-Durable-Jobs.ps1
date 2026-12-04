# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    DMS-1437 demo: durable Configuration Service jobs and GET /v3/jobs/{jobId}.

.DESCRIPTION
    DMS-1437 delivered infrastructure only: there is no public endpoint to enqueue a job, list jobs
    or manage a schedule. To put a real job in the queue this demo sends an education organization
    refresh request, the consumer DMS-1441 added, and then follows that job through the DMS-1437
    polling endpoint.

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
$dataStoreId = (Get-DemoManagedStore -State $state -Template Sample).dataStoreId

Start-Demo -Title 'DMS-1437 - Durable background jobs and job-status polling' -Pause:$Pause
Write-DemoNote 'A job is a row in the Configuration Service database: no broker, no extra service.'
Write-DemoNote 'DMS-1437 has no public enqueue endpoint. The refresh request below (DMS-1441) is the consumer we borrow to create a real job.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep "Enqueue a job: POST /v3/dataStores/$dataStoreId/edOrgs/refresh"
$accepted = Invoke-DemoRequest -Method POST -Uri "$cms/v3/dataStores/$dataStoreId/edOrgs/refresh" -Token $token
Assert-DemoStatus -Response $accepted -Expected 202 -What 'Refresh request'

$jobId = [string]$accepted.Body.jobId
$location = Get-DemoHeader -Response $accepted -Name 'Location'
Write-DemoRecord -Object ($accepted.Body + @{ 'Location header' = $location }) -Names 'jobId', 'message', 'Location header'
Assert-Demo -Condition ($jobId -cmatch '^[0-9a-f]{32}$') -Message 'The body carries a job ID (a GUID without dashes)'
Assert-Demo -Condition $location.EndsWith("/v3/jobs/$jobId") -Message 'Location is the job status route, /v3/jobs/{jobId}'
Write-DemoNote '202 means "stored", not "ran". The enqueue committed in the database before the response was sent.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Read the job immediately: GET the Location'
$first = Invoke-DemoRequest -Uri (Resolve-DemoUrl -BaseUrl $cms -Location $location) -Token $token
Assert-DemoStatus -Response $first -Expected 200 -What 'Job status'
$fields = 'jobId', 'status', 'createdAt', 'finishedAt', 'errorMessage'
Write-DemoRecord -Object $first.Body -Names $fields
Assert-Demo -Condition ((@($first.Body.Keys) | Sort-Object) -join ',' -eq (($fields | Sort-Object) -join ',')) `
    -Message 'The response has exactly five properties'
Assert-Demo -Condition ($first.Body.status -in 'Pending', 'InProgress', 'Completed', 'Error') `
    -Message "status is one of Pending, InProgress, Completed, Error (now: $($first.Body.status))"
Write-DemoNote 'status: Pending (waiting or retrying), InProgress (claimed under a lease), Completed, Error.'
Write-DemoNote 'createdAt: when it was enqueued. finishedAt: only for Completed/Error. errorMessage: only for Error, always a fixed registered text.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'Poll until the job is Completed or Error'
$job = Wait-DemoJob -Config $config -JobId $jobId
Write-DemoRecord -Object $job -Names $fields
Write-Host "      observed : $($job.observedStatuses -join ' -> ')"
Assert-Demo -Condition ($job.status -eq 'Completed') -Message 'The job reached Completed' `
    -Hint "errorMessage: $($job.errorMessage)"
Assert-Demo -Condition ($null -ne $job.finishedAt -and $null -eq $job.errorMessage) `
    -Message 'finishedAt is set and errorMessage is null for a completed job'
Write-DemoNote 'A fast job can go straight from Pending to Completed between two polls; seeing InProgress is not guaranteed.'

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'An unknown job ID: GET /v3/jobs/{random}'
$missing = Invoke-DemoRequest -Uri "$cms/v3/jobs/$([guid]::NewGuid().ToString('N'))" -Token $token
Assert-DemoStatus -Response $missing -Expected 404 -What 'Unknown job'
Write-DemoRecord -Object $missing.Body -Names 'type', 'detail'
Write-DemoNote "Another tenant's job gets this same 404: a job ID is only readable inside its own tenant partition."

# ---------------------------------------------------------------------------------------------
Write-DemoStep 'What the queue does that this run did not need'
Write-DemoNote 'Durable: the job row survives a restart; a crashed worker''s lease expires and any instance reclaims the job.'
Write-DemoNote 'Retries: a transient failure returns the job to Pending with exponential backoff, up to JobSettings:MaxAttempts (5), then Error.'
Write-DemoNote 'Schedules: a dispatcher turns due schedule occurrences into ordinary jobs. DMS-1441 registers one per tenant.'
Write-DemoNote 'Not public: enqueueing, listing jobs and managing schedules have no endpoints. Only GET /v3/jobs/{jobId} exists.'

Complete-Demo
