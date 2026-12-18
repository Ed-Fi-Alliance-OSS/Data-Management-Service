// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using CsCheck;
using FluentAssertions;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
[Category("TimingAnalyzerProperty")]
public class Given_the_timing_analyzer_property_harness
{
    private sealed record Scenario(bool HasClock, int Delay, int Reset, bool Named);

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_matches_repeated_calls_and_nested_operations_by_span(bool hasClock)
    {
        var scenarios =
            from delay in Gen.Int[0, 1000]
            from reset in Gen.Int[0, 1000]
            from named in Gen.Bool
            select new Scenario(hasClock, delay, reset, named);

        await TimingAnalyzerTest.CheckPropertyAsync(scenarios, async scenario =>
        {
            var source = new TimingSource();
            string parameter = scenario.HasClock ? "TimeProvider clock" : "";
            string argumentName = scenario.Named ? "millisecondsDelay: " : "";
            string delay = $"Task.Delay({argumentName}{scenario.Delay})";
            source.Append(
                $$"""
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                class Worker
                {
                    void Run({{parameter}})
                    {
                """
            );
            source.Append("\n        _ = ");
            var first = source.Append(delay);
            source.Append(";\n        ");
            var creation = source.Append($"new CancellationTokenSource({argumentName}{scenario.Delay})");
            var suffix = source.Append($".CancelAfter({argumentName}{scenario.Reset})");
            var reset = TextSpan.FromBounds(creation.Start, suffix.End);
            source.Append(";\n        _ = ");
            var second = source.Append(delay);
            source.Append(";\n    }\n}");

            string id = scenario.HasClock ? "EDFI1002" : "EDFI1001";
            await source.VerifyAsync(
                "Worker.Tests.Unit",
                (id, "Task.Delay", first),
                (id, "CancellationTokenSource.CancelAfter", reset),
                (id, "CancellationTokenSource", creation),
                (id, "Task.Delay", second)
            );
        });
    }

    [Test]
    public async Task It_rejects_the_wrong_occurrence_when_only_the_second_has_a_clock()
    {
        const string Delay = "Task.Delay(1)";
        var source = new TimingSource();
        source.Append("using System;\nusing System.Threading.Tasks;\nclass Worker\n{\n    Task First() => ");
        var first = source.Append(Delay);
        source.Append(";\n    Task Second(TimeProvider clock) => ");
        var second = source.Append(Delay);
        source.Append(";\n}");

        await source.VerifyAsync("Backend", (null, "Task.Delay", first), ("EDFI1002", "Task.Delay", second));
        Func<Task> wrongOccurrence = () => source.VerifyAsync("Backend", ("EDFI1002", "Task.Delay", first));
        var failure = await wrongOccurrence.Should().ThrowAsync<AssertionException>();
        failure
            .Which.Message.Should()
            .Contain("Backend")
            .And.Contain("Task Second(TimeProvider clock) => Task.Delay(1);");
        failure.Which.Message.Should().Contain(first.ToString()).And.Contain(second.ToString());
    }
}
