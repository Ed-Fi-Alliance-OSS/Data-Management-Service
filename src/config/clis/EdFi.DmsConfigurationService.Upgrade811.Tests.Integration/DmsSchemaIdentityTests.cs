// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal abstract class DmsIdentityFixture(DatabaseProvider provider)
{
    private readonly ConnectedDatabaseInspector _inspector = new(
        new DmsSchemaIdentity(DmsReleaseInventory.Load()).Inspect
    );
    protected DatabaseSelection Primary { get; private set; } = null!;
    protected DbConnection Connection { get; private set; } = null!;
    private DbConnection? _admin;
    private string _name = null!;
    private const string SchemaSet = "ds-5.2-sample";
    private const string Hash = "503320012a2bca91fc6c2aab1006ecb1ca004a108fd3d8fdefe5280fff9cf4ed";
    protected virtual string DatabaseOptions => "";

    [SetUp]
    public void CreatePrimary()
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        var variable = postgres ? "ConnectionStrings__PostgresAdmin" : "ConnectionStrings__MssqlAdmin";
        var settings = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(settings))
        {
            Assert.Ignore($"Set {variable} for disposable upgrade databases.");
        }

        DbConnection CreateConnection(string database) =>
            postgres
                ? new NpgsqlConnection(
                    new NpgsqlConnectionStringBuilder(settings)
                    {
                        Database = database,
                        Pooling = false,
                    }.ConnectionString
                )
                : new SqlConnection(
                    new SqlConnectionStringBuilder(settings)
                    {
                        InitialCatalog = database,
                        Pooling = false,
                    }.ConnectionString
                );

        _name = $"identity_{Guid.NewGuid():N}";
        _admin = CreateConnection(postgres ? "postgres" : "master");
        _admin.Open();
        _admin.Execute($"CREATE DATABASE {_name} {DatabaseOptions}");
        Connection = CreateConnection(_name);
        Primary = new("district", provider, Connection.ConnectionString, SchemaSet);
        Connection.Open();
        Connection.Execute("CREATE SCHEMA dms");
        string binary = postgres ? "bytea" : "binary(32)";
        string boolean = postgres ? "boolean" : "bit";
        Connection.Execute(
            $"""
            CREATE TABLE dms."EffectiveSchema" (
                "EffectiveSchemaSingletonId" smallint, "ApiSchemaFormatVersion" varchar(64),
                "EffectiveSchemaHash" varchar(64), "ResourceKeyCount" smallint, "ResourceKeySeedHash" {binary},
                "AppliedAt" {(postgres ? "timestamptz" : "datetime2")} DEFAULT CURRENT_TIMESTAMP);
            CREATE TABLE dms."SchemaComponent" (
                "EffectiveSchemaHash" varchar(64), "ProjectEndpointName" varchar(128), "ProjectName" varchar(256),
                "ProjectVersion" varchar(32), "IsExtensionProject" {boolean});
            INSERT INTO dms."EffectiveSchema" ("EffectiveSchemaSingletonId", "ApiSchemaFormatVersion",
                "EffectiveSchemaHash", "ResourceKeyCount", "ResourceKeySeedHash")
            VALUES (1, '1.0.0', @Hash, 358, @Seed);
            INSERT INTO dms."SchemaComponent" VALUES
                (@Hash, 'ed-fi', 'Ed-Fi', '5.2.0', @Core), (@Hash, 'sample', 'Sample', '1.0.0', @Extension);
            """,
            new
            {
                Hash,
                Seed = Convert.FromHexString(
                    "b2bc1f88c9075a93585e3abfdc25c5c6018c09f18fae7221816b1826eb4190c4"
                ),
                Core = false,
                Extension = true,
            }
        );
        if (postgres)
        {
            Connection.Execute(
                """
                CREATE TABLE dms."DocumentCache" ("DocumentJson" jsonb NOT NULL,
                    CONSTRAINT "CK_DocumentCache_JsonObject" CHECK (jsonb_typeof("DocumentJson") = 'object'));
                """
            );
        }
    }

    protected DatabaseInspection Inspect(DatabaseSelection database) => _inspector.Inspect(database);

    [TearDown]
    public void DropPrimary()
    {
        Connection?.Dispose();
        try
        {
            _admin?.Execute($"DROP DATABASE IF EXISTS {_name}");
        }
        finally
        {
            _admin?.Dispose();
            _admin = null;
        }
    }
}

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
internal class Given_a_selected_dms_schema_set(DatabaseProvider provider) : DmsIdentityFixture(provider)
{
    [TestCase("DELETE FROM dms.\"EffectiveSchema\"", "singleton")]
    [TestCase("UPDATE dms.\"EffectiveSchema\" SET \"EffectiveSchemaSingletonId\" = 2", "singleton")]
    [TestCase("INSERT INTO dms.\"EffectiveSchema\" SELECT * FROM dms.\"EffectiveSchema\"", "singleton")]
    [TestCase(
        "UPDATE dms.\"EffectiveSchema\" SET \"EffectiveSchemaHash\" = UPPER(\"EffectiveSchemaHash\")",
        "fingerprint"
    )]
    [TestCase("UPDATE dms.\"EffectiveSchema\" SET \"ApiSchemaFormatVersion\" = '2.0.0'", "fingerprint")]
    [TestCase("UPDATE dms.\"EffectiveSchema\" SET \"ResourceKeyCount\" = 1", "fingerprint")]
    [TestCase("UPDATE dms.\"EffectiveSchema\" SET \"ResourceKeySeedHash\" = NULL", "fingerprint")]
    [TestCase("UPDATE dms.\"EffectiveSchema\" SET \"ResourceKeySeedHash\" = @WrongDigest", "fingerprint")]
    [TestCase(
        "UPDATE dms.\"SchemaComponent\" SET \"IsExtensionProject\" = @Core WHERE \"ProjectName\" = 'Sample'",
        "SchemaComponent"
    )]
    [TestCase(
        "UPDATE dms.\"SchemaComponent\" SET \"ProjectName\" = 'SAMPLE' WHERE \"ProjectName\" = 'Sample'",
        "SchemaComponent"
    )]
    [TestCase(
        "UPDATE dms.\"SchemaComponent\" SET \"ProjectVersion\" = '6.1.0' WHERE \"ProjectName\" = 'Ed-Fi'",
        "SchemaComponent"
    )]
    [TestCase(
        "UPDATE dms.\"SchemaComponent\" SET \"ProjectEndpointName\" = 'other' WHERE \"ProjectName\" = 'Sample'",
        "SchemaComponent"
    )]
    [TestCase(
        "UPDATE dms.\"SchemaComponent\" SET \"IsExtensionProject\" = NULL WHERE \"ProjectName\" = 'Ed-Fi'",
        "SchemaComponent"
    )]
    [TestCase(
        "UPDATE dms.\"SchemaComponent\" SET \"EffectiveSchemaHash\" = 'other' WHERE \"ProjectName\" = 'Sample'",
        "SchemaComponent"
    )]
    [TestCase("DELETE FROM dms.\"SchemaComponent\" WHERE \"ProjectName\" = 'Sample'", "SchemaComponent")]
    [TestCase(
        "INSERT INTO dms.\"SchemaComponent\" SELECT * FROM dms.\"SchemaComponent\" WHERE \"ProjectName\" = 'Sample'",
        "SchemaComponent"
    )]
    [TestCase(
        "INSERT INTO dms.\"SchemaComponent\" SELECT 'other', 'extra', 'Extra', '1', \"IsExtensionProject\" FROM dms.\"SchemaComponent\" WHERE \"ProjectName\" = 'Sample'",
        "SchemaComponent"
    )]
    public void It_rejects_a_changed_fingerprint_or_component(string change, string reason)
    {
        Connection.Execute(change, new { WrongDigest = new byte[32], Core = false });
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason);
    }
}

[TestFixture]
internal class Given_a_postgresql_dms_primary : DmsIdentityFixture
{
    public Given_a_postgresql_dms_primary()
        : base(DatabaseProvider.Postgresql) { }

    [Test]
    public void It_checks_the_connected_server_version()
    {
        var result = Inspect(Primary);
        if (((NpgsqlConnection)Connection).PostgreSqlVersion.Major < 18)
        {
            result.State.Should().Be(UpgradeState.Blocked);
            result.Detail.Should().Contain("PostgreSQL 18");
        }
        else
        {
            result.State.Should().Be(UpgradeState.Target, result.Detail);
        }
    }

    [TestCase("ALTER TABLE dms.\"DocumentCache\" ALTER COLUMN \"DocumentJson\" DROP NOT NULL")]
    [TestCase(
        "ALTER TABLE dms.\"DocumentCache\" ALTER COLUMN \"DocumentJson\" DROP NOT NULL; ALTER TABLE dms.\"DocumentCache\" ADD CONSTRAINT pending NOT NULL \"DocumentJson\" NOT VALID"
    )]
    [TestCase(
        "CREATE DOMAIN public.cache_json AS jsonb; ALTER TABLE dms.\"DocumentCache\" ALTER COLUMN \"DocumentJson\" TYPE public.cache_json"
    )]
    [TestCase("ALTER TABLE dms.\"DocumentCache\" DROP CONSTRAINT \"CK_DocumentCache_JsonObject\"")]
    [TestCase(
        "ALTER TABLE dms.\"DocumentCache\" DROP CONSTRAINT \"CK_DocumentCache_JsonObject\", ADD CONSTRAINT \"CK_DocumentCache_JsonObject\" CHECK (jsonb_typeof(\"DocumentJson\") = 'array')"
    )]
    [TestCase(
        "ALTER TABLE dms.\"DocumentCache\" DROP CONSTRAINT \"CK_DocumentCache_JsonObject\", ADD CONSTRAINT \"CK_DocumentCache_JsonObject\" CHECK (jsonb_typeof(\"DocumentJson\") = 'object') NOT VALID"
    )]
    public void It_checks_the_physical_cache_even_with_a_matching_hash(string change)
    {
        Connection.Execute(change);
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("cache");
    }

    [TestCase(UpgradeMode.Apply, null)]
    [TestCase(UpgradeMode.DryRun, null)]
    [TestCase(UpgradeMode.Apply, "ds-6.1")]
    [TestCase(UpgradeMode.DryRun, "ds-6.1")]
    [TestCase(UpgradeMode.Apply, "unapproved-schema")]
    public void It_checks_each_selection_without_writing(UpgradeMode mode, string? secondSchema)
    {
        Connection.Execute("CREATE SCHEMA edfi");
        Connection.Execute(
            """
            CREATE TABLE edfi."SchoolYearType" ("SchoolYear" integer, "SchoolYearDescription" varchar(50), "CurrentSchoolYear" boolean);
            INSERT INTO edfi."SchoolYearType" VALUES (2022, 'custom description', false), (2025, 'current', true);
            """
        );
        string[] Snapshot() =>
            new[] { """dms."EffectiveSchema" """, """dms."SchemaComponent" """, """edfi."SchoolYearType" """ }
                .SelectMany(table =>
                    Connection.Query<string>($"SELECT row_to_json(t)::text FROM {table} t ORDER BY 1")
                )
                .ToArray();
        var before = Snapshot();
        using var output = new StringWriter();
        var cms = new DatabaseSelection("cms", DatabaseProvider.Postgresql, "");
        var primaries = new List<DatabaseSelection> { Primary };
        if (secondSchema is not null)
        {
            primaries.Add(new("second", Primary.Provider, Primary.ConnectionString, secondSchema));
        }
        var selection = new UpgradeSelection(cms, primaries);
        var preflight = new SelectionPreflight(
            output,
            db => db == cms ? new(UpgradeState.Target, "verified CMS") : Inspect(db),
            _ => throw new AssertionException("The writer was invoked.")
        );

        var commands = new List<string>();
        using (
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.GetTagItem("db.statement") is string sql)
                    {
                        commands.Add(sql);
                    }
                },
            }
        )
        {
            ActivitySource.AddActivityListener(listener);
            preflight.Run(mode, selection).Should().Be(secondSchema is null ? 0 : 1);
        }
        commands.Should().Contain(sql => sql.Contains("CK_DocumentCache_JsonObject"));
        commands
            .SelectMany(sql =>
                sql.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            )
            .Should()
            .OnlyContain(statement => statement.StartsWith("SELECT", StringComparison.Ordinal));
        output.ToString().Should().Contain("district [Target]");
        if (secondSchema is not null)
        {
            output
                .ToString()
                .Should()
                .Contain("second [Blocked]")
                .And.Contain(secondSchema == "ds-6.1" ? "fingerprint" : "release inventory");
        }
        Snapshot().Should().Equal(before);
    }
}

[TestFixture]
internal class Given_a_non_utf8_postgresql_dms_primary : DmsIdentityFixture
{
    public Given_a_non_utf8_postgresql_dms_primary()
        : base(DatabaseProvider.Postgresql) { }

    protected override string DatabaseOptions =>
        "TEMPLATE template0 ENCODING 'LATIN1' LC_COLLATE 'C' LC_CTYPE 'C'";

    [Test]
    public void It_blocks_even_when_the_schema_has_no_release_delta()
    {
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("UTF8 database encoding");
    }
}
