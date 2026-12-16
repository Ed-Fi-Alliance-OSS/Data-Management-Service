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
    public async Task It_checks_clock_assignment_at_calls_and_conversions_of_a_local_function()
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
                    Run();
                    action();
                }
                static void LateAssignment()
                {
                    TimeProvider clock;
                    void Run() => _ = Task.Delay(3);
                    _ = nameof(Run);
                    clock = new FakeTimeProvider();
                    Action action = Run;
                    Run();
                }
                static void LateDeclaration()
                {
                    void Run() => _ = Task.Delay(4);
                    var clock = new FakeTimeProvider();
                    Run();
                }
                static void AssignedInside()
                {
                    Run();
                    var clock = new FakeTimeProvider();
                    void Run()
                    {
                        _ = Task.Delay(5);
                        clock = new FakeTimeProvider();
                        _ = Task.Delay(6);
                    }
                }
            }
            """;

        await VerifyDelaysAsync(
            Source,
            ("EDFI1001", "Task.Delay(1)"),
            ("EDFI1001", "Task.Delay(2)"),
            ("EDFI1002", "Task.Delay(3)"),
            ("EDFI1001", "Task.Delay(4)"),
            ("EDFI1001", "Task.Delay(5)"),
            ("EDFI1002", "Task.Delay(6)")
        );
    }

    [Test]
    public async Task It_checks_captures_after_argument_evaluation_and_before_the_local_function_runs()
    {
        const string Source = """
            class Worker
            {
                static void Start()
                {
                    TimeProvider clock;
                    void Run(object value) => _ = Task.Delay(1);
                    Run(clock = new FakeTimeProvider());
                }
                static void AssignedOnReturn()
                {
                    TimeProvider clock;
                    Run();
                    void Run()
                    {
                        _ = Task.Delay(2);
                        clock = new FakeTimeProvider();
                    }
                }
            }
            """;

        await VerifyDelaysAsync(Source, ("EDFI1002", "Task.Delay(1)"), ("EDFI1001", "Task.Delay(2)"));
    }

    [Test]
    public async Task It_requires_the_same_clock_to_be_available_at_every_local_function_use()
    {
        const string Source = """
            class Worker
            {
                static void Start(bool choose)
                {
                    TimeProvider first, second;
                    if (choose)
                    {
                        first = new FakeTimeProvider();
                        Run();
                    }
                    else
                    {
                        second = new FakeTimeProvider();
                        Action action = Run;
                    }
                    first = second = new FakeTimeProvider();
                    void Run() => _ = Task.Delay(1);
                }
                static void WithFallback()
                {
                    var available = new FakeTimeProvider();
                    Run();
                    var late = new FakeTimeProvider();
                    void Run() => _ = Task.Delay(2);
                }
            }
            """;

        await VerifyDelaysAsync(Source, ("EDFI1001", "Task.Delay(1)"), ("EDFI1002", "Task.Delay(2)"));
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
