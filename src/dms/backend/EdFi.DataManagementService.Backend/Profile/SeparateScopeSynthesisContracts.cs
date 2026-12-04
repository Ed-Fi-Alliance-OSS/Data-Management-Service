// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Profile;

internal readonly record struct SeparateScopeBuffer(
    TableWritePlan TableWritePlan,
    ImmutableArray<FlattenedWriteValue> Values,
    ImmutableArray<CollectionWriteCandidate> CollectionCandidates,
    bool HasSubmittedScopeData
)
{
    public static SeparateScopeBuffer From(RootExtensionWriteRowBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return new SeparateScopeBuffer(
            buffer.TableWritePlan,
            buffer.Values,
            buffer.CollectionCandidates,
            buffer.HasSubmittedScopeData
        );
    }

    public static SeparateScopeBuffer From(CandidateAttachedAlignedScopeData scopeData)
    {
        ArgumentNullException.ThrowIfNull(scopeData);
        return new SeparateScopeBuffer(
            scopeData.TableWritePlan,
            scopeData.Values,
            scopeData.CollectionCandidates,
            scopeData.HasSubmittedScopeData
        );
    }
}

internal readonly record struct SeparateScopeSynthesisResult(
    ProfileSeparateTableMergeOutcome? Outcome,
    RelationalWriteMergedTableState? TableState,
    ProfileCreatabilityRejection? Rejection
)
{
    /// <summary>
    /// For a stored row kept although the request omits its scope, or an updated row with an
    /// object the request omits that hidden data keeps, the JSON scopes of the child collections
    /// the schema requires of what the request omits. The caller keeps their stored rows instead
    /// of merging them as empty. Default or empty otherwise.
    /// </summary>
    public ImmutableArray<string> RequiredChildCollectionScopes { get; init; }

    public bool IsSkipped => Outcome is null && TableState is null && Rejection is null;

    public static SeparateScopeSynthesisResult Skipped => new(null, null, null);

    public static SeparateScopeSynthesisResult Table(
        ProfileSeparateTableMergeOutcome outcome,
        RelationalWriteMergedTableState state
    ) => new(outcome, state, null);

    public static SeparateScopeSynthesisResult Reject(ProfileCreatabilityRejection rejection) =>
        new(Outcome: null, TableState: null, Rejection: rejection);
}
