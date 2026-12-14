// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Integration;

[TestFixture]
public sealed class Given_CdcSqlServerFixtureStartup
{
    internal const string LsaFailureLog = """
        ** ERROR: [AppLoader] Failed to load LSA: 0xc0070102
        AppLoader: Exiting with status=0xc0070102
        This program has encountered a fatal error and cannot continue running.
        Reason: 0x00000006
        Message: Termination of \SystemRoot\system32\AppLoader.exe was due to fatal error 0xC0000001
        Last errno: 2
        """;

    internal const string ReasonTwoFailureLog = """
        This program has encountered a fatal error and cannot continue running.
        Reason: 0x00000002
        Last errno: 11
        """;

    private static readonly string[] EventsThroughRemoval =
    [
        "start-1",
        "fresh",
        "probe-1",
        "inspect",
        "retain-1-True",
        "remove",
    ];

    private static readonly string[] SuccessfulRecoveryEvents =
    [
        .. EventsThroughRemoval,
        "start-2",
        "probe-2",
        "ready",
    ];

    private static readonly string[] FailedRecoveryEvents =
    [
        .. EventsThroughRemoval,
        "start-2",
        "probe-2",
        "inspect",
        "retain-2-False",
    ];

    private readonly List<string> _events = [];
    private CdcSqlServerContainerState _state = null!;
    private int _starts;
    private bool _keep;
    private bool _failReplacement;
    private string _blockedPhase = string.Empty;
    private CancellationToken _blockedToken;
    private string _failedPhase = string.Empty;
    private StartupClock _clock = null!;
    private CdcSqlServerStartupBudgets _budgets = null!;

    [SetUp]
    public void Setup()
    {
        _events.Clear();
        _state = new("exited", 1, false)
        {
            Logs = CdcSqlServerStartupLogClassifier.Parse(new(0, LsaFailureLog, "private-log-detail")),
        };
        _starts = 0;
        _keep = false;
        _failReplacement = false;
        _blockedPhase = string.Empty;
        _blockedToken = default;
        _failedPhase = string.Empty;
        _clock = new StartupClock();
        _budgets = CdcSqlServerStartupBudgets.Default with { Clock = _clock, RecoveryDelay = TimeSpan.Zero };
    }

    [Test]
    public async Task It_starts_once_without_inspection_when_initial_readiness_succeeds()
    {
        await CdcSqlServerFixtureStartup.RunAsync(
            token => PhaseAsync("launch", token),
            token => PhaseAsync("fresh", token),
            token => PhaseAsync("ready", token),
            _ => throw new AssertionException("Healthy startup must not inspect failure state."),
            (_, _, _, _) => throw new AssertionException("Healthy startup has no failure attachment."),
            _ => throw new AssertionException("Healthy startup must not recreate a container."),
            false,
            CancellationToken.None,
            _budgets
        );
        _events.Should().Equal("launch", "fresh", "ready");
    }

    [TestCase("inspect")]
    [TestCase("retain")]
    [TestCase("remove")]
    public void It_prevents_replacement_after_cancellation_during_recovery(string phase)
    {
        using var cancellation = new CancellationTokenSource();
        int starts = 0;
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await CdcSqlServerFixtureStartup.RunAsync(
                _ =>
                {
                    starts++;
                    return Task.CompletedTask;
                },
                _ => Task.CompletedTask,
                _ => throw new InvalidOperationException("readiness failed"),
                _ =>
                {
                    if (phase == "inspect")
                    {
                        cancellation.Cancel();
                    }
                    return Task.FromResult(_state);
                },
                (_, _, _, _) =>
                {
                    if (phase == "retain")
                    {
                        cancellation.Cancel();
                    }
                    return Task.CompletedTask;
                },
                _ =>
                {
                    if (phase == "remove")
                    {
                        cancellation.Cancel();
                    }
                    return Task.CompletedTask;
                },
                false,
                cancellation.Token,
                _budgets
            )
        );
        starts.Should().Be(1);
    }

    [Test]
    public async Task It_retains_failure_before_one_recreation_and_requires_replacement_readiness()
    {
        await RunAsync();
        _events.Should().Equal(SuccessfulRecoveryEvents);
    }

    [Test]
    public void It_does_not_record_a_fresh_start_when_docker_rejects_the_launch()
    {
        _failedPhase = "start-1";
        _state = new("NotObserved", 0, false);

        Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
        _events.Should().Equal("start-1", "inspect", "retain-1-False");
    }

    [TestCase(11, "ReasonTwoErrnoEleven")]
    [TestCase(2, "None")]
    [TestCase(77, "None")]
    public async Task It_recovers_a_fatal_exit_and_retains_its_diagnostic_signature(
        int errno,
        string signature
    )
    {
        _state = _state with
        {
            Logs = CdcSqlServerStartupLogClassifier.Parse(
                new(0, ReasonTwoFailureLog.Replace("Last errno: 11", $"Last errno: {errno}"), "")
            ),
        };
        CdcSqlServerStartupResult result = await RunAsync(CancellationToken.None);
        result.Should().Be(new CdcSqlServerStartupResult(2, signature, false));
        _events.Should().Equal(SuccessfulRecoveryEvents);
    }

    internal static string LongFatalLog =>
        new string('\n', 501)
        + "This program has encountered a fatal error\nReason: 0x00000004\nLast errno: 2\n"
        + new string('x', 70000)
        + " ";

    [TestCase("")]
    [TestCase("out of memory")]
    [TestCase("invalid mapping of address")]
    [TestCase("Error: 701, Severity: 16")]
    [TestCase("Signal: SIGSEGV")]
    public async Task It_uses_the_entire_fatal_log_before_replacing_the_container(string finalMarker)
    {
        _state = _state with
        {
            Logs = CdcSqlServerStartupLogClassifier.Parse(new(0, LongFatalLog + finalMarker, "")),
        };
        _state.Logs.FatalReasonCodes.Should().Equal(4U);
        _state.Logs.LastErrnos.Should().Equal(2);
        if (finalMarker.Length == 0)
        {
            await RunAsync();
            _events.Should().Equal(SuccessfulRecoveryEvents);
        }
        else
        {
            Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
            _events.Should().Equal("start-1", "fresh", "probe-1", "inspect", "retain-1-False");
        }
    }

    [TestCase("elapsed")]
    [TestCase("overall")]
    [TestCase("caller")]
    public async Task It_waits_for_the_full_backoff_unless_cancelled(string outcome)
    {
        using var caller = new CancellationTokenSource();
        _budgets = _budgets with
        {
            RecoveryDelay = TimeSpan.FromSeconds(30),
            Overall = outcome == "overall" ? TimeSpan.FromSeconds(2) : _budgets.Overall,
        };
        var startup = RunAsync(caller.Token);
        try
        {
            _clock.LastTimerDueTime.Should().Be(_budgets.RecoveryDelay);
            var deadline = outcome == "overall" ? _budgets.Overall : _budgets.RecoveryDelay;
            _clock.Advance(deadline - TimeSpan.FromTicks(1));
            startup.IsCompleted.Should().BeFalse();
            _events.Should().Equal(EventsThroughRemoval);

            if (outcome == "caller")
            {
                await caller.CancelAsync();
            }
            else
            {
                _clock.Advance(TimeSpan.FromTicks(1));
            }

            if (outcome == "elapsed")
            {
                var result = await startup.WaitAsync(TimeSpan.FromSeconds(5));
                result.Should().Be(new CdcSqlServerStartupResult(2, "LsaInitializationTimeout", false));
                _events.Should().Equal(SuccessfulRecoveryEvents);
            }
            else
            {
                Func<Task> finish = () => startup.WaitAsync(TimeSpan.FromSeconds(5));
                await finish.Should().ThrowAsync<OperationCanceledException>();
                _events.Should().Equal(EventsThroughRemoval);
            }
        }
        finally
        {
            await caller.CancelAsync();
        }
    }

    [TestCase("reason")]
    [TestCase("errno")]
    [TestCase("oom")]
    [TestCase("memory")]
    [TestCase("truncated")]
    [TestCase("sql-error")]
    [TestCase("signal")]
    [TestCase("mapping")]
    [TestCase("running")]
    public void It_leaves_near_matches_to_the_reason_two_signature_unclassified(string mismatch)
    {
        var logs = CdcSqlServerStartupLogClassifier.Parse(new(0, ReasonTwoFailureLog, ""));
        _state = _state with
        {
            Status = mismatch == "running" ? "running" : "exited",
            OomKilled = mismatch == "oom",
            Logs = logs with
            {
                FatalReasonCodes = mismatch == "reason" ? [2U, 6U] : logs.FatalReasonCodes,
                LastErrnos = mismatch == "errno" ? [11, 12] : logs.LastErrnos,
                MemoryMessage = mismatch == "memory",
                MappingMessage = mismatch == "mapping",
                Truncated = mismatch == "truncated",
                SqlErrorNumbers = mismatch == "sql-error" ? [701] : [],
                Signals = mismatch == "signal" ? ["SIGKILL"] : [],
            },
        };
        _state.RecoverySignature.Should().Be("None");
    }

    [Test]
    public void It_preserves_a_second_failure_without_a_third_start()
    {
        _failReplacement = true;
        Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
        _events.Should().Equal(FailedRecoveryEvents);
    }

    [Test]
    public async Task It_retains_a_replacement_timeout_without_a_third_start()
    {
        Func<Task> finish = () => ExpireBlockedPhaseAsync("probe-2", _budgets.Attempt);
        await finish.Should().ThrowAsync<OperationCanceledException>();
        _events.Should().Equal(FailedRecoveryEvents);
    }

    [TestCase("running")]
    [TestCase("dead")]
    [TestCase("oom")]
    [TestCase("exit-code")]
    [TestCase("unavailable")]
    [TestCase("truncated")]
    [TestCase("memory")]
    [TestCase("mapping")]
    [TestCase("sql-error")]
    [TestCase("signal")]
    [TestCase("missing-fatal-message")]
    public void It_does_not_recreate_other_or_incomplete_failures(string scenario)
    {
        _state = scenario switch
        {
            "running" or "dead" => _state with { Status = scenario },
            "oom" => _state with { OomKilled = true },
            "exit-code" => _state with { ExitCode = 137 },
            _ => _state with
            {
                Logs = scenario switch
                {
                    "unavailable" => CdcSqlServerStartupLogEvidence.Empty("Unavailable"),
                    "truncated" => _state.Logs with { Truncated = true },
                    "memory" => _state.Logs with { MemoryMessage = true },
                    "mapping" => _state.Logs with { MappingMessage = true },
                    "sql-error" => _state.Logs with { SqlErrorNumbers = [701] },
                    "signal" => _state.Logs with { Signals = ["SIGKILL"] },
                    _ => _state.Logs with { FatalMessage = false },
                },
            },
        };
        Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
        _events.Should().Equal("start-1", "fresh", "probe-1", "inspect", "retain-1-False");
    }

    [TestCase("Last errno: 12\nLast errno text: Cannot allocate memory")]
    [TestCase("Signal: SIGTRAP")]
    public void It_retains_a_fatal_exit_with_a_memory_or_signal_marker_without_removing_the_container(
        string marker
    )
    {
        _state = _state with
        {
            Logs = CdcSqlServerStartupLogClassifier.Parse(
                new(
                    0,
                    $"This program has encountered a fatal error and cannot continue running.\n{marker}",
                    ""
                )
            ),
        };

        Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
        _events.Should().Equal("start-1", "fresh", "probe-1", "inspect", "retain-1-False");
    }

    [TestCase("reason")]
    [TestCase("errno")]
    [TestCase("lsa-status")]
    [TestCase("termination-status")]
    [TestCase("missing-marker")]
    [TestCase("contradictory-marker")]
    public void It_requires_exact_markers_and_codes_to_classify_the_lsa_timeout(string scenario)
    {
        _state = _state with
        {
            Logs = scenario switch
            {
                "reason" => _state.Logs with { FatalReasonCodes = [6, 2] },
                "errno" => _state.Logs with { LastErrnos = [12] },
                _ => CdcSqlServerStartupLogClassifier.Parse(
                    new(
                        0,
                        scenario switch
                        {
                            "lsa-status" => LsaFailureLog.Replace(
                                "0xc0070102",
                                "0xc0070005",
                                StringComparison.Ordinal
                            ),
                            "termination-status" => LsaFailureLog.Replace(
                                "0xC0000001",
                                "0xC0000002",
                                StringComparison.Ordinal
                            ),
                            "missing-marker" => LsaFailureLog.Replace(
                                "AppLoader: Exiting with status=0xc0070102",
                                "",
                                StringComparison.Ordinal
                            ),
                            _ => LsaFailureLog + "\n** ERROR: [AppLoader] Failed to load LSA: 0xc0070005",
                        },
                        ""
                    )
                ),
            },
        };
        _state.RecoverySignature.Should().Be("None");
    }

    [Test]
    public void It_preserves_keep_containers_for_debugging()
    {
        _keep = true;
        Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
        _events.Should().NotContain("remove").And.NotContain("start-2");
    }

    [TestCase("inspect")]
    [TestCase("retain-1-True")]
    [TestCase("remove")]
    public void It_aborts_recreation_when_diagnostics_or_removal_fail(string phase)
    {
        _failedPhase = phase;
        Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
        _events.Should().NotContain("start-2");
    }

    [TestCase("probe-1")]
    [TestCase("inspect")]
    [TestCase("retain-1-True")]
    [TestCase("remove")]
    [TestCase("start-2")]
    public async Task It_bounds_recovery_phases_by_one_overall_deadline(string phase)
    {
        _budgets = _budgets with { Overall = TimeSpan.FromSeconds(1) };
        Func<Task> finish = () => ExpireBlockedPhaseAsync(phase, _budgets.Overall);
        await finish.Should().ThrowAsync<OperationCanceledException>();
        _events.Should().Equal(SuccessfulRecoveryEvents.TakeWhile(e => e != phase).Append(phase));
    }

    [Test]
    public async Task It_can_inspect_an_attempt_timeout_within_the_remaining_overall_budget()
    {
        var result = await ExpireBlockedPhaseAsync("probe-1", _budgets.Attempt);
        result.Should().Be(new CdcSqlServerStartupResult(2, "LsaInitializationTimeout", false));
        _events.Should().Equal(SuccessfulRecoveryEvents);
    }

    [Test]
    public async Task It_stops_after_removal_times_out_despite_remaining_overall_time()
    {
        Func<Task> finish = () => ExpireBlockedPhaseAsync("remove", _budgets.Removal);
        await finish.Should().ThrowAsync<OperationCanceledException>();
        _events.Should().Equal(EventsThroughRemoval);
    }

    [Test]
    public void It_does_not_recreate_after_caller_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await RunAsync(cancellation.Token));
        _events.Should().BeEmpty();
    }

    [Test]
    public void It_exposes_only_sanitized_failure_classifications()
    {
        _state.IsLsaInitializationTimeout.Should().BeTrue();
        JsonSerializer
            .Serialize(_state)
            .Should()
            .NotContain("private")
            .And.NotContain("AppLoader.exe")
            .And.NotContain("Failed to load LSA");
    }

    private async Task<CdcSqlServerStartupResult> ExpireBlockedPhaseAsync(string phase, TimeSpan duration)
    {
        using var caller = new CancellationTokenSource();
        _blockedPhase = phase;
        var startup = RunAsync(caller.Token);
        try
        {
            // All earlier phases finish synchronously. The blocked phase is now waiting on its token.
            _events[^1].Should().Be(phase);
            _clock.Advance(duration - TimeSpan.FromTicks(1));
            _blockedToken.IsCancellationRequested.Should().BeFalse();
            startup.IsCompleted.Should().BeFalse();
            _clock.Advance(TimeSpan.FromTicks(1));
            _blockedToken.IsCancellationRequested.Should().BeTrue();
            return await startup.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await caller.CancelAsync();
        }
    }

    private Task RunAsync() => RunAsync(CancellationToken.None);

    private Task<CdcSqlServerStartupResult> RunAsync(CancellationToken token) =>
        CdcSqlServerFixtureStartup.RunAsync(
            cancellation =>
            {
                _starts++;
                return PhaseAsync($"start-{_starts}", cancellation);
            },
            cancellation => PhaseAsync("fresh", cancellation),
            async cancellation =>
            {
                await PhaseAsync($"probe-{_starts}", cancellation);
                if (_starts == 1 || _failReplacement)
                {
                    throw new InvalidOperationException("fixture startup failed");
                }
                _events.Add("ready");
            },
            async cancellation =>
            {
                await PhaseAsync("inspect", cancellation);
                return _state;
            },
            (attempt, _, recreate, cancellation) => PhaseAsync($"retain-{attempt}-{recreate}", cancellation),
            cancellation => PhaseAsync("remove", cancellation),
            _keep,
            token,
            _budgets
        );

    private async Task PhaseAsync(string phase, CancellationToken token)
    {
        _events.Add(phase);
        if (_failedPhase == phase)
        {
            throw new InvalidOperationException("private failure detail");
        }
        if (_blockedPhase == phase)
        {
            _blockedToken = token;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    }

    private sealed class StartupClock : FakeTimeProvider
    {
        public TimeSpan LastTimerDueTime { get; private set; }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            LastTimerDueTime = dueTime;
            return timer;
        }
    }
}
