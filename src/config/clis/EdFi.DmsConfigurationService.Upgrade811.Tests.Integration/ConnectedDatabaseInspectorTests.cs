// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql, true)]
[TestFixture(DatabaseProvider.Postgresql, false)]
[TestFixture(DatabaseProvider.Mssql, true)]
[TestFixture(DatabaseProvider.Mssql, false)]
internal class Given_a_connected_database_preflight(DatabaseProvider provider, bool cms)
{
    private readonly string _databaseName = $"upgrade811_{Guid.NewGuid():N}";
    private string _adminConnection = null!;
    private DatabaseSelection _database = null!;
    private bool _created;
    private bool Postgres => provider == DatabaseProvider.Postgresql;

    private readonly ConnectedDatabaseInspector _inspector = new(
        (connection, _) => new(UpgradeState.Target, connection.Database)
    );

    [OneTimeSetUp]
    public void CreateDatabase()
    {
        var variable = Postgres ? "ConnectionStrings__PostgresAdmin" : "ConnectionStrings__MssqlAdmin";
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            Assert.Ignore($"Set {variable} for disposable upgrade databases.");
        }

        _adminConnection = ConnectionString(configured!, Postgres ? "postgres" : "master");
        using var admin = Open(_adminConnection);
        admin.Execute($"CREATE DATABASE {_databaseName}");
        _created = true;
        _database = new(
            "district",
            provider,
            ConnectionString(configured!, _databaseName),
            cms ? null : "ds-5.2"
        );

        using var connection = Open(_database.ConnectionString);
        connection.Execute(cms ? "CREATE SCHEMA dmscs" : "CREATE SCHEMA dms");
        // The role check reads table metadata only.
        string[] tables = (Postgres, cms) switch
        {
            (true, true) => ["public.\"dmscs_SchemaVersions\"", "dmscs.\"DataStore\""],
            (true, false) => ["dms.\"EffectiveSchema\"", "dms.\"SchemaComponent\""],
            (false, true) => ["dbo.dmscs_SchemaVersions", "dmscs.DataStore"],
            (false, false) => ["dms.EffectiveSchema", "dms.SchemaComponent"],
        };
        foreach (var table in tables)
        {
            connection.Execute($"CREATE TABLE {table} (Id int)");
        }
    }

    [OneTimeTearDown]
    public void DropDatabase()
    {
        if (_created)
        {
            using var connection = Open(_adminConnection);
            connection.Execute($"DROP DATABASE {_databaseName}");
        }
    }

    [Test]
    public void It_hands_the_verified_selected_connection_to_release_inspection()
    {
        _inspector.Inspect(_database).Should().Be(new DatabaseInspection(UpgradeState.Target, _databaseName));
    }

    [Test]
    public void It_blocks_a_database_of_the_wrong_kind()
    {
        var wrong = new DatabaseSelection(
            _database.Label,
            provider,
            _database.ConnectionString,
            cms ? "ds-5.2" : null
        );
        var result = _inspector.Inspect(wrong);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(cms ? "DMS EffectiveSchema" : "CMS script journal");
    }

    [Test]
    public void It_blocks_a_connected_database_that_differs_from_the_configured_name()
    {
        using var connection = Open(_database.ConnectionString);
        var result = _inspector.InspectConnected(connection, "another_" + _databaseName, _database);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("differs from the configured database");
    }

    [Test]
    public void It_blocks_unreadable_catalogs()
    {
        using var connection = Open(_database.ConnectionString);
        if (Postgres)
        {
            connection.Execute("SET ROLE pg_read_all_stats");
        }
        else
        {
            connection.Execute("CREATE USER limited_inspector WITHOUT LOGIN");
            connection.Execute("GRANT VIEW DEFINITION TO limited_inspector");
            connection.Execute("EXECUTE AS USER = 'limited_inspector'");
        }
        var result = _inspector.InspectConnected(connection, _databaseName, _database);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("must exist and be readable");
    }

    [Test]
    public void It_omits_provider_error_details_from_the_database_blocker()
    {
        var inspector = new ConnectedDatabaseInspector(
            (connection, _) =>
            {
                connection.ExecuteScalar<int>("SELECT CAST('sensitive-value-sentinel' AS int)");
                return new(UpgradeState.Target, "verified");
            }
        );

        var result = inspector.Inspect(_database);
        result
            .Should()
            .Be(
                new DatabaseInspection(UpgradeState.Blocked, "Unable to read required database information.")
            );
    }

    [Test]
    public void It_blocks_an_otherwise_valid_read_only_database()
    {
        using var admin = Open(_adminConnection);
        var alter = $"ALTER DATABASE {_databaseName} SET ";
        admin.Execute(alter + (Postgres ? "default_transaction_read_only = on" : "READ_ONLY"));
        try
        {
            var result = _inspector.Inspect(_database);
            result.State.Should().Be(UpgradeState.Blocked);
            result.Detail.Should().Contain("read-only");
        }
        finally
        {
            admin.Execute(alter + (Postgres ? "default_transaction_read_only = off" : "READ_WRITE"));
        }
    }

    private string ConnectionString(string configured, string name) =>
        Postgres
            ? new NpgsqlConnectionStringBuilder(configured)
            {
                Database = name,
                Pooling = false,
            }.ConnectionString
            : new SqlConnectionStringBuilder(configured)
            {
                InitialCatalog = name,
                Pooling = false,
            }.ConnectionString;

    private DbConnection Open(string connectionString)
    {
        DbConnection connection = Postgres
            ? new NpgsqlConnection(connectionString)
            : new SqlConnection(connectionString);
        connection.Open();
        return connection;
    }
}
