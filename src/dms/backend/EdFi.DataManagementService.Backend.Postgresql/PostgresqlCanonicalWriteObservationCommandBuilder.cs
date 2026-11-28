// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Postgresql;

internal static class PostgresqlCanonicalWriteObservationCommandBuilder
{
    public static RelationalCommand Build(DerivedRelationalModelSet model)
    {
        ArgumentNullException.ThrowIfNull(model);

        List<RelationalParameter> parameters = [];
        List<(string Schema, string Name)> historyTables = model
            .TrackedChangeTablesInNameOrder.Select(table => (table.Table.Schema.Value, table.Table.Name))
            .Distinct()
            .ToList();

        StringBuilder expectedValues = new("('document', 'dms', 'Document')");
        for (int index = 0; index < historyTables.Count; index++)
        {
            string schemaParameter = $"historySchema{index}";
            string tableParameter = $"historyTable{index}";
            expectedValues
                .Append(", ('history', @")
                .Append(schemaParameter)
                .Append(", @")
                .Append(tableParameter)
                .Append(')');
            parameters.Add(new RelationalParameter(schemaParameter, historyTables[index].Schema));
            parameters.Add(new RelationalParameter(tableParameter, historyTables[index].Name));
        }

        string commandText = $"""
            WITH expected(kind, schema_name, table_name) AS (
                VALUES {expectedValues}
            ), resolved AS (
                SELECT expected.kind, relation.oid, stats.n_tup_upd, stats.n_tup_ins
                FROM expected
                LEFT JOIN pg_catalog.pg_namespace AS ns ON ns.nspname = expected.schema_name
                LEFT JOIN pg_catalog.pg_class AS relation
                    ON relation.relnamespace = ns.oid
                    AND relation.relname = expected.table_name
                    AND relation.relkind IN ('r', 'p')
                LEFT JOIN pg_catalog.pg_stat_xact_all_tables AS stats ON stats.relid = relation.oid
            )
            SELECT
                current_setting('track_counts', true) = 'on' AS tracking_enabled,
                COALESCE(bool_and(oid IS NOT NULL), false) AS inventory_complete,
                COALESCE(sum(n_tup_upd) FILTER (WHERE kind = 'document'), 0)::bigint AS stamp_updates,
                COALESCE(sum(n_tup_ins) FILTER (WHERE kind = 'history'), 0)::bigint AS history_inserts
            FROM resolved
            """;

        return new RelationalCommand(commandText, parameters);
    }
}
