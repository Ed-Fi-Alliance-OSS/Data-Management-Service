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
                {{(sealedProvider ? "sealed " : "")}}class {{scenario.Name}} : {{parent}}
                {
                    public override long GetTimestamp() => 42;
                    {{timer}}
                }
                class Worker
                {
                    void Run({{scenario.Name}} supplied)
                    {
                        var explicitClock = new {{scenario.Name}}();
                        {{scenario.Name}} targetClock = new();
                """
            );

            // A hidden method does not change virtual dispatch through TimeProvider.
            // Only the constructions guarantee the exact runtime type of an unsealed class.
            bool real = member is TimerMember.TimestampOnly or TimerMember.Hidden;
            return VerifyAsync(
                source,
                scenario.Usage,
                ("explicitClock", real),
                ("targetClock", real),
                ("supplied", sealedProvider && real)
            );
        });
    }

    private const string FakeTimer = """
        ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new FakeTimeProvider().CreateTimer(callback, state, dueTime, period);
        """;

    [Test]
    public Task It_checks_captured_providers_assigned_before_or_after_a_local_function()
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
                    void Replace(ref TimeProvider clock) => clock = new FakeTimeProvider();
                """
            );
            string delay = $"TimeSpan.FromMilliseconds({scenario.Milliseconds})";
            string arguments = scenario.Named ? $"timeProvider: clock, delay: {delay}" : $"{delay}, clock";
            string reset = scenario.AsTimeSpan ? delay : scenario.Milliseconds.ToString();

            Pair("SystemClock", "TimeProvider.System", true);
            Pair("Timestamp", "new TimestampClock()", true);
            Pair("Hidden", "new HiddenClock()", true);
            Pair("Override", "new ControlledClock()", false);
            Pair("Fake", "new FakeTimeProvider()", false);
            Pair("Unknown", "supplied", false);
            Pair("Changed", "TimeProvider.System", false, " clock = supplied;");
            Pair("Escaped", "TimeProvider.System", false, " Replace(ref clock);");
            source.Append("\n}");
            await source.VerifyAsync("Worker.Tests.Unit", expected.ToArray());
            await source.VerifyAsync("Worker");

            void Pair(string name, string value, bool real, string update = "")
            {
                string? id = real ? "EDFI1001" : null;
                string assignment = $"clock = {value};{update}";
                foreach (bool before in new[] { true, false })
                {
                    source.Append(
                        $$"""

                            void {{name}}{{(before ? "Before" : "After")}}(TimeProvider supplied)
                            {
                                TimeProvider clock;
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

            return VerifyAsync(
                source,
                usage,
                ("clock ?? TimeProvider.System", selectsSystem),
                ("changed ?? TimeProvider.System", false),
                ("escaped ?? TimeProvider.System", false),
                ("TimeProvider.System ?? new FakeTimeProvider()", true)
            );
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

            return VerifyAsync(
                source,
                usage,
                ("original", true),
                ("changed", false),
                ("escaped", false),
                ("supplied", false),
                ("new FakeTimeProvider()", false)
            );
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

    private static async Task VerifyAsync(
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

        source.Append("\n    }\n}");
        await source.VerifyAsync("Worker.Tests.Unit", expected.ToArray());
        await source.VerifyAsync("Worker");
    }
}
