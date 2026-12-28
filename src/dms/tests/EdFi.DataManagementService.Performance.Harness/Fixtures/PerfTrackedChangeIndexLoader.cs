// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Performance.Harness.Fixtures;

/// <summary>
/// Loads a <see cref="PerfTrackedChangeIndexFixture"/> in bounded batches through each engine's bulk path,
/// with every constraint and trigger on, then reads the rows back and holds them to the generator's.
/// </summary>
internal static class PerfTrackedChangeIndexLoader
{
    private const int BatchRows = 100_000;

    /// <summary>
    /// One full-scale readback or statistics pass takes minutes.
    /// </summary>
    private const int CommandTimeoutSeconds = 3_600;

    /// <summary>
    /// How many rows a table has and a sum of row hashes, which does not depend on row order.
    /// </summary>
    private readonly record struct Content(long Rows, ulong HashSum)
    {
        public Content Add(object?[] row)
        {
            ulong hash = 0;
            foreach (object? value in row)
            {
                ReadOnlySpan<char> text = Text(value);
                hash = PerfSeededPermutation.Mix(hash ^ (ulong)text.Length);
                foreach (char character in text)
                {
                    hash = PerfSeededPermutation.Mix(hash ^ character);
                }
            }

            return new Content(Rows + 1, unchecked(HashSum + hash));
        }

        // The drivers return a date column as DateTime.
        private static string Text(object? value) =>
            value switch
            {
                null or DBNull => "\0",
                DateTime date => Text(DateOnly.FromDateTime(date)),
                DateOnly date => date.ToString("O", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
            };
    }

    public static async Task LoadAndVerifyAsync(
        DbConnection connection,
        PerfProvider provider,
        PerfTrackedChangeIndexFixture fixture
    )
    {
        PerfSeedTable[] tables =
        [
            fixture.Documents,
            fixture.Descriptors,
            .. fixture.LiveTables,
            .. fixture.TrackedTables,
            fixture.DescriptorHistory,
        ];
        Dictionary<DbTableName, Content> generated = [];
        foreach (PerfSeedTable table in tables)
        {
            Content content = default;
            foreach (object?[][] batch in table.Rows.Chunk(BatchRows))
            {
                foreach (object?[] row in batch)
                {
                    content = content.Add(row);
                }

                await (
                    connection is NpgsqlConnection npgsql
                        ? CopyAsync(npgsql, table, batch)
                        : BulkCopyAsync((SqlConnection)connection, table, batch)
                );
            }

            generated.Add(table.Table, content);
        }

        await AdvanceGeneratorsAsync(connection, provider, fixture);
        await RefreshStatisticsAsync(connection, provider, tables);

        List<string> failures = [];
        foreach (PerfSeedTable table in tables)
        {
            Content loaded = await ReadContentAsync(connection, table);
            if (loaded != generated[table.Table])
            {
                failures.Add($"{table.Table}: generated {generated[table.Table]}, loaded {loaded}.");
            }
        }

        long unenforced = await PerfSeederDatabase.ExecuteScalarAsync(
            connection,
            provider == PerfProvider.Postgresql
                ? """
                SELECT (SELECT COUNT(*) FROM pg_trigger WHERE tgenabled <> 'O')
                    + (SELECT COUNT(*) FROM pg_constraint WHERE NOT convalidated);
                """
                : """
                SELECT (SELECT COUNT(*) FROM sys.triggers WHERE is_disabled = 1)
                    + (SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1)
                    + (SELECT COUNT(*) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1);
                """
        );
        if (unenforced != 0)
        {
            failures.Add($"{unenforced} triggers or constraints are disabled or unvalidated.");
        }

        if (failures.Count > 0)
        {
            throw new PerfFixtureLoadException(failures);
        }
    }

    // COPY accepts explicit values for an identity column and fires triggers and constraints.
    private static async Task CopyAsync(NpgsqlConnection connection, PerfSeedTable table, object?[][] batch)
    {
        await using NpgsqlBinaryImporter importer = await connection.BeginBinaryImportAsync(
            $"COPY {QualifiedName(table)} ({ColumnList(table)}) FROM STDIN (FORMAT BINARY)"
        );
        importer.Timeout = TimeSpan.FromSeconds(CommandTimeoutSeconds);
        foreach (object?[] row in batch)
        {
            await importer.WriteRowAsync(CancellationToken.None, row);
        }

        await importer.CompleteAsync();
    }

    private static async Task BulkCopyAsync(SqlConnection connection, PerfSeedTable table, object?[][] batch)
    {
        using DataTable data = new() { Locale = CultureInfo.InvariantCulture };
        using SqlBulkCopy bulkCopy = new(
            connection,
            SqlBulkCopyOptions.KeepIdentity
                | SqlBulkCopyOptions.CheckConstraints
                | SqlBulkCopyOptions.FireTriggers,
            externalTransaction: null
        )
        {
            DestinationTableName = QualifiedName(table),
            BulkCopyTimeout = CommandTimeoutSeconds,
        };
        foreach (string column in table.Columns)
        {
            data.Columns.Add(column, typeof(object));
            bulkCopy.ColumnMappings.Add(column, column);
        }

        foreach (object?[] row in batch)
        {
            data.Rows.Add(row);
        }

        await bulkCopy.WriteToServerAsync(data);
    }

    /// <summary>
    /// Moves the identities and the change version sequence past every value the fixture supplied,
    /// including the documents that only survive in tracked rows, so a later write is newer than all.
    /// </summary>
    private static async Task AdvanceGeneratorsAsync(
        DbConnection connection,
        PerfProvider provider,
        PerfTrackedChangeIndexFixture fixture
    )
    {
        long lastVersion = await PerfSeederDatabase.ExecuteScalarAsync(
            connection,
            provider == PerfProvider.Postgresql
                ? """SELECT last_value FROM "dms"."ChangeVersionSequence";"""
                : """
                SELECT CAST(current_value AS bigint) FROM sys.sequences
                WHERE object_id = OBJECT_ID('dms.ChangeVersionSequence');
                """
        );
        long nextVersion = Math.Max(lastVersion, fixture.HighestTrackedChangeVersion) + 1;
        long nextDocument = fixture.HighestDocumentId + 1;
        long nextDescriptor = PerfTrackedChangeIndexFixture.HighestDescriptorId + 1;
        await PerfSeederDatabase.ExecuteNonQueryAsync(
            connection,
            $"""ALTER SEQUENCE "dms"."ChangeVersionSequence" RESTART WITH {nextVersion};"""
                + (
                    provider == PerfProvider.Postgresql
                        ? $"""
                        ALTER TABLE "dms"."Document" ALTER COLUMN "DocumentId" RESTART WITH {nextDocument};
                        ALTER TABLE "dms"."Descriptor" ALTER COLUMN "DescriptorId" RESTART WITH {nextDescriptor};
                        """
                        : $"""
                        DBCC CHECKIDENT ('dms.Document', RESEED, {nextDocument - 1});
                        DBCC CHECKIDENT ('dms.Descriptor', RESEED, {nextDescriptor - 1});
                        """
                )
        );
    }

    /// <summary>
    /// PostgreSQL also needs the visibility map that VACUUM writes before it can choose an index-only
    /// scan. SQL Server reads every row, so two loads of the same data give the same statistics.
    /// </summary>
    private static async Task RefreshStatisticsAsync(
        DbConnection connection,
        PerfProvider provider,
        IEnumerable<PerfSeedTable> tables
    )
    {
        IEnumerable<string> names = tables
            .Select(QualifiedName)
            .Append("\"auth\".\"EducationOrganizationIdToEducationOrganizationId\"");
        foreach (string name in names)
        {
            await using DbCommand command = PerfSeederDatabase.CreateCommand(
                connection,
                provider == PerfProvider.Postgresql
                    ? $"VACUUM (ANALYZE) {name};"
                    : $"UPDATE STATISTICS {name} WITH FULLSCAN;"
            );
            command.CommandTimeout = CommandTimeoutSeconds;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<Content> ReadContentAsync(DbConnection connection, PerfSeedTable table)
    {
        await using DbCommand command = PerfSeederDatabase.CreateCommand(
            connection,
            $"SELECT {ColumnList(table)} FROM {QualifiedName(table)};"
        );
        command.CommandTimeout = CommandTimeoutSeconds;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        Content content = default;
        object?[] row = new object?[table.Columns.Count];
        while (await reader.ReadAsync())
        {
            reader.GetValues(row!);
            content = content.Add(row);
        }

        return content;
    }

    // Both engines accept double-quoted names; SqlClient turns QUOTED_IDENTIFIER on.
    private static string QualifiedName(PerfSeedTable table) =>
        SqlIdentifierQuoter.QuoteTableName(SqlDialect.Pgsql, table.Table);

    private static string ColumnList(PerfSeedTable table) =>
        string.Join(", ", table.Columns.Select(column => $"\"{column}\""));
}
