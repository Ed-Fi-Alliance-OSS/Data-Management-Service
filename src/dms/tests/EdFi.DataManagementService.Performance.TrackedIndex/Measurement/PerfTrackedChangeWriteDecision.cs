// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// What a decision needs of one bulk insert. The raw sample has already gone to the evidence writer.
/// </summary>
internal sealed record PerfWriteObservation(PerfVariant Variant, long InsertedRows, long Reads);

/// <summary>
/// The outcome of the write gate, the worse the higher. Like the read gates it authorizes no index.
/// </summary>
internal enum PerfWriteStatus
{
    Passed,

    /// <summary>A comparison and its rerun were both noisy, so its times decide nothing.</summary>
    Blocked,

    /// <summary>An index costs more than the ceiling allows.</summary>
    Failed,

    /// <summary>The data is too small for any of this to be evidence.</summary>
    NotEvidence,
}

/// <summary>
/// The write gate of <c>22-spike-findings.md</c> § "Tracked-index evidence protocol" for one kind of insert
/// into one table.
/// </summary>
internal sealed record PerfWriteShapeDecision
{
    private PerfWriteShapeDecision(
        PerfReadConfiguration configuration,
        PerfTrackedWriteShape shape,
        PerfPairedComparison<PerfWriteObservation> comparison
    )
    {
        Configuration = configuration;
        Shape = shape;
        Comparison = comparison;
        ElapsedRatio = comparison.ElapsedRatio;
    }

    public PerfReadConfiguration Configuration { get; }

    public PerfTrackedWriteShape Shape { get; }

    public PerfPairedComparison<PerfWriteObservation> Comparison { get; }

    /// <summary>
    /// The median of the deciding attempt's paired ratios. It means nothing when the shape is blocked.
    /// </summary>
    public double ElapsedRatio { get; }

    public long InsertedRows => Comparison.Deciding.Observations[0].Value.InsertedRows;

    /// <summary>
    /// The shape by itself, without regard to how large the data is. Exactly the ceiling passes.
    /// </summary>
    public PerfWriteStatus Status
    {
        get
        {
            if (Comparison.IsUndecided)
            {
                return PerfWriteStatus.Blocked;
            }

            return ElapsedRatio <= ElapsedCeiling(Configuration.Provider)
                ? PerfWriteStatus.Passed
                : PerfWriteStatus.Failed;
        }
    }

    public static double ElapsedCeiling(PerfProvider provider) =>
        provider == PerfProvider.Postgresql ? 1.85 : 2.00;

    /// <summary>
    /// Measures one shape and decides it. Each measured sample is handed over before it is interpreted, so
    /// a sample that is refused is not lost.
    /// </summary>
    /// <param name="configuration">The configuration both variants run in.</param>
    /// <param name="shape">The insert.</param>
    /// <param name="insertAsync">Restores a variant's state and inserts once.</param>
    /// <param name="recordAsync">Stores one measured raw sample.</param>
    public static async Task<PerfWriteShapeDecision> MeasureAsync(
        PerfReadConfiguration configuration,
        PerfTrackedWriteShape shape,
        Func<PerfVariant, Task<PerfTrackedChangeWriteSample>> insertAsync,
        Func<PerfScheduledExecution, PerfTrackedChangeWriteSample, Task> recordAsync
    ) =>
        Decide(
            configuration,
            shape,
            await PerfPairedProtocol.RunAsync(
                () => Task.CompletedTask,
                async execution =>
                {
                    PerfTrackedChangeWriteSample sample = await insertAsync(execution.Variant);
                    if (!execution.IsWarmUp)
                    {
                        await recordAsync(execution, sample);
                    }

                    return Observe(shape, sample.Evidence);
                }
            )
        );

    /// <summary>
    /// Interprets one raw sample, right after it was captured or when it is read back later.
    /// </summary>
    public static (double ElapsedMs, PerfWriteObservation Value) Observe(
        PerfTrackedWriteShape shape,
        PerfTrackedChangeWriteEvidence evidence
    ) =>
        evidence.ShapeId == shape.Id
            ? (
                evidence.ElapsedMs,
                new PerfWriteObservation(evidence.Variant, evidence.InsertedRows, evidence.Reads)
            )
            : throw new PerfObservationException($"'{shape.Id}' was given a sample of '{evidence.ShapeId}'.");

    public static PerfWriteShapeDecision Decide(
        PerfReadConfiguration configuration,
        PerfTrackedWriteShape shape,
        PerfPairedComparison<PerfWriteObservation> comparison
    )
    {
        PerfPairedObservation<PerfWriteObservation>[] observations =
        [
            .. comparison.Attempts.SelectMany(attempt => attempt.Observations),
        ];
        if (Array.Exists(observations, sample => sample.Value.Variant != sample.Execution.Variant))
        {
            throw new PerfObservationException($"A sample of '{shape.Id}' is of the other variant.");
        }

        if (
            Array.Exists(observations, sample =>
                sample.Value.InsertedRows != observations[0].Value.InsertedRows
            )
        )
        {
            throw new PerfObservationException(
                $"The samples of '{shape.Id}' inserted different numbers of rows."
            );
        }

        return new PerfWriteShapeDecision(configuration, shape, comparison);
    }
}

/// <summary>
/// The write gate of all ten inserts in one configuration. Each one has to pass by itself: a cheap table or
/// kind makes up for no other, and neither do reads or storage.
/// </summary>
internal sealed record PerfWriteMatrixDecision
{
    private PerfWriteMatrixDecision(
        PerfReadConfiguration configuration,
        IReadOnlyList<PerfWriteShapeDecision> shapes,
        IReadOnlyList<string> floorFailures
    )
    {
        Configuration = configuration;
        Shapes = shapes;
        FloorFailures = floorFailures;
    }

    public PerfReadConfiguration Configuration { get; }

    public IReadOnlyList<PerfWriteShapeDecision> Shapes { get; }

    /// <summary>
    /// Why the data is not large enough to decide anything.
    /// </summary>
    public IReadOnlyList<string> FloorFailures { get; }

    public PerfWriteStatus Status =>
        FloorFailures.Count > 0 ? PerfWriteStatus.NotEvidence : Shapes.Max(shape => shape.Status);

    /// <param name="configuration">The one configuration every shape was measured in.</param>
    /// <param name="contract">The scale of the data.</param>
    /// <param name="expectations">What the data holds, which shows whether it is large enough.</param>
    /// <param name="shapes">The decision of each of the ten inserts, once.</param>
    public static PerfWriteMatrixDecision Decide(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexSeedContract contract,
        PerfTrackedChangeIndexExpectations expectations,
        IReadOnlyList<PerfWriteShapeDecision> shapes
    )
    {
        if (!PerfReadConfiguration.All.Contains(configuration))
        {
            throw new PerfObservationException($"{configuration} is not a measured configuration.");
        }

        if (shapes.FirstOrDefault(shape => shape.Configuration != configuration) is { } foreign)
        {
            throw new PerfObservationException(
                $"'{foreign.Shape.Id}' was measured in {foreign.Configuration}, not {configuration}."
            );
        }

        string[] measured = [.. shapes.Select(shape => shape.Shape.Id).Order(StringComparer.Ordinal)];
        if (
            !measured.SequenceEqual(
                PerfTrackedChangeIndexScenarios
                    .WriteShapes.Select(shape => shape.Id)
                    .Order(StringComparer.Ordinal)
            )
        )
        {
            throw new PerfObservationException(
                $"The write gate needs each of its ten inserts once, not [{string.Join(", ", measured)}]."
            );
        }

        if (shapes.FirstOrDefault(shape => shape.InsertedRows != contract.WriteBatchRows) is { } other)
        {
            throw new PerfObservationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"'{other.Shape.Id}' inserted {other.InsertedRows} rows, not {contract.WriteBatchRows}."
                )
            );
        }

        return new PerfWriteMatrixDecision(configuration, shapes, expectations.AcceptanceFailures(contract));
    }
}
