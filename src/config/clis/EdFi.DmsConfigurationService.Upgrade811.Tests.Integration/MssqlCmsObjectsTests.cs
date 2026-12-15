// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_mssql_cms_upgrade_objects
{
    private readonly CmsTestDatabase _cms = new(DatabaseProvider.Mssql);

    [SetUp]
    public void CreateDatabase() => _cms.Create("COLLATE Latin1_General_100_CS_AS");

    [TearDown]
    public void DropDatabase() => _cms.Dispose();

    private void VerifyPreflight(UpgradeState expected, string detail, UpgradeMode mode = UpgradeMode.DryRun)
    {
        var inspector = new ConnectedDatabaseInspector(
            (connection, database) => CmsJournal.Inspect(connection, database.Provider)
        );
        using var output = new StringWriter();
        var preflight = new SelectionPreflight(output, inspector.Inspect, _ =>
            throw new AssertionException("The CMS writer was invoked.")
        );
        var journal = $"SELECT ScriptName FROM {_cms.JournalTable} ORDER BY Id";
        var before = _cms.Connection.Query<string>(journal).ToArray();
        var exit = preflight.Run(mode, new(_cms.Selection, []));
        output.ToString().Should().Contain($"cms [{expected}]").And.Contain(detail);
        exit.Should().Be(expected == UpgradeState.Blocked ? 1 : 0);
        _cms.Connection.Query<string>(journal).Should().Equal(before);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_accepts_the_second_database_collation_and_preserves_an_operator_index(bool replay)
    {
        _cms.DeployThrough(replay ? CmsJournal.Manage : CmsJournal.Snapshots);
        _cms.Connection.Execute("CREATE UNIQUE INDEX OperatorDisplayName ON dmscs.DataStoreManage(Name)");
        _cms.Connection.Query<string>(
                """
                SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('dmscs.DataStoreManage')
                    AND name IN ('Name', 'Status') ORDER BY column_id
                """
            )
            .Should()
            .Equal("Latin1_General_100_CS_AS", "Latin1_General_100_BIN2");
        _cms.Connection.QuerySingle<(int Temporal, bool InMemory, bool FileTable)>(
                """
                SELECT CONVERT(int, temporal_type), is_memory_optimized, is_filetable
                FROM sys.tables WHERE object_id = OBJECT_ID('dmscs.DataStoreManage')
                """
            )
            .Should()
            .Be((0, false, false));
        if (replay)
        {
            _cms.DeleteJournal(CmsJournal.Manage);
        }
        else
        {
            _cms.Connection.Execute("CREATE TABLE dmscs.DataStoreManage_0041_Expected (id int)");
        }
        VerifyPreflight(
            replay ? UpgradeState.Pending : UpgradeState.Target,
            replay ? CmsJournal.Manage : "match the target"
        );
        _cms.Connection.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dmscs.DataStoreManage') AND name = 'OperatorDisplayName'"
            )
            .Should()
            .Be(1);
    }

    [Test]
    public void It_blocks_an_explicit_collation_replaced_by_the_database_default()
    {
        _cms.DeployThrough(CmsJournal.Snapshots);
        _cms.Connection.Execute(
            """
            DECLARE @lease nvarchar(max) = (SELECT definition FROM sys.check_constraints
                WHERE object_id = OBJECT_ID('dmscs.CK_EducationOrganizationSnapshotTarget_Lease'));
            ALTER TABLE dmscs.EducationOrganizationSnapshotTarget DROP CONSTRAINT CK_EducationOrganizationSnapshotTarget_Lease;
            ALTER TABLE dmscs.EducationOrganizationSnapshotTarget ALTER COLUMN LeaseOwner nvarchar(32) COLLATE database_default NULL;
            EXEC(N'ALTER TABLE dmscs.EducationOrganizationSnapshotTarget ADD CONSTRAINT CK_EducationOrganizationSnapshotTarget_Lease CHECK ' + @lease);
            """
        );
        VerifyPreflight(UpgradeState.Blocked, "column LeaseOwner");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_the_reserved_sibling_before_any_deployer_can_run(bool replay)
    {
        _cms.DeployThrough(replay ? CmsJournal.Manage : CmsTestDatabase.BaselineEnd);
        if (replay)
        {
            _cms.DeleteJournal(CmsJournal.Manage);
        }
        _cms.Connection.Execute("CREATE VIEW dmscs.DataStoreManage_0041_Expected AS SELECT 1 AS id");
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            VerifyPreflight(UpgradeState.Blocked, "reserved dmscs.DataStoreManage_0041_Expected", mode);
        }
    }

    [Test]
    public void It_blocks_when_a_schema_reader_cannot_see_the_reserved_name()
    {
        _cms.DeployThrough(CmsJournal.Uniqueness);
        _cms.Connection.Execute(
            """
            CREATE USER CatalogReader WITHOUT LOGIN;
            GRANT VIEW DEFINITION ON SCHEMA::dmscs TO CatalogReader;
            GRANT SELECT ON dbo.dmscs_SchemaVersions TO CatalogReader;
            CREATE TABLE dmscs.DataStoreManage_0041_Expected (Id int);
            DENY VIEW DEFINITION ON dmscs.DataStoreManage_0041_Expected TO CatalogReader;
            EXECUTE AS USER = 'CatalogReader';
            """
        );
        try
        {
            _cms.Connection.ExecuteScalar<int?>("SELECT OBJECT_ID('dmscs.DataStoreManage_0041_Expected')")
                .Should()
                .BeNull();
            var result = CmsJournal.Inspect(_cms.Connection, DatabaseProvider.Mssql);
            result.State.Should().Be(UpgradeState.Blocked, result.Detail);
            result.Detail.Should().Contain("visibility of dmscs object definitions");
        }
        finally
        {
            _cms.Connection.Execute("REVERT");
        }
    }

    [Test]
    public void It_checks_the_expression_of_a_persisted_computed_column_on_0041_replay()
    {
        _cms.DeployThrough(CmsJournal.Uniqueness);
        using var resource = typeof(Backend.Mssql.Deploy.DatabaseDeploy).Assembly.GetManifestResourceStream(
            _cms.Prefix + CmsJournal.Manage
        )!;
        using var reader = new StreamReader(resource);
        var ddl = reader
            .ReadToEnd()
            .Replace("HASHBYTES(''SHA2_256''", "HASHBYTES(''SHA1''", StringComparison.Ordinal);
        _cms.Connection.Execute(ddl);
        VerifyPreflight(UpgradeState.Blocked, "column EndpointDigest");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_a_temporal_managed_table_at_target_and_during_replay(bool replay)
    {
        _cms.DeployThrough(replay ? CmsJournal.Manage : CmsJournal.Snapshots);
        if (replay)
        {
            _cms.DeleteJournal(CmsJournal.Manage);
        }
        _cms.Connection.Execute(
            """
            ALTER TABLE dmscs.DataStoreManage ADD
                PeriodStart datetime2 GENERATED ALWAYS AS ROW START HIDDEN DEFAULT SYSUTCDATETIME(),
                PeriodEnd datetime2 GENERATED ALWAYS AS ROW END HIDDEN DEFAULT '9999-12-31 23:59:59.9999999',
                PERIOD FOR SYSTEM_TIME(PeriodStart, PeriodEnd);
            ALTER TABLE dmscs.DataStoreManage SET (SYSTEM_VERSIONING = ON);
            """
        );
        VerifyPreflight(UpgradeState.Blocked, "DataStoreManage must be a non-temporal");
    }

    [TestCase(CmsJournal.Uniqueness, "CREATE VIEW dmscs.DataStoreManage AS SELECT 1 AS Id", "user table")]
    [TestCase(CmsTestDatabase.BaselineEnd, "CREATE TABLE dmscs.DataStoreManage (Id int)", "0040 journal")]
    [TestCase(CmsJournal.Manage, "DROP TABLE dmscs.DataStoreManage", "journaled 0041")]
    [TestCase(
        CmsJournal.Manage,
        "CREATE TABLE dmscs.EducationOrganizationSnapshotTarget (Id int)",
        "both exist"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "DROP TABLE dmscs.EducationOrganizationSnapshot, dmscs.EducationOrganizationSnapshotTarget",
        "journaled 0042"
    )]
    [TestCase(
        CmsTestDatabase.BaselineEnd,
        "CREATE TABLE dmscs.PK_DataStoreManage (Id int)",
        "constraint name"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "ALTER TABLE dmscs.EducationOrganizationSnapshot DROP CONSTRAINT CK_EducationOrganizationSnapshot_Generation",
        "CK_EducationOrganizationSnapshot_Generation"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "ALTER TABLE dmscs.DataStoreManage NOCHECK CONSTRAINT CK_DataStoreManage_EndpointDescriptor",
        "CK_DataStoreManage_EndpointDescriptor"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "ALTER TABLE dmscs.EducationOrganizationSnapshotTarget DROP CONSTRAINT DF_EducationOrganizationSnapshotTarget_LastGeneration; ALTER TABLE dmscs.EducationOrganizationSnapshotTarget ADD CONSTRAINT DF_EducationOrganizationSnapshotTarget_LastGeneration DEFAULT 1 FOR LastGeneration",
        "column LastGeneration"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "ALTER TABLE dmscs.DataStoreManage ALTER COLUMN HistoricalDataStoreName nvarchar(46) COLLATE Latin1_General_100_BIN2 NULL",
        "column HistoricalDataStoreName"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "ALTER TABLE dmscs.EducationOrganizationSnapshot DROP CONSTRAINT FK_EducationOrganizationSnapshot_Target; ALTER TABLE dmscs.EducationOrganizationSnapshot ADD CONSTRAINT FK_EducationOrganizationSnapshot_Target FOREIGN KEY(DataStoreId) REFERENCES dmscs.EducationOrganizationSnapshotTarget(DataStoreId)",
        "FK_EducationOrganizationSnapshot_Target"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "DROP INDEX UX_DataStoreManage_ActiveTarget ON dmscs.DataStoreManage; CREATE UNIQUE INDEX UX_DataStoreManage_ActiveTarget ON dmscs.DataStoreManage (TargetDatabaseNameKey,EndpointDigest) WHERE Status <> 'Deleted'",
        "UX_DataStoreManage_ActiveTarget"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "ALTER INDEX IX_DataStoreManage_TenantId ON dmscs.DataStoreManage DISABLE",
        "IX_DataStoreManage_TenantId"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        "DROP INDEX IX_DataStoreManage_TenantId ON dmscs.DataStoreManage; CREATE INDEX IX_DataStoreManage_TenantId ON dmscs.DataStoreManage (TenantId) INCLUDE (Name)",
        "IX_DataStoreManage_TenantId"
    )]
    public void It_blocks_incompatible_objects(string through, string mutation, string reason)
    {
        _cms.DeployThrough(through);
        _cms.Connection.Execute(mutation);
        VerifyPreflight(UpgradeState.Blocked, reason);
    }
}
