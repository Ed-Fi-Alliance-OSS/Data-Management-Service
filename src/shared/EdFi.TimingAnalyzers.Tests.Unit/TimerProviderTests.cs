// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
public class Given_an_explicit_timer_provider
{
    private const string Imports = """
        #nullable enable
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.Time.Testing;
        using Clock = System.TimeProvider;

        """;

    [Test]
    public async Task It_checks_the_bound_provider_and_duration_even_when_a_fake_clock_is_in_scope()
    {
        const string Source = """
            class Scheduler
            {
                void Run(FakeTimeProvider fake, TimeSpan delay, CancellationToken token)
                {
                    _ = Task.Delay(delay, Clock.System);
                    _ = Task.Delay(cancellationToken: token, timeProvider: Clock.System, delay: TimeSpan.Zero);
                    using CancellationTokenSource deadline = new(timeProvider: Clock.System, delay: delay);
                    _ = Task.Delay(Timeout.InfiniteTimeSpan, Clock.System, token);
                    using var never = new CancellationTokenSource(Timeout.InfiniteTimeSpan, Clock.System);
                    _ = Task.Delay(delay, fake, token);
                    using var controlled = new CancellationTokenSource(delay, new FakeTimeProvider());
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(delay, Clock.System)"),
            (
                "Task.Delay",
                "Task.Delay(cancellationToken: token, timeProvider: Clock.System, delay: TimeSpan.Zero)"
            ),
            ("CancellationTokenSource", "new(timeProvider: Clock.System, delay: delay)")
        );
    }

    [TestCase("OffsetSource", false)]
    [TestCase("OffsetSource", true)]
    [TestCase("AlternateClock", false)]
    [TestCase("AlternateClock", true)]
    public async Task It_distinguishes_timestamp_changes_from_timer_overrides(
        string name,
        bool delegateTimers
    )
    {
        const string Override = """
            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
                => inner.CreateTimer(callback, state, dueTime, period);
            """;
        var source = $$"""
            class {{name}} : TimeProvider
            {
                private readonly FakeTimeProvider inner = new();
                public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
                public override long GetTimestamp() => inner.GetTimestamp();
                public void CreateTimer() { }
                {{(delegateTimers ? Override : "")}}
            }
            sealed class Derived : {{name}} { }

            class Scheduler
            {
                void Start(TimeSpan delay, Derived clock)
                {
                    TimeProvider local = new {{name}}();
                    _ = Task.Delay(delay, local);
                    {{name}} targetTyped = new();
                    _ = Task.Delay(delay, targetTyped);
                    _ = Task.Delay(delay, clock);
                    using var deadline = new CancellationTokenSource(delay, new Derived());
                }
            }
            """;

        await VerifyAsync(
            source,
            delegateTimers
                ? []
                :
                [
                    ("Task.Delay", "Task.Delay(delay, local)"),
                    ("Task.Delay", "Task.Delay(delay, targetTyped)"),
                    ("Task.Delay", "Task.Delay(delay, clock)"),
                    ("CancellationTokenSource", "new CancellationTokenSource(delay, new Derived())"),
                ]
        );
    }

    [Test]
    public async Task It_follows_providers_constructed_in_a_using_statement()
    {
        const string Source = """
            class DisposableClock : TimeProvider, IDisposable
            {
                public void Dispose() { }
            }
            class Scheduler
            {
                void Run(DisposableClock supplied, TimeSpan delay)
                {
                    using (var real = new DisposableClock())
                    {
                        _ = Task.Delay(delay, real);
                        using var deadline = new CancellationTokenSource(Timeout.InfiniteTimeSpan, real);
                        deadline.CancelAfter(1);
                    }
                    using (DisposableClock other = new(), unknown = supplied)
                    {
                        _ = new CancellationTokenSource(delay, other);
                        _ = Task.Delay(delay, unknown);
                    }
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(delay, real)"),
            ("CancellationTokenSource.CancelAfter", "deadline.CancelAfter(1)"),
            ("CancellationTokenSource", "new CancellationTokenSource(delay, other)")
        );
    }

    [Test]
    public async Task It_follows_unchanged_aliases_but_skips_writes_and_ref_escapes()
    {
        const string Source = """
            class Scheduler
            {
                void Replace(ref TimeProvider clock) => clock = new FakeTimeProvider();
                void Start(TimeSpan delay)
                {
                    var original = TimeProvider.System;
                    TimeProvider alias = original;
                    Func<Task> wait = () => Task.Delay(delay, alias);
                    using var deadline = new CancellationTokenSource(delay, original);

                    var changed = TimeProvider.System;
                    changed = new FakeTimeProvider();
                    _ = Task.Delay(delay, changed);
                    var captured = TimeProvider.System;
                    Action reset = () => captured = new FakeTimeProvider();
                    reset();
                    _ = Task.Delay(delay, captured);
                    var escaped = TimeProvider.System;
                    Replace(ref escaped);
                    using CancellationTokenSource controlled = new(delay, escaped);
                    var indirect = TimeProvider.System;
                    ref var target = ref indirect;
                    target = new FakeTimeProvider();
                    _ = Task.Delay(delay, indirect);
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(delay, alias)"),
            ("CancellationTokenSource", "new CancellationTokenSource(delay, original)")
        );
    }

    [Test]
    public async Task It_checks_an_unknown_duration_but_skips_an_unknown_provider()
    {
        const string Source = """
            class Scheduler
            {
                static void Replace(out TimeSpan delay, out TimeProvider clock) =>
                    (delay, clock) = (TimeSpan.Zero, new FakeTimeProvider());

                void Start()
                {
                    var delay = Timeout.InfiniteTimeSpan;
                    var clock = TimeProvider.System;
                    Replace(out delay, out clock);
                    _ = Task.Delay(delay, TimeProvider.System);
                    _ = Task.Delay(TimeSpan.Zero, clock);
                }
            }
            """;

        await VerifyAsync(Source, ("Task.Delay", "Task.Delay(delay, TimeProvider.System)"));
    }

    [TestCase("TimeProvider real = TimeProvider.System, fake = new FakeTimeProvider();")]
    [TestCase("TimeProvider real = TimeProvider.System; TimeProvider fake = new FakeTimeProvider();")]
    [TestCase("TimeProvider real, fake; real = TimeProvider.System; fake = new FakeTimeProvider();")]
    public async Task It_distinguishes_real_and_fake_timer_providers(string declarations)
    {
        var source = $$"""
            class Scheduler
            {
                static void Start(TimeSpan delay)
                {
                    {{declarations}}
                    _ = Task.Delay(delay, real);
                    _ = Task.Delay(delay, fake);
                }
            }
            """;

        await VerifyAsync(source, ("Task.Delay", "Task.Delay(delay, real)"));
    }

    [Test]
    public async Task It_follows_unconditional_provider_assignments_without_other_writes()
    {
        const string Source = """
            class RealClock(Action replace) : TimeProvider
            {
                public void Replace() => replace();
            }
            class Scheduler
            {
                static void Start(TimeSpan delay, bool choose)
                {
                    TimeProvider original, alias;
                    original = TimeProvider.System;
                    alias = original;
                    _ = Task.Delay(delay, alias);

                    TimeProvider changed;
                    changed = TimeProvider.System;
                    Action replace = () => changed = new FakeTimeProvider();
                    replace();
                    _ = Task.Delay(delay, changed);
                    TimeProvider nested;
                    nested = new RealClock(() => nested = new FakeTimeProvider());
                    ((RealClock)nested).Replace();
                    _ = Task.Delay(delay, nested);
                    TimeProvider initialized = new RealClock(() => initialized = new FakeTimeProvider());
                    ((RealClock)initialized).Replace();
                    _ = Task.Delay(delay, initialized);
                    TimeProvider unchanged = new RealClock(() => { });
                    _ = Task.Delay(delay, unchanged);
                    TimeProvider escaped;
                    escaped = TimeProvider.System;
                    ref var target = ref escaped;
                    target = new FakeTimeProvider();
                    _ = Task.Delay(delay, escaped);
                    TimeProvider conditional;
                    if (choose) conditional = TimeProvider.System;
                    else return;
                    _ = Task.Delay(delay, conditional);
                    TimeProvider later;
                    Task Wait() => Task.Delay(delay, later);
                    later = TimeProvider.System;
                    _ = Wait();

                    // Only a direct value can be followed forward. Alias chains must lead backwards.
                    TimeProvider indirect;
                    Task WaitIndirect() => Task.Delay(delay, indirect);
                    indirect = original;
                    _ = WaitIndirect();
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(delay, alias)"),
            ("Task.Delay", "Task.Delay(delay, unchanged)"),
            ("Task.Delay", "Task.Delay(delay, later)")
        );
    }

    [Test]
    public async Task It_follows_a_read_only_sibling_alias_but_skips_reassigned_providers()
    {
        const string Source = """
            class Scheduler
            {
                static void Start(TimeSpan delay)
                {
                    TimeProvider original = TimeProvider.System, alias = original;
                    TimeProvider changed = TimeProvider.System, copy = changed = new FakeTimeProvider();
                    TimeProvider replaced = TimeProvider.System, other = new FakeTimeProvider();
                    replaced = other;
                    _ = Task.Delay(delay, alias);
                    _ = Task.Delay(delay, changed);
                    _ = Task.Delay(delay, replaced);

                    for (TimeProvider stable = TimeProvider.System, swapped = stable; ; )
                    {
                        swapped = new FakeTimeProvider();
                        _ = Task.Delay(delay, stable);
                        _ = Task.Delay(delay, swapped);
                        break;
                    }
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(delay, alias)"),
            ("Task.Delay", "Task.Delay(delay, stable)")
        );
    }

    [Test]
    public async Task It_requires_a_proven_null_before_reporting_a_system_fallback()
    {
        const string Source = """
            class Scheduler
            {
                void Start(TimeSpan delay, TimeProvider? injected)
                {
                    TimeProvider? missing = null;
                    _ = Task.Delay(delay, missing ?? TimeProvider.System);
                    var fallback = default(TimeProvider) ?? TimeProvider.System;
                    using var deadline = new CancellationTokenSource(delay, fallback);

                    _ = Task.Delay(delay, injected ?? TimeProvider.System);
                    TimeProvider? changed = null;
                    changed ??= new FakeTimeProvider();
                    _ = Task.Delay(delay, changed ?? TimeProvider.System);
                    TimeProvider? fake = new FakeTimeProvider();
                    using CancellationTokenSource controlled = new(delay, fake ?? TimeProvider.System);
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(delay, missing ?? TimeProvider.System)"),
            ("CancellationTokenSource", "new CancellationTokenSource(delay, fallback)")
        );
    }

    [Test]
    public async Task It_reports_a_guarded_constructor_fallback_only_for_an_unchanged_parameter_in_a_block(
        [Values] bool blockBody,
        [Values] bool installsFake
    )
    {
        const string Delay = "Task.Delay(Interval, clock ?? TimeProvider.System)";
        const string Statement = $"_ = clock is null ? {Delay} : Task.CompletedTask;";
        var callback = installsFake ? "() => clock = controlled" : "() => { }";
        var body = blockBody ? $"{{ {Statement} }}" : $"=> {Statement}";
        var source = $$"""
            class SchedulerBase(Action setClock)
            {
                protected TimeSpan Interval
                {
                    get
                    {
                        setClock();
                        return TimeSpan.FromSeconds(1);
                    }
                }
            }

            class Scheduler : SchedulerBase
            {
                public Scheduler(TimeProvider? clock, FakeTimeProvider controlled)
                    : base({{callback}}) {{body}}
            }
            """;

        await VerifyAsync(source, blockBody && !installsFake ? [("Task.Delay", Delay)] : []);
    }

    [Test]
    public async Task It_keeps_an_unchanged_clock_null_throughout_the_guarded_block()
    {
        const string Source = """
            class Scheduler
            {
                static async Task Run(TimeProvider? clock, TimeSpan delay)
                {
                    if (clock is null)
                    {
                        await Task.Delay(1);
                        await Task.Delay(2);
                        await Task.Delay(delay, clock ?? TimeProvider.System);
                        var provider = clock ?? TimeProvider.System;
                        await Task.Delay(delay, provider);
                    }
                }
            }
            """;

        await VerifyAsync(
            Source,
            ("Task.Delay", "Task.Delay(1)"),
            ("Task.Delay", "Task.Delay(2)"),
            ("Task.Delay", "Task.Delay(delay, clock ?? TimeProvider.System)"),
            ("Task.Delay", "Task.Delay(delay, provider)")
        );
    }

    [Test]
    public async Task It_retains_the_guarded_system_fallback_for_a_declared_source_and_its_reset()
    {
        const string Source = """
            class Scheduler
            {
                void Run(TimeProvider? clock)
                {
                    if (clock is null)
                    {
                        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1), clock ?? TimeProvider.System);
                        source.CancelAfter(1);
                    }
                    if (clock is null)
                    {
                        using var source = new CancellationTokenSource(1);
                    }
                    if (clock is null)
                        using (new CancellationTokenSource(2)) { }
                    if (clock is null)
                    {
                        Func<Task> wait = () => Task.Delay(TimeSpan.Zero, clock ?? TimeProvider.System);
                        Task Later() => Task.Delay(TimeSpan.Zero, clock ?? TimeProvider.System);
                    }
                }

                void Changed(TimeProvider? clock)
                {
                    if (clock is null)
                    {
                        using var source = new CancellationTokenSource(Replace(ref clock), clock ?? TimeProvider.System);
                    }
                }
                TimeSpan Replace(ref TimeProvider? clock)
                {
                    clock = new FakeTimeProvider();
                    return TimeSpan.Zero;
                }
            }
            """;

        await VerifyAsync(
            Source,
            (
                "CancellationTokenSource",
                "new CancellationTokenSource(TimeSpan.FromSeconds(1), clock ?? TimeProvider.System)"
            ),
            ("CancellationTokenSource.CancelAfter", "source.CancelAfter(1)"),
            ("CancellationTokenSource", "new CancellationTokenSource(1)"),
            ("CancellationTokenSource", "new CancellationTokenSource(2)")
        );
    }

    [Test]
    public async Task It_reports_the_system_fallback_when_null_is_assigned_after_the_local_function()
    {
        const string Source = """
            class Scheduler
            {
                Task Start(TimeSpan delay)
                {
                    TimeProvider? clock;
                    Task Wait() => Task.Delay(delay, clock ?? TimeProvider.System);
                    clock = null;
                    return Wait();
                }
            }
            """;

        await VerifyAsync(Source, ("Task.Delay", "Task.Delay(delay, clock ?? TimeProvider.System)"));
    }

    [Test]
    public async Task It_does_not_assume_an_optional_concrete_provider_will_be_used()
    {
        const string Source = """
            sealed class CustomClock : TimeProvider { }
            class Scheduler
            {
                void Start(TimeSpan delay, CustomClock? optional, TimeProvider other)
                {
                    _ = Task.Delay(delay, optional ?? other);
                    var fake = TimeProvider.System as FakeTimeProvider ?? new FakeTimeProvider();
                    _ = Task.Delay(delay, fake);
                    var real = TimeProvider.System;
                    _ = Task.Delay(delay, real ?? other);
                }
            }
            """;

        await VerifyAsync(Source, ("Task.Delay", "Task.Delay(delay, real ?? other)"));
    }

    [Test]
    public async Task It_does_not_guess_the_timer_behind_a_base_type_or_a_lookalike_property()
    {
        const string Source = """
            class Options
            {
                public static TimeProvider System => new FakeTimeProvider();
            }
            class Scheduler
            {
                void Start(TimeSpan delay, TimeProvider injected)
                {
                    var local = injected;
                    _ = Task.Delay(delay, local);
                    _ = Task.Delay(delay, Options.System);
                    using var deadline = new CancellationTokenSource(delay, injected);
                }
            }
            """;

        await VerifyAsync(Source);
    }

    private static async Task VerifyAsync(
        string source,
        params (string Operation, string Expression)[] realTimers
    )
    {
        await TimingAnalyzerTest.VerifyAsync(
            "Worker.Tests.Unit",
            Imports + source,
            realTimers.Select(t => ("EDFI1001", t.Operation, t.Expression)).ToArray()
        );
        await TimingAnalyzerTest.VerifyAsync("Worker", Imports + source);
    }
}
