# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

# Run from the checkout that produced the Release publish, before the first smoke test.
param(
    [Parameter(Mandatory)][string] $PublishDirectory,
    [Parameter(Mandatory)][string] $CmsPackage,
    [Parameter(Mandatory)][string] $SchemaToolsPackage
)
$ErrorActionPreference = 'Stop'
$publish = (Resolve-Path $PublishDirectory).Path
$cli = Join-Path $PSScriptRoot '../../EdFi.DmsConfigurationService.Upgrade811' -Resolve
function Get-Digest([IO.Stream] $stream) {
    try { [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}
function Get-FileDigest($path) { Get-Digest ([IO.File]::OpenRead($path)) }
function Read-ReleaseAssembly($entry) {
    $resource = $entry.Open()
    $buffer = [IO.MemoryStream]::new()
    try { $resource.CopyTo($buffer); [Reflection.Assembly]::Load($buffer.ToArray()) }
    finally { $resource.Dispose(); $buffer.Dispose() }
}

$release = Get-Content "$cli/ReleaseData/Cms/inventory.json" -Raw | ConvertFrom-Json -AsHashtable
if ((Get-FileDigest (Resolve-Path $CmsPackage)) -cne $release.builds.target.packageSha256) {
    throw 'The CMS package differs from the selected release.'
}

$providers = [ordered]@{}
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $CmsPackage))
try {
    $dependencies = 'EdFi.DmsConfigurationService.Backend.dll', 'EdFi.DmsConfigurationService.DataModel.dll',
                    'dbup-core.dll', 'dbup-postgresql.dll', 'dbup-sqlserver.dll'
    foreach ($dependency in $dependencies) {
        if ((Get-FileDigest "$publish/$dependency") -cne (Get-Digest $archive.GetEntry($dependency).Open())) {
            throw "Published $dependency differs from the CMS release."
        }
    }
    foreach ($provider in $release.providers.Keys) {
        $pin = $release.providers[$provider]
        $name = "EdFi.DmsConfigurationService.Backend.$provider.dll"
        $file = Join-Path $publish $name
        $digest = Get-FileDigest $file
        if ($digest -cne $pin.target.sha256 -or (Get-Digest $archive.GetEntry($name).Open()) -cne $digest) {
            throw "Wrong release DLL for $provider"
        }

        $assembly = [Reflection.Assembly]::LoadFile($file)
        if ($assembly.FullName -cne $pin.target.assembly) { throw "Wrong release identity for $provider" }
        $expected = $pin.baselineScripts + $pin.additionalScripts
        $names = @($assembly.GetManifestResourceNames() | Where-Object {
            $provider -eq 'Postgresql' -or ($_.Contains('.Deploy.Scripts.') -and $_.EndsWith('.sql', [StringComparison]::OrdinalIgnoreCase))
        })
        if ($names.Count -ne $expected.Count) { throw "Unexpected number of deployable resources in $name" }
        foreach ($script in $names) {
            if ($expected.Keys -cnotcontains $script -or (Get-Digest $assembly.GetManifestResourceStream($script)) -cne $expected[$script]) {
                throw "Unexpected deployable resource or SQL content in $name [$script]"
            }
        }
        $providers[$provider] = [ordered]@{ assembly = $assembly.FullName; sha256 = $digest
            releaseAssembly = $pin.target.assembly; releaseSha256 = $pin.target.sha256; scripts = $expected }
    }
} finally { $archive.Dispose() }

$tool = [Reflection.Assembly]::LoadFile("$publish/EdFi.DmsConfigurationService.Upgrade811.dll")
$embedded = [ordered]@{ 'Upgrade811.DmsReleaseInventory.json' = 'ReleaseData/Dms/inventory.json' }
$approved = Get-Content "$cli/ReleaseData/Dms/inventory.json" -Raw | ConvertFrom-Json -AsHashtable
$dms = Get-Content "$cli/ReleaseData/Dms/references.json" -Raw | ConvertFrom-Json -AsHashtable
$cacheProbe = $tool.GetManifestResourceStream('MssqlDocumentCacheCatalog.sql')
if ($null -eq $cacheProbe -or (Get-Digest $cacheProbe) -cne $dms.mssqlDocumentCacheCatalog.sha256) {
    throw 'The embedded SQL Server cache catalog query differs from the reviewed pilot revision.'
}
if ((Get-FileDigest (Resolve-Path $SchemaToolsPackage)) -cne $dms.builds.target.schemaToolsPackageSha256) {
    throw 'The SchemaTools package differs from the selected release.'
}
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $SchemaToolsPackage))
try {
    $cdc = Read-ReleaseAssembly ($archive.GetEntry('tools/net10.0/any/EdFi.DataManagementService.Backend.Cdc.dll'))
    $manifest = 'EdFi.DataManagementService.Backend.Cdc.CdcQualifiedWorkerImage.json'
    if ((Get-Digest $cdc.GetManifestResourceStream($manifest)) -cne $dms.cdcWorkerManifest.sha256) {
        throw 'Unexpected CDC worker manifest.'
    }
    $reader = [IO.StreamReader]::new($cdc.GetManifestResourceStream($manifest))
    try { $worker = $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable } finally { $reader.Dispose() }
    if ($worker.image -cne $approved.cdcWorker.image -or
        $worker.mssqlNativeDocumentCache -ne $approved.cdcWorker.mssqlNativeDocumentCache) {
        throw 'The selected CDC worker or its native cache capability differs from the pilot inventory.'
    }
} finally { $archive.Dispose() }
foreach ($set in $approved.schemaSets.Keys) {
    foreach ($dialect in 'pgsql','mssql') {
        $embedded["Upgrade811.Indexes.$set.$dialect.json"] = "ReleaseData/Dms/Indexes/$set.$dialect.json"
    }
}
foreach ($name in $embedded.Keys) {
    $path = $embedded[$name]
    $digest = Get-FileDigest "$cli/$path"
    if ((Get-Digest $tool.GetManifestResourceStream($name)) -cne $digest -or (Get-FileDigest "$publish/$path") -cne $digest) {
        throw "Published inventory differs from $path"
    }
}
foreach ($file in @(Get-ChildItem "$cli/ReleaseData" -Recurse -File) + (Get-Item "$cli/settings.example.json")) {
    $relative = [IO.Path]::GetRelativePath($cli, $file.FullName)
    if ((Get-FileDigest "$publish/$relative") -cne (Get-FileDigest $file.FullName)) { throw "Wrong packaged $relative" }
}
if ((Get-FileDigest "$publish/UPGRADE-8.1.1.md") -cne (Get-FileDigest (Resolve-Path 'docs/UPGRADE-8.1.1.md'))) {
    throw 'Wrong packaged operator runbook.'
}
$assemblies = [ordered]@{}
foreach ($file in Get-ChildItem $publish -Recurse -File -Filter '*.dll' | Sort-Object FullName) {
    $relative = [IO.Path]::GetRelativePath($publish, $file.FullName).Replace('\', '/')
    $assemblies[$relative] = Get-FileDigest $file.FullName
}
[ordered]@{
    assemblies = $assemblies
    utility = $tool.FullName
    utilitySha256 = Get-FileDigest $tool.Location
    dmsBuild = $dms.builds.target
    apiSchemaPackageVersion = $dms.apiSchemaPackageVersion
    cdcWorker = $approved.cdcWorker
    cmsPackage = $release.builds.target
    providers = $providers
} | ConvertTo-Json -Depth 8 | Set-Content "$publish/package-inventory.json"
