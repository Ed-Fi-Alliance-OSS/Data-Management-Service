// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Runs;

/// <summary>
/// The entry point of a DMS-1357 evidence run in one configuration, configured entirely through PERF_*
/// environment variables. A full run takes hours and needs a server of its own. README.md has the commands.
/// </summary>
[TestFixture]
[Explicit("Evidence run: loads the tracked-change fixture and measures every insert and read")]
[Category("Performance")]
public class Given_TrackedIndexRun
{
    [Test]
    public async Task It_collects_one_configuration()
    {
        PerfTrackedIndexRunSettings settings = PerfTrackedIndexRunSettings.Load(
            Environment.GetEnvironmentVariable
        );

        string package = await PerfTrackedIndexRun.CollectAsync(
            settings,
            new PerfTrackedIndexSession(settings),
            TestContext.Progress.WriteLine
        );

        PerfTrackedIndexManifest manifest = await PerfTrackedIndexPackage.ReadAsync(package);
        await TestContext.Out.WriteLineAsync(
            manifest.Decision is { } decision
                ? $"{package}: writes {decision.Writes}, reads {decision.Reads}, storage passed: {decision.StoragePassed}"
                : $"{package}: {manifest.Scale} run, not evidence"
        );
    }
}
