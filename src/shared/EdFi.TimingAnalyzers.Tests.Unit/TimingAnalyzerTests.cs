// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
public class Given_a_linked_timing_helper
{
    [TestCase("EdFi.DataManagementService.Backend.Cdc.Tests.Unit", true)]
    [TestCase("EdFi.DmsConfigurationService.Backend.Tests.Unit", true)]
    [TestCase("Future.Component.Tests.Unit", true)]
    [TestCase("EdFi.DataManagementService.Backend.Tests.Common", true)]
    [TestCase("Other.Backend.Tests.Common", false)]
    [TestCase("EdFi.DataManagementService.Backend.Cdc", false)]
    [TestCase("EdFi.DmsConfigurationService.Backend", false)]
    [TestCase("EdFi.DataManagementService.Backend.Cdc.Tests.Integration", false)]
    [TestCase("EdFi.DmsConfigurationService.Tests.E2E", false)]
    [TestCase("Future.Component.Tests.Unit.Support", false)]
    public async Task It_applies_the_rules_of_the_compiling_project(string project, bool isUnit)
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            static class Coordinator
            {
                public static void Start(int budget)
                {
                    _ = Task.Delay(budget);
                    using var deadline = new CancellationTokenSource(budget);
                }

                public static void Resume(TimeProvider clock, CancellationToken token)
                {
                    _ = Task.Delay(1, token);
                    using CancellationTokenSource deadline = new(TimeSpan.Zero);
                    Thread.Sleep(1);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            project,
            Source,
            isUnit
                ?
                [
                    ("EDFI1001", "Task.Delay", "Task.Delay(budget)"),
                    ("EDFI1001", "CancellationTokenSource", "new CancellationTokenSource(budget)"),
                    ("EDFI1002", "Task.Delay", "Task.Delay(1, token)"),
                    ("EDFI1002", "CancellationTokenSource", "new(TimeSpan.Zero)"),
                    ("EDFI1001", "Thread.Sleep", "Thread.Sleep(1)"),
                ]
                :
                [
                    ("EDFI1002", "Task.Delay", "Task.Delay(1, token)"),
                    ("EDFI1002", "CancellationTokenSource", "new(TimeSpan.Zero)"),
                ]
        );
    }
}

[TestFixture]
public class Given_direct_waits_and_deadlines
{
    [TestCase("Helper", "Wait")]
    [TestCase("Renamed", "Refresh")]
    public async Task It_checks_bound_overloads_and_durations_inside_any_helper(string type, string method)
    {
        var source = $$"""
            using System;
            using System.Threading;
            using Work = System.Threading.Tasks.Task;
            using Deadline = System.Threading.CancellationTokenSource;
            using static System.Threading.Thread;

            class {{type}}
            {
                private readonly TimeSpan _interval = TimeSpan.FromSeconds(2);

                public void {{method}}(int count, CancellationToken token)
                {
                    _ = Work.Delay(0);
                    _ = Work.Delay(cancellationToken: token, millisecondsDelay: count + 1);
                    _ = global::System.Threading.Tasks.Task.Delay(_interval);
                    _ = Work.Delay(cancellationToken: token, delay: TimeSpan.Zero);
                    _ = Work.Delay(TimeSpan.FromMilliseconds(1));
                    _ = Work.Delay(TimeSpan.FromMilliseconds(-1, 1000));
                    using Deadline first = new(millisecondsDelay: count);
                    using var second = new Deadline(_interval + TimeSpan.FromTicks(count));
                    Sleep(0);
                    System.Threading.Thread.Sleep(_interval);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            source,
            ("EDFI1001", "Task.Delay", "Work.Delay(0)"),
            ("EDFI1001", "Task.Delay", "Work.Delay(cancellationToken: token, millisecondsDelay: count + 1)"),
            ("EDFI1001", "Task.Delay", "global::System.Threading.Tasks.Task.Delay(_interval)"),
            ("EDFI1001", "Task.Delay", "Work.Delay(cancellationToken: token, delay: TimeSpan.Zero)"),
            ("EDFI1001", "Task.Delay", "Work.Delay(TimeSpan.FromMilliseconds(1))"),
            ("EDFI1001", "Task.Delay", "Work.Delay(TimeSpan.FromMilliseconds(-1, 1000))"),
            ("EDFI1001", "CancellationTokenSource", "new(millisecondsDelay: count)"),
            ("EDFI1001", "CancellationTokenSource", "new Deadline(_interval + TimeSpan.FromTicks(count))"),
            ("EDFI1001", "Thread.Sleep", "Sleep(0)"),
            ("EDFI1001", "Thread.Sleep", "System.Threading.Thread.Sleep(_interval)")
        );
    }

    [TestCase("EdFi.DataManagementService.Core")]
    [TestCase("EdFi.DmsConfigurationService.Backend.Tests.Unit")]
    public async Task It_reports_only_the_bypassed_clock_for_implicit_timers(string project)
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Clock = System.TimeProvider;

            class Worker
            {
                void Schedule(CancellationToken token, Clock clock, TimeSpan interval)
                {
                    _ = Task.Delay(0);
                    _ = Task.Delay(cancellationToken: token, millisecondsDelay: 3);
                    _ = Task.Delay(interval);
                    _ = Task.Delay(cancellationToken: token, delay: interval);
                    using var first = new CancellationTokenSource(0);
                    using CancellationTokenSource second = new(delay: interval);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            project,
            Source,
            ("EDFI1002", "Task.Delay", "Task.Delay(0)"),
            ("EDFI1002", "Task.Delay", "Task.Delay(cancellationToken: token, millisecondsDelay: 3)"),
            ("EDFI1002", "Task.Delay", "Task.Delay(interval)"),
            ("EDFI1002", "Task.Delay", "Task.Delay(cancellationToken: token, delay: interval)"),
            ("EDFI1002", "CancellationTokenSource", "new CancellationTokenSource(0)"),
            ("EDFI1002", "CancellationTokenSource", "new(delay: interval)")
        );
    }

    [Test]
    public async Task It_skips_infinite_durations_even_with_a_token_and_clock()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using static System.Threading.Timeout;

            class Listener
            {
                public void Run(TimeProvider clock, CancellationToken token)
                {
                    const int Forever = 2 - 3;
                    _ = Task.Delay(Timeout.Infinite, token);
                    _ = Task.Delay(cancellationToken: token, millisecondsDelay: Forever);
                    _ = Task.Delay(cancellationToken: token, delay: InfiniteTimeSpan);
                    _ = Task.Delay(TimeSpan.FromMilliseconds(-1));
                    _ = Task.Delay(TimeSpan.FromMilliseconds(-1d));
                    _ = Task.Delay(TimeSpan.FromMilliseconds(microseconds: 0, milliseconds: -1));
                    using var first = new CancellationTokenSource(-1);
                    using CancellationTokenSource second = new(Timeout.InfiniteTimeSpan);
                    Thread.Sleep(Forever);
                    Thread.Sleep(Timeout.InfiniteTimeSpan);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync("Future.Tests.Unit", Source);
    }

    [TestCase("Future.Tests.Unit", "", "EDFI1001")]
    [TestCase("Future.Tests.Unit", "TimeProvider clock", "EDFI1002")]
    [TestCase("Future", "TimeProvider clock", "EDFI1002")]
    public async Task It_reports_an_infinite_delay_expressed_in_ticks(
        string project,
        string parameter,
        string id
    )
    {
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                void Run({{parameter}})
                {
                    _ = Task.Delay(TimeSpan.FromTicks(-TimeSpan.TicksPerMillisecond));
                    _ = Task.Delay(Timeout.InfiniteTimeSpan);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            project,
            source,
            (id, "Task.Delay", "Task.Delay(TimeSpan.FromTicks(-TimeSpan.TicksPerMillisecond))")
        );
    }

    [Test]
    public async Task It_recognizes_one_unchanged_millisecond_local_in_a_time_span_factory()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            class Listener
            {
                void Run(TimeProvider clock)
                {
                    long ms = -1;
                    var integer = Timeout.Infinite;
                    double value;
                    value = -1d;
                    _ = Task.Delay(TimeSpan.FromMilliseconds(ms));
                    Thread.Sleep(TimeSpan.FromMilliseconds(integer));
                    Thread.Sleep(TimeSpan.FromMilliseconds((long)integer));
                    _ = Task.Delay(TimeSpan.FromMilliseconds((double)integer));
                    _ = new CancellationTokenSource(TimeSpan.FromMilliseconds(value));
                    _ = Task.Delay(TimeSpan.FromMilliseconds(microseconds: 0, milliseconds: ms));
                    _ = Task.Delay(TimeSpan.FromMilliseconds(ms, 1000));
                    long changed = -1;
                    changed = 10;
                    _ = Task.Delay(TimeSpan.FromMilliseconds(changed));
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1002", "Task.Delay", "Task.Delay(TimeSpan.FromMilliseconds(ms, 1000))"),
            ("EDFI1002", "Task.Delay", "Task.Delay(TimeSpan.FromMilliseconds(changed))")
        );
    }

    [Test]
    public async Task It_preserves_infinite_durations_through_identity_casts()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            class Listener
            {
                void Run()
                {
                    _ = Task.Delay((TimeSpan)Timeout.InfiniteTimeSpan);
                    var forever = (TimeSpan)TimeSpan.FromMilliseconds(-1);
                    Thread.Sleep((TimeSpan)forever);
                    int ms = Timeout.Infinite;
                    _ = Task.Delay((int)ms);
                    _ = Task.Delay((TimeSpan)TimeSpan.Zero);
                    _ = Task.Delay(unchecked((int)(byte)ms));
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1001", "Task.Delay", "Task.Delay((TimeSpan)TimeSpan.Zero)"),
            ("EDFI1001", "Task.Delay", "Task.Delay(unchecked((int)(byte)ms))")
        );
    }

    [Test]
    public async Task It_preserves_infinite_durations_when_widening_signed_locals_to_int()
    {
        const string Source = """
            using System.Threading;
            using System.Threading.Tasks;
            class Listener
            {
                void Run(CancellationToken token)
                {
                    short ms = Timeout.Infinite;
                    sbyte delay = -1;
                    _ = Task.Delay((int)ms, token);
                    Thread.Sleep((int)delay);
                    using var source = new CancellationTokenSource((int)ms);
                    source.CancelAfter((int)delay);
                    _ = Task.Delay(unchecked((int)(byte)ms), token);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1001", "Task.Delay", "Task.Delay(unchecked((int)(byte)ms), token)")
        );
    }

    [Test]
    public async Task It_skips_infinite_duration_locals_only_when_unchanged()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                public void Run(TimeProvider clock, CancellationToken token)
                {
                    var forever = Timeout.InfiniteTimeSpan;
                    _ = Task.Delay(forever, token);
                    Thread.Sleep(forever);
                    using var disabled = new CancellationTokenSource(forever);
                    var milliseconds = Timeout.Infinite;
                    _ = Task.Delay(milliseconds, token);
                    var interval = TimeSpan.FromMilliseconds(-1);
                    Thread.Sleep(interval);

                    var changed = Timeout.InfiniteTimeSpan;
                    changed = TimeSpan.Zero;
                    _ = Task.Delay(changed, token);
                    var escaped = Timeout.InfiniteTimeSpan;
                    Update(ref escaped);
                    Thread.Sleep(escaped);
                    var aliased = Timeout.InfiniteTimeSpan;
                    ref var alias = ref aliased;
                    alias = TimeSpan.Zero;
                    using var deadline = new CancellationTokenSource(aliased);
                }

                static void Update(ref TimeSpan duration) => duration = TimeSpan.Zero;
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1002", "Task.Delay", "Task.Delay(changed, token)"),
            ("EDFI1001", "Thread.Sleep", "Thread.Sleep(escaped)"),
            ("EDFI1002", "CancellationTokenSource", "new CancellationTokenSource(aliased)")
        );
    }

    [Test]
    public async Task It_skips_an_infinite_for_initializer_only_while_the_duration_is_unchanged()
    {
        const string Source = """
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                async Task Wait(CancellationToken token)
                {
                    for (int ms = Timeout.Infinite; !token.IsCancellationRequested;)
                        await Task.Delay(ms, token);
                }

                void Schedule(CancellationToken token)
                {
                    for (int delay = Timeout.Infinite, i = 0; i < 2; i++, delay = 50)
                        _ = Task.Delay(delay, token);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1001", "Task.Delay", "Task.Delay(delay, token)")
        );
    }

    [TestCase("TimeSpan finite = TimeSpan.Zero, forever = Timeout.InfiniteTimeSpan;")]
    [TestCase("TimeSpan finite = TimeSpan.Zero; TimeSpan forever = Timeout.InfiniteTimeSpan;")]
    [TestCase("TimeSpan finite, forever; finite = TimeSpan.Zero; forever = Timeout.InfiniteTimeSpan;")]
    public async Task It_distinguishes_finite_and_infinite_duration_locals(string declarations)
    {
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                static void Run(CancellationToken token)
                {
                    {{declarations}}
                    _ = Task.Delay(forever, token);
                    _ = Task.Delay(finite, token);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            source,
            ("EDFI1001", "Task.Delay", "Task.Delay(finite, token)")
        );
    }

    [TestCase("CancellationToken token", "EDFI1001")]
    [TestCase("TimeProvider clock, CancellationToken token", "EDFI1002")]
    public async Task It_checks_durations_assigned_after_the_local_function_that_captures_them(
        string parameters,
        string rule
    )
    {
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                static Task Run({{parameters}})
                {
                    TimeSpan forever, finite, changed, escaped;
                    Task Wait() => Task.WhenAll(
                        Task.Delay(forever, token),
                        Task.Delay(finite, token),
                        Task.Delay(changed, token),
                        Task.Delay(escaped, token));
                    forever = Timeout.InfiniteTimeSpan;
                    finite = TimeSpan.Zero;
                    changed = Timeout.InfiniteTimeSpan;
                    changed = finite;
                    escaped = Timeout.InfiniteTimeSpan;
                    ref var alias = ref escaped;
                    alias = finite;
                    return Wait();
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            source,
            (rule, "Task.Delay", "Task.Delay(finite, token)"),
            (rule, "Task.Delay", "Task.Delay(changed, token)"),
            (rule, "Task.Delay", "Task.Delay(escaped, token)")
        );
    }

    [Test]
    public async Task It_skips_only_unchanged_infinite_assignments_with_a_clock_in_scope()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                static void Run(TimeProvider clock, CancellationToken token)
                {
                    TimeSpan forever;
                    forever = Timeout.InfiniteTimeSpan;
                    _ = Task.Delay(forever, token);
                    int disabled;
                    disabled = Timeout.Infinite;
                    using var source = new CancellationTokenSource(disabled);

                    TimeSpan changed;
                    changed = Timeout.InfiniteTimeSpan;
                    changed = TimeSpan.Zero;
                    _ = Task.Delay(changed, token);
                    int escaped;
                    escaped = Timeout.Infinite;
                    Update(ref escaped);
                    source.CancelAfter(escaped);
                }

                static void Update(ref int duration) => duration = 1;
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1002", "Task.Delay", "Task.Delay(changed, token)"),
            ("EDFI1002", "CancellationTokenSource.CancelAfter", "source.CancelAfter(escaped)")
        );
    }

    [Test]
    public async Task It_checks_infinite_durations_written_or_passed_by_ref_in_sibling_initializers()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            class Listener
            {
                static TimeSpan Replace(ref TimeSpan value) => value = TimeSpan.Zero;

                static void Run(CancellationToken token)
                {
                    TimeSpan changed = Timeout.InfiniteTimeSpan, copy = changed = TimeSpan.Zero;
                    TimeSpan escaped = Timeout.InfiniteTimeSpan, result = Replace(ref escaped);
                    _ = Task.Delay(changed, token);
                    _ = Task.Delay(escaped, token);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1001", "Task.Delay", "Task.Delay(changed, token)"),
            ("EDFI1001", "Task.Delay", "Task.Delay(escaped, token)")
        );
    }

    [Test]
    public async Task It_allows_signals_controlled_timers_and_configuration_without_suppression()
    {
        const string Source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.Time.Testing;

            class Consumer
            {
                private TimeProvider _clock = TimeProvider.System;
                private void Configure(TimeSpan timeout) { }

                public async Task Run(TimeProvider clock, TaskCompletionSource signal, CancellationToken token)
                {
                    _clock = clock;
                    _ = clock.GetTimestamp();
                    _ = _clock.GetUtcNow();
                    Configure(TimeSpan.FromMilliseconds(2));
                    await signal.Task;
                    await signal.Task.WaitAsync(TimeSpan.FromSeconds(1), token);
                    using var stop = new CancellationTokenSource();
                    using var deadline = new CancellationTokenSource(TimeSpan.Zero, clock);
                    await Task.Delay(TimeSpan.Zero, clock, token);
                    var fake = new FakeTimeProvider();
                    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(1), fake);
                    var pending = Task.Delay(TimeSpan.FromSeconds(1), fake);
                    fake.Advance(TimeSpan.FromSeconds(1));
                    await pending;
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync("Future.Tests.Unit", Source);
    }

    [Test]
    public async Task It_distinguishes_unrelated_symbols_from_framework_types_and_infinite_values()
    {
        const string Source = """
            using System;
            class Task { public static void Delay(int delay) { } }
            class Thread { public static void Sleep(int delay) { } }
            class CancellationTokenSource { public CancellationTokenSource(int delay) { } }
            class TimeProvider { }
            class Timeout { public static readonly TimeSpan InfiniteTimeSpan = TimeSpan.Zero; }

            class Scheduler
            {
                void Run(TimeProvider clock, System.TimeProvider real)
                {
                    Task.Delay(1);
                    Thread.Sleep(1);
                    _ = new CancellationTokenSource(1);
                }

                void Queue(TimeProvider clock)
                {
                    _ = System.Threading.Tasks.Task.Delay(Timeout.InfiniteTimeSpan);
                }
            }
            """;

        await TimingAnalyzerTest.VerifyAsync(
            "Future.Tests.Unit",
            Source,
            ("EDFI1001", "Task.Delay", "System.Threading.Tasks.Task.Delay(Timeout.InfiniteTimeSpan)")
        );
    }
}
