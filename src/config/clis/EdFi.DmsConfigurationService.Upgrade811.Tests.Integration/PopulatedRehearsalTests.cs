// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using EdFi.DmsConfigurationService.Backend.Deploy;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_populated_rehearsal_and_its_fresh_target
{
    internal sealed record PhysicalDatabaseIdentity(
        string ServerIdentity,
        string DatabaseName,
        string DatabaseId,
        string InstanceMarker
    );

    [Test]
    [Explicit("Run during release qualification with two independently provisioned database pairs.")]
    public void It_matches_the_fresh_target_catalogs()
    {
        var fresh = LoadPair("UPGRADE811_FRESH_SETTINGS");
        var migrated = LoadPair("UPGRADE811_MIGRATED_SETTINGS");
        Assert.That(ValidatePairs(fresh, migrated, compareCatalogs: true), Is.Empty);
    }

    internal static List<string> ValidatePairs(
        UpgradeSelection fresh,
        UpgradeSelection migrated,
        bool compareCatalogs
    )
    {
        var failures = new List<string>();
        if (migrated.Cms.Provider != fresh.Cms.Provider)
        {
            failures.Add("Fresh and migrated CMS providers must match.");
            return failures;
        }
        var freshPrimary = fresh.Primaries.Single();
        var migratedPrimary = migrated.Primaries.Single();
        if (migratedPrimary.Provider != freshPrimary.Provider)
        {
            failures.Add("Fresh and migrated primary providers must match.");
            return failures;
        }

        using var freshCms = Connect(fresh.Cms);
        using var migratedCms = Connect(migrated.Cms);
        using var freshPrimaryConnection = Connect(freshPrimary);
        using var migratedPrimaryConnection = Connect(migratedPrimary);

        // Verify distinct physical databases directly so the fresh reference CMS can hold
        // the datastore registration needed to seed DMS-1633 school years over the API.
        var freshCmsIdentity = ReadDatabaseIdentity(freshCms, fresh.Cms.Provider);
        var migratedCmsIdentity = ReadDatabaseIdentity(migratedCms, migrated.Cms.Provider);
        if (migratedCmsIdentity == freshCmsIdentity)
        {
            failures.Add("Fresh and migrated CMS connections resolved to the same physical database.");
        }

        var freshPrimaryIdentity = ReadDatabaseIdentity(freshPrimaryConnection, freshPrimary.Provider);
        var migratedPrimaryIdentity = ReadDatabaseIdentity(
            migratedPrimaryConnection,
            migratedPrimary.Provider
        );
        if (migratedPrimaryIdentity == freshPrimaryIdentity)
        {
            failures.Add("Fresh and migrated primary connections resolved to the same physical database.");
        }

        var distinctIdentities = new[]
        {
            freshCmsIdentity,
            migratedCmsIdentity,
            freshPrimaryIdentity,
            migratedPrimaryIdentity,
        }
            .Distinct()
            .Count();
        if (distinctIdentities != 4)
        {
            failures.Add("CMS and primary connections must resolve to four distinct physical databases.");
        }

        var freshFingerprint = TryReadPrimaryFingerprint(freshPrimaryConnection, "fresh", failures);
        var migratedFingerprint = TryReadPrimaryFingerprint(migratedPrimaryConnection, "migrated", failures);
        if (
            freshFingerprint is not null
            && migratedFingerprint is not null
            && migratedFingerprint == freshFingerprint
        )
        {
            failures.Add("Fresh and migrated primaries share the same dms.DataStoreIdentity fingerprint.");
        }

        foreach (
            var (cms, provider, label) in new[]
            {
                (freshCms, fresh.Cms.Provider, "fresh CMS"),
                (migratedCms, migrated.Cms.Provider, "migrated CMS"),
            }
        )
        {
            var result = CmsJournal.Inspect(cms, provider);
            if (result.State != UpgradeState.Target)
            {
                failures.Add($"{label}: {result.Detail}");
            }
        }

        if (
            !migratedCms.ExecuteScalar<bool>(
                """SELECT CASE WHEN EXISTS (SELECT 1 FROM dmscs."DataStore") THEN 1 ELSE 0 END"""
            )
        )
        {
            failures.Add("Migrated CMS must retain its datastore registration.");
        }

        if (
            freshPrimaryConnection.ExecuteScalar<bool>(
                """SELECT CASE WHEN EXISTS (SELECT 1 FROM dms."DocumentCache") THEN 1 ELSE 0 END"""
            )
        )
        {
            failures.Add("Fresh reference primary must keep an empty DocumentCache.");
        }

        if (
            !migratedPrimaryConnection.ExecuteScalar<bool>(
                """SELECT CASE WHEN EXISTS (SELECT 1 FROM dms."DocumentCache") THEN 1 ELSE 0 END"""
            )
        )
        {
            failures.Add("Migrated primary must retain populated DocumentCache rows.");
        }

        if (compareCatalogs && failures.Count == 0)
        {
            failures.AddRange(DmsTargetComparison.Compare(freshPrimary, migratedPrimary));
        }

        return failures;
    }

    internal static PhysicalDatabaseIdentity ReadDatabaseIdentity(
        DbConnection connection,
        DatabaseProvider provider
    )
    {
        const string PostgresqlQuery = """
            SELECT COALESCE(pg_catalog.inet_server_addr()::text, '')
                   || ':' || COALESCE(pg_catalog.inet_server_port()::text, '') AS ServerIdentity,
                   pg_catalog.current_database()::text AS DatabaseName,
                   d.oid::text AS DatabaseId,
                   pg_catalog.pg_postmaster_start_time()::text AS InstanceMarker
            FROM pg_catalog.pg_database d
            WHERE d.datname = pg_catalog.current_database()
            """;

        const string MssqlQuery = """
            SELECT COALESCE(CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)), N'') AS ServerIdentity,
                   CAST(DB_NAME() AS nvarchar(256)) AS DatabaseName,
                   CAST(DB_ID() AS nvarchar(32)) AS DatabaseId,
                   CAST(d.service_broker_guid AS nvarchar(64)) AS InstanceMarker
            FROM sys.databases d
            WHERE d.database_id = DB_ID()
            """;

        return connection.QuerySingle<PhysicalDatabaseIdentity>(
            provider == DatabaseProvider.Postgresql ? PostgresqlQuery : MssqlQuery
        );
    }

    private static Guid? TryReadPrimaryFingerprint(
        DbConnection connection,
        string label,
        List<string> failures
    )
    {
        var identities = connection
            .Query<Guid>("""SELECT "SourceIdentity" FROM dms."DataStoreIdentity" """)
            .ToList();
        if (identities.Count != 1)
        {
            failures.Add($"{label} primary dms.DataStoreIdentity must contain a single row.");
            return null;
        }
        if (identities[0] == Guid.Empty)
        {
            failures.Add($"{label} primary dms.DataStoreIdentity.SourceIdentity must be non-empty.");
            return null;
        }
        return identities[0];
    }

    private static UpgradeSelection LoadPair(string variable)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        Assert.That(path, Is.Not.Null.And.Not.Empty, $"Set {variable} to the pair's upgrade settings file.");
        var selection = UpgradeSelection.Load(path!);
        Assert.That(selection.Primaries, Has.Count.EqualTo(1));
        return selection;
    }

    private static DbConnection Connect(DatabaseSelection database)
    {
        DbConnection connection =
            database.Provider == DatabaseProvider.Postgresql
                ? new NpgsqlConnection(database.ConnectionString)
                : new SqlConnection(database.ConnectionString);
        connection.Open();
        return connection;
    }
}

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
[Category("PopulatedRehearsal")]
[NonParallelizable]
internal class Given_populated_rehearsal_distinct_database_checks(DatabaseProvider provider)
{
    [Test]
    public void It_allows_a_registered_fresh_reference_cms_when_physical_databases_and_fingerprints_are_distinct()
    {
        using var freshCms = CreateTargetCms(withRegistration: true);
        using var migratedCms = CreateTargetCms(withRegistration: true);
        using var freshPrimary = CreatePrimary(Guid.NewGuid(), populatedCache: false);
        using var migratedPrimary = CreatePrimary(Guid.NewGuid(), populatedCache: true);

        var fresh = new UpgradeSelection(freshCms.Selection, [freshPrimary.Primary]);
        var migrated = new UpgradeSelection(migratedCms.Selection, [migratedPrimary.Primary]);

        Given_a_populated_rehearsal_and_its_fresh_target
            .ValidatePairs(fresh, migrated, compareCatalogs: false)
            .Should()
            .BeEmpty();
    }

    [Test]
    public void It_rejects_comparing_the_same_physical_cms_or_primary_or_matching_fingerprints()
    {
        var sharedFingerprint = Guid.NewGuid();
        using var freshCms = CreateTargetCms(withRegistration: true);
        using var migratedCms = CreateTargetCms(withRegistration: true);
        using var freshPrimary = CreatePrimary(sharedFingerprint, populatedCache: false);
        using var migratedPrimary = CreatePrimary(Guid.NewGuid(), populatedCache: true);

        Given_a_populated_rehearsal_and_its_fresh_target
            .ValidatePairs(
                new UpgradeSelection(freshCms.Selection, [freshPrimary.Primary]),
                new UpgradeSelection(freshCms.Selection, [migratedPrimary.Primary]),
                compareCatalogs: false
            )
            .Should()
            .Contain(message => message.Contains("same physical database"));

        Given_a_populated_rehearsal_and_its_fresh_target
            .ValidatePairs(
                new UpgradeSelection(freshCms.Selection, [migratedPrimary.Primary]),
                new UpgradeSelection(migratedCms.Selection, [migratedPrimary.Primary]),
                compareCatalogs: false
            )
            .Should()
            .Contain(message => message.Contains("same physical database"));

        using var duplicateFingerprintPrimary = CreatePrimary(sharedFingerprint, populatedCache: true);
        Given_a_populated_rehearsal_and_its_fresh_target
            .ValidatePairs(
                new UpgradeSelection(freshCms.Selection, [freshPrimary.Primary]),
                new UpgradeSelection(migratedCms.Selection, [duplicateFingerprintPrimary.Primary]),
                compareCatalogs: false
            )
            .Should()
            .Contain(message => message.Contains("DataStoreIdentity"));
    }

    private CmsTestDatabase CreateTargetCms(bool withRegistration)
    {
        var db = new CmsTestDatabase(provider);
        db.Create();
        CmsUpgrade.Deploy(db.Selection).Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();
        if (withRegistration)
        {
            db.Connection.Execute(
                """
                INSERT INTO dmscs."DataStore" ("DataStoreType", "Name", "Provider", "ConnectionString")
                VALUES ('Development', 'Reference primary', @Provider, NULL)
                """,
                new { Provider = provider == DatabaseProvider.Postgresql ? "postgresql" : "sqlserver" }
            );
        }
        return db;
    }

    private DmsTestDatabase CreatePrimary(Guid sourceIdentity, bool populatedCache)
    {
        var db = new DmsTestDatabase(provider);
        db.Create(populatedCache ? "migrated" : "fresh");
        bool postgres = provider == DatabaseProvider.Postgresql;
        db.Connection.Execute(
            $"""
            CREATE TABLE dms."DataStoreIdentity" (
                "DataStoreIdentitySingletonId" smallint NOT NULL,
                "SourceIdentity" {(postgres ? "uuid" : "uniqueidentifier")} NOT NULL
            );
            INSERT INTO dms."DataStoreIdentity" ("DataStoreIdentitySingletonId", "SourceIdentity")
            VALUES (1, @SourceIdentity);
            """,
            new { SourceIdentity = sourceIdentity }
        );
        if (!postgres)
        {
            db.Connection.Execute(
                """CREATE TABLE dms."DocumentCache" ("DocumentJson" nvarchar(max) NOT NULL);"""
            );
        }
        if (populatedCache)
        {
            db.Connection.Execute(
                postgres
                    ? """INSERT INTO dms."DocumentCache" ("DocumentJson") VALUES ('{}'::jsonb);"""
                    : """INSERT INTO dms."DocumentCache" ("DocumentJson") VALUES (N'{}');"""
            );
        }
        return db;
    }
}
