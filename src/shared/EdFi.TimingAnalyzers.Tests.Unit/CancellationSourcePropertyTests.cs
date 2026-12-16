// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using CsCheck;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
[Category("TimingAnalyzerProperty")]
public class Given_CancellationSource_properties
{
    private const string Constructor = "CancellationTokenSource";
    private const string Reset = "CancellationTokenSource.CancelAfter";

    public enum Origin
    {
        Ordinary,
        LinkedToFake,
        Implicit,
        SystemTimer,
        Fake,
        Unknown,
    }

    private sealed record Duration(int Milliseconds, bool AsTimeSpan, bool Named)
    {
        public Duration OtherOverload() => this with { AsTimeSpan = !AsTimeSpan, Named = !Named };

        public string Argument(bool infinite = false)
        {
            string name = AsTimeSpan ? "delay" : "millisecondsDelay";
            string value = AsTimeSpan
                ? (infinite ? "Timeout.InfiniteTimeSpan" : $"TimeSpan.FromMilliseconds({Milliseconds})")
                : (infinite ? "Timeout.Infinite" : Milliseconds.ToString());
            return Named ? $"{name}: {value}" : value;
        }
    }

    private static readonly Gen<Duration> _durations =
        from milliseconds in Gen.Int[0, 1000]
        from asTimeSpan in Gen.Bool
        from named in Gen.Bool
        select new Duration(milliseconds, asTimeSpan, named);

    private sealed record Scenario(Duration Deadline, Duration Reset, bool Coalesce, bool Conditional);

    private static readonly Gen<Scenario> _scenarios =
        from deadline in _durations
        from reset in _durations
        from coalesce in Gen.Bool
        from conditional in Gen.Bool
        select new Scenario(deadline, reset, coalesce, conditional);

    [Test]
    public Task It_preserves_the_timer_for_direct_assigned_and_captured_resets(
        [Values] Origin origin,
        [Values] bool hasClock
    ) => TimingAnalyzerTest.CheckPropertyAsync(_scenarios, scenario =>
        {
            var source = Start(hasClock);
            string access = scenario.Conditional ? "?." : ".";
            string finiteSource = Create(origin, scenario.Deadline, infinite: false);
            string infiniteSource = Create(origin, scenario.Deadline, infinite: true);
            var otherOverload = scenario.Reset.OtherOverload();
            string finite = $"CancelAfter({otherOverload.Argument()})";

            // The direct reset and its receiver start at the same offset.
            source.Append("\n        ");
            var creation = source.Append(finiteSource);
            var suffix = source.Append($"{access}CancelAfter({scenario.Reset.Argument()})");
            var chained = TextSpan.FromBounds(creation.Start, suffix.End);

            // The first call sees null. The identical callback runs after assignment with its own clock.
            source.Append(";\n        Source? pending = null;");
            var early = Statement(source, $"pending?.{finite}");
            var captured = Statement(
                source,
                $"pending?.{finite}",
                "Action<TimeProvider> renew = injected => "
            );
            var assignment = Statement(
                source,
                infiniteSource,
                scenario.Coalesce ? "pending ??= " : "pending = "
            );
            source.Append("\n        renew(TimeProvider.System);");
            var assigned = Statement(source, $"pending{access}{finite}");
            var disabled = Statement(
                source,
                $"pending{access}CancelAfter({otherOverload.Argument(infinite: true)})"
            );

            // Identity casts on either side of the local definition preserve the timer.
            source.Append($"\n        var wrapped = (Source)(Source){infiniteSource};");
            var wrappedSource = Statement(source, $"wrapped{access}{finite}");
            var wrappedReceiver = Statement(source, $"((Source)(Source)pending){access}{finite}");
            var wrappedCreation = Statement(source, $"((Source){infiniteSource}){access}{finite}");

            source.Append("\n        Source active;");
            var initialized = Statement(source, finiteSource, "active = ");
            var stopped = Statement(
                source,
                $"active{access}CancelAfter({scenario.Reset.Argument(infinite: true)})"
            );

            var (constructorId, resetId) = FiniteDiagnostics(origin, hasClock);
            return VerifyAsync(
                source,
                (constructorId, Constructor, creation),
                (resetId, Reset, chained),
                (null, Reset, early),
                (FiniteDiagnostics(origin, hasClock: true).Reset, Reset, captured),
                (null, Constructor, assignment),
                (resetId, Reset, assigned),
                (null, Reset, disabled),
                (resetId, Reset, wrappedSource),
                (resetId, Reset, wrappedReceiver),
                (resetId, Reset, wrappedCreation),
                (constructorId, Constructor, initialized),
                (null, Reset, stopped)
            );
        });

    private static (string? Constructor, string? Reset) FiniteDiagnostics(Origin origin, bool hasClock)
    {
        string implicitId = hasClock ? "EDFI1002" : "EDFI1001";
        return origin switch
        {
            Origin.Ordinary or Origin.LinkedToFake => (null, implicitId),
            Origin.Implicit => (implicitId, implicitId),
            Origin.SystemTimer => ("EDFI1001", "EDFI1001"),
            Origin.Fake or Origin.Unknown => (null, null),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
    }

    private static string Create(Origin origin, Duration deadline, bool infinite)
    {
        if (origin == Origin.Ordinary)
        {
            return "new Source()";
        }
        if (origin == Origin.LinkedToFake)
        {
            return "Source.CreateLinkedTokenSource(new Source(TimeSpan.FromSeconds(1), new FakeTimeProvider()).Token)";
        }
        if (origin == Origin.Implicit)
        {
            return $"new Source({deadline.Argument(infinite)})";
        }

        string provider = origin switch
        {
            Origin.SystemTimer => "TimeProvider.System",
            Origin.Fake => "new FakeTimeProvider()",
            Origin.Unknown => "getProvider()",
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        string delay = (deadline with { AsTimeSpan = true }).Argument(infinite);
        return deadline.Named
            ? $"new Source(timeProvider: {provider}, {delay})"
            : $"new Source({delay}, {provider})";
    }

    [Test]
    public Task It_resets_only_the_source_retained_for_a_second_pass([Values] bool hasClock) =>
        TimingAnalyzerTest.CheckPropertyAsync(_durations, duration =>
        {
            var source = Start(hasClock);
            string finite = $"CancelAfter({duration.Argument()})";
            string alternate = $"CancelAfter({duration.OtherOverload().Argument()})";
            string infinite = $"CancelAfter({duration.OtherOverload().Argument(infinite: true)})";
            source.Append(
                """

                        Source? retained = null, guarded = null, inline = null, nested = null;
                        Source? fake = null, disabled = null, changed = null, escaped = null;
                        for (int i = 0; i < 2; i++)
                        {
                            Source? fresh = null;
                """
            );
            var reset = Statement(source, $"retained?.{finite}", "    ");
            var guarded = Statement(source, $"guarded?.{finite}", "    ");
            var inline = Statement(source, $"inline?.{alternate}", "    ");
            var nested = Statement(source, $"nested?.{alternate}", "    ");
            source.Append(
                $$"""

                            retained ??= new();
                            if (guarded is null) { guarded = new(); }
                            if (inline is null) inline = new();
                            { { nested ??= new(); } }
                            fresh?.{{finite}};
                            if (fresh is null) fresh = new();
                            fake?.{{finite}};
                            if (fake is null) { fake = new(TimeSpan.FromSeconds(1), new FakeTimeProvider()); }
                            disabled?.{{infinite}};
                            if (disabled is null) disabled = new();
                            changed?.{{alternate}};
                            if (changed is null) changed = new();
                            escaped?.{{alternate}};
                            if (escaped is null) escaped = new();
                        }
                        changed = new();
                        ref var alias = ref escaped;
                        Source? resumed = null, once = null;
                        for (int i = 0; i < 2; i++)
                        {
                """
            );
            var resumed = Statement(source, $"resumed?.{finite}", "    ");
            source.Append(
                $$"""

                            if (resumed is null) { resumed = new(); }
                            if (choose) continue;
                            once?.{{finite}};
                            if (once is null) { once = new(); }
                            break;
                        }
                """
            );

            string id = hasClock ? "EDFI1002" : "EDFI1001";
            return VerifyAsync(
                source,
                (id, Reset, reset),
                (id, Reset, guarded),
                (id, Reset, inline),
                (id, Reset, nested),
                (id, Reset, resumed)
            );
        });

    private sealed record GuardedAssignment(Duration Duration, bool TargetTyped, int Before, int After)
    {
        public string Write => TargetTyped ? "source = new();" : "source = new CancellationTokenSource();";

        public string WithReads =>
            string.Concat(Enumerable.Repeat("_ = i; ", Before))
            + Write
            + string.Concat(Enumerable.Repeat(" _ = source.Token;", After));
    }

    private static readonly Gen<GuardedAssignment> _guardedAssignments =
        from duration in _durations
        from targetTyped in Gen.Bool
        from before in Gen.Int[0, 3]
        from after in Gen.Int[before == 0 ? 1 : 0, 3]
        select new GuardedAssignment(duration, targetTyped, before, after);

    [Test]
    public Task It_requires_a_single_pass_allocation_to_reach_the_reset([Values] bool hasClock)
    {
        var branches =
            from exit in Gen.OneOf("return;", "throw new Exception();")
            from depth in Gen.Int[1, 3]
            from inverted in Gen.Bool
            select new
            {
                Exit = exit,
                Depth = depth,
                Inverted = inverted,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(branches, branch =>
        {
            var source = Start(hasClock, ", bool nested, bool separate");
            List<(string? Id, string Operation, TextSpan Span)> expected = [];
            void Check(string condition, int depth, string exit, bool opposite = false)
            {
                source.Append("\n        { Source? s = null;" + new string('{', depth));
                string write = $"{{ s = new(); {exit} }}";
                var (before, after) = (opposite, branch.Inverted) switch
                {
                    (true, true) => ($"if (!{condition}) ", $" else {write}"),
                    (true, false) => ($"if ({condition}) {write} else ", ""),
                    (false, true) => ($"if (!{condition}) {{ }} else {write} ", ""),
                    (false, false) => ($"if ({condition}) {write} ", ""),
                };
                var reset = Statement(source, "s?.CancelAfter(1)", before + new string('}', depth));
                source.Append(after + " }");
                string? id = !opposite && exit.Length == 0 ? (hasClock ? "EDFI1002" : "EDFI1001") : null;
                expected.Add((id, Reset, reset));
            }

            Check("choose", 0, "");
            Check("nested", branch.Depth, "");
            Check("separate", 0, "", opposite: true);
            // Independent guards keep every terminating assignment reachable.
            Check("separate", 0, branch.Exit, opposite: true);
            Check("choose", 0, branch.Exit);
            Check("nested", branch.Depth, branch.Exit);
            return VerifyAsync(source, expected.ToArray());
        });
    }

    [Test]
    public Task It_preserves_a_retained_reset_when_a_stable_guard_moves_inside_the_loop(
        [Values] bool hasClock
    )
    {
        var guards =
            from duration in _durations
            from condition in Gen.OneOf("choose", "!choose", "choose == true")
            from assignment in Gen.OneOf("s ??= new();", "s = new();")
            select new
            {
                Duration = duration,
                Condition = condition,
                Assignment = assignment,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(guards, guard =>
        {
            var source = Start(hasClock);
            List<(string? Id, string Operation, TextSpan Span)> expected = [];
            void Pair(int passes, bool fresh = false, bool stop = false)
            {
                // With the guard enabled, track the receiver at the start of each pass.
                bool live = false;
                bool resets = false;
                for (int i = 0; i < passes; i++)
                {
                    resets |= live;
                    if (stop)
                    {
                        break;
                    }
                    live = !fresh;
                }

                string? id = resets ? (hasClock ? "EDFI1002" : "EDFI1001") : null;
                const string Declaration = "Source? s = null;";
                string condition = $"if ({guard.Condition})";
                string loop = $"for (int i = 0; i < {passes}; i++)";
                foreach (bool inside in new[] { false, true })
                {
                    source.Append("\n        { " + (fresh ? "" : Declaration));
                    source.Append(inside ? $" {loop} {{ {condition} {{" : $" {condition} {{ {loop} {{");
                    if (fresh)
                    {
                        source.Append(Declaration);
                    }
                    var reset = Statement(source, $"s?.CancelAfter({guard.Duration.Argument()})");
                    var other = Statement(
                        source,
                        $"s?.CancelAfter({guard.Duration.OtherOverload().Argument()})"
                    );
                    source.Append(guard.Assignment + (stop ? " break;" : "") + " } } }");
                    expected.Add((id, Reset, reset));
                    expected.Add((id, Reset, other));
                }
            }

            Pair(2);
            Pair(1);
            Pair(2, fresh: true);
            Pair(2, stop: true);
            return VerifyAsync(source, expected.ToArray());
        });
    }

    public enum CounterLoop
    {
        Retained,
        BreakAfterWrite,
        FreshLocal,
        InfiniteReset,
        SinglePass,
        InvariantGuard,
        ToggledGuard,
        NullOnlyReset,
        ContinueBeforeCommonReset,
    }

    [Test]
    public Task It_follows_the_first_pass_allocation_to_the_second_pass_reset(
        [Values] CounterLoop loop,
        [Values] bool hasClock
    )
    {
        var guards =
            from beforeGuard in Gen.Bool
            from inverted in Gen.Bool
            from conditions in Gen.OneOf(("i == 0", "i != 0"), ("i is 0", "i is not 0"), ("i < 1", "i >= 1"))
            from header in Gen.OneOf("i < 2; i++", "i <= 1; i++", "i < count; i++", "i < count; i += 1")
            select new
            {
                BeforeGuard = beforeGuard,
                Inverted = inverted,
                First = conditions.Item1,
                Second = conditions.Item2,
                Header = header,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(guards, guard =>
        {
            var source = Start(hasClock, ", int count");
            const string Declaration = "Source? s = null;";
            if (loop != CounterLoop.FreshLocal)
            {
                source.Append($"\n        {Declaration}");
            }
            string header =
                loop == CounterLoop.SinglePass
                    ? (guard.Inverted ? "i <= 0; ++i" : "i < 1; i++")
                    : guard.Header;
            source.Append($"\n        for (int i = 0; {header}) {{ ");
            if (loop == CounterLoop.FreshLocal)
            {
                source.Append(Declaration);
            }
            string first = guard.First;
            string second = guard.Second;
            if (loop is CounterLoop.InvariantGuard or CounterLoop.ToggledGuard)
            {
                first = guard.Inverted ? "choose == true" : "choose";
                second = guard.Inverted ? "choose == false" : "!choose";
            }
            string write = loop == CounterLoop.BreakAfterWrite ? "{ s = new(); break; }" : "s = new();";
            var (before, after) = (guard.BeforeGuard, guard.Inverted) switch
            {
                (true, _) => ("", $" if ({first}) {write}"),
                (false, true) => ($"if ({second}) ", $" else {write}"),
                (false, false) => ($"if ({first}) {write} else ", ""),
            };
            if (loop == CounterLoop.NullOnlyReset)
            {
                before += "{ if (s is null) ";
                after = " }" + after;
            }
            if (loop == CounterLoop.ContinueBeforeCommonReset)
            {
                before = guard.Inverted
                    ? $"if ({second}) {{ }} else {{ s = new(); continue; }} "
                    : $"if ({first}) {{ s = new(); continue; }} ";
                after = "";
            }
            string delay = loop == CounterLoop.InfiniteReset ? "Timeout.Infinite" : "1";
            var reset = Statement(source, $"s?.CancelAfter({delay})", before);
            string tail = loop == CounterLoop.ToggledGuard ? " choose = !choose;" : "";
            source.Append($"{after}{tail} }}");
            string? id =
                loop
                    is CounterLoop.Retained
                        or CounterLoop.ToggledGuard
                        or CounterLoop.ContinueBeforeCommonReset
                || (loop == CounterLoop.InvariantGuard && guard.BeforeGuard)
                    ? (hasClock ? "EDFI1002" : "EDFI1001")
                    : null;
            return VerifyAsync(source, (id, Reset, reset));
        });
    }

    [Test]
    public Task It_preserves_reset_detection_when_the_null_guard_contains_unrelated_statements(
        [Values] bool hasClock
    ) => TimingAnalyzerTest.CheckPropertyAsync(_guardedAssignments, scenario =>
        {
            var source = Start(hasClock);
            var original = GuardedReset(source, scenario.Duration, scenario.Write);
            var expanded = GuardedReset(source, scenario.Duration, scenario.WithReads);

            string id = hasClock ? "EDFI1002" : "EDFI1001";
            return VerifyAsync(source, (id, Reset, original), (id, Reset, expanded));
        });

    [Test]
    public Task It_preserves_reset_diagnostics_when_the_null_check_is_inverted([Values] bool hasClock)
    {
        var layouts =
            from guard in _guardedAssignments
            from braced in Gen.Bool
            from sibling in Gen.Bool
            select new
            {
                guard.Duration,
                Write = braced ? $"{{ {guard.Write} }}" : guard.Write,
                guard.WithReads,
                Tail = sibling ? " _ = i;" : "",
            };

        return TimingAnalyzerTest.CheckPropertyAsync(layouts, scenario =>
        {
            var source = Start(hasClock);
            string reset = $"source.CancelAfter({scenario.Duration.Argument()})";
            string alternate = $"source.CancelAfter({scenario.Duration.OtherOverload().Argument()})";
            var original = LoopReset(
                source,
                $"if (source is null) {scenario.Write} else ",
                reset,
                scenario.Tail
            );
            var inverted = LoopReset(
                source,
                "if (source is not null) ",
                reset,
                $"else {scenario.Write}{scenario.Tail}"
            );
            var expanded = LoopReset(
                source,
                $"if (source is null) {{ {scenario.WithReads} }} else {{ ",
                alternate,
                "}" + scenario.Tail
            );
            var reversed = LoopReset(
                source,
                "if (source is not null) { ",
                alternate,
                $"}} else {{ {scenario.WithReads} }}{scenario.Tail}"
            );

            string id = hasClock ? "EDFI1002" : "EDFI1001";
            return VerifyAsync(
                source,
                (id, Reset, original),
                (id, Reset, inverted),
                (id, Reset, expanded),
                (id, Reset, reversed)
            );
        });
    }

    [Test]
    public Task It_follows_only_the_write_path_through_either_orientation_of_a_two_arm_guard(
        [Values] bool hasClock
    )
    {
        var layouts =
            from guard in _guardedAssignments
            from braced in Gen.Bool
            from returns in Gen.Bool
            select new
            {
                guard.Duration,
                guard.Write,
                Arm = braced ? $"{{ {guard.WithReads} }}" : guard.Write,
                Exit = returns ? "return;" : "break;",
            };

        return TimingAnalyzerTest.CheckPropertyAsync(layouts, scenario =>
        {
            var source = Start(hasClock);
            string id = hasClock ? "EDFI1002" : "EDFI1001";
            string early = $"source?.CancelAfter({scenario.Duration.Argument()})";
            string guarded = $"source.CancelAfter({scenario.Duration.OtherOverload().Argument()})";
            List<(string? Id, string Operation, TextSpan Span)> expected = [];

            // Both resets see the same value on the second pass, regardless of branch order.
            void Pair(string writeArm, string afterReset, string tail, string? expectedId)
            {
                foreach (bool inverted in new[] { false, true })
                {
                    source.Append("\n        { Source? source = null; for (int i = 0; i < 2; i++) {");
                    var before = Statement(source, early);
                    string prefix = inverted
                        ? "if (source is not null) { "
                        : $"if (source is null) {writeArm} else {{ ";
                    var inside = Statement(source, guarded, prefix);
                    source.Append($" {afterReset} }}");
                    if (inverted)
                    {
                        source.Append($" else {writeArm}");
                    }
                    source.Append($" {tail} }} }}");
                    expected.Add((expectedId, Reset, before));
                    expected.Add((expectedId, Reset, inside));
                }
            }

            source.Append($"\n        {{ Source? source = null; if (choose) {scenario.Write} else ");
            expected.Add((null, Reset, Statement(source, early)));
            source.Append(" }");

            Pair(scenario.Arm, scenario.Exit, "", id);
            Pair($"{{ {scenario.Write} {scenario.Exit} }}", "", "", null);
            Pair(scenario.Arm, "continue;", scenario.Exit, null);
            Pair($"{{ if (choose) continue; {scenario.Write} }}", "", scenario.Exit, null);
            Pair($"{{ {scenario.Write} if (choose) continue; }}", "", scenario.Exit, id);
            Pair(scenario.Arm, "", $"if (choose) continue; {scenario.Exit}", id);
            return VerifyAsync(source, expected.ToArray());
        });
    }

    [Test]
    public Task It_reports_an_else_arm_reset_only_when_the_assignment_reaches_the_next_iteration(
        [Values] bool hasClock
    ) => TimingAnalyzerTest.CheckPropertyAsync(_durations, duration =>
        {
            var source = Start(hasClock);
            string reset = $"source.CancelAfter({duration.Argument()})";
            TextSpan AfterWrite(string tail) =>
                LoopReset(source, "if (source is not null) ", reset, $"else {{ source = new(); {tail} }}");

            var fallsThrough = AfterWrite("");
            var resumed = AfterWrite("continue;");
            var optionalBreak = AfterWrite("if (choose) break;");
            var stopped = AfterWrite("break;");
            var returned = AfterWrite("return;");
            var readThenStopped = AfterWrite("_ = source.Token; break;");
            var breakAfterReset = LoopReset(
                source,
                "if (source is not null) { ",
                reset,
                "break; } else { source = new(); }"
            );

            string id = hasClock ? "EDFI1002" : "EDFI1001";
            return VerifyAsync(
                source,
                (id, Reset, fallsThrough),
                (id, Reset, resumed),
                (id, Reset, optionalBreak),
                (null, Reset, stopped),
                (null, Reset, returned),
                (null, Reset, readThenStopped),
                (id, Reset, breakAfterReset)
            );
        });

    [Test]
    public Task It_reports_a_guarded_reset_only_when_the_assignment_can_reach_the_next_iteration(
        [Values] bool hasClock
    ) => TimingAnalyzerTest.CheckPropertyAsync(_durations, duration =>
        {
            var source = Start(hasClock);
            var alternate = duration.OtherOverload();
            var read = GuardedReset(source, duration, "source = new(); _ = source.Token;");
            var resumed = GuardedReset(source, alternate, "source = new(); _ = source.Token; continue;");
            var optionalBreak = GuardedReset(source, duration, "source = new(); if (choose) break;");
            var stopped = GuardedReset(source, alternate, "source = new(); break;");
            var readThenStopped = GuardedReset(source, duration, "source = new(); _ = source.Token; break;");

            // With a break after the guard, only a continue after construction can carry the source.
            var early = GuardedReset(source, alternate, "if (choose) continue; source = new();", "break;");
            var late = GuardedReset(source, alternate, "source = new(); if (choose) continue;", "break;");
            var returned = GuardedReset(source, duration, "source = new(); return;");

            string id = hasClock ? "EDFI1002" : "EDFI1001";
            return VerifyAsync(
                source,
                (id, Reset, read),
                (id, Reset, resumed),
                (id, Reset, optionalBreak),
                (null, Reset, stopped),
                (null, Reset, readThenStopped),
                (null, Reset, early),
                (id, Reset, late),
                (null, Reset, returned)
            );
        });

    private static TextSpan GuardedReset(
        TimingSource source,
        Duration duration,
        string guardBody,
        string loopTail = ""
    ) =>
        LoopReset(
            source,
            "",
            $"source?.CancelAfter({duration.Argument()})",
            $"if (source is null) {{ {guardBody} }} {loopTail}"
        );

    private static TextSpan LoopReset(
        TimingSource source,
        string beforeReset,
        string expression,
        string afterReset
    )
    {
        source.Append(
            """

                    {
                        Source? source = null;
                        for (int i = 0; i < 2; i++)
                        {
            """
        );
        var reset = Statement(source, expression, $"        {beforeReset}");
        source.Append(
            $$"""

                            {{afterReset}}
                        }
                    }
            """
        );
        return reset;
    }

    [Test]
    public Task It_checks_construction_but_skips_resets_with_ambiguous_origins([Values] bool hasClock) =>
        TimingAnalyzerTest.CheckPropertyAsync(_scenarios, scenario =>
        {
            var source = Start(hasClock);
            string creation = Create(Origin.Implicit, scenario.Deadline, infinite: false);
            string access = scenario.Conditional ? "?." : ".";
            string reset = $"{access}CancelAfter({scenario.Reset.Argument()})";

            source.Append("\n        Source? changed = null;");
            var changed = Statement(source, creation, scenario.Coalesce ? "changed ??= " : "changed = ");
            source.Append("\n        changed = new Source();");
            var overwritten = Statement(source, $"changed{reset}");
            var mixed = Statement(
                source,
                creation,
                "var mixed = choose ? ",
                " : new Source(TimeSpan.Zero, new FakeTimeProvider())"
            );
            var conditional = Statement(source, $"mixed{reset}");
            var escaped = Statement(source, creation, "var escaped = ");
            source.Append("\n        ref var alias = ref escaped;");
            var byRef = Statement(
                source,
                $"escaped{access}CancelAfter({scenario.Reset.OtherOverload().Argument()})"
            );

            string id = hasClock ? "EDFI1002" : "EDFI1001";
            return VerifyAsync(
                source,
                (id, Constructor, changed),
                (null, Reset, overwritten),
                (id, Constructor, mixed),
                (null, Reset, conditional),
                (id, Constructor, escaped),
                (null, Reset, byRef)
            );
        });

    private static TimingSource Start(bool hasClock, string extraParameter = "")
    {
        var source = new TimingSource();
        string parameter = hasClock ? ", TimeProvider clock" : "";
        source.Append(
            $$"""
            #nullable enable
            using System;
            using System.Threading;
            using Microsoft.Extensions.Time.Testing;
            using Source = System.Threading.CancellationTokenSource;
            class Worker
            {
                void Run(bool choose, Func<TimeProvider> getProvider{{extraParameter}}{{parameter}})
                {
            """
        );
        return source;
    }

    private static TextSpan Statement(
        TimingSource source,
        string expression,
        string prefix = "",
        string suffix = ""
    )
    {
        source.Append($"\n        {prefix}");
        var span = source.Append(expression);
        source.Append($"{suffix};");
        return span;
    }

    private static async Task VerifyAsync(
        TimingSource source,
        params (string? Id, string Operation, TextSpan Span)[] operations
    )
    {
        source.Append("\n    }\n}");
        await source.VerifyAsync("Worker.Tests.Unit", operations);
        await source.VerifyAsync("Worker", operations.Where(o => o.Id == "EDFI1002").ToArray());
    }
}
