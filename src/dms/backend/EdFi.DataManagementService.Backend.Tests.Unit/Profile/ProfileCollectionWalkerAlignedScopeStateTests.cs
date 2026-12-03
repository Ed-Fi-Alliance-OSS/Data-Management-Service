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
