// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

internal static class PairedSamples
{
    /// <summary>
    /// One attempt whose times depend on the pair and the variant.
    /// </summary>
    public static PerfPairedAttempt<T> Attempt<T>(
        int attempt,
        Func<PerfScheduledExecution, double> elapsedMs,
        Func<PerfScheduledExecution, T> value
    ) =>
        new([
            .. PerfPairedProtocol
                .Schedule(attempt)
                .Where(execution => !execution.IsWarmUp)
                .Select(execution => new PerfPairedObservation<T>(
                    execution,
                    elapsedMs(execution),
                    value(execution)
                )),
        ]);

    public static PerfPairedAttempt<int> Attempt(
        int attempt,
        Func<PerfScheduledExecution, double> elapsedMs
    ) => Attempt(attempt, elapsedMs, _ => 0);

    public static double Quiet(PerfScheduledExecution execution) => 10;

    // Half the pairs at 10 and half at 20: median 15, deviation 5.
    public static double Noisy(PerfScheduledExecution execution) => execution.Pair % 2 == 0 ? 10 : 20;
}

[TestFixture]
public class Given_The_Paired_Protocol
{
    [Test]
    public void It_runs_five_warm_up_pairs_and_twenty_measured_pairs_in_alternating_order()
    {
        IReadOnlyList<PerfScheduledExecution> schedule = PerfPairedProtocol.Schedule(1);

        string alternating = string.Concat(Enumerable.Repeat("ABBA", 10));
        Order(schedule.Where(execution => execution.IsWarmUp)).Should().Be("ABBAABBAAB");
        Order(schedule.Where(execution => !execution.IsWarmUp)).Should().Be(alternating);
        schedule.Select(execution => execution.Sequence).Should().Equal(Enumerable.Range(1, 50));
        schedule.Take(10).Should().OnlyContain(execution => execution.IsWarmUp);
        schedule
            .Skip(10)
            .Select(execution => execution.Pair)
            .Should()
            .Equal(Enumerable.Range(1, 20).SelectMany(pair => new[] { pair, pair }));

        static string Order(IEnumerable<PerfScheduledExecution> executions) =>
            string.Concat(executions.Select(e => e.Variant == PerfVariant.Baseline ? 'A' : 'B'));
    }

    [Test]
    public async Task It_keeps_every_measured_observation_of_a_quiet_comparison_and_runs_it_once()
    {
        List<PerfScheduledExecution> executed = [];
        int begun = 0;

        PerfPairedComparison<int> comparison = await PerfPairedProtocol.RunAsync(
            () => Task.FromResult(begun++),
            execution =>
            {
                executed.Add(execution);
                // A warm-up that counted would make this comparison noisy.
                return Task.FromResult((execution.IsWarmUp ? 1_000d : 10, execution.Sequence));
            }
        );

        begun.Should().Be(1);
        executed.Should().Equal(PerfPairedProtocol.Schedule(1));
        comparison.Attempts.Should().ContainSingle();
        comparison
            .Deciding.Observations.Select(observation => observation.Value)
            .Should()
            .Equal(Enumerable.Range(11, 40));
        comparison.IsUndecided.Should().BeFalse();
        comparison.ElapsedRatio.Should().Be(1);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_reruns_a_noisy_comparison_once_with_its_warm_ups_and_keeps_both(bool isRerunNoisy)
    {
        List<PerfScheduledExecution> executed = [];
        List<int> begunAfter = [];

        PerfPairedComparison<int> comparison = await PerfPairedProtocol.RunAsync(
            () =>
            {
                begunAfter.Add(executed.Count);
                return Task.CompletedTask;
            },
            execution =>
            {
                executed.Add(execution);
                bool isNoisy = execution.Attempt == 1 || isRerunNoisy;
                double elapsedMs = isNoisy ? PairedSamples.Noisy(execution) : PairedSamples.Quiet(execution);
                return Task.FromResult((elapsedMs, execution.Attempt));
            }
        );

        begunAfter.Should().Equal(0, 50);
        executed.Should().Equal(PerfPairedProtocol.Schedule(1).Concat(PerfPairedProtocol.Schedule(2)));
        comparison.Attempts.Should().HaveCount(2);
        comparison.Attempts[0].Observations.Should().HaveCount(40).And.OnlyContain(o => o.Value == 1);
        comparison.Deciding.Observations.Should().HaveCount(40).And.OnlyContain(o => o.Value == 2);
        comparison.IsUndecided.Should().Be(isRerunNoisy);
    }

    [TestCase(nameof(PerfVariant.Baseline))]
    [TestCase(nameof(PerfVariant.Candidate))]
    public void It_calls_a_comparison_noisy_when_either_variant_deviates_by_more_than_15_percent(string noisy)
    {
        PerfVariant variant = Enum.Parse<PerfVariant>(noisy);

        Deviating(15).Noise.Should().Be(0.15);
        Deviating(15).IsNoisy.Should().BeFalse("the ceiling itself is allowed");
        Deviating(15.1).IsNoisy.Should().BeTrue();

        // Medians stay at 100, with every time of the noisy variant the same distance from it.
        PerfPairedAttempt<int> Deviating(double distance) =>
            PairedSamples.Attempt(1, execution =>
                100 + (execution.Variant == variant ? distance : 0) * (execution.Pair % 2 == 0 ? -1 : 1)
            );
    }

    [Test]
    public void It_takes_the_median_of_the_pairs_ratios_and_not_the_ratio_of_medians()
    {
        // Fourteen pairs double and six fall to a quarter, so the pairs' median is 2. Both variants have a
        // median of 20, so the ratio of medians would be 1.
        PerfPairedAttempt<int> attempt = PairedSamples.Attempt(1, execution =>
        {
            (double baseline, double candidate) = execution.Pair switch
            {
                <= 7 => (10, 20),
                <= 14 => (20, 40),
                _ => (40, 10),
            };
            return execution.Variant == PerfVariant.Baseline ? baseline : candidate;
        });

        Median(PerfVariant.Baseline).Should().Be(20);
        Median(PerfVariant.Candidate).Should().Be(20);
        attempt.MedianRatio(observation => observation.ElapsedMs).Should().Be(2);

        double Median(PerfVariant variant) =>
            PerfPairedProtocol.Median(
                attempt.Observations.Where(o => o.Execution.Variant == variant).Select(o => o.ElapsedMs)
            );
    }

    [TestCase(new[] { 3d, 1, 2 }, 2)]
    [TestCase(new[] { 4d, 1, 3, 2 }, 2.5)]
    public void It_takes_the_middle_value_or_the_mean_of_the_middle_two(double[] values, double median)
    {
        PerfPairedProtocol.Median(values).Should().Be(median);
    }

    [Test]
    public void It_refuses_observations_that_are_not_the_scheduled_pairs()
    {
        IReadOnlyList<PerfPairedObservation<int>> complete = PairedSamples
            .Attempt(1, PairedSamples.Quiet)
            .Observations;

        Refuse([.. complete.Skip(1)]);
        Refuse([.. complete, complete[0]]);
        Refuse([.. complete.Skip(1), complete[0]]);
        Refuse([complete[0], complete[0], .. complete.Skip(2)]);
        Refuse([.. complete.SkipLast(1), complete[^1] with { ElapsedMs = 0 }]);
        Refuse([.. complete.SkipLast(1), complete[^1] with { ElapsedMs = double.NaN }]);
        Refuse(PairedSamples.Attempt(2, PairedSamples.Quiet).Observations);

        static void Refuse(IReadOnlyList<PerfPairedObservation<int>> observations) =>
            FluentActions
                .Invoking(() => new PerfPairedComparison<int>([new PerfPairedAttempt<int>(observations)]))
                .Should()
                .Throw<PerfObservationException>();
    }

    [Test]
    public void It_refuses_a_missing_or_an_unearned_rerun()
    {
        Refuse("cannot have 0 attempts");
        Refuse("was not rerun", PairedSamples.Attempt(1, PairedSamples.Noisy));
        Refuse(
            "not noisy was rerun",
            PairedSamples.Attempt(1, PairedSamples.Quiet),
            PairedSamples.Attempt(2, PairedSamples.Quiet)
        );
        Refuse(
            "cannot have 3 attempts",
            PairedSamples.Attempt(1, PairedSamples.Noisy),
            PairedSamples.Attempt(2, PairedSamples.Noisy),
            PairedSamples.Attempt(3, PairedSamples.Quiet)
        );

        static void Refuse(string reason, params PerfPairedAttempt<int>[] attempts) =>
            FluentActions
                .Invoking(() => new PerfPairedComparison<int>(attempts))
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
    }

    [Test]
    public void It_refuses_a_ratio_without_two_positive_numbers()
    {
        PerfPairedAttempt<int> attempt = PairedSamples.Attempt(1, PairedSamples.Quiet);

        FluentActions
            .Invoking(() => attempt.MedianRatio(observation => observation.Value))
            .Should()
            .Throw<PerfObservationException>();
    }
}
