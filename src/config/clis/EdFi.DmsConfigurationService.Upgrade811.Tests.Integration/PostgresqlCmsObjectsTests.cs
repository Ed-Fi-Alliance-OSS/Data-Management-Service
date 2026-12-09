// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_postgresql_cms_upgrade_objects
{
    private readonly CmsTestDatabase _cms = new(DatabaseProvider.Postgresql);

    [SetUp]
    public void CreateDatabase() => _cms.Create();

    [TearDown]
    public void DropDatabase() => _cms.Dispose();

    private DatabaseInspection Inspect()
    {
        using var transaction = _cms.Connection.BeginTransaction();
        _cms.Connection.Execute("SET TRANSACTION READ ONLY");
        _cms.Connection.Execute("SET LOCAL search_path TO dmscs, public");
        return CmsJournal.Inspect(_cms.Connection, DatabaseProvider.Postgresql);
    }

    [TestCase(
        CmsTestDatabase.BaselineEnd,
        """CREATE VIEW dmscs."DataStoreManage_0041_Expected" AS SELECT 1""",
        "DataStoreManage_0041_Expected"
    )]
    [TestCase(
        CmsTestDatabase.BaselineEnd,
        """CREATE TYPE dmscs."DataStoreManage_0041_Expected" AS ENUM ('reserved')""",
        "DataStoreManage_0041_Expected"
    )]
    [TestCase(
        CmsTestDatabase.BaselineEnd,
        """CREATE TABLE dmscs."DataStoreManage" (id integer)""",
        "0040 journal"
    )]
    [TestCase(
        CmsJournal.Uniqueness,
        """CREATE VIEW dmscs."DataStoreManage" AS SELECT 1""",
        "ordinary permanent table"
    )]
    [TestCase(CmsJournal.Manage, """DROP TABLE dmscs."DataStoreManage" """, "journaled 0041")]
    [TestCase(
        CmsJournal.Manage,
        """CREATE TABLE dmscs."IX_EducationOrganizationSnapshotTarget_TenantId" (id integer)""",
        "index name"
    )]
    [TestCase(
        CmsJournal.Manage,
        """CREATE TABLE dmscs."EducationOrganizationSnapshot" (id integer)""",
        "both exist"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """DROP TABLE dmscs."EducationOrganizationSnapshot", dmscs."EducationOrganizationSnapshotTarget" """,
        "journaled 0042"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."EducationOrganizationSnapshot" DROP CONSTRAINT "CK_EducationOrganizationSnapshot_Generation" """,
        "CK_EducationOrganizationSnapshot_Generation"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."EducationOrganizationSnapshotTarget" DROP CONSTRAINT "FK_EducationOrganizationSnapshotTarget_DataStore", ADD CONSTRAINT "FK_EducationOrganizationSnapshotTarget_DataStore" FOREIGN KEY ("DataStoreId") REFERENCES dmscs."DataStore" ("Id")""",
        "FK_EducationOrganizationSnapshotTarget_DataStore"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."EducationOrganizationSnapshotTarget" ALTER COLUMN "LastGeneration" SET DEFAULT 1""",
        "LastGeneration"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."DataStoreManage" ALTER COLUMN "PinnedPackageId" TYPE varchar(99)""",
        "PinnedPackageId"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."DataStoreManage" ALTER COLUMN "LastFailureJobCode" TYPE varchar(64) COLLATE "POSIX" """,
        "LastFailureJobCode"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."DataStoreManage" ALTER COLUMN "Id" SET INCREMENT BY 2""",
        "Id"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """ALTER TABLE dmscs."DataStoreManage" ALTER COLUMN "EndpointDigest" DROP EXPRESSION""",
        "EndpointDigest"
    )]
    [TestCase(
        CmsJournal.Snapshots,
        """DROP INDEX dmscs."UX_DataStoreManage_ActiveTarget"; CREATE UNIQUE INDEX "UX_DataStoreManage_ActiveTarget" ON dmscs."DataStoreManage" ("TargetDatabaseNameKey", "EndpointDigest") WHERE "Status" <> 'Deleted'""",
        "UX_DataStoreManage_ActiveTarget"
    )]
    public void It_blocks_objects_that_disagree_with_the_release(
        string through,
        string mutation,
        string reason
    )
    {
        _cms.DeployThrough(through);
        _cms.Connection.Execute(mutation);
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_accepts_additional_operator_indexes_during_replay_and_at_target(bool replay)
    {
        _cms.DeployThrough(replay ? CmsJournal.Manage : CmsJournal.Snapshots);
        _cms.Connection.Execute("""CREATE UNIQUE INDEX operator_name ON dmscs."DataStoreManage" ("Name")""");
        if (replay)
        {
            _cms.DeleteJournal(CmsJournal.Manage);
        }
        else
        {
            // The deployer only uses the reserved sibling name while 0041 is pending.
            _cms.Connection.Execute("""CREATE TABLE dmscs."DataStoreManage_0041_Expected" (id integer)""");
        }
        var result = Inspect();
        result.State.Should().Be(replay ? UpgradeState.Pending : UpgradeState.Target, result.Detail);
        _cms.Connection.ExecuteScalar<bool>("SELECT to_regclass('dmscs.operator_name') IS NOT NULL")
            .Should()
            .BeTrue();
    }

    [Test]
    public void It_checks_the_reserved_sibling_index_names_on_0041_replay()
    {
        _cms.DeployThrough(CmsJournal.Manage);
        _cms.DeleteJournal(CmsJournal.Manage);
        _cms.Connection.Execute(
            """CREATE INDEX "IX_DataStoreManage_0041_Expected_TenantId" ON dmscs."DataStoreManage" ("TenantId")"""
        );
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("IX_DataStoreManage_0041_Expected_TenantId");
    }

    [Test]
    public void It_rejects_an_unlogged_table_during_0041_replay()
    {
        _cms.DeployThrough(CmsJournal.Manage);
        _cms.DeleteJournal(CmsJournal.Manage);
        _cms.Connection.Execute("""ALTER TABLE dmscs."DataStoreManage" SET UNLOGGED""");
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("ordinary permanent table");
    }
}

[TestFixture]
internal class Given_a_populated_postgresql_cms_and_a_pending_primary()
    : DmsIdentityFixture(DatabaseProvider.Mssql)
{
    [Test]
    public void It_blocks_both_verbs_when_the_managed_table_has_an_inheritance_child()
    {
        using var cms = new CmsTestDatabase(DatabaseProvider.Postgresql);
        cms.Create();
        cms.DeployThrough(CmsJournal.Snapshots);
        cms.Connection.Execute(
            """
            INSERT INTO dmscs."DataStoreManage" ("Name", "Template", "Status", "TargetDatabaseName",
                "ExpectedSourceIdentity", "EndpointDescriptor", "CreateJobId", "CreatedAt", "UpdatedAt",
                "LastRefreshed", "LastModifiedDate")
            VALUES ('retained', 'Minimal', 'PendingCreate', 'district', gen_random_uuid(), '[1,"postgresql"]',
                'create-1', now(), now(), now(), now());
            """
        );
        Connection.Execute(
            """
            CREATE TABLE dms.DocumentCache (DocumentId bigint PRIMARY KEY, DocumentJson nvarchar(max) NOT NULL,
                StreamEtag varchar(64) NOT NULL, CONSTRAINT CK_DocumentCache_IsJsonObject
                CHECK (ISJSON(DocumentJson) = 1 AND LEFT(LTRIM(DocumentJson), 1) = '{'));
            INSERT INTO dms.DocumentCache VALUES (23, N'{"school":17}', '0123');
            """
        );

        var dms = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var inspector = new ConnectedDatabaseInspector(
            (connection, database) =>
                database.SchemaSet is null
                    ? CmsJournal.Inspect(connection, database.Provider)
                    : dms.Inspect(connection, database)
        );
        inspector.Inspect(cms.Selection).State.Should().Be(UpgradeState.Target);
        inspector.Inspect(Primary).State.Should().Be(UpgradeState.Pending);
        cms.Connection.Execute("""CREATE TABLE dmscs."ManagedChild" () INHERITS (dmscs."DataStoreManage")""");

        string[] CmsSnapshot() =>
            cms
                .Connection.Query<string>(
                    """
                    SELECT row_to_json(j)::text FROM public."dmscs_SchemaVersions" j
                    UNION ALL SELECT row_to_json(m)::text FROM dmscs."DataStoreManage" m ORDER BY 1
                    """
                )
                .ToArray();
        var before = CmsSnapshot();
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            using var output = new StringWriter();
            var preflight = new SelectionPreflight(output, inspector.Inspect, _ =>
                throw new AssertionException("The writer was invoked.")
            );
            preflight.Run(mode, new(cms.Selection, [Primary])).Should().Be(1);
            output
                .ToString()
                .Should()
                .Contain("cms [Blocked] DataStoreManage")
                .And.Contain("inheritance")
                .And.Contain("district [Pending]");
            CmsSnapshot().Should().Equal(before);
            inspector.Inspect(Primary).State.Should().Be(UpgradeState.Pending);
            Connection
                .QuerySingle<(long Id, string Json, byte[] Etag)>(
                    "SELECT DocumentId, DocumentJson, CONVERT(varbinary(64), StreamEtag) FROM dms.DocumentCache"
                )
                .Should()
                .BeEquivalentTo((23L, """{"school":17}""", "0123"u8.ToArray()));
        }
    }
}
