# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
.SYNOPSIS
    DMS-1440 demo: the authenticated education organization projection served by the Ed-Fi API.

.DESCRIPTION
    Reads the projection the way the Configuration Service's reader does, against the populated
    Sample store: finds the endpoint in Discovery, authenticates with a dedicated service credential,
    and follows opaque cursors page by page. Also shows two requests the endpoint refuses.

    The dedicated credential is a short-lived API client created under the reader application for
    this run and deleted at the end. Its key and secret are never printed or stored.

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
$sample = Get-DemoManagedStore -State $state -Template Sample
$dataStoreId = $sample.dataStoreId
$pageSize = [int]$config.projectionPageSize
$temporaryClients = @()

Start-Demo -Title 'DMS-1440 - Education organization projection (Ed-Fi API) and its HTTP reader' -Pause:$Pause
Write-DemoNote 'The Configuration Service owns management and orchestration. The Ed-Fi API (DMS) owns reading domain data.'
Write-DemoNote 'So the Configuration Service never queries a data store''s tables: it asks the Ed-Fi API over HTTP, like any other client.'

try {
    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'Discovery advertises the endpoint and its contract version: GET {Ed-Fi API}/'
    $discovery = Invoke-DemoRequest -Uri "$($config.dmsBaseUrl)/"
    Assert-DemoStatus -Response $discovery -Expected 200 -What 'Discovery'
    $versions = @($discovery.Body.educationOrganizationProjection.contractVersions)
    Write-Host "      urls.educationOrganizationProjection : $($discovery.Body.urls.educationOrganizationProjection)"
    Write-Host "      urls.oauth                           : $($discovery.Body.urls.oauth)"
    Write-Host "      contractVersions                     : $($versions -join ', ')"
    Assert-Demo -Condition ($versions -contains 'educationOrganizationProjection.v1') -Message 'Discovery lists educationOrganizationProjection.v1'

    # Discovery leaves a {name} placeholder for each route qualifier the request did not supply
    # (for example {schoolYear}). A reader fills each one from the data store's context of that name.
    $ordinary = Invoke-DemoRequest -Uri "$cms/v3/dataStores/$dataStoreId" -Token $token -Quiet
    $endpoint = [string]$discovery.Body.urls.educationOrganizationProjection
    $tokenUrl = [string]$discovery.Body.urls.oauth
    foreach ($context in @($ordinary.Body.dataStoreContexts)) {
        $endpoint = $endpoint.Replace("{$($context.contextKey)}", [string]$context.contextValue)
        $tokenUrl = $tokenUrl.Replace("{$($context.contextKey)}", [string]$context.contextValue)
    }
    Assert-Demo -Condition (-not "$endpoint$tokenUrl".Contains('{')) -Message "The endpoint for data store $dataStoreId has no unresolved route qualifier" `
        -Hint "Unresolved: $endpoint. The data store needs a context for each placeholder."
    Write-DemoNote 'The script never builds this path itself; a deployment with a tenant or route qualifiers advertises a different one.'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'Without a token the endpoint refuses the request'
    $anonymous = Invoke-DemoRequest -Uri "$endpoint`?dataStoreId=$dataStoreId"
    Assert-DemoStatus -Response $anonymous -Expected 401 -What 'Anonymous projection request'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'Authenticate with a dedicated service credential'
    $readerClient = New-DemoApiClient -Config $config -State $state -ApplicationId $state.readerApplication.id -Name 'Demo projection reader'
    $temporaryClients += $readerClient.Id
    $readerToken = Get-DmsAccessToken -TokenUrl $tokenUrl -ClientId $readerClient.Key -ClientSecret $readerClient.Secret
    Assert-Demo -Condition ($readerToken.Length -gt 0) -Message 'Token issued by the URL Discovery advertises (client credentials; value not shown)'
    Write-DemoNote 'Its claim set grants one thing: Read on the educationOrganizationProjection service claim. No shipped claim set grants it.'
    Write-DemoNote 'The client has no data store assignments and cannot use the resource API. The Configuration Service reads with such a credential.'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep "Read data store $dataStoreId in pages of $pageSize, following nextCursor until it is null"
    $items = @()
    $cursor = $null
    $page = 0
    do {
        $page++
        $query = "dataStoreId=$dataStoreId&limit=$pageSize" + $(if ($cursor) { "&cursor=$([uri]::EscapeDataString($cursor))" })
        $response = Invoke-DemoRequest -Uri "$endpoint`?$query" -Token $readerToken
        Assert-DemoStatus -Response $response -Expected 200 -What "Page $page"
        Write-DemoTable -Rows $response.Body.items -Columns 'educationOrganizationId', 'nameOfInstitution', 'discriminator', 'parentId'

        $cursor = $response.Body.nextCursor
        $shownCursor = if ($cursor) { "opaque, $($cursor.Length) characters" } else { 'null (end of the set)' }
        Write-Host "      nextCursor: $shownCursor"
        if ($cursor) {
            Assert-Demo -Condition (@($response.Body.items).Count -eq $pageSize) -Message "A page with a nextCursor is full ($pageSize items)"
        }
        $items += @($response.Body.items)
    } while ($cursor -and $page -lt 100)

    Assert-Demo -Condition ($response.Body.contractVersion -eq 'educationOrganizationProjection.v1' -and $response.Body.dataStoreId -eq $dataStoreId) `
        -Message 'Each page echoes the contract version and the data store ID'
    Assert-Demo -Condition ((Get-DemoHeader -Response $response -Name 'Cache-Control') -eq 'no-store') -Message 'Responses carry Cache-Control: no-store'
    Assert-Demo -Condition ($items.Count -gt $pageSize) -Message "The read took $page requests for $($items.Count) education organizations" `
        -Hint 'The store holds too few education organizations to show paging; lower projectionPageSize in demo-config.json.'

    $ids = @($items | ForEach-Object { $_.educationOrganizationId })
    $ascending = $true
    for ($i = 1; $i -lt $ids.Count; $i++) { if ($ids[$i] -le $ids[$i - 1]) { $ascending = $false } }
    Assert-Demo -Condition $ascending -Message 'Items are strictly ascending by educationOrganizationId across pages'
    Assert-Demo -Condition (@($ids | Where-Object { $_ -isnot [long] }).Count -eq 0) -Message 'Identifiers are handled as 64-bit integers'
    Write-DemoNote 'A cursor is opaque: returned verbatim, bound to this data store and contract version, and it expires. DMS keeps no state for a read.'
    Write-DemoNote 'If the set changes mid-read, DMS answers 409 projection-changed and the reader restarts, so a read is all of one set or nothing.'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'What was projected'
    $byType = $items | Group-Object { $_.discriminator } | ForEach-Object { @{ discriminator = $_.Name; count = $_.Count } }
    Write-DemoTable -Rows @($byType) -Columns 'discriminator', 'count'
    $unknownParents = @($items | Where-Object { $null -ne $_.parentId -and $ids -notcontains $_.parentId })
    Assert-Demo -Condition ($unknownParents.Count -eq 0) -Message 'Every parentId names another organization in the same set'
    Write-DemoNote 'Exactly four core types are projected: State Education Agency, Education Service Center, Local Education Agency, School.'
    Write-DemoNote 'parentId is the direct parent: a School''s LEA; an LEA''s parent LEA, else its ESC, else its SEA; an ESC''s SEA; an SEA has none.'

    # -----------------------------------------------------------------------------------------
    Write-DemoStep 'A valid Ed-Fi API client without the projection claim is refused'
    $ordinaryClient = New-DemoApiClient -Config $config -State $state -ApplicationId $sample.dataApplicationId -Name 'Demo ordinary client' -DataStoreIds @($dataStoreId)
    $temporaryClients += $ordinaryClient.Id
    $ordinaryToken = Get-DmsAccessToken -TokenUrl $tokenUrl -ClientId $ordinaryClient.Key -ClientSecret $ordinaryClient.Secret
    $forbidden = Invoke-DemoRequest -Uri "$endpoint`?dataStoreId=$dataStoreId" -Token $ordinaryToken
    Assert-DemoStatus -Response $forbidden -Expected 403 -What 'Projection request from an ordinary application client'
    Write-DemoNote 'This client is assigned to the very data store it asked about. Assignment is not enough: the service claim is what authorizes the read.'
}
finally {
    foreach ($id in $temporaryClients) { Remove-DemoApiClient -Config $config -State $state -Id $id }
}

Complete-Demo
