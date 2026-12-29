// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Tests.Integration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// What one statement returned: the rows of a page, or the number a count or view probe reports, and a
/// hash of every returned value in order.
/// </summary>
internal sealed record PerfTrackedChangeStatementResult(long Value, string RowsSha256)
{
    public static PerfTrackedChangeStatementResult FromRows(
        PerfTrackedChangeStatementInput input,
        IReadOnlyList<object[]> rows
    )
    {
        if (!input.ReturnsPage && (rows.Count != 1 || rows[0].Length != 1))
        {
            throw new PerfObservationException(
                $"'{input.ShapeId}' returned {rows.Count} rows instead of one number."
            );
        }

        string text = string.Concat(
            rows.Select(row =>
                string.Join('|', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))
                + "\n"
            )
        );
        return new PerfTrackedChangeStatementResult(
            input.ReturnsPage ? rows.Count : Convert.ToInt64(rows[0][0], CultureInfo.InvariantCulture),
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
        );
    }
}

/// <summary>
/// Executes a compiled statement with production's parameter binding and nothing else, and times it.
/// </summary>
internal static class PerfTrackedChangeStatementExecutor
{
    private const int CommandTimeoutSeconds = 600;

    /// <summary>
    /// The time runs on the client's monotonic clock from sending the command until its last row has been
    /// read. It therefore includes one round trip and the driver's decoding, and on PostgreSQL planning.
    /// That fixed cost pulls the elapsed ratio of a very short statement toward one. Binding and hashing
    /// are outside it.
    /// </summary>
    public static async Task<(TimeSpan Elapsed, IReadOnlyList<object[]> Rows)> ExecuteAsync(
        DbConnection connection,
        DbTransaction transaction,
        PerfTrackedChangeStatementInput input
    )
    {
        await using DbCommand command = ProductionCommandBinding.CreateCommand(
            connection,
            transaction,
            input.Command
        );
        command.CommandTimeout = CommandTimeoutSeconds;
        List<object[]> rows = [];

        long start = Stopwatch.GetTimestamp();
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            object[] values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(values);
        }

        // Reads to the end of the response, where a late server error would arrive.
        bool hasAnotherResult = await reader.NextResultAsync();
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);

        return hasAnotherResult
            ? throw new PerfObservationException($"'{input.ShapeId}' returned more than one result.")
            : (elapsed, rows);
    }
}
