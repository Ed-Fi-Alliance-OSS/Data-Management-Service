// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using MssqlDeploy = EdFi.DmsConfigurationService.Backend.Mssql.Deploy.DatabaseDeploy;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal abstract class CmsCollisionFixture(DatabaseProvider provider, string options)
{
    protected CmsTestDatabase Cms { get; } = new(provider);
    protected bool Postgres => provider == DatabaseProvider.Postgresql;

    [SetUp]
    public void CreateDatabase()
    {
        Cms.Create(options);
        Cms.DeployThrough(CmsTestDatabase.BaselineEnd);
    }

    [TearDown]
    public void DropDatabase() => Cms.Dispose();

    protected void VerifyBothModes(UpgradeState state, string detail)
    {
        var inspector = new ConnectedDatabaseInspector(
            (connection, db) => CmsJournal.Inspect(connection, db.Provider)
        );
        var journal = $"SELECT ScriptName FROM {Cms.JournalTable} ORDER BY ScriptName";
        var before = Cms.Connection.Query<string>(journal).ToArray();
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            using var output = new StringWriter();
            var writes = 0;
            var preflight = new SelectionPreflight(output, inspector.Inspect, _ =>
            {
                writes++;
                return 0;
            });
            preflight.Run(mode, new(Cms.Selection, [])).Should().Be(state == UpgradeState.Blocked ? 1 : 0);
            output
                .ToString()
                .Should()
                .Contain($"cms [{state}]")
                .And.Contain(detail)
                .And.NotContainEquivalentOf("private")
                .And.NotContainEquivalentOf("http://");
            writes.Should().Be(state == UpgradeState.Pending && mode == UpgradeMode.Apply ? 1 : 0);
            Cms.Connection.Query<string>(journal).Should().Equal(before);
        }
    }
}

[TestFixture(DatabaseProvider.Mssql)]
[TestFixture(DatabaseProvider.Postgresql)]
internal class Given_a_cms_before_canonical_uniqueness(DatabaseProvider provider)
    : CmsCollisionFixture(
        provider,
        provider == DatabaseProvider.Mssql ? "COLLATE Latin1_General_100_CS_AS" : ""
    )
{
    private int Store(string name, long? tenant = null) =>
        Cms.Connection.QuerySingle<int>(
            Postgres
                ? """INSERT INTO dmscs."DataStore" ("Name", "DataStoreType", "TenantId") VALUES (@name, 'SQL', @tenant) RETURNING "Id" """
                : "INSERT INTO dmscs.DataStore (Name, DataStoreType, TenantId) OUTPUT inserted.Id VALUES (@name, 'SQL', @tenant)",
            new { name, tenant }
        );

    private long Tenant(string name) =>
        Cms.Connection.QuerySingle<long>(
            Postgres
                ? """INSERT INTO dmscs."Tenant" ("Name") VALUES (@name) RETURNING "Id" """
                : "INSERT INTO dmscs.Tenant (Name) OUTPUT inserted.Id VALUES (@name)",
            new { name }
        );

    [Test]
    public void It_groups_ordinal_canonical_names_within_each_nullable_tenant_and_only_reports_ids()
    {
        long district = Tenant("district");
        long other = Tenant("other");
        var first = Store("PRIVATE");
        var second = Store("private\u3000");
        var third = Store("\u0085Private", district);
        var fourth = Store("private\u205F", district);
        Store("private", other);
        Store("À");
        Store("à");

        VerifyBothModes(
            UpgradeState.Blocked,
            $"TenantId NULL (DataStore IDs {first}, {second}), TenantId {district} (DataStore IDs {third}, {fourth})."
        );

        Cms.Connection.Execute(
            """DELETE FROM dmscs."DataStore" WHERE "Id" IN (@second, @fourth)""",
            new { second, fourth }
        );
        VerifyBothModes(UpgradeState.Pending, CmsJournal.Uniqueness);
    }

    [Test]
    public void It_blocks_a_claim_column_with_an_incompatible_type_even_if_the_table_is_empty()
    {
        Cms.Connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."ClaimsHierarchy" ALTER COLUMN "Hierarchy" TYPE json USING "Hierarchy"::json"""
                : "ALTER TABLE dmscs.ClaimsHierarchy ALTER COLUMN Hierarchy nvarchar(100) NOT NULL"
        );
        VerifyBothModes(UpgradeState.Blocked, "dmscs.ClaimsHierarchy.Hierarchy");
    }

    [Test]
    public void It_blocks_a_resource_name_too_short_for_the_script()
    {
        Cms.Connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."ResourceClaim" RENAME COLUMN "ResourceName" TO "OldName" """
                : "EXEC sys.sp_rename N'dmscs.ResourceClaim.ResourceName', N'OldName', 'COLUMN'"
        );
        Cms.Connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."ResourceClaim" ADD "ResourceName" varchar(1) NOT NULL DEFAULT '-' """
                : "ALTER TABLE dmscs.ResourceClaim ADD ResourceName nvarchar(1) NOT NULL DEFAULT '-'"
        );
        VerifyBothModes(UpgradeState.Blocked, "dmscs.ResourceClaim.ResourceName");
    }

    [Test]
    public void It_blocks_a_claim_name_constraint_with_an_extra_key()
    {
        Cms.Connection.Execute(
            """
            ALTER TABLE dmscs."ResourceClaim" DROP CONSTRAINT "UX_ResourceClaim_ClaimName";
            ALTER TABLE dmscs."ResourceClaim" ADD CONSTRAINT "UX_ResourceClaim_ClaimName" UNIQUE ("ClaimName", "Id")
            """
        );
        VerifyBothModes(UpgradeState.Blocked, "UX_ResourceClaim_ClaimName");
    }
}

[TestFixture]
internal class Given_the_sql_server_projection_claim_preflight : CmsCollisionFixture
{
    public Given_the_sql_server_projection_claim_preflight()
        : base(DatabaseProvider.Mssql, "COLLATE SQL_Latin1_General_CP1_CI_AS") { }

    private const string Projection =
        "http://ed-fi.org/identity/claims/services/educationOrganizationProjection";

    [TestCase(null)]
    [TestCase("case-only")]
    [TestCase("trailing-space")]
    public void It_checks_the_original_claim_predicate_without_disclosing_claim_contents(string? variant)
    {
        int? id = null;
        if (variant is not null)
        {
            id = Cms.Connection.QuerySingle<int>(
                "INSERT INTO dmscs.ResourceClaim (ResourceName, ClaimName) OUTPUT inserted.Id VALUES (N'private', @name)",
                new { name = variant == "case-only" ? Projection.ToUpperInvariant() : Projection + " " }
            );
        }

        var blocked = variant == "trailing-space";
        VerifyBothModes(
            blocked ? UpgradeState.Blocked : UpgradeState.Pending,
            blocked ? $"dmscs.ResourceClaim.Id {id} " : CmsJournal.ProjectionClaim
        );
    }

    [Test]
    public void It_blocks_missing_openjson_in_the_connected_database()
    {
        Cms.Connection.Execute("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120");
        VerifyBothModes(UpgradeState.Blocked, "OPENJSON");
    }

    [Test]
    public void It_probes_openjson_and_uses_the_verbatim_lookup_only_while_the_claim_script_is_pending()
    {
        (DatabaseInspection Result, List<string> Commands) Inspect() =>
            SqlClientCommandTrace.Capture(Cms.Connection, () =>
                CmsJournal.Inspect(Cms.Connection, DatabaseProvider.Mssql)
            );
        var pending = Inspect();
        pending.Result.State.Should().Be(UpgradeState.Pending, pending.Result.Detail);
        pending.Commands.Should().ContainSingle(sql => sql.Contains("FROM OPENJSON("));
        var lookup = pending
            .Commands.Should()
            .ContainSingle(sql => sql.Contains("SELECT TOP (1) s.Id"))
            .Which;
        using var script = typeof(MssqlDeploy).Assembly.GetManifestResourceStream(
            Cms.Prefix + CmsJournal.ProjectionClaim
        )!;
        using var reader = new StreamReader(script);
        reader.ReadToEnd().ReplaceLineEndings().Should().Contain(lookup.ReplaceLineEndings());

        Cms.DeployThrough(CmsJournal.ProjectionClaim);
        var journaled = Inspect();
        journaled.Result.State.Should().Be(UpgradeState.Pending, journaled.Result.Detail);
        journaled
            .Commands.Should()
            .NotContain(sql => sql.Contains("FROM OPENJSON(") || sql.Contains("SELECT TOP (1) s.Id"));
    }
}

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
internal class Given_a_pending_projection_claim_and_sql_server_primary(DatabaseProvider cmsProvider)
    : DmsIdentityFixture(DatabaseProvider.Mssql)
{
    [Test]
    public void It_reports_the_missing_hierarchy_column_and_preserves_the_entire_selection_in_both_modes()
    {
        Connection.Execute(
            """
            CREATE TABLE dms.DocumentCache (DocumentId bigint PRIMARY KEY, DocumentJson nvarchar(max) NOT NULL,
                CONSTRAINT CK_DocumentCache_IsJsonObject CHECK (ISJSON(DocumentJson) = 1 AND LEFT(LTRIM(DocumentJson), 1) = '{'));
            INSERT INTO dms.DocumentCache VALUES (41, N'{"grade":1}')
            """
        );
        using var cms = new CmsTestDatabase(cmsProvider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        bool postgres = cmsProvider == DatabaseProvider.Postgresql;
        cms.Connection.Execute(
            postgres
                ? """ALTER TABLE dmscs."ClaimsHierarchy" RENAME COLUMN "Hierarchy" TO "SavedHierarchy" """
                : "EXEC sys.sp_rename N'dmscs.ClaimsHierarchy.Hierarchy', N'SavedHierarchy', 'COLUMN'"
        );
        var journal = $"SELECT ScriptName FROM {cms.JournalTable} ORDER BY ScriptName";
        var before = cms.Connection.Query<string>(journal).ToArray();
        var dms = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var inspector = new ConnectedDatabaseInspector(
            (connection, db) =>
                db.SchemaSet is null
                    ? CmsJournal.Inspect(connection, db.Provider)
                    : dms.Inspect(connection, db)
        );
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            using var output = new StringWriter();
            var preflight = new SelectionPreflight(output, inspector.Inspect, _ =>
                throw new AssertionException("A writer was invoked.")
            );
            preflight.Run(mode, new(cms.Selection, [Primary])).Should().Be(1);
            output
                .ToString()
                .Should()
                .Contain("cms [Blocked]")
                .And.Contain("dmscs.ClaimsHierarchy.Hierarchy")
                .And.Contain("district [Pending]");
            cms.Connection.Query<string>(journal).Should().Equal(before);
            cms.Connection.ExecuteScalar<int>(
                    """
                    SELECT count(*) FROM information_schema.columns WHERE table_schema = 'dmscs'
                        AND table_name = 'DataStore' AND column_name = 'NameComparisonKey'
                    """
                )
                .Should()
                .Be(0);
            Connection
                .QuerySingle<(long, string)>("SELECT DocumentId, DocumentJson FROM dms.DocumentCache")
                .Should()
                .Be((41L, """{"grade":1}"""));
            Connection
                .ExecuteScalar<string>(
                    "SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('dms.DocumentCache') AND name = 'DocumentJson'"
                )
                .Should()
                .Be("nvarchar");
            Connection.ExecuteScalar<int?>("SELECT OBJECT_ID(N'dms.MssqlPhysicalSchema')").Should().BeNull();
        }
    }
}
