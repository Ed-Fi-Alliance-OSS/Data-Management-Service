// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// How the rows of a table are spread over the values of some of its columns.
/// </summary>
/// <param name="Columns">One column, or two whose combinations show how they go together.</param>
/// <param name="DistinctValues">How many values or combinations there are.</param>
/// <param name="FewestRows">The rows of the rarest one.</param>
/// <param name="MostRows">The rows of the most frequent one.</param>
internal sealed record PerfValueDistribution(
    IReadOnlyList<string> Columns,
    long DistinctValues,
    long FewestRows,
    long MostRows
);

/// <summary>
/// What a loaded tracked-change table holds.
/// </summary>
/// <param name="Table">The table.</param>
/// <param name="Rows">All of its rows.</param>
/// <param name="KeyChanges">Those with new key values. The others are deletes.</param>
/// <param name="Distributions">Each identity column, and the pairs that authorization joins.</param>
internal sealed record PerfTrackedTableProfile(
    string Table,
    long Rows,
    long KeyChanges,
    IReadOnlyList<PerfValueDistribution> Distributions
)
{
    /// <summary>
    /// Grouping a full-scale table takes seconds, and minutes if it does not fit into memory.
    /// </summary>
    private const int CommandTimeoutSeconds = 3_600;

    /// <summary>
    /// Counts in the database itself, so it shows what was measured and not what was meant to be.
    /// </summary>
    public static async Task<IReadOnlyList<PerfTrackedTableProfile>> ReadAsync(
        DbConnection connection,
        PerfTrackedChangeIndexFixture fixture
    )
    {
        List<PerfTrackedTableProfile> profiles = [];
        foreach (PerfSeedTable table in fixture.TrackedTables.Append(fixture.DescriptorHistory))
        {
            string name = $"\"{table.Table.Schema.Value}\".\"{table.Table.Name}\"";
            string? newColumn = table.Columns.FirstOrDefault(column =>
                column.StartsWith("New", StringComparison.Ordinal)
            );
            long[] rows = await ReadRowAsync(
                connection,
                $"SELECT {Count("*")}, {(newColumn is null ? "CAST(0 AS bigint)" : Count($"\"{newColumn}\""))} FROM {name};"
            );
            List<PerfValueDistribution> distributions = [];
            foreach (string[] columns in ProfiledColumns(table.Columns))
            {
                string grouping = string.Join(", ", columns.Select(column => $"\"{column}\""));
                long[] values = await ReadRowAsync(
                    connection,
                    $"""
                    SELECT {Count("*")}, MIN(n), MAX(n)
                    FROM (SELECT {Count("*")} AS n FROM {name} GROUP BY {grouping}) spread;
                    """
                );
                distributions.Add(new(columns, values[0], values[1], values[2]));
            }

            profiles.Add(new(table.Table.Name, rows[0], rows[1], distributions));
        }

        return profiles;
    }

    /// <summary>
    /// The document, each old identity column, and the pair of education organization and person, or of the
    /// two people.
    /// </summary>
    internal static IReadOnlyList<string[]> ProfiledColumns(IReadOnlyList<string> columns)
    {
        string[] joined =
        [
            .. columns.Where(column =>
                column.StartsWith("Old", StringComparison.Ordinal)
                && (
                    column.EndsWith("_DocumentId", StringComparison.Ordinal)
                    || column.EndsWith("EducationOrganizationId", StringComparison.Ordinal)
                    || column == "OldSchoolId_Unified"
                )
            ),
        ];
        return
        [
            .. columns
                .Where(column =>
                    column is "DocumentId" or "ResourceKeyId"
                    || column.StartsWith("Old", StringComparison.Ordinal)
                )
                .Select(column => new[] { column }),
            .. joined.Length == 2 ? [joined] : Array.Empty<string[]>(),
        ];
    }

    private static string Count(string of) => $"CAST(COUNT({of}) AS bigint)";

    private static async Task<long[]> ReadRowAsync(DbConnection connection, string sql)
    {
        await using DbCommand command = PerfSeederDatabase.CreateCommand(connection, sql);
        command.CommandTimeout = CommandTimeoutSeconds;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return [.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64)];
    }
}
