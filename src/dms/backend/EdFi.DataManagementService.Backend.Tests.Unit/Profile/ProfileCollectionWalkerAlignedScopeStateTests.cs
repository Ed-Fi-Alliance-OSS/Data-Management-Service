// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Tests.Unit.Profile.ProfileTestDoubles;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// DMS-1742: two stored collection items keyed by a descriptor, each with a stored
/// collection-aligned extension row whose table inlines the non-collection scope
/// <c>detail</c>. Core addresses each item's aligned scope and detail scope states by the
/// item's descriptor URI, while the walker addresses the aligned scope instance by the matched
/// row's descriptor id. The first item's stored detail state hides <c>someField</c>; the second
/// item's hides nothing. The merge must find each instance's aligned scope states, and must
/// govern each aligned row by its own item's detail state: the first keeps its stored
/// <c>someField</c>, and the second takes the request value.
/// </summary>
[TestFixture]
public class Given_descriptor_keyed_collection_items_whose_aligned_extension_inlines_a_descendant_scope
{
    private const string ParentsScope = DescriptorBackedNestedTopologyBuilders.ParentsScope;
    private const string AlignedScope = "$.parents[*]._ext.aligned";
    private const string DetailScope = "$.parents[*]._ext.aligned.detail";
    private const string UriA = "uri://ed-fi.org/ParentTypeDescriptor#A";
    private const string UriB = "uri://ed-fi.org/ParentTypeDescriptor#B";
    private const int DescriptorIdA = 11;
    private const int DescriptorIdB = 22;
    private const long DocumentId = 345L;
    private const long ParentItemIdA = 100L;
    private const long ParentItemIdB = 200L;

    private TableWritePlan _alignedPlan = null!;
    private ProfileMergeOutcome _outcome;

    [SetUp]
    public void Setup()
    {
        var (descriptorPlan, parentsPlan, _) =
            DescriptorBackedNestedTopologyBuilders.BuildRootParentsAndChildrenPlan();
        var rootPlan = descriptorPlan.TablePlansInDependencyOrder[0];
        _alignedPlan = BuildCollectionWithAlignedExtensionAndInlinedDescendantPlan(
            descendantScopeRelativePath: DetailScope,
            descendantBindingRelativePath: $"{DetailScope}.someField"
        ).TablePlansInDependencyOrder[2];

        var plan = new ResourceWritePlan(
            descriptorPlan.Model with
            {
                TablesInDependencyOrder =
                [
                    rootPlan.TableModel,
                    parentsPlan.TableModel,
                    _alignedPlan.TableModel,
                ],
            },
            [rootPlan, parentsPlan, _alignedPlan]
        );

        var body = new JsonObject
        {
            ["parents"] = new JsonArray(Item(UriA, "Blue", "request A"), Item(UriB, "Green", "request B")),
        };

        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [
                RequestVisiblePresentScope("$"),
                RequestVisiblePresentScopeWithAncestors(AlignedScope, ParentsScope, Identity(UriA)),
                RequestVisiblePresentScopeWithAncestors(DetailScope, ParentsScope, Identity(UriA)),
                RequestVisiblePresentScopeWithAncestors(AlignedScope, ParentsScope, Identity(UriB)),
                RequestVisiblePresentScopeWithAncestors(DetailScope, ParentsScope, Identity(UriB)),
            ],
            [
                DescriptorBackedNestedTopologyBuilders.BuildParentRequestItemWithUri(UriA, arrayIndex: 0),
                DescriptorBackedNestedTopologyBuilders.BuildParentRequestItemWithUri(UriB, arrayIndex: 1),
            ]
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScopeWithAncestors(AlignedScope, ParentsScope, Identity(UriA)),
                StoredVisiblePresentScopeWithAncestors(
                    DetailScope,
                    ParentsScope,
                    Identity(UriA),
                    "someField"
                ),
                StoredVisiblePresentScopeWithAncestors(AlignedScope, ParentsScope, Identity(UriB)),
                StoredVisiblePresentScopeWithAncestors(DetailScope, ParentsScope, Identity(UriB)),
            ],
            [
                DescriptorBackedNestedTopologyBuilders.BuildParentStoredRowWithUri(UriA),
                DescriptorBackedNestedTopologyBuilders.BuildParentStoredRowWithUri(UriB),
            ]
        );

        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("aaaaaaaa-1742-2222-3333-bbbbbbbbbbbb"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    parentsPlan.TableModel,
                    [
                        [ParentItemIdA, DocumentId, 1, DescriptorIdA],
                        [ParentItemIdB, DocumentId, 2, DescriptorIdB],
                    ]
                ),
                new HydratedTableRows(
                    _alignedPlan.TableModel,
                    [
                        [ParentItemIdA, "Red", "stored A"],
                        [ParentItemIdB, "Yellow", "stored B"],
                    ]
                ),
            ],
            []
        );

        var flattened = new FlattenedWriteSet(
            new RootWriteRowBuffer(
                rootPlan,
                [new FlattenedWriteValue.Literal(DocumentId)],
                collectionCandidates:
                [
                    Candidate(parentsPlan, DescriptorIdA, requestOrder: 0, "Blue", "request A"),
                    Candidate(parentsPlan, DescriptorIdB, requestOrder: 1, "Green", "request B"),
                ]
            )
        );

        _outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: flattened,
                    writableRequestBody: body,
                    currentState: currentState,
                    profileRequest: request,
                    profileAppliedContext: context,
                    resolvedReferences: ResolvedDescriptors()
                )
            );
    }

    [Test]
    public void It_merges_without_a_rejection() => _outcome.IsRejection.Should().BeFalse();

    [Test]
    public void It_overlays_the_request_favorite_color_on_each_aligned_row() =>
        MergedAlignedValues(bindingIndex: 1).Should().Equal("Blue", "Green");

    [Test]
    public void It_keeps_the_stored_detail_that_the_first_items_detail_state_hides_and_takes_the_second_items_request_detail() =>
        MergedAlignedValues(bindingIndex: 2).Should().Equal("stored A", "request B");

    private object?[] MergedAlignedValues(int bindingIndex) =>
        _outcome
            .MergeResult!.TablesInDependencyOrder.Single(table =>
                table.TableWritePlan.TableModel.Table == _alignedPlan.TableModel.Table
            )
            .MergedRows.Select(row => ((FlattenedWriteValue.Literal)row.Values[bindingIndex]).Value)
            .ToArray();

    private static JsonObject Item(string uri, string favoriteColor, string someField) =>
        new()
        {
            ["parentTypeDescriptor"] = uri,
            ["_ext"] = new JsonObject
            {
                ["aligned"] = new JsonObject
                {
                    ["favoriteColor"] = favoriteColor,
                    ["detail"] = new JsonObject { ["someField"] = someField },
                },
            },
        };

    private static ImmutableArray<SemanticIdentityPart> Identity(string uri) =>
        [
            new SemanticIdentityPart(
                DescriptorBackedNestedTopologyBuilders.ParentDescriptorRelativePath,
                JsonValue.Create(uri),
                IsPresent: true
            ),
        ];

    private CollectionWriteCandidate Candidate(
        TableWritePlan parentsPlan,
        int descriptorId,
        int requestOrder,
        string favoriteColor,
        string someField
    )
    {
        var values = new FlattenedWriteValue[parentsPlan.ColumnBindings.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = new FlattenedWriteValue.Literal(null);
        }
        values[3] = new FlattenedWriteValue.Literal(descriptorId);

        return new CollectionWriteCandidate(
            tableWritePlan: parentsPlan,
            ordinalPath: [requestOrder],
            requestOrder: requestOrder,
            values: values,
            semanticIdentityValues: [descriptorId],
            semanticIdentityInOrder: SemanticIdentityTestHelpers.InferSemanticIdentityInOrderForTests(
                parentsPlan,
                [descriptorId]
            ),
            attachedAlignedScopeData:
            [
                new CandidateAttachedAlignedScopeData(
                    _alignedPlan,
                    [
                        new FlattenedWriteValue.Literal(null),
                        new FlattenedWriteValue.Literal(favoriteColor),
                        new FlattenedWriteValue.Literal(someField),
                    ],
                    hasSubmittedScopeData: true
                ),
            ]
        );
    }

    private static ResolvedReferenceSet ResolvedDescriptors() =>
        ResolvedReferenceSets.Create(
            successfulDescriptorReferencesByPath: new Dictionary<JsonPath, ResolvedDescriptorReference>
            {
                [new JsonPath("$.parents[0].parentTypeDescriptor")] = ResolvedDescriptor(
                    0,
                    UriA,
                    DescriptorIdA
                ),
                [new JsonPath("$.parents[1].parentTypeDescriptor")] = ResolvedDescriptor(
                    1,
                    UriB,
                    DescriptorIdB
                ),
            }
        );

    private static ResolvedDescriptorReference ResolvedDescriptor(
        int arrayIndex,
        string uri,
        int descriptorId
    ) =>
        new(
            Reference: new DescriptorReference(
                ResourceInfo: new BaseResourceInfo(
                    new ProjectName("Ed-Fi"),
                    new ResourceName("ParentTypeDescriptor"),
                    true
                ),
                DocumentIdentity: new DocumentIdentity([
                    new DocumentIdentityElement(new JsonPath("$.descriptor"), uri),
                ]),
                Path: new JsonPath($"$.parents[{arrayIndex}].parentTypeDescriptor")
            ),
            DescriptorId: descriptorId,
            DocumentId: 5000000000L + descriptorId,
            ResourceKeyId: 1
        );
}

/// <summary>
/// The document-reference-backed parents plan from
/// <see cref="DocumentReferenceBackedNestedTopologyBuilders"/> with <c>code</c> added to the
/// semantic identity, so siblings can reference the same document, plus a collection-aligned
/// extension whose table inlines the non-collection scope <c>detail</c>.
/// </summary>
internal static class SharedReferenceSiblings
{
    public const string ParentsScope = DocumentReferenceBackedNestedTopologyBuilders.ParentsScope;
    public const string AlignedScope = "$.parents[*]._ext.aligned";
    public const string DetailScope = "$.parents[*]._ext.aligned.detail";

    public static (
        ResourceWritePlan Plan,
        TableWritePlan RootPlan,
        TableWritePlan ParentsPlan,
        TableWritePlan AlignedPlan
    ) BuildPlan() => BuildPlan(WithCodeIdentityMember);

    /// <summary>
    /// Builds the plan with the semantic identity member that
    /// <paramref name="addIdentityMember"/> appends to the parents plan after its
    /// <c>ParentReference_DocumentId</c> member.
    /// </summary>
    public static (
        ResourceWritePlan Plan,
        TableWritePlan RootPlan,
        TableWritePlan ParentsPlan,
        TableWritePlan AlignedPlan
    ) BuildPlan(Func<TableWritePlan, TableWritePlan> addIdentityMember)
    {
        var (docRefPlan, docRefParentsPlan, _) =
            DocumentReferenceBackedNestedTopologyBuilders.BuildRootParentsAndChildrenPlan();
        var rootPlan = docRefPlan.TablePlansInDependencyOrder[0];
        var parentsPlan = addIdentityMember(docRefParentsPlan);
        var alignedPlan = BuildCollectionWithAlignedExtensionAndInlinedDescendantPlan(
            descendantScopeRelativePath: DetailScope,
            descendantBindingRelativePath: $"{DetailScope}.someField"
        ).TablePlansInDependencyOrder[2];

        var plan = new ResourceWritePlan(
            docRefPlan.Model with
            {
                TablesInDependencyOrder =
                [
                    rootPlan.TableModel,
                    parentsPlan.TableModel,
                    alignedPlan.TableModel,
                ],
            },
            [rootPlan, parentsPlan, alignedPlan]
        );

        return (plan, rootPlan, parentsPlan, alignedPlan);
    }

    public static ImmutableArray<SemanticIdentityPart> Identity(string code) =>
        [
            new SemanticIdentityPart(
                DocumentReferenceBackedNestedTopologyBuilders.ParentReferenceParentIdRelativePath,
                JsonValue.Create(DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey),
                IsPresent: true
            ),
            new SemanticIdentityPart("$.code", JsonValue.Create(code), IsPresent: true),
        ];

    public static VisibleStoredCollectionRow StoredRow(string code) =>
        new(
            new CollectionRowAddress(ParentsScope, new ScopeInstanceAddress("$", []), Identity(code)),
            ImmutableArray<string>.Empty
        );

    /// <summary>
    /// The document id that every sibling's <c>parentReference</c> resolves to.
    /// </summary>
    public const long ReferencedDocumentId = 999L;

    /// <summary>
    /// The request body of <paramref name="item"/>, which references the shared document and,
    /// when <paramref name="withExtensionData"/>, carries its collection-aligned extension.
    /// </summary>
    public static JsonObject RequestBodyItem(
        (string Code, string FavoriteColor, string SomeField) item,
        bool withExtensionData
    )
    {
        var node = new JsonObject
        {
            ["parentReference"] = new JsonObject
            {
                ["parentId"] = DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey,
            },
            ["code"] = item.Code,
        };
        if (withExtensionData)
        {
            node["_ext"] = new JsonObject
            {
                ["aligned"] = new JsonObject
                {
                    ["favoriteColor"] = item.FavoriteColor,
                    ["detail"] = new JsonObject { ["someField"] = item.SomeField },
                },
            };
        }
        return node;
    }

    /// <summary>
    /// Core's request state of <paramref name="scope"/> under the item <paramref name="code"/>:
    /// visible-present with extension data, otherwise visible-absent.
    /// </summary>
    public static RequestScopeState RequestState(string scope, string code, bool withExtensionData) =>
        withExtensionData
            ? RequestVisiblePresentScopeWithAncestors(scope, ParentsScope, Identity(code))
            : RequestVisibleAbsentScopeWithAncestors(scope, ParentsScope, Identity(code));

    /// <summary>
    /// Core's stored state of <paramref name="scope"/> under the item <paramref name="code"/>:
    /// visible-present with extension data, hiding <paramref name="hiddenMemberPaths"/>,
    /// otherwise visible-absent.
    /// </summary>
    public static StoredScopeState StoredState(
        string scope,
        string code,
        bool withExtensionData,
        params string[] hiddenMemberPaths
    ) =>
        withExtensionData
            ? StoredVisiblePresentScopeWithAncestors(scope, ParentsScope, Identity(code), hiddenMemberPaths)
            : new StoredScopeState(
                new ScopeInstanceAddress(
                    scope,
                    [new AncestorCollectionInstance(ParentsScope, Identity(code))]
                ),
                ProfileVisibilityKind.VisibleAbsent,
                ImmutableArray<string>.Empty
            );

    /// <summary>
    /// The flattener's collection candidate for <paramref name="item"/> at
    /// <paramref name="requestOrder"/>, with its collection-aligned extension data when
    /// <paramref name="withExtensionData"/>.
    /// </summary>
    public static CollectionWriteCandidate Candidate(
        TableWritePlan parentsPlan,
        TableWritePlan alignedPlan,
        (string Code, string FavoriteColor, string SomeField) item,
        int requestOrder,
        bool withExtensionData
    )
    {
        var values = new FlattenedWriteValue[parentsPlan.ColumnBindings.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = new FlattenedWriteValue.Literal(null);
        }
        // The flattener leaves the collection key unresolved until preallocation.
        values[0] = FlattenedWriteValue.UnresolvedCollectionItemId.Create();
        values[3] = new FlattenedWriteValue.Literal(ReferencedDocumentId);
        values[4] = new FlattenedWriteValue.Literal(
            DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey
        );
        values[5] = new FlattenedWriteValue.Literal(item.Code);

        return new CollectionWriteCandidate(
            tableWritePlan: parentsPlan,
            ordinalPath: [requestOrder],
            requestOrder: requestOrder,
            values: values,
            semanticIdentityValues: [ReferencedDocumentId, item.Code],
            semanticIdentityInOrder: SemanticIdentityTestHelpers.InferSemanticIdentityInOrderForTests(
                parentsPlan,
                [ReferencedDocumentId, item.Code]
            ),
            attachedAlignedScopeData: withExtensionData
                ?
                [
                    new CandidateAttachedAlignedScopeData(
                        alignedPlan,
                        [
                            new FlattenedWriteValue.Literal(null),
                            new FlattenedWriteValue.Literal(item.FavoriteColor),
                            new FlattenedWriteValue.Literal(item.SomeField),
                        ],
                        hasSubmittedScopeData: true
                    ),
                ]
                : null
        );
    }

    /// <summary>
    /// Core's resolution of the <c>parentReference</c> of each of the first
    /// <paramref name="requestItemCount"/> request items to the shared document.
    /// </summary>
    public static ResolvedReferenceSet ResolvedReferences(int requestItemCount)
    {
        var references = new Dictionary<JsonPath, ResolvedDocumentReference>();
        for (var i = 0; i < requestItemCount; i++)
        {
            var path = new JsonPath($"$.parents[{i}].parentReference");
            references[path] = new ResolvedDocumentReference(
                Reference: new DocumentReference(
                    ResourceInfo: new BaseResourceInfo(
                        new ProjectName("Ed-Fi"),
                        new ResourceName("Parent"),
                        false
                    ),
                    DocumentIdentity: new DocumentIdentity([
                        new DocumentIdentityElement(
                            new JsonPath("$.parentId"),
                            DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey
                        ),
                    ]),
                    Path: path
                ),
                DocumentId: ReferencedDocumentId,
                ResourceKeyId: 11
            );
        }
        return ResolvedReferenceSets.Create(successfulDocumentReferencesByPath: references);
    }

    /// <summary>
    /// Appends a <c>Code</c> scalar column, binding, and semantic identity member to
    /// <paramref name="parentsPlan"/>, after its <c>ParentReference_DocumentId</c> member.
    /// </summary>
    private static TableWritePlan WithCodeIdentityMember(TableWritePlan parentsPlan)
    {
        var codePath = new JsonPathExpression("$.code", []);
        var codeType = new RelationalScalarType(ScalarKind.String, MaxLength: 60);
        var codeColumn = new DbColumnModel(
            ColumnName: new DbColumnName("Code"),
            Kind: ColumnKind.Scalar,
            ScalarType: codeType,
            IsNullable: false,
            SourceJsonPath: codePath,
            TargetResource: null
        );

        return WithIdentityMember(
            parentsPlan,
            codeColumn,
            codePath,
            new WriteValueSource.Scalar(codePath, codeType)
        );
    }

    /// <summary>
    /// Appends a <c>ParentTypeDescriptor_Id</c> descriptor column, binding, and semantic
    /// identity member to <paramref name="parentsPlan"/>, after its
    /// <c>ParentReference_DocumentId</c> member.
    /// </summary>
    public static TableWritePlan WithParentTypeDescriptorIdentityMember(TableWritePlan parentsPlan)
    {
        var descriptorPath = new JsonPathExpression(
            DescriptorBackedNestedTopologyBuilders.ParentDescriptorPath,
            []
        );
        var descriptorResource = DescriptorBackedNestedTopologyBuilders.ParentTypeDescriptorResource;

        return WithIdentityMember(
            parentsPlan,
            new DbColumnModel(
                ColumnName: new DbColumnName("ParentTypeDescriptor_Id"),
                Kind: ColumnKind.DescriptorFk,
                ScalarType: new RelationalScalarType(ScalarKind.Int32),
                IsNullable: false,
                SourceJsonPath: descriptorPath,
                TargetResource: descriptorResource
            ),
            new JsonPathExpression(DescriptorBackedNestedTopologyBuilders.ParentDescriptorRelativePath, []),
            new WriteValueSource.DescriptorReference(
                descriptorResource,
                descriptorPath,
                DescriptorValuePath: null
            )
        );
    }

    /// <summary>
    /// Appends <paramref name="column"/>, its binding, and a semantic identity member at
    /// <paramref name="relativePath"/> to <paramref name="parentsPlan"/>, after its existing
    /// members.
    /// </summary>
    public static TableWritePlan WithIdentityMember(
        TableWritePlan parentsPlan,
        DbColumnModel column,
        JsonPathExpression relativePath,
        WriteValueSource source
    )
    {
        var bindingIndex = parentsPlan.ColumnBindings.Length;
        var mergePlan = parentsPlan.CollectionMergePlan!;

        return new TableWritePlan(
            TableModel: parentsPlan.TableModel with
            {
                Columns = [.. parentsPlan.TableModel.Columns, column],
                IdentityMetadata = parentsPlan.TableModel.IdentityMetadata with
                {
                    SemanticIdentityBindings =
                    [
                        .. parentsPlan.TableModel.IdentityMetadata.SemanticIdentityBindings,
                        new CollectionSemanticIdentityBinding(relativePath, column.ColumnName),
                    ],
                },
            },
            InsertSql: parentsPlan.InsertSql,
            UpdateSql: parentsPlan.UpdateSql,
            DeleteByParentSql: parentsPlan.DeleteByParentSql,
            BulkInsertBatching: parentsPlan.BulkInsertBatching with
            {
                ParametersPerRow = bindingIndex + 1,
            },
            ColumnBindings:
            [
                .. parentsPlan.ColumnBindings,
                new WriteColumnBinding(column, source, column.ColumnName.Value),
            ],
            KeyUnificationPlans: parentsPlan.KeyUnificationPlans,
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings:
                [
                    .. mergePlan.SemanticIdentityBindings,
                    new CollectionMergeSemanticIdentityBinding(relativePath, bindingIndex),
                ],
                StableRowIdentityBindingIndex: mergePlan.StableRowIdentityBindingIndex,
                UpdateByStableRowIdentitySql: mergePlan.UpdateByStableRowIdentitySql,
                DeleteByStableRowIdentitySql: mergePlan.DeleteByStableRowIdentitySql,
                OrdinalBindingIndex: mergePlan.OrdinalBindingIndex,
                CompareBindingIndexesInOrder: [.. mergePlan.CompareBindingIndexesInOrder, bindingIndex]
            ),
            CollectionKeyPreallocationPlan: parentsPlan.CollectionKeyPreallocationPlan
        );
    }
}

/// <summary>
/// DMS-1742 review regression: stored siblings A and B reference the same document and differ
/// only in <c>code</c>, so the reference natural key matches both current rows. The request
/// matches A and B and inserts sibling C with the same reference. Core addresses each item's
/// collection-aligned and inlined <c>detail</c> scope states by the item's natural key.
/// Re-addressing those states must pair each with its own item the way the collection planner
/// resolves the rows, instead of rejecting the shared natural key as ambiguous.
/// <para>With extension data, A and B have stored aligned rows and the request sends all three;
/// A's stored <c>detail</c> state hides <c>someField</c>, so A keeps its stored value while B and
/// C take the request's. Without extension data, Core still emits visible-absent aligned and
/// <c>detail</c> states on both sides; main merged that case.</para>
/// </summary>
[TestFixture(true)]
[TestFixture(false)]
public class Given_sibling_collection_items_sharing_a_referenced_document_with_a_collection_aligned_extension(
    bool withExtensionData
)
{
    private const string ParentsScope = SharedReferenceSiblings.ParentsScope;
    private const string AlignedScope = SharedReferenceSiblings.AlignedScope;
    private const string DetailScope = SharedReferenceSiblings.DetailScope;
    private const long DocumentId = 345L;
    private const long ItemIdA = 100L;
    private const long ItemIdB = 200L;

    private static readonly (string Code, string FavoriteColor, string SomeField)[] _requestItems =
    [
        ("A", "Blue", "request A"),
        ("B", "Green", "request B"),
        ("C", "Purple", "request C"),
    ];

    private TableWritePlan _parentsPlan = null!;
    private TableWritePlan _alignedPlan = null!;
    private FlattenedWriteValue.UnresolvedCollectionItemId _insertedItemKey = null!;
    private ProfileMergeOutcome _outcome;

    [SetUp]
    public void Setup()
    {
        var (plan, rootPlan, parentsPlan, alignedPlan) = SharedReferenceSiblings.BuildPlan();
        _parentsPlan = parentsPlan;
        _alignedPlan = alignedPlan;

        var body = new JsonObject
        {
            ["parents"] = new JsonArray([
                .. _requestItems.Select(item =>
                    SharedReferenceSiblings.RequestBodyItem(item, withExtensionData)
                ),
            ]),
        };

        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [
                RequestVisiblePresentScope("$"),
                .. _requestItems.SelectMany(item =>
                    new[]
                    {
                        SharedReferenceSiblings.RequestState(AlignedScope, item.Code, withExtensionData),
                        SharedReferenceSiblings.RequestState(DetailScope, item.Code, withExtensionData),
                    }
                ),
            ],
            [
                .. _requestItems.Select(
                    (item, index) =>
                        new VisibleRequestCollectionItem(
                            new CollectionRowAddress(
                                ParentsScope,
                                new ScopeInstanceAddress("$", []),
                                SharedReferenceSiblings.Identity(item.Code)
                            ),
                            Creatable: true,
                            $"$.parents[{index}]"
                        )
                ),
            ]
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                SharedReferenceSiblings.StoredState(AlignedScope, "A", withExtensionData),
                SharedReferenceSiblings.StoredState(DetailScope, "A", withExtensionData, "someField"),
                SharedReferenceSiblings.StoredState(AlignedScope, "B", withExtensionData),
                SharedReferenceSiblings.StoredState(DetailScope, "B", withExtensionData),
            ],
            [SharedReferenceSiblings.StoredRow("A"), SharedReferenceSiblings.StoredRow("B")]
        );

        var naturalKey = DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey;
        var referencedDocumentId = SharedReferenceSiblings.ReferencedDocumentId;
        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("bbbbbbbb-1742-2222-3333-cccccccccccc"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    parentsPlan.TableModel,
                    [
                        [ItemIdA, DocumentId, 1, referencedDocumentId, naturalKey, "A"],
                        [ItemIdB, DocumentId, 2, referencedDocumentId, naturalKey, "B"],
                    ]
                ),
                new HydratedTableRows(
                    alignedPlan.TableModel,
                    withExtensionData
                        ?
                        [
                            [ItemIdA, "Red", "stored A"],
                            [ItemIdB, "Yellow", "stored B"],
                        ]
                        : []
                ),
            ],
            []
        );

        CollectionWriteCandidate[] candidates =
        [
            .. _requestItems.Select(
                (item, index) =>
                    SharedReferenceSiblings.Candidate(
                        parentsPlan,
                        alignedPlan,
                        item,
                        index,
                        withExtensionData
                    )
            ),
        ];
        // C, the third request item, is new, so the merge keeps its candidate's unresolved key.
        _insertedItemKey = (FlattenedWriteValue.UnresolvedCollectionItemId)candidates[2].Values[0];

        var flattened = new FlattenedWriteSet(
            new RootWriteRowBuffer(
                rootPlan,
                [new FlattenedWriteValue.Literal(DocumentId)],
                collectionCandidates: [.. candidates]
            )
        );

        _outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: flattened,
                    writableRequestBody: body,
                    currentState: currentState,
                    profileRequest: request,
                    profileAppliedContext: context,
                    resolvedReferences: SharedReferenceSiblings.ResolvedReferences(_requestItems.Length)
                )
            );
    }

    [Test]
    public void It_merges_without_a_rejection() => _outcome.IsRejection.Should().BeFalse();

    [Test]
    public void It_keeps_each_stored_sibling_on_its_own_row_in_its_stored_position_and_appends_the_new_one()
    {
        (FlattenedWriteValue, object?, object?)[] expected =
        [
            (StoredKey(ItemIdA), 0, "A"),
            (StoredKey(ItemIdB), 1, "B"),
            (_insertedItemKey, 2, "C"),
        ];

        // Equal compares the keys with record equality, so C must keep its candidate's token.
        MergedRows(_parentsPlan)
            .OrderBy(row => (int)Value(row, 2)!)
            .Select(row => (row.Values[0], Value(row, 2), Value(row, 5)))
            .Should()
            .Equal(expected);
    }

    [Test]
    public void It_writes_each_aligned_row_under_its_own_items_scope_states()
    {
        (FlattenedWriteValue, object?, object?)[] expected = withExtensionData
            ?
            [
                (StoredKey(ItemIdA), "Blue", "stored A"),
                (StoredKey(ItemIdB), "Green", "request B"),
                (_insertedItemKey, "Purple", "request C"),
            ]
            : [];

        // Equal compares the keys with record equality, so C's aligned row must carry the token
        // of C's item.
        MergedRows(_alignedPlan)
            .Select(row => (row.Values[0], Value(row, 1), Value(row, 2)))
            .Should()
            .Equal(expected);
    }

    private RelationalWriteMergedTableRow[] MergedRows(TableWritePlan tablePlan) =>
        _outcome
            .MergeResult!.TablesInDependencyOrder.Where(table =>
                table.TableWritePlan.TableModel.Table == tablePlan.TableModel.Table
            )
            .SelectMany(table => table.MergedRows)
            .ToArray();

    private static object? Value(RelationalWriteMergedTableRow row, int bindingIndex) =>
        ((FlattenedWriteValue.Literal)row.Values[bindingIndex]).Value;

    /// <summary>
    /// The key of a merged row that keeps the stored collection item id
    /// <paramref name="collectionItemId"/>.
    /// </summary>
    private static FlattenedWriteValue StoredKey(long collectionItemId) =>
        new FlattenedWriteValue.Literal(collectionItemId);
}

/// <summary>
/// DMS-1753: stored siblings A, H and B reference the same document and differ only in
/// <c>code</c>. The profile hides H, so Core reports only A and B as visible stored rows. Core
/// rejects a request that repeats a reference, so a request carries at most one item per
/// referenced document, and siblings come to share a reference only across writes under
/// different profiles. The request resends A and omits B. Every current row the reference
/// natural key matches supplies the same document id, so the visible stored references resolve
/// to it, although the hidden sibling rules out positional pairing. The merge must keep A on
/// its own row, delete B, and keep H.
/// <para>With extension data, each stored item has an aligned row. A's stored <c>detail</c>
/// state hides <c>someField</c>, so A's aligned row takes the request's <c>favoriteColor</c> and
/// keeps its stored <c>someField</c>. B's aligned row is deleted with B, and H's stays unchanged.
/// Without extension data, Core still emits visible-absent aligned and <c>detail</c> states on
/// both sides.</para>
/// </summary>
[TestFixture(true)]
[TestFixture(false)]
public class Given_a_resent_collection_item_sharing_a_referenced_document_with_an_omitted_and_a_hidden_sibling(
    bool withExtensionData
)
{
    private const string ParentsScope = SharedReferenceSiblings.ParentsScope;
    private const string AlignedScope = SharedReferenceSiblings.AlignedScope;
    private const string DetailScope = SharedReferenceSiblings.DetailScope;
    private const long DocumentId = 345L;
    private const long ItemIdA = 100L;
    private const long HiddenItemId = 200L;
    private const long OmittedItemIdB = 300L;

    private static readonly (string Code, string FavoriteColor, string SomeField) _requestItem = (
        "A",
        "Blue",
        "request A"
    );

    private TableWritePlan _parentsPlan = null!;
    private TableWritePlan _alignedPlan = null!;
    private ProfileMergeOutcome _outcome;

    [SetUp]
    public void Setup()
    {
        var (plan, rootPlan, parentsPlan, alignedPlan) = SharedReferenceSiblings.BuildPlan();
        _parentsPlan = parentsPlan;
        _alignedPlan = alignedPlan;

        var body = new JsonObject
        {
            ["parents"] = new JsonArray(
                SharedReferenceSiblings.RequestBodyItem(_requestItem, withExtensionData)
            ),
        };

        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [
                RequestVisiblePresentScope("$"),
                SharedReferenceSiblings.RequestState(AlignedScope, "A", withExtensionData),
                SharedReferenceSiblings.RequestState(DetailScope, "A", withExtensionData),
            ],
            [
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        ParentsScope,
                        new ScopeInstanceAddress("$", []),
                        SharedReferenceSiblings.Identity("A")
                    ),
                    Creatable: true,
                    "$.parents[0]"
                ),
            ]
        );
        // Core reports the visible stored items A and B and their scope states, and nothing of
        // the hidden H.
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                SharedReferenceSiblings.StoredState(AlignedScope, "A", withExtensionData),
                SharedReferenceSiblings.StoredState(DetailScope, "A", withExtensionData, "someField"),
                SharedReferenceSiblings.StoredState(AlignedScope, "B", withExtensionData),
                SharedReferenceSiblings.StoredState(DetailScope, "B", withExtensionData),
            ],
            [SharedReferenceSiblings.StoredRow("A"), SharedReferenceSiblings.StoredRow("B")]
        );

        var naturalKey = DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey;
        var referencedDocumentId = SharedReferenceSiblings.ReferencedDocumentId;
        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("bbbbbbbb-1753-2222-3333-cccccccccccc"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    parentsPlan.TableModel,
                    [
                        [ItemIdA, DocumentId, 1, referencedDocumentId, naturalKey, "A"],
                        [HiddenItemId, DocumentId, 2, referencedDocumentId, naturalKey, "H"],
                        [OmittedItemIdB, DocumentId, 3, referencedDocumentId, naturalKey, "B"],
                    ]
                ),
                new HydratedTableRows(
                    alignedPlan.TableModel,
                    withExtensionData
                        ?
                        [
                            [ItemIdA, "Red", "stored A"],
                            [HiddenItemId, "Orange", "stored H"],
                            [OmittedItemIdB, "Yellow", "stored B"],
                        ]
                        : []
                ),
            ],
            []
        );

        var flattened = new FlattenedWriteSet(
            new RootWriteRowBuffer(
                rootPlan,
                [new FlattenedWriteValue.Literal(DocumentId)],
                collectionCandidates:
                [
                    SharedReferenceSiblings.Candidate(
                        parentsPlan,
                        alignedPlan,
                        _requestItem,
                        requestOrder: 0,
                        withExtensionData
                    ),
                ]
            )
        );

        _outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: flattened,
                    writableRequestBody: body,
                    currentState: currentState,
                    profileRequest: request,
                    profileAppliedContext: context,
                    resolvedReferences: SharedReferenceSiblings.ResolvedReferences(requestItemCount: 1)
                )
            );
    }

    [Test]
    public void It_merges_without_a_rejection() => _outcome.IsRejection.Should().BeFalse();

    [Test]
    public void It_keeps_the_resent_item_and_the_hidden_sibling_on_their_own_rows_and_deletes_the_omitted_one()
    {
        // The persister deletes the current rows absent from the merged rows.
        Keys(TableStates(_parentsPlan).SelectMany(table => table.CurrentRows))
            .Should()
            .Equal(ItemIdA, HiddenItemId, OmittedItemIdB);

        (FlattenedWriteValue, object?, object?)[] expected =
        [
            (StoredKey(ItemIdA), 0, "A"),
            (StoredKey(HiddenItemId), 1, "H"),
        ];

        // Equal compares the keys with record equality, so each row must keep its stored key.
        TableStates(_parentsPlan)
            .SelectMany(table => table.MergedRows)
            .OrderBy(row => (int)Value(row, 2)!)
            .Select(row => (row.Values[0], Value(row, 2), Value(row, 5)))
            .Should()
            .Equal(expected);
    }

    // Deleting B's row cascades to its aligned row, through the ON DELETE CASCADE foreign key of
    // the extension table, so the merge must not write it back.
    [Test]
    public void It_writes_back_only_the_aligned_rows_of_the_resent_item_and_the_hidden_sibling()
    {
        (FlattenedWriteValue, object?, object?)[] expected = withExtensionData
            ? [(StoredKey(ItemIdA), "Blue", "stored A"), (StoredKey(HiddenItemId), "Orange", "stored H")]
            : [];

        // Equal compares the keys with record equality, so each row must keep its item's key.
        TableStates(_alignedPlan)
            .SelectMany(table => table.MergedRows)
            .Select(row => (row.Values[0], Value(row, 1), Value(row, 2)))
            .Should()
            .Equal(expected);
    }

    private RelationalWriteMergedTableState[] TableStates(TableWritePlan tablePlan) =>
        [
            .. _outcome.MergeResult!.TablesInDependencyOrder.Where(table =>
                table.TableWritePlan.TableModel.Table == tablePlan.TableModel.Table
            ),
        ];

    private static object?[] Keys(IEnumerable<RelationalWriteMergedTableRow> rows) =>
        [.. rows.Select(row => Value(row, 0))];

    private static object? Value(RelationalWriteMergedTableRow row, int bindingIndex) =>
        ((FlattenedWriteValue.Literal)row.Values[bindingIndex]).Value;

    /// <summary>
    /// The key of a merged row that keeps the stored collection item id
    /// <paramref name="collectionItemId"/>.
    /// </summary>
    private static FlattenedWriteValue StoredKey(long collectionItemId) =>
        new FlattenedWriteValue.Literal(collectionItemId);
}

/// <summary>
/// DMS-1742 review regression: the parents plan of <see cref="SharedReferenceSiblings"/> keyed by
/// a document reference and a descriptor. Stored item V is visible and stored item H is hidden by
/// the profile; neither has a collection-aligned extension row. The request omits V, so V's
/// descriptor URI is absent from request resolution, and Core emits V's visible-absent aligned and
/// <c>detail</c> scope states. The walker deletes V without dispatching its aligned instance, so
/// those states are not resolved. The hidden sibling rules out positional pairing, so V's
/// descriptor can be resolved only by matching current rows on V's resolved reference, the way the
/// collection planner resolves it. The merge must delete V and keep H.
/// </summary>
[TestFixture]
public class Given_an_omitted_item_keyed_by_a_document_reference_and_a_descriptor_beside_a_hidden_sibling
{
    private const string ParentsScope = SharedReferenceSiblings.ParentsScope;
    private const string AlignedScope = SharedReferenceSiblings.AlignedScope;
    private const string DetailScope = SharedReferenceSiblings.DetailScope;
    private const string VisibleNaturalKey = "nk-visible";
    private const string VisibleUri = "uri://ed-fi.org/ParentTypeDescriptor#A";
    private const long DocumentId = 345L;
    private const long VisibleItemId = 100L;
    private const long HiddenItemId = 200L;

    private TableWritePlan _parentsPlan = null!;
    private TableWritePlan _alignedPlan = null!;
    private ProfileMergeOutcome _outcome;

    [SetUp]
    public void Setup()
    {
        var (plan, rootPlan, parentsPlan, alignedPlan) = SharedReferenceSiblings.BuildPlan(
            SharedReferenceSiblings.WithParentTypeDescriptorIdentityMember
        );
        _parentsPlan = parentsPlan;
        _alignedPlan = alignedPlan;

        ImmutableArray<SemanticIdentityPart> visibleIdentity =
        [
            new SemanticIdentityPart(
                DocumentReferenceBackedNestedTopologyBuilders.ParentReferenceParentIdRelativePath,
                JsonValue.Create(VisibleNaturalKey),
                IsPresent: true
            ),
            new SemanticIdentityPart(
                DescriptorBackedNestedTopologyBuilders.ParentDescriptorRelativePath,
                JsonValue.Create(VisibleUri),
                IsPresent: true
            ),
        ];

        var body = new JsonObject { ["parents"] = new JsonArray() };
        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [RequestVisiblePresentScope("$")],
            []
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                StoredVisibleAbsentState(AlignedScope, visibleIdentity),
                StoredVisibleAbsentState(DetailScope, visibleIdentity),
            ],
            [
                new VisibleStoredCollectionRow(
                    new CollectionRowAddress(
                        ParentsScope,
                        new ScopeInstanceAddress("$", []),
                        visibleIdentity
                    ),
                    ImmutableArray<string>.Empty
                ),
            ]
        );

        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("cccccccc-1742-2222-3333-dddddddddddd"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    parentsPlan.TableModel,
                    [
                        [VisibleItemId, DocumentId, 1, 901L, VisibleNaturalKey, 11],
                        [HiddenItemId, DocumentId, 2, 902L, "nk-hidden", 22],
                    ]
                ),
                new HydratedTableRows(alignedPlan.TableModel, []),
            ],
            []
        );

        var flattened = new FlattenedWriteSet(
            new RootWriteRowBuffer(rootPlan, [new FlattenedWriteValue.Literal(DocumentId)])
        );

        _outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: flattened,
                    writableRequestBody: body,
                    currentState: currentState,
                    profileRequest: request,
                    profileAppliedContext: context,
                    resolvedReferences: ResolvedReferenceSets.Create()
                )
            );
    }

    [Test]
    public void It_merges_without_a_rejection() => _outcome.IsRejection.Should().BeFalse();

    [Test]
    public void It_deletes_the_omitted_visible_item_and_keeps_its_hidden_sibling()
    {
        // The persister deletes the current rows absent from the merged rows.
        var parentsTable = TableState(_parentsPlan);
        Keys(parentsTable.CurrentRows).Should().Equal(VisibleItemId, HiddenItemId);
        Keys(parentsTable.MergedRows).Should().Equal(HiddenItemId);
    }

    [Test]
    public void It_writes_no_aligned_rows() =>
        _outcome
            .MergeResult!.TablesInDependencyOrder.Where(table =>
                table.TableWritePlan.TableModel.Table == _alignedPlan.TableModel.Table
            )
            .SelectMany(table => table.MergedRows)
            .Should()
            .BeEmpty();

    private RelationalWriteMergedTableState TableState(TableWritePlan tablePlan) =>
        _outcome.MergeResult!.TablesInDependencyOrder.Single(table =>
            table.TableWritePlan.TableModel.Table == tablePlan.TableModel.Table
        );

    private static object?[] Keys(ImmutableArray<RelationalWriteMergedTableRow> rows) =>
        [.. rows.Select(row => ((FlattenedWriteValue.Literal)row.Values[0]).Value)];

    private static StoredScopeState StoredVisibleAbsentState(
        string scope,
        ImmutableArray<SemanticIdentityPart> parentIdentity
    ) =>
        new(
            new ScopeInstanceAddress(scope, [new AncestorCollectionInstance(ParentsScope, parentIdentity)]),
            ProfileVisibilityKind.VisibleAbsent,
            ImmutableArray<string>.Empty
        );
}

/// <summary>
/// A root, a parents collection keyed by the scalar <c>identityField0</c>, a nested children
/// collection keyed by a descriptor, and a collection-aligned extension of each child at
/// <see cref="AlignedScope"/>. Optionally, <c>identityField0</c> uses the SQL Server identity
/// collation, so a parent the request recases matches its stored row.
/// </summary>
internal static class DescriptorKeyedChildrenWithAlignedExtension
{
    public const string ParentsScope = NestedCollectionWritePlans.ParentsScope;
    public const string ChildrenScope = "$.parents[*].children[*]";
    public const string AlignedScope = "$.parents[*].children[*]._ext.aligned";
    public const string ChildDescriptorPath = "$.parents[*].children[*].childTypeDescriptor";
    public const string ChildDescriptorRelativePath = "$.childTypeDescriptor";

    public static readonly QualifiedResourceName ChildTypeDescriptorResource = new(
        "Ed-Fi",
        "ChildTypeDescriptor"
    );

    private static readonly DbSchemaName _schema = new("edfi");

    public static (
        ResourceWritePlan Plan,
        TableWritePlan RootPlan,
        TableWritePlan ParentsPlan,
        TableWritePlan ChildrenPlan,
        TableWritePlan AlignedPlan
    ) BuildPlan(bool parentIdentityUsesSqlServerIdentityCollation = false)
    {
        var rootPlan = NestedCollectionWritePlans.BuildMinimalRootPlan();
        var parentsPlan = NestedCollectionWritePlans.BuildParentsCollectionPlan();
        if (parentIdentityUsesSqlServerIdentityCollation)
        {
            // Binding 3 is the parents' identityField0 semantic identity member.
            var identityBinding = parentsPlan.ColumnBindings[3];
            parentsPlan = parentsPlan with
            {
                ColumnBindings = parentsPlan.ColumnBindings.SetItem(
                    3,
                    identityBinding with
                    {
                        Column = identityBinding.Column with { UsesSqlServerIdentityCollation = true },
                    }
                ),
            };
        }
        var childrenPlan = BuildChildrenPlan();
        var alignedPlan = BuildAlignedPlan();

        var plan = new ResourceWritePlan(
            new RelationalResourceModel(
                Resource: new QualifiedResourceName("Ed-Fi", "DescriptorKeyedChildrenTest"),
                PhysicalSchema: _schema,
                StorageKind: ResourceStorageKind.RelationalTables,
                Root: rootPlan.TableModel,
                TablesInDependencyOrder:
                [
                    rootPlan.TableModel,
                    parentsPlan.TableModel,
                    childrenPlan.TableModel,
                    alignedPlan.TableModel,
                ],
                DocumentReferenceBindings: [],
                DescriptorEdgeSources:
                [
                    new DescriptorEdgeSource(
                        IsIdentityComponent: false,
                        DescriptorValuePath: new JsonPathExpression(ChildDescriptorPath, []),
                        Table: childrenPlan.TableModel.Table,
                        FkColumn: new DbColumnName("ChildTypeDescriptor_Id"),
                        DescriptorResource: ChildTypeDescriptorResource
                    ),
                ]
            ),
            [rootPlan, parentsPlan, childrenPlan, alignedPlan]
        );

        return (plan, rootPlan, parentsPlan, childrenPlan, alignedPlan);
    }

    public static ImmutableArray<SemanticIdentityPart> ParentIdentity(string value) =>
        [new SemanticIdentityPart("$.identityField0", JsonValue.Create(value), IsPresent: true)];

    public static ImmutableArray<SemanticIdentityPart> ChildIdentity(string uri) =>
        [new SemanticIdentityPart(ChildDescriptorRelativePath, JsonValue.Create(uri), IsPresent: true)];

    public static ScopeInstanceAddress ParentAddress(string parent) =>
        new(ParentsScope, [new AncestorCollectionInstance(ParentsScope, ParentIdentity(parent))]);

    public static ScopeInstanceAddress AlignedAddress(string parent, string childUri) =>
        new(
            AlignedScope,
            [
                new AncestorCollectionInstance(ParentsScope, ParentIdentity(parent)),
                new AncestorCollectionInstance(ChildrenScope, ChildIdentity(childUri)),
            ]
        );

    /// <summary>
    /// Layout: [ChildItemId, ParentItemId, Ordinal, ChildTypeDescriptor_Id], keyed by the
    /// descriptor. ParentItemId refers to slot 0 of the parents table's PhysicalRowIdentity.
    /// </summary>
    private static TableWritePlan BuildChildrenPlan()
    {
        var childItemIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ChildItemId"),
            Kind: ColumnKind.CollectionKey,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        var parentItemIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ParentItemId"),
            Kind: ColumnKind.ParentKeyPart,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        var ordinalColumn = new DbColumnModel(
            ColumnName: new DbColumnName("Ordinal"),
            Kind: ColumnKind.Ordinal,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        var descriptorPath = new JsonPathExpression(ChildDescriptorPath, []);
        var descriptorColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ChildTypeDescriptor_Id"),
            Kind: ColumnKind.DescriptorFk,
            ScalarType: new RelationalScalarType(ScalarKind.Int32),
            IsNullable: false,
            SourceJsonPath: descriptorPath,
            TargetResource: ChildTypeDescriptorResource
        );
        DbColumnModel[] columns = [childItemIdColumn, parentItemIdColumn, ordinalColumn, descriptorColumn];
        var identityPath = new JsonPathExpression(ChildDescriptorRelativePath, []);

        var tableModel = new DbTableModel(
            Table: new DbTableName(_schema, "ChildrenTable"),
            JsonScope: new JsonPathExpression(ChildrenScope, []),
            Key: new TableKey(
                "PK_ChildrenTable",
                [new DbKeyColumn(new DbColumnName("ChildItemId"), ColumnKind.CollectionKey)]
            ),
            Columns: columns,
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Collection,
                PhysicalRowIdentityColumns: [new DbColumnName("ChildItemId")],
                RootScopeLocatorColumns: [],
                ImmediateParentScopeLocatorColumns: [new DbColumnName("ParentItemId")],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(identityPath, descriptorColumn.ColumnName),
                ]
            ),
        };

        return new TableWritePlan(
            TableModel: tableModel,
            InsertSql: "INSERT INTO edfi.\"ChildrenTable\" VALUES (@ChildItemId)",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, columns.Length, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(childItemIdColumn, new WriteValueSource.Precomputed(), "ChildItemId"),
                new WriteColumnBinding(
                    parentItemIdColumn,
                    new WriteValueSource.ParentKeyPart(0),
                    "ParentItemId"
                ),
                new WriteColumnBinding(ordinalColumn, new WriteValueSource.Ordinal(), "Ordinal"),
                new WriteColumnBinding(
                    descriptorColumn,
                    new WriteValueSource.DescriptorReference(
                        ChildTypeDescriptorResource,
                        descriptorPath,
                        DescriptorValuePath: null
                    ),
                    "ChildTypeDescriptor_Id"
                ),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings: [new CollectionMergeSemanticIdentityBinding(identityPath, 3)],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE edfi.\"ChildrenTable\" SET X = @X WHERE \"ChildItemId\" = @ChildItemId",
                DeleteByStableRowIdentitySql: "DELETE FROM edfi.\"ChildrenTable\" WHERE \"ChildItemId\" = @ChildItemId",
                OrdinalBindingIndex: 2,
                CompareBindingIndexesInOrder: [3, 2]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(
                new DbColumnName("ChildItemId"),
                0
            )
        );
    }

    /// <summary>
    /// Layout: [ChildItemId, FavoriteColor], one row per child, keyed by the child row's
    /// PhysicalRowIdentity.
    /// </summary>
    private static TableWritePlan BuildAlignedPlan()
    {
        var childItemIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ChildItemId"),
            Kind: ColumnKind.ParentKeyPart,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        var favoriteColorPath = new JsonPathExpression($"{AlignedScope}.favoriteColor", []);
        var favoriteColorType = new RelationalScalarType(ScalarKind.String, MaxLength: 60);
        var favoriteColorColumn = new DbColumnModel(
            ColumnName: new DbColumnName("FavoriteColor"),
            Kind: ColumnKind.Scalar,
            ScalarType: favoriteColorType,
            IsNullable: true,
            SourceJsonPath: favoriteColorPath,
            TargetResource: null
        );

        var tableModel = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("sample"), "ChildrenAlignedExtension"),
            JsonScope: new JsonPathExpression(AlignedScope, []),
            Key: new TableKey(
                "PK_ChildrenAlignedExtension",
                [new DbKeyColumn(new DbColumnName("ChildItemId"), ColumnKind.ParentKeyPart)]
            ),
            Columns: [childItemIdColumn, favoriteColorColumn],
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.CollectionExtensionScope,
                PhysicalRowIdentityColumns: [new DbColumnName("ChildItemId")],
                RootScopeLocatorColumns: [],
                ImmediateParentScopeLocatorColumns: [new DbColumnName("ChildItemId")],
                SemanticIdentityBindings: []
            ),
        };

        return new TableWritePlan(
            TableModel: tableModel,
            InsertSql: "INSERT INTO sample.\"ChildrenAlignedExtension\" DEFAULT VALUES",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, 2, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(
                    childItemIdColumn,
                    new WriteValueSource.ParentKeyPart(0),
                    "ChildItemId"
                ),
                new WriteColumnBinding(
                    favoriteColorColumn,
                    new WriteValueSource.Scalar(favoriteColorPath, favoriteColorType),
                    "FavoriteColor"
                ),
            ],
            KeyUnificationPlans: []
        );
    }
}

/// <summary>
/// DMS-1742 review regression: stored parent P1 has two children keyed by a descriptor, visible
/// child V and child H that the profile hides. Stored parent P2 has one child, C. Each child can
/// have a collection-aligned extension row. The request omits P1 and resends P2 and C with C's
/// extension, so the walker deletes P1 without visiting its children and merges C's aligned
/// instance. Core emits a stored aligned scope state for V, visible-present when V has a stored
/// extension row and visible-absent when it does not. V's descriptor URI is absent from request
/// resolution, its identity is descriptor-only, and the hidden sibling rules out positional
/// pairing, so V's identity cannot be resolved. Aligned scope states must be resolved only for
/// the instances the walker dispatches: resolving V's state at walker construction, or with
/// every state when C's instance is dispatched, fails the merge.
/// </summary>
/// <remarks>
/// When the request recases P2 and C, P2's <c>identityField0</c> uses the SQL Server identity
/// collation, so the planner matches the request's <c>p2</c> to the stored <c>P2</c>, and the
/// request spells C's descriptor URI in lower case. Core's request ancestors are aligned to the
/// stored parent spelling, but C keeps the request's descriptor spelling, so C's aligned request
/// state is addressed only by the request item's chain and its stored state only by the stored
/// row's chain.
/// </remarks>
[TestFixture(true, false)]
[TestFixture(false, false)]
[TestFixture(true, true)]
public class Given_an_omitted_parent_of_a_visible_and_a_hidden_descriptor_keyed_child_beside_a_dispatched_aligned_instance(
    bool visibleChildHasStoredExtensionRow,
    bool requestRecasesKeptParentAndChild
)
{
    private const string ParentsScope = DescriptorKeyedChildrenWithAlignedExtension.ParentsScope;
    private const string ChildrenScope = DescriptorKeyedChildrenWithAlignedExtension.ChildrenScope;
    private const string OmittedParent = "P1";
    private const string KeptParent = "P2";
    private const string VisibleChildUri = "uri://ed-fi.org/ChildTypeDescriptor#V";
    private const string KeptChildUri = "uri://ed-fi.org/ChildTypeDescriptor#C";
    private const int VisibleChildDescriptorId = 11;
    private const int HiddenChildDescriptorId = 22;
    private const int KeptChildDescriptorId = 33;
    private const long DocumentId = 345L;
    private const long OmittedParentItemId = 100L;
    private const long KeptParentItemId = 200L;
    private const long VisibleChildItemId = 1001L;
    private const long HiddenChildItemId = 1002L;
    private const long KeptChildItemId = 2001L;

    private readonly string _requestKeptParent = requestRecasesKeptParentAndChild ? "p2" : KeptParent;
    private readonly string _requestKeptChildUri = requestRecasesKeptParentAndChild
        ? "uri://ed-fi.org/childtypedescriptor#c"
        : KeptChildUri;

    private TableWritePlan _parentsPlan = null!;
    private TableWritePlan _alignedPlan = null!;
    private ProfileMergeOutcome _outcome;

    [SetUp]
    public void Setup()
    {
        var (plan, rootPlan, parentsPlan, childrenPlan, alignedPlan) =
            DescriptorKeyedChildrenWithAlignedExtension.BuildPlan(
                parentIdentityUsesSqlServerIdentityCollation: requestRecasesKeptParentAndChild
            );
        _parentsPlan = parentsPlan;
        _alignedPlan = alignedPlan;

        var body = new JsonObject
        {
            ["parents"] = new JsonArray(
                new JsonObject
                {
                    ["identityField0"] = _requestKeptParent,
                    ["children"] = new JsonArray(
                        new JsonObject
                        {
                            ["childTypeDescriptor"] = _requestKeptChildUri,
                            ["_ext"] = new JsonObject
                            {
                                ["aligned"] = new JsonObject { ["favoriteColor"] = "Blue" },
                            },
                        }
                    ),
                }
            ),
        };

        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [
                RequestVisiblePresentScope("$"),
                new RequestScopeState(
                    DescriptorKeyedChildrenWithAlignedExtension.AlignedAddress(
                        _requestKeptParent,
                        _requestKeptChildUri
                    ),
                    ProfileVisibilityKind.VisiblePresent,
                    Creatable: true
                ),
            ],
            [
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        ParentsScope,
                        new ScopeInstanceAddress("$", []),
                        DescriptorKeyedChildrenWithAlignedExtension.ParentIdentity(_requestKeptParent)
                    ),
                    Creatable: true,
                    "$.parents[0]"
                ),
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        ChildrenScope,
                        DescriptorKeyedChildrenWithAlignedExtension.ParentAddress(_requestKeptParent),
                        DescriptorKeyedChildrenWithAlignedExtension.ChildIdentity(_requestKeptChildUri)
                    ),
                    Creatable: true,
                    "$.parents[0].children[0]"
                ),
            ]
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                new StoredScopeState(
                    DescriptorKeyedChildrenWithAlignedExtension.AlignedAddress(
                        OmittedParent,
                        VisibleChildUri
                    ),
                    visibleChildHasStoredExtensionRow
                        ? ProfileVisibilityKind.VisiblePresent
                        : ProfileVisibilityKind.VisibleAbsent,
                    ImmutableArray<string>.Empty
                ),
                new StoredScopeState(
                    DescriptorKeyedChildrenWithAlignedExtension.AlignedAddress(KeptParent, KeptChildUri),
                    ProfileVisibilityKind.VisiblePresent,
                    ImmutableArray<string>.Empty
                ),
            ],
            [
                StoredParentRow(OmittedParent),
                StoredParentRow(KeptParent),
                StoredChildRow(OmittedParent, VisibleChildUri),
                StoredChildRow(KeptParent, KeptChildUri),
            ]
        );

        List<object?[]> alignedRows =
        [
            [KeptChildItemId, "Red"],
        ];
        if (visibleChildHasStoredExtensionRow)
        {
            alignedRows.Insert(0, [VisibleChildItemId, "Yellow"]);
        }

        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("eeeeeeee-1742-2222-3333-ffffffffffff"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    parentsPlan.TableModel,
                    [
                        [OmittedParentItemId, DocumentId, 1, OmittedParent],
                        [KeptParentItemId, DocumentId, 2, KeptParent],
                    ]
                ),
                new HydratedTableRows(
                    childrenPlan.TableModel,
                    [
                        [VisibleChildItemId, OmittedParentItemId, 1, VisibleChildDescriptorId],
                        [HiddenChildItemId, OmittedParentItemId, 2, HiddenChildDescriptorId],
                        [KeptChildItemId, KeptParentItemId, 1, KeptChildDescriptorId],
                    ]
                ),
                new HydratedTableRows(alignedPlan.TableModel, alignedRows),
            ],
            // The stored spelling of C's descriptor, so the request's spelling resolves it.
            [new HydratedDescriptorRows([new DescriptorUriRow(KeptChildDescriptorId, KeptChildUri)])]
        );

        var flattened = new FlattenedWriteSet(
            new RootWriteRowBuffer(
                rootPlan,
                [new FlattenedWriteValue.Literal(DocumentId)],
                collectionCandidates: [KeptParentCandidate(parentsPlan, childrenPlan)]
            )
        );

        _outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: flattened,
                    writableRequestBody: body,
                    currentState: currentState,
                    profileRequest: request,
                    profileAppliedContext: context,
                    resolvedReferences: KeptChildDescriptorResolution()
                )
            );
    }

    [Test]
    public void It_merges_without_a_rejection() => _outcome.IsRejection.Should().BeFalse();

    [Test]
    public void It_schedules_the_omitted_parent_for_deletion()
    {
        // The persister deletes the current rows absent from the merged rows.
        var parentsTable = TableState(_parentsPlan);
        Keys(parentsTable.CurrentRows).Should().Equal(OmittedParentItemId, KeptParentItemId);
        Keys(parentsTable.MergedRows).Should().Equal(KeptParentItemId);
    }

    [Test]
    public void It_merges_the_request_extension_into_the_kept_childs_aligned_row()
    {
        var alignedTable = TableState(_alignedPlan);
        Keys(alignedTable.MergedRows).Should().Equal(KeptChildItemId);
        alignedTable
            .MergedRows.Select(row => ((FlattenedWriteValue.Literal)row.Values[1]).Value)
            .Should()
            .Equal("Blue");
    }

    private RelationalWriteMergedTableState TableState(TableWritePlan tablePlan) =>
        _outcome.MergeResult!.TablesInDependencyOrder.Single(table =>
            table.TableWritePlan.TableModel.Table == tablePlan.TableModel.Table
        );

    private static object?[] Keys(ImmutableArray<RelationalWriteMergedTableRow> rows) =>
        [.. rows.Select(row => ((FlattenedWriteValue.Literal)row.Values[0]).Value)];

    private static VisibleStoredCollectionRow StoredParentRow(string parent) =>
        new(
            new CollectionRowAddress(
                ParentsScope,
                new ScopeInstanceAddress("$", []),
                DescriptorKeyedChildrenWithAlignedExtension.ParentIdentity(parent)
            ),
            ImmutableArray<string>.Empty
        );

    private static VisibleStoredCollectionRow StoredChildRow(string parent, string childUri) =>
        new(
            new CollectionRowAddress(
                ChildrenScope,
                DescriptorKeyedChildrenWithAlignedExtension.ParentAddress(parent),
                DescriptorKeyedChildrenWithAlignedExtension.ChildIdentity(childUri)
            ),
            ImmutableArray<string>.Empty
        );

    private CollectionWriteCandidate KeptParentCandidate(
        TableWritePlan parentsPlan,
        TableWritePlan childrenPlan
    )
    {
        var childCandidate = new CollectionWriteCandidate(
            tableWritePlan: childrenPlan,
            ordinalPath: [0, 0],
            requestOrder: 0,
            values:
            [
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(KeptChildDescriptorId),
            ],
            semanticIdentityValues: [KeptChildDescriptorId],
            semanticIdentityInOrder: SemanticIdentityTestHelpers.InferSemanticIdentityInOrderForTests(
                childrenPlan,
                [KeptChildDescriptorId]
            ),
            attachedAlignedScopeData:
            [
                new CandidateAttachedAlignedScopeData(
                    _alignedPlan,
                    [new FlattenedWriteValue.Literal(null), new FlattenedWriteValue.Literal("Blue")],
                    hasSubmittedScopeData: true
                ),
            ]
        );

        return new CollectionWriteCandidate(
            tableWritePlan: parentsPlan,
            ordinalPath: [0],
            requestOrder: 0,
            values:
            [
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(_requestKeptParent),
            ],
            semanticIdentityValues: [_requestKeptParent],
            semanticIdentityInOrder: SemanticIdentityTestHelpers.InferSemanticIdentityInOrderForTests(
                parentsPlan,
                [_requestKeptParent]
            ),
            collectionCandidates: [childCandidate]
        );
    }

    private ResolvedReferenceSet KeptChildDescriptorResolution()
    {
        var path = new JsonPath("$.parents[0].children[0].childTypeDescriptor");

        return ResolvedReferenceSets.Create(
            successfulDescriptorReferencesByPath: new Dictionary<JsonPath, ResolvedDescriptorReference>
            {
                [path] = new(
                    Reference: new DescriptorReference(
                        ResourceInfo: new BaseResourceInfo(
                            new ProjectName("Ed-Fi"),
                            new ResourceName("ChildTypeDescriptor"),
                            true
                        ),
                        DocumentIdentity: new DocumentIdentity([
                            new DocumentIdentityElement(new JsonPath("$.descriptor"), _requestKeptChildUri),
                        ]),
                        Path: path
                    ),
                    DescriptorId: KeptChildDescriptorId,
                    DocumentId: 5000000000L + KeptChildDescriptorId,
                    ResourceKeyId: 1
                ),
            }
        );
    }
}
