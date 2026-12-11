// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
[NonParallelizable]
internal class Given_a_mssql_cms_maintenance_connection : MssqlCacheFixture
{
    private readonly CmsTestDatabase _cms = new(DatabaseProvider.Mssql);
    private readonly string _login = $"lookup_{Guid.NewGuid():N}";
    private readonly string _password = $"T4!{Guid.NewGuid():N}";
    private UpgradeSelection _selection = null!;

    private void CreatePendingSelection(string nameSuffix = "", bool contained = false)
    {
        CreateCache();
        _cms.Create(
            (contained ? "CONTAINMENT = PARTIAL " : "") + "COLLATE Latin1_General_100_CS_AS",
            nameSuffix
        );
        _cms.DeployThrough(CmsJournal.Manage);
        if (contained)
        {
            _cms.Connection.Execute($"CREATE USER {_login} WITH PASSWORD = '{_password}'");
        }
        else
        {
            _cms.Connection.Execute(
                $"CREATE LOGIN {_login} WITH PASSWORD = '{_password}'; CREATE USER {_login} FOR LOGIN {_login}"
            );
            using var master = MasterConnection(_cms.Selection);
            master.Execute($"CREATE USER {_login} FOR LOGIN {_login}");
        }
        _cms.Connection.Execute(
            $"""
            GRANT SELECT, VIEW DEFINITION, CREATE TABLE TO {_login};
            GRANT ALTER, REFERENCES ON SCHEMA::dmscs TO {_login};
            GRANT INSERT ON {_cms.JournalTable} TO {_login};
            """
        );
        var writer = new SqlConnectionStringBuilder(_cms.Selection.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = _login,
            Password = _password,
        };
        _selection = new(new("cms", DatabaseProvider.Mssql, writer.ConnectionString), [Primary]);
    }

    [TearDown]
    public void DropCms()
    {
        try
        {
            if (_cms.Connection is not null)
            {
                using var master = MasterConnection(_cms.Selection);
                master.Execute(
                    $"DROP USER IF EXISTS {_login}; IF SUSER_ID('{_login}') IS NOT NULL DROP LOGIN {_login};"
                );
            }
        }
        finally
        {
            _cms.Dispose();
        }
    }

    [Test]
    public void It_requires_visibility_from_master_only_while_cms_scripts_are_pending()
    {
        CreatePendingSelection();
        using var master = MasterConnection(_selection.Cms);
        using var admin = MasterConnection(_cms.Selection);
        master.Open();
        master
            .ExecuteScalar<int>("SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE DATABASE')")
            .Should()
            .Be(0);
        admin.Execute($"DENY VIEW ANY DATABASE TO {_login}");
        DestinationRows(master).Should().Be(0);
        using var direct = new SqlConnection(_selection.Cms.ConnectionString);
        DestinationRows(direct).Should().Be(1);
        AssertBlockedWithoutWrites("sys.sysdatabases");

        admin.Execute($"REVOKE VIEW ANY DATABASE FROM {_login}");
        DestinationRows(master).Should().Be(1);
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]");
        Run(UpgradeMode.Apply, 0).Should().Contain("cms [Target]").And.Contain("district [Target]");
        admin.Execute($"DENY VIEW ANY DATABASE TO {_login}");
        DestinationRows(master).Should().Be(0);
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    [Test]
    [Explicit("Use a disposable SQL Server instance with contained database authentication enabled.")]
    public void It_uses_the_direct_destination_lookup_when_the_login_cannot_open_master()
    {
        CreatePendingSelection(contained: true);
        using var master = MasterConnection(_selection.Cms);
        var open = () => master.Open();
        open.Should().Throw<SqlException>();
        using var direct = new SqlConnection(_selection.Cms.ConnectionString);
        DestinationRows(direct).Should().Be(1);
        var lookupCatalogs = new List<string>();
        SqlClientCommandTrace
            .Observe(
                command =>
                {
                    if (command.CommandText.Contains("sys.sysdatabases", StringComparison.OrdinalIgnoreCase))
                    {
                        lookupCatalogs.Add(command.Connection!.Database);
                    }
                },
                () => Run(UpgradeMode.DryRun, 0)
            )
            .Should()
            .Contain("cms [Pending]");
        lookupCatalogs.Should().Equal(_cms.Connection.Database);
        Run(UpgradeMode.Apply, 0).Should().Contain("cms [Target]").And.Contain("district [Target]");
    }

    [Test]
    public void It_blocks_a_failed_query_on_an_open_master_connection()
    {
        CreatePendingSelection();
        using var admin = MasterConnection(_cms.Selection);
        admin.Execute($"DENY SELECT ON OBJECT::sys.sysdatabases TO {_login}");
        using var master = MasterConnection(_selection.Cms);
        master.Open();
        var lookup = () => DestinationRows(master);
        lookup.Should().Throw<SqlException>();
        AssertBlockedWithoutWrites("sys.sysdatabases from master");
    }

    [Test]
    public void It_blocks_a_visible_name_with_an_apostrophe_before_deployment()
    {
        CreatePendingSelection(nameSuffix: "_pilot's");
        using var master = MasterConnection(_selection.Cms);
        DestinationRows(master).Should().Be(1);
        AssertBlockedWithoutWrites("apostrophe");
    }

    private static SqlConnection MasterConnection(DatabaseSelection database) =>
        new(
            new SqlConnectionStringBuilder(database.ConnectionString)
            {
                InitialCatalog = "master",
            }.ConnectionString
        );

    private int DestinationRows(SqlConnection connection) =>
        connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM sys.sysdatabases WHERE name = @destination AND dbid IS NOT NULL",
            new { destination = _cms.Connection.Database }
        );

    private void AssertBlockedWithoutWrites(string reason)
    {
        var query = $"SELECT Id, ScriptName, Applied FROM {_cms.JournalTable} ORDER BY Id";
        var journal = _cms.Connection.Query<(int, string, DateTime)>(query).ToArray();
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            Run(mode, 1)
                .Should()
                .Contain("cms [Blocked]")
                .And.Contain(reason)
                .And.Contain("district [Pending]");
            _cms.Connection.Query<(int, string, DateTime)>(query).Should().Equal(journal);
            _cms.Connection.ExecuteScalar<int?>(
                    "SELECT OBJECT_ID(N'dmscs.EducationOrganizationSnapshotTarget')"
                )
                .Should()
                .BeNull();
            Connection
                .ExecuteScalar<string>(
                    "SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = N'DocumentJson'"
                )
                .Should()
                .Be("nvarchar");
        }
    }

    private string Run(UpgradeMode mode, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, _selection).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        var report = output.ToString();
        report.Should().NotContain(_cms.Connection.Database).And.NotContain(_login).And.NotContain(_password);
        return report;
    }
}
