// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Result of creatability analysis for the full request.
/// </summary>
/// <param name="RootResourceCreatable">
/// Whether the root resource is creatable (only meaningful when isCreate=true).
/// </param>
/// <param name="EnrichedScopeStates">
/// Scope states with Creatable flags populated by the analyzer.
/// </param>
/// <param name="EnrichedCollectionItems">
/// Collection items with Creatable flags populated by the analyzer.
/// </param>
/// <param name="Failures">
/// Category-4 creatability violation failures for non-creatable new-visible-create attempts.
/// </param>
public sealed record CreatabilityResult(
    bool RootResourceCreatable,
    ImmutableArray<RequestScopeState> EnrichedScopeStates,
    ImmutableArray<VisibleRequestCollectionItem> EnrichedCollectionItems,
    ImmutableArray<CreatabilityViolationFailure> Failures
);

/// <summary>
/// Implements the full top-down creatability decision model from profiles.md.
/// Enriches C3 outputs with Creatable flags and emits category-4 failures
/// for non-creatable new-visible-create attempts.
/// </summary>
public sealed class CreatabilityAnalyzer(
    IReadOnlyList<CompiledScopeDescriptor> scopeCatalog,
    ProfileVisibilityClassifier classifier,
    string profileName,
    string resourceName,
    string method,
    string operation,
    IReadOnlyList<string>? resourceIdentityJsonPaths = null
)
{
    private readonly IReadOnlyDictionary<string, CompiledScopeDescriptor> _scopesByJsonScope =
        scopeCatalog.ToDictionary(s => s.JsonScope);

    // Top-level root members that carry resource identity. These are implicitly
    // visible for creatability even when the writable profile hides them, because the shaper
    // preserves identity members/references. Resource identity paths are root-anchored
    // (e.g. "$.schoolReference.schoolId"), so the exemption applies only to the root scope.
    private readonly IReadOnlySet<string> _rootImplicitlyVisibleIdentityMembers = ComputeRootIdentityMembers(
        resourceIdentityJsonPaths
    );

    private static IReadOnlySet<string> ComputeRootIdentityMembers(
        IReadOnlyList<string>? resourceIdentityJsonPaths
    )
    {
        if (resourceIdentityJsonPaths is null || resourceIdentityJsonPaths.Count == 0)
        {
            return new HashSet<string>();
        }

        HashSet<string> members = [];
        foreach (string identityPath in resourceIdentityJsonPaths)
        {
            string relative = identityPath.StartsWith("$.", StringComparison.Ordinal)
                ? identityPath[2..]
                : identityPath;
            members.Add(MemberPathVisibility.ExtractTopLevelMember(relative));
        }
        return members;
    }

    /// <summary>
    /// Builds the set of members treated as implicitly visible for creatability at the given
    /// scope: members included via a collection/object/extension rule (which the scalar member
    /// filter does not know about), plus the root resource identity members for the root scope.
    /// </summary>
    private IReadOnlySet<string> BuildImplicitlyVisibleMembers(string jsonScope)
    {
        IReadOnlySet<string> childMembers = classifier.GetExplicitChildMemberNames(jsonScope);

        if (jsonScope != "$" || _rootImplicitlyVisibleIdentityMembers.Count == 0)
        {
            return childMembers;
        }

        var merged = new HashSet<string>(childMembers);
        merged.UnionWith(_rootImplicitlyVisibleIdentityMembers);
        return merged;
    }

    /// <summary>
    /// Analyzes creatability for all scope states and collection items, enriching
    /// them with Creatable flags and emitting category-4 failures as needed.
    /// </summary>
    public CreatabilityResult Analyze(
        ImmutableArray<RequestScopeState> requestScopeStates,
        ImmutableArray<VisibleRequestCollectionItem> visibleItems,
        IStoredSideExistenceLookup existenceLookup,
        bool isCreate,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope
    )
    {
        // Build lookup of scope states by JsonScope for quick access.
        // Multiple states can exist for the same JsonScope (e.g. scopes inside collections
        // with different ancestor contexts), so use a list.
        var scopeStatesByJsonScope = new Dictionary<string, List<int>>();
        for (int i = 0; i < requestScopeStates.Length; i++)
        {
            string jsonScope = requestScopeStates[i].Address.JsonScope;
            if (!scopeStatesByJsonScope.TryGetValue(jsonScope, out var indices))
            {
                indices = [];
                scopeStatesByJsonScope[jsonScope] = indices;
            }
            indices.Add(i);
        }

        // Build address-keyed index for O(1) parent-gate and demotion lookups.
        // This replaces loop-and-filter over scopeStatesByJsonScope with direct
        // per-instance resolution using structural equality on ScopeInstanceAddress.
        var scopeStateByAddress = new Dictionary<ScopeInstanceAddress, int>(
            ScopeInstanceAddressComparer.Instance
        );
        for (int i = 0; i < requestScopeStates.Length; i++)
        {
            scopeStateByAddress[requestScopeStates[i].Address] = i;
        }

        // Build mutable arrays for enrichment
        var enrichedScopes = requestScopeStates.ToArray();
        var enrichedItems = visibleItems.ToArray();
        List<CreatabilityViolationFailure> failures = [];

        // Track creatability by scope state index (for parent gating)
        var scopeCreatable = new bool[enrichedScopes.Length];
        var itemCreatable = new bool[enrichedItems.Length];

        // Track whether each scope is attempting a new create (vs update/preserve).
        // Needed for parent gating: a parent that is VisiblePresent but NOT attempting
        // a new create is an existing scope that satisfies the gate. A parent that IS
        // attempting a new create satisfies the gate only if it is creatable.
        var scopeIsNewCreate = new bool[enrichedScopes.Length];

        // Track whether each collection item is attempting a new create (Part B).
        var itemIsNewCreate = new bool[enrichedItems.Length];

        // Build a parallel lookup for collection items keyed by the address a child
        // scope would construct for its collection parent (Part A). This allows
        // non-collection scopes nested under collection items to resolve their parent gate.
        var collectionItemByParentKey = new Dictionary<ScopeInstanceAddress, int>(
            ScopeInstanceAddressComparer.Instance
        );
        for (int i = 0; i < enrichedItems.Length; i++)
        {
            var item = enrichedItems[i];
            var parentKey = new ScopeInstanceAddress(
                item.Address.JsonScope,
                item.Address.ParentAddress.AncestorCollectionInstances.Add(
                    new AncestorCollectionInstance(
                        item.Address.JsonScope,
                        item.Address.SemanticIdentityInOrder
                    )
                )
            );
            collectionItemByParentKey[parentKey] = i;
        }

        // Build parent-child tree from scope catalog for top-down traversal
        var childrenByParent = new Dictionary<string, List<string>>();
        string? rootJsonScope = null;
        foreach (var scope in scopeCatalog)
        {
            if (scope.ScopeKind == ScopeKind.Root)
            {
                rootJsonScope = scope.JsonScope;
            }

            if (scope.ImmediateParentJsonScope != null)
            {
                if (!childrenByParent.TryGetValue(scope.ImmediateParentJsonScope, out var children))
                {
                    children = [];
                    childrenByParent[scope.ImmediateParentJsonScope] = children;
                }
                children.Add(scope.JsonScope);
            }
        }

        if (rootJsonScope == null)
        {
            // No root scope found — return unmodified inputs
            return new CreatabilityResult(false, requestScopeStates, visibleItems, []);
        }

        // Step 1-3 for root scope
        bool rootCreatable = false;
        if (scopeStatesByJsonScope.TryGetValue(rootJsonScope, out var rootIndices))
        {
            foreach (int rootIdx in rootIndices)
            {
                bool isCreatingNewInstance = isCreate;
                scopeIsNewCreate[rootIdx] = isCreatingNewInstance;
                bool creatable = EvaluateCreatability(
                    rootJsonScope,
                    isCreatingNewInstance,
                    parentIsCreatable: true, // root has no parent gate
                    effectiveSchemaRequiredMembersByScope,
                    failures
                );
                scopeCreatable[rootIdx] = creatable;
                if (isCreate)
                {
                    rootCreatable = creatable;
                }
            }
        }

        // Top-down depth-first traversal of non-root scopes
        ProcessChildScopes(
            rootJsonScope,
            childrenByParent,
            scopeStatesByJsonScope,
            scopeStateByAddress,
            enrichedScopes,
            scopeCreatable,
            scopeIsNewCreate,
            enrichedItems,
            itemCreatable,
            itemIsNewCreate,
            collectionItemByParentKey,
            existenceLookup,
            effectiveSchemaRequiredMembersByScope,
            failures
        );

        // Bottom-up co-creation propagation: if creating a scope requires co-creating
        // a newly visible descendant, and that descendant is non-creatable, the parent
        // is also non-creatable. Iterate in reverse depth order (leaves first).
        for (int i = enrichedScopes.Length - 1; i >= 0; i--)
        {
            if (!scopeIsNewCreate[i] || !scopeCreatable[i])
            {
                continue;
            }

            string parentJsonScope = enrichedScopes[i].Address.JsonScope;

            // Check child scopes of this scope
            if (!childrenByParent.TryGetValue(parentJsonScope, out var childJsonScopes))
            {
                continue;
            }

            foreach (string childJsonScope in childJsonScopes)
            {
                if (!_scopesByJsonScope.TryGetValue(childJsonScope, out var childDesc))
                {
                    continue;
                }

                if (childDesc.ScopeKind == ScopeKind.Collection)
                {
                    // Part E: Check collection-item children for non-creatable new creates.
                    // Iterate enrichedItems for matching items whose ancestor context matches
                    // the parent scope's ancestor context.
                    bool demotedByCollection = false;
                    for (int j = 0; j < enrichedItems.Length; j++)
                    {
                        if (enrichedItems[j].Address.JsonScope != childJsonScope)
                        {
                            continue;
                        }

                        // Match: item's ParentAddress.AncestorCollectionInstances must equal
                        // the parent scope's AncestorCollectionInstances
                        if (
                            !AncestorCollectionInstancesEqual(
                                enrichedItems[j].Address.ParentAddress.AncestorCollectionInstances,
                                enrichedScopes[i].Address.AncestorCollectionInstances
                            )
                        )
                        {
                            continue;
                        }

                        if (itemIsNewCreate[j] && !itemCreatable[j])
                        {
                            // Demote parent to non-creatable
                            scopeCreatable[i] = false;
                            demotedByCollection = true;

                            if (parentJsonScope != rootJsonScope)
                            {
                                List<ProfileFailureDiagnostic.CreatabilityDependency> dependencies =
                                [
                                    new(
                                        ProfileCreatabilityDependencyKind.RequiredVisibleDescendant,
                                        DetermineTargetKind(childDesc),
                                        childJsonScope,
                                        childDesc.ScopeKind,
                                        false,
                                        false
                                    ),
                                ];

                                failures.Add(
                                    ProfileFailures.VisibleScopeOrItemInsertRejectedWhenNonCreatable(
                                        profileName: profileName,
                                        resourceName: resourceName,
                                        method: method,
                                        operation: operation,
                                        targetKind: DetermineScopeTargetKind(parentJsonScope),
                                        affectedAddress: enrichedScopes[i].Address,
                                        hiddenCreationRequiredMemberPaths: [],
                                        dependencies: dependencies
                                    )
                                );
                            }

                            break;
                        }
                    }

                    if (demotedByCollection)
                    {
                        break;
                    }

                    continue;
                }

                // Non-collection child scope
                // Construct the candidate child address using the parent's ancestor context
                var candidateChildAddress = new ScopeInstanceAddress(
                    childJsonScope,
                    enrichedScopes[i].Address.AncestorCollectionInstances
                );

                if (!scopeStateByAddress.TryGetValue(candidateChildAddress, out int childIdx))
                {
                    continue;
                }

                if (scopeIsNewCreate[childIdx] && !scopeCreatable[childIdx])
                {
                    // Demote parent to non-creatable
                    scopeCreatable[i] = false;

                    // Root scope demotion is expressed through the RootResourceCreatable flag,
                    // so only non-root scopes emit a category-4 scope-level failure.
                    if (parentJsonScope != rootJsonScope)
                    {
                        var childDescriptor = _scopesByJsonScope.TryGetValue(childJsonScope, out var cd)
                            ? cd
                            : null;
                        List<ProfileFailureDiagnostic.CreatabilityDependency> dependencies =
                        [
                            new(
                                ProfileCreatabilityDependencyKind.RequiredVisibleDescendant,
                                DetermineTargetKind(childDescriptor),
                                childJsonScope,
                                childDescriptor?.ScopeKind ?? ScopeKind.NonCollection,
                                false,
                                false
                            ),
                        ];

                        failures.Add(
                            ProfileFailures.VisibleScopeOrItemInsertRejectedWhenNonCreatable(
                                profileName: profileName,
                                resourceName: resourceName,
                                method: method,
                                operation: operation,
                                targetKind: DetermineScopeTargetKind(parentJsonScope),
                                affectedAddress: enrichedScopes[i].Address,
                                hiddenCreationRequiredMemberPaths: [],
                                dependencies: dependencies
                            )
                        );
                    }

                    break;
                }

                if (!scopeCreatable[i])
                {
                    break;
                }
            }
        }

        // Part D: Bottom-up — collection items demoted by non-collection scope descendants.
        // Iterate enrichedItems in reverse. For each new-creatable item, check if any
        // non-collection child scope is non-creatable.
        for (int i = enrichedItems.Length - 1; i >= 0; i--)
        {
            if (!itemIsNewCreate[i] || !itemCreatable[i])
            {
                continue;
            }

            string collectionJsonScope = enrichedItems[i].Address.JsonScope;

            if (!childrenByParent.TryGetValue(collectionJsonScope, out var childJsonScopes))
            {
                continue;
            }

            foreach (string childJsonScope in childJsonScopes)
            {
                if (!_scopesByJsonScope.TryGetValue(childJsonScope, out var childDesc))
                {
                    continue;
                }

                if (childDesc.ScopeKind == ScopeKind.Collection)
                {
                    // Check child collection items for non-creatability
                    var parentExtendedAncestors = enrichedItems[i]
                        .Address.ParentAddress.AncestorCollectionInstances.Add(
                            new AncestorCollectionInstance(
                                collectionJsonScope,
                                enrichedItems[i].Address.SemanticIdentityInOrder
                            )
                        );

                    for (int j = 0; j < enrichedItems.Length; j++)
                    {
                        if (enrichedItems[j].Address.JsonScope != childJsonScope)
                        {
                            continue;
                        }

                        if (
                            !AncestorCollectionInstancesEqual(
                                enrichedItems[j].Address.ParentAddress.AncestorCollectionInstances,
                                parentExtendedAncestors
                            )
                        )
                        {
                            continue;
                        }

                        if (itemIsNewCreate[j] && !itemCreatable[j])
                        {
                            itemCreatable[i] = false;

                            // Emit failure with RequiredVisibleDescendant dependency
                            var childDescriptor = _scopesByJsonScope.TryGetValue(childJsonScope, out var cd2)
                                ? cd2
                                : null;
                            List<ProfileFailureDiagnostic.CreatabilityDependency> deps =
                            [
                                new(
                                    ProfileCreatabilityDependencyKind.RequiredVisibleDescendant,
                                    DetermineTargetKind(childDescriptor),
                                    childJsonScope,
                                    childDescriptor?.ScopeKind ?? ScopeKind.Collection,
                                    false,
                                    false
                                ),
                            ];

                            failures.Add(
                                ProfileFailures.VisibleScopeOrItemInsertRejectedWhenNonCreatable(
                                    profileName: profileName,
                                    resourceName: resourceName,
                                    method: method,
                                    operation: operation,
                                    targetKind: DetermineCollectionItemTargetKind(collectionJsonScope),
                                    affectedAddress: enrichedItems[i].Address,
                                    hiddenCreationRequiredMemberPaths: [],
                                    dependencies: deps
                                )
                            );

                            break;
                        }
                    }

                    if (!itemCreatable[i])
                    {
                        break;
                    }

                    continue;
                }

                // Non-collection child scope: construct the child address using the item's
                // ancestor chain
                var candidateChildAddress = new ScopeInstanceAddress(
                    childJsonScope,
                    enrichedItems[i]
                        .Address.ParentAddress.AncestorCollectionInstances.Add(
                            new AncestorCollectionInstance(
                                collectionJsonScope,
                                enrichedItems[i].Address.SemanticIdentityInOrder
                            )
                        )
                );

                if (!scopeStateByAddress.TryGetValue(candidateChildAddress, out int childIdx))
                {
                    continue;
                }

                if (scopeIsNewCreate[childIdx] && !scopeCreatable[childIdx])
                {
                    // Demote collection item to non-creatable
                    itemCreatable[i] = false;

                    var childDescriptor = _scopesByJsonScope.TryGetValue(childJsonScope, out var cd)
                        ? cd
                        : null;
                    List<ProfileFailureDiagnostic.CreatabilityDependency> dependencies =
                    [
                        new(
                            ProfileCreatabilityDependencyKind.RequiredVisibleDescendant,
                            DetermineTargetKind(childDescriptor),
                            childJsonScope,
                            childDescriptor?.ScopeKind ?? ScopeKind.NonCollection,
                            false,
                            false
                        ),
                    ];

                    failures.Add(
                        ProfileFailures.VisibleScopeOrItemInsertRejectedWhenNonCreatable(
                            profileName: profileName,
                            resourceName: resourceName,
                            method: method,
                            operation: operation,
                            targetKind: DetermineCollectionItemTargetKind(collectionJsonScope),
                            affectedAddress: enrichedItems[i].Address,
                            hiddenCreationRequiredMemberPaths: [],
                            dependencies: dependencies
                        )
                    );

                    break;
                }
            }
        }

        // If bottom-up propagation demoted the root, update rootCreatable
        if (
            isCreate
            && rootCreatable
            && scopeStatesByJsonScope.TryGetValue(rootJsonScope, out var rootIndicesForUpdate)
        )
        {
            foreach (int rootIdx in rootIndicesForUpdate)
            {
                if (!scopeCreatable[rootIdx])
                {
                    rootCreatable = false;
                    break;
                }
            }
        }

        // Apply creatable flags to produce immutable enriched results
        for (int i = 0; i < enrichedScopes.Length; i++)
        {
            if (scopeCreatable[i] != enrichedScopes[i].Creatable)
            {
                enrichedScopes[i] = enrichedScopes[i] with { Creatable = scopeCreatable[i] };
            }
        }
        for (int i = 0; i < enrichedItems.Length; i++)
        {
            if (itemCreatable[i] != enrichedItems[i].Creatable)
            {
                enrichedItems[i] = enrichedItems[i] with { Creatable = itemCreatable[i] };
            }
        }

        return new CreatabilityResult(rootCreatable, [.. enrichedScopes], [.. enrichedItems], [.. failures]);
    }

    /// <summary>
    /// Recursively processes child scopes in top-down order, evaluating creatability
    /// for non-collection scopes and collection items.
    /// </summary>
    private void ProcessChildScopes(
        string parentJsonScope,
        Dictionary<string, List<string>> childrenByParent,
        Dictionary<string, List<int>> scopeStatesByJsonScope,
        Dictionary<ScopeInstanceAddress, int> scopeStateByAddress,
        RequestScopeState[] enrichedScopes,
        bool[] scopeCreatable,
        bool[] scopeIsNewCreate,
        VisibleRequestCollectionItem[] enrichedItems,
        bool[] itemCreatable,
        bool[] itemIsNewCreate,
        Dictionary<ScopeInstanceAddress, int> collectionItemByParentKey,
        IStoredSideExistenceLookup existenceLookup,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope,
        List<CreatabilityViolationFailure> failures
    )
    {
        if (!childrenByParent.TryGetValue(parentJsonScope, out var children))
        {
            return;
        }

        foreach (string childJsonScope in children)
        {
            if (!_scopesByJsonScope.TryGetValue(childJsonScope, out var childDescriptor))
            {
                continue;
            }

            if (childDescriptor.ScopeKind == ScopeKind.Collection)
            {
                // Process collection items for this collection scope
                ProcessCollectionItems(
                    childJsonScope,
                    parentJsonScope,
                    scopeStateByAddress,
                    scopeCreatable,
                    scopeIsNewCreate,
                    enrichedItems,
                    itemCreatable,
                    itemIsNewCreate,
                    collectionItemByParentKey,
                    existenceLookup,
                    effectiveSchemaRequiredMembersByScope,
                    failures
                );

                // Collections can have child scopes (nested non-collections inside collection items)
                ProcessChildScopes(
                    childJsonScope,
                    childrenByParent,
                    scopeStatesByJsonScope,
                    scopeStateByAddress,
                    enrichedScopes,
                    scopeCreatable,
                    scopeIsNewCreate,
                    enrichedItems,
                    itemCreatable,
                    itemIsNewCreate,
                    collectionItemByParentKey,
                    existenceLookup,
                    effectiveSchemaRequiredMembersByScope,
                    failures
                );
            }
            else
            {
                // Non-collection child scope
                ProcessNonCollectionScope(
                    childJsonScope,
                    parentJsonScope,
                    scopeStatesByJsonScope,
                    scopeStateByAddress,
                    enrichedScopes,
                    scopeCreatable,
                    scopeIsNewCreate,
                    itemCreatable,
                    itemIsNewCreate,
                    collectionItemByParentKey,
                    existenceLookup,
                    effectiveSchemaRequiredMembersByScope,
                    failures
                );

                // Recurse into this scope's children
                ProcessChildScopes(
                    childJsonScope,
                    childrenByParent,
                    scopeStatesByJsonScope,
                    scopeStateByAddress,
                    enrichedScopes,
                    scopeCreatable,
                    scopeIsNewCreate,
                    enrichedItems,
                    itemCreatable,
                    itemIsNewCreate,
                    collectionItemByParentKey,
                    existenceLookup,
                    effectiveSchemaRequiredMembersByScope,
                    failures
                );
            }
        }
    }

    /// <summary>
    /// Evaluates creatability for a non-collection child scope, applying parent gating.
    /// </summary>
    private void ProcessNonCollectionScope(
        string jsonScope,
        string parentJsonScope,
        Dictionary<string, List<int>> scopeStatesByJsonScope,
        Dictionary<ScopeInstanceAddress, int> scopeStateByAddress,
        RequestScopeState[] enrichedScopes,
        bool[] scopeCreatable,
        bool[] scopeIsNewCreate,
        bool[] itemCreatable,
        bool[] itemIsNewCreate,
        Dictionary<ScopeInstanceAddress, int> collectionItemByParentKey,
        IStoredSideExistenceLookup existenceLookup,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope,
        List<CreatabilityViolationFailure> failures
    )
    {
        if (!scopeStatesByJsonScope.TryGetValue(jsonScope, out var scopeIndices))
        {
            return;
        }

        foreach (int idx in scopeIndices)
        {
            var scopeState = enrichedScopes[idx];

            // Determine if creating a new visible instance (Step 1)
            bool isCreatingNewInstance =
                scopeState.Visibility == ProfileVisibilityKind.VisiblePresent
                && !existenceLookup.VisibleScopeExistsAt(scopeState.Address);
            scopeIsNewCreate[idx] = isCreatingNewInstance;

            // Determine parent creatability gate using the child's ancestor context.
            // Construct parent address from child's ancestor context (same ancestors, parent scope).
            var parentAddress = new ScopeInstanceAddress(
                parentJsonScope,
                scopeState.Address.AncestorCollectionInstances
            );
            bool parentSatisfiesGate = IsParentGateSatisfied(
                parentAddress,
                scopeStateByAddress,
                scopeCreatable,
                scopeIsNewCreate,
                collectionItemByParentKey,
                itemCreatable,
                itemIsNewCreate
            );

            if (!isCreatingNewInstance)
            {
                // Step 2: Not creating → Creatable = false, no failure
                scopeCreatable[idx] = false;
            }
            else
            {
                // Step 3: Creating → check parent gate and required members
                bool creatable = EvaluateCreatabilityWithParentGate(
                    scopeState,
                    jsonScope,
                    parentSatisfiesGate,
                    parentJsonScope,
                    effectiveSchemaRequiredMembersByScope,
                    failures
                );
                scopeCreatable[idx] = creatable;
            }
        }
    }

    /// <summary>
    /// Processes collection items for a collection scope, evaluating creatability
    /// with parent gating from the containing scope.
    /// </summary>
    private void ProcessCollectionItems(
        string collectionJsonScope,
        string parentJsonScope,
        Dictionary<ScopeInstanceAddress, int> scopeStateByAddress,
        bool[] scopeCreatable,
        bool[] scopeIsNewCreate,
        VisibleRequestCollectionItem[] enrichedItems,
        bool[] itemCreatable,
        bool[] itemIsNewCreate,
        Dictionary<ScopeInstanceAddress, int> collectionItemByParentKey,
        IStoredSideExistenceLookup existenceLookup,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope,
        List<CreatabilityViolationFailure> failures
    )
    {
        for (int i = 0; i < enrichedItems.Length; i++)
        {
            var item = enrichedItems[i];
            if (item.Address.JsonScope != collectionJsonScope)
            {
                continue;
            }

            // Step 1 for collection items: always check existence lookup
            bool isCreatingNewInstance = !existenceLookup.VisibleCollectionRowExistsAt(item.Address);
            itemIsNewCreate[i] = isCreatingNewInstance;

            if (!isCreatingNewInstance)
            {
                // Step 2: Matched visible update → Creatable = false, no failure
                itemCreatable[i] = false;
                continue;
            }

            // Determine parent creatability gate using the item's parent address directly
            bool parentSatisfiesGate = IsParentGateSatisfied(
                item.Address.ParentAddress,
                scopeStateByAddress,
                scopeCreatable,
                scopeIsNewCreate,
                collectionItemByParentKey,
                itemCreatable,
                itemIsNewCreate
            );

            // Step 3: Creating → check parent gate and required members
            ScopeMemberFilter memberFilter = classifier.GetCreatabilityMemberFilter(collectionJsonScope);
            if (
                !effectiveSchemaRequiredMembersByScope.TryGetValue(
                    collectionJsonScope,
                    out var effectiveRequired
                )
            )
            {
                throw new InvalidOperationException(
                    $"Creatability analysis for collection-item scope '{collectionJsonScope}' has no entry in "
                        + $"{nameof(effectiveSchemaRequiredMembersByScope)}. The scope catalog and the schema "
                        + "metadata must agree; missing entries would silently fail open on creatability for "
                        + "hidden required non-identity members in nested/extension-child shapes."
                );
            }

            var crResult = CreationRequiredMemberResolver.Resolve(
                _scopesByJsonScope[collectionJsonScope],
                effectiveRequired,
                memberFilter,
                BuildImplicitlyVisibleMembers(collectionJsonScope)
            );

            bool hasHiddenRequired = !crResult.HiddenByProfile.IsEmpty;
            bool creatable = parentSatisfiesGate && !hasHiddenRequired;

            if (!creatable)
            {
                // Emit category-4 failure
                List<ProfileFailureDiagnostic.CreatabilityDependency> dependencies = [];
                if (!parentSatisfiesGate)
                {
                    var parentDescriptor = _scopesByJsonScope.TryGetValue(parentJsonScope, out var pd)
                        ? pd
                        : null;
                    dependencies.Add(
                        new ProfileFailureDiagnostic.CreatabilityDependency(
                            ProfileCreatabilityDependencyKind.ImmediateVisibleParent,
                            DetermineTargetKind(parentDescriptor),
                            parentJsonScope,
                            parentDescriptor?.ScopeKind ?? ScopeKind.Root,
                            false,
                            false
                        )
                    );
                }

                failures.Add(
                    ProfileFailures.VisibleScopeOrItemInsertRejectedWhenNonCreatable(
                        profileName: profileName,
                        resourceName: resourceName,
                        method: method,
                        operation: operation,
                        targetKind: DetermineCollectionItemTargetKind(collectionJsonScope),
                        affectedAddress: item.Address,
                        hiddenCreationRequiredMemberPaths: crResult.HiddenByProfile,
                        dependencies: dependencies.Count > 0 ? dependencies : null
                    )
                );
            }

            itemCreatable[i] = creatable;
        }
    }

    /// <summary>
    /// Evaluates creatability for a scope state (root or non-root without parent gating).
    /// </summary>
    private bool EvaluateCreatability(
        string jsonScope,
        bool isCreatingNewInstance,
        bool parentIsCreatable,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope,
        List<CreatabilityViolationFailure> failures
    )
    {
        if (!isCreatingNewInstance)
        {
            // Step 2: Not creating → Creatable = false, no failure
            return false;
        }

        // Step 3: Creating → check required members
        ScopeMemberFilter memberFilter = classifier.GetCreatabilityMemberFilter(jsonScope);
        if (!effectiveSchemaRequiredMembersByScope.TryGetValue(jsonScope, out var effectiveRequired))
        {
            throw new InvalidOperationException(
                $"Creatability analysis for scope '{jsonScope}' has no entry in "
                    + $"{nameof(effectiveSchemaRequiredMembersByScope)}. The scope catalog and the schema "
                    + "metadata must agree; missing entries would silently fail open on creatability for "
                    + "hidden required non-identity members in nested/extension-child shapes."
            );
        }

        var crResult = CreationRequiredMemberResolver.Resolve(
            _scopesByJsonScope[jsonScope],
            effectiveRequired,
            memberFilter,
            BuildImplicitlyVisibleMembers(jsonScope)
        );

        bool hasHiddenRequired = !crResult.HiddenByProfile.IsEmpty;
        bool creatable = parentIsCreatable && !hasHiddenRequired;

        if (!creatable && jsonScope == "$")
        {
            failures.Add(
                ProfileFailures.RootCreateRejectedWhenNonCreatable(
                    profileName: profileName,
                    resourceName: resourceName,
                    method: method,
                    operation: operation,
                    hiddenCreationRequiredMemberPaths: crResult.HiddenByProfile
                )
            );
        }

        return creatable;
    }

    /// <summary>
    /// Evaluates creatability for a non-root scope with parent gating applied.
    /// </summary>
    private bool EvaluateCreatabilityWithParentGate(
        RequestScopeState scopeState,
        string jsonScope,
        bool parentCreatable,
        string parentJsonScope,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope,
        List<CreatabilityViolationFailure> failures
    )
    {
        ScopeMemberFilter memberFilter = classifier.GetCreatabilityMemberFilter(jsonScope);
        if (!effectiveSchemaRequiredMembersByScope.TryGetValue(jsonScope, out var effectiveRequired))
        {
            throw new InvalidOperationException(
                $"Creatability analysis for parent-gated scope '{jsonScope}' has no entry in "
                    + $"{nameof(effectiveSchemaRequiredMembersByScope)}. The scope catalog and the schema "
                    + "metadata must agree; missing entries would silently fail open on creatability for "
                    + "hidden required non-identity members in nested/extension-child shapes."
            );
        }

        var crResult = CreationRequiredMemberResolver.Resolve(
            _scopesByJsonScope[jsonScope],
            effectiveRequired,
            memberFilter,
            BuildImplicitlyVisibleMembers(jsonScope)
        );

        bool hasHiddenRequired = !crResult.HiddenByProfile.IsEmpty;
        bool creatable = parentCreatable && !hasHiddenRequired;

        if (!creatable)
        {
            List<ProfileFailureDiagnostic.CreatabilityDependency> dependencies = [];
            if (!parentCreatable)
            {
                var parentDescriptor = _scopesByJsonScope.TryGetValue(parentJsonScope, out var pd)
                    ? pd
                    : null;
                dependencies.Add(
                    new ProfileFailureDiagnostic.CreatabilityDependency(
                        ProfileCreatabilityDependencyKind.ImmediateVisibleParent,
                        DetermineTargetKind(parentDescriptor),
                        parentJsonScope,
                        parentDescriptor?.ScopeKind ?? ScopeKind.Root,
                        false,
                        false
                    )
                );
            }

            failures.Add(
                ProfileFailures.VisibleScopeOrItemInsertRejectedWhenNonCreatable(
                    profileName: profileName,
                    resourceName: resourceName,
                    method: method,
                    operation: operation,
                    targetKind: DetermineScopeTargetKind(jsonScope),
                    affectedAddress: scopeState.Address,
                    hiddenCreationRequiredMemberPaths: crResult.HiddenByProfile,
                    dependencies: dependencies.Count > 0 ? dependencies : null
                )
            );
        }

        return creatable;
    }

    /// <summary>
    /// Determines whether the parent gate is satisfied for a child create attempt.
    /// The gate is satisfied when the specific parent instance (looked up by address)
    /// either already exists (is not a new create) or is itself creatable (a new create
    /// that passed its own creatability check). Also checks collection-item parents
    /// via the collectionItemByParentKey lookup.
    /// </summary>
    private static bool IsParentGateSatisfied(
        ScopeInstanceAddress parentAddress,
        Dictionary<ScopeInstanceAddress, int> scopeStateByAddress,
        bool[] scopeCreatable,
        bool[] scopeIsNewCreate,
        Dictionary<ScopeInstanceAddress, int> collectionItemByParentKey,
        bool[] itemCreatable,
        bool[] itemIsNewCreate
    )
    {
        // Check non-collection scope parents
        if (scopeStateByAddress.TryGetValue(parentAddress, out int parentIdx))
        {
            if (!scopeIsNewCreate[parentIdx])
            {
                // Parent is not attempting a new create — it already exists.
                return true;
            }

            // Parent is attempting a new create — gate satisfied only if creatable.
            return scopeCreatable[parentIdx];
        }

        // Check collection-item parents (Part C)
        if (collectionItemByParentKey.TryGetValue(parentAddress, out int itemIdx))
        {
            if (!itemIsNewCreate[itemIdx])
            {
                // Collection item exists — gate satisfied.
                return true;
            }

            // Collection item is a new create — gate satisfied only if creatable.
            return itemCreatable[itemIdx];
        }

        // Parent not found in either lookup.
        // For root scope "$", the parent gate is always satisfied.
        return parentAddress.JsonScope == "$";
    }

    /// <summary>
    /// Compares two ancestor collection instance arrays for structural equality.
    /// Used in bottom-up propagation (Part E) to match collection items to their
    /// containing scope instances.
    /// </summary>
    private static bool AncestorCollectionInstancesEqual(
        ImmutableArray<AncestorCollectionInstance> a,
        ImmutableArray<AncestorCollectionInstance> b
    )
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].JsonScope != b[i].JsonScope)
            {
                return false;
            }

            if (
                !ScopeInstanceAddressComparer.SemanticIdentityEquals(
                    a[i].SemanticIdentityInOrder,
                    b[i].SemanticIdentityInOrder
                )
            )
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Determines the ProfileCreatabilityTargetKind for a non-collection scope.
    /// </summary>
    private ProfileCreatabilityTargetKind DetermineScopeTargetKind(string jsonScope)
    {
        if (jsonScope == "$")
        {
            return ProfileCreatabilityTargetKind.RootResource;
        }

        if (jsonScope.Contains("._ext."))
        {
            return ProfileCreatabilityTargetKind.ExtensionScope;
        }

        // Check if it's a 1:1 scope (immediate parent is root) or nested
        if (
            _scopesByJsonScope.TryGetValue(jsonScope, out var descriptor)
            && descriptor.ImmediateParentJsonScope == "$"
        )
        {
            return ProfileCreatabilityTargetKind.OneToOneScope;
        }

        return ProfileCreatabilityTargetKind.NestedOrCommonTypeScope;
    }

    /// <summary>
    /// Determines the ProfileCreatabilityTargetKind for a collection item.
    /// </summary>
    private static ProfileCreatabilityTargetKind DetermineCollectionItemTargetKind(string collectionJsonScope)
    {
        if (collectionJsonScope.Contains("._ext."))
        {
            return ProfileCreatabilityTargetKind.ExtensionCollectionItem;
        }

        return ProfileCreatabilityTargetKind.CollectionOrCommonTypeItem;
    }

    /// <summary>
    /// Determines the ProfileCreatabilityTargetKind for a scope descriptor (used in dependency reporting).
    /// </summary>
    private static ProfileCreatabilityTargetKind DetermineTargetKind(CompiledScopeDescriptor? descriptor)
    {
        if (descriptor == null)
        {
            return ProfileCreatabilityTargetKind.RootResource;
        }

        return descriptor.ScopeKind switch
        {
            ScopeKind.Root => ProfileCreatabilityTargetKind.RootResource,
            ScopeKind.Collection => ProfileCreatabilityTargetKind.CollectionOrCommonTypeItem,
            ScopeKind.NonCollection when descriptor.JsonScope.Contains("._ext.") =>
                ProfileCreatabilityTargetKind.ExtensionScope,
            ScopeKind.NonCollection when descriptor.ImmediateParentJsonScope == "$" =>
                ProfileCreatabilityTargetKind.OneToOneScope,
            _ => ProfileCreatabilityTargetKind.NestedOrCommonTypeScope,
        };
    }
}
