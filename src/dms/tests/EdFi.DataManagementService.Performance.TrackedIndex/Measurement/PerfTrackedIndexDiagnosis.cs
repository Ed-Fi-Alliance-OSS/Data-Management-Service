// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// What a diagnosis needs of the database it looks at.
/// </summary>
internal interface IPerfTrackedIndexDiagnosisSession : IAsyncDisposable
{
    /// <summary>
    /// Refuses a server that anyone else uses, before anything is made.
    /// </summary>
    Task PreflightAsync();

    /// <summary>
    /// Loads the baseline and compiles the chosen shapes, in their order.
    /// </summary>
    Task<PerfTrackedIndexDiagnosisTarget> PrepareAsync();

    /// <summary>
    /// Returns the raw plan of a statement without executing it.
    /// </summary>
    Task<string> EstimateAsync(PerfTrackedChangeStatementInput statement);

    /// <summary>
    /// Executes a statement once for its time and result, and once more for its actual plan.
    /// </summary>
    Task<PerfTrackedChangeReadEvidence> ExecuteAsync(PerfTrackedChangeStatementInput statement);
}

/// <param name="Code">The sources. They may have uncommitted changes, which are listed.</param>
/// <param name="ServerVersion">What the server says it is.</param>
/// <param name="Statements">The chosen shapes.</param>
internal sealed record PerfTrackedIndexDiagnosisTarget(
    PerfCodeIdentity Code,
    string ServerVersion,
    IReadOnlyList<PerfTrackedChangeStatementInput> Statements
);

internal sealed record PerfDiagnosedStatement(
    string ShapeId,
    string Sql,
    IReadOnlyList<PerfShapeArtifactParameter> Parameters
);

/// <summary>
/// What the plans of a diagnosis belong to. It is not a manifest, so no reader takes it for evidence.
/// </summary>
internal sealed record PerfTrackedIndexDiagnosisDescription(
    string Format,
    int Version,
    DateTimeOffset StartedAt,
    PerfCodeIdentity Code,
    PerfReadConfiguration Configuration,
    string ServerVersion,
    string Scale,
    IReadOnlyList<PerfDiagnosedStatement> Statements
);

internal enum PerfDiagnosedOutcome
{
    Completed,
    TimedOut,
}

/// <param name="ShapeId">The matrix shape.</param>
/// <param name="Outcome">A statement that timed out has only its estimated plan.</param>
/// <param name="ElapsedMs">One cold sample of the execution without instrumentation.</param>
/// <param name="Value">The rows of a page or the number of a count, which was the expected one.</param>
/// <param name="Reads">The provider's read counter in the execution that returned the plan.</param>
/// <param name="StatisticsText">The raw SQL Server text the reads are from.</param>
/// <param name="Causes">The types and codes of the exceptions of a timeout.</param>
internal sealed record PerfDiagnosedExecution(
    string ShapeId,
    PerfDiagnosedOutcome Outcome,
    double? ElapsedMs,
    long? Value,
    long? Reads,
    string? StatisticsText,
    IReadOnlyList<PerfFailureCause> Causes
);

/// <summary>
/// Saves the plans of chosen shapes on the baseline, to find out why they are slow. It measures no insert,
/// has no candidate and decides nothing. Every estimated plan is saved before the first statement is
/// executed, and a statement that times out does not keep the others from running.
/// </summary>
internal static class PerfTrackedIndexDiagnosis
{
    private const string DescriptionFile = "diagnosis.json";

    /// <returns>The directory of the plans.</returns>
    public static async Task<string> RunAsync(
        PerfTrackedIndexDiagnosisSettings settings,
        IPerfTrackedIndexDiagnosisSession session,
        Action<string> report
    )
    {
        string directory;
        try
        {
            await session.PreflightAsync();
            // Made before the load, which would be wasted if there was nowhere to write.
            directory = Path.Combine(
                settings.ResultsDirectory,
                string.Join(
                    '-',
                    "tracked-index-diagnosis",
                    settings.Configuration.ArtifactName(),
                    settings.Contract.Name,
                    DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture),
                    Guid.NewGuid().ToString("N")[..8]
                )
            );
            Directory.CreateDirectory(directory);
            await SaveAsync(settings, session, directory, report);
        }
        catch (Exception failure)
        {
            await OwnedResource.ReleaseAfterAsync(failure, session);
            throw;
        }

        await session.DisposeAsync();
        return directory;
    }

    private static async Task SaveAsync(
        PerfTrackedIndexDiagnosisSettings settings,
        IPerfTrackedIndexDiagnosisSession session,
        string directory,
        Action<string> report
    )
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        string planExtension =
            settings.Configuration.Provider == PerfProvider.Postgresql ? "json" : "sqlplan";
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Report($"Loading {settings.Contract.Name} data, plans go to {directory}");
        PerfTrackedIndexDiagnosisTarget target = await session.PrepareAsync();
        await WriteJsonAsync(
            DescriptionFile,
            new PerfTrackedIndexDiagnosisDescription(
                "tracked-change-index-diagnosis",
                1,
                startedAt,
                target.Code,
                settings.Configuration,
                target.ServerVersion,
                settings.Contract.Name,
                [
                    .. target.Statements.Select(statement => new PerfDiagnosedStatement(
                        statement.ShapeId,
                        statement.Command.CommandText,
                        PerfShapeArtifact.ParametersOf(settings.Configuration.Provider, statement.Command)
                    )),
                ]
            )
        );

        foreach (PerfTrackedChangeStatementInput statement in target.Statements)
        {
            await WriteAsync(
                $"{statement.ShapeId}.estimated.{planExtension}",
                await session.EstimateAsync(statement)
            );
            Report($"{statement.ShapeId}: estimated plan saved");
        }

        if (!settings.Execute)
        {
            return;
        }

        foreach (PerfTrackedChangeStatementInput statement in target.Statements)
        {
            PerfDiagnosedExecution execution = await ExecuteAsync(statement);
            await WriteJsonAsync($"{statement.ShapeId}.execution.json", execution);
            Report(
                execution.Outcome == PerfDiagnosedOutcome.TimedOut
                    ? $"{statement.ShapeId}: timed out, only its estimated plan is saved"
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"{statement.ShapeId}: {execution.ElapsedMs:0.0} ms, actual plan saved"
                    )
            );
        }

        async Task<PerfDiagnosedExecution> ExecuteAsync(PerfTrackedChangeStatementInput statement)
        {
            PerfTrackedChangeReadEvidence evidence;
            try
            {
                evidence = await session.ExecuteAsync(statement);
            }
            catch (Exception failure) when (IsTimeout(failure))
            {
                return new PerfDiagnosedExecution(
                    statement.ShapeId,
                    PerfDiagnosedOutcome.TimedOut,
                    null,
                    null,
                    null,
                    null,
                    PerfFailureCause.Of(failure)
                );
            }

            await WriteAsync($"{statement.ShapeId}.actual.{planExtension}", evidence.ActualPlan);
            return new PerfDiagnosedExecution(
                statement.ShapeId,
                PerfDiagnosedOutcome.Completed,
                evidence.ElapsedMs,
                evidence.Result.Value,
                evidence.Reads,
                evidence.StatisticsText,
                []
            );
        }

        Task WriteJsonAsync<T>(string file, T content) =>
            WriteAsync(file, JsonSerializer.Serialize(content, PerfShapeArtifact.IndentedJson));

        Task WriteAsync(string file, string content) =>
            File.WriteAllTextAsync(Path.Combine(directory, file), content, PerfShapeArtifact.Utf8);

        void Report(string what) =>
            report(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{(int)elapsed.Elapsed.TotalHours}:{elapsed.Elapsed:mm\\:ss} {what}"
                )
            );
    }

    /// <summary>
    /// The client's limit in either driver, or a limit somebody set on the PostgreSQL server.
    /// </summary>
    internal static bool IsTimeout(Exception failure) =>
        failure switch
        {
            PostgresException postgresql => postgresql.SqlState == PostgresErrorCodes.QueryCanceled,
            NpgsqlException npgsql => npgsql.InnerException is TimeoutException,
            SqlException sql => sql.Number == -2,
            _ => false,
        };
}
