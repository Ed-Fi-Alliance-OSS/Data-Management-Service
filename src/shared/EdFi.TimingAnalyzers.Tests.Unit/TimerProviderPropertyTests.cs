// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using CsCheck;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
[Category("TimingAnalyzerProperty")]
public class Given_TimerProvider_properties
{
    public enum TimerMember
    {
        TimestampOnly,
        Hidden,
        Override,
        InheritedOverride,
    }

    private sealed record Usage(int Milliseconds, int Aliases, bool StandaloneAssignment, bool Cast);

    private static readonly Gen<Usage> _usages =
        from milliseconds in Gen.Int[0, 1000]
        from aliases in Gen.Int[0, 2]
        from standaloneAssignment in Gen.Bool
        from cast in Gen.Bool
        select new Usage(milliseconds, aliases, standaloneAssignment, cast);

    [Test]
    public Task It_checks_explicit_and_target_typed_construction_against_the_virtual_timer(
        [Values] TimerMember member,
        [Values] bool sealedProvider
    )
    {
        var scenarios =
            from suffix in Gen.Int[0, 100]
            from depth in Gen.Int[0, 3]
            from usage in _usages
            select new
            {
                Name = $"Clock{suffix}",
                Depth = depth,
                Usage = usage,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var source = Start();
            string parent = "TimeProvider";
            if (member == TimerMember.InheritedOverride)
            {
                source.Append($"class Delegating : TimeProvider {{ public override {FakeTimer} }}\n");
                parent = "Delegating";
            }
            for (int i = 0; i < scenario.Depth; i++)
            {
                source.Append($"class Layer{i} : {parent} {{ }}\n");
                parent = $"Layer{i}";
            }

            string timer = member switch
            {
                TimerMember.Hidden => $"public new {FakeTimer}",
                TimerMember.Override => $"public override {FakeTimer}",
                _ => "",
            };
            source.Append(
                $$"""
                {{(sealedProvider ? "sealed " : "")}}class {{scenario.Name}} : {{parent}}, IDisposable
                {
                    public void Dispose() { }
                    public override long GetTimestamp() => 42;
                    {{timer}}
                }
                class Worker
                {
                    void Run({{scenario.Name}} supplied)
                    {
                        var explicitClock = new {{scenario.Name}}();
                        {{scenario.Name}} targetClock = new();
                        using var declared = new {{scenario.Name}}();
                        using (var scoped = new {{scenario.Name}}())
                        {
                """
            );

            // A hidden method does not change virtual dispatch through TimeProvider.
            // Only the constructions guarantee the exact runtime type of an unsealed class.
            bool real = member is TimerMember.TimestampOnly or TimerMember.Hidden;
            var expected = AppendChecks(
                source,
                scenario.Usage,
                ("explicitClock", real),
                ("targetClock", real),
                ("declared", real),
                ("scoped", real),
                ("supplied", sealedProvider && real)
            );
            source.Append("\n        }");
            return VerifyAsync(source, expected);
        });
    }

    private const string FakeTimer = """
        ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new FakeTimeProvider().CreateTimer(callback, state, dueTime, period);
        """;

    [Test]
    public Task It_preserves_the_null_guard_across_unrelated_statements([Values] bool explicitProvider)
    {
        var guards =
            from negated in Gen.Bool
            from inElse in Gen.Bool
            from braces in Gen.Bool
            from statement in Gen.OneOf("return ", "", "_ = ")
            from prior in Gen.Int[1, 3]
            select new
            {
                Negated = negated,
                InElse = inElse,
                Braces = braces,
                Statement = statement,
                Prior = prior,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(guards, async guard =>
        {
            const string Done = "return Task.CompletedTask;";
            string branch = $"if (clock is {(guard.Negated ? "not " : "")}null) ";
            if (guard.InElse)
            {
                branch += Done + " else ";
            }
            string tail = guard.InElse && guard.Statement == "return " ? "" : Done;
            bool provenNull = guard.Negated == guard.InElse;
            string? id =
                provenNull ? "EDFI1001"
                : explicitProvider ? null
                : "EDFI1002";
            await VerifyOptionalDelayAsync(
                branch + (guard.Braces ? "{ " : "") + guard.Statement,
                OptionalDelay(explicitProvider),
                (guard.Braces ? "; } " : "; ") + tail,
                id
            );

            string before = branch + "{ " + string.Concat(Enumerable.Repeat("_ = clock; ", guard.Prior));
            string after = "; } " + tail;
            await VerifyOptionalDelayAsync(
                before + guard.Statement,
                OptionalDelay(explicitProvider),
                after,
                id
            );
            if (explicitProvider)
            {
                await VerifyOptionalDelayAsync(
                    before + "var provider = clock ?? TimeProvider.System; " + guard.Statement,
                    "Task.Delay(TimeSpan.FromSeconds(1), provider)",
                    after,
                    id
                );
            }
        });
    }

    [Test]
    public Task It_preserves_the_guarded_provider_across_source_declarations_and_resets()
    {
        var scenarios =
            from milliseconds in Gen.Int[1, 1000]
            from inverted in Gen.Bool
            from finiteDeadline in Gen.Bool
            from finiteReset in Gen.Bool
            select new
            {
                Milliseconds = milliseconds,
                Inverted = inverted,
                FiniteDeadline = finiteDeadline,
                FiniteReset = finiteReset,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, async scenario =>
        {
            var source = Start();
            List<(string? Id, string Operation, TextSpan Span)> expected = [];
            string guard = scenario.Inverted ? "if (clock is not null) return; else" : "if (clock is null)";
            source.Append("class Worker {");
            Check("Local", "var s = ");
            Check("Declared", "using var s = ");
            Check("Scoped", "using (CancellationTokenSource s = ", scoped: true);
            Check("Controlled", "using var s = ", fake: true);
            source.Append("\n}");
            await source.VerifyAsync("Worker.Tests.Unit", expected.ToArray());
            await source.VerifyAsync("Worker");

            void Check(string name, string declaration, bool scoped = false, bool fake = false)
            {
                string deadline = scenario.FiniteDeadline
                    ? $"TimeSpan.FromMilliseconds({scenario.Milliseconds})"
                    : "Timeout.InfiniteTimeSpan";
                string reset = scenario.FiniteReset ? scenario.Milliseconds.ToString() : "Timeout.Infinite";
                string? id = fake ? null : "EDFI1001";
                string fallback = fake ? "new FakeTimeProvider()" : "TimeProvider.System";
                string constructor = scoped ? "new" : "new CancellationTokenSource";
                source.Append($"\n    void {name}(TimeProvider? clock) {{ {guard} {{\n        {declaration}");
                var creation = source.Append($"{constructor}({deadline}, clock ?? {fallback})");
                source.Append(scoped ? ") " : "; ");
                var renewal = source.Append($"s.CancelAfter({reset})");
                source.Append(";\n    } }");
                expected.Add((scenario.FiniteDeadline ? id : null, "CancellationTokenSource", creation));
                expected.Add(
                    (scenario.FiniteReset ? id : null, "CancellationTokenSource.CancelAfter", renewal)
                );
            }
        });
    }

    [Test]
    public async Task It_preserves_other_clocks_and_requires_an_unmodified_parameter(
        [Values] bool explicitProvider
    )
    {
        const string Tail = "; return Task.CompletedTask;";
        const string Guard = "if (clock is null) return ";
        string? withClock = explicitProvider ? null : "EDFI1002";
        string delay = OptionalDelay(explicitProvider);
        await VerifyOptionalDelayAsync("return ", delay, ";", withClock);
        await VerifyOptionalDelayAsync(
            "if (clock is null) { clock = new FakeTimeProvider(); return ",
            delay,
            "; } return Task.CompletedTask;",
            withClock
        );
        await VerifyOptionalDelayAsync(
            "ref var alias = ref clock; " + Guard,
            OptionalDelay(explicitProvider, "Change(ref alias)"),
            Tail,
            withClock,
            extraMember: "static TimeSpan Change(ref TimeProvider? value) { value = new FakeTimeProvider(); return TimeSpan.FromSeconds(1); }"
        );
        await VerifyOptionalDelayAsync(Guard + "Task.Run(() => ", delay, ")" + Tail, withClock);
        await VerifyOptionalDelayAsync(
            Guard,
            delay,
            Tail,
            explicitProvider ? "EDFI1001" : "EDFI1002",
            extraParameter: ", TimeProvider other"
        );
        if (explicitProvider)
        {
            await VerifyOptionalDelayAsync(
                Guard,
                "Task.Delay(TimeSpan.FromSeconds(1), clock ?? new FakeTimeProvider())",
                Tail,
                null
            );
        }
    }

    private static string OptionalDelay(bool explicitProvider, string? duration = null) =>
        explicitProvider
            ? $"Task.Delay({duration ?? "TimeSpan.FromSeconds(1)"}, clock ?? TimeProvider.System)"
            : $"Task.Delay({duration ?? "1"})";

    private static async Task VerifyOptionalDelayAsync(
        string before,
        string delay,
        string after,
        string? id,
        string extraParameter = "",
        string extraMember = ""
    )
    {
        var source = Start();
        source.Append($"class Worker {{ static Task Run(TimeProvider? clock{extraParameter}) {{ {before}");
        var span = source.Append(delay);
        source.Append($"{after} }} {extraMember} }}");
        await source.VerifyAsync("Worker.Tests.Unit", (id, "Task.Delay", span));
        await source.VerifyAsync("Worker", (id == "EDFI1002" ? id : null, "Task.Delay", span));
    }

    [Test]
    public Task It_checks_captured_providers_assigned_before_or_after_a_local_function() =>
        CheckCapturedProvidersAsync(
            "TimeProvider",
            ("SystemClock", "clock = TimeProvider.System;", "clock", true),
            ("Timestamp", "clock = new TimestampClock();", "clock", true),
            ("Hidden", "clock = new HiddenClock();", "clock", true),
            ("Override", "clock = new ControlledClock();", "clock", false),
            ("Fake", "clock = new FakeTimeProvider();", "clock", false),
            ("Unknown", "clock = supplied;", "clock", false),
            ("Changed", "clock = TimeProvider.System; clock = supplied;", "clock", false),
            ("Escaped", "clock = TimeProvider.System; Replace(ref clock);", "clock", false)
        );

    [Test]
    public Task It_preserves_proven_null_fallback_diagnostics_across_local_function_assignment_order()
    {
        const string SystemFallback = "clock ?? TimeProvider.System";
        return CheckCapturedProvidersAsync(
            "TimeProvider?",
            ("Null", "clock = null;", SystemFallback, true),
            ("DefaultLiteral", "clock = default;", SystemFallback, true),
            ("TypedDefault", "clock = default(TimeProvider);", SystemFallback, true),
            ("FakeFallback", "clock = null;", "clock ?? new FakeTimeProvider()", false),
            ("Fake", "clock = new FakeTimeProvider();", SystemFallback, false),
            ("Unknown", "clock = supplied;", SystemFallback, false),
            ("Changed", "clock = null; clock = supplied;", SystemFallback, false),
            ("Escaped", "clock = null; Replace(ref clock);", SystemFallback, false)
        );
    }

    private static Task CheckCapturedProvidersAsync(
        string clockType,
        params (string Name, string Assignment, string Provider, bool Real)[] cases
    )
    {
        var scenarios =
            from milliseconds in Gen.Int[0, 1000]
            from named in Gen.Bool
            from asTimeSpan in Gen.Bool
            select new
            {
                Milliseconds = milliseconds,
                Named = named,
                AsTimeSpan = asTimeSpan,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, async scenario =>
        {
            var source = Start();
            List<(string? Id, string Operation, TextSpan Span)> expected = [];
            source.Append(
                $$"""
                class TimestampClock : TimeProvider { public override long GetTimestamp() => 42; }
                class HiddenClock : TimeProvider { public new {{FakeTimer}} }
                class ControlledClock : TimeProvider { public override {{FakeTimer}} }
                class Worker
                {
                    void Replace(ref {{clockType}} clock) => clock = new FakeTimeProvider();
                """
            );
            string delay = $"TimeSpan.FromMilliseconds({scenario.Milliseconds})";
            string reset = scenario.AsTimeSpan ? delay : scenario.Milliseconds.ToString();

            foreach (var (name, assignment, provider, real) in cases)
            {
                string arguments = scenario.Named
                    ? $"timeProvider: {provider}, delay: {delay}"
                    : $"{delay}, {provider}";
                string? id = real ? "EDFI1001" : null;
                foreach (bool before in new[] { true, false })
                {
                    source.Append(
                        $$"""

                            void {{name}}{{(before ? "Before" : "After")}}({{clockType}} supplied)
                            {
                                {{clockType}} clock;
                                {{(before ? assignment : "")}}
                                void Wait()
                                {
                        """
                    );
                    source.Append("\n            _ = ");
                    var wait = source.Append($"Task.Delay({arguments})");
                    source.Append(";\n            using var deadline = ");
                    var creation = source.Append($"new CancellationTokenSource({arguments})");
                    source.Append(";\n            ");
                    var renewal = source.Append($"deadline.CancelAfter({reset})");
                    source.Append(
                        $";\n        }}\n        {(before ? "" : assignment)}\n        Wait();\n    }}"
                    );
                    expected.Add((id, "Task.Delay", wait));
                    expected.Add((id, "CancellationTokenSource", creation));
                    expected.Add((id, "CancellationTokenSource.CancelAfter", renewal));
                }
            }
            source.Append("\n}");
            await source.VerifyAsync("Worker.Tests.Unit", expected.ToArray());
            await source.VerifyAsync("Worker");
        });
    }

    [TestCase("null", true)]
    [TestCase("default(TimeProvider)", true)]
    [TestCase("new FakeTimeProvider()", false)]
    [TestCase("optional", false)]
    public Task It_requires_a_proven_null_to_select_the_system_fallback(string initial, bool selectsSystem) =>
        TimingAnalyzerTest.CheckPropertyAsync(_usages, usage =>
        {
            var source = Start();
            source.Append(
                $$"""
                class Worker
                {
                    void Run(TimeProvider? optional)
                    {
                        TimeProvider? clock = {{initial}};
                        TimeProvider? changed = null;
                        changed = optional;
                        TimeProvider? escaped = null;
                        ref var target = ref escaped;
                        target = optional;
                """
            );

            var expected = AppendChecks(
                source,
                usage,
                ("clock ?? TimeProvider.System", selectsSystem),
                ("changed ?? TimeProvider.System", false),
                ("escaped ?? TimeProvider.System", false),
                ("TimeProvider.System ?? new FakeTimeProvider()", true)
            );
            return VerifyAsync(source, expected);
        });

    [Test]
    public Task It_distinguishes_unchanged_system_aliases_from_reassigned_and_escaped_aliases() =>
        TimingAnalyzerTest.CheckPropertyAsync(_usages, usage =>
        {
            var source = Start();
            source.Append(
                """
                class Worker
                {
                    void Replace(ref TimeProvider clock) => clock = new FakeTimeProvider();
                    void Run(TimeProvider supplied)
                    {
                        TimeProvider original = TimeProvider.System;
                        TimeProvider changed = original;
                        changed = supplied;
                        TimeProvider escaped = original;
                        Replace(ref escaped);
                """
            );

            var expected = AppendChecks(
                source,
                usage,
                ("original", true),
                ("changed", false),
                ("escaped", false),
                ("supplied", false),
                ("new FakeTimeProvider()", false)
            );
            return VerifyAsync(source, expected);
        });

    private static TimingSource Start()
    {
        var source = new TimingSource();
        source.Append(
            """
            #nullable enable
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.Time.Testing;

            """
        );
        return source;
    }

    private static List<(string? Id, string Operation, TextSpan Span)> AppendChecks(
        TimingSource source,
        Usage usage,
        params (string Provider, bool Real)[] providers
    )
    {
        List<(string? Id, string Operation, TextSpan Span)> expected = [];
        int nextAlias = 0;
        foreach (var (provider, real) in providers)
        {
            string value = usage.Cast ? $"(TimeProvider)({provider})" : provider;
            for (int i = 0; i < usage.Aliases; i++)
            {
                string alias = $"alias{nextAlias++}";
                source.Append($"\n        TimeProvider {alias}");
                if (usage.StandaloneAssignment)
                {
                    source.Append($";\n        {alias}");
                }
                source.Append($" = {value};");
                value = alias;
            }

            string arguments = $"TimeSpan.FromMilliseconds({usage.Milliseconds}), {value}";
            string? id = real ? "EDFI1001" : null;
            source.Append("\n        _ = ");
            expected.Add((id, "Task.Delay", source.Append($"Task.Delay({arguments})")));
            source.Append(";\n        _ = ");
            expected.Add(
                (id, "CancellationTokenSource", source.Append($"new CancellationTokenSource({arguments})"))
            );
            source.Append(";");
        }
        return expected;
    }

    private static async Task VerifyAsync(
        TimingSource source,
        List<(string? Id, string Operation, TextSpan Span)> expected
    )
    {
        source.Append("\n    }\n}");
        await source.VerifyAsync("Worker.Tests.Unit", expected.ToArray());
        await source.VerifyAsync("Worker");
    }
}
