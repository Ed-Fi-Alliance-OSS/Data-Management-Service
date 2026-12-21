// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using EdFi.DmsConfigurationService.Backend.Jobs;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.Jobs;

public class JobDatabaseSessionTests
{
    // Real time only bounds hung tests. Capture the session outcome inside this guard so a guard failure
    // can never be mistaken for the timeout under test.
    private static readonly TimeSpan _hangGuard = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    private sealed class DeadlineClock : FakeTimeProvider
    {
        public TimeSpan? TimerDueTime { get; private set; }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            TimerDueTime = dueTime;
            return timer;
        }
    }

    /// <summary>Checks the ownership conditions at disposal, even if cleanup finishes before the test resumes.</summary>
    private sealed class RecordingConnection : DbConnection
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public Func<bool> CanDispose { get; set; } = () => true;

        public bool DisposedEarly { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "recording";

        public override string DataSource => "recording";

        public override string ServerVersion => "0";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposedEarly |= !CanDispose();
                Interlocked.Increment(ref _disposeCount);
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A session over a recording connection that collects every hand-over's cleanup.</summary>
    private sealed class SessionUnderTest
    {
        private readonly List<Task<JobDatabaseSessionCleanup>> _cleanups = [];

        public SessionUnderTest()
        {
            Session = new JobDatabaseSession(
                Connection,
                new JobDatabaseSessionHooks
                {
                    HandedOver = cleanup =>
                    {
                        lock (_cleanups)
                        {
                            _cleanups.Add(cleanup);
                        }
                    },
                }
            );
        }

        public RecordingConnection Connection { get; } = new();

        public JobDatabaseSession Session { get; }

        public DeadlineClock Clock { get; } = new();

        public int HandOverCount
        {
            get
            {
                lock (_cleanups)
                {
                    return _cleanups.Count;
                }
            }
        }

        public async Task<Exception?> ExpireAsync(Task pending, TimeSpan remaining)
        {
            // RunAsync registers the wait before yielding to the test.
            Clock.TimerDueTime.Should().Be(remaining);
            Clock.Advance(remaining - _tick);
            pending.IsCompleted.Should().BeFalse();
            HandOverCount.Should().Be(0);
            Connection.DisposeCount.Should().Be(0);

            Clock.Advance(_tick);
            Exception? thrown = await ThrownByAsync(() => pending).WaitAsync(_hangGuard);
            HandOverCount.Should().Be(1);
            Session.HandedOver.Should().BeTrue();
            return thrown;
        }

        public async Task<JobDatabaseSessionCleanup> CleanupAsync()
        {
            Task<JobDatabaseSessionCleanup> cleanup;
            lock (_cleanups)
            {
                cleanup = _cleanups.Single();
            }

            return await cleanup.WaitAsync(_hangGuard);
        }
    }

    private static async Task<Exception?> ThrownByAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    [TestFixture]
    public class Given_an_operation_that_finishes_within_its_deadline
    {
        private SessionUnderTest _subject = null!;
        private int _result;

        [SetUp]
        public async Task Setup()
        {
            _subject = new SessionUnderTest();
            TaskCompletionSource<int> operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> pending = _subject.Session.RunAsync(
                "Probe",
                _ => operation.Task,
                JobDeadline.Start(TimeSpan.FromSeconds(5), _subject.Clock),
                CancellationToken.None
            );
            try
            {
                pending.IsCompleted.Should().BeFalse();
                operation.SetResult(42);
                _result = await pending.WaitAsync(_hangGuard);
            }
            finally
            {
                operation.TrySetResult(42);
            }
        }

        [Test]
        public void It_returns_the_result() => _result.Should().Be(42);

        [Test]
        public void It_keeps_the_session_with_the_caller()
        {
            _subject.Session.HandedOver.Should().BeFalse();
            _subject.HandOverCount.Should().Be(0);
            _subject.Connection.DisposeCount.Should().Be(0);
        }
    }

    [TestFixture]
    public class Given_operations_that_are_not_admitted
    {
        private readonly Dictionary<
            string,
            (Exception? Thrown, bool Invoked, SessionUnderTest Subject)
        > _cases = [];

        [SetUp]
        public async Task Setup()
        {
            _cases.Clear();
            using CancellationTokenSource cancelled = new();
            await cancelled.CancelAsync();
            FakeTimeProvider clock = new();
            JobDeadline expired = JobDeadline.Start(TimeSpan.FromSeconds(1), clock);
            clock.Advance(TimeSpan.FromSeconds(1));
            JobDeadline live = JobDeadline.Start(TimeSpan.FromSeconds(5), clock);

            await Run("cancelled caller, synchronous operation", live, cancelled.Token, synchronous: true);
            await Run("cancelled caller, asynchronous operation", live, cancelled.Token, synchronous: false);
            await Run(
                "expired deadline, synchronous operation",
                expired,
                CancellationToken.None,
                synchronous: true
            );
            await Run(
                "expired deadline, asynchronous operation",
                expired,
                CancellationToken.None,
                synchronous: false
            );

            async Task Run(string name, JobDeadline deadline, CancellationToken token, bool synchronous)
            {
                SessionUnderTest subject = new();
                bool invoked = false;
                Exception? thrown = await ThrownByAsync(() =>
                    subject.Session.RunAsync(
                        "Probe",
                        async _ =>
                        {
                            invoked = true;
                            if (!synchronous)
                            {
                                await Task.Yield();
                            }

                            return 1;
                        },
                        deadline,
                        token
                    )
                );

                // A synchronous operation, the case WaitAsync cannot catch, returns a completed task.
                if (synchronous)
                {
                    thrown ??= await ThrownByAsync(() =>
                        subject.Session.RunAsync(
                            "Probe",
                            _ =>
                            {
                                invoked = true;
                                return Task.FromResult(1);
                            },
                            deadline,
                            token
                        )
                    );
                }

                _cases[name] = (thrown, invoked, subject);
            }
        }

        [Test]
        public void It_rejects_a_cancelled_caller_before_invoking_the_operation()
        {
            foreach (
                string name in new[]
                {
                    "cancelled caller, synchronous operation",
                    "cancelled caller, asynchronous operation",
                }
            )
            {
                _cases[name].Thrown.Should().BeAssignableTo<OperationCanceledException>(name);
                _cases[name].Invoked.Should().BeFalse(name);
            }
        }

        [Test]
        public void It_rejects_an_expired_deadline_before_invoking_the_operation()
        {
            foreach (
                string name in new[]
                {
                    "expired deadline, synchronous operation",
                    "expired deadline, asynchronous operation",
                }
            )
            {
                _cases[name].Thrown.Should().BeOfType<TimeoutException>(name);
                _cases[name].Invoked.Should().BeFalse(name);
            }
        }

        [Test]
        public void It_neither_hands_over_nor_releases_the_session()
        {
            foreach ((string name, (_, _, SessionUnderTest subject)) in _cases)
            {
                subject.HandOverCount.Should().Be(0, name);
                subject.Session.HandedOver.Should().BeFalse(name);
                subject.Connection.DisposeCount.Should().Be(0, name);
            }
        }
    }

    [TestFixture]
    public class Given_an_operation_whose_cancellation_callback_blocks
    {
        private SessionUnderTest _subject = null!;
        private Exception? _thrown;
        private JobDatabaseSessionCleanup _cleanup = null!;

        [SetUp]
        public async Task Setup()
        {
            _subject = new SessionUnderTest();
            TaskCompletionSource<int> operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource callbackEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseCallback = new();
            _subject.Connection.CanDispose = () =>
                operation.Task.IsCompleted && callbackEnded.Task.IsCompleted;

            JobDeadline deadline = JobDeadline.Start(TimeSpan.FromSeconds(5), _subject.Clock);
            _subject.Clock.Advance(TimeSpan.FromSeconds(1));
            Task<int> pending = _subject.Session.RunAsync(
                "Probe",
                token =>
                {
                    token.Register(() =>
                    {
                        callbackStarted.SetResult();
                        if (!releaseCallback.Wait(_hangGuard))
                        {
                            throw new TimeoutException("The test did not release the cancellation callback.");
                        }

                        callbackEnded.SetResult();
                    });
                    return operation.Task;
                },
                deadline,
                CancellationToken.None
            );

            try
            {
                _thrown = await _subject.ExpireAsync(pending, TimeSpan.FromSeconds(4));
                await callbackStarted.Task.WaitAsync(_hangGuard);
                operation.SetResult(0);
                callbackEnded.Task.IsCompleted.Should().BeFalse();
                _subject.Connection.DisposeCount.Should().Be(0);
            }
            finally
            {
                operation.TrySetResult(0);
                releaseCallback.Set();
            }

            _cleanup = await _subject.CleanupAsync();
            callbackEnded.Task.IsCompletedSuccessfully.Should().BeTrue();
        }

        [Test]
        public void It_returns_at_the_deadline_without_waiting_for_the_callback() =>
            _thrown.Should().BeOfType<TimeoutException>();

        [Test]
        public void It_hands_the_session_over_once() => _subject.HandOverCount.Should().Be(1);

        [Test]
        public void It_releases_the_connection_only_after_both_the_callback_and_the_operation_end()
        {
            _subject.Connection.DisposedEarly.Should().BeFalse();
            _subject.Connection.DisposeCount.Should().Be(1);
        }

        [Test]
        public void It_reports_that_neither_the_cancellation_nor_the_operation_failed() =>
            _cleanup.Should().Be(new JobDatabaseSessionCleanup(null, null));
    }

    [TestFixture]
    public class Given_an_operation_whose_cancellation_callback_throws
    {
        private readonly InvalidOperationException _callbackFailure = new("the cancellation callback failed");
        private SessionUnderTest _subject = null!;
        private Exception? _thrown;
        private JobDatabaseSessionCleanup _cleanup = null!;
        private Exception? _reuse;

        [SetUp]
        public async Task Setup()
        {
            _subject = new SessionUnderTest();
            TaskCompletionSource<int> operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _subject.Connection.CanDispose = () => operation.Task.IsCompleted;
            TimeSpan budget = TimeSpan.FromSeconds(5);
            Task<int> pending = _subject.Session.RunAsync(
                "Probe",
                token =>
                {
                    token.Register(() =>
                    {
                        callbackStarted.SetResult();
                        throw _callbackFailure;
                    });
                    return operation.Task;
                },
                JobDeadline.Start(budget, _subject.Clock),
                CancellationToken.None
            );

            try
            {
                _thrown = await _subject.ExpireAsync(pending, budget);
                await callbackStarted.Task.WaitAsync(_hangGuard);
                _subject.Connection.DisposeCount.Should().Be(0);
            }
            finally
            {
                operation.TrySetResult(0);
            }

            _cleanup = await _subject.CleanupAsync();

            // After the hand-over, the caller's own cleanup and any further use must not touch the session.
            JobDeadline next = JobDeadline.Start(budget, _subject.Clock);
            await _subject.Session.EndAsync(next, _ => Task.CompletedTask);
            _reuse = await ThrownByAsync(() =>
                _subject.Session.RunAsync("Probe", _ => Task.FromResult(0), next, CancellationToken.None)
            );
        }

        [Test]
        public void It_returns_the_timeout_at_the_deadline_rather_than_the_callback_failure() =>
            _thrown.Should().BeOfType<TimeoutException>();

        [Test]
        public void It_observes_the_callback_failure_in_cleanup() =>
            _cleanup
                .Cancellation.Should()
                .BeOfType<AggregateException>()
                .Which.InnerExceptions.Should()
                .ContainSingle()
                .Which.Should()
                .BeSameAs(_callbackFailure);

        [Test]
        public void It_releases_the_connection_once_after_the_operation_ends()
        {
            _subject.Connection.DisposedEarly.Should().BeFalse();
            _subject.Connection.DisposeCount.Should().Be(1);
        }

        [Test]
        public void It_keeps_the_session_with_cleanup()
        {
            _subject.HandOverCount.Should().Be(1);
            _subject.Session.HandedOver.Should().BeTrue();
            _reuse.Should().BeOfType<InvalidOperationException>();
        }
    }

    [TestFixture]
    public class Given_an_operation_abandoned_by_the_callers_token
    {
        private SessionUnderTest _subject = null!;
        private Exception? _thrown;
        private CancellationToken _callerToken;
        private bool _cancelledAfterHandOver;

        [SetUp]
        public async Task Setup()
        {
            _subject = new SessionUnderTest();
            using CancellationTokenSource caller = new();
            _callerToken = caller.Token;
            TaskCompletionSource<int> operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _subject.Connection.CanDispose = () => operation.Task.IsCompleted;
            JobDeadline deadline = JobDeadline.Start(TimeSpan.FromSeconds(5), _subject.Clock);
            Task<int> pending = _subject.Session.RunAsync(
                "Probe",
                token =>
                {
                    token.Register(() => cancelled.SetResult(_subject.Session.HandedOver));
                    return operation.Task;
                },
                deadline,
                _callerToken
            );

            try
            {
                pending.IsCompleted.Should().BeFalse();
                await caller.CancelAsync().WaitAsync(_hangGuard);
                _thrown = await ThrownByAsync(() => pending).WaitAsync(_hangGuard);
                _cancelledAfterHandOver = await cancelled.Task.WaitAsync(_hangGuard);
                deadline.Remaining.Should().Be(deadline.Budget);
                _subject.Connection.DisposeCount.Should().Be(0);
            }
            finally
            {
                operation.TrySetResult(0);
            }

            await _subject.CleanupAsync();
        }

        [Test]
        public void It_stops_waiting_when_the_caller_cancels() =>
            _thrown
                .Should()
                .BeAssignableTo<OperationCanceledException>()
                .Which.CancellationToken.Should()
                .Be(_callerToken);

        [Test]
        public void It_asks_the_pending_operation_to_cancel_from_cleanup()
        {
            _subject.HandOverCount.Should().Be(1);
            _cancelledAfterHandOver.Should().BeTrue();
            _subject.Connection.DisposedEarly.Should().BeFalse();
            _subject.Connection.DisposeCount.Should().Be(1);
        }
    }

    [TestFixture]
    public class Given_a_job_deadline
    {
        [Test]
        public void It_uses_system_time_for_both_public_construction_paths()
        {
            JobDeadline deadline = JobDeadline.Start(TimeSpan.FromSeconds(5));
            (long started, TimeSpan budget) = deadline;
            JobDeadline reconstructed = new(started, budget);

            deadline.Clock.Should().BeSameAs(TimeProvider.System);
            reconstructed.Clock.Should().BeSameAs(TimeProvider.System);
            reconstructed.Should().Be(deadline);
        }

        [Test]
        public async Task It_cancels_the_linked_token_when_the_caller_cancels_before_expiry()
        {
            using CancellationTokenSource caller = new();
            JobDeadline deadline = JobDeadline.Start(TimeSpan.FromSeconds(5), new FakeTimeProvider());
            using JobDeadlineCancellation cancellation = deadline.CreateCancellation(caller.Token);
            cancellation.Token.IsCancellationRequested.Should().BeFalse();

            await caller.CancelAsync();

            cancellation.Token.IsCancellationRequested.Should().BeTrue();
            deadline.Remaining.Should().Be(deadline.Budget);
        }
    }

    [TestFixture]
    public class Given_a_deadline_cancellation_whose_callback_throws
    {
        [Test]
        public void It_cancels_the_token_at_the_deadline_without_an_unhandled_exception()
        {
            FakeTimeProvider clock = new();
            JobDeadline deadline = JobDeadline.Start(TimeSpan.FromSeconds(3), clock);
            clock.Advance(TimeSpan.FromMilliseconds(1500));
            using JobDeadlineCancellation cancellation = deadline.CreateCancellation(CancellationToken.None);
            int callbacks = 0;
            cancellation.Token.Register(() =>
            {
                callbacks++;
                throw new InvalidOperationException("the callback failed");
            });

            deadline.CommandTimeoutSeconds.Should().Be(2);
            clock.Advance(TimeSpan.FromMilliseconds(1500) - _tick);
            deadline.Remaining.Should().Be(_tick);
            cancellation.IsCancellationRequested.Should().BeFalse();
            callbacks.Should().Be(0);

            // Fake time runs the timer inline, so a callback exception escaping the timer fails this test.
            clock.Advance(_tick);
            deadline.Expired.Should().BeTrue();
            deadline.CommandTimeoutSeconds.Should().Be(1);
            cancellation.IsCancellationRequested.Should().BeTrue();
            callbacks.Should().Be(1);
        }
    }
}
