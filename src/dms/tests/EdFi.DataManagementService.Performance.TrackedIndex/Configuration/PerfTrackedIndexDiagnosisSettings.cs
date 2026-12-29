// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

/// <param name="Configuration">The one configuration to look at.</param>
/// <param name="Contract">The data to load.</param>
/// <param name="ShapeIds">The matrix shapes to look at, in the order given.</param>
/// <param name="Execute">Whether to execute the shapes after every estimated plan was saved.</param>
/// <param name="ResultsDirectory">Where the directory of the diagnosis is made.</param>
internal sealed record PerfTrackedIndexDiagnosisSettings(
    PerfReadConfiguration Configuration,
    PerfTrackedChangeIndexSeedContract Contract,
    IReadOnlyList<string> ShapeIds,
    bool Execute,
    string ResultsDirectory
)
{
    /// <summary>
    /// Every setting is required. None has a default, so nothing is loaded or executed by accident.
    /// </summary>
    public static PerfTrackedIndexDiagnosisSettings Load(Func<string, string?> readVariable)
    {
        PerfTrackedIndexVariables variables = new(readVariable);
        PerfReadConfiguration? configuration = variables.ReadConfiguration();
        PerfTrackedIndexPlan? plan = variables.ReadPlan();
        string resultsDirectory = variables.ReadResultsDirectory();

        string[] shapeIds = variables
            .Read(PerfEnvironmentVariables.TrackedIndexShapes)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (shapeIds.Length == 0)
        {
            variables.Errors.Add(
                $"{PerfEnvironmentVariables.TrackedIndexShapes} must name at least one shape."
            );
        }

        string[] unknown = [.. shapeIds.Except(PerfTrackedChangeIndexScenarios.ShapeIds)];
        if (unknown.Length > 0)
        {
            variables.Errors.Add(
                $"{PerfEnvironmentVariables.TrackedIndexShapes} has shapes that are not in the read matrix: "
                    + $"{string.Join(", ", unknown)}."
            );
        }

        if (shapeIds.Distinct().Count() != shapeIds.Length)
        {
            variables.Errors.Add($"{PerfEnvironmentVariables.TrackedIndexShapes} names a shape twice.");
        }

        string plans = variables.Read(PerfEnvironmentVariables.TrackedIndexPlans);
        if (plans is not ("estimated" or "actual"))
        {
            variables.Errors.Add(
                $"{PerfEnvironmentVariables.TrackedIndexPlans} must be 'estimated' or 'actual'."
            );
        }

        return variables.Errors.Count == 0
            ? new PerfTrackedIndexDiagnosisSettings(
                configuration!,
                plan!.Contract,
                shapeIds,
                plans == "actual",
                resultsDirectory
            )
            : throw new PerfConfigurationException(variables.Errors);
    }
}
