// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EdFi.DataManagementService.Tests.Integration;

namespace EdFi.DataManagementService.Performance.Harness.Measurement;

/// <summary>
/// What one statement returned: the rows of a page, or the number a count or view probe reports, and a
/// hash of every returned value in order.
/// </summary>
internal sealed record PerfTrackedChangeStatementResult(long Value, string RowsSha256);

/// <summary>
/// Executes a compiled statement with production's parameter binding and reads all of its rows.
/// </summary>
internal static class PerfTrackedChangeStatementExecutor
{
    private const int CommandTimeoutSeconds = 600;

    public static async Task<PerfTrackedChangeStatementResult> ExecuteAsync(
        DbConnection connection,
        PerfTrackedChangeStatementInput input
    )
    {
        await using DbTransaction transaction = await connection.BeginTransactionAsync();
        await using DbCommand command = ProductionCommandBinding.CreateCommand(
            connection,
            transaction,
            input.Command
        );
        command.CommandTimeout = CommandTimeoutSeconds;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long rows = 0;
        object[] values = new object[reader.FieldCount];
        while (await reader.ReadAsync())
        {
            rows++;
            reader.GetValues(values);
            hash.AppendData(
                Encoding.UTF8.GetBytes(
                    string.Join(
                        '|',
                        values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))
                    ) + "\n"
                )
            );
        }

        if (!input.ReturnsPage && (rows != 1 || values.Length != 1))
        {
            throw new InvalidOperationException(
                $"'{input.ShapeId}' returned {rows} rows of {values.Length} columns instead of one number."
            );
        }

        return new PerfTrackedChangeStatementResult(
            input.ReturnsPage ? rows : Convert.ToInt64(values[0], CultureInfo.InvariantCulture),
            Convert.ToHexStringLower(hash.GetHashAndReset())
        );
    }
}
