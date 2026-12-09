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
$commit = $release.builds.target.commit
if ((Get-FileDigest (Resolve-Path $CmsPackage)) -cne $release.builds.target.packageSha256) {
    throw 'The CMS package differs from the selected release.'
}

# Each deployer project and its packages are pinned to the release tree. The reviewed
# SQL Server deployer differs by a line wrap. Its catalog probe is excluded from DbUp.
$backend = 'src/config/backend'
$paths = @('src/Directory.Packages.props', 'src/config/Directory.Build.props', 'src/config/Directory.Build.targets',
           "$backend/EdFi.DmsConfigurationService.Backend/Deploy")
foreach ($provider in $release.providers.Keys) {
    $name = "EdFi.DmsConfigurationService.Backend.$provider"
    $paths += "$backend/$name/$name.csproj", "$backend/$name/packages.lock.json", "$backend/$name/Deploy"
}
$changed = @(git diff --name-only $commit -- @paths)
if ($LASTEXITCODE) { throw 'Unable to verify the CMS release source.' }
$untracked = @(git ls-files --others --exclude-standard -- @paths)
if ($LASTEXITCODE -or $untracked.Count) { throw 'Unable to establish a tracked CMS deployer source tree.' }
foreach ($path in $changed) {
    if ($path -cne "$backend/EdFi.DmsConfigurationService.Backend.Mssql/Deploy/DatabaseDeploy.cs" -or
        (Get-FileDigest (Resolve-Path $path)) -cne 'fd5cfa24dd5a49f7b8e22ce298ac2d336597bc7214de87ee1192a2fe84e68b6f') {
        throw "Unreviewed change to pinned CMS build input $path"
    }
}

$providers = [ordered]@{}
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $CmsPackage))
try {
    foreach ($provider in $release.providers.Keys) {
        $pin = $release.providers[$provider]
        $name = "EdFi.DmsConfigurationService.Backend.$provider"
        $packageEntry = $archive.GetEntry("$name.dll")
        if ((Get-Digest $packageEntry.Open()) -cne $pin.target.sha256) { throw "Wrong release DLL for $provider" }
        $reference = Read-ReleaseAssembly $packageEntry
        if ($reference.FullName -cne $pin.target.assembly) { throw "Wrong release identity for $provider" }

        $file = Join-Path $publish "$name.dll"
        $assembly = [Reflection.Assembly]::LoadFile($file)
        if ($assembly.GetName().Name -cne $name) { throw "Unexpected provider in $file" }
        $expected = $pin.baselineScripts + $pin.additionalScripts
        foreach ($binary in @($reference, $assembly)) {
            $names = @($binary.GetManifestResourceNames() | Where-Object {
                $provider -eq 'Postgresql' -or ($_.Contains('.Deploy.Scripts.') -and $_.EndsWith('.sql', [StringComparison]::OrdinalIgnoreCase))
            })
            if ($names.Count -ne $expected.Count) { throw "Unexpected number of deployable resources in $($binary.FullName)" }
            foreach ($script in $names) {
                if ($expected.Keys -cnotcontains $script -or (Get-Digest $binary.GetManifestResourceStream($script)) -cne $expected[$script]) {
                    throw "Unexpected deployable resource or SQL content in $($binary.FullName) [$script]"
                }
            }
        }
        $providers[$provider] = [ordered]@{ assembly = $assembly.FullName; sha256 = Get-FileDigest $file
            releaseAssembly = $reference.FullName; releaseSha256 = $pin.target.sha256; scripts = $expected }
    }
} finally { $archive.Dispose() }

$tool = [Reflection.Assembly]::LoadFile("$publish/EdFi.DmsConfigurationService.Upgrade811.dll")
$embedded = [ordered]@{ 'Upgrade811.DmsReleaseInventory.json' = 'ReleaseData/Dms/inventory.json' }
$approved = Get-Content "$cli/ReleaseData/Dms/inventory.json" -Raw | ConvertFrom-Json -AsHashtable
$dms = Get-Content "$cli/ReleaseData/Dms/references.json" -Raw | ConvertFrom-Json -AsHashtable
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
