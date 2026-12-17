# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidGlobalVars', '', Justification = 'The HTTP feed mock body executes in the mocked module''s session state, where test-scope locals are invisible; global variables are the documented crossing mechanism and are removed in AfterAll.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseSingularNouns', '', Justification = 'Test helpers intentionally mirror production plural-noun contracts (environment value sets).')]
param()

BeforeAll {
    $script:dockerComposeDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
    $script:restoreModule = Import-Module (Join-Path $script:dockerComposeDir "bootstrap-restore.psm1") -Force -PassThru
    Import-Module (Join-Path $script:dockerComposeDir "../DatabaseTemplates/Template-RestoreCore.psm1") -Force

    function script:New-TestWorkspace {
        $path = Join-Path $TestDrive ([Guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $path -Force | Out-Null
        return $path
    }

    function script:New-TestEnvironmentValues {
        param (
            [string]$PackageId = "EdFi.Api.Populated.Template.PostgreSql.5.2.0",
            [string]$NugetVersion = "1.0.123",
            [string]$FeedUrl = ""
        )

        $values = @{ DATABASE_TEMPLATE_PACKAGE = $PackageId }
        if (-not [string]::IsNullOrWhiteSpace($NugetVersion)) {
            $values["DATABASE_TEMPLATE_NUGET_VERSION"] = $NugetVersion
        }
        if (-not [string]::IsNullOrWhiteSpace($FeedUrl)) {
            $values["DATABASE_TEMPLATE_FEED_URL"] = $FeedUrl
        }
        return $values
    }

    function script:New-RestoreTestPackage {
        # Builds a structurally real, unsigned template package: nuspec + restore manifest +
        # artifact zipped as <id>.<version>.nupkg. No attestation document accompanies it.
        param (
            [Parameter(Mandatory = $true)]
            [string]$Directory,

            [string]$PackageId = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0",
            [string]$PackageVersion = "1.0.123",
            [ValidateSet("postgresql", "mssql")]
            [string]$DatabaseEngine = "postgresql",
            [ValidateSet("Minimal", "Populated")]
            [string]$TemplateKind = "Minimal",

            [string]$ManifestDataStandardVersion = "5.2.0",
            [string]$RawManifest,
            [byte[]]$RawManifestBytes,
            [switch]$ManifestUtf8Bom,

            [switch]$OmitManifest,
            [switch]$ExtraArtifact,
            [switch]$WrongNuspecVersion,
            [switch]$WrongArtifactSha,
            [switch]$DuplicateManifestEntry
        )

        $layout = Join-Path (New-TestWorkspace) "layout"
        New-Item -ItemType Directory -Path $layout -Force | Out-Null

        $artifactExtension = if ($DatabaseEngine -eq "mssql") { "bak" } else { "sql" }
        $artifactFileName = "$PackageId.$artifactExtension"
        $artifactPath = Join-Path $layout $artifactFileName
        Set-Content -LiteralPath $artifactPath -Value "fake artifact bytes $([Guid]::NewGuid())"
        $artifactSha256 = Get-FileSha256Hex -Path $artifactPath
        if ($WrongArtifactSha) {
            $artifactSha256 = "ee" * 32
        }

        if (-not $OmitManifest) {
            $inventory = @{
                schemas    = @(
                    @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
                    @{ schemaName = "edfi"; objects = @(@{ name = "School"; type = "table" }) },
                    @{ schemaName = "tracked_changes_edfi"; objects = @(@{ name = "School"; type = "table" }) },
                    @{ schemaName = $(if ($DatabaseEngine -eq "mssql") { "dbo" } else { "public" }); objects = @() }
                )
                principals = @()
            }
            $manifestArguments = @{
                PackageId                = $PackageId
                PackageVersion           = $PackageVersion
                DatabaseEngine           = $DatabaseEngine
                TemplateKind             = $TemplateKind
                DataStandardVersion      = $ManifestDataStandardVersion
                ProjectName              = [string[]]@("edfi")
                ApiSchemaFormatVersion   = "1.0.0"
                EffectiveSchemaHash      = ("ab" * 32)
                ResourceKeyCount         = 42
                ResourceKeySeedHashB64   = [System.Convert]::ToBase64String([byte[]](1..32))
                RelationalMappingVersion = "v2"
                EngineVersion            = $(if ($DatabaseEngine -eq "mssql") { "17.0.900.7" } else { "16.8" })
                DocumentJsonColumnType   = $(if ($DatabaseEngine -eq "mssql") { "json" } else { "jsonb" })
                Inventory                = $inventory
                ArtifactFileName         = $artifactFileName
                ArtifactSha256           = $artifactSha256
            }
            if ($DatabaseEngine -eq "mssql") {
                $manifestArguments.MssqlPhysicalSchemaVersion = "v2"
                $manifestArguments.DatabaseCompatibilityLevel = 170
            }
            $manifest = New-TemplateRestoreManifest @manifestArguments
            $manifestText = if ($RawManifest) { $RawManifest } else { $manifest | ConvertTo-Json -Depth 10 }
            if ($null -ne $RawManifestBytes) {
                [IO.File]::WriteAllBytes((Join-Path $layout (Get-RestoreManifestFileName)), $RawManifestBytes)
            }
            elseif ($ManifestUtf8Bom) {
                $encoding = [System.Text.UTF8Encoding]::new($true)
                [IO.File]::WriteAllBytes((Join-Path $layout (Get-RestoreManifestFileName)), $encoding.GetPreamble() + $encoding.GetBytes($manifestText))
            }
            else {
                [IO.File]::WriteAllText((Join-Path $layout (Get-RestoreManifestFileName)), $manifestText)
            }
        }

        if ($ExtraArtifact) {
            Set-Content -LiteralPath (Join-Path $layout "undeclared-extra.$artifactExtension") -Value "smuggled artifact"
        }

        $nuspecVersion = if ($WrongNuspecVersion) { "9.9.9" } else { $PackageVersion }
        @"
<?xml version="1.0" encoding="utf-8"?>
<package>
  <metadata>
    <id>$PackageId</id>
    <version>$nuspecVersion</version>
    <description>Test template package</description>
    <authors>Ed-Fi Alliance</authors>
  </metadata>
</package>
"@ | Set-Content -LiteralPath (Join-Path $layout "$PackageId.nuspec") -Encoding utf8

        $packagePath = Join-Path $Directory "$PackageId.$PackageVersion.nupkg"
        $zipPath = Join-Path (New-TestWorkspace) "package.zip"
        Compress-Archive -Path (Join-Path $layout "*") -DestinationPath $zipPath -Force
        if ($DuplicateManifestEntry) {
            # A second archive entry under the manifest's exact name (an archive allows it, a
            # file system does not), carrying a different manifest.
            Add-Type -AssemblyName System.IO.Compression -ErrorAction Stop
            $updateArchive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Update)
            try {
                $writer = [System.IO.StreamWriter]::new($updateArchive.CreateEntry((Get-RestoreManifestFileName)).Open())
                try { $writer.Write('{"version":1}') } finally { $writer.Dispose() }
            }
            finally {
                $updateArchive.Dispose()
            }
        }
        Copy-Item -LiteralPath $zipPath -Destination $packagePath -Force

        return [pscustomobject]@{
            PackageId      = $PackageId
            PackageVersion = $PackageVersion
            PackagePath    = $packagePath
        }
    }

    function script:Invoke-FindAndStage {
        # Full pre-Docker consumer flow: find, hash, stage.
        param (
            [Parameter(Mandatory = $true)]
            [string]$PackageDirectory,

            [Parameter(Mandatory = $true)]
            [hashtable]$EnvironmentValues,

            [string]$RestoreTemplate = "Minimal",
            [string]$DatabaseEngine = "postgresql",
            [string]$StageRoot = ""
        )

        $package = Find-RestoreTemplatePackage `
            -EnvironmentValues $EnvironmentValues `
            -RestoreTemplate $RestoreTemplate `
            -DatabaseEngine $DatabaseEngine `
            -PackageDirectory $PackageDirectory

        $packageSha256 = Get-RestorePackageSha256 -Package $package

        if ([string]::IsNullOrWhiteSpace($StageRoot)) {
            $StageRoot = New-TestWorkspace
        }

        return Initialize-RestorePackageStage `
            -Package $package `
            -PackageSha256 $packageSha256 `
            -DatabaseEngine $DatabaseEngine `
            -RestoreTemplate $RestoreTemplate `
            -StageRoot $StageRoot
    }
}

Describe "Resolve-RestoreTemplatePackageIdentity" {
    It "swaps the kind and engine segments so a stale base value cannot select the wrong package" {
        $identity = Resolve-RestoreTemplatePackageIdentity `
            -EnvironmentValues (New-TestEnvironmentValues -PackageId "EdFi.Api.Populated.Template.PostgreSql.5.2.0") `
            -RestoreTemplate Minimal -DatabaseEngine mssql
        $identity.PackageId | Should -Be "EdFi.Api.Minimal.Template.MsSql.5.2.0"
        $identity.PackageVersion | Should -Be "1.0.123"

        $identity = Resolve-RestoreTemplatePackageIdentity `
            -EnvironmentValues (New-TestEnvironmentValues -PackageId "EdFi.Api.Minimal.Template.MsSql.6.1.0") `
            -RestoreTemplate Populated -DatabaseEngine postgresql
        $identity.PackageId | Should -Be "EdFi.Api.Populated.Template.PostgreSql.6.1.0"
    }

    It "extracts the Data Standard version from the trailing id segment with the same strict grammar" {
        $identity = Resolve-RestoreTemplatePackageIdentity `
            -EnvironmentValues (New-TestEnvironmentValues -PackageId "EdFi.Api.Populated.Template.PostgreSql.5.2.0") `
            -RestoreTemplate Minimal -DatabaseEngine postgresql
        $identity.DataStandardVersion | Should -Be "5.2.0"

        $identity = Resolve-RestoreTemplatePackageIdentity `
            -EnvironmentValues (New-TestEnvironmentValues -PackageId "EdFi.Api.Minimal.Template.MsSql.6.1.0") `
            -RestoreTemplate Minimal -DatabaseEngine mssql
        $identity.DataStandardVersion | Should -Be "6.1.0"

        { Resolve-RestoreTemplatePackageIdentity `
                -EnvironmentValues (New-TestEnvironmentValues -PackageId "EdFi.Api.Minimal.Template.PostgreSql.Custom") `
                -RestoreTemplate Minimal -DatabaseEngine postgresql } |
            Should -Throw "*must end with the Data Standard version segment*"
    }

    It "rejects a missing or malformed DATABASE_TEMPLATE_PACKAGE" {
        { Resolve-RestoreTemplatePackageIdentity -EnvironmentValues @{} -RestoreTemplate Minimal -DatabaseEngine postgresql } |
            Should -Throw "*DATABASE_TEMPLATE_PACKAGE is not set*"
        { Resolve-RestoreTemplatePackageIdentity -EnvironmentValues (New-TestEnvironmentValues -PackageId "EdFi.Api.Full.Template.PostgreSql.5.2.0") -RestoreTemplate Minimal -DatabaseEngine postgresql } |
            Should -Throw "*must contain exactly one '.Minimal.Template.' or '.Populated.Template.'*"
    }

    It "requires the exact NuGet version for feed resolution and never conflates it with the Data Standard version" {
        $failure = { Resolve-RestoreTemplatePackageIdentity `
                -EnvironmentValues (New-TestEnvironmentValues -NugetVersion "") `
                -RestoreTemplate Minimal -DatabaseEngine postgresql -RequireNugetVersion }
        $failure | Should -Throw "*DATABASE_TEMPLATE_NUGET_VERSION is not set*"
        $failure | Should -Throw "*NOT the Data Standard version*"
        $failure | Should -Throw "*never floats to latest*"
    }
}

Describe "Get-RestorePackageVersionFromFileName" {
    It "parses the version for the expected id, case-insensitively" {
        Get-RestorePackageVersionFromFileName -PackageFileName "EdFi.Api.Minimal.Template.PostgreSql.5.2.0.1.0.123.nupkg" -PackageId "EdFi.Api.Minimal.Template.PostgreSql.5.2.0" |
            Should -Be "1.0.123"
        Get-RestorePackageVersionFromFileName -PackageFileName "edfi.api.minimal.template.postgresql.5.2.0.1.0.123.nupkg" -PackageId "EdFi.Api.Minimal.Template.PostgreSql.5.2.0" |
            Should -Be "1.0.123"
    }

    It "rejects a file that does not match the expected id" {
        { Get-RestorePackageVersionFromFileName -PackageFileName "SomethingElse.1.0.123.nupkg" -PackageId "EdFi.Api.Minimal.Template.PostgreSql.5.2.0" } |
            Should -Throw "*does not match the expected template package id*"
    }
}

Describe "Find-RestoreTemplatePackage (explicit -PackageDirectory)" {
    It "locates the single unsigned template package with no attestation document beside it" {
        $packageDirectory = New-TestWorkspace
        $built = New-RestoreTestPackage -Directory $packageDirectory

        $package = Find-RestoreTemplatePackage `
            -EnvironmentValues (New-TestEnvironmentValues) `
            -RestoreTemplate Minimal -DatabaseEngine postgresql `
            -PackageDirectory $packageDirectory

        $package.PackageId | Should -Be "EdFi.Api.Minimal.Template.PostgreSql.5.2.0"
        $package.PackageVersion | Should -Be "1.0.123"
        $package.PackagePath | Should -Be $built.PackagePath
        @(Get-ChildItem -LiteralPath $packageDirectory -File).Count | Should -Be 1
        $package.PSObject.Properties.Name | Should -Not -Contain "AttestationJson"
    }

    It "resolves and stages an unsigned package from -PackageDirectory" {
        $packageDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $packageDirectory | Out-Null

        $stage = Invoke-FindAndStage -PackageDirectory $packageDirectory -EnvironmentValues (New-TestEnvironmentValues)

        try {
            $stage.Manifest.templateKind | Should -Be "Minimal"
            $stage.PackageSha256 | Should -Match '^[0-9a-f]{64}$'
        }
        finally {
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }
    }

    It "rejects zero or multiple template packages, id mismatches, and version mismatches" {
        $environmentValues = New-TestEnvironmentValues

        { Find-RestoreTemplatePackage -EnvironmentValues $environmentValues -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory (New-TestWorkspace) } |
            Should -Throw "*Expected exactly one template .nupkg*found 0*"

        $twoPackagesDirectory = New-TestWorkspace
        Set-Content -LiteralPath (Join-Path $twoPackagesDirectory "a.nupkg") -Value "x"
        Set-Content -LiteralPath (Join-Path $twoPackagesDirectory "b.nupkg") -Value "y"
        { Find-RestoreTemplatePackage -EnvironmentValues $environmentValues -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $twoPackagesDirectory } |
            Should -Throw "*found 2*"

        $wrongIdDirectory = New-TestWorkspace
        Set-Content -LiteralPath (Join-Path $wrongIdDirectory "SomethingElse.1.0.123.nupkg") -Value "z"
        { Find-RestoreTemplatePackage -EnvironmentValues $environmentValues -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $wrongIdDirectory } |
            Should -Throw "*does not match the expected template package id*"

        $versionMismatchDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $versionMismatchDirectory -PackageVersion "1.0.999" | Out-Null
        { Find-RestoreTemplatePackage -EnvironmentValues $environmentValues -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $versionMismatchDirectory } |
            Should -Throw "*carries version '1.0.999' but DATABASE_TEMPLATE_NUGET_VERSION requests '1.0.123'*"
    }
}

Describe "Find-RestoreTemplatePackage (directory feed via DATABASE_TEMPLATE_FEED_URL)" {
    It "resolves the pinned version from a directory feed with no attestation document" {
        $feedDirectory = New-TestWorkspace
        $built = New-RestoreTestPackage -Directory $feedDirectory

        $package = Find-RestoreTemplatePackage `
            -EnvironmentValues (New-TestEnvironmentValues -FeedUrl $feedDirectory) `
            -RestoreTemplate Minimal -DatabaseEngine postgresql

        $package.PackagePath | Should -Be $built.PackagePath
        $package.DownloadDirectory | Should -BeNullOrEmpty
    }

    It "resolves and stages an unsigned package from a directory feed" {
        $feedDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $feedDirectory | Out-Null

        $package = Find-RestoreTemplatePackage `
            -EnvironmentValues (New-TestEnvironmentValues -FeedUrl $feedDirectory) `
            -RestoreTemplate Minimal -DatabaseEngine postgresql
        $stage = Initialize-RestorePackageStage `
            -Package $package `
            -PackageSha256 (Get-RestorePackageSha256 -Package $package) `
            -DatabaseEngine postgresql -RestoreTemplate Minimal -StageRoot (New-TestWorkspace)

        try {
            $stage.Manifest.templateKind | Should -Be "Minimal"
        }
        finally {
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }
    }
}

Describe "Find-RestoreTemplatePackage (HTTP v3 feed)" {
    BeforeAll {
        # Mock -ModuleName binds by module name and refuses when several loaded copies share it.
        # Suites that run a sandbox copy of prepare-dms-schema.ps1 earlier in the same session leave
        # their own bootstrap-package-resolver copies loaded globally, so every copy other than the
        # instance bootstrap-restore actually calls is set aside here and put back in AfterAll.
        $script:setAsideResolverModules = @()
        $script:feedResolverModule = & $script:restoreModule { (Get-Command Resolve-HttpV3Package).Module }
        $script:setAsideResolverModules = @(
            Get-Module -Name bootstrap-package-resolver -All |
                Where-Object { -not [object]::ReferenceEquals($_, $script:feedResolverModule) }
        )
        $script:setAsideResolverModules | Remove-Module -Force

        $loadedResolverModules = @(Get-Module -Name bootstrap-package-resolver -All)
        if ($loadedResolverModules.Count -ne 1 -or -not [object]::ReferenceEquals($loadedResolverModules[0], $script:feedResolverModule)) {
            throw "The HTTP feed mock must bind to the bootstrap-package-resolver instance that bootstrap-restore calls; loaded copies: $(@($loadedResolverModules | ForEach-Object Path) -join ', ')"
        }

        function script:Set-HttpFeedMock {
            # Serves a mocked NuGet v3 flat container from prebuilt files: the service index,
            # per-package version indexes, and the .nupkg downloads. The lookup tables travel
            # through global variables because the mock body executes in the mocked module's
            # session state, where test-scope locals are not visible.
            param (
                [Parameter(Mandatory = $true)]
                [hashtable]$PackageFilesById,

                [Parameter(Mandatory = $true)]
                [hashtable]$VersionsById
            )

            $global:HttpFeedMockPackageFilesById = $PackageFilesById
            $global:HttpFeedMockVersionsById = $VersionsById

            Mock Invoke-WebRequest -ModuleName bootstrap-package-resolver {
                $requestUri = [string]$Uri
                if ($requestUri -eq "https://feed.example/index.json") {
                    return [pscustomobject]@{ Content = '{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://feed.example/flat/"}]}' }
                }

                $indexMatch = [System.Text.RegularExpressions.Regex]::Match($requestUri, '^https://feed\.example/flat/(?<id>[^/]+)/index\.json$')
                if ($indexMatch.Success) {
                    $packageIdLower = $indexMatch.Groups["id"].Value
                    if ($global:HttpFeedMockVersionsById.ContainsKey($packageIdLower)) {
                        $versionList = (@($global:HttpFeedMockVersionsById[$packageIdLower]) | ForEach-Object { '"' + $_ + '"' }) -join ","
                        return [pscustomobject]@{ Content = ('{"versions":[' + $versionList + ']}') }
                    }
                    throw "404 simulated: no such package '$packageIdLower'"
                }

                $downloadMatch = [System.Text.RegularExpressions.Regex]::Match($requestUri, '^https://feed\.example/flat/(?<id>[^/]+)/[^/]+/[^/]+\.nupkg$')
                if ($downloadMatch.Success) {
                    $packageIdLower = $downloadMatch.Groups["id"].Value
                    if ($global:HttpFeedMockPackageFilesById.ContainsKey($packageIdLower)) {
                        Copy-Item -LiteralPath $global:HttpFeedMockPackageFilesById[$packageIdLower] -Destination $OutFile
                        return
                    }
                    throw "404 simulated: no such download '$packageIdLower'"
                }

                throw "Unexpected request in HTTP feed mock: $requestUri"
            }
        }
    }

    AfterAll {
        Remove-Variable -Name HttpFeedMockPackageFilesById -Scope Global -ErrorAction SilentlyContinue
        Remove-Variable -Name HttpFeedMockVersionsById -Scope Global -ErrorAction SilentlyContinue

        # Re-registers the same module instances (their state intact, even when the sandbox that
        # held their files is gone), globally, as prepare-dms-schema.ps1 loaded them.
        foreach ($setAsideModule in $script:setAsideResolverModules) {
            Import-Module -ModuleInfo $setAsideModule -Global
        }
    }

    It "downloads and stages an unsigned package without requesting a companion attestation package" {
        $sourceDirectory = New-TestWorkspace
        $built = New-RestoreTestPackage -Directory $sourceDirectory

        Set-HttpFeedMock `
            -PackageFilesById @{ "edfi.api.minimal.template.postgresql.5.2.0" = $built.PackagePath } `
            -VersionsById @{ "edfi.api.minimal.template.postgresql.5.2.0" = @("1.0.123") }

        $downloadRoot = New-TestWorkspace
        $package = Find-RestoreTemplatePackage `
            -EnvironmentValues (New-TestEnvironmentValues -FeedUrl "https://feed.example/index.json") `
            -RestoreTemplate Minimal -DatabaseEngine postgresql `
            -DownloadRoot $downloadRoot

        $package.DownloadDirectory | Should -BeLike "$downloadRoot*"
        $stage = Initialize-RestorePackageStage `
            -Package $package `
            -PackageSha256 (Get-RestorePackageSha256 -Package $package) `
            -DatabaseEngine postgresql -RestoreTemplate Minimal -StageRoot (New-TestWorkspace)
        try {
            $stage.Manifest.templateKind | Should -Be "Minimal"
        }
        finally {
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }

        Should -Invoke Invoke-WebRequest -ModuleName bootstrap-package-resolver -Times 0 -Exactly -ParameterFilter { [string]$Uri -like "*attestation*" }
    }

    It "requires the exact NuGet version before any feed request is made" {
        Set-HttpFeedMock -PackageFilesById @{} -VersionsById @{}

        { Find-RestoreTemplatePackage `
                -EnvironmentValues (New-TestEnvironmentValues -NugetVersion "" -FeedUrl "https://feed.example/index.json") `
                -RestoreTemplate Minimal -DatabaseEngine postgresql `
                -DownloadRoot (New-TestWorkspace) } |
            Should -Throw "*DATABASE_TEMPLATE_NUGET_VERSION is not set*"

        Should -Invoke Invoke-WebRequest -ModuleName bootstrap-package-resolver -Times 0 -Exactly
    }

    It "refuses a template feed that is <Case> before any feed request" -ForEach @(
        @{ Case = "plain http"; FeedUrl = "http://feed.example/index.json" }
        @{ Case = "another scheme"; FeedUrl = "ftp://feed.example/index.json" }
        @{ Case = "a directory that does not exist"; FeedUrl = (Join-Path ([System.IO.Path]::GetTempPath()) "dms-missing-feed-$([Guid]::NewGuid().ToString('N'))") }
    ) {
        Set-HttpFeedMock -PackageFilesById @{} -VersionsById @{}
        $downloadRoot = New-TestWorkspace

        { Find-RestoreTemplatePackage `
                -EnvironmentValues (New-TestEnvironmentValues -FeedUrl $FeedUrl) `
                -RestoreTemplate Minimal -DatabaseEngine postgresql `
                -DownloadRoot $downloadRoot } |
            Should -Throw "*DATABASE_TEMPLATE_FEED_URL must be an https NuGet v3 service index URL, an existing directory, or a file:// URL*"

        Should -Invoke Invoke-WebRequest -ModuleName bootstrap-package-resolver -Times 0 -Exactly
        @(Get-ChildItem -LiteralPath $downloadRoot).Count | Should -Be 0
    }

    It "refuses an https feed whose service index advertises a plain-http package endpoint, before downloading" {
        Mock Invoke-WebRequest -ModuleName bootstrap-package-resolver {
            if ([string]$Uri -eq "https://feed.example/index.json") {
                return [pscustomobject]@{ Content = '{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"http://feed.example/flat/"}]}' }
            }
            throw "Unexpected request in HTTP feed mock: $Uri"
        }
        $downloadRoot = New-TestWorkspace

        { Find-RestoreTemplatePackage `
                -EnvironmentValues (New-TestEnvironmentValues -FeedUrl "https://feed.example/index.json") `
                -RestoreTemplate Minimal -DatabaseEngine postgresql `
                -DownloadRoot $downloadRoot } |
            Should -Throw "*advertises a package endpoint that is not https*"

        Should -Invoke Invoke-WebRequest -ModuleName bootstrap-package-resolver -Times 1 -Exactly
        @(Get-ChildItem -LiteralPath $downloadRoot).Count | Should -Be 0
    }
}

Describe "Initialize-RestorePackageStage" {
    It "stages immutable package bytes with a validated manifest, identity triangle, and single declared artifact" {
        $packageDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $packageDirectory | Out-Null

        $stage = Invoke-FindAndStage -PackageDirectory $packageDirectory -EnvironmentValues (New-TestEnvironmentValues)

        $stage.Manifest.templateKind | Should -Be "Minimal"
        $stage.ArtifactSha256 | Should -Be ([string]$stage.Manifest.artifactSha256)
        (Get-Item -LiteralPath $stage.ManifestPath).IsReadOnly | Should -BeTrue
        (Get-Item -LiteralPath $stage.PackagePath).IsReadOnly | Should -BeTrue
        # Nothing is extracted: the stage holds only the package and manifest records, never a
        # copy of the database artifact.
        @(Get-ChildItem -LiteralPath $stage.StageDirectory -Recurse -File | ForEach-Object Name | Sort-Object) |
            Should -Be @(@([System.IO.Path]::GetFileName($stage.PackagePath), (Get-RestoreManifestFileName)) | Sort-Object)

        Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        Test-Path -LiteralPath $stage.StageDirectory | Should -BeFalse
    }

    It "refuses format-2 manifest with <Case> before Docker" -ForEach @(
        @{ Case = "duplicate physical version"; From = '"mssqlPhysicalSchemaVersion": "v2"'; To = '"mssqlPhysicalSchemaVersion": "v1", "mssqlPhysicalSchemaVersion": "v2"'; Expected = "*duplicate*" }
        @{ Case = "duplicate column type"; From = '"documentJsonColumnType": "json"'; To = '"documentJsonColumnType": "nvarchar(max)", "documentJsonColumnType": "json"'; Expected = "*duplicate*" }
        @{ Case = "duplicate compatibility level"; From = '"databaseCompatibilityLevel": 170'; To = '"databaseCompatibilityLevel": 90, "databaseCompatibilityLevel": 170'; Expected = "*duplicate*" }
        @{ Case = "singleton compatibility array"; From = '"databaseCompatibilityLevel": 170'; To = '"databaseCompatibilityLevel": [170]'; Expected = "*databaseCompatibilityLevel*" }
        @{ Case = "case-variant version member"; From = '"version": 2'; To = '"Version": 2'; Expected = "*not part of the format-2 contract*" }
        @{ Case = "unknown top-level member"; From = '"version": 2'; To = '"version": 2, "unexpected": "x"'; Expected = "*not part of the format-2 contract*" }
        @{ Case = "NUL in the marker"; From = '"mssqlPhysicalSchemaVersion": "v2"'; To = '"mssqlPhysicalSchemaVersion": "v\u00002"'; Expected = "*mssqlPhysicalSchemaVersion*" }
        @{ Case = "NUL in the native type"; From = '"documentJsonColumnType": "json"'; To = '"documentJsonColumnType": "json\u0000"'; Expected = "*documentJsonColumnType*" }
        @{ Case = "NUL in the SQL Server engine"; From = '"databaseEngine": "mssql"'; To = '"databaseEngine": "mssql\u0000"'; Expected = "*databaseEngine*" }
    ) {
        Mock docker -ModuleName bootstrap-restore { throw "Unexpected Docker activity" }
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $text = [IO.File]::ReadAllText($fixture)
        $text.Contains($From) | Should -BeTrue
        $packageDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $packageDirectory -DatabaseEngine mssql `
            -PackageId "EdFi.Api.Minimal.Template.MsSql.5.2.0" -RawManifest $text.Replace($From, $To) | Out-Null
        { Invoke-FindAndStage -PackageDirectory $packageDirectory -EnvironmentValues (New-TestEnvironmentValues) -DatabaseEngine mssql } | Should -Throw $Expected
        Should -Invoke docker -ModuleName bootstrap-restore -Times 0 -Exactly
    }

    It "rejects non-UTF-8 bytes in a SQL Server manifest before Docker" {
        Mock docker -ModuleName bootstrap-restore { throw "Unexpected Docker activity" }
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $text = [IO.File]::ReadAllText($fixture)
        $utf16Bytes = [Text.Encoding]::Unicode.GetPreamble() + [Text.Encoding]::Unicode.GetBytes($text)
        $invalidUtf8Bytes = [Text.Encoding]::ASCII.GetBytes('{"databaseEngine":"mssql","version":2,"engineVersion":"17.0.900.7') + [byte[]]@(0xFF) + [Text.Encoding]::ASCII.GetBytes('"}')

        foreach ($case in @(
                @{ Name = "UTF-16 BOM"; Bytes = $utf16Bytes },
                @{ Name = "invalid UTF-8 sequence"; Bytes = $invalidUtf8Bytes }
            )) {
            $packageDirectory = New-TestWorkspace
            New-RestoreTestPackage -Directory $packageDirectory -DatabaseEngine mssql `
                -PackageId "EdFi.Api.Minimal.Template.MsSql.5.2.0" -RawManifestBytes $case.Bytes | Out-Null
            { Invoke-FindAndStage -PackageDirectory $packageDirectory `
                    -EnvironmentValues (New-TestEnvironmentValues) -DatabaseEngine mssql } |
                Should -Throw "*strict UTF-8*"
        }
        Should -Invoke docker -ModuleName bootstrap-restore -Times 0 -Exactly
    }

    It "accepts an optional UTF-8 BOM in a SQL Server manifest" {
        $packageDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $packageDirectory -DatabaseEngine mssql `
            -PackageId "EdFi.Api.Minimal.Template.MsSql.5.2.0" -ManifestUtf8Bom | Out-Null
        $stage = Invoke-FindAndStage -PackageDirectory $packageDirectory `
            -EnvironmentValues (New-TestEnvironmentValues) -DatabaseEngine mssql
        try {
            $stage.Manifest.databaseEngine | Should -BeExactly "mssql"
            $stage.Manifest.mssqlPhysicalSchemaVersion | Should -BeExactly "v2"
        }
        finally {
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }
    }

    It "stages a native SQL Server manifest before checking the selected SchemaTools" {
        Mock docker -ModuleName bootstrap-restore { throw "Unexpected Docker activity" }
        $packageDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $packageDirectory -DatabaseEngine mssql -PackageId "EdFi.Api.Minimal.Template.MsSql.5.2.0" | Out-Null
        $stage = Invoke-FindAndStage -PackageDirectory $packageDirectory -EnvironmentValues (New-TestEnvironmentValues) -DatabaseEngine mssql
        try {
            $stage.Manifest.version | Should -Be 2
            $stage.Manifest.mssqlPhysicalSchemaVersion | Should -BeExactly "v2"
            $stage.Manifest.documentJsonColumnType | Should -BeExactly "json"
            Should -Invoke docker -ModuleName bootstrap-restore -Times 0 -Exactly
        }
        finally {
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }
    }

    It "rejects a package whose bytes changed after resolution and removes the stage" {
        $packageDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $packageDirectory | Out-Null
        $package = Find-RestoreTemplatePackage -EnvironmentValues (New-TestEnvironmentValues) -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $packageDirectory

        $stageRoot = New-TestWorkspace
        { Initialize-RestorePackageStage -Package $package -PackageSha256 ("ff" * 32) -DatabaseEngine postgresql -RestoreTemplate Minimal -StageRoot $stageRoot } |
            Should -Throw "*changed between resolution and staging*"
        @(Get-ChildItem -LiteralPath $stageRoot -Directory).Count | Should -Be 0
    }

    It "refuses <Name> from the archive metadata before reading any artifact content, and removes the stage" -ForEach @(
        @{ Name = "a duplicate manifest entry"; Option = "DuplicateManifestEntry"; Engine = "postgresql"; Expected = "*holds more than one archive entry for: restore-manifest.json*" }
        @{ Name = "a manifest for another engine"; Option = $null; Engine = "mssql"; Expected = "*declares databaseEngine 'postgresql'*" }
        @{ Name = "a nuspec identity break"; Option = "WrongNuspecVersion"; Engine = "postgresql"; Expected = "*nuspec declares identity*9.9.9*" }
        @{ Name = "an undeclared artifact"; Option = "ExtraArtifact"; Engine = "postgresql"; Expected = "*artifacts beyond the manifest-declared*undeclared-extra*" }
        @{ Name = "a manifest-less package"; Option = "OmitManifest"; Engine = "postgresql"; Expected = "*not eligible for restore*" }
    ) {
        $packageDirectory = New-TestWorkspace
        $packageOptions = @{ Directory = $packageDirectory; PackageId = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0" }
        if ($null -ne $Option) { $packageOptions[$Option] = $true }
        New-RestoreTestPackage @packageOptions | Out-Null
        $package = Find-RestoreTemplatePackage -EnvironmentValues (New-TestEnvironmentValues) -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $packageDirectory
        $packageSha256 = Get-RestorePackageSha256 -Package $package
        $stageRoot = New-TestWorkspace
        Mock Get-RestorePackageArchiveEntrySha256 -ModuleName bootstrap-restore { throw "artifact content must not be read before the metadata is validated" }

        { Initialize-RestorePackageStage -Package $package -PackageSha256 $packageSha256 -DatabaseEngine $Engine -RestoreTemplate Minimal -StageRoot $stageRoot } |
            Should -Throw $Expected

        Should -Invoke Get-RestorePackageArchiveEntrySha256 -ModuleName bootstrap-restore -Times 0 -Exactly
        @(Get-ChildItem -LiteralPath $stageRoot -Directory).Count | Should -Be 0
    }

    It "rejects engine/kind mismatches, identity-triangle breaks, undeclared artifacts, artifact-hash mismatches, and manifest-less packages - always removing the stage" {
        $environmentValues = New-TestEnvironmentValues

        # Requested kind differs from the manifest's.
        $kindDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $kindDirectory -TemplateKind "Minimal" -PackageId "EdFi.Api.Minimal.Template.PostgreSql.5.2.0" | Out-Null
        $kindPackage = Find-RestoreTemplatePackage -EnvironmentValues $environmentValues -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $kindDirectory
        $kindSha256 = Get-RestorePackageSha256 -Package $kindPackage
        $stageRoot = New-TestWorkspace
        { Initialize-RestorePackageStage -Package $kindPackage -PackageSha256 $kindSha256 -DatabaseEngine mssql -RestoreTemplate Minimal -StageRoot $stageRoot } |
            Should -Throw "*declares databaseEngine 'postgresql'*"
        @(Get-ChildItem -LiteralPath $stageRoot -Directory).Count | Should -Be 0

        # Nuspec version disagrees with the resolved identity.
        $nuspecDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $nuspecDirectory -WrongNuspecVersion | Out-Null
        { Invoke-FindAndStage -PackageDirectory $nuspecDirectory -EnvironmentValues $environmentValues } |
            Should -Throw "*nuspec declares identity*9.9.9*"

        # An undeclared database artifact is smuggled beside the declared one.
        $extraDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $extraDirectory -ExtraArtifact | Out-Null
        { Invoke-FindAndStage -PackageDirectory $extraDirectory -EnvironmentValues $environmentValues } |
            Should -Throw "*artifacts beyond the manifest-declared*undeclared-extra*"

        # The packaged artifact does not match the manifest's hash.
        $hashDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $hashDirectory -WrongArtifactSha | Out-Null
        { Invoke-FindAndStage -PackageDirectory $hashDirectory -EnvironmentValues $environmentValues } |
            Should -Throw "*does not match the manifest's artifactSha256*"

        # The manifest's Data Standard disagrees with the one the package id encodes. Proven
        # in -PackageDirectory mode WITHOUT DATABASE_TEMPLATE_NUGET_VERSION so the two version
        # concepts stay separated: the failure names the Data Standard, never the NuGet key.
        $dataStandardDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $dataStandardDirectory -ManifestDataStandardVersion "6.1.0" | Out-Null
        $dataStandardFailure = { Invoke-FindAndStage `
                `
                -PackageDirectory $dataStandardDirectory `
                -EnvironmentValues (New-TestEnvironmentValues -NugetVersion "") }
        $dataStandardFailure | Should -Throw "*Data Standard mismatch*dataStandardVersion '6.1.0'*encodes Data Standard '5.2.0'*"
        try {
            & $dataStandardFailure
        }
        catch {
            $_.Exception.Message.Contains("DATABASE_TEMPLATE_NUGET_VERSION") | Should -BeFalse
        }

        # A legacy package without a restore manifest is not restore-eligible.
        $legacyDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $legacyDirectory -OmitManifest | Out-Null
        { Invoke-FindAndStage -PackageDirectory $legacyDirectory -EnvironmentValues $environmentValues } |
            Should -Throw "*not eligible for restore*"
    }

    It "never touches Docker anywhere in the pre-Docker consumer flow, on success or failure" {
        Mock docker -ModuleName bootstrap-restore { throw "docker must not be invoked before resolution, staging, and validation complete" }
        $environmentValues = New-TestEnvironmentValues

        $happyDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $happyDirectory | Out-Null
        $stage = Invoke-FindAndStage -PackageDirectory $happyDirectory -EnvironmentValues $environmentValues
        Remove-RestorePackageStage -StageDirectory $stage.StageDirectory

        $changedDirectory = New-TestWorkspace
        New-RestoreTestPackage -Directory $changedDirectory | Out-Null
        $changedPackage = Find-RestoreTemplatePackage -EnvironmentValues $environmentValues -RestoreTemplate Minimal -DatabaseEngine postgresql -PackageDirectory $changedDirectory
        $changedSha256 = Get-RestorePackageSha256 -Package $changedPackage
        Add-Content -LiteralPath $changedPackage.PackagePath -Value "changed after resolution"
        { Initialize-RestorePackageStage -Package $changedPackage -PackageSha256 $changedSha256 -DatabaseEngine postgresql -RestoreTemplate Minimal -StageRoot (New-TestWorkspace) } |
            Should -Throw

        Should -Invoke docker -ModuleName bootstrap-restore -Times 0 -Exactly
    }
}

Describe "Retained artifact transfer" {
    BeforeAll {
        function script:Read-TestTarSingleFile {
            # Reads back a docker cp tar input with .NET's own TarReader and returns the one
            # regular file's name and bytes. TarReader does not verify the header checksum,
            # which docker's reader (Go archive/tar) does, so it is recomputed here: the sum of
            # the 512 header bytes with the checksum field read as eight spaces.
            param([byte[]]$TarBytes)

            [System.Text.Encoding]::ASCII.GetString($TarBytes, 257, 6) | Should -BeExactly "ustar`0"
            $recordedChecksum = [System.Convert]::ToInt64([System.Text.Encoding]::ASCII.GetString($TarBytes, 148, 6), 8)
            $computedChecksum = 0
            for ($index = 0; $index -lt 512; $index++) {
                $computedChecksum += $(if ($index -ge 148 -and $index -lt 156) { 32 } else { $TarBytes[$index] })
            }
            $recordedChecksum | Should -Be $computedChecksum

            $tarReader = [System.Formats.Tar.TarReader]::new([System.IO.MemoryStream]::new($TarBytes, $false))
            $tarEntry = $tarReader.GetNextEntry($true)
            $tarEntry.EntryType | Should -Be ([System.Formats.Tar.TarEntryType]::RegularFile)
            $tarReader.GetNextEntry() | Should -BeNullOrEmpty
            $fileBytes = [System.IO.MemoryStream]::new()
            if ($null -ne $tarEntry.DataStream) {
                $tarEntry.DataStream.CopyTo($fileBytes)
            }
            return [pscustomobject]@{ Name = $tarEntry.Name; Bytes = $fileBytes.ToArray() }
        }

        function script:Get-TestSha256Hex {
            param([byte[]]$Bytes)
            return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant()
        }

        $script:pwshPath = (Get-Process -Id $PID).Path
    }

    It "staging retains the package bytes and the artifact's entry name" {
        $packageDirectory = New-TestWorkspace
        $package = New-RestoreTestPackage -Directory $packageDirectory

        $stage = Invoke-FindAndStage -PackageDirectory $packageDirectory -EnvironmentValues (New-TestEnvironmentValues)
        try {
            , $stage.PackageBytes | Should -BeOfType [byte[]]
            Get-TestSha256Hex -Bytes $stage.PackageBytes | Should -BeExactly $stage.PackageSha256
            Get-TestSha256Hex -Bytes $stage.PackageBytes | Should -BeExactly (Get-FileSha256Hex -Path $package.PackagePath)
            $stage.ArtifactEntryName | Should -BeExactly ([string]$stage.Manifest.artifactFileName)
        }
        finally {
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }
    }

    It "replacing the source package and every staged file after staging changes neither the scratch nor the target transfer" {
        $packageDirectory = New-TestWorkspace
        $package = New-RestoreTestPackage -Directory $packageDirectory
        $stage = Invoke-FindAndStage -PackageDirectory $packageDirectory -EnvironmentValues (New-TestEnvironmentValues)
        $packageArchive = [System.IO.Compression.ZipArchive]::new([System.IO.MemoryStream]::new([byte[]]$stage.PackageBytes, $false), [System.IO.Compression.ZipArchiveMode]::Read)
        try {
            $artifactBytes = [System.IO.MemoryStream]::new()
            $artifactStream = $packageArchive.GetEntry($stage.ArtifactEntryName).Open()
            try { $artifactStream.CopyTo($artifactBytes) } finally { $artifactStream.Dispose() }
            $retainedArtifactBytes = $artifactBytes.ToArray()
        }
        finally {
            $packageArchive.Dispose()
        }

        # Every host pathname that holds the package or a staged record gets other bytes: the
        # source .nupkg, the staged .nupkg record, and the manifest record.
        $hostPaths = @($package.PackagePath) + @(Get-ChildItem -LiteralPath $stage.StageDirectory -Recurse -File | ForEach-Object FullName)
        @($hostPaths) | Should -Contain $stage.ManifestPath
        @($hostPaths) | Should -Contain $stage.PackagePath
        foreach ($hostPath in $hostPaths) {
            (Get-Item -LiteralPath $hostPath).IsReadOnly = $false
            [System.IO.File]::WriteAllText($hostPath, "replaced host staging bytes")
        }

        $global:CapturedTransferInputs = [System.Collections.Generic.List[object]]::new()
        Mock Invoke-RestoreDockerInputCommand -ModuleName bootstrap-restore {
            $inputStream = [System.IO.MemoryStream]::new()
            $writerResult = & $InputWriter $inputStream
            $global:CapturedTransferInputs.Add([pscustomobject]@{ ArgumentList = $ArgumentList; Bytes = $inputStream.ToArray() })
            return $writerResult
        }
        try {
            & $script:restoreModule {
                param($Stage)
                Copy-RestoreStagedArtifactToContainer -Stage $Stage -ContainerName "dms-postgresql" -ContainerArtifactPath "/tmp/restore-scratch-1.sql" -FailureMessage "scratch copy failed."
                Copy-RestoreStagedArtifactToContainer -Stage $Stage -ContainerName "dms-postgresql" -ContainerArtifactPath "/tmp/restore-target-1.sql" -FailureMessage "target copy failed."
            } $stage

            $global:CapturedTransferInputs | Should -HaveCount 2
            ($global:CapturedTransferInputs[0].ArgumentList -join " ") | Should -BeExactly "cp - dms-postgresql:/tmp"
            ($global:CapturedTransferInputs[1].ArgumentList -join " ") | Should -BeExactly "cp - dms-postgresql:/tmp"
            $scratchFile = Read-TestTarSingleFile -TarBytes $global:CapturedTransferInputs[0].Bytes
            $targetFile = Read-TestTarSingleFile -TarBytes $global:CapturedTransferInputs[1].Bytes
            $scratchFile.Name | Should -BeExactly "restore-scratch-1.sql"
            $targetFile.Name | Should -BeExactly "restore-target-1.sql"
            Get-TestSha256Hex -Bytes $scratchFile.Bytes | Should -BeExactly ([string]$stage.Manifest.artifactSha256)
            Get-TestSha256Hex -Bytes $targetFile.Bytes | Should -BeExactly ([string]$stage.Manifest.artifactSha256)
            [System.Linq.Enumerable]::SequenceEqual([byte[]]$scratchFile.Bytes, [byte[]]$retainedArtifactBytes) | Should -BeTrue
            [System.Linq.Enumerable]::SequenceEqual([byte[]]$targetFile.Bytes, [byte[]]$retainedArtifactBytes) | Should -BeTrue
        }
        finally {
            Remove-Variable -Name CapturedTransferInputs -Scope Global -ErrorAction SilentlyContinue
            Remove-RestorePackageStage -StageDirectory $stage.StageDirectory
        }
    }

    It "writes a ustar archive .NET reads back for <Length> data bytes, returning their SHA-256" -ForEach @(
        @{ Length = 0 }, @{ Length = 1 }, @{ Length = 512 }, @{ Length = 1300 }
    ) {
        $data = [byte[]]::new($Length)
        for ($index = 0; $index -lt $Length; $index++) { $data[$index] = [byte]($index % 251) }
        $archive = [System.IO.MemoryStream]::new()

        $sha256 = & $script:restoreModule {
            param($Destination, $Data)
            Write-RestoreSingleFileTar -Destination $Destination -FileName "restore-target-x.bak" -Length $Data.Length -Source ([System.IO.MemoryStream]::new($Data, $false))
        } $archive $data

        $sha256 | Should -BeExactly (Get-TestSha256Hex -Bytes $data)
        ($archive.Length % 512) | Should -Be 0
        $file = Read-TestTarSingleFile -TarBytes $archive.ToArray()
        $file.Name | Should -BeExactly "restore-target-x.bak"
        [System.Linq.Enumerable]::SequenceEqual([byte[]]$file.Bytes, [byte[]]$data) | Should -BeTrue
    }

    It "refuses a source that yields a different length than declared" {
        {
            & $script:restoreModule {
                Write-RestoreSingleFileTar -Destination ([System.IO.MemoryStream]::new()) -FileName "a.sql" -Length 10 -Source ([System.IO.MemoryStream]::new([byte[]](1, 2, 3), $false))
            }
        } | Should -Throw "*declared 10 bytes but its source yielded 3*"
    }

    It "a real child process receives exactly the bytes the writer streams to its standard input" {
        # 3 MiB: larger than any pipe buffer, so the write only completes while the child reads.
        $data = [byte[]]::new(3MB)
        [System.Random]::new(1271).NextBytes($data)
        $expected = Get-TestSha256Hex -Bytes $data
        $childScript = "`$h = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Console]::OpenStandardInput())).ToLowerInvariant(); if (`$h -cne '$expected') { [Console]::Error.WriteLine('child got ' + `$h); exit 3 }; exit 0"

        $writer = {
            param($InputStream)
            $InputStream.Write($data, 0, $data.Length)
            "writer result"
        }.GetNewClosure()

        $result = & $script:restoreModule {
            param($PwshPath, $ChildScript, $Writer)
            Invoke-RestoreProcessWithInput -FilePath $PwshPath -ArgumentList @("-NoProfile", "-NonInteractive", "-Command", $ChildScript) -FailureMessage "child failed." -InputWriter $Writer
        } $script:pwshPath $childScript $writer

        $result | Should -BeExactly "writer result"
    }

    It "a nonzero exit throws the caller's failure message with the process output" {
        {
            & $script:restoreModule {
                param($PwshPath)
                Invoke-RestoreProcessWithInput -FilePath $PwshPath -ArgumentList @("-NoProfile", "-NonInteractive", "-Command", "[Console]::Error.WriteLine('disk full'); exit 4") -FailureMessage "copy failed." -InputWriter { param($InputStream) $null = $InputStream }
            } $script:pwshPath
        } | Should -Throw "copy failed. (*disk full*)"
    }

    It "a failing writer stops the process before its input completes and throws" {
        # The child would exit 0 on end-of-input; the writer fails first.
        {
            & $script:restoreModule {
                param($PwshPath)
                Invoke-RestoreProcessWithInput -FilePath $PwshPath -ArgumentList @("-NoProfile", "-NonInteractive", "-Command", "[Console]::OpenStandardInput().CopyTo([IO.Stream]::Null); exit 0") -FailureMessage "copy failed." -InputWriter {
                    param($InputStream)
                    $InputStream.Write([byte[]](1, 2, 3), 0, 3)
                    throw "source read failed"
                }
            } $script:pwshPath
        } | Should -Throw "copy failed. Streaming its input failed: source read failed*"
    }
}

Describe "Resolve-RestoreTargetDatabaseName" {
    BeforeAll {
        function script:New-TargetEnvironmentFile {
            param([string[]]$Line)
            $path = Join-Path (New-TestWorkspace) ".env"
            [System.IO.File]::WriteAllLines($path, $Line)
            return $path
        }
    }

    BeforeEach {
        # Ambient values win over the file, so the cases control them explicitly.
        $script:callerTargetValues = @{}
        foreach ($name in @("POSTGRES_DB_NAME", "MSSQL_DB_NAME")) {
            $script:callerTargetValues[$name] = [System.Environment]::GetEnvironmentVariable($name)
            Remove-Item -LiteralPath "Env:\$name" -ErrorAction SilentlyContinue
        }
    }

    AfterEach {
        foreach ($name in @($script:callerTargetValues.Keys)) {
            if ($null -eq $script:callerTargetValues[$name]) {
                Remove-Item -LiteralPath "Env:\$name" -ErrorAction SilentlyContinue
            }
            else {
                [System.Environment]::SetEnvironmentVariable($name, $script:callerTargetValues[$name])
            }
        }
    }

    It "resolves the same keys and defaults the configure phase registers" {
        Resolve-RestoreTargetDatabaseName -EnvironmentFile (New-TargetEnvironmentFile -Line "POSTGRES_DB_NAME=custom_pg") -DatabaseEngine postgresql | Should -Be "custom_pg"
        Resolve-RestoreTargetDatabaseName -EnvironmentFile (New-TargetEnvironmentFile -Line "MSSQL_DB_NAME=custom_ms") -DatabaseEngine mssql | Should -Be "custom_ms"
        Resolve-RestoreTargetDatabaseName -EnvironmentFile (New-TargetEnvironmentFile -Line "OTHER=1") -DatabaseEngine postgresql | Should -Be "edfi_datamanagementservice"
        Resolve-RestoreTargetDatabaseName -EnvironmentFile (New-TargetEnvironmentFile -Line "OTHER=1") -DatabaseEngine mssql | Should -Be "edfi_datamanagementservice"
        Resolve-RestoreTargetDatabaseName -EnvironmentFile (New-TargetEnvironmentFile -Line "POSTGRES_DB_NAME=") -DatabaseEngine postgresql | Should -Be "edfi_datamanagementservice"
    }

    It "<Engine>: selects the database Compose selects when a case-distinct alias follows the referenced key" -ForEach @(
        @{ Engine = "postgresql"; Key = "POSTGRES_DB_NAME" }
        @{ Engine = "mssql"; Key = "MSSQL_DB_NAME" }
    ) {
        # RESTORE_DB and restore_db are distinct dotenv identifiers, and Compose resolves the
        # reference against the declarations before it. A case-insensitive table merges the two
        # and lets the later alias redirect the restore to 'unrelated'.
        $environmentFile = New-TargetEnvironmentFile -Line @("RESTORE_DB=chosen", "restore_db=unrelated", "$Key=`${RESTORE_DB}")

        Resolve-RestoreTargetDatabaseName -EnvironmentFile $environmentFile -DatabaseEngine $Engine | Should -BeExactly "chosen"
    }

    It "<Engine>: an ambient value of the target key wins over the file" -ForEach @(
        @{ Engine = "postgresql"; Key = "POSTGRES_DB_NAME" }
        @{ Engine = "mssql"; Key = "MSSQL_DB_NAME" }
    ) {
        $environmentFile = New-TargetEnvironmentFile -Line "$Key=from_file"
        [System.Environment]::SetEnvironmentVariable($Key, "from_ambient")

        Resolve-RestoreTargetDatabaseName -EnvironmentFile $environmentFile -DatabaseEngine $Engine | Should -BeExactly "from_ambient"
    }
}

Describe "Assert-RestoreTargetDatabaseNameSafe" {
    It "accepts a plain datastore target on both engines and the shared-topology name without the switch" {
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine postgresql -TargetDatabaseName "edfi_datamanagementservice" } | Should -Not -Throw
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName "edfi_datamanagementservice" } | Should -Not -Throw
    }

    It "rejects every reserved system database on the selected engine" {
        foreach ($name in @("postgres", "template0", "template1", "TEMPLATE1")) {
            { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine postgresql -TargetDatabaseName $name } |
                Should -Throw "*reserved postgresql system database*"
        }
        foreach ($name in @("master", "model", "msdb", "tempdb", "MSDB")) {
            { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName $name } |
                Should -Throw "*reserved mssql system database*"
        }
    }

    It "rejects unsafe identifiers before any topology comparison" {
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine postgresql -TargetDatabaseName "bad-name" } |
            Should -Throw "*unsupported characters*"
    }

    It "rejects a PostgreSQL target PostgreSQL would truncate, at parameter time" {
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine postgresql -TargetDatabaseName ("t" * 63) } | Should -Not -Throw
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine postgresql -TargetDatabaseName ("t" * 64) } |
            Should -Throw "*restore target database name is 64 characters long*"
    }

    It "never allows the separate Configuration Service database as a restore target, case-insensitively" {
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName "edfi_configurationservice" -SeparateConfigDatabase -EffectiveConfigDatabaseName "edfi_configurationservice" } |
            Should -Throw "*never replaces a separate Configuration Service database*"
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName "EDFI_CONFIGURATIONSERVICE" -SeparateConfigDatabase -EffectiveConfigDatabaseName "edfi_configurationservice" } |
            Should -Throw "*never replaces a separate Configuration Service database*"
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName "edfi_datamanagementservice" -SeparateConfigDatabase -EffectiveConfigDatabaseName "edfi_configurationservice" } |
            Should -Not -Throw
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName "edfi_datamanagementservice" -SeparateConfigDatabase } |
            Should -Throw "*requires the effective Configuration Service database name*"
    }

    It "on SQL Server, never allows the separate topology's fixed edfi_configurationservice, whatever the effective Configuration Service name (<Target>)" -ForEach @(
        @{ Target = "edfi_configurationservice" }
        @{ Target = "EDFI_ConfigurationService" }
    ) {
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName $Target -SeparateConfigDatabase -EffectiveConfigDatabaseName "ambient_cms" } |
            Should -Throw "*resolves to 'edfi_configurationservice'*Restore never replaces a separate Configuration Service database."
        # Shared topology restores into the shared database by design; the fixed name is not
        # refused there.
        { Assert-RestoreTargetDatabaseNameSafe -DatabaseEngine mssql -TargetDatabaseName $Target } | Should -Not -Throw
    }
}
