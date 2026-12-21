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
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Tests.Unit.Profile.ProfileTestDoubles;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// The parents plan of <see cref="SharedReferenceSiblings"/> keyed by a document reference and a
/// descriptor, with the collection <see cref="AlignedChildrenScope"/> nested in each item's
/// collection-aligned extension.
/// </summary>
internal static class ReferenceAndDescriptorKeyedParentsWithAlignedChildren
{
    public const string ParentsScope = SharedReferenceSiblings.ParentsScope;
    public const string AlignedScope = SharedReferenceSiblings.AlignedScope;
    public const string DetailScope = SharedReferenceSiblings.DetailScope;
    public const string AlignedChildrenScope =
        AlignedExtensionScopeWithChildrenTopologyBuilders.AlignedChildrenScope;

    public static (
        ResourceWritePlan Plan,
        TableWritePlan RootPlan,
        TableWritePlan ParentsPlan,
        TableWritePlan AlignedPlan,
        TableWritePlan AlignedChildrenPlan
    ) BuildPlan()
    {
        var (basePlan, rootPlan, parentsPlan, alignedPlan) = SharedReferenceSiblings.BuildPlan(
            SharedReferenceSiblings.WithParentTypeDescriptorIdentityMember
        );
        var alignedChildrenPlan = AlignedExtensionScopeWithChildrenTopologyBuilders
            .BuildPlan()
            .AlignedChildrenPlan;

        var plan = new ResourceWritePlan(
            basePlan.Model with
            {
                TablesInDependencyOrder =
                [
                    .. basePlan.Model.TablesInDependencyOrder,
                    alignedChildrenPlan.TableModel,
                ],
            },
            [.. basePlan.TablePlansInDependencyOrder, alignedChildrenPlan]
        );

        return (plan, rootPlan, parentsPlan, alignedPlan, alignedChildrenPlan);
    }

    public static ImmutableArray<SemanticIdentityPart> ParentIdentity(
        string naturalKey,
        string descriptorUri
    ) =>
        [
            new SemanticIdentityPart(
                DocumentReferenceBackedNestedTopologyBuilders.ParentReferenceParentIdRelativePath,
                JsonValue.Create(naturalKey),
                IsPresent: true
            ),
            new SemanticIdentityPart(
                DescriptorBackedNestedTopologyBuilders.ParentDescriptorRelativePath,
                JsonValue.Create(descriptorUri),
                IsPresent: true
            ),
        ];

    public static ScopeInstanceAddress AlignedAddress(ImmutableArray<SemanticIdentityPart> parentIdentity) =>
        new(AlignedScope, [new AncestorCollectionInstance(ParentsScope, parentIdentity)]);

    public static VisibleStoredCollectionRow StoredParentRow(
        ImmutableArray<SemanticIdentityPart> parentIdentity
    ) =>
        new(
            new CollectionRowAddress(ParentsScope, new ScopeInstanceAddress("$", []), parentIdentity),
            ImmutableArray<string>.Empty
        );

    public static VisibleStoredCollectionRow StoredAlignedChildRow(
        ImmutableArray<SemanticIdentityPart> parentIdentity,
        string childIdentity
    ) =>
        new(
            new CollectionRowAddress(
                AlignedChildrenScope,
                AlignedAddress(parentIdentity),
                [
                    new SemanticIdentityPart(
                        "$.identityField0",
                        JsonValue.Create(childIdentity),
                        IsPresent: true
                    ),
                ]
            ),
            ImmutableArray<string>.Empty
        );

    /// <summary>
    /// A current parents row, laid out as [ParentItemId, ParentDocumentId, Ordinal,
    /// ParentReference_DocumentId, ParentReference_ParentId, ParentTypeDescriptor_Id].
    /// </summary>
    public static CurrentCollectionRowSnapshot ParentRowSnapshot(
        long parentItemId,
        long referencedDocumentId,
        string naturalKey,
        int descriptorId
    ) =>
        new(
            parentItemId,
            [
                new SemanticIdentityPart(
                    DocumentReferenceBackedNestedTopologyBuilders.ParentReferenceParentIdRelativePath,
                    JsonValue.Create(referencedDocumentId),
                    IsPresent: true
                ),
                new SemanticIdentityPart(
                    DescriptorBackedNestedTopologyBuilders.ParentDescriptorRelativePath,
                    JsonValue.Create(descriptorId),
                    IsPresent: true
                ),
            ],
            StoredOrdinal: 1,
            new RelationalWriteMergedTableRow(
                ImmutableArray<FlattenedWriteValue>.Empty,
                ImmutableArray<FlattenedWriteValue>.Empty
            ),
            new Dictionary<DbColumnName, object?>
            {
                [new DbColumnName("ParentReference_DocumentId")] = referencedDocumentId,
                [new DbColumnName("ParentReference_ParentId")] = naturalKey,
                [new DbColumnName("ParentTypeDescriptor_Id")] = descriptorId,
            }
        );
}

/// <summary>
/// DMS-1752: stored item V of a collection keyed by a document reference and a descriptor is
/// visible and has a collection-aligned extension row with one visible row in the collection
/// nested in that extension. Optionally, stored item H, which the profile hides, has its own
/// extension row and nested row. The request omits V, so V's descriptor URI is absent from request
/// resolution. At construction the walker indexes V's nested row under V's canonical address, so
/// it resolves V's reference natural key to the referenced document id and then matches V's
/// descriptor id on that document id. Matching the descriptor first compared V's natural key with
/// stored document ids, and the hidden sibling rules out positional pairing, so the merge failed.
/// The merge must delete V, which removes its extension row and nested row, and keep H with its
/// own.
/// </summary>
[TestFixture(true)]
[TestFixture(false)]
public class Given_an_omitted_item_keyed_by_a_document_reference_and_a_descriptor_with_a_row_nested_in_its_aligned_extension(
    bool withHiddenSibling
)
{
    private const string VisibleUri = "uri://ed-fi.org/ParentTypeDescriptor#A";
    private const long DocumentId = 345L;
    private const long VisibleItemId = 100L;
    private const long HiddenItemId = 200L;
    private const long VisibleChildItemId = 1001L;
    private const long HiddenChildItemId = 2001L;

    private TableWritePlan _parentsPlan = null!;
    private TableWritePlan _alignedPlan = null!;
    private TableWritePlan _alignedChildrenPlan = null!;
    private ProfileMergeOutcome _outcome;

    [SetUp]
    public void Setup()
    {
        var (plan, rootPlan, parentsPlan, alignedPlan, alignedChildrenPlan) =
            ReferenceAndDescriptorKeyedParentsWithAlignedChildren.BuildPlan();
        _parentsPlan = parentsPlan;
        _alignedPlan = alignedPlan;
        _alignedChildrenPlan = alignedChildrenPlan;

        var visibleIdentity = ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentIdentity(
            "nk-visible",
            VisibleUri
        );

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
                new StoredScopeState(
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.AlignedAddress(visibleIdentity),
                    ProfileVisibilityKind.VisiblePresent,
                    ImmutableArray<string>.Empty
                ),
                new StoredScopeState(
                    new ScopeInstanceAddress(
                        ReferenceAndDescriptorKeyedParentsWithAlignedChildren.DetailScope,
                        [
                            new AncestorCollectionInstance(
                                ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentsScope,
                                visibleIdentity
                            ),
                        ]
                    ),
                    ProfileVisibilityKind.VisibleAbsent,
                    ImmutableArray<string>.Empty
                ),
            ],
            [
                ReferenceAndDescriptorKeyedParentsWithAlignedChildren.StoredParentRow(visibleIdentity),
                ReferenceAndDescriptorKeyedParentsWithAlignedChildren.StoredAlignedChildRow(
                    visibleIdentity,
                    "child-of-visible"
                ),
            ]
        );

        List<object?[]> parentRows =
        [
            [VisibleItemId, DocumentId, 1, 901L, "nk-visible", 11],
        ];
        List<object?[]> alignedRows =
        [
            [VisibleItemId, "Red", null],
        ];
        List<object?[]> alignedChildRows =
        [
            [VisibleChildItemId, VisibleItemId, 1, "child-of-visible"],
        ];
        if (withHiddenSibling)
        {
            parentRows.Add([HiddenItemId, DocumentId, 2, 902L, "nk-hidden", 22]);
            alignedRows.Add([HiddenItemId, "Green", null]);
            alignedChildRows.Add([HiddenChildItemId, HiddenItemId, 1, "child-of-hidden"]);
        }

        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("cccccccc-1752-2222-3333-dddddddddddd"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(parentsPlan.TableModel, parentRows),
                new HydratedTableRows(alignedPlan.TableModel, alignedRows),
                new HydratedTableRows(alignedChildrenPlan.TableModel, alignedChildRows),
            ],
            []
        );

        _outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: new FlattenedWriteSet(
                        new RootWriteRowBuffer(rootPlan, [new FlattenedWriteValue.Literal(DocumentId)])
                    ),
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
    public void It_deletes_the_omitted_item_and_keeps_its_hidden_sibling()
    {
        // The persister deletes the current rows absent from the merged rows.
        var parentsTable = TableState(_parentsPlan);
        Keys(parentsTable.CurrentRows).Should().Contain(VisibleItemId);
        Keys(parentsTable.MergedRows).Should().Equal(HiddenKeys(HiddenItemId));
    }

    // Deleting V's row cascades to its extension row and the rows nested in it, through the
    // ON DELETE CASCADE foreign keys of extension and child collection tables, so the merge
    // must not write them back. H's rows are written back unchanged.
    [Test]
    public void It_writes_back_only_the_hidden_siblings_extension_row() =>
        MergedKeys(_alignedPlan).Should().Equal(HiddenKeys(HiddenItemId));

    [Test]
    public void It_writes_back_only_the_row_nested_in_the_hidden_siblings_extension() =>
        MergedKeys(_alignedChildrenPlan).Should().Equal(HiddenKeys(HiddenChildItemId));

    private object?[] HiddenKeys(long hiddenKey) => withHiddenSibling ? [hiddenKey] : [];

    private RelationalWriteMergedTableState TableState(TableWritePlan tablePlan) =>
        _outcome.MergeResult!.TablesInDependencyOrder.Single(table =>
            table.TableWritePlan.TableModel.Table == tablePlan.TableModel.Table
        );

    private object?[] MergedKeys(TableWritePlan tablePlan) =>
        [
            .. _outcome
                .MergeResult!.TablesInDependencyOrder.Where(table =>
                    table.TableWritePlan.TableModel.Table == tablePlan.TableModel.Table
                )
                .SelectMany(table => Keys(table.MergedRows)),
        ];

    private static object?[] Keys(ImmutableArray<RelationalWriteMergedTableRow> rows) =>
        [.. rows.Select(row => ((FlattenedWriteValue.Literal)row.Values[0]).Value)];
}

/// <summary>
/// DMS-1752: ancestor canonicalization for an ancestor keyed by a document reference and a
/// descriptor whose URI the request did not resolve, as for the omitted item of
/// <see cref="Given_an_omitted_item_keyed_by_a_document_reference_and_a_descriptor_with_a_row_nested_in_its_aligned_extension"/>.
/// The reference resolves first, so the descriptor falls back to matching current rows on the
/// resolved document id. Siblings that reference the same document match on it alike, so the
/// descriptor then pairs by stored position, which locates the ancestor by Core's raw identity,
/// and only when the partition's visible stored and current row counts agree.
/// </summary>
[TestFixture]
public class Given_CanonicalizeAddressAncestors_for_an_ancestor_keyed_by_a_document_reference_and_a_descriptor
{
    private const string UriA = "uri://ed-fi.org/ParentTypeDescriptor#A";
    private const string UriB = "uri://ed-fi.org/ParentTypeDescriptor#B";

    private static readonly ScopeInstanceAddress _rootAddress = new("$", []);

    [Test]
    public void It_resolves_the_reference_and_then_the_descriptor_beside_a_hidden_sibling() =>
        Canonicalize(
                ancestor: ("nk-visible", UriA),
                visibleStoredParents: [("nk-visible", UriA)],
                currentParents:
                [
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                        100L,
                        901L,
                        "nk-visible",
                        11
                    ),
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                        200L,
                        902L,
                        "nk-hidden",
                        22
                    ),
                ]
            )
            .Should()
            .Equal("901", "11");

    [Test]
    public void It_pairs_the_first_of_siblings_sharing_a_reference_with_its_own_descriptor_id() =>
        CanonicalizeSharedReferenceSibling(UriA).Should().Equal("901", "11");

    [Test]
    public void It_pairs_the_second_of_siblings_sharing_a_reference_with_its_own_descriptor_id() =>
        CanonicalizeSharedReferenceSibling(UriB).Should().Equal("901", "12");

    [Test]
    public void It_fails_closed_for_siblings_sharing_a_reference_beside_a_hidden_sibling()
    {
        var act = () =>
            Canonicalize(
                ancestor: ("nk-shared", UriA),
                visibleStoredParents: [("nk-shared", UriA), ("nk-shared", UriB)],
                currentParents:
                [
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                        100L,
                        901L,
                        "nk-shared",
                        11
                    ),
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                        200L,
                        901L,
                        "nk-shared",
                        12
                    ),
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                        300L,
                        901L,
                        "nk-shared",
                        13
                    ),
                ]
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Cannot canonicalize descriptor-URI ancestor identity*");
    }

    private static string?[] CanonicalizeSharedReferenceSibling(string descriptorUri) =>
        Canonicalize(
            ancestor: ("nk-shared", descriptorUri),
            visibleStoredParents: [("nk-shared", UriA), ("nk-shared", UriB)],
            currentParents:
            [
                ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                    100L,
                    901L,
                    "nk-shared",
                    11
                ),
                ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentRowSnapshot(
                    200L,
                    901L,
                    "nk-shared",
                    12
                ),
            ]
        );

    /// <summary>
    /// Canonicalizes the parent address of a row nested in <paramref name="ancestor"/>'s
    /// collection-aligned extension and returns the JSON of the ancestor's canonical identity
    /// values.
    /// </summary>
    private static string?[] Canonicalize(
        (string NaturalKey, string DescriptorUri) ancestor,
        (string NaturalKey, string DescriptorUri)[] visibleStoredParents,
        ImmutableArray<CurrentCollectionRowSnapshot> currentParents
    )
    {
        var (plan, _, _, _, _) = ReferenceAndDescriptorKeyedParentsWithAlignedChildren.BuildPlan();
        var ancestorIdentity = ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentIdentity(
            ancestor.NaturalKey,
            ancestor.DescriptorUri
        );
        const string ParentsScope = ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentsScope;

        var canonical = RelationalWriteProfileMergeSynthesizer.CanonicalizeAddressAncestors(
            ReferenceAndDescriptorKeyedParentsWithAlignedChildren.AlignedAddress(ancestorIdentity),
            plan.TablePlansInDependencyOrder.ToDictionary(
                tablePlan => tablePlan.TableModel.JsonScope.Canonical,
                StringComparer.Ordinal
            ),
            new Dictionary<string, ImmutableArray<CurrentCollectionRowSnapshot>>
            {
                [ParentsScope] = currentParents,
            },
            AncestorDocumentReferencePartsFixtures.PartitionMap((ParentsScope, _rootAddress, currentParents)),
            new VisibleStoredRowPositions([
                .. visibleStoredParents.Select(parent =>
                    ReferenceAndDescriptorKeyedParentsWithAlignedChildren.StoredParentRow(
                        ReferenceAndDescriptorKeyedParentsWithAlignedChildren.ParentIdentity(
                            parent.NaturalKey,
                            parent.DescriptorUri
                        )
                    )
                ),
            ]),
            FlatteningResolvedReferenceLookupSet.Create(plan, ResolvedReferenceSets.Create()),
            plan
        );

        return
        [
            .. canonical
                .AncestorCollectionInstances.Single()
                .SemanticIdentityInOrder.Select(part => part.Value?.ToJsonString()),
        ];
    }
}
