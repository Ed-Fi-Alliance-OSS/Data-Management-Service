// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Postgresql;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_CanonicalWriteSessionFactories
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_does_not_cache_inflight_provider_cancellation_or_cancel_healthy_validation_waiters(
        bool invalidOperationCancellation
    )
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = A.Fake<DbDataReader>();
        A.CallTo(() => reader.ReadAsync(A<CancellationToken>._))
            .Invokes(() => started.TrySetResult())
            .Returns(reply.Task);
        var ownerConnection = new RecordingDbConnection(new RecordingDbCommand(reader));
        var waiterConnection = new RecordingDbConnection(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        var retryConnection = new RecordingDbConnection(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        var cache = new MssqlCanonicalWriteCapabilityCache();
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary("Server=localhost;Database=test"));
        var telemetry = new RecordingTelemetry();
        MssqlRelationalWriteSessionFactory Factory(RecordingDbConnection connection) =>
            new(
                _ => Task.FromResult<DbConnection>(connection),
                IsolationLevel.ReadCommitted,
                selection,
                cache,
                telemetry: telemetry
            );
        var context = CreateContext(SqlDialect.Mssql);
        Task<IRelationalWriteSession> owner = Factory(ownerConnection)
            .CreateAsync(context, cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task<IRelationalWriteSession> waiter = Factory(waiterConnection).CreateAsync(context);
            waiter.IsCompleted.Should().BeFalse("validation is shared until its owner finishes");
            await cancellation.CancelAsync();
            // SqlClient can fault a command with SqlException after an in-flight cancellation.
            reply.SetException(
                invalidOperationCancellation
                    ? new InvalidOperationException("Command canceled while validation was running.")
                    : SqlExceptionTestFactory.Create(11)
            );

            Func<Task> create = async () => await owner.WaitAsync(TimeSpan.FromSeconds(10));
            (await create.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should()
                .Be(cancellation.Token);
            ownerConnection.BeginTransactionCallCount.Should().Be(0);
            ownerConnection.DisposeCallCount.Should().Be(1);
            await using var healthySession = await waiter.WaitAsync(TimeSpan.FromSeconds(10));
            waiterConnection.BeginTransactionCallCount.Should().Be(1);
            waiterConnection.CreateCommandCallCount.Should().Be(0);
            await healthySession.CommitAsync();

            await using var retrySession = await Factory(retryConnection).CreateAsync(context);
            retryConnection
                .CreateCommandCallCount.Should()
                .Be(1, "cancellation must not start a shared failure cooldown");
            await retrySession.CommitAsync();
        }
        finally
        {
            reply.TrySetCanceled();
        }
    }

    [Test]
    public async Task It_releases_a_cancelled_waiters_connection_before_the_shared_validation_finishes()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = A.Fake<DbDataReader>();
        A.CallTo(() => reader.ReadAsync(A<CancellationToken>._))
            .Invokes(() => started.TrySetResult())
            .Returns(reply.Task);
        var ownerConnection = new RecordingDbConnection(new RecordingDbCommand(reader));
        var waiterConnection = new RecordingDbConnection(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        var cache = new MssqlCanonicalWriteCapabilityCache();
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary("Server=localhost;Database=test"));
        var telemetry = new RecordingTelemetry();
        MssqlRelationalWriteSessionFactory Factory(RecordingDbConnection connection) =>
            new(
                _ => Task.FromResult<DbConnection>(connection),
                IsolationLevel.ReadCommitted,
                selection,
                cache,
                telemetry: telemetry
            );
        var context = CreateContext(SqlDialect.Mssql);
        Task<IRelationalWriteSession> owner = Factory(ownerConnection).CreateAsync(context);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task<IRelationalWriteSession> waiter = Factory(waiterConnection)
                .CreateAsync(context, cancellation.Token);
            await cancellation.CancelAsync();
            Func<Task> wait = async () => await waiter.WaitAsync(TimeSpan.FromSeconds(10));
            (await wait.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should()
                .Be(cancellation.Token);
            waiterConnection.DisposeCallCount.Should().Be(1);
            waiterConnection.BeginTransactionCallCount.Should().Be(0);
            waiterConnection.CreateCommandCallCount.Should().Be(0);
            owner.IsCompleted.Should().BeFalse("the owner's database command is still running");
            ownerConnection.DisposeCallCount.Should().Be(0);
        }
        finally
        {
            reply.TrySetResult(false);
            await using var ownerSession = await owner.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_its_own_fatal_validation_failure_but_allows_a_healthy_cached_caller(
        bool cachedFailure
    )
    {
        SqlException failure = SqlExceptionTestFactory.Create(16, 20);
        var reader = A.Fake<DbDataReader>();
        A.CallTo(() => reader.ReadAsync(A<CancellationToken>._)).Throws(failure);
        var connection = new RecordingDbConnection(new RecordingDbCommand(reader));
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("ed-fi", "School"),
            CanonicalWriteOperation.Put,
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Mssql),
            null
        );
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=test");
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(target);
        var cache = new MssqlCanonicalWriteCapabilityCache();
        if (cachedFailure)
        {
            Func<Task> validate = async () =>
                await cache.GetOrValidateAsync(context, target, () => throw failure);
            await validate.Should().ThrowAsync<SqlException>();
        }
        var telemetry = A.Fake<ICanonicalWriteTelemetry>();
        A.CallTo(() => telemetry.IsCountCollectionEnabled).Returns(true);
        var factory = new MssqlRelationalWriteSessionFactory(
            _ => Task.FromResult<DbConnection>(connection),
            IsolationLevel.ReadCommitted,
            selection,
            cache,
            telemetry: telemetry
        );

        if (cachedFailure)
        {
            await using var session = await factory.CreateAsync(context);
            connection.BeginTransactionCallCount.Should().Be(1);
            connection.CreateCommandCallCount.Should().Be(0);
            await session.CommitAsync();
        }
        else
        {
            Func<Task> create = async () => await factory.CreateAsync(context);
            (await create.Should().ThrowAsync<SqlException>()).Which.Should().BeSameAs(failure);
            connection.BeginTransactionCallCount.Should().Be(0);
            connection.DisposeCallCount.Should().Be(1);
        }
    }

    [TestCase(SqlDialect.Pgsql, false)]
    [TestCase(SqlDialect.Pgsql, true)]
    [TestCase(SqlDialect.Mssql, false)]
    [TestCase(SqlDialect.Mssql, true)]
    public async Task It_preserves_setup_failures_only_when_the_write_connection_is_unusable(
        SqlDialect dialect,
        bool breaksConnection
    )
    {
        var connection = A.Fake<DbConnection>();
        var transaction = A.Fake<DbTransaction>();
        var command = A.Fake<DbCommand>();
        var failure = new ObservationDbException();
        var events = new List<string>();
        ConnectionState state = ConnectionState.Open;
        A.CallTo(() => connection.State).ReturnsLazily(() => state);
        A.CallTo(connection)
            .WithReturnType<DbCommand>()
            .Where(call => call.Method.Name == "CreateDbCommand")
            .Returns(command);
        A.CallTo(connection)
            .WithReturnType<ValueTask<DbTransaction>>()
            .Where(call => call.Method.Name == "BeginDbTransactionAsync")
            .ReturnsLazily(() =>
            {
                events.Add("begin");
                return new ValueTask<DbTransaction>(transaction);
            });
        A.CallTo(() => connection.DisposeAsync())
            .Invokes(() => events.Add("dispose"))
            .Returns(ValueTask.CompletedTask);

        Task<T> FailObservation<T>()
        {
            events.Add("observe");
            if (breaksConnection)
            {
                state = ConnectionState.Broken;
            }
            return Task.FromException<T>(failure);
        }

        A.CallTo(() => command.ExecuteNonQueryAsync(A<CancellationToken>._))
            .ReturnsLazily(() => FailObservation<int>());
        A.CallTo(command)
            .WithReturnType<Task<DbDataReader>>()
            .Where(call => call.Method.Name == "ExecuteDbDataReaderAsync")
            .ReturnsLazily(() => FailObservation<DbDataReader>());
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary("Server=localhost;Database=test"));
        var telemetry = new RecordingTelemetry();
        IRelationalWriteSessionFactory factory =
            dialect == SqlDialect.Pgsql
                ? new PostgresqlRelationalWriteSessionFactory(
                    _ => Task.FromResult(connection),
                    IsolationLevel.ReadCommitted,
                    telemetry
                )
                : new MssqlRelationalWriteSessionFactory(
                    _ => Task.FromResult(connection),
                    IsolationLevel.ReadCommitted,
                    selection,
                    telemetry: telemetry
                );

        if (breaksConnection)
        {
            Func<Task> create = async () => await factory.CreateAsync(CreateContext(dialect));
            (await create.Should().ThrowAsync<ObservationDbException>()).Which.Should().BeSameAs(failure);
            events.Should().Equal("observe", "dispose");
        }
        else
        {
            await using var session = await factory.CreateAsync(CreateContext(dialect));
            events.Should().Equal("observe", "begin");
            await session.CommitAsync();
            telemetry.UnavailableReasons.Should().ContainSingle();
            telemetry.PublishedCounts.Should().BeEmpty();
        }
    }

    [Test]
    public async Task It_preserves_observation_context_and_noop_kind_through_recording_decorators()
    {
        using var meter = new Meter("canonical-write-decorator-test");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (
                instrument.Meter == meter
                && instrument.Name == CanonicalWriteTelemetry.TransactionDurationName
            )
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        var durations = new List<KeyValuePair<string, object?>[]>();
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => durations.Add(tags.ToArray()));
        listener.Start();
        var connection = new RecordingDbConnection(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        var recorder = new RelationalWriteSessionCommandRecorder();
        IRelationalWriteSessionFactory factory = new RecordingRelationalWriteSessionFactory(
            new PostgresqlRelationalWriteSessionFactory(
                _ => Task.FromResult<DbConnection>(connection),
                IsolationLevel.ReadCommitted,
                new CanonicalWriteTelemetry(meter, NullLogger.Instance)
            ),
            recorder
        );

        await using (var session = await factory.CreateAsync(CreateContext(SqlDialect.Pgsql)))
        {
            session.SetCanonicalWriteKind(CanonicalWriteKind.NoOp);
            await session.RollbackAsync();
        }

        var tags = durations.Should().ContainSingle().Subject.ToDictionary(tag => tag.Key, tag => tag.Value);
        tags["resource"].Should().Be("ed-fi.School");
        tags["operation"].Should().Be("put");
        tags["outcome"].Should().Be("rolled_back");
        tags["write_kind"].Should().Be("noop");
        recorder.ShouldHaveTransactionBoundary(1, 0, 1);
    }

    [TestCase(SqlDialect.Pgsql, true)]
    [TestCase(SqlDialect.Mssql, true)]
    [TestCase(SqlDialect.Pgsql, false)]
    [TestCase(SqlDialect.Mssql, false)]
    public async Task It_skips_observation_commands_without_a_row_counter_listener(
        SqlDialect dialect,
        bool collectDuration
    )
    {
        using var meter = new Meter("canonical-write-factory-test");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (
                collectDuration
                && instrument.Meter == meter
                && instrument.Name == CanonicalWriteTelemetry.TransactionDurationName
            )
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        var durations = new List<double>();
        var kinds = new List<object?>();
        listener.SetMeasurementEventCallback<double>(
            (_, value, tags, _) =>
            {
                durations.Add(value);
                kinds.Add(tags.ToArray().Single(tag => tag.Key == "write_kind").Value);
            }
        );
        listener.Start();
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        var connection = new RecordingDbConnection(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary("Server=localhost;Database=test"));
        IRelationalWriteSessionFactory factory =
            dialect == SqlDialect.Pgsql
                ? new PostgresqlRelationalWriteSessionFactory(
                    _ => Task.FromResult<DbConnection>(connection),
                    IsolationLevel.ReadCommitted,
                    telemetry
                )
                : new MssqlRelationalWriteSessionFactory(
                    _ => Task.FromResult<DbConnection>(connection),
                    IsolationLevel.ReadCommitted,
                    selection,
                    telemetry: telemetry
                );
        var context = CreateContext(dialect);

        await using (IRelationalWriteSession session = await factory.CreateAsync(context))
        {
            await session.CommitAsync();
        }

        connection.CreateCommandCallCount.Should().Be(0);
        connection.LastTransaction!.CommitCallCount.Should().Be(1);
        durations.Should().HaveCount(collectDuration ? 1 : 0);
        if (collectDuration)
        {
            kinds.Should().Equal("applied");
        }
    }

    [TestCase(IsolationLevel.ReadCommitted, false)]
    [TestCase(IsolationLevel.RepeatableRead, false)]
    [TestCase(IsolationLevel.Serializable, false)]
    [TestCase(IsolationLevel.ReadCommitted, true)]
    [TestCase(IsolationLevel.RepeatableRead, true)]
    [TestCase(IsolationLevel.Serializable, true)]
    public async Task It_flushes_pending_counts_before_begin_without_observing_the_write_snapshot(
        IsolationLevel isolationLevel,
        bool histogramOnly
    )
    {
        using var meter = new Meter("canonical-write-baseline-test");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (
                instrument.Meter == meter
                && (
                    histogramOnly
                        ? instrument.Name == CanonicalWriteTelemetry.StampUpdatesPerTransactionName
                        : instrument is Counter<long>
                )
            )
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        var counts = new List<(string Instrument, long Value)>();
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, _, _) => counts.Add((instrument.Name, value))
        );
        listener.Start();
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        CanonicalWriteCounts pending = new(4, 7);
        var reader = A.Fake<DbDataReader>();
        A.CallTo(() => reader.ReadAsync(A<CancellationToken>._)).Returns(true);
        A.CallTo(() => reader.IsDBNullAsync(A<int>._, A<CancellationToken>._)).Returns(false);
        A.CallTo(() => reader.GetBoolean(A<int>._)).Returns(true);
        A.CallTo(() => reader.GetInt64(2)).ReturnsLazily(() => pending.StampUpdates);
        A.CallTo(() => reader.GetInt64(3)).ReturnsLazily(() => pending.HistoryInserts);
        var connection = new RecordingDbConnection(new RecordingDbCommand(reader), (current, isolation) =>
        {
            // Model ReadyForQuery flushing the pending counts before BEGIN.
            // Preparation must execute only the autocommit flush, with no in-transaction read.
            pending.Should().Be(new CanonicalWriteCounts(4, 7));
            pending = new CanonicalWriteCounts(0, 0);
            current.CreateCommandCallCount.Should().Be(1);
            current.Command.CommandText.Should().Be("SELECT pg_catalog.pg_stat_force_next_flush();");
            current.Command.Transaction.Should().BeNull();
            current.Command.ExecuteNonQueryCallCount.Should().Be(1);
            current.Command.ExecuteReaderCallCount.Should().Be(0);
            return new RecordingDbTransaction(current, isolation);
        });
        var factory = new PostgresqlRelationalWriteSessionFactory(
            _ => Task.FromResult<DbConnection>(connection),
            isolationLevel,
            telemetry
        );

        await using var session = await factory.CreateAsync(CreateContext(SqlDialect.Pgsql));

        connection.Command.ExecuteReaderCallCount.Should().Be(0);
        connection
            .CreateCommandCallCount.Should()
            .Be(1, "no observation may fix the snapshot before business work");
        pending = new CanonicalWriteCounts(1, 1);
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await session.CommitAsync();

        if (histogramOnly)
        {
            counts.Should().Equal((CanonicalWriteTelemetry.StampUpdatesPerTransactionName, 1L));
        }
        else
        {
            counts
                .Should()
                .Equal(
                    (CanonicalWriteTelemetry.StampUpdatesName, 1L),
                    (CanonicalWriteTelemetry.HistoryInsertsName, 1L)
                );
        }
        connection.Command.ExecuteReaderCallCount.Should().Be(1);
        connection.Command.Transaction.Should().BeSameAs(connection.LastTransaction);
        connection.LastTransaction!.CommitCallCount.Should().Be(1);
    }

    [TestCase("MissingInventory")]
    [TestCase("InvalidDefinition")]
    [TestCase("MetadataUnavailable")]
    public async Task It_preserves_the_sql_server_capability_reason_after_a_successful_commit(
        string unavailableReason
    )
    {
        var reason = Enum.Parse<CanonicalWriteUnavailableReason>(unavailableReason);
        CanonicalWriteContext context = CreateContext(SqlDialect.Mssql);
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=test");
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(target);
        var cache = new MssqlCanonicalWriteCapabilityCache();
        await cache.GetOrValidateAsync(context, target, () =>
            Task.FromResult(new CanonicalWriteCapability(false, reason))
        );
        var connection = new RecordingDbConnection(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        var telemetry = new RecordingTelemetry();
        var factory = new MssqlRelationalWriteSessionFactory(
            _ => Task.FromResult<DbConnection>(connection),
            IsolationLevel.ReadCommitted,
            selection,
            cache,
            telemetry: telemetry
        );

        await using var session = await factory.CreateAsync(context);
        telemetry
            .UnavailableReasons.Should()
            .BeEmpty("capability validation does not publish counts before commit");
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await session.CommitAsync();

        connection.CreateCommandCallCount.Should().Be(0);
        connection.LastTransaction!.CommitCallCount.Should().Be(1);
        telemetry.UnavailableReasons.Should().Equal(reason);
        telemetry.PublishedCounts.Should().BeEmpty();
    }

    private sealed class ObservationDbException : DbException;

    private sealed class RecordingTelemetry : ICanonicalWriteTelemetry
    {
        public List<CanonicalWriteUnavailableReason> UnavailableReasons { get; } = [];
        public List<CanonicalWriteCounts> PublishedCounts { get; } = [];

        public bool IsCountCollectionEnabled => true;

        public void RecordDuration(
            CanonicalWriteContext context,
            CanonicalWriteKind kind,
            CanonicalWriteOutcome outcome,
            TimeSpan elapsed
        ) => _ = elapsed;

        public void RecordCommittedCounts(CanonicalWriteContext context, CanonicalWriteCounts counts) =>
            PublishedCounts.Add(counts);

        public void RecordUnavailable(
            CanonicalWriteContext context,
            CanonicalWriteUnavailableReason reason
        ) => UnavailableReasons.Add(reason);
    }

    private static CanonicalWriteContext CreateContext(SqlDialect dialect) =>
        new(
            new QualifiedResourceName("ed-fi", "School"),
            CanonicalWriteOperation.Put,
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(dialect),
            null
        );
}
