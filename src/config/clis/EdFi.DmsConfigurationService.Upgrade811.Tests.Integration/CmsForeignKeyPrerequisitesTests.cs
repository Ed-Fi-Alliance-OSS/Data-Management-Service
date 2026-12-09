// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
[NonParallelizable]
internal class Given_cms_foreign_key_prerequisites(DatabaseProvider provider)
{
    private const string Document = """{"school":17}""";
    private readonly CmsTestDatabase _cms = new(provider);
    private readonly DmsTestDatabase _primary = new(DatabaseProvider.Mssql);
    private readonly DmsSchemaIdentity _schema = new(DmsTestDatabase.CacheInventory());
    private bool Postgres => provider == DatabaseProvider.Postgresql;

    [SetUp]
    public void CreateSelection()
    {
        _cms.Create(Postgres ? "" : "COLLATE Latin1_General_100_CS_AS");
        _cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        _primary.Create("district");
        MssqlCacheFixture.CreateCache(_primary.Connection);
        _primary.Connection.Execute(
            "INSERT INTO dms.DocumentCache (DocumentId, DocumentJson, StreamEtag) VALUES (41, @Document, 'EtAg ')",
            new { Document }
        );
    }

    [TearDown]
    public void DropSelection()
    {
        _primary.Dispose();
        _cms.Dispose();
    }

    private (int Exit, string Output, string Error) RunSelection(UpgradeMode mode)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var preflight = UpgradeCommand.CreatePreflight(output, error, _schema, new(_schema));
        int exit = preflight.Run(mode, new(_cms.Selection, [_primary.Primary]));
        return (exit, output.ToString(), error.ToString());
    }

    private string[] Journal() =>
        _cms
            .Connection.Query<string>($"SELECT ScriptName FROM {_cms.JournalTable} ORDER BY ScriptName")
            .ToArray();

    private void VerifyPrimaryState(bool native)
    {
        _primary
            .Connection.ExecuteScalar<string>(
                """
                SELECT TYPE_NAME(user_type_id) FROM sys.columns
                WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = 'DocumentJson'
                """
            )
            .Should()
            .Be(native ? "json" : "nvarchar");
        if (native)
        {
            _primary
                .Connection.QuerySingle<(short, string)>(
                    "SELECT SingletonId, MssqlPhysicalSchemaVersion FROM dms.MssqlPhysicalSchema"
                )
                .Should()
                .Be(((short)1, "v2"));
        }
        else
        {
            _primary
                .Connection.ExecuteScalar<int?>("SELECT OBJECT_ID(N'dms.MssqlPhysicalSchema')")
                .Should()
                .BeNull();
        }
        var row = _primary.Connection.QuerySingle<(long Id, string Json, string EtagHex)>(
            """
            SELECT DocumentId, CONVERT(nvarchar(max), DocumentJson),
                   CONVERT(varchar(128), CONVERT(varbinary(64), StreamEtag), 2) FROM dms.DocumentCache
            """
        );
        row.Should().Be((41L, Document, "4574416720"));
    }

    private void AssertBlockedWithoutWrites(string expectedReason)
    {
        var journalBefore = Journal();
        VerifyPrimaryState(native: false);
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            var (exit, output, error) = RunSelection(mode);
            exit.Should().Be(1, "{0}\n{1}", output, error);
            error.Should().BeEmpty();
            output
                .Should()
                .Contain("cms [Blocked]")
                .And.Contain(expectedReason)
                .And.Contain("district [Pending]");
            Journal().Should().Equal(journalBefore);
            VerifyPrimaryState(native: false);
        }
    }

    private void DropIncomingForeignKeys(string table)
    {
        if (Postgres)
        {
            var constraints = _cms.Connection.Query<(string Schema, string Table, string Name)>(
                """
                SELECT ns.nspname, rel.relname, c.conname
                FROM pg_catalog.pg_constraint c
                JOIN pg_catalog.pg_class rel ON rel.oid = c.conrelid
                JOIN pg_catalog.pg_namespace ns ON ns.oid = rel.relnamespace
                WHERE c.contype = 'f'
                  AND c.confrelid = pg_catalog.to_regclass(pg_catalog.format('dmscs.%I', @table))
                """,
                new { table }
            );
            foreach (var (schema, rel, name) in constraints)
            {
                _cms.Connection.Execute($"""ALTER TABLE "{schema}"."{rel}" DROP CONSTRAINT "{name}" """);
            }
        }
        else
        {
            var constraints = _cms.Connection.Query<(string Schema, string Table, string Name)>(
                """
                SELECT SCHEMA_NAME(t.schema_id), t.name, fk.name
                FROM sys.foreign_keys fk
                JOIN sys.tables t ON t.object_id = fk.parent_object_id
                WHERE fk.referenced_object_id = OBJECT_ID(@table, N'U')
                """,
                new { table = $"dmscs.{table}" }
            );
            foreach (var (schema, rel, name) in constraints)
            {
                _cms.Connection.Execute($"ALTER TABLE [{schema}].[{rel}] DROP CONSTRAINT [{name}]");
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_both_verbs_when_an_incoming_foreign_key_is_bound_to_the_legacy_datastore_key(
        bool disabledOrNotValid
    )
    {
        if (Postgres)
        {
            var suffix = disabledOrNotValid ? "NOT VALID" : "";
            _cms.Connection.Execute(
                $"""
                CREATE TABLE public."OperatorLegacyRef" (
                    "TenantId" BIGINT NULL,
                    "StoreName" VARCHAR(256) NOT NULL,
                    CONSTRAINT "FK_OperatorLegacyRef_DataStore"
                        FOREIGN KEY ("TenantId", "StoreName")
                        REFERENCES dmscs."DataStore" ("TenantId", "Name") {suffix}
                )
                """
            );
        }
        else
        {
            _cms.Connection.Execute(
                """
                CREATE TABLE dbo.OperatorLegacyRef (
                    TenantId BIGINT NULL,
                    StoreName NVARCHAR(256) NOT NULL,
                    CONSTRAINT FK_OperatorLegacyRef_DataStore
                        FOREIGN KEY (TenantId, StoreName)
                        REFERENCES dmscs.DataStore (TenantId, Name)
                )
                """
            );
            if (disabledOrNotValid)
            {
                _cms.Connection.Execute(
                    "ALTER TABLE dbo.OperatorLegacyRef NOCHECK CONSTRAINT FK_OperatorLegacyRef_DataStore"
                );
            }
        }

        AssertBlockedWithoutWrites("UX_DataStore_TenantId_Name");
    }

    [Test]
    public void It_allows_legacy_key_replacement_with_foreign_keys_bound_to_other_keys()
    {
        if (Postgres)
        {
            _cms.Connection.Execute(
                """
                ALTER TABLE dmscs."DataStore" DROP CONSTRAINT "UX_DataStore_TenantId_Name";
                ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "UX_Operator_DataStore_TenantId_Name"
                    UNIQUE NULLS NOT DISTINCT ("TenantId", "Name");
                CREATE TABLE public."OperatorOtherKeyRef" (
                    "DataStoreId" INT NOT NULL REFERENCES dmscs."DataStore" ("Id"),
                    "TenantId" BIGINT NULL,
                    "StoreName" VARCHAR(256) NOT NULL,
                    CONSTRAINT "FK_OperatorOtherKeyRef_AlternateUnique"
                        FOREIGN KEY ("TenantId", "StoreName")
                        REFERENCES dmscs."DataStore" ("TenantId", "Name")
                );
                ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "UX_DataStore_TenantId_Name"
                    UNIQUE NULLS NOT DISTINCT ("TenantId", "Name");
                """
            );
        }
        else
        {
            _cms.Connection.Execute(
                """
                ALTER TABLE dmscs.DataStore DROP CONSTRAINT UX_DataStore_TenantId_Name;
                ALTER TABLE dmscs.DataStore ADD CONSTRAINT UX_Operator_DataStore_TenantId_Name
                    UNIQUE (TenantId, Name);
                CREATE TABLE dbo.OperatorOtherKeyRef (
                    DataStoreId INT NOT NULL REFERENCES dmscs.DataStore (Id),
                    TenantId BIGINT NULL,
                    StoreName NVARCHAR(256) NOT NULL,
                    CONSTRAINT FK_OperatorOtherKeyRef_AlternateUnique
                        FOREIGN KEY (TenantId, StoreName)
                        REFERENCES dmscs.DataStore (TenantId, Name)
                );
                ALTER TABLE dmscs.DataStore ADD CONSTRAINT UX_DataStore_TenantId_Name
                    UNIQUE (TenantId, Name);
                """
            );
        }

        var dry = RunSelection(UpgradeMode.DryRun);
        dry.Exit.Should().Be(0, "{0}\n{1}", dry.Output, dry.Error);
        dry.Output.Should().Contain("cms [Pending]").And.Contain("district [Pending]");

        var apply = RunSelection(UpgradeMode.Apply);
        apply.Exit.Should().Be(0, "{0}\n{1}", apply.Output, apply.Error);
        apply.Output.Should().Contain("cms [Target]").And.Contain("district [Target]");
        Journal().Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(provider));
        VerifyPrimaryState(native: true);

        var rerun = RunSelection(UpgradeMode.DryRun);
        rerun.Exit.Should().Be(0, "{0}\n{1}", rerun.Output, rerun.Error);
        rerun
            .Output.Should()
            .Contain("cms [Target]")
            .And.Contain("district [Target]")
            .And.NotContain("[Pending]");
    }

    [Test]
    public void It_accepts_the_unjournaled_0040_replay_boundary_with_an_incoming_foreign_key_on_the_canonical_key()
    {
        _cms.DeployThrough(CmsJournal.Uniqueness);
        _cms.DeleteJournal(CmsJournal.Uniqueness);

        if (Postgres)
        {
            _cms.Connection.Execute(
                """
                CREATE TABLE public."OperatorCanonicalRef" (
                    "TenantId" BIGINT NULL,
                    "NameKey" TEXT COLLATE "C" NULL,
                    CONSTRAINT "FK_OperatorCanonicalRef_DataStore"
                        FOREIGN KEY ("TenantId", "NameKey")
                        REFERENCES dmscs."DataStore" ("TenantId", "NameComparisonKey")
                )
                """
            );
        }
        else
        {
            _cms.Connection.Execute(
                """
                CREATE TABLE dbo.OperatorCanonicalRef (
                    TenantId BIGINT NULL,
                    NameKey VARBINARY(516) NULL,
                    CONSTRAINT FK_OperatorCanonicalRef_DataStore
                        FOREIGN KEY (TenantId, NameKey)
                        REFERENCES dmscs.DataStore (TenantId, NameComparisonKey)
                )
                """
            );
        }

        var dry = RunSelection(UpgradeMode.DryRun);
        dry.Exit.Should().Be(0, "{0}\n{1}", dry.Output, dry.Error);
        dry.Output.Should().Contain("cms [Pending]").And.Contain(CmsJournal.Uniqueness);

        var apply = RunSelection(UpgradeMode.Apply);
        apply.Exit.Should().Be(0, "{0}\n{1}", apply.Output, apply.Error);
        apply.Output.Should().Contain("cms [Target]").And.Contain("district [Target]");
        Journal().Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(provider));
        VerifyPrimaryState(native: true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_both_verbs_when_tenant_is_renamed(bool afterManage)
    {
        if (afterManage)
        {
            _cms.DeployThrough(CmsJournal.Manage);
        }

        _cms.Connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."Tenant" RENAME TO "Tenant_Renamed" """
                : "EXEC sys.sp_rename N'dmscs.Tenant', N'Tenant_Renamed'"
        );

        AssertBlockedWithoutWrites("dmscs.Tenant(Id)");
    }

    [TestCase("datastore-composite-pk", "dmscs.DataStore(Id)")]
    [TestCase("datastore-non-unique-index", "dmscs.DataStore(Id)")]
    [TestCase("tenant-filtered-unique-index", "dmscs.Tenant(Id)")]
    [TestCase("tenant-unusable-unique-key", "dmscs.Tenant(Id)")]
    [TestCase("tenant-incompatible-type", "dmscs.Tenant(Id)")]
    public void It_blocks_both_verbs_when_a_referenced_parent_id_key_is_ineligible(
        string scenario,
        string expectedParent
    )
    {
        switch (scenario)
        {
            case "datastore-composite-pk":
                DropIncomingForeignKeys("DataStore");
                _cms.Connection.Execute(
                    Postgres
                        ? """
                        ALTER TABLE dmscs."DataStore" DROP CONSTRAINT "PK_DataStore";
                        ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "PK_DataStore" PRIMARY KEY ("Id", "Name");
                        """
                        : """
                        ALTER TABLE dmscs.DataStore DROP CONSTRAINT PK_DataStore;
                        ALTER TABLE dmscs.DataStore ADD CONSTRAINT PK_DataStore PRIMARY KEY (Id, Name);
                        """
                );
                break;

            case "datastore-non-unique-index":
                DropIncomingForeignKeys("DataStore");
                _cms.Connection.Execute(
                    Postgres
                        ? """
                        ALTER TABLE dmscs."DataStore" DROP CONSTRAINT "PK_DataStore";
                        CREATE INDEX "IX_DataStore_Id_NonUnique" ON dmscs."DataStore" ("Id");
                        """
                        : """
                        ALTER TABLE dmscs.DataStore DROP CONSTRAINT PK_DataStore;
                        CREATE INDEX IX_DataStore_Id_NonUnique ON dmscs.DataStore (Id);
                        """
                );
                break;

            case "tenant-filtered-unique-index":
                DropIncomingForeignKeys("Tenant");
                _cms.Connection.Execute(
                    Postgres
                        ? """
                        ALTER TABLE dmscs."Tenant" DROP CONSTRAINT "PK_Tenant";
                        CREATE UNIQUE INDEX "UX_Tenant_Id_Partial" ON dmscs."Tenant" ("Id") WHERE "Id" > 0;
                        """
                        : """
                        ALTER TABLE dmscs.Tenant DROP CONSTRAINT PK_Tenant;
                        CREATE UNIQUE INDEX UX_Tenant_Id_Filtered ON dmscs.Tenant (Id) WHERE Id > 0;
                        """
                );
                break;

            case "tenant-unusable-unique-key":
                DropIncomingForeignKeys("Tenant");
                _cms.Connection.Execute(
                    Postgres
                        ? """
                        ALTER TABLE dmscs."Tenant" DROP CONSTRAINT "PK_Tenant";
                        ALTER TABLE dmscs."Tenant" ADD CONSTRAINT "UX_Tenant_Id_Deferrable" UNIQUE ("Id") DEFERRABLE;
                        """
                        : """
                        ALTER TABLE dmscs.Tenant DROP CONSTRAINT PK_Tenant;
                        CREATE UNIQUE NONCLUSTERED INDEX UX_Tenant_Id_Disabled ON dmscs.Tenant (Id);
                        ALTER INDEX UX_Tenant_Id_Disabled ON dmscs.Tenant DISABLE;
                        """
                );
                break;

            case "tenant-incompatible-type":
                DropIncomingForeignKeys("Tenant");
                _cms.Connection.Execute(
                    Postgres
                        ? """
                        ALTER TABLE dmscs."Tenant" DROP CONSTRAINT "PK_Tenant";
                        ALTER TABLE dmscs."Tenant" ALTER COLUMN "Id" DROP IDENTITY;
                        ALTER TABLE dmscs."Tenant" ALTER COLUMN "Id" TYPE VARCHAR(50) USING "Id"::text;
                        ALTER TABLE dmscs."Tenant" ADD CONSTRAINT "PK_Tenant" PRIMARY KEY ("Id");
                        """
                        : """
                        ALTER TABLE dmscs.Tenant DROP CONSTRAINT PK_Tenant;
                        ALTER TABLE dmscs.Tenant DROP COLUMN Id;
                        ALTER TABLE dmscs.Tenant ADD Id INT NOT NULL CONSTRAINT PK_Tenant PRIMARY KEY;
                        """
                );
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        AssertBlockedWithoutWrites(expectedParent);
    }

    [Test]
    public void It_allows_an_eligible_non_primary_single_column_unique_key_on_tenant()
    {
        DropIncomingForeignKeys("Tenant");
        _cms.Connection.Execute(
            Postgres
                ? """
                ALTER TABLE dmscs."Tenant" DROP CONSTRAINT "PK_Tenant";
                CREATE UNIQUE INDEX "UX_Tenant_Id_Standalone" ON dmscs."Tenant" ("Id");
                """
                : """
                ALTER TABLE dmscs.Tenant DROP CONSTRAINT PK_Tenant;
                CREATE UNIQUE INDEX UX_Tenant_Id_Standalone ON dmscs.Tenant (Id);
                """
        );

        var dry = RunSelection(UpgradeMode.DryRun);
        dry.Exit.Should().Be(0, "{0}\n{1}", dry.Output, dry.Error);
        dry.Output.Should().Contain("cms [Pending]").And.Contain("district [Pending]");

        var apply = RunSelection(UpgradeMode.Apply);
        apply.Exit.Should().Be(0, "{0}\n{1}", apply.Output, apply.Error);
        apply.Output.Should().Contain("cms [Target]").And.Contain("district [Target]");
        Journal().Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(provider));
        VerifyPrimaryState(native: true);
    }
}

[TestFixture]
internal class Given_mssql_cms_foreign_key_visibility
{
    private readonly CmsTestDatabase _cms = new(DatabaseProvider.Mssql);

    [SetUp]
    public void CreateDatabase()
    {
        _cms.Create("COLLATE Latin1_General_100_CS_AS");
        _cms.DeployThrough(CmsTestDatabase.BaselineEnd);
    }

    [TearDown]
    public void DropDatabase() => _cms.Dispose();

    [Test]
    public void It_blocks_0040_when_a_reader_cannot_verify_incoming_foreign_keys_across_schemas()
    {
        _cms.Connection.Execute(
            """
            CREATE TABLE dbo.HiddenLegacyRef (
                TenantId BIGINT NULL,
                StoreName NVARCHAR(256) NOT NULL,
                CONSTRAINT FK_HiddenLegacyRef_DataStore
                    FOREIGN KEY (TenantId, StoreName)
                    REFERENCES dmscs.DataStore (TenantId, Name)
            );
            CREATE USER SchemaOnlyReader WITHOUT LOGIN;
            GRANT VIEW DEFINITION ON SCHEMA::dmscs TO SchemaOnlyReader;
            GRANT SELECT ON dbo.dmscs_SchemaVersions TO SchemaOnlyReader;
            EXECUTE AS USER = 'SchemaOnlyReader';
            """
        );
        try
        {
            _cms.Connection.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = N'FK_HiddenLegacyRef_DataStore'"
                )
                .Should()
                .Be(0);
            var result = CmsJournal.Inspect(_cms.Connection, DatabaseProvider.Mssql);
            result.State.Should().Be(UpgradeState.Blocked, result.Detail);
            result.Detail.Should().Contain("VIEW DEFINITION");
        }
        finally
        {
            _cms.Connection.Execute("REVERT");
        }
    }
}
