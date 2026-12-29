// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// Measures a <see cref="PerfTrackedChangeIndexPair"/> on the server of the named container.
/// </summary>
internal sealed class PerfTrackedIndexSession(PerfTrackedIndexRunSettings settings) : IPerfTrackedIndexSession
{
    private readonly PerfReadConfiguration _configuration = settings.Configuration;
    private PerfCodeIdentity? _code;
    private PerfTrackedChangeIndexPair? _pair;
    private IReadOnlyDictionary<string, PerfTrackedChangeStatementInput> _statements =
        new Dictionary<string, PerfTrackedChangeStatementInput>();

    public PerfTrackedChangeIndexExpectations Expectations => Pair.Expectations;

    private PerfTrackedChangeIndexPair Pair =>
        _pair ?? throw new InvalidOperationException("The databases are not ready.");

    public async Task PreflightAsync()
    {
        _code = PerfCodeIdentity.Read();
        if (settings.Plan.IsFull)
        {
            _code.RequireCommitted();
        }

        await using DbConnection server = await PerfTrackedChangeIndexPair.OpenServerConnectionAsync(
            _configuration.Provider
        );
        PerfMeasuredContainer container = await PerfMeasuredContainer.InspectAsync(
            settings.ContainerName,
            server
        );
        await PerfTrackedChangeIndexPair.RequireDedicatedServerAsync(server, _configuration.Provider);
        // Only to find out now, and not after the load, whether the environment can be described.
        await PerfTrackedIndexSetup.CaptureEnvironmentAsync(_configuration.Provider, container, server);
    }

    public async Task<PerfTrackedIndexSetup> PrepareAsync(string runId)
    {
        _pair = await PerfTrackedChangeIndexPair.CreateAsync(_configuration, settings.Plan.Contract);
        _statements = (
            await new PerfTrackedChangeStatementCompiler(
                _pair.MappingSet,
                settings.Plan.Contract
            ).CompileAsync()
        ).ToDictionary(statement => statement.ShapeId);
        return await PerfTrackedIndexSetup.CaptureAsync(
            runId,
            _code ?? throw new InvalidOperationException("The preflight has not run."),
            _pair,
            settings.ContainerName
        );
    }

    public async Task MeasureWritesAsync(
        PerfTrackedIndexPackage package,
        IReadOnlyList<PerfTrackedWriteShape> shapes,
        Action<PerfWriteShapeDecision> completed
    )
    {
        string resourceName = shapes[0].ResourceName;
        PerfTrackedChangeWriteBench bench = await Pair.PrepareWritesAsync(resourceName);
        try
        {
            await package.WriteWriteSetupAsync(resourceName, bench.Setup);
            foreach (PerfTrackedWriteShape shape in shapes)
            {
                completed(
                    await PerfShapeArtifact
                        .ForWrite(
                            package.RunId,
                            _configuration,
                            Pair.Fixture.WriteInputs.Single(input => input.Shape == shape)
                        )
                        .WriteAsync(package.WorkingDirectory, recordAsync =>
                            bench.MeasureAsync(shape, recordAsync)
                        )
                );
            }
        }
        catch (Exception failure)
        {
            // A server that is gone cannot drop the templates either. That must not hide why it failed.
            await OwnedResource.ReleaseAfterAsync(failure, bench);
            throw;
        }

        await bench.DisposeAsync();
    }

    public Task<PerfReadShapeDecision> MeasureReadAsync(PerfTrackedIndexPackage package, string shapeId)
    {
        PerfTrackedChangeStatementInput statement = _statements[shapeId];
        return PerfShapeArtifact
            .ForRead(package.RunId, _configuration, statement)
            .WriteAsync(package.WorkingDirectory, recordAsync =>
                Pair.MeasureReadAsync(statement, recordAsync)
            );
    }

    public async Task RequireUnchangedAsync(PerfTrackedIndexSetup setup)
    {
        await Pair.RequireEquivalentAsync();
        string baseline = PerfTrackedIndexState.Sha256Of(await Pair.ReadStateAsync(PerfVariant.Baseline));
        string candidate = PerfTrackedIndexState.Sha256Of(await Pair.ReadStateAsync(PerfVariant.Candidate));
        if (baseline != setup.State.BaselineSha256 || candidate != setup.State.CandidateSha256)
        {
            throw new PerfObservationException("Both databases changed in the same way since the setup.");
        }

        if (
            setup.Container
            != await PerfMeasuredContainer.InspectAsync(
                settings.ContainerName,
                Pair.Connection(PerfVariant.Baseline)
            )
        )
        {
            throw new PerfObservationException("The container is not what it was at the setup.");
        }
    }

    public ValueTask DisposeAsync() => _pair?.DisposeAsync() ?? ValueTask.CompletedTask;
}
