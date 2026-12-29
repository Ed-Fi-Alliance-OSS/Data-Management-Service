// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// Looks at a baseline database of its own, which is dropped when this is disposed. It has the data and
/// the settled statistics that a run's baseline has, but not the inputs of the inserts.
/// </summary>
internal sealed class PerfTrackedIndexDiagnosisSession(PerfTrackedIndexDiagnosisSettings settings)
    : IPerfTrackedIndexDiagnosisSession
{
    private PerfCodeIdentity? _code;
    private PerfTrackedChangeIndexDatabase? _database;
    private IReadOnlyDictionary<string, long> _expected = new Dictionary<string, long>();

    private PerfTrackedChangeIndexDatabase Database =>
        _database ?? throw new InvalidOperationException("The database is not ready.");

    public async Task PreflightAsync()
    {
        _code = PerfCodeIdentity.Read();
        await using DbConnection server = await PerfTrackedChangeIndexPair.OpenServerConnectionAsync(
            settings.Configuration.Provider
        );
        await PerfTrackedChangeIndexPair.RequireDedicatedServerAsync(server, settings.Configuration.Provider);
    }

    public async Task<PerfTrackedIndexDiagnosisTarget> PrepareAsync()
    {
        _database = await PerfTrackedChangeIndexDatabase.CreateAsync(
            settings.Configuration.Provider,
            settings.Configuration.CompatibilityLevel
        );
        Dictionary<string, PerfTrackedChangeStatementInput> statements = (
            await new PerfTrackedChangeStatementCompiler(
                _database.MappingSet,
                settings.Contract
            ).CompileAsync()
        ).ToDictionary(statement => statement.ShapeId);
        PerfTrackedChangeIndexFixture fixture = new(
            settings.Contract,
            PerfTrackedChangeIndexFixture.ResourceKeyIds(_database.Schema)
        );
        _expected = PerfTrackedChangeIndexExpectations
            .Evaluate(fixture, settings.Contract)
            .StatementResults(PerfTrackedChangeStatementCompiler.PageSize);

        await using DbConnection connection = await _database.OpenConnectionAsync();
        await PerfTrackedChangeIndexLoader.LoadAndVerifyAsync(
            connection,
            settings.Configuration.Provider,
            fixture
        );
        await _database.RequireIndexesAsync(connection, isCandidate: false);
        return new PerfTrackedIndexDiagnosisTarget(
            _code ?? throw new InvalidOperationException("The preflight has not run."),
            connection.ServerVersion,
            [.. settings.ShapeIds.Select(shapeId => statements[shapeId])]
        );
    }

    // Each statement has a connection of its own, because a timeout can leave one that cannot be used.

    public async Task<string> EstimateAsync(PerfTrackedChangeStatementInput statement)
    {
        await using DbConnection connection = await Database.OpenConnectionAsync();
        return await PerfTrackedChangeEstimatedPlan.CaptureAsync(connection, statement);
    }

    public async Task<PerfTrackedChangeReadEvidence> ExecuteAsync(PerfTrackedChangeStatementInput statement)
    {
        await using DbConnection connection = await Database.OpenConnectionAsync();
        await PerfTrackedChangeReadEvidence.DiscardCachedPlansAsync(connection);
        return await PerfTrackedChangeReadEvidence.CaptureAsync(
            connection,
            statement,
            _expected[statement.ShapeId]
        );
    }

    public ValueTask DisposeAsync() => _database?.DisposeAsync() ?? ValueTask.CompletedTask;
}
