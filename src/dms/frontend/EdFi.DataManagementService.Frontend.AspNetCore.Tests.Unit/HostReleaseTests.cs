// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;

namespace EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit;

/// <summary>
/// A disposed test host must become unreachable. Every host test in this project boots its own
/// host, so a host that stays reachable after disposal (for example through a still-armed timer in
/// the runtime's global timer queue) accumulates across the run until the test process runs out of
/// memory.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Given_A_Test_Host_That_Served_Requests_And_Was_Disposed
{
    private WeakReference _hostServices = default!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _hostServices = await BootServeAndDisposeHost();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> BootServeAndDisposeHost()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureServices(collection => TestMockHelper.AddEssentialMocks(collection));
        });

        WeakReference hostServices;
        CancellationToken stopped;
        await using (factory)
        {
            using HttpClient client = factory.CreateClient();
            (await client.GetAsync("/health")).Dispose();
            (await client.GetAsync("/")).Dispose();
            hostServices = new WeakReference(factory.Services);
            stopped = factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped;
        }

        stopped.IsCancellationRequested.Should().BeTrue();
        return hostServices;
    }

    [Test]
    public void It_releases_the_host_service_provider()
    {
        // Collect after setup returns so its async disposal stack cannot itself root the host.
#pragma warning disable S1215 // Forcing collection is the point: reachability is only observable after a GC
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
#pragma warning restore S1215
        _hostServices.IsAlive.Should().BeFalse();
    }
}
