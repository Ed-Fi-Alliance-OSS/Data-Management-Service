// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

/// <summary>
/// What a tracked-index run measures. There are two plans and no way to make another, so a run never leaves
/// out a part of the protocol without being the smoke run.
/// </summary>
internal sealed class PerfTrackedIndexPlan
{
    private PerfTrackedIndexPlan(
        PerfTrackedChangeIndexSeedContract contract,
        IReadOnlyList<PerfTrackedWriteShape> writes,
        IReadOnlyList<string> reads
    )
    {
        Contract = contract;
        Writes = writes;
        Reads = reads;
    }

    /// <summary>
    /// The whole protocol of one configuration, on data that can decide an index.
    /// </summary>
    public static PerfTrackedIndexPlan Full { get; } =
        new(
            PerfTrackedChangeIndexSeedContract.Full,
            PerfTrackedChangeIndexScenarios.WriteShapes,
            PerfTrackedChangeIndexScenarios.ShapeIds
        );

    /// <summary>
    /// One insert and one read through the same code. It never decides anything.
    /// </summary>
    public static PerfTrackedIndexPlan Smoke { get; } =
        new(
            PerfTrackedChangeIndexSeedContract.Smoke,
            [PerfTrackedChangeIndexScenarios.WriteShapes[0]],
            ["view-Student-District"]
        );

    public static PerfTrackedIndexPlan? Find(string? scale) =>
        new[] { Full, Smoke }.SingleOrDefault(plan => plan.Scale == scale);

    public string Scale => Contract.Name;

    public bool IsFull => this == Full;

    public PerfTrackedChangeIndexSeedContract Contract { get; }

    /// <summary>
    /// The inserts, which run first.
    /// </summary>
    public IReadOnlyList<PerfTrackedWriteShape> Writes { get; }

    /// <summary>
    /// The reads by shape.
    /// </summary>
    public IReadOnlyList<string> Reads { get; }
}

/// <param name="Configuration">The one configuration to measure.</param>
/// <param name="Plan">What to measure in it.</param>
/// <param name="ResultsDirectory">Where the directory of the run is made.</param>
/// <param name="ContainerName">The container the server runs in.</param>
internal sealed record PerfTrackedIndexRunSettings(
    PerfReadConfiguration Configuration,
    PerfTrackedIndexPlan Plan,
    string ResultsDirectory,
    string ContainerName
)
{
    /// <summary>
    /// Every setting is required. None has a default, so no run is a full one by accident.
    /// </summary>
    public static PerfTrackedIndexRunSettings Load(Func<string, string?> readVariable)
    {
        List<string> errors = [];
        if (!string.IsNullOrWhiteSpace(readVariable("GITHUB_ACTIONS")))
        {
            errors.Add("A tracked-index run needs a machine of its own and does not run on CI.");
        }

        string configurationName = Read(PerfEnvironmentVariables.TrackedIndexConfiguration);
        PerfReadConfiguration? configuration = PerfReadConfiguration.All.SingleOrDefault(known =>
            known.ArtifactName() == configurationName
        );
        if (configuration is null)
        {
            errors.Add(
                $"{PerfEnvironmentVariables.TrackedIndexConfiguration} must be one of: "
                    + $"{string.Join(", ", PerfReadConfiguration.All.Select(known => known.ArtifactName()))}."
            );
        }

        PerfTrackedIndexPlan? plan = PerfTrackedIndexPlan.Find(
            Read(PerfEnvironmentVariables.TrackedIndexScale)
        );
        if (plan is null)
        {
            errors.Add($"{PerfEnvironmentVariables.TrackedIndexScale} must be 'full' or 'smoke'.");
        }

        string resultsDirectory = Read(PerfEnvironmentVariables.ResultsDirectory);
        if (!Path.IsPathFullyQualified(resultsDirectory))
        {
            errors.Add($"{PerfEnvironmentVariables.ResultsDirectory} must be a fully qualified path.");
        }

        string containerName = Read(PerfEnvironmentVariables.TrackedIndexContainer);
        if (containerName.Length == 0)
        {
            errors.Add($"{PerfEnvironmentVariables.TrackedIndexContainer} must name the measured container.");
        }

        return errors.Count == 0
            ? new PerfTrackedIndexRunSettings(configuration!, plan!, resultsDirectory, containerName)
            : throw new PerfConfigurationException(errors);

        string Read(string name) => readVariable(name)?.Trim() ?? "";
    }
}
