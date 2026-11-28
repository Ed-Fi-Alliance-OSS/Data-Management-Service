// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

public abstract class MssqlCanonicalWriteObservationFixtureBase
{
    private static readonly string FixtureRelativePath = Path.Combine(
        "src",
        "dms",
        "backend",
        "EdFi.DataManagementService.Backend.Ddl.Tests.Unit",
        "Fixtures",
        "focused",
        "stable-key-extension-child-collections"
    );

    protected MssqlGeneratedDdlTestDatabase _database = null!;
    private protected MssqlGeneratedDdlFixture _fixture = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore("SQL Server integration tests require a MssqlAdmin connection string.");
        }

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _database = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(_fixture.GeneratedDdl);
    }

    [SetUp]
    public async Task SetUp()
    {
        await _database.ResetAsync();
        await _database.ExecuteNonQueryAsync(
            "UPDATE [dms].[DocumentCacheState] SET [ProjectionLifecycleState] = 'Tracking';"
        );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    protected async Task<long> SeedSchoolWithAddressAsync(int schoolId = 1017)
    {
        short resourceKeyId = await _database.ExecuteScalarAsync<short>(
            "SELECT [ResourceKeyId] FROM [dms].[ResourceKey] WHERE [ProjectName] = 'Ed-Fi' AND [ResourceName] = 'School';"
        );
        long documentId = await _database.ExecuteScalarAsync<long>(
            """
            DECLARE @Inserted TABLE ([DocumentId] bigint);
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            OUTPUT INSERTED.[DocumentId] INTO @Inserted ([DocumentId])
            VALUES (@documentUuid, @resourceKeyId);
            SELECT TOP (1) [DocumentId] FROM @Inserted;
            """,
            new SqlParameter("@documentUuid", Guid.NewGuid()),
            new SqlParameter("@resourceKeyId", resourceKeyId)
        );
        await _database.ExecuteNonQueryAsync(
            "INSERT INTO [edfi].[School] ([DocumentId], [SchoolId]) VALUES (@documentId, @schoolId);",
            new SqlParameter("@schoolId", schoolId),
            new SqlParameter("@documentId", documentId)
        );
        long collectionItemId = await _database.ExecuteScalarAsync<long>(
            """
            DECLARE @Inserted TABLE ([CollectionItemId] bigint);
            INSERT INTO [edfi].[SchoolAddress] ([Ordinal], [School_DocumentId], [City])
            OUTPUT INSERTED.[CollectionItemId] INTO @Inserted ([CollectionItemId])
            VALUES (1, @documentId, 'San Jose');
            SELECT TOP (1) [CollectionItemId] FROM @Inserted;
            """,
            new SqlParameter("@documentId", documentId)
        );
        await _database.ExecuteNonQueryAsync(
            "INSERT INTO [edfi].[SchoolAddressPeriod] ([Ordinal], [ParentCollectionItemId], [School_DocumentId], [PeriodName]) VALUES (1, @collectionItemId, @documentId, 'Original');",
            new SqlParameter("@collectionItemId", collectionItemId),
            new SqlParameter("@documentId", documentId)
        );
        return documentId;
    }
}

[TestFixture]
[Category(MssqlCiShards.Shard4)]
public class Given_Mssql_CanonicalWriteObservation : MssqlCanonicalWriteObservationFixtureBase
{
    [TestCase(false, 0L)]
    [TestCase(true, 1L)]
    public async Task It_counts_real_trigger_deltas_without_a_result_set(
        bool changeIdentity,
        long expectedHistory
    )
    {
        long schoolDocumentId = await SeedSchoolWithAddressAsync();
        long historyBefore = await _database.ExecuteScalarAsync<long>(
            "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];"
        );
        await using SqlConnection connection = new(_database.ConnectionString);
        await connection.OpenAsync();

        await using MssqlCanonicalWriteCountObserver observer =
            await MssqlCanonicalWriteCountObserver.PrepareAsync(
                connection,
                new CanonicalWriteContext(
                    _fixture.MappingSet.Model.ConcreteResourcesInNameOrder[0].ResourceKey.Resource,
                    CanonicalWriteOperation.Put,
                    _fixture.MappingSet,
                    null
                ),
                new CanonicalWriteCapability(true, null),
                new SqlClientPoolClearing(),
                new CanonicalWriteTelemetry(NullLogger.Instance),
                CancellationToken.None
            );

        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new RelationalWriteSession(
            connection,
            transaction,
            canonicalWriteCountObserver: observer
        );
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await using (SqlCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = changeIdentity
                ? """
                    UPDATE [edfi].[School]
                    SET [SchoolId] = [SchoolId] + 1
                    WHERE [DocumentId] = @schoolDocumentId;
                    """
                : """
                    UPDATE [edfi].[SchoolAddress]
                    SET [City] = [City] + '-observed'
                    WHERE [School_DocumentId] = @schoolDocumentId;
                    """;
            command.Parameters.AddWithValue("@schoolDocumentId", schoolDocumentId);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(1, expectedHistory));
        result.Reason.Should().BeNull();
        await using (SqlCommand history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText = "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];";
            long historyAfter = (long)(await history.ExecuteScalarAsync())!;
            (historyAfter - historyBefore).Should().Be(expectedHistory);
        }
        await transaction.RollbackAsync();
    }

    [Test]
    public async Task It_clears_the_live_connections_exact_pool_when_disarming_fails()
    {
        var settings = new SqlConnectionStringBuilder(_database.ConnectionString)
        {
            PersistSecurityInfo = false,
        };
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        if (!settings.IntegratedSecurity && !string.IsNullOrEmpty(settings.Password))
        {
            new SqlConnectionStringBuilder(connection.ConnectionString).Password.Should().BeEmpty();
        }
        var poolClearing = new RecordingPoolClearing();
        var observer = await MssqlCanonicalWriteCountObserver.PrepareAsync(
            connection,
            new CanonicalWriteContext(
                _fixture.MappingSet.Model.ConcreteResourcesInNameOrder[0].ResourceKey.Resource,
                CanonicalWriteOperation.Put,
                _fixture.MappingSet,
                null
            ),
            new CanonicalWriteCapability(true, null),
            poolClearing,
            new CanonicalWriteTelemetry(NullLogger.Instance),
            CancellationToken.None
        );

        // An open local transaction makes a command without its transaction fail. Keep the
        // connection open so clearing happens before it could return to its pool.
        await using var transaction = await connection.BeginTransactionAsync();
        await observer.DisposeAsync();

        poolClearing.ClearedConnections.Should().ContainSingle().Which.Should().BeSameAs(connection);
        poolClearing.ClearedConnectionStrings.Should().BeEmpty();
        await transaction.RollbackAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task It_publishes_only_committed_counts_through_the_factory_and_capability_validator(
        bool commit
    )
    {
        long documentId = await SeedSchoolWithAddressAsync();
        long historyBefore = await _database.ExecuteScalarAsync<long>(
            "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];"
        );
        using var meter = new Meter("canonical-write-sqlserver-factory-test");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter == meter)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        var counts = new List<(string Instrument, long Value)>();
        var durations = new List<double>();
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, _, _) => counts.Add((instrument.Name, value))
        );
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => durations.Add(value));
        listener.Start();
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary(_database.ConnectionString));
        var factory = new MssqlRelationalWriteSessionFactory(
            async cancellationToken =>
            {
                var connection = new SqlConnection(_database.ConnectionString);
                await connection.OpenAsync(cancellationToken);
                return connection;
            },
            IsolationLevel.ReadCommitted,
            selection,
            telemetry: telemetry
        );
        var context = new CanonicalWriteContext(
            _fixture.MappingSet.Model.ConcreteResourcesInNameOrder[0].ResourceKey.Resource,
            CanonicalWriteOperation.Put,
            _fixture.MappingSet,
            null
        );

        await using (IRelationalWriteSession session = await factory.CreateAsync(context))
        {
            await using (
                DbCommand command = session.CreateCommand(
                    new RelationalCommand(
                        "UPDATE [edfi].[School] SET [SchoolId] = [SchoolId] + 1 WHERE [DocumentId] = @documentId;",
                        [new RelationalParameter("documentId", documentId)]
                    )
                )
            )
            {
                (await command.ExecuteNonQueryAsync()).Should().Be(1);
            }
            session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
            counts.Should().BeEmpty("counts must wait for commit acknowledgement");
            if (commit)
            {
                await session.CommitAsync();
                counts
                    .Should()
                    .Equal(
                        (CanonicalWriteTelemetry.StampUpdatesName, 1L),
                        (CanonicalWriteTelemetry.HistoryInsertsName, 1L)
                    );
            }
            else
            {
                await session.RollbackAsync();
                counts.Should().BeEmpty();
            }
        }

        durations.Should().ContainSingle();
        long historyAfter = await _database.ExecuteScalarAsync<long>(
            "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];"
        );
        (historyAfter - historyBefore).Should().Be(commit ? 1L : 0L);
    }

    private sealed class RecordingPoolClearing : ISqlServerPoolClearing
    {
        public List<SqlConnection> ClearedConnections { get; } = [];
        public List<string> ClearedConnectionStrings { get; } = [];

        public void ClearPool(string effectiveConnectionString)
        {
            ClearedConnectionStrings.Add(effectiveConnectionString);
            new SqlClientPoolClearing().ClearPool(effectiveConnectionString);
        }

        public void ClearPool(SqlConnection connection)
        {
            ClearedConnections.Add(connection);
            SqlConnection.ClearPool(connection);
        }
    }
}

[TestFixture]
[Explicit("Exploratory observation cost measurement; run on demand outside CI shards.")]
[NonParallelizable]
public class Given_Mssql_CanonicalWriteObservationCost : MssqlCanonicalWriteObservationFixtureBase
{
    private int _costSchoolId = 2_000_000;

    [Test]
    public async Task It_reports_observation_cost_for_nested_and_cascaded_writes()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == CanonicalWriteTelemetry.MeterName && instrument is Counter<long>)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { });
        listener.Start();
        await using var observedDatabase = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
            _fixture.GeneratedDdl
        );
        await using var unobservedDatabase = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
            _fixture.GeneratedDdl
        );
        await SetTrackingAsync(observedDatabase);
        await SetTrackingAsync(unobservedDatabase);

        await MeasureObservationCostAsync(
            "nested",
            CanonicalWriteOperation.Put,
            observedDatabase,
            unobservedDatabase,
            PrepareNestedWriteAsync,
            UpdateNestedWriteAsync
        );

        await observedDatabase.ResetAsync();
        await unobservedDatabase.ResetAsync();
        await SetTrackingAsync(observedDatabase);
        await SetTrackingAsync(unobservedDatabase);

        await MeasureObservationCostAsync(
            "cascade",
            CanonicalWriteOperation.Delete,
            observedDatabase,
            unobservedDatabase,
            _ => SeedSchoolWithAddressAsync(Interlocked.Increment(ref _costSchoolId)),
            DeleteSchoolAsync
        );
    }

    private static Task SetTrackingAsync(MssqlGeneratedDdlTestDatabase database) =>
        database.ExecuteNonQueryAsync(
            "UPDATE [dms].[DocumentCacheState] SET [ProjectionLifecycleState] = 'Tracking';"
        );

    private async Task MeasureObservationCostAsync(
        string scenario,
        CanonicalWriteOperation operation,
        MssqlGeneratedDdlTestDatabase observedDatabase,
        MssqlGeneratedDdlTestDatabase unobservedDatabase,
        Func<int, Task<long>> prepareAsync,
        Func<IRelationalWriteSession, long, int, Task> writeAsync
    )
    {
        const int warmups = 10;
        const int writesPerPair = 100;
        const int pairCount = 5;
        var observedFactory = CreateFactory(observedDatabase);
        var unobservedFactory = CreateFactory(unobservedDatabase);
        string observedEngineVersion = await observedDatabase.ExecuteScalarAsync<string>("SELECT @@VERSION;");
        string unobservedEngineVersion = await unobservedDatabase.ExecuteScalarAsync<string>(
            "SELECT @@VERSION;"
        );
        await TestContext.Progress.WriteLineAsync(
            $"scenario={scenario}; observed_engine={observedEngineVersion}; unobserved_engine={unobservedEngineVersion}; isolated_databases=true; reset_before_scenario=true; actual_round_trips=not_instrumented; lock_plan_comparison=not_captured"
        );
        var context = new CanonicalWriteContext(
            _fixture.MappingSet.Model.ConcreteResourcesInNameOrder[0].ResourceKey.Resource,
            operation,
            _fixture.MappingSet,
            DocumentCacheTargetKey.Create(string.Empty, 1)
        );
        var observed = new List<double>(pairCount * writesPerPair);
        var unobserved = new List<double>(pairCount * writesPerPair);
        long observedProtocolMessages = 0;
        long observedProtocolBytes = 0;
        long unobservedProtocolMessages = 0;
        long unobservedProtocolBytes = 0;

        foreach (bool observe in new[] { true, false })
        {
            for (var iteration = 0; iteration < warmups; iteration++)
            {
                long documentId = await PrepareForDatabaseAsync(observe, iteration);
                await MeasureOneAsync(observe, documentId, iteration, retainProtocolCounts: false);
            }
        }

        for (var pair = 0; pair < pairCount; pair++)
        {
            bool observedFirst = pair % 2 == 0;
            foreach (bool observe in observedFirst ? new[] { true, false } : new[] { false, true })
            {
                List<double> samples = observe ? observed : unobserved;
                for (var iteration = 0; iteration < writesPerPair; iteration++)
                {
                    int ordinal = warmups + pair * writesPerPair + iteration;
                    long documentId = await PrepareForDatabaseAsync(observe, ordinal);
                    samples.Add(
                        await MeasureOneAsync(observe, documentId, ordinal, retainProtocolCounts: true)
                    );
                }
            }
        }

        observed.Should().HaveCount(500);
        unobserved.Should().HaveCount(500);
        await WriteCostSamplesAsync(
            scenario,
            "observed",
            observed,
            observedProtocolMessages,
            observedProtocolBytes
        );
        await WriteCostSamplesAsync(
            scenario,
            "unobserved",
            unobserved,
            unobservedProtocolMessages,
            unobservedProtocolBytes
        );

        async Task<double> MeasureOneAsync(
            bool observe,
            long documentId,
            int iteration,
            bool retainProtocolCounts
        )
        {
            long started = Stopwatch.GetTimestamp();
            long messageCount = 0;
            long messageBytes = 0;
            await using (
                IRelationalWriteSession session = observe
                    ? await observedFactory.CreateAsync(context)
                    : await unobservedFactory.CreateAsync()
            )
            {
                SqlConnection connection = (SqlConnection)session.Connection;
                SqlInfoMessageEventHandler infoMessageHandler = (_, eventArgs) =>
                {
                    foreach (SqlError error in eventArgs.Errors)
                    {
                        if (error.Message.StartsWith("DMS1017|", StringComparison.Ordinal))
                        {
                            messageCount++;
                            messageBytes += Encoding.Unicode.GetByteCount(error.Message);
                        }
                    }
                };
                connection.InfoMessage += infoMessageHandler;
                try
                {
                    session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
                    await writeAsync(session, documentId, iteration);
                    await session.CommitAsync();
                }
                finally
                {
                    connection.InfoMessage -= infoMessageHandler;
                }
            }

            if (retainProtocolCounts)
            {
                if (observe)
                {
                    observedProtocolMessages += messageCount;
                    observedProtocolBytes += messageBytes;
                }
                else
                {
                    unobservedProtocolMessages += messageCount;
                    unobservedProtocolBytes += messageBytes;
                }
            }

            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        async Task<long> PrepareForDatabaseAsync(bool observe, int iteration)
        {
            MssqlGeneratedDdlTestDatabase previousDatabase = _database;
            _database = observe ? observedDatabase : unobservedDatabase;
            try
            {
                return await prepareAsync(iteration);
            }
            finally
            {
                _database = previousDatabase;
            }
        }

        MssqlRelationalWriteSessionFactory CreateFactory(MssqlGeneratedDdlTestDatabase database)
        {
            var selection = new DataStoreSelection();
            selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary(database.ConnectionString));
            return new MssqlRelationalWriteSessionFactory(
                async cancellationToken =>
                {
                    var connection = new SqlConnection(database.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    return connection;
                },
                IsolationLevel.ReadCommitted,
                selection
            );
        }
    }

    private Task<long> PrepareNestedWriteAsync(int iteration) =>
        SeedSchoolWithAddressAsync(Interlocked.Increment(ref _costSchoolId));

    private static async Task UpdateNestedWriteAsync(
        IRelationalWriteSession session,
        long documentId,
        int iteration
    )
    {
        await using var command = new SqlCommand(
            "UPDATE [edfi].[SchoolAddressPeriod] SET [PeriodName] = @periodName WHERE [School_DocumentId] = @documentId",
            (SqlConnection)session.Connection,
            (SqlTransaction)session.Transaction
        );
        command.Parameters.AddWithValue("@periodName", $"Changed-{iteration}");
        command.Parameters.AddWithValue("@documentId", documentId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1, "the nested value changes for each request");
    }

    private static async Task DeleteSchoolAsync(
        IRelationalWriteSession session,
        long documentId,
        int iteration
    )
    {
        await using var command = new SqlCommand(
            "DELETE FROM [dms].[Document] WHERE [DocumentId] = @documentId",
            (SqlConnection)session.Connection,
            (SqlTransaction)session.Transaction
        );
        command.Parameters.AddWithValue("@documentId", documentId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1, "the seeded graph is deleted");
    }

    private static async Task WriteCostSamplesAsync(
        string scenario,
        string mode,
        IReadOnlyList<double> samples,
        long protocolMessages,
        long protocolBytes
    )
    {
        var sorted = samples.Order().ToArray();
        string raw = string.Join(
            ",",
            samples.Select(value => value.ToString("F3", CultureInfo.InvariantCulture))
        );
        await TestContext.Progress.WriteLineAsync(
            $"scenario={scenario}; mode={mode}; n={samples.Count}; median_ms={sorted[sorted.Length / 2]:F3}; p95_ms={sorted[(int)Math.Ceiling(samples.Count * 0.95) - 1]:F3}; mean_ms={samples.Average():F3}; session_context_commands_per_write={(mode == "observed" ? 2 : 0)}; dms_protocol_messages={protocolMessages}; dms_protocol_bytes_utf16={protocolBytes}; dml_commands_per_write=1; actual_round_trips=not_instrumented; raw_ms={raw}"
        );
    }
}
