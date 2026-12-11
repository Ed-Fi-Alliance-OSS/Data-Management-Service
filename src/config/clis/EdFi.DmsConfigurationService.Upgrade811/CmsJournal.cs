// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json;
using Dapper;
using MssqlDeploy = EdFi.DmsConfigurationService.Backend.Mssql.Deploy.DatabaseDeploy;
using PostgresqlDeploy = EdFi.DmsConfigurationService.Backend.Postgresql.Deploy.DatabaseDeploy;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class CmsJournal
{
    internal const string NameKey = "0039_Add_DataStore_NameComparisonKey.sql";
    internal const string ProjectionClaim = "0039_Add_EducationOrganizationProjection_Claim.sql";
    internal const string Uniqueness = "0040_Replace_DataStore_Name_Uniqueness.sql";
    internal const string Manage = "0041_Create_DataStoreManage_Table.sql";
    internal const string Snapshots = "0042_Create_EducationOrganizationSnapshot_Tables.sql";

    private readonly string _prefix;
    private readonly HashSet<string> _applied;

    private CmsJournal(DatabaseProvider provider, HashSet<string> applied)
    {
        _prefix = $"EdFi.DmsConfigurationService.Backend.{provider}.Deploy.Scripts.";
        _applied = applied;
    }

    internal bool IsPending(string script) => !_applied.Contains(_prefix + script);

    internal static string[] DeployableResourceNames(DatabaseProvider provider) =>
        provider == DatabaseProvider.Postgresql
            ? typeof(PostgresqlDeploy).Assembly.GetManifestResourceNames()
            : typeof(MssqlDeploy)
                .Assembly.GetManifestResourceNames()
                .Where(name =>
                    name.Contains(".Deploy.Scripts.", StringComparison.Ordinal)
                    && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                )
                .ToArray();

    internal static DatabaseInspection Inspect(DbConnection connection, DatabaseProvider provider)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "ReleaseData", "Cms");
        using var inventory = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(directory, "inventory.json"))
        );
        var reference = inventory.RootElement.GetProperty("providers").GetProperty(provider.ToString());
        var baseline = reference
            .GetProperty("baselineScripts")
            .EnumerateObject()
            .Select(p => p.Name)
            .ToArray();
        var additions = reference
            .GetProperty("additionalScripts")
            .EnumerateObject()
            .Select(p => p.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var allowed = baseline.Concat(additions).ToHashSet(StringComparer.Ordinal);
        if (!allowed.SetEquals(DeployableResourceNames(provider)))
        {
            return new(UpgradeState.Blocked, "The CMS deployer's resources differ from the pinned release.");
        }

        var postgres = provider == DatabaseProvider.Postgresql;
        var rows = connection
            .Query<string>(
                postgres
                    ? """SELECT scriptname FROM public."dmscs_SchemaVersions" """
                    : "SELECT ScriptName FROM dbo.dmscs_SchemaVersions"
            )
            .AsList();
        var applied = rows.ToHashSet(StringComparer.Ordinal);
        if (!applied.IsSubsetOf(allowed) || rows.Count != applied.Count)
        {
            return new(UpgradeState.Blocked, "The CMS journal contains an unknown or duplicate resource.");
        }
        if (!applied.IsSupersetOf(baseline))
        {
            return new(UpgradeState.Blocked, "The CMS journal is missing an 8.1.0 baseline resource.");
        }

        var journal = new CmsJournal(provider, applied);
        var pending = additions.Where(name => !applied.Contains(name)).ToArray();
        // A restored journal row can have a later Id. Use membership in deployment order.
        // The name-key deployer also demonstrates replay after only the other 0039 was journaled.
        var committed = additions.Where(applied.Contains).ToArray();
        if (
            !committed.SequenceEqual(additions.Take(committed.Length))
            && !committed.SequenceEqual([journal._prefix + ProjectionClaim])
        )
        {
            return new(
                UpgradeState.Blocked,
                "The CMS journal has an unsupported gap among the 8.1.1 scripts."
            );
        }

        using var catalog = JsonDocument.Parse(
            File.ReadAllBytes(
                Path.Combine(directory, postgres ? "postgresql-catalog.json" : "mssql-catalog.json")
            )
        );
        var blocker = postgres
            ? PostgresqlCmsNameKey.Inspect(connection, journal, catalog.RootElement)
                ?? PostgresqlCmsObjects.Inspect(connection, journal, catalog.RootElement)
            : MssqlCmsNameKey.Inspect(connection, journal, catalog.RootElement)
                ?? MssqlCmsObjects.Inspect(connection, journal, catalog.RootElement);
        blocker ??= CmsCollisions.Inspect(connection, provider, journal);
        if (blocker is not null)
        {
            return new(UpgradeState.Blocked, blocker);
        }

        if (pending.Length == 0)
        {
            return new(
                UpgradeState.Target,
                "The CMS journal, DataStore name key, managed table and snapshot tables match the target."
            );
        }

        // DbUp supplies ScriptName and Applied. SQL Server grants INSERT at table scope
        // and generates the IDENTITY value, while PostgreSQL uses a serial default.
        var canInsert = connection.ExecuteScalar<bool>(
            postgres
                ? """
                SELECT pg_catalog.has_column_privilege('public."dmscs_SchemaVersions"', 'scriptname', 'INSERT')
                   AND pg_catalog.has_column_privilege('public."dmscs_SchemaVersions"', 'applied', 'INSERT')
                """
                : "SELECT HAS_PERMS_BY_NAME(N'dbo.dmscs_SchemaVersions', 'OBJECT', 'INSERT')"
        );
        if (!canInsert)
        {
            return new(
                UpgradeState.Blocked,
                postgres
                    ? """The CMS journal requires INSERT on the scriptname and applied columns of public."dmscs_SchemaVersions"."""
                    : "The CMS journal requires INSERT on dbo.dmscs_SchemaVersions."
            );
        }
        if (
            postgres
            && !connection.ExecuteScalar<bool>(
                """
                SELECT pg_catalog.has_sequence_privilege(
                    pg_catalog.pg_get_serial_sequence('public."dmscs_SchemaVersions"', 'schemaversionsid'),
                    'USAGE, UPDATE')
                """
            )
        )
        {
            return new(
                UpgradeState.Blocked,
                "The CMS journal sequence requires USAGE or UPDATE to generate dmscs_SchemaVersions.schemaversionsid."
            );
        }
        // Even on replay, 0041 creates a table to verify the existing DataStoreManage definition.
        if (journal.IsPending(Manage))
        {
            var missingPrivilege = connection.ExecuteScalar<string?>(
                postgres
                    ? """
                    SELECT 'CREATE on schema dmscs'
                    WHERE pg_catalog.has_schema_privilege('dmscs', 'CREATE') IS NOT TRUE
                    """
                    : """
                    SELECT CASE
                        WHEN ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), 0) <> 1
                            THEN 'CREATE TABLE on the selected database'
                        WHEN ISNULL(HAS_PERMS_BY_NAME(N'dmscs', 'SCHEMA', 'ALTER'), 0) <> 1
                            THEN 'ALTER on schema dmscs'
                    END
                    """
            );
            if (missingPrivilege is not null)
            {
                return new(UpgradeState.Blocked, $"The pending CMS script 0041 requires {missingPrivilege}.");
            }
        }
        return new(
            UpgradeState.Pending,
            $"Pending CMS scripts: {string.Join(", ", pending.Select(n => n[journal._prefix.Length..]))}."
        );
    }

    internal string? CheckNameKeyBoundary(bool keyExists, bool canonicalUniqueness)
    {
        if (!keyExists && (!IsPending(NameKey) || !IsPending(ProjectionClaim)))
        {
            return "The 0039 CMS journal boundary requires the DataStore NameComparisonKey column.";
        }
        if (canonicalUniqueness && (IsPending(NameKey) || IsPending(ProjectionClaim)))
        {
            return "The canonical DataStore uniqueness constraint precedes a required 0039 journal entry.";
        }
        if (!canonicalUniqueness && !IsPending(Uniqueness))
        {
            return "The journaled 0040 script requires the canonical DataStore uniqueness constraint.";
        }
        return null;
    }

    internal string? CheckObjectBoundary(bool manage, bool reserved, bool target, bool snapshot)
    {
        if (IsPending(Manage) && reserved)
        {
            return "The pending 0041 script requires the reserved dmscs.DataStoreManage_0041_Expected name to be free.";
        }

        if (manage && IsPending(Uniqueness))
        {
            return "DataStoreManage exists before the required 0040 journal entry.";
        }
        if (!manage && !IsPending(Manage))
        {
            return "The journaled 0041 script requires DataStoreManage.";
        }

        if (target != snapshot)
        {
            return "The 0042 snapshot tables must both exist or both be absent.";
        }
        if (target && IsPending(Manage))
        {
            return "The snapshot tables exist before the required 0041 journal entry.";
        }
        if (!target && !IsPending(Snapshots))
        {
            return "The journaled 0042 script requires both snapshot tables.";
        }

        return null;
    }

    internal static JsonElement NameKeyColumn(JsonElement catalog) =>
        catalog
            .GetProperty("targetTables")
            .GetProperty("DataStore")
            .GetProperty("columns")
            .EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "NameComparisonKey");
}
