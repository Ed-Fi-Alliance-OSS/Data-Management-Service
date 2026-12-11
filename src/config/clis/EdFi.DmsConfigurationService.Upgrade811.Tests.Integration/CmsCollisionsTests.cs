// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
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
[NonParallelizable]
internal class Given_a_pending_projection_claim_and_sql_server_primary(DatabaseProvider cmsProvider)
    : MssqlCacheFixture
{
    private readonly CmsTestDatabase _cms = new(cmsProvider);
    private bool Postgres => cmsProvider == DatabaseProvider.Postgresql;

    [SetUp]
    public void CreateSelection()
    {
        CreateCache();
        Connection.Execute("""INSERT INTO dms.DocumentCache VALUES (41, N'{"grade":1}', 'etag')""");
        _cms.Create();
        _cms.DeployThrough(CmsTestDatabase.BaselineEnd);
    }

    [TearDown]
    public void DropCms() => _cms.Dispose();

    [Test]
    public void It_reports_the_missing_hierarchy_column_and_preserves_the_entire_selection_in_both_modes()
    {
        _cms.Connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."ClaimsHierarchy" RENAME COLUMN "Hierarchy" TO "SavedHierarchy" """
                : "EXEC sys.sp_rename N'dmscs.ClaimsHierarchy.Hierarchy', N'SavedHierarchy', 'COLUMN'"
        );
        AssertBlockedWithoutWrites(_cms.Selection, "dmscs.ClaimsHierarchy.Hierarchy");
    }

    [TestCase("INSERT", "ResourceClaim")]
    [TestCase("UPDATE", "ClaimsHierarchy")]
    [TestCase("SELECT", "ResourceClaim")]
    [TestCase("SELECT", "ClaimsHierarchy")]
    public void It_requires_the_projection_claim_grants_before_the_first_0039_commits(
        string permission,
        string table
    )
    {
        var db = _cms.Connection;
        const string projection = "http://ed-fi.org/identity/claims/services/educationOrganizationProjection";
        db.Execute(
            """INSERT INTO dmscs."ResourceClaim" ("ResourceName", "ClaimName") VALUES ('projection', @projection)""",
            new { projection }
        );
        // The write statements still need authorization when the claim is already present.
        if ((permission, table) != ("SELECT", "ClaimsHierarchy"))
        {
            db.Execute(
                Postgres
                    ? """INSERT INTO dmscs."ClaimsHierarchy" ("Hierarchy") VALUES (CAST(@hierarchy AS jsonb))"""
                    : "INSERT INTO dmscs.ClaimsHierarchy (Hierarchy) VALUES (@hierarchy)",
                new { hierarchy = $$"""[{"name":"{{projection}}"}]""" }
            );
        }
        else
        {
            db.ExecuteScalar<int>("""SELECT COUNT(*) FROM dmscs."ClaimsHierarchy" """).Should().Be(0);
        }

        var role = $"claim_{Guid.NewGuid():N}";
        var password = $"C9!{Guid.NewGuid():N}";
        db.Execute(Postgres ? $"CREATE ROLE {role}" : $"CREATE LOGIN {role} WITH PASSWORD = '{password}'");
        try
        {
            var writer = new DatabaseSelection("cms", cmsProvider, ConfigureWriter(role, password));
            var grants = new Dictionary<(string Permission, string Table), string[]>
            {
                [("INSERT", "ResourceClaim")] = Postgres ? ["ResourceName", "ClaimName"] : [],
                [("UPDATE", "ClaimsHierarchy")] =
                [
                    "Hierarchy",
                    "LastModifiedDate",
                    "LastModifiedAt",
                    "ModifiedBy",
                ],
                [("SELECT", "ResourceClaim")] = ["ClaimName", "Id"],
                [("SELECT", "ClaimsHierarchy")] = ["Hierarchy", "Id"],
            };
            foreach (var (key, columns) in grants.Where(grant => grant.Key != (permission, table)))
            {
                db.Execute($"GRANT {PermissionScope(key.Permission, key.Table, columns)} TO {role}");
            }
            string missing = $"{permission} on dmscs.{table}";
            AssertBlockedWithoutWrites(writer, missing);

            var required = grants[(permission, table)];
            string scope = PermissionScope(permission, table, required);
            if (required.Length > 1)
            {
                db.Execute($"GRANT {PermissionScope(permission, table, required[..^1])} TO {role}");
                AssertBlockedWithoutWrites(writer, $"{missing}({required[^1]})");
                scope = PermissionScope(permission, table, [required[^1]]);
            }
            db.Execute($"GRANT {scope} TO {role}");
            Run(UpgradeMode.DryRun, writer, 0)
                .Should()
                .Contain("cms [Pending]")
                .And.Contain(CmsJournal.ProjectionClaim);
            Run(UpgradeMode.Apply, writer, 0)
                .Should()
                .Contain("cms [Target]")
                .And.Contain("district [Target]");
            db.Execute($"REVOKE {scope} FROM {role}");
            Run(UpgradeMode.DryRun, writer, 0).Should().Contain("cms [Target]");
        }
        finally
        {
            db.Execute(
                Postgres
                    ? $"REASSIGN OWNED BY {role} TO CURRENT_USER; DROP OWNED BY {role}; DROP ROLE {role}"
                    : $"DROP LOGIN {role}"
            );
        }
    }

    private string PermissionScope(string permission, string table, string[] columns)
    {
        var target = $"ON dmscs.\"{table}\"";
        if (columns.Length == 0)
        {
            return $"{permission} {target}";
        }
        var names = string.Join(", ", columns.Select(name => $"\"{name}\""));
        return Postgres ? $"{permission} ({names}) {target}" : $"{permission} {target} ({names})";
    }

    private string ConfigureWriter(string role, string password)
    {
        var db = _cms.Connection;
        if (Postgres)
        {
            var sequence = db.QuerySingle<string>(
                """SELECT pg_get_serial_sequence('public."dmscs_SchemaVersions"', 'schemaversionsid')"""
            );
            db.Execute(
                $"""
                GRANT USAGE, CREATE ON SCHEMA dmscs TO {role};
                ALTER TABLE dmscs."DataStore" OWNER TO {role};
                GRANT REFERENCES ("Id") ON dmscs."Tenant" TO {role};
                GRANT SELECT, INSERT ON {_cms.JournalTable} TO {role};
                GRANT USAGE ON SEQUENCE {sequence} TO {role};
                """
            );
            return new NpgsqlConnectionStringBuilder(_cms.Selection.ConnectionString)
            {
                Options = $"-c role={role}",
            }.ConnectionString;
        }
        db.Execute(
            $"""
            CREATE USER {role} FOR LOGIN {role};
            GRANT VIEW DEFINITION, CREATE TABLE, CREATE FUNCTION TO {role};
            GRANT ALTER, REFERENCES, EXECUTE ON SCHEMA::dmscs TO {role};
            GRANT SELECT ON dmscs.DataStore TO {role};
            GRANT SELECT, INSERT ON {_cms.JournalTable} TO {role};
            """
        );
        return new SqlConnectionStringBuilder(_cms.Selection.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = role,
            Password = password,
        }.ConnectionString;
    }

    private void AssertBlockedWithoutWrites(DatabaseSelection cms, string reason)
    {
        var db = _cms.Connection;
        var id = Postgres ? "schemaversionsid" : "Id";
        var journal = $"SELECT {id}, ScriptName, Applied FROM {_cms.JournalTable} ORDER BY {id}";
        var before = db.Query<(int, string, DateTime)>(journal).ToArray();
        string[] Rows(string table) =>
            db.Query<string>(
                    Postgres
                        ? $"""SELECT row_to_json(r)::text FROM dmscs."{table}" r ORDER BY "Id" """
                        : $"SELECT (SELECT r.* FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER) FROM dmscs.{table} r ORDER BY r.Id"
                )
                .ToArray();
        var claims = Rows("ResourceClaim");
        var hierarchy = Rows("ClaimsHierarchy");
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            Run(mode, cms, 1)
                .Should()
                .Contain("cms [Blocked]")
                .And.Contain("0039")
                .And.Contain(reason)
                .And.Contain("district [Pending]");
            db.Query<(int, string, DateTime)>(journal).Should().Equal(before);
            Rows("ResourceClaim").Should().Equal(claims);
            Rows("ClaimsHierarchy").Should().Equal(hierarchy);
            db.ExecuteScalar<int>(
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

    private string Run(UpgradeMode mode, DatabaseSelection cms, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, new(cms, [Primary])).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        return output.ToString();
    }
}
