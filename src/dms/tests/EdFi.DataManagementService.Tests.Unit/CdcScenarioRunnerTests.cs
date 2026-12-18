// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Tests.E2E.Cdc;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DataManagementService.Tests.Unit;

[TestFixture]
public class Given_CdcScenarioRunnerAccounting
{
    private static readonly TimeSpan ExecutionBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReportWriteBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private ShutdownClock _clock = null!;
    private string _directory = "";
    private string _path = "";
    private string _invocation = "";
    private RecordingScenarios _scenarios = null!;
    private CdcScenarioRunner _runner = null!;

    [SetUp]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "cdc-accounting-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "scenarios.json");
        _invocation = Guid.NewGuid().ToString("D");
        _clock = new();
        _runner = new(ExecutionBudget, ReportWriteBudget, ShutdownBudget, _clock);
        _scenarios = new(_path, _invocation);
    }

    [TearDown]
    public void Teardown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public async Task It_initializes_before_attachment_and_persists_each_ordered_phase_with_terminal_loss_last()
    {
        await RunAsync();
        _scenarios
            .Events.Should()
            .Equal(
                "Attachment",
                "Student",
                "Descriptor",
                "Overlap",
                "DeleteBeforeProjection",
                "Rebuild",
                "Restart",
                "Unavailable",
                "Loss",
                "Disposal"
            );
        var report = Read();
        report["Version"]!.GetValue<int>().Should().Be(1);
        report["InvocationId"]!.GetValue<string>().Should().Be(_invocation);
        report["Identity"]!["Provider"]!.GetValue<string>().Should().Be("Mssql");
        report["Identity"]!["BindingId"]!.GetValue<string>().Should().Be(new string('a', 64));
        report["Identity"]!["Generation"]!.GetValue<long>().Should().Be(3);
        Outcome(report, "Attachment").Should().Be("Passed");
        Outcome(report, "Disposal").Should().Be("Passed");
        Outcomes(report).Should().Equal(Enumerable.Repeat("Passed", 8));
        Directory.GetFiles(_directory).Should().Equal(_path);
    }

    [Test]
    public async Task It_accounts_for_attachment_failure_and_partial_resource_disposal_without_identity_or_scenario_success()
    {
        _scenarios.OnAttach = _ => throw new InvalidOperationException("private credentials");
        await ExpectFailure("CDC_API_Attachment_Error");
        var report = Read();
        _scenarios.Events.Should().Equal("Attachment", "Disposal");
        Outcome(report, "Attachment").Should().Be("Failed");
        Outcome(report, "Disposal").Should().Be("Passed");
        report["Identity"]!["BindingId"]!.GetValue<string>().Should().BeEmpty();
        report["Identity"]!["Generation"]!.GetValue<long>().Should().Be(0);
        Outcomes(report).Should().Equal(Enumerable.Repeat("NotRun", 8));
        (await File.ReadAllTextAsync(_path)).Should().NotContain("private credentials");
        (await File.ReadAllLinesAsync(_path + ".checkpoints"))
            .Should()
            .Equal(_invocation, "failure:Attachment: InvalidOperationException: private credentials");
    }

    [TestCase("Handoff", false)]
    [TestCase("Provider", false)]
    [TestCase("RuntimeIdentitySchema", false)]
    [TestCase("ApiAuthentication", true)]
    public async Task It_preserves_known_attachment_boundaries_and_primary_failure_without_private_exceptions(
        string boundary,
        bool disposalFails
    )
    {
        var failure = new CdcAttachmentException(
            Enum.Parse<CdcAttachmentBoundary>(boundary),
            new InvalidOperationException(
                "credential-sentinel body-sentinel",
                new Exception("inner-sentinel")
            )
        );
        failure.InnerException.Should().BeNull();
        failure.ToString().Should().NotContain("sentinel");
        _scenarios.OnAttach = _ => throw failure;
        if (disposalFails)
        {
            _scenarios.OnDispose = () => throw new InvalidOperationException("disposal-sentinel");
        }
        await ExpectFailure($"CDC_API_Attachment_Error_{boundary}");
        var report = Read();
        report["AttachmentBoundary"]!.GetValue<string>().Should().Be(boundary);
        report["Attachment"]!["Failure"]!.GetValue<string>().Should().Be("Error");
        Outcome(report, "Disposal").Should().Be(disposalFails ? "Failed" : "Passed");
        report["Identity"]!["BindingId"]!.GetValue<string>().Should().BeEmpty();
        Outcomes(report).Should().Equal(Enumerable.Repeat("NotRun", 8));
        (await File.ReadAllTextAsync(_path)).Should().NotContain("sentinel");
    }

    [TestCase("Timeout", "TimedOut")]
    [TestCase("InternalCancellation", "TimedOut")]
    [TestCase("CallerCancellation", "Cancelled")]
    public async Task It_preserves_attachment_failure_classification_with_the_boundary(
        string cause,
        string expected
    )
    {
        using var cancellation = new CancellationTokenSource();
        _scenarios.OnAttach = _ =>
        {
            if (cause == "CallerCancellation")
            {
                cancellation.Cancel();
            }
            throw new CdcAttachmentException(
                CdcAttachmentBoundary.Connect,
                cause == "Timeout"
                    ? new TimeoutException("private timeout")
                    : new OperationCanceledException("private cancellation")
            );
        };
        await ExpectFailure($"CDC_API_Attachment_{expected}_Connect", cancellation.Token);
        Read()["Attachment"]!["Failure"]!.GetValue<string>().Should().Be(expected);
        Read()["AttachmentBoundary"]!.GetValue<string>().Should().Be("Connect");
    }

    [Test]
    public async Task It_retains_a_boundary_from_cancelled_attachment_drain_without_replacing_primary_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scenarios.OnAttach = async _ =>
        {
            entered.SetResult();
            await release.Task;
            throw new CdcAttachmentException(
                CdcAttachmentBoundary.Provider,
                new Exception("private drain error")
            );
        };
        Task execution = RunAsync(cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            await _clock.ShutdownStarted.Task.WaitAsync(HangGuard);
        }
        finally
        {
            release.TrySetResult();
        }
        Func<Task> act = () => execution;
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("CDC_API_Attachment_Cancelled_Provider");
        Read()["Attachment"]!["Failure"]!.GetValue<string>().Should().Be("Cancelled");
        Read()["AttachmentBoundary"]!.GetValue<string>().Should().Be("Provider");
        Outcome(Read(), "Disposal").Should().Be("Passed");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_does_not_infer_boundaries_from_raw_messages_or_undefined_enum_values(bool typed)
    {
        _scenarios.OnAttach = _ =>
            throw (
                typed
                    ? new CdcAttachmentException(
                        (CdcAttachmentBoundary)999,
                        new Exception("credential-sentinel")
                    )
                    : new InvalidOperationException(
                        "CDC_API_ATTACHMENT_PROVIDER credential-sentinel body-sentinel"
                    )
            );
        await ExpectFailure("CDC_API_Attachment_Error");
        Read()["AttachmentBoundary"]!.GetValue<string>().Should().Be("None");
        (await File.ReadAllTextAsync(_path)).Should().NotContain("sentinel");
    }

    [TestCase(1)]
    [TestCase(3)]
    [TestCase(8)]
    public async Task It_aborts_at_the_failing_phase_and_keeps_subsequent_phases_not_run(int failingPhase)
    {
        _scenarios.OnPhase = (phase, _) =>
            phase == failingPhase
                ? Task.FromException(new InvalidOperationException("private document body"))
                : Task.CompletedTask;
        await ExpectFailure($"CDC_API_CDC-E2E-{failingPhase:00}_Error");
        Outcomes(Read())
            .Should()
            .Equal(
                Enumerable
                    .Repeat("Passed", failingPhase - 1)
                    .Concat(["Failed"])
                    .Concat(Enumerable.Repeat("NotRun", 8 - failingPhase))
            );
        _scenarios.Events.Should().HaveCount(failingPhase + 2);
        (await File.ReadAllTextAsync(_path)).Should().NotContain("private document body");
    }

    [Test]
    public async Task It_fails_unimplemented_work_through_normal_phase_accounting()
    {
        _scenarios.OnPhase = (_, _) => throw new NotImplementedException();
        await ExpectFailure("CDC_API_CDC-E2E-01_Unimplemented");
        Read()["Scenarios"]![0]!["Failure"]!.GetValue<string>().Should().Be("Unimplemented");
        Outcomes(Read()).Should().Equal(new[] { "Failed" }.Concat(Enumerable.Repeat("NotRun", 7)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_uses_independent_finalization_after_phase_or_attachment_cancellation(
        bool duringAttachment
    )
    {
        using var cancellation = new CancellationTokenSource();
        async Task Cancel(CancellationToken token)
        {
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
        }
        if (duringAttachment)
        {
            _scenarios.OnAttach = Cancel;
        }
        else
        {
            _scenarios.OnPhase = (_, token) => Cancel(token);
        }
        await ExpectFailure(
            duringAttachment ? "CDC_API_Attachment_Cancelled" : "CDC_API_CDC-E2E-01_Cancelled",
            cancellation.Token
        );
        Outcome(Read(), "Disposal").Should().Be("Passed");
        _scenarios.Events[^1].Should().Be("Disposal");
        Read()["InvocationId"]!.GetValue<string>().Should().Be(_invocation);
    }

    [Test]
    public async Task It_initializes_a_report_even_when_already_cancelled_and_never_attaches()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await ExpectFailure("CDC_API_Attachment_Cancelled", cancellation.Token);
        _scenarios.Events.Should().Equal("Disposal");
        Outcomes(Read()).Should().Equal(Enumerable.Repeat("NotRun", 8));
        Outcome(Read(), "Disposal").Should().Be("Passed");
    }

    [Test]
    public async Task It_records_timeout_and_awaits_cancelled_work_before_disposal()
    {
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        bool unwound = false;
        _scenarios.OnPhase = async (_, token) =>
        {
            entered.SetResult(token);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                unwound = true;
            }
        };
        _scenarios.OnDispose = () =>
        {
            unwound.Should().BeTrue();
            return Task.CompletedTask;
        };

        var run = ExpectFailure("CDC_API_CDC-E2E-01_TimedOut", caller.Token);
        try
        {
            var phase = await entered.Task.WaitAsync(HangGuard);
            _clock.Advance(ExecutionBudget - TimeSpan.FromTicks(1));
            phase.IsCancellationRequested.Should().BeFalse();
            _clock.Advance(TimeSpan.FromTicks(1));
            phase.IsCancellationRequested.Should().BeTrue();
            await run;
            caller.IsCancellationRequested.Should().BeFalse();
            var report = Read();
            report["Scenarios"]![0]!["Failure"]!.GetValue<string>().Should().Be("TimedOut");
            Outcome(report, "Disposal").Should().Be("Passed");
            Outcomes(report).Should().Equal(new[] { "Failed" }.Concat(Enumerable.Repeat("NotRun", 7)));
        }
        finally
        {
            await caller.CancelAsync();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task It_shares_one_shutdown_budget_beyond_the_report_write_timeout(
        bool cancelPhase,
        bool timeOutDisposal
    )
    {
        using var caller = new CancellationTokenSource();
        var phaseEntered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releasePhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposalEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool unwound = !cancelPhase;
        if (cancelPhase)
        {
            _scenarios.OnPhase = async (_, token) =>
            {
                phaseEntered.SetResult(token);
                await releasePhase.Task;
                unwound = true;
                token.ThrowIfCancellationRequested();
            };
        }
        _scenarios.OnDispose = () =>
        {
            disposalEntered.SetResult(unwound);
            return releaseDisposal.Task;
        };

        var run = (cancelPhase, timeOutDisposal) switch
        {
            (true, _) => ExpectFailure("CDC_API_CDC-E2E-01_Cancelled", caller.Token),
            (false, true) => ExpectFailure("CDC_API_DISPOSAL_TimedOut"),
            (false, false) => RunAsync(),
        };
        try
        {
            TimeSpan remaining = ShutdownBudget;
            if (cancelPhase)
            {
                var phase = await phaseEntered.Task.WaitAsync(HangGuard);
                await caller.CancelAsync();
                await _clock.ShutdownStarted.Task.WaitAsync(HangGuard);
                phase.IsCancellationRequested.Should().BeTrue();

                // Draining the cancelled phase alone outlasts a report write.
                TimeSpan drain = ReportWriteBudget * 2;
                _clock.Advance(drain);
                remaining -= drain;
                disposalEntered.Task.IsCompleted.Should().BeFalse();
                releasePhase.SetResult();
            }

            bool drainedBeforeDisposal = await disposalEntered.Task.WaitAsync(HangGuard);
            drainedBeforeDisposal.Should().BeTrue();
            _clock.ShutdownStarted.Task.IsCompletedSuccessfully.Should().BeTrue();

            // Disposal can also exceed a report write, but only gets the unused shutdown time.
            _clock.Advance(remaining - TimeSpan.FromTicks(1));
            run.IsCompleted.Should().BeFalse();
            if (timeOutDisposal)
            {
                _clock.Advance(TimeSpan.FromTicks(1));
            }
            else
            {
                releaseDisposal.SetResult();
            }
            await run;

            var report = Read();
            Outcome(report, "Disposal").Should().Be(timeOutDisposal ? "Failed" : "Passed");
            report["Disposal"]!["Failure"]!
                .GetValue<string>()
                .Should()
                .Be(timeOutDisposal ? "TimedOut" : "None");
            if (cancelPhase)
            {
                report["Scenarios"]![0]!["Failure"]!.GetValue<string>().Should().Be("Cancelled");
                Outcomes(report).Should().Equal(new[] { "Failed" }.Concat(Enumerable.Repeat("NotRun", 7)));
                (await File.ReadAllTextAsync(_path + ".checkpoints")).Should().NotContain("Disposal-Drain");
            }
            else
            {
                Outcomes(report).Should().Equal(Enumerable.Repeat("Passed", 8));
            }
        }
        finally
        {
            await caller.CancelAsync();
            releasePhase.TrySetResult();
            releaseDisposal.TrySetResult();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private sealed class ShutdownClock : FakeTimeProvider
    {
        public TaskCompletionSource ShutdownStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == ShutdownBudget)
            {
                ShutdownStarted.TrySetResult();
            }
            return timer;
        }
    }

    [Test]
    public async Task It_records_noncooperative_work_as_failed_disposal_with_a_bounded_finalization()
    {
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scenarios.OnPhase = async (_, _) =>
        {
            await cancellation.CancelAsync();
            await release.Task;
        };
        var run = ExpectFailure("CDC_API_CDC-E2E-01_Cancelled", cancellation.Token);
        try
        {
            await _clock.ShutdownStarted.Task.WaitAsync(HangGuard);
            _clock.Advance(ShutdownBudget - TimeSpan.FromTicks(1));
            run.IsCompleted.Should().BeFalse();
            _clock.Advance(TimeSpan.FromTicks(1));
            await run;
            Outcome(Read(), "Disposal").Should().Be("Failed");
            Read()["Disposal"]!["Failure"]!.GetValue<string>().Should().Be("TimedOut");
            (await File.ReadAllTextAsync(_path + ".checkpoints")).Should().Contain("failure:Disposal-Drain:");
        }
        finally
        {
            release.TrySetResult();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task It_fails_qualification_when_disposal_fails_after_all_phases_pass()
    {
        _scenarios.OnDispose = () => Task.FromException(new InvalidOperationException("private cleanup"));
        await ExpectFailure("CDC_API_DISPOSAL_Error");
        Outcomes(Read()).Should().Equal(Enumerable.Repeat("Passed", 8));
        Outcome(Read(), "Disposal").Should().Be("Failed");
        (await File.ReadAllTextAsync(_path)).Should().NotContain("private cleanup");
    }

    [Test]
    public async Task It_preserves_the_original_phase_failure_when_disposal_also_fails()
    {
        _scenarios.OnPhase = (_, _) => throw new InvalidOperationException("original private error");
        _scenarios.OnDispose = () => throw new InvalidOperationException("cleanup private error");
        await ExpectFailure("CDC_API_CDC-E2E-01_Error");
        Outcome(Read(), "Disposal").Should().Be("Failed");
        (await File.ReadAllLinesAsync(_path + ".checkpoints"))
            .Should()
            .Equal(
                _invocation,
                "failure:CDC-E2E-01: InvalidOperationException: original private error",
                "failure:Disposal: InvalidOperationException: cleanup private error"
            );
    }

    [Test]
    public async Task It_preserves_the_phase_failure_and_cleanup_when_the_private_journal_is_unwritable()
    {
        Directory.CreateDirectory(_path + ".checkpoints");
        _scenarios.OnPhase = (_, _) => throw new InvalidOperationException("original private error");
        await ExpectFailure("CDC_API_CDC-E2E-01_Error");
        _scenarios.Events.Should().Equal("Attachment", "Student", "Disposal");
        Outcome(Read(), "Disposal").Should().Be("Passed");
    }

    [TestCase("", "valid", "CDC_API_REPORT_ABSOLUTE_PATH_REQUIRED")]
    [TestCase("relative.json", "valid", "CDC_API_REPORT_ABSOLUTE_PATH_REQUIRED")]
    [TestCase("valid", "", "CDC_API_REPORT_INVOCATION_REQUIRED")]
    [TestCase("valid", "secret-invalid-id", "CDC_API_REPORT_INVOCATION_REQUIRED")]
    [TestCase("valid", "00000000-0000-0000-0000-000000000000", "CDC_API_REPORT_INVOCATION_REQUIRED")]
    public async Task It_requires_runner_inputs_before_attachment(string path, string invocation, string code)
    {
        Func<Task> action = () =>
            _runner.RunAsync(
                path == "valid" ? _path : path,
                invocation == "valid" ? _invocation : invocation,
                _scenarios,
                CancellationToken.None
            );
        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage(code);
        _scenarios.Events.Should().BeEmpty();
        File.Exists(_path).Should().BeFalse();
    }

    [Test]
    public async Task It_rejects_reused_report_paths_without_overwriting_or_attaching()
    {
        await File.WriteAllTextAsync(_path, "previous invocation");
        await ExpectFailure("CDC_API_REPORT_INITIALIZATION_FAILED");
        (await File.ReadAllTextAsync(_path)).Should().Be("previous invocation");
        _scenarios.Events.Should().BeEmpty();
        Directory.GetFiles(_directory).Should().Equal(_path);
    }

    [Test]
    public async Task It_rejects_unwritable_report_paths_before_attachment()
    {
        _path = Path.Combine(_directory, "missing-parent", "report.json");
        await ExpectFailure("CDC_API_REPORT_INITIALIZATION_FAILED");
        _scenarios.Events.Should().BeEmpty();
    }

    [Test]
    public async Task It_attempts_disposal_and_preserves_phase_failure_when_final_report_writes_fail()
    {
        _scenarios.OnPhase = (_, _) =>
        {
            File.Delete(_path);
            Directory.CreateDirectory(_path);
            throw new InvalidOperationException("original private error");
        };
        await ExpectFailure("CDC_API_CDC-E2E-01_Error");
        _scenarios.Events.Should().Equal("Attachment", "Student", "Disposal");
    }

    [Test]
    public async Task It_fails_if_final_persistence_fails_after_successful_scenarios_and_disposal()
    {
        _scenarios.OnDispose = () =>
        {
            File.Delete(_path);
            Directory.CreateDirectory(_path);
            return Task.CompletedTask;
        };
        await ExpectFailure("CDC_API_REPORT_PERSISTENCE_FAILED");
        _scenarios.Events.Should().HaveCount(10);
    }

    [Test]
    public async Task It_attempts_cleanup_when_a_cancellation_callback_throws()
    {
        _scenarios.OnPhase = (phase, token) =>
        {
            if (phase == 1)
            {
                token.Register(() => throw new InvalidOperationException("private callback"));
            }
            return Task.CompletedTask;
        };
        await ExpectFailure("CDC_API_DISPOSAL_Error");
        Outcome(Read(), "Disposal").Should().Be("Failed");
        _scenarios.Events[^1].Should().Be("Disposal");
    }

    private Task RunAsync(CancellationToken token = default) =>
        _runner.RunAsync(_path, _invocation, _scenarios, token).WaitAsync(HangGuard);

    private JsonNode Read() => JsonNode.Parse(File.ReadAllText(_path))!;

    private static string Outcome(JsonNode report, string stage) =>
        report[stage]!["Outcome"]!.GetValue<string>();

    private static IEnumerable<string> Outcomes(JsonNode report) =>
        report["Scenarios"]!.AsArray().Select(s => s!["Outcome"]!.GetValue<string>());

    private async Task ExpectFailure(string code, CancellationToken token = default)
    {
        Func<Task> action = () => RunAsync(token);
        var failure = await action.Should().ThrowAsync<InvalidOperationException>().WithMessage(code);
        failure.Which.InnerException.Should().BeNull();
    }

    private sealed class RecordingScenarios(string path, string invocation) : ICdcApiScenarios
    {
        public List<string> Events { get; } = [];
        public Func<CancellationToken, Task> OnAttach { get; set; } = _ => Task.CompletedTask;
        public Func<int, CancellationToken, Task> OnPhase { get; set; } = (_, _) => Task.CompletedTask;
        public Func<Task> OnDispose { get; set; } = () => Task.CompletedTask;

        public async Task<CdcScenarioIdentity> AttachAsync(CancellationToken token)
        {
            Events.Add("Attachment");
            var report = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!;
            report["InvocationId"]!.GetValue<string>().Should().Be(invocation);
            Outcomes(report).Should().Equal(Enumerable.Repeat("NotRun", 8));
            Outcome(report, "Attachment").Should().Be("Running");
            Outcome(report, "Disposal").Should().Be("NotRun");
            await OnAttach(token);
            return new("Mssql", new string('a', 64), 3);
        }

        private Task Phase(int phase, string name, CancellationToken token)
        {
            Events.Add(name);
            var report = JsonNode.Parse(File.ReadAllText(path))!;
            report["InvocationId"]!.GetValue<string>().Should().Be(invocation);
            report["Scenarios"]!
                .AsArray()
                .Select(s => s!["Id"]!.GetValue<string>())
                .Should()
                .Equal(Enumerable.Range(1, 8).Select(i => $"CDC-E2E-{i:00}"));
            Outcomes(report)
                .Should()
                .Equal(
                    Enumerable
                        .Repeat("Passed", phase - 1)
                        .Concat(["Running"])
                        .Concat(Enumerable.Repeat("NotRun", 8 - phase))
                );
            return OnPhase(phase, token);
        }

        public Task StudentCrudAsync(CancellationToken token) => Phase(1, "Student", token);

        public Task DescriptorCrudAsync(CancellationToken token) => Phase(2, "Descriptor", token);

        public Task OverlapAsync(CancellationToken token) => Phase(3, "Overlap", token);

        public Task DeleteBeforeProjectionAsync(CancellationToken token) =>
            Phase(4, "DeleteBeforeProjection", token);

        public Task OnlineRebuildAsync(CancellationToken token) => Phase(5, "Rebuild", token);

        public Task ExecutorRestartAsync(CancellationToken token) => Phase(6, "Restart", token);

        public Task UnavailableEvidenceAsync(CancellationToken token) => Phase(7, "Unavailable", token);

        public Task TerminalLossAsync(CancellationToken token) => Phase(8, "Loss", token);

        public async ValueTask DisposeAsync()
        {
            Events.Add("Disposal");
            if (File.Exists(path))
            {
                Outcome(JsonNode.Parse(await File.ReadAllTextAsync(path))!, "Disposal")
                    .Should()
                    .Be("Running");
            }
            await OnDispose();
        }
    }
}
