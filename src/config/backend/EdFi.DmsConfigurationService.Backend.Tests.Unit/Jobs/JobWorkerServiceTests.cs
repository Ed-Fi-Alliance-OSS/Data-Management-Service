// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Threading.Channels;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning;
using EdFi.DmsConfigurationService.Backend.Jobs;
using EdFi.DmsConfigurationService.Backend.ManagedDataStores;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.Jobs;

/// <summary>A job row as <see cref="SimulatedJobTable"/> keeps it.</summary>
public sealed class SimulatedJob(long id)
{
    public long Id { get; } = id;
    public string JobId => $"job-{Id}";
    public string Status { get; set; } = JobStatuses.Pending;
    public int AttemptCount { get; set; }
    public long FencingToken { get; set; }
    public string? LeaseOwner { get; set; }
    public string? ErrorCode { get; set; }
    public TaskCompletionSource FirstClaimed { get; } = ScriptedLeaseRepository.NewSignal();
    public TaskCompletionSource FirstOutcomeWritten { get; } = ScriptedLeaseRepository.NewSignal();
}

/// <summary>
/// A lease repository that behaves like the table for the worker's purposes: claims take pending rows under the
/// limit in order, outcome writes move rows as D-4/D-6 do, and <c>Exhaust</c> ends pending rows at the limit.
/// </summary>
public sealed class SimulatedJobTable : IJobLeaseRepository
{
    public Task<JobWriteResult> FailManaged(
        long id,
        string owner,
        long fencingToken,
        ManagedDataStoreFailure failure,
        int? backoffSeconds,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("This worker simulation has no managed lifecycle rows.");

    private readonly object _sync = new();

    public List<SimulatedJob> Rows { get; } = [];

    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>The eligibility each sweep and claim received, recorded before the call is.</summary>
    public ConcurrentQueue<(string Call, JobClaimPolicy Policy)> Policies { get; } = new();

    /// <summary>The next this many claims throw, as a lost connection would.</summary>
    public int ClaimsThatThrow { get; set; }

    /// <summary>The next this many sweeps return <c>FailureUnknown</c>, as a repository that caught an error does.</summary>
    public int SweepsThatFail { get; set; }

    /// <summary>Committed managed successes the next sweep reports as completed rather than exhausted.</summary>
    public int SettledOnNextSweep { get; set; }

    public SimulatedJob Add(int attemptCount = 0)
    {
        lock (_sync)
        {
            SimulatedJob row = new(Rows.Count + 1)
            {
                AttemptCount = attemptCount,
                FencingToken = attemptCount,
            };
            Rows.Add(row);
            return row;
        }
    }

    public Task<JobClaimResult> ClaimNext(
        string owner,
        int leaseSeconds,
        int maxAttempts,
        JobClaimPolicy policy,
        CancellationToken cancellationToken
    )
    {
        Policies.Enqueue(("ClaimNext", policy));
        return ClaimNext(owner, leaseSeconds, maxAttempts, cancellationToken);
    }

    public Task<JobExhaustResult> Exhaust(
        int maxAttempts,
        JobErrorCode errorCode,
        JobClaimPolicy policy,
        CancellationToken cancellationToken
    )
    {
        Policies.Enqueue(("Exhaust", policy));
        return Exhaust(maxAttempts, errorCode, cancellationToken);
    }

    public Task<JobClaimResult> ClaimNext(
        string owner,
        int leaseSeconds,
        int maxAttempts,
        CancellationToken cancellationToken
    )
    {
        Calls.Enqueue("ClaimNext");
        lock (_sync)
        {
            if (ClaimsThatThrow > 0)
            {
                ClaimsThatThrow--;
                throw new InvalidOperationException("The connection was lost.");
            }

            SimulatedJob? row = Rows.Find(candidate =>
                candidate.Status == JobStatuses.Pending && candidate.AttemptCount < maxAttempts
            );
            if (row is null)
            {
                return Task.FromResult<JobClaimResult>(new JobClaimResult.NoneAvailable());
            }

            row.Status = JobStatuses.InProgress;
            row.AttemptCount++;
            row.FencingToken++;
            row.LeaseOwner = owner;
            row.FirstClaimed.TrySetResult();
            DateTime now = DateTime.UtcNow;
            return Task.FromResult<JobClaimResult>(
                new JobClaimResult.Claimed(
                    new ClaimedJob(
                        row.Id,
                        row.JobId,
                        null,
                        ExecutorHarness.JobType,
                        1,
                        """{"code":"a","number":1}""",
                        row.AttemptCount,
                        row.FencingToken,
                        owner,
                        now.AddSeconds(leaseSeconds),
                        now,
                        now,
                        now,
                        false
                    )
                )
            );
        }
    }

    public Task<JobExhaustResult> Exhaust(
        int maxAttempts,
        JobErrorCode errorCode,
        CancellationToken cancellationToken
    )
    {
        Calls.Enqueue("Exhaust");
        lock (_sync)
        {
            if (SweepsThatFail > 0)
            {
                SweepsThatFail--;
                return Task.FromResult<JobExhaustResult>(
                    new JobExhaustResult.FailureUnknown(
                        new JobFailureDiagnostic("Npgsql.PostgresException", "57014", "Exhaust")
                    )
                );
            }

            int exhausted = 0;
            foreach (
                SimulatedJob row in Rows.Where(row =>
                    row.Status == JobStatuses.Pending && row.AttemptCount >= maxAttempts
                )
            )
            {
                row.Status = JobStatuses.Error;
                row.ErrorCode = errorCode.Code;
                row.FencingToken++;
                exhausted++;
            }
            int settled = SettledOnNextSweep;
            SettledOnNextSweep = 0;
            return Task.FromResult<JobExhaustResult>(new JobExhaustResult.Success(exhausted, settled));
        }
    }

    public Task<JobWriteResult> Renew(
        long id,
        string owner,
        long fencingToken,
        int leaseSeconds,
        CancellationToken cancellationToken
    ) => Write(id, owner, fencingToken, _ => { });

    public Task<JobWriteResult> Complete(
        long id,
        string owner,
        long fencingToken,
        CancellationToken cancellationToken
    ) => Write(id, owner, fencingToken, row => row.Status = JobStatuses.Completed);

    public Task<JobWriteResult> FailTransient(
        long id,
        string owner,
        long fencingToken,
        int backoffSeconds,
        CancellationToken cancellationToken
    ) => Write(id, owner, fencingToken, row => row.Status = JobStatuses.Pending);

    public Task<JobWriteResult> FailTerminal(
        long id,
        string owner,
        long fencingToken,
        JobErrorCode errorCode,
        CancellationToken cancellationToken
    ) => Write(id, owner, fencingToken, row =>
        {
            row.Status = JobStatuses.Error;
            row.ErrorCode = errorCode.Code;
        });

    public Task<JobWriteResult> ReleaseToPending(
        long id,
        string owner,
        long fencingToken,
        CancellationToken cancellationToken
    )
    {
        Calls.Enqueue("ReleaseToPending");
        return Write(id, owner, fencingToken, row => row.Status = JobStatuses.Pending);
    }

    private Task<JobWriteResult> Write(long id, string owner, long fencingToken, Action<SimulatedJob> change)
    {
        lock (_sync)
        {
            SimulatedJob row = Rows.Single(candidate => candidate.Id == id);
            if (
                row.Status != JobStatuses.InProgress
                || row.LeaseOwner != owner
                || row.FencingToken != fencingToken
            )
            {
                return Task.FromResult<JobWriteResult>(new JobWriteResult.OwnershipLost());
            }

            change(row);
            if (row.Status != JobStatuses.InProgress)
            {
                row.LeaseOwner = null;
                row.FirstOutcomeWritten.TrySetResult();
            }
            return Task.FromResult<JobWriteResult>(new JobWriteResult.Success(null, DateTime.UtcNow));
        }
    }
}

/// <summary>A worker over a <see cref="SimulatedJobTable"/>, with the real executor and a fake clock.</summary>
public sealed class WorkerHarness : IDisposable
{
    private readonly ExecutorHarness _executor;
    private readonly HostedServiceProbe _time;
    private readonly Channel<string> _started = Channel.CreateUnbounded<string>();

    public WorkerHarness(
        SimulatedJobTable? table = null,
        int maxConcurrentJobs = 2,
        int maxAttempts = 5,
        JobClaimPolicy? policy = null,
        DmsDataStoreProvisionerReadiness? readiness = null
    )
    {
        Table = table ?? new SimulatedJobTable();
        if (readiness is null)
        {
            readiness = new DmsDataStoreProvisionerReadiness();
            readiness.Record(new DmsProvisionerReadiness.Ready("postgresql", DateTimeOffset.UnixEpoch));
        }
        Readiness = readiness;
        _executor = new ExecutorHarness(leaseRepository: Table);
        _time = new HostedServiceProbe(_executor.Time);
        _executor.Settings.MaxConcurrentJobs = maxConcurrentJobs;
        _executor.Settings.MaxAttempts = maxAttempts;
        _executor.Script.Run = async (context, _, token) =>
        {
            int now = Interlocked.Increment(ref _concurrent);
            InterlockedMax(ref _maximumConcurrent, now);
            try
            {
                Task execution = Handler(context, token);
                _started.Writer.TryWrite(context.JobId);
                await execution;
            }
            finally
            {
                Interlocked.Decrement(ref _concurrent);
            }
        };
        Worker = new JobWorkerService(
            Table,
            _executor.Executor,
            Options.Create(_executor.Settings),
            _time,
            Logger,
            policy ?? EdFi.DmsConfigurationService.Backend.Jobs.JobClaimPolicy.All,
            readiness
        );
    }

    private int _concurrent;
    private int _maximumConcurrent;

    public SimulatedJobTable Table { get; }
    public DmsDataStoreProvisionerReadiness Readiness { get; }
    public JobWorkerService Worker { get; }
    public CapturingLogger<JobWorkerService> Logger { get; } = new();
    public int MaximumConcurrent => Volatile.Read(ref _maximumConcurrent);

    /// <summary>What each execution's handler does; by default it runs until it is cancelled.</summary>
    public Func<JobExecutionContext, CancellationToken, Task> Handler { get; set; } =
        (_, token) => Task.Delay(Timeout.Infinite, token);

    public async Task StartAsync()
    {
        await Worker.StartAsync(CancellationToken.None);
        await WaitForPollAsync();
    }

    public Task<string> NextStartAsync() =>
        _started.Reader.ReadAsync().AsTask().WaitAsync(HostedServiceProbe.HangGuard);

    public Task WaitForPollAsync() => _time.WaitForTimerAsync(_executor.Settings.PollInterval);

    public Task AdvancePollAsync()
    {
        _time.AdvanceInterval(_executor.Settings.PollInterval, () => Table.Calls.Count);
        return WaitForPollAsync();
    }

    public Task StopAsync() => HostedServiceProbe.StopAsync(Worker);

    public void Dispose()
    {
        Worker.Dispose();
        _executor.Dispose();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}

public class JobWorkerServiceTests
{
    [TestFixture]
    public class Given_more_pending_jobs_than_the_concurrency_limit
    {
        private WorkerHarness _harness = null!;
        private string[] _initialJobs = [];
        private string _nextJob = "";
        private string[] _callsAtCapacity = [];

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness(maxConcurrentJobs: 2);
            for (int job = 0; job < 5; job++)
            {
                _harness.Table.Add();
            }

            Task thirdClaim = _harness.Table.Rows[2].FirstClaimed.Task;
            TaskCompletionSource finishFirst = ScriptedLeaseRepository.NewSignal();
            _harness.Handler = (context, token) =>
                context.JobId == "job-1"
                    ? finishFirst.Task.WaitAsync(token)
                    : Task.Delay(Timeout.Infinite, token);

            try
            {
                await _harness.StartAsync();
                _initialJobs = [await _harness.NextStartAsync(), await _harness.NextStartAsync()];
                await _harness.AdvancePollAsync();
                _callsAtCapacity = _harness.Table.Calls.ToArray();
                thirdClaim.IsCompleted.Should().BeFalse();
                _harness.Table.Rows.Take(2).Should().OnlyContain(row => row.Status == JobStatuses.InProgress);
                _harness.Table.Rows.Skip(2).Should().OnlyContain(row => row.Status == JobStatuses.Pending);
            }
            finally
            {
                finishFirst.TrySetResult();
            }

            // Completing one job must wake the worker and free exactly one slot before the next tick.
            await thirdClaim.WaitAsync(HostedServiceProbe.HangGuard);
            await _harness.WaitForPollAsync();
            _nextJob = await _harness.NextStartAsync();
        }

        [TearDown]
        public async Task TearDown()
        {
            await _harness.StopAsync();
            _harness.Dispose();
        }

        [Test]
        public void It_sweeps_again_at_capacity_without_claiming_more_work() =>
            _callsAtCapacity.Should().Equal("Exhaust", "ClaimNext", "ClaimNext", "Exhaust");

        [Test]
        public void It_claims_again_as_soon_as_an_execution_finishes()
        {
            // The first two run concurrently, so their handlers may start in either order.
            _initialJobs.Should().BeEquivalentTo("job-1", "job-2");
            _nextJob.Should().Be("job-3");
            _harness.Table.Rows[0].Status.Should().Be(JobStatuses.Completed);
            _harness.Table.Calls.Count(call => call == "ClaimNext").Should().Be(3);
            _harness.MaximumConcurrent.Should().Be(2);
        }
    }

    [TestFixture]
    public class Given_the_host_stopping_with_running_executions
    {
        private WorkerHarness _harness = null!;
        private int _claimsBeforeStop;

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness(maxConcurrentJobs: 2);
            SimulatedJob first = _harness.Table.Add();
            SimulatedJob second = _harness.Table.Add();
            _harness.Table.Add();
            TaskCompletionSource cancelled = ScriptedLeaseRepository.NewSignal();
            TaskCompletionSource finish = ScriptedLeaseRepository.NewSignal();
            _harness.Handler = async (context, token) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    if (context.JobId == first.JobId)
                    {
                        cancelled.TrySetResult();
                        await finish.Task;
                    }
                }
            };

            Task? stopping = null;
            try
            {
                await _harness.StartAsync();
                string[] running = [await _harness.NextStartAsync(), await _harness.NextStartAsync()];
                running.Should().BeEquivalentTo(first.JobId, second.JobId);
                _claimsBeforeStop = _harness.Table.Calls.Count(call => call == "ClaimNext");
                stopping = _harness.StopAsync();

                await Task.WhenAll(cancelled.Task, second.FirstOutcomeWritten.Task)
                    .WaitAsync(HostedServiceProbe.HangGuard);
                second.Status.Should().Be(JobStatuses.Pending);
                first.Status.Should().Be(JobStatuses.InProgress);
                stopping.IsCompleted.Should().BeFalse();
                _harness.Worker.ExecuteTask!.IsCompleted.Should().BeFalse();
            }
            finally
            {
                finish.TrySetResult();
                await (stopping ?? _harness.StopAsync());
            }
        }

        [TearDown]
        public void TearDown() => _harness.Dispose();

        [Test]
        public void It_stops_claiming_and_releases_owned_jobs_on_shutdown()
        {
            _harness.Table.Calls.Count(call => call == "ClaimNext").Should().Be(_claimsBeforeStop);
            _harness.Table.Calls.Count(call => call == "ReleaseToPending").Should().Be(2);
            _harness
                .Table.Rows.Take(2)
                .Should()
                .OnlyContain(row => row.Status == JobStatuses.Pending && row.AttemptCount == 1);
        }

        [Test]
        public void It_waits_for_every_execution_before_it_stops() =>
            _harness.Worker.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [TestFixture]
    public class Given_a_job_released_on_its_final_attempt
    {
        private WorkerHarness _harness = null!;

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness(maxAttempts: 3);
            _harness.Table.Add(attemptCount: 3);

            await _harness.StartAsync();
            await _harness.StopAsync();
        }

        [TearDown]
        public void TearDown() => _harness.Dispose();

        [Test]
        public void It_terminates_released_final_attempt_on_next_sweep()
        {
            _harness
                .Table.Rows.Single()
                .Should()
                .Match<SimulatedJob>(row =>
                    row.Status == JobStatuses.Error && row.ErrorCode == JobErrorCode.AttemptsExhausted.Code
                );
            _harness.Table.Calls.Should().Equal("Exhaust", "ClaimNext");
            _harness.MaximumConcurrent.Should().Be(0);
        }

        [Test]
        public void It_logs_the_sweep() =>
            _harness.Logger.Entries.Should().Contain(entry => entry.EventId.Name == "JobsExhausted");
    }

    [TestFixture]
    public class Given_repeated_shutdowns_during_one_job
    {
        private readonly List<int> _attemptsAfterEachShutdown = [];
        private SimulatedJobTable _table = null!;
        private int _executionsAfterTheLimit;

        [SetUp]
        public async Task Setup()
        {
            _attemptsAfterEachShutdown.Clear();
            _table = new SimulatedJobTable();
            _table.Add();
            for (int shutdown = 0; shutdown < 3; shutdown++)
            {
                using WorkerHarness harness = new(_table, maxAttempts: 3);
                await harness.StartAsync();
                (await harness.NextStartAsync()).Should().Be("job-1");
                await harness.StopAsync();
                _attemptsAfterEachShutdown.Add(_table.Rows.Single().AttemptCount);
            }

            using WorkerHarness last = new(_table, maxAttempts: 3);
            await last.StartAsync();
            await last.StopAsync();
            _table.Calls.Count(call => call == "Exhaust").Should().Be(4);
            _executionsAfterTheLimit = last.MaximumConcurrent;
        }

        [Test]
        public void It_keeps_attempt_count_across_repeated_shutdowns() =>
            _attemptsAfterEachShutdown.Should().Equal(1, 2, 3);

        [Test]
        public void It_exhausts_the_job_once_every_attempt_was_used()
        {
            _table.Rows.Single().Status.Should().Be(JobStatuses.Error);
            _executionsAfterTheLimit.Should().Be(0);
        }
    }

    [TestFixture]
    public class Given_a_claim_that_throws
    {
        private WorkerHarness _harness = null!;

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness();
            _harness.Table.ClaimsThatThrow = 1;
            SimulatedJob job = _harness.Table.Add();
            _harness.Handler = (_, _) => Task.CompletedTask;

            await _harness.StartAsync();
            _harness.Logger.Entries.Should().ContainSingle(entry => entry.EventId.Name == "WorkerPollFailed");
            job.Status.Should().Be(JobStatuses.Pending);
            await _harness.AdvancePollAsync();
            await job.FirstOutcomeWritten.Task.WaitAsync(HostedServiceProbe.HangGuard);
        }

        [TearDown]
        public async Task TearDown()
        {
            await _harness.StopAsync();
            _harness.Dispose();
        }

        [Test]
        public void It_completes_the_job_on_the_next_poll_without_faulting_the_service()
        {
            _harness.Worker.ExecuteTask!.IsFaulted.Should().BeFalse();
            _harness.Table.Rows.Single().Status.Should().Be(JobStatuses.Completed);
            _harness.Table.Calls.Count(call => call == "Exhaust").Should().Be(2);
        }

        [Test]
        public void It_logs_the_failure_by_type_chain_only() =>
            _harness
                .Logger.Entries.Single(entry => entry.EventId.Name == "WorkerPollFailed")
                .Should()
                .Match<LogEntry>(entry =>
                    (string?)entry.Field("ExceptionTypeChain") == "System.InvalidOperationException"
                    && !entry.Message.Contains("connection was lost")
                );
    }

    [TestFixture]
    public class Given_a_sweep_that_returns_a_failure
    {
        private WorkerHarness _harness = null!;
        private SimulatedJob _stranded = null!;
        private string _statusAfterTheFailedSweep = "";

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness(maxAttempts: 3);
            _harness.Table.SweepsThatFail = 1;
            _stranded = _harness.Table.Add(attemptCount: 3);

            await _harness.StartAsync();
            _harness.Logger.Entries.Should().ContainSingle(entry => entry.EventId.Name == "WorkerPollFailed");
            _statusAfterTheFailedSweep = _stranded.Status;
            await _harness.AdvancePollAsync();
        }

        [TearDown]
        public async Task TearDown()
        {
            await _harness.StopAsync();
            _harness.Dispose();
        }

        [Test]
        public void It_logs_the_sweep_failure_with_its_safe_diagnostic_fields() =>
            _harness
                .Logger.Entries.Single(entry => entry.EventId.Name == "WorkerPollFailed")
                .Should()
                .Match<LogEntry>(entry =>
                    (string?)entry.Field("Operation") == "Exhaust"
                    && (string?)entry.Field("ProviderErrorCode") == "57014"
                    && (string?)entry.Field("ExceptionTypeChain") == "Npgsql.PostgresException"
                );

        [Test]
        public void It_exhausts_the_stranded_job_on_a_later_poll()
        {
            _statusAfterTheFailedSweep.Should().Be(JobStatuses.Pending);
            _stranded.Status.Should().Be(JobStatuses.Error);
            _stranded.ErrorCode.Should().Be(JobErrorCode.AttemptsExhausted.Code);
            _harness.Worker.ExecuteTask!.IsFaulted.Should().BeFalse();
        }
    }

    [TestFixture]
    public class Given_a_sweep_that_completes_committed_managed_jobs
    {
        private WorkerHarness _harness = null!;

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness(maxAttempts: 3);
            _harness.Table.SettledOnNextSweep = 2;

            await _harness.StartAsync();
        }

        [TearDown]
        public async Task TearDown()
        {
            await _harness.StopAsync();
            _harness.Dispose();
        }

        [Test]
        public void It_reports_them_as_completed_not_exhausted()
        {
            _harness
                .Logger.Entries.Single(entry => entry.EventId.Name == "ManagedJobsSettled")
                .Should()
                .Match<LogEntry>(entry =>
                    entry.Level == LogLevel.Information && Equals(entry.Field("Count"), 2)
                );
            _harness.Logger.Entries.Should().NotContain(entry => entry.EventId.Name == "JobsExhausted");
        }
    }

    [TestFixture]
    public class Given_an_idle_queue
    {
        private WorkerHarness _harness = null!;
        private int _sweeps;

        [SetUp]
        public async Task Setup()
        {
            _harness = new WorkerHarness();
            await _harness.StartAsync();
            _harness.Table.Calls.Should().Equal("Exhaust", "ClaimNext");
            await _harness.AdvancePollAsync();
            _harness.Table.Calls.Should().Equal("Exhaust", "ClaimNext", "Exhaust", "ClaimNext");
            await _harness.AdvancePollAsync();
            _sweeps = _harness.Table.Calls.Count(call => call == "Exhaust");
        }

        [TearDown]
        public async Task TearDown()
        {
            await _harness.StopAsync();
            _harness.Dispose();
        }

        [Test]
        public void It_sweeps_and_claims_once_per_poll()
        {
            _sweeps.Should().Be(3);
            _harness
                .Table.Calls.Should()
                .Equal("Exhaust", "ClaimNext", "Exhaust", "ClaimNext", "Exhaust", "ClaimNext");
        }
    }

    [TestFixture]
    public class Given_provisioning_readiness_that_is_not_ready
    {
        private static readonly DmsProvisionerReadiness NotReady = new DmsProvisionerReadiness.NotReady([
            new(DmsProvisioningFailureCode.ArtifactMissing, "CatalogProbes"),
        ]);

        private static async Task<WorkerHarness> Started(
            JobClaimPolicy policy,
            DmsDataStoreProvisionerReadiness readiness
        )
        {
            var harness = new WorkerHarness(policy: policy, readiness: readiness);
            harness.Table.Add();
            await harness.StartAsync();
            harness.Table.Calls.Should().Equal("Exhaust", "ClaimNext", "ClaimNext");
            return harness;
        }

        private static IEnumerable<JobClaimPolicy> Polls(WorkerHarness harness, int skip = 0) =>
            harness.Table.Policies.Skip(skip).Select(entry => entry.Policy);

        [Test]
        public async Task It_withholds_managed_sweeps_and_claims_until_a_ready_verdict_is_recorded()
        {
            var readiness = new DmsDataStoreProvisionerReadiness();
            var harness = await Started(JobClaimPolicy.All, readiness);
            try
            {
                int closed = harness.Table.Policies.Count;
                harness
                    .Table.Policies.Take(2)
                    .Select(entry => entry.Call)
                    .Should()
                    .Equal("Exhaust", "ClaimNext");
                Polls(harness)
                    .Should()
                    .OnlyContain(policy => policy == JobClaimPolicy.ExcludeManagedDataStores);

                // Eligibility is read per poll, not captured when the worker was constructed or started.
                readiness.Record(new DmsProvisionerReadiness.Ready("postgresql", DateTimeOffset.UnixEpoch));
                await harness.AdvancePollAsync();
                harness
                    .Table.Policies.Skip(closed)
                    .Select(entry => entry.Call)
                    .Should()
                    .Equal("Exhaust", "ClaimNext");
                Polls(harness, closed).Should().OnlyContain(policy => policy == JobClaimPolicy.All);
            }
            finally
            {
                await harness.StopAsync();
                harness.Dispose();
            }
        }

        [Test]
        public async Task It_keeps_managed_work_withheld_under_a_recorded_not_ready_verdict_and_runs_other_jobs()
        {
            var readiness = new DmsDataStoreProvisionerReadiness();
            readiness.Record(NotReady);
            var harness = await Started(JobClaimPolicy.All, readiness);
            try
            {
                (await harness.NextStartAsync()).Should().Be("job-1");
                await harness.AdvancePollAsync();
                harness.Table.Policies.Count(entry => entry.Call == "Exhaust").Should().Be(2);
                Polls(harness)
                    .Should()
                    .OnlyContain(policy => policy == JobClaimPolicy.ExcludeManagedDataStores);
            }
            finally
            {
                await harness.StopAsync();
                harness.Dispose();
            }
        }

        [Test]
        public async Task It_keeps_the_disabled_feature_policy_when_readiness_is_ready()
        {
            var readiness = new DmsDataStoreProvisionerReadiness();
            readiness.Record(new DmsProvisionerReadiness.Ready("postgresql", DateTimeOffset.UnixEpoch));
            var harness = await Started(JobClaimPolicy.ExcludeManagedDataStores, readiness);
            try
            {
                Polls(harness)
                    .Should()
                    .OnlyContain(policy => policy == JobClaimPolicy.ExcludeManagedDataStores);
            }
            finally
            {
                await harness.StopAsync();
                harness.Dispose();
            }
        }

        [Test]
        public void It_derives_the_worker_policy_from_the_feature_policy_and_readiness()
        {
            var ready = new DmsProvisionerReadiness.Ready("mssql", DateTimeOffset.UnixEpoch);
            JobClaimPolicy.All.ForWorker(ready).Should().BeSameAs(JobClaimPolicy.All);
            JobClaimPolicy.All.ForWorker(NotReady).Should().BeSameAs(JobClaimPolicy.ExcludeManagedDataStores);
            JobClaimPolicy
                .All.ForWorker(new DmsProvisionerReadiness.Disabled())
                .Should()
                .BeSameAs(JobClaimPolicy.ExcludeManagedDataStores);
            JobClaimPolicy
                .ExcludeManagedDataStores.ForWorker(ready)
                .Should()
                .BeSameAs(JobClaimPolicy.ExcludeManagedDataStores);
            JobClaimPolicy.All.ForWorker(NotReady).Allows("Unrelated.Type").Should().BeTrue();
        }
    }
}
