// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[NonParallelizable]
internal abstract class CmsScriptPrivilegeFixture(DatabaseProvider provider, string through)
    : MssqlCacheFixture
{
    protected bool Postgres => provider == DatabaseProvider.Postgresql;

    protected CmsTestDatabase Cms { get; } = new(provider);
    protected string Role { get; private set; } = null!;
    private UpgradeSelection _selection = null!;
    protected const string KeyColumns = """
        SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
        WHERE CONSTRAINT_SCHEMA = 'dmscs' AND CONSTRAINT_NAME = 'UX_DataStore_TenantId_Name'
        ORDER BY ORDINAL_POSITION
        """;

    [SetUp]
    public void CreateSelection()
    {
        CreateCache();
        Cms.Create(Postgres ? "" : "COLLATE Latin1_General_100_CS_AS");
        Cms.DeployThrough(through);
        Cms.Connection.Query<string>(KeyColumns).Should().Equal("TenantId", "Name");
        var role = $"upgrade_{Guid.NewGuid():N}";
        var password = $"T4!{Guid.NewGuid():N}";
        Cms.Connection.Execute(
            Postgres
                ? $"CREATE ROLE {role} IN ROLE pg_read_all_data"
                : $"CREATE LOGIN {role} WITH PASSWORD = '{password}'"
        );
        Role = role;
        var writer = new DatabaseSelection("cms", provider, ConfigureWriter(password));
        _selection = new UpgradeSelection(writer, [Primary]);
    }

    [TearDown]
    public void DropCms()
    {
        try
        {
            if (Role is not null)
            {
                Cms.Connection.Execute(
                    Postgres
                        ? $"REASSIGN OWNED BY {Role} TO CURRENT_USER; DROP OWNED BY {Role}; DROP ROLE {Role}"
                        : $"DROP LOGIN {Role}"
                );
                Role = null!;
            }
        }
        finally
        {
            Cms.Dispose();
        }
    }

    protected void AssertBlockedWithoutWrites(string script, string privilege)
    {
        var db = Cms.Connection;
        var id = Postgres ? "schemaversionsid" : "Id";
        var journal = $"SELECT {id}, ScriptName, Applied FROM {Cms.JournalTable} ORDER BY {id}";
        var before = db.Query<(int, string, DateTime)>(journal).ToArray();
        var key = db.Query<string>(KeyColumns).ToArray();
        const string keyColumn = """
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dmscs'
                AND TABLE_NAME = 'DataStore' AND COLUMN_NAME = 'NameComparisonKey'
            """;
        var beforeColumn = db.ExecuteScalar<int>(keyColumn);
        var claims = Cms.Rows("ResourceClaim");
        var hierarchy = Cms.Rows("ClaimsHierarchy");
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
            db.ExecuteScalar<int>(keyColumn).Should().Be(beforeColumn);
            Cms.Rows("ResourceClaim").Should().Equal(claims);
            Cms.Rows("ClaimsHierarchy").Should().Equal(hierarchy);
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

    protected void AssertPendingAndApply(string script)
    {
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]").And.Contain(script);
        Run(UpgradeMode.Apply, 0).Should().Contain("cms [Target]").And.Contain("district [Target]");
    }

    private string ConfigureWriter(string password)
    {
        if (Postgres)
        {
            var sequence = Cms.Connection.QuerySingle<string>(
                """SELECT pg_get_serial_sequence('public."dmscs_SchemaVersions"', 'schemaversionsid')"""
            );
            Cms.Connection.Execute(
                $"""
                GRANT INSERT ON {Cms.JournalTable} TO {Role};
                GRANT USAGE ON SEQUENCE {sequence} TO {Role};
                """
            );
            return new NpgsqlConnectionStringBuilder(Cms.Selection.ConnectionString)
            {
                Options = $"-c role={Role}",
            }.ConnectionString;
        }

        Cms.Connection.Execute(
            $"""
            CREATE USER {Role} FOR LOGIN {Role};
            GRANT SELECT, VIEW DEFINITION TO {Role};
            GRANT ALTER, REFERENCES ON SCHEMA::dmscs TO {Role};
            GRANT INSERT ON {Cms.JournalTable} TO {Role};
            """
        );
        return new SqlConnectionStringBuilder(Cms.Selection.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = Role,
            Password = password,
        }.ConnectionString;
    }

    protected string Run(UpgradeMode mode, int expectedExit)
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
