// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_populated_rehearsal_and_its_fresh_target
{
    [Test]
    [Explicit("Run during release qualification with two independently provisioned database pairs.")]
    public void It_matches_the_fresh_target_catalogs()
    {
        var fresh = LoadPair("UPGRADE811_FRESH_SETTINGS");
        var migrated = LoadPair("UPGRADE811_MIGRATED_SETTINGS");
        Assert.That(migrated.Cms.Provider, Is.EqualTo(fresh.Cms.Provider));
        var freshPrimary = fresh.Primaries.Single();
        var migratedPrimary = migrated.Primaries.Single();

        // The fresh pair is empty and the rehearsal pair was seeded through the API.
        // Checking these counts also catches accidentally comparing a database with itself.
        foreach (var (pair, populated) in new[] { (fresh, false), (migrated, true) })
        {
            using var cms = Connect(pair.Cms);
            Assert.That(
                cms.ExecuteScalar<bool>(
                    """SELECT CASE WHEN EXISTS (SELECT 1 FROM dmscs."DataStore") THEN 1 ELSE 0 END"""
                ),
                Is.EqualTo(populated)
            );
            var result = CmsJournal.Inspect(cms, pair.Cms.Provider);
            Assert.That(result.State, Is.EqualTo(UpgradeState.Target), result.Detail);
            using var primary = Connect(pair.Primaries.Single());
            Assert.That(
                primary.ExecuteScalar<bool>(
                    """SELECT CASE WHEN EXISTS (SELECT 1 FROM dms."DocumentCache") THEN 1 ELSE 0 END"""
                ),
                Is.EqualTo(populated)
            );
        }
        Assert.That(DmsTargetComparison.Compare(freshPrimary, migratedPrimary), Is.Empty);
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
