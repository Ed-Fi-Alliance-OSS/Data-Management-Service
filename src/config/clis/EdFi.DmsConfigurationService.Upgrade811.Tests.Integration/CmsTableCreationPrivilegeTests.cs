// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
[NonParallelizable]
internal class Given_a_cms_before_table_creation(DatabaseProvider provider) : MssqlCacheFixture
{
    private bool Postgres => provider == DatabaseProvider.Postgresql;

    private readonly CmsTestDatabase _cms = new(provider);
    private string? _role;
    private UpgradeSelection _selection = null!;
    private const string KeyColumns = """
        SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
        WHERE CONSTRAINT_SCHEMA = 'dmscs' AND CONSTRAINT_NAME = 'UX_DataStore_TenantId_Name'
        ORDER BY ORDINAL_POSITION
        """;

    [SetUp]
    public void CreateSelection()
    {
        CreateCache();
        _cms.Create(Postgres ? "" : "COLLATE Latin1_General_100_CS_AS");
        _cms.DeployThrough(CmsJournal.ProjectionClaim);
        _cms.Connection.Query<string>(KeyColumns).Should().Equal("TenantId", "Name");
        var role = $"manage_{Guid.NewGuid():N}";
        var password = $"T4!{Guid.NewGuid():N}";
        _cms.Connection.Execute(
            Postgres
                ? $"CREATE ROLE {role} IN ROLE pg_read_all_data"
                : $"CREATE LOGIN {role} WITH PASSWORD = '{password}'"
        );
        _role = role;
        var writer = new DatabaseSelection("cms", provider, ConfigureWriter(password));
        _selection = new UpgradeSelection(writer, [Primary]);
    }

    [TearDown]
    public void DropCms()
    {
        try
        {
            if (_role is not null)
            {
                _cms.Connection.Execute(
                    Postgres
                        ? $"REASSIGN OWNED BY {_role} TO CURRENT_USER; DROP OWNED BY {_role}; DROP ROLE {_role}"
                        : $"DROP LOGIN {_role}"
                );
                _role = null;
            }
        }
        finally
        {
            _cms.Dispose();
        }
    }

    [Test]
    public void It_requires_table_creation_for_pending_0041_before_replacing_the_0040_key()
    {
        var db = _cms.Connection;
        if (Postgres)
        {
            db.Execute(
                $"""
                ALTER TABLE dmscs."DataStore" OWNER TO {_role};
                GRANT REFERENCES ON dmscs."Tenant" TO {_role};
                """
            );
        }
        AssertBlockedWithoutWrites("0041", Postgres ? "CREATE on schema dmscs" : "CREATE TABLE");
        if (Postgres)
        {
            db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {_role}");
        }
        else
        {
            db.Execute(
                $"""
                GRANT CREATE TABLE TO {_role};
                REVOKE ALTER ON SCHEMA::dmscs FROM {_role};
                GRANT ALTER ON OBJECT::dmscs.DataStore TO {_role};
                """
            );
            AssertBlockedWithoutWrites("0041", "ALTER on schema dmscs");
            db.Execute($"GRANT ALTER ON SCHEMA::dmscs TO {_role}");
        }

        AssertPendingAndApply(CmsJournal.Manage);
        db.Query<string>(KeyColumns).Should().Equal("TenantId", "NameComparisonKey");

        db.Execute(
            Postgres
                ? $"REASSIGN OWNED BY {_role} TO CURRENT_USER; DROP OWNED BY {_role};"
                : $"""
                REVOKE CREATE TABLE FROM {_role};
                REVOKE ALTER, REFERENCES ON SCHEMA::dmscs FROM {_role};
                REVOKE ALTER ON OBJECT::dmscs.DataStore FROM {_role};
                REVOKE INSERT ON {_cms.JournalTable} FROM {_role};
                """
        );
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    [TestCase(CmsJournal.Manage, "Tenant", false)]
    [TestCase(CmsJournal.Manage, "DataStore", true)]
    [TestCase(CmsJournal.Snapshots, "DataStore", false)]
    public void It_requires_references_on_the_parent_id_when_a_script_creates_foreign_keys(
        string pending,
        string parent,
        bool replayManage
    )
    {
        var db = _cms.Connection;
        if (pending == CmsJournal.Snapshots || replayManage)
        {
            _cms.DeployThrough(CmsJournal.Manage);
        }
        if (replayManage)
        {
            _cms.DeleteJournal(CmsJournal.Manage);
            if (Postgres)
            {
                // The 0041 comparison also locks the existing table in ACCESS EXCLUSIVE mode.
                db.Execute($"""ALTER TABLE dmscs."DataStoreManage" OWNER TO {_role}""");
            }
        }
        if (Postgres)
        {
            db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {_role}");
            db.Execute(
                parent == "Tenant"
                    ? $"""ALTER TABLE dmscs."DataStore" OWNER TO {_role}"""
                    : $"""GRANT REFERENCES ("Id") ON dmscs."Tenant" TO {_role}"""
            );
        }
        else
        {
            // Keep schema REFERENCES for the new snapshot-to-target foreign key.
            db.Execute(
                $"GRANT CREATE TABLE TO {_role}; DENY REFERENCES ON OBJECT::dmscs.{parent} TO {_role};"
            );
        }

        AssertBlockedWithoutWrites(pending, $"REFERENCES on dmscs.{parent}(Id)");
        db.Execute(
            Postgres
                ? $"""GRANT REFERENCES ("Id") ON dmscs."{parent}" TO {_role}"""
                : $"GRANT REFERENCES ON OBJECT::dmscs.{parent} (Id) TO {_role}"
        );
        AssertPendingAndApply(pending);
    }

    [Test]
    public void It_requires_table_creation_for_0042_when_the_snapshot_tables_are_absent()
    {
        _cms.DeployThrough(CmsJournal.Manage);
        var db = _cms.Connection;
        if (Postgres)
        {
            db.Execute($"""GRANT REFERENCES ("Id") ON dmscs."DataStore", dmscs."Tenant" TO {_role}""");
            AssertBlockedWithoutWrites("0042", "CREATE on schema dmscs");
            db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {_role}");
        }
        else
        {
            AssertBlockedWithoutWrites("0042", "CREATE TABLE");
            db.Execute($"GRANT CREATE TABLE TO {_role}");
            Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]");
            db.Execute($"REVOKE ALTER ON SCHEMA::dmscs FROM {_role}");
            AssertBlockedWithoutWrites("0042", "ALTER on schema dmscs");
            db.Execute($"GRANT ALTER ON SCHEMA::dmscs TO {_role}");
        }
        AssertPendingAndApply(CmsJournal.Snapshots);
    }

    [Test]
    public void It_requires_only_the_permissions_used_by_0042_on_replay()
    {
        _cms.DeployThrough(CmsJournal.Snapshots);
        _cms.DeleteJournal(CmsJournal.Snapshots);
        var db = _cms.Connection;
        if (Postgres)
        {
            // Inherited ownership must suffice even when the migration role does not own either table directly.
            var owner = $"snapshot_owner_{Guid.NewGuid():N}";
            db.Execute($"CREATE ROLE {owner} ROLE {_role}");
            try
            {
                db.Execute(
                    $"""
                    ALTER TABLE dmscs."EducationOrganizationSnapshotTarget" OWNER TO {owner};
                    ALTER TABLE dmscs."EducationOrganizationSnapshot" OWNER TO {owner};
                    """
                );
                AssertBlockedWithoutWrites("0042", "CREATE on schema dmscs");
                db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {_role}");
                foreach (
                    var table in new[]
                    {
                        "EducationOrganizationSnapshotTarget",
                        "EducationOrganizationSnapshot",
                    }
                )
                {
                    db.Execute($"""ALTER TABLE dmscs."{table}" OWNER TO CURRENT_USER""");
                    AssertBlockedWithoutWrites("0042", $"ownership of dmscs.{table}.");
                    db.Execute($"""ALTER TABLE dmscs."{table}" OWNER TO {owner}""");
                }
                AssertPendingAndApply(CmsJournal.Snapshots);
            }
            finally
            {
                db.Execute($"REASSIGN OWNED BY {owner} TO CURRENT_USER; DROP ROLE {owner}");
            }
        }
        else
        {
            db.Execute($"REVOKE ALTER, REFERENCES ON SCHEMA::dmscs FROM {_role}");
            AssertPendingAndApply(CmsJournal.Snapshots);
        }
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    private void AssertBlockedWithoutWrites(string script, string privilege)
    {
        var db = _cms.Connection;
        var id = Postgres ? "schemaversionsid" : "Id";
        var journal = $"SELECT {id}, ScriptName, Applied FROM {_cms.JournalTable} ORDER BY {id}";
        var before = db.Query<(int, string, DateTime)>(journal).ToArray();
        var key = db.Query<string>(KeyColumns).ToArray();
        const string tables = """
            SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = 'dmscs' AND TABLE_NAME IN ('DataStoreManage', 'DataStoreManage_0041_Expected',
                'EducationOrganizationSnapshotTarget', 'EducationOrganizationSnapshot')
            ORDER BY TABLE_NAME
            """;
        var beforeTables = db.Query<string>(tables).ToArray();
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            Run(mode, 1)
                .Should()
                .Contain("cms [Blocked]")
                .And.Contain(script)
                .And.Contain(privilege)
                .And.Contain("district [Pending]");
            db.Query<(int, string, DateTime)>(journal).Should().Equal(before);
            db.Query<string>(KeyColumns).Should().Equal(key);
            db.Query<string>(tables).Should().Equal(beforeTables);
            Connection
                .ExecuteScalar<string>(
                    """
                    SELECT TYPE_NAME(user_type_id) FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = 'DocumentJson'
                    """
                )
                .Should()
                .Be("nvarchar");
        }
    }

    private void AssertPendingAndApply(string script)
    {
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]").And.Contain(script);
        Run(UpgradeMode.Apply, 0).Should().Contain("cms [Target]").And.Contain("district [Target]");
    }

    private string ConfigureWriter(string password)
    {
        if (Postgres)
        {
            var sequence = _cms.Connection.QuerySingle<string>(
                """SELECT pg_get_serial_sequence('public."dmscs_SchemaVersions"', 'schemaversionsid')"""
            );
            _cms.Connection.Execute(
                $"""
                GRANT INSERT ON {_cms.JournalTable} TO {_role};
                GRANT USAGE ON SEQUENCE {sequence} TO {_role};
                """
            );
            return new NpgsqlConnectionStringBuilder(_cms.Selection.ConnectionString)
            {
                Options = $"-c role={_role}",
            }.ConnectionString;
        }

        _cms.Connection.Execute(
            $"""
            CREATE USER {_role} FOR LOGIN {_role};
            GRANT SELECT, VIEW DEFINITION TO {_role};
            GRANT ALTER, REFERENCES ON SCHEMA::dmscs TO {_role};
            GRANT INSERT ON {_cms.JournalTable} TO {_role};
            """
        );
        return new SqlConnectionStringBuilder(_cms.Selection.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = _role,
            Password = password,
        }.ConnectionString;
    }

    private string Run(UpgradeMode mode, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, _selection).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        return output.ToString();
    }
}
