// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// One database configuration the read gates are decided for on its own. A result in one says nothing
/// about another, and no number is ever combined across them.
/// </summary>
internal sealed record PerfReadConfiguration(PerfProvider Provider, int? CompatibilityLevel)
{
    public static readonly IReadOnlyList<PerfReadConfiguration> All =
    [
        new(PerfProvider.Postgresql, null),
        new(PerfProvider.Mssql, 160),
        new(PerfProvider.Mssql, 170),
    ];

    /// <summary>
    /// How files and settings name it: <c>postgresql</c>, <c>mssql-160</c> or <c>mssql-170</c>.
    /// </summary>
    public string ArtifactName() =>
        CompatibilityLevel is { } level
            ? $"{PerfProviders.ArtifactName(Provider)}-{level}"
            : PerfProviders.ArtifactName(Provider);
}

/// <summary>
/// What a decision needs of one sample. The raw plan has already gone to the evidence writer.
/// </summary>
internal sealed record PerfReadObservation(
    PerfTrackedChangeStatementResult Result,
    long Reads,
    PerfTrackedChangePlan Plan
);

internal enum PerfReadGate
{
    /// <summary>The data is too small or lacks rows a shape needs, so nothing here is evidence.</summary>
    WorkloadFloor,

    /// <summary>The comparison and its rerun were both noisy.</summary>
    Noise,
    ElapsedRegression,

    /// <summary>The candidate compares row by row where its paired baseline does not.</summary>
    AcquiredPerRowAntiJoin,

    /// <summary>No view probe improved enough.</summary>
    Benefit,

    /// <summary>No view probe seeks an index cleanly in every sample.</summary>
    SeekUse,
}

/// <param name="Gate">The gate that failed.</param>
/// <param name="SubjectId">The shape, or the index for <see cref="PerfReadGate.SeekUse"/>.</param>
/// <param name="Detail">What was found.</param>
/// <param name="IsKnownNarrowDeletesFlip">
/// Whether this is the PostgreSQL regression the design already records, which blocks the category until
/// the query shape changes. Every other failure returns the design for review.
/// </param>
internal sealed record PerfReadGateFailure(
    PerfReadGate Gate,
    string? SubjectId,
    string Detail,
    bool IsKnownNarrowDeletesFlip = false
);

/// <summary>
/// The outcome of the read gates, the worse the higher. None of them authorizes an index: the write and
/// storage gates are decided elsewhere.
/// </summary>
internal enum PerfReadStatus
{
    Passed,
    BlockedByKnownNarrowDeletesFlip,
    ReviewRequired,
    NotEvidence,
}

/// <summary>
/// The gates one shape can fail by itself, and what it contributes to those of its configuration.
/// </summary>
internal sealed record PerfReadShapeDecision
{
    public const double ElapsedCeiling = 1.20;

    /// <summary>
    /// An improvement of at least 20%, stated as the ratio that is left.
    /// </summary>
    public const double BenefitCeiling = 0.80;

    private PerfReadShapeDecision(
        PerfReadConfiguration configuration,
        string shapeId,
        PerfPairedComparison<PerfReadObservation> comparison
    )
    {
        Configuration = configuration;
        ShapeId = shapeId;
        Comparison = comparison;
        ElapsedRatio = comparison.ElapsedRatio;
        ReadsRatio = comparison.Deciding.MedianRatio(observation => observation.Value.Reads);
    }

    public PerfReadConfiguration Configuration { get; }

    public string ShapeId { get; }

    /// <summary>
    /// Every attempt's observations, with the operators of each plan.
    /// </summary>
    public PerfPairedComparison<PerfReadObservation> Comparison { get; }

    public double ElapsedRatio { get; }

    public double ReadsRatio { get; }

    /// <summary>
    /// The value every sample returned.
    /// </summary>
    public long ResultValue => Comparison.Deciding.Observations[0].Value.Result.Value;

    /// <summary>
    /// Whether this is a view probe that improved enough. No other shape can show the category's benefit.
    /// </summary>
    public bool ShowsBenefit { get; private init; }

    /// <summary>
    /// The candidate indexes this view probe seeks cleanly in every candidate sample.
    /// </summary>
    public IReadOnlyList<string> SeekedIndexes { get; private init; } = [];

    public IReadOnlyList<PerfReadGateFailure> Failures { get; private init; } = [];

    /// <summary>
    /// Measures one shape and decides it. Each raw sample is handed over before it is interpreted, so a
    /// sample that is refused is not lost, and is not kept here.
    /// </summary>
    /// <param name="configuration">The configuration both variants run in.</param>
    /// <param name="shapeId">The matrix shape.</param>
    /// <param name="beginAttemptAsync">Prepares both variants before the warm-ups of an attempt.</param>
    /// <param name="captureAsync">Captures one sample of the shape in one variant.</param>
    /// <param name="recordAsync">Stores one measured raw sample.</param>
    public static async Task<PerfReadShapeDecision> MeasureAsync(
        PerfReadConfiguration configuration,
        string shapeId,
        Func<Task> beginAttemptAsync,
        Func<PerfVariant, Task<PerfTrackedChangeReadEvidence>> captureAsync,
        Func<PerfScheduledExecution, PerfTrackedChangeReadEvidence, Task> recordAsync
    ) =>
        Decide(configuration, shapeId, await PerfPairedProtocol.RunAsync(beginAttemptAsync, async execution =>
            {
                PerfTrackedChangeReadEvidence evidence = await captureAsync(execution.Variant);
                if (!execution.IsWarmUp)
                {
                    await recordAsync(execution, evidence);
                }

                return Observe(configuration, shapeId, evidence);
            }));

    /// <summary>
    /// Interprets one raw sample, right after it was captured or when it is read back later.
    /// </summary>
    public static (double ElapsedMs, PerfReadObservation Value) Observe(
        PerfReadConfiguration configuration,
        string shapeId,
        PerfTrackedChangeReadEvidence evidence
    ) =>
        evidence.ShapeId == shapeId
            ? (
                evidence.ElapsedMs,
                new PerfReadObservation(
                    evidence.Result,
                    evidence.Reads,
                    PerfTrackedChangePlan.Read(configuration.Provider, evidence.ActualPlan)
                )
            )
            : throw new PerfObservationException($"'{shapeId}' was given a sample of '{evidence.ShapeId}'.");

    /// <summary>
    /// Times come from the deciding attempt. Results and plans do not depend on noise, so those of every
    /// attempt count.
    /// </summary>
    public static PerfReadShapeDecision Decide(
        PerfReadConfiguration configuration,
        string shapeId,
        PerfPairedComparison<PerfReadObservation> comparison
    )
    {
        PerfPairedObservation<PerfReadObservation>[] observations =
        [
            .. comparison.Attempts.SelectMany(attempt => attempt.Observations),
        ];
        RequireConsistentEvidence(configuration.Provider, shapeId, observations);

        PerfReadShapeDecision decision = new(configuration, shapeId, comparison);
        PerfReadChangesViewCell? view = PerfTrackedChangeIndexScenarios.ViewCells.SingleOrDefault(cell =>
            cell.Id == shapeId
        );
        return decision with
        {
            ShowsBenefit =
                view is not null
                && !comparison.IsUndecided
                && Math.Min(decision.ElapsedRatio, decision.ReadsRatio) <= BenefitCeiling,
            SeekedIndexes = view is null ? [] : IndexesSeekedInEverySample(configuration, view, observations),
            Failures = [.. FindFailures(decision, observations)],
        };
    }

    private static void RequireConsistentEvidence(
        PerfProvider provider,
        string shapeId,
        PerfPairedObservation<PerfReadObservation>[] observations
    )
    {
        HashSet<string> candidateIndexes =
        [
            .. PerfTrackedIndexDefinition.FromOverlay(provider).Select(index => index.Name),
        ];
        foreach (PerfPairedObservation<PerfReadObservation> observation in observations)
        {
            PerfTrackedChangePlan plan = observation.Value.Plan;
            PerfTrackedChangePlanCoverage.Require(provider, shapeId, plan);
            if (observation.Value.Result != observations[0].Value.Result)
            {
                throw new PerfObservationException($"The samples of '{shapeId}' returned different results.");
            }

            if (
                observation.Execution.Variant == PerfVariant.Baseline
                && plan.Accesses.Any(access => access.Index is { } index && candidateIndexes.Contains(index))
            )
            {
                throw new PerfObservationException(
                    $"A baseline sample of '{shapeId}' read a candidate index."
                );
            }
        }
    }

    private static string[] IndexesSeekedInEverySample(
        PerfReadConfiguration configuration,
        PerfReadChangesViewCell view,
        PerfPairedObservation<PerfReadObservation>[] observations
    ) =>
        [
            .. observations
                .Where(observation => observation.Execution.Variant == PerfVariant.Candidate)
                .SelectMany(observation =>
                    PerfTrackedIndexSeekUse.Evaluate(configuration.Provider, view, observation.Value.Plan)
                )
                .GroupBy(use => use.Index.Name)
                .Where(uses => uses.All(use => use.IsVerified))
                .Select(uses => uses.Key),
        ];

    private static IEnumerable<PerfReadGateFailure> FindFailures(
        PerfReadShapeDecision decision,
        PerfPairedObservation<PerfReadObservation>[] observations
    )
    {
        int[] acquiredPairs = [.. decision.Comparison.Attempts.Select(CountAcquiredPairs)];
        int acquired = acquiredPairs.Sum();
        bool isWhereTheFlipIsKnown =
            decision.Configuration.Provider == PerfProvider.Postgresql
            && PerfTrackedChangeIndexScenarios.EndpointShapes.Any(shape =>
                shape.Id == decision.ShapeId
                && shape.Cell.Endpoint == PerfTrackedChangeEndpoint.Deletes
                && shape.Cell.Window == PerfChangeVersionWindow.BothNarrow
                && AuthObjectDefinitions.RequiredPeopleAuthAssociationResourceNames.Contains(
                    shape.Cell.Resource.ResourceName
                )
            );
        if (acquired > 0)
        {
            yield return new PerfReadGateFailure(
                PerfReadGate.AcquiredPerRowAntiJoin,
                decision.ShapeId,
                $"{acquired} of {observations.Length / 2} pairs",
                isWhereTheFlipIsKnown
            );
        }

        if (decision.Comparison.IsUndecided)
        {
            yield return new PerfReadGateFailure(
                PerfReadGate.Noise,
                decision.ShapeId,
                string.Join(
                    " then ",
                    decision.Comparison.Attempts.Select(attempt =>
                        attempt.Noise.ToString("0.000", CultureInfo.InvariantCulture)
                    )
                )
            );
        }
        else if (decision.ElapsedRatio > ElapsedCeiling)
        {
            // The flip explains the slowness only when it is in every pair the ratio was taken from.
            yield return new PerfReadGateFailure(
                PerfReadGate.ElapsedRegression,
                decision.ShapeId,
                decision.ElapsedRatio.ToString("0.0000", CultureInfo.InvariantCulture),
                isWhereTheFlipIsKnown && acquiredPairs[^1] == PerfPairedProtocol.MeasuredPairs
            );
        }

        static int CountAcquiredPairs(PerfPairedAttempt<PerfReadObservation> attempt) =>
            attempt
                .Observations.GroupBy(observation => observation.Execution.Pair)
                .Count(pair =>
                    pair.Any(sample => ComparesPerRow(sample, PerfVariant.Candidate))
                    && !pair.Any(sample => ComparesPerRow(sample, PerfVariant.Baseline))
                );

        static bool ComparesPerRow(PerfPairedObservation<PerfReadObservation> sample, PerfVariant variant) =>
            sample.Execution.Variant == variant
            && sample.Value.Plan.AntiJoins.Any(join => join.Form == PerfAntiJoinForm.PerRowJoinFilter);
    }
}

/// <summary>
/// The read gates of the whole matrix in one configuration.
/// </summary>
internal sealed record PerfReadMatrixDecision
{
    private PerfReadMatrixDecision(
        PerfReadConfiguration configuration,
        IReadOnlyList<PerfReadShapeDecision> shapes,
        IReadOnlyList<PerfReadGateFailure> failures
    )
    {
        Configuration = configuration;
        Shapes = shapes;
        Failures = failures;
    }

    public PerfReadConfiguration Configuration { get; }

    public IReadOnlyList<PerfReadShapeDecision> Shapes { get; }

    public IReadOnlyList<PerfReadGateFailure> Failures { get; }

    public PerfReadStatus Status =>
        Failures
            .Select(failure =>
                failure switch
                {
                    { Gate: PerfReadGate.WorkloadFloor } => PerfReadStatus.NotEvidence,
                    { IsKnownNarrowDeletesFlip: true } => PerfReadStatus.BlockedByKnownNarrowDeletesFlip,
                    _ => PerfReadStatus.ReviewRequired,
                }
            )
            .Append(PerfReadStatus.Passed)
            .Max();

    /// <param name="configuration">The one configuration every shape was measured in.</param>
    /// <param name="contract">The scale of the data.</param>
    /// <param name="expectations">What the data must return, which also shows whether it is large enough.</param>
    /// <param name="shapes">The decision of every matrix shape, once each.</param>
    public static PerfReadMatrixDecision Decide(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexSeedContract contract,
        PerfTrackedChangeIndexExpectations expectations,
        IReadOnlyList<PerfReadShapeDecision> shapes
    )
    {
        if (!PerfReadConfiguration.All.Contains(configuration))
        {
            throw new PerfObservationException($"{configuration} is not a measured configuration.");
        }

        if (shapes.FirstOrDefault(shape => shape.Configuration != configuration) is { } foreign)
        {
            throw new PerfObservationException(
                $"'{foreign.ShapeId}' was measured in {foreign.Configuration}, not {configuration}."
            );
        }

        if (
            !shapes
                .Select(shape => shape.ShapeId)
                .Order(StringComparer.Ordinal)
                .SequenceEqual(PerfTrackedChangeIndexScenarios.ShapeIds.Order(StringComparer.Ordinal))
        )
        {
            string[] missing =
            [
                .. PerfTrackedChangeIndexScenarios.ShapeIds.Except(shapes.Select(shape => shape.ShapeId)),
            ];
            throw new PerfObservationException(
                $"{shapes.Count} decisions do not cover the matrix once each; missing: "
                    + $"[{string.Join(", ", missing)}]."
            );
        }

        IReadOnlyDictionary<string, long> expected = expectations.StatementResults(
            PerfTrackedChangeStatementCompiler.PageSize
        );
        if (shapes.FirstOrDefault(shape => shape.ResultValue != expected[shape.ShapeId]) is { } other)
        {
            throw new PerfObservationException(
                $"'{other.ShapeId}' returned {other.ResultValue}, not {expected[other.ShapeId]}: "
                    + "it was measured over other data."
            );
        }

        List<PerfReadGateFailure> failures =
        [
            .. expectations
                .AcceptanceFailures(contract)
                .Select(reason => new PerfReadGateFailure(PerfReadGate.WorkloadFloor, null, reason)),
            .. shapes.SelectMany(shape => shape.Failures),
        ];
        if (!shapes.Any(shape => shape.ShowsBenefit))
        {
            failures.Add(
                new PerfReadGateFailure(
                    PerfReadGate.Benefit,
                    null,
                    "no view probe improved elapsed time or reads by 20%"
                )
            );
        }

        failures.AddRange(
            PerfTrackedIndexDefinition
                .FromOverlay(configuration.Provider)
                .Select(index => index.Name)
                .Except(shapes.SelectMany(shape => shape.SeekedIndexes))
                .Select(index => new PerfReadGateFailure(
                    PerfReadGate.SeekUse,
                    index,
                    "no view probe seeks it cleanly in every sample"
                ))
        );
        return new PerfReadMatrixDecision(configuration, shapes, failures);
    }

    /// <summary>
    /// The worst status of the three configurations, all of which must be there: one that fails blocks the
    /// category everywhere.
    /// </summary>
    public static PerfReadStatus Combine(IReadOnlyList<PerfReadMatrixDecision> decisions) =>
        decisions.Count == PerfReadConfiguration.All.Count
        && PerfReadConfiguration.All.All(configuration =>
            decisions.Any(decision => decision.Configuration == configuration)
        )
            ? decisions.Max(decision => decision.Status)
            : throw new PerfObservationException(
                "The read gates need every configuration exactly once, not "
                    + $"[{string.Join(", ", decisions.Select(decision => decision.Configuration))}]."
            );
}
