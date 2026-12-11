// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal sealed class DmsTestDatabase(DatabaseProvider provider) : IDisposable
{
    internal DatabaseSelection Primary { get; private set; } = null!;
    internal DbConnection Connection { get; private set; } = null!;
    private DbConnection? _admin;
    private string _name = null!;
    private const string SchemaSet = "ds-5.2-sample";
    private const string Hash = "503320012a2bca91fc6c2aab1006ecb1ca004a108fd3d8fdefe5280fff9cf4ed";

    // The focused cache tests provision only the 5.2 + Sample identity and cache tables.
    internal static DmsReleaseInventory CacheInventory(MssqlCacheTarget target = MssqlCacheTarget.NativeJson)
    {
        using var stream = File.OpenRead(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "dms-legacy-inventory.json")
        );
        var inventory = DmsReleaseInventory.Read(stream);
        return inventory with { MssqlCacheTarget = target };
    }

    internal void CreateEmpty(string label, string schemaSet, string databaseOptions = "")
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
        _admin.Execute($"CREATE DATABASE {_name} {databaseOptions}");
        Connection = CreateConnection(_name);
        Primary = new(label, provider, Connection.ConnectionString, schemaSet);
        Connection.Open();
    }

    internal void Create(string label, string databaseOptions = "")
    {
        CreateEmpty(label, SchemaSet, databaseOptions);
        bool postgres = provider == DatabaseProvider.Postgresql;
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

    internal void Provision(string build)
    {
        using var references = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReleaseData", "Dms", "references.json"))
        );
        var root = references.RootElement;
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var release = root.GetProperty("builds").GetProperty(build);
        var tool = Path.Combine(fixtures, build, "api-schema-tools.dll");
        VerifyDigest(tool, release.GetProperty("schemaToolsDllSha256"));
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            ArgumentList =
            {
                tool,
                "ddl",
                "provision",
                "-d",
                provider == DatabaseProvider.Postgresql ? "pgsql" : "mssql",
                "-c",
                Primary.ConnectionString,
                "--timeout",
                "900",
            },
        };
        foreach (
            var package in root.GetProperty("schemaSets")
                .GetProperty(Primary.SchemaSet!)
                .GetProperty("packages")
                .EnumerateArray()
        )
        {
            var name = package.GetString()!;
            var schema = Path.Combine(fixtures, name + ".json");
            VerifyDigest(
                schema,
                root.GetProperty("apiSchemaPackages").GetProperty(name).GetProperty("apiSchemaSha256")
            );
            start.ArgumentList.Add("-s");
            start.ArgumentList.Add(schema);
        }
        using var process = Process.Start(start)!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0, "the pinned {0} tool must provision {1}", build, Primary.Label);
    }

    internal long SeedEdFiSchoolYear(int year, string? description = null, bool currentSchoolYear = false)
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        var resourceKeyId = Connection.QuerySingle<short>(
            """
            SELECT "ResourceKeyId" FROM dms."ResourceKey"
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'SchoolYearType'
            """
        );
        string insertDocumentSql = postgres
            ? """
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId")
                VALUES (@DocumentUuid, @ResourceKeyId)
                RETURNING "DocumentId"
                """
            : """
                DECLARE @Inserted TABLE ("DocumentId" bigint NOT NULL);
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId")
                OUTPUT inserted."DocumentId" INTO @Inserted ("DocumentId")
                VALUES (@DocumentUuid, @ResourceKeyId);
                SELECT "DocumentId" FROM @Inserted;
                """;
        long documentId = Connection.QuerySingle<long>(
            insertDocumentSql,
            new { DocumentUuid = Guid.NewGuid(), ResourceKeyId = resourceKeyId }
        );
        Connection.Execute(
            """
            INSERT INTO edfi."SchoolYearType" ("DocumentId", "CurrentSchoolYear", "SchoolYear", "SchoolYearDescription")
            VALUES (@DocumentId, @CurrentSchoolYear, @SchoolYear, @SchoolYearDescription)
            """,
            new
            {
                DocumentId = documentId,
                CurrentSchoolYear = currentSchoolYear,
                SchoolYear = year,
                SchoolYearDescription = description ?? DmsSchoolYears.FormatDescription(year),
            }
        );
        return documentId;
    }

    internal long SeedHomographSchoolYear(string schoolYear)
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        var resourceKeyId = Connection.QuerySingle<short>(
            """
            SELECT "ResourceKeyId" FROM dms."ResourceKey"
            WHERE "ProjectName" = 'Homograph' AND "ResourceName" = 'SchoolYearType'
            """
        );
        string insertDocumentSql = postgres
            ? """
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId")
                VALUES (@DocumentUuid, @ResourceKeyId)
                RETURNING "DocumentId"
                """
            : """
                DECLARE @Inserted TABLE ("DocumentId" bigint NOT NULL);
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId")
                OUTPUT inserted."DocumentId" INTO @Inserted ("DocumentId")
                VALUES (@DocumentUuid, @ResourceKeyId);
                SELECT "DocumentId" FROM @Inserted;
                """;
        long documentId = Connection.QuerySingle<long>(
            insertDocumentSql,
            new { DocumentUuid = Guid.NewGuid(), ResourceKeyId = resourceKeyId }
        );
        Connection.Execute(
            """
            INSERT INTO homograph."SchoolYearType" ("DocumentId", "SchoolYear")
            VALUES (@DocumentId, @SchoolYear)
            """,
            new { DocumentId = documentId, SchoolYear = schoolYear }
        );
        return documentId;
    }

    internal void SeedRequiredSchoolYears()
    {
        var range = DmsReleaseInventory.Load().SchoolYears!;
        for (int year = range.Start; year <= range.End; year++)
        {
            SeedEdFiSchoolYear(year);
        }
    }

    private static void VerifyDigest(string path, JsonElement expected)
    {
        using var file = File.OpenRead(path);
        Convert
            .ToHexStringLower(SHA256.HashData(file))
            .Should()
            .Be(expected.GetString(), "the release inventory pins {0}", Path.GetFileName(path));
    }

    public void Dispose()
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
