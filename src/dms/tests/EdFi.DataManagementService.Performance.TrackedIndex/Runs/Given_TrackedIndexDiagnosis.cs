// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Runs;

/// <summary>
/// Saves the plans of the shapes named by PERF_TRACKED_INDEX_SHAPES, on full data if asked, without inserts,
/// a package or a gate. README.md has the commands.
/// </summary>
[TestFixture]
[Explicit("Diagnosis: loads the tracked-change baseline and saves the plans of chosen reads")]
[Category("Performance")]
public class Given_TrackedIndexDiagnosis
{
    [Test]
    public async Task It_saves_the_plans_of_the_chosen_shapes()
    {
        PerfTrackedIndexDiagnosisSettings settings = PerfTrackedIndexDiagnosisSettings.Load(
            Environment.GetEnvironmentVariable
        );

        string directory = await PerfTrackedIndexDiagnosis.RunAsync(
            settings,
            new PerfTrackedIndexDiagnosisSession(settings),
            TestContext.Progress.WriteLine
        );

        Directory.EnumerateFiles(directory, "*.estimated.*").Should().HaveCount(settings.ShapeIds.Count);
        await TestContext.Out.WriteLineAsync($"{directory}: plans for diagnosis, not evidence");
    }
}
