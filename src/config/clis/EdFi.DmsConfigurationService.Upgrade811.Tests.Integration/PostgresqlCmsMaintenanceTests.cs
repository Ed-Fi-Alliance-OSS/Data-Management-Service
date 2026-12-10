// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_postgresql_cms_maintenance_connection
{
    private readonly CmsTestDatabase _cms = new(DatabaseProvider.Postgresql);
    private readonly DmsTestDatabase _primary = new(DatabaseProvider.Postgresql);
    private readonly string _role = $"upgrade_{Guid.NewGuid():N}";
    private UpgradeSelection _selection = null!;
    private string[] _journal = null!;

    [SetUp]
    public void CreatePendingSelection()
    {
        _primary.CreateEmpty("district", "ds-5.2-tpdm-sample-homograph");
        _primary.Provision("target");
        _cms.Create();
        _cms.DeployThrough(CmsJournal.Manage);
        _journal = Journal();

        var password = Guid.NewGuid().ToString("N");
        _cms.Connection.Execute(
            $"""
            CREATE ROLE {_role} LOGIN PASSWORD '{password}' NOCREATEDB CONNECTION LIMIT 1 IN ROLE pg_read_all_data;
            GRANT CREATE ON SCHEMA dmscs TO {_role};
            GRANT REFERENCES ON dmscs."DataStore", dmscs."Tenant" TO {_role};
            GRANT INSERT ON {_cms.JournalTable} TO {_role};
            GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO {_role};
            """
        );
        var writer = new NpgsqlConnectionStringBuilder(_cms.Selection.ConnectionString)
        {
            Username = _role,
            Password = password,
            PersistSecurityInfo = false,
        };
        _selection = new(
            new("cms", DatabaseProvider.Postgresql, writer.ConnectionString),
            [_primary.Primary]
        );
    }

    [TearDown]
    public void DropSelection()
    {
        try
        {
            if (_selection is not null)
            {
                _cms.Connection.Execute(
                    $"REASSIGN OWNED BY {_role} TO CURRENT_USER; DROP OWNED BY {_role}; DROP ROLE {_role}"
                );
            }
        }
        finally
        {
            _cms.Dispose();
            _primary.Dispose();
        }
    }

    [Test]
    [Explicit("Use a disposable PostgreSQL instance with CONNECT on database postgres revoked from PUBLIC.")]
    public void It_requires_maintenance_database_connect_only_while_cms_scripts_are_pending()
    {
        _cms.Connection.ExecuteScalar<bool>(
                "SELECT has_database_privilege(@role, 'postgres', 'CONNECT')",
                new { role = _role }
            )
            .Should()
            .BeFalse();
        AssertBlocked("CONNECT");
        _cms.Connection.Execute($"GRANT CONNECT ON DATABASE postgres TO {_role}");
        AssertUpgrade();
        _cms.Connection.Execute($"REVOKE CONNECT ON DATABASE postgres FROM {_role}");
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    [Test]
    public void It_requires_the_existing_destination_to_be_visible_through_the_deployer_catalog_lookup()
    {
        using var maintenance = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(_cms.Selection.ConnectionString)
            {
                Database = "postgres",
            }.ConnectionString
        );
        maintenance.Open();
        // Limit the catalog change to the test login's search path in the maintenance database.
        maintenance.Execute(
            $"""
            GRANT CONNECT ON DATABASE postgres TO {_role};
            CREATE SCHEMA {_role};
            CREATE VIEW {_role}.pg_database AS SELECT oid, datname FROM pg_catalog.pg_database WHERE false;
            GRANT USAGE ON SCHEMA {_role} TO {_role};
            ALTER ROLE {_role} IN DATABASE postgres SET search_path TO {_role}, pg_catalog;
            """
        );
        try
        {
            AssertBlocked("pg_database");
            maintenance.Execute($"ALTER ROLE {_role} IN DATABASE postgres RESET search_path");
            AssertUpgrade();
        }
        finally
        {
            maintenance.Execute($"DROP SCHEMA {_role} CASCADE");
        }
    }

    private void AssertBlocked(string reason)
    {
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            Run(mode, 1)
                .Should()
                .Contain("cms [Blocked]")
                .And.Contain("postgres")
                .And.Contain(reason)
                .And.Contain("district [Pending]");
            Journal().Should().Equal(_journal);
            _cms.Connection.ExecuteScalar<bool>(
                    """SELECT to_regclass('dmscs."EducationOrganizationSnapshot"') IS NULL"""
                )
                .Should()
                .BeTrue();
            SchoolYearCount().Should().Be(0);
        }
    }

    private void AssertUpgrade()
    {
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]");
        Run(UpgradeMode.Apply, 0).Should().Contain("cms [Target]").And.Contain("district [Target]");
        Journal().Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(DatabaseProvider.Postgresql));
        SchoolYearCount().Should().Be(13);
    }

    private string[] Journal() =>
        _cms
            .Connection.Query<string>($"SELECT ScriptName FROM {_cms.JournalTable} ORDER BY ScriptName")
            .ToArray();

    private int SchoolYearCount() =>
        _primary.Connection.ExecuteScalar<int>("""SELECT count(*) FROM edfi."SchoolYearType" """);

    private string Run(UpgradeMode mode, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, _selection).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        return output.ToString();
    }
}
