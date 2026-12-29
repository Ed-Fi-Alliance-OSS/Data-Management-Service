// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Performance.Harness.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

/// <summary>
/// A tracked-change index as key columns, included columns and name. The overlay's statements and a
/// database's catalog both reduce to this, so a deployed index can be held to its pin.
/// </summary>
internal sealed partial record PerfTrackedIndexDefinition(
    string Table,
    string Name,
    string KeyColumns,
    string IncludedColumns
)
{
    /// <summary>
    /// The index DMS ships on the shared descriptor history. It belongs to every variant.
    /// </summary>
    public static PerfTrackedIndexDefinition SharedDescriptor { get; } =
        new("Descriptor", "IX_Descriptor_ResourceKeyId_ChangeVersion", "ResourceKeyId,ChangeVersion", "");

    // Each query excludes the primary keys and marks anything but a plain, usable, ascending index, so
    // such an index matches no pinned definition.
    private const string PostgresqlCatalogSql = """
        SELECT t.relname, i.relname,
            string_agg(a.attname, ',' ORDER BY k.ordinality) FILTER (WHERE k.ordinality <= x.indnkeyatts),
            COALESCE(string_agg(a.attname, ',' ORDER BY k.ordinality) FILTER (WHERE k.ordinality > x.indnkeyatts), ''),
            am.amname = 'btree' AND x.indisvalid AND x.indisready AND NOT x.indisunique
                AND x.indpred IS NULL AND x.indexprs IS NULL AND NOT (0 <> ANY (x.indoption::smallint[]))
        FROM pg_index x
        JOIN pg_class i ON i.oid = x.indexrelid
        JOIN pg_class t ON t.oid = x.indrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        JOIN pg_am am ON am.oid = i.relam
        CROSS JOIN LATERAL unnest(x.indkey::smallint[]) WITH ORDINALITY AS k(attnum, ordinality)
        LEFT JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
        WHERE n.nspname = 'tracked_changes_edfi' AND NOT x.indisprimary
        GROUP BY t.relname, i.relname, am.amname, x.indisvalid, x.indisready, x.indisunique,
            x.indpred, x.indexprs, x.indoption
        ORDER BY t.relname, i.relname;
        """;

    private const string MssqlCatalogSql = """
        SELECT t.name, i.name,
            STRING_AGG(CASE WHEN ic.is_included_column = 0 THEN CAST(c.name AS nvarchar(max)) END, ',')
                WITHIN GROUP (ORDER BY ic.key_ordinal),
            COALESCE(STRING_AGG(CASE WHEN ic.is_included_column = 1 THEN CAST(c.name AS nvarchar(max)) END, ',')
                WITHIN GROUP (ORDER BY ic.key_ordinal), ''),
            CAST(CASE WHEN i.type = 2 AND i.is_disabled = 0 AND i.is_unique = 0 AND i.has_filter = 0
                AND MAX(CAST(ic.is_descending_key AS int)) = 0 THEN 1 ELSE 0 END AS bit)
        FROM sys.indexes i
        JOIN sys.tables t ON t.object_id = i.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE s.name = 'tracked_changes_edfi' AND i.is_primary_key = 0
        GROUP BY t.name, i.name, i.type, i.is_disabled, i.is_unique, i.has_filter
        ORDER BY t.name, i.name;
        """;

    public static IReadOnlyList<PerfTrackedIndexDefinition> FromOverlay(PerfProvider provider) =>
        [
            .. PerfTrackedChangeIndexInputs
                .ReadPrimaryAssociationOverlay(provider)
                .Select(statement =>
                {
                    Match match = CreateIndex().Match(statement);
                    return match.Success
                        ? new PerfTrackedIndexDefinition(
                            match.Groups["table"].Value,
                            match.Groups["name"].Value,
                            match.Groups["key"].Value,
                            match.Groups["included"].Value
                        )
                        : throw new InvalidOperationException($"Not a covering index statement: {statement}");
                }),
        ];

    /// <summary>
    /// Every secondary index on the tracked-change tables of the connected database.
    /// </summary>
    public static async Task<IReadOnlyList<PerfTrackedIndexDefinition>> ReadDeployedAsync(
        DbConnection connection,
        PerfProvider provider
    )
    {
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = provider == PerfProvider.Postgresql ? PostgresqlCatalogSql : MssqlCatalogSql;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        List<PerfTrackedIndexDefinition> definitions = [];
        while (await reader.ReadAsync())
        {
            string name = reader.GetString(1);
            definitions.Add(
                new PerfTrackedIndexDefinition(
                    reader.GetString(0),
                    reader.GetBoolean(4) ? name : $"{name} (not a plain usable index)",
                    reader.GetString(2),
                    reader.GetString(3)
                )
            );
        }

        return definitions;
    }

    [GeneratedRegex(
        """CREATE INDEX (IF NOT EXISTS )?["\[](?<name>\w+)["\]] ON ["\[]tracked_changes_edfi["\]]\.["\[](?<table>\w+)["\]] \(["\[](?<key>\w+)["\]]\) INCLUDE \(["\[](?<included>\w+)["\]]\);$"""
    )]
    private static partial Regex CreateIndex();
}
