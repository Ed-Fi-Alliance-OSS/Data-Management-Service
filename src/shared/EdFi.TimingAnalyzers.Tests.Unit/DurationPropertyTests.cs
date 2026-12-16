// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using CsCheck;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
[Category("TimingAnalyzerProperty")]
public class Given_Duration_properties
{
    public enum Operation
    {
        Delay,
        Sleep,
        Construction,
        Reset,
    }

    [Test]
    public Task It_recognizes_one_unchanged_signed_local_in_integer_duration_overloads(
        [Values] Operation operation,
        [Values] bool hasClock
    )
    {
        var scenarios =
            from type in Gen.OneOf("short", "sbyte", "int")
            from value in Gen.OneOf(-1, 0, 1)
            let declaration = $"{type} ms = {value};"
            from local in Gen.OneOf(
                new { Code = declaration, Infinite = value == -1 },
                new { Code = $"{declaration} if (count > 0) ms = 0;", Infinite = false },
                new
                {
                    Code = $"{declaration} static void Pass(ref {type} x) {{ }} Pass(ref ms);",
                    Infinite = false,
                },
                new { Code = $"{type} original = {value}; {type} ms = original;", Infinite = false }
            )
            from narrow in Gen.OneOf("short", "sbyte")
            select new
            {
                local.Code,
                local.Infinite,
                Narrow = narrow,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, local =>
        {
            var snippet = new Snippet(operation, hasClock);
            if (operation == Operation.Reset)
            {
                snippet.Append("        using var source = new CancellationTokenSource();");
            }
            snippet.Append($"        {local.Narrow} forever = Timeout.Infinite;");
            snippet.Check("forever", infinite: true, resetReceiver: "source");
            snippet.Check("(int)forever", infinite: true, resetReceiver: "source");
            snippet.Append($"        {local.Code}");
            snippet.Check("ms", infinite: local.Infinite, resetReceiver: "source");
            snippet.Check("(int)ms", infinite: local.Infinite, resetReceiver: "source");
            return snippet.VerifyAsync();
        });
    }

    [Test]
    public Task It_distinguishes_direct_and_unchanged_infinite_values_from_finite_controls(
        [Values] Operation operation,
        [Values] bool hasClock
    )
    {
        var scenarios =
            from milliseconds in Gen.Int[1, 1000]
            from microseconds in Gen.Int[1000, 10000]
            from named in Gen.Bool
            from grouped in Gen.Bool
            select new
            {
                Milliseconds = milliseconds,
                Microseconds = microseconds,
                Named = named,
                Grouped = grouped,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var snippet = new Snippet(operation, hasClock);
            int n = scenario.Milliseconds;
            string Factory(int microseconds) =>
                scenario.Named
                    ? $"TimeSpan.FromMilliseconds(microseconds: {microseconds}, milliseconds: -1)"
                    : $"TimeSpan.FromMilliseconds(-1, {microseconds})";

            // Vary which expressions share a declaration, covering both shapes in every sample.
            Pair("int", "Timeout.Infinite", "0", scenario.Grouped);
            Pair("int", $"{n} - {n + 1}", n.ToString(), !scenario.Grouped);
            Pair("TimeSpan", "Timeout.InfiniteTimeSpan", "interval", scenario.Grouped);
            Pair("TimeSpan", $"TimeSpan.FromMilliseconds({n}L - {n + 1})", "_budget", !scenario.Grouped);
            Pair(
                "TimeSpan",
                "TimeSpan.FromMilliseconds(-1d)",
                $"interval + TimeSpan.FromMilliseconds({n})",
                scenario.Grouped
            );
            Pair("TimeSpan", Factory(0), Factory(scenario.Microseconds), !scenario.Grouped);
            return snippet.VerifyAsync();

            void Pair(string type, string infinite, string finite, bool grouped)
            {
                string separator = grouped ? ", " : $";\n            {type} ";
                snippet.Append(
                    $"        {{\n            {type} control = {finite}{separator}forever = {infinite};"
                );
                snippet.Check(infinite, infinite: true);
                snippet.Check(finite, infinite: false);
                snippet.Check("forever", infinite: true);
                snippet.Check("control", infinite: false);
                snippet.Append($"            {type} cast = ({type})({infinite});");
                snippet.Check($"({type})({type})forever", infinite: true);
                snippet.Check($"({type})cast", infinite: true);
                snippet.Check($"({type})control", infinite: false);
                snippet.Append("        }");
            }
        });
    }

    [Test]
    public Task It_checks_millisecond_locals_in_time_span_factories(
        [Values] Operation operation,
        [Values] bool hasClock
    )
    {
        var scenarios =
            from finite in Gen.Int[0, 1000]
            from microseconds in Gen.Int[1000, 10000]
            from named in Gen.Bool
            select new
            {
                Finite = finite,
                Microseconds = microseconds,
                Named = named,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var snippet = new Snippet(operation, hasClock);
            int n = scenario.Finite;
            snippet.Append(
                $$"""
                        static void Pass<T>(ref T value) { }
                        long ms = {{n}}L - {{n + 1}}, finite = {{n}}, changed = -1, escaped = -1;
                        changed = finite;
                        Pass(ref escaped);
                        int integer = Timeout.Infinite, control = {{n}}, updated = -1, byRef = -1;
                        updated = control;
                        Pass(ref byRef);
                        double assigned;
                        assigned = -1d;
                """
            );

            string Factory(string value, int microseconds) =>
                scenario.Named
                    ? $"TimeSpan.FromMilliseconds(microseconds: {microseconds}, milliseconds: {value})"
                    : $"TimeSpan.FromMilliseconds({value}, {microseconds})";

            snippet.Check(Factory("-1L", 0), infinite: true);
            snippet.Check(Factory("ms", 0), infinite: true);
            snippet.Check(Factory("(long)ms", 0), infinite: true);
            snippet.Check(Factory("ms", scenario.Microseconds), infinite: false);
            snippet.Check(Factory("finite", 0), infinite: false);
            snippet.Check(Factory("changed", 0), infinite: false);
            snippet.Check(Factory("escaped", 0), infinite: false);
            foreach (string cast in new[] { "", "(long)", "(double)" })
            {
                snippet.Check($"TimeSpan.FromMilliseconds({cast}integer)", infinite: true);
                snippet.Check($"TimeSpan.FromMilliseconds({cast}control)", infinite: false);
                snippet.Check($"TimeSpan.FromMilliseconds({cast}updated)", infinite: false);
                snippet.Check($"TimeSpan.FromMilliseconds({cast}byRef)", infinite: false);
            }
            snippet.Check("TimeSpan.FromMilliseconds(unchecked((byte)integer))", infinite: false);
            snippet.Check("TimeSpan.FromMilliseconds(assigned)", infinite: true);
            return snippet.VerifyAsync();
        });
    }

    private sealed record Duration(string Type, string Infinite, string Finite);

    private static Gen<Duration> Durations() =>
        from milliseconds in Gen.Int[1, 1000]
        from useTimeout in Gen.Bool
        from asTimeSpan in Gen.Bool
        let minusOne = $"{milliseconds} - {milliseconds + 1}"
        select asTimeSpan
            ? new Duration(
                "TimeSpan",
                useTimeout ? "Timeout.InfiniteTimeSpan" : $"TimeSpan.FromMilliseconds({minusOne})",
                $"TimeSpan.FromMilliseconds({milliseconds})"
            )
            : new Duration("int", useTimeout ? "Timeout.Infinite" : minusOne, $"count + {milliseconds}");

    [Test]
    public Task It_exempts_only_unchanged_infinite_durations_declared_in_for_initializers(
        [Values] Operation operation,
        [Values] bool hasClock
    )
    {
        return TimingAnalyzerTest.CheckPropertyAsync(Durations(), duration =>
        {
            var (type, infinite, finite) = duration;
            var snippet = new Snippet(operation, hasClock);
            snippet.Append(
                $$"""
                        {{type}} outside = {{infinite}};
                        for ({{type}} moved = {{infinite}}; count > 0; count--)
                        {
                """
            );
            snippet.Check("outside", infinite: true);
            snippet.Check("moved", infinite: true);

            // Each write affects only its own declarator. The incrementor changes the second pass.
            snippet.Append(
                $$"""
                        }
                        count = 2;
                        for ({{type}} unchanged = {{infinite}}, control = {{finite}},
                                 sibling = {{infinite}}, copy = sibling = {{finite}},
                                 condition = {{infinite}}, body = {{infinite}}, step = {{infinite}};
                             count > 0 && (condition = {{finite}}) != {{infinite}};
                             count--, step = {{finite}})
                        {
                            body = {{finite}};
                """
            );
            snippet.Check("unchanged", infinite: true);
            snippet.Check("control", infinite: false);
            snippet.Check("sibling", infinite: false);
            snippet.Check("condition", infinite: false);
            snippet.Check("body", infinite: false);
            snippet.Check("step", infinite: false);

            snippet.Append(
                $$"""
                        }
                        static void Pass(ref {{type}} value) { }
                        void Set(out {{type}} value) => value = {{finite}};
                        count = 2;
                        for ({{type}} passed = {{infinite}}, output = {{infinite}}, aliased = {{infinite}};
                             count > 0; count--)
                        {
                            Pass(ref passed);
                            Set(out output);
                            ref var alias = ref aliased;
                            alias = {{finite}};
                """
            );
            snippet.Check("passed", infinite: false);
            snippet.Check("output", infinite: false);
            snippet.Check("aliased", infinite: false);
            snippet.Append("        }");
            return snippet.VerifyAsync();
        });
    }

    [Test]
    public Task It_exempts_only_unchanged_infinite_durations_assigned_before_or_after_a_local_function(
        [Values] Operation operation,
        [Values] bool hasClock
    )
    {
        return TimingAnalyzerTest.CheckPropertyAsync(Durations(), duration =>
        {
            var (type, infinite, finite) = duration;
            var snippet = new Snippet(operation, hasClock);
            snippet.Append(
                $$"""
                        {{type}} Replace(ref {{type}} value) => value = {{finite}};
                        {{type}} written = {{infinite}}, copy = written = {{finite}};
                        {{type}} passed = {{infinite}}, result = Replace(ref passed);
                        {{type}} early, earlyControl, earlyChanged, earlyEscaped;
                        {{type}} late, lateControl, lateChanged, lateEscaped;
                """
            );

            // Both sets of locals are assigned before Wait runs. Only one precedes its declaration.
            Assign("early");
            snippet.Append("        void Wait()\n        {");
            snippet.Check("written", infinite: false);
            snippet.Check("passed", infinite: false);
            foreach (string name in new[] { "early", "late" })
            {
                snippet.Check(name, infinite: true);
                snippet.Check($"{name}Control", infinite: false);
                snippet.Check($"{name}Changed", infinite: false);
                snippet.Check($"{name}Escaped", infinite: false);
            }
            snippet.Append("        }");
            Assign("late");
            snippet.Append("        Wait();");
            return snippet.VerifyAsync();

            void Assign(string name) =>
                snippet.Append(
                    $$"""
                            {{name}} = {{infinite}};
                            {{name}}Control = {{finite}};
                            {{name}}Changed = {{infinite}};
                            {{name}}Changed = {{finite}};
                            {{name}}Escaped = {{infinite}};
                            ref var {{name}}Alias = ref {{name}}Escaped;
                            {{name}}Alias = {{finite}};
                    """
                );
        });
    }

    private sealed class Snippet
    {
        private readonly TimingSource _source = new();
        private readonly List<(string? Id, string Operation, TextSpan Span)> _expected = [];
        private readonly Operation _operation;
        private readonly string _finiteId;

        public Snippet(Operation operation, bool hasClock)
        {
            _operation = operation;
            _finiteId = hasClock && operation != Operation.Sleep ? "EDFI1002" : "EDFI1001";
            string clock = hasClock ? ", TimeProvider clock" : "";
            _source.Append(
                $$"""
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                class Worker
                {
                    readonly TimeSpan _budget = TimeSpan.FromSeconds(1);
                    void Run(CancellationToken token, int count, TimeSpan interval{{clock}})
                    {
                """
            );
        }

        public void Append(string text) => _source.Append($"\n{text}");

        public void Check(
            string duration,
            bool infinite,
            string resetReceiver = "new CancellationTokenSource()"
        )
        {
            var (operation, expression) = _operation switch
            {
                Operation.Delay => ("Task.Delay", $"Task.Delay({duration}, token)"),
                Operation.Sleep => ("Thread.Sleep", $"Thread.Sleep({duration})"),
                Operation.Construction => (
                    "CancellationTokenSource",
                    $"new CancellationTokenSource({duration})"
                ),
                Operation.Reset => (
                    "CancellationTokenSource.CancelAfter",
                    $"{resetReceiver}.CancelAfter({duration})"
                ),
                _ => throw new ArgumentOutOfRangeException(),
            };
            Append("            ");
            var span = _source.Append(expression);
            _source.Append(";");
            _expected.Add((infinite ? null : _finiteId, operation, span));
        }

        public async Task VerifyAsync()
        {
            Append("    }\n}");
            await _source.VerifyAsync("Worker.Tests.Unit", _expected.ToArray());
            await _source.VerifyAsync("Worker", _expected.Where(o => o.Id == "EDFI1002").ToArray());
        }
    }
}
