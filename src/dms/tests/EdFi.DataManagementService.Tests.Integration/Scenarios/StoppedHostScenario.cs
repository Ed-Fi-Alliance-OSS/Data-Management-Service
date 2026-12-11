// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Runtime.CompilerServices;
using FluentAssertions;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// A stopped test host leaves nothing that keeps it reachable, so a lane that builds a host per test
/// holds one host at a time rather than every host it has built.
/// </summary>
/// <remarks>
/// Each host carries its own effective schema, compiled mapping set and caches, more than 100 MB on a
/// large schema. A host kept reachable after it stops, as a pending IHttpClientFactory handler-lifetime
/// timer keeps it, accumulates across the lane until the runner runs out of memory.
/// </remarks>
internal static class StoppedHostScenario
{
    public static async Task It_releases_a_stopped_host_for_collection(
        Func<ApiIntegrationHarness> currentHarness,
        Func<Task> restartHost
    )
    {
        WeakReference stoppedHostServices = TrackServices(currentHarness);

        await restartHost();

        // As in HostReleaseTests of the frontend unit tests, which guards its own hosts the same way.
#pragma warning disable S1215 // Forcing collection is the point: reachability is only observable after a GC
        for (int attempt = 0; attempt < 5 && stoppedHostServices.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(100);
        }
#pragma warning restore S1215

        stoppedHostServices
            .IsAlive.Should()
            .BeFalse("nothing should keep a stopped host's service provider reachable");
    }

    // Not inlined, so no local of the caller's frame keeps the stopped host's services reachable.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TrackServices(Func<ApiIntegrationHarness> currentHarness) =>
        new(currentHarness().Services);
}
