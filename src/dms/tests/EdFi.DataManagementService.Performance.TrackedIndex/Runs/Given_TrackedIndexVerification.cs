// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Runs;

/// <summary>
/// Verifies the tracked-index runs named by PERF_TRACKED_INDEX_PACKAGES and prints the verdict. Needs no
/// database. The test fails only when the runs are refused; a blocked category is a verdict.
/// </summary>
[TestFixture]
[Explicit("Report step: verifies finished tracked-index runs from their files")]
[Category("Performance")]
public class Given_TrackedIndexVerification
{
    [Test]
    public async Task It_verifies_the_runs_and_prints_the_verdict()
    {
        string[] directories = (
            Environment.GetEnvironmentVariable(PerfEnvironmentVariables.TrackedIndexPackages) ?? ""
        ).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        PerfTrackedIndexVerdict verdict = await PerfTrackedIndexVerification.VerifyAsync(
            directories,
            PerfTrackedIndexReference.Derive,
            TestContext.Progress.WriteLine
        );

        await TestContext.Out.WriteLineAsync(
            JsonSerializer.Serialize(verdict, PerfShapeArtifact.IndentedJson)
        );
    }
}
