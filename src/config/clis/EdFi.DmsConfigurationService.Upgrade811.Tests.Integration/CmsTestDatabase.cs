// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using DbUp;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using MssqlDeploy = EdFi.DmsConfigurationService.Backend.Mssql.Deploy.DatabaseDeploy;
using PostgresqlDeploy = EdFi.DmsConfigurationService.Backend.Postgresql.Deploy.DatabaseDeploy;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal sealed class CmsTestDatabase(DatabaseProvider provider) : IDisposable
{
    private string _databaseName = null!;
    private string _connectionString = null!;
    private DbConnection? _admin;
    internal DbConnection Connection { get; private set; } = null!;
    internal DatabaseSelection Selection => new("cms", provider, _connectionString);
    private bool Postgres => provider == DatabaseProvider.Postgresql;
    private string QuotedDatabaseName => "\"" + _databaseName.Replace("\"", "\"\"") + "\"";
    internal string Prefix => $"EdFi.DmsConfigurationService.Backend.{provider}.Deploy.Scripts.";
    internal string JournalTable =>
        Postgres ? """public."dmscs_SchemaVersions" """ : "dbo.dmscs_SchemaVersions";
    internal const string BaselineEnd = "0038_Create_ApiClientEducationOrganization_Table.sql";

    internal void Create(string databaseOptions = "", string nameSuffix = "")
    {
        var variable = Postgres ? "ConnectionStrings__PostgresAdmin" : "ConnectionStrings__MssqlAdmin";
        var settings = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(settings))
        {
            Assert.Ignore($"Set {variable} for disposable upgrade databases.");
        }
        _databaseName = $"upgrade811_{Guid.NewGuid():N}{nameSuffix}";
        _admin = Open(ConnectionString(settings!, Postgres ? "postgres" : "master"));
        _admin.Execute($"CREATE DATABASE {QuotedDatabaseName} {databaseOptions}");
        _connectionString = ConnectionString(settings!, _databaseName);
        Connection = Open(_connectionString);
    }

    private string ConnectionString(string settings, string database) =>
        Postgres
            ? new NpgsqlConnectionStringBuilder(settings)
            {
                Database = database,
                Pooling = false,
            }.ConnectionString
            : new SqlConnectionStringBuilder(settings)
            {
                InitialCatalog = database,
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

    public void Dispose()
    {
        if (_admin is not null)
        {
            Connection?.Dispose();
            try
            {
                _admin.Execute($"DROP DATABASE IF EXISTS {QuotedDatabaseName}");
            }
            finally
            {
                _admin.Dispose();
                _admin = null;
            }
        }
    }

    internal void DeployThrough(string lastResource)
    {
        var through = Prefix + lastResource;
        bool Filter(string name) =>
            name.StartsWith(Prefix, StringComparison.Ordinal) && string.CompareOrdinal(name, through) <= 0;
        var builder = Postgres
            ? DeployChanges
                .To.PostgresqlDatabase(_connectionString)
                .WithScriptsEmbeddedInAssembly(typeof(PostgresqlDeploy).Assembly, Filter)
                .JournalToPostgresqlTable("public", "dmscs_SchemaVersions")
            : DeployChanges
                .To.SqlDatabase(_connectionString)
                .WithScriptsEmbeddedInAssembly(typeof(MssqlDeploy).Assembly, Filter)
                .JournalToSqlTable("dbo", "dmscs_SchemaVersions");
        var result = builder.WithVariablesDisabled().Build().PerformUpgrade();
        result.Successful.Should().BeTrue("{0}", result.Error?.Message);
    }

    internal string[] Rows(string table) =>
        Connection
            .Query<string>(
                Postgres
                    ? $"""SELECT row_to_json(r)::text FROM dmscs."{table}" r ORDER BY "Id" """
                    : $"SELECT (SELECT r.* FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER) FROM dmscs.{table} r ORDER BY r.Id"
            )
            .ToArray();

    internal void DeleteJournal(string script) =>
        Connection
            .Execute($"DELETE FROM {JournalTable} WHERE ScriptName = @name", new { name = Prefix + script })
            .Should()
            .Be(1);
}
