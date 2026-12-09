// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json;
using Dapper;
using EdFi.DataManagementService.SchemaTools.Introspection;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal static class DmsTargetComparison
{
    // Include constraint-backed indexes. The manifest omits their physical index properties.
    private const string PostgresDetails = """
        SELECT 'index' AS kind, n.nspname AS namespace, t.relname AS relation, i.relname AS name,
               string_agg(CASE WHEN k.attnum = 0 THEN pg_get_indexdef(x.indexrelid, k.pos::int, false)
                               ELSE quote_ident(a.attname) END
                          || CASE WHEN pg_index_column_has_property(x.indexrelid, k.pos::int, 'desc')
                                  THEN ' DESC' ELSE '' END, ', ' ORDER BY k.pos)
                   FILTER (WHERE k.pos <= x.indnkeyatts) AS keys,
               string_agg(quote_ident(a.attname), ', ' ORDER BY a.attname COLLATE "C")
                   FILTER (WHERE k.pos > x.indnkeyatts) AS includes,
               CASE WHEN x.indisvalid AND x.indisready THEN 'valid and ready'
                    ELSE format('valid=%s ready=%s', x.indisvalid, x.indisready) END AS state
        FROM pg_index x
        JOIN pg_class i ON i.oid = x.indexrelid
        JOIN pg_class t ON t.oid = x.indrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        CROSS JOIN LATERAL unnest(x.indkey) WITH ORDINALITY AS k(attnum, pos)
        LEFT JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
        WHERE n.nspname = ANY(@schemas)
        GROUP BY n.nspname, t.relname, i.relname, x.indisvalid, x.indisready
        UNION ALL
        SELECT 'trigger', n.nspname, t.relname, g.tgname, NULL, NULL, g.tgenabled::text
        FROM pg_trigger g
        JOIN pg_class t ON t.oid = g.tgrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        WHERE n.nspname = ANY(@schemas) AND NOT g.tgisinternal
        """;

    private const string MssqlDetails = """
        SELECT 'index' AS kind, s.name AS namespace, t.name AS relation, i.name AS name, k.keys, inc.includes,
               CASE WHEN i.is_disabled = 1 THEN 'disabled' ELSE 'enabled' END AS state
        FROM sys.indexes i
        JOIN sys.tables t ON t.object_id = i.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        OUTER APPLY (
            SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)) + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END, ', ')
                   WITHIN GROUP (ORDER BY ic.key_ordinal) AS keys
            FROM sys.index_columns ic
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
        ) k
        OUTER APPLY (
            SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)), ', ')
                   WITHIN GROUP (ORDER BY c.name COLLATE Latin1_General_100_BIN2) AS includes
            FROM sys.index_columns ic
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
        ) inc
        WHERE s.name IN @schemas AND i.type > 0 AND i.name IS NOT NULL
        UNION ALL
        SELECT 'trigger', s.name, t.name, g.name, NULL, NULL,
               CASE WHEN g.is_disabled = 1 THEN 'disabled' ELSE 'enabled' END
        FROM sys.triggers g
        JOIN sys.tables t ON t.object_id = g.parent_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        WHERE s.name IN @schemas AND g.parent_class = 1
        """;

    private sealed record CatalogDetail(
        string Kind,
        string Namespace,
        string Relation,
        string Name,
        string? Keys,
        string? Includes,
        string State
    )
    {
        internal (string, string, string, string) Id => (Kind, Namespace, Relation, Name);
        internal string DisplayName => $"{Kind} {Namespace}.{Relation}.{Name}";
    }

    internal static List<string> Compare(
        DatabaseSelection referenceDatabase,
        DatabaseSelection migratedDatabase
    )
    {
        if (
            referenceDatabase.Provider != migratedDatabase.Provider
            || referenceDatabase.SchemaSet != migratedDatabase.SchemaSet
        )
        {
            throw new ArgumentException(
                "Select the same provider and schema set for the reference and migrated primary."
            );
        }
        bool postgres = referenceDatabase.Provider == DatabaseProvider.Postgresql;
        DbConnection Open(DatabaseSelection database)
        {
            DbConnection connection = postgres
                ? new NpgsqlConnection(database.ConnectionString)
                : new SqlConnection(database.ConnectionString);
            connection.Open();
            return connection;
        }
        using var fresh = Open(referenceDatabase);
        using var migrated = Open(migratedDatabase);
        var differences = new List<string>();
        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        foreach (
            var (connection, database) in new[] { (fresh, referenceDatabase), (migrated, migratedDatabase) }
        )
        {
            var inspection = identity.InspectPrimary(connection, database).Result;
            if (inspection.State != UpgradeState.Target)
            {
                differences.Add($"{database.Label}: {inspection.Detail}");
            }
        }
        if (differences.Count != 0)
        {
            return differences;
        }

        var schemas = fresh
            .Query<string>(
                postgres
                    ? """
                    SELECT nspname FROM pg_namespace
                    WHERE nspname NOT IN ('information_schema', 'public') AND left(nspname, 3) <> 'pg_'
                    """
                    : """
                    SELECT name FROM sys.schemas
                    WHERE name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') AND name NOT LIKE 'db[_]%'
                    """
            )
            .ToArray();
        ComparePhysicalDetails(
            postgres ? PostgresDetails : MssqlDetails,
            schemas,
            fresh,
            migrated,
            differences
        );
        CompareManifests(
            postgres ? new PgsqlSchemaIntrospector() : new MssqlSchemaIntrospector(),
            schemas,
            referenceDatabase,
            migratedDatabase,
            differences
        );
        return differences;
    }

    private static void ComparePhysicalDetails(
        string sql,
        string[] schemas,
        DbConnection fresh,
        DbConnection migrated,
        List<string> differences
    )
    {
        var actual = migrated.Query<CatalogDetail>(sql, new { schemas }).ToDictionary(d => d.Id);
        foreach (var expected in fresh.Query<CatalogDetail>(sql, new { schemas }))
        {
            if (expected.Kind == "index" && fresh is NpgsqlConnection && expected.State != "valid and ready")
            {
                differences.Add($"Fresh {expected.DisplayName} is unusable: {expected.State}");
            }
            if (!actual.TryGetValue(expected.Id, out var observed))
            {
                differences.Add($"Missing {expected.DisplayName}");
                continue;
            }

            void CompareDetail(string property, string? required, string? found)
            {
                if (required != found)
                {
                    differences.Add(
                        $"{expected.DisplayName} {property}: expected {required ?? "(none)"}, found {found ?? "(none)"}"
                    );
                }
            }

            CompareDetail("keys", expected.Keys, observed.Keys);
            CompareDetail("included columns", expected.Includes, observed.Includes);
            CompareDetail("state", expected.State, observed.State);
        }
    }

    private static void CompareManifests(
        ISchemaIntrospector introspector,
        string[] schemas,
        DatabaseSelection referenceDatabase,
        DatabaseSelection migratedDatabase,
        List<string> differences
    )
    {
        JsonDocument ReadManifest(string connectionString) =>
            JsonDocument.Parse(
                ProvisionedSchemaManifestEmitter.Emit(introspector.Introspect(connectionString, schemas))
            );

        using var reference = ReadManifest(referenceDatabase.ConnectionString);
        using var upgraded = ReadManifest(migratedDatabase.ConnectionString);
        foreach (var section in reference.RootElement.EnumerateObject())
        {
            if (!upgraded.RootElement.TryGetProperty(section.Name, out var found))
            {
                differences.Add($"Missing manifest section {section.Name}");
                continue;
            }
            if (JsonElement.DeepEquals(section.Value, found))
            {
                continue;
            }
            if (section.Value.ValueKind != JsonValueKind.Array)
            {
                // Includes the complete logical fingerprint, components and resource-key seed.
                differences.Add($"SchemaTools manifest differs in {section.Name}");
                continue;
            }

            // Compare each shipped entry, allowing additional operator objects.
            var rows = found
                .EnumerateArray()
                .Select(row => row.GetRawText())
                .ToHashSet(StringComparer.Ordinal);
            foreach (var row in section.Value.EnumerateArray())
            {
                if (!rows.Contains(row.GetRawText()))
                {
                    var name = row.EnumerateObject()
                        .Where(p => p.Name.EndsWith("_name", StringComparison.Ordinal))
                        .Select(p => p.Value.GetString());
                    differences.Add($"SchemaTools {section.Name} differ for {string.Join(".", name)}");
                }
            }
        }
    }
}
