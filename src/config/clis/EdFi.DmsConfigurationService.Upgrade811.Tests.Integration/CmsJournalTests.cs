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

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
internal class Given_a_cms_journal_and_datastore_name_key(DatabaseProvider provider)
{
    private string _databaseName = null!;
    private string _connectionString = null!;
    private DbConnection? _admin;
    private DbConnection _connection = null!;
    private bool Postgres => provider == DatabaseProvider.Postgresql;
    private string Prefix => $"EdFi.DmsConfigurationService.Backend.{provider}.Deploy.Scripts.";
    private string JournalTable =>
        Postgres ? """public."dmscs_SchemaVersions" """ : "dbo.dmscs_SchemaVersions";
    private string DataStore => Postgres ? """dmscs."DataStore" """ : "dmscs.DataStore";
    private const string BaselineEnd = "0038_Create_ApiClientEducationOrganization_Table.sql";

    [SetUp]
    public void CreateDatabase()
    {
        var variable = Postgres ? "ConnectionStrings__PostgresAdmin" : "ConnectionStrings__MssqlAdmin";
        var settings = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(settings))
        {
            Assert.Ignore($"Set {variable} for disposable upgrade databases.");
        }
        _databaseName = $"upgrade811_{Guid.NewGuid():N}";
        _admin = Open(ConnectionString(settings!, Postgres ? "postgres" : "master"));
        _admin.Execute($"CREATE DATABASE {_databaseName}");
        _connectionString = ConnectionString(settings!, _databaseName);
        _connection = Open(_connectionString);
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

    [TearDown]
    public void DropDatabase()
    {
        if (_admin is not null)
        {
            _connection?.Dispose();
            try
            {
                _admin.Execute($"DROP DATABASE IF EXISTS {_databaseName}");
            }
            finally
            {
                _admin.Dispose();
                _admin = null;
            }
        }
    }

    private void DeployThrough(string lastResource)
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

    private void DeleteJournal(string script) =>
        _connection
            .Execute($"DELETE FROM {JournalTable} WHERE ScriptName = @name", new { name = Prefix + script })
            .Should()
            .Be(1);

    private void AddJournal(string name) =>
        _connection.Execute(
            $"INSERT INTO {JournalTable} (ScriptName, Applied) VALUES (@name, CURRENT_TIMESTAMP)",
            new { name }
        );

    private DatabaseInspection Inspect()
    {
        var journal =
            $"SELECT ScriptName FROM {JournalTable} ORDER BY " + (Postgres ? "schemaversionsid" : "Id");
        var columns = Postgres
            ? """
                SELECT concat_ws(':', a.attname, a.atttypid, a.attcollation, a.attgenerated,
                                      pg_get_expr(d.adbin, d.adrelid))
                FROM pg_attribute a LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                WHERE a.attrelid = 'dmscs."DataStore"'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """
            : """
                SELECT CONCAT(c.name, ':', c.user_type_id, ':', c.collation_name, ':', cc.definition)
                FROM sys.columns c LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
                WHERE c.object_id = OBJECT_ID(N'dmscs.DataStore') ORDER BY c.column_id;
                """;
        var indexes = Postgres
            ? """SELECT indexdef FROM pg_indexes WHERE schemaname = 'dmscs' AND tablename = 'DataStore' ORDER BY indexname"""
            : """
                SELECT CONCAT(i.name, ':', i.is_disabled, ':', c.name, ':', ic.key_ordinal) FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(N'dmscs.DataStore') ORDER BY i.name, ic.index_column_id
                """;
        string[] Snapshot() =>
            _connection
                .Query<string>(journal)
                .Concat(_connection.Query<string>(columns))
                .Concat(_connection.Query<string>(indexes))
                .Concat(
                    Postgres
                        ? []
                        : _connection.Query<string>(
                            "SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dmscs.DataStoreNameComparisonKey')"
                        )
                )
                .ToArray();
        var before = Snapshot();
        var result = CmsJournal.Inspect(_connection, provider);
        Snapshot().Should().Equal(before);
        return result;
    }

    [Test]
    public void It_follows_each_full_name_boundary_and_recognizes_committed_scripts_awaiting_the_journal()
    {
        var scripts = new[]
        {
            CmsJournal.NameKey,
            CmsJournal.ProjectionClaim,
            CmsJournal.Uniqueness,
            CmsJournal.Manage,
            CmsJournal.Snapshots,
        };
        DeployThrough(BaselineEnd);
        void CheckPending(IEnumerable<string> pending)
        {
            var result = Inspect();
            result.State.Should().Be(UpgradeState.Pending, result.Detail);
            var expected = pending.ToArray();
            foreach (var script in scripts)
            {
                result
                    .Detail.Contains(script, StringComparison.Ordinal)
                    .Should()
                    .Be(expected.Contains(script), "{0}", script);
            }
        }
        CheckPending(scripts);
        for (int i = 0; i < scripts.Length; i++)
        {
            DeployThrough(scripts[i]);
            DeleteJournal(scripts[i]);
            CheckPending(scripts.Skip(i));
            DeployThrough(scripts[i]);
            if (i == 1)
            {
                DeleteJournal(CmsJournal.NameKey);
                CheckPending(scripts.Except([CmsJournal.ProjectionClaim]));
                DeployThrough(CmsJournal.ProjectionClaim);
            }
            if (i + 1 < scripts.Length)
            {
                CheckPending(scripts.Skip(i + 1));
            }
        }
        Inspect().State.Should().Be(UpgradeState.Target);
    }

    [TestCase("missing baseline", "baseline")]
    [TestCase("unknown", "unknown")]
    [TestCase("duplicate", "duplicate")]
    [TestCase("non-deploy resource", "unknown")]
    [TestCase("gap", "gap")]
    [TestCase("missing key", "requires the DataStore NameComparisonKey")]
    [TestCase("legacy constraint", "requires the canonical")]
    [TestCase("early canonical", "precedes a required 0039")]
    public void It_blocks_journal_drift(string scenario, string reason)
    {
        DeployThrough(
            scenario switch
            {
                "legacy constraint" => CmsJournal.ProjectionClaim,
                "early canonical" => CmsJournal.Uniqueness,
                _ => BaselineEnd,
            }
        );
        switch (scenario)
        {
            case "missing baseline":
                DeleteJournal(BaselineEnd);
                break;
            case "unknown":
                AddJournal(Prefix.ToUpperInvariant() + CmsJournal.NameKey);
                break;
            case "duplicate":
                AddJournal(Prefix + BaselineEnd);
                break;
            case "non-deploy resource":
                AddJournal("MssqlDocumentCacheCatalog.sql");
                break;
            case "gap":
                AddJournal(Prefix + CmsJournal.Manage);
                break;
            case "missing key":
                AddJournal(Prefix + CmsJournal.NameKey);
                break;
            case "legacy constraint":
                AddJournal(Prefix + CmsJournal.Uniqueness);
                break;
            case "early canonical":
                DeleteJournal(CmsJournal.Uniqueness);
                DeleteJournal(CmsJournal.ProjectionClaim);
                break;
        }
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason);
    }

    [Test]
    public void It_blocks_a_changed_generated_expression()
    {
        DeployThrough(CmsJournal.NameKey);
        _connection.Execute($"""ALTER TABLE {DataStore} DROP COLUMN "NameComparisonKey" """);
        _connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."DataStore" ADD "NameComparisonKey" text COLLATE "C" GENERATED ALWAYS AS (lower("Name")) STORED"""
                : "ALTER TABLE dmscs.DataStore ADD NameComparisonKey AS CONVERT(varbinary(516), Name) PERSISTED"
        );
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("column differs");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_wrong_key_order_or_null_tenant_semantics(bool wrongOrder)
    {
        DeployThrough(CmsJournal.NameKey);
        _connection.Execute($"""ALTER TABLE {DataStore} DROP CONSTRAINT "UX_DataStore_TenantId_Name" """);
        if (wrongOrder)
        {
            _connection.Execute(
                Postgres
                    ? """ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "UX_DataStore_TenantId_Name" UNIQUE NULLS NOT DISTINCT ("Name","TenantId")"""
                    : "ALTER TABLE dmscs.DataStore ADD CONSTRAINT UX_DataStore_TenantId_Name UNIQUE (Name,TenantId)"
            );
        }
        else
        {
            _connection.Execute(
                Postgres
                    ? """ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "UX_DataStore_TenantId_Name" UNIQUE ("TenantId","Name")"""
                    : "CREATE UNIQUE INDEX UX_DataStore_TenantId_Name ON dmscs.DataStore(TenantId,Name) WHERE TenantId IS NOT NULL"
            );
        }
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("UX_DataStore_TenantId_Name");
    }

    [Test]
    public void It_checks_the_collation_or_helper_behind_the_approved_column_expression()
    {
        DeployThrough(CmsJournal.NameKey);
        if (Postgres)
        {
            _connection.Execute(
                """ALTER TABLE dmscs."DataStore" ALTER COLUMN "NameComparisonKey" TYPE text COLLATE "POSIX" """
            );
        }
        else
        {
            _connection.Execute("ALTER TABLE dmscs.DataStore DROP COLUMN NameComparisonKey");
            _connection.Execute(
                """
                ALTER FUNCTION dmscs.DataStoreNameComparisonKey (@Name nvarchar(256))
                RETURNS varbinary(516) WITH SCHEMABINDING AS BEGIN RETURN CONVERT(varbinary(516), @Name); END
                """
            );
            _connection.Execute(
                "ALTER TABLE dmscs.DataStore ADD NameComparisonKey AS dmscs.DataStoreNameComparisonKey(Name) PERSISTED"
            );
        }
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(Postgres ? "column differs" : "helper differs");
    }
}
