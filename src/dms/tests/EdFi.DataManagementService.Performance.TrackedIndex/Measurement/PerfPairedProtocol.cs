// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

internal enum PerfVariant
{
    Baseline,
    Candidate,
}

/// <summary>
/// One execution of a paired comparison.
/// </summary>
/// <param name="Attempt">1, or 2 for the rerun of a noisy comparison.</param>
/// <param name="Sequence">Its place among all executions of the attempt, warm-ups included.</param>
/// <param name="IsWarmUp">Whether its measurements are thrown away.</param>
/// <param name="Pair">Its pair, counted separately for warm-ups and measured pairs.</param>
/// <param name="Variant">The variant to execute.</param>
internal sealed record PerfScheduledExecution(
    int Attempt,
    int Sequence,
    bool IsWarmUp,
    int Pair,
    PerfVariant Variant
);

internal sealed record PerfPairedObservation<T>(PerfScheduledExecution Execution, double ElapsedMs, T Value);

/// <summary>
/// Every measured observation of one attempt, in the order they ran.
/// </summary>
internal sealed record PerfPairedAttempt<T>(IReadOnlyList<PerfPairedObservation<T>> Observations)
{
    /// <summary>
    /// The larger of the two variants' median absolute deviation of elapsed time divided by its median.
    /// </summary>
    public double Noise =>
        Observations
            .GroupBy(observation => observation.Execution.Variant, observation => observation.ElapsedMs)
            .Max(elapsed =>
            {
                double median = PerfPairedProtocol.Median(elapsed);
                return PerfPairedProtocol.Median(elapsed.Select(value => Math.Abs(value - median))) / median;
            });

    public bool IsNoisy => Noise > PerfPairedProtocol.NoiseCeiling;

    /// <summary>
    /// The median of the pairs' own candidate / baseline ratios, which is not the ratio of two medians.
    /// </summary>
    public double MedianRatio(Func<PerfPairedObservation<T>, double> measure) =>
        PerfPairedProtocol.Median(
            Observations
                .GroupBy(observation => observation.Execution.Pair)
                .Select(pair =>
                {
                    double candidate = measure(pair.Single(Is(PerfVariant.Candidate)));
                    double baseline = measure(pair.Single(Is(PerfVariant.Baseline)));
                    return candidate > 0 && baseline > 0
                        ? candidate / baseline
                        : throw new PerfObservationException(
                            $"Pair {pair.Key} has no ratio: {candidate} over {baseline}."
                        );
                })
        );

    private static Func<PerfPairedObservation<T>, bool> Is(PerfVariant variant) =>
        observation => observation.Execution.Variant == variant;
}

/// <summary>
/// A finished comparison of one shape. The last attempt decides; an earlier noisy one is kept as evidence.
/// </summary>
internal sealed record PerfPairedComparison<T>
{
    /// <summary>
    /// Refuses attempts that are not exactly what the protocol runs, including a rerun of a comparison that
    /// was not noisy and a noisy one that was not rerun.
    /// </summary>
    public PerfPairedComparison(IReadOnlyList<PerfPairedAttempt<T>> attempts)
    {
        if (attempts.Count is < 1 or > PerfPairedProtocol.MaximumAttempts)
        {
            throw new PerfObservationException($"A comparison cannot have {attempts.Count} attempts.");
        }

        for (int index = 0; index < attempts.Count; index++)
        {
            IReadOnlyList<PerfPairedObservation<T>> observations = attempts[index].Observations;
            if (
                !observations
                    .Select(observation => observation.Execution)
                    .SequenceEqual(
                        PerfPairedProtocol.Schedule(index + 1).Where(execution => !execution.IsWarmUp)
                    )
            )
            {
                throw new PerfObservationException(
                    $"Attempt {index + 1} does not hold the {PerfPairedProtocol.MeasuredPairs} scheduled pairs in order."
                );
            }

            if (
                observations.Any(observation =>
                    !(observation.ElapsedMs > 0 && double.IsFinite(observation.ElapsedMs))
                )
            )
            {
                throw new PerfObservationException($"Attempt {index + 1} has an observation without a time.");
            }
        }

        if (attempts[0].IsNoisy != (attempts.Count == PerfPairedProtocol.MaximumAttempts))
        {
            throw new PerfObservationException(
                attempts[0].IsNoisy
                    ? "A noisy comparison was not rerun."
                    : "A comparison that was not noisy was rerun."
            );
        }

        Attempts = attempts;
    }

    public IReadOnlyList<PerfPairedAttempt<T>> Attempts { get; }

    public PerfPairedAttempt<T> Deciding => Attempts[^1];

    /// <summary>
    /// Whether the rerun was noisy too, so that nothing may be decided from its times.
    /// </summary>
    public bool IsUndecided => Deciding.IsNoisy;

    public double ElapsedRatio => Deciding.MedianRatio(observation => observation.ElapsedMs);
}

/// <summary>
/// The paired measurement of <c>22-spike-findings.md</c> § "Tracked-index evidence protocol", the same for
/// reads and writes.
/// </summary>
internal static class PerfPairedProtocol
{
    public const int WarmUpPairs = 5;
    public const int MeasuredPairs = 20;
    public const int MaximumAttempts = 2;
    public const double NoiseCeiling = 0.15;

    /// <summary>
    /// The executions of one attempt. Odd pairs run the baseline first and even pairs the candidate, for
    /// warm-ups as well, so neither variant is always the one that follows the other.
    /// </summary>
    public static IReadOnlyList<PerfScheduledExecution> Schedule(int attempt) =>
        [
            .. Enumerable
                .Range(0, WarmUpPairs + MeasuredPairs)
                .SelectMany(index =>
                {
                    bool isWarmUp = index < WarmUpPairs;
                    int pair = (isWarmUp ? index : index - WarmUpPairs) + 1;
                    PerfVariant[] order =
                        pair % 2 == 1
                            ? [PerfVariant.Baseline, PerfVariant.Candidate]
                            : [PerfVariant.Candidate, PerfVariant.Baseline];
                    return order.Select(
                        (variant, position) =>
                            new PerfScheduledExecution(
                                attempt,
                                (index * 2) + position + 1,
                                isWarmUp,
                                pair,
                                variant
                            )
                    );
                }),
        ];

    /// <summary>
    /// Runs one shape's comparison, and all of it once more, warm-ups included, when it was noisy.
    /// </summary>
    /// <param name="beginAttemptAsync">Prepares both variants before the warm-ups of an attempt.</param>
    /// <param name="executeAsync">
    /// Executes one scheduled execution and returns its time and what to keep of it. It is also called for
    /// warm-ups, whose return value is dropped.
    /// </param>
    public static async Task<PerfPairedComparison<T>> RunAsync<T>(
        Func<Task> beginAttemptAsync,
        Func<PerfScheduledExecution, Task<(double ElapsedMs, T Value)>> executeAsync
    )
    {
        List<PerfPairedAttempt<T>> attempts = [];
        do
        {
            await beginAttemptAsync();
            List<PerfPairedObservation<T>> observations = [];
            foreach (PerfScheduledExecution execution in Schedule(attempts.Count + 1))
            {
                (double elapsedMs, T value) = await executeAsync(execution);
                if (!execution.IsWarmUp)
                {
                    observations.Add(new PerfPairedObservation<T>(execution, elapsedMs, value));
                }
            }

            attempts.Add(new PerfPairedAttempt<T>(observations));
        } while (attempts[^1].IsNoisy && attempts.Count < MaximumAttempts);

        return new PerfPairedComparison<T>(attempts);
    }

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
