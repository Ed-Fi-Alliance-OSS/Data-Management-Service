// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Performance.Harness.Smoke;

/// <summary>
/// Proves that a pair starts alike, stays alike while it is read, is measured through its own two
/// connections, and leaves no database behind. The data is below the workload floors, so none of the
/// printed numbers is performance evidence.
/// </summary>
internal static class PerfTrackedChangeIndexPairSmokeScenario
{
    private const string MeasuredShape = "view-Student-District";

    public static async Task MeasureAsync(PerfReadConfiguration configuration)
    {
        PerfTrackedChangeIndexSeedContract contract = PerfTrackedChangeIndexSeedContract.Smoke;
        PerfProvider provider = configuration.Provider;
        string[] before = await ReadDatabaseNamesAsync(provider);
        await using (
            PerfTrackedChangeIndexPair pair = await PerfTrackedChangeIndexPair.CreateAsync(
                configuration,
                contract
            )
        )
        {
            DbConnection baseline = pair.Connection(PerfVariant.Baseline);
            DbConnection candidate = pair.Connection(PerfVariant.Candidate);
            (await ReadDatabaseNamesAsync(provider))
                .Except(before)
                .Should()
                .BeEquivalentTo(baseline.Database, candidate.Database);
            await AssertSameRowsInTheSamePlacesAsync(pair);

            PerfTrackedIndexStorageDecision storage = PerfTrackedIndexStorageDecision.Decide(
                provider,
                contract,
                pair.TableSizes,
                pair.IndexSizes
            );
            storage.Tables.Should().HaveCount(5);
            storage.Passed.Should().BeFalse("smoke data can never decide an index");
            foreach (PerfTrackedTableStorage table in storage.Tables)
            {
                await TestContext.Out.WriteLineAsync($"{configuration}: {table}");
            }

            PerfTrackedChangeStatementInput input = (
                await new PerfTrackedChangeStatementCompiler(pair.MappingSet, contract).CompileAsync()
            ).Single(statement => statement.ShapeId == MeasuredShape);
            List<PerfScheduledExecution> recorded = [];
            PerfReadShapeDecision decision = await pair.MeasureReadAsync(input, (execution, _) =>
            {
                recorded.Add(execution);
                return Task.CompletedTask;
            });
            recorded
                .Should()
                .Equal(
                    decision.Comparison.Attempts.SelectMany(attempt =>
                        attempt.Observations.Select(observation => observation.Execution)
                    )
                );
            decision.SeekedIndexes.Should().ContainSingle();
            await TestContext.Out.WriteLineAsync(
                $"{MeasuredShape}: {decision.Comparison.Attempts.Count} attempts, last noise "
                    + $"{decision.Comparison.Deciding.Noise:0.000}, reads ratio {decision.ReadsRatio:0.000}"
            );

            await pair.RequireEquivalentAsync();
        }

        (await ReadDatabaseNamesAsync(provider)).Should().BeEquivalentTo(before);
    }

    /// <summary>
    /// Runs every bulk insert once in each database. Each insert finds what the earlier ones left, in both
    /// databases alike, which is enough to prove the capture and not enough to compare a time.
    /// </summary>
    public static async Task InsertAsync(PerfReadConfiguration configuration)
    {
        await using PerfTrackedChangeIndexPair pair = await PerfTrackedChangeIndexPair.CreateAsync(
            configuration,
            PerfTrackedChangeIndexSeedContract.Smoke
        );
        IReadOnlyList<PerfTrackedChangeWriteInput> inputs = pair.Fixture.WriteInputs;
        foreach (PerfTrackedChangeWriteInput input in inputs)
        {
            foreach (PerfVariant variant in Enum.GetValues<PerfVariant>())
            {
                PerfTrackedChangeWriteEvidence evidence = await pair.InsertAsync(input, variant);
                evidence.InsertedRows.Should().Be(PerfTrackedChangeIndexSeedContract.Smoke.WriteBatchRows);
                await TestContext.Out.WriteLineAsync(
                    $"{configuration}: {evidence.ShapeId} {variant} {evidence.ElapsedMs:0.0} ms, "
                        + $"{evidence.Reads} reads"
                );
            }
        }

        // The other variant's indexes, and a state that already has the rows, are both refused.
        await FluentActions
            .Awaiting(() =>
                PerfTrackedChangeWriteEvidence.CaptureAsync(
                    pair.Connection(PerfVariant.Baseline),
                    inputs[0],
                    PerfVariant.Candidate
                )
            )
            .Should()
            .ThrowAsync<PerfObservationException>()
            .WithMessage("*has indexes*");
        await FluentActions
            .Awaiting(() => pair.InsertAsync(inputs[0], PerfVariant.Candidate))
            .Should()
            .ThrowAsync<DbException>();

        foreach (
            IGrouping<string, PerfTrackedChangeWriteInput> table in inputs.GroupBy(input =>
                input.Shape.ResourceName
            )
        )
        {
            foreach (PerfVariant variant in Enum.GetValues<PerfVariant>())
            {
                (
                    await PerfSeederDatabase.ExecuteScalarAsync(
                        pair.Connection(variant),
                        $"SELECT COUNT(*) FROM \"tracked_changes_edfi\".\"{table.Key}\";"
                    )
                )
                    .Should()
                    .Be(pair.Fixture.HighestTrackedChangeVersion + table.Sum(input => input.Rows), table.Key);
            }
        }
    }

    /// <summary>
    /// A copy that is not like its source is refused, and both databases are dropped all the same.
    /// </summary>
    public static async Task RefuseAsync(PerfReadConfiguration configuration, string disturbance)
    {
        string[] before = await ReadDatabaseNamesAsync(configuration.Provider);
        string[] during = [];

        await FluentActions
            .Awaiting(async () =>
            {
                // Released here if it is not refused after all, or the failing test would leave both behind.
                await using PerfTrackedChangeIndexPair pair = await PerfTrackedChangeIndexPair.CreateAsync(
                    configuration,
                    PerfTrackedChangeIndexSeedContract.Smoke,
                    async candidate =>
                    {
                        during = await ReadDatabaseNamesAsync(configuration.Provider);
                        await PerfSeederDatabase.ExecuteNonQueryAsync(candidate, disturbance);
                    }
                );
            })
            .Should()
            .ThrowAsync<PerfFixtureLoadException>()
            .WithMessage("*not alike*");

        during.Except(before).Should().HaveCount(2);
        (await ReadDatabaseNamesAsync(configuration.Provider)).Should().BeEquivalentTo(before);
    }

    /// <summary>
    /// The check above fails for a copy that nothing disturbed, and even then no database is left.
    /// </summary>
    public static async Task FailToRefuseAsync(PerfReadConfiguration configuration)
    {
        string[] before = await ReadDatabaseNamesAsync(configuration.Provider);

        await FluentActions
            .Awaiting(() => RefuseAsync(configuration, "SELECT 1;"))
            .Should()
            .ThrowAsync<AssertionException>()
            .WithMessage("*no exception was thrown*");

        (await ReadDatabaseNamesAsync(configuration.Provider)).Should().BeEquivalentTo(before);
    }

    /// <summary>
    /// The loader holds the baseline to the generator. This holds the candidate to the baseline, with the
    /// page and slot of each row as part of what must match.
    /// </summary>
    private static async Task AssertSameRowsInTheSamePlacesAsync(PerfTrackedChangeIndexPair pair)
    {
        PerfSeedTable[] tables =
        [
            pair.Fixture.Documents,
            pair.Fixture.Descriptors,
            .. pair.Fixture.LiveTables,
            .. pair.Fixture.TrackedTables,
            pair.Fixture.DescriptorHistory,
            .. pair.Fixture.WriteInputs.Select(input => input.Table),
        ];
        foreach (PerfSeedTable table in tables)
        {
            string name = $"\"{table.Table.Schema.Value}\".\"{table.Table.Name}\"";
            string sql =
                pair.Connection(PerfVariant.Baseline) is NpgsqlConnection
                    ? $"SELECT bit_xor(hashtextextended(concat(t.ctid, t::text), 0)) FROM {name} t;"
                    : $"SELECT CHECKSUM_AGG(CHECKSUM(BINARY_CHECKSUM(*), BINARY_CHECKSUM(%%physloc%%))) FROM {name};";
            long baseline = await PerfSeederDatabase.ExecuteScalarAsync(
                pair.Connection(PerfVariant.Baseline),
                sql
            );
            (await PerfSeederDatabase.ExecuteScalarAsync(pair.Connection(PerfVariant.Candidate), sql))
                .Should()
                .Be(baseline, name);
        }
    }

    private static async Task<string[]> ReadDatabaseNamesAsync(PerfProvider provider)
    {
        await using DbConnection connection =
            provider == PerfProvider.Postgresql
                ? new NpgsqlConnection(
                    new NpgsqlConnectionStringBuilder(BaselineDatabaseConfiguration.DatabaseConnectionString)
                    {
                        Database = "postgres",
                        Pooling = false,
                    }.ConnectionString
                )
                : new SqlConnection(BaselineDatabaseConfiguration.MssqlAdminConnectionString);
        await connection.OpenAsync();
        await using DbCommand command = PerfSeederDatabase.CreateCommand(
            connection,
            provider == PerfProvider.Postgresql
                ? "SELECT datname::text FROM pg_database;"
                : "SELECT name FROM sys.databases;"
        );
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        List<string> names = [];
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return [.. names];
    }
}
