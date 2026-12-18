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

            // Direct, local and captured receivers share the same clock scope.
            source.Append(";");
            var initialized = Statement(source, finiteSource, "var active = ");
            string activeReset = $"active{access}CancelAfter({scenario.Reset.Argument()})";
            var local = Statement(source, activeReset);
            var captured = Statement(source, activeReset, "Action renew = () => ");
            source.Append("\n        renew();");
            var stopped = Statement(
                source,
                $"active{access}CancelAfter({scenario.Reset.Argument(infinite: true)})"
            );

            // Resolving a callback created before assignment would require following its invocation.
            source.Append("\n        Source? pending = null;");
            var early = Statement(source, $"pending?.{finite}");
            var deferred = Statement(source, $"pending?.{finite}", "Action later = () => ");
            var assignment = Statement(
                source,
                infiniteSource,
                scenario.Coalesce ? "pending ??= " : "pending = "
            );
            source.Append("\n        later();");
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

            var (constructorId, resetId) = FiniteDiagnostics(origin, hasClock);
            return VerifyAsync(
                source,
                (constructorId, Constructor, creation),
                (resetId, Reset, chained),
                (constructorId, Constructor, initialized),
                (resetId, Reset, local),
                (resetId, Reset, captured),
                (null, Reset, stopped),
                (null, Reset, early),
                (null, Reset, deferred),
                (null, Constructor, assignment),
                (resetId, Reset, assigned),
                (null, Reset, disabled),
                (resetId, Reset, wrappedSource),
                (resetId, Reset, wrappedReceiver),
                (resetId, Reset, wrappedCreation)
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
    public Task It_requires_initialization_before_the_reset_without_following_branches_or_prior_iterations(
        [Values] bool hasClock
    ) => TimingAnalyzerTest.CheckPropertyAsync(_scenarios, scenario =>
        {
            var source = Start(hasClock);
            string assign = scenario.Coalesce ? "??=" : "=";
            string id = hasClock ? "EDFI1002" : "EDFI1001";
            var linked = Create(Origin.LinkedToFake, scenario.Deadline, infinite: false);
            source.Append(
                $$"""

                        Source? before = null, later = null, branch = null;
                        before {{assign}} new();
                        using var linked = {{linked}};
                        if (choose) branch {{assign}} new();
                        for (int i = 0; i < 2; i++)
                        {
                            Source? current = null;
                            current {{assign}} new();
                """
            );

            List<(string? Id, string Operation, TextSpan Span)> expected = [];
            foreach (var duration in new[] { scenario.Reset, scenario.Reset.OtherOverload() })
            {
                string reset = $"?.CancelAfter({duration.Argument()})";
                expected.Add((id, Reset, Statement(source, $"before{reset}")));
                expected.Add((id, Reset, Statement(source, $"linked{reset}")));
                expected.Add((id, Reset, Statement(source, $"current{reset}")));
                expected.Add((null, Reset, Statement(source, $"later{reset}")));
                expected.Add((null, Reset, Statement(source, $"branch{reset}")));
            }
            source.Append($"\n            later {assign} new();\n        }}");
            return VerifyAsync(source, expected.ToArray());
        });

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

    private static TimingSource Start(bool hasClock)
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
                void Run(bool choose, Func<TimeProvider> getProvider{{parameter}})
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
