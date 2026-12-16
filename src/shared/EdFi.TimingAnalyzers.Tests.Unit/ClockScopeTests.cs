// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
public class Given_clock_scope_at_an_implicit_timer
{
    private const string Imports = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.Time.Testing;

        """;

    [Test]
    public async Task It_checks_the_current_instance_and_its_base_types_only_when_this_is_available()
    {
        const string Source = """
            class Worker
            {
                readonly FakeTimeProvider _clock = new();
                Task startup = Task.Delay(1);
                Task Run() => Task.Delay(2);
                static Task Helper() => Task.Delay(3);
                Func<Task> Callback() => () => Task.Delay(4);
                Func<Task> Detached() => static () => Task.Delay(5);

                class Nested
                {
                    Task Run() => Task.Delay(6);
                }
            }

            class Parent
            {
                protected TimeProvider Clock { get; }
                public Parent(Task startup) { }
            }
            class Child : Parent
            {
                public Child() : base(Task.Delay(7)) { }
                Task Run() => Task.Delay(8);
            }

            class Hidden
            {
                private TimeProvider _clock;
                public TimeProvider Clock { private get; set; }
                public static TimeProvider Default { get; }
                public TimeProvider this[int key] => null;
                public TimeProvider WriteOnly { set { } }
            }
            class Other : Hidden
            {
                Task Run() => Task.Delay(9);
            }
            class FieldOwner { protected TimeProvider Provider; }
            class Derived : FieldOwner
            {
                Task Run(int Provider) => Task.Delay(10);
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1002", "Task.Delay(2)"),
            ("EDFI1001", "Task.Delay(3)"),
            ("EDFI1002", "Task.Delay(4)"),
            ("EDFI1001", "Task.Delay(5)"),
            ("EDFI1001", "Task.Delay(6)"),
            ("EDFI1001", "Task.Delay(7)"),
            ("EDFI1002", "Task.Delay(8)"),
            ("EDFI1001", "Task.Delay(9)"),
            ("EDFI1002", "Task.Delay(10)")
        );
    }

    [Test]
    public async Task It_distinguishes_primary_parameters_from_ordinary_constructor_parameters()
    {
        const string Source = """
            class Primary(FakeTimeProvider clock)
            {
                Task Startup { get; } = Task.Delay(1);
                Task Run() => Task.Delay(2);
                static Task Helper() => Task.Delay(3);
                Task Shadowed(int clock) => Task.Delay(4);
                Func<Task> Callback() => () => Task.Delay(5);

                class Nested
                {
                    Task Run() => Task.Delay(6);
                }
            }
            class Ordinary
            {
                public Ordinary(TimeProvider clock) { _ = Task.Delay(7); }
                Task Run() => Task.Delay(8);
            }
            class ByReference(in TimeProvider clock)
            {
                Task startup = Task.Delay(9);
                Task Run() => Task.Delay(10);
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1002", "Task.Delay(1)"),
            ("EDFI1002", "Task.Delay(2)"),
            ("EDFI1001", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)"),
            ("EDFI1001", "Task.Delay(6)"),
            ("EDFI1002", "Task.Delay(7)"),
            ("EDFI1001", "Task.Delay(8)"),
            ("EDFI1002", "Task.Delay(9)"),
            ("EDFI1001", "Task.Delay(10)")
        );
    }

    [Test]
    public async Task It_uses_only_readable_properties_one_level_into_a_parameter()
    {
        const string Source = """
            interface IClockSource { FakeTimeProvider Timer { get; } }
            interface IScope : IClockSource { }
            record Scope(TimeProvider Clock);
            class Options
            {
                public TimeProvider Clock { private get; set; }
                public Scope Nested { get; }
                public TimeProvider Field;
                public static TimeProvider Default { get; }
                public TimeProvider this[int key] => null;
                public TimeProvider WriteOnly { set { } }

                public static Task Inside(Options options) => Task.Delay(1);
            }
            class Worker(Scope scope)
            {
                Task Run() => Task.Delay(2);
                static Task Direct(IScope options) => Task.Delay(3);
                static Task Hidden(Options options) => Task.Delay(4);
                static Func<Task> Capture(Scope options) => () => Task.Delay(5);
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1002", "Task.Delay(1)"),
            ("EDFI1002", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)")
        );
    }

    [Test]
    public async Task It_excludes_a_clock_property_when_the_receiver_is_known_to_be_null()
    {
        const string Source = """
            #nullable enable
            record Scope(TimeProvider Clock);
            class Worker
            {
                static Task Run(Scope? scope)
                {
                    if (scope is null) return Task.Delay(1);
                    return Task.CompletedTask;
                }
            }
            """;

        await VerifyDelaysAsync(Source, ("EDFI1001", "Task.Delay(1)"));
    }

    [Test]
    public async Task It_excludes_a_null_clock_in_both_expression_and_block_bodied_methods()
    {
        const string Source = """
            #nullable enable
            class Worker
            {
                static Task Run(TimeProvider? clock) =>
                    clock is null ? Task.Delay(1) : Task.CompletedTask;
                static Task Block(TimeProvider? clock)
                {
                    return clock is null ? Task.Delay(2) : Task.CompletedTask;
                }
                static Task Inverted(TimeProvider? clock) =>
                    clock is not null ? Task.Delay(3) : Task.Delay(4);
                static Task InvertedBlock(TimeProvider? clock)
                {
                    return clock is not null ? Task.Delay(5) : Task.Delay(6);
                }
                static Task WithOtherClock(TimeProvider? clock, TimeProvider other) =>
                    clock is null ? Task.Delay(7) : Task.CompletedTask;
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)"),
            ("EDFI1001", "Task.Delay(6)"),
            ("EDFI1002", "Task.Delay(7)")
        );
    }

    [Test]
    public async Task It_excludes_a_null_clock_in_expression_bodied_local_functions_and_lambdas()
    {
        const string Source = """
            #nullable enable
            class Worker
            {
                static void Run()
                {
                    Func<TimeProvider?, Task> wait = clock =>
                        clock is null ? Task.Delay(1) : Task.Delay(2);
                    Task Local(TimeProvider? clock) =>
                        clock is not null ? Task.Delay(3) : Task.Delay(4);
                    Task WithOtherClock(TimeProvider? clock, TimeProvider other) =>
                        clock is null ? Task.Delay(5) : Task.CompletedTask;
                    Func<TimeProvider?, Task> mutable = (TimeProvider? clock) =>
                        clock is null ? Task.Delay(6) : Task.Run(() => clock = new FakeTimeProvider());
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1002", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)"),
            ("EDFI1002", "Task.Delay(6)")
        );
    }

    [Test]
    public async Task It_rejects_a_null_guard_when_the_expression_body_can_change_the_clock()
    {
        const string Source = """
            #nullable enable
            class Worker
            {
                static Task Run(TimeProvider? clock) =>
                    clock is null ? Task.Delay(Change(ref clock)) : Task.CompletedTask;
                static int Change(ref TimeProvider? clock)
                {
                    clock = new FakeTimeProvider();
                    return 1;
                }
                static Task Callback(TimeProvider? clock) =>
                    clock is null ? Task.Delay(2) : Task.Run(() => clock = new FakeTimeProvider());
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1002", "Task.Delay(Change(ref clock))"),
            ("EDFI1002", "Task.Delay(2)")
        );
    }

    [Test]
    public async Task It_reports_a_guarded_explicit_system_fallback_only_in_a_block_body()
    {
        const string Source = """
            #nullable enable
            class Worker
            {
                static Task Run(TimeProvider? clock) => clock is null
                    ? Task.Delay(TimeSpan.FromSeconds(1), clock ?? TimeProvider.System)
                    : Task.CompletedTask;
                static Task Block(TimeProvider? clock)
                {
                    return clock is null
                        ? Task.Delay(TimeSpan.FromSeconds(2), clock ?? TimeProvider.System)
                        : Task.CompletedTask;
                }
                static void Callbacks()
                {
                    Task Local(TimeProvider? clock) => clock is null
                        ? Task.Delay(TimeSpan.FromSeconds(3), clock ?? TimeProvider.System)
                        : Task.CompletedTask;
                    Func<TimeProvider?, Task> wait = clock => clock is null
                        ? Task.Delay(TimeSpan.FromSeconds(4), clock ?? TimeProvider.System)
                        : Task.CompletedTask;
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(TimeSpan.FromSeconds(2), clock ?? TimeProvider.System)")
        );
    }

    [Test]
    public async Task It_allows_static_functions_to_use_their_own_parameters_but_blocks_outer_captures()
    {
        const string Source = """
            class Worker
            {
                static void Start(FakeTimeProvider clock)
                {
                    Func<Task> Capture() => () => Task.Delay(1);
                    Func<int, Task> shadow = clock => Task.Delay(2);
                    static Func<Task> Detached() => () => Task.Delay(3);
                    static Func<Task> WithClock(TimeProvider own) => () => Task.Delay(4);
                    Func<Func<Task>> detached = static () =>
                    {
                        Task Inner() => Task.Delay(5);
                        return Inner;
                    };
                    Func<FakeTimeProvider, Task> direct = static own => Task.Delay(6);
                }

                static Task Constrained<T>(T clock) where T : TimeProvider => Task.Delay(7);
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1002", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1001", "Task.Delay(3)"),
            ("EDFI1002", "Task.Delay(4)"),
            ("EDFI1001", "Task.Delay(5)"),
            ("EDFI1002", "Task.Delay(6)"),
            ("EDFI1002", "Task.Delay(7)")
        );
    }

    [Test]
    public async Task It_allows_only_legal_captures_of_clocks()
    {
        const string Source = """
            struct Worker
            {
                TimeProvider Clock { get; }
                Func<Task> Callback() => () => Task.Delay(1);
                static Func<Task> ByReference(in TimeProvider clock) => () => Task.Delay(2);
                static Func<Task> Local()
                {
                    var clock = new FakeTimeProvider();
                    return () => Task.Delay(3);
                }
                static Func<Task> Detached()
                {
                    var clock = new FakeTimeProvider();
                    return static () => Task.Delay(4);
                }
                static Task LocalFunction()
                {
                    var clock = new FakeTimeProvider();
                    Task Run() => Task.Delay(5);
                    return Run();
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)")
        );
    }

    [Test]
    public async Task It_excludes_a_captured_clock_known_to_be_null()
    {
        const string Source = """
            #nullable enable
            class Worker
            {
                static Func<Task> Callback()
                {
                    TimeProvider? clock = null;
                    return () => { _ = clock?.GetTimestamp(); return Task.Delay(1); };
                }

                static Task LocalFunction()
                {
                    TimeProvider? clock;
                    Task Run() { _ = clock?.GetTimestamp(); return Task.Delay(2); }
                    clock = default;
                    return Run();
                }

                static Func<Task> Alias()
                {
                    TimeProvider? none = null;
                    TimeProvider? clock = none;
                    return () => { _ = clock?.GetTimestamp(); return Task.Delay(3); };
                }

                static Func<Task> AliasChain()
                {
                    FakeTimeProvider? none = default;
                    TimeProvider? alias = none;
                    TimeProvider? clock;
                    clock = alias;
                    return () => { _ = clock?.GetTimestamp(); return Task.Delay(4); };
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1001", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)")
        );
    }

    [TestCase("var other = new FakeTimeProvider();")]
    [TestCase("clock = new FakeTimeProvider();")]
    [TestCase("Replace(ref clock);")]
    public async Task It_reports_a_bypassed_clock_when_an_alias_can_change_or_another_clock_is_available(
        string setup
    )
    {
        var source = $$"""
            #nullable enable
            class Worker
            {
                static void Replace(ref TimeProvider? clock) => clock = new FakeTimeProvider();

                static Func<Task> Callback()
                {
                    TimeProvider? none = null;
                    TimeProvider? clock = none;
                    {{setup}}
                    return () => { _ = clock?.GetTimestamp(); return Task.Delay(1); };
                }
            }
            """;

        await VerifyDelaysAsync(source, ("EDFI1002", "Task.Delay(1)"));
    }

    [Test]
    public async Task It_checks_the_value_assigned_to_a_captured_clock_inside_the_callback()
    {
        const string Source = """
            #nullable enable
            class Worker
            {
                static Task Missing()
                {
                    TimeProvider? clock;
                    return Task.Run(() => { clock = null; return Task.Delay(1); });
                }
                static Task LocalFunction()
                {
                    TimeProvider? clock;
                    Task Run() { clock = default; return Task.Delay(2); }
                    return Run();
                }
                static Task Present()
                {
                    TimeProvider? clock;
                    return Task.Run(() => { clock = new FakeTimeProvider(); return Task.Delay(3); });
                }
                static Task WithOtherClock(TimeProvider other)
                {
                    TimeProvider? clock;
                    return Task.Run(() => { clock = null; return Task.Delay(4); });
                }
                static Task Replaced()
                {
                    TimeProvider? clock;
                    return Task.Run(() => { clock = null; Replace(ref clock); return Task.Delay(5); });
                }
                static void Replace(ref TimeProvider? clock) => clock = new FakeTimeProvider();
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1002", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)")
        );
    }

    [TestCase("return Task.Delay(1, cts.Token);")]
    [TestCase("{ return Task.Delay(1, cts.Token); }")]
    public async Task It_excludes_a_clock_assigned_null_before_a_using_statement_in_a_callback(string body)
    {
        var source = $$"""
            #nullable enable
            class Worker
            {
                static Task Run()
                {
                    TimeProvider? clock;
                    return Task.Run(() =>
                    {
                        clock = null;
                        using (var cts = new CancellationTokenSource())
                            {{body}}
                    });
                }
            }
            """;

        await VerifyDelaysAsync(source, ("EDFI1001", "Task.Delay(1, cts.Token)"));
    }

    [Test]
    public async Task It_recognizes_a_captured_clock_only_where_the_callback_has_definitely_assigned_it()
    {
        const string Source = """
            class Worker
            {
                static Func<Task> Callback()
                {
                    TimeProvider clock;
                    return async () =>
                    {
                        await Task.Delay(1);
                        clock = new FakeTimeProvider();
                        _ = clock.GetTimestamp();
                        await Task.Delay(2);
                    };
                }

                static Task LocalFunction(bool initialize)
                {
                    TimeProvider clock;
                    async Task Run()
                    {
                        if (initialize)
                        {
                            clock = new FakeTimeProvider();
                            _ = clock.GetTimestamp();
                            await Task.Delay(3);
                        }
                        await Task.Delay(4);
                    }
                    return Run();
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1002", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)")
        );
    }

    [Test]
    public async Task It_skips_clock_captures_that_depend_on_local_function_call_order()
    {
        const string Source = """
            class Worker
            {
                static void EarlyCall()
                {
                    Run();
                    var clock = new FakeTimeProvider();
                    void Run() => _ = Task.Delay(1);
                }
                static void EarlyConversion()
                {
                    Action action = Run;
                    var clock = new FakeTimeProvider();
                    void Run() => _ = Task.Delay(2);
                    action();
                }
                static void LateAssignment()
                {
                    TimeProvider clock;
                    void Run() => _ = Task.Delay(3);
                    clock = new FakeTimeProvider();
                    Run();
                }
                static void Nested()
                {
                    Run();
                    var clock = new FakeTimeProvider();
                    void Run()
                    {
                        Func<Task> inner = () => Task.Delay(4);
                        _ = inner();
                    }
                }
                static void WithFallback()
                {
                    var available = new FakeTimeProvider();
                    Run();
                    var late = new FakeTimeProvider();
                    void Run() => _ = Task.Delay(5);
                }
                static void AssignedBeforeBlock()
                {
                    var clock = new FakeTimeProvider();
                    {
                        Run();
                        void Run() => _ = Task.Delay(6);
                    }
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1001", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1002", "Task.Delay(5)"),
            ("EDFI1002", "Task.Delay(6)")
        );
    }

    [Test]
    public async Task It_excludes_a_clock_still_being_initialized_when_the_function_runs()
    {
        const string Source = """
            class Worker
            {
                static void Direct()
                {
                    var clock = Run();
                    TimeProvider Run() { _ = Task.Delay(1); return new FakeTimeProvider(); }
                }
                static void Indirect()
                {
                    var clock = Initialize(Run);
                    Task Run() => Task.Delay(2);
                }
                static TimeProvider Initialize(Func<Task> run) { _ = run(); return new FakeTimeProvider(); }
            }
            """;

        await VerifyDelaysAsync(Source, ("EDFI1001", "Task.Delay(1)"), ("EDFI1001", "Task.Delay(2)"));
    }

    [Test]
    public async Task It_requires_an_output_parameter_to_be_readable_at_the_timer()
    {
        const string Source = """
            class Worker
            {
                static void Start(out TimeProvider clock)
                {
                    _ = Task.Delay(1);
                    clock = new FakeTimeProvider();
                    _ = Task.Delay(2);
                }
            }
            """;

        await VerifyDelaysAsync(Source, ("EDFI1001", "Task.Delay(1)"), ("EDFI1002", "Task.Delay(2)"));
    }

    [Test]
    public async Task It_reports_the_bypassed_clock_only_for_implicit_timers()
    {
        const string Source =
            Imports
            + """
                class Worker
                {
                    private TimeProvider Clock { get; }
                    void Run()
                    {
                        using CancellationTokenSource deadline = new(TimeSpan.Zero);
                        using var controlled = new CancellationTokenSource(TimeSpan.Zero, Clock);
                        _ = Task.Delay(TimeSpan.Zero, Clock);
                        Thread.Sleep(1);
                    }
                }
                """;

        await TimingAnalyzerTest.VerifyAsync(
            "Worker.Tests.Unit",
            Source,
            ("EDFI1002", "CancellationTokenSource", "new(TimeSpan.Zero)"),
            ("EDFI1001", "Thread.Sleep", "Thread.Sleep(1)")
        );
        await TimingAnalyzerTest.VerifyAsync(
            "Worker",
            Source,
            ("EDFI1002", "CancellationTokenSource", "new(TimeSpan.Zero)")
        );
    }

    private static async Task VerifyDelaysAsync(
        string source,
        params (string Id, string Expression)[] expected
    )
    {
        var unit = expected.Select(e => (e.Id, "Task.Delay", e.Expression)).ToArray();
        await TimingAnalyzerTest.VerifyAsync("Worker.Tests.Unit", Imports + source, unit);
        await TimingAnalyzerTest.VerifyAsync(
            "Worker",
            Imports + source,
            unit.Where(e => e.Id == "EDFI1002").ToArray()
        );
    }
}
