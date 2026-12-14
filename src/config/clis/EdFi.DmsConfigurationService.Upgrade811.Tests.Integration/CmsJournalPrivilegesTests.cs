// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql, "scriptname", "USAGE")]
[TestFixture(DatabaseProvider.Postgresql, "applied", "UPDATE")]
[TestFixture(DatabaseProvider.Mssql, null, null)]
[NonParallelizable]
internal class Given_a_cms_journal_writer(
    DatabaseProvider provider,
    string? firstColumn,
    string? sequenceGrant
) : MssqlCacheFixture
{
    private readonly CmsTestDatabase _cms = new(provider);
    private const string Sequence = "public.renamed_journal_sequence";
    private bool Postgres => provider == DatabaseProvider.Postgresql;

    [SetUp]
    public void CreateSelection()
    {
        CreateCache();
        _cms.Create(Postgres ? "" : "COLLATE Latin1_General_100_CS_AS");
        _cms.DeployThrough(CmsJournal.Manage);
    }

    [TearDown]
    public void DropCms() => _cms.Dispose();

    [Test]
    public void It_requires_journal_append_privileges_only_while_scripts_are_pending()
    {
        var role = $"journal_{Guid.NewGuid():N}";
        var password = $"Jr4!{Guid.NewGuid():N}";
        var db = _cms.Connection;
        db.Execute(
            Postgres
                ? $"CREATE ROLE {role} IN ROLE pg_read_all_data"
                : $"CREATE LOGIN {role} WITH PASSWORD = '{password}'"
        );
        try
        {
            var writer = new DatabaseSelection("cms", provider, ConfigureWriter(role, password));
            var selection = new UpgradeSelection(writer, [Primary]);
            var before = Journal();
            string lastIdSql = Postgres
                ? $"SELECT last_value FROM {Sequence}"
                : "SELECT CONVERT(bigint, IDENT_CURRENT(N'dbo.dmscs_SchemaVersions'))";
            long lastId = db.QuerySingle<long>(lastIdSql);

            AssertBlocked(selection, before, "CMS journal requires INSERT");
            if (Postgres)
            {
                db.Execute(
                    $"""
                    GRANT INSERT (scriptname, applied) ON {_cms.JournalTable} TO {role};
                    REVOKE {sequenceGrant} ON SEQUENCE {Sequence} FROM {role};
                    """
                );
                AssertBlocked(selection, before, "CMS journal sequence requires USAGE or UPDATE");
                db.Execute($"GRANT {sequenceGrant} ON SEQUENCE {Sequence} TO {role}");
            }
            else
            {
                db.Execute($"GRANT INSERT ON {_cms.JournalTable} TO {role}");
            }

            Run(UpgradeMode.DryRun, selection, 0).Should().Contain("cms [Pending]");
            db.QuerySingle<long>(lastIdSql).Should().Be(lastId);
            Run(UpgradeMode.Apply, selection, 0)
                .Should()
                .Contain("cms [Target]")
                .And.Contain("district [Target]");
            Journal().Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(provider));
            db.Execute(
                Postgres
                    ? $"REASSIGN OWNED BY {role} TO CURRENT_USER; DROP OWNED BY {role};"
                    : $"""
                    REVOKE INSERT ON {_cms.JournalTable} FROM {role};
                    REVOKE CREATE TABLE FROM {role};
                    REVOKE ALTER, REFERENCES ON SCHEMA::dmscs FROM {role};
                    """
            );
            Run(UpgradeMode.DryRun, selection, 0).Should().Contain("cms [Target]");
        }
        finally
        {
            db.Execute(Postgres ? $"DROP OWNED BY {role}; DROP ROLE {role}" : $"DROP LOGIN {role}");
        }
    }

    private string ConfigureWriter(string role, string password)
    {
        if (Postgres)
        {
            var original = _cms.Connection.QuerySingle<string>(
                """SELECT pg_get_serial_sequence('public."dmscs_SchemaVersions"', 'schemaversionsid')"""
            );
            _cms.Connection.Execute(
                $"""
                ALTER SEQUENCE {original} RENAME TO renamed_journal_sequence;
                GRANT CREATE ON SCHEMA dmscs TO {role};
                GRANT REFERENCES ON dmscs."DataStore", dmscs."Tenant" TO {role};
                GRANT INSERT ({firstColumn}) ON {_cms.JournalTable} TO {role};
                GRANT {sequenceGrant} ON SEQUENCE {Sequence} TO {role};
                """
            );
            return new NpgsqlConnectionStringBuilder(_cms.Selection.ConnectionString)
            {
                Options = $"-c role={role}",
            }.ConnectionString;
        }

        _cms.Connection.Execute(
            $"""
            CREATE USER {role} FOR LOGIN {role};
            GRANT SELECT, VIEW DEFINITION, CREATE TABLE TO {role};
            GRANT ALTER, REFERENCES ON SCHEMA::dmscs TO {role};
            """
        );
        return new SqlConnectionStringBuilder(_cms.Selection.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = role,
            Password = password,
        }.ConnectionString;
    }

    private string[] Journal() =>
        _cms
            .Connection.Query<string>($"SELECT ScriptName FROM {_cms.JournalTable} ORDER BY ScriptName")
            .ToArray();

    private static string Run(UpgradeMode mode, UpgradeSelection selection, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, selection).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        return output.ToString();
    }

    private void AssertBlocked(UpgradeSelection selection, string[] before, string reason)
    {
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            Run(mode, selection, 1)
                .Should()
                .Contain($"cms [Blocked] The {reason}")
                .And.Contain("district [Pending]");
            Journal().Should().Equal(before);
            _cms.Connection.ExecuteScalar<int>(
                    """
                    SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES
                    WHERE TABLE_SCHEMA = 'dmscs' AND TABLE_NAME = 'EducationOrganizationSnapshotTarget'
                    """
                )
                .Should()
                .Be(0);
            Connection
                .ExecuteScalar<string>(
                    """
                    SELECT TYPE_NAME(user_type_id) FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = N'DocumentJson'
                    """
                )
                .Should()
                .Be("nvarchar");
        }
    }
}
