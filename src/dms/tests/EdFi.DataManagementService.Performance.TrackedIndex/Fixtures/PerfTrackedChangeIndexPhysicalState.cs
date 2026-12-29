// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// What the optimizer and the storage gate see of one database object.
/// </summary>
/// <param name="Name">The name of the table, index or statistics.</param>
/// <param name="State">Where it is, its size, and its statistics or a hash of them.</param>
/// <param name="Table">The table it belongs to, with its schema; empty for the database itself.</param>
internal sealed record PerfPhysicalObject(string Name, string State, string Table);

/// <summary>
/// Prepares a loaded database once and then keeps the engine from changing it, so that two copies of it
/// stay alike while they are measured. Only settings of the run's own database are touched.
/// </summary>
internal static class PerfTrackedChangeIndexPhysicalState
{
    /// <summary>
    /// One full-scale statistics or vacuum pass takes minutes.
    /// </summary>
    private const int CommandTimeoutSeconds = 3_600;

    // ANALYZE only estimates the row count of a large table. The full VACUUM that follows stores the exact
    // one, which is also what CREATE INDEX stores where it updates the count at all, so indexing the
    // candidate cannot change it. VACUUM also writes the visibility map that index-only scans need.
    private const string PostgresqlSettleSql = """
        SELECT format(step.statement, format('%I.%I', n.nspname, c.relname))
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        CROSS JOIN (VALUES
            (1, 'ALTER TABLE %s SET (autovacuum_enabled = false, toast.autovacuum_enabled = false);'),
            (2, 'ANALYZE %s;'),
            (3, 'VACUUM (DISABLE_PAGE_SKIPPING) %s;')
        ) step (ordinal, statement)
        WHERE c.relkind = 'r' AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
        ORDER BY step.ordinal, n.nspname, c.relname;
        """;

    // An index entry that moved or was deleted during the load stays behind until a background task removes
    // it, which would shrink the baseline after it was copied. Rebuilding an index that has any leaves none.
    //
    // SQL Server creates a column's statistics when a query first needs them, from a sample. Creating them
    // all here from every row lets that be turned off without leaving the optimizer to guess. Query Store
    // goes too: it carries plan feedback from one execution to later ones.
    private const string MssqlSettleSql = """
        WITH populated AS (
            SELECT t.object_id, CONCAT(QUOTENAME(s.name), '.', QUOTENAME(t.name)) AS name
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE EXISTS (
                SELECT 1 FROM sys.dm_db_partition_stats p WHERE p.object_id = t.object_id AND p.row_count > 0)
        )
        SELECT statement FROM (
            SELECT 0 AS ordinal, '' AS name, CONCAT('ALTER INDEX ', QUOTENAME(i.name), ' ON ',
                QUOTENAME(OBJECT_SCHEMA_NAME(i.object_id)), '.', QUOTENAME(OBJECT_NAME(i.object_id)),
                ' REBUILD;') AS statement
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            WHERE EXISTS (
                SELECT 1 FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'DETAILED') p
                WHERE p.object_id = i.object_id AND p.index_id = i.index_id
                    AND p.ghost_record_count + p.version_ghost_record_count > 0)
            UNION ALL
            SELECT 1, name, CONCAT('UPDATE STATISTICS ', name, ' WITH FULLSCAN;')
            FROM populated
            UNION ALL
            SELECT 2, populated.name, CONCAT('CREATE STATISTICS ', QUOTENAME(CONCAT('Perf_', c.name)), ' ON ',
                populated.name, ' (', QUOTENAME(c.name), ') WITH FULLSCAN;')
            FROM populated
            JOIN sys.columns c ON c.object_id = populated.object_id
            WHERE TYPE_NAME(c.system_type_id) NOT IN ('xml', 'json') AND NOT EXISTS (
                SELECT 1 FROM sys.stats st
                JOIN sys.stats_columns sc ON sc.object_id = st.object_id AND sc.stats_id = st.stats_id
                WHERE st.object_id = c.object_id AND st.has_filter = 0
                    AND sc.stats_column_id = 1 AND sc.column_id = c.column_id)
            UNION ALL
            SELECT 3, '', CONCAT('ALTER DATABASE CURRENT SET ', setting, ' OFF;')
            FROM (VALUES ('AUTO_CREATE_STATISTICS'), ('AUTO_UPDATE_STATISTICS'), ('QUERY_STORE =')) s (setting)
        ) steps
        ORDER BY ordinal, name, statement;
        """;

    private const string PostgresqlReadSql = """
        SELECT 'database', concat_ws(' ', pg_encoding_to_char(encoding), datlocprovider, datcollate, datctype), ''
        FROM pg_database WHERE datname = current_database()
        UNION ALL
        SELECT c.relname, concat_ws(' ', c.relkind, n.nspname, 'pages', c.relpages, 'rows', c.reltuples,
            'visible', c.relallvisible, 'bytes', pg_relation_size(c.oid),
            CASE c.relkind WHEN 'r' THEN pg_table_size(c.oid) END, c.reloptions),
            concat(n.nspname, '.', COALESCE(t.relname, c.relname))
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN pg_index x ON x.indexrelid = c.oid
        LEFT JOIN pg_class t ON t.oid = x.indrelid
        WHERE c.relkind IN ('r', 'i') AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
        UNION ALL
        SELECT s.tablename, concat_ws(' ', 'statistics', s.schemaname, s.attname, md5(s::text)),
            concat(s.schemaname, '.', s.tablename)
        FROM pg_stats s
        WHERE s.schemaname <> 'information_schema' AND s.schemaname !~ '^pg_';
        """;

    private const string MssqlReadSql = """
        SELECT 'database' COLLATE DATABASE_DEFAULT, CONCAT_WS(' ', 'level', compatibility_level,
            collation_name COLLATE DATABASE_DEFAULT, 'snapshot', snapshot_isolation_state,
            is_read_committed_snapshot_on, 'statistics', is_auto_create_stats_on, is_auto_update_stats_on,
            is_auto_update_stats_async_on, 'query store', is_query_store_on, 'recovery', recovery_model,
            is_accelerated_database_recovery_on, 'parameterization', is_parameterization_forced), ''
        FROM sys.databases WHERE name = DB_NAME()
        UNION ALL
        SELECT COALESCE(i.name, 'heap') COLLATE DATABASE_DEFAULT, CONCAT_WS(' ', 'index',
            CONCAT(s.name, '.', t.name) COLLATE DATABASE_DEFAULT, p.index_id, p.partition_number,
            'rows', p.row_count, 'pages', p.used_page_count),
            CONCAT(s.name, '.', t.name) COLLATE DATABASE_DEFAULT
        FROM sys.dm_db_partition_stats p
        JOIN sys.tables t ON t.object_id = p.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
        UNION ALL
        SELECT st.name COLLATE DATABASE_DEFAULT, CONCAT_WS(' ', 'statistics',
            CONCAT(s.name, '.', t.name) COLLATE DATABASE_DEFAULT, 'rows', p.rows, p.rows_sampled,
            'steps', p.steps, 'modified', p.modification_counter, CONVERT(varchar(33), p.last_updated, 126),
            h.histogram),
            CONCAT(s.name, '.', t.name) COLLATE DATABASE_DEFAULT
        FROM sys.stats st
        JOIN sys.tables t ON t.object_id = st.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        OUTER APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) p
        OUTER APPLY (
            SELECT CHECKSUM_AGG(BINARY_CHECKSUM(step_number, range_high_key, range_rows, equal_rows,
                distinct_range_rows)) AS histogram
            FROM sys.dm_db_stats_histogram(st.object_id, st.stats_id)
        ) h;
        """;

    // Each row is something the engine could still change, or something the optimizer would have to guess.
    // COPY extends a table by several pages at a time and may leave some blank. Those are never marked
    // visible, so a table that is not visible throughout has its pages with rows counted instead.
    private const string PostgresqlUnsettledSql = """
        SELECT concat_ws(' ', n.nspname, c.relname, 'visible', c.relallvisible, 'of', c.relpages, c.reloptions)
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind = 'r' AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            AND (c.reltuples < 0
                OR NOT COALESCE('autovacuum_enabled=false' = ANY (c.reloptions), false)
                OR CASE WHEN c.relallvisible <> c.relpages THEN c.relallvisible <> (xpath('/row/pages/text()',
                    query_to_xml(format('SELECT count(*) AS pages FROM '
                        '(SELECT (ctid::text::point)[0] FROM %I.%I GROUP BY 1) p', n.nspname, c.relname),
                    false, true, '')))[1]::text::bigint ELSE false END);
        """;

    private const string MssqlUnsettledSql = """
        SELECT 'automatic statistics or Query Store are on'
        FROM sys.databases
        WHERE name = DB_NAME()
            AND (is_auto_create_stats_on = 1 OR is_auto_update_stats_on = 1 OR is_query_store_on = 1)
        UNION ALL
        SELECT CONCAT(OBJECT_NAME(p.object_id), ' index ', p.index_id, ' has ',
            p.ghost_record_count + p.version_ghost_record_count, ' deleted entries') COLLATE DATABASE_DEFAULT
        FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'DETAILED') p
        JOIN sys.tables t ON t.object_id = p.object_id
        WHERE p.ghost_record_count + p.version_ghost_record_count > 0
        UNION ALL
        SELECT CONCAT(t.name, '.', st.name, ' sampled ', p.rows_sampled, ' of ', p.rows, ' rows, ',
            p.modification_counter, ' changed since') COLLATE DATABASE_DEFAULT
        FROM sys.stats st
        JOIN sys.tables t ON t.object_id = st.object_id
        OUTER APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) p
        WHERE st.has_filter = 0
            AND EXISTS (
                SELECT 1 FROM sys.dm_db_partition_stats r WHERE r.object_id = t.object_id AND r.row_count > 0)
            AND (p.rows IS NULL OR p.rows_sampled <> p.rows OR p.modification_counter <> 0);
        """;

    /// <summary>
    /// Refreshes the statistics of every table, turns off whatever would refresh them later, and refuses a
    /// database in which that did not work. It comes after the load, which needs the automatic refresh.
    /// </summary>
    public static async Task SettleAsync(DbConnection connection, PerfProvider provider)
    {
        bool isPostgresql = provider == PerfProvider.Postgresql;
        foreach (
            string[] statement in await QueryAsync(
                connection,
                isPostgresql ? PostgresqlSettleSql : MssqlSettleSql
            )
        )
        {
            await using DbCommand command = PerfSeederDatabase.CreateCommand(connection, statement[0]);
            command.CommandTimeout = CommandTimeoutSeconds;
            await command.ExecuteNonQueryAsync();
        }

        List<string[]> unsettled = await QueryAsync(
            connection,
            isPostgresql ? PostgresqlUnsettledSql : MssqlUnsettledSql
        );
        if (unsettled.Count > 0)
        {
            throw new PerfFixtureLoadException([.. unsettled.Select(row => row[0])]);
        }
    }

    public static async Task<IReadOnlyList<PerfPhysicalObject>> ReadAsync(
        DbConnection connection,
        PerfProvider provider
    )
    {
        List<string[]> rows = await QueryAsync(
            connection,
            provider == PerfProvider.Postgresql ? PostgresqlReadSql : MssqlReadSql
        );
        return [.. rows.Select(row => new PerfPhysicalObject(row[0], row[1], row[2]))];
    }

    public static bool HasDatabase(IReadOnlyList<PerfPhysicalObject> objects) =>
        objects.Any(found => found is { Name: "database", Table: "" } && found.State.Length > 0);

    /// <summary>
    /// Whether the rows of a table are among the objects. Its indexes and statistics do not count.
    /// </summary>
    /// <param name="provider">The provider the objects were read from.</param>
    /// <param name="objects">What <see cref="ReadAsync"/> returned, or a part of it.</param>
    /// <param name="table">The table with its schema.</param>
    public static bool HasTable(
        PerfProvider provider,
        IReadOnlyList<PerfPhysicalObject> objects,
        string table
    ) =>
        objects.Any(found =>
            found.Table == table
            // SQL Server numbers a heap 0 and a clustered index 1.
            && (
                provider == PerfProvider.Postgresql
                    ? IsPostgresqlRelation(found, 'r')
                    : IsMssqlIndex(found, "[01]")
            )
        );

    /// <summary>
    /// Whether an index is among the objects. SQL Server's statistics of the same name do not count.
    /// </summary>
    public static bool HasIndex(
        PerfProvider provider,
        IReadOnlyList<PerfPhysicalObject> objects,
        string table,
        string index
    ) =>
        objects.Any(found =>
            found.Table == table
            && found.Name == index
            && (
                provider == PerfProvider.Postgresql
                    ? IsPostgresqlRelation(found, 'i')
                    : IsMssqlIndex(found, "[0-9]+")
            )
        );

    // The states that PostgresqlReadSql and MssqlReadSql write.
    private static bool IsPostgresqlRelation(PerfPhysicalObject found, char kind) =>
        Regex.IsMatch(
            found.State,
            $"^{kind} {Regex.Escape(found.Table.Split('.')[0])} pages [0-9]+ rows [^ ]+ visible [0-9]+ bytes [0-9]+"
        );

    private static bool IsMssqlIndex(PerfPhysicalObject found, string indexId) =>
        Regex.IsMatch(
            found.State,
            $"^index {Regex.Escape(found.Table)} {indexId} [0-9]+ rows [0-9]+ pages [0-9]+\\z"
        );

    /// <summary>
    /// Refuses a candidate that differs from the baseline in anything but the added indexes.
    /// </summary>
    public static void RequireEquivalent(
        IReadOnlyList<PerfPhysicalObject> baseline,
        IReadOnlyList<PerfPhysicalObject> candidate,
        IReadOnlySet<string> addedIndexes
    )
    {
        PerfPhysicalObject[] shared =
        [
            .. candidate.Where(candidateObject => !addedIndexes.Contains(candidateObject.Name)),
        ];
        string[] differences =
        [
            .. baseline.Except(shared).Select(only => $"Only the baseline has {only}."),
            .. shared.Except(baseline).Select(only => $"Only the candidate has {only}."),
        ];
        if (baseline.Count == 0 || baseline.Count != shared.Length || differences.Length > 0)
        {
            throw new PerfFixtureLoadException([
                $"The databases are not alike: {baseline.Count} and {shared.Length} objects.",
                .. differences.Take(20),
            ]);
        }
    }

    internal static async Task<List<string[]>> QueryAsync(DbConnection connection, string sql)
    {
        await using DbCommand command = PerfSeederDatabase.CreateCommand(connection, sql);
        command.CommandTimeout = CommandTimeoutSeconds;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        List<string[]> rows = [];
        while (await reader.ReadAsync())
        {
            string[] row = new string[reader.FieldCount];
            for (int ordinal = 0; ordinal < row.Length; ordinal++)
            {
                row[ordinal] = reader.GetString(ordinal);
            }

            rows.Add(row);
        }

        return rows;
    }
}
