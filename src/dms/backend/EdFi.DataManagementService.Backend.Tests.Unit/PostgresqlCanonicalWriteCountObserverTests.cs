// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Postgresql;
using EdFi.DataManagementService.Backend.Tests.Common;
using FakeItEasy;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_PostgresqlCanonicalWriteCountObserver
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_propagates_cancellation_during_recovery_without_committing(bool providerCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        var recoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = A.Fake<DbConnection>();
        var transaction = A.Fake<DbTransaction>();
        A.CallTo(() => connection.State).Returns(ConnectionState.Open);
        A.CallTo(connection)
            .WithReturnType<DbCommand>()
            .Where(call => call.Method.Name == "CreateDbCommand")
            .ReturnsLazily(() =>
            {
                var command = A.Fake<DbCommand>();
                A.CallTo(() => command.ExecuteNonQueryAsync(A<CancellationToken>._))
                    .ReturnsLazily(() =>
                    {
                        if (
                            command.CommandText.StartsWith("ROLLBACK TO SAVEPOINT ", StringComparison.Ordinal)
                        )
                        {
                            recoveryStarted.TrySetResult();
                            return recovery.Task;
                        }
                        return Task.FromResult(0);
                    });
                A.CallTo(command)
                    .WithReturnType<Task<DbDataReader>>()
                    .Where(call => call.Method.Name == "ExecuteDbDataReaderAsync")
                    .ReturnsLazily(() => Task.FromException<DbDataReader>(new ObservationDbException()));
                return command;
            });
        var observer = new PostgresqlCanonicalWriteCountObserver(
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model
        );
        await observer.PrepareAsync(connection, cancellation.Token);
        await using var session = new RelationalWriteSession(
            connection,
            transaction,
            canonicalWriteCountObserver: observer
        );
        Task commit = session.CommitAsync(cancellation.Token);
        try
        {
            await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync();
            if (providerCancellation)
            {
                recovery.SetException(new ObservationDbException());
            }
            else
            {
                recovery.SetCanceled(cancellation.Token);
            }
            Func<Task> complete = async () => await commit.WaitAsync(TimeSpan.FromSeconds(10));
            (await complete.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should()
                .Be(cancellation.Token);
            A.CallTo(() => transaction.CommitAsync(A<CancellationToken>._)).MustNotHaveHappened();
        }
        finally
        {
            recovery.TrySetCanceled();
        }
    }

    [Test]
    public async Task It_recovers_a_count_decoding_failure_before_committing()
    {
        var reader = A.Fake<DbDataReader>();
        A.CallTo(() => reader.ReadAsync(A<CancellationToken>._)).Returns(true);
        A.CallTo(() => reader.IsDBNullAsync(A<int>._, A<CancellationToken>._)).Returns(false);
        A.CallTo(() => reader.GetBoolean(A<int>._)).Returns(true);
        A.CallTo(() => reader.GetInt64(2))
            .Throws(new InvalidCastException("Unexpected observation result type."));
        var connection = new RecordingDbConnection(new RecordingDbCommand(reader));
        var commands = new List<string>();
        var observer = new PostgresqlCanonicalWriteCountObserver(
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model
        );
        await observer.PrepareAsync(connection, CancellationToken.None);
        await using var session = new RelationalWriteSession(
            connection,
            await connection.BeginTransactionAsync()
        );
        var observedSession = A.Fake<IRelationalWriteSession>();
        A.CallTo(() => observedSession.CreateCommand(A<RelationalCommand>._))
            .ReturnsLazily(
                (RelationalCommand command) =>
                {
                    commands.Add(command.CommandText);
                    return session.CreateCommand(command);
                }
            );

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            observedSession,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );
        commands[^2].Should().StartWith("ROLLBACK TO SAVEPOINT ");
        commands[^1].Should().StartWith("RELEASE SAVEPOINT ");
        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
        await session.CommitAsync();
        connection.LastTransaction!.CommitCallCount.Should().Be(1);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task It_recovers_a_failed_ending_sample_or_propagates_when_recovery_fails(
        bool failRecovery,
        bool decodingFailure
    )
    {
        var model = CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model;
        var observer = new PostgresqlCanonicalWriteCountObserver(model);
        IRelationalWriteSession session = A.Fake<IRelationalWriteSession>();
        Exception failure = decodingFailure ? new InvalidCastException() : new ObservationDbException();
        var recoveryFailure = new ObservationDbException();
        var commands = new List<string>();
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._))
            .ReturnsLazily(
                (RelationalCommand command) =>
                {
                    commands.Add(command.CommandText);
                    if (command.CommandText.Contains("pg_stat_xact_all_tables", StringComparison.Ordinal))
                    {
                        throw failure;
                    }
                    if (
                        failRecovery
                        && command.CommandText.StartsWith("ROLLBACK TO SAVEPOINT ", StringComparison.Ordinal)
                    )
                    {
                        throw recoveryFailure;
                    }
                    return A.Fake<DbCommand>();
                }
            );

        var connection = new RecordingDbConnection(new RecordingDbCommand(A.Fake<DbDataReader>()));
        await observer.PrepareAsync(connection, CancellationToken.None);
        if (failRecovery)
        {
            Func<Task> complete = () =>
                observer.CompleteAsync(session, CanonicalWriteKind.Applied, CancellationToken.None);
            (await complete.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
            A.CallTo(() => session.ReportDatabaseFailure(failure as DbException ?? recoveryFailure))
                .MustHaveHappenedOnceExactly();
        }
        else
        {
            CanonicalWriteCountObservation result = await observer.CompleteAsync(
                session,
                CanonicalWriteKind.Applied,
                CancellationToken.None
            );
            result.Counts.Should().BeNull();
            result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
            commands[^2].Should().StartWith("ROLLBACK TO SAVEPOINT ");
            commands[^1].Should().StartWith("RELEASE SAVEPOINT ");
            A.CallTo(() => session.ReportDatabaseFailure(A<DbException>._)).MustNotHaveHappened();
        }
    }

    [Test]
    public async Task It_leaves_multiplexed_writes_unobserved_without_claiming_a_backend_baseline()
    {
        var observer = new PostgresqlCanonicalWriteCountObserver(
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model
        );
        await using var connection = new NpgsqlConnection("Host=localhost;Multiplexing=true");
        var session = A.Fake<IRelationalWriteSession>();

        await observer.PrepareAsync(connection, CancellationToken.None);
        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.MetadataUnavailable);
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task It_disables_counts_after_a_failed_pre_transaction_flush()
    {
        var observer = new PostgresqlCanonicalWriteCountObserver(
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model
        );
        var connection = A.Fake<DbConnection>();
        A.CallTo(() => connection.State).Returns(ConnectionState.Open);
        var command = A.Fake<DbCommand>();
        A.CallTo(connection)
            .WithReturnType<DbCommand>()
            .Where(call => call.Method.Name == "CreateDbCommand")
            .Returns(command);
        A.CallTo(() => command.ExecuteNonQueryAsync(A<CancellationToken>._))
            .Throws(new ObservationDbException());
        var session = A.Fake<IRelationalWriteSession>();

        await observer.PrepareAsync(connection, CancellationToken.None);
        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task It_propagates_pre_transaction_preparation_cancellation()
    {
        var observer = new PostgresqlCanonicalWriteCountObserver(
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model
        );
        var connection = A.Fake<DbConnection>();
        var command = A.Fake<DbCommand>();
        var cancellation = new OperationCanceledException();
        A.CallTo(connection)
            .WithReturnType<DbCommand>()
            .Where(call => call.Method.Name == "CreateDbCommand")
            .Returns(command);
        A.CallTo(() => command.ExecuteNonQueryAsync(A<CancellationToken>._)).Throws(cancellation);

        Func<Task> prepare = () => observer.PrepareAsync(connection, CancellationToken.None);

        (await prepare.Should().ThrowAsync<OperationCanceledException>())
            .Which.Should()
            .BeSameAs(cancellation);
    }

    [Test]
    public async Task It_propagates_observation_cancellation_without_recovering_or_committing()
    {
        var observer = new PostgresqlCanonicalWriteCountObserver(
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model
        );
        var session = A.Fake<IRelationalWriteSession>();
        var cancellation = new OperationCanceledException();
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._))
            .ReturnsLazily(
                (RelationalCommand command) =>
                {
                    if (command.CommandText.Contains("pg_stat_xact_all_tables", StringComparison.Ordinal))
                    {
                        throw cancellation;
                    }
                    return A.Fake<DbCommand>();
                }
            );

        var connection = new RecordingDbConnection(new RecordingDbCommand(A.Fake<DbDataReader>()));
        await observer.PrepareAsync(connection, CancellationToken.None);
        Func<Task> prepare = () =>
            observer.CompleteAsync(session, CanonicalWriteKind.Applied, CancellationToken.None);

        (await prepare.Should().ThrowAsync<OperationCanceledException>())
            .Which.Should()
            .BeSameAs(cancellation);
        A.CallTo(() =>
                session.CreateCommand(
                    A<RelationalCommand>.That.Matches(command =>
                        command.CommandText.StartsWith("ROLLBACK TO SAVEPOINT ", StringComparison.Ordinal)
                    )
                )
            )
            .MustNotHaveHappened();
        A.CallTo(() => session.CommitAsync(A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Test]
    public void It_subtracts_the_attempt_baseline_from_the_ending_statistics()
    {
        CanonicalWriteCountObservation result = PostgresqlCanonicalWriteCountObserver.Subtract(
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(4, 7), null),
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(6, 10), null)
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(2, 3));
        result.Reason.Should().BeNull();
    }

    [Test]
    public void It_marks_decreasing_statistics_as_unavailable()
    {
        CanonicalWriteCountObservation result = PostgresqlCanonicalWriteCountObserver.Subtract(
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(4, 7), null),
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(3, 8), null)
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
    }

    [Test]
    public void It_preserves_an_unavailable_baseline_reason()
    {
        CanonicalWriteCountObservation result = PostgresqlCanonicalWriteCountObserver.Subtract(
            new CanonicalWriteCountObservation(null, CanonicalWriteUnavailableReason.StatisticsDisabled),
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(6, 10), null)
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.StatisticsDisabled);
    }

    [Test]
    public async Task It_returns_known_zero_for_a_no_op_without_running_an_observation_query()
    {
        var model = CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model;
        var observer = new PostgresqlCanonicalWriteCountObserver(model);
        IRelationalWriteSession session = A.Fake<IRelationalWriteSession>();

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.NoOp,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(0, 0));
        result.Reason.Should().BeNull();
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._)).MustNotHaveHappened();
    }

    private sealed class ObservationDbException : DbException;
}
