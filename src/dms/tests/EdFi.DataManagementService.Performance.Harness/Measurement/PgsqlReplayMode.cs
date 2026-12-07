// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Performance.Harness.Results;

namespace EdFi.DataManagementService.Performance.Harness.Measurement;

/// <summary>
/// The page keyset a PostgreSQL plan replay binds. Each capture call site passes the mode its capture
/// source establishes; the mode is never inferred from the SQL text, and the name
/// <c>page_document_ids</c> is never taken as evidence of a hydration batch.
/// </summary>
public abstract record PgsqlReplayMode
{
    private PgsqlReplayMode() { }

    /// <summary>
    /// A resource hydration batch whose recorded keyset was a single query keyset. Its selecting
    /// statement sets the transaction-local carrier, and the page keyset array is bound as a typed
    /// <c>NULL</c> so the readers read that carrier.
    /// </summary>
    public sealed record ResourceQuery : PgsqlReplayMode;

    /// <summary>
    /// A hydration batch whose recorded keyset was an already-selected page. The page keyset array is
    /// bound with the ids, in their order; an empty page binds an empty array.
    /// </summary>
    /// <param name="DocumentIds">The selected ids. Required; may be empty.</param>
    public sealed record SelectedPage(IReadOnlyList<long> DocumentIds) : PgsqlReplayMode
    {
        public IReadOnlyList<long> DocumentIds { get; init; } =
            DocumentIds ?? throw new ArgumentNullException(nameof(DocumentIds));
    }

    /// <summary>
    /// A resource hydration batch recorded from a subject whose PostgreSQL keyset is the legacy
    /// <c>"page"</c> temp table, such as the traditional baseline. Its first two statements drop and
    /// create the table and execute as-is, a later statement fills it from the page selection, and the
    /// readers join it. It binds no keyset parameter: every reference binds from the captured values.
    /// </summary>
    public sealed record LegacyTempTableQuery : PgsqlReplayMode;

    /// <summary>
    /// SQL that reads no hydration keyset: partition boundaries and relational-channel commands. Every
    /// parameter reference binds from the captured values, <c>page_document_ids</c> included, and no
    /// keyset parameter is injected.
    /// </summary>
    public sealed record NoKeyset : PgsqlReplayMode;

    /// <summary>
    /// The mode a capture source establishes against the backend this harness is built with, the
    /// measured subject. See <see cref="ForReplaySource(string, KeysetTableContract)" />.
    /// </summary>
    /// <param name="replaySource">A <see cref="PerfFinalGateReplaySources" /> value.</param>
    public static PgsqlReplayMode ForReplaySource(string replaySource) =>
        ForReplaySource(replaySource, KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql));

    /// <summary>
    /// The mode a capture source establishes. Hydration-keyset captures exist only after
    /// <see cref="PageSelectionCapture.ExtractSingleQuery" /> proved a single query keyset; the
    /// subject's PostgreSQL keyset contract then says which query keyset batch it emits: the legacy
    /// <c>"page"</c> temp table, or the carrier relation. The relational channel records descriptor
    /// commands and partition boundaries, which read no keyset.
    /// </summary>
    /// <param name="replaySource">A <see cref="PerfFinalGateReplaySources" /> value.</param>
    /// <param name="subjectKeysetContract">The subject backend's PostgreSQL keyset contract.</param>
    public static PgsqlReplayMode ForReplaySource(
        string replaySource,
        KeysetTableContract subjectKeysetContract
    ) =>
        replaySource switch
        {
            PerfFinalGateReplaySources.HydrationKeyset => ForSubjectQueryKeyset(subjectKeysetContract),
            PerfFinalGateReplaySources.RelationalCommand => new NoKeyset(),
            _ => throw new PerfObservationException(
                $"Replay source '{replaySource}' establishes no PostgreSQL replay mode."
            ),
        };

    private static PgsqlReplayMode ForSubjectQueryKeyset(KeysetTableContract subjectKeysetContract)
    {
        ArgumentNullException.ThrowIfNull(subjectKeysetContract);

        // A subject that predates the carrier declares Table as a TempTable, so widen it before
        // matching; the carrier relation type exists only on newer subjects and is never named here.
        SqlRelationRef subjectRelation = subjectKeysetContract.Table;
        return subjectRelation switch
        {
            SqlRelationRef.TempTable { Name: PgsqlPlanCapture.LegacyKeysetTableName } =>
                new LegacyTempTableQuery(),
            SqlRelationRef.TempTable other => throw new PerfObservationException(
                $"The subject's PostgreSQL keyset is the temp table '{other.Name}', which no replay mode "
                    + "replays."
            ),
            _ => new ResourceQuery(),
        };
    }
}
