// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Backend.Profile;

/// <summary>
/// Request contract for the profile merge synthesizer. Root-level
/// <see cref="CollectionWriteCandidate"/>s are accepted only for root-attached base
/// collection candidates (<see cref="DbTableKind.Collection"/>). Nested
/// <c>CollectionCandidates</c> under those root-attached base collection candidates,
/// attached-aligned scope data, and collection candidates under
/// <see cref="RootExtensionWriteRowBuffer"/> are supported. Non-Collection root table
/// kinds remain structurally invalid.
/// </summary>
internal sealed record RelationalWriteProfileMergeRequest
{
    public RelationalWriteProfileMergeRequest(
        ResourceWritePlan writePlan,
        FlattenedWriteSet flattenedWriteSet,
        JsonNode writableRequestBody,
        RelationalWriteCurrentState? currentState,
        ProfileAppliedWriteRequest profileRequest,
        ProfileAppliedWriteContext? profileAppliedContext,
        ResolvedReferenceSet resolvedReferences,
        bool allowMissingDocumentReferencesForPrecedence = false
    )
    {
        WritePlan = writePlan ?? throw new ArgumentNullException(nameof(writePlan));
        FlattenedWriteSet = flattenedWriteSet ?? throw new ArgumentNullException(nameof(flattenedWriteSet));
        WritableRequestBody = writableRequestBody
            ?? throw new ArgumentNullException(nameof(writableRequestBody));
        CurrentState = currentState;
        ProfileRequest = profileRequest ?? throw new ArgumentNullException(nameof(profileRequest));
        ProfileAppliedContext = profileAppliedContext;
        ResolvedReferences = resolvedReferences
            ?? throw new ArgumentNullException(nameof(resolvedReferences));
        AllowMissingDocumentReferencesForPrecedence = allowMissingDocumentReferencesForPrecedence;

        if (
            !ReferenceEquals(
                WritePlan.TablePlansInDependencyOrder[0],
                FlattenedWriteSet.RootRow.TableWritePlan
            )
        )
        {
            throw new ArgumentException(
                $"{nameof(flattenedWriteSet)} must use the root table from the supplied {nameof(writePlan)}.",
                nameof(flattenedWriteSet)
            );
        }
        var invalidRootCollectionCandidate = FlattenedWriteSet.RootRow.CollectionCandidates.FirstOrDefault(
            candidate =>
                candidate.TableWritePlan.TableModel.IdentityMetadata.TableKind is not DbTableKind.Collection
        );
        if (invalidRootCollectionCandidate is not null)
        {
            throw new ArgumentException(
                "Profile merge top-level collection candidates must carry "
                    + "DbTableKind.Collection (root-attached base collection). Other root-candidate table kinds must be handled by their own merge paths.",
                nameof(flattenedWriteSet)
            );
        }
        var invalidRootExtensionTablePlan = FlattenedWriteSet
            .RootRow.RootExtensionRows.Select(extensionRow => extensionRow.TableWritePlan)
            .FirstOrDefault(tablePlan =>
                tablePlan.TableModel.IdentityMetadata.TableKind is not DbTableKind.RootExtension
            );
        if (invalidRootExtensionTablePlan is not null)
        {
            throw new ArgumentException(
                "Profile merge requires every root-extension row to use a "
                    + $"{nameof(DbTableKind.RootExtension)} table plan; got "
                    + $"'{invalidRootExtensionTablePlan.TableModel.IdentityMetadata.TableKind}' "
                    + $"for table '{ProfileBindingClassificationCore.FormatTable(invalidRootExtensionTablePlan)}'.",
                nameof(flattenedWriteSet)
            );
        }
        if ((CurrentState is null) != (ProfileAppliedContext is null))
        {
            throw new ArgumentException(
                $"{nameof(currentState)} and {nameof(profileAppliedContext)} must both be null (create-new) "
                    + "or both be non-null (existing-document)."
            );
        }
    }

    public ResourceWritePlan WritePlan { get; init; }

    public FlattenedWriteSet FlattenedWriteSet { get; init; }

    public JsonNode WritableRequestBody { get; init; }

    public RelationalWriteCurrentState? CurrentState { get; init; }

    public ProfileAppliedWriteRequest ProfileRequest { get; init; }

    public ProfileAppliedWriteContext? ProfileAppliedContext { get; init; }

    public ResolvedReferenceSet ResolvedReferences { get; init; }

    /// <summary>
    /// Whether a submitted document reference whose target is missing was deferred so proposed
    /// authorization can run first. The merge lookups then treat it as an unresolved value rather than
    /// a lookup failure. Only the root table is finalized for authorization; the write never reaches DML
    /// or guarded no-op success, and collection matching need not resolve missing reference identities.
    /// </summary>
    public bool AllowMissingDocumentReferencesForPrecedence { get; init; }

    /// <summary>
    /// For each table scope, the paths relative to it of the members the schema requires of their
    /// own parent object (see <see cref="BackendProfileWriteContext.SchemaRequiredMemberPathsByTableScope"/>).
    /// A stored row or object kept for the hidden data under it, although the request omits it,
    /// keeps those of these members whose parent object survives in it (see
    /// <c>KeptRowRequiredMembers</c>). Null means no paths are known.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>>? RequiredMemberPathsByTableScope { get; init; }
}

internal interface IRelationalWriteProfileMergeSynthesizer
{
    ProfileMergeOutcome Synthesize(RelationalWriteProfileMergeRequest request);
}

/// <summary>
/// Profile merge synthesizer. Composes the root-table binding classifier, the per-disposition
/// overlay, and the post-overlay key-unification resolver for the root table, then iterates
/// root-attached separate-table non-collection (<see cref="DbTableKind.RootExtension"/>) plans
/// composing their own classifier/resolver plus the separate-table decider. The synthesized
/// <see cref="RelationalWriteMergeResult"/> sets <see cref="RelationalWriteMergeResult.SupportsGuardedNoOp"/>
/// to <c>true</c> so the executor can short-circuit unchanged profiled writes through
/// <see cref="RelationalWriteGuardedNoOp.IsNoOpCandidate"/>; comparable rowsets are produced
/// from the same post-merge values that execution would persist (per-row
/// <see cref="RelationalWriteMergeSupport.ProjectComparableValues"/>). Returns a
/// <see cref="ProfileMergeOutcome"/> discriminated union so the executor can return
/// a typed <see cref="UpsertResult.UpsertFailureProfileDataPolicy"/> /
/// <see cref="UpdateResult.UpdateFailureProfileDataPolicy"/> on a separate-table
/// create-denied outcome after proposed authorization, without throwing or executing DML.
/// </summary>
internal sealed class RelationalWriteProfileMergeSynthesizer(
    IProfileRootTableBindingClassifier classifier,
    IProfileRootKeyUnificationResolver resolver,
    IProfileSeparateTableBindingClassifier separateTableClassifier,
    IProfileSeparateTableKeyUnificationResolver separateTableResolver,
    IProfileSeparateTableMergeDecider separateTableDecider
) : IRelationalWriteProfileMergeSynthesizer
{
    private readonly IProfileRootTableBindingClassifier _classifier = classifier
        ?? throw new ArgumentNullException(nameof(classifier));
    private readonly IProfileRootKeyUnificationResolver _resolver = resolver
        ?? throw new ArgumentNullException(nameof(resolver));
    private readonly IProfileSeparateTableBindingClassifier _separateTableClassifier = separateTableClassifier
        ?? throw new ArgumentNullException(nameof(separateTableClassifier));
    private readonly IProfileSeparateTableKeyUnificationResolver _separateTableResolver =
        separateTableResolver ?? throw new ArgumentNullException(nameof(separateTableResolver));
    private readonly IProfileSeparateTableMergeDecider _separateTableDecider = separateTableDecider
        ?? throw new ArgumentNullException(nameof(separateTableDecider));

    public ProfileMergeOutcome Synthesize(RelationalWriteProfileMergeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Build the resolved-reference lookups once and share them with the ancestor alignment, the
        // root-table synthesis and each separate-table synthesis so we avoid redundant construction.
        // The stored descriptor projection seeds the URI cache with the stored spelling of every
        // request-resolved descriptor, so a client that changes a descriptor's casing still matches its
        // stored rows without C# folding case.
        var resolvedReferenceLookups = FlatteningResolvedReferenceLookupSet.Create(
            request.WritePlan,
            request.ResolvedReferences,
            request.AllowMissingDocumentReferencesForPrecedence,
            storedDescriptorRows: request.CurrentState?.DescriptorRowsInPlanOrder
        );

        // Request-side ancestor chains are rewritten to the stored spelling of a parent the request
        // names in another spelling the database equates, such as a descriptor URI in another letter
        // case, on either engine, or a string the SQL Server identity collation equates, so every lookup
        // the walker, the aligned and inlined scope synthesis and the object-creatability check below
        // key by the stored parent finds the request-side entries.
        request = request with
        {
            ProfileRequest = AlignRequestAncestorsToStoredIdentities(
                request.ProfileRequest,
                request.ProfileAppliedContext,
                request.WritePlan,
                resolvedReferenceLookups,
                request.CurrentState
            ),
        };

        // Honor Core's deferred C4 creatability for flattened embedded-object non-collection
        // scopes, owned by the root table or by a collection item's table. Per-scope
        // creatability is otherwise enforced only for the root resource via
        // RootResourceCreatable, for separate-table scopes via the separate-table decider, and
        // for collection items via the collection planner. A flattened scope such as the
        // Assessment contentStandard, or the performanceLevel of a GraduationPlan
        // requiredAssessments item, has no separate table, so its non-creatable result would be
        // dropped and a non-creatable create silently allowed, even inside a matched item. A scope
        // on the root row is refused here, before the root merge. A scope inside a collection item
        // is refused after it, with the merged root, as the collection planner's refusals are.
        var flattenedScopeTableScopes = new HashSet<string>(
            request.WritePlan.TablePlansInDependencyOrder.Select(plan => plan.TableModel.JsonScope.Canonical),
            StringComparer.Ordinal
        );
        var storedScopeStates = request.ProfileAppliedContext?.StoredScopeStates
            ?? ImmutableArray<StoredScopeState>.Empty;
        ProfileCreatabilityRejection? rootRowScopeRejection = DetectFlattenedScopeCreatabilityRejection(
            request.ProfileRequest.RequestScopeStates,
            storedScopeStates,
            flattenedScopeTableScopes,
            insideCollectionItems: false
        );
        if (rootRowScopeRejection is not null)
        {
            return ProfileMergeOutcome.Reject(rootRowScopeRejection);
        }

        // Per-table accumulators keyed by DbTableName. Pre-seed one builder per
        // TableWritePlan so the walker, root-table merge, and per-separate-table merge can
        // each append into the table's builder. Finalization iterates
        // TablePlansInDependencyOrder and emits one TableState per touched table; this is
        // the spec's Section 3 "Table-state aggregation" requirement and the structural
        // prerequisite for the walker's nested recursion.
        var tableStateBuilders = new Dictionary<DbTableName, ProfileTableStateBuilder>();
        foreach (var plan in request.WritePlan.TablePlansInDependencyOrder)
        {
            tableStateBuilders[plan.TableModel.Table] = new ProfileTableStateBuilder(plan);
        }

        // 1. Root-table merge — append merged + current rows into the root builder.
        var rootTable = request.WritePlan.TablePlansInDependencyOrder[0];
        var rootBuilder = tableStateBuilders[rootTable.TableModel.Table];
        var (rootTableState, requiredRootCollectionScopes) = SynthesizeRootTable(
            request,
            resolvedReferenceLookups
        );
        if (request.AllowMissingDocumentReferencesForPrecedence)
        {
            // Every proposed authorization subject binds to the finalized root, including namespace,
            // custom-view bases and People first-hop anchors. Preserve the normal root overlay and
            // key unification, but do not match collections whose reference identities may be unresolved.
            // The executor runs authorization-only and returns the deferred reference conflict if allowed.
            return new ProfileMergeOutcome { AuthorizationRootTableState = rootTableState };
        }

        // Proposed authorization precedes this refusal, as it precedes the collection planner's, and
        // like those refusals it is not checked while missing references are deferred.
        ProfileCreatabilityRejection? collectionItemScopeRejection =
            DetectFlattenedScopeCreatabilityRejection(
                request.ProfileRequest.RequestScopeStates,
                storedScopeStates,
                flattenedScopeTableScopes,
                insideCollectionItems: true
            );
        if (collectionItemScopeRejection is not null)
        {
            return ProfileMergeOutcome.Reject(collectionItemScopeRejection) with
            {
                AuthorizationRootTableState = rootTableState,
            };
        }

        try
        {
            foreach (var currentRow in rootTableState.CurrentRows)
            {
                rootBuilder.AddCurrentRow(currentRow);
            }
            foreach (var mergedRow in rootTableState.MergedRows)
            {
                rootBuilder.AddMergedRow(mergedRow);
            }

            // Project the merged root row down to physical-row-identity slot order. The walker
            // forwards these to nested-collection synthesis, where ParentKeyPart.Index is a
            // physical-identity slot ordinal — not a binding ordinal — so binding-indexed
            // values would only happen to align when the root identity column is binding 0.
            // The projection requires every PhysicalRowIdentityColumn to be present in
            // ColumnBindings; the root will satisfy that whenever any top-level collection
            // table actually binds a ParentKeyPart, so skip the projection when it cannot run
            // (synthetic non-collection root plans omit some bindings) and pass an empty
            // identity slice the walker will not consume.
            IReadOnlyList<FlattenedWriteValue> rootRowValues =
                rootTableState.MergedRows.Length > 0
                    ? rootTableState.MergedRows[0].Values
                    : request.FlattenedWriteSet.RootRow.Values;
            IReadOnlyList<FlattenedWriteValue> parentPhysicalRowIdentityValues =
                CanProjectPhysicalRowIdentity(rootTable)
                    ? RelationalWriteMergeSupport.ExtractPhysicalRowIdentityValues(rootTable, rootRowValues)
                    : [];

            // 1a. Top-level collection merge — runs unconditionally so that stored-only
            //     "delete-all-visible" scenarios (spec Section 7.7) are driven from the union
            //     of request-side, stored-side, and DB-side sources rather than only when
            //     request-side candidates are present.
            // Build the root walker context. The walker owns top-level collection synthesis
            // directly: WalkChildren reads the per-merge indexes and dispatches through the
            // planner per scope. The required collections of an omitted object that hidden
            // data keeps in the stored document keep their stored rows.
            var rootContext = new ProfileCollectionWalkerContext(
                ContainingScopeAddress: new ScopeInstanceAddress("$", []),
                ParentPhysicalIdentityValues: [.. parentPhysicalRowIdentityValues],
                RequestSubstructure: request.FlattenedWriteSet.RootRow,
                ParentRequestNode: request.WritableRequestBody
            )
            {
                PreservedChildCollectionScopes = requiredRootCollectionScopes,
            };

            // The walker invokes this delegate only while walking, after construction has
            // assigned it, so the delegate can ask the walker about hidden child rows. Each
            // collection-aligned scope instance is synthesized with the walker's request for that
            // instance, whose scope states are addressed as scopeAddress is, so the inlined
            // descendant states it collects belong to that instance.
            ProfileCollectionWalker walker = null!;
            walker = new ProfileCollectionWalker(
                request,
                resolvedReferenceLookups,
                tableStateBuilders,
                (
                    scopeInstanceRequest,
                    tablePlan,
                    scopeAddress,
                    separateScopeParentPhysicalIdentityValues,
                    buffer,
                    scopedRequestNode,
                    requestScope,
                    storedScope,
                    currentRowProjection
                ) =>
                    SynthesizeSeparateScopeInstance(
                        scopeInstanceRequest,
                        tablePlan,
                        scopeAddress,
                        separateScopeParentPhysicalIdentityValues,
                        buffer,
                        scopedRequestNode,
                        requestScope,
                        storedScope,
                        currentRowProjection,
                        resolvedReferenceLookups,
                        walker.GetRequiredObjectMembers(tablePlan),
                        () =>
                            currentRowProjection is null
                                ? []
                                : walker.FindChildCollectionScopesWithHiddenRows(
                                    tablePlan,
                                    scopeAddress,
                                    currentRowProjection
                                )
                    )
            );

            var collectionOutcome = walker.WalkChildren(rootContext, WalkMode.Normal);
            if (collectionOutcome is not null)
            {
                return collectionOutcome.Value with { AuthorizationRootTableState = rootTableState };
            }

            // 2. Per-separate-table merge for every non-root table in dependency order. Plans may
            //    legitimately carry non-RootExtension tables that the current request did not
            //    exercise; those are silently skipped here so the no-profile persister can handle
            //    their rows unchanged.

            for (
                var tableIndex = 1;
                tableIndex < request.WritePlan.TablePlansInDependencyOrder.Length;
                tableIndex++
            )
            {
                var tablePlan = request.WritePlan.TablePlansInDependencyOrder[tableIndex];
                if (tablePlan.TableModel.IdentityMetadata.TableKind is not DbTableKind.RootExtension)
                {
                    // This loop handles only root-attached RootExtension tables. Plans may carry
                    // unused Collection / ExtensionCollection / CollectionExtensionScope tables
                    // (e.g., a multi-table School plan where the profiled request touches only
                    // root scopes). The synthesizer silently leaves them untouched so their rows
                    // flow through the no-profile persister path unchanged.
                    continue;
                }

                var separateTableResult = SynthesizeSeparateTable(
                    request,
                    tablePlan,
                    [.. parentPhysicalRowIdentityValues],
                    resolvedReferenceLookups,
                    walker
                );

                if (separateTableResult.Rejection is not null)
                {
                    return ProfileMergeOutcome.Reject(separateTableResult.Rejection) with
                    {
                        AuthorizationRootTableState = rootTableState,
                    };
                }

                if (separateTableResult.TableState is not null)
                {
                    var separateBuilder = tableStateBuilders[tablePlan.TableModel.Table];
                    foreach (var currentRow in separateTableResult.TableState.CurrentRows)
                    {
                        separateBuilder.AddCurrentRow(currentRow);
                    }
                    foreach (var mergedRow in separateTableResult.TableState.MergedRows)
                    {
                        separateBuilder.AddMergedRow(mergedRow);
                    }
                }

                var rootExtensionCollectionOutcome = WalkRootExtensionCollectionChildren(
                    request,
                    tablePlan,
                    separateTableResult,
                    walker
                );
                if (rootExtensionCollectionOutcome is not null)
                {
                    return rootExtensionCollectionOutcome.Value with
                    {
                        AuthorizationRootTableState = rootTableState,
                    };
                }
            }

            // 3. Finalize: iterate TablePlansInDependencyOrder and emit one TableState per
            //    touched table. Untouched tables (HasContent == false) are dropped so the output
            //    matches the existing top-level behavior of skipping no-op scopes.
            var tableStates = new List<RelationalWriteMergedTableState>();
            foreach (var plan in request.WritePlan.TablePlansInDependencyOrder)
            {
                var builder = tableStateBuilders[plan.TableModel.Table];
                if (builder.HasContent)
                {
                    tableStates.Add(builder.Build());
                }
            }

            return ProfileMergeOutcome.Success(
                new RelationalWriteMergeResult([.. tableStates], supportsGuardedNoOp: true)
            );
        }
        catch (RelationalWriteRequestValidationException exception)
        {
            // Only request validation after root finalization is deferred. Planner/invariant failures
            // still propagate, and no partial child rowset can reach persistence.
            return new ProfileMergeOutcome
            {
                AuthorizationRootTableState = rootTableState,
                ValidationFailure = exception,
            };
        }
    }

    /// <summary>
    /// Detects a flattened embedded-object non-collection scope, owned by the root table or by a
    /// collection item's table, that Core's C4 marked non-creatable and that is being newly
    /// created (request VisiblePresent, no visible stored scope at the same address, which
    /// includes the ancestor collection items). Mirrors the separate-table decider's
    /// RejectCreateDenied for the flattened case the separate-table decider and the collection
    /// planner do not reach, including an object a request adds to a matched collection item.
    /// Checks only the scopes inside collection items when <paramref name="insideCollectionItems"/>
    /// is true, and only the scopes on the root row otherwise. Returns null when no such scope is
    /// found.
    /// </summary>
    internal static ProfileCreatabilityRejection? DetectFlattenedScopeCreatabilityRejection(
        IReadOnlyList<RequestScopeState> requestScopeStates,
        IReadOnlyList<StoredScopeState> storedScopeStates,
        IReadOnlySet<string> tableScopes,
        bool insideCollectionItems
    )
    {
        // Core also marks an object that already exists non-creatable, so an update looks up each
        // object it keeps. Index the visible stored addresses once, on the first lookup.
        HashSet<ScopeInstanceAddress>? visibleStoredAddresses = null;

        foreach (var requestScope in requestScopeStates)
        {
            if (!IsNonCreatableFlattenedScope(requestScope, tableScopes, insideCollectionItems))
            {
                continue;
            }

            visibleStoredAddresses ??= new HashSet<ScopeInstanceAddress>(
                storedScopeStates
                    .Where(stored => stored.Visibility == ProfileVisibilityKind.VisiblePresent)
                    .Select(stored => stored.Address),
                ScopeInstanceAddressComparer.Instance
            );

            // A visible stored scope means this is an update/preserve, not a create.
            if (!visibleStoredAddresses.Contains(requestScope.Address))
            {
                return new ProfileCreatabilityRejection(
                    requestScope.Address.JsonScope,
                    $"Profile forbids creation of new visible scope '{requestScope.Address.JsonScope}'."
                );
            }
        }

        return null;
    }

    private static bool IsNonCreatableFlattenedScope(
        RequestScopeState requestScope,
        IReadOnlySet<string> tableScopes,
        bool insideCollectionItems
    )
    {
        string scope = requestScope.Address.JsonScope;
        bool isInsideCollectionItem = !requestScope.Address.AncestorCollectionInstances.IsDefaultOrEmpty;

        // Root creatability is enforced via RootResourceCreatable and scopes with their own table
        // via the separate-table decider. A flattened non-collection scope, owned by the root
        // table or by a collection item's table, reaches this enforcement: the collection
        // planner decides only whether an item may be created, so an object a request adds to
        // a stored item is checked here, against the stored scope of the same item.
        if (scope == "$" || tableScopes.Contains(scope) || isInsideCollectionItem != insideCollectionItems)
        {
            return false;
        }

        // Only a visible, non-creatable scope can be a denied create.
        return requestScope.Visibility == ProfileVisibilityKind.VisiblePresent && !requestScope.Creatable;
    }

    /// <summary>
    /// Merges the root row, and returns it with the JSON scopes of the collections whose stored
    /// rows the root walk keeps because an omitted object that hidden data keeps in the stored
    /// document requires them.
    /// </summary>
    private (
        RelationalWriteMergedTableState TableState,
        ImmutableArray<string> RequiredCollectionScopes
    ) SynthesizeRootTable(
        RelationalWriteProfileMergeRequest request,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups
    )
    {
        var rootTable = request.WritePlan.TablePlansInDependencyOrder[0];

        // 1. Project the current root row (binding-indexed) and the column-name projection for
        //    the resolver context. Both come from the same hydrated row via shared support
        //    helpers so downstream normalization stays symmetric.
        RelationalWriteMergedTableRow? projectedCurrentRootRow = null;
        IReadOnlyDictionary<DbColumnName, object?> currentRootRowByColumnName = ImmutableDictionary<
            DbColumnName,
            object?
        >.Empty;

        if (request.CurrentState is not null)
        {
            var hydrated = request.CurrentState.TableRowsInDependencyOrder.Single(h =>
                h.TableModel.Table.Equals(rootTable.TableModel.Table)
            );
            if (hydrated.Rows.Count != 1)
            {
                throw new InvalidOperationException(
                    $"Root table '{ProfileBindingClassificationCore.FormatTable(rootTable)}' has {hydrated.Rows.Count} current rows "
                        + "for profiled existing-document merge; expected exactly one."
                );
            }

            var projected = RelationalWriteMergeSupport.ProjectCurrentRows(
                rootTable,
                hydrated.TableModel,
                hydrated.Rows
            );
            projectedCurrentRootRow = projected[0];
            // Key the current-row projection by the hydrated row's own table model, not the
            // write-plan root model. The hydration (read) projection omits non-hydration columns
            // (such as the change-version mirror columns), so the hydrated row is shorter than the
            // write-plan column list; iterating the write-plan columns would index past the row.
            currentRootRowByColumnName = RelationalWriteMergeSupport.BuildCurrentRowByColumnName(
                hydrated.TableModel,
                hydrated.Rows[0]
            );
        }

        // 2. Classify root-table bindings. An omitted object that hidden data keeps in the
        //    stored document keeps the members its schema requires.
        var kept = KeepRequiredMembersOfOmittedRootObjects(
            request,
            rootTable,
            _classifier.Classify(request.WritePlan, request.ProfileRequest, request.ProfileAppliedContext),
            projectedCurrentRootRow,
            currentRootRowByColumnName
        );
        var classification = kept.Classification;

        // 3. Overlay per disposition. Skip resolver-owned bindings; the resolver writes them
        //    in step 4.
        var mergedValues = OverlayByDisposition(
            rootTable,
            request.FlattenedWriteSet.RootRow.Values,
            projectedCurrentRootRow,
            classification.BindingsByIndex,
            classification.ResolverOwnedBindingIndices
        );

        // 4. Build the resolver context and recompute canonical + synthetic-presence bindings.
        //    The resolved-reference lookups are shared with the caller so we avoid rebuilding.
        //    The resolver reads the kept key-unified members of an omitted object as hidden.
        var resolverContext = new ProfileRootKeyUnificationContext(
            WritableRequestBody: request.WritableRequestBody,
            CurrentState: request.CurrentState,
            CurrentRootRowByColumnName: currentRootRowByColumnName,
            ResolvedReferenceLookups: resolvedReferenceLookups,
            ProfileRequest: request.ProfileRequest,
            ProfileAppliedContext: kept.ResolverProfileAppliedContext
        );

        _resolver.Resolve(
            rootTable,
            resolverContext,
            mergedValues,
            classification.ResolverOwnedBindingIndices
        );

        // 5. Assemble the merge result.
        var comparableValues = RelationalWriteMergeSupport.ProjectComparableValues(rootTable, mergedValues);
        var mergedRow = new RelationalWriteMergedTableRow(mergedValues, comparableValues);

        ImmutableArray<RelationalWriteMergedTableRow> currentRows = projectedCurrentRootRow is null
            ? []
            : [projectedCurrentRootRow];

        return (
            new RelationalWriteMergedTableState(rootTable, currentRows, [mergedRow]),
            kept.RequiredCollectionScopes
        );
    }

    /// <summary>
    /// The root-row merge inputs that keep the members the schema requires of an omitted object
    /// that hidden data keeps in the stored document.
    /// </summary>
    /// <param name="Classification">The root bindings, with each kept binding hidden-preserved.</param>
    /// <param name="ResolverProfileAppliedContext">
    /// The profile context the root key-unification resolver reads, in which each kept
    /// key-unified member is hidden, so the resolver takes its stored value.
    /// </param>
    /// <param name="RequiredCollectionScopes">The collections whose stored rows the root walk keeps.</param>
    private sealed record KeptOmittedRootObjectMembers(
        ProfileRootTableBindingClassification Classification,
        ProfileAppliedWriteContext? ResolverProfileAppliedContext,
        ImmutableArray<string> RequiredCollectionScopes
    );

    /// <summary>
    /// Keeps the members the schema requires of an object on the root row that the request omits,
    /// when the object survives in the stored document because it still holds data the profile
    /// hides: a hidden member on the row, a stored hidden key-unified member, hidden rows in a
    /// collection under it, or an extension stored in it whose row keeps data (see
    /// <see cref="RootObjectExtensionScopesKeepingData"/>). The survival rule is the one a kept
    /// extension row applies (see <see cref="KeptRowRequiredMembers"/>), so an omitted object that
    /// holds nothing hidden is still cleared in full. A kept member is a cleared binding, which
    /// keeps its stored value; a key-unified member, which the resolver reads as hidden; or a
    /// collection, whose stored rows the root walk keeps. Only a member the request omits is
    /// kept, by the rule that clears a binding: the request state of the scope that contains it
    /// is <c>VisibleAbsent</c>. So a required top-level member still takes its value from the
    /// request. An omitted object inside a collection item holds no root member, so only an
    /// omitted scope outside every collection calls for this pass (see
    /// <see cref="KeepRequiredMembersOfOmittedItemObjects"/>).
    /// </summary>
    private KeptOmittedRootObjectMembers KeepRequiredMembersOfOmittedRootObjects(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan rootTable,
        ProfileRootTableBindingClassification classification,
        RelationalWriteMergedTableRow? projectedCurrentRootRow,
        IReadOnlyDictionary<DbColumnName, object?> currentRootRowByColumnName
    )
    {
        if (
            projectedCurrentRootRow is null
            || request.ProfileAppliedContext is not { } profileAppliedContext
            || request.RequiredMemberPathsByTableScope is not { } pathsByScope
            || !pathsByScope.TryGetValue(
                rootTable.TableModel.JsonScope.Canonical,
                out var requiredMemberPaths
            )
            || !request.ProfileRequest.RequestScopeStates.Any(state =>
                state.Visibility == ProfileVisibilityKind.VisibleAbsent
                && state.Address.AncestorCollectionInstances.IsDefaultOrEmpty
            )
        )
        {
            return new KeptOmittedRootObjectMembers(classification, request.ProfileAppliedContext, []);
        }

        var candidateScopes = ProfileBindingClassificationCore.BuildCandidateScopeSet(
            request.ProfileRequest,
            profileAppliedContext
        );
        bool IsOmittedScope(string scope) =>
            ProfileMemberGovernanceRules.LookupRequestScope(request.ProfileRequest, scope)?.Visibility
            == ProfileVisibilityKind.VisibleAbsent;

        var keptMembers = new KeptRowRequiredMembers(
            request.WritePlan,
            rootTable,
            StoredHiddenValues(classification.BindingsByIndex, projectedCurrentRootRow.Values),
            requiredMemberPaths,
            RootCollectionScopesWithHiddenRows(request),
            ProfileKeyUnificationCore
                .FindHiddenRootTableMembers(rootTable, request.ProfileRequest, profileAppliedContext)
                .Where(member =>
                    ProfileKeyUnificationCore.IsStoredMemberPresent(member, currentRootRowByColumnName)
                ),
            RootObjectExtensionScopesKeepingData(request, profileAppliedContext)
        );

        var dispositions = classification.BindingsByIndex.ToArray();
        for (var bindingIndex = 0; bindingIndex < dispositions.Length; bindingIndex++)
        {
            if (
                dispositions[bindingIndex] is RootBindingDisposition.ClearOnVisibleAbsent
                && !classification.ResolverOwnedBindingIndices.Contains(bindingIndex)
                && IsProfileDataSource(rootTable.ColumnBindings[bindingIndex].Source)
                && keptMembers.IsKept(
                    ProfileBindingClassificationCore.ResolveTableRelativeGoverningPath(
                        request.WritePlan,
                        rootTable,
                        bindingIndex
                    )
                )
            )
            {
                dispositions[bindingIndex] = RootBindingDisposition.HiddenPreserved;
            }
        }

        var addedHiddenPathsByScope = FindKeptKeyUnifiedMemberPathsByScope(
            rootTable,
            candidateScopes,
            keptMembers.IsKept,
            IsOmittedScope
        );

        return new KeptOmittedRootObjectMembers(
            classification with
            {
                BindingsByIndex = [.. dispositions],
            },
            addedHiddenPathsByScope.Count == 0
                ? profileAppliedContext
                : profileAppliedContext with
                {
                    StoredScopeStates =
                    [
                        .. profileAppliedContext.StoredScopeStates.Select(state =>
                            WithAddedHiddenPaths(state, addedHiddenPathsByScope)
                        ),
                    ],
                },
            [
                .. FindRequiredChildCollectionScopes(request.WritePlan, rootTable, keptMembers.IsKept)
                    .Where(collectionScope =>
                        ProfileScopePathHelpers.TryMatchLongestScope(collectionScope[..^3], candidateScopes)
                            is { } containingScope
                        && IsOmittedScope(containingScope)
                    ),
            ]
        );
    }

    /// <summary>
    /// Returns the JSON scopes of the extensions stored in an object on the root row, such as
    /// <c>$.box._ext.sample</c>, whose stored row keeps data through this write, so readback
    /// still builds the object around the extension. The merge of the extension's table decides
    /// what its row keeps (see <see cref="ProfileSeparateTableMergeDecider"/>). A row the merge
    /// leaves unchanged keeps any data it stores: a row the profile hides, which the merge
    /// preserves, and a row whose scope neither side reports present, such as an extension inside
    /// an object an ExcludeOnly rule excludes, which the merge skips. A visible row whose scope the
    /// request omits keeps the data the profile hides on it (see
    /// <see cref="TryBuildHiddenRetainingState"/>). Any other row keeps nothing the request does
    /// not send. The row's key and other storage-managed values are not data. Hidden rows of a
    /// collection under the extension count among the root collections (see
    /// <see cref="RootCollectionScopesWithHiddenRows"/>).
    /// </summary>
    private IEnumerable<string> RootObjectExtensionScopesKeepingData(
        RelationalWriteProfileMergeRequest request,
        ProfileAppliedWriteContext profileAppliedContext
    )
    {
        foreach (var tablePlan in request.WritePlan.TablePlansInDependencyOrder)
        {
            var scope = tablePlan.TableModel.JsonScope.Canonical;
            if (
                tablePlan.TableModel.IdentityMetadata.TableKind is not DbTableKind.RootExtension
                || scope.StartsWith("$._ext.", StringComparison.Ordinal)
                || BuildCurrentSeparateScopeRowProjection(
                    tablePlan,
                    TryFindHydratedRowsForTable(request.CurrentState, tablePlan)
                )
                    is not { } currentRowProjection
            )
            {
                continue;
            }

            var scopeAddress = new ScopeInstanceAddress(scope, []);
            var requestScope = ProfileMemberGovernanceRules.LookupRequestScope(
                request.ProfileRequest,
                scopeAddress
            );
            var storedScope = ProfileMemberGovernanceRules.LookupStoredScope(
                profileAppliedContext,
                scopeAddress
            );
            var keepsData = (storedScope?.Visibility, requestScope?.Visibility) switch
            {
                (not ProfileVisibilityKind.VisiblePresent, not ProfileVisibilityKind.VisiblePresent) =>
                    StoresData(tablePlan, currentRowProjection),
                (ProfileVisibilityKind.VisiblePresent, ProfileVisibilityKind.VisibleAbsent) =>
                    ClassifyOmittedScopeRow(
                        request,
                        tablePlan,
                        scopeAddress,
                        requestScope,
                        storedScope,
                        currentRowProjection
                    ).HoldsHiddenValues,
                _ => false,
            };
            if (keepsData)
            {
                yield return scope;
            }
        }
    }

    /// <summary>
    /// Returns whether a stored separate-scope row stores data: a profile-data binding with a
    /// value, or a present key-unified member, whose value lives in the shared canonical column.
    /// </summary>
    private static bool StoresData(TableWritePlan tablePlan, CurrentSeparateScopeRowProjection row)
    {
        for (var bindingIndex = 0; bindingIndex < tablePlan.ColumnBindings.Length; bindingIndex++)
        {
            if (
                IsProfileDataSource(tablePlan.ColumnBindings[bindingIndex].Source)
                && row.ProjectedRow.Values[bindingIndex] is FlattenedWriteValue.Literal { Value: not null }
            )
            {
                return true;
            }
        }
        return tablePlan
            .KeyUnificationPlans.SelectMany(plan => plan.MembersInOrder)
            .Any(member => ProfileKeyUnificationCore.IsStoredMemberPresent(member, row.ColumnNameProjection));
    }

    /// <summary>
    /// Returns the JSON scopes of the collections with no collection ancestor that hold a stored
    /// row the profile does not show: more current rows than Core lists as visible. The document
    /// is the only parent instance of such a collection, so a count over its table suffices.
    /// </summary>
    private static IReadOnlySet<string> RootCollectionScopesWithHiddenRows(
        RelationalWriteProfileMergeRequest request
    )
    {
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        if (request.CurrentState is null || request.ProfileAppliedContext is null)
        {
            return scopes;
        }

        var visibleRowCountsByScope = request
            .ProfileAppliedContext.VisibleStoredCollectionRows.GroupBy(row => row.Address.JsonScope)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        foreach (var hydrated in request.CurrentState.TableRowsInDependencyOrder)
        {
            var scope = hydrated.TableModel.JsonScope.Canonical;
            if (
                scope.EndsWith("[*]", StringComparison.Ordinal)
                && !scope[..^3].Contains("[*]", StringComparison.Ordinal)
                && hydrated.Rows.Count > visibleRowCountsByScope.GetValueOrDefault(scope)
            )
            {
                scopes.Add(scope);
            }
        }
        return scopes;
    }

    /// <param name="HiddenMemberPaths">
    /// The matched row's hidden member paths, with the path of each kept member added, so the
    /// overlay keeps the member's stored value and the key-unification resolver reads it as hidden.
    /// </param>
    /// <param name="RequiredCollectionScopes">The child collections whose stored rows the row keeps.</param>
    internal sealed record KeptOmittedItemObjectMembers(
        ImmutableArray<string> HiddenMemberPaths,
        ImmutableArray<string> RequiredCollectionScopes
    );

    /// <summary>
    /// The members the schema requires of a collection or separate-table scope's rows, with the
    /// distinct nested objects that hold them, such as <c>period</c> for <c>period.beginDate</c>.
    /// Only such an object, when a matched item or a supplied scope omits it, can keep members.
    /// </summary>
    internal sealed record RequiredObjectMembers(
        IReadOnlySet<string> MemberPaths,
        ImmutableArray<string> ObjectPaths
    )
    {
        /// <summary>
        /// Returns the required members of a table, or null when no nested object holds one, so
        /// no row of the table can keep members of an object the request omits.
        /// </summary>
        public static RequiredObjectMembers? For(IReadOnlySet<string>? memberPaths)
        {
            if (memberPaths is null)
            {
                return null;
            }

            ImmutableArray<string> objectPaths =
            [
                .. memberPaths
                    .Select(KeptRowRequiredMembers.ParentPath)
                    .Where(objectPath => objectPath.Length > 0)
                    .Distinct(StringComparer.Ordinal),
            ];
            return objectPaths.IsEmpty ? null : new RequiredObjectMembers(memberPaths, objectPaths);
        }

        /// <summary>
        /// Returns these members with only the objects that <paramref name="requestNode"/>, the
        /// request node of one row, omits, or null when it omits none, so no member can be kept.
        /// </summary>
        /// <remarks>
        /// <paramref name="requestNode"/> is shaped by the profile, so it also omits each object
        /// the profile hides, and this method returns that object as omitted. The visibility
        /// rules preserve the bindings of a hidden object and the rows of the collections under
        /// it. So a hidden object stays as stored.
        /// </remarks>
        public RequiredObjectMembers? OmittedFrom(JsonNode requestNode)
        {
            ImmutableArray<string> omittedObjectPaths =
            [
                .. ObjectPaths.Where(objectPath => !IsObjectPresent(requestNode, objectPath)),
            ];
            return omittedObjectPaths.IsEmpty ? null : this with { ObjectPaths = omittedObjectPaths };
        }

        /// <summary>
        /// Returns whether <paramref name="itemNode"/> holds an object at the dotted
        /// <paramref name="objectPath"/>, such as <c>period</c>.
        /// </summary>
        private static bool IsObjectPresent(JsonNode itemNode, string objectPath)
        {
            JsonNode? node = itemNode;
            foreach (var segment in objectPath.Split('.'))
            {
                node = node is JsonObject jsonObject ? jsonObject[segment] : null;
                if (node is null)
                {
                    return false;
                }
            }
            return node is JsonObject;
        }
    }

    /// <summary>
    /// Keeps the members the schema requires of an object that a matched collection item omits,
    /// when hidden data in this item keeps the object in the stored document (see
    /// <see cref="FindKeptMembersOfOmittedObjects"/>). The item's own request node and stored row
    /// decide this, so each item is decided on its own data. Each kept member is added to the row's
    /// hidden member paths, and each kept collection is returned as a required child collection.
    /// </summary>
    /// <param name="requiredMembers">The members the schema requires of the table's rows.</param>
    /// <param name="findChildCollectionScopesWithHiddenRows">
    /// Returns the collections directly under this item that hold a hidden row. Called only when
    /// the item omits an object with a required member.
    /// </param>
    internal static KeptOmittedItemObjectMembers KeepRequiredMembersOfOmittedItemObjects(
        ResourceWritePlan writePlan,
        TableWritePlan tablePlan,
        RequiredObjectMembers requiredMembers,
        ProfileAppliedWriteRequest profileRequest,
        CurrentCollectionRowSnapshot storedRow,
        ImmutableArray<string> hiddenMemberPaths,
        JsonNode requestItemNode,
        Func<IReadOnlySet<string>> findChildCollectionScopesWithHiddenRows
    )
    {
        if (requiredMembers.OmittedFrom(requestItemNode) is not { } omittedMembers)
        {
            return new KeptOmittedItemObjectMembers(hiddenMemberPaths, []);
        }

        var resolverOwnedBindingIndices = ProfileBindingClassificationCore.CollectResolverOwnedIndices(
            tablePlan
        );
        var dispositions = ProfileBindingClassificationCore.ClassifyBindingsWithExplicitHiddenPaths(
            writePlan,
            tablePlan,
            profileRequest,
            resolverOwnedBindingIndices,
            hiddenMemberPaths
        );
        var hiddenKeyUnifiedMembers = ProfileKeyUnificationCore.FindHiddenCollectionRowMembers(
            tablePlan,
            hiddenMemberPaths
        );
        var isKeptOmittedMember = FindKeptMembersOfOmittedObjects(
            writePlan,
            tablePlan,
            omittedMembers,
            StoredHiddenValues(dispositions, storedRow.ProjectedCurrentRow.Values),
            findChildCollectionScopesWithHiddenRows(),
            hiddenKeyUnifiedMembers.Where(member =>
                ProfileKeyUnificationCore.IsStoredMemberPresent(member, storedRow.CurrentRowByColumnName)
            )
        );

        ImmutableArray<string> existingHiddenPaths = hiddenMemberPaths.IsDefault ? [] : hiddenMemberPaths;
        var keptPaths = new HashSet<string>(existingHiddenPaths, StringComparer.Ordinal);
        var addedPaths = new List<string>();
        for (var bindingIndex = 0; bindingIndex < dispositions.Length; bindingIndex++)
        {
            if (
                dispositions[bindingIndex] is RootBindingDisposition.VisibleWritable
                && !resolverOwnedBindingIndices.Contains(bindingIndex)
                && IsProfileDataSource(tablePlan.ColumnBindings[bindingIndex].Source)
            )
            {
                var path = ProfileBindingClassificationCore.ResolveTableRelativeGoverningPath(
                    writePlan,
                    tablePlan,
                    bindingIndex
                );
                if (isKeptOmittedMember(path) && keptPaths.Add(path))
                {
                    addedPaths.Add(path);
                }
            }
        }
        foreach (var member in tablePlan.KeyUnificationPlans.SelectMany(plan => plan.MembersInOrder))
        {
            var path = TableRelativeGoverningPath(tablePlan, member);
            if (!hiddenKeyUnifiedMembers.Contains(member) && isKeptOmittedMember(path) && keptPaths.Add(path))
            {
                addedPaths.Add(path);
            }
        }

        return new KeptOmittedItemObjectMembers(
            addedPaths.Count == 0 ? hiddenMemberPaths : [.. existingHiddenPaths, .. addedPaths],
            FindRequiredChildCollectionScopes(writePlan, tablePlan, isKeptOmittedMember)
        );
    }

    private SeparateScopeSynthesisResult SynthesizeSeparateTable(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ProfileCollectionWalker walker
    )
    {
        var scope = tablePlan.TableModel.JsonScope.Canonical;
        var scopeAddress = new ScopeInstanceAddress(scope, []);
        var requestScope = ProfileMemberGovernanceRules.LookupRequestScope(
            request.ProfileRequest,
            scopeAddress
        );
        var storedScope = request.ProfileAppliedContext is null
            ? null
            : ProfileMemberGovernanceRules.LookupStoredScope(request.ProfileAppliedContext, scopeAddress);
        var hydratedTableRows = TryFindHydratedRowsForTable(request.CurrentState, tablePlan);
        var currentRowProjection = BuildCurrentSeparateScopeRowProjection(tablePlan, hydratedTableRows);
        var extensionRow = TryLocateRootExtensionRow(request, tablePlan);
        var scopedRequestNode = TryResolveScopedRequestNode(request.WritableRequestBody, tablePlan);

        return SynthesizeSeparateScopeInstance(
            request,
            tablePlan,
            scopeAddress,
            parentPhysicalIdentityValues,
            extensionRow is null ? null : SeparateScopeBuffer.From(extensionRow),
            scopedRequestNode,
            requestScope,
            storedScope,
            currentRowProjection,
            resolvedReferenceLookups,
            walker.GetRequiredObjectMembers(tablePlan),
            () =>
                currentRowProjection is null
                    ? []
                    : walker.FindChildCollectionScopesWithHiddenRows(
                        tablePlan,
                        scopeAddress,
                        currentRowProjection
                    )
        );
    }

    private static ProfileMergeOutcome? WalkRootExtensionCollectionChildren(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        SeparateScopeSynthesisResult separateTableResult,
        ProfileCollectionWalker walker
    )
    {
        if (
            separateTableResult.Outcome
            is not (
                ProfileSeparateTableMergeOutcome.Insert
                or ProfileSeparateTableMergeOutcome.Update
                or ProfileSeparateTableMergeOutcome.Preserve
            )
        )
        {
            return null;
        }

        var tableState = separateTableResult.TableState
            ?? throw new InvalidOperationException(
                $"Root-extension separate-scope outcome '{separateTableResult.Outcome}' for table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}' returned no table state."
            );

        var recursionSourceRow =
            tableState.MergedRows.Length == 1
                ? tableState.MergedRows[0]
                : throw new InvalidOperationException(
                    $"Root-extension separate-scope outcome '{separateTableResult.Outcome}' for table "
                        + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}' returned "
                        + $"{tableState.MergedRows.Length} merged rows; expected exactly one for recursion "
                        + "into child scopes."
                );

        var recursionMode =
            separateTableResult.Outcome is ProfileSeparateTableMergeOutcome.Preserve
                ? WalkMode.Preserve
                : WalkMode.Normal;
        var extensionRow =
            recursionMode == WalkMode.Normal ? TryLocateRootExtensionRow(request, tablePlan) : null;
        var scopedRequestNode =
            recursionMode == WalkMode.Normal
                ? TryResolveScopedRequestNode(request.WritableRequestBody, tablePlan)
                : null;

        var rootExtensionContext = new ProfileCollectionWalkerContext(
            ContainingScopeAddress: new ScopeInstanceAddress(tablePlan.TableModel.JsonScope.Canonical, []),
            ParentPhysicalIdentityValues: RelationalWriteMergeSupport.ExtractPhysicalRowIdentityValues(
                tablePlan,
                recursionSourceRow.Values
            ),
            RequestSubstructure: recursionMode == WalkMode.Normal ? extensionRow : null,
            ParentRequestNode: recursionMode == WalkMode.Normal ? scopedRequestNode : null
        )
        {
            PreservedChildCollectionScopes = separateTableResult.RequiredChildCollectionScopes,
        };

        return walker.WalkChildren(rootExtensionContext, recursionMode);
    }

    internal SeparateScopeSynthesisResult SynthesizeSeparateScopeInstance(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ScopeInstanceAddress scopeAddress,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        SeparateScopeBuffer? buffer,
        JsonNode? scopedRequestNode,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        CurrentSeparateScopeRowProjection? currentRowProjection,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        RequiredObjectMembers? requiredObjectMembers,
        Func<IReadOnlySet<string>> findChildCollectionScopesWithHiddenRows
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tablePlan);
        ArgumentNullException.ThrowIfNull(scopeAddress);
        ArgumentNullException.ThrowIfNull(resolvedReferenceLookups);

        var scope = scopeAddress.JsonScope;
        var storedRowExists = currentRowProjection is not null;
        var bufferExists = buffer is not null;

        // Contract validation: Core must emit a RequestScopeState entry for every compiled
        // non-collection scope (per C3 `01a-c3-request-visibility-and-writable-shaping.md`).
        // If the flattener produced a root-extension buffer for this scope but
        // RequestScopeStates has no entry, we cannot classify the scope at all — fail closed
        // rather than silently treating the authoritative metadata absence as a no-op.
        // Surfaced as a typed planner contract mismatch so the executor shapes it as a
        // profile contract-mismatch result instead of letting it escape as a generic
        // backend exception.
        if (bufferExists && requestScope is null)
        {
            throw new ProfilePlannerContractMismatchException(
                jsonScope: scope,
                invariantName: "missing RequestScopeState entry",
                message: $"Profile separate-table merge for scope '{scope}' on table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}': a flattened root-extension "
                    + "buffer exists but ProfileAppliedWriteRequest.RequestScopeStates has no entry for this scope. "
                    + "Every compiled non-collection scope must have a RequestScopeState entry — upstream Core "
                    + "contract violation. Synthesizer invariant violated: missing RequestScopeState entry."
            );
        }

        // Contract validation: Core must emit a StoredScopeState entry for every compiled
        // non-collection scope when a profile applies (per C6
        // `01a-c6-stored-state-projection-and-hidden-member-paths.md`). If a current
        // separate-table row exists but StoredScopeStates has no entry, silently skipping
        // would preserve the row on a VisibleAbsent request instead of deleting or failing
        // closed — stored scope metadata is authoritative, so fail closed here. Typed for
        // the same reason as the request-side check above.
        if (storedRowExists && storedScope is null)
        {
            throw new ProfilePlannerContractMismatchException(
                jsonScope: scope,
                invariantName: "missing StoredScopeState entry",
                message: $"Profile separate-table merge for scope '{scope}' on table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}': a current stored row exists "
                    + "but ProfileAppliedWriteContext.StoredScopeStates has no entry for this scope. "
                    + "Every compiled non-collection scope must have a StoredScopeState entry when a profile "
                    + "applies — upstream Core contract violation. Synthesizer invariant violated: missing StoredScopeState entry."
            );
        }

        if (
            requestScope is { Visibility: ProfileVisibilityKind.Hidden }
            && BufferCarriesProfileData(tablePlan, buffer)
        )
        {
            return SeparateScopeSynthesisResult.Reject(
                new ProfileCreatabilityRejection(scope, $"Profile forbids writing hidden scope '{scope}'.")
            );
        }

        // Express the separate-table matrix's "actionable" conditions directly so genuine
        // no-ops never reach the decider. Skip covers only the matrix cells that have no
        // decider-side outcome:
        //   - VisibleAbsent request with no matched stored visible row (no-op delete target).
        //   - Hidden/null request with no visible stored row (nothing to preserve or act on).
        //   - Both sides absent entirely (trivially nothing to do).
        // Skip does NOT cover any matched visible stored row: those cases are routed to the
        // decider so VisiblePresent request → Update and VisibleAbsent request → Delete take
        // effect (a Delete that would discard hidden data becomes a clearing Update below).
        // Inconsistent request-side tuples must ALSO reach the decider so they fail
        // closed rather than being silently preserved:
        //   - Hidden/null request paired with a matched visible stored row.
        //   - VisiblePresent request paired with a Hidden stored scope + row (impossible
        //     under a consistent writable profile; the decider narrows "Preserve dominates"
        //     so this tuple throws instead of silently discarding the request's values).
        bool preserveActionable =
            storedScope is { Visibility: ProfileVisibilityKind.Hidden } && storedRowExists;
        bool visiblePresentActionable = requestScope is { Visibility: ProfileVisibilityKind.VisiblePresent };
        bool matchedVisibleStoredActionable =
            storedScope is { Visibility: ProfileVisibilityKind.VisiblePresent } && storedRowExists;

        if (!preserveActionable && !visiblePresentActionable && !matchedVisibleStoredActionable)
        {
            // Fail closed before Skipped: a non-VisiblePresent request scope paired with a
            // buffer that carries submitted profile data or child collection candidates would
            // silently drop those writes. Hidden + carries-data rejected above as a profile
            // creatability rejection; null requestScope + bufferExists already threw the
            // missing-RequestScopeState invariant. Reaching here with carries-data therefore
            // means VisibleAbsent disagreed with the flattener-produced buffer — surface as a
            // typed planner contract mismatch so the executor shapes it as a profile
            // contract-mismatch result instead of letting nested or extension collection
            // writes vanish under the Skipped branch.
            if (BufferCarriesProfileData(tablePlan, buffer))
            {
                throw new ProfilePlannerContractMismatchException(
                    jsonScope: scope,
                    invariantName: "non-visible request scope buffer carries profile data",
                    message: $"Profile separate-table merge for scope '{scope}' on table "
                        + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}': request scope "
                        + $"visibility '{requestScope?.Visibility.ToString() ?? "null"}' would skip, but the "
                        + "flattened buffer carries submitted profile data or collection candidates that "
                        + "would be silently dropped. Synthesizer invariant violated: non-visible request "
                        + "scope buffer carries profile data."
                );
            }
            return SeparateScopeSynthesisResult.Skipped;
        }

        var outcome = _separateTableDecider.Decide(scope, requestScope, storedScope, storedRowExists);

        // Omitting a visible scope clears what the profile shows in it, but data the profile
        // hides must survive. When the stored row, or a collection under it, holds hidden data,
        // keep the row and clear only its visible members, as though the request sent the
        // scope empty. Callers then walk the child collections in normal mode with no request
        // items, which deletes the visible rows and keeps the hidden ones.
        if (outcome is ProfileSeparateTableMergeOutcome.Delete)
        {
            var hiddenRetainingState = TryBuildHiddenRetainingState(
                request,
                tablePlan,
                scopeAddress,
                parentPhysicalIdentityValues,
                requestScope,
                storedScope,
                currentRowProjection,
                resolvedReferenceLookups,
                findChildCollectionScopesWithHiddenRows
            );
            if (hiddenRetainingState is not null)
            {
                return UpdateResult(hiddenRetainingState);
            }
        }

        return outcome switch
        {
            ProfileSeparateTableMergeOutcome.Insert => SeparateScopeSynthesisResult.Table(
                outcome,
                BuildInsertState(tablePlan, parentPhysicalIdentityValues, buffer)
            ),
            ProfileSeparateTableMergeOutcome.Update => UpdateResult(
                BuildUpdateState(
                    request,
                    tablePlan,
                    scopeAddress,
                    parentPhysicalIdentityValues,
                    buffer,
                    scopedRequestNode,
                    requestScope,
                    storedScope,
                    currentRowProjection,
                    resolvedReferenceLookups,
                    requiredObjectMembers,
                    findChildCollectionScopesWithHiddenRows
                )
            ),
            ProfileSeparateTableMergeOutcome.Delete => SeparateScopeSynthesisResult.Table(
                outcome,
                BuildDeleteState(tablePlan, currentRowProjection)
            ),
            ProfileSeparateTableMergeOutcome.Preserve => SeparateScopeSynthesisResult.Table(
                outcome,
                BuildPreserveState(tablePlan, currentRowProjection)
            ),
            ProfileSeparateTableMergeOutcome.RejectCreateDenied => SeparateScopeSynthesisResult.Reject(
                new ProfileCreatabilityRejection(
                    scope,
                    $"Profile forbids creation of new visible scope '{scope}'."
                )
            ),
            _ => throw new InvalidOperationException(
                $"Unhandled ProfileSeparateTableMergeOutcome '{outcome}' for scope '{scope}'."
            ),
        };
    }

    private static SeparateScopeSynthesisResult UpdateResult(SeparateScopeRowState state) =>
        SeparateScopeSynthesisResult.Table(ProfileSeparateTableMergeOutcome.Update, state.TableState) with
        {
            RequiredChildCollectionScopes = state.RequiredChildCollectionScopes,
        };

    /// <summary>
    /// Build the merge state for a separate-table Insert. This intentionally diverges from
    /// <see cref="BuildUpdateState"/>: the buffer values are copied verbatim without running
    /// the per-disposition overlay because create-new has no stored row, which means
    /// <see cref="RootBindingDisposition.HiddenPreserved"/> has no source to preserve from
    /// and <see cref="RootBindingDisposition.ClearOnVisibleAbsent"/> is meaningless (there
    /// is nothing to clear). The flattener already honors the profile's visible request
    /// view, so the buffer values are exactly what should be inserted. The profiled flattener
    /// leaves the non-nullable key-unification check of an extension row to the merge, so the
    /// inserted row is checked here.
    /// </summary>
    private static RelationalWriteMergedTableState BuildInsertState(
        TableWritePlan tablePlan,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        SeparateScopeBuffer? buffer
    )
    {
        var separateScopeBuffer = RequireSeparateScopeBuffer(tablePlan, buffer, "Insert");
        var mergedValues = RewriteSeparateScopeParentKeyParts(
                tablePlan,
                separateScopeBuffer.Values,
                parentPhysicalIdentityValues
            )
            .ToArray();
        foreach (var keyUnificationPlan in tablePlan.KeyUnificationPlans)
        {
            ProfileKeyUnificationGuardrails.ValidateNonNullableCanonical(
                tablePlan,
                keyUnificationPlan,
                ((FlattenedWriteValue.Literal)mergedValues[keyUnificationPlan.CanonicalBindingIndex]).Value
            );
        }
        var comparableValues = RelationalWriteMergeSupport.ProjectComparableValues(tablePlan, mergedValues);
        var mergedRow = new RelationalWriteMergedTableRow(mergedValues, comparableValues);
        return new RelationalWriteMergedTableState(tablePlan, currentRows: [], mergedRows: [mergedRow]);
    }

    /// <summary>
    /// Builds the state that updates a stored row whose scope the request supplies. An object
    /// stored in the row that the request omits keeps the members its schema requires when data
    /// the profile hides keeps it in the stored document (see
    /// <see cref="FindKeptMembersOfOmittedObjects"/>), and so do the child collections it requires.
    /// </summary>
    private SeparateScopeRowState BuildUpdateState(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ScopeInstanceAddress scopeAddress,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        SeparateScopeBuffer? buffer,
        JsonNode? scopedRequestNode,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        CurrentSeparateScopeRowProjection? currentRowProjection,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        RequiredObjectMembers? requiredObjectMembers,
        Func<IReadOnlySet<string>> findChildCollectionScopesWithHiddenRows
    )
    {
        if (currentRowProjection is null)
        {
            throw new InvalidOperationException(
                $"Separate table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}' has no "
                    + "current row projection for profiled Update; expected exactly one."
            );
        }

        var separateScopeBuffer = RequireSeparateScopeBuffer(tablePlan, buffer, "Update");

        if (scopedRequestNode is null)
        {
            // The decider selected Update but the writable request body does not contain
            // the scope's sub-node. This is a contract mismatch between the projected
            // request and the decider — surfaced as a typed planner contract mismatch so
            // the executor shapes it as a profile contract-mismatch result instead of
            // letting it escape as a generic backend exception.
            throw new ProfilePlannerContractMismatchException(
                jsonScope: tablePlan.TableModel.JsonScope.Canonical,
                invariantName: "separate-table Update requires scoped request node",
                message: $"Separate-table Update path for scope '{tablePlan.TableModel.JsonScope.Canonical}' on table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}' requires a scoped request node. "
                    + "The decider selected Update but the request body does not contain the scope — upstream "
                    + "contract violation between the projected request and the decider. "
                    + "Synthesizer invariant violated: separate-table Update requires scoped request node."
            );
        }

        // Collect non-collection descendant inlined scope states once and feed the same
        // envelope to both the classifier and the resolver. A descendant scope whose owner
        // table is this same physical table contributes its own stored hidden-member paths
        // and visibility to bindings on this table, ensuring the matched-row overlay and
        // key-unification resolution honor descendant-scope governance instead of falling
        // through to the direct scope.
        var descendantStates = ProfileSeparateScopeDescendantStates.Collect(
            request.WritePlan,
            tablePlan,
            scopeAddress,
            request.ProfileRequest,
            request.ProfileAppliedContext
        );

        var classification = _separateTableClassifier.Classify(
            request.WritePlan,
            tablePlan,
            scopeAddress,
            requestScope,
            storedScope,
            descendantStates
        );

        if (requiredObjectMembers?.OmittedFrom(scopedRequestNode) is not { } omittedMembers)
        {
            return new SeparateScopeRowState(
                BuildOverlaidState(
                    request,
                    tablePlan,
                    scopeAddress,
                    parentPhysicalIdentityValues,
                    separateScopeBuffer.Values,
                    scopedRequestNode,
                    requestScope,
                    storedScope,
                    currentRowProjection,
                    resolvedReferenceLookups,
                    descendantStates,
                    classification
                ),
                []
            );
        }

        // The hidden data is read from the row's classification before any member is kept, so a
        // kept member never proves hidden data.
        var isKept = FindKeptMembersOfOmittedObjects(
            request.WritePlan,
            tablePlan,
            omittedMembers,
            StoredHiddenValues(classification.BindingsByIndex, currentRowProjection.ProjectedRow.Values),
            findChildCollectionScopesWithHiddenRows(),
            ProfileKeyUnificationCore
                .FindHiddenSeparateTableMembers(tablePlan, requestScope, storedScope, descendantStates)
                .Where(member =>
                    ProfileKeyUnificationCore.IsStoredMemberPresent(
                        member,
                        currentRowProjection.ColumnNameProjection
                    )
                )
        );
        return BuildKeptRowState(
            request,
            tablePlan,
            scopeAddress,
            parentPhysicalIdentityValues,
            separateScopeBuffer.Values,
            scopedRequestNode,
            requestScope,
            storedScope,
            currentRowProjection,
            resolvedReferenceLookups,
            descendantStates,
            classification,
            isKept
        );
    }

    /// <summary>
    /// Decides which members a stored row keeps of the objects stored in it that the request omits,
    /// for a matched collection item or a separate-table scope the request supplies. Such an object
    /// keeps the members its schema requires when it survives in the stored document because it
    /// still holds data the profile hides: a hidden member on the row, a stored hidden key-unified
    /// member, or hidden rows in a collection under it in this row. The survival rule is the one a
    /// kept row applies (see <see cref="KeptRowRequiredMembers"/>), so an omitted object that holds
    /// nothing hidden is still cleared in full. Each row is decided on its own request node (see
    /// <see cref="RequiredObjectMembers.OmittedFrom"/>) and stored data, and a member the request
    /// sends takes its value from the request.
    /// </summary>
    /// <param name="omittedMembers">
    /// The members the schema requires of the table's rows, with the objects this row's request
    /// omits.
    /// </param>
    /// <param name="storedHiddenValues">
    /// The stored value of each binding the profile hides on the row, and null for every other
    /// binding (see <see cref="StoredHiddenValues"/>).
    /// </param>
    /// <param name="childCollectionScopesWithHiddenRows">
    /// The collections directly under this row that hold a hidden row.
    /// </param>
    /// <param name="storedHiddenKeyUnifiedMembers">
    /// The key-unified members the profile hides that are present in the stored row.
    /// </param>
    /// <returns>Whether the member at a table-relative path keeps its stored value.</returns>
    private static Func<string, bool> FindKeptMembersOfOmittedObjects(
        ResourceWritePlan writePlan,
        TableWritePlan tablePlan,
        RequiredObjectMembers omittedMembers,
        FlattenedWriteValue[] storedHiddenValues,
        IReadOnlySet<string> childCollectionScopesWithHiddenRows,
        IEnumerable<KeyUnificationMemberWritePlan> storedHiddenKeyUnifiedMembers
    )
    {
        var keptMembers = new KeptRowRequiredMembers(
            writePlan,
            tablePlan,
            storedHiddenValues,
            omittedMembers.MemberPaths,
            childCollectionScopesWithHiddenRows,
            storedHiddenKeyUnifiedMembers
        );
        return tableRelativePath =>
            keptMembers.IsKept(tableRelativePath)
            && omittedMembers.ObjectPaths.Contains(KeptRowRequiredMembers.ParentPath(tableRelativePath));
    }

    /// <summary>
    /// Returns the stored value of each binding the profile hides, and null for every other
    /// binding: the stored data on a row that keeps an omitted object in the document.
    /// </summary>
    private static FlattenedWriteValue[] StoredHiddenValues(
        ImmutableArray<RootBindingDisposition> dispositions,
        ImmutableArray<FlattenedWriteValue> storedValues
    )
    {
        var hiddenValues = new FlattenedWriteValue[storedValues.Length];
        for (var bindingIndex = 0; bindingIndex < hiddenValues.Length; bindingIndex++)
        {
            hiddenValues[bindingIndex] =
                dispositions[bindingIndex] is RootBindingDisposition.HiddenPreserved
                    ? storedValues[bindingIndex]
                    : new FlattenedWriteValue.Literal(null);
        }
        return hiddenValues;
    }

    /// <summary>
    /// Builds the state that keeps a stored visible row whose scope the request omits, when
    /// deleting the row would discard data the profile hides: a hidden member on the row with
    /// a stored value, or a hidden row in a collection under it. The kept row has its visible
    /// members cleared and its hidden members preserved, as an empty scope in the request
    /// would leave it, except that the members the schema requires keep their stored values
    /// (see <see cref="KeptRowRequiredMembers"/>), and so do the child collections it requires.
    /// Returns <c>null</c> when nothing hidden is stored, so the caller deletes the row.
    /// </summary>
    private SeparateScopeRowState? TryBuildHiddenRetainingState(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ScopeInstanceAddress scopeAddress,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        CurrentSeparateScopeRowProjection? currentRowProjection,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        Func<IReadOnlySet<string>> findChildCollectionScopesWithHiddenRows
    )
    {
        if (currentRowProjection is null)
        {
            return null;
        }

        var omittedRow = ClassifyOmittedScopeRow(
            request,
            tablePlan,
            scopeAddress,
            requestScope,
            storedScope,
            currentRowProjection
        );

        // The row holds hidden data when a binding the profile hides has a stored value, when a
        // hidden key-unified member is stored, or when a child collection holds hidden rows. A
        // stored required value alone never keeps the row.
        var childCollectionScopesWithHiddenRows = findChildCollectionScopesWithHiddenRows();
        if (!omittedRow.HoldsHiddenValues && childCollectionScopesWithHiddenRows.Count == 0)
        {
            return null;
        }

        var keptMembers = new KeptRowRequiredMembers(
            request.WritePlan,
            tablePlan,
            omittedRow.ClearedValues,
            request.RequiredMemberPathsByTableScope is { } pathsByScope
            && pathsByScope.TryGetValue(tablePlan.TableModel.JsonScope.Canonical, out var paths)
                ? paths
                : new HashSet<string>(),
            childCollectionScopesWithHiddenRows,
            omittedRow.StoredHiddenKeyUnifiedMembers
        );

        return BuildKeptRowState(
            request,
            tablePlan,
            scopeAddress,
            parentPhysicalIdentityValues,
            omittedRow.EmptyScopeValues,
            new JsonObject(),
            requestScope,
            storedScope,
            currentRowProjection,
            resolvedReferenceLookups,
            omittedRow.DescendantStates,
            omittedRow.Classification,
            keptMembers.IsKept
        );
    }

    /// <summary>
    /// A stored separate-scope row, classified as the merge classifies it when the request omits
    /// its scope.
    /// </summary>
    /// <param name="EmptyScopeValues">The buffer values the flattener emits for an empty scope.</param>
    /// <param name="ClearedValues">
    /// The row with its visible members cleared and its hidden members preserved, before key
    /// unification.
    /// </param>
    /// <param name="StoredHiddenKeyUnifiedMembers">
    /// The key-unified members the profile hides that are present in the stored row.
    /// </param>
    private sealed record OmittedScopeRow(
        ProfileSeparateScopeDescendantStates DescendantStates,
        ProfileSeparateTableBindingClassification Classification,
        ImmutableArray<FlattenedWriteValue> EmptyScopeValues,
        FlattenedWriteValue[] ClearedValues,
        List<KeyUnificationMemberWritePlan> StoredHiddenKeyUnifiedMembers
    )
    {
        /// <summary>
        /// Whether the row holds data the profile hides on the row itself: a binding the profile
        /// hides with a stored value, or a stored hidden key-unified member, whose value lives in
        /// the shared canonical column. A stored required value alone never counts.
        /// </summary>
        public bool HoldsHiddenValues =>
            StoredHiddenKeyUnifiedMembers.Count > 0 || HiddenBindingsHoldValues();

        private bool HiddenBindingsHoldValues()
        {
            for (var bindingIndex = 0; bindingIndex < ClearedValues.Length; bindingIndex++)
            {
                if (
                    Classification.BindingsByIndex[bindingIndex] is RootBindingDisposition.HiddenPreserved
                    && ClearedValues[bindingIndex] is FlattenedWriteValue.Literal { Value: not null }
                )
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Classifies a stored visible separate-scope row whose scope the request omits, and clears
    /// it as an empty scope in the request would, without running the key-unification resolver,
    /// so its guardrails never judge a temporarily cleared row.
    /// </summary>
    private OmittedScopeRow ClassifyOmittedScopeRow(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ScopeInstanceAddress scopeAddress,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        CurrentSeparateScopeRowProjection currentRowProjection
    )
    {
        var descendantStates = ProfileSeparateScopeDescendantStates.Collect(
            request.WritePlan,
            tablePlan,
            scopeAddress,
            request.ProfileRequest,
            request.ProfileAppliedContext
        );

        var classification = _separateTableClassifier.Classify(
            request.WritePlan,
            tablePlan,
            scopeAddress,
            requestScope,
            storedScope,
            descendantStates
        );

        // Stand in for the buffer the flattener emits for an empty scope: no profile data, and
        // the row's own storage-managed values, which the overlay copies from the buffer.
        var currentValues = currentRowProjection.ProjectedRow.Values;
        var emptyScopeValues = new FlattenedWriteValue[tablePlan.ColumnBindings.Length];
        for (var bindingIndex = 0; bindingIndex < emptyScopeValues.Length; bindingIndex++)
        {
            emptyScopeValues[bindingIndex] = IsProfileDataSource(
                tablePlan.ColumnBindings[bindingIndex].Source
            )
                ? new FlattenedWriteValue.Literal(null)
                : currentValues[bindingIndex];
        }

        var clearedValues = OverlayByDisposition(
            tablePlan,
            [.. emptyScopeValues],
            currentRowProjection.ProjectedRow,
            classification.BindingsByIndex,
            classification.ResolverOwnedBindingIndices
        );
        var storedHiddenKeyUnifiedMembers = ProfileKeyUnificationCore
            .FindHiddenSeparateTableMembers(tablePlan, requestScope, storedScope, descendantStates)
            .Where(member =>
                ProfileKeyUnificationCore.IsStoredMemberPresent(
                    member,
                    currentRowProjection.ColumnNameProjection
                )
            )
            .ToList();

        return new OmittedScopeRow(
            descendantStates,
            classification,
            [.. emptyScopeValues],
            clearedValues,
            storedHiddenKeyUnifiedMembers
        );
    }

    /// <summary>
    /// Builds the merged row once, with each member <paramref name="isKept"/> accepts keeping its
    /// stored value. Kept bindings preserve their stored values, and the resolver evaluates kept
    /// key-unified members as hidden, so it computes and checks the final canonical values from
    /// the stored row. Returns the row with the child collections it keeps as stored.
    /// </summary>
    /// <param name="isKept">
    /// Whether the member at a table-relative path, such as <c>period.beginDate</c>, keeps its
    /// stored value.
    /// </param>
    private SeparateScopeRowState BuildKeptRowState(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ScopeInstanceAddress scopeAddress,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        ImmutableArray<FlattenedWriteValue> bufferValues,
        JsonNode scopedRequestNode,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        CurrentSeparateScopeRowProjection currentRowProjection,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ProfileSeparateScopeDescendantStates descendantStates,
        ProfileSeparateTableBindingClassification classification,
        Func<string, bool> isKept
    )
    {
        var (resolverStoredScope, resolverDescendantStates) = TreatKeptKeyUnifiedMembersAsHidden(
            tablePlan,
            requestScope,
            storedScope,
            descendantStates,
            isKept
        );
        var keptState = BuildOverlaidState(
            request,
            tablePlan,
            scopeAddress,
            parentPhysicalIdentityValues,
            bufferValues,
            scopedRequestNode,
            requestScope,
            resolverStoredScope,
            currentRowProjection,
            resolvedReferenceLookups,
            resolverDescendantStates,
            KeepRequiredBindings(request.WritePlan, tablePlan, classification, isKept)
        );

        return new SeparateScopeRowState(
            keptState,
            FindRequiredChildCollectionScopes(request.WritePlan, tablePlan, isKept)
        );
    }

    /// <summary>
    /// Returns <paramref name="classification"/> with every cleared or visible binding of a member
    /// <paramref name="isKept"/> accepts classified as hidden-preserved, so the overlay copies its
    /// stored value.
    /// </summary>
    private static ProfileSeparateTableBindingClassification KeepRequiredBindings(
        ResourceWritePlan writePlan,
        TableWritePlan tablePlan,
        ProfileSeparateTableBindingClassification classification,
        Func<string, bool> isKept
    )
    {
        var dispositions = classification.BindingsByIndex.ToArray();
        for (var bindingIndex = 0; bindingIndex < dispositions.Length; bindingIndex++)
        {
            if (
                dispositions[bindingIndex]
                    is RootBindingDisposition.ClearOnVisibleAbsent
                        or RootBindingDisposition.VisibleWritable
                && !classification.ResolverOwnedBindingIndices.Contains(bindingIndex)
                && IsProfileDataSource(tablePlan.ColumnBindings[bindingIndex].Source)
                && isKept(
                    ProfileBindingClassificationCore.ResolveTableRelativeGoverningPath(
                        writePlan,
                        tablePlan,
                        bindingIndex
                    )
                )
            )
            {
                dispositions[bindingIndex] = RootBindingDisposition.HiddenPreserved;
            }
        }
        return classification with { BindingsByIndex = [.. dispositions] };
    }

    /// <summary>
    /// Returns the stored scope states the resolver reads, with each kept key-unified member
    /// added to the hidden member paths of the scope that contains it, so the resolver takes
    /// the member's value from the stored row instead of treating it as absent.
    /// </summary>
    private static (
        StoredScopeState? StoredScope,
        ProfileSeparateScopeDescendantStates DescendantStates
    ) TreatKeptKeyUnifiedMembersAsHidden(
        TableWritePlan tablePlan,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        ProfileSeparateScopeDescendantStates descendantStates,
        Func<string, bool> isKept
    )
    {
        var addedPathsByScope = FindKeptKeyUnifiedMemberPathsByScope(
            tablePlan,
            ProfileBindingClassificationCore.BuildCandidateScopeSet(
                requestScope,
                storedScope,
                descendantStates
            ),
            isKept,
            _ => true
        );

        if (addedPathsByScope.Count == 0)
        {
            return (storedScope, descendantStates);
        }

        return (
            storedScope is null ? null : WithAddedHiddenPaths(storedScope, addedPathsByScope),
            descendantStates with
            {
                StoredScopes = descendantStates.StoredScopes.IsDefaultOrEmpty
                    ? descendantStates.StoredScopes
                    :
                    [
                        .. descendantStates.StoredScopes.Select(state =>
                            WithAddedHiddenPaths(state, addedPathsByScope)
                        ),
                    ],
            }
        );
    }

    /// <summary>
    /// Returns, by the scope that contains it, the path relative to that scope of each key-unified
    /// member of <paramref name="tablePlan"/> that <paramref name="isKept"/> accepts, whose
    /// containing scope <paramref name="includeScope"/> accepts.
    /// </summary>
    private static Dictionary<string, List<string>> FindKeptKeyUnifiedMemberPathsByScope(
        TableWritePlan tablePlan,
        ImmutableArray<string> candidateScopes,
        Func<string, bool> isKept,
        Func<string, bool> includeScope
    )
    {
        var tableScope = tablePlan.TableModel.JsonScope.Canonical;
        var addedPathsByScope = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var member in tablePlan.KeyUnificationPlans.SelectMany(plan => plan.MembersInOrder))
        {
            if (!isKept(TableRelativeGoverningPath(tablePlan, member)))
            {
                continue;
            }

            var containingScope = ProfileScopePathHelpers.TryMatchLongestScope(
                ProfileBindingClassificationCore.ToAbsoluteBindingPath(
                    tableScope,
                    member.RelativePath.Canonical
                ),
                candidateScopes
            );
            if (containingScope is null || !includeScope(containingScope))
            {
                continue;
            }

            if (!addedPathsByScope.TryGetValue(containingScope, out var addedPaths))
            {
                addedPaths = [];
                addedPathsByScope[containingScope] = addedPaths;
            }
            addedPaths.Add(
                ProfileScopePathHelpers.StripScopePrefix(
                    ProfileBindingClassificationCore.ToAbsoluteBindingPath(tableScope, GoverningPath(member)),
                    containingScope
                )
            );
        }
        return addedPathsByScope;
    }

    /// <summary>
    /// Returns <paramref name="state"/> with the paths <paramref name="addedPathsByScope"/> lists
    /// for its scope added to its hidden member paths.
    /// </summary>
    private static StoredScopeState WithAddedHiddenPaths(
        StoredScopeState state,
        Dictionary<string, List<string>> addedPathsByScope
    )
    {
        if (!addedPathsByScope.TryGetValue(state.Address.JsonScope, out var addedPaths))
        {
            return state;
        }
        ImmutableArray<string> existingPaths = state.HiddenMemberPaths.IsDefault
            ? []
            : state.HiddenMemberPaths;
        return state with { HiddenMemberPaths = [.. existingPaths, .. addedPaths] };
    }

    /// <summary>
    /// The path that governs a key-unified member: the reference object for a member taken from
    /// a reference, otherwise the member's own path.
    /// </summary>
    private static string GoverningPath(KeyUnificationMemberWritePlan member) =>
        member is KeyUnificationMemberWritePlan.ReferenceDerivedMember referenceDerived
            ? referenceDerived.ReferenceSource.ReferenceObjectPath.Canonical
            : member.RelativePath.Canonical;

    /// <summary>
    /// Returns the governing path of <paramref name="member"/> relative to the table scope.
    /// </summary>
    private static string TableRelativeGoverningPath(
        TableWritePlan tablePlan,
        KeyUnificationMemberWritePlan member
    )
    {
        var tableScope = tablePlan.TableModel.JsonScope.Canonical;
        return ProfileScopePathHelpers.StripScopePrefix(
            ProfileBindingClassificationCore.ToAbsoluteBindingPath(tableScope, GoverningPath(member)),
            tableScope
        );
    }

    /// <summary>
    /// Decides which members the schema requires a kept row to keep. A member is kept when its
    /// parent object requires it and that object survives in the kept row. The table scope always
    /// survives. A nested object survives when it still holds hidden data after clearing, on the
    /// row, in a collection under it or in an extension stored in it that keeps data, or when its
    /// own parent requires it and survives. So an optional object that holds only visible data is
    /// cleared in full, while one kept for its hidden data keeps the members it requires.
    /// </summary>
    private sealed class KeptRowRequiredMembers
    {
        private readonly IReadOnlySet<string> _requiredMemberPaths;
        private readonly List<string> _pathsHoldingHiddenData = [];
        private readonly Dictionary<string, bool> _survivesByObjectPath = new(StringComparer.Ordinal);

        public KeptRowRequiredMembers(
            ResourceWritePlan writePlan,
            TableWritePlan tablePlan,
            FlattenedWriteValue[] clearedValues,
            IReadOnlySet<string> requiredMemberPaths,
            IReadOnlySet<string> childCollectionScopesWithHiddenRows,
            IEnumerable<KeyUnificationMemberWritePlan> storedHiddenKeyUnifiedMembers,
            IEnumerable<string>? extensionScopesKeepingData = null
        )
        {
            _requiredMemberPaths = requiredMemberPaths;

            // Before key unification, the cleared row holds a value only in a binding the
            // profile hides.
            for (var bindingIndex = 0; bindingIndex < clearedValues.Length; bindingIndex++)
            {
                if (
                    IsProfileDataSource(tablePlan.ColumnBindings[bindingIndex].Source)
                    && clearedValues[bindingIndex] is FlattenedWriteValue.Literal { Value: not null }
                )
                {
                    _pathsHoldingHiddenData.Add(
                        ProfileBindingClassificationCore.ResolveTableRelativeGoverningPath(
                            writePlan,
                            tablePlan,
                            bindingIndex
                        )
                    );
                }
            }

            // A stored hidden key-unified member has no binding of its own; its value lives in the
            // shared canonical column.
            _pathsHoldingHiddenData.AddRange(
                storedHiddenKeyUnifiedMembers.Select(member => TableRelativeGoverningPath(tablePlan, member))
            );

            var tableScopePrefix = tablePlan.TableModel.JsonScope.Canonical + ".";
            foreach (var childScope in childCollectionScopesWithHiddenRows)
            {
                if (
                    childScope.StartsWith(tableScopePrefix, StringComparison.Ordinal)
                    && childScope.EndsWith("[*]", StringComparison.Ordinal)
                )
                {
                    _pathsHoldingHiddenData.Add(childScope[tableScopePrefix.Length..^3]);
                }
            }

            // An extension stored in an object of the row, such as $.box._ext.sample, has a
            // table of its own, and readback builds the object around it when its row keeps data.
            _pathsHoldingHiddenData.AddRange(
                (extensionScopesKeepingData ?? [])
                    .Where(extensionScope =>
                        extensionScope.StartsWith(tableScopePrefix, StringComparison.Ordinal)
                    )
                    .Select(extensionScope => extensionScope[tableScopePrefix.Length..])
            );
        }

        /// <summary>
        /// Returns whether the member at <paramref name="tableRelativePath"/>, such as
        /// <c>onBusRoute</c> or <c>period.beginDate</c>, keeps its stored value.
        /// </summary>
        public bool IsKept(string tableRelativePath) =>
            _requiredMemberPaths.Contains(tableRelativePath) && Survives(ParentPath(tableRelativePath));

        private bool Survives(string objectPath)
        {
            if (objectPath.Length == 0)
            {
                return true;
            }

            if (_survivesByObjectPath.TryGetValue(objectPath, out var survives))
            {
                return survives;
            }

            var objectPrefix = objectPath + ".";
            survives =
                _pathsHoldingHiddenData.Exists(path =>
                    path.StartsWith(objectPrefix, StringComparison.Ordinal)
                ) || (_requiredMemberPaths.Contains(objectPath) && Survives(ParentPath(objectPath)));
            _survivesByObjectPath[objectPath] = survives;
            return survives;
        }

        /// <summary>
        /// Returns the path of the object that holds the member at <paramref name="path"/>, or an
        /// empty string for a member of the table scope itself.
        /// </summary>
        public static string ParentPath(string path)
        {
            var lastSeparator = path.LastIndexOf('.');
            return lastSeparator < 0 ? "" : path[..lastSeparator];
        }
    }

    /// <summary>
    /// A merged separate-scope row, with the child collection scopes whose stored rows it keeps
    /// because the schema requires them of what the request omits and hidden data keeps.
    /// </summary>
    private sealed record SeparateScopeRowState(
        RelationalWriteMergedTableState TableState,
        ImmutableArray<string> RequiredChildCollectionScopes
    );

    /// <summary>
    /// Returns the JSON scopes of the collection tables directly under <paramref name="tablePlan"/>,
    /// possibly through an object stored in it, whose stored rows the row keeps because
    /// <paramref name="isKept"/> accepts the collection (see <see cref="KeptRowRequiredMembers"/>).
    /// </summary>
    private static ImmutableArray<string> FindRequiredChildCollectionScopes(
        ResourceWritePlan writePlan,
        TableWritePlan tablePlan,
        Func<string, bool> isKept
    )
    {
        var tableScope = tablePlan.TableModel.JsonScope.Canonical;
        var prefix = tableScope + ".";
        return
        [
            .. writePlan
                .TablePlansInDependencyOrder.Select(plan => plan.TableModel.JsonScope.Canonical)
                .Where(childScope =>
                    childScope.StartsWith(prefix, StringComparison.Ordinal)
                    && childScope.EndsWith("[*]", StringComparison.Ordinal)
                    && !childScope[prefix.Length..^3].Contains("[*]", StringComparison.Ordinal)
                    && isKept(childScope[prefix.Length..^3])
                ),
        ];
    }

    /// <summary>
    /// Overlays <paramref name="bufferValues"/> onto the current row by binding disposition,
    /// resolves key unification against <paramref name="scopedRequestNode"/>, and returns the
    /// current row paired with the merged row.
    /// </summary>
    private RelationalWriteMergedTableState BuildOverlaidState(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan,
        ScopeInstanceAddress scopeAddress,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues,
        ImmutableArray<FlattenedWriteValue> bufferValues,
        JsonNode scopedRequestNode,
        RequestScopeState? requestScope,
        StoredScopeState? storedScope,
        CurrentSeparateScopeRowProjection currentRowProjection,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ProfileSeparateScopeDescendantStates descendantStates,
        ProfileSeparateTableBindingClassification classification
    )
    {
        var projectedCurrentRow = currentRowProjection.ProjectedRow;
        var currentRowByColumnName = currentRowProjection.ColumnNameProjection;

        var mergedValues = OverlayByDisposition(
            tablePlan,
            bufferValues,
            projectedCurrentRow,
            classification.BindingsByIndex,
            classification.ResolverOwnedBindingIndices
        );

        // Separate-table key-unification member paths are production-compiled
        // scope-relative (e.g. "$.memberA" under scope "$._ext.sample"), so the
        // resolver must evaluate them against the table-scoped sub-node of the
        // request body, not the root body.
        var resolverContext = new ProfileSeparateTableKeyUnificationContext(
            WritableRequestBody: scopedRequestNode,
            CurrentRowByColumnName: currentRowByColumnName,
            ResolvedReferenceLookups: resolvedReferenceLookups,
            ProfileRequest: request.ProfileRequest,
            ProfileAppliedContext: request.ProfileAppliedContext
        );

        _separateTableResolver.Resolve(
            tablePlan,
            resolverContext,
            scopeAddress,
            requestScope,
            storedScope,
            descendantStates,
            mergedValues,
            classification.ResolverOwnedBindingIndices
        );

        var valuesWithParentKey = RewriteSeparateScopeParentKeyParts(
            tablePlan,
            mergedValues,
            parentPhysicalIdentityValues
        );
        var comparableValues = RelationalWriteMergeSupport.ProjectComparableValues(
            tablePlan,
            valuesWithParentKey
        );
        var mergedRow = new RelationalWriteMergedTableRow(valuesWithParentKey, comparableValues);
        return new RelationalWriteMergedTableState(tablePlan, [projectedCurrentRow], [mergedRow]);
    }

    private static bool BufferCarriesProfileData(TableWritePlan tablePlan, SeparateScopeBuffer? buffer)
    {
        if (buffer is null)
        {
            return false;
        }

        // The flattener sets HasSubmittedScopeData when the request body actually contained
        // at least one bound property at this scope — which is the only reliable signal that
        // tells "submitted with explicit null fields" apart from a buffer the flattener
        // synthesized for an absent scope under EmitEmptyExtensionBuffers. Relying on
        // FlattenedWriteValue.Literal nullability misses the explicit-null-only case the
        // backend guard is meant to catch as defense-in-depth behind WritableRequestShaper.
        if (buffer.Value.HasSubmittedScopeData)
        {
            return true;
        }

        // CollectionCandidates are only emitted by the flattener for arrays that have
        // request items (RelationalWriteFlattener.MaterializeCollectionCandidates), so a
        // non-empty list is itself proof of submitted profile data at this scope even when
        // every direct scalar/descriptor/reference binding is null. Without this check, a
        // non-visible aligned/root-extension scope carrying only child-collection data would
        // bypass the guard and be silently dropped at the synthesizer's Skipped branch.
        if (!buffer.Value.CollectionCandidates.IsDefaultOrEmpty)
        {
            return true;
        }

        for (var bindingIndex = 0; bindingIndex < tablePlan.ColumnBindings.Length; bindingIndex++)
        {
            if (!IsProfileDataSource(tablePlan.ColumnBindings[bindingIndex].Source))
            {
                continue;
            }

            if (buffer.Value.Values[bindingIndex] is FlattenedWriteValue.Literal { Value: not null })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProfileDataSource(WriteValueSource source) =>
        source
            is WriteValueSource.Scalar
                or WriteValueSource.DescriptorReference
                or WriteValueSource.DocumentReference
                or WriteValueSource.ReferenceDerived;

    private static bool CanProjectPhysicalRowIdentity(TableWritePlan tablePlan) =>
        tablePlan.TableModel.IdentityMetadata.PhysicalRowIdentityColumns.All(columnName =>
            tablePlan.ColumnBindings.Any(binding => binding.Column.ColumnName.Equals(columnName))
        );

    private static ImmutableArray<FlattenedWriteValue> RewriteSeparateScopeParentKeyParts(
        TableWritePlan tablePlan,
        IReadOnlyList<FlattenedWriteValue> values,
        ImmutableArray<FlattenedWriteValue> parentPhysicalIdentityValues
    ) =>
        tablePlan.TableModel.IdentityMetadata.TableKind is DbTableKind.CollectionExtensionScope
            ? RelationalWriteRowHelpers.RewriteParentKeyPartValues(
                tablePlan,
                values,
                parentPhysicalIdentityValues
            )
            : values.ToImmutableArray();

    private static RelationalWriteMergedTableState BuildDeleteState(
        TableWritePlan tablePlan,
        CurrentSeparateScopeRowProjection? currentRowProjection
    )
    {
        if (currentRowProjection is null)
        {
            throw new InvalidOperationException(
                $"Separate table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}' has no "
                    + "current row projection for profiled Delete; expected exactly one."
            );
        }
        var projectedCurrentRow = currentRowProjection.ProjectedRow;
        return new RelationalWriteMergedTableState(tablePlan, [projectedCurrentRow], mergedRows: []);
    }

    /// <summary>
    /// Preserve: emit the current row as an IDENTICAL merged row. Omitting the merged row
    /// would be interpreted by the shared no-profile persister as a non-collection delete
    /// (current + no merged = delete), silently discarding stored hidden data. This is the
    /// critical correctness invariant of the Preserve outcome.
    /// </summary>
    private static RelationalWriteMergedTableState BuildPreserveState(
        TableWritePlan tablePlan,
        CurrentSeparateScopeRowProjection? currentRowProjection
    )
    {
        if (currentRowProjection is null)
        {
            throw new InvalidOperationException(
                $"Separate table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}' has no "
                    + "current row projection for profiled Preserve; expected exactly one."
            );
        }
        var projectedCurrentRow = currentRowProjection.ProjectedRow;
        // Reuse the SAME row instance for both sides so the persister sees identical values
        // and treats the row as unchanged, preserving the stored hidden data.
        return new RelationalWriteMergedTableState(tablePlan, [projectedCurrentRow], [projectedCurrentRow]);
    }

    /// <summary>
    /// Apply the per-binding disposition to compute the merged row values. Skips
    /// resolver-owned bindings (left as default so the resolver can overwrite them).
    /// Shared between the root table and the separate-table Update paths.
    /// </summary>
    private static FlattenedWriteValue[] OverlayByDisposition(
        TableWritePlan tablePlan,
        ImmutableArray<FlattenedWriteValue> bufferValues,
        RelationalWriteMergedTableRow? projectedCurrentRow,
        ImmutableArray<RootBindingDisposition> bindingsByIndex,
        ImmutableHashSet<int> resolverOwnedBindingIndices
    )
    {
        ArgumentNullException.ThrowIfNull(tablePlan);
        ArgumentNullException.ThrowIfNull(resolverOwnedBindingIndices);

        var mergedValues = new FlattenedWriteValue[tablePlan.ColumnBindings.Length];
        for (var bindingIndex = 0; bindingIndex < mergedValues.Length; bindingIndex++)
        {
            if (resolverOwnedBindingIndices.Contains(bindingIndex))
            {
                // Resolver will write; leave a default so the array is fully populated before
                // the resolver call (the resolver overwrites these indices).
                continue;
            }
            switch (bindingsByIndex[bindingIndex])
            {
                case RootBindingDisposition.VisibleWritable:
                case RootBindingDisposition.StorageManaged:
                    mergedValues[bindingIndex] = bufferValues[bindingIndex];
                    break;
                case RootBindingDisposition.HiddenPreserved:
                    if (projectedCurrentRow is null)
                    {
                        throw new InvalidOperationException(
                            $"Table binding at index {bindingIndex} on table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}' "
                                + "classified HiddenPreserved, but no current row is available. "
                                + "Upstream contract violation between classifier and synthesizer."
                        );
                    }
                    mergedValues[bindingIndex] = projectedCurrentRow.Values[bindingIndex];
                    break;
                case RootBindingDisposition.ClearOnVisibleAbsent:
                    mergedValues[bindingIndex] = new FlattenedWriteValue.Literal(null);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unexpected RootBindingDisposition '{bindingsByIndex[bindingIndex]}' "
                            + $"at index {bindingIndex} on table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}'."
                    );
            }
        }
        return mergedValues;
    }

    private static SeparateScopeBuffer RequireSeparateScopeBuffer(
        TableWritePlan tablePlan,
        SeparateScopeBuffer? buffer,
        string outcomeName
    )
    {
        if (buffer is null)
        {
            throw new InvalidOperationException(
                $"Flattened write set does not carry a separate-scope row buffer for table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}' in scope "
                    + $"'{tablePlan.TableModel.JsonScope.Canonical}'. The decider selected {outcomeName} "
                    + "but the flattener produced no matching buffer — upstream contract violation."
            );
        }

        if (!ReferenceEquals(buffer.Value.TableWritePlan, tablePlan))
        {
            throw new InvalidOperationException(
                $"Separate-scope buffer table plan mismatch for scope "
                    + $"'{tablePlan.TableModel.JsonScope.Canonical}'. Expected table "
                    + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}'."
            );
        }

        return buffer.Value;
    }

    private static RootExtensionWriteRowBuffer? TryLocateRootExtensionRow(
        RelationalWriteProfileMergeRequest request,
        TableWritePlan tablePlan
    )
    {
        return request.FlattenedWriteSet.RootRow.RootExtensionRows.FirstOrDefault(row =>
            ReferenceEquals(row.TableWritePlan, tablePlan)
        );
    }

    /// <summary>
    /// Navigate the root writable request body down to the separate-table plan's JSON
    /// scope when that scope is present. The extracted helper accepts a nullable scoped
    /// request node because Delete/Preserve/Skip paths do not require request-body scope
    /// content; the Update path fails closed if the node is absent.
    /// </summary>
    private static JsonNode? TryResolveScopedRequestNode(JsonNode rootBody, TableWritePlan tablePlan)
    {
        return RelationalWriteFlattener.TryGetRelativeLeafNode(
            rootBody,
            tablePlan.TableModel.JsonScope,
            out var scopeNode
        )
            ? scopeNode
            : null;
    }

    // -- Document-reference canonicalization helpers ------------------------

    /// <summary>
    /// Returns the semantic-identity positions backed by a document-reference FK column, paired with the
    /// reference binding metadata needed to resolve Core-emitted natural-key parts to the stored document id.
    /// </summary>
    internal static IReadOnlyList<DocumentReferenceIdentityPart> ResolveDocumentReferenceIdentityParts(
        ResourceWritePlan resourceWritePlan,
        TableWritePlan tablePlan
    )
    {
        var semanticBindings = tablePlan.TableModel.IdentityMetadata.SemanticIdentityBindings;

        if (semanticBindings.Count == 0)
        {
            return [];
        }

        List<DocumentReferenceIdentityPart>? result = null;

        for (var identityIndex = 0; identityIndex < semanticBindings.Count; identityIndex++)
        {
            var semanticBinding = semanticBindings[identityIndex];
            var column = tablePlan.TableModel.Columns.FirstOrDefault(c =>
                c.ColumnName.Equals(semanticBinding.ColumnName)
            );

            if (column?.Kind != ColumnKind.DocumentFk)
            {
                continue;
            }

            result ??= [];
            result.Add(
                ResolveDocumentReferenceIdentityPart(
                    resourceWritePlan,
                    tablePlan,
                    semanticBinding,
                    identityIndex
                )
            );
        }

        return result ?? (IReadOnlyList<DocumentReferenceIdentityPart>)[];
    }

    private static DocumentReferenceIdentityPart ResolveDocumentReferenceIdentityPart(
        ResourceWritePlan resourceWritePlan,
        TableWritePlan tablePlan,
        CollectionSemanticIdentityBinding semanticBinding,
        int identityIndex
    )
    {
        var documentBindings = resourceWritePlan.Model.DocumentReferenceBindings;

        for (var bindingIndex = 0; bindingIndex < documentBindings.Count; bindingIndex++)
        {
            var documentBinding = documentBindings[bindingIndex];

            if (
                !documentBinding.Table.Equals(tablePlan.TableModel.Table)
                || !documentBinding.FkColumn.Equals(semanticBinding.ColumnName)
            )
            {
                continue;
            }

            foreach (var identityBinding in documentBinding.IdentityBindings)
            {
                var relativePath = BuildScopeRelativeCanonical(
                    tablePlan.TableModel.JsonScope,
                    identityBinding.ReferenceJsonPath
                );

                if (
                    string.Equals(
                        relativePath,
                        semanticBinding.RelativePath.Canonical,
                        StringComparison.Ordinal
                    )
                )
                {
                    return new DocumentReferenceIdentityPart(
                        identityIndex,
                        bindingIndex,
                        documentBinding,
                        identityBinding
                    );
                }
            }
        }

        throw new InvalidOperationException(
            $"Document-reference semantic identity binding '{semanticBinding.RelativePath.Canonical}' "
                + $"on table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}' could not be "
                + $"matched to document-reference metadata for FK column '{semanticBinding.ColumnName.Value}'."
        );
    }

    private static string BuildScopeRelativeCanonical(JsonPathExpression jsonScope, JsonPathExpression path)
    {
        var scopeCanonical = jsonScope.Canonical;
        var pathCanonical = path.Canonical;

        if (string.Equals(pathCanonical, scopeCanonical, StringComparison.Ordinal))
        {
            return "$";
        }

        if (string.Equals(scopeCanonical, "$", StringComparison.Ordinal))
        {
            return pathCanonical;
        }

        var scopePrefix = scopeCanonical + ".";

        return pathCanonical.StartsWith(scopePrefix, StringComparison.Ordinal)
            ? "$." + pathCanonical[scopePrefix.Length..]
            : pathCanonical;
    }

    /// <summary>
    /// Replaces request-side document-reference natural-key identity parts with the resolved referenced
    /// document id from the request-cycle reference cache.
    /// </summary>
    internal static ImmutableArray<VisibleRequestCollectionItem> CanonicalizeDocumentReferenceRequestItems(
        ImmutableArray<VisibleRequestCollectionItem> requestItems,
        IReadOnlyList<DocumentReferenceIdentityPart> documentIdentityParts,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups
    )
    {
        if (requestItems.IsDefaultOrEmpty)
        {
            return requestItems;
        }

        var builder = ImmutableArray.CreateBuilder<VisibleRequestCollectionItem>(requestItems.Length);

        foreach (var item in requestItems)
        {
            var ordinalPath = RelationalJsonPathSupport
                .ParseConcretePath(new JsonPath(item.RequestJsonPath))
                .OrdinalPath;
            var canonicalized = CanonicalizeRequestDocumentReferenceIdentityParts(
                item.Address.SemanticIdentityInOrder,
                documentIdentityParts,
                resolvedReferenceLookups,
                ordinalPath
            );

            builder.Add(
                item with
                {
                    Address = item.Address with { SemanticIdentityInOrder = canonicalized },
                }
            );
        }

        return builder.MoveToImmutable();
    }

    private static ImmutableArray<SemanticIdentityPart> CanonicalizeRequestDocumentReferenceIdentityParts(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> documentIdentityParts,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ReadOnlySpan<int> ordinalPath
    )
    {
        ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

        foreach (var documentIdentityPart in documentIdentityParts)
        {
            if (documentIdentityPart.IdentityIndex >= identity.Length)
            {
                continue;
            }

            var part = identity[documentIdentityPart.IdentityIndex];

            if (!part.IsPresent)
            {
                continue;
            }

            var documentId = resolvedReferenceLookups.GetDocumentId(
                documentIdentityPart.BindingIndex,
                ordinalPath
            );

            if (documentId is null)
            {
                continue;
            }

            builder ??= identity.ToBuilder();
            builder[documentIdentityPart.IdentityIndex] = new SemanticIdentityPart(
                part.RelativePath,
                JsonValue.Create(documentId.Value),
                IsPresent: true
            );
        }

        return builder is null ? identity : builder.MoveToImmutable();
    }

    /// <summary>
    /// Replaces stored-side document-reference natural-key identity parts with the stored referenced
    /// document id by matching against the current row projection.
    /// </summary>
    internal static ImmutableArray<VisibleStoredCollectionRow> CanonicalizeDocumentReferenceStoredRows(
        ImmutableArray<VisibleStoredCollectionRow> storedRows,
        IReadOnlyList<DocumentReferenceIdentityPart> documentIdentityParts,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows
    )
    {
        if (storedRows.IsDefaultOrEmpty)
        {
            return storedRows;
        }

        var builder = ImmutableArray.CreateBuilder<VisibleStoredCollectionRow>(storedRows.Length);

        for (var storedRowIndex = 0; storedRowIndex < storedRows.Length; storedRowIndex++)
        {
            var row = storedRows[storedRowIndex];
            var canonicalized = CanonicalizeStoredDocumentReferenceIdentityParts(
                row.Address.SemanticIdentityInOrder,
                documentIdentityParts,
                tablePlan,
                resolvedReferenceLookups,
                currentRows,
                storedRowIndex,
                storedRows.Length
            );

            builder.Add(row with { Address = row.Address with { SemanticIdentityInOrder = canonicalized } });
        }

        return builder.MoveToImmutable();
    }

    private static ImmutableArray<SemanticIdentityPart> CanonicalizeStoredDocumentReferenceIdentityParts(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> documentIdentityParts,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows,
        int storedRowIndex,
        int storedRowsLength
    )
    {
        ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

        foreach (var documentIdentityPart in documentIdentityParts)
        {
            if (documentIdentityPart.IdentityIndex >= identity.Length)
            {
                continue;
            }

            var part = identity[documentIdentityPart.IdentityIndex];

            if (!part.IsPresent)
            {
                continue;
            }

            var documentId = TryResolveDocumentIdFromCurrentRows(
                identity,
                documentIdentityParts,
                documentIdentityPart,
                tablePlan,
                resolvedReferenceLookups,
                currentRows,
                storedRowIndex,
                storedRowsLength
            );

            if (documentId is null)
            {
                throw new InvalidOperationException(
                    $"document reference not resolvable at merge boundary: stored reference "
                        + $"'{documentIdentityPart.Binding.ReferenceObjectPath.Canonical}' for FK column "
                        + $"'{documentIdentityPart.Binding.FkColumn.Value}' on table "
                        + $"'{ProfileBindingClassificationCore.FormatTable(tablePlan)}' could not be "
                        + "matched against current rows. "
                        + "This can happen when the reference natural-key contains a descriptor URI absent "
                        + "from the request-cycle cache, the current rows matching its scalar parts are absent "
                        + "or disagree on the referenced document id, and the current-row count differs from "
                        + "the stored-row count so positional correspondence does not hold. "
                        + $"Current rows count: {currentRows.Length}, stored rows count: {storedRowsLength}, stored row index: {storedRowIndex}."
                );
            }

            builder ??= identity.ToBuilder();
            builder[documentIdentityPart.IdentityIndex] = new SemanticIdentityPart(
                part.RelativePath,
                JsonValue.Create(documentId.Value),
                IsPresent: true
            );
        }

        return builder is null ? identity : builder.MoveToImmutable();
    }

    /// <summary>
    /// Resolves the referenced document id for a stored-side reference natural-key identity
    /// by matching against current rows. Three strategies are tried in order, regardless of
    /// whether the reference natural-key contains scalar parts, descriptor parts, or both:
    ///
    /// <list type="number">
    ///   <item>Full natural-key match: every reference natural-key part (scalar + descriptor)
    ///   must match. Used when the descriptor URI cache holds every descriptor part of the
    ///   stored row's reference natural-key.</item>
    ///   <item>Scalar-parts-only match: when a descriptor URI cache miss makes Strategy 1
    ///   fail, match on the non-DescriptorFk natural-key parts and skip the descriptor parts
    ///   entirely. If every current row the remaining scalar parts match carries the same
    ///   document id in its FK column, that id resolves the reference. Mirrors the Strategy-1
    ///   scalar fallback that <see cref="TryResolveDescriptorIdFromCurrentRows"/> uses for
    ///   direct descriptor identity in the duplicate-scalar/different-descriptor shape.</item>
    ///   <item>Positional fallback: when neither full-match nor scalar-only match yields a
    ///   shared document id, fall back to <c>currentRows[storedRowIndex]</c> when
    ///   <c>currentRows.Length == storedRowsLength</c> (no hidden rows interleaved).</item>
    /// </list>
    ///
    /// <para>Both matches accept several current rows when they agree on the document id
    /// (<see cref="TryGetSharedDocumentId"/>), as sibling items that reference the same
    /// document do.</para>
    ///
    /// <para>Returns <c>null</c> when no strategy resolves; the caller throws.</para>
    /// </summary>
    private static long? TryResolveDocumentIdFromCurrentRows(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> documentIdentityParts,
        DocumentReferenceIdentityPart targetPart,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows,
        int storedRowIndex,
        int storedRowsLength
    )
    {
        if (currentRows.IsDefaultOrEmpty)
        {
            return null;
        }

        var sameReferenceParts = documentIdentityParts
            .Where(part =>
                part.BindingIndex == targetPart.BindingIndex && part.IdentityIndex < identity.Length
            )
            .ToArray();

        // Strategy 1: full natural-key match. Returns null on no match, or when the matching
        // rows disagree on the document id. Sibling items that reference the same document
        // all match and agree on its id. Cache miss on any descriptor part also surfaces
        // here as no-match.
        var fullMatchId = TryResolveByReferenceFullMatch(
            identity,
            sameReferenceParts,
            targetPart,
            tablePlan,
            resolvedReferenceLookups,
            currentRows
        );

        if (fullMatchId is not null)
        {
            return fullMatchId;
        }

        // Strategy 2: scalar-parts-only match. When Strategy 1 fails because a descriptor URI
        // is absent from the request-cycle cache, the remaining scalar parts of the reference
        // natural-key may still identify the document. Skip every DescriptorFk part and
        // match only on the scalar parts; if the matching rows agree on the FK column, use it.
        var scalarMatchId = TryResolveByReferenceScalarMatch(
            identity,
            sameReferenceParts,
            targetPart,
            tablePlan,
            currentRows
        );

        if (scalarMatchId is not null)
        {
            return scalarMatchId;
        }

        // Strategy 3: positional fallback. Safe only when current and stored row counts
        // agree (no hidden rows interleaved) — same fence as the descriptor identity path.
        if (currentRows.Length == storedRowsLength && storedRowIndex < currentRows.Length)
        {
            return TryGetInt64CurrentRowValue(currentRows[storedRowIndex], targetPart.Binding.FkColumn);
        }

        return null;
    }

    /// <summary>
    /// Strategy 1 of <see cref="TryResolveDocumentIdFromCurrentRows"/>: return the document id
    /// in the FK column of every current row that matches every reference natural-key part
    /// (scalar + descriptor) in <paramref name="identity"/>. Returns <c>null</c> when no row
    /// matches, when the matching rows do not agree on one readable id
    /// (<see cref="TryGetSharedDocumentId"/>), or when a stored descriptor URI cannot be
    /// resolved against the request-cycle cache.
    /// </summary>
    private static long? TryResolveByReferenceFullMatch(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> sameReferenceParts,
        DocumentReferenceIdentityPart targetPart,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows
    ) =>
        TryGetSharedDocumentId(
            currentRows.Where(currentRow =>
                DocumentReferenceIdentityPartsMatch(
                    identity,
                    sameReferenceParts,
                    tablePlan,
                    resolvedReferenceLookups,
                    currentRow
                )
            ),
            targetPart.Binding.FkColumn
        );

    /// <summary>
    /// Strategy 2 of <see cref="TryResolveDocumentIdFromCurrentRows"/>: return the document id
    /// in the FK column of every current row that matches every NON-descriptor reference
    /// natural-key part in <paramref name="identity"/>, ignoring any DescriptorFk parts whose
    /// URI may be absent from the request-cycle cache. Returns <c>null</c> when there are no
    /// scalar parts to match on, when no row matches, or when the matching rows do not agree
    /// on one readable id (<see cref="TryGetSharedDocumentId"/>); the caller then falls
    /// through to positional matching.
    /// </summary>
    private static long? TryResolveByReferenceScalarMatch(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> sameReferenceParts,
        DocumentReferenceIdentityPart targetPart,
        TableWritePlan tablePlan,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows
    )
    {
        var scalarParts = sameReferenceParts
            .Select(part =>
                (
                    Part: part,
                    Column: tablePlan.TableModel.Columns.FirstOrDefault(c =>
                        c.ColumnName.Equals(part.IdentityBinding.Column)
                    )
                )
            )
            .Where(scalar => scalar.Column is not null && scalar.Column.Kind != ColumnKind.DescriptorFk)
            .ToArray();

        if (scalarParts.Length == 0)
        {
            return null;
        }

        return TryGetSharedDocumentId(currentRows.Where(AllScalarsMatch), targetPart.Binding.FkColumn);

        bool AllScalarsMatch(CurrentCollectionRowSnapshot currentRow)
        {
            foreach (var (scalarPart, scalarColumn) in scalarParts)
            {
                var storedPart = identity[scalarPart.IdentityIndex];

                if (!storedPart.IsPresent)
                {
                    return false;
                }

                if (
                    !currentRow.CurrentRowByColumnName.TryGetValue(
                        scalarPart.IdentityBinding.Column,
                        out var currentValue
                    )
                )
                {
                    return false;
                }

                var storedJson = storedPart.Value?.ToJsonString() ?? "null";
                var currentJson = CurrentValueJson(scalarColumn, currentValue);

                if (!string.Equals(storedJson, currentJson, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Returns the document id that every row in <paramref name="matchingRows"/> carries in
    /// <paramref name="fkColumn"/>, or <c>null</c> when there is no row, a row's id is missing
    /// or unreadable, or two rows carry different ids. A reference natural key identifies one
    /// document, so rows that match it and agree on the id are not ambiguous: sibling items
    /// that reference the same document match together. Rows that disagree point to
    /// inconsistent data, so the caller falls through to positional pairing or fails closed.
    /// </summary>
    private static long? TryGetSharedDocumentId(
        IEnumerable<CurrentCollectionRowSnapshot> matchingRows,
        DbColumnName fkColumn
    )
    {
        long? sharedDocumentId = null;

        foreach (var matchingRow in matchingRows)
        {
            var documentId = TryGetInt64CurrentRowValue(matchingRow, fkColumn);

            if (documentId is null || (sharedDocumentId is not null && documentId != sharedDocumentId))
            {
                return null;
            }

            sharedDocumentId = documentId;
        }

        return sharedDocumentId;
    }

    private static bool DocumentReferenceIdentityPartsMatch(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> documentIdentityParts,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        CurrentCollectionRowSnapshot currentRow
    )
    {
        foreach (var documentIdentityPart in documentIdentityParts)
        {
            var storedPart = identity[documentIdentityPart.IdentityIndex];

            if (
                !TryBuildStoredDocumentReferenceIdentityJson(
                    storedPart,
                    documentIdentityPart,
                    tablePlan,
                    resolvedReferenceLookups,
                    out var storedJson
                )
            )
            {
                return false;
            }

            if (
                !currentRow.CurrentRowByColumnName.TryGetValue(
                    documentIdentityPart.IdentityBinding.Column,
                    out var currentValue
                )
            )
            {
                return false;
            }

            var currentJson = CurrentValueJson(
                tablePlan.TableModel.Columns.FirstOrDefault(c =>
                    c.ColumnName.Equals(documentIdentityPart.IdentityBinding.Column)
                ),
                currentValue
            );

            if (!string.Equals(storedJson, currentJson, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryBuildStoredDocumentReferenceIdentityJson(
        SemanticIdentityPart storedPart,
        DocumentReferenceIdentityPart documentIdentityPart,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        out string storedJson
    )
    {
        storedJson = "null";

        if (!storedPart.IsPresent)
        {
            return false;
        }

        var column = tablePlan.TableModel.Columns.FirstOrDefault(c =>
            c.ColumnName.Equals(documentIdentityPart.IdentityBinding.Column)
        );

        if (column?.Kind != ColumnKind.DescriptorFk)
        {
            storedJson = storedPart.Value?.ToJsonString() ?? "null";
            return true;
        }

        if (storedPart.Value is JsonValue jsonValue && jsonValue.TryGetValue<int>(out var descriptorId))
        {
            storedJson = JsonValue.Create(descriptorId)?.ToJsonString() ?? "null";
            return true;
        }

        var uri = storedPart.Value?.ToString();

        if (
            string.IsNullOrEmpty(uri)
            || column.TargetResource is null
            || !resolvedReferenceLookups.TryGetDescriptorIdByUri(
                column.TargetResource.Value,
                uri,
                out descriptorId
            )
        )
        {
            return false;
        }

        storedJson = JsonValue.Create(descriptorId)?.ToJsonString() ?? "null";
        return true;
    }

    /// <summary>
    /// The JSON form a current row's column value takes in the stored document, which stored
    /// identities come from, through the conversion reconstitution applies to a hydrated row. So a
    /// decimal(9,2) column that hydrates 1.50 stands for the stored 1.5, and a SQL Server datetime2
    /// that hydrates 2026-12-09T12:00:00 with no kind stands for the stored 2026-12-09T12:00:00Z.
    /// The stored side resolves a descriptor member's URI to its id, so a descriptor column keeps
    /// the id it hydrates, and a column the table model lacks keeps its raw value.
    /// </summary>
    private static string CurrentValueJson(DbColumnModel? column, object? value) =>
        value switch
        {
            null => "null",
            _ when column is { Kind: not ColumnKind.DescriptorFk, ScalarType: { } scalarType } =>
                DocumentReconstituter.ConvertToJsonValue(value, scalarType).ToJsonString(),
            _ => JsonValue.Create(value)?.ToJsonString() ?? "null",
        };

    private static long? TryGetInt64CurrentRowValue(
        CurrentCollectionRowSnapshot currentRow,
        DbColumnName columnName
    )
    {
        if (!currentRow.CurrentRowByColumnName.TryGetValue(columnName, out var value) || value is null)
        {
            return null;
        }

        if (value is long longValue)
        {
            return longValue;
        }

        try
        {
            return Convert.ToInt64(value);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    internal sealed record DocumentReferenceIdentityPart(
        int IdentityIndex,
        int BindingIndex,
        DocumentReferenceBinding Binding,
        ReferenceIdentityBinding IdentityBinding
    );

    // ── Descriptor-URI canonicalization helpers ────────────────────────────

    /// <summary>
    /// Rewrites each request-side ancestor collection instance whose semantic identity equals exactly
    /// one visible stored row of the same scope and (already aligned) ancestor chain under the table's
    /// <see cref="CollectionSemanticIdentityEquality.PresenceAware"/> equality, but not byte for byte,
    /// to that stored row's identity. Applies to the parent addresses of
    /// <see cref="ProfileAppliedWriteRequest.VisibleRequestCollectionItems"/> and to the addresses of
    /// <see cref="ProfileAppliedWriteRequest.RequestScopeStates"/>.
    /// </summary>
    /// <remarks>
    /// <para>The planner matches a request item to a stored row under the identity comparer, and the
    /// walker then recurses into the matched row with the stored identity. Without this alignment every
    /// request-side entry under a parent the request names in another spelling would be keyed by the
    /// request spelling and fail closed as an orphan or a missing scope state.</para>
    /// <para>Both sides are Core-emitted raw forms, so the comparison mirrors what the planner sees after
    /// canonicalization. A descriptor URI compares by the descriptor id
    /// <paramref name="resolvedReferenceLookups"/> resolves it to, falling back to its text. A
    /// reference natural key compares by the document id it resolves to, as the planner matches it: the
    /// request item that is the ancestor gives the request side's id, and the
    /// <paramref name="currentState"/> row whose natural-key columns hold the stored row's values gives
    /// the stored side's. Two spellings the database resolves to one document, such as Straße and
    /// Strasse under the SQL Server identity collation, therefore compare equal although they differ by
    /// more than letter case, as do 1.50 and 1.5 for a decimal member. The stored identity holds each
    /// member as reconstitution writes it, so the natural-key columns of a current row are read through
    /// the same conversion: a decimal(9,2) column that hydrates 1.50 stands for the stored 1.5, and a
    /// SQL Server datetime2 that hydrates with no kind stands for the stored UTC value with a Z. A
    /// natural key that resolves on neither side compares as the reference identity column it is
    /// stored in, and one that resolves on only one side matches no stored row.</para>
    /// <para>A table is aligned when a member compares as a column flagged for the SQL Server identity
    /// collation, when a member is a descriptor, whose URI both engines resolve without regard to
    /// letter case, or when a member is part of a reference, which both engines match by the document
    /// it resolves to, whatever the type of its natural-key members. A table with a descriptor member
    /// but no reference or flagged member, on either engine, is aligned through its descriptor
    /// members alone; its other members compare exactly. A request item's own identity is not
    /// rewritten: the planner matches it and the overlay keeps the stored values. The visible stored
    /// rows of a scope are indexed on its first lookup, so an ancestor is found without comparing it
    /// with every stored row.</para>
    /// </remarks>
    internal static ProfileAppliedWriteRequest AlignRequestAncestorsToStoredIdentities(
        ProfileAppliedWriteRequest profileRequest,
        ProfileAppliedWriteContext? profileAppliedContext,
        ResourceWritePlan writePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        RelationalWriteCurrentState? currentState
    )
    {
        if (
            profileAppliedContext is null
            || profileAppliedContext.VisibleStoredCollectionRows.IsDefaultOrEmpty
        )
        {
            return profileRequest;
        }

        var alignmentByJsonScope = new Dictionary<string, AncestorAlignmentScope>(StringComparer.Ordinal);

        foreach (var tablePlan in writePlan.TablePlansInDependencyOrder)
        {
            if (tablePlan.CollectionMergePlan is null)
            {
                continue;
            }

            var alignment = AncestorAlignmentScope.For(tablePlan, writePlan);

            if (
                alignment.Equality.HasCaseInsensitiveMembers
                || alignment.DescriptorMembers.Count > 0
                || alignment.References.Count > 0
            )
            {
                alignmentByJsonScope[tablePlan.TableModel.JsonScope.Canonical] = alignment;
            }
        }

        if (alignmentByJsonScope.Count == 0)
        {
            return profileRequest;
        }

        var index = new AncestorAlignmentIndex(
            alignmentByJsonScope,
            profileRequest.VisibleRequestCollectionItems,
            profileAppliedContext.VisibleStoredCollectionRows,
            currentState,
            resolvedReferenceLookups
        );

        ScopeInstanceAddress Align(ScopeInstanceAddress address)
        {
            var ancestors = address.AncestorCollectionInstances;

            if (ancestors.IsDefaultOrEmpty)
            {
                return address;
            }

            ImmutableArray<AncestorCollectionInstance>.Builder? builder = null;

            for (var i = 0; i < ancestors.Length; i++)
            {
                var ancestor = ancestors[i];

                if (!alignmentByJsonScope.TryGetValue(ancestor.JsonScope, out var alignment))
                {
                    continue;
                }

                var alignedPrefix = builder is null ? ancestors[..i] : builder.ToImmutable()[..i];

                if (
                    !index.TryFindStoredIdentity(alignment, ancestor, alignedPrefix, out var storedIdentity)
                    || ScopeInstanceAddressComparer.SemanticIdentityEquals(
                        storedIdentity,
                        ancestor.SemanticIdentityInOrder
                    )
                )
                {
                    continue;
                }

                builder ??= ancestors.ToBuilder();
                builder[i] = new AncestorCollectionInstance(ancestor.JsonScope, storedIdentity);
            }

            return builder is null
                ? address
                : new ScopeInstanceAddress(address.JsonScope, builder.MoveToImmutable());
        }

        var alignedItems = profileRequest.VisibleRequestCollectionItems.Select(item =>
        {
            var alignedParent = Align(item.Address.ParentAddress);

            return ReferenceEquals(alignedParent, item.Address.ParentAddress)
                ? item
                : item with
                {
                    Address = item.Address with { ParentAddress = alignedParent },
                };
        });
        var alignedScopeStates = profileRequest.RequestScopeStates.Select(state =>
        {
            var alignedAddress = Align(state.Address);

            return ReferenceEquals(alignedAddress, state.Address)
                ? state
                : state with
                {
                    Address = alignedAddress,
                };
        });

        return profileRequest with
        {
            VisibleRequestCollectionItems = [.. alignedItems],
            RequestScopeStates = [.. alignedScopeStates],
        };
    }

    /// <summary>
    /// The members of one reference that a collection's semantic identity holds, with the document id
    /// column the reference is stored in.
    /// </summary>
    private sealed record AncestorAlignmentReference(
        int BindingIndex,
        DbColumnName DocumentIdColumn,
        IReadOnlyList<DocumentReferenceIdentityPart> Members
    );

    /// <summary>
    /// How <see cref="AlignRequestAncestorsToStoredIdentities"/> compares the raw semantic identities of
    /// one collection scope: descriptor members compare by resolved descriptor id, reference members by
    /// the document id they resolve to, and any member left unresolved as the column its value is
    /// stored in (the reference identity column for a document-reference natural-key member).
    /// </summary>
    private sealed record AncestorAlignmentScope(
        TableWritePlan TablePlan,
        CollectionSemanticIdentityEquality Equality,
        IReadOnlyList<(int IdentityIndex, QualifiedResourceName DescriptorResource)> DescriptorMembers,
        IReadOnlyList<AncestorAlignmentReference> References
    )
    {
        public string JsonScope => TablePlan.TableModel.JsonScope.Canonical;

        public static AncestorAlignmentScope For(TableWritePlan tablePlan, ResourceWritePlan writePlan)
        {
            DbColumnModel[] memberColumns =
            [
                .. tablePlan.CollectionMergePlan!.SemanticIdentityBindings.Select(binding =>
                    tablePlan.ColumnBindings[binding.BindingIndex].Column
                ),
            ];
            var referenceParts = ResolveDocumentReferenceIdentityParts(writePlan, tablePlan);

            foreach (var part in referenceParts)
            {
                var identityColumn = tablePlan.TableModel.Columns.FirstOrDefault(column =>
                    column.ColumnName.Equals(part.IdentityBinding.Column)
                );

                if (identityColumn is not null && part.IdentityIndex < memberColumns.Length)
                {
                    memberColumns[part.IdentityIndex] = identityColumn;
                }
            }

            List<(int, QualifiedResourceName)> descriptorMembers = [];

            for (var index = 0; index < memberColumns.Length; index++)
            {
                if (memberColumns[index] is { Kind: ColumnKind.DescriptorFk, TargetResource: { } resource })
                {
                    descriptorMembers.Add((index, resource));
                }
            }

            AncestorAlignmentReference[] references =
            [
                .. referenceParts
                    .GroupBy(part => part.BindingIndex)
                    .Select(group => new AncestorAlignmentReference(
                        group.Key,
                        group.First().Binding.FkColumn,
                        [.. group]
                    )),
            ];

            return new AncestorAlignmentScope(
                tablePlan,
                CollectionSemanticIdentityEquality.ForMemberColumns(memberColumns),
                descriptorMembers,
                references
            );
        }

        /// <summary>
        /// The request-side canonical form of <paramref name="identity"/>: descriptor members resolved,
        /// and each reference whose request occurrence at <paramref name="ordinalPath"/> resolved
        /// replaced by its document id.
        /// </summary>
        public ImmutableArray<SemanticIdentityPart> CanonicalizeRequestIdentity(
            ImmutableArray<SemanticIdentityPart> identity,
            FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
            ReadOnlySpan<int> ordinalPath
        )
        {
            var canonical = ResolveDescriptorMembers(identity, resolvedReferenceLookups);
            ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

            foreach (var reference in References)
            {
                var documentId = resolvedReferenceLookups.GetDocumentId(reference.BindingIndex, ordinalPath);

                if (documentId is not null)
                {
                    builder ??= canonical.ToBuilder();
                    ReplaceWithDocumentId(builder, identity, reference, documentId.Value);
                }
            }

            return builder is null ? canonical : builder.MoveToImmutable();
        }

        /// <summary>
        /// The stored-side canonical form of <paramref name="identity"/>: descriptor members resolved,
        /// and each reference whose stored natural key <paramref name="documentIdByNaturalKey"/> maps
        /// to exactly one document id replaced by that id.
        /// </summary>
        public ImmutableArray<SemanticIdentityPart> CanonicalizeStoredIdentity(
            ImmutableArray<SemanticIdentityPart> identity,
            FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
            IReadOnlyDictionary<(int BindingIndex, string NaturalKey), long?> documentIdByNaturalKey
        )
        {
            var canonical = ResolveDescriptorMembers(identity, resolvedReferenceLookups);
            ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

            foreach (var reference in References)
            {
                if (
                    TryBuildStoredNaturalKey(
                        identity,
                        reference,
                        resolvedReferenceLookups,
                        out var naturalKey
                    )
                    && documentIdByNaturalKey.TryGetValue((reference.BindingIndex, naturalKey), out var id)
                    && id is { } documentId
                )
                {
                    builder ??= canonical.ToBuilder();
                    ReplaceWithDocumentId(builder, identity, reference, documentId);
                }
            }

            return builder is null ? canonical : builder.MoveToImmutable();
        }

        /// <summary>
        /// Joins the JSON of a reference's natural-key members, in member order, into one lookup key.
        /// Stored identities and current rows both build their keys with it, from the member JSON
        /// the stored document holds.
        /// </summary>
        public static string JoinNaturalKey(IEnumerable<string> memberJson) =>
            string.Join(NaturalKeySeparator, memberJson);

        // A control character is escaped in JSON text, so it cannot occur inside a member's JSON.
        private const char NaturalKeySeparator = '\u001F';

        private bool TryBuildStoredNaturalKey(
            ImmutableArray<SemanticIdentityPart> identity,
            AncestorAlignmentReference reference,
            FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
            out string naturalKey
        )
        {
            var memberJson = new string[reference.Members.Count];

            for (var index = 0; index < memberJson.Length; index++)
            {
                var member = reference.Members[index];

                if (
                    member.IdentityIndex >= identity.Length
                    || !TryBuildStoredDocumentReferenceIdentityJson(
                        identity[member.IdentityIndex],
                        member,
                        TablePlan,
                        resolvedReferenceLookups,
                        out memberJson[index]
                    )
                )
                {
                    naturalKey = string.Empty;
                    return false;
                }
            }

            naturalKey = JoinNaturalKey(memberJson);
            return true;
        }

        private static void ReplaceWithDocumentId(
            ImmutableArray<SemanticIdentityPart>.Builder builder,
            ImmutableArray<SemanticIdentityPart> identity,
            AncestorAlignmentReference reference,
            long documentId
        )
        {
            foreach (var identityIndex in reference.Members.Select(member => member.IdentityIndex))
            {
                if (identityIndex < identity.Length && identity[identityIndex].IsPresent)
                {
                    builder[identityIndex] = new SemanticIdentityPart(
                        identity[identityIndex].RelativePath,
                        JsonValue.Create(documentId),
                        IsPresent: true
                    );
                }
            }
        }

        /// <summary>
        /// Replaces each descriptor URI member that <paramref name="resolvedReferenceLookups"/> resolves
        /// with its descriptor id, so two spellings of one descriptor compare equal.
        /// </summary>
        public ImmutableArray<SemanticIdentityPart> ResolveDescriptorMembers(
            ImmutableArray<SemanticIdentityPart> identity,
            FlatteningResolvedReferenceLookupSet resolvedReferenceLookups
        )
        {
            ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

            foreach (var (identityIndex, descriptorResource) in DescriptorMembers)
            {
                if (identityIndex >= identity.Length)
                {
                    continue;
                }

                var part = identity[identityIndex];

                if (
                    part.Value is JsonValue value
                    && value.TryGetValue<string>(out var uri)
                    && !string.IsNullOrWhiteSpace(uri)
                    && resolvedReferenceLookups.TryGetDescriptorIdByUri(
                        descriptorResource,
                        uri,
                        out var descriptorId
                    )
                )
                {
                    builder ??= identity.ToBuilder();
                    builder[identityIndex] = part with { Value = JsonValue.Create(descriptorId) };
                }
            }

            return builder is null ? identity : builder.MoveToImmutable();
        }
    }

    /// <summary>
    /// The lookups <see cref="AlignRequestAncestorsToStoredIdentities"/> makes for one request, each built
    /// once: the request-side canonical identities of the request items in reference-keyed scopes, and,
    /// for each aligned scope on its first lookup, its visible stored rows keyed by parent ancestor chain
    /// and canonical identity. A key two stored rows share is ambiguous and aligns nothing.
    /// </summary>
    private sealed class AncestorAlignmentIndex(
        IReadOnlyDictionary<string, AncestorAlignmentScope> alignmentByJsonScope,
        ImmutableArray<VisibleRequestCollectionItem> requestItems,
        ImmutableArray<VisibleStoredCollectionRow> storedRows,
        RelationalWriteCurrentState? currentState,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups
    )
    {
        private Dictionary<
            (string JsonScope, ImmutableArray<SemanticIdentityPart> Identity),
            ImmutableArray<SemanticIdentityPart>
        >? _requestIdentities;
        private readonly Dictionary<
            string,
            Dictionary<StoredAncestorKey, ImmutableArray<SemanticIdentityPart>?>
        > _storedIdentitiesByScope = new(StringComparer.Ordinal);

        public bool TryFindStoredIdentity(
            AncestorAlignmentScope alignment,
            AncestorCollectionInstance ancestor,
            ImmutableArray<AncestorCollectionInstance> alignedParentChain,
            out ImmutableArray<SemanticIdentityPart> storedIdentity
        )
        {
            var key = new StoredAncestorKey(
                alignedParentChain,
                RequestIdentity(alignment, ancestor.SemanticIdentityInOrder)
            );

            if (StoredIdentities(alignment).TryGetValue(key, out var match) && match is { } identity)
            {
                storedIdentity = identity;
                return true;
            }

            storedIdentity = default;
            return false;
        }

        // A request ancestor is the request item it names, so that item's resolved references give its
        // document ids. An ancestor no request item names, or a scope with no reference, keeps its text.
        private ImmutableArray<SemanticIdentityPart> RequestIdentity(
            AncestorAlignmentScope alignment,
            ImmutableArray<SemanticIdentityPart> identity
        )
        {
            if (alignment.References.Count == 0)
            {
                return alignment.ResolveDescriptorMembers(identity, resolvedReferenceLookups);
            }

            _requestIdentities ??= BuildRequestIdentities();

            return _requestIdentities.TryGetValue((alignment.JsonScope, identity), out var canonical)
                ? canonical
                : alignment.ResolveDescriptorMembers(identity, resolvedReferenceLookups);
        }

        private Dictionary<
            (string JsonScope, ImmutableArray<SemanticIdentityPart> Identity),
            ImmutableArray<SemanticIdentityPart>
        > BuildRequestIdentities()
        {
            var result = new Dictionary<
                (string JsonScope, ImmutableArray<SemanticIdentityPart> Identity),
                ImmutableArray<SemanticIdentityPart>
            >(RequestIdentityKeyComparer.Instance);

            foreach (var item in requestItems)
            {
                var address = item.Address;

                if (
                    !alignmentByJsonScope.TryGetValue(address.JsonScope, out var alignment)
                    || alignment.References.Count == 0
                    || result.ContainsKey((address.JsonScope, address.SemanticIdentityInOrder))
                )
                {
                    continue;
                }

                var ordinalPath = RelationalJsonPathSupport
                    .ParseConcretePath(new JsonPath(item.RequestJsonPath))
                    .OrdinalPath;

                result[(address.JsonScope, address.SemanticIdentityInOrder)] =
                    alignment.CanonicalizeRequestIdentity(
                        address.SemanticIdentityInOrder,
                        resolvedReferenceLookups,
                        ordinalPath
                    );
            }

            return result;
        }

        private Dictionary<StoredAncestorKey, ImmutableArray<SemanticIdentityPart>?> StoredIdentities(
            AncestorAlignmentScope alignment
        )
        {
            if (_storedIdentitiesByScope.TryGetValue(alignment.JsonScope, out var existing))
            {
                return existing;
            }

            var documentIdByNaturalKey = DocumentIdByNaturalKey(alignment);
            var result = new Dictionary<StoredAncestorKey, ImmutableArray<SemanticIdentityPart>?>(
                new StoredAncestorKeyComparer(alignment.Equality.PresenceAware)
            );

            foreach (var address in storedRows.Select(storedRow => storedRow.Address))
            {
                if (!string.Equals(address.JsonScope, alignment.JsonScope, StringComparison.Ordinal))
                {
                    continue;
                }

                var key = new StoredAncestorKey(
                    address.ParentAddress.AncestorCollectionInstances,
                    alignment.CanonicalizeStoredIdentity(
                        address.SemanticIdentityInOrder,
                        resolvedReferenceLookups,
                        documentIdByNaturalKey
                    )
                );

                if (!result.TryAdd(key, address.SemanticIdentityInOrder))
                {
                    result[key] = null;
                }
            }

            _storedIdentitiesByScope[alignment.JsonScope] = result;
            return result;
        }

        // Maps the natural key each current row of the scope's table stores for a reference to the
        // document id it stores beside it. A row keeps the spelling of the write that last matched it,
        // so one document can appear under several spellings, but no spelling maps to two documents
        // unless the rows disagree, and then that spelling resolves to nothing.
        private Dictionary<(int BindingIndex, string NaturalKey), long?> DocumentIdByNaturalKey(
            AncestorAlignmentScope alignment
        )
        {
            Dictionary<(int BindingIndex, string NaturalKey), long?> result = [];
            var table = alignment.TablePlan.TableModel.Table;
            var hydrated = currentState?.TableRowsInDependencyOrder.FirstOrDefault(rows =>
                rows.TableModel.Table.Equals(table)
            );

            if (alignment.References.Count == 0 || hydrated is null)
            {
                return result;
            }

            var columns = hydrated.TableModel.Columns;

            foreach (var reference in alignment.References)
            {
                var documentIdOrdinal = ColumnOrdinal(columns, reference.DocumentIdColumn);
                int[] memberOrdinals =
                [
                    .. reference.Members.Select(member =>
                        ColumnOrdinal(columns, member.IdentityBinding.Column)
                    ),
                ];

                if (documentIdOrdinal < 0 || Array.Exists(memberOrdinals, ordinal => ordinal < 0))
                {
                    continue;
                }

                foreach (var row in hydrated.Rows)
                {
                    if (ReadDocumentId(row[documentIdOrdinal]) is not { } documentId)
                    {
                        continue;
                    }

                    var key = (
                        reference.BindingIndex,
                        AncestorAlignmentScope.JoinNaturalKey(
                            memberOrdinals.Select(ordinal => CurrentValueJson(columns[ordinal], row[ordinal]))
                        )
                    );

                    if (!result.TryAdd(key, documentId) && result[key] != documentId)
                    {
                        result[key] = null;
                    }
                }
            }

            return result;
        }

        private static int ColumnOrdinal(IReadOnlyList<DbColumnModel> columns, DbColumnName columnName)
        {
            for (var ordinal = 0; ordinal < columns.Count; ordinal++)
            {
                if (columns[ordinal].ColumnName.Equals(columnName))
                {
                    return ordinal;
                }
            }

            return -1;
        }

        private static long? ReadDocumentId(object? value) =>
            value switch
            {
                null => null,
                long documentId => documentId,
                int documentId => documentId,
                _ => null,
            };
    }

    /// <summary>
    /// A visible stored row's parent ancestor chain and canonical semantic identity.
    /// </summary>
    private readonly record struct StoredAncestorKey(
        ImmutableArray<AncestorCollectionInstance> ParentChain,
        ImmutableArray<SemanticIdentityPart> Identity
    );

    /// <summary>
    /// Compares <see cref="StoredAncestorKey"/> values: the parent chains byte for byte, and the
    /// identities under the scope's equality.
    /// </summary>
    private sealed class StoredAncestorKeyComparer(
        IEqualityComparer<ImmutableArray<SemanticIdentityPart>> identityComparer
    ) : IEqualityComparer<StoredAncestorKey>
    {
        public bool Equals(StoredAncestorKey x, StoredAncestorKey y) =>
            AncestorChainsEqual(x.ParentChain, y.ParentChain)
            && identityComparer.Equals(x.Identity, y.Identity);

        public int GetHashCode(StoredAncestorKey key)
        {
            HashCode hashCode = new();

            if (!key.ParentChain.IsDefault)
            {
                foreach (var ancestor in key.ParentChain)
                {
                    hashCode.Add(ancestor.JsonScope, StringComparer.Ordinal);
                    AddIdentity(ref hashCode, ancestor.SemanticIdentityInOrder);
                }
            }

            hashCode.Add(identityComparer.GetHashCode(key.Identity));
            return hashCode.ToHashCode();
        }

        private static bool AncestorChainsEqual(
            ImmutableArray<AncestorCollectionInstance> left,
            ImmutableArray<AncestorCollectionInstance> right
        )
        {
            var leftLength = left.IsDefault ? 0 : left.Length;
            var rightLength = right.IsDefault ? 0 : right.Length;

            if (leftLength != rightLength)
            {
                return false;
            }

            for (var i = 0; i < leftLength; i++)
            {
                if (
                    !string.Equals(left[i].JsonScope, right[i].JsonScope, StringComparison.Ordinal)
                    || !ScopeInstanceAddressComparer.SemanticIdentityEquals(
                        left[i].SemanticIdentityInOrder,
                        right[i].SemanticIdentityInOrder
                    )
                )
                {
                    return false;
                }
            }

            return true;
        }

        private static void AddIdentity(ref HashCode hashCode, ImmutableArray<SemanticIdentityPart> identity)
        {
            if (identity.IsDefault)
            {
                return;
            }

            foreach (var part in identity)
            {
                hashCode.Add(part.RelativePath, StringComparer.Ordinal);
                hashCode.Add(part.IsPresent);
                hashCode.Add(part.Value?.ToJsonString(), StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Compares a request item's scope and raw semantic identity byte for byte.
    /// </summary>
    private sealed class RequestIdentityKeyComparer
        : IEqualityComparer<(string JsonScope, ImmutableArray<SemanticIdentityPart> Identity)>
    {
        public static RequestIdentityKeyComparer Instance { get; } = new();

        private static readonly IEqualityComparer<ImmutableArray<SemanticIdentityPart>> _identity =
            CollectionSemanticIdentityEquality.Ordinal.PresenceAware;

        public bool Equals(
            (string JsonScope, ImmutableArray<SemanticIdentityPart> Identity) x,
            (string JsonScope, ImmutableArray<SemanticIdentityPart> Identity) y
        ) =>
            string.Equals(x.JsonScope, y.JsonScope, StringComparison.Ordinal)
            && _identity.Equals(x.Identity, y.Identity);

        public int GetHashCode((string JsonScope, ImmutableArray<SemanticIdentityPart> Identity) key) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(key.JsonScope),
                _identity.GetHashCode(key.Identity)
            );
    }

    /// <summary>
    /// Rewrites each ancestor's <see cref="AncestorCollectionInstance.SemanticIdentityInOrder"/>
    /// in <paramref name="address"/> so descriptor-URI parts are replaced by their resolved
    /// Int32 ids and document-reference natural-key parts are replaced by their resolved
    /// document ids. This makes ancestor-keyed index lookups (built at walker construction
    /// from raw Core-emitted addresses) symmetric with recursion-side lookup keys (which the
    /// walker constructs from already-canonicalized current row identities).
    /// </summary>
    /// <remarks>
    /// <para>For each ancestor, this helper looks up the ancestor's scope's
    /// <see cref="TableWritePlan"/> via <paramref name="tablePlanByJsonScope"/>, then applies
    /// the same descriptor-URI / document-reference canonicalization logic that the per-row
    /// helpers (<see cref="CanonicalizeRequestDocumentReferenceIdentityParts"/>,
    /// <see cref="CanonicalizeIdentityParts"/>) use for the row's own identity.</para>
    ///
    /// <para>Document-reference parts resolve before descriptor parts, as the walker's
    /// <c>CanonicalizeStoredRowIdentities</c> does for a row's own identity, so a descriptor
    /// that falls back to matching current rows compares resolved document ids rather than
    /// reference natural keys. For descriptor parts, the URI cache
    /// (<see cref="FlatteningResolvedReferenceLookupSet.TryGetDescriptorIdByUri"/>) is the
    /// primary resolution path. URIs absent from the cache fall back to the current rows of
    /// the ancestor's parent partition (<paramref name="currentRowsByJsonScopeAndParent"/>):
    /// a unique row whose semantic identity matches all non-descriptor parts supplies its
    /// descriptor id at the same index position, and otherwise the ancestor pairs with the
    /// current row at its stored position when the partition's visible stored and current
    /// row counts agree. Positional pairing locates the ancestor by Core's raw identity.</para>
    ///
    /// <para>Document-reference ancestor parts are also canonicalized deterministically.
    /// The per-row request/stored helpers use <c>(bindingIndex, ordinalPath)</c> via
    /// <see cref="FlatteningResolvedReferenceLookupSet.GetDocumentId"/> for request-side
    /// resolution; the ancestor pass mirrors that on the request side via the child's
    /// derived ordinal-path prefix and otherwise scans the current rows for rows whose
    /// natural-key columns match the stored natural-key parts and reads the backend document
    /// id they all carry in their FK column; siblings that reference the same document agree
    /// on it. The current-row scan is restricted to the target parent partition (looked up in
    /// <paramref name="currentRowsByJsonScopeAndParent"/> by <c>(ancestor scope, canonical
    /// target parent address)</c>) so siblings in different parent instances are not
    /// treated as ambiguous matches, mirroring the descriptor pass's partitioning. When
    /// the rows the natural-key parts match in that partition disagree on the document id,
    /// the ancestor pairs with the current row at its stored position if the partition's
    /// visible stored and current row counts agree.
    /// When neither resolves (and the request-side cache also misses), the helper fails
    /// closed rather than leaving the URI/natural-key in place silently, avoiding the same
    /// lookup-miss-via-form-mismatch shape the descriptor pass closes.</para>
    ///
    /// <para>If <paramref name="address"/> has no ancestor instances, returns the original
    /// reference unchanged. If no ancestor changes, returns the original reference.</para>
    /// </remarks>
    internal static ScopeInstanceAddress CanonicalizeAddressAncestors(
        ScopeInstanceAddress address,
        IReadOnlyDictionary<string, TableWritePlan> tablePlanByJsonScope,
        IReadOnlyDictionary<string, ImmutableArray<CurrentCollectionRowSnapshot>> currentRowsByJsonScope,
        IReadOnlyDictionary<
            (string JsonScope, ScopeInstanceAddress ParentAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        > currentRowsByJsonScopeAndParent,
        VisibleStoredRowPositions storedRowPositions,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ResourceWritePlan resourceWritePlan
    )
    {
        return CanonicalizeAddressAncestorsCore(
            address,
            tablePlanByJsonScope,
            currentRowsByJsonScope,
            currentRowsByJsonScopeAndParent,
            storedRowPositions,
            resolvedReferenceLookups,
            resourceWritePlan,
            requestOrdinalPath: default,
            hasRequestOrdinalPath: false
        );
    }

    /// <summary>
    /// Request-side variant of <see cref="CanonicalizeAddressAncestors"/>. Accepts the child
    /// item's <c>RequestJsonPath</c> so document-reference ancestor identities can be resolved
    /// via the request-cycle reference cache (<see cref="FlatteningResolvedReferenceLookupSet.GetDocumentId"/>)
    /// when no current row exists yet for an inserted parent — the fresh-insert case where
    /// the stored-side current-row scan returns null.
    ///
    /// <para>The ancestor's ordinal path within the request is derived as the prefix of the
    /// child's parsed ordinal path matching the wildcard count of the ancestor's
    /// <see cref="AncestorCollectionInstance.JsonScope"/>. For child path
    /// <c>$.parents[0].children[1]</c> and ancestor scope <c>$.parents[*]</c>, the ancestor
    /// ordinal path is <c>[0]</c>. The reference cache is keyed by
    /// <c>(BindingIndex, ordinalPath)</c>, so this matches how the per-row request-side
    /// helper (<see cref="CanonicalizeRequestDocumentReferenceIdentityParts"/>) resolves
    /// document references for the row's own identity.</para>
    ///
    /// <para>If the request-cycle cache yields no resolved document id for the ancestor's
    /// natural-key (e.g., the request body did not exercise that reference path), the helper
    /// falls back to the same current-row-based scan used by the stored-side variant. This
    /// preserves the matched-update path's behavior while extending coverage to the
    /// fresh-insert path.</para>
    /// </summary>
    internal static ScopeInstanceAddress CanonicalizeAddressAncestorsForRequestItem(
        ScopeInstanceAddress address,
        string requestJsonPath,
        IReadOnlyDictionary<string, TableWritePlan> tablePlanByJsonScope,
        IReadOnlyDictionary<string, ImmutableArray<CurrentCollectionRowSnapshot>> currentRowsByJsonScope,
        IReadOnlyDictionary<
            (string JsonScope, ScopeInstanceAddress ParentAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        > currentRowsByJsonScopeAndParent,
        VisibleStoredRowPositions storedRowPositions,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ResourceWritePlan resourceWritePlan
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJsonPath);

        if (address.AncestorCollectionInstances.IsDefaultOrEmpty)
        {
            return address;
        }

        var parsed = RelationalJsonPathSupport.ParseConcretePath(new JsonPath(requestJsonPath));

        return CanonicalizeAddressAncestorsCore(
            address,
            tablePlanByJsonScope,
            currentRowsByJsonScope,
            currentRowsByJsonScopeAndParent,
            storedRowPositions,
            resolvedReferenceLookups,
            resourceWritePlan,
            requestOrdinalPath: parsed.OrdinalPath,
            hasRequestOrdinalPath: true
        );
    }

    private static ScopeInstanceAddress CanonicalizeAddressAncestorsCore(
        ScopeInstanceAddress address,
        IReadOnlyDictionary<string, TableWritePlan> tablePlanByJsonScope,
        IReadOnlyDictionary<string, ImmutableArray<CurrentCollectionRowSnapshot>> currentRowsByJsonScope,
        IReadOnlyDictionary<
            (string JsonScope, ScopeInstanceAddress ParentAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        > currentRowsByJsonScopeAndParent,
        VisibleStoredRowPositions storedRowPositions,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ResourceWritePlan resourceWritePlan,
        ReadOnlySpan<int> requestOrdinalPath,
        bool hasRequestOrdinalPath
    )
    {
        if (address.AncestorCollectionInstances.IsDefaultOrEmpty)
        {
            return address;
        }

        ImmutableArray<AncestorCollectionInstance>.Builder? builder = null;

        for (var i = 0; i < address.AncestorCollectionInstances.Length; i++)
        {
            var ancestor = address.AncestorCollectionInstances[i];

            if (!tablePlanByJsonScope.TryGetValue(ancestor.JsonScope, out var ancestorTablePlan))
            {
                continue;
            }

            var descriptorIndices = ResolveDescriptorIdentityIndices(ancestorTablePlan);
            var documentReferenceParts = ResolveDocumentReferenceIdentityParts(
                resourceWritePlan,
                ancestorTablePlan
            );

            if (descriptorIndices.Count == 0 && documentReferenceParts.Count == 0)
            {
                continue;
            }

            currentRowsByJsonScope.TryGetValue(ancestor.JsonScope, out var ancestorCurrentRows);
            var ancestorRows = ancestorCurrentRows.IsDefault
                ? ImmutableArray<CurrentCollectionRowSnapshot>.Empty
                : ancestorCurrentRows;

            // Build the target parent address pair so per-partition positional fallback can
            // locate the ancestor among the stored rows under its raw (URI form) parent and
            // pair it with the right partition's current rows (canonical ID form). Raw form is
            // built from the input chain; canonical form uses the in-progress builder so far,
            // mirroring how BuildContainingScopeAddress walks ancestors during the walker's
            // recursion.
            var rawParentAddress = BuildAncestorTargetParentAddress(
                address.AncestorCollectionInstances,
                builder,
                i,
                useCanonicalChain: false
            );
            var canonicalParentAddress = BuildAncestorTargetParentAddress(
                address.AncestorCollectionInstances,
                builder,
                i,
                useCanonicalChain: true
            );

            var identity = ancestor.SemanticIdentityInOrder;

            // References resolve first, as for a row's own identity, so a descriptor that
            // falls back to matching current rows compares resolved document ids.
            if (documentReferenceParts.Count > 0)
            {
                // For the request-side path, derive the ancestor's ordinal path within the
                // request as the prefix of the child's parsed ordinal path matching the
                // wildcard count of the ancestor's JsonScope. This lets the resolver use the
                // request-cycle reference cache for inserted parents (no current row exists
                // yet). The stored-side path passes hasRequestOrdinalPath = false so the
                // cache lookup is skipped and only the current-row scan is used (stored
                // ancestors always have a current row).
                ReadOnlySpan<int> ancestorRequestOrdinalPath = default;
                bool ancestorHasRequestOrdinalPath = false;

                if (hasRequestOrdinalPath)
                {
                    var ancestorWildcardCount = CountWildcardSegments(ancestor.JsonScope);
                    if (ancestorWildcardCount <= requestOrdinalPath.Length)
                    {
                        ancestorRequestOrdinalPath = requestOrdinalPath[..ancestorWildcardCount];
                        ancestorHasRequestOrdinalPath = true;
                    }
                }

                identity = CanonicalizeAncestorDocumentReferenceParts(
                    identity,
                    ancestorTablePlan,
                    documentReferenceParts,
                    ancestor.JsonScope,
                    resolvedReferenceLookups,
                    canonicalParentAddress,
                    currentRowsByJsonScopeAndParent,
                    ancestorRequestOrdinalPath,
                    ancestorHasRequestOrdinalPath,
                    storedRowPositions: storedRowPositions,
                    rawTargetParentAddress: rawParentAddress
                );
            }

            if (descriptorIndices.Count > 0)
            {
                identity = CanonicalizeAncestorDescriptorParts(
                    identity,
                    rawIdentity: ancestor.SemanticIdentityInOrder,
                    ancestorTablePlan,
                    descriptorIndices,
                    resolvedReferenceLookups,
                    ancestorRows,
                    storedRowPositions,
                    rawParentAddress,
                    canonicalParentAddress,
                    currentRowsByJsonScopeAndParent
                );
            }

            // Either pass returns the input array unchanged when no part was rewritten.
            // ImmutableArray<T> is a value-type wrapper; equality is structural via the
            // underlying array reference, so identity comparison is the correct "no-change"
            // signal here.
            if (
                ScopeInstanceAddressComparer.SemanticIdentityEquals(
                    identity,
                    ancestor.SemanticIdentityInOrder
                )
            )
            {
                continue;
            }

            builder ??= address.AncestorCollectionInstances.ToBuilder();
            builder[i] = new AncestorCollectionInstance(ancestor.JsonScope, identity);
        }

        return builder is null
            ? address
            : new ScopeInstanceAddress(address.JsonScope, builder.MoveToImmutable());
    }

    /// <summary>
    /// Counts wildcard <c>[*]</c> segments in a canonical JsonScope (e.g., the canonical
    /// scope <c>$.parents[*].children[*]</c> has 2 wildcards). Used to derive the prefix of
    /// a child item's request ordinal path that corresponds to the ancestor's scope.
    /// </summary>
    private static int CountWildcardSegments(string jsonScope)
    {
        if (string.IsNullOrEmpty(jsonScope))
        {
            return 0;
        }

        var count = 0;
        var index = 0;
        while ((index = jsonScope.IndexOf("[*]", index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += 3;
        }
        return count;
    }

    /// <summary>
    /// Canonicalizes descriptor-URI parts of an ancestor's
    /// <see cref="AncestorCollectionInstance.SemanticIdentityInOrder"/>. URI cache hits are
    /// preferred; URI cache misses fall back to matching the target parent partition's
    /// current rows on the non-descriptor parts of <paramref name="identity"/>, whose
    /// document-reference parts the reference pass has already resolved, and then to
    /// count-equal positional pairing, which locates <paramref name="rawIdentity"/>, Core's
    /// form, among the visible stored rows. If neither the resolver cache nor scalar-match
    /// yields a unique descriptor id and count-equal positional pairing cannot resolve the
    /// URI, the helper fails closed via <see cref="InvalidOperationException"/> rather than
    /// leaving the URI form in place, because a URI-form ancestor identity silently
    /// mis-buckets the row in the walker's address-keyed visible-stored index — recursion
    /// looks up by canonical Int32 and a URI-form bucket and the lookup key would carry
    /// different forms.
    /// </summary>
    private static ImmutableArray<SemanticIdentityPart> CanonicalizeAncestorDescriptorParts(
        ImmutableArray<SemanticIdentityPart> identity,
        ImmutableArray<SemanticIdentityPart> rawIdentity,
        TableWritePlan ancestorTablePlan,
        IReadOnlyList<int> descriptorIndices,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows,
        VisibleStoredRowPositions storedRowPositions,
        ScopeInstanceAddress rawTargetParentAddress,
        ScopeInstanceAddress canonicalTargetParentAddress,
        IReadOnlyDictionary<
            (string JsonScope, ScopeInstanceAddress ParentAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        > currentRowsByJsonScopeAndParent
    )
    {
        var bindings = ancestorTablePlan.TableModel.IdentityMetadata.SemanticIdentityBindings;
        ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

        foreach (var idx in descriptorIndices)
        {
            if (idx >= identity.Length || idx >= bindings.Count)
            {
                continue;
            }

            var part = identity[idx];

            if (!part.IsPresent || part.Value is null)
            {
                continue;
            }

            // Already canonicalized (Int32). The ancestor came from a path that already
            // applied canonicalization (e.g., walker-recursion-built address). Skip.
            if (part.Value is JsonValue jvAlready && jvAlready.TryGetValue<int>(out _))
            {
                continue;
            }

            var uri = part.Value.ToString();

            if (string.IsNullOrEmpty(uri))
            {
                continue;
            }

            var binding = bindings[idx];
            var column = ancestorTablePlan.TableModel.Columns.FirstOrDefault(c =>
                c.ColumnName.Equals(binding.ColumnName)
            );

            if (column?.TargetResource is null)
            {
                continue;
            }

            int descriptorId;
            if (
                resolvedReferenceLookups.TryGetDescriptorIdByUri(
                    column.TargetResource.Value,
                    uri,
                    out descriptorId
                )
            )
            {
                builder ??= identity.ToBuilder();
                builder[idx] = new SemanticIdentityPart(
                    part.RelativePath,
                    JsonValue.Create(descriptorId),
                    IsPresent: true
                );
                continue;
            }

            // Cache miss: scan current rows for a scalar-match. This covers delete-by-absence
            // ancestor scenarios where the URI was never resolved as part of the current request.
            var fallbackId = TryResolveAncestorDescriptorIdFromCurrentRows(
                identity,
                rawIdentity,
                descriptorIndices,
                idx,
                currentRows,
                storedRowPositions,
                rawTargetParentAddress,
                canonicalTargetParentAddress,
                ancestorTablePlan.TableModel.JsonScope.Canonical,
                currentRowsByJsonScopeAndParent
            );

            if (fallbackId is null)
            {
                // Fail closed when the ancestor descriptor URI cannot be canonicalized.
                // Leaving the URI form in place silently mis-buckets the row in the walker's
                // address-keyed visible-stored index because recursion looks up by canonical
                // Int32 — the bucket and the lookup carry different forms and the planner
                // mistakes unmatched current rows for hidden preserves. The throw fires only
                // when the cache misses, scalar matching is absent or ambiguous, and
                // count-equal positional pairing cannot resolve (counts diverge or the URI
                // is absent from the target parent partition's visible stored rows).
                var ancestorJsonScope = ancestorTablePlan.TableModel.JsonScope.Canonical;
                currentRowsByJsonScopeAndParent.TryGetValue(
                    (ancestorJsonScope, canonicalTargetParentAddress),
                    out var partitionCurrentRows
                );
                throw new InvalidOperationException(
                    "Cannot canonicalize descriptor-URI ancestor identity for scope "
                        + $"'{LogSanitizer.SanitizeInternalValueForLog(ancestorJsonScope)}': "
                        + $"stored URI '{LogSanitizer.SanitizeInternalValueForLog(uri)}' for column "
                        + $"'{LogSanitizer.SanitizeInternalValueForLog(binding.ColumnName.Value)}' on table "
                        + $"'{LogSanitizer.SanitizeInternalValueForLog(ProfileBindingClassificationCore.FormatTable(ancestorTablePlan))}' "
                        + "is absent from the request-cycle resolver cache, scalar-match yielded "
                        + "no unique row, and count-equal positional pairing cannot resolve. "
                        + "Target parent partition visible-stored rows count: "
                        + $"{storedRowPositions.PartitionRowCount(ancestorJsonScope, rawTargetParentAddress)}, "
                        + $"current rows count: {(partitionCurrentRows.IsDefault ? 0 : partitionCurrentRows.Length)}."
                );
            }

            builder ??= identity.ToBuilder();
            builder[idx] = new SemanticIdentityPart(
                part.RelativePath,
                JsonValue.Create(fallbackId.Value),
                IsPresent: true
            );
        }

        return builder is null ? identity : builder.MoveToImmutable();
    }

    /// <summary>
    /// Canonicalizes document-reference natural-key parts of an ancestor's
    /// <see cref="AncestorCollectionInstance.SemanticIdentityInOrder"/>. Each
    /// <see cref="DocumentReferenceIdentityPart"/> identifies an FK-backed identity slot
    /// and the reference natural-key bindings on the ancestor's table. Resolution scans
    /// the current rows scoped to the target parent partition (looked up in
    /// <paramref name="currentRowsByJsonScopeAndParent"/> by
    /// <c>(ancestorJsonScope, canonicalTargetParentAddress)</c>) for rows whose
    /// natural-key columns match the stored identity parts (Strategy-2 scalar match
    /// adapted from <see cref="TryResolveByReferenceScalarMatch"/>); the backend document id
    /// the matched rows all carry in their FK column resolves the part.
    /// <para>
    /// Parent-partitioned resolution — and the descriptor-pass mirror at
    /// <see cref="TryResolveAncestorDescriptorIdFromCurrentRows"/> — require the scan
    /// to be parent-partitioned, not scope-wide. A valid nested shape can have the same
    /// referenced document natural key under two different parent instances; a scope-wide
    /// scan would also match the other parent's rows, so the match would fail whenever their
    /// document ids differ, even though each parent partition resolves on its own. When the
    /// partition map has no entry for the
    /// target (e.g., extension-child parents whose containing-scope address could not be
    /// derived), the partition lookup returns empty and the row scan resolves to null —
    /// the request-cycle reference cache may still resolve (inserted parents), otherwise
    /// the helper fails closed below.
    /// </para>
    /// <para>
    /// Natural-key matching is descriptor-aware. When the natural key contains a
    /// <see cref="ColumnKind.DescriptorFk"/> part (e.g.,
    /// <c>programReference.programTypeDescriptor</c>), the stored ancestor identity carries
    /// the URI string while the current row carries the canonical Int32 descriptor id;
    /// matching uses the request-cycle URI cache
    /// (<paramref name="resolvedReferenceLookups"/>) to canonicalize the stored URI before
    /// comparing it to the current row's column value. This mirrors what
    /// <see cref="TryResolveByReferenceFullMatch"/> already does for the per-row path via
    /// <see cref="DocumentReferenceIdentityPartsMatch"/>.
    /// </para>
    /// <para>
    /// Sibling rows that reference the same document and differ only in another semantic
    /// identity member all match the reference natural key, and they agree on the document
    /// id, which resolves the part. When the matched rows disagree on the id, or none match,
    /// the helper falls back to count-equal positional pairing within the same partition, the
    /// way the collection planner's row resolver
    /// (<see cref="TryResolveDocumentIdFromCurrentRows"/>) and the descriptor pass do.
    /// The pairing locates <paramref name="identity"/> among the visible stored rows
    /// under <paramref name="rawTargetParentAddress"/>. This pass runs before the descriptor
    /// pass, so <paramref name="identity"/> is still Core's form, as the stored rows are.
    /// </para>
    /// <para>
    /// When deterministic resolution fails — no partition rows, no scalar parts, ambiguous
    /// or no match, and no count-equal positional pairing — the helper fails closed
    /// (Shape B) with a descriptive <see cref="InvalidOperationException"/>. Silent partial
    /// canonicalization is explicitly avoided: a stale natural-key form would mask the same
    /// lookup-miss shape in nested recursion that the descriptor pass closes for descriptor
    /// URIs.
    /// </para>
    /// </summary>
    internal static ImmutableArray<SemanticIdentityPart> CanonicalizeAncestorDocumentReferenceParts(
        ImmutableArray<SemanticIdentityPart> identity,
        TableWritePlan ancestorTablePlan,
        IReadOnlyList<DocumentReferenceIdentityPart> documentReferenceParts,
        string ancestorJsonScope,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ScopeInstanceAddress canonicalTargetParentAddress,
        IReadOnlyDictionary<
            (string JsonScope, ScopeInstanceAddress ParentAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        > currentRowsByJsonScopeAndParent,
        ReadOnlySpan<int> ancestorRequestOrdinalPath,
        bool hasRequestOrdinalPath,
        VisibleStoredRowPositions storedRowPositions,
        ScopeInstanceAddress rawTargetParentAddress
    )
    {
        ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

        // Partition the row scan by the target parent address so siblings in different
        // parent instances are not treated as ambiguous matches. The request-cycle
        // reference cache lookup below stays unchanged — it is keyed by (BindingIndex,
        // ordinalPath) and is already partition-correct by construction.
        var partitionCurrentRows =
            currentRowsByJsonScopeAndParent.TryGetValue(
                (ancestorJsonScope, canonicalTargetParentAddress),
                out var partitionRows
            ) && !partitionRows.IsDefault
                ? partitionRows
                : ImmutableArray<CurrentCollectionRowSnapshot>.Empty;
        CurrentCollectionRowSnapshot? positionalCurrentRow = null;

        foreach (var documentIdentityPart in documentReferenceParts)
        {
            if (documentIdentityPart.IdentityIndex >= identity.Length)
            {
                continue;
            }

            var part = identity[documentIdentityPart.IdentityIndex];

            if (!part.IsPresent || part.Value is null)
            {
                continue;
            }

            // Always run resolver-based canonicalization. A previous TryGetValue<long>
            // short-circuit was unsafe: Ed-Fi document-reference natural keys are frequently
            // numeric long values (e.g., schoolId, educationOrganizationId, programId), which
            // parse as long but still require natural-key -> backend DocumentId
            // canonicalization. Skipping based on long-parseability left the index keyed by
            // the natural-key form while the walker's recursion lookup is built from the
            // canonicalized DocumentId form, producing the same lookup-miss class fixed for
            // descriptor URIs by ancestor descriptor canonicalization.
            //
            // Idempotency at recursion time is not a concern: the walker's recursion does not
            // re-canonicalize ancestor parts — it only looks up the indexes that this method
            // populates at construction. If a future code path needs to re-canonicalize
            // already-canonicalized values, that should be tracked with an explicit
            // canonical-vs-raw flag rather than type-parseability.
            long? resolvedDocumentId = null;

            // On the request-side path, try the request-cycle reference cache first. This
            // succeeds for inserted parents (no current row exists yet) where the
            // stored-side current-row scan would return null. The ordinal path is the
            // prefix of the child item's parsed ordinal path that corresponds to the
            // ancestor's JsonScope wildcards.
            if (hasRequestOrdinalPath)
            {
                resolvedDocumentId = resolvedReferenceLookups.GetDocumentId(
                    documentIdentityPart.BindingIndex,
                    ancestorRequestOrdinalPath
                );
            }

            // Stored-side path or request-side cache miss: fall back to the current-row scan
            // restricted to the target parent partition. Matched-update parents always have
            // a current row in their partition, so this preserves the prior behavior for the
            // single-partition case while closing the false-ambiguity gap when the same
            // referenced document natural key appears under two different parent instances.
            // For the request-side path, the cache hit above takes precedence so inserted
            // parents resolve via the cache instead of failing closed against an empty partition.
            resolvedDocumentId ??= TryResolveAncestorDocumentReferenceIdFromCurrentRows(
                identity,
                documentReferenceParts,
                documentIdentityPart,
                ancestorTablePlan,
                resolvedReferenceLookups,
                partitionCurrentRows
            );

            // Ambiguous or no natural-key match: pair the ancestor with the partition's
            // current row at the same position, when no hidden row is interleaved.
            if (resolvedDocumentId is null)
            {
                positionalCurrentRow ??= TryPairAncestorWithCurrentRowByPosition(
                    ancestorJsonScope,
                    identity,
                    storedRowPositions,
                    rawTargetParentAddress,
                    partitionCurrentRows
                );
                resolvedDocumentId = positionalCurrentRow is null
                    ? null
                    : TryGetInt64CurrentRowValue(positionalCurrentRow, documentIdentityPart.Binding.FkColumn);
            }

            if (resolvedDocumentId is null)
            {
                throw new InvalidOperationException(
                    "Cannot canonicalize document-reference ancestor identity for scope "
                        + $"'{LogSanitizer.SanitizeInternalValueForLog(ancestorJsonScope)}': natural-key parts "
                        + $"{LogSanitizer.SanitizeInternalValueForLog(FormatIdentity(identity))} could not be "
                        + "uniquely resolved against the target parent partition's current rows "
                        + $"for FK column '{LogSanitizer.SanitizeInternalValueForLog(documentIdentityPart.Binding.FkColumn.Value)}' "
                        + $"on table '{LogSanitizer.SanitizeInternalValueForLog(ProfileBindingClassificationCore.FormatTable(ancestorTablePlan))}', "
                        + "and count-equal positional pairing cannot resolve. "
                        + "Ancestor document-reference canonicalization fails closed here to avoid "
                        + "lookup misses caused by mixed canonical and natural-key identity forms. "
                        + "This typically indicates either partition coverage is incomplete for "
                        + "the ancestor's parent address or the natural-key parts "
                        + $"(count: {partitionCurrentRows.Length} "
                        + "current rows in the target parent partition) are ambiguous within it."
                );
            }

            builder ??= identity.ToBuilder();
            builder[documentIdentityPart.IdentityIndex] = new SemanticIdentityPart(
                part.RelativePath,
                JsonValue.Create(resolvedDocumentId.Value),
                IsPresent: true
            );
        }

        return builder is null ? identity : builder.MoveToImmutable();
    }

    /// <summary>
    /// Scans <paramref name="currentRows"/> for rows whose natural-key columns match the
    /// reference natural-key parts in <paramref name="identity"/>, then returns the document
    /// id they all carry in the FK column of <paramref name="targetPart"/>. Mirrors
    /// <see cref="TryResolveDocumentIdFromCurrentRows"/>'s full-match then scalar-fallback
    /// strategies. Callers (the ancestor canonicalization path) restrict
    /// <paramref name="currentRows"/> to a single parent partition so the agreement checks
    /// here do not conflate siblings in different parent instances; the caller applies the
    /// positional fallback (<see cref="TryPairAncestorWithCurrentRowByPosition"/>).
    /// <para>
    /// Natural-key matching is descriptor-aware — when the natural key contains a
    /// <see cref="ColumnKind.DescriptorFk"/> part, the stored URI is canonicalized via
    /// <paramref name="resolvedReferenceLookups"/> before comparing against the current
    /// row's Int32 descriptor id. The shared comparison helper
    /// <see cref="DocumentReferenceIdentityPartsMatch"/> performs this canonicalization for
    /// both this ancestor path and the per-row <see cref="TryResolveByReferenceFullMatch"/>
    /// path. Without descriptor-aware comparison, a composite natural key with a descriptor
    /// part (e.g., <c>programId + programTypeDescriptor</c>) would never match: stored
    /// identity carries the URI string and the current row carries the descriptor Int32.
    /// </para>
    /// </summary>
    private static long? TryResolveAncestorDocumentReferenceIdFromCurrentRows(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<DocumentReferenceIdentityPart> documentReferenceParts,
        DocumentReferenceIdentityPart targetPart,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows
    )
    {
        if (currentRows.IsDefaultOrEmpty)
        {
            return null;
        }

        // Restrict to natural-key parts that share the same reference (BindingIndex) as the
        // target part — these are the columns that uniquely identify the same parent row's
        // reference. This mirrors the per-row helper's same-reference partitioning.
        var sameReferenceParts = documentReferenceParts
            .Where(part =>
                part.BindingIndex == targetPart.BindingIndex && part.IdentityIndex < identity.Length
            )
            .ToArray();

        if (sameReferenceParts.Length == 0)
        {
            return null;
        }

        var fullMatchId = TryResolveByReferenceFullMatch(
            identity,
            sameReferenceParts,
            targetPart,
            tablePlan,
            resolvedReferenceLookups,
            currentRows
        );

        if (fullMatchId is not null)
        {
            return fullMatchId;
        }

        return TryResolveByReferenceScalarMatch(
            identity,
            sameReferenceParts,
            targetPart,
            tablePlan,
            currentRows
        );
    }

    /// <summary>
    /// Count-equal positional pairing for ancestor canonicalization within one parent
    /// partition, shared by the descriptor and document-reference passes. Looks up the
    /// visible stored row of <paramref name="ancestorJsonScope"/> under
    /// <paramref name="rawTargetParentAddress"/> (Core's raw form, matching how stored rows
    /// carry <c>Address.ParentAddress</c>) whose raw identity equals
    /// <paramref name="rawIdentity"/> in <paramref name="storedRowPositions"/>. When that
    /// partition's visible stored row count equals its current row count, so no hidden row
    /// is interleaved, returns the current row at the stored row's position. Both sides are
    /// sorted by stored ordinal within the partition (planner invariant
    /// <c>ValidateStoredOrdinalOrder</c> on stored, per-parent bucket sorting on current).
    /// <paramref name="rawIdentity"/> must be Core's form, not one a pass has already
    /// rewritten. Returns <c>null</c> when the counts differ or no stored row matches.
    /// </summary>
    private static CurrentCollectionRowSnapshot? TryPairAncestorWithCurrentRowByPosition(
        string ancestorJsonScope,
        ImmutableArray<SemanticIdentityPart> rawIdentity,
        VisibleStoredRowPositions storedRowPositions,
        ScopeInstanceAddress rawTargetParentAddress,
        ImmutableArray<CurrentCollectionRowSnapshot> partitionCurrentRows
    ) =>
        !partitionCurrentRows.IsDefaultOrEmpty
        && storedRowPositions.TryGetPositionInCountEqualPartition(
            ancestorJsonScope,
            rawTargetParentAddress,
            rawIdentity,
            partitionCurrentRows.Length,
            out var position
        )
            ? partitionCurrentRows[position]
            : null;

    /// <summary>
    /// Formats <paramref name="identity"/> for fail-closed exception messages. The output is
    /// passed through <see cref="LogSanitizer.SanitizeInternalValueForLog"/> at the call site to prevent
    /// log forging via schema-sourced control characters.
    /// </summary>
    private static string FormatIdentity(ImmutableArray<SemanticIdentityPart> identity) =>
        string.Join(",", identity.Select(p => $"{p.RelativePath}={p.Value?.ToJsonString() ?? "null"}"));

    /// <summary>
    /// Resolves the canonical Int32 descriptor id for an ancestor's URI-form identity within
    /// the target parent partition. Mirrors the per-row descriptor resolution chain
    /// (cache → scalar → positional → fail-closed throw at the caller) adapted to ancestor canonicalization
    /// using the per-(scope, parent address) partition map so both strategies operate on
    /// the same single parent partition required by nested and extension-child matching.
    /// <list type="number">
    ///   <item>Strategy 1 — scalar match scoped to the target partition's current rows.
    ///   Looks up <c>(ancestorJsonScope, canonicalTargetParentAddress)</c> in
    ///   <paramref name="currentRowsByJsonScopeAndParent"/> and applies
    ///   <see cref="TryResolveByScalarMatch"/> within that partition only, on the
    ///   non-descriptor parts of <paramref name="identity"/>, whose document-reference parts
    ///   the caller has already resolved to the document ids the current rows carry.
    ///   Scope-wide scalar matching would falsely treat siblings in different parent
    ///   partitions as ambiguous (e.g., two parents each with a <c>code = "A"</c> row).</item>
    ///   <item>Strategy 2 — count-equal positional within the same partition, through
    ///   <see cref="TryPairAncestorWithCurrentRowByPosition"/>, which the document-reference
    ///   pass shares. It locates <paramref name="rawIdentity"/>, Core's form, in
    ///   <paramref name="storedRowPositions"/> under
    ///   <paramref name="rawTargetParentAddress"/> by raw-value match; this pass copies the
    ///   descriptor id from the same-position current row.</item>
    /// </list>
    /// <para>
    /// Returns <c>null</c> when no strategy resolves (or when the partition map has no
    /// entry for the target — e.g., extension-collection parents whose containing-scope
    /// address could not be derived); the caller then throws fail-closed, preserving the
    /// fail-closed descriptor-resolution constraint at
    /// <c>05-nested-and-extension-collection-merge.md:56</c> together with
    /// the per-parent partitioning rule at <c>05-nested-and-extension-collection-merge.md:47</c>.
    /// </para>
    /// </summary>
    internal static int? TryResolveAncestorDescriptorIdFromCurrentRows(
        ImmutableArray<SemanticIdentityPart> identity,
        ImmutableArray<SemanticIdentityPart> rawIdentity,
        IReadOnlyList<int> descriptorIndices,
        int descriptorIdx,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows,
        VisibleStoredRowPositions storedRowPositions,
        ScopeInstanceAddress rawTargetParentAddress,
        ScopeInstanceAddress canonicalTargetParentAddress,
        string ancestorJsonScope,
        IReadOnlyDictionary<
            (string JsonScope, ScopeInstanceAddress ParentAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        > currentRowsByJsonScopeAndParent
    )
    {
        if (currentRows.IsDefaultOrEmpty)
        {
            return null;
        }

        if (
            !currentRowsByJsonScopeAndParent.TryGetValue(
                (ancestorJsonScope, canonicalTargetParentAddress),
                out var partitionCurrent
            ) || partitionCurrent.IsDefaultOrEmpty
        )
        {
            return null;
        }

        var scalarIndices = Enumerable
            .Range(0, identity.Length)
            .Where(i => !descriptorIndices.Contains(i))
            .ToList();

        // Strategy 1: scalar match scoped to the target parent partition. Nested and
        // extension-child matching uses stable parent address plus ancestor context, not
        // scope-wide state — siblings in different partitions can share scalar values (e.g.,
        // `code = "A"` under two different parents) and a scope-wide scan would treat them
        // as ambiguous.
        if (scalarIndices.Count > 0)
        {
            var scalarMatchId = TryResolveByScalarMatch(
                identity,
                scalarIndices,
                descriptorIdx,
                partitionCurrent
            );
            if (scalarMatchId is not null)
            {
                return scalarMatchId;
            }
        }

        // Strategy 2: count-equal positional pairing within the same partition. The stored
        // rows carry Core's form, so the pairing locates the raw identity, not identity, whose
        // document-reference parts are already resolved.
        var positionalRow = TryPairAncestorWithCurrentRowByPosition(
            ancestorJsonScope,
            rawIdentity,
            storedRowPositions,
            rawTargetParentAddress,
            partitionCurrent
        );

        if (positionalRow is null || descriptorIdx >= positionalRow.SemanticIdentityInOrder.Length)
        {
            return null;
        }

        var positionalPart = positionalRow.SemanticIdentityInOrder[descriptorIdx];
        return
            positionalPart.IsPresent
            && positionalPart.Value is JsonValue jv
            && jv.TryGetValue<int>(out var positionalId)
            ? positionalId
            : null;
    }

    /// <summary>
    /// Builds the parent address for ancestor at index <paramref name="ancestorIndex"/> in
    /// <paramref name="chain"/>. The address mirrors what
    /// <c>BuildContainingScopeAddress</c> produces during walker recursion: the parent
    /// JsonScope is derived from <paramref name="chain"/>[ancestorIndex]'s OWN scope (so an
    /// extension-child ancestor under a root-extension yields <c>$._ext.&lt;name&gt;</c>, an
    /// extension-child ancestor under an aligned scope yields the aligned scope, etc.) and
    /// the parent's <see cref="ScopeInstanceAddress.AncestorCollectionInstances"/> is
    /// <paramref name="chain"/>[0..ancestorIndex] — every preceding collection ancestor
    /// inclusive of the immediate parent's self-entry. Aligned scopes are transparent in
    /// the chain (they don't add their own <see cref="AncestorCollectionInstance"/>
    /// entries) so this slice matches both stored rows' raw <c>Address.ParentAddress</c>
    /// and the partition map's canonical keys.
    /// <para>
    /// <paramref name="useCanonicalChain"/> controls whether already-processed ancestors
    /// come from <paramref name="canonicalBuilder"/> (canonical Int32 form for descriptors)
    /// or from <paramref name="chain"/> directly (raw URI form). The raw form aligns with
    /// <c>VisibleStoredCollectionRow.Address.ParentAddress</c> for filtering ancestor
    /// stored rows; the canonical form aligns with the parent addresses keyed by current
    /// rows' canonical semantic identities.
    /// </para>
    /// </summary>
    internal static ScopeInstanceAddress BuildAncestorTargetParentAddress(
        ImmutableArray<AncestorCollectionInstance> chain,
        ImmutableArray<AncestorCollectionInstance>.Builder? canonicalBuilder,
        int ancestorIndex,
        bool useCanonicalChain
    )
    {
        AncestorCollectionInstance Pick(int k) =>
            useCanonicalChain && canonicalBuilder is not null ? canonicalBuilder[k] : chain[k];

        var parentJsonScope = ProfileCollectionWalker.ComputeParentJsonScope(chain[ancestorIndex].JsonScope);

        if (ancestorIndex == 0)
        {
            return new ScopeInstanceAddress(
                parentJsonScope,
                ImmutableArray<AncestorCollectionInstance>.Empty
            );
        }

        var parentAncestors = ImmutableArray.CreateBuilder<AncestorCollectionInstance>(ancestorIndex);
        for (var k = 0; k < ancestorIndex; k++)
        {
            parentAncestors.Add(Pick(k));
        }
        return new ScopeInstanceAddress(parentJsonScope, parentAncestors.MoveToImmutable());
    }

    /// <summary>
    /// Returns the zero-based positions within the table's
    /// <see cref="DbTableIdentityMetadata.SemanticIdentityBindings"/> that require
    /// URI-to-Int32 canonicalization (i.e. those backed by a <see cref="ColumnKind.DescriptorFk"/>
    /// column). Returns an empty list when no descriptor-backed parts exist.
    /// </summary>
    internal static IReadOnlyList<int> ResolveDescriptorIdentityIndices(TableWritePlan tablePlan)
    {
        var bindings = tablePlan.TableModel.IdentityMetadata.SemanticIdentityBindings;

        if (bindings.Count == 0)
        {
            return [];
        }

        List<int>? result = null;

        for (var i = 0; i < bindings.Count; i++)
        {
            var column = tablePlan.TableModel.Columns.FirstOrDefault(c =>
                c.ColumnName.Equals(bindings[i].ColumnName)
            );

            if (column?.Kind == ColumnKind.DescriptorFk)
            {
                if (result is null)
                {
                    result = [];
                }

                result.Add(i);
            }
        }

        return result ?? (IReadOnlyList<int>)[];
    }

    /// <summary>
    /// For each <see cref="VisibleRequestCollectionItem"/> in
    /// <paramref name="requestItems"/>, replaces the <see cref="SemanticIdentityPart"/>
    /// values at every descriptor-identity index with the resolved Int32 descriptor id.
    /// Items whose descriptor lookup returns null are left unchanged (the planner's
    /// invariant check will surface the mismatch as a fail-closed error).
    /// </summary>
    internal static ImmutableArray<VisibleRequestCollectionItem> CanonicalizeDescriptorRequestItems(
        ImmutableArray<VisibleRequestCollectionItem> requestItems,
        TableWritePlan tablePlan,
        IReadOnlyList<int> descriptorIdentityIndices,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups
    )
    {
        if (requestItems.IsDefaultOrEmpty)
        {
            return requestItems;
        }

        var bindings = tablePlan.TableModel.IdentityMetadata.SemanticIdentityBindings;
        var builder = ImmutableArray.CreateBuilder<VisibleRequestCollectionItem>(requestItems.Length);

        foreach (var item in requestItems)
        {
            var identity = item.Address.SemanticIdentityInOrder;
            var ordinalPath = RelationalJsonPathSupport
                .ParseConcretePath(new JsonPath(item.RequestJsonPath))
                .OrdinalPath;
            var canonicalized = CanonicalizeIdentityParts(
                identity,
                bindings,
                descriptorIdentityIndices,
                tablePlan,
                ordinalPath,
                resolvedReferenceLookups
            );

            builder.Add(
                item with
                {
                    Address = item.Address with { SemanticIdentityInOrder = canonicalized },
                }
            );
        }

        return builder.MoveToImmutable();
    }

    /// <summary>
    /// For each <see cref="VisibleStoredCollectionRow"/> in <paramref name="storedRows"/>,
    /// replaces the <see cref="SemanticIdentityPart"/> values at every descriptor-identity
    /// index with the resolved Int32 descriptor id, looked up by URI from the request-cycle
    /// cache. When a stored URI is not in the cache (e.g. delete-by-absence: the row was
    /// omitted from the request body), falls back to extracting the Int32 from the matching
    /// <see cref="CurrentCollectionRowSnapshot"/> — see <see cref="CanonicalizeStoredIdentityParts"/>
    /// for the fallback strategy and its failure conditions.
    /// </summary>
    internal static ImmutableArray<VisibleStoredCollectionRow> CanonicalizeDescriptorStoredRows(
        ImmutableArray<VisibleStoredCollectionRow> storedRows,
        TableWritePlan tablePlan,
        IReadOnlyList<int> descriptorIdentityIndices,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows
    )
    {
        if (storedRows.IsDefaultOrEmpty)
        {
            return storedRows;
        }

        var bindings = tablePlan.TableModel.IdentityMetadata.SemanticIdentityBindings;
        var builder = ImmutableArray.CreateBuilder<VisibleStoredCollectionRow>(storedRows.Length);

        for (var storedRowIndex = 0; storedRowIndex < storedRows.Length; storedRowIndex++)
        {
            var row = storedRows[storedRowIndex];
            var identity = row.Address.SemanticIdentityInOrder;
            var canonicalized = CanonicalizeStoredIdentityParts(
                identity,
                bindings,
                descriptorIdentityIndices,
                tablePlan,
                resolvedReferenceLookups,
                currentRows,
                storedRowIndex,
                storedRows.Length
            );

            builder.Add(row with { Address = row.Address with { SemanticIdentityInOrder = canonicalized } });
        }

        return builder.MoveToImmutable();
    }

    /// <summary>
    /// Rewrites the descriptor-backed parts of <paramref name="identity"/> in-place for
    /// request-side items. Positions not in <paramref name="descriptorIdentityIndices"/>
    /// are copied unchanged. Returns the same array reference when no part changes.
    /// </summary>
    private static ImmutableArray<SemanticIdentityPart> CanonicalizeIdentityParts(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<CollectionSemanticIdentityBinding> bindings,
        IReadOnlyList<int> descriptorIdentityIndices,
        TableWritePlan tablePlan,
        ReadOnlySpan<int> ordinalPath,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups
    )
    {
        ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

        foreach (var idx in descriptorIdentityIndices)
        {
            if (idx >= identity.Length || idx >= bindings.Count)
            {
                continue;
            }

            var part = identity[idx];

            if (!part.IsPresent || part.Value is null)
            {
                continue;
            }

            var binding = bindings[idx];
            var column = tablePlan.TableModel.Columns.FirstOrDefault(c =>
                c.ColumnName.Equals(binding.ColumnName)
            );

            if (column?.TargetResource is null || column.SourceJsonPath is null)
            {
                continue;
            }

            var wildcardPath = column.SourceJsonPath.Value.Canonical;
            var descriptorId = resolvedReferenceLookups.GetDescriptorId(
                column.TargetResource.Value,
                wildcardPath,
                ordinalPath
            );

            if (descriptorId is null)
            {
                continue;
            }

            builder ??= identity.ToBuilder();
            builder[idx] = new SemanticIdentityPart(
                part.RelativePath,
                JsonValue.Create(descriptorId.Value),
                IsPresent: true
            );
        }

        return builder is null ? identity : builder.MoveToImmutable();
    }

    /// <summary>
    /// Rewrites the descriptor-backed parts of <paramref name="identity"/> for stored-side
    /// rows by looking up URI → Int32 from the request-cycle cache.
    ///
    /// <para><b>Fail-closed boundary:</b>
    /// Descriptor-backed top-level collection identity is supported for the common cases
    /// this method handles correctly (URI in cache; mixed scalar+descriptor identity;
    /// descriptor-only without hidden rows). The structurally ambiguous case — hidden rows
    /// interleaved in current rows plus a URI cache miss for a stored row whose scalar match
    /// is ambiguous or absent — fails closed at runtime. That combination is rare in standard
    /// Ed-Fi profiles but must not silently return an incorrect descriptor id.</para>
    ///
    /// <para><b>Cache-miss fallback (delete-by-absence support):</b>
    /// When a stored URI is not in the request-cycle cache — which happens during a PUT that
    /// omits a previously-stored collection item, because the omitted item's descriptor URI
    /// was never resolved as part of the current request body — the method falls back to
    /// extracting the Int32 descriptor id directly from the matching
    /// <see cref="CurrentCollectionRowSnapshot"/>.</para>
    ///
    /// <para><b>Matching strategy:</b>
    /// <list type="number">
    ///   <item>Scalar-part match (when identity has scalar parts): find the unique current
    ///   row whose semantic identity matches all scalar parts and copy its descriptor id at
    ///   the same index position. If multiple current rows share the same scalar values
    ///   (duplicate-scalar/different-descriptor shape) or none match, fall through to
    ///   positional matching.</item>
    ///   <item>Positional match: when
    ///   <c>currentRows.Length == storedRows.Length</c> (no hidden rows in scope), use
    ///   <c>currentRows[storedRowIndex]</c> directly. Both arrays are ordered by
    ///   stored-ordinal (planner invariants <c>ValidateStoredOrdinalOrder</c> +
    ///   walker projection-index ordering), and count equality is equivalent to "no
    ///   hidden rows interleaved", so positional correspondence holds for both
    ///   descriptor-only and mixed scalar+descriptor identity.</item>
    ///   <item>If counts differ (hidden rows are interleaved — structurally possible but not
    ///   expected in practice): throw with a diagnostic message rather than silently
    ///   producing an incorrect result.</item>
    /// </list></para>
    /// </summary>
    private static ImmutableArray<SemanticIdentityPart> CanonicalizeStoredIdentityParts(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<CollectionSemanticIdentityBinding> bindings,
        IReadOnlyList<int> descriptorIdentityIndices,
        TableWritePlan tablePlan,
        FlatteningResolvedReferenceLookupSet resolvedReferenceLookups,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows,
        int storedRowIndex,
        int storedRowsLength
    )
    {
        ImmutableArray<SemanticIdentityPart>.Builder? builder = null;

        foreach (var idx in descriptorIdentityIndices)
        {
            if (idx >= identity.Length || idx >= bindings.Count)
            {
                continue;
            }

            var part = identity[idx];

            if (!part.IsPresent || part.Value is null)
            {
                continue;
            }

            // Check if the value is already an Int32 (already canonicalized or numeric).
            if (part.Value is JsonValue jv && jv.TryGetValue<int>(out _))
            {
                continue;
            }

            var uri = part.Value.ToString();

            if (string.IsNullOrEmpty(uri))
            {
                continue;
            }

            var binding = bindings[idx];
            var column = tablePlan.TableModel.Columns.FirstOrDefault(c =>
                c.ColumnName.Equals(binding.ColumnName)
            );

            if (column?.TargetResource is null || column.SourceJsonPath is null)
            {
                continue;
            }

            var wildcardPath = column.SourceJsonPath.Value.Canonical;

            if (
                resolvedReferenceLookups.TryGetDescriptorIdByUri(
                    column.TargetResource.Value,
                    uri,
                    out var descriptorId
                )
            )
            {
                // Cache hit: use the request-cycle resolved id.
                builder ??= identity.ToBuilder();
                builder[idx] = new SemanticIdentityPart(
                    part.RelativePath,
                    JsonValue.Create(descriptorId),
                    IsPresent: true
                );
                continue;
            }

            // Cache miss: the stored row references a descriptor URI that was not resolved
            // as part of the current request (typical in delete-by-absence). Fall back to
            // extracting the Int32 id from the matching CurrentCollectionRowSnapshot.
            var fallbackId = TryResolveDescriptorIdFromCurrentRows(
                identity,
                descriptorIdentityIndices,
                idx,
                currentRows,
                storedRowIndex,
                storedRowsLength
            );

            if (fallbackId is null)
            {
                throw new InvalidOperationException(
                    "descriptor URI not resolvable at merge boundary: stored descriptor URI "
                        + $"'{LogSanitizer.SanitizeInternalValueForLog(uri)}' for column "
                        + $"'{LogSanitizer.SanitizeInternalValueForLog(column.ColumnName.Value)}' "
                        + $"(path '{LogSanitizer.SanitizeInternalValueForLog(wildcardPath)}') "
                        + "was not found in the request-cycle descriptor resolution cache and could not "
                        + "be matched against current rows. "
                        + "This can happen when scalar matching is ambiguous or absent (or the identity is "
                        + "descriptor-only), the stored rows contain hidden rows interleaved with visible "
                        + "rows (current row count differs from stored row count), and the cache does not "
                        + "hold the URI. "
                        + $"Current rows count: {currentRows.Length}, stored rows count: {storedRowsLength}, stored row index: {storedRowIndex}."
                );
            }

            builder ??= identity.ToBuilder();
            builder[idx] = new SemanticIdentityPart(
                part.RelativePath,
                JsonValue.Create(fallbackId.Value),
                IsPresent: true
            );
        }

        return builder is null ? identity : builder.MoveToImmutable();
    }

    /// <summary>
    /// Attempts to resolve a descriptor Int32 id for <paramref name="descriptorIdx"/> in
    /// <paramref name="identity"/> by matching against <paramref name="currentRows"/>.
    ///
    /// <para>Two strategies are tried in order, regardless of identity shape:</para>
    /// <list type="number">
    ///   <item>Scalar-part matching: if the identity has non-descriptor parts at positions
    ///   not in <paramref name="descriptorIndices"/>, find the unique current row whose
    ///   semantic identity matches all scalar parts and copy its descriptor part at the same
    ///   index position. If no scalar parts exist, this strategy is skipped. If multiple
    ///   current rows share the same scalar values (duplicate scalar parts that differ only
    ///   on the descriptor part) or no scalar match is found, fall through to Strategy 2.</item>
    ///   <item>Positional matching: if
    ///   <paramref name="currentRows"/><c>.Length == </c><paramref name="storedRowsLength"/>
    ///   (all stored rows are covered by current rows one-to-one — equivalent to "no hidden
    ///   rows in scope"), use <c>currentRows[storedRowIndex]</c> directly. When the counts
    ///   differ, hidden rows interleave with visible rows and positional correspondence does
    ///   not hold, so <c>null</c> is returned and the caller throws rather than silently
    ///   picking the wrong row.</item>
    /// </list>
    /// <para>Returns <c>null</c> when neither strategy produces a result and the caller
    /// should throw.</para>
    /// </summary>
    private static int? TryResolveDescriptorIdFromCurrentRows(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<int> descriptorIndices,
        int descriptorIdx,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows,
        int storedRowIndex,
        int storedRowsLength
    )
    {
        if (currentRows.IsDefault || currentRows.Length == 0)
        {
            return null;
        }

        // Build the set of non-descriptor index positions (scalar parts).
        var scalarIndices = Enumerable
            .Range(0, identity.Length)
            .Where(i => !descriptorIndices.Contains(i))
            .ToList();

        // Strategy 1: match by scalar parts (skipped when identity is descriptor-only).
        // Find the unique current row whose semantic identity matches all scalar parts at
        // the same index positions as the stored row's scalar parts. If the match is
        // ambiguous (two rows share the same scalar values but differ on the descriptor
        // part) or no row matches, fall through to Strategy 2 — count-equal positional
        // correspondence safely disambiguates duplicate-scalar/different-descriptor rows
        // when no hidden rows are interleaved.
        if (scalarIndices.Count > 0)
        {
            var scalarMatchId = TryResolveByScalarMatch(identity, scalarIndices, descriptorIdx, currentRows);

            if (scalarMatchId is not null)
            {
                return scalarMatchId;
            }
        }

        // Strategy 2: positional matching.
        //
        // This branch is an inference under an upstream ordering contract, not a validation
        // mechanism. It assumes BOTH:
        //   1. Core emits VisibleStoredCollectionRows in stored-body iteration order
        //      (StoredSideExistenceLookupBuilder.WalkCollection iterates the stored JSON
        //      array in index order), AND
        //   2. The stored JSON body's array order matches the DB's stored-ordinal column
        //      order for this collection.
        // Both hold under the current Core/projection contract; together they imply that
        // VisibleStoredRows[storedRowIndex] corresponds to currentRows[storedRowIndex] when
        // currentRows is sorted by StoredOrdinal (see the walker's projection index). This
        // method does NOT independently verify the correspondence — a structural check
        // would require resolving each current row's Int32 descriptor id back to its URI
        // (a DB roundtrip against the descriptor projection). If the upstream contract is
        // broken (body out of ordinal order, or VisibleStoredRows mis-ordered), positional
        // rewrite would silently swap descriptor ids before the planner runs and downstream
        // invariants would pass against the rewritten values. This residual risk is fenced
        // behind the count-equality guard.
        //
        // Safe ONLY when currentRows.Length == storedRowsLength. Count equality is a
        // necessary (not sufficient) condition for one-to-one ordinal correspondence and is
        // also equivalent here to "no hidden rows in scope" — currentRows holds all current
        // DB rows, storedRowsLength counts visible stored rows, and equality between them
        // means no row is hidden from the visible set. This makes positional fallback safe
        // for both descriptor-only identity and mixed scalar+descriptor identity (including
        // the duplicate-scalar/different-descriptor shape that Strategy 1 cannot
        // disambiguate). When counts differ (a profile Filter has restricted the visible
        // stored rows while the DB still holds the full set in currentRows), positional
        // indexing would pick the wrong row — return null so the caller throws with a
        // diagnostic instead of silently corrupting data.
        if (currentRows.Length != storedRowsLength)
        {
            return null;
        }

        if (storedRowIndex < currentRows.Length)
        {
            var positionalRow = currentRows[storedRowIndex];
            var positionalIdentity = positionalRow.SemanticIdentityInOrder;
            if (descriptorIdx < positionalIdentity.Length)
            {
                var positionalPart = positionalIdentity[descriptorIdx];
                if (
                    positionalPart.IsPresent
                    && positionalPart.Value is JsonValue positionalJv
                    && positionalJv.TryGetValue<int>(out var positionalId)
                )
                {
                    return positionalId;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Strategy 1 of <see cref="TryResolveDescriptorIdFromCurrentRows"/>: locate a unique
    /// current row whose semantic identity matches <paramref name="identity"/> on every
    /// scalar (non-descriptor) part, then return that row's descriptor id at
    /// <paramref name="descriptorIdx"/>.
    ///
    /// <para>Returns <c>null</c> when no current row matches or when more than one current
    /// row shares the same scalar values (the ambiguous-scalar case where rows differ only
    /// on the descriptor part). Caller falls through to positional matching in both
    /// cases.</para>
    /// </summary>
    private static int? TryResolveByScalarMatch(
        ImmutableArray<SemanticIdentityPart> identity,
        IReadOnlyList<int> scalarIndices,
        int descriptorIdx,
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows
    )
    {
        CurrentCollectionRowSnapshot? matched = null;
        foreach (var currentRow in currentRows)
        {
            var currentIdentity = currentRow.SemanticIdentityInOrder;
            if (currentIdentity.Length != identity.Length)
            {
                continue;
            }

            var allScalarsMatch = true;
            foreach (var scalarIdx in scalarIndices)
            {
                var storedPart = identity[scalarIdx];
                var currentPart = currentIdentity[scalarIdx];

                // Both must be present and have the same value.
                if (!storedPart.IsPresent || !currentPart.IsPresent)
                {
                    allScalarsMatch = false;
                    break;
                }

                var storedJson = storedPart.Value?.ToJsonString();
                var currentJson = currentPart.Value?.ToJsonString();
                if (!string.Equals(storedJson, currentJson, StringComparison.Ordinal))
                {
                    allScalarsMatch = false;
                    break;
                }
            }

            if (!allScalarsMatch)
            {
                continue;
            }

            if (matched is not null)
            {
                // Ambiguous match — more than one current row has the same scalar parts.
                // Cannot safely choose one here; let the caller fall through to positional
                // matching, which can disambiguate via stored-ordinal correspondence when
                // counts are equal.
                return null;
            }

            matched = currentRow;
        }

        if (matched is null)
        {
            return null;
        }

        // Extract the descriptor id at the same index position from the matched current row.
        var matchedIdentity = matched.SemanticIdentityInOrder;
        if (descriptorIdx >= matchedIdentity.Length)
        {
            return null;
        }

        var matchedPart = matchedIdentity[descriptorIdx];
        if (!matchedPart.IsPresent || matchedPart.Value is null)
        {
            return null;
        }

        if (matchedPart.Value is JsonValue matchedJv && matchedJv.TryGetValue<int>(out var matchedId))
        {
            return matchedId;
        }

        return null;
    }

    /// <summary>
    /// Resolves a concrete JSON array item node from <paramref name="requestBody"/> using a
    /// path like <c>$.classPeriods[0]</c>. Delegates to
    /// <see cref="RelationalJsonPathSupport.ParseConcretePath"/> +
    /// <see cref="RelationalWriteFlattener.TryNavigateConcreteNode"/> so concrete-path
    /// semantics live in one place. Returns <c>null</c> for malformed paths or paths that
    /// do not resolve to a node, matching the previous local-walker behavior.
    /// </summary>
    internal static JsonNode? ResolveCollectionItemNode(JsonNode requestBody, string requestJsonPath)
    {
        try
        {
            var parsed = RelationalJsonPathSupport.ParseConcretePath(new JsonPath(requestJsonPath));
            var segments = RelationalJsonPathSupport.GetRestrictedSegments(
                new JsonPathExpression(parsed.WildcardPath, [])
            );
            return RelationalWriteFlattener.TryNavigateConcreteNode(
                requestBody,
                segments,
                parsed.OrdinalPath.AsSpan(),
                out var resolved
            )
                ? resolved
                : null;
        }
        catch (InvalidOperationException)
        {
            // ParseConcretePath / GetRestrictedSegments throws for malformed input; preserve
            // the previous null-on-not-resolved contract.
            return null;
        }
    }

    private static HydratedTableRows? TryFindHydratedRowsForTable(
        RelationalWriteCurrentState? currentState,
        TableWritePlan tablePlan
    ) =>
        currentState?.TableRowsInDependencyOrder.FirstOrDefault(hydrated =>
            hydrated.TableModel.Table.Equals(tablePlan.TableModel.Table)
        );

    private static CurrentSeparateScopeRowProjection? BuildCurrentSeparateScopeRowProjection(
        TableWritePlan tablePlan,
        HydratedTableRows? hydrated
    )
    {
        if (hydrated is null || hydrated.Rows.Count == 0)
        {
            return null;
        }

        if (hydrated.Rows.Count != 1)
        {
            throw new InvalidOperationException(
                $"Separate table '{ProfileBindingClassificationCore.FormatTable(tablePlan)}' has "
                    + $"{hydrated.Rows.Count} current rows for profiled separate-scope merge; expected zero or one."
            );
        }

        // Index the hydrated row by the model it was materialized from, not the write-plan model.
        var projectedCurrentRow = RelationalWriteMergeSupport.ProjectCurrentRows(
            tablePlan,
            hydrated.TableModel,
            hydrated.Rows
        )[0];
        var currentRowByColumnName = RelationalWriteMergeSupport.BuildCurrentRowByColumnName(
            hydrated.TableModel,
            hydrated.Rows[0]
        );

        return new CurrentSeparateScopeRowProjection(projectedCurrentRow, currentRowByColumnName);
    }
}
