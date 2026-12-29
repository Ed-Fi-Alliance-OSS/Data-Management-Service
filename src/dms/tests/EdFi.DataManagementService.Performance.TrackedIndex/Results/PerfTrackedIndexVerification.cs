// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.Json;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Results;

/// <summary>
/// What becomes of the PrimaryAssociation indexes, from the best to the worst. The worst consequence of any
/// failure in any configuration counts, because a failure in one blocks the category in all.
/// </summary>
internal enum PerfTrackedIndexDisposition
{
    /// <summary>Every gate passed in all three configurations.</summary>
    Selected,

    /// <summary>
    /// Nothing failed but the PostgreSQL regression the design already records. The category is blocked, not
    /// rejected, until DMS-1358 changes the query shape and a dedicated evaluation runs again.
    /// </summary>
    BlockedByKnownNarrowDeletesFlip,

    /// <summary>A comparison and its rerun were both noisy, so nothing can be concluded from it.</summary>
    BlockedByNoise,

    /// <summary>A gate failed for another reason, which returns the design for review.</summary>
    ReviewRequired,
}

/// <param name="Consequence">What it alone would lead to.</param>
/// <param name="Gate">The gate.</param>
/// <param name="Subject">The shape, index or table, or none when the gate is about the whole matrix.</param>
/// <param name="Detail">What was found.</param>
/// <param name="File">The file with the raw evidence, relative to the package.</param>
internal sealed record PerfTrackedIndexFailure(
    PerfTrackedIndexDisposition Consequence,
    string Gate,
    string? Subject,
    string Detail,
    string? File
);

/// <param name="RunId">The run.</param>
/// <param name="Configuration">What it measured.</param>
/// <param name="Scale">Its plan.</param>
/// <param name="Commit">The commit it was measured at.</param>
/// <param name="ManifestSha256">The hash of its manifest, which has the hashes of everything else.</param>
/// <param name="Decision">The gates, decided again from the raw samples. Null for a smoke run.</param>
/// <param name="Failures">Every failed gate with its evidence.</param>
internal sealed record PerfVerifiedTrackedIndexRun(
    string RunId,
    PerfReadConfiguration Configuration,
    string Scale,
    string Commit,
    string ManifestSha256,
    PerfVerifiedTrackedIndexGates? Decision,
    IReadOnlyList<PerfTrackedIndexFailure> Failures
);

internal sealed record PerfVerifiedTrackedIndexGates(
    PerfWriteStatus Writes,
    PerfReadStatus Reads,
    bool StoragePassed
);

/// <param name="Disposition">
/// What becomes of the five PrimaryAssociation indexes, the only category evaluated. Null for a single run,
/// which can decide nothing.
/// </param>
/// <param name="Runs">The verified runs.</param>
internal sealed record PerfTrackedIndexVerdict(
    PerfTrackedIndexDisposition? Disposition,
    IReadOnlyList<PerfVerifiedTrackedIndexRun> Runs
);

/// <summary>
/// What the sources say a run must have measured, derived without a database.
/// </summary>
internal sealed class PerfTrackedIndexReference(
    PerfTrackedIndexPlan plan,
    PerfTrackedChangeIndexFixture fixture,
    PerfTrackedChangeIndexExpectations expectations
)
{
    /// <param name="Variants">Schema, DDL and overlay.</param>
    /// <param name="Statements">The reads by shape.</param>
    internal sealed record Provider(
        PerfTrackedIndexVariants Variants,
        IReadOnlyDictionary<string, PerfTrackedChangeStatementInput> Statements
    );

    private readonly Dictionary<PerfProvider, Provider> _providers = [];

    public PerfTrackedChangeIndexFixture Fixture => fixture;

    public PerfTrackedChangeIndexExpectations Expectations => expectations;

    /// <summary>
    /// Generates the whole data once, which takes most of a minute at full scale.
    /// </summary>
    public static PerfTrackedIndexReference Derive(PerfTrackedIndexPlan plan)
    {
        PerfTrackedChangeIndexFixture fixture = new(
            plan.Contract,
            PerfTrackedChangeIndexFixture.ResourceKeyIds(
                PerfTrackedChangeIndexSchema.Derive(PerfProvider.Postgresql).Schema
            )
        );
        return new(plan, fixture, PerfTrackedChangeIndexExpectations.Evaluate(fixture, plan.Contract));
    }

    public async Task<Provider> ForAsync(PerfProvider provider)
    {
        if (!_providers.TryGetValue(provider, out Provider? found))
        {
            PerfTrackedChangeIndexSchema schema = PerfTrackedChangeIndexSchema.Derive(provider);
            found = new Provider(
                PerfTrackedIndexSetup.VariantsOf(provider, schema.Schema, schema.DdlSha256),
                (
                    await new PerfTrackedChangeStatementCompiler(
                        schema.MappingSet,
                        plan.Contract
                    ).CompileAsync()
                ).ToDictionary(statement => statement.ShapeId)
            );
            _providers.Add(provider, found);
        }

        return found;
    }
}

/// <summary>
/// Verifies finished runs from their files alone: that they are intact, measured what these sources define,
/// and give the recorded decision again from their raw samples. One run is verified by itself. Three full
/// ones, one of each configuration, decide the category. Anything else is refused.
/// </summary>
internal static class PerfTrackedIndexVerification
{
    private sealed record Package(
        string Directory,
        PerfTrackedIndexManifest Manifest,
        PerfTrackedIndexSetup Setup
    );

    /// <param name="directories">The directories of the runs.</param>
    /// <param name="derive">Supplies what the runs are held to.</param>
    /// <param name="report">Tells whoever waits how far it is.</param>
    public static async Task<PerfTrackedIndexVerdict> VerifyAsync(
        IReadOnlyList<string> directories,
        Func<PerfTrackedIndexPlan, PerfTrackedIndexReference> derive,
        Action<string> report
    )
    {
        List<Package> packages = [];
        foreach (string directory in directories)
        {
            packages.Add(
                new(
                    directory,
                    await PerfTrackedIndexPackage.ReadAsync(directory),
                    await PerfTrackedIndexPackage.ReadSetupAsync(directory)
                )
            );
        }

        if (packages.Count != 1)
        {
            RequireOneMatrix(packages);
        }

        PerfTrackedIndexPlan plan = PerfTrackedIndexPlan.Find(packages[0].Manifest.Scale)!;
        report($"{packages.Count} intact, deriving the {plan.Scale} data");
        PerfTrackedIndexReference reference = derive(plan);
        List<PerfVerifiedTrackedIndexRun> runs = [];
        foreach (Package package in packages)
        {
            runs.Add(await VerifyAsync(package, plan, reference));
            report($"{package.Manifest.RunId} verified");
        }

        return new PerfTrackedIndexVerdict(
            packages.Count == 1
                ? null
                : runs.SelectMany(run => run.Failures)
                    .Select(failure => failure.Consequence)
                    .Append(PerfTrackedIndexDisposition.Selected)
                    .Max(),
            runs
        );
    }

    /// <summary>
    /// Three runs decide only when they are the three parts of one evaluation.
    /// </summary>
    private static void RequireOneMatrix(IReadOnlyList<Package> packages)
    {
        if (
            packages.Any(package => package.Manifest.Decision is null)
            || packages.Count != PerfReadConfiguration.All.Count
            || PerfReadConfiguration
                .All.Except(packages.Select(package => package.Manifest.Configuration))
                .Any()
        )
        {
            throw new PerfObservationException(
                "A decision needs one full run of each configuration, not "
                    + $"[{string.Join(", ", packages.Select(package => package.Manifest.RunId))}]."
            );
        }

        RequireAlike("commit", packages, setup => setup.Code.Commit);
        // Descriptor values are grouped by each engine's own collation.
        RequireAlike("data", packages, setup =>
            setup.Data with
            {
                Tables =
                [
                    .. setup.Data.Tables.Select(table =>
                        table with
                        {
                            Distributions =
                            [
                                .. table.Distributions.Where(spread =>
                                    !spread.Columns.Any(column =>
                                        column.EndsWith("CodeValue", StringComparison.Ordinal)
                                        || column.EndsWith("Namespace", StringComparison.Ordinal)
                                    )
                                ),
                            ],
                        }
                    ),
                ],
            }
        );
        // The compatibility level is the only difference between the two of SQL Server.
        RequireAlike(
            "SQL Server",
            [.. packages.Where(package => package.Manifest.Configuration.Provider == PerfProvider.Mssql)],
            setup => new
            {
                setup.Container.Image,
                setup.Environment.Server.ServerVersion,
                setup.Data,
            }
        );
    }

    private static void RequireAlike(
        string what,
        IReadOnlyList<Package> packages,
        Func<PerfTrackedIndexSetup, object> part
    )
    {
        if (packages.Select(package => Serialize(part(package.Setup))).Distinct().Skip(1).Any())
        {
            throw new PerfObservationException(
                $"The runs are not of one {what}: "
                    + $"[{string.Join(", ", packages.Select(package => package.Manifest.RunId))}]."
            );
        }
    }

    private static async Task<PerfVerifiedTrackedIndexRun> VerifyAsync(
        Package package,
        PerfTrackedIndexPlan plan,
        PerfTrackedIndexReference reference
    )
    {
        PerfTrackedIndexSetup setup = package.Setup;
        PerfReadConfiguration configuration = setup.Configuration;
        PerfTrackedIndexReference.Provider provider = await reference.ForAsync(configuration.Provider);
        RequireDerived(package, "variants", setup.Variants, provider.Variants);
        RequireDerived(package, "policies", setup.Policies, PerfTrackedIndexSetup.CurrentPolicies);
        RequireDerived(
            package,
            "data",
            setup.Data,
            PerfTrackedIndexSetup.DataOf(
                reference.Fixture,
                plan.Contract,
                reference.Expectations,
                setup.Data.Tables
            )
        );
        RequireDerived(
            package,
            "tables",
            setup.Data.Tables.Select(table => new
            {
                table.Table,
                Columns = table.Distributions.Select(spread => spread.Columns),
            }),
            reference
                .Fixture.TrackedTables.Append(reference.Fixture.DescriptorHistory)
                .Select(table => new
                {
                    Table = table.Table.Name,
                    Columns = PerfTrackedTableProfile.ProfiledColumns(table.Columns),
                })
        );
        foreach (string resourceName in plan.Writes.Select(shape => shape.ResourceName).Distinct())
        {
            await RequireWriteSetupAsync(package, reference.Fixture, resourceName);
        }

        // Each file is read by itself, and only what the gates need of it is kept.
        List<PerfWriteShapeDecision> writes = [];
        foreach (PerfTrackedWriteShape shape in plan.Writes)
        {
            PerfTrackedChangeWriteInput input = reference.Fixture.WriteInputs.Single(candidate =>
                candidate.Shape == shape
            );
            PerfWriteShapeDecision write = await PerfShapeArtifact
                .ForWrite(setup.RunId, configuration, input)
                .ReadAsync(package.Directory);
            RequireValue(package, shape.Id, write.InsertedRows, input.Rows);
            writes.Add(write);
        }

        IReadOnlyDictionary<string, long> expected = reference.Expectations.StatementResults(
            PerfTrackedChangeStatementCompiler.PageSize
        );
        List<PerfReadShapeDecision> reads = [];
        foreach (string shapeId in plan.Reads)
        {
            PerfReadShapeDecision read = await PerfShapeArtifact
                .ForRead(setup.RunId, configuration, provider.Statements[shapeId])
                .ReadAsync(package.Directory);
            RequireValue(package, shapeId, read.ResultValue, expected[shapeId]);
            reads.Add(read);
        }

        PerfTrackedIndexRunDecision? decision = plan.IsFull
            ? PerfTrackedIndexRun.Decide(
                configuration,
                plan.Contract,
                reference.Expectations,
                setup.State,
                writes,
                reads
            )
            : null;
        if (Serialize(decision) != Serialize(package.Manifest.Decision))
        {
            throw Refused(package, "its samples do not give the decision in its manifest");
        }

        return new PerfVerifiedTrackedIndexRun(
            setup.RunId,
            configuration,
            plan.Scale,
            setup.Code.Commit,
            await PerfTrackedIndexPackage.HashManifestAsync(package.Directory),
            decision is null
                ? null
                : new PerfVerifiedTrackedIndexGates(decision.Writes, decision.Reads, decision.StoragePassed),
            decision is null ? [] : FailuresOf(configuration, writes, decision)
        );
    }

    /// <summary>
    /// The inserts started from what the setup of the run describes, and were reset to it as these sources do.
    /// </summary>
    private static async Task RequireWriteSetupAsync(
        Package package,
        PerfTrackedChangeIndexFixture fixture,
        string resourceName
    )
    {
        PerfTrackedIndexSetup setup = package.Setup;
        PerfTrackedChangeWriteSetup write = await PerfTrackedIndexPackage.ReadWriteSetupAsync(
            package.Directory,
            setup.Configuration,
            resourceName
        );
        PerfTrackedChangeWriteInput[] inputs =
        [
            .. fixture.WriteInputs.Where(input => input.Shape.ResourceName == resourceName),
        ];
        HashSet<string> tables =
        [
            "",
            $"tracked_changes_edfi.{resourceName}",
            .. inputs.Select(input => input.Table.Table.ToString()),
        ];
        foreach (PerfVariant variant in Enum.GetValues<PerfVariant>())
        {
            IEnumerable<PerfPhysicalObject> expected = setup
                .State.Tables.Concat(variant == PerfVariant.Candidate ? setup.State.CandidateIndexes : [])
                .Where(found => tables.Contains(found.Table));
            if (
                write.Table != resourceName
                || !write.PinnedState.TryGetValue(variant, out IReadOnlyList<PerfPhysicalObject>? pinned)
                || !expected.ToHashSet().SetEquals(pinned)
            )
            {
                throw Refused(
                    package,
                    $"the inserts into {resourceName} did not start from the {variant} of its setup"
                );
            }
        }

        // Both files could lack the same.
        if (write.FindGap(setup.Configuration.Provider, inputs) is { } gap)
        {
            throw Refused(package, $"the inserts into {resourceName} lack evidence of their reset: {gap}");
        }
    }

    internal static IReadOnlyList<PerfTrackedIndexFailure> FailuresOf(
        PerfReadConfiguration configuration,
        IReadOnlyList<PerfWriteShapeDecision> writes,
        PerfTrackedIndexRunDecision decision
    )
    {
        // Without a usable time a view probe can show no benefit, which then says nothing of the index.
        bool isBenefitUnknown = decision.ReadFailures.Any(failure =>
            failure.Gate == PerfReadGate.Noise
            && PerfTrackedChangeIndexScenarios.ViewCells.Any(cell => cell.Id == failure.SubjectId)
        );
        List<PerfTrackedIndexFailure> failures =
        [
            .. writes
                .Where(write => write.Status != PerfWriteStatus.Passed)
                .Select(write =>
                    write.Status == PerfWriteStatus.Blocked
                        ? new PerfTrackedIndexFailure(
                            PerfTrackedIndexDisposition.BlockedByNoise,
                            "Write",
                            write.Shape.Id,
                            "noisy twice",
                            PerfShapeArtifact.FileOf(configuration, write.Shape.Id)
                        )
                        : new PerfTrackedIndexFailure(
                            PerfTrackedIndexDisposition.ReviewRequired,
                            "Write",
                            write.Shape.Id,
                            $"{Format(write.ElapsedRatio)} above {Format(PerfWriteShapeDecision.ElapsedCeiling(configuration.Provider))}",
                            PerfShapeArtifact.FileOf(configuration, write.Shape.Id)
                        )
                ),
            .. decision.ReadFailures.Select(failure => new PerfTrackedIndexFailure(
                ConsequenceOf(failure),
                failure.Gate.ToString(),
                failure.SubjectId,
                failure.Detail,
                PerfTrackedChangeIndexScenarios.ShapeIds.Contains(failure.SubjectId)
                    ? PerfShapeArtifact.FileOf(configuration, failure.SubjectId!)
                    : null
            )),
            .. decision
                .Storage.Where(table => !table.IsWithin(decision.StorageCeilingPercent))
                .Select(table => new PerfTrackedIndexFailure(
                    PerfTrackedIndexDisposition.ReviewRequired,
                    "Storage",
                    table.Table,
                    $"{Format(table.Ratio)} above {Format(decision.StorageCeilingPercent / 100.0)}",
                    null
                )),
        ];
        bool passed =
            decision.Writes == PerfWriteStatus.Passed
            && decision.Reads == PerfReadStatus.Passed
            && decision.StoragePassed;
        return passed == (failures.Count == 0)
            ? failures
            : throw new PerfObservationException(
                $"The gates of {configuration} and their {failures.Count} failures contradict each other."
            );

        PerfTrackedIndexDisposition ConsequenceOf(PerfReadGateFailure failure) =>
            failure switch
            {
                { IsKnownNarrowDeletesFlip: true } =>
                    PerfTrackedIndexDisposition.BlockedByKnownNarrowDeletesFlip,
                { Gate: PerfReadGate.Noise } => PerfTrackedIndexDisposition.BlockedByNoise,
                { Gate: PerfReadGate.Benefit } when isBenefitUnknown =>
                    PerfTrackedIndexDisposition.BlockedByNoise,
                _ => PerfTrackedIndexDisposition.ReviewRequired,
            };
    }

    private static void RequireDerived(Package package, string what, object recorded, object derived)
    {
        if (Serialize(recorded) != Serialize(derived))
        {
            throw Refused(
                package,
                $"its {what} are not what these sources define; it was measured at {package.Setup.Code.Commit}"
            );
        }
    }

    private static void RequireValue(Package package, string shapeId, long found, long expected)
    {
        if (found != expected)
        {
            throw Refused(package, $"'{shapeId}' has the result {found}, not {expected}");
        }
    }

    private static string Serialize(object? value) => JsonSerializer.Serialize(value, PerfShapeArtifact.Json);

    private static string Format(double ratio) => ratio.ToString("0.0000", CultureInfo.InvariantCulture);

    private static PerfObservationException Refused(Package package, string reason) =>
        new($"'{package.Manifest.RunId}' is refused: {reason}.");
}
