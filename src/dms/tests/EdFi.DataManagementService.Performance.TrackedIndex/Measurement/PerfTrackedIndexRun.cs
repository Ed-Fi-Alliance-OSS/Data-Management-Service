// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// What a run needs of the databases it measures. The files of a shape are written by whoever measures it,
/// because each sample goes to disk before the next one runs.
/// </summary>
internal interface IPerfTrackedIndexSession : IAsyncDisposable
{
    /// <summary>
    /// Refuses what can be refused before any database is made.
    /// </summary>
    Task PreflightAsync();

    /// <summary>
    /// Makes and loads the databases and describes them.
    /// </summary>
    Task<PerfTrackedIndexSetup> PrepareAsync(string runId);

    /// <summary>
    /// What the loaded data must return.
    /// </summary>
    PerfTrackedChangeIndexExpectations Expectations { get; }

    /// <summary>
    /// Measures the given inserts, all into one table, and hands over each when its file is finished.
    /// </summary>
    Task MeasureWritesAsync(
        PerfTrackedIndexPackage package,
        IReadOnlyList<PerfTrackedWriteShape> shapes,
        Action<PerfWriteShapeDecision> completed
    );

    Task<PerfReadShapeDecision> MeasureReadAsync(PerfTrackedIndexPackage package, string shapeId);

    /// <summary>
    /// Refuses databases or a server that are no longer what the setup says.
    /// </summary>
    Task RequireUnchangedAsync(PerfTrackedIndexSetup setup);
}

/// <summary>
/// Collects the evidence of one configuration: all inserts, then all reads, one shape at a time. Any error
/// ends the run, a timeout included, and leaves an unfinished package with every shape completed so far.
/// </summary>
internal static class PerfTrackedIndexRun
{
    /// <param name="settings">What to measure and where to put it.</param>
    /// <param name="session">The databases. They are released whatever happens.</param>
    /// <param name="report">Tells whoever waits how far it is.</param>
    /// <returns>The directory of the finished package.</returns>
    public static async Task<string> CollectAsync(
        PerfTrackedIndexRunSettings settings,
        IPerfTrackedIndexSession session,
        Action<string> report
    )
    {
        PerfTrackedIndexPackage? package = null;
        string finished;
        try
        {
            await session.PreflightAsync();
            package = PerfTrackedIndexPackage.Create(settings);
            report($"Collecting into {package.WorkingDirectory}");
            finished = await CollectAsync(settings, session, package, report);
            report($"Finished {finished}");
        }
        catch (Exception failure)
        {
            package?.RecordFailure(failure);
            await OwnedResource.ReleaseAfterAsync(failure, session);
            throw;
        }

        await session.DisposeAsync();
        return finished;
    }

    private static async Task<string> CollectAsync(
        PerfTrackedIndexRunSettings settings,
        IPerfTrackedIndexSession session,
        PerfTrackedIndexPackage package,
        Action<string> report
    )
    {
        PerfTrackedIndexPlan plan = settings.Plan;
        Stopwatch elapsed = Stopwatch.StartNew();
        int total = plan.Writes.Count + plan.Reads.Count;

        List<PerfWriteShapeDecision> writes = [];
        List<PerfReadShapeDecision> reads = [];

        PerfTrackedIndexSetup setup = await session.PrepareAsync(package.RunId);
        await package.WriteSetupAsync(setup);
        Report("databases ready");

        foreach (var table in plan.Writes.GroupBy(shape => shape.ResourceName))
        {
            package.Stage = $"inserts into {table.Key}";
            await session.MeasureWritesAsync(package, [.. table], write =>
            {
                writes.Add(write);
                Report(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{write.Shape.Id}: {write.Status}, ratio {write.ElapsedRatio:0.000}"
                    )
                );
            });
        }

        package.Stage = "check after the inserts";
        await session.RequireUnchangedAsync(setup);
        Report("databases unchanged by the inserts");

        foreach (string shapeId in plan.Reads)
        {
            package.Stage = shapeId;
            PerfReadShapeDecision read = await session.MeasureReadAsync(package, shapeId);
            reads.Add(read);
            Report(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{shapeId}: {read.Failures.Count} gates failed, ratio {read.ElapsedRatio:0.000}"
                )
            );
        }

        package.Stage = "check after the reads";
        await session.RequireUnchangedAsync(setup);
        Report("databases unchanged by the reads");
        package.Stage = "package";
        return await package.CompleteAsync(
            plan.IsFull
                ? Decide(
                    settings.Configuration,
                    plan.Contract,
                    session.Expectations,
                    setup.State,
                    writes,
                    reads
                )
                : null
        );

        void Report(string what) =>
            report(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{writes.Count + reads.Count}/{total}] {(int)elapsed.Elapsed.TotalHours}:{elapsed.Elapsed:mm\\:ss} {what}"
                )
            );
    }

    /// <summary>
    /// Decides the gates of a whole run, right after it or when its package is read again.
    /// </summary>
    internal static PerfTrackedIndexRunDecision Decide(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexSeedContract contract,
        PerfTrackedChangeIndexExpectations expectations,
        PerfTrackedIndexState state,
        IReadOnlyList<PerfWriteShapeDecision> writes,
        IReadOnlyList<PerfReadShapeDecision> reads
    )
    {
        PerfReadMatrixDecision readMatrix = PerfReadMatrixDecision.Decide(
            configuration,
            contract,
            expectations,
            reads
        );
        // From the recorded sizes, so that the package has everything the decision was made of.
        PerfTrackedIndexStorageDecision storage = PerfTrackedIndexStorageDecision.Decide(
            configuration.Provider,
            contract,
            state.TableSizes,
            state.IndexSizes
        );
        return new PerfTrackedIndexRunDecision(
            PerfWriteMatrixDecision.Decide(configuration, contract, expectations, writes).Status,
            readMatrix.Status,
            readMatrix.Failures,
            storage.Passed,
            PerfTrackedIndexStorageDecision.CeilingPercent(configuration.Provider),
            storage.Tables
        );
    }
}
