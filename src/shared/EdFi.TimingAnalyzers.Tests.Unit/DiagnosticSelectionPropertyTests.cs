// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using CsCheck;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
[Category("TimingAnalyzerProperty")]
public class Given_DiagnosticSelection_properties
{
    private const string Delay = "Task.Delay";
    private const string Construction = "CancellationTokenSource";
    private const string Reset = "CancellationTokenSource.CancelAfter";
    private const string Sleep = "Thread.Sleep";

    private static readonly (string Name, bool Unit)[] _projects =
    [
        ("EdFi.DataManagementService.Backend.Tests.Unit", true),
        ("EdFi.DmsConfigurationService.Backend.Tests.Unit", true),
        ("EdFi.DataManagementService.Backend.Tests.Common", true),
        ("EdFi.DataManagementService.Backend", false),
        ("EdFi.DmsConfigurationService.Backend", false),
        ("EdFi.DataManagementService.Backend.Mssql.Tests.Integration", false),
        ("EdFi.DmsConfigurationService.Backend.Mssql.Tests.Integration", false),
        ("EdFi.DataManagementService.Tests.E2E", false),
        ("EdFi.DmsConfigurationService.Tests.E2E", false),
        ("Other.Backend.Tests.Common", false),
    ];

    private enum Provider
    {
        Implicit,
        System,
        Fake,
        Unknown,
    }

    private sealed record Call(string Operation, Provider Timer, bool Infinite, TextSpan Span)
    {
        public string? ExpectedId(bool hasClock, bool unit) =>
            (Operation, Timer, Infinite) switch
            {
                (_, _, true) => null,
                (Sleep, _, _) when unit => "EDFI1001",
                (Delay or Construction or Reset, Provider.Implicit, _) when hasClock => "EDFI1002",
                (Delay or Construction or Reset, Provider.Implicit or Provider.System, _) when unit =>
                    "EDFI1001",
                _ => null,
            };
    }

    private sealed record Scenario(
        bool HasClock,
        int Milliseconds,
        bool AsTimeSpan,
        bool TokenOnFiniteDelay,
        int Suffix
    );

    [Test]
    public Task It_selects_one_rule_per_operation_across_linked_and_renamed_helpers([Values] bool hasClock)
    {
        var scenarios =
            from milliseconds in Gen.Int[0, 1000]
            from asTimeSpan in Gen.Bool
            from withToken in Gen.Bool
            from suffix in Gen.Int[0, 100]
            select new Scenario(hasClock, milliseconds, asTimeSpan, withToken, suffix);

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, VerifyAsync);
    }

    private static async Task VerifyAsync(Scenario scenario)
    {
        var source = new TimingSource();
        source.Append(
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.Time.Testing;
            using Deadline = System.Threading.CancellationTokenSource;
            using Work = System.Threading.Tasks.Task;

            namespace Other
            {
                static class Task { public static void Delay(int delay) { } }
                static class Thread { public static void Sleep(int delay) { } }
                class CancellationTokenSource
                {
                    public CancellationTokenSource(int delay) { }
                    public void CancelAfter(int delay) { }
                }
            }
            """
        );
        List<Call> calls = [];
        AppendHelper(source, calls, scenario, renamed: false);
        AppendHelper(source, calls, scenario, renamed: true);

        foreach (var (project, unit) in _projects)
        {
            var expected = calls.Select(c => (c.ExpectedId(scenario.HasClock, unit), c.Operation, c.Span));
            await source.VerifyAsync(project, expected.ToArray());
        }
    }

    private static void AppendHelper(TimingSource source, List<Call> calls, Scenario scenario, bool renamed)
    {
        string type = renamed ? $"Worker{scenario.Suffix}" : "Helper";
        string method = renamed ? $"Schedule{scenario.Suffix}" : "Run";
        string task = renamed ? "Work" : "Task";
        string constructor = renamed ? "Deadline" : "CancellationTokenSource";
        string thread = renamed ? "global::System.Threading.Thread" : "Thread";
        string parameter = scenario.HasClock ? "TimeProvider clock" : "Func<TimeProvider> getProvider";
        string unknown = scenario.HasClock ? "clock" : "getProvider()";
        string interval = $"TimeSpan.FromMilliseconds({scenario.Milliseconds})";
        source.Append(
            $$"""

            static class {{type}}
            {
                static void Configure(TimeSpan timeout) { }
                static async Task {{method}}({{parameter}}, CancellationToken token, TaskCompletionSource signal)
                {
                    Other.Task.Delay({{scenario.Milliseconds}});
                    Other.Thread.Sleep({{scenario.Milliseconds}});
                    new Other.CancellationTokenSource({{scenario.Milliseconds}}).CancelAfter({{scenario.Milliseconds}});
                    Configure({{interval}});
                    _ = {{unknown}}.GetTimestamp();
                    await signal.Task;
            """
        );

        foreach (bool infinite in new[] { false, true })
        {
            AppendTimers(Provider.Implicit, null, infinite);
            AppendTimers(Provider.System, "TimeProvider.System", infinite);
            AppendTimers(Provider.Fake, "new FakeTimeProvider()", infinite);
            AppendTimers(Provider.Unknown, unknown, infinite);
        }
        source.Append("\n    }\n}");

        void AppendTimers(Provider provider, string? value, bool infinite)
        {
            bool asTimeSpan = value is not null || scenario.AsTimeSpan;
            string duration = (asTimeSpan, infinite) switch
            {
                (true, true) => "Timeout.InfiniteTimeSpan",
                (true, false) => interval,
                (false, true) => "Timeout.Infinite",
                (false, false) => scenario.Milliseconds.ToString(),
            };
            string name = asTimeSpan ? "delay" : "millisecondsDelay";
            string argument = renamed ? $"{name}: {duration}" : duration;
            string arguments =
                value is null ? argument
                : renamed ? $"timeProvider: {value}, {argument}"
                : $"{argument}, {value}";
            bool withToken = infinite ? !scenario.TokenOnFiniteDelay : scenario.TokenOnFiniteDelay;
            string delay =
                !withToken ? arguments
                : renamed ? $"cancellationToken: token, {arguments}"
                : $"{arguments}, token";

            source.Append("\n        {");
            Check(Delay, $"{task}.Delay({delay})", "_ = ");
            Check(Construction, $"new {constructor}({arguments})", "using var deadline = ");
            Check(Reset, $"deadline.CancelAfter({argument})");
            if (provider == Provider.Implicit)
            {
                Check(Sleep, $"{thread}.Sleep({duration})");
            }
            source.Append("\n        }");

            void Check(string operation, string expression, string prefix = "")
            {
                source.Append($"\n            {prefix}");
                calls.Add(new Call(operation, provider, infinite, source.Append(expression)));
                source.Append(";");
            }
        }
    }
}
