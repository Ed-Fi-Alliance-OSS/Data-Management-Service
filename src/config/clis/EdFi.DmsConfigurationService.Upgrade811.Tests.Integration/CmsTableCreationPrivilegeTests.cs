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

    [Test]
    public void It_requires_table_creation_for_pending_0041_before_replacing_the_0040_key()
    {
        CreateCache();
        using var cms = new CmsTestDatabase(provider);
        cms.Create(Postgres ? "" : "COLLATE Latin1_General_100_CS_AS");
        cms.DeployThrough(CmsJournal.ProjectionClaim);
        var db = cms.Connection;
        var role = $"manage_{Guid.NewGuid():N}";
        var password = $"T4!{Guid.NewGuid():N}";
        db.Execute(
            Postgres
                ? $"CREATE ROLE {role} IN ROLE pg_read_all_data"
                : $"CREATE LOGIN {role} WITH PASSWORD = '{password}'"
        );
        try
        {
            var writer = new DatabaseSelection("cms", provider, ConfigureWriter(cms, role, password));
            var selection = new UpgradeSelection(writer, [Primary]);
            var journal = $"SELECT ScriptName FROM {cms.JournalTable} ORDER BY ScriptName";
            var before = db.Query<string>(journal).ToArray();
            const string keyColumns = """
                SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
                WHERE CONSTRAINT_SCHEMA = 'dmscs' AND CONSTRAINT_NAME = 'UX_DataStore_TenantId_Name'
                ORDER BY ORDINAL_POSITION
                """;
            void AssertBlockedWithout(string privilege)
            {
                foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
                {
                    Run(selection, mode, 1)
                        .Should()
                        .Contain("cms [Blocked]")
                        .And.Contain("0041")
                        .And.Contain(privilege)
                        .And.Contain("district [Pending]");
                    db.Query<string>(journal).Should().Equal(before);
                    db.Query<string>(keyColumns).Should().Equal("TenantId", "Name");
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

            AssertBlockedWithout(Postgres ? "CREATE on schema dmscs" : "CREATE TABLE");
            if (Postgres)
            {
                db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {role}");
            }
            else
            {
                db.Execute(
                    $"""
                    GRANT CREATE TABLE TO {role};
                    REVOKE ALTER ON SCHEMA::dmscs FROM {role};
                    GRANT ALTER ON OBJECT::dmscs.DataStore TO {role};
                    """
                );
                AssertBlockedWithout("ALTER on schema dmscs");
                db.Execute($"GRANT ALTER ON SCHEMA::dmscs TO {role}");
            }

            Run(selection, UpgradeMode.DryRun, 0)
                .Should()
                .Contain("cms [Pending]")
                .And.Contain(CmsJournal.Manage);
            Run(selection, UpgradeMode.Apply, 0)
                .Should()
                .Contain("cms [Target]")
                .And.Contain("district [Target]");
            db.Query<string>(keyColumns).Should().Equal("TenantId", "NameComparisonKey");

            db.Execute(
                Postgres
                    ? $"REASSIGN OWNED BY {role} TO CURRENT_USER; DROP OWNED BY {role};"
                    : $"""
                    REVOKE CREATE TABLE FROM {role};
                    REVOKE ALTER, REFERENCES ON SCHEMA::dmscs FROM {role};
                    REVOKE ALTER ON OBJECT::dmscs.DataStore FROM {role};
                    REVOKE INSERT ON {cms.JournalTable} FROM {role};
                    """
            );
            Run(selection, UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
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

    private string ConfigureWriter(CmsTestDatabase cms, string role, string password)
    {
        if (Postgres)
        {
            var sequence = cms.Connection.QuerySingle<string>(
                """SELECT pg_get_serial_sequence('public."dmscs_SchemaVersions"', 'schemaversionsid')"""
            );
            cms.Connection.Execute(
                $"""
                ALTER TABLE dmscs."DataStore" OWNER TO {role};
                GRANT REFERENCES ON dmscs."Tenant" TO {role};
                GRANT INSERT ON {cms.JournalTable} TO {role};
                GRANT USAGE ON SEQUENCE {sequence} TO {role};
                """
            );
            return new NpgsqlConnectionStringBuilder(cms.Selection.ConnectionString)
            {
                Options = $"-c role={role}",
            }.ConnectionString;
        }

        cms.Connection.Execute(
            $"""
            CREATE USER {role} FOR LOGIN {role};
            GRANT SELECT, VIEW DEFINITION TO {role};
            GRANT ALTER, REFERENCES ON SCHEMA::dmscs TO {role};
            GRANT INSERT ON {cms.JournalTable} TO {role};
            """
        );
        return new SqlConnectionStringBuilder(cms.Selection.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = role,
            Password = password,
        }.ConnectionString;
    }

    private static string Run(UpgradeSelection selection, UpgradeMode mode, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, selection).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        return output.ToString();
    }
}
