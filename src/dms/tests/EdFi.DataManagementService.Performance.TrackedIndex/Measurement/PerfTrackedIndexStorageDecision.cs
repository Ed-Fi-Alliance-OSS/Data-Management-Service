// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// The size of one relation, in the unit its engine is measured in: bytes on PostgreSQL and used pages on
/// SQL Server. Only sizes of one engine are ever compared.
/// </summary>
internal sealed record PerfRelationSize(string Table, string Name, long Size);

/// <summary>
/// What the candidate adds to one table, over the size of that table before it.
/// </summary>
internal sealed record PerfTrackedTableStorage(string Table, long BaselineSize, long AddedIndexSize)
{
    public double Ratio => (double)AddedIndexSize / BaselineSize;

    /// <summary>
    /// Compared in whole numbers, so a table exactly at the ceiling is within it.
    /// </summary>
    public bool IsWithin(int ceilingPercent) =>
        (decimal)AddedIndexSize * 100 <= (decimal)BaselineSize * ceilingPercent;
}

/// <summary>
/// The storage gate of <c>22-spike-findings.md</c> § "Tracked-index evidence protocol", decided for each
/// table by itself.
/// </summary>
internal sealed record PerfTrackedIndexStorageDecision
{
    private const string PostgresqlTableSql = """
        SELECT c.relname, c.relname, pg_table_size(c.oid)
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'tracked_changes_edfi' AND c.relkind = 'r';
        """;

    private const string PostgresqlIndexSql = """
        SELECT t.relname, i.relname, pg_relation_size(i.oid)
        FROM pg_index x
        JOIN pg_class i ON i.oid = x.indexrelid
        JOIN pg_class t ON t.oid = x.indrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        WHERE n.nspname = 'tracked_changes_edfi';
        """;

    // A heap or clustered index has index_id 0 or 1, and is the table itself.
    private const string MssqlTableSql = """
        SELECT t.name, t.name, SUM(p.used_page_count)
        FROM sys.dm_db_partition_stats p
        JOIN sys.tables t ON t.object_id = p.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        WHERE s.name = 'tracked_changes_edfi' AND p.index_id IN (0, 1)
        GROUP BY t.name;
        """;

    private const string MssqlIndexSql = """
        SELECT t.name, i.name, SUM(p.used_page_count)
        FROM sys.dm_db_partition_stats p
        JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
        JOIN sys.tables t ON t.object_id = p.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        WHERE s.name = 'tracked_changes_edfi' AND p.index_id > 1
        GROUP BY t.name, i.name;
        """;

    private PerfTrackedIndexStorageDecision(
        PerfProvider provider,
        bool meetsWorkloadFloor,
        IReadOnlyList<PerfTrackedTableStorage> tables
    )
    {
        Provider = provider;
        MeetsWorkloadFloor = meetsWorkloadFloor;
        Tables = tables;
    }

    public PerfProvider Provider { get; }

    /// <summary>
    /// Whether the tables are large enough for their sizes to decide anything.
    /// </summary>
    public bool MeetsWorkloadFloor { get; }

    public IReadOnlyList<PerfTrackedTableStorage> Tables { get; }

    public IReadOnlyList<PerfTrackedTableStorage> Failures =>
        [.. Tables.Where(table => !table.IsWithin(CeilingPercent(Provider)))];

    /// <summary>
    /// The storage gate only. It authorizes no index.
    /// </summary>
    public bool Passed => MeetsWorkloadFloor && Failures.Count == 0;

    public static int CeilingPercent(PerfProvider provider) => provider == PerfProvider.Postgresql ? 40 : 50;

    /// <summary>
    /// The size of every tracked-change table without its nonclustered or secondary indexes.
    /// </summary>
    public static Task<IReadOnlyList<PerfRelationSize>> ReadTableSizesAsync(
        DbConnection connection,
        PerfProvider provider
    ) => ReadAsync(connection, provider == PerfProvider.Postgresql ? PostgresqlTableSql : MssqlTableSql);

    /// <summary>
    /// The size of every index on a tracked-change table, other than a clustered one.
    /// </summary>
    public static Task<IReadOnlyList<PerfRelationSize>> ReadIndexSizesAsync(
        DbConnection connection,
        PerfProvider provider
    ) => ReadAsync(connection, provider == PerfProvider.Postgresql ? PostgresqlIndexSql : MssqlIndexSql);

    /// <param name="provider">The engine that measured both.</param>
    /// <param name="contract">The scale of the data.</param>
    /// <param name="tables">Table sizes of the baseline, from before any candidate index.</param>
    /// <param name="indexes">Index sizes of the candidate.</param>
    public static PerfTrackedIndexStorageDecision Decide(
        PerfProvider provider,
        PerfTrackedChangeIndexSeedContract contract,
        IReadOnlyList<PerfRelationSize> tables,
        IReadOnlyList<PerfRelationSize> indexes
    ) =>
        new(
            provider,
            contract.RowsPerTrackedTable >= PerfTrackedChangeIndexSeedContract.MinimumRowsPerTrackedTable,
            [
                .. PerfTrackedIndexDefinition
                    .FromOverlay(provider)
                    .GroupBy(index => index.Table)
                    .Select(added => new PerfTrackedTableStorage(
                        added.Key,
                        SizeOf(tables, added.Key, added.Key),
                        added.Sum(index => SizeOf(indexes, index.Table, index.Name))
                    )),
            ]
        );

    private static long SizeOf(IReadOnlyList<PerfRelationSize> sizes, string table, string name)
    {
        PerfRelationSize[] found = [.. sizes.Where(size => size.Table == table && size.Name == name)];
        return found is [{ Size: > 0 } size]
            ? size.Size
            : throw new PerfObservationException(
                $"Expected one positive size of '{name}' on '{table}', found [{string.Join("; ", found.AsEnumerable())}]."
            );
    }

    private static async Task<IReadOnlyList<PerfRelationSize>> ReadAsync(DbConnection connection, string sql)
    {
        await using DbCommand command = PerfSeederDatabase.CreateCommand(connection, sql);
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        List<PerfRelationSize> sizes = [];
        while (await reader.ReadAsync())
        {
            sizes.Add(new PerfRelationSize(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }

        return sizes;
    }
}
