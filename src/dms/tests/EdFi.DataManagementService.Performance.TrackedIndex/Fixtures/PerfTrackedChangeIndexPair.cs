// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// A baseline and a candidate database that differ in the five candidate indexes and nothing else. The
/// baseline is loaded once and copied page by page, so both have the same rows on the same pages and the
/// same statistics. Both are dropped when the pair is disposed.
/// </summary>
internal sealed class PerfTrackedChangeIndexPair : IAsyncDisposable
{
    private readonly PerfReadConfiguration _configuration;
    private readonly IReadOnlySet<string> _candidateIndexes;
    private readonly IReadOnlyDictionary<string, long> _expected;
    private readonly Stack<IAsyncDisposable> _owned = new();
    private readonly Dictionary<PerfVariant, PerfTrackedChangeIndexDatabase> _databases = [];
    private readonly Dictionary<PerfVariant, DbConnection> _connections = [];

    private PerfTrackedChangeIndexPair(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexSeedContract contract,
        PerfTrackedChangeIndexDatabase baseline
    )
    {
        _configuration = configuration;
        Contract = contract;
        _candidateIndexes = PerfTrackedIndexDefinition
            .FromOverlay(configuration.Provider)
            .Select(index => index.Name)
            .ToHashSet();
        Own(PerfVariant.Baseline, baseline);
        Fixture = new PerfTrackedChangeIndexFixture(
            contract,
            PerfTrackedChangeIndexFixture.ResourceKeyIds(baseline.Schema)
        );
        Expectations = PerfTrackedChangeIndexExpectations.Evaluate(Fixture, contract);
        _expected = Expectations.StatementResults(PerfTrackedChangeStatementCompiler.PageSize);
    }

    public PerfTrackedChangeIndexFixture Fixture { get; }

    /// <summary>
    /// What the loaded data must return.
    /// </summary>
    public PerfTrackedChangeIndexExpectations Expectations { get; }

    public PerfReadConfiguration Configuration => _configuration;

    public PerfTrackedChangeIndexSeedContract Contract { get; }

    /// <summary>
    /// The database as it was provisioned, for its schema and DDL.
    /// </summary>
    public PerfTrackedChangeIndexDatabase Baseline => _databases[PerfVariant.Baseline];

    public MappingSet MappingSet => _databases[PerfVariant.Baseline].MappingSet;

    /// <summary>
    /// The baseline's table sizes, from before the candidate indexes.
    /// </summary>
    public IReadOnlyList<PerfRelationSize> TableSizes { get; private set; } = [];

    /// <summary>
    /// The candidate's index sizes, the shipped shared-descriptor index among them.
    /// </summary>
    public IReadOnlyList<PerfRelationSize> IndexSizes { get; private set; } = [];

    /// <param name="configuration">The configuration both databases run in.</param>
    /// <param name="contract">The scale of the data.</param>
    /// <param name="disturbCandidateAsync">Lets a test spoil the copy before it is compared.</param>
    public static async Task<PerfTrackedChangeIndexPair> CreateAsync(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexSeedContract contract,
        Func<DbConnection, Task>? disturbCandidateAsync = null
    )
    {
        PerfTrackedChangeIndexDatabase baseline = await PerfTrackedChangeIndexDatabase.CreateAsync(
            configuration.Provider,
            configuration.CompatibilityLevel
        );
        IAsyncDisposable created = baseline;
        try
        {
            PerfTrackedChangeIndexPair pair = new(configuration, contract, baseline);
            created = pair;
            await pair.PrepareAsync(disturbCandidateAsync);
            return pair;
        }
        catch (Exception failure)
        {
            try
            {
                await created.DisposeAsync();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(failure, cleanupFailure);
            }

            throw;
        }
    }

    /// <summary>
    /// The open connection every sample of a variant uses.
    /// </summary>
    public DbConnection Connection(PerfVariant variant) => _connections[variant];

    /// <summary>
    /// Refuses the pair when its databases no longer differ in the candidate indexes only, which would make
    /// everything measured since the last check worthless.
    /// </summary>
    public async Task RequireEquivalentAsync()
    {
        foreach ((PerfVariant variant, PerfTrackedChangeIndexDatabase database) in _databases)
        {
            await database.RequireIndexesAsync(Connection(variant), variant == PerfVariant.Candidate);
        }

        await RequireSameStateAsync(_candidateIndexes);
    }

    /// <summary>
    /// Measures and decides one matrix shape by the paired protocol. Each database discards its own cached
    /// plans before the warm-ups of an attempt, and never between samples.
    /// </summary>
    public Task<PerfReadShapeDecision> MeasureReadAsync(
        PerfTrackedChangeStatementInput input,
        Func<PerfScheduledExecution, PerfTrackedChangeReadEvidence, Task> recordAsync
    ) =>
        PerfReadShapeDecision.MeasureAsync(
            _configuration,
            input.ShapeId,
            async () =>
            {
                foreach (DbConnection connection in _connections.Values)
                {
                    await PerfTrackedChangeReadEvidence.DiscardCachedPlansAsync(connection);
                }
            },
            variant =>
                PerfTrackedChangeReadEvidence.CaptureAsync(
                    Connection(variant),
                    input,
                    _expected[input.ShapeId]
                ),
            recordAsync
        );

    /// <summary>
    /// Prepares the bulk inserts into one tracked table. They run in copies, so this pair stays as it is
    /// and can be read again afterwards. Its connections are closed while it is copied.
    /// </summary>
    public async Task<PerfTrackedChangeWriteBench> PrepareWritesAsync(string resourceName)
    {
        await RequireEquivalentAsync();
        foreach (DbConnection connection in _connections.Values)
        {
            await connection.CloseAsync();
        }

        PerfTrackedChangeWriteBench bench = await PerfTrackedChangeWriteBench.CreateAsync(
            _configuration,
            _databases,
            Fixture,
            resourceName
        );
        try
        {
            foreach ((PerfVariant variant, PerfTrackedChangeIndexDatabase database) in _databases)
            {
                await database.OpenAsync(Connection(variant));
            }

            return bench;
        }
        catch (Exception failure)
        {
            await OwnedResource.ReleaseAfterAsync(failure, bench);
            throw;
        }
    }

    /// <summary>
    /// Releases everything even when one release fails, and then reports the failures.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<Exception> failures = [];
        while (_owned.TryPop(out IAsyncDisposable? owned))
        {
            try
            {
                await owned.DisposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException("A disposable database may be left behind.", failures);
        }
    }

    private async Task PrepareAsync(Func<DbConnection, Task>? disturbCandidateAsync)
    {
        PerfProvider provider = _configuration.Provider;
        PerfTrackedChangeIndexDatabase baseline = _databases[PerfVariant.Baseline];
        await using (DbConnection loading = await baseline.OpenConnectionAsync())
        {
            await RequireDedicatedServerAsync(loading, provider);
            await PerfTrackedChangeIndexLoader.LoadAndVerifyAsync(
                loading,
                provider,
                Fixture,
                Fixture.WriteInputs
            );
        }

        PerfTrackedChangeIndexDatabase candidate = await baseline.CloneAsync();
        Own(PerfVariant.Candidate, candidate);
        foreach ((PerfVariant variant, PerfTrackedChangeIndexDatabase database) in _databases)
        {
            DbConnection connection = await database.OpenConnectionAsync();
            _owned.Push(connection);
            _connections.Add(variant, connection);
        }

        if (disturbCandidateAsync is not null)
        {
            await disturbCandidateAsync(Connection(PerfVariant.Candidate));
        }

        await RequireSameStateAsync(new HashSet<string>());
        TableSizes = await PerfTrackedIndexStorageDecision.ReadTableSizesAsync(
            Connection(PerfVariant.Baseline),
            provider
        );
        await candidate.ApplyOverlayAsync(Connection(PerfVariant.Candidate));
        await RequireEquivalentAsync();
        IndexSizes = await PerfTrackedIndexStorageDecision.ReadIndexSizesAsync(
            Connection(PerfVariant.Candidate),
            provider
        );
    }

    /// <summary>
    /// Everything about a variant that the optimizer and the storage gate see.
    /// </summary>
    public Task<IReadOnlyList<PerfPhysicalObject>> ReadStateAsync(PerfVariant variant) =>
        PerfTrackedChangeIndexPhysicalState.ReadAsync(Connection(variant), _configuration.Provider);

    private async Task RequireSameStateAsync(IReadOnlySet<string> addedIndexes) =>
        PerfTrackedChangeIndexPhysicalState.RequireEquivalent(
            await ReadStateAsync(PerfVariant.Baseline),
            await ReadStateAsync(PerfVariant.Candidate),
            addedIndexes
        );

    /// <summary>
    /// Connects to the server pairs are made on, to none of their databases.
    /// </summary>
    public static async Task<DbConnection> OpenServerConnectionAsync(PerfProvider provider)
    {
        DbConnection connection =
            provider == PerfProvider.Postgresql
                ? new NpgsqlConnection(
                    new NpgsqlConnectionStringBuilder(BaselineDatabaseConfiguration.DatabaseConnectionString)
                    {
                        Database = "postgres",
                        Pooling = false,
                    }.ConnectionString
                )
                : new SqlConnection(BaselineDatabaseConfiguration.MssqlAdminConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch (Exception failure)
        {
            await OwnedResource.ReleaseAfterAsync(failure, connection);
            throw;
        }
    }

    /// <summary>
    /// Copying makes PostgreSQL write checkpoints for the whole server and fills the disk and memory of
    /// either, so a server anyone else uses is refused before the load.
    /// </summary>
    public static async Task RequireDedicatedServerAsync(DbConnection connection, PerfProvider provider)
    {
        long foreign = await PerfSeederDatabase.ExecuteScalarAsync(
            connection,
            provider == PerfProvider.Postgresql
                ? """
                SELECT COUNT(*) FROM pg_database
                WHERE NOT datistemplate AND datname NOT IN ('postgres', current_database());
                """
                : $"""
                SELECT COUNT(*) FROM sys.databases
                WHERE database_id > 4 AND name NOT LIKE '{MssqlTestDatabaseHelper.RunOwnedDatabasePrefix}%';
                """
        );
        if (foreign > 0)
        {
            throw new InvalidOperationException(
                $"The server holds {foreign} other databases. The benchmark needs a server of its own, "
                    + "because loading and copying affect all of it."
            );
        }
    }

    private void Own(PerfVariant variant, PerfTrackedChangeIndexDatabase database)
    {
        _owned.Push(database);
        _databases.Add(variant, database);
    }
}
