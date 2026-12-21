# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

BeforeAll {
    $script:templatesDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
    Import-Module (Join-Path $script:templatesDir "Template-RestoreCore.psm1") -Force

    # SQL Server's fixed database role schemas: the only db_-named schemas that are built in.
    $script:MssqlFixedRoleSchemaNames = @(
        "db_owner", "db_accessadmin", "db_securityadmin", "db_ddladmin", "db_backupoperator",
        "db_datareader", "db_datawriter", "db_denydatareader", "db_denydatawriter"
    )

    function script:Get-SqlNotInName {
        # The names inside each "NOT IN (...)" list of a generated catalog query: what that
        # query hides from the inventory.
        param ([Parameter(Mandatory = $true)] [string]$Sql)

        return @([regex]::Matches($Sql, "NOT IN \(([^)]*)\)") | ForEach-Object {
                [regex]::Matches($_.Groups[1].Value, "'([^']*)'") | ForEach-Object { $_.Groups[1].Value }
            })
    }

    function script:New-TestInventory {
        # A small but representative DMS-only inventory covering multiple schemas, object
        # types, and (optionally) principals, built deliberately out of order so canonical
        # sorting is exercised by default.
        param (
            [string[]]$Principal = @()
        )

        return @{
            schemas    = @(
                @{
                    schemaName = "edfi"
                    objects    = @(
                        @{ name = "School"; type = "table" },
                        @{ name = "AcademicWeek"; type = "table" }
                    )
                },
                @{
                    schemaName = "dms"
                    objects    = @(
                        @{ name = "GetMaxChangeVersion"; type = "function" },
                        @{ name = "Document"; type = "TABLE" },
                        @{ name = "EffectiveSchema"; type = "table" }
                    )
                }
            )
            principals = $Principal
        }
    }

    function script:New-ValidRestoreManifest {
        # Builds a fully valid version-1 restore manifest as an ordered hashtable. The
        # inventory hash is computed with the module's own canonical hash so shape tests
        # start from a passing baseline and mutate exactly one field at a time.
        param (
            [ValidateSet("postgresql", "mssql")]
            [string]$DatabaseEngine = "postgresql"
        )

        $inventory = New-TestInventory
        $manifest = [ordered]@{
            version                  = 1
            packageId                = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0"
            packageVersion           = "1.0.123"
            databaseEngine           = $DatabaseEngine
            templateKind             = "Minimal"
            dataStandardVersion      = "5.2.0"
            contentProfile           = "DmsDatastoreOnly"
            projects                 = @("edfi", "tpdm")
            apiSchemaFormatVersion   = "1.0.0"
            effectiveSchemaHash      = ("ab" * 32)
            resourceKeyCount         = 42
            resourceKeySeedHashB64   = [System.Convert]::ToBase64String([byte[]](1..32))
            relationalMappingVersion = "v2"
            engineVersion            = "16.8"
            documentJsonColumnType   = "jsonb"
            inventory                = $inventory
            inventorySha256          = (Get-CanonicalInventoryHash -Inventory $inventory)
            artifactFileName         = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0.sql"
            artifactSha256           = ("cd" * 32)
        }

        if ($DatabaseEngine -eq "mssql") {
            $manifest.packageId = "EdFi.Api.Minimal.Template.MsSql.5.2.0"
            $manifest.engineVersion = "17.0.900.7"
            $manifest.databaseCompatibilityLevel = 170
            $manifest.version = 2
            $manifest.mssqlPhysicalSchemaVersion = "v2"
            $manifest.documentJsonColumnType = "json"
            $manifest.artifactFileName = "EdFi.Api.Minimal.Template.MsSql.5.2.0.bak"
        }

        return $manifest
    }
}

Describe "Test-ReservedDatabaseName" {
    It "reports every reserved PostgreSQL system database, case-insensitively and whitespace-trimmed" {
        foreach ($name in @("postgres", "template0", "template1", "POSTGRES", "Template1", " postgres ")) {
            Test-ReservedDatabaseName -DatabaseEngine postgresql -DatabaseName $name | Should -BeTrue
        }
    }

    It "reports every reserved SQL Server system database, case-insensitively" {
        foreach ($name in @("master", "model", "msdb", "tempdb", "MASTER", "TempDb")) {
            Test-ReservedDatabaseName -DatabaseEngine mssql -DatabaseName $name | Should -BeTrue
        }
    }

    It "does not treat ordinary datastore names as reserved" {
        Test-ReservedDatabaseName -DatabaseEngine postgresql -DatabaseName "edfi_datamanagementservice" | Should -BeFalse
        Test-ReservedDatabaseName -DatabaseEngine mssql -DatabaseName "edfi_datamanagementservice" | Should -BeFalse
    }

    It "applies each engine's own denylist, not the union" {
        Test-ReservedDatabaseName -DatabaseEngine postgresql -DatabaseName "master" | Should -BeFalse
        Test-ReservedDatabaseName -DatabaseEngine mssql -DatabaseName "postgres" | Should -BeFalse
    }
}

Describe "Assert-SafeRestoreDatabaseName" {
    It "accepts a plain safe datastore name on both engines" {
        { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName "edfi_datamanagementservice" } | Should -Not -Throw
        { Assert-SafeRestoreDatabaseName -DatabaseEngine mssql -DatabaseName "edfi_datamanagementservice" } | Should -Not -Throw
    }

    It "rejects an empty or whitespace name" {
        { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName "" } | Should -Throw "*must not be empty*"
        { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName "   " } | Should -Throw "*must not be empty*"
    }

    It "rejects names outside the safe identifier charset" {
        foreach ($name in @("bad-name", "bad name", "x';DROP DATABASE d;--", "name`n")) {
            { Assert-SafeRestoreDatabaseName -DatabaseEngine mssql -DatabaseName $name } | Should -Throw "*unsupported characters*"
        }
    }

    It "rejects every reserved name for the selected engine even though the charset is valid" {
        foreach ($name in @("postgres", "template0", "template1", "TEMPLATE0")) {
            { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName $name } | Should -Throw "*reserved postgresql system database*"
        }
        foreach ($name in @("master", "model", "msdb", "tempdb", "Master")) {
            { Assert-SafeRestoreDatabaseName -DatabaseEngine mssql -DatabaseName $name } | Should -Throw "*reserved mssql system database*"
        }
    }

    It "PostgreSQL: accepts a 63-character name and rejects longer ones; SQL Server keeps its own limit" {
        { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName ("a" * 63) } | Should -Not -Throw
        foreach ($length in @(64, 100)) {
            { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName ("a" * $length) } |
                Should -Throw "*is $length characters long; PostgreSQL database names are limited to 63 characters*"
        }
        { Assert-SafeRestoreDatabaseName -DatabaseEngine mssql -DatabaseName ("a" * 64) } | Should -Not -Throw
    }

    It "names the caller-supplied purpose in the failure so a refusal identifies which selection was rejected" {
        { Assert-SafeRestoreDatabaseName -DatabaseEngine mssql -DatabaseName "master" -Purpose "restore target" } | Should -Throw "*restore target database name 'master' is a reserved*"
    }
}

Describe "New-RestoreGeneratedDatabaseName" {
    It "produces prefix plus a 12-hex-character unpredictable suffix" {
        $name = New-RestoreGeneratedDatabaseName -Prefix "edfi_dms_restore_scratch"
        $name | Should -Match '^edfi_dms_restore_scratch_[0-9a-f]{12}$'
    }

    It "produces a different name on each call" {
        (New-RestoreGeneratedDatabaseName -Prefix "edfi_test") | Should -Not -Be (New-RestoreGeneratedDatabaseName -Prefix "edfi_test")
    }

    It "rejects a prefix outside the lowercase safe charset" {
        { New-RestoreGeneratedDatabaseName -Prefix "Edfi_Bad" } | Should -Throw "*prefix*"
        { New-RestoreGeneratedDatabaseName -Prefix "1leading" } | Should -Throw "*prefix*"
        { New-RestoreGeneratedDatabaseName -Prefix "has-dash" } | Should -Throw "*prefix*"
    }

    It "rejects a prefix that would exceed the PostgreSQL identifier limit" {
        { New-RestoreGeneratedDatabaseName -Prefix ("a" * 60) } | Should -Throw "*63-character*"
    }

    It "provides the scratch and preflight product prefixes through dedicated wrappers" {
        (New-RestoreScratchDatabaseName) | Should -Match '^edfi_dms_restore_scratch_[0-9a-f]{12}$'
        (New-RestorePreflightDatabaseName) | Should -Match '^edfi_dms_restore_preflight_[0-9a-f]{12}$'
    }

    It "generates names that pass the safe-name assertion on both engines" {
        $name = New-RestorePreflightDatabaseName
        { Assert-SafeRestoreDatabaseName -DatabaseEngine postgresql -DatabaseName $name } | Should -Not -Throw
        { Assert-SafeRestoreDatabaseName -DatabaseEngine mssql -DatabaseName $name } | Should -Not -Throw
    }
}

Describe "Get-RestoreSchemaNameExclusion" {
    # The two purposes deliberately disagree on PostgreSQL "public" and SQL Server "dbo".
    # DumpDiscovery mirrors the existing template dump discovery: package contents are scoped
    # to discovered user schemas, so "public"/"dbo" are excluded. InventoryEnumeration feeds
    # the DMS-only content gates, which must SEE those always-present schemas so contamination
    # hidden inside them is visible; only allowlisted extension objects (pgcrypto, which the
    # Configuration Service may install in a shared database) are allowed there by the gate.
    It "excludes PostgreSQL 'public' from dump discovery, matching the existing template dump scope" {
        $exclusion = Get-RestoreSchemaNameExclusion -DatabaseEngine postgresql -Purpose DumpDiscovery
        $exclusion.ExcludedSchemaName | Should -Contain "public"
        $exclusion.ExcludedSchemaName | Should -Contain "information_schema"
        $exclusion.ExcludedSchemaNamePrefix | Should -Be @("pg_")
    }

    It "includes PostgreSQL 'public' in inventory enumeration so the DMS-only gate can see contamination there" {
        $exclusion = Get-RestoreSchemaNameExclusion -DatabaseEngine postgresql -Purpose InventoryEnumeration
        $exclusion.ExcludedSchemaName | Should -Not -Contain "public"
        $exclusion.ExcludedSchemaName | Should -Contain "information_schema"
        $exclusion.ExcludedSchemaNamePrefix | Should -Be @("pg_")
    }

    It "excludes SQL Server 'dbo' from dump discovery but includes it in inventory enumeration" {
        $dumpExclusion = Get-RestoreSchemaNameExclusion -DatabaseEngine mssql -Purpose DumpDiscovery
        $dumpExclusion.ExcludedSchemaName | Should -Contain "dbo"

        $inventoryExclusion = Get-RestoreSchemaNameExclusion -DatabaseEngine mssql -Purpose InventoryEnumeration
        $inventoryExclusion.ExcludedSchemaName | Should -Not -Contain "dbo"
    }

    It "always excludes sys and INFORMATION_SCHEMA, but guest and exactly the fixed-role schemas only while empty, never a db_ prefix" {
        foreach ($purpose in @("DumpDiscovery", "InventoryEnumeration")) {
            $exclusion = Get-RestoreSchemaNameExclusion -DatabaseEngine mssql -Purpose $purpose
            foreach ($builtIn in @("sys", "INFORMATION_SCHEMA")) {
                $exclusion.ExcludedSchemaName | Should -Contain $builtIn
            }
            foreach ($emptyBuiltIn in @("guest") + $script:MssqlFixedRoleSchemaNames) {
                $exclusion.ExcludedSchemaName | Should -Not -Contain $emptyBuiltIn -Because "a user object inside a built-in schema must stay visible"
                $exclusion.ExcludedWhenEmptySchemaName | Should -Contain $emptyBuiltIn
            }
            $exclusion.ExcludedWhenEmptySchemaName | Should -Not -Contain "db_custom"
            @($exclusion.ExcludedSchemaNamePrefix) | Should -BeNullOrEmpty
        }
    }
}

Describe "Get-RestoreDocumentJsonBaselineType" {
    It "pins the current physical DocumentJson baseline per engine" {
        Get-RestoreDocumentJsonBaselineType -DatabaseEngine postgresql | Should -Be "jsonb"
        Get-RestoreDocumentJsonBaselineType -DatabaseEngine mssql | Should -Be "json"
    }
}

Describe "ConvertTo-CanonicalInventoryJson" {
    It "serializes to the exact canonical form: sorted schemas, type-then-name sorted objects, lowercased types, principals always present" {
        $json = ConvertTo-CanonicalInventoryJson -Inventory (New-TestInventory)

        $json | Should -Be ('{"schemas":[' +
            '{"schemaName":"dms","objects":[{"name":"GetMaxChangeVersion","type":"function"},{"name":"Document","type":"table"},{"name":"EffectiveSchema","type":"table"}]},' +
            '{"schemaName":"edfi","objects":[{"name":"AcademicWeek","type":"table"},{"name":"School","type":"table"}]}' +
            '],"principals":[]}')
    }

    It "produces identical output regardless of input ordering" {
        $reordered = @{
            schemas    = @(
                @{
                    schemaName = "dms"
                    objects    = @(
                        @{ name = "EffectiveSchema"; type = "table" },
                        @{ name = "Document"; type = "table" },
                        @{ name = "GetMaxChangeVersion"; type = "FUNCTION" }
                    )
                },
                @{
                    schemaName = "edfi"
                    objects    = @(
                        @{ name = "AcademicWeek"; type = "table" },
                        @{ name = "School"; type = "table" }
                    )
                }
            )
            principals = @()
        }

        (ConvertTo-CanonicalInventoryJson -Inventory $reordered) | Should -Be (ConvertTo-CanonicalInventoryJson -Inventory (New-TestInventory))
    }

    It "accepts ConvertFrom-Json output (PSCustomObject) and produces the same canonical form as hashtable input" {
        $roundTripped = (New-TestInventory | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        (ConvertTo-CanonicalInventoryJson -Inventory $roundTripped) | Should -Be (ConvertTo-CanonicalInventoryJson -Inventory (New-TestInventory))
    }

    It "sorts principals ordinally" {
        $json = ConvertTo-CanonicalInventoryJson -Inventory (New-TestInventory -Principal @("zeta_reader", "alpha_writer"))
        $json.Contains('"principals":["alpha_writer","zeta_reader"]') | Should -BeTrue
    }

    It "escapes quotes, backslashes, and non-printable-ASCII characters deterministically" {
        $inventory = @{
            schemas = @(
                @{
                    schemaName = 'we"ird\schema'
                    objects    = @(@{ name = "nam`u{00E9}"; type = "table" })
                }
            )
        }

        $json = ConvertTo-CanonicalInventoryJson -Inventory $inventory
        # The e-acute input character must serialize as a lowercase four-digit unicode escape;
        # the expected text is concatenated so this test file itself stays ASCII.
        $expectedJson = '{"schemas":[{"schemaName":"we\"ird\\schema","objects":[{"name":"nam' + '\' + 'u00e9","type":"table"}]}],"principals":[]}'
        $json | Should -Be $expectedJson
    }

    It "throws on a duplicate schema name" {
        $inventory = @{
            schemas = @(
                @{ schemaName = "dms"; objects = @() },
                @{ schemaName = "dms"; objects = @() }
            )
        }
        { ConvertTo-CanonicalInventoryJson -Inventory $inventory } | Should -Throw "*duplicate schema entry 'dms'*"
    }

    It "throws on a duplicate (type, name) object pair, including across type casing" {
        $inventory = @{
            schemas = @(
                @{
                    schemaName = "dms"
                    objects    = @(
                        @{ name = "Document"; type = "table" },
                        @{ name = "Document"; type = "TABLE" }
                    )
                }
            )
        }
        { ConvertTo-CanonicalInventoryJson -Inventory $inventory } | Should -Throw "*duplicate object entry*"
    }

    It "throws on a duplicate or empty principal" {
        { ConvertTo-CanonicalInventoryJson -Inventory (New-TestInventory -Principal @("reader", "reader")) } | Should -Throw "*duplicate principal*"
        { ConvertTo-CanonicalInventoryJson -Inventory (New-TestInventory -Principal @(" ")) } | Should -Throw "*empty principal*"
    }

    It "throws when the schemas array or a required entry field is missing" {
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ principals = @() }) } | Should -Throw "*missing the required 'schemas'*"
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ schemaName = "dms"; objects = @(); extra = 1 }) }) } | Should -Not -Throw
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ objects = @() }) }) } | Should -Throw "*without a non-empty 'schemaName'*"
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ schemaName = "dms"; objects = @(@{ name = "x" }) }) }) } | Should -Throw "*both a non-empty 'name' and 'type'*"
    }

    It "rejects a scalar or singleton-object schemas value: the contract requires a real JSON array" {
        $singletonObject = @{ schemas = @{ schemaName = "dms"; objects = @() } }
        { ConvertTo-CanonicalInventoryJson -Inventory $singletonObject } | Should -Throw "*'schemas' must be a JSON array*"

        # And after a JSON round trip, where the singleton is a PSCustomObject.
        $roundTripped = ($singletonObject | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        { ConvertTo-CanonicalInventoryJson -Inventory $roundTripped } | Should -Throw "*'schemas' must be a JSON array*"
    }

    It "rejects a schema entry with a missing, null, or non-array objects value" {
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ schemaName = "dms" }) }) } |
            Should -Throw "*schema 'dms' is missing its 'objects' array*"
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ schemaName = "dms"; objects = $null }) }) } |
            Should -Throw "*schema 'dms' is missing its 'objects' array*"
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ schemaName = "dms"; objects = @{ name = "x"; type = "table" } }) }) } |
            Should -Throw "*schema 'dms' 'objects' must be a JSON array*"
    }

    It "rejects a scalar principals value and null entries" {
        $scalarPrincipals = @{
            schemas    = @(@{ schemaName = "dms"; objects = @() })
            principals = "reader"
        }
        { ConvertTo-CanonicalInventoryJson -Inventory $scalarPrincipals } | Should -Throw "*'principals' must be a JSON array*"

        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @($null) }) } | Should -Throw "*null schema entry*"
        { ConvertTo-CanonicalInventoryJson -Inventory (@{ schemas = @(@{ schemaName = "dms"; objects = @($null) }) }) } |
            Should -Throw "*null object entry*"
        # Built untyped: a [string[]] helper parameter would coerce $null into "".
        $nullPrincipal = @{ schemas = @(@{ schemaName = "dms"; objects = @() }); principals = @($null) }
        { ConvertTo-CanonicalInventoryJson -Inventory $nullPrincipal } | Should -Throw "*null principal entry*"
    }
}

Describe "Get-CanonicalInventoryHash" {
    It "is the lowercase-hex SHA-256 of the canonical JSON's UTF-8 bytes" {
        $inventory = New-TestInventory
        $expectedBytes = [System.Security.Cryptography.SHA256]::HashData(
            [System.Text.Encoding]::UTF8.GetBytes((ConvertTo-CanonicalInventoryJson -Inventory $inventory)))
        $expectedHash = [System.Convert]::ToHexString($expectedBytes).ToLowerInvariant()

        Get-CanonicalInventoryHash -Inventory $inventory | Should -Be $expectedHash
    }

    It "changes when any inventory entry changes" {
        $baseline = Get-CanonicalInventoryHash -Inventory (New-TestInventory)
        Get-CanonicalInventoryHash -Inventory (New-TestInventory -Principal @("reader")) | Should -Not -Be $baseline
    }
}

Describe "Assert-RestoreManifestShape" {
    It "accepts a fully valid PostgreSQL manifest" {
        { Assert-RestoreManifestShape -Manifest (New-ValidRestoreManifest -DatabaseEngine postgresql) } | Should -Not -Throw
    }

    It "accepts a fully valid MSSQL manifest" {
        { Assert-RestoreManifestShape -Manifest (New-ValidRestoreManifest -DatabaseEngine mssql) } | Should -Not -Throw
    }

    It "rejects legacy MSSQL before restore" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.version = 1
        $manifest.Remove("mssqlPhysicalSchemaVersion")
        $manifest.documentJsonColumnType = "nvarchar(max)"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*reprovision*"
    }

    It "rejects invalid MSSQL physical facts" -ForEach @(
        @{ Field = "mssqlPhysicalSchemaVersion"; Value = $null }
        @{ Field = "mssqlPhysicalSchemaVersion"; Value = "V2" }
        @{ Field = "mssqlPhysicalSchemaVersion"; Value = @("v2") }
        @{ Field = "documentJsonColumnType"; Value = "nvarchar(max)" }
        @{ Field = "engineVersion"; Value = "16.0.900.7" }
        @{ Field = "engineVersion"; Value = "unknown" }
    ) {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest[$Field] = $Value
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*$Field*"
    }

    It "requires the physical version member under its exact wire name" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $json = ($manifest | ConvertTo-Json -Depth 10).Replace('"mssqlPhysicalSchemaVersion"', '"MSSQLPhysicalSchemaVersion"')
        { Read-RestoreManifest -DatabaseEngine mssql -Content $json -Path "restore-manifest.json" } |
            Should -Throw "*MSSQLPhysicalSchemaVersion*not part of the format-2 contract*"
    }

    It "accepts a PostgreSQL format-1 manifest with an extra MSSQL version field" {
        $manifest = New-ValidRestoreManifest
        $manifest.mssqlPhysicalSchemaVersion = $null
        $json = $manifest | ConvertTo-Json -Depth 10
        $result = Read-RestoreManifest -DatabaseEngine postgresql -Content $json -Path "restore-manifest.json"
        $result.version | Should -Be 1
        $result.databaseEngine | Should -Be "postgresql"
    }

    It "rejects a valid manifest for a different engine" {
        $json = New-ValidRestoreManifest -DatabaseEngine mssql | ConvertTo-Json -Depth 10
        { Read-RestoreManifest -DatabaseEngine postgresql -Content $json -Path "restore-manifest.json" } |
            Should -Throw "*declares databaseEngine 'mssql' but this restore selected 'postgresql'*"
    }

    It "accepts the same manifest after a JSON round trip (PSCustomObject input)" {
        $roundTripped = (New-ValidRestoreManifest -DatabaseEngine mssql | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        { Assert-RestoreManifestShape -Manifest $roundTripped } | Should -Not -Throw
    }

    It "rejects a manifest missing any required field, naming the field" {
        $requiredFields = @(
            "version", "packageId", "packageVersion", "databaseEngine", "templateKind",
            "dataStandardVersion", "contentProfile", "projects", "apiSchemaFormatVersion",
            "effectiveSchemaHash", "resourceKeyCount", "resourceKeySeedHashB64",
            "relationalMappingVersion", "engineVersion", "documentJsonColumnType",
            "inventory", "inventorySha256", "artifactFileName", "artifactSha256"
        )
        foreach ($field in $requiredFields) {
            $manifest = New-ValidRestoreManifest
            $manifest.Remove($field)
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'$field'*" -Because "field '$field' is required"
        }
    }

    It "rejects a non-integer or unsupported manifest version" {
        $manifest = New-ValidRestoreManifest
        $manifest.version = "1"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'version' must be an integer*"

        $manifest = New-ValidRestoreManifest
        $manifest.version = 2
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*only version 1 is supported*"
    }

    It "rejects an unknown databaseEngine and a wrongly cased one" {
        foreach ($engine in @("oracle", "PostgreSQL", "MSSQL")) {
            $manifest = New-ValidRestoreManifest
            $manifest.databaseEngine = $engine
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'databaseEngine' must be exactly*"
        }
    }

    It "rejects an unknown templateKind and a wrongly cased one" {
        foreach ($kind in @("Full", "minimal", "POPULATED")) {
            $manifest = New-ValidRestoreManifest
            $manifest.templateKind = $kind
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'templateKind' must be exactly*"
        }
    }

    It "rejects any contentProfile other than the exact DmsDatastoreOnly literal" {
        foreach ($contentProfileValue in @("dmsdatastoreonly", "Everything", "DmsDatastoreOnly ")) {
            $manifest = New-ValidRestoreManifest
            $manifest.contentProfile = $contentProfileValue
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'contentProfile' must be exactly 'DmsDatastoreOnly'*"
        }
    }

    It "rejects a scalar projects value: the contract requires a real JSON array" {
        $manifest = New-ValidRestoreManifest
        $manifest.projects = "edfi"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'projects' must be a non-empty JSON array*"

        # The same strictness must hold after a JSON round trip (PSCustomObject input).
        $roundTripped = ($manifest | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        { Assert-RestoreManifestShape -Manifest $roundTripped } | Should -Throw "*'projects' must be a non-empty JSON array*"
    }

    It "rejects an empty, duplicate-bearing, or non-string projects array" {
        $manifest = New-ValidRestoreManifest
        $manifest.projects = @()
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'projects' must be a non-empty JSON array*"

        $manifest = New-ValidRestoreManifest
        $manifest.projects = @("edfi", "EDFI")
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*duplicate entry*"

        $manifest = New-ValidRestoreManifest
        $manifest.projects = @("edfi", 5)
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*not a non-empty JSON string*"
    }

    It "rejects hash fields that are not 64-character lowercase hex, including a trailing newline" {
        foreach ($field in @("effectiveSchemaHash", "inventorySha256", "artifactSha256")) {
            $manifest = New-ValidRestoreManifest
            $manifest[$field] = ("AB" * 32)
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'$field' must be a 64-character lowercase hex*"

            $manifest = New-ValidRestoreManifest
            $manifest[$field] = "abc123"
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'$field' must be a 64-character lowercase hex*"

            # \z anchoring: the .NET $ anchor would tolerate a single trailing newline.
            $manifest = New-ValidRestoreManifest
            $manifest[$field] = ("ab" * 32) + "`n"
            { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'$field' must be a 64-character lowercase hex*"
        }
    }

    It "rejects a non-positive or non-integer resourceKeyCount" {
        $manifest = New-ValidRestoreManifest
        $manifest.resourceKeyCount = 0
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'resourceKeyCount' must be a positive integer*"

        $manifest = New-ValidRestoreManifest
        $manifest.resourceKeyCount = "42"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'resourceKeyCount' must be a positive integer*"
    }

    It "rejects a resourceKeySeedHashB64 that is not base64 or not 32 bytes" {
        $manifest = New-ValidRestoreManifest
        $manifest.resourceKeySeedHashB64 = "not base64!!"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*not valid base64*"

        $manifest = New-ValidRestoreManifest
        $manifest.resourceKeySeedHashB64 = [System.Convert]::ToBase64String([byte[]](1..16))
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*exactly 32 bytes*"
    }

    It "requires databaseCompatibilityLevel for mssql and forbids it for postgresql" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.Remove("databaseCompatibilityLevel")
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'databaseCompatibilityLevel' is required for mssql*"

        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.databaseCompatibilityLevel = 80
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'databaseCompatibilityLevel' is required for mssql*"

        $manifest = New-ValidRestoreManifest -DatabaseEngine postgresql
        $manifest.databaseCompatibilityLevel = 160
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*must be omitted or null for postgresql*"
    }

    It "rejects a manifest whose recomputed canonical inventory hash differs from inventorySha256" {
        $manifest = New-ValidRestoreManifest
        $manifest.inventorySha256 = ("00" * 32)
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*internally inconsistent*"
    }

    It "rejects an artifactFileName carrying path separators or the wrong extension for the engine" {
        $manifest = New-ValidRestoreManifest
        $manifest.artifactFileName = "nested/dump.sql"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*'artifactFileName' contains unsupported characters*"

        $manifest = New-ValidRestoreManifest -DatabaseEngine postgresql
        $manifest.artifactFileName = "backup.bak"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*must end with '.sql' for databaseEngine 'postgresql'*"

        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.artifactFileName = "dump.sql"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*must end with '.bak' for databaseEngine 'mssql'*"
    }
}

Describe "Read-RestoreManifest" {
    It "reads the CMS SQL Server fixture and rejects an array-valued inventory name with the same contents" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $manifest = Read-RestoreManifest -DatabaseEngine mssql -Path $fixture
        $manifest.inventorySha256 | Should -BeExactly ([IO.File]::ReadAllText((Join-Path (Split-Path $fixture) "inventory.sha256")).Trim())
        $text = [IO.File]::ReadAllText($fixture)
        $invalid = $text.Replace('"name": "Document"', '"name": ["Document"]')
        { Read-RestoreManifest -DatabaseEngine mssql -Path $fixture -Content $invalid } | Should -Throw "*name*JSON string*"
    }

    It "retains PostgreSQL format-1 enumeration of empty compatibility and singleton scalar fields" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine postgresql
        $manifest.databaseCompatibilityLevel = @()
        $manifest.templateKind = @("Minimal")
        $manifest.version = @(1)
        $json = $manifest | ConvertTo-Json -Depth 10
        $parsed = Read-RestoreManifest -DatabaseEngine postgresql -Path "restore-manifest.json" -Content $json
        $parsed.databaseEngine | Should -BeExactly "postgresql"
        $parsed.templateKind[0] | Should -BeExactly "Minimal"
    }

    It "requires native SQL Server scalar field kinds even when the legacy reader unwraps singletons" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.templateKind = @("Minimal")
        { Read-RestoreManifest -DatabaseEngine mssql -Path "restore-manifest.json" -Content ($manifest | ConvertTo-Json -Depth 10) } |
            Should -Throw "*templateKind*"
    }

    It "rejects a singleton array root around the SQL Server format-2 fixture" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $json = "[" + [IO.File]::ReadAllText($fixture) + "]"
        { Read-RestoreManifest -DatabaseEngine mssql -Path $fixture -Content $json } | Should -Throw "*root*JSON object*"
    }

    It "rejects case-variant and unknown SQL Server format-2 members" -ForEach @(
        @{ Case = "case-variant required member"; From = '"version": 2'; To = '"Version": 2' }
        @{ Case = "unknown member"; From = '"version": 2'; To = '"version": 2, "unexpected": "x"' }
    ) {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $json = [IO.File]::ReadAllText($fixture)
        $json.Contains($From) | Should -BeTrue
        $json = $json.Replace($From, $To)
        { Read-RestoreManifest -DatabaseEngine mssql -Path $fixture -Content $json } | Should -Throw "*not part of the format-2 contract*"
    }

    It "rejects unknown SQL Server inventory members before canonical hashing" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.inventory["unexpected"] = 1
        $json = $manifest | ConvertTo-Json -Depth 20
        { Read-RestoreManifest -DatabaseEngine mssql -Path "restore-manifest.json" -Content $json } | Should -Throw "*inventory*not part of the format-2 contract*"
    }

    It "rejects unknown SQL Server nested schema and object members before canonical hashing" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.inventory.schemas[0]["unexpected"] = 1
        $manifest.inventory.schemas[0].objects[0]["unexpected"] = 1
        $json = $manifest | ConvertTo-Json -Depth 20
        { Read-RestoreManifest -DatabaseEngine mssql -Path "restore-manifest.json" -Content $json } | Should -Throw "*inventory*not part of the format-2 contract*"
    }

    It "rejects singleton array schema names in SQL Server inventories before canonical hashing" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest.inventory.schemas[0].schemaName = @($manifest.inventory.schemas[0].schemaName)
        $json = $manifest | ConvertTo-Json -Depth 20
        { Read-RestoreManifest -DatabaseEngine mssql -Path "restore-manifest.json" -Content $json } | Should -Throw "*schemaName*JSON string*"
    }

    It "rejects case-variant nested SQL Server inventory members before canonical hashing" -ForEach @(
        @{ From = '"schemaName"'; To = '"SchemaName"'; Expected = "*inventory schema entry*not part of the format-2 contract*" }
        @{ From = '"type"'; To = '"Type"'; Expected = "*inventory object entry*not part of the format-2 contract*" }
    ) {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $json = [IO.File]::ReadAllText($fixture)
        $json.Contains($From) | Should -BeTrue
        $json = $json.Replace($From, $To)
        { Read-RestoreManifest -DatabaseEngine mssql -Path $fixture -Content $json } | Should -Throw $Expected
    }

    It "rejects Int32 overflow in SQL Server numeric fields before restore" -ForEach @(
        @{ Field = "resourceKeyCount"; Value = [long]2147483648; Expected = "*resourceKeyCount*positive integer*" }
        @{ Field = "databaseCompatibilityLevel"; Value = [long]2147483648; Expected = "*databaseCompatibilityLevel*integer SQL Server compatibility level*" }
    ) {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest[$Field] = $Value
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw $Expected
    }

    It "preserves PostgreSQL format-1 resource counts above Int32" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine postgresql
        $manifest.resourceKeyCount = [long]2147483648
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Not -Throw
    }

    It "rejects malformed Unicode in SQL Server string leaves" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $json = [IO.File]::ReadAllText($fixture).Replace('"engineVersion": "17.0.900.7"', '"engineVersion": "17.0.900.7\uD800"')
        { Read-RestoreManifest -DatabaseEngine mssql -Path $fixture -Content $json } | Should -Throw "*not valid JSON*"
    }

    It "checks SQL Server dictionary key sets through the dictionary enumerator" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $manifest["Keys"] = @($manifest.Keys)
        $manifest["unexpected"] = "x"
        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Throw "*not part of the format-2 contract*"
    }

    It "preserves PostgreSQL format-1 singleton array handling" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.postgresql.json"
        $json = "[" + [IO.File]::ReadAllText($fixture) + "]"
        (Read-RestoreManifest -DatabaseEngine postgresql -Path $fixture -Content $json).databaseEngine | Should -BeExactly "postgresql"
    }

    It "preserves PostgreSQL format-1 singleton root and version array handling together" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.postgresql.json"
        $json = [IO.File]::ReadAllText($fixture).Replace('"version": 1', '"version": [1]')
        $json = "[" + $json + "]"
        (Read-RestoreManifest -DatabaseEngine postgresql -Path $fixture -Content $json).databaseEngine | Should -BeExactly "postgresql"
    }

    It "preserves PostgreSQL format-1 nested ignored fields up to ConvertFrom-Json's legacy depth" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.postgresql.json"
        $nested = ("[" * 70) + "0" + ("]" * 70)
        $json = [IO.File]::ReadAllText($fixture).Replace('"version": 1,', '"version": 1, "ignored": ' + $nested + ',')
        (Read-RestoreManifest -DatabaseEngine postgresql -Path $fixture -Content $json).databaseEngine | Should -BeExactly "postgresql"
    }

    It "preserves PostgreSQL format-1 parsing of <Case>" -ForEach @(
        @{ Case = "an unrelated repeated field"; Value = '"engineVersion": "18", "engineVersion": "18.1"' }
        @{ Case = "a comment"; Value = '/* PostgreSQL engine */ "engineVersion": "18.1"' }
        @{ Case = "a single-quoted value"; Value = '"engineVersion": ''18.1''' }
        @{ Case = "an apostrophe in a comment beside a single-quoted value"; Value = '/* DMS''s template */ "engineVersion": ''18.1''' }
    ) {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.postgresql.json"
        $original = [IO.File]::ReadAllText($fixture)
        $original.Contains('"engineVersion": "18.1"') | Should -BeTrue
        $json = $original.Replace('"engineVersion": "18.1"', $Value)
        (Read-RestoreManifest -DatabaseEngine postgresql -Path $fixture -Content $json).engineVersion | Should -BeExactly "18.1"
    }

    It "preserves escaped apostrophes in PostgreSQL format-1 single-quoted legacy values" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.postgresql.json"
        $original = [IO.File]::ReadAllText($fixture)
        $apostrophe = [char]39
        $replacement = '"engineVersion": "18.1", "legacyNote": ' + $apostrophe + 'DMS\' + $apostrophe + 's template' + $apostrophe
        $json = $original.Replace('"engineVersion": "18.1"', $replacement)

        (Read-RestoreManifest -DatabaseEngine postgresql -Path $fixture -Content $json).engineVersion | Should -BeExactly "18.1"
    }

    It "requires the PostgreSQL reader to reject a SQL Server manifest" {
        $manifest = New-ValidRestoreManifest -DatabaseEngine mssql
        $json = $manifest | ConvertTo-Json -Depth 20
        { Read-RestoreManifest -DatabaseEngine postgresql -Path "restore-manifest.json" -Content $json } |
            Should -Throw "*declares databaseEngine 'mssql'*selected 'postgresql'*"
    }

    It "rejects duplicate SQL Server manifest members before materialization" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.mssql.json"
        $json = [IO.File]::ReadAllText($fixture).Replace('"version": 2', '"version": 1, "version": 2')
        { Read-RestoreManifest -DatabaseEngine mssql -Path $fixture -Content $json } | Should -Throw "*duplicate member*"
    }

    It "reads a SQL Server manifest with optional UTF-8 BOM (<Encoding>)" -ForEach @(
        @{ Encoding = "utf8" },
        @{ Encoding = "utf8BOM" }
    ) {
        $manifestPath = Join-Path $TestDrive "restore-manifest.json"
        New-ValidRestoreManifest -DatabaseEngine mssql | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding $Encoding

        $manifest = Read-RestoreManifest -DatabaseEngine mssql -Path $manifestPath
        $manifest.packageId | Should -Be "EdFi.Api.Minimal.Template.MsSql.5.2.0"
        $manifest.templateKind | Should -Be "Minimal"
    }

    It "rejects non-UTF-8 SQL Server manifest files" {
        $manifestPath = Join-Path $TestDrive "non-utf8-restore-manifest.json"
        $json = New-ValidRestoreManifest -DatabaseEngine mssql | ConvertTo-Json -Depth 10
        Set-Content -LiteralPath $manifestPath -Value $json -Encoding unicode
        { Read-RestoreManifest -DatabaseEngine mssql -Path $manifestPath } | Should -Throw "*strict UTF-8*"

        $bytes = [System.Text.Encoding]::UTF8.GetBytes($json.Replace('"Minimal"', '"M#nimal"'))
        $bytes[[Array]::IndexOf($bytes, [byte]35)] = 0xFF
        [System.IO.File]::WriteAllBytes($manifestPath, $bytes)
        { Read-RestoreManifest -DatabaseEngine mssql -Path $manifestPath } | Should -Throw "*strict UTF-8*"
    }

    It "fails with restore-eligibility guidance when the manifest file is absent (legacy package)" {
        { Read-RestoreManifest -DatabaseEngine mssql -Path (Join-Path $TestDrive "missing.json") } | Should -Throw "*not eligible for restore*"
    }

    It "fails on an empty or malformed manifest file" {
        $emptyPath = Join-Path $TestDrive "empty.json"
        Set-Content -LiteralPath $emptyPath -Value "" -Encoding utf8 -NoNewline
        { Read-RestoreManifest -DatabaseEngine mssql -Path $emptyPath } | Should -Throw "*is empty*"

        $malformedPath = Join-Path $TestDrive "malformed.json"
        Set-Content -LiteralPath $malformedPath -Value "{ not json" -Encoding utf8
        { Read-RestoreManifest -DatabaseEngine mssql -Path $malformedPath } | Should -Throw "*not valid JSON*"
    }
}

Describe "ConvertFrom-MssqlBackupFileList" {
    It "collects every data and log logical name, skipping blank and short rows" {
        $fileList = ConvertFrom-MssqlBackupFileList -BackupFileName "backup.bak" -FileListOutput @(
            "",
            "MyDb|/var/opt/mssql/data/MyDb.mdf|D|PRIMARY",
            "shortrow",
            "MyDb2|/var/opt/mssql/data/MyDb2.ndf|D|SECONDARY",
            "MyDb_log|/var/opt/mssql/data/MyDb_log.ldf|L|NULL",
            "MyDb_log2|/var/opt/mssql/data/MyDb_log2.ldf|L|NULL"
        )

        $fileList.DataLogicalNames | Should -Be @("MyDb", "MyDb2")
        $fileList.LogLogicalNames | Should -Be @("MyDb_log", "MyDb_log2")
    }

    It "throws the file-list diagnostic, naming the backup, when output is null, empty, or one-sided" {
        { ConvertFrom-MssqlBackupFileList -BackupFileName "b.bak" -FileListOutput $null } | Should -Throw "*Could not determine the data and log logical file names from backup 'b.bak'*"
        { ConvertFrom-MssqlBackupFileList -BackupFileName "b.bak" -FileListOutput @() } | Should -Throw "*Could not determine*"
        { ConvertFrom-MssqlBackupFileList -BackupFileName "b.bak" -FileListOutput @("OnlyData|/p|D|X") } | Should -Throw "*Could not determine*"
        { ConvertFrom-MssqlBackupFileList -BackupFileName "b.bak" -FileListOutput @("OnlyLog|/p|L|X") } | Should -Throw "*Could not determine*"
    }

    It "refuses a backup holding a <Case> file, which no MOVE clause would relocate" -ForEach @(
        @{ Case = "FILESTREAM (S)"; Row = "MyDb_fs|/var/opt/mssql/data/MyDb_fs|S|FsGroup"; Type = "S"; LogicalName = "MyDb_fs" }
        @{ Case = "full-text catalog (F)"; Row = "MyDb_ft|/var/opt/mssql/data/MyDb_ft|F|NULL"; Type = "F"; LogicalName = "MyDb_ft" }
    ) {
        { ConvertFrom-MssqlBackupFileList -BackupFileName "b.bak" -FileListOutput @(
                "MyDb|/var/opt/mssql/data/MyDb.mdf|D|PRIMARY",
                $Row,
                "MyDb_log|/var/opt/mssql/data/MyDb_log.ldf|L|NULL"
            ) } |
            Should -Throw "Backup 'b.bak' contains file '$LogicalName' of unsupported type '$Type'. Only data (D) and log (L) files can be restored*"
    }
}

Describe "New-MssqlRestoreMoveClause" {
    It "keeps the plain database-derived names for the primary data file and first log" {
        $clauses = New-MssqlRestoreMoveClause -DatabaseName "testdb" -DataLogicalNames @("MyDb") -LogLogicalNames @("MyDb_log") -BackupFileName "backup.bak"
        $clauses | Should -Be @(
            "MOVE N'MyDb' TO N'/var/opt/mssql/data/testdb.mdf'",
            "MOVE N'MyDb_log' TO N'/var/opt/mssql/data/testdb_log.ldf'"
        )
    }

    It "suffixes every additional file with its own logical name (multi-file golden)" {
        $clauses = New-MssqlRestoreMoveClause -DatabaseName "testdb" `
            -DataLogicalNames @("MyDb", "MyDb2") `
            -LogLogicalNames @("MyDb_log", "MyDb_log2") `
            -BackupFileName "backup.bak"

        $clauses | Should -Be @(
            "MOVE N'MyDb' TO N'/var/opt/mssql/data/testdb.mdf'",
            "MOVE N'MyDb2' TO N'/var/opt/mssql/data/testdb_MyDb2.ndf'",
            "MOVE N'MyDb_log' TO N'/var/opt/mssql/data/testdb_log.ldf'",
            "MOVE N'MyDb_log2' TO N'/var/opt/mssql/data/testdb_MyDb_log2.ldf'"
        )
    }

    It "escapes single quotes in a primary logical name inside the N'' literal" {
        $clauses = New-MssqlRestoreMoveClause -DatabaseName "testdb" -DataLogicalNames @("My'Db") -LogLogicalNames @("MyDb_log") -BackupFileName "backup.bak"
        $clauses[0] | Should -Be "MOVE N'My''Db' TO N'/var/opt/mssql/data/testdb.mdf'"
    }

    It "rejects an additional data or log logical name outside the safe path charset" {
        { New-MssqlRestoreMoveClause -DatabaseName "testdb" -DataLogicalNames @("MyDb", "bad'name") -LogLogicalNames @("MyDb_log") -BackupFileName "b.bak" } |
            Should -Throw "*Data file logical name*contains unsupported characters*"
        { New-MssqlRestoreMoveClause -DatabaseName "testdb" -DataLogicalNames @("MyDb") -LogLogicalNames @("MyDb_log", "bad log") -BackupFileName "b.bak" } |
            Should -Throw "*Log file logical name*contains unsupported characters*"
    }

    It "rejects an additional logical name with a trailing newline (\z anchoring)" {
        { New-MssqlRestoreMoveClause -DatabaseName "testdb" -DataLogicalNames @("MyDb", "MyDb2`n") -LogLogicalNames @("MyDb_log") -BackupFileName "b.bak" } |
            Should -Throw "*Data file logical name*contains unsupported characters*"
    }

    It "rejects an unsafe database name" {
        { New-MssqlRestoreMoveClause -DatabaseName "bad-db" -DataLogicalNames @("d") -LogLogicalNames @("l") -BackupFileName "b.bak" } |
            Should -Throw "*Database name 'bad-db' contains unsupported characters*"
    }
}

Describe "Compare-RestoreObjectInventory" {
    BeforeAll {
        function script:New-CompareInventory {
            param(
                [hashtable]$SchemaObject = @{ dms = @("Document"); edfi = @("School") },
                [string[]]$Principal = @()
            )

            $schemas = foreach ($schemaName in ($SchemaObject.Keys | Sort-Object)) {
                @{
                    schemaName = $schemaName
                    objects    = @($SchemaObject[$schemaName] | ForEach-Object { @{ name = $_; type = "table" } })
                }
            }
            return @{ schemas = @($schemas); principals = [string[]]$Principal }
        }
    }

    It "matches identical inventories regardless of catalog ordering" {
        $expected = New-CompareInventory -SchemaObject @{ dms = @("Document", "EffectiveSchema"); edfi = @("School") }
        $actual = New-CompareInventory -SchemaObject @{ edfi = @("School"); dms = @("EffectiveSchema", "Document") }

        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $expected -ActualInventory $actual
        $verdict.IsMatch | Should -BeTrue
        @($verdict.ExtraObjects) | Should -BeNullOrEmpty
        @($verdict.MissingObjects) | Should -BeNullOrEmpty
    }

    It "reports an extra object by qualified name and type, in <SchemaName>" -ForEach @(
        @{ SchemaName = "dms" }
        @{ SchemaName = "edfi" }
    ) {
        $expected = New-CompareInventory
        $contaminated = New-CompareInventory
        $targetSchema = @($contaminated.schemas | Where-Object { $_.schemaName -eq $SchemaName })[0]
        $targetSchema.objects += @{ name = "ExtraTable"; type = "table" }

        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $expected -ActualInventory $contaminated
        $verdict.IsMatch | Should -BeFalse
        @($verdict.ExtraObjects) | Should -Be @("$SchemaName.ExtraTable (table)")
        @($verdict.MissingObjects) | Should -BeNullOrEmpty
    }

    It "reports a missing object and distinguishes it from an extra one" {
        $expected = New-CompareInventory -SchemaObject @{ dms = @("Document", "Required") }
        $actual = New-CompareInventory -SchemaObject @{ dms = @("Document", "Surprise") }

        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $expected -ActualInventory $actual
        $verdict.IsMatch | Should -BeFalse
        @($verdict.ExtraObjects) | Should -Be @("dms.Surprise (table)")
        @($verdict.MissingObjects) | Should -Be @("dms.Required (table)")
    }

    It "treats a type change as both an extra and a missing object" {
        $expected = New-CompareInventory -SchemaObject @{ dms = @("Document") }
        $actual = @{ schemas = @(@{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "view" }) }); principals = [string[]]@() }

        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $expected -ActualInventory $actual
        $verdict.IsMatch | Should -BeFalse
        @($verdict.ExtraObjects) | Should -Be @("dms.Document (view)")
        @($verdict.MissingObjects) | Should -Be @("dms.Document (table)")
    }

    It "reports schema-level differences separately" {
        $expected = New-CompareInventory -SchemaObject @{ dms = @("Document") }
        $actual = New-CompareInventory -SchemaObject @{ dms = @("Document"); smuggled = @() }

        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $expected -ActualInventory $actual
        $verdict.IsMatch | Should -BeFalse
        @($verdict.ExtraSchemas) | Should -Be @("smuggled")
        @($verdict.MissingSchemas) | Should -BeNullOrEmpty
    }

    It "ignores principals: this comparison is object-level only" {
        # A backup legitimately carries principals a freshly provisioned database does not, and
        # the DMS-only gate already judges them; including them here would false-positive.
        $expected = New-CompareInventory
        $actual = New-CompareInventory -Principal @("copied_user")

        (Compare-RestoreObjectInventory -ExpectedInventory $expected -ActualInventory $actual).IsMatch |
            Should -BeTrue
    }
}

Describe "Get-PostgresqlRestoreGlobalRoleSql" {
    It "ensures the locked-down enqueue-owner role idempotently and refuses a compromised pre-existing role" {
        $roleSql = Get-PostgresqlRestoreGlobalRoleSql

        # Idempotency guard: existence is probed before creation.
        $roleSql.Contains("pg_catalog.to_regrole('edfi_dms_enqueue_owner')") | Should -BeTrue
        # Creation is fully locked down.
        $roleSql.Contains('CREATE ROLE "edfi_dms_enqueue_owner" WITH NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS') | Should -BeTrue
        # A pre-existing role that is not locked down, or that holds privilege-bearing
        # memberships, raises instead of being silently reused.
        ([regex]::Matches($roleSql, "RAISE EXCEPTION")).Count | Should -Be 2
        $roleSql.Contains("rolcanlogin OR roles.rolinherit OR roles.rolsuper") | Should -BeTrue
        $roleSql.Contains("admin_option OR memberships.inherit_option OR memberships.set_option") | Should -BeTrue
    }

    It "grants the restoring login SET-only membership after both refusals, unless it can already SET ROLE" {
        $roleSql = Get-PostgresqlRestoreGlobalRoleSql
        $guard = "IF NOT pg_catalog.pg_has_role(SESSION_USER, 'edfi_dms_enqueue_owner', 'SET') THEN"
        $grant = 'GRANT "edfi_dms_enqueue_owner" TO SESSION_USER WITH SET TRUE, INHERIT FALSE, ADMIN FALSE;'

        ([regex]::Matches($roleSql, [regex]::Escape($guard))).Count | Should -Be 1
        ([regex]::Matches($roleSql, [regex]::Escape($grant))).Count | Should -Be 1

        # The guarded grant is a block of its own after the existing checks close, so a
        # compromised pre-existing role raises before any membership is granted.
        $lines = @($roleSql -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $lastRefusal = [array]::LastIndexOf($lines, @($lines | Where-Object { $_ -like "RAISE EXCEPTION *" })[-1])
        $lastRefusal | Should -BeGreaterThan -1
        $lines[($lastRefusal + 1)..($lines.Count - 1)] | Should -Be @(
            'END IF;',
            $guard,
            $grant,
            'END IF;',
            'END',
            '$$;'
        )
    }
}

Describe "PostgreSQL template ownership finalization" {
    It "reads, from the dumped schemas only, every schema, relation, function, and standalone type the dumping administrator does not own" {
        $sql = Get-PostgresqlTemplateOwnershipQuerySql -SchemaName @("dms", "edfi")

        $sql | Should -BeLike "*WHERE x.ns IN ('dms', 'edfi') AND x.owner <> (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user)*"
        foreach ($catalog in @("pg_namespace", "pg_class", "pg_proc", "pg_type")) {
            $sql | Should -BeLike "*FROM pg_catalog.$catalog *"
        }
        # Identities are quoted by the server and come last, so a quoted name may hold the separator.
        $sql | Should -BeLike "*pg_catalog.format('%I.%I(%s)', n.nspname, p.proname, pg_catalog.pg_get_function_identity_arguments(p.oid))*"
        $sql | Should -BeLike "SELECT x.kind || '|' || pg_catalog.pg_get_userbyid(x.owner) || '|' || x.identity FROM (*"
    }

    It "refuses a schema name outside the safe identifier charset" {
        { Get-PostgresqlTemplateOwnershipQuerySql -SchemaName @("dms", "edfi');--") } | Should -Throw "*Dumped schema name*unsupported characters*"
    }

    It "restores the enqueue owner of each SECURITY DEFINER function inside a temporary CREATE grant on dms, quoting the role" {
        $sql = ConvertTo-PostgresqlTemplateOwnershipFinalizationSql -OwnershipRow @(
            'function|edfi_dms_enqueue_owner|dms."TF_Document_EnqueueProjectionInsert"()',
            '',
            'function|edfi_dms_enqueue_owner|dms."odd|name"(a integer)'
        )

        $sql | Should -Not -Match "`r" -Because "the finalization is joined with LF"
        # The grant must precede every transfer and the revoke must follow the last one, so the
        # enqueue owner ends the replay without CREATE on dms.
        @($sql -split "`n") | Should -Be @(
            '',
            '-- Ownership the --no-owner dump does not carry (DMS template finalization).',
            'GRANT CREATE ON SCHEMA dms TO "edfi_dms_enqueue_owner";',
            'ALTER FUNCTION dms."TF_Document_EnqueueProjectionInsert"() OWNER TO "edfi_dms_enqueue_owner";',
            'ALTER FUNCTION dms."odd|name"(a integer) OWNER TO "edfi_dms_enqueue_owner";',
            'REVOKE CREATE ON SCHEMA dms FROM "edfi_dms_enqueue_owner";'
        )
    }

    It "adds no statement when the dumping administrator owns everything" {
        $sql = ConvertTo-PostgresqlTemplateOwnershipFinalizationSql -OwnershipRow @()
        $sql | Should -BeExactly ("`n" + '-- Ownership the --no-owner dump does not carry (DMS template finalization).') -Because "no transfer needs no temporary grant or revoke"
    }

    It "refuses ownership it cannot reproduce without naming a source role (<Case>)" -ForEach @(
        @{ Case = "a relation owned by another role"; Row = 'relation|someone_else|dms."Document"'; Named = 'relation dms."Document" (owner someone_else)' }
        @{ Case = "a function owned by another role"; Row = 'function|someone_else|dms."GetMaxChangeVersion"()'; Named = 'function dms."GetMaxChangeVersion"() (owner someone_else)' }
        @{ Case = "a non-function owned by the enqueue owner"; Row = 'relation|edfi_dms_enqueue_owner|dms."DocumentProjectionWork"'; Named = 'relation dms."DocumentProjectionWork" (owner edfi_dms_enqueue_owner)' }
        @{ Case = "a case-variant enqueue owner name"; Row = 'function|EDFI_DMS_ENQUEUE_OWNER|dms.f()'; Named = 'function dms.f() (owner EDFI_DMS_ENQUEUE_OWNER)' }
    ) {
        { ConvertTo-PostgresqlTemplateOwnershipFinalizationSql -OwnershipRow @('function|edfi_dms_enqueue_owner|dms.ok()', $Row) } |
            Should -Throw "The template source carries ownership the authoritative DMS DDL does not produce: $Named.*Nothing was dumped or packaged."
    }

    It "rejects a malformed ownership row" {
        { ConvertTo-PostgresqlTemplateOwnershipFinalizationSql -OwnershipRow @("function|edfi_dms_enqueue_owner") } | Should -Throw "*malformed row*"
    }

    It "without -SchemaName, reads ownership from every schema outside the PostgreSQL system schemas" {
        $sql = Get-PostgresqlTemplateOwnershipQuerySql

        $sql | Should -BeLike "*WHERE x.ns !~ '^pg_' AND x.ns <> 'information_schema' AND x.owner <> (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user)*"
        $sql | Should -Not -BeLike "*x.ns IN (*"
    }

    It "refuses an empty -SchemaName rather than emitting an empty IN list" {
        { Get-PostgresqlTemplateOwnershipQuerySql -SchemaName @() } | Should -Throw "*needs at least one schema name*"
    }
}

Describe "Assert-PostgresqlArtifactOwnership" {
    It "accepts the enqueue owner's functions and the built-in public schema owner, returning only the functions" {
        $functions = Assert-PostgresqlArtifactOwnership -SourceDescription "Scratch" -FailureSuffix "Refused." -OwnershipRow @(
            'function|edfi_dms_enqueue_owner|dms."TF_Document_EnqueueProjectionInsert"()',
            'schema|pg_database_owner|public',
            ''
        )

        @($functions) | Should -Be @('dms."TF_Document_EnqueueProjectionInsert"()')
    }

    It "accepts a database the connected administrator owns entirely (the query returns no rows)" {
        @(Assert-PostgresqlArtifactOwnership -SourceDescription "Scratch" -FailureSuffix "Refused." -OwnershipRow @()) | Should -HaveCount 0
    }

    It "refuses <Case>, keeping each owner exception to its own object kind" -ForEach @(
        @{ Case = "an unexpected existing role owning a table"; Row = 'relation|reporting_reader|dms."Document"'; Named = 'relation dms."Document" (owner reporting_reader)' }
        @{ Case = "an unexpected role owning a function"; Row = 'function|reporting_reader|dms."GetMaxChangeVersion"()'; Named = 'function dms."GetMaxChangeVersion"() (owner reporting_reader)' }
        @{ Case = "the enqueue owner owning a table"; Row = 'relation|edfi_dms_enqueue_owner|dms."DocumentProjectionWork"'; Named = 'relation dms."DocumentProjectionWork" (owner edfi_dms_enqueue_owner)' }
        @{ Case = "the enqueue owner owning a schema"; Row = 'schema|edfi_dms_enqueue_owner|dms'; Named = 'schema dms (owner edfi_dms_enqueue_owner)' }
        @{ Case = "pg_database_owner owning a DMS schema"; Row = 'schema|pg_database_owner|dms'; Named = 'schema dms (owner pg_database_owner)' }
        @{ Case = "pg_database_owner owning a DMS table"; Row = 'relation|pg_database_owner|dms."Document"'; Named = 'relation dms."Document" (owner pg_database_owner)' }
        @{ Case = "pg_database_owner owning a function in public"; Row = 'function|pg_database_owner|public.f()'; Named = 'function public.f() (owner pg_database_owner)' }
        @{ Case = "an unexpected role owning the public schema"; Row = 'schema|reporting_reader|public'; Named = 'schema public (owner reporting_reader)' }
    ) {
        { Assert-PostgresqlArtifactOwnership -SourceDescription "Restore scratch database 'x'" -FailureSuffix "Refused." -OwnershipRow @('schema|pg_database_owner|public', $Row) } |
            Should -Throw "Restore scratch database 'x' carries ownership the authoritative DMS DDL does not produce: $Named. Only the administrator, edfi_dms_enqueue_owner (functions only), and pg_database_owner (the public schema only) may own objects. Refused."
    }
}

Describe "Assert-MssqlArtifactSecurityState" {
    BeforeAll {
        # A new SQL Server database's security state, in the query's row shape (read live from
        # SQL Server 2025; the system catalog grants are a sample of the 232 it holds).
        $script:newDatabaseRows = @(
            "member|16384|1|db_owner|dbo",
            "permission|0|CONNECT|GRANT|1|0|0|dbo|DATABASE",
            "permission|0|VIEW ANY COLUMN ENCRYPTION KEY DEFINITION|GRANT|0|0|0|public|DATABASE",
            "permission|0|VIEW ANY COLUMN MASTER KEY DEFINITION|GRANT|0|0|0|public|DATABASE",
            "permission|1|SELECT|GRANT|0|-385|0|public|OBJECT::sys.objects",
            "permission|1|SELECT|GRANT|0|-686|0|public|OBJECT::sys.json_indexes",
            ""
        )
    }

    It "accepts the security state of a new database, and an empty one" {
        { Assert-MssqlArtifactSecurityState -SourceDescription "Scratch" -FailureSuffix "Refused." -SecurityRow $script:newDatabaseRows } | Should -Not -Throw
        { Assert-MssqlArtifactSecurityState -SourceDescription "Scratch" -FailureSuffix "Refused." -SecurityRow @() } | Should -Not -Throw
    }

    It "refuses <Case>" -ForEach @(
        @{ Case = "CONNECT granted to guest"; Rows = @("permission|0|CONNECT|GRANT|2|0|0|guest|DATABASE"); Named = "GRANT CONNECT ON DATABASE TO guest" }
        @{ Case = "SELECT on a DMS schema granted to public"; Rows = @("permission|3|SELECT|GRANT|0|5|0|public|SCHEMA::edfi"); Named = "GRANT SELECT ON SCHEMA::edfi TO public" }
        @{ Case = "guest CONNECT combined with public SELECT on a DMS schema, naming both"; Rows = @("permission|0|CONNECT|GRANT|2|0|0|guest|DATABASE", "permission|3|SELECT|GRANT|0|5|0|public|SCHEMA::edfi"); Named = "GRANT CONNECT ON DATABASE TO guest, GRANT SELECT ON SCHEMA::edfi TO public" }
        @{ Case = "a column grant on a DMS table to guest"; Rows = @("permission|1|SELECT|GRANT|2|1221579390|1|guest|OBJECT::edfi.School.Id"); Named = "GRANT SELECT ON OBJECT::edfi.School.Id TO guest" }
        @{ Case = "a DMS table granted to public"; Rows = @("permission|1|SELECT|GRANT|0|1221579390|0|public|OBJECT::edfi.School"); Named = "GRANT SELECT ON OBJECT::edfi.School TO public" }
        @{ Case = "a built-in database grant made grantable"; Rows = @("permission|0|CONNECT|GRANT_WITH_GRANT_OPTION|1|0|0|dbo|DATABASE"); Named = "GRANT_WITH_GRANT_OPTION CONNECT ON DATABASE TO dbo" }
        @{ Case = "a database permission to public beyond the defaults"; Rows = @("permission|0|SELECT|GRANT|0|0|0|public|DATABASE"); Named = "GRANT SELECT ON DATABASE TO public" }
        @{ Case = "a system catalog grant to guest"; Rows = @("permission|1|SELECT|GRANT|2|-385|0|guest|OBJECT::sys.objects"); Named = "GRANT SELECT ON OBJECT::sys.objects TO guest" }
        @{ Case = "a system object EXECUTE grant to public"; Rows = @("permission|1|EXECUTE|GRANT|0|-1000|0|public|OBJECT::sys.sp_x"); Named = "GRANT EXECUTE ON OBJECT::sys.sp_x TO public" }
        @{ Case = "a DENY on a system catalog view"; Rows = @("permission|1|SELECT|DENY|0|-385|0|public|OBJECT::sys.objects"); Named = "DENY SELECT ON OBJECT::sys.objects TO public" }
        @{ Case = "guest as a member of db_owner"; Rows = @("member|16384|2|db_owner|guest"); Named = "role db_owner member guest" }
        @{ Case = "guest as a member of db_datareader"; Rows = @("member|16390|2|db_datareader|guest"); Named = "role db_datareader member guest" }
        @{ Case = "dbo as a member of another role"; Rows = @("member|16390|1|db_datareader|dbo"); Named = "role db_datareader member dbo" }
    ) {
        { Assert-MssqlArtifactSecurityState -SourceDescription "Restore scratch database 'x'" -FailureSuffix "Refused." -SecurityRow (@($script:newDatabaseRows) + $Rows) } |
            Should -Throw "Restore scratch database 'x' carries permissions or role memberships the authoritative DMS DDL does not produce: $Named. Only the built-in defaults of a new database are allowed. Refused."
    }

    It "fails closed on a malformed row (<Case>)" -ForEach @(
        @{ Case = "unknown kind"; Row = "grant|0|CONNECT|GRANT|2|0|0|guest|DATABASE" }
        @{ Case = "missing fields"; Row = "permission|0|CONNECT|GRANT|2" }
        @{ Case = "non-numeric principal id"; Row = "member|db_owner|guest|db_owner|guest" }
        @{ Case = "non-numeric scope"; Row = "permission|0|CONNECT|GRANT|1|x|0|dbo|DATABASE" }
    ) {
        { Assert-MssqlArtifactSecurityState -SourceDescription "Scratch" -FailureSuffix "Refused." -SecurityRow @($Row) } |
            Should -Throw "Scratch returned a malformed security-state row*'$Row'. Refused."
    }
}

Describe "Get-SourceIdentityReseedSql" {
    It "builds the MSSQL reseed that requires exactly the singleton row, joined with LF" {
        $sql = Get-SourceIdentityReseedSql -DatabaseEngine mssql
        $sql | Should -Be (@(
                "SET NOCOUNT ON;",
                "UPDATE [dms].[DataStoreIdentity]",
                "SET [SourceIdentity] = NEWID()",
                "WHERE [DataStoreIdentitySingletonId] = 1;",
                "IF @@ROWCOUNT <> 1",
                "    THROW 50000, N'Restored database is missing the dms.DataStoreIdentity singleton row.', 1;"
            ) -join "`n")
        $sql | Should -Not -Match "`r"
    }

    It "builds the PostgreSQL reseed with gen_random_uuid and the row-count guard, joined with LF" {
        $sql = Get-SourceIdentityReseedSql -DatabaseEngine postgresql
        $sql | Should -Match 'UPDATE "dms"\."DataStoreIdentity"'
        $sql | Should -Match 'SET "SourceIdentity" = gen_random_uuid\(\)'
        $sql | Should -Match 'GET DIAGNOSTICS _updated_count = ROW_COUNT'
        $sql | Should -Match "RAISE EXCEPTION 'Restored database is missing the dms.DataStoreIdentity singleton row.'"
        $sql | Should -Not -Match "`r"
    }
}

Describe "Get-SourceIdentitySelectSql" {
    It "selects every SourceIdentity row as text per engine" {
        Get-SourceIdentitySelectSql -DatabaseEngine mssql | Should -Be "SET NOCOUNT ON; SELECT CONVERT(nvarchar(36), [SourceIdentity]) FROM [dms].[DataStoreIdentity];"
        Get-SourceIdentitySelectSql -DatabaseEngine postgresql | Should -Be 'SELECT "SourceIdentity"::text FROM "dms"."DataStoreIdentity";'
    }
}

Describe "Test-RestoredSourceIdentityValue" {
    BeforeAll {
        $script:packageIdentity = "3f2504e0-4f89-11d3-9a0c-0305e82c3301"
    }

    It "is valid for exactly one well-formed UUID row that differs from the package value" {
        $verdict = Test-RestoredSourceIdentityValue -SourceIdentityRow @("7c9e6679-7425-40de-944b-e07fc1f90ae7") -PackageSourceIdentity $script:packageIdentity
        $verdict.IsValid | Should -BeTrue
    }

    It "ignores blank transport rows around the single value" {
        $verdict = Test-RestoredSourceIdentityValue -SourceIdentityRow @("", " 7c9e6679-7425-40de-944b-e07fc1f90ae7 ", "") -PackageSourceIdentity $script:packageIdentity
        $verdict.IsValid | Should -BeTrue
    }

    It "fails when zero rows are present" {
        $verdict = Test-RestoredSourceIdentityValue -SourceIdentityRow @() -PackageSourceIdentity $script:packageIdentity
        $verdict.IsValid | Should -BeFalse
        $verdict.Reason | Should -Be "Expected exactly one dms.DataStoreIdentity row after restore, found 0."
    }

    It "fails when more than one row is present" {
        $verdict = Test-RestoredSourceIdentityValue `
            -SourceIdentityRow @("7c9e6679-7425-40de-944b-e07fc1f90ae7", "9b2c1b0a-2f6a-4d5e-8b8e-0a1b2c3d4e5f") `
            -PackageSourceIdentity $script:packageIdentity
        $verdict.IsValid | Should -BeFalse
        $verdict.Reason | Should -Be "Expected exactly one dms.DataStoreIdentity row after restore, found 2."
    }

    It "fails when the stored value is not a UUID" {
        $verdict = Test-RestoredSourceIdentityValue -SourceIdentityRow @("not-a-uuid") -PackageSourceIdentity $script:packageIdentity
        $verdict.IsValid | Should -BeFalse
        $verdict.Reason | Should -Be "Restored dms.DataStoreIdentity.SourceIdentity is not a valid UUID."
    }

    It "fails when the stored value is the empty UUID" {
        $verdict = Test-RestoredSourceIdentityValue -SourceIdentityRow @("00000000-0000-0000-0000-000000000000") -PackageSourceIdentity $script:packageIdentity
        $verdict.IsValid | Should -BeFalse
        $verdict.Reason | Should -Be "Restored dms.DataStoreIdentity.SourceIdentity is the empty UUID."
    }

    It "fails when the stored value still equals the package value, regardless of casing or brace format" {
        foreach ($spelling in @($script:packageIdentity.ToUpperInvariant(), "{$($script:packageIdentity)}")) {
            $verdict = Test-RestoredSourceIdentityValue -SourceIdentityRow @($spelling) -PackageSourceIdentity $script:packageIdentity
            $verdict.IsValid | Should -BeFalse
            $verdict.Reason | Should -Be "Restored dms.DataStoreIdentity.SourceIdentity still matches the package value; the reseed did not take effect."
        }
    }

    It "throws when the package value itself is not a UUID (caller defect, not a target verdict)" {
        { Test-RestoredSourceIdentityValue -SourceIdentityRow @("7c9e6679-7425-40de-944b-e07fc1f90ae7") -PackageSourceIdentity "garbage" } |
            Should -Throw "*is not a valid UUID*"
    }
}

Describe "inventory catalog query SQL builders" {
    It "scopes the schema query to the purpose: dump discovery excludes public/dbo, inventory enumeration includes them" {
        $pgDump = Get-InventorySchemaQuerySql -DatabaseEngine postgresql -Purpose DumpDiscovery
        $pgDump | Should -BeLike "*'public'*"
        $pgDump | Should -BeLike "*'information_schema'*"

        $pgInventory = Get-InventorySchemaQuerySql -DatabaseEngine postgresql -Purpose InventoryEnumeration
        $pgInventory | Should -Not -BeLike "*'public'*"
        $pgInventory | Should -BeLike "*'information_schema'*"

        $mssqlDump = Get-InventorySchemaQuerySql -DatabaseEngine mssql -Purpose DumpDiscovery
        $mssqlDump | Should -BeLike "*'dbo'*"

        $mssqlInventory = Get-InventorySchemaQuerySql -DatabaseEngine mssql -Purpose InventoryEnumeration
        $mssqlInventory | Should -Not -BeLike "*'dbo'*"
    }

    It "hides exactly the SQL Server built-ins from the <Name> query, so db_-named user schemas and principals stay visible" -ForEach @(
        @{ Name = "object"; Sql = { Get-InventoryObjectQuerySql -DatabaseEngine mssql }; BuiltIns = @("sys", "INFORMATION_SCHEMA"); Visible = @("guest", "db_owner", "db_datareader", "db_custom", "db_ownerx", "db_") }
        @{ Name = "principal"; Sql = { Get-InventoryPrincipalQuerySql -DatabaseEngine mssql }; BuiltIns = @("dbo", "guest", "sys", "INFORMATION_SCHEMA", "public"); Visible = @("db_application", "db_owner_copy") }
    ) {
        $sql = & $Sql
        $hidden = @(Get-SqlNotInName -Sql $sql)

        @($hidden | Sort-Object -Unique) | Should -Be @($BuiltIns | Sort-Object)
        foreach ($visibleName in $Visible) {
            $hidden | Should -Not -Contain $visibleName
        }
        # No pattern filter may hide a name the exact lists above leave visible.
        $sql | Should -Not -Match "(?i)\bLIKE\b"
    }

    It "hides the SQL Server guest and fixed-role schemas from the schema query only while no user object, type, or XML schema collection lives in them" {
        $sql = Get-InventorySchemaQuerySql -DatabaseEngine mssql -Purpose InventoryEnumeration
        $notInLists = @([regex]::Matches($sql, "NOT IN \(([^)]*)\)") | ForEach-Object {
                , @([regex]::Matches($_.Groups[1].Value, "'([^']*)'") | ForEach-Object { $_.Groups[1].Value })
            })

        $notInLists.Count | Should -Be 2
        @($notInLists[0] | Sort-Object) | Should -Be @("INFORMATION_SCHEMA", "sys")
        @($notInLists[1] | Sort-Object) | Should -Be @(@("guest") + $script:MssqlFixedRoleSchemaNames | Sort-Object)
        # The empty-only list is one arm of an OR whose other arms reveal any user content.
        $sql | Should -BeLike "*AND (s.name NOT IN (*) OR EXISTS (SELECT 1 FROM sys.objects o WHERE o.schema_id = s.schema_id AND o.is_ms_shipped = 0) OR EXISTS (SELECT 1 FROM sys.types t WHERE t.schema_id = s.schema_id AND t.is_user_defined = 1) OR EXISTS (SELECT 1 FROM sys.xml_schema_collections x WHERE x.schema_id = s.schema_id))*"
        $sql | Should -Not -Match "(?i)\bLIKE\b"
    }

    It "still excludes the fixed database roles from the principal query by catalog flag" {
        Get-InventoryPrincipalQuerySql -DatabaseEngine mssql | Should -BeLike "*is_fixed_role = 0*"
    }

    It "filters only allow-listed extension objects in the PostgreSQL object query and keeps overloads and triggers distinct" {
        $sql = Get-InventoryObjectQuerySql -DatabaseEngine postgresql
        $sql | Should -BeLike "*pgcrypto*"
        $sql | Should -BeLike "*pg_get_function_identity_arguments*"
        $sql | Should -BeLike "*tgisinternal*"
        $sql | Should -BeLike "*deptype = 'e'*"
    }

    It "excludes shipped objects and maps type codes in the MSSQL object query" {
        $sql = Get-InventoryObjectQuerySql -DatabaseEngine mssql
        $sql | Should -BeLike "*is_ms_shipped = 0*"
        $sql | Should -BeLike "*WHEN 'U' THEN 'table'*"
        $sql | Should -BeLike "*WHEN 'TR' THEN 'trigger'*"
        # The CASE over sys.objects.type carries the fixed catalog collation, which conflicts
        # with the sysname concatenation when the database collation differs (the DMS containers
        # do; live-proven). The DATABASE_DEFAULT coercion must stay on the CASE expression.
        $sql | Should -BeLike "*END COLLATE DATABASE_DEFAULT*"
    }

    It "lists PostgreSQL table constraints qualified by their table" {
        # Constraint names are unique only per table, so the table qualifies them. NOT NULL
        # ('n', PostgreSQL 18) and constraint triggers ('t', listed as triggers) stay out.
        $sql = Get-InventoryObjectQuerySql -DatabaseEngine postgresql
        $sql | Should -BeLike "*FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class c ON c.oid = con.conrelid*"
        $sql | Should -BeLike "*c.relname || '.' || con.conname*"
        $sql | Should -BeLike "*con.contype IN ('p','u','f','c','x')*"
    }

    It "lists PostgreSQL shell and standalone base types in the inventory and ownership queries, leaving generated array and row types to their object" {
        # Live proof (CREATE TYPE dms.extra; detected, generated types accepted) is in the live
        # inventory fixture of Template-Management.Tests.ps1.
        InModuleScope Template-RestoreCore {
            $filter = Get-PostgresqlStandaloneTypeFilterSql
            $filter | Should -BeLike "*t.typtype IN ('b','p','c','d','e','r','m')*"
            $filter | Should -BeLike "*NOT EXISTS (SELECT 1 FROM pg_catalog.pg_type elem WHERE elem.typarray = t.oid)*"
            $filter | Should -BeLike "*EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = t.typrelid AND c.relkind = 'c')*"

            $objectSql = Get-InventoryObjectQuerySql -DatabaseEngine postgresql
            $objectSql.Contains("WHERE $filter") | Should -BeTrue
            $objectSql | Should -BeLike "*WHEN 'b' THEN 'basetype' WHEN 'p' THEN 'shelltype'*"
            (Get-PostgresqlTemplateOwnershipQuerySql -SchemaName @("dms")).Contains("WHERE $filter") | Should -BeTrue
        }
    }

    It "lists MSSQL table constraints qualified by their table, keying system-named ones by column" {
        # A system-generated name (DF__Table__Col__1A2B3C4D) differs per database, so keying
        # on it would reject a clean backup against an inventory derived from a fresh replay.
        $sql = Get-InventoryObjectQuerySql -DatabaseEngine mssql
        $sql | Should -BeLike "*o.type IN ('PK','UQ','F','C','D','EC')*"
        $sql | Should -BeLike "*JOIN sys.objects p ON p.object_id = o.parent_object_id AND p.type = 'U'*"
        $sql | Should -BeLike "*p.name + '.' +*"
        $sql | Should -BeLike "*is_system_named*THEN '#system(' + ISNULL(COL_NAME(o.parent_object_id,*ELSE o.name END*"
        $sql | Should -BeLike "*WHEN 'D' THEN 'default'*) COLLATE DATABASE_DEFAULT*"
    }

    It "lists PostgreSQL standalone indexes qualified by their table, leaving constraint-backed ones to their constraint" {
        # pg_class index relkinds are not in the relation arm; the pg_index arm lists them. A
        # foreign key's conindid names the REFERENCED index, so only p/u/x may exclude one.
        $sql = Get-InventoryObjectQuerySql -DatabaseEngine postgresql
        $sql | Should -BeLike "*FROM pg_catalog.pg_index i JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid JOIN pg_catalog.pg_class t ON t.oid = i.indrelid*"
        $sql | Should -BeLike "*t.relname || '.' || c.relname || '|' || CASE WHEN i.indisunique THEN 'uniqueindex' ELSE 'index' END*"
        $sql | Should -BeLike "*NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint con WHERE con.conindid = c.oid AND con.contype IN ('p','u','x'))*"
    }

    It "lists MSSQL standalone indexes qualified by their table, leaving heaps and constraint-backed ones out" {
        $sql = Get-InventoryObjectQuerySql -DatabaseEngine mssql
        $sql | Should -BeLike "*FROM sys.indexes i JOIN sys.objects p ON p.object_id = i.object_id AND p.type IN ('U','V')*"
        $sql | Should -BeLike "*p.name + '.' + i.name + '|' +*CASE WHEN i.is_unique = 1 THEN 'uniqueindex' ELSE 'index' END) COLLATE DATABASE_DEFAULT*"
        $sql | Should -BeLike "*WHERE i.type <> 0 AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND p.is_ms_shipped = 0*"
    }

    It "excludes the built-in public role and fixed roles from the MSSQL principal query" {
        $sql = Get-InventoryPrincipalQuerySql -DatabaseEngine mssql
        $sql | Should -BeLike "*is_fixed_role = 0*"
        $sql | Should -BeLike "*'public'*"
    }

    It "rejects an unsafe database name in the compatibility-level query" {
        { Get-DatabaseCompatibilityLevelQuerySql -DatabaseName "bad'name" } | Should -Throw "*unsupported characters*"
        (Get-DatabaseCompatibilityLevelQuerySql -DatabaseName "edfi_dms") | Should -BeLike "*N'edfi_dms'*"
    }

    It "enumerates every dms DocumentJson carrier from the live catalog rather than pinning one table" {
        $pgSql = Get-DocumentJsonColumnTypeQuerySql -DatabaseEngine postgresql
        $pgSql | Should -BeLike "*information_schema.columns*DocumentJson*"
        $pgSql | Should -BeLike "*table_schema = 'dms'*"
        $pgSql | Should -Not -BeLike "*table_name = *"

        $mssqlSql = Get-DocumentJsonColumnTypeQuerySql -DatabaseEngine mssql
        $mssqlSql | Should -BeLike "*sys.columns*DocumentJson*"
        $mssqlSql | Should -BeLike "*JOIN sys.objects o*" -Because "DocumentJson carriers on unrelated views also participate in the consistency check"
        $mssqlSql | Should -BeLike "*s.name = N'dms' AND c.name = N'DocumentJson'*" -Because "other carriers follow the database's identifier collation"
        $mssqlSql | Should -BeLike "*s.name COLLATE Latin1_General_100_BIN2 = N'dms'*"
        $mssqlSql | Should -Not -BeLike "*OBJECT_ID(*"
    }
}

Describe "Get-RestoreDocumentCacheCatalogFact" {
    It "validates SQL Server marker, check and all carriers from one catalog query" {
        $calls = [System.Collections.Generic.List[string]]::new()
        $facts = Get-RestoreDocumentCacheCatalogFact -QueryParameters @{ DatabaseEngine = "mssql"; DatabaseName = "edfi_dms" } -InvokeCatalogQuery {
            param($parameters, $sql)
            $parameters.DatabaseName | Should -BeExactly "edfi_dms"
            $calls.Add($sql)
            "1|1|DocumentCache|json|1", "1|1|OtherCarrier|json|0"
        }

        $facts.MssqlPhysicalSchemaVersion | Should -BeExactly "v2"
        $facts.DocumentJsonColumnType | Should -BeExactly "json"
        $calls.Count | Should -Be 1
        $calls[0] | Should -Match 'SELECT CONCAT\(@physical_marker_valid'
    }

    It "refuses a different carrier type in the combined SQL Server facts" {
        {
            Get-RestoreDocumentCacheCatalogFact -QueryParameters @{ DatabaseEngine = "mssql"; DatabaseName = "edfi_dms" } -InvokeCatalogQuery {
                "1|1|DocumentCache|json|1", "1|1|OtherCarrier|nvarchar(max)|0"
            }
        } | Should -Throw "*do not share one physical storage type*"
    }
}

Describe "ConvertFrom-DocumentJsonColumnTypeRow" {
    It "rejects NUL in the exact SQL Server carrier proof" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine mssql -Row @("DocumentCache|json|1`0") } |
            Should -Throw "*malformed row*"
    }

    It "detects NUL in an additional SQL Server carrier type" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine mssql -Row @("DocumentCache|json|1", "Other|json`0|0") } |
            Should -Throw "*do not share one physical storage type*"
    }

    It "rejects a divergent case-distinct SQL Server carrier even when the native cache sorts last" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine mssql -Row @("documentcache|nvarchar(max)|0", "DocumentCache|json|1") } |
            Should -Throw "*do not share one physical storage type*documentcache=nvarchar(max)*DocumentCache=json*"
    }

    It "requires positive SQL Server cache-table evidence from the catalog" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine mssql -Row @("DocumentCache|json|0") } |
            Should -Throw "*dms.DocumentCache.DocumentJson was not found*"
    }

    It "checks every SQL Server carrier even when formatted names coincide" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine mssql -Row @(" DocumentCache|nvarchar(max)|0", "DocumentCache|json|1") } |
            Should -Throw "*do not share one physical storage type*"
    }

    It "rejects legacy SQL Server rows without authoritative cache evidence" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine mssql -Row @("DocumentCache|json") } |
            Should -Throw "*malformed row*"
    }

    It "returns the single physical type when dms.DocumentCache is the carrier" {
        ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @("DocumentCache|jsonb") | Should -Be "jsonb"
        ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @("", "DocumentCache|NVARCHAR(MAX)") | Should -Be "nvarchar(max)"
    }

    It "accepts additional carriers only when every carrier reports the same type" {
        ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @("Document|jsonb", "DocumentCache|jsonb") | Should -Be "jsonb"
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @("Document|varchar", "DocumentCache|jsonb") } |
            Should -Throw "*do not share one physical storage type*Document=varchar*DocumentCache=jsonb*"
    }

    It "rejects an empty result, a missing DocumentCache carrier, and malformed rows" {
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @() } | Should -Throw "*No DocumentJson column was found*"
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @("SomethingElse|jsonb") } | Should -Throw "*dms.DocumentCache.DocumentJson was not found*"
        { ConvertFrom-DocumentJsonColumnTypeRow -DatabaseEngine postgresql -Row @("DocumentCache") } | Should -Throw "*malformed row*"
    }
}

Describe "Assert-CompleteRestoreArtifactScope" {
    BeforeAll {
        $script:fullPartition = Get-TemplateProjectSchemaPartition -DatabaseEngine postgresql -SchemaName @(
            "dms", "auth", "edfi", "tpdm", "tracked_changes_edfi", "tracked_changes_tpdm", "public"
        )
    }

    It "accepts an artifact scope carrying the complete validated datastore" {
        { Assert-CompleteRestoreArtifactScope -Partition $script:fullPartition -ArtifactSchemaName @(
                "dms", "auth", "edfi", "tpdm", "tracked_changes_edfi", "tracked_changes_tpdm"
            ) } | Should -Not -Throw
    }

    It "accepts a dms-only artifact when the validated source has no resource schemas" {
        $dmsOnlyPartition = Get-TemplateProjectSchemaPartition -DatabaseEngine postgresql -SchemaName @("dms", "public")
        { Assert-CompleteRestoreArtifactScope -Partition $dmsOnlyPartition -ArtifactSchemaName @("dms") } | Should -Not -Throw
    }

    It "rejects an artifact scope missing resource schemas, companions, auth, or dms itself" {
        { Assert-CompleteRestoreArtifactScope -Partition $script:fullPartition -ArtifactSchemaName @("dms") } |
            Should -Throw "*would omit required DMS-owned schemas: auth, edfi, tpdm, tracked_changes_edfi, tracked_changes_tpdm*-DumpAllUserSchemas*"

        { Assert-CompleteRestoreArtifactScope -Partition $script:fullPartition -ArtifactSchemaName @(
                "dms", "auth", "edfi", "tpdm", "tracked_changes_edfi"
            ) } | Should -Throw "*would omit required DMS-owned schemas: tracked_changes_tpdm*"

        { Assert-CompleteRestoreArtifactScope -Partition $script:fullPartition -ArtifactSchemaName @(
                "auth", "edfi", "tpdm", "tracked_changes_edfi", "tracked_changes_tpdm"
            ) } | Should -Throw "*would omit required DMS-owned schemas: dms*"
    }
}

Describe "ConvertFrom-InventoryQueryRow" {
    It "builds the inventory from rows, preserving zero-object schemas" {
        $inventory = ConvertFrom-InventoryQueryRow `
            -SchemaRow @("dms", "edfi", "public", "") `
            -ObjectRow @("dms|Document|table", "edfi|School|table", "") `
            -PrincipalRow @()

        $schemaNames = @($inventory.schemas | ForEach-Object { $_.schemaName })
        $schemaNames | Should -Be @("dms", "edfi", "public")
        @(($inventory.schemas | Where-Object { $_.schemaName -eq "public" }).objects).Count | Should -Be 0
        @(($inventory.schemas | Where-Object { $_.schemaName -eq "dms" }).objects).Count | Should -Be 1
        @($inventory.principals).Count | Should -Be 0
    }

    It "rejects malformed object rows and objects in unreported schemas" {
        { ConvertFrom-InventoryQueryRow -SchemaRow @("dms") -ObjectRow @("dms|Document") -PrincipalRow @() } |
            Should -Throw "*malformed row*"
        { ConvertFrom-InventoryQueryRow -SchemaRow @("dms") -ObjectRow @("ghost|Thing|table") -PrincipalRow @() } |
            Should -Throw "*which the schema query did not report*"
        { ConvertFrom-InventoryQueryRow -SchemaRow @("dms", "dms") -ObjectRow @() -PrincipalRow @() } |
            Should -Throw "*duplicate schema*"
    }

    It "round-trips through the canonical inventory serializer" {
        $inventory = ConvertFrom-InventoryQueryRow `
            -SchemaRow @("edfi", "dms") `
            -ObjectRow @("dms|Document|table") `
            -PrincipalRow @("custom_reader")
        { ConvertTo-CanonicalInventoryJson -Inventory $inventory } | Should -Not -Throw
    }
}

Describe "Select-InventorySchemaScope" {
    BeforeAll {
        $script:scopedSource = @{
            schemas    = @(
                @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
                @{ schemaName = "edfi"; objects = @(@{ name = "School"; type = "table" }) },
                @{ schemaName = "public"; objects = @() }
            )
            principals = @("someone")
        }
    }

    It "keeps only the named schemas and optionally drops principals" {
        $scoped = Select-InventorySchemaScope -Inventory $script:scopedSource -SchemaName @("dms", "public") -ExcludePrincipals
        @($scoped.schemas | ForEach-Object { $_.schemaName }) | Should -Be @("dms", "public")
        @($scoped.principals).Count | Should -Be 0

        $withPrincipals = Select-InventorySchemaScope -Inventory $script:scopedSource -SchemaName @("dms")
        @($withPrincipals.principals) | Should -Be @("someone")
    }

    It "silently skips scope names absent from the inventory" {
        $scoped = Select-InventorySchemaScope -Inventory $script:scopedSource -SchemaName @("dms", "absent")
        @($scoped.schemas | ForEach-Object { $_.schemaName }) | Should -Be @("dms")
    }
}

Describe "ConvertFrom-EffectiveSchemaRow" {
    It "parses the singleton row and converts the seed hash from hex to base64" {
        $parsed = ConvertFrom-EffectiveSchemaRow -Row @("", "1.0.0|$('ab' * 32)|42|$('CD' * 32)")
        $parsed.ApiSchemaFormatVersion | Should -Be "1.0.0"
        $parsed.EffectiveSchemaHash | Should -Be ("ab" * 32)
        $parsed.ResourceKeyCount | Should -Be 42
        $parsed.ResourceKeySeedHashB64 | Should -Be ([System.Convert]::ToBase64String([System.Convert]::FromHexString(("cd" * 32))))
    }

    It "rejects zero rows, multiple rows, and malformed fields" {
        { ConvertFrom-EffectiveSchemaRow -Row @() } | Should -Throw "*Expected exactly one dms.EffectiveSchema row, found 0*"
        { ConvertFrom-EffectiveSchemaRow -Row @("a|b|1|cc", "a|b|1|cc") } | Should -Throw "*found 2*"
        { ConvertFrom-EffectiveSchemaRow -Row @("1.0.0|$('ab' * 32)|42") } | Should -Throw "*malformed*"
        { ConvertFrom-EffectiveSchemaRow -Row @("1.0.0|NOTAHASH|42|$('cd' * 32)") } | Should -Throw "*EffectiveSchemaHash*"
        { ConvertFrom-EffectiveSchemaRow -Row @("1.0.0|$('ab' * 32)|zero|$('cd' * 32)") } | Should -Throw "*ResourceKeyCount*"
        { ConvertFrom-EffectiveSchemaRow -Row @("1.0.0|$('ab' * 32)|42|deadbeef") } | Should -Throw "*ResourceKeySeedHash*"
    }
}

Describe "Get-TemplateProjectSchemaPartition" {
    It "partitions the DMS-owned roles and orders projects core-first" {
        $partition = Get-TemplateProjectSchemaPartition -DatabaseEngine postgresql -SchemaName @(
            "tracked_changes_tpdm", "tpdm", "public", "edfi", "dms", "auth", "tracked_changes_edfi"
        )

        $partition.HasDms | Should -BeTrue
        $partition.HasAuth | Should -BeTrue
        $partition.AlwaysPresentSchemaName | Should -Be @("public")
        $partition.TrackedChangesProjectNames | Should -Be @("edfi", "tpdm")
        $partition.ResourceSchemaNames | Should -Be @("edfi", "tpdm")
        $partition.ProjectSchemaNames | Should -Be @("edfi", "tpdm")
    }

    It "partitions lookalike companion names as resource schemas so pairing can reject them" {
        $partition = Get-TemplateProjectSchemaPartition -DatabaseEngine mssql -SchemaName @(
            "dms", "dbo", "tracked_changesx", "tracked_changes_"
        )
        $partition.AlwaysPresentSchemaName | Should -Be @("dbo")
        $partition.ResourceSchemaNames | Should -Be @("tracked_changes_", "tracked_changesx")
        @($partition.TrackedChangesProjectNames).Count | Should -Be 0
    }
}

Describe "Assert-DmsOnlyInventory" {
    BeforeAll {
        function script:New-GateInventory {
            param (
                [object[]]$Schema,
                [string[]]$Principal = @()
            )
            return @{ schemas = @($Schema); principals = $Principal }
        }

        function script:New-CleanGateSchema {
            # A clean full-database inventory for one engine. The always-present schema differs
            # (public on PostgreSQL, dbo on SQL Server). On the other engine it would partition as
            # an unpaired resource schema and add its own violation.
            param (
                [Parameter(Mandatory)]
                [string]$AlwaysPresent
            )
            return @(
                @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
                @{ schemaName = "edfi"; objects = @(@{ name = "School"; type = "table" }) },
                @{ schemaName = "tracked_changes_edfi"; objects = @(@{ name = "School"; type = "table" }) },
                @{ schemaName = $AlwaysPresent; objects = @() }
            )
        }

        function script:Get-GateFailureMessage {
            # The gate's complete failure message, or $null when it accepts. Tests compare the
            # whole message, so a case fails on exactly the violation it plants and nothing else.
            param (
                [Parameter(Mandatory)]
                [string]$DatabaseEngine,

                [Parameter(Mandatory)]
                $Inventory
            )
            try {
                $null = Assert-DmsOnlyInventory -DatabaseEngine $DatabaseEngine -DatabaseLevelObject @() -Inventory $Inventory
                return $null
            }
            catch {
                return $_.Exception.Message
            }
        }
    }

    It "accepts a clean full-database inventory and returns the partition (<Engine>)" -ForEach @(
        @{ Engine = "postgresql"; AlwaysPresent = "public" }
        @{ Engine = "mssql"; AlwaysPresent = "dbo" }
    ) {
        $partition = Assert-DmsOnlyInventory -DatabaseEngine $Engine -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema (New-CleanGateSchema -AlwaysPresent $AlwaysPresent))
        $partition.ProjectSchemaNames | Should -Be @("edfi")
    }

    It "rejects copied keys and other database-level objects in an otherwise clean database (<Engine>)" -ForEach @(
        @{ Engine = "postgresql"; AlwaysPresent = "public"; Objects = @("eventtrigger|intruder_event_trigger", "extension|postgres_fdw") }
        @{ Engine = "mssql"; AlwaysPresent = "dbo"; Objects = @("certificate|CopiedCertificate", "symmetrickey|##MS_DatabaseMasterKey##") }
    ) {
        { Assert-DmsOnlyInventory -DatabaseEngine $Engine -DatabaseLevelObject $Objects -Inventory (New-GateInventory -Schema (New-CleanGateSchema -AlwaysPresent $AlwaysPresent)) -SourceDescription "Scratch database 'x'" } |
            Should -Throw "Scratch database 'x' is not a dedicated DMS datastore: it carries database-level objects the DMS schema does not create: $($Objects -join ', ')."
    }

    It "rejects a db_-named user schema with its objects and a db_-named principal, as the SQL Server catalog reports them" {
        # Rows as the inventory queries return them for a database whose built-in fixed-role
        # schemas are hidden, but which also carries a user-created db_custom schema and a
        # db_application user. Both stay visible and both are contamination.
        $inventory = ConvertFrom-InventoryQueryRow `
            -SchemaRow @("db_custom", "dbo", "dms", "edfi", "tracked_changes_edfi") `
            -ObjectRow @("db_custom|CopiedClients|table", "dms|Document|table", "edfi|School|table", "tracked_changes_edfi|School|table") `
            -PrincipalRow @("db_application")

        Get-GateFailureMessage -DatabaseEngine mssql -Inventory $inventory |
            Should -BeExactly "The database is not a dedicated DMS datastore: schema 'db_custom' has no tracked_changes_db_custom companion, so it is not an authoritative DMS resource schema; it carries unexpected database principals: db_application."

        # The authoritative object comparison names the lookalike schema and its object too.
        $authoritative = ConvertFrom-InventoryQueryRow `
            -SchemaRow @("dbo", "dms", "edfi", "tracked_changes_edfi") `
            -ObjectRow @("dms|Document|table", "edfi|School|table", "tracked_changes_edfi|School|table")
        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $authoritative -ActualInventory $inventory
        $verdict.ExtraSchemas | Should -Be @("db_custom")
        $verdict.ExtraObjects | Should -Be @("db_custom.CopiedClients (table)")
    }

    It "rejects a user table inside the built-in db_owner schema, as the SQL Server catalog reports it" {
        # Rows as the inventory queries return them when a user created a table inside the
        # built-in db_owner schema: the schema query reports db_owner because it is no longer
        # empty, and the object query lists the table. A full backup carries it.
        $inventory = ConvertFrom-InventoryQueryRow `
            -SchemaRow @("db_owner", "dbo", "dms", "edfi", "tracked_changes_edfi") `
            -ObjectRow @("db_owner|OpenIddictApplications|table", "dms|Document|table", "edfi|School|table", "tracked_changes_edfi|School|table")

        Get-GateFailureMessage -DatabaseEngine mssql -Inventory $inventory |
            Should -BeExactly "The database is not a dedicated DMS datastore: it contains identity-state object 'db_owner.OpenIddictApplications'; schema 'db_owner' has no tracked_changes_db_owner companion, so it is not an authoritative DMS resource schema."

        # A clean authoritative database leaves db_owner empty, so it is not enumerated there.
        $authoritative = ConvertFrom-InventoryQueryRow `
            -SchemaRow @("dbo", "dms", "edfi", "tracked_changes_edfi") `
            -ObjectRow @("dms|Document|table", "edfi|School|table", "tracked_changes_edfi|School|table")
        $verdict = Compare-RestoreObjectInventory -ExpectedInventory $authoritative -ActualInventory $inventory
        $verdict.IsMatch | Should -BeFalse
        $verdict.ExtraSchemas | Should -Be @("db_owner")
        $verdict.ExtraObjects | Should -Be @("db_owner.OpenIddictApplications (table)")
    }

    It "accepts a dms-plus-public artifact-scope inventory (no resource schemas)" {
        $schemas = @(
            @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
            @{ schemaName = "public"; objects = @() }
        )
        { Assert-DmsOnlyInventory -DatabaseEngine postgresql -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema $schemas) } | Should -Not -Throw
    }

    It "rejects the Configuration Service schema dmscs (<Engine>)" -ForEach @(
        @{ Engine = "postgresql"; AlwaysPresent = "public" }
        @{ Engine = "mssql"; AlwaysPresent = "dbo" }
    ) {
        $schemas = (New-CleanGateSchema -AlwaysPresent $AlwaysPresent) + @(@{ schemaName = "dmscs"; objects = @(@{ name = "Application"; type = "table" }) })
        Get-GateFailureMessage -DatabaseEngine $Engine -Inventory (New-GateInventory -Schema $schemas) |
            Should -BeExactly "The database is not a dedicated DMS datastore: it contains the Configuration Service schema 'dmscs'."
    }

    It "rejects OpenIddict identity-state objects anywhere, case-insensitively (<Engine>)" -ForEach @(
        @{ Engine = "postgresql"; AlwaysPresent = "public" }
        @{ Engine = "mssql"; AlwaysPresent = "dbo" }
    ) {
        $schemas = @(
            @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }, @{ name = "OPENIDDICTKey"; type = "table" }) },
            @{ schemaName = $AlwaysPresent; objects = @() }
        )
        Get-GateFailureMessage -DatabaseEngine $Engine -Inventory (New-GateInventory -Schema $schemas) |
            Should -BeExactly "The database is not a dedicated DMS datastore: it contains identity-state object 'dms.OPENIDDICTKey'."
    }

    It "rejects lookalike and unpaired schemas through companion pairing (<Engine>)" -ForEach @(
        @{ Engine = "postgresql"; AlwaysPresent = "public" }
        @{ Engine = "mssql"; AlwaysPresent = "dbo" }
    ) {
        $auth2 = (New-CleanGateSchema -AlwaysPresent $AlwaysPresent) + @(@{ schemaName = "auth2"; objects = @() })
        Get-GateFailureMessage -DatabaseEngine $Engine -Inventory (New-GateInventory -Schema $auth2) |
            Should -BeExactly "The database is not a dedicated DMS datastore: schema 'auth2' has no tracked_changes_auth2 companion, so it is not an authoritative DMS resource schema."

        $lookalikeCompanion = (New-CleanGateSchema -AlwaysPresent $AlwaysPresent) + @(@{ schemaName = "tracked_changesx"; objects = @() })
        Get-GateFailureMessage -DatabaseEngine $Engine -Inventory (New-GateInventory -Schema $lookalikeCompanion) |
            Should -BeExactly "The database is not a dedicated DMS datastore: schema 'tracked_changesx' has no tracked_changes_tracked_changesx companion, so it is not an authoritative DMS resource schema."

        $orphanCompanion = (New-CleanGateSchema -AlwaysPresent $AlwaysPresent) + @(@{ schemaName = "tracked_changes_ghost"; objects = @() })
        Get-GateFailureMessage -DatabaseEngine $Engine -Inventory (New-GateInventory -Schema $orphanCompanion) |
            Should -BeExactly "The database is not a dedicated DMS datastore: companion schema 'tracked_changes_ghost' has no matching resource schema 'ghost'."
    }

    It "rejects content hidden in the always-present public/dbo schemas" {
        $publicContaminated = @(
            @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
            @{ schemaName = "public"; objects = @(@{ name = "evil"; type = "table" }) }
        )
        { Assert-DmsOnlyInventory -DatabaseEngine postgresql -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema $publicContaminated) } |
            Should -Throw "*always-present 'public' schema contains unexpected objects*evil*"

        $dboContaminated = @(
            @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
            @{ schemaName = "dbo"; objects = @(@{ name = "evil"; type = "table" }) }
        )
        { Assert-DmsOnlyInventory -DatabaseEngine mssql -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema $dboContaminated) } |
            Should -Throw "*always-present 'dbo' schema contains unexpected objects*evil*"
    }

    It "rejects unexpected database principals on an otherwise clean SQL Server inventory, on the principal alone" {
        $sqlServerSchemas = New-CleanGateSchema -AlwaysPresent "dbo"
        Get-GateFailureMessage -DatabaseEngine mssql -Inventory (New-GateInventory -Schema $sqlServerSchemas) |
            Should -BeNullOrEmpty -Because "the same inventory without the principal is clean"

        Get-GateFailureMessage -DatabaseEngine mssql -Inventory (New-GateInventory -Schema $sqlServerSchemas -Principal @("copied_cms_user")) |
            Should -BeExactly "The database is not a dedicated DMS datastore: it carries unexpected database principals: copied_cms_user."
    }

    It "rejects a missing or empty dms schema" {
        { Assert-DmsOnlyInventory -DatabaseEngine postgresql -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema @(@{ schemaName = "public"; objects = @() })) } |
            Should -Throw "*the 'dms' schema is missing*"
        { Assert-DmsOnlyInventory -DatabaseEngine postgresql -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema @(@{ schemaName = "dms"; objects = @() })) } |
            Should -Throw "*the 'dms' schema contains no objects*"
    }

    It "rejects resource schemas without the core edfi schema (<Engine>)" -ForEach @(
        @{ Engine = "postgresql"; AlwaysPresent = "public" }
        @{ Engine = "mssql"; AlwaysPresent = "dbo" }
    ) {
        $schemas = @(
            @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
            @{ schemaName = "tpdm"; objects = @() },
            @{ schemaName = "tracked_changes_tpdm"; objects = @() },
            @{ schemaName = $AlwaysPresent; objects = @() }
        )
        Get-GateFailureMessage -DatabaseEngine $Engine -Inventory (New-GateInventory -Schema $schemas) |
            Should -BeExactly "The database is not a dedicated DMS datastore: the core resource schema 'edfi' is missing."
    }

    It "aggregates multiple violations into one message with the source description" {
        $schemas = @(
            @{ schemaName = "dmscs"; objects = @() },
            @{ schemaName = "public"; objects = @(@{ name = "evil"; type = "table" }) }
        )
        $failure = { Assert-DmsOnlyInventory -DatabaseEngine postgresql -DatabaseLevelObject @() -Inventory (New-GateInventory -Schema $schemas) -SourceDescription "Scratch database 'x'" }
        $failure | Should -Throw "*Scratch database 'x' is not a dedicated DMS datastore*"
        $failure | Should -Throw "*dmscs*"
        $failure | Should -Throw "*'dms' schema is missing*"
        $failure | Should -Throw "*unexpected objects*"
    }
}

Describe "Get-RelationalMappingVersionFromSource" {
    It "reads the constant's exact value from a C# source file" {
        $fixturePath = Join-Path $TestDrive "SchemaHashConstants.cs"
        @(
            'namespace EdFi.DataManagementService.Core.Utilities;',
            '',
            'internal static class SchemaHashConstants',
            '{',
            '    /// RelationalMappingVersion is mentioned here without being declared.',
            '    public const string RelationalMappingVersion = "v42";',
            '}'
        ) | Set-Content -LiteralPath $fixturePath -Encoding utf8

        Get-RelationalMappingVersionFromSource -SchemaHashConstantsPath $fixturePath | Should -Be "v42"
    }

    It "reads a v<number> constant from the real repo source file, whatever the release line's value" {
        $constantsPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../../src/dms/core/EdFi.DataManagementService.Core/Utilities/SchemaHashConstants.cs"))
        Get-RelationalMappingVersionFromSource -SchemaHashConstantsPath $constantsPath | Should -MatchExactly '^v[0-9]+$'
    }

    It "fails on a missing file or an ambiguous constant" {
        { Get-RelationalMappingVersionFromSource -SchemaHashConstantsPath (Join-Path $TestDrive "absent.cs") } |
            Should -Throw "*was not found*"

        $ambiguousPath = Join-Path $TestDrive "Ambiguous.cs"
        @(
            'public const string RelationalMappingVersion = "v2";',
            'public const string RelationalMappingVersion = "v3";'
        ) | Set-Content -LiteralPath $ambiguousPath -Encoding utf8
        { Get-RelationalMappingVersionFromSource -SchemaHashConstantsPath $ambiguousPath } |
            Should -Throw "*Expected exactly one RelationalMappingVersion constant*found 2*"
    }
}

Describe "New-TemplateRestoreManifest" {
    BeforeAll {
        function script:New-ManifestArgumentSet {
            param (
                [ValidateSet("postgresql", "mssql")]
                [string]$DatabaseEngine = "postgresql"
            )

            $arguments = @{
                PackageId                = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0"
                PackageVersion           = "1.0.123"
                DatabaseEngine           = $DatabaseEngine
                TemplateKind             = "Minimal"
                DataStandardVersion      = "5.2.0"
                ProjectName              = [string[]]@("edfi")
                ApiSchemaFormatVersion   = "1.0.0"
                EffectiveSchemaHash      = ("ab" * 32)
                ResourceKeyCount         = 42
                ResourceKeySeedHashB64   = [System.Convert]::ToBase64String([byte[]](1..32))
                RelationalMappingVersion = "v2"
                EngineVersion            = "16.8"
                DocumentJsonColumnType   = "jsonb"
                Inventory                = @{
                    schemas    = @(
                        @{ schemaName = "public"; objects = @() },
                        @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "TABLE" }) }
                    )
                    principals = @()
                }
                ArtifactFileName         = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0.sql"
                ArtifactSha256           = ("cd" * 32)
            }
            if ($DatabaseEngine -eq "mssql") {
                $arguments.PackageId = "EdFi.Api.Minimal.Template.MsSql.5.2.0"
                $arguments.EngineVersion = "17.0.900.7"
                $arguments.DatabaseCompatibilityLevel = 170
                $arguments.MssqlPhysicalSchemaVersion = "v2"
                $arguments.DocumentJsonColumnType = "json"
                $arguments.ArtifactFileName = "EdFi.Api.Minimal.Template.MsSql.5.2.0.bak"
            }
            return $arguments
        }
    }

    It "produces a shape-valid manifest with the canonical inventory embedded in sorted order" {
        $arguments = New-ManifestArgumentSet
        $manifest = New-TemplateRestoreManifest @arguments

        { Assert-RestoreManifestShape -Manifest $manifest } | Should -Not -Throw

        # Embedded inventory is canonical: schemas sorted, types lowercased.
        @($manifest.inventory.schemas | ForEach-Object { $_.schemaName }) | Should -Be @("dms", "public")
        $manifest.inventory.schemas[0].objects[0].type | Should -Be "table"
        $manifest.inventorySha256 | Should -Be (Get-CanonicalInventoryHash -Inventory $arguments.Inventory)

        # And it survives a JSON round trip through the consumer-side validator.
        $roundTripped = ($manifest | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        { Assert-RestoreManifestShape -Manifest $roundTripped } | Should -Not -Throw
    }

    It "preserves positional PostgreSQL manifest arguments and bytes" {
        $fixture = Join-Path $PSScriptRoot "../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Fixtures/DataStoreProvisioning/Manifest/restore-manifest.postgresql.json"
        $f = Read-RestoreManifest -DatabaseEngine postgresql -Path $fixture
        $positional = New-TemplateRestoreManifest $f.packageId $f.packageVersion $f.databaseEngine $f.templateKind `
            $f.dataStandardVersion $f.projects $f.apiSchemaFormatVersion $f.effectiveSchemaHash $f.resourceKeyCount `
            $f.resourceKeySeedHashB64 $f.relationalMappingVersion $f.engineVersion $null $f.documentJsonColumnType `
            $f.inventory $f.artifactFileName $f.artifactSha256
        $json = ($positional | ConvertTo-Json -Depth 10).Replace("`r`n", "`n") + "`n"
        $bytes = [Text.Encoding]::UTF8.GetBytes($json)
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) | Should -BeExactly (Get-FileHash $fixture).Hash
    }

    It "enforces the engine-conditional compatibility-level rules at assembly time" {
        $missingCompatibility = New-ManifestArgumentSet -DatabaseEngine mssql
        $missingCompatibility.Remove("DatabaseCompatibilityLevel")
        { New-TemplateRestoreManifest @missingCompatibility } | Should -Throw "*DatabaseCompatibilityLevel is required for mssql*"

        $unwantedCompatibility = New-ManifestArgumentSet -DatabaseEngine postgresql
        $unwantedCompatibility.DatabaseCompatibilityLevel = 160
        { New-TemplateRestoreManifest @unwantedCompatibility } | Should -Throw "*must not be supplied for postgresql*"
    }
}

Describe "Assert-RestoreManifestMatchesDatabase" {
    BeforeAll {
        function script:New-MatchingFactsAndManifest {
            param (
                [ValidateSet("postgresql", "mssql")]
                [string]$DatabaseEngine = "postgresql"
            )

            $inventory = @{
                schemas    = @(
                    @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }) },
                    @{ schemaName = "edfi"; objects = @(@{ name = "School"; type = "table" }) },
                    @{ schemaName = "tracked_changes_edfi"; objects = @(@{ name = "School"; type = "table" }) },
                    @{ schemaName = $(if ($DatabaseEngine -eq "mssql") { "dbo" } else { "public" }); objects = @() }
                )
                principals = @()
            }

            $facts = [pscustomobject]@{
                ApiSchemaFormatVersion     = "1.0.0"
                EffectiveSchemaHash        = ("ab" * 32)
                ResourceKeyCount           = 42
                ResourceKeySeedHashB64     = [System.Convert]::ToBase64String([byte[]](1..32))
                EngineVersion              = $(if ($DatabaseEngine -eq "mssql") { "17.0.900.7" } else { "16.8" })
                MssqlPhysicalSchemaVersion = $(if ($DatabaseEngine -eq "mssql") { "v2" })
                DatabaseCompatibilityLevel = $(if ($DatabaseEngine -eq "mssql") { 170 } else { $null })
                DocumentJsonColumnType     = (Get-RestoreDocumentJsonBaselineType -DatabaseEngine $DatabaseEngine)
                FullInventory              = $inventory
                ArtifactInventory          = $inventory
            }

            $manifestArguments = @{
                PackageId                = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0"
                PackageVersion           = "1.0.123"
                DatabaseEngine           = $DatabaseEngine
                TemplateKind             = "Minimal"
                DataStandardVersion      = "5.2.0"
                ProjectName              = [string[]]@("edfi")
                ApiSchemaFormatVersion   = $facts.ApiSchemaFormatVersion
                EffectiveSchemaHash      = $facts.EffectiveSchemaHash
                ResourceKeyCount         = $facts.ResourceKeyCount
                ResourceKeySeedHashB64   = $facts.ResourceKeySeedHashB64
                RelationalMappingVersion = "v2"
                EngineVersion            = $facts.EngineVersion
                DocumentJsonColumnType   = $facts.DocumentJsonColumnType
                Inventory                = $facts.ArtifactInventory
                ArtifactFileName         = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0.sql"
                ArtifactSha256           = ("cd" * 32)
            }
            if ($DatabaseEngine -eq "mssql") {
                $manifestArguments.PackageId = "EdFi.Api.Minimal.Template.MsSql.5.2.0"
                $manifestArguments.MssqlPhysicalSchemaVersion = $facts.MssqlPhysicalSchemaVersion
                $manifestArguments.DatabaseCompatibilityLevel = 170
                $manifestArguments.ArtifactFileName = "EdFi.Api.Minimal.Template.MsSql.5.2.0.bak"
            }

            return [pscustomobject]@{
                Facts    = $facts
                Manifest = (New-TemplateRestoreManifest @manifestArguments)
            }
        }
    }

    It "passes when the database facts match the manifest exactly on both engines" {
        foreach ($engine in @("postgresql", "mssql")) {
            $pair = New-MatchingFactsAndManifest -DatabaseEngine $engine
            { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine $engine } |
                Should -Not -Throw
        }
    }

    It "reports each effective-schema field mismatch by name" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.EffectiveSchemaHash = ("ee" * 32)
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*effectiveSchemaHash: manifest*"

        $pair = New-MatchingFactsAndManifest
        $pair.Facts.ApiSchemaFormatVersion = "9.9.9"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*apiSchemaFormatVersion: manifest '1.0.0' vs database '9.9.9'*"

        $pair = New-MatchingFactsAndManifest
        $pair.Facts.ResourceKeyCount = 41
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*resourceKeyCount: manifest '42' vs database '41'*"

        $pair = New-MatchingFactsAndManifest
        $pair.Facts.ResourceKeySeedHashB64 = [System.Convert]::ToBase64String([byte[]](32..63))
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*resourceKeySeedHashB64*differs*"
    }

    It "reports the physical-baseline mismatches: DocumentJson type against the manifest and against the engine baseline, and the MSSQL compatibility level" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.DocumentJsonColumnType = "varchar"
        $failure = { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql }
        $failure | Should -Throw "*documentJsonColumnType: manifest 'jsonb' vs database 'varchar'*"
        $failure | Should -Throw "*database 'varchar' vs the postgresql baseline 'jsonb'*"

        $pair = New-MatchingFactsAndManifest -DatabaseEngine mssql
        $pair.Facts.DatabaseCompatibilityLevel = 160
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine mssql } |
            Should -Throw "*databaseCompatibilityLevel: manifest '170' vs database '160'*"
    }

    It "rejects a narrowed SQL Server DocumentJson column even when the manifest declares the same narrowed type, and accepts native json" {
        $pair = New-MatchingFactsAndManifest -DatabaseEngine mssql
        $pair.Facts.DocumentJsonColumnType | Should -BeExactly "json"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine mssql } |
            Should -Not -Throw

        $pair.Facts.DocumentJsonColumnType = "nvarchar(4000)"
        $pair.Manifest.documentJsonColumnType = "nvarchar(4000)"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine mssql } |
            Should -Throw "*documentJsonColumnType: database 'nvarchar(4000)' vs the mssql baseline 'json'*"
    }

    It "rejects a restored database whose marker differs from its verified manifest" {
        $pair = New-MatchingFactsAndManifest -DatabaseEngine mssql
        $pair.Facts.MssqlPhysicalSchemaVersion = "v1"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine mssql } |
            Should -Throw "*mssqlPhysicalSchemaVersion*"
    }

    It "rejects NUL in live SQL Server <Field>" -ForEach @(
        @{ Field = "MssqlPhysicalSchemaVersion"; Value = "v2`0" }
        @{ Field = "DocumentJsonColumnType"; Value = "js`0on" }
    ) {
        $pair = New-MatchingFactsAndManifest -DatabaseEngine mssql
        $pair.Facts.$Field = $Value
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine mssql } |
            Should -Throw "*$Field*"
    }

    It "reports an inventory divergence through the independently recomputed canonical hash" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.ArtifactInventory = @{
            schemas    = @(
                @{ schemaName = "dms"; objects = @(@{ name = "Document"; type = "table" }, @{ name = "Contaminant"; type = "table" }) },
                @{ schemaName = "edfi"; objects = @(@{ name = "School"; type = "table" }) },
                @{ schemaName = "tracked_changes_edfi"; objects = @(@{ name = "School"; type = "table" }) },
                @{ schemaName = "public"; objects = @() }
            )
            principals = @()
        }
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*inventorySha256: manifest*independently derived*"
    }

    It "aggregates multiple mismatches under the caller's database description" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.EffectiveSchemaHash = ("ee" * 32)
        $pair.Facts.ResourceKeyCount = 1
        $failure = { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql -DatabaseDescription "Scratch database 'x'" }
        $failure | Should -Throw "*Scratch database 'x' does not match the restore manifest*"
        $failure | Should -Throw "*effectiveSchemaHash*"
        $failure | Should -Throw "*resourceKeyCount*"
    }

    It "accepts a live server whose major version is at or above the manifest's engine major" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.EngineVersion = "17.2 (Debian 17.2-1.pgdg120+1)"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Not -Throw
    }

    It "rejects a live server whose major version is below the manifest's engine major on both engines" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.EngineVersion = "15.4"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*engineVersion: the live server major 15 is lower than the manifest's engine major 16*cannot be restored on an older server*"

        $pair = New-MatchingFactsAndManifest -DatabaseEngine mssql
        $pair.Facts.EngineVersion = "16.0.1000.6"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine mssql } |
            Should -Throw "*engineVersion: the live server major 16 is lower than the manifest's engine major 17*"
    }

    It "rejects an unparsable engine version on either side instead of silently passing" {
        $pair = New-MatchingFactsAndManifest
        $pair.Facts.EngineVersion = "unknown"
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $pair.Facts -DatabaseEngine postgresql } |
            Should -Throw "*engineVersion: cannot parse a leading major version*"
    }

    It "reports a manifest whose engine differs from the selected engine" {
        $pair = New-MatchingFactsAndManifest -DatabaseEngine postgresql
        $mssqlFacts = (New-MatchingFactsAndManifest -DatabaseEngine mssql).Facts
        { Assert-RestoreManifestMatchesDatabase -Manifest $pair.Manifest -Facts $mssqlFacts -DatabaseEngine mssql } |
            Should -Throw "*databaseEngine: manifest 'postgresql' vs selected engine 'mssql'*"
    }
}

Describe "Get-FileSha256Hex" {
    It "matches Get-FileHash and is lowercase hex" {
        $filePath = Join-Path $TestDrive "hash-me.bin"
        [System.IO.File]::WriteAllBytes($filePath, [byte[]](0..255))

        $hash = Get-FileSha256Hex -Path $filePath
        $hash | Should -Be (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $hash | Should -Match '^[0-9a-f]{64}$'
    }

    It "throws for a missing file" {
        { Get-FileSha256Hex -Path (Join-Path $TestDrive "absent.bin") } | Should -Throw "*does not exist*"
    }

    It "resolves relative paths against the PowerShell location, not the process working directory" {
        $workspace = Join-Path $TestDrive ([Guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $workspace -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $workspace "rel.bin") -Value "relative bytes"
        Push-Location $workspace
        try {
            Get-FileSha256Hex -Path "./rel.bin" | Should -Be (Get-FileSha256Hex -Path (Join-Path $workspace "rel.bin"))
        }
        finally {
            Pop-Location
        }
    }
}
