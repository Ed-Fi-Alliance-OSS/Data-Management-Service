// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.Configuration;

namespace EdFi.DataManagementService.Backend;

public enum CanonicalWriteOperation
{
    Post,
    Put,
    Delete,
}

public enum CanonicalWriteKind
{
    None,
    Applied,
    NoOp,
}

public sealed record CanonicalWriteContext(
    QualifiedResourceName Resource,
    CanonicalWriteOperation Operation,
    MappingSet MappingSet,
    DocumentCacheTargetKey? TargetKey
);

internal enum CanonicalWriteOutcome
{
    Committed,
    RolledBack,
    BeginFailed,
    CompletionFailed,
    Abandoned,
}

internal enum CanonicalWriteUnavailableReason
{
    StatisticsDisabled,
    MissingInventory,
    InvalidDefinition,
    MetadataUnavailable,
    ProtocolInvalid,
    ObservationFailed,
    CleanupFailed,
}

internal readonly record struct CanonicalWriteCounts
{
    public CanonicalWriteCounts(long stampUpdates, long historyInserts)
    {
        if (stampUpdates < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stampUpdates));
        }

        if (historyInserts < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(historyInserts));
        }

        StampUpdates = stampUpdates;
        HistoryInserts = historyInserts;
    }

    public long StampUpdates { get; }

    public long HistoryInserts { get; }
}

internal sealed record CanonicalWriteCountObservation
{
    public CanonicalWriteCountObservation(
        CanonicalWriteCounts? counts,
        CanonicalWriteUnavailableReason? reason
    )
    {
        if ((counts is null) == (reason is null))
        {
            throw new ArgumentException("Exactly one of counts or unavailable reason must be supplied.");
        }

        Counts = counts;
        Reason = reason;
    }

    public CanonicalWriteCounts? Counts { get; }

    public CanonicalWriteUnavailableReason? Reason { get; }
}

internal sealed record CanonicalWriteCapability
{
    public CanonicalWriteCapability(bool isAvailable, CanonicalWriteUnavailableReason? reason)
    {
        if (isAvailable == (reason is not null))
        {
            throw new ArgumentException(
                "Available capability requires no reason; unavailable capability requires a reason."
            );
        }

        IsAvailable = isAvailable;
        Reason = reason;
    }

    public bool IsAvailable { get; }

    public CanonicalWriteUnavailableReason? Reason { get; }
}

internal interface ICanonicalWriteCountObserver : IAsyncDisposable
{
    // Return unavailable counts only when the transaction remains safe to commit.
    // Propagate errors when transaction health cannot be preserved.
    Task<CanonicalWriteCountObservation> CompleteAsync(
        IRelationalWriteSession session,
        CanonicalWriteKind kind,
        CancellationToken cancellationToken
    );
}

internal interface ICanonicalWriteTelemetry
{
    bool IsCountCollectionEnabled { get; }

    void RecordDuration(
        CanonicalWriteContext context,
        CanonicalWriteKind kind,
        CanonicalWriteOutcome outcome,
        TimeSpan elapsed
    );

    void RecordCommittedCounts(CanonicalWriteContext context, CanonicalWriteCounts counts);

    void RecordUnavailable(CanonicalWriteContext context, CanonicalWriteUnavailableReason reason);
}
