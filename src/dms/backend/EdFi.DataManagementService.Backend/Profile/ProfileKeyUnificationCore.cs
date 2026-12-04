// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Backend.Profile;

/// <summary>
/// Scope-family-agnostic core for the post-overlay key-unification resolver. Operates on
/// a single <see cref="TableWritePlan"/> (root-table or separate-table) plus the shared
/// per-scope profile inputs and row-level state. For every
/// <see cref="KeyUnificationWritePlan"/> on the table, evaluates each member via
/// profile-aware routing (visible-present → request body, hidden-governed → stored row,
/// visible-absent → absent), writes the synthetic-presence binding (when resolver-owned),
/// enforces first-present-wins canonical agreement, writes the canonical binding, and
/// delegates to <see cref="ProfileKeyUnificationGuardrails"/> for presence-gated-null and
/// canonical-non-nullable checks. Extracted from <see cref="ProfileRootKeyUnificationResolver"/>
/// without behavior change so root-table and separate-table resolvers share the same logic.
/// </summary>
/// <remarks>
/// Exception typing is preserved from the flattener:
/// canonical-disagreement raises <see cref="RelationalWriteRequestValidationException"/>
/// (request-shape failure); presence-gated-null, canonical-non-nullable,
/// missing hidden column, and resolver/classifier drift raise
/// <see cref="InvalidOperationException"/> (invariant violations).
/// </remarks>
internal static class ProfileKeyUnificationCore
{
    /// <summary>
    /// Resolves every <see cref="KeyUnificationWritePlan"/> on the supplied
    /// <paramref name="tableWritePlan"/>, mutating <paramref name="mergedRowValuesMutable"/>
    /// in place. Callers must pass a buffer whose length equals the table's
    /// <see cref="TableWritePlan.ColumnBindings"/> count; violation raises
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    internal static void ResolveKeyUnification(
        TableWritePlan tableWritePlan,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName,
        JsonNode writableRequestBody,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ProfileAppliedWriteRequest profileRequest,
        ProfileAppliedWriteContext? profileAppliedContext,
        FlattenedWriteValue[] mergedRowValuesMutable,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);
        ArgumentNullException.ThrowIfNull(currentRowByColumnName);
        ArgumentNullException.ThrowIfNull(writableRequestBody);
        ArgumentNullException.ThrowIfNull(resolvedReferenceLookups);
        ArgumentNullException.ThrowIfNull(profileRequest);
        ArgumentNullException.ThrowIfNull(mergedRowValuesMutable);
        ArgumentNullException.ThrowIfNull(resolverOwnedBindingIndices);

        if (tableWritePlan.KeyUnificationPlans.Length == 0)
        {
            return;
        }

        var valueAssigned = new bool[mergedRowValuesMutable.Length];
        for (var i = 0; i < mergedRowValuesMutable.Length; i++)
        {
            valueAssigned[i] = mergedRowValuesMutable[i] is not null;
        }

        var candidateScopes = ProfileBindingClassificationCore.BuildCandidateScopeSet(
            profileRequest,
            profileAppliedContext
        );

        foreach (var keyUnificationPlan in tableWritePlan.KeyUnificationPlans)
        {
            ResolveOne(
                tableWritePlan,
                keyUnificationPlan,
                currentRowByColumnName,
                writableRequestBody,
                resolvedReferenceLookups,
                profileRequest,
                profileAppliedContext,
                candidateScopes,
                mergedRowValuesMutable,
                valueAssigned,
                resolverOwnedBindingIndices
            );
        }
    }

    /// <summary>
    /// Resolves key-unification for one structurally-addressed separate-scope instance. The
    /// caller supplies the request and stored scope states already resolved for
    /// <paramref name="scopeAddress"/>, avoiding JsonScope-only lookup across sibling
    /// collection-aligned instances.
    /// </summary>
    internal static void ResolveKeyUnification(
        TableWritePlan tableWritePlan,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName,
        JsonNode writableRequestBody,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ScopeInstanceAddress scopeAddress,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        FlattenedWriteValue[] mergedRowValuesMutable,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    ) =>
        ResolveKeyUnification(
            tableWritePlan,
            currentRowByColumnName,
            writableRequestBody,
            resolvedReferenceLookups,
            scopeAddress,
            requestScope,
            storedScope,
            descendantStates: default,
            mergedRowValuesMutable,
            resolverOwnedBindingIndices
        );

    /// <summary>
    /// Descendant-aware overload. In addition to the direct request/stored scope states for
    /// <paramref name="scopeAddress"/>, accepts <paramref name="descendantStates"/> — inlined
    /// non-collection descendant scopes whose owner table equals this scope's table and whose
    /// ancestor-collection instance chain matches. Their hidden-member paths and visibility
    /// govern bindings on this table under the descendant's own scope, preventing fall-through
    /// to the parent scope's governance.
    /// </summary>
    internal static void ResolveKeyUnification(
        TableWritePlan tableWritePlan,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName,
        JsonNode writableRequestBody,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ScopeInstanceAddress scopeAddress,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        ProfileSeparateScopeDescendantStates descendantStates,
        FlattenedWriteValue[] mergedRowValuesMutable,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);
        ArgumentNullException.ThrowIfNull(currentRowByColumnName);
        ArgumentNullException.ThrowIfNull(writableRequestBody);
        ArgumentNullException.ThrowIfNull(resolvedReferenceLookups);
        ArgumentNullException.ThrowIfNull(scopeAddress);
        ArgumentNullException.ThrowIfNull(mergedRowValuesMutable);
        ArgumentNullException.ThrowIfNull(resolverOwnedBindingIndices);

        ValidateDirectScopeAddress(scopeAddress, requestScope?.Address, nameof(requestScope));
        ValidateDirectScopeAddress(scopeAddress, storedScope?.Address, nameof(storedScope));

        if (tableWritePlan.KeyUnificationPlans.Length == 0)
        {
            return;
        }

        var valueAssigned = new bool[mergedRowValuesMutable.Length];
        for (var i = 0; i < mergedRowValuesMutable.Length; i++)
        {
            valueAssigned[i] = mergedRowValuesMutable[i] is not null;
        }

        var candidateScopes = ProfileBindingClassificationCore.BuildCandidateScopeSet(
            requestScope,
            storedScope,
            descendantStates
        );

        // Pre-index descendant scope states by JsonScope so per-member classification does
        // not perform a linear FirstOrDefault scan for each KeyUnificationMemberWritePlan.
        // Multiple states under the same JsonScope are uncommon but possible — preserve the
        // FirstOrDefault semantics by inserting only the first occurrence under each key.
        var descendantStoredByScope = BuildDescendantScopeIndex(
            descendantStates.StoredScopes,
            s => s.Address.JsonScope
        );
        var descendantRequestByScope = BuildDescendantScopeIndex(
            descendantStates.RequestScopes,
            s => s.Address.JsonScope
        );

        foreach (var keyUnificationPlan in tableWritePlan.KeyUnificationPlans)
        {
            ResolveOneCore(
                tableWritePlan,
                keyUnificationPlan,
                currentRowByColumnName,
                writableRequestBody,
                resolvedReferenceLookups,
                member =>
                    ClassifyMemberVisibility(
                        tableWritePlan,
                        member,
                        candidateScopes,
                        requestScope,
                        storedScope,
                        descendantStoredByScope,
                        descendantRequestByScope
                    ),
                ReadOnlySpan<int>.Empty,
                mergedRowValuesMutable,
                valueAssigned,
                resolverOwnedBindingIndices
            );
        }
    }

    /// <summary>
    /// Returns the key-unification members of the separate table that the profile hides,
    /// classified exactly as the separate-table resolver classifies them.
    /// </summary>
    internal static ImmutableArray<KeyUnificationMemberWritePlan> FindHiddenSeparateTableMembers(
        TableWritePlan tableWritePlan,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        ProfileSeparateScopeDescendantStates descendantStates
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);

        if (tableWritePlan.KeyUnificationPlans.Length == 0)
        {
            return [];
        }

        var candidateScopes = ProfileBindingClassificationCore.BuildCandidateScopeSet(
            requestScope,
            storedScope,
            descendantStates
        );
        var descendantStoredByScope = BuildDescendantScopeIndex(
            descendantStates.StoredScopes,
            s => s.Address.JsonScope
        );
        var descendantRequestByScope = BuildDescendantScopeIndex(
            descendantStates.RequestScopes,
            s => s.Address.JsonScope
        );

        return
        [
            .. tableWritePlan
                .KeyUnificationPlans.SelectMany(plan => plan.MembersInOrder)
                .Where(member =>
                    ClassifyMemberVisibility(
                        tableWritePlan,
                        member,
                        candidateScopes,
                        requestScope,
                        storedScope,
                        descendantStoredByScope,
                        descendantRequestByScope
                    ) == MemberVisibility.HiddenGoverned
                ),
        ];
    }

    /// <summary>
    /// Returns the key-unification members of the root table that the profile hides,
    /// classified exactly as the root resolver classifies them.
    /// </summary>
    internal static ImmutableArray<KeyUnificationMemberWritePlan> FindHiddenRootTableMembers(
        TableWritePlan tableWritePlan,
        ProfileAppliedWriteRequest profileRequest,
        ProfileAppliedWriteContext? profileAppliedContext
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);
        ArgumentNullException.ThrowIfNull(profileRequest);

        if (tableWritePlan.KeyUnificationPlans.Length == 0)
        {
            return [];
        }

        var candidateScopes = ProfileBindingClassificationCore.BuildCandidateScopeSet(
            profileRequest,
            profileAppliedContext
        );

        return
        [
            .. tableWritePlan
                .KeyUnificationPlans.SelectMany(plan => plan.MembersInOrder)
                .Where(member =>
                    ClassifyMemberVisibility(
                        tableWritePlan,
                        member,
                        profileRequest,
                        profileAppliedContext,
                        candidateScopes
                    ) == MemberVisibility.HiddenGoverned
                ),
        ];
    }

    /// <summary>
    /// Returns the key-unification members of a collection table that a matched row's hidden
    /// member paths hide, classified exactly as <see cref="ResolveForCollectionRow"/> classifies them.
    /// </summary>
    internal static ImmutableArray<KeyUnificationMemberWritePlan> FindHiddenCollectionRowMembers(
        TableWritePlan tableWritePlan,
        ImmutableArray<string> hiddenMemberPaths
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);

        return
        [
            .. tableWritePlan
                .KeyUnificationPlans.SelectMany(plan => plan.MembersInOrder)
                .Where(member =>
                    ClassifyMemberVisibilityFromHiddenSet(tableWritePlan, member, hiddenMemberPaths)
                    == MemberVisibility.HiddenGoverned
                ),
        ];
    }

    /// <summary>
    /// Returns whether <paramref name="member"/> is present in the stored row, by the rule the
    /// resolver applies to a hidden member: a non-null presence column, or a non-null member
    /// value when the member has no presence column. Throws, as the resolver does, when the
    /// column is missing from the current-row projection.
    /// </summary>
    internal static bool IsStoredMemberPresent(
        KeyUnificationMemberWritePlan member,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName
    )
    {
        var column = member.PresenceColumn ?? member.MemberPathColumn;
        if (!currentRowByColumnName.TryGetValue(column, out var storedValue))
        {
            throw new InvalidOperationException(
                $"Key-unification member '{member.MemberPathColumn.Value}' requires stored column "
                    + $"'{column.Value}' in the current-state row projection, but it was not present."
            );
        }
        return storedValue is not null;
    }

    private static Dictionary<string, T> BuildDescendantScopeIndex<T>(
        ImmutableArray<T> states,
        Func<T, string> jsonScopeSelector
    )
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        if (states.IsDefaultOrEmpty)
        {
            return result;
        }
        foreach (var state in states)
        {
            // TryAdd preserves the FirstOrDefault semantics of the previous per-call scan.
            result.TryAdd(jsonScopeSelector(state), state);
        }
        return result;
    }

    /// <summary>
    /// Resolves a single <see cref="KeyUnificationWritePlan"/> using explicit hidden-member
    /// paths sourced from a matched top-level collection row. Parallels the scope-state-derived
    /// path in <see cref="ResolveKeyUnification"/> but routes member visibility through
    /// <paramref name="context"/> instead of building candidate scopes from profile scope states.
    /// </summary>
    internal static void ResolveForCollectionRow(
        TableWritePlan tableWritePlan,
        KeyUnificationWritePlan keyUnificationPlan,
        ProfileCollectionRowKeyUnificationContext context,
        FlattenedWriteValue[] mergedRowValuesMutable,
        bool[] valueAssigned,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    )
    {
        var hiddenMemberPaths = context.HiddenMemberPaths;
        ResolveOneCore(
            tableWritePlan,
            keyUnificationPlan,
            context.CurrentRowByColumnName,
            context.RequestItemNode,
            context.ResolvedReferenceLookups,
            member => ClassifyMemberVisibilityFromHiddenSet(tableWritePlan, member, hiddenMemberPaths),
            context.OrdinalPath.IsDefault ? ReadOnlySpan<int>.Empty : context.OrdinalPath.AsSpan(),
            mergedRowValuesMutable,
            valueAssigned,
            resolverOwnedBindingIndices
        );
    }

    private static void ResolveOne(
        TableWritePlan tableWritePlan,
        KeyUnificationWritePlan keyUnificationPlan,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName,
        JsonNode writableRequestBody,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ProfileAppliedWriteRequest profileRequest,
        ProfileAppliedWriteContext? profileAppliedContext,
        ImmutableArray<string> candidateScopes,
        FlattenedWriteValue[] mergedRowValuesMutable,
        bool[] valueAssigned,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    )
    {
        ResolveOneCore(
            tableWritePlan,
            keyUnificationPlan,
            currentRowByColumnName,
            writableRequestBody,
            resolvedReferenceLookups,
            member =>
                ClassifyMemberVisibility(
                    tableWritePlan,
                    member,
                    profileRequest,
                    profileAppliedContext,
                    candidateScopes
                ),
            ReadOnlySpan<int>.Empty,
            mergedRowValuesMutable,
            valueAssigned,
            resolverOwnedBindingIndices
        );
    }

    private static void ResolveOneCore(
        TableWritePlan tableWritePlan,
        KeyUnificationWritePlan keyUnificationPlan,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName,
        JsonNode writableRequestBody,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        Func<KeyUnificationMemberWritePlan, MemberVisibility> classifyVisibility,
        ReadOnlySpan<int> ordinalPath,
        FlattenedWriteValue[] mergedRowValuesMutable,
        bool[] valueAssigned,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    )
    {
        object? canonicalValue = null;
        KeyUnificationMemberWritePlan? firstPresentMember = null;
        var hasDeferredMissingReferenceMember = false;

        foreach (var member in keyUnificationPlan.MembersInOrder)
        {
            var visibility = classifyVisibility(member);
            var evaluation = EvaluateMember(
                tableWritePlan,
                member,
                visibility,
                currentRowByColumnName,
                writableRequestBody,
                resolvedReferenceLookups,
                ordinalPath
            );
            hasDeferredMissingReferenceMember |= evaluation.IsAbsentBecauseDeferredMissingReference;

            if (member.PresenceIsSynthetic && member.PresenceBindingIndex is int presenceBindingIndex)
            {
                if (!resolverOwnedBindingIndices.Contains(presenceBindingIndex))
                {
                    throw new InvalidOperationException(
                        $"Resolver cannot write synthetic presence binding index {presenceBindingIndex} on table "
                            + $"'{ProfileBindingClassificationCore.FormatTable(tableWritePlan)}' because the classifier did not mark it resolver-owned."
                    );
                }

                mergedRowValuesMutable[presenceBindingIndex] = new FlattenedWriteValue.Literal(
                    evaluation.IsPresent ? true : null
                );
                valueAssigned[presenceBindingIndex] = true;
            }

            if (!evaluation.IsPresent)
            {
                continue;
            }

            if (firstPresentMember is null)
            {
                canonicalValue = evaluation.Value;
                firstPresentMember = member;
                continue;
            }

            if (!Equals(canonicalValue, evaluation.Value))
            {
                throw RelationalWriteFlattener.CreateRequestShapeValidationException(
                    RelationalJsonPathSupport.CombineRestrictedCanonical(
                        tableWritePlan.TableModel.JsonScope,
                        member.RelativePath
                    ),
                    $"Key-unification conflict for canonical column '{keyUnificationPlan.CanonicalColumn.Value}' "
                        + $"on table '{ProfileBindingClassificationCore.FormatTable(tableWritePlan)}': member '{firstPresentMember.MemberPathColumn.Value}' "
                        + $"resolved to {FormatLiteral(canonicalValue)} but member '{member.MemberPathColumn.Value}' "
                        + $"resolved to {FormatLiteral(evaluation.Value)}."
                );
            }
        }

        if (!resolverOwnedBindingIndices.Contains(keyUnificationPlan.CanonicalBindingIndex))
        {
            throw new InvalidOperationException(
                $"Resolver cannot write canonical binding index {keyUnificationPlan.CanonicalBindingIndex} on table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tableWritePlan)}' because the classifier did not mark it resolver-owned."
            );
        }

        mergedRowValuesMutable[keyUnificationPlan.CanonicalBindingIndex] = new FlattenedWriteValue.Literal(
            canonicalValue
        );
        valueAssigned[keyUnificationPlan.CanonicalBindingIndex] = true;

        // Matches the no-profile flattener: a canonical that no member supplied, null only because a
        // member's submitted reference was deferred as missing, may stay null long enough for proposed
        // authorization. That write never reaches DML. A resolved or hidden member still supplies the value.
        ProfileKeyUnificationGuardrails.Validate(
            tableWritePlan,
            keyUnificationPlan,
            canonicalValue,
            mergedRowValuesMutable,
            valueAssigned,
            allowNullCanonicalForDeferredMissingReference: canonicalValue is null
                && firstPresentMember is null
                && hasDeferredMissingReferenceMember
        );
    }

    private static MemberVisibility ClassifyMemberVisibility(
        TableWritePlan tableWritePlan,
        KeyUnificationMemberWritePlan member,
        ProfileAppliedWriteRequest profileRequest,
        ProfileAppliedWriteContext? profileAppliedContext,
        ImmutableArray<string> candidateScopes
    ) =>
        ClassifyMemberVisibilityCore(
            tableWritePlan,
            member,
            candidateScopes,
            containingScope =>
                profileAppliedContext is not null
                    ? ProfileMemberGovernanceRules.LookupStoredScope(profileAppliedContext, containingScope)
                    : null,
            containingScope =>
                ProfileMemberGovernanceRules.LookupRequestScope(profileRequest, containingScope)
        );

    private static MemberVisibility ClassifyMemberVisibility(
        TableWritePlan tableWritePlan,
        KeyUnificationMemberWritePlan member,
        ImmutableArray<string> candidateScopes,
        RequestScopeState? directRequestScope,
        StoredScopeState? directStoredScope,
        IReadOnlyDictionary<string, StoredScopeState> descendantStoredByScope,
        IReadOnlyDictionary<string, RequestScopeState> descendantRequestByScope
    ) =>
        ClassifyMemberVisibilityCore(
            tableWritePlan,
            member,
            candidateScopes,
            containingScope =>
            {
                if (
                    directStoredScope is not null
                    && string.Equals(
                        directStoredScope.Address.JsonScope,
                        containingScope,
                        StringComparison.Ordinal
                    )
                )
                {
                    return directStoredScope;
                }
                return descendantStoredByScope.TryGetValue(containingScope, out var stored) ? stored : null;
            },
            containingScope =>
            {
                if (
                    directRequestScope is not null
                    && string.Equals(
                        directRequestScope.Address.JsonScope,
                        containingScope,
                        StringComparison.Ordinal
                    )
                )
                {
                    return directRequestScope;
                }
                return descendantRequestByScope.TryGetValue(containingScope, out var requestState)
                    ? requestState
                    : null;
            }
        );

    private static MemberVisibility ClassifyMemberVisibilityCore(
        TableWritePlan tableWritePlan,
        KeyUnificationMemberWritePlan member,
        ImmutableArray<string> candidateScopes,
        Func<string, StoredScopeState?> lookupStoredScope,
        Func<string, RequestScopeState?> lookupRequestScope
    )
    {
        // Member relative paths are scope-relative per the write-plan contract; candidate
        // scopes are absolute addresses. Lift to absolute before matching so a k-u member on
        // a non-root table cannot mis-resolve to the root scope and silently acquire
        // another table's governance (see ProfileBindingClassificationCore.ToAbsoluteBindingPath).
        var memberPath = ProfileBindingClassificationCore.ToAbsoluteBindingPath(
            tableWritePlan.TableModel.JsonScope.Canonical,
            member.RelativePath.Canonical
        );
        var containingScope = ProfileScopePathHelpers.TryMatchLongestScope(memberPath, candidateScopes);

        if (containingScope is null)
        {
            // No profile governance touches this member; treat as fully visible.
            return MemberVisibility.VisiblePresent;
        }

        var storedScope = lookupStoredScope(containingScope);
        var matchKind = ProfileMemberGovernanceRules.MatchKindFor(member);
        var strippedMemberPath = ProfileScopePathHelpers.StripScopePrefix(memberPath, containingScope);
        var governingPath = member switch
        {
            KeyUnificationMemberWritePlan.ReferenceDerivedMember refDerived =>
                ProfileScopePathHelpers.StripScopePrefix(
                    refDerived.ReferenceSource.ReferenceObjectPath.Canonical,
                    containingScope
                ),
            _ => strippedMemberPath,
        };

        if (storedScope is not null)
        {
            if (storedScope.Visibility == ProfileVisibilityKind.Hidden)
            {
                return MemberVisibility.HiddenGoverned;
            }
            if (
                ProfileMemberGovernanceRules.IsHiddenGoverned(
                    governingPath,
                    storedScope.HiddenMemberPaths,
                    matchKind
                )
            )
            {
                return MemberVisibility.HiddenGoverned;
            }
        }

        var requestScope = lookupRequestScope(containingScope);
        if (requestScope is not null && requestScope.Visibility == ProfileVisibilityKind.VisibleAbsent)
        {
            return MemberVisibility.VisibleAbsent;
        }

        return MemberVisibility.VisiblePresent;
    }

    /// <summary>
    /// Row-level visibility classifier: uses an explicit
    /// <paramref name="hiddenMemberPaths"/> array (from
    /// <see cref="ProfileCollectionRowKeyUnificationContext.HiddenMemberPaths"/>) instead of
    /// the scope-state machinery. Delegates hidden-path matching to
    /// <see cref="ProfileMemberGovernanceRules.IsHiddenGoverned"/> with
    /// <see cref="ProfileMemberGovernanceRules.MatchKindFor(KeyUnificationMemberWritePlan)"/>
    /// so that <see cref="KeyUnificationMemberWritePlan.ReferenceDerivedMember"/> gets
    /// <see cref="ProfileMemberGovernanceRules.HiddenPathMatchKind.ReferenceRooted"/>
    /// semantics — hiding any descendant of a reference root (e.g.
    /// <c>schoolReference.schoolId</c>) preserves the entire reference-derived storage
    /// family, matching the scope-state path in <see cref="ClassifyMemberVisibility"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ProfileCollectionRowKeyUnificationContext.HiddenMemberPaths"/> is in the bare
    /// scope-relative form (e.g. <c>"memberA"</c>), which mirrors the
    /// <c>CanonicalScopeRelativeMemberPaths</c> convention used by
    /// <c>VisibleStoredCollectionRow.HiddenMemberPaths</c>. The absolute binding path and the
    /// absolute reference-object path must therefore be stripped via <see cref="ProfileScopePathHelpers.StripScopePrefix"/>
    /// before the lookup — exactly as the scope-state path in
    /// <see cref="ClassifyMemberVisibility"/> does.
    /// </para>
    /// <para>
    /// For the root scope (<c>"$"</c>), <c>ProfileScopePathHelpers.StripScopePrefix("$.memberA", "$") = "memberA"</c>,
    /// and for a collection scope (<c>"$.classPeriods[*]"</c>),
    /// <c>ProfileScopePathHelpers.StripScopePrefix("$.classPeriods[*].memberA", "$.classPeriods[*]") = "memberA"</c>.
    /// Both produce the bare form that matches entries in the hidden set.
    /// </para>
    /// <para>
    /// <b>Strip-scope asymmetry:</b> <paramref name="hiddenMemberPaths"/> is assumed to contain
    /// member paths relative to <c>tableWritePlan.TableModel.JsonScope</c> — the table's own
    /// scope, not a nested sub-scope. The scope-state path
    /// (<see cref="ClassifyMemberVisibility"/>) reduces paths against the longest-match
    /// candidate scope, which may be nested; the row-level path here assumes the caller has
    /// already normalized hidden paths to the table's JsonScope. Callers populate
    /// <c>HiddenMemberPaths</c> from
    /// <see cref="ProfileCollectionRowKeyUnificationContext.HiddenMemberPaths"/>, which Core
    /// emits at the table's JsonScope and the walker extends, at the same scope, with the kept
    /// members of an object the item omits. Nested-scope hidden paths require an explicit
    /// strip-scope parameter before they can be accepted here.
    /// </para>
    /// </remarks>
    private static MemberVisibility ClassifyMemberVisibilityFromHiddenSet(
        TableWritePlan tableWritePlan,
        KeyUnificationMemberWritePlan member,
        ImmutableArray<string> hiddenMemberPaths
    )
    {
        if (hiddenMemberPaths.IsDefaultOrEmpty)
        {
            return MemberVisibility.VisiblePresent;
        }

        var scope = tableWritePlan.TableModel.JsonScope.Canonical;
        var memberPath = ProfileBindingClassificationCore.ToAbsoluteBindingPath(
            scope,
            member.RelativePath.Canonical
        );
        var strippedMemberPath = ProfileScopePathHelpers.StripScopePrefix(memberPath, scope);

        var governingPath = member switch
        {
            KeyUnificationMemberWritePlan.ReferenceDerivedMember refDerived =>
                ProfileScopePathHelpers.StripScopePrefix(
                    refDerived.ReferenceSource.ReferenceObjectPath.Canonical,
                    scope
                ),
            _ => strippedMemberPath,
        };

        return ProfileMemberGovernanceRules.IsHiddenGoverned(
            governingPath,
            hiddenMemberPaths,
            ProfileMemberGovernanceRules.MatchKindFor(member)
        )
            ? MemberVisibility.HiddenGoverned
            : MemberVisibility.VisiblePresent;
    }

    private static KeyUnificationMemberEvaluation EvaluateMember(
        TableWritePlan tableWritePlan,
        KeyUnificationMemberWritePlan member,
        MemberVisibility visibility,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName,
        JsonNode writableRequestBody,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ReadOnlySpan<int> ordinalPath
    ) =>
        visibility switch
        {
            MemberVisibility.VisibleAbsent => KeyUnificationMemberEvaluation.Absent,
            MemberVisibility.HiddenGoverned => EvaluateHiddenMember(
                tableWritePlan,
                member,
                currentRowByColumnName
            ),
            MemberVisibility.VisiblePresent => FlattenerMemberEvaluation.EvaluateKeyUnificationMember(
                tableWritePlan,
                member,
                writableRequestBody,
                resolvedReferenceLookups,
                ordinalPath
            ),
            _ => throw new InvalidOperationException(
                $"Unhandled member visibility '{visibility}' on table '{ProfileBindingClassificationCore.FormatTable(tableWritePlan)}'."
            ),
        };

    private static KeyUnificationMemberEvaluation EvaluateHiddenMember(
        TableWritePlan tableWritePlan,
        KeyUnificationMemberWritePlan member,
        IReadOnlyDictionary<DbColumnName, object?> currentRowByColumnName
    )
    {
        if (!currentRowByColumnName.TryGetValue(member.MemberPathColumn, out var storedValue))
        {
            throw new InvalidOperationException(
                $"Hidden key-unification member '{member.MemberPathColumn.Value}' on table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tableWritePlan)}' requires stored column "
                    + $"'{member.MemberPathColumn.Value}' in the current-state row projection, "
                    + "but it was not present."
            );
        }

        bool isPresent;
        if (member.PresenceColumn is { } presenceColumn)
        {
            if (!currentRowByColumnName.TryGetValue(presenceColumn, out var presenceValue))
            {
                throw new InvalidOperationException(
                    $"Hidden key-unification member '{member.MemberPathColumn.Value}' on table "
                        + $"'{ProfileBindingClassificationCore.FormatTable(tableWritePlan)}' requires presence column "
                        + $"'{presenceColumn.Value}' in the current-state row projection, "
                        + "but it was not present."
                );
            }

            // Presence is non-nullness of the stored presence column; presence columns are
            // synthetic nullable bit/bool, never interpreted as boolean truthiness.
            isPresent = presenceValue is not null;
        }
        else
        {
            isPresent = storedValue is not null;
        }

        return isPresent
            ? KeyUnificationMemberEvaluation.Present(storedValue!)
            : KeyUnificationMemberEvaluation.Absent;
    }

    private static string FormatLiteral(object? value) =>
        value switch
        {
            null => "null",
            string stringValue => $"'{stringValue}'",
            bool boolValue => boolValue ? "true" : "false",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? value.ToString() ?? "<unknown>",
        };

    private static void ValidateDirectScopeAddress(
        ScopeInstanceAddress scopeAddress,
        ScopeInstanceAddress? stateAddress,
        string parameterName
    )
    {
        if (
            stateAddress is not null
            && !ScopeInstanceAddressComparer.ScopeInstanceAddressEquals(scopeAddress, stateAddress)
        )
        {
            throw new ArgumentException(
                $"The supplied {parameterName} address does not match the separate scope instance "
                    + $"address '{scopeAddress.JsonScope}'.",
                parameterName
            );
        }
    }

    private enum MemberVisibility
    {
        VisiblePresent,
        HiddenGoverned,
        VisibleAbsent,
    }
}
