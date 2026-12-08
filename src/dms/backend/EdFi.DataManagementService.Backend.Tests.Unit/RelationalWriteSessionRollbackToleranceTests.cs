// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// Covers the narrow case where the server has already rolled a transaction back, so a client-side rollback
/// could only throw over an already-mapped database failure. Both preconditions are required, the decision
/// is a pre-check rather than a catch, and every other failure still propagates.
/// </summary>
[TestFixture]
public class Given_A_Relational_Write_Session_Rolling_Back
{
    [Test]
    public async Task It_skips_the_physical_rollback_when_a_failure_was_reported_and_the_probe_proves_completion()
    {
        var transaction = new FakeDbTransaction();
        await using var session = CreateSession(transaction, AlwaysCompletedProbe.Instance);
        session.ReportDatabaseFailure(new FakeDbException());

        await session.RollbackAsync();

        transaction.RollbackCount.Should().Be(0);
    }

    [Test]
    public async Task It_treats_a_tolerated_rollback_as_the_terminal_state()
    {
        var transaction = new FakeDbTransaction();
        await using var session = CreateSession(transaction, AlwaysCompletedProbe.Instance);
        session.ReportDatabaseFailure(new FakeDbException());
        await session.RollbackAsync();

        // Idempotent, and still not committable: tolerating the rollback must not make the session look
        // like it could go on to commit.
        await session.RollbackAsync();
        var commit = async () => await session.CommitAsync();

        transaction.RollbackCount.Should().Be(0);
        transaction.CommitCount.Should().Be(0);
        await commit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot commit*");
    }

    [Test]
    public async Task It_performs_the_physical_rollback_when_the_probe_reports_the_transaction_is_live()
    {
        var transaction = new FakeDbTransaction();
        await using var session = CreateSession(transaction, NeverCompletedProbe.Instance);
        session.ReportDatabaseFailure(new FakeDbException());

        await session.RollbackAsync();

        transaction.RollbackCount.Should().Be(1);
    }

    [Test]
    public async Task It_performs_the_physical_rollback_when_no_failure_was_reported()
    {
        var transaction = new FakeDbTransaction
        {
            RollbackException = new InvalidOperationException("zombie"),
        };
        await using var session = CreateSession(transaction, AlwaysCompletedProbe.Instance);

        var act = async () => await session.RollbackAsync();

        // A detached transaction alone must not buy tolerance. Without a reported database failure the
        // rollback is attempted and whatever it throws surfaces.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("zombie");
        transaction.RollbackCount.Should().Be(1);
    }

    [Test]
    public async Task It_performs_the_physical_rollback_on_an_ordinary_session()
    {
        var transaction = new FakeDbTransaction();
        await using var session = CreateSession(transaction);

        await session.RollbackAsync();
        await session.RollbackAsync();

        transaction.RollbackCount.Should().Be(1);
    }

    [Test]
    public async Task It_never_tolerates_when_no_probe_is_supplied()
    {
        var transaction = new FakeDbTransaction
        {
            RollbackException = new InvalidOperationException("zombie"),
        };
        await using var session = CreateSession(transaction);
        session.ReportDatabaseFailure(new FakeDbException());

        var act = async () => await session.RollbackAsync();

        // The default is never-tolerant, which is what keeps PostgreSQL behavior identical: an aborted
        // PostgreSQL transaction always accepts a real rollback.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("zombie");
        transaction.RollbackCount.Should().Be(1);
    }

    [Test]
    public async Task It_propagates_an_unrelated_invalid_operation_failure_from_the_rollback()
    {
        var transaction = new FakeDbTransaction
        {
            RollbackException = new InvalidOperationException("something else entirely"),
        };
        await using var session = CreateSession(transaction, NeverCompletedProbe.Instance);
        session.ReportDatabaseFailure(new FakeDbException());

        var act = async () => await session.RollbackAsync();

        // Nothing is caught, so an unrelated invalid-operation failure cannot be absorbed.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("something else entirely");
    }

    [Test]
    public async Task It_propagates_a_cancellation_from_the_rollback()
    {
        var transaction = new FakeDbTransaction
        {
            RollbackException = new OperationCanceledException("cancelled"),
        };
        await using var session = CreateSession(transaction, AlwaysCompletedProbe.Instance);

        var act = async () => await session.RollbackAsync(new CancellationToken(true));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task It_propagates_a_connection_failure_from_the_rollback()
    {
        var transaction = new FakeDbTransaction { RollbackException = new FakeDbException() };
        await using var session = CreateSession(transaction, NeverCompletedProbe.Instance);
        session.ReportDatabaseFailure(new FakeDbException());

        var act = async () => await session.RollbackAsync();

        await act.Should().ThrowAsync<FakeDbException>();
    }

    [Test]
    public async Task It_keeps_rejecting_a_rollback_after_a_commit()
    {
        var transaction = new FakeDbTransaction();
        await using var session = CreateSession(transaction, AlwaysCompletedProbe.Instance);
        await session.CommitAsync();
        session.ReportDatabaseFailure(new FakeDbException());

        var act = async () => await session.RollbackAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot roll back*");
    }

    [Test]
    public async Task It_keeps_rejecting_both_operations_after_disposal()
    {
        var transaction = new FakeDbTransaction();
        var session = CreateSession(transaction, AlwaysCompletedProbe.Instance);
        session.ReportDatabaseFailure(new FakeDbException());
        await session.DisposeAsync();

        var rollback = async () => await session.RollbackAsync();
        var commit = async () => await session.CommitAsync();

        await rollback.Should().ThrowAsync<ObjectDisposedException>();
        await commit.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Test]
    public void It_rejects_a_null_reported_failure()
    {
        var session = CreateSession(new FakeDbTransaction(), AlwaysCompletedProbe.Instance);

        var act = () => session.ReportDatabaseFailure(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Test]
    public async Task It_passes_the_connection_transaction_and_reported_failure_to_the_probe()
    {
        var transaction = new FakeDbTransaction();
        var connection = new FakeDbConnection();
        transaction.Connection = connection;
        var reportedFailure = new FakeDbException();
        var probe = new RecordingProbe();
        await using var session = new RelationalWriteSession(connection, transaction, probe);
        session.ReportDatabaseFailure(reportedFailure);

        await session.RollbackAsync();

        // The probe cannot exclude a connection-level fault without all three pieces of evidence.
        probe.Connection.Should().BeSameAs(connection);
        probe.Transaction.Should().BeSameAs(transaction);
        probe.ReportedFailure.Should().BeSameAs(reportedFailure);
    }

    [Test]
    public async Task It_uses_the_most_recently_reported_failure()
    {
        var transaction = new FakeDbTransaction();
        var probe = new RecordingProbe();
        await using var session = CreateSession(transaction, probe);
        session.ReportDatabaseFailure(new FakeDbException());
        var latestFailure = new FakeDbException();
        session.ReportDatabaseFailure(latestFailure);

        await session.RollbackAsync();

        probe.ReportedFailure.Should().BeSameAs(latestFailure);
    }

    [Test]
    public async Task It_publishes_counts_after_commit_and_disarms_before_connection_and_lease_disposal()
    {
        List<string> events = [];
        var commitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction = new FakeDbTransaction(events, commitStarted, releaseCommit);
        var connection = new FakeDbConnection(events);
        transaction.Connection = connection;
        var observer = new RecordingCanonicalWriteObserver(events);
        var telemetry = new RecordingCanonicalWriteTelemetry(events);
        var attempt = new CanonicalWriteAttempt(null!, telemetry, TimeProvider.System);
        attempt.BeginStarting();
        var lease = new RecordingLease(events);
        var session = new RelationalWriteSession(
            connection,
            transaction,
            ownedLease: lease,
            canonicalWriteAttempt: attempt,
            canonicalWriteCountObserver: observer
        );
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);

        try
        {
            Task commitTask = session.CommitAsync();
            try
            {
                await commitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                observer.CompleteCallCount.Should().Be(1);
                telemetry.PublishedCounts.Should().BeFalse();
            }
            finally
            {
                releaseCommit.TrySetResult();
                await commitTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            telemetry.PublishedCounts.Should().BeTrue();
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }

        events
            .Should()
            .ContainInOrder(
                "observe",
                "commit-start",
                "commit-ack",
                "duration",
                "counts",
                "disarm",
                "connection-dispose",
                "lease-dispose"
            );
    }

    [Test]
    public async Task It_does_not_commit_when_observation_cannot_recover_transaction_health()
    {
        List<string> events = [];
        var transaction = new FakeDbTransaction(events);
        var connection = new FakeDbConnection(events);
        transaction.Connection = connection;
        var failure = new FakeDbException();
        var observer = new RecordingCanonicalWriteObserver(events) { Failure = failure };
        var telemetry = new RecordingCanonicalWriteTelemetry(events);
        var attempt = new CanonicalWriteAttempt(null!, telemetry, TimeProvider.System);
        attempt.BeginStarting();
        await using var session = new RelationalWriteSession(
            connection,
            transaction,
            canonicalWriteAttempt: attempt,
            canonicalWriteCountObserver: observer
        );
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);

        Func<Task> commit = () => session.CommitAsync();
        (await commit.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(failure);
        await session.RollbackAsync();

        transaction.CommitCount.Should().Be(0);
        transaction.RollbackCount.Should().Be(1);
        telemetry.PublishedCounts.Should().BeFalse();
        telemetry.Outcomes.Should().Equal(CanonicalWriteOutcome.CompletionFailed);
        events.Should().ContainInOrder("observe", "duration");
    }

    [Test]
    public async Task It_records_abandoned_duration_after_transaction_disposal_finishes()
    {
        List<string> events = [];
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction = new FakeDbTransaction(events)
        {
            DisposeStarted = disposeStarted,
            ReleaseDispose = releaseDispose,
        };
        var connection = new FakeDbConnection(events);
        transaction.Connection = connection;
        var telemetry = new RecordingCanonicalWriteTelemetry(events);
        var attempt = new CanonicalWriteAttempt(null!, telemetry, TimeProvider.System);
        attempt.BeginStarting();
        var session = new RelationalWriteSession(connection, transaction, canonicalWriteAttempt: attempt);

        Task dispose = session.DisposeAsync().AsTask();
        try
        {
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            telemetry.Outcomes.Should().BeEmpty();
        }
        finally
        {
            releaseDispose.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(10));
        }
#pragma warning disable S3966 // Repeated disposal verifies that an abandoned attempt is recorded only once.
        await session.DisposeAsync();
#pragma warning restore S3966

        telemetry.Outcomes.Should().Equal(CanonicalWriteOutcome.Abandoned);
        telemetry.PublishedCounts.Should().BeFalse();
        events.Should().ContainInOrder("transaction-dispose", "duration", "connection-dispose");
    }

    private static RelationalWriteSession CreateSession(
        FakeDbTransaction transaction,
        IRelationalTransactionStateProbe? probe = null
    )
    {
        var connection = new FakeDbConnection();
        transaction.Connection = connection;

        return new RelationalWriteSession(connection, transaction, probe);
    }

    private sealed class AlwaysCompletedProbe : IRelationalTransactionStateProbe
    {
        public static readonly AlwaysCompletedProbe Instance = new();

        public bool IsAlreadyCompleted(
            DbConnection connection,
            DbTransaction transaction,
            DbException reportedFailure
        ) => true;
    }

    private sealed class NeverCompletedProbe : IRelationalTransactionStateProbe
    {
        public static readonly NeverCompletedProbe Instance = new();

        public bool IsAlreadyCompleted(
            DbConnection connection,
            DbTransaction transaction,
            DbException reportedFailure
        ) => false;
    }

    private sealed class RecordingProbe : IRelationalTransactionStateProbe
    {
        public DbConnection? Connection { get; private set; }

        public DbTransaction? Transaction { get; private set; }

        public DbException? ReportedFailure { get; private set; }

        public bool IsAlreadyCompleted(
            DbConnection connection,
            DbTransaction transaction,
            DbException reportedFailure
        )
        {
            Connection = connection;
            Transaction = transaction;
            ReportedFailure = reportedFailure;

            return true;
        }
    }

    private sealed class FakeDbException : DbException
    {
        public FakeDbException()
            : base("fake provider failure") { }
    }

    private sealed class FakeDbTransaction : DbTransaction
    {
        private readonly List<string>? _events;
        private readonly TaskCompletionSource? _commitStarted;
        private readonly TaskCompletionSource? _releaseCommit;

        public FakeDbTransaction(
            List<string>? events = null,
            TaskCompletionSource? commitStarted = null,
            TaskCompletionSource? releaseCommit = null
        )
        {
            _events = events;
            _commitStarted = commitStarted;
            _releaseCommit = releaseCommit;
        }

        public int RollbackCount { get; private set; }

        public TaskCompletionSource? DisposeStarted { get; init; }

        public TaskCompletionSource? ReleaseDispose { get; init; }

        public int CommitCount { get; private set; }

        public Exception? RollbackException { get; init; }

        public new DbConnection? Connection { get; set; }

        protected override DbConnection? DbConnection => Connection;

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        public override void Commit() => CommitCount++;

        public override async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitCount++;
            if (_events is not null)
            {
                _events.Add("commit-start");
            }

            _commitStarted?.SetResult();
            if (_releaseCommit is not null)
            {
                await _releaseCommit.Task.WaitAsync(cancellationToken);
            }

            _events?.Add("commit-ack");
        }

        public override void Rollback()
        {
            RollbackCount++;

            if (RollbackException is { } rollbackException)
            {
                throw rollbackException;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            DisposeStarted?.SetResult();
            if (ReleaseDispose is not null)
            {
                await ReleaseDispose.Task;
            }
            _events?.Add("transaction-dispose");
        }
    }

    private sealed class FakeDbConnection : DbConnection
    {
        private readonly List<string>? _events;

        public FakeDbConnection(List<string>? events = null) => _events = events;

        [AllowNull]
        public override string ConnectionString { get; set; } = "fake";

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "fake";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() { }

        public override void Open() { }

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        public override ValueTask DisposeAsync()
        {
            _events?.Add("connection-dispose");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingCanonicalWriteObserver(List<string> events) : ICanonicalWriteCountObserver
    {
        public Exception? Failure { get; init; }

        public int CompleteCallCount { get; private set; }

        public Task<CanonicalWriteCountObservation> CompleteAsync(
            IRelationalWriteSession session,
            CanonicalWriteKind kind,
            CancellationToken cancellationToken
        )
        {
            CompleteCallCount++;
            events.Add("observe");
            if (Failure is not null)
            {
                throw Failure;
            }
            return Task.FromResult(new CanonicalWriteCountObservation(new CanonicalWriteCounts(1, 2), null));
        }

        public ValueTask DisposeAsync()
        {
            events.Add("disarm");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingCanonicalWriteTelemetry(List<string> events) : ICanonicalWriteTelemetry
    {
        public bool IsCountCollectionEnabled => true;

        public List<CanonicalWriteOutcome> Outcomes { get; } = [];

        public bool PublishedCounts { get; private set; }

        public void RecordDuration(
            CanonicalWriteContext context,
            CanonicalWriteKind kind,
            CanonicalWriteOutcome outcome,
            TimeSpan elapsed
        )
        {
            Outcomes.Add(outcome);
            events.Add("duration");
        }

        public void RecordCommittedCounts(CanonicalWriteContext context, CanonicalWriteCounts counts)
        {
            PublishedCounts = true;
            events.Add("counts");
        }

        public void RecordUnavailable(
            CanonicalWriteContext context,
            CanonicalWriteUnavailableReason reason
        ) => _ = reason;
    }

    private sealed class RecordingLease(List<string> events) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            events.Add("lease-dispose");
            return ValueTask.CompletedTask;
        }
    }
}
