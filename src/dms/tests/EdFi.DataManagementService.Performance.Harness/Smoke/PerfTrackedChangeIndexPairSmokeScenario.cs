// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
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
            PerfReadShapeDecision decision = await WriteAndReadBackAsync(
                () => PerfShapeArtifact.ForRead("smoke", configuration, input),
                recordAsync => pair.MeasureReadAsync(input, (execution, evidence) =>
                    {
                        recorded.Add(execution);
                        return recordAsync(execution, evidence);
                    })
            );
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
    /// Runs every bulk insert once in each variant and one of them through the whole paired protocol. An
    /// insert that found an earlier one's rows would break the primary key, so passing shows the resets.
    /// </summary>
    public static async Task InsertAsync(PerfReadConfiguration configuration)
    {
        string[] before = await ReadDatabaseNamesAsync(configuration.Provider);
        await using (
            PerfTrackedChangeIndexPair pair = await PerfTrackedChangeIndexPair.CreateAsync(
                configuration,
                PerfTrackedChangeIndexSeedContract.Smoke
            )
        )
        {
            string[] paired = await ReadDatabaseNamesAsync(configuration.Provider);
            foreach (
                IGrouping<
                    string,
                    PerfTrackedWriteShape
                > table in PerfTrackedChangeIndexScenarios.WriteShapes.GroupBy(shape => shape.ResourceName)
            )
            {
                await using PerfTrackedChangeWriteBench bench = await pair.PrepareWritesAsync(table.Key);
                foreach (PerfTrackedWriteShape shape in table)
                {
                    foreach (PerfVariant variant in Enum.GetValues<PerfVariant>())
                    {
                        PerfTrackedChangeWriteSample sample = await bench.InsertAsync(shape, variant);
                        sample
                            .Evidence.InsertedRows.Should()
                            .Be(PerfTrackedChangeIndexSeedContract.Smoke.WriteBatchRows);
                        await WriteAsync(shape.Id, variant, sample);
                    }
                }
            }

            (await ReadDatabaseNamesAsync(configuration.Provider)).Should().BeEquivalentTo(paired);
            await MeasureOneInsertAsync(configuration, pair);
            (await ReadDatabaseNamesAsync(configuration.Provider)).Should().BeEquivalentTo(paired);
            await pair.RequireEquivalentAsync();
            await AssertSameRowsInTheSamePlacesAsync(pair);
        }

        (await ReadDatabaseNamesAsync(configuration.Provider)).Should().BeEquivalentTo(before);
    }

    private static async Task MeasureOneInsertAsync(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexPair pair
    )
    {
        PerfTrackedWriteShape shape = PerfTrackedChangeIndexScenarios.WriteShapes[0];
        await using PerfTrackedChangeWriteBench bench = await pair.PrepareWritesAsync(shape.ResourceName);
        foreach (string setting in bench.Setup.ServerSettings)
        {
            await TestContext.Out.WriteLineAsync($"{configuration}: {setting}");
        }

        foreach ((PerfVariant variant, IReadOnlyList<string> files) in bench.Setup.DatabaseFiles)
        {
            files.Should().HaveCount(configuration.Provider == PerfProvider.Mssql ? 3 : 0);
            await TestContext.Out.WriteLineAsync($"{configuration}: {variant} {string.Join(", ", files)}");
        }

        List<PerfScheduledExecution> recorded = [];
        List<double> resets = [];
        PerfTrackedChangeWriteInput input = pair.Fixture.WriteInputs.Single(candidate =>
            candidate.Shape == shape
        );
        PerfWriteShapeDecision decision = await WriteAndReadBackAsync(
            () => PerfShapeArtifact.ForWrite("smoke", configuration, input),
            recordAsync => bench.MeasureAsync(shape, (execution, sample) =>
                {
                    recorded.Add(execution);
                    resets.Add(sample.ResetMs);
                    sample.Evidence.Variant.Should().Be(execution.Variant);
                    return recordAsync(execution, sample);
                })
        );
        recorded
            .Should()
            .Equal(
                decision.Comparison.Attempts.SelectMany(attempt =>
                    attempt.Observations.Select(observation => observation.Execution)
                )
            );
        // The same pages are read every time, or the inserts did not start from the same state.
        foreach (
            var variant in decision
                .Comparison.Attempts.SelectMany(a => a.Observations)
                .GroupBy(o => o.Value.Variant)
        )
        {
            await TestContext.Out.WriteLineAsync(
                $"{configuration}: {variant.Key} reads "
                    + string.Join(", ", variant.Select(o => o.Value.Reads).Distinct())
            );
        }

        await TestContext.Out.WriteLineAsync(
            $"{configuration}: {shape.Id} {decision.Comparison.Attempts.Count} attempts, noise "
                + $"{decision.Comparison.Deciding.Noise:0.000}, ratio {decision.ElapsedRatio:0.000}, "
                + $"reset {PerfPairedProtocol.Median(resets):0} ms"
        );

        // An insert that is not this table's is refused before anything is copied.
        await FluentActions
            .Awaiting(() =>
                bench.InsertAsync(PerfTrackedChangeIndexScenarios.WriteShapes[^1], PerfVariant.Baseline)
            )
            .Should()
            .ThrowAsync<ArgumentException>();
    }

    /// <summary>
    /// Passes a measurement through its artifact, whose reader is created only after everything was sent.
    /// Writing it already decides the shape again from the file.
    /// </summary>
    private static async Task<TDecision> WriteAndReadBackAsync<TSample, TObservation, TDecision>(
        Func<PerfShapeArtifact<TSample, TObservation, TDecision>> createArtifact,
        Func<Func<PerfScheduledExecution, TSample, Task>, Task<TDecision>> measureAsync
    )
        where TSample : class
    {
        string directory = Directory.CreateTempSubdirectory("perf-smoke-").FullName;
        try
        {
            PerfShapeArtifact<TSample, TObservation, TDecision> artifact = createArtifact();
            TDecision decision = await artifact.WriteAsync(directory, measureAsync);
            await createArtifact().ReadAsync(directory);
            await TestContext.Out.WriteLineAsync(
                $"artifact: {new FileInfo(artifact.PathIn(directory)).Length} bytes"
            );
            return decision;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Task WriteAsync(
        string shapeId,
        PerfVariant variant,
        PerfTrackedChangeWriteSample sample
    ) =>
        TestContext.Out.WriteLineAsync(
            $"{shapeId} {variant}: {sample.Evidence.ElapsedMs:0.0} ms, {sample.Evidence.Reads} reads, "
                + $"reset {sample.ResetMs:0} ms"
        );

    /// <summary>
    /// Records the setup of a live pair and reads it back. The container is the one named by
    /// <c>PERF_TRACKED_INDEX_CONTAINER</c>.
    /// </summary>
    public static async Task RecordSetupAsync(PerfReadConfiguration configuration)
    {
        string container = Environment.GetEnvironmentVariable(PerfEnvironmentVariables.TrackedIndexContainer)
            ?? "";
        PerfTrackedChangeIndexSeedContract contract = PerfTrackedChangeIndexSeedContract.Smoke;
        await using PerfTrackedChangeIndexPair pair = await PerfTrackedChangeIndexPair.CreateAsync(
            configuration,
            contract
        );

        PerfTrackedIndexSetup setup = await PerfTrackedIndexSetup.CaptureAsync(
            "smoke",
            PerfCodeIdentity.Read(),
            pair,
            container
        );

        string json = setup.Serialize();
        PerfTrackedIndexSetup.Parse(json).Serialize().Should().Be(json);
        json.Should().NotContain(PasswordOf(configuration.Provider));
        setup.Data.Tables.Should().HaveCount(7);
        PerfTrackedTableProfile enrollments = setup.Data.Tables.Single(table =>
            table.Table == "StudentSchoolAssociation"
        );
        // Three of ten rows are key changes, and ten rows are on eight documents.
        enrollments.KeyChanges.Should().Be(contract.RowsPerTrackedTable * 3 / 10);
        enrollments.Distributions[0].DistinctValues.Should().Be(contract.RowsPerTrackedTable * 8 / 10);
        enrollments.Distributions[^1].Columns.Should().HaveCount(2);
        setup
            .State.CandidateIndexes.Select(index => index.Name)
            .Should()
            .Contain(setup.Variants.OverlayIndexes.Select(index => index.Name));
        setup.State.TableSizes.Should().NotBeEmpty();
        // Recording it changes nothing it recorded.
        PerfTrackedIndexState
            .Sha256Of(await pair.ReadStateAsync(PerfVariant.Baseline))
            .Should()
            .Be(setup.State.BaselineSha256);
        await pair.RequireEquivalentAsync();
        await TestContext.Out.WriteLineAsync(json);
    }

    private static string PasswordOf(PerfProvider provider) =>
        provider == PerfProvider.Postgresql
            ? new NpgsqlConnectionStringBuilder(
                BaselineDatabaseConfiguration.DatabaseConnectionString
            ).Password!
            : new SqlConnectionStringBuilder(
                BaselineDatabaseConfiguration.MssqlAdminConnectionString
            ).Password;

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
