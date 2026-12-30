// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Classifies the request-side relational write entrypoint.
/// </summary>
public enum RelationalWriteOperationKind
{
    /// <summary>
    /// A POST upsert write.
    /// </summary>
    Post,

    /// <summary>
    /// A PUT-by-id write.
    /// </summary>
    Put,
}

/// <summary>
/// The resolved target document context for a relational write.
/// </summary>
public abstract record RelationalWriteTargetContext
{
    /// <summary>
    /// The write targets a document that does not yet have a persisted <c>DocumentId</c>.
    /// </summary>
    /// <param name="DocumentUuid">The externally visible document id reserved by the caller.</param>
    public sealed record CreateNew(DocumentUuid DocumentUuid) : RelationalWriteTargetContext;

    /// <summary>
    /// The write targets an already persisted document.
    /// </summary>
    /// <param name="DocumentId">The persisted relational document id.</param>
    /// <param name="DocumentUuid">The persisted externally visible document id.</param>
    /// <param name="ObservedContentVersion">
    /// The stored representation stamp observed during target lookup for this existing document.
    /// </param>
    public sealed record ExistingDocument(
        long DocumentId,
        DocumentUuid DocumentUuid,
        long ObservedContentVersion = 0
    ) : RelationalWriteTargetContext;
}

/// <summary>
/// Repository-facing target selection inputs retained alongside the resolved executor target context.
/// </summary>
public abstract record RelationalWriteTargetRequest
{
    /// <summary>
    /// POST may create a brand-new document or update an existing document resolved by its own natural key.
    /// </summary>
    /// <param name="DocumentIdentity">The request's natural identity, captured against the own natural key.</param>
    /// <param name="CandidateDocumentUuid">
    /// The caller-reserved document uuid to use when lookup resolves to a new document.
    /// </param>
    public sealed record Post(DocumentIdentity DocumentIdentity, DocumentUuid CandidateDocumentUuid)
        : RelationalWriteTargetRequest;

    /// <summary>
    /// PUT must resolve an already persisted document by external document uuid.
    /// </summary>
    /// <param name="DocumentUuid">The externally visible document id addressed by the caller.</param>
    public sealed record Put(DocumentUuid DocumentUuid) : RelationalWriteTargetRequest;
}

/// <summary>
/// Operation-correct relational write lookup result before translation to executor-facing target context.
/// </summary>
public abstract record RelationalWriteTargetLookupResult
{
    /// <summary>
    /// POST resolved to a brand-new document.
    /// </summary>
    /// <param name="DocumentUuid">The externally visible document id reserved by the caller.</param>
    public sealed record CreateNew(DocumentUuid DocumentUuid) : RelationalWriteTargetLookupResult;

    /// <summary>
    /// POST or PUT resolved to an already persisted document.
    /// </summary>
    /// <param name="DocumentId">The persisted relational document id.</param>
    /// <param name="DocumentUuid">The persisted externally visible document id.</param>
    /// <param name="ObservedContentVersion">The stored representation stamp observed during lookup.</param>
    public sealed record ExistingDocument(
        long DocumentId,
        DocumentUuid DocumentUuid,
        long ObservedContentVersion
    ) : RelationalWriteTargetLookupResult;

    /// <summary>
    /// PUT did not resolve to a persisted document.
    /// </summary>
    public sealed record NotFound : RelationalWriteTargetLookupResult;
}

/// <summary>
/// The committed root document identity plus the final persisted <c>ContentVersion</c> stamp
/// returned by a successful persistence pass. For an update <c>ContentVersion</c> is read after every
/// table mutation so stamp-trigger bumps from child-table writes are captured; a create returns the
/// version it allocated, which nothing else can change. Defaults to 0 for the
/// incremental rollout; production persistence always sets a positive value and
/// <see cref="RelationalWritePersistedTargetValidator"/> enforces that on applied writes.
/// </summary>
internal sealed record RelationalWritePersistResult(
    long DocumentId,
    DocumentUuid DocumentUuid,
    long ContentVersion = 0,
    DocumentCacheEnqueueOutcome DocumentCacheEnqueueOutcome = DocumentCacheEnqueueOutcome.NotObserved
);

/// <summary>
/// Same-transaction observation of whether the committed canonical write has durable
/// DocumentCache projection work satisfying the persisted <c>ContentVersion</c>.
/// </summary>
internal enum DocumentCacheEnqueueOutcome
{
    NotObserved = 0,
    NoWorkQueued = 1,
    AlreadySatisfied = 4,
}

internal static class DocumentCacheEnqueueOutcomeConversion
{
    public static DocumentCacheEnqueueOutcome FromRelationalWritePersistence(int value) =>
        RequireDefined(value, "Relational write persistence");

    public static DocumentCacheEnqueueOutcome FromDescriptorWrite(int value) =>
        RequireDefined(value, "Descriptor write");

    private static DocumentCacheEnqueueOutcome RequireDefined(int value, string source)
    {
        var outcome = (DocumentCacheEnqueueOutcome)value;
        if (!Enum.IsDefined(outcome))
        {
            throw new InvalidOperationException(
                $"{source} returned unsupported DocumentCache enqueue outcome '{value}'."
            );
        }

        return outcome;
    }
}

/// <summary>
/// Backend-local input contract for flattening a validated write body into relational buffers and candidates.
/// </summary>
public sealed record FlatteningInput
{
    public FlatteningInput(
        RelationalWriteOperationKind operationKind,
        RelationalWriteTargetContext targetContext,
        ResourceWritePlan writePlan,
        JsonNode selectedBody,
        ResolvedReferenceSet resolvedReferences,
        bool emitEmptyExtensionBuffers = false,
        bool validateStorageCollapsedCollectionIdentityUniqueness = false,
        bool allowMissingDocumentReferencesForPrecedence = false,
        bool deferRootNonNullableKeyUnificationCheck = false,
        bool deferExtensionNonNullableKeyUnificationCheck = false
    )
    {
        OperationKind = operationKind;
        TargetContext = targetContext ?? throw new ArgumentNullException(nameof(targetContext));
        WritePlan = writePlan ?? throw new ArgumentNullException(nameof(writePlan));
        SelectedBody = selectedBody ?? throw new ArgumentNullException(nameof(selectedBody));
        ResolvedReferences = resolvedReferences
            ?? throw new ArgumentNullException(nameof(resolvedReferences));
        EmitEmptyExtensionBuffers = emitEmptyExtensionBuffers;
        ValidateStorageCollapsedCollectionIdentityUniqueness =
            validateStorageCollapsedCollectionIdentityUniqueness;
        AllowMissingDocumentReferencesForPrecedence = allowMissingDocumentReferencesForPrecedence;
        DeferRootNonNullableKeyUnificationCheck = deferRootNonNullableKeyUnificationCheck;
        DeferExtensionNonNullableKeyUnificationCheck = deferExtensionNonNullableKeyUnificationCheck;
    }

    /// <summary>
    /// The write entrypoint that selected this flattening pass.
    /// </summary>
    public RelationalWriteOperationKind OperationKind { get; init; }

    /// <summary>
    /// The resolved target document context for the write.
    /// </summary>
    public RelationalWriteTargetContext TargetContext { get; init; }

    /// <summary>
    /// The compiled write plan for the resource being flattened.
    /// </summary>
    public ResourceWritePlan WritePlan { get; init; }

    /// <summary>
    /// The caller-selected body to flatten.
    /// </summary>
    public JsonNode SelectedBody { get; init; }

    /// <summary>
    /// The request-local resolved references used for FK population.
    /// </summary>
    public ResolvedReferenceSet ResolvedReferences { get; init; }

    /// <summary>
    /// When true, the flattener emits a <see cref="RootExtensionWriteRowBuffer"/> for every
    /// root-extension scope and a <see cref="CandidateAttachedAlignedScopeData"/> for every
    /// collection-aligned extension scope whose node is present as a JSON object in the
    /// selected body, even when the object carries no bound scalar data and no collection
    /// candidates. The profile-aware executor sets this so a profile-shaped body like
    /// <c>_ext: { sample: {} }</c> (e.g. an explicitly empty visible scope) still produces a
    /// buffer for the profile merge synthesizer to overlay, rather than being silently
    /// dropped under the default "no bound data" heuristic. Non-profile callers leave it off
    /// to preserve the historical drop-empty behavior.
    /// </summary>
    public bool EmitEmptyExtensionBuffers { get; init; }

    /// <summary>
    /// When true, the shared flattener enforces that no two collection candidates under
    /// the same parent collection scope share a storage-collapsed semantic identity.
    /// Two identities collapse-equal when they are equal under
    /// <see cref="CollectionSemanticIdentityEquality.RawValues"/> after the storage-NULL convention is applied
    /// (a missing identity property and an explicit JSON <c>null</c> both materialize to
    /// <c>null</c> in the values array). The no-profile executor sets this so request
    /// shapes that the relational storage model cannot represent distinctly are rejected
    /// before persistence with <see cref="RelationalWriteRequestValidationException"/>.
    /// Profile-aware callers leave it off because <see cref="EdFi.DataManagementService.Backend.Profile.ProfileWriteContractValidator"/>
    /// validates the same invariant against Core-emitted address streams before flatten.
    /// </summary>
    public bool ValidateStorageCollapsedCollectionIdentityUniqueness { get; init; }

    /// <summary>
    /// When true, flattening may tolerate only resolver-produced missing document
    /// references while building no-profile preflight rows for precedence evaluation.
    /// The default remains fail-fast so ordinary flattening cannot fabricate missing
    /// reference values.
    /// </summary>
    public bool AllowMissingDocumentReferencesForPrecedence { get; init; }

    /// <summary>
    /// When true, a null key-unification canonical value on the root row does not fail the
    /// non-nullable check during flattening. The profile merge of an existing document sets this:
    /// a member the profile hides is absent from the shaped request, so only the merge can take
    /// its value from the stored row, and the merge repeats the check on the final row.
    /// </summary>
    public bool DeferRootNonNullableKeyUnificationCheck { get; init; }

    /// <summary>
    /// When true, a null key-unification canonical value on a root extension row or a
    /// collection-aligned extension row does not fail the non-nullable check during flattening.
    /// The profile merge sets this for every write, a create included: a member the profile hides
    /// is absent from the shaped request, and only the merge knows whether the row updates a stored
    /// row, which supplies the hidden value, is inserted, or is refused as not creatable. The merge
    /// repeats the check on each extension row it updates or inserts. Collection rows keep the
    /// check during flattening.
    /// </summary>
    public bool DeferExtensionNonNullableKeyUnificationCheck { get; init; }
}

/// <summary>
/// A flattened relational write tree rooted at the resource root row.
/// </summary>
public sealed record FlattenedWriteSet
{
    public FlattenedWriteSet(RootWriteRowBuffer rootRow)
    {
        RootRow = rootRow ?? throw new ArgumentNullException(nameof(rootRow));
    }

    /// <summary>
    /// The root table row plus all attached root-extension rows and collection candidates.
    /// </summary>
    public RootWriteRowBuffer RootRow { get; init; }
}

/// <summary>
/// One flattened value in authoritative <see cref="TableWritePlan.ColumnBindings" /> order.
/// </summary>
public abstract record FlattenedWriteValue
{
    /// <summary>
    /// A materialized scalar, FK, ordinal, or already-resolved key value.
    /// </summary>
    public sealed record Literal(object? Value) : FlattenedWriteValue;

    /// <summary>
    /// The root <c>DocumentId</c> remains unresolved and will be supplied by a later write stage.
    /// </summary>
    public sealed record UnresolvedRootDocumentId : FlattenedWriteValue
    {
        private UnresolvedRootDocumentId() { }

        public static UnresolvedRootDocumentId Instance { get; } = new();
    }

    /// <summary>
    /// A stable <c>CollectionItemId</c> remains unresolved and will be bound by a later write stage.
    /// </summary>
    public sealed record UnresolvedCollectionItemId(Guid Token) : FlattenedWriteValue
    {
        public static UnresolvedCollectionItemId Create() => new(Guid.NewGuid());
    }
}

/// <summary>
/// The root table row plus any directly attached root-extension rows and collection candidates.
/// </summary>
public sealed record RootWriteRowBuffer
{
    public RootWriteRowBuffer(
        TableWritePlan tableWritePlan,
        IEnumerable<FlattenedWriteValue> values,
        IEnumerable<RootExtensionWriteRowBuffer>? rootExtensionRows = null,
        IEnumerable<CollectionWriteCandidate>? collectionCandidates = null
    )
    {
        TableWritePlan = tableWritePlan ?? throw new ArgumentNullException(nameof(tableWritePlan));
        Values = FlattenedWriteContractSupport.ToImmutableArray(values, nameof(values));
        RootExtensionRows = FlattenedWriteContractSupport.ToImmutableArray(
            rootExtensionRows ?? [],
            nameof(rootExtensionRows)
        );
        CollectionCandidates = FlattenedWriteContractSupport.ToImmutableArray(
            collectionCandidates ?? [],
            nameof(collectionCandidates)
        );

        FlattenedWriteContractSupport.ValidateBindingCount(TableWritePlan, Values, nameof(values));
        FlattenedWriteContractSupport.ValidateTableKind(
            TableWritePlan,
            DbTableKind.Root,
            nameof(tableWritePlan)
        );
    }

    /// <summary>
    /// The compiled table plan whose binding order this row buffer follows.
    /// </summary>
    public TableWritePlan TableWritePlan { get; init; }

    /// <summary>
    /// Row values in authoritative <see cref="TableWritePlan.ColumnBindings" /> order.
    /// </summary>
    public ImmutableArray<FlattenedWriteValue> Values { get; init; }

    /// <summary>
    /// Root extension rows nested directly under the resource root.
    /// </summary>
    public ImmutableArray<RootExtensionWriteRowBuffer> RootExtensionRows { get; init; }

    /// <summary>
    /// Collection candidates nested directly under the resource root.
    /// </summary>
    public ImmutableArray<CollectionWriteCandidate> CollectionCandidates { get; init; }
}

/// <summary>
/// A root-scope extension row buffer plus any extension child collections under that extension site.
/// </summary>
public sealed record RootExtensionWriteRowBuffer
{
    public RootExtensionWriteRowBuffer(
        TableWritePlan tableWritePlan,
        IEnumerable<FlattenedWriteValue> values,
        IEnumerable<CollectionWriteCandidate>? collectionCandidates = null,
        bool hasSubmittedScopeData = false
    )
    {
        TableWritePlan = tableWritePlan ?? throw new ArgumentNullException(nameof(tableWritePlan));
        Values = FlattenedWriteContractSupport.ToImmutableArray(values, nameof(values));
        CollectionCandidates = FlattenedWriteContractSupport.ToImmutableArray(
            collectionCandidates ?? [],
            nameof(collectionCandidates)
        );
        HasSubmittedScopeData = hasSubmittedScopeData;

        FlattenedWriteContractSupport.ValidateBindingCount(TableWritePlan, Values, nameof(values));

        var tableKind = TableWritePlan.TableModel.IdentityMetadata.TableKind;

        if (tableKind is DbTableKind.RootExtension)
        {
            return;
        }

        throw new ArgumentException(
            $"{nameof(RootExtensionWriteRowBuffer)} requires a table kind of "
                + $"{nameof(DbTableKind.RootExtension)}. Actual value: {tableKind}.",
            nameof(tableWritePlan)
        );
    }

    /// <summary>
    /// The compiled table plan whose binding order this row buffer follows.
    /// </summary>
    public TableWritePlan TableWritePlan { get; init; }

    /// <summary>
    /// Row values in authoritative <see cref="TableWritePlan.ColumnBindings" /> order.
    /// </summary>
    public ImmutableArray<FlattenedWriteValue> Values { get; init; }

    /// <summary>
    /// Collection candidates nested directly under this root extension scope.
    /// </summary>
    public ImmutableArray<CollectionWriteCandidate> CollectionCandidates { get; init; }

    /// <summary>
    /// True when the request body actually contained at least one bound property at this scope —
    /// distinguishing "submitted with explicit null fields" from a buffer the flattener
    /// synthesized for an absent scope under <c>EmitEmptyExtensionBuffers</c>. The
    /// profile-aware merge consults this flag as defense-in-depth when guarding hidden scopes,
    /// since a presence-aware signal is the only reliable way to tell explicit-null submission
    /// apart from default-flattened null values.
    /// </summary>
    public bool HasSubmittedScopeData { get; init; }
}

/// <summary>
/// A persisted collection-row candidate plus any nested collections and aligned extension scopes that belong to it.
/// </summary>
public sealed record CollectionWriteCandidate
{
    public CollectionWriteCandidate(
        TableWritePlan tableWritePlan,
        IEnumerable<int> ordinalPath,
        int requestOrder,
        IEnumerable<FlattenedWriteValue> values,
        IEnumerable<object?> semanticIdentityValues,
        IEnumerable<SemanticIdentityPart> semanticIdentityInOrder,
        IEnumerable<CandidateAttachedAlignedScopeData>? attachedAlignedScopeData = null,
        IEnumerable<CollectionWriteCandidate>? collectionCandidates = null
    )
    {
        ArgumentNullException.ThrowIfNull(semanticIdentityInOrder);

        TableWritePlan = tableWritePlan ?? throw new ArgumentNullException(nameof(tableWritePlan));
        OrdinalPath = FlattenedWriteContractSupport.ToImmutableArray(ordinalPath, nameof(ordinalPath));
        Values = FlattenedWriteContractSupport.ToImmutableArray(values, nameof(values));
        SemanticIdentityValues = FlattenedWriteContractSupport.ToImmutableArray(
            semanticIdentityValues,
            nameof(semanticIdentityValues)
        );
        AttachedAlignedScopeData = FlattenedWriteContractSupport.ToImmutableArray(
            attachedAlignedScopeData ?? [],
            nameof(attachedAlignedScopeData)
        );
        CollectionCandidates = FlattenedWriteContractSupport.ToImmutableArray(
            collectionCandidates ?? [],
            nameof(collectionCandidates)
        );
        RequestOrder = requestOrder;

        ArgumentOutOfRangeException.ThrowIfNegative(requestOrder);

        if (OrdinalPath.IsDefaultOrEmpty)
        {
            throw new ArgumentException(
                $"{nameof(ordinalPath)} must contain at least one array ordinal.",
                nameof(ordinalPath)
            );
        }

        var tableKind = TableWritePlan.TableModel.IdentityMetadata.TableKind;

        if (tableKind is not (DbTableKind.Collection or DbTableKind.ExtensionCollection))
        {
            throw new ArgumentException(
                $"{nameof(CollectionWriteCandidate)} requires a table kind of "
                    + $"{nameof(DbTableKind.Collection)} or {nameof(DbTableKind.ExtensionCollection)}. "
                    + $"Actual value: {tableKind}.",
                nameof(tableWritePlan)
            );
        }

        FlattenedWriteContractSupport.ValidateBindingCount(TableWritePlan, Values, nameof(values));

        var mergePlan = TableWritePlan.CollectionMergePlan;

        if (mergePlan is null)
        {
            throw new ArgumentException(
                $"{nameof(CollectionWriteCandidate)} requires {nameof(TableWritePlan.CollectionMergePlan)} "
                    + "to be present.",
                nameof(tableWritePlan)
            );
        }

        if (SemanticIdentityValues.Length != mergePlan.SemanticIdentityBindings.Length)
        {
            throw new ArgumentException(
                $"{nameof(semanticIdentityValues)} must contain one entry per compiled semantic identity binding. "
                    + $"Expected {mergePlan.SemanticIdentityBindings.Length}, actual {SemanticIdentityValues.Length}.",
                nameof(semanticIdentityValues)
            );
        }

        SemanticIdentityInOrder = FlattenedWriteContractSupport.ToImmutableArray(
            semanticIdentityInOrder,
            nameof(semanticIdentityInOrder)
        );

        if (SemanticIdentityInOrder.Length != mergePlan.SemanticIdentityBindings.Length)
        {
            throw new ArgumentException(
                $"{nameof(semanticIdentityInOrder)} must contain one entry per compiled semantic identity binding. "
                    + $"Expected {mergePlan.SemanticIdentityBindings.Length}, actual {SemanticIdentityInOrder.Length}.",
                nameof(semanticIdentityInOrder)
            );
        }
    }

    /// <summary>
    /// The compiled table plan whose binding order this candidate follows.
    /// </summary>
    public TableWritePlan TableWritePlan { get; init; }

    /// <summary>
    /// The request array ordinal path that identified this candidate during traversal.
    /// </summary>
    public ImmutableArray<int> OrdinalPath { get; init; }

    /// <summary>
    /// The sibling order emitted by the request traversal for the candidate's immediate scope.
    /// </summary>
    public int RequestOrder { get; init; }

    /// <summary>
    /// Candidate values in authoritative <see cref="TableWritePlan.ColumnBindings" /> order.
    /// </summary>
    public ImmutableArray<FlattenedWriteValue> Values { get; init; }

    /// <summary>
    /// The compiled semantic-identity values in deterministic binding order.
    /// </summary>
    public ImmutableArray<object?> SemanticIdentityValues { get; init; }

    /// <summary>
    /// The compiled semantic-identity parts in deterministic binding order, preserving
    /// missing-vs-explicit-null semantics for profile collection matching.
    /// </summary>
    public ImmutableArray<SemanticIdentityPart> SemanticIdentityInOrder { get; init; }

    /// <summary>
    /// Collection-aligned one-to-one scopes that remain attached to the owning collection candidate.
    /// </summary>
    public ImmutableArray<CandidateAttachedAlignedScopeData> AttachedAlignedScopeData { get; init; }

    /// <summary>
    /// Nested collection candidates that hang directly from this collection scope.
    /// </summary>
    public ImmutableArray<CollectionWriteCandidate> CollectionCandidates { get; init; }
}

/// <summary>
/// One collection-aligned one-to-one scope that remains attached to its owning collection candidate.
/// </summary>
public sealed record CandidateAttachedAlignedScopeData
{
    public CandidateAttachedAlignedScopeData(
        TableWritePlan tableWritePlan,
        IEnumerable<FlattenedWriteValue> values,
        IEnumerable<CollectionWriteCandidate>? collectionCandidates = null,
        bool hasSubmittedScopeData = false
    )
    {
        TableWritePlan = tableWritePlan ?? throw new ArgumentNullException(nameof(tableWritePlan));
        Values = FlattenedWriteContractSupport.ToImmutableArray(values, nameof(values));
        CollectionCandidates = FlattenedWriteContractSupport.ToImmutableArray(
            collectionCandidates ?? [],
            nameof(collectionCandidates)
        );
        HasSubmittedScopeData = hasSubmittedScopeData;

        FlattenedWriteContractSupport.ValidateTableKind(
            TableWritePlan,
            DbTableKind.CollectionExtensionScope,
            nameof(tableWritePlan)
        );
        FlattenedWriteContractSupport.ValidateBindingCount(TableWritePlan, Values, nameof(values));
    }

    /// <summary>
    /// The compiled table plan for the aligned one-to-one scope.
    /// </summary>
    public TableWritePlan TableWritePlan { get; init; }

    /// <summary>
    /// Row values in authoritative <see cref="TableWritePlan.ColumnBindings" /> order.
    /// </summary>
    public ImmutableArray<FlattenedWriteValue> Values { get; init; }

    /// <summary>
    /// Extension child collections nested under this aligned scope.
    /// </summary>
    public ImmutableArray<CollectionWriteCandidate> CollectionCandidates { get; init; }

    /// <summary>
    /// True when the request body actually contained at least one bound property at this scope.
    /// See <see cref="RootExtensionWriteRowBuffer.HasSubmittedScopeData"/> for the rationale.
    /// </summary>
    public bool HasSubmittedScopeData { get; init; }
}

/// <summary>
/// The write-input invariants that do not depend on a resolved target document, shared by the
/// pre-resolution <see cref="RelationalWriteExecutorInput"/> and the resolved
/// <see cref="RelationalWriteExecutorRequest"/>. Both validate them, so an input cannot reach the
/// database before failing and the resolved request stays independently valid; keeping the rules
/// here is what stops the two contracts from drifting apart.
/// </summary>
internal static class RelationalWriteInputValidation
{
    public static void ValidateOperationTargetPairing(
        RelationalWriteOperationKind operationKind,
        RelationalWriteTargetRequest targetRequest
    )
    {
        if (
            (operationKind, targetRequest)
            is not
                (RelationalWriteOperationKind.Post, RelationalWriteTargetRequest.Post)
                and not
                (RelationalWriteOperationKind.Put, RelationalWriteTargetRequest.Put)
        )
        {
            throw new ArgumentException(
                $"{nameof(targetRequest)} must match relational write operation '{operationKind}'.",
                nameof(targetRequest)
            );
        }
    }

    public static void ValidatePlanAgreement(
        MappingSet mappingSet,
        ResourceWritePlan writePlan,
        ResourceReadPlan? existingDocumentReadPlan,
        ReferenceResolverRequest referenceResolutionRequest
    )
    {
        if (
            existingDocumentReadPlan is not null
            && existingDocumentReadPlan.Model.Resource != writePlan.Model.Resource
        )
        {
            throw new ArgumentException(
                $"{nameof(existingDocumentReadPlan)} must target resource '{RelationalWriteSupport.FormatResource(writePlan.Model.Resource)}'.",
                nameof(existingDocumentReadPlan)
            );
        }

        if (!ReferenceEquals(mappingSet, referenceResolutionRequest.MappingSet))
        {
            throw new ArgumentException(
                $"{nameof(referenceResolutionRequest)} must reference the same mapping set instance supplied to the executor request.",
                nameof(referenceResolutionRequest)
            );
        }

        if (referenceResolutionRequest.RequestResource != writePlan.Model.Resource)
        {
            throw new ArgumentException(
                $"{nameof(referenceResolutionRequest)} must target resource '{RelationalWriteSupport.FormatResource(writePlan.Model.Resource)}'.",
                nameof(referenceResolutionRequest)
            );
        }
    }
}

/// <summary>
/// Input contract for executor-owned relational write orchestration.
/// </summary>
public sealed record RelationalWriteExecutorRequest
{
    public RelationalWriteExecutorRequest(
        MappingSet mappingSet,
        RelationalWriteOperationKind operationKind,
        RelationalWriteTargetRequest targetRequest,
        ResourceWritePlan writePlan,
        ResourceReadPlan? existingDocumentReadPlan,
        JsonNode selectedBody,
        bool allowIdentityUpdates,
        TraceId traceId,
        ReferenceResolverRequest referenceResolutionRequest,
        RelationalWriteTargetContext targetContext,
        BackendProfileWriteContext? profileWriteContext = null,
        WritePrecondition? writePrecondition = null,
        RelationshipAuthorizationResult? storedRelationshipAuthorization = null,
        RelationshipAuthorizationResult? proposedRelationshipAuthorization = null,
        RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization = null,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization = null,
        string tenantKey = ""
    )
    {
        MappingSet = mappingSet ?? throw new ArgumentNullException(nameof(mappingSet));
        OperationKind = operationKind;
        TargetRequest = targetRequest ?? throw new ArgumentNullException(nameof(targetRequest));
        WritePlan = writePlan ?? throw new ArgumentNullException(nameof(writePlan));
        ExistingDocumentReadPlan = existingDocumentReadPlan;
        SelectedBody = selectedBody ?? throw new ArgumentNullException(nameof(selectedBody));
        AllowIdentityUpdates = allowIdentityUpdates;
        TraceId = traceId;
        TenantKey = tenantKey ?? throw new ArgumentNullException(nameof(tenantKey));
        ReferenceResolutionRequest = referenceResolutionRequest
            ?? throw new ArgumentNullException(nameof(referenceResolutionRequest));
        TargetContext = targetContext ?? throw new ArgumentNullException(nameof(targetContext));

        RelationalWriteInputValidation.ValidateOperationTargetPairing(OperationKind, TargetRequest);

        // The only invariant that needs a resolved target, so it stays here rather than in the shared
        // pre-target validation.
        if (
            TargetContext is RelationalWriteTargetContext.CreateNew
            && OperationKind != RelationalWriteOperationKind.Post
        )
        {
            throw new ArgumentException(
                $"{nameof(targetContext)} cannot be CreateNew for relational write operation '{OperationKind}'.",
                nameof(targetContext)
            );
        }

        RelationalWriteInputValidation.ValidatePlanAgreement(
            MappingSet,
            WritePlan,
            ExistingDocumentReadPlan,
            ReferenceResolutionRequest
        );

        ProfileWriteContext = profileWriteContext;
        WritePrecondition = writePrecondition ?? new WritePrecondition.None();
        StoredRelationshipAuthorization = storedRelationshipAuthorization;
        ProposedRelationshipAuthorization = proposedRelationshipAuthorization;
        StoredNamespaceAuthorization = storedNamespaceAuthorization;
        ProposedNamespaceAuthorization = proposedNamespaceAuthorization;
    }

    /// <summary>
    /// The active mapping set selected for the current request.
    /// </summary>
    public MappingSet MappingSet { get; init; }

    /// <summary>
    /// The write entrypoint that initiated executor orchestration.
    /// </summary>
    public RelationalWriteOperationKind OperationKind { get; init; }

    /// <summary>
    /// The original request-side lookup input retained for retry, freshness, and diagnostics.
    /// </summary>
    public RelationalWriteTargetRequest TargetRequest { get; init; }

    /// <summary>
    /// The repository-resolved target document context for the active executor attempt.
    /// </summary>
    public RelationalWriteTargetContext TargetContext { get; init; }

    /// <summary>
    /// The compiled write plan selected for the write resource.
    /// </summary>
    public ResourceWritePlan WritePlan { get; init; }

    /// <summary>
    /// The compiled read plan selected for existing-document flows, when available.
    /// </summary>
    public ResourceReadPlan? ExistingDocumentReadPlan { get; init; }

    /// <summary>
    /// The caller-selected body the executor will eventually persist.
    /// </summary>
    public JsonNode SelectedBody { get; init; }

    /// <summary>
    /// Whether identity-changing writes are allowed for this resource.
    /// </summary>
    public bool AllowIdentityUpdates { get; init; }

    /// <summary>
    /// The request trace id for diagnostics.
    /// </summary>
    public TraceId TraceId { get; init; }

    /// <summary>
    /// The normalized request tenant key used for target-scoped write telemetry.
    /// Empty string identifies the default/non-tenant target.
    /// </summary>
    public string TenantKey { get; init; }

    /// <summary>
    /// Reference-resolution inputs the executor must resolve inside the shared write session.
    /// </summary>
    public ReferenceResolverRequest ReferenceResolutionRequest { get; init; }

    /// <summary>
    /// Optional profile write context when a writable profile applies.
    /// Null when no profile applies. Downstream stages use this to decide whether to run the
    /// profile-constrained flatten/merge path or the no-profile merge/persist path.
    /// </summary>
    public BackendProfileWriteContext? ProfileWriteContext { get; init; }

    /// <summary>
    /// Typed HTTP write precondition, if any.
    /// </summary>
    public WritePrecondition WritePrecondition { get; init; }

    /// <summary>
    /// Operation-neutral stored-value relationship authorization result for existing-target updates, when required.
    /// Null when no stored relationship authorization applies.
    /// </summary>
    public RelationshipAuthorizationResult? StoredRelationshipAuthorization { get; init; }

    /// <summary>
    /// Operation-neutral proposed-value relationship authorization plan, when required.
    /// Accepts <see cref="RelationshipAuthorizationResult.Authorized"/> for executable proposed
    /// checks and <see cref="RelationshipAuthorizationResult.NoClaims"/> for deferred denials that
    /// must surface only after proposed namespace authorization has had its chance to deny.
    /// </summary>
    public RelationshipAuthorizationResult? ProposedRelationshipAuthorization { get; init; }

    /// <summary>
    /// Stored-value namespace authorization for existing-target writes, when <c>NamespaceBased</c>
    /// participates. Evaluated inside the locked-target boundary before any precondition. Null when
    /// no stored namespace authorization applies.
    /// </summary>
    public RelationalWriteNamespaceAuthorization? StoredNamespaceAuthorization { get; init; }

    /// <summary>
    /// Proposed-value namespace authorization for this write, when <c>NamespaceBased</c> participates.
    /// Evaluated after merge finalizes the root row and before persist/commit. Null when no proposed
    /// namespace authorization applies.
    /// </summary>
    public RelationalWriteNamespaceAuthorization? ProposedNamespaceAuthorization { get; init; }

    /// <summary>
    /// Every custom view-based check planned for this write, across both value sources. Stored checks are
    /// evaluated inside the locked-target boundary before any precondition, interleaved with the namespace
    /// checks by configured index; proposed checks after merge finalizes the root row. Null when no custom
    /// view participates.
    /// </summary>
    public RelationalCustomViewAuthorization? CustomViewAuthorization { get; init; }

    /// <summary>
    /// POST-specific relationship authorization plans for target-dependent create-new vs upsert-as-update
    /// selection inside the executor's write session.
    /// </summary>
    internal PostRelationshipAuthorizationPlans? PostRelationshipAuthorizationPlans { get; init; }

    /// <summary>
    /// The API client's <c>CreatorOwnershipTokenId</c>, stamped onto <c>dms.Document</c> when this write
    /// creates a document. Null when the client has no creator token, which stamps null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The executor only stamps this value; it never authorizes with it. Where <c>OwnershipBased</c> is planned
    /// for a create, preflight has already judged it against the client's <c>OwnershipTokenIds</c> and carried
    /// any denial in <see cref="DeferredCreateOwnershipFailureResult"/>, so a create that reaches the insert
    /// stamps a token the client can reach. Where it is not planned, the create stamps whatever this value is.
    /// </para>
    /// <para>
    /// Carried on every write regardless of configured strategies, because stamping is unconditional. It is
    /// ignored for a write that resolves to an existing target: no <c>UPDATE</c> statement mentions the
    /// column, which is what preserves the stored token across PUT and upsert-as-update.
    /// </para>
    /// </remarks>
    public short? CreatorOwnershipTokenId { get; init; }

    /// <summary>
    /// The ownership check planned for this write, or <see langword="null"/> when <c>OwnershipBased</c> is
    /// not configured. It authorizes the stored token, so it decides an update and is vacuous for a create —
    /// which is why one plan can serve a POST whose branch is not yet known. A create is decided instead by
    /// <see cref="DeferredCreateOwnershipFailureResult"/>.
    /// </summary>
    public RelationalOwnershipAuthorization? StoredOwnershipAuthorization { get; init; }

    /// <summary>
    /// The result a POST owes if it resolves to an existing target while its stored ownership check could not
    /// be parameterized — today only the token cap — or <see langword="null"/>. Returned in the ownership
    /// slot, after the custom-view and namespace checks and before the relationship check, so no DML is
    /// issued. A create never sees it: the same cap reaches a create through
    /// <see cref="DeferredCreateOwnershipFailureResult"/> instead. Set only by the POST preflight, and only with
    /// <see cref="StoredOwnershipAuthorization"/> null.
    /// </summary>
    public RelationalWriteExecutorResult? DeferredStoredOwnershipFailureResult { get; init; }

    /// <summary>
    /// The result a POST owes if it resolves to a create while <c>OwnershipBased</c> is planned for the Create
    /// action — an ownership 403 or the token-cap 500 decided from the application context by
    /// <see cref="CreateOwnershipAuthorization"/> — or <see langword="null"/>. The create-side counterpart of
    /// <see cref="DeferredStoredOwnershipFailureResult"/>, which it never replaces: each is owed only on its own
    /// target kind. Returned by the second command in a create's ownership slot — after the proposed custom-view
    /// and namespace checks, before the create-new relationship check — with no data-modifying statement and no
    /// collection-key reservation. Never set for a PUT, which cannot create.
    /// </summary>
    public RelationalWriteExecutorResult? DeferredCreateOwnershipFailureResult { get; init; }

    /// <summary>
    /// Whether the resolved attempt still has proposed authorization that can deny or fail closed.
    /// Stored-only checks and self-basis checks already satisfied by the stored phase need no deferral.
    /// </summary>
    internal bool HasPendingProposedAuthorization =>
        ProposedRelationshipAuthorization
            is RelationshipAuthorizationResult.Authorized
                or RelationshipAuthorizationResult.NoClaims
        || ProposedNamespaceAuthorization is not null
        || (
            TargetContext is RelationalWriteTargetContext.CreateNew
            && DeferredCreateOwnershipFailureResult is not null
        )
        || (
            CustomViewAuthorization is { } customView
            && customView.ProposedChecks.Any(check =>
                TargetContext is not RelationalWriteTargetContext.ExistingDocument
                || check.CheckTarget is not CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable
                || !customView.StoredChecks.Any(stored =>
                    stored.ConfiguredStrategy == check.ConfiguredStrategy
                )
            )
        );
}

/// <summary>
/// Input contract for executor-owned relational write orchestration before the target document is
/// known. Carries every executor input except the resolved target context, which the executor
/// obtains from its own lookup inside the open write session so the observation and the write share
/// one transaction. <see cref="Resolve"/> is the only way to reach the fully resolved
/// <see cref="RelationalWriteExecutorRequest"/>, which remains the single place cross-field write
/// input validation lives.
/// </summary>
public sealed record RelationalWriteExecutorInput
{
    public RelationalWriteExecutorInput(
        MappingSet mappingSet,
        RelationalWriteOperationKind operationKind,
        RelationalWriteTargetRequest targetRequest,
        ResourceWritePlan writePlan,
        ResourceReadPlan? existingDocumentReadPlan,
        JsonNode selectedBody,
        bool allowIdentityUpdates,
        TraceId traceId,
        ReferenceResolverRequest referenceResolutionRequest,
        BackendProfileWriteContext? profileWriteContext = null,
        WritePrecondition? writePrecondition = null,
        RelationshipAuthorizationResult? storedRelationshipAuthorization = null,
        RelationshipAuthorizationResult? proposedRelationshipAuthorization = null,
        RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization = null,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization = null,
        string tenantKey = ""
    )
    {
        MappingSet = mappingSet ?? throw new ArgumentNullException(nameof(mappingSet));
        OperationKind = operationKind;
        TargetRequest = targetRequest ?? throw new ArgumentNullException(nameof(targetRequest));
        WritePlan = writePlan ?? throw new ArgumentNullException(nameof(writePlan));
        ExistingDocumentReadPlan = existingDocumentReadPlan;
        SelectedBody = selectedBody ?? throw new ArgumentNullException(nameof(selectedBody));
        AllowIdentityUpdates = allowIdentityUpdates;
        TraceId = traceId;
        TenantKey = tenantKey ?? throw new ArgumentNullException(nameof(tenantKey));
        ReferenceResolutionRequest = referenceResolutionRequest
            ?? throw new ArgumentNullException(nameof(referenceResolutionRequest));

        // Every invariant that does not need a resolved target is enforced here, so an invalid input
        // cannot open a write session or issue a target lookup before failing.
        RelationalWriteInputValidation.ValidateOperationTargetPairing(OperationKind, TargetRequest);
        RelationalWriteInputValidation.ValidatePlanAgreement(
            MappingSet,
            WritePlan,
            ExistingDocumentReadPlan,
            ReferenceResolutionRequest
        );

        ProfileWriteContext = profileWriteContext;
        WritePrecondition = writePrecondition ?? new WritePrecondition.None();
        StoredRelationshipAuthorization = storedRelationshipAuthorization;
        ProposedRelationshipAuthorization = proposedRelationshipAuthorization;
        StoredNamespaceAuthorization = storedNamespaceAuthorization;
        ProposedNamespaceAuthorization = proposedNamespaceAuthorization;
    }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.MappingSet"/>
    public MappingSet MappingSet { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.OperationKind"/>
    public RelationalWriteOperationKind OperationKind { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.TargetRequest"/>
    public RelationalWriteTargetRequest TargetRequest { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.WritePlan"/>
    public ResourceWritePlan WritePlan { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.ExistingDocumentReadPlan"/>
    public ResourceReadPlan? ExistingDocumentReadPlan { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.SelectedBody"/>
    public JsonNode SelectedBody { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.AllowIdentityUpdates"/>
    public bool AllowIdentityUpdates { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.TraceId"/>
    public TraceId TraceId { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.TenantKey"/>
    public string TenantKey { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.ReferenceResolutionRequest"/>
    public ReferenceResolverRequest ReferenceResolutionRequest { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.ProfileWriteContext"/>
    public BackendProfileWriteContext? ProfileWriteContext { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.WritePrecondition"/>
    public WritePrecondition WritePrecondition { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.StoredRelationshipAuthorization"/>
    public RelationshipAuthorizationResult? StoredRelationshipAuthorization { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.ProposedRelationshipAuthorization"/>
    public RelationshipAuthorizationResult? ProposedRelationshipAuthorization { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.StoredNamespaceAuthorization"/>
    public RelationalWriteNamespaceAuthorization? StoredNamespaceAuthorization { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.CustomViewAuthorization"/>
    public RelationalCustomViewAuthorization? CustomViewAuthorization { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.ProposedNamespaceAuthorization"/>
    public RelationalWriteNamespaceAuthorization? ProposedNamespaceAuthorization { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.PostRelationshipAuthorizationPlans"/>
    internal PostRelationshipAuthorizationPlans? PostRelationshipAuthorizationPlans { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.CreatorOwnershipTokenId"/>
    public short? CreatorOwnershipTokenId { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.StoredOwnershipAuthorization"/>
    public RelationalOwnershipAuthorization? StoredOwnershipAuthorization { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.DeferredStoredOwnershipFailureResult"/>
    public RelationalWriteExecutorResult? DeferredStoredOwnershipFailureResult { get; init; }

    /// <inheritdoc cref="RelationalWriteExecutorRequest.DeferredCreateOwnershipFailureResult"/>
    public RelationalWriteExecutorResult? DeferredCreateOwnershipFailureResult { get; init; }

    /// <summary>
    /// For a POST whose Create and Update policies differ, the authorization each branch applies. When
    /// present, this input's own authorization members hold the ExistingDocument branch's inputs, which is
    /// what the checks emitted before the target is known must use: they are stored-value checks that run
    /// only for an observed target. The branch the capture selects is overlaid before resolution. Null for
    /// PUT and for a POST whose policies are the same.
    /// </summary>
    internal PostTargetAuthorizationBundles? PostTargetAuthorizationBundles { get; init; }

    /// <summary>
    /// This input with its authorization members replaced by <paramref name="inputs"/>. Every write path
    /// sets its authorization through here, so a member added to <see cref="PostBranchAuthorizationInputs"/>
    /// and left out of this method is dropped for every write, not only for a POST whose branches differ.
    /// </summary>
    internal RelationalWriteExecutorInput WithPostBranchInputs(PostBranchAuthorizationInputs inputs) =>
        this with
        {
            StoredRelationshipAuthorization = inputs.StoredRelationshipAuthorization,
            ProposedRelationshipAuthorization = inputs.ProposedRelationshipAuthorization,
            StoredNamespaceAuthorization = inputs.StoredNamespaceAuthorization,
            ProposedNamespaceAuthorization = inputs.ProposedNamespaceAuthorization,
            PostRelationshipAuthorizationPlans = inputs.PostRelationshipAuthorizationPlans,
            CustomViewAuthorization = inputs.CustomViewAuthorization,
            StoredOwnershipAuthorization = inputs.StoredOwnershipAuthorization,
            DeferredStoredOwnershipFailureResult = inputs.DeferredStoredOwnershipFailureResult,
            DeferredCreateOwnershipFailureResult = inputs.DeferredCreateOwnershipFailureResult,
        };

    /// <summary>
    /// Produces the fully resolved executor request for a target the executor observed inside its
    /// write session. All cross-field validation runs in the resolved request's constructor.
    /// </summary>
    public RelationalWriteExecutorRequest Resolve(RelationalWriteTargetContext targetContext) =>
        new(
            MappingSet,
            OperationKind,
            TargetRequest,
            WritePlan,
            ExistingDocumentReadPlan,
            SelectedBody,
            AllowIdentityUpdates,
            TraceId,
            ReferenceResolutionRequest,
            targetContext,
            ProfileWriteContext,
            WritePrecondition,
            StoredRelationshipAuthorization,
            ProposedRelationshipAuthorization,
            StoredNamespaceAuthorization,
            ProposedNamespaceAuthorization,
            TenantKey
        )
        {
            PostRelationshipAuthorizationPlans = PostRelationshipAuthorizationPlans,
            CustomViewAuthorization = CustomViewAuthorization,
            CreatorOwnershipTokenId = CreatorOwnershipTokenId,
            StoredOwnershipAuthorization = StoredOwnershipAuthorization,
            DeferredStoredOwnershipFailureResult = DeferredStoredOwnershipFailureResult,
            DeferredCreateOwnershipFailureResult = DeferredCreateOwnershipFailureResult,
        };
}

internal sealed record PostRelationshipAuthorizationPlans(
    RelationshipAuthorizationUpdatePlan ExistingResourcePlan,
    RelationshipAuthorizationResult? CreateNewProposedRelationshipAuthorization,
    RelationalWriteExecutorResult? CreateNewImmediateResult
);

/// <summary>
/// The authorization a write's preflight plans for the executor. A PUT and a POST whose Create and Update
/// policies match carry one; a POST whose policies differ carries one per branch, each exactly what the
/// preflight plans for that branch's action list, including its own create-new and existing-resource
/// relationship plans.
/// </summary>
/// <param name="StoredOwnershipAuthorization">
/// The stored-token ownership check, or <see langword="null"/> when <c>OwnershipBased</c> is not configured. It
/// decides an update and is vacuous for a create, which is decided instead by
/// <paramref name="DeferredCreateOwnershipFailureResult"/> from the application context.
/// </param>
/// <param name="DeferredStoredOwnershipFailureResult">
/// The failure a POST owes if it resolves to an existing target while its ownership check could not be
/// parameterized; see <see cref="RelationalWriteExecutorRequest.DeferredStoredOwnershipFailureResult"/>.
/// </param>
/// <param name="DeferredCreateOwnershipFailureResult">
/// The failure a POST owes if it resolves to a create; see
/// <see cref="RelationalWriteExecutorRequest.DeferredCreateOwnershipFailureResult"/>.
/// </param>
internal sealed record PostBranchAuthorizationInputs(
    RelationshipAuthorizationResult? StoredRelationshipAuthorization,
    RelationshipAuthorizationResult? ProposedRelationshipAuthorization,
    RelationalWriteNamespaceAuthorization? StoredNamespaceAuthorization,
    RelationalWriteNamespaceAuthorization? ProposedNamespaceAuthorization,
    PostRelationshipAuthorizationPlans? PostRelationshipAuthorizationPlans,
    RelationalCustomViewAuthorization? CustomViewAuthorization,
    RelationalOwnershipAuthorization? StoredOwnershipAuthorization,
    RelationalWriteExecutorResult? DeferredStoredOwnershipFailureResult,
    RelationalWriteExecutorResult? DeferredCreateOwnershipFailureResult
)
{
    /// <summary>
    /// No authorization input at all: the value a write without a preflight carries.
    /// </summary>
    public static PostBranchAuthorizationInputs None { get; } =
        new(null, null, null, null, null, null, null, null, null);
}

/// <summary>
/// One POST branch: either the authorization to apply, or the result the branch owes as soon as the target
/// selects it.
/// </summary>
internal abstract record PostBranchAuthorization
{
    private PostBranchAuthorization() { }

    public sealed record Authorized(PostBranchAuthorizationInputs Inputs) : PostBranchAuthorization;

    /// <summary>
    /// The branch's result, returned right after capture and before any stored check, precondition,
    /// reference failure, merge or DML.
    /// </summary>
    public sealed record Immediate(RelationalWriteExecutorResult Result) : PostBranchAuthorization;
}

/// <summary>
/// The branch authorization of a POST whose Create and Update policies differ.
/// </summary>
internal sealed record PostTargetAuthorizationBundles(
    PostBranchAuthorization CreateNew,
    PostBranchAuthorization ExistingDocument
)
{
    /// <summary>
    /// The branch the observed target selects.
    /// </summary>
    public PostBranchAuthorization Select(RelationalWriteTargetContext targetContext) =>
        PostTargetAction.For(targetContext) is UpsertTargetAction.Create ? CreateNew : ExistingDocument;

    /// <summary>
    /// Whether the checks cannot be co-batched with the capture. A branch result owed right after capture
    /// must precede every stored check, and a create-new relationship result must precede reference
    /// resolution and hydration, so either one needs the capture to run alone first.
    /// </summary>
    public bool RequiresOrderedSegments =>
        CreateNew is PostBranchAuthorization.Immediate
        || ExistingDocument is PostBranchAuthorization.Immediate
        || HasCreateNewRelationshipImmediateResult(CreateNew);

    private static bool HasCreateNewRelationshipImmediateResult(PostBranchAuthorization branch) =>
        branch is PostBranchAuthorization.Authorized authorized
        && authorized.Inputs.PostRelationshipAuthorizationPlans?.CreateNewImmediateResult is not null;
}

/// <summary>
/// Namespace authorization inputs threaded from the repository write preflight into the executor.
/// </summary>
/// <param name="Checks">The planned namespace authorization checks in emission order.</param>
/// <param name="NamespacePrefixParameterization">The dialect-specific namespace prefix parameterization.</param>
public sealed record RelationalWriteNamespaceAuthorization(
    IReadOnlyList<NamespaceAuthorizationCheckSpec> Checks,
    NamespacePrefixParameterization NamespacePrefixParameterization
);

/// <summary>
/// Ownership authorization inputs threaded from a repository preflight into execution.
/// </summary>
/// <param name="Check">
/// The single planned ownership check. A value rather than a list: ownership reads one column against one
/// token list, so it evaluates once per operation however many times <c>OwnershipBased</c> is configured.
/// </param>
/// <param name="OwnershipTokenParameterization">The dialect-specific ownership-token parameterization.</param>
/// <remarks>
/// The check's <c>RawConfiguredIndex</c> is the configured position the AUTH1 payload carries, used to
/// attribute a denial back to this check. It deliberately does not order execution: ownership always runs
/// last among the AND-combined strategies whatever position it is configured at, so unlike the custom-view
/// checks it is never partitioned around <c>NamespaceBased</c> by configured index.
/// </remarks>
public sealed record RelationalOwnershipAuthorization(
    OwnershipAuthorizationCheckSpec Check,
    OwnershipTokenParameterization OwnershipTokenParameterization
);

/// <summary>
/// Every custom view-based check planned for one request, across both value sources.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Checks"/> is the request's single full planned list, and the only list a <c>cv1</c> failure may
/// be mapped against. Execution slices it — by value source, and within the stored source by configured
/// position relative to <c>NamespaceBased</c> — but no slice is ever the authority for resolving a payload.
/// Indexes are request-wide for that reason: batches sharing a command also share one provider exception, so a
/// per-slice index would leave two checks both reporting index 0. Each emitted slice need only carry
/// nonnegative, strictly increasing indexes, which is all the compiler enforces — a slice may skip an index a
/// check settled in C# holds.
/// </para>
/// <para>
/// Stored and proposed checks must be compiled and executed as separate batches. A compiled batch's row guard
/// applies to every statement in it, so a create path needs its stored checks vacuous while its proposed
/// checks still run — which one batch cannot express.
/// </para>
/// </remarks>
public sealed record RelationalCustomViewAuthorization
{
    public RelationalCustomViewAuthorization(
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> checks
    )
    {
        ArgumentNullException.ThrowIfNull(checks);

        // Copied, not aliased: IReadOnlyList is a read-only view, so a caller holding the underlying List
        // could otherwise append or replace entries after construction and leave the slices describing
        // contents this instance no longer reports.
        Checks = [.. checks];
        StoredChecks =
        [
            .. Checks.Where(static check =>
                check.ValueSource is CustomViewAuthorizationCheckValueSource.Stored
            ),
        ];
        ProposedChecks =
        [
            .. Checks.Where(static check =>
                check.ValueSource is CustomViewAuthorizationCheckValueSource.Proposed
            ),
        ];
    }

    /// <summary>
    /// The request's full planned list, and the only list a <c>cv1</c> failure may be mapped against.
    /// </summary>
    /// <remarks>
    /// Deliberately not <c>init</c>-settable, and neither are the slices. A positional record would allow
    /// <c>with { Checks = ... }</c> to replace this list while the copy constructor carried over slices
    /// computed from the previous one, leaving them describing checks the instance no longer holds — which
    /// would silently skip or mis-slice checks at execution. The constructor also copies its argument, since
    /// a read-only view over a caller's mutable list would let the same divergence happen from outside.
    /// Producing a different set therefore requires constructing a new instance, which recomputes both
    /// slices from it.
    /// </remarks>
    public IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> Checks { get; }

    /// <summary>The stored-value checks, in planned order. Always derived from <see cref="Checks"/>.</summary>
    public IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> StoredChecks { get; }

    /// <summary>The proposed-value checks, in planned order. Always derived from <see cref="Checks"/>.</summary>
    public IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> ProposedChecks { get; }
}

/// <summary>
/// Backend-local classification of one executor attempt.
/// </summary>
public abstract record RelationalWriteExecutorAttemptOutcome
{
    /// <summary>
    /// The executor applied a real relational write.
    /// </summary>
    public sealed record AppliedWrite : RelationalWriteExecutorAttemptOutcome
    {
        private AppliedWrite() { }

        public static AppliedWrite Instance { get; } = new();
    }

    /// <summary>
    /// The executor proved the request was unchanged and committed a guarded no-op.
    /// </summary>
    public sealed record GuardedNoOp : RelationalWriteExecutorAttemptOutcome
    {
        private GuardedNoOp() { }

        public static GuardedNoOp Instance { get; } = new();
    }

    /// <summary>
    /// The executor detected an unchanged compare, but freshness was lost before success could be returned.
    /// </summary>
    public sealed record StaleNoOpCompare : RelationalWriteExecutorAttemptOutcome
    {
        private StaleNoOpCompare() { }

        public static StaleNoOpCompare Instance { get; } = new();
    }

    /// <summary>
    /// The executor exited through a non-attempt-success path such as validation or not-yet-implemented work.
    /// </summary>
    public sealed record Failed : RelationalWriteExecutorAttemptOutcome
    {
        private Failed() { }

        public static Failed Instance { get; } = new();
    }
}

/// <summary>
/// Executor result wrapper that preserves the repository's POST/PUT result split.
/// </summary>
public abstract record RelationalWriteExecutorResult
{
    protected RelationalWriteExecutorResult(RelationalWriteExecutorAttemptOutcome attemptOutcome)
    {
        AttemptOutcome = attemptOutcome ?? throw new ArgumentNullException(nameof(attemptOutcome));
    }

    /// <summary>
    /// Internal classification of the executor attempt.
    /// </summary>
    public RelationalWriteExecutorAttemptOutcome AttemptOutcome { get; init; }

    /// <summary>
    /// Custom-view checks configured ahead of a POST branch's planning failure, validated after the write
    /// session closes and before the result is returned, so a missing or non-conforming view keeps its own
    /// failure instead of being masked by the branch's.
    /// </summary>
    internal IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> CustomViewChecksToValidateAfterSession { get; init; } =
    [];

    /// <summary>
    /// The executor completed a POST write path.
    /// </summary>
    public sealed record Upsert : RelationalWriteExecutorResult
    {
        public Upsert(UpsertResult result)
            : this(result, RelationalWriteExecutorAttemptOutcome.Failed.Instance) { }

        public Upsert(UpsertResult result, RelationalWriteExecutorAttemptOutcome attemptOutcome)
            : base(attemptOutcome)
        {
            Result = result ?? throw new ArgumentNullException(nameof(result));
        }

        public UpsertResult Result { get; init; }

        public void Deconstruct(out UpsertResult result)
        {
            result = Result;
        }

        public void Deconstruct(
            out UpsertResult result,
            out RelationalWriteExecutorAttemptOutcome attemptOutcome
        )
        {
            result = Result;
            attemptOutcome = AttemptOutcome;
        }
    }

    /// <summary>
    /// The executor completed a PUT write path.
    /// </summary>
    public sealed record Update : RelationalWriteExecutorResult
    {
        public Update(UpdateResult result)
            : this(result, RelationalWriteExecutorAttemptOutcome.Failed.Instance) { }

        public Update(UpdateResult result, RelationalWriteExecutorAttemptOutcome attemptOutcome)
            : base(attemptOutcome)
        {
            Result = result ?? throw new ArgumentNullException(nameof(result));
        }

        public UpdateResult Result { get; init; }

        public void Deconstruct(out UpdateResult result)
        {
            result = Result;
        }

        public void Deconstruct(
            out UpdateResult result,
            out RelationalWriteExecutorAttemptOutcome attemptOutcome
        )
        {
            result = Result;
            attemptOutcome = AttemptOutcome;
        }
    }
}

/// <summary>
/// The action a POST's observed target selects: Create for a new document, Update for an existing one.
/// </summary>
internal static class PostTargetAction
{
    public static UpsertTargetAction For(RelationalWriteTargetContext targetContext) =>
        targetContext switch
        {
            RelationalWriteTargetContext.CreateNew => UpsertTargetAction.Create,
            RelationalWriteTargetContext.ExistingDocument => UpsertTargetAction.Update,
            _ => throw new InvalidOperationException(
                $"POST action selection does not support target context '{targetContext.GetType().Name}'."
            ),
        };
}

/// <summary>
/// Attributes a POST's security-configuration failure to the action its observed target selected.
/// </summary>
internal static class PostActionAttribution
{
    /// <summary>
    /// <paramref name="result"/> attributed to <paramref name="selectedPostAction"/> when it is a POST
    /// security-configuration failure not yet attributed; otherwise <paramref name="result"/> unchanged.
    /// </summary>
    public static RelationalWriteExecutorResult Apply(
        RelationalWriteExecutorResult result,
        UpsertTargetAction? selectedPostAction
    )
    {
        if (selectedPostAction is not { } action || result is not RelationalWriteExecutorResult.Upsert upsert)
        {
            return result;
        }

        var attributed = Apply(upsert.Result, action);
        return ReferenceEquals(attributed, upsert.Result) ? result : upsert with { Result = attributed };
    }

    /// <summary>
    /// <paramref name="result"/> attributed to <paramref name="action"/> when it is a security-configuration
    /// failure not yet attributed; otherwise <paramref name="result"/> unchanged.
    /// </summary>
    public static UpsertResult Apply(UpsertResult result, UpsertTargetAction action) =>
        result is UpsertResult.UpsertFailureSecurityConfiguration { TargetAction: null } failure
            ? failure with
            {
                TargetAction = action,
            }
            : result;
}

/// <summary>
/// Relational write executor invoked after repository guard rails and request shaping succeed.
/// </summary>
public interface IRelationalWriteExecutor
{
    /// <summary>
    /// Executes the relational write, resolving the target document inside the write session it opens.
    /// </summary>
    Task<RelationalWriteExecutorResult> ExecuteAsync(
        RelationalWriteExecutorInput input,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Shared validation and immutable-array helpers for flattened write contracts.
/// </summary>
internal static class FlattenedWriteContractSupport
{
    public static ImmutableArray<T> ToImmutableArray<T>(IEnumerable<T> items, string parameterName)
    {
        if (items is null)
        {
            throw new ArgumentNullException(parameterName);
        }

        return [.. items];
    }

    public static void ValidateBindingCount(
        TableWritePlan tableWritePlan,
        ImmutableArray<FlattenedWriteValue> values,
        string parameterName
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);

        if (values.Length == tableWritePlan.ColumnBindings.Length)
        {
            return;
        }

        throw new ArgumentException(
            $"{parameterName} must contain one entry per {nameof(TableWritePlan.ColumnBindings)} value. "
                + $"Expected {tableWritePlan.ColumnBindings.Length}, actual {values.Length}.",
            parameterName
        );
    }

    public static void ValidateTableKind(
        TableWritePlan tableWritePlan,
        DbTableKind requiredKind,
        string parameterName
    )
    {
        ArgumentNullException.ThrowIfNull(tableWritePlan);

        var actualKind = tableWritePlan.TableModel.IdentityMetadata.TableKind;

        if (actualKind == requiredKind)
        {
            return;
        }

        throw new ArgumentException(
            $"Expected table kind {requiredKind} but found {actualKind}.",
            parameterName
        );
    }
}
