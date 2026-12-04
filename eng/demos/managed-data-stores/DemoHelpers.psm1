# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    Shared helpers for the managed data store demos: configuration, non-secret state, console
    narration, HTTP calls, tokens, bounded polling and PASS/FAIL assertions.

.DESCRIPTION
    Deliberately small. Nothing here prints a credential, token, Authorization header or connection
    string: requests are logged as "METHOD path -> status", and callers choose which response fields
    to show.
#>

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console demo: the output is what the presenter shows.')]
param()

Set-StrictMode -Version Latest

$script:WorkDirectory = Join-Path $PSScriptRoot '.work'
$script:StatePath = Join-Path $script:WorkDirectory 'demo-state.json'
$script:StepNumber = 0
$script:PassCount = 0
$script:PauseBetweenSteps = $false
$script:CmsToken = $null
$script:CmsTokenExpiresAt = [datetimeoffset]::MinValue

# ---------------------------------------------------------------------------------------------
# Configuration and state
# ---------------------------------------------------------------------------------------------

function Get-DemoConfig {
    <#
    .SYNOPSIS
        Reads demo-config.json (git-ignored). DEMO_CMS_ADMIN_CLIENT_SECRET, when set, supplies the
        administrator secret so it need not be stored in the file.
    #>
    param([string]$Path = (Join-Path $PSScriptRoot 'demo-config.json'))

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "No demo configuration at '$Path'. Run Prepare-DemoEnvironment.ps1, or copy demo-config.example.json to demo-config.json and fill it in."
    }

    $config = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
    if (-not [string]::IsNullOrEmpty($env:DEMO_CMS_ADMIN_CLIENT_SECRET)) {
        $config.cmsAdminClientSecret = $env:DEMO_CMS_ADMIN_CLIENT_SECRET
    }

    foreach ($name in 'cmsBaseUrl', 'dmsBaseUrl', 'tenantName', 'cmsAdminClientId', 'cmsAdminClientSecret') {
        $value = [string]$config[$name]
        if ([string]::IsNullOrWhiteSpace($value) -or $value.StartsWith('<')) {
            throw "Demo configuration value '$name' is not set in '$Path'. (cmsAdminClientSecret may come from DEMO_CMS_ADMIN_CLIENT_SECRET instead.)"
        }
    }

    $config.cmsBaseUrl = ([string]$config.cmsBaseUrl).TrimEnd('/')
    $config.dmsBaseUrl = ([string]$config.dmsBaseUrl).TrimEnd('/')
    return $config
}

function Get-DemoState {
    <#
    .SYNOPSIS
        Reads the non-secret state the demos share: identifiers of what this demo created.
    #>
    $state = @{}
    if (Test-Path -LiteralPath $script:StatePath -PathType Leaf) {
        $state = Get-Content -LiteralPath $script:StatePath -Raw | ConvertFrom-Json -AsHashtable
    }
    foreach ($list in 'managedStores', 'applications', 'apiClients') {
        if (-not $state.ContainsKey($list) -or $null -eq $state[$list]) { $state[$list] = @() }
    }
    return $state
}

function Test-DemoStateFile {
    <#
    .SYNOPSIS
        Whether a state file exists at all, as opposed to Get-DemoState's empty default.
    #>
    return (Test-Path -LiteralPath $script:StatePath -PathType Leaf)
}

function Get-DemoStaleStateMessage {
    <#
    .SYNOPSIS
        The error for state that does not describe the catalog being talked to, with how to recover.
        Numeric identifiers repeat across catalogs, so such state must never be acted on.
    #>
    param([Parameter(Mandatory)][string]$Finding)

    return "$Finding The demo state in '$($script:StatePath)' does not describe this Configuration Service catalog " +
        '(typically the stack and its volumes were recreated while .work was kept). Nothing was changed or deleted. ' +
        "To recover, set the state aside and prepare again: Move-Item -Force '$($script:StatePath)' '$($script:StatePath).stale'; ./Prepare-DemoEnvironment.ps1"
}

function Assert-DemoEnvironment {
    <#
    .SYNOPSIS
        Confirms the state file belongs to the catalog behind cmsBaseUrl before anything acts on the
        identifiers in it. Preparation creates a marker vendor with a random name and records it; the
        state is trusted only while that vendor, with that name, is still there.
    #>
    param(
        [Parameter(Mandatory)][hashtable]$Config,
        [Parameter(Mandatory)][hashtable]$State
    )

    if (-not $State.ContainsKey('environment')) {
        if (Test-DemoStateFile) { throw (Get-DemoStaleStateMessage -Finding 'The state file records no environment.') }
        throw 'There is no demo state yet. Run Prepare-DemoEnvironment.ps1 first.'
    }

    $marker = $State.environment
    $response = Invoke-DemoRequest -Uri "$($Config.cmsBaseUrl)/v3/vendors/$($marker.vendorId)" -Token (Get-CmsAccessToken -Config $Config) -Quiet
    if ($response.Status -eq 200 -and $response.Body.company -ceq $marker.company) { return }
    if ($response.Status -in 200, 404) {
        throw (Get-DemoStaleStateMessage -Finding "The environment marker (vendor $($marker.vendorId)) is not in this catalog.")
    }
    throw "Could not verify the demo environment: GET /v3/vendors/$($marker.vendorId) answered HTTP $($response.Status)$(Get-DemoProblemText -Response $response). Nothing was changed."
}

function Save-DemoState {
    <#
    .SYNOPSIS
        Writes the shared state to .work/demo-state.json. It holds identifiers only, never a credential.
    #>
    param([Parameter(Mandatory)][hashtable]$State)

    New-Item -ItemType Directory -Force -Path $script:WorkDirectory | Out-Null
    $State | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $script:StatePath -Encoding utf8
}

function Get-DemoManagedStore {
    <#
    .SYNOPSIS
        Returns the newest managed store this demo recorded for a template, or fails with what to run.
    #>
    param(
        [Parameter(Mandatory)][hashtable]$State,
        [Parameter(Mandatory)][ValidateSet('Minimal', 'Sample')][string]$Template
    )

    $store = @($State.managedStores | Where-Object { $_.databaseTemplate -eq $Template -and $_.tracking -eq 'live' }) |
        Select-Object -Last 1
    if ($null -eq $store) {
        $source = if ($Template -eq 'Sample') { 'Prepare-DemoEnvironment.ps1' } else { '02-DMS-1438-Template-Provisioning.ps1' }
        throw "The demo state records no live '$Template' managed data store. Run $source first."
    }
    return $store
}

# ---------------------------------------------------------------------------------------------
# Narration
# ---------------------------------------------------------------------------------------------

function Start-Demo {
    <#
    .SYNOPSIS
        Prints a demo's title and resets its step and check counters.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Demo helper; the demos have no -WhatIf mode.')]
    param(
        [Parameter(Mandatory)][string]$Title,
        [switch]$Pause
    )

    $script:StepNumber = 0
    $script:PassCount = 0
    $script:PauseBetweenSteps = [bool]$Pause
    Write-Host ''
    Write-Host ('=' * 78) -ForegroundColor Cyan
    Write-Host " $Title" -ForegroundColor Cyan
    Write-Host ('=' * 78) -ForegroundColor Cyan
}

function Write-DemoStep {
    <#
    .SYNOPSIS
        Announces the next step. With -Pause on Start-Demo, waits for Enter first.
    #>
    param([Parameter(Mandatory)][string]$Text)

    if ($script:PauseBetweenSteps -and $script:StepNumber -gt 0) {
        $null = Read-Host '  (Enter to continue)'
    }
    $script:StepNumber++
    Write-Host ''
    Write-Host "[$($script:StepNumber)] $Text" -ForegroundColor Yellow
}

function Write-DemoNote {
    <#
    .SYNOPSIS
        A presenter talking point.
    #>
    param([Parameter(Mandatory)][string]$Text)

    Write-Host "  - $Text" -ForegroundColor DarkGray
}

function Write-DemoRecord {
    <#
    .SYNOPSIS
        Prints the named members of a response object, one per line; null is shown as null.
    #>
    param(
        [Parameter(Mandatory)][AllowNull()]$Object,
        [Parameter(Mandatory)][string[]]$Names
    )

    $width = ($Names | Measure-Object -Property Length -Maximum).Maximum
    foreach ($name in $Names) {
        $value = if ($null -ne $Object -and $Object.ContainsKey($name)) { $Object[$name] } else { $null }
        $text = if ($null -eq $value) { 'null' }
        # ConvertFrom-Json turns ISO timestamps into DateTime; show them as the service sent them, in UTC.
        elseif ($value -is [datetime]) { $value.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.FFFFFFFZ') }
        else { [string]$value }
        Write-Host ("      {0} : {1}" -f $name.PadRight($width), $text)
    }
}

function Write-DemoTable {
    <#
    .SYNOPSIS
        Prints rows (hashtables) as an aligned table of the named columns; null is shown as null.
    #>
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Rows,
        [Parameter(Mandatory)][string[]]$Columns
    )

    # @( ) keeps a single row an array of rows rather than unwrapping it into its cells.
    $cells = @(foreach ($row in $Rows) {
            , @(foreach ($column in $Columns) { if ($null -eq $row[$column]) { 'null' } else { [string]$row[$column] } })
        })
    $widths = for ($i = 0; $i -lt $Columns.Count; $i++) {
        (@($Columns[$i].Length) + @($cells | ForEach-Object { $_[$i].Length }) | Measure-Object -Maximum).Maximum
    }
    $format = '      ' + ((0..($Columns.Count - 1) | ForEach-Object { "{$_,-$($widths[$_])}" }) -join '  ')
    Write-Host ($format -f $Columns).TrimEnd() -ForegroundColor DarkCyan
    foreach ($cell in $cells) { Write-Host ($format -f $cell).TrimEnd() }
    if (@($Rows).Count -eq 0) { Write-Host '      (no rows)' }
}

function Complete-Demo {
    <#
    .SYNOPSIS
        Prints the closing PASS line with the number of checks. A failed check has already stopped the demo.
    #>
    Write-Host ''
    Write-Host "RESULT: PASS ($($script:PassCount) checks)" -ForegroundColor Green
    Write-Host ''
}

# ---------------------------------------------------------------------------------------------
# Assertions
# ---------------------------------------------------------------------------------------------

function Assert-Demo {
    <#
    .SYNOPSIS
        Prints PASS or FAIL for one expectation. A failure stops the demo with an actionable message.
    #>
    param(
        [Parameter(Mandatory)][bool]$Condition,
        [Parameter(Mandatory)][string]$Message,
        [string]$Hint = ''
    )

    if ($Condition) {
        $script:PassCount++
        Write-Host "  PASS  $Message" -ForegroundColor Green
        return
    }

    Write-Host "  FAIL  $Message" -ForegroundColor Red
    if ($Hint) { Write-Host "        $Hint" -ForegroundColor Red }
    throw "Demo check failed: $Message"
}

function Assert-DemoStatus {
    <#
    .SYNOPSIS
        Asserts an HTTP status. On a mismatch the hint carries the problem document's own text.
    #>
    param(
        [Parameter(Mandatory)]$Response,
        [Parameter(Mandatory)][int]$Expected,
        [Parameter(Mandatory)][string]$What,
        [string]$Hint = ''
    )

    $actual = "Got HTTP $($Response.Status)$(Get-DemoProblemText -Response $Response)."
    Assert-Demo -Condition ($Response.Status -eq $Expected) -Message "$What -> HTTP $Expected" -Hint "$actual $Hint".Trim()
}

function Get-DemoProblemText {
    <#
    .SYNOPSIS
        The title, detail and validation messages of a problem response, for display.
    #>
    param([Parameter(Mandatory)]$Response)

    $body = $Response.Body
    if ($body -isnot [hashtable]) { return '' }

    $parts = @()
    foreach ($name in 'title', 'detail') {
        if ($body.ContainsKey($name) -and $body[$name]) { $parts += [string]$body[$name] }
    }
    if ($body.ContainsKey('validationErrors') -and $body.validationErrors -is [hashtable]) {
        foreach ($field in $body.validationErrors.Keys) {
            $parts += "$($field): $(@($body.validationErrors[$field]) -join ' ')"
        }
    }
    if ($parts.Count -eq 0) { return '' }
    return " ($($parts -join ' | '))"
}

# ---------------------------------------------------------------------------------------------
# HTTP
# ---------------------------------------------------------------------------------------------

function Invoke-DemoRequest {
    <#
    .SYNOPSIS
        Sends one request and returns its status, headers and parsed JSON body. Never throws for an
        HTTP status, so a demo can assert 4xx responses; throws only when the service is unreachable.
    #>
    param(
        [ValidateSet('GET', 'POST', 'PUT', 'DELETE')][string]$Method = 'GET',
        [Parameter(Mandatory)][string]$Uri,
        [string]$Token = '',
        [AllowNull()]$Body = $null,
        [hashtable]$Headers = @{},
        [switch]$Quiet
    )

    $requestHeaders = @{}
    foreach ($key in $Headers.Keys) { $requestHeaders[$key] = $Headers[$key] }
    if ($Token) { $requestHeaders['Authorization'] = "Bearer $Token" }

    $parameters = @{
        Method             = $Method
        Uri                = $Uri
        Headers            = $requestHeaders
        SkipHttpErrorCheck = $true
        MaximumRedirection = 0
        TimeoutSec         = 100
    }
    if ($null -ne $Body) {
        $parameters.Body = if ($Body -is [string]) { $Body } else { ConvertTo-Json -InputObject $Body -Depth 10 }
        $parameters.ContentType = 'application/json'
    }

    try {
        $response = Invoke-WebRequest @parameters
    }
    catch {
        $origin = ([uri]$Uri).GetLeftPart([System.UriPartial]::Authority)
        throw "Could not reach $origin ($($_.Exception.GetType().Name)). Is the local stack running? See README.md, 'Prepare the environment'."
    }

    # Continuation cursors are opaque and are kept out of the console, as DMS keeps them out of its logs.
    $shownPath = ([uri]$Uri).PathAndQuery -replace '(cursor=)[^&]+', '$1<opaque>'
    if (-not $Quiet) {
        Write-Host ("  {0} {1} -> {2}" -f $Method, $shownPath, [int]$response.StatusCode) -ForegroundColor White
    }

    $text = if ($response.Content -is [byte[]]) { [System.Text.Encoding]::UTF8.GetString($response.Content) } else { [string]$response.Content }
    $parsed = $null
    if (-not [string]::IsNullOrWhiteSpace($text)) {
        # -NoEnumerate keeps a one-item JSON array an array. Integers stay 64-bit.
        try { $parsed = ConvertFrom-Json -InputObject $text -AsHashtable -NoEnumerate } catch { $parsed = $null }
    }

    return [pscustomobject]@{
        Status  = [int]$response.StatusCode
        Headers = $response.Headers
        Body    = $parsed
    }
}

function Get-DemoHeader {
    <#
    .SYNOPSIS
        Returns one response header as a string, or the empty string when it is absent.
    #>
    param(
        [Parameter(Mandatory)]$Response,
        [Parameter(Mandatory)][string]$Name
    )

    if (-not $Response.Headers.ContainsKey($Name)) { return '' }
    return [string](@($Response.Headers[$Name]) | Select-Object -First 1)
}

function Resolve-DemoUrl {
    <#
    .SYNOPSIS
        Resolves a Location value, which may be absolute or relative to the service's origin.
    #>
    param(
        [Parameter(Mandatory)][string]$BaseUrl,
        [Parameter(Mandatory)][string]$Location
    )

    return [uri]::new([uri]$BaseUrl, $Location).AbsoluteUri
}

# ---------------------------------------------------------------------------------------------
# Tokens
# ---------------------------------------------------------------------------------------------

function Get-CmsAccessToken {
    <#
    .SYNOPSIS
        A Configuration Service administrator token (client credentials, edfi_admin_api/full_access),
        cached until shortly before it expires. The token is never printed.
    #>
    param([Parameter(Mandatory)][hashtable]$Config)

    if ($script:CmsToken -and [datetimeoffset]::UtcNow -lt $script:CmsTokenExpiresAt) {
        return $script:CmsToken
    }

    try {
        $response = Invoke-WebRequest -Method Post -Uri "$($Config.cmsBaseUrl)/connect/token" -SkipHttpErrorCheck -TimeoutSec 60 -Body @{
            client_id     = $Config.cmsAdminClientId
            client_secret = $Config.cmsAdminClientSecret
            grant_type    = 'client_credentials'
            scope         = 'edfi_admin_api/full_access'
        }
    }
    catch {
        throw "Could not reach the Configuration Service at $($Config.cmsBaseUrl) ($($_.Exception.GetType().Name)). Is the local stack running?"
    }
    if ($response.StatusCode -ne 200) {
        throw "The Configuration Service refused the administrator client '$($Config.cmsAdminClientId)' (HTTP $([int]$response.StatusCode)). Check cmsAdminClientId and the secret in demo-config.json."
    }

    $token = [string]$response.Content | ConvertFrom-Json
    $script:CmsToken = [string]$token.access_token
    $script:CmsTokenExpiresAt = [datetimeoffset]::UtcNow.AddSeconds([int]$token.expires_in - 60)
    return $script:CmsToken
}

function Get-DmsAccessToken {
    <#
    .SYNOPSIS
        An Ed-Fi API token for a client key and secret, from the token URL Discovery advertises
        (HTTP Basic, grant_type=client_credentials). Retries briefly, because a client created a
        moment ago is not always usable on the first request. The token is never printed.
    #>
    param(
        [Parameter(Mandatory)][string]$TokenUrl,
        [Parameter(Mandatory)][string]$ClientId,
        [Parameter(Mandatory)][string]$ClientSecret,
        [int]$TimeoutSeconds = 30
    )

    # RFC 6749 section 2.3.1: each value is form-encoded before it is joined and base64-encoded.
    $pair = "$([uri]::EscapeDataString($ClientId)):$([uri]::EscapeDataString($ClientSecret))"
    $basic = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($pair))
    $deadline = [datetimeoffset]::UtcNow.AddSeconds($TimeoutSeconds)

    while ($true) {
        $response = Invoke-WebRequest -Method Post -Uri $TokenUrl -SkipHttpErrorCheck -TimeoutSec 60 `
            -Headers @{ Authorization = "Basic $basic" } -Body @{ grant_type = 'client_credentials' }
        if ($response.StatusCode -eq 200) {
            return [string]([string]$response.Content | ConvertFrom-Json).access_token
        }
        if ([datetimeoffset]::UtcNow -ge $deadline) {
            throw "The token endpoint $TokenUrl kept answering HTTP $([int]$response.StatusCode) for the new client after $TimeoutSeconds s."
        }
        Start-Sleep -Seconds 1
    }
}

function New-DemoApiClient {
    <#
    .SYNOPSIS
        Creates a short-lived API client under an existing application and returns its id, key and
        secret. The key and secret stay in memory: they are never printed or written to disk. Its id
        and name are recorded in the demo state so 99-Cleanup.ps1 can remove a client a failed run left.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Demo helper; the demos have no -WhatIf mode.')]
    param(
        [Parameter(Mandatory)][hashtable]$Config,
        [Parameter(Mandatory)][hashtable]$State,
        [Parameter(Mandatory)][long]$ApplicationId,
        [Parameter(Mandatory)][string]$Name,
        [long[]]$DataStoreIds = @()
    )

    # A unique name is what lets a later run prove that a recorded id still means this client.
    $uniqueName = "$Name $([guid]::NewGuid().ToString('N').Substring(0, 8))"
    $response = Invoke-DemoRequest -Method POST -Uri "$($Config.cmsBaseUrl)/v3/apiClients" -Token (Get-CmsAccessToken -Config $Config) `
        -Body @{ applicationId = $ApplicationId; name = $uniqueName; isApproved = $true; dataStoreIds = $DataStoreIds }
    if ($response.Status -ne 201) {
        throw "Creating an API client under application $ApplicationId answered HTTP $($response.Status)$(Get-DemoProblemText -Response $response). Run Prepare-DemoEnvironment.ps1 if the application no longer exists."
    }

    $State.apiClients = @($State.apiClients) + @{ id = $response.Body.id; name = $uniqueName }
    Save-DemoState -State $State
    return @{ Id = $response.Body.id; Key = [string]$response.Body.key; Secret = [string]$response.Body.secret }
}

function Remove-DemoTrackedResource {
    <#
    .SYNOPSIS
        Deletes one API client or application the state records, and returns what happened:
        'Deleted', 'Absent' (already gone), or 'Failed: <reason>'.

    .DESCRIPTION
        The record is dropped from the state only for Deleted and Absent, so a failure can be retried.
        Before deleting, the resource is read back and must still carry the recorded name; an id that
        now names something else is a stale-state error, and nothing is deleted.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Demo helper; the demos have no -WhatIf mode.')]
    param(
        [Parameter(Mandatory)][hashtable]$Config,
        [Parameter(Mandatory)][hashtable]$State,
        [Parameter(Mandatory)][ValidateSet('apiClients', 'applications')][string]$Kind,
        [Parameter(Mandatory)][hashtable]$Record
    )

    $url = "$($Config.cmsBaseUrl)/v3/$Kind/$($Record.id)"
    $nameMember = if ($Kind -eq 'applications') { 'applicationName' } else { 'name' }
    $token = Get-CmsAccessToken -Config $Config

    $current = Invoke-DemoRequest -Uri $url -Token $token -Quiet
    if ($current.Status -eq 200 -and ($current.Body.id -ne $Record.id -or $current.Body[$nameMember] -cne $Record.name)) {
        throw (Get-DemoStaleStateMessage -Finding "/v3/$Kind/$($Record.id) is not the resource this demo recorded ('$($Record.name)').")
    }

    $outcome = switch ($current.Status) {
        404 { 'Absent' }
        200 {
            $deleted = Invoke-DemoRequest -Method DELETE -Uri $url -Token $token
            switch ($deleted.Status) {
                204 { 'Deleted' }
                404 { 'Absent' }
                default { "Failed: DELETE answered HTTP $($deleted.Status)$(Get-DemoProblemText -Response $deleted)" }
            }
        }
        default { "Failed: GET answered HTTP $($current.Status)$(Get-DemoProblemText -Response $current)" }
    }

    if ($outcome -in 'Deleted', 'Absent') {
        $State[$Kind] = @($State[$Kind] | Where-Object { $_.id -ne $Record.id })
        Save-DemoState -State $State
    }
    return $outcome
}

function Remove-DemoApiClient {
    <#
    .SYNOPSIS
        Deletes a short-lived API client a demo created. If the delete is not confirmed, the client
        stays recorded and a warning says so; 99-Cleanup.ps1 retries it.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Demo helper; the demos have no -WhatIf mode.')]
    param(
        [Parameter(Mandatory)][hashtable]$Config,
        [Parameter(Mandatory)][hashtable]$State,
        [Parameter(Mandatory)][long]$Id
    )

    $record = @($State.apiClients | Where-Object { $_.id -eq $Id })[0]
    if ($null -eq $record) { return }
    $outcome = Remove-DemoTrackedResource -Config $Config -State $State -Kind apiClients -Record $record
    if ($outcome -notin 'Deleted', 'Absent') {
        Write-Host "  WARN  Temporary API client $Id was not removed ($outcome). It stays recorded; 99-Cleanup.ps1 will retry." -ForegroundColor Yellow
    }
}

# ---------------------------------------------------------------------------------------------
# Bounded polling
# ---------------------------------------------------------------------------------------------

function Wait-DemoJob {
    <#
    .SYNOPSIS
        Polls GET /v3/jobs/{jobId} until the job is Completed or Error, printing each status change.
        Returns the final job with the statuses observed. Intermediate statuses may be skipped by a
        fast job; nothing here requires seeing them.
    #>
    param(
        [Parameter(Mandatory)][hashtable]$Config,
        [Parameter(Mandatory)][string]$JobId,
        [int]$TimeoutSeconds = 0
    )

    if ($TimeoutSeconds -le 0) { $TimeoutSeconds = [int]$Config.jobTimeoutSeconds }
    $deadline = [datetimeoffset]::UtcNow.AddSeconds($TimeoutSeconds)
    $observed = [System.Collections.Generic.List[string]]::new()
    $status = '(none)'

    while ($true) {
        $response = Invoke-DemoRequest -Uri "$($Config.cmsBaseUrl)/v3/jobs/$JobId" -Token (Get-CmsAccessToken -Config $Config) -Quiet
        if ($response.Status -ne 200) {
            throw "GET /v3/jobs/$JobId answered HTTP $($response.Status)$(Get-DemoProblemText -Response $response) while polling."
        }

        $status = [string]$response.Body.status
        if ($observed.Count -eq 0 -or $observed[$observed.Count - 1] -ne $status) {
            $observed.Add($status)
            Write-Host ("  job {0} : {1}" -f $JobId, $status)
        }
        if ($status -in 'Completed', 'Error') {
            $response.Body.observedStatuses = $observed.ToArray()
            return $response.Body
        }
        if ([datetimeoffset]::UtcNow -ge $deadline) {
            throw "Job $JobId was still '$status' after $TimeoutSeconds s. Workers must be on (JobSettings:WorkerEnabled=true); look for JobClaimed / JobRetryScheduled in 'docker logs ed-fi-api-config-service'. Raise jobTimeoutSeconds in demo-config.json for a slow machine."
        }
        Start-Sleep -Seconds ([int]$Config.pollIntervalSeconds)
    }
}

function Wait-DemoCondition {
    <#
    .SYNOPSIS
        Runs a check until it returns something truthy, or fails after the timeout with the supplied
        explanation of what to look at.
    #>
    param(
        [Parameter(Mandatory)][string]$Description,
        [Parameter(Mandatory)][scriptblock]$Check,
        [Parameter(Mandatory)][int]$TimeoutSeconds,
        [int]$IntervalSeconds = 2,
        [string]$FailureHint = ''
    )

    $deadline = [datetimeoffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($true) {
        $result = & $Check
        if ($result) { return $result }
        if ([datetimeoffset]::UtcNow -ge $deadline) {
            throw "Timed out after $TimeoutSeconds s waiting for: $Description. $FailureHint".Trim()
        }
        Start-Sleep -Seconds $IntervalSeconds
    }
}

Export-ModuleMember -Function Get-DemoConfig, Get-DemoState, Save-DemoState, Test-DemoStateFile, Get-DemoStaleStateMessage,
    Assert-DemoEnvironment, Get-DemoManagedStore, Remove-DemoTrackedResource, Start-Demo,
    Write-DemoStep, Write-DemoNote, Write-DemoRecord, Write-DemoTable, Complete-Demo, Assert-Demo, Assert-DemoStatus,
    Get-DemoProblemText, Invoke-DemoRequest, Get-DemoHeader, Resolve-DemoUrl, Get-CmsAccessToken,
    Get-DmsAccessToken, New-DemoApiClient, Remove-DemoApiClient, Wait-DemoJob, Wait-DemoCondition
