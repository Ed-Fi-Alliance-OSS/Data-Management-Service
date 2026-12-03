// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Tests.Unit.Profile.ProfileTestDoubles;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// A profiled update keeps the data a profile hides under a visible extension, whether the
/// request sends the extension empty or omits it. The extension row is deleted only when
/// nothing hidden is stored under it. When the request supplies the extension but omits an
/// object stored in its row, the object keeps the members its schema requires only when hidden
/// data keeps it.
/// </summary>
public abstract class ProfileSeparateScopeHiddenDataRetentionTests
{
    private const long DocumentId = 345L;
    private const string ExtensionScope = "$._ext.sample";

    private protected RelationalWriteMergeResult Result { get; private set; } = null!;

    private protected static object?[] RowValues(RelationalWriteMergedTableRow row) =>
        [.. row.Values.Select(value => ((FlattenedWriteValue.Literal)value).Value)];

    private protected RelationalWriteMergedTableState TableState(TableWritePlan tablePlan) =>
        Result.TablesInDependencyOrder.Single(state =>
            state.TableWritePlan.TableModel.Table.Equals(tablePlan.TableModel.Table)
        );

    private protected void Synthesize(
        ResourceWritePlan plan,
        JsonObject body,
        FlattenedWriteSet flattened,
        RelationalWriteCurrentState currentState,
        ProfileAppliedWriteRequest request,
        ProfileAppliedWriteContext context,
        string[]? requiredExtensionMemberPaths = null,
        string requiredPathsTableScope = ExtensionScope
    ) =>
        Result = UnwrapMergeResult(
            BuildProfileSynthesizer()
                .Synthesize(
                    new RelationalWriteProfileMergeRequest(
                        writePlan: plan,
                        flattenedWriteSet: flattened,
                        writableRequestBody: body,
                        currentState: currentState,
                        profileRequest: request,
                        profileAppliedContext: context,
                        resolvedReferences: EmptyResolvedReferenceSet()
                    )
                    {
                        RequiredMemberPathsByTableScope = new Dictionary<string, IReadOnlySet<string>>
                        {
                            [requiredPathsTableScope] = new HashSet<string>(
                                requiredExtensionMemberPaths ?? []
                            ),
                        },
                    }
                )
        );

    private protected static FlattenedWriteSet FlattenedWithoutExtension(ResourceWritePlan plan)
    {
        var rootPlan = plan.TablePlansInDependencyOrder[0];
        return new FlattenedWriteSet(
            new RootWriteRowBuffer(rootPlan, [new FlattenedWriteValue.Literal("Ada")], rootExtensionRows: [])
        );
    }

    /// <summary>
    /// The extension table holds only its DocumentId key, as Sample's StudentSectionAssociation
    /// extension does, and its only member is a collection in its own table. Two collection
    /// rows are stored.
    /// </summary>
    public abstract class Given_A_Key_Only_Extension_With_A_Stored_Collection
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private protected TableWritePlan ExtensionPlan { get; private set; } = null!;
        private protected TableWritePlan ChildPlan { get; private set; } = null!;

        protected void Run(bool requestSendsEmptyExtension, params string[] visibleIdentities)
        {
            var (plan, extensionPlan, childPlan) = RootExtensionChildCollectionTopologyBuilders.BuildPlan(
                extensionHoldsOnlyItsKey: true
            );
            ExtensionPlan = extensionPlan;
            ChildPlan = childPlan;

            var body = new JsonObject { ["firstName"] = "Ada" };
            FlattenedWriteSet flattened;
            RequestScopeState extensionRequestScope;
            if (requestSendsEmptyExtension)
            {
                // The writable request shaper removed the excluded collection and left an empty
                // extension object.
                body["_ext"] = new JsonObject { ["sample"] = new JsonObject() };
                flattened = RootExtensionChildCollectionTopologyBuilders.BuildFlattenedWriteSet(
                    plan,
                    extensionPlan,
                    rootLiteralsByBindingIndex: ["Ada"],
                    extensionLiteralsByBindingIndex: [DocumentId],
                    childCandidates: []
                );
                extensionRequestScope = RequestVisiblePresentScope(ExtensionScope);
            }
            else
            {
                flattened = FlattenedWithoutExtension(plan);
                extensionRequestScope = RequestVisibleAbsentScope(ExtensionScope, creatable: false);
            }

            var request = CreateRequest(body, true, RequestVisiblePresentScope("$"), extensionRequestScope);
            ImmutableArray<VisibleStoredCollectionRow> visibleStoredRows =
            [
                .. visibleIdentities.Select(StoredRow),
            ];
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [StoredVisiblePresentScope("$"), StoredVisiblePresentScope(ExtensionScope)],
                visibleStoredRows
            );
            var currentState = RootExtensionChildCollectionTopologyBuilders.BuildCurrentState(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId],
                childRows:
                [
                    [901L, DocumentId, 0, "C1"],
                    [902L, DocumentId, 1, "C2"],
                ]
            );

            Synthesize(plan, body, flattened, currentState, request, context);
        }

        private static VisibleStoredCollectionRow StoredRow(string identity) =>
            new(
                new CollectionRowAddress(
                    RootExtensionChildCollectionTopologyBuilders.ChildScope,
                    new ScopeInstanceAddress(ExtensionScope, []),
                    RootExtensionChildCollectionTopologyBuilders.Identity(identity)
                ),
                ImmutableArray<string>.Empty
            );

        protected void AssertTheExtensionRowIsKept()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().ContainSingle("deleting the row would delete the hidden rows");
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId);
        }

        protected void AssertEveryCollectionRowIsKept()
        {
            var child = TableState(ChildPlan);
            child.CurrentRows.Should().HaveCount(2);
            child.MergedRows.Select(RowValues).Should().BeEquivalentTo(child.CurrentRows.Select(RowValues));
        }
    }

    [TestFixture]
    public class Given_A_Key_Only_Extension_Whose_Collection_Is_Hidden_And_A_Request_With_The_Extension_Empty
        : Given_A_Key_Only_Extension_With_A_Stored_Collection
    {
        [SetUp]
        public void Setup() => Run(requestSendsEmptyExtension: true);

        [Test]
        public void It_keeps_the_extension_row() => AssertTheExtensionRowIsKept();

        [Test]
        public void It_keeps_every_collection_row() => AssertEveryCollectionRowIsKept();
    }

    [TestFixture]
    public class Given_A_Key_Only_Extension_Whose_Collection_Is_Hidden_And_A_Request_Without_The_Extension
        : Given_A_Key_Only_Extension_With_A_Stored_Collection
    {
        [SetUp]
        public void Setup() => Run(requestSendsEmptyExtension: false);

        [Test]
        public void It_keeps_the_extension_row() => AssertTheExtensionRowIsKept();

        [Test]
        public void It_keeps_every_collection_row() => AssertEveryCollectionRowIsKept();
    }

    [TestFixture]
    public class Given_A_Key_Only_Extension_Whose_Collection_Is_Visible_And_A_Request_Without_The_Extension
        : Given_A_Key_Only_Extension_With_A_Stored_Collection
    {
        [SetUp]
        public void Setup() => Run(requestSendsEmptyExtension: false, "C1", "C2");

        [Test]
        public void It_deletes_the_extension_row()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().BeEmpty("nothing hidden is stored under the extension");
        }
    }

    /// <summary>
    /// The profile shows C1 and leaves out C2, as an item filter does. The request omits the
    /// extension, so the kept extension merges its collection as an empty one.
    /// </summary>
    [TestFixture]
    public class Given_A_Key_Only_Extension_With_One_Visible_And_One_Hidden_Collection_Row_And_A_Request_Without_The_Extension
        : Given_A_Key_Only_Extension_With_A_Stored_Collection
    {
        [SetUp]
        public void Setup() => Run(requestSendsEmptyExtension: false, "C1");

        [Test]
        public void It_keeps_the_extension_row() => AssertTheExtensionRowIsKept();

        [Test]
        public void It_deletes_the_visible_collection_row_and_keeps_the_hidden_one()
        {
            var child = TableState(ChildPlan);
            child.CurrentRows.Select(row => RowValues(row)[3]).Should().BeEquivalentTo(["C1", "C2"]);
            child.MergedRows.Select(row => RowValues(row)[3]).Should().Equal("C2");
        }
    }

    /// <summary>
    /// The extension holds a visible favoriteColor and a detail object the profile hides, as the
    /// tpdm extension holds an excluded postSecondaryInstitutionReference. Both live on the
    /// extension table. The request omits the extension.
    /// </summary>
    public abstract class Given_An_Extension_With_A_Hidden_Object_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private const string DetailScope = "$._ext.sample.detail";

        private protected TableWritePlan ExtensionPlan { get; private set; } = null!;

        protected void Run(string? storedDetailField)
        {
            var plan = BuildRootPlusRootExtensionPlanWithInlinedDescendantScope();
            ExtensionPlan = plan.TablePlansInDependencyOrder[1];

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false),
                RequestHiddenScope(DetailScope)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope),
                new StoredScopeState(
                    new ScopeInstanceAddress(DetailScope, []),
                    ProfileVisibilityKind.Hidden,
                    ["someField"]
                )
            );
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Blue", storedDetailField]
            );

            Synthesize(plan, body, FlattenedWithoutExtension(plan), currentState, request, context);
        }
    }

    [TestFixture]
    public class Given_A_Stored_Value_In_The_Hidden_Object
        : Given_An_Extension_With_A_Hidden_Object_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run(storedDetailField: "Kept");

        [Test]
        public void It_keeps_the_extension_row_with_the_visible_member_cleared_and_the_hidden_one_kept()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, null, "Kept");
        }
    }

    [TestFixture]
    public class Given_No_Stored_Value_In_The_Hidden_Object
        : Given_An_Extension_With_A_Hidden_Object_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run(storedDetailField: null);

        [Test]
        public void It_deletes_the_extension_row()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().BeEmpty("nothing hidden is stored on the row");
        }
    }

    /// <summary>
    /// The extension's own rule hides hiddenScalar and shows visibleScalar. The request omits
    /// the extension.
    /// </summary>
    [TestFixture]
    public class Given_An_Extension_With_A_Hidden_Member_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;

        [SetUp]
        public void Setup()
        {
            var plan = BuildRootPlusRootExtensionPlan(
                ExtensionScope,
                "sample",
                new RootExtensionBindingSpec(
                    "VisibleScalar",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.visibleScalar"
                ),
                new RootExtensionBindingSpec(
                    "HiddenScalar",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.hiddenScalar"
                )
            );
            _extensionPlan = plan.TablePlansInDependencyOrder[1];

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "hiddenScalar")
            );
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Visible", "Hidden"]
            );

            Synthesize(plan, body, FlattenedWithoutExtension(plan), currentState, request, context);
        }

        [Test]
        public void It_keeps_the_extension_row_with_the_visible_member_cleared_and_the_hidden_one_kept()
        {
            var extension = TableState(_extensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, null, "Hidden");
        }
    }

    /// <summary>
    /// Two collection items, A and B, each have a stored aligned extension row with two child
    /// rows. Every child row under A is visible; under B the profile leaves out B2.
    /// </summary>
    [TestFixture]
    public class Given_Two_Aligned_Extension_Rows_Where_Only_One_Holds_A_Hidden_Child_Row
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private const long ParentAItemId = 100L;
        private const long ParentBItemId = 200L;

        private ProfileCollectionWalker _walker = null!;
        private TableWritePlan _alignedPlan = null!;

        [SetUp]
        public void Setup()
        {
            var (plan, parentsPlan, alignedPlan, alignedChildrenPlan) =
                AlignedExtensionScopeWithChildrenTopologyBuilders.BuildPlan();
            _alignedPlan = alignedPlan;
            var rootPlan = plan.TablePlansInDependencyOrder[0];

            var body = new JsonObject
            {
                ["parents"] = new JsonArray(
                    new JsonObject { ["identityField0"] = "A" },
                    new JsonObject { ["identityField0"] = "B" }
                ),
            };
            var request = AlignedExtensionScopeTopologyBuilders.BuildRequest(
                body,
                [
                    NestedTopologyBuilders.BuildParentRequestItem("A", arrayIndex: 0),
                    NestedTopologyBuilders.BuildParentRequestItem("B", arrayIndex: 1),
                ],
                [
                    AlignedExtensionScopeTopologyBuilders.BuildRequestScopeState(
                        "A",
                        ProfileVisibilityKind.VisibleAbsent,
                        creatable: false
                    ),
                    AlignedExtensionScopeTopologyBuilders.BuildRequestScopeState(
                        "B",
                        ProfileVisibilityKind.VisibleAbsent,
                        creatable: false
                    ),
                ]
            );
            var context = AlignedExtensionScopeTopologyBuilders.BuildContext(
                request,
                [
                    NestedTopologyBuilders.BuildParentStoredRow("A"),
                    NestedTopologyBuilders.BuildParentStoredRow("B"),
                    AlignedExtensionScopeWithChildrenTopologyBuilders.BuildAlignedChildStoredRow("A", "A1"),
                    AlignedExtensionScopeWithChildrenTopologyBuilders.BuildAlignedChildStoredRow("A", "A2"),
                    AlignedExtensionScopeWithChildrenTopologyBuilders.BuildAlignedChildStoredRow("B", "B1"),
                ],
                [
                    AlignedExtensionScopeTopologyBuilders.BuildStoredScopeState(
                        "A",
                        ProfileVisibilityKind.VisiblePresent
                    ),
                    AlignedExtensionScopeTopologyBuilders.BuildStoredScopeState(
                        "B",
                        ProfileVisibilityKind.VisiblePresent
                    ),
                ]
            );
            var currentState = AlignedExtensionScopeWithChildrenTopologyBuilders.BuildCurrentState(
                rootPlan,
                parentsPlan,
                alignedPlan,
                alignedChildrenPlan,
                DocumentId,
                parentRows:
                [
                    [ParentAItemId, DocumentId, 1, "A"],
                    [ParentBItemId, DocumentId, 2, "B"],
                ],
                alignedRows:
                [
                    [ParentAItemId, "Red"],
                    [ParentBItemId, "Yellow"],
                ],
                alignedChildRows:
                [
                    [1001L, ParentAItemId, 1, "A1"],
                    [1002L, ParentAItemId, 2, "A2"],
                    [2001L, ParentBItemId, 1, "B1"],
                    [2002L, ParentBItemId, 2, "B2"],
                ]
            );
            var mergeRequest = new RelationalWriteProfileMergeRequest(
                writePlan: plan,
                flattenedWriteSet: NestedTopologyBuilders.BuildFlattenedWriteSet(
                    rootPlan,
                    [
                        NestedTopologyBuilders.BuildParentCandidate(parentsPlan, "A", 0),
                        NestedTopologyBuilders.BuildParentCandidate(parentsPlan, "B", 1),
                    ]
                ),
                writableRequestBody: body,
                currentState: currentState,
                profileRequest: request,
                profileAppliedContext: context,
                resolvedReferences: EmptyResolvedReferenceSet()
            );

            _walker = new ProfileCollectionWalker(
                mergeRequest,
                EmptyResolvedReferenceLookups(plan),
                plan.TablePlansInDependencyOrder.ToDictionary(
                    tablePlan => tablePlan.TableModel.Table,
                    tablePlan => new ProfileTableStateBuilder(tablePlan)
                )
            );
        }

        private IReadOnlySet<string> ScopesWithHiddenRows(
            string parentIdentity,
            long parentItemId,
            string favoriteColor
        )
        {
            FlattenedWriteValue[] values =
            [
                new FlattenedWriteValue.Literal(parentItemId),
                new FlattenedWriteValue.Literal(favoriteColor),
            ];
            return _walker.FindChildCollectionScopesWithHiddenRows(
                _alignedPlan,
                AlignedExtensionScopeTopologyBuilders.AlignedScopeAddress(parentIdentity),
                new CurrentSeparateScopeRowProjection(
                    new RelationalWriteMergedTableRow(values, values),
                    new Dictionary<DbColumnName, object?>()
                )
            );
        }

        [Test]
        public void It_finds_no_hidden_child_row_under_the_item_whose_child_rows_are_all_visible() =>
            ScopesWithHiddenRows("A", ParentAItemId, "Red").Should().BeEmpty();

        [Test]
        public void It_finds_the_hidden_child_row_under_the_item_that_holds_it() =>
            ScopesWithHiddenRows("B", ParentBItemId, "Yellow")
                .Should()
                .Equal(AlignedExtensionScopeWithChildrenTopologyBuilders.AlignedChildrenScope);
    }

    /// <summary>
    /// Runs the whole profiled merge over two collection items whose aligned extension the
    /// request omits. Under A every child row is visible; under B the profile leaves out B2.
    /// </summary>
    [TestFixture(false)]
    [TestFixture(true)]
    public class Given_Two_Aligned_Extensions_Omitted_From_The_Request_Where_Only_One_Holds_A_Hidden_Child_Row(
        bool schemaRequiresFavoriteColor
    ) : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private const long ParentAItemId = 100L;
        private const long ParentBItemId = 200L;

        private TableWritePlan _alignedPlan = null!;
        private TableWritePlan _alignedChildrenPlan = null!;

        [SetUp]
        public void Setup()
        {
            var (plan, parentsPlan, alignedPlan, alignedChildrenPlan) =
                AlignedExtensionScopeWithChildrenTopologyBuilders.BuildPlan();
            _alignedPlan = alignedPlan;
            _alignedChildrenPlan = alignedChildrenPlan;
            var rootPlan = plan.TablePlansInDependencyOrder[0];

            var body = new JsonObject
            {
                ["parents"] = new JsonArray(
                    new JsonObject { ["identityField0"] = "A" },
                    new JsonObject { ["identityField0"] = "B" }
                ),
            };
            var request = AlignedExtensionScopeTopologyBuilders.BuildRequest(
                body,
                [
                    NestedTopologyBuilders.BuildParentRequestItem("A", arrayIndex: 0),
                    NestedTopologyBuilders.BuildParentRequestItem("B", arrayIndex: 1),
                ],
                [
                    AlignedExtensionScopeTopologyBuilders.BuildRequestScopeState(
                        "A",
                        ProfileVisibilityKind.VisibleAbsent,
                        creatable: false
                    ),
                    AlignedExtensionScopeTopologyBuilders.BuildRequestScopeState(
                        "B",
                        ProfileVisibilityKind.VisibleAbsent,
                        creatable: false
                    ),
                ]
            );
            var context = AlignedExtensionScopeTopologyBuilders.BuildContext(
                request,
                [
                    NestedTopologyBuilders.BuildParentStoredRow("A"),
                    NestedTopologyBuilders.BuildParentStoredRow("B"),
                    AlignedExtensionScopeWithChildrenTopologyBuilders.BuildAlignedChildStoredRow("A", "A1"),
                    AlignedExtensionScopeWithChildrenTopologyBuilders.BuildAlignedChildStoredRow("A", "A2"),
                    AlignedExtensionScopeWithChildrenTopologyBuilders.BuildAlignedChildStoredRow("B", "B1"),
                ],
                [
                    AlignedExtensionScopeTopologyBuilders.BuildStoredScopeState(
                        "A",
                        ProfileVisibilityKind.VisiblePresent
                    ),
                    AlignedExtensionScopeTopologyBuilders.BuildStoredScopeState(
                        "B",
                        ProfileVisibilityKind.VisiblePresent
                    ),
                ]
            );
            var currentState = AlignedExtensionScopeWithChildrenTopologyBuilders.BuildCurrentState(
                rootPlan,
                parentsPlan,
                alignedPlan,
                alignedChildrenPlan,
                DocumentId,
                parentRows:
                [
                    [ParentAItemId, DocumentId, 0, "A"],
                    [ParentBItemId, DocumentId, 1, "B"],
                ],
                alignedRows:
                [
                    [ParentAItemId, "Red"],
                    [ParentBItemId, "Yellow"],
                ],
                alignedChildRows:
                [
                    [1001L, ParentAItemId, 0, "A1"],
                    [1002L, ParentAItemId, 1, "A2"],
                    [2001L, ParentBItemId, 0, "B1"],
                    [2002L, ParentBItemId, 1, "B2"],
                ]
            );
            var flattened = NestedTopologyBuilders.BuildFlattenedWriteSet(
                rootPlan,
                [
                    NestedTopologyBuilders.BuildParentCandidate(parentsPlan, "A", 0),
                    NestedTopologyBuilders.BuildParentCandidate(parentsPlan, "B", 1),
                ]
            );

            Synthesize(
                plan,
                body,
                flattened,
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: schemaRequiresFavoriteColor ? ["favoriteColor"] : [],
                requiredPathsTableScope: AlignedExtensionScopeTopologyBuilders.AlignedScope
            );
        }

        [Test]
        public void It_deletes_the_aligned_row_without_hidden_data_and_clears_the_other()
        {
            // A required favoriteColor keeps its stored value only on the kept row, and never
            // keeps the row under A on its own.
            var aligned = TableState(_alignedPlan);
            aligned.CurrentRows.Should().HaveCount(2);
            aligned
                .MergedRows.Select(RowValues)
                .Should()
                .BeEquivalentTo(
                    new object?[][] { [ParentBItemId, schemaRequiresFavoriteColor ? "Yellow" : null] }
                );
        }

        [Test]
        public void It_keeps_only_the_hidden_child_row_under_the_kept_aligned_row()
        {
            var children = TableState(_alignedChildrenPlan);
            children.MergedRows.Select(row => RowValues(row)[3]).Should().Equal("B2");
        }
    }

    /// <summary>
    /// The extension unifies a hidden memberB and a visible memberA into one canonical column.
    /// As in production plans, the members are alias columns without bindings, so their values
    /// live only in the canonical and presence columns. The request omits the extension.
    /// </summary>
    public abstract class Given_An_Extension_With_Key_Unified_Members_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private protected TableWritePlan ExtensionPlan { get; private set; } = null!;
        protected int CanonicalIndex { get; private set; }
        protected int HiddenPresenceIndex { get; private set; }

        /// <param name="extensionRowValues">
        /// Stored values in column order: DocumentId, canonical, memberB alias, memberB presence,
        /// memberA alias.
        /// </param>
        protected void Run(object?[] extensionRowValues)
        {
            var (keyUnifiedPlan, canonicalIndex, presenceIndices) =
                BuildRootPlusRootExtensionPlanWithKeyUnification([
                    new KeyUnificationMemberSpec(
                        "$.memberB",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: true
                    ),
                    new KeyUnificationMemberSpec(
                        "$.memberA",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: false
                    ),
                ]);
            CanonicalIndex = canonicalIndex;
            HiddenPresenceIndex = presenceIndices["$.memberB"];

            // Bindings: DocumentId, canonical, memberB presence, memberB value, memberA value.
            // Dropping the two member value bindings leaves the indices of the other three
            // unchanged, because memberA, listed last, has no synthetic presence binding.
            var doubleExtensionPlan = keyUnifiedPlan.TablePlansInDependencyOrder[1];
            ExtensionPlan = doubleExtensionPlan with
            {
                ColumnBindings =
                [
                    .. doubleExtensionPlan.ColumnBindings.Where(binding =>
                        binding.Source is not WriteValueSource.Scalar
                    ),
                ],
            };
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], ExtensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "memberB")
            );
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: extensionRowValues
            );

            Synthesize(plan, body, FlattenedWithoutExtension(plan), currentState, request, context);
        }
    }

    [TestFixture]
    public class Given_The_Hidden_Key_Unified_Member_Is_Stored
        : Given_An_Extension_With_Key_Unified_Members_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run([DocumentId, 7, 7, true, null]);

        [Test]
        public void It_keeps_the_extension_row_with_the_hidden_member_value()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().ContainSingle("the canonical column still holds memberB");
            var merged = RowValues(extension.MergedRows[0]);
            merged[CanonicalIndex].Should().Be(7);
            merged[HiddenPresenceIndex].Should().Be(true);
        }
    }

    [TestFixture]
    public class Given_Only_The_Visible_Key_Unified_Member_Is_Stored
        : Given_An_Extension_With_Key_Unified_Members_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run([DocumentId, 7, 7, null, 7]);

        [Test]
        public void It_deletes_the_extension_row()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().BeEmpty("the canonical column holds only the visible memberA");
        }
    }

    /// <summary>
    /// The extension holds a visible favoriteColor and a detail object whose only member is an
    /// items collection in its own table. Two items are stored, and the request omits the
    /// extension. Core keys the items by the detail object's address.
    /// </summary>
    public abstract class Given_An_Extension_With_An_Object_That_Holds_Only_A_Collection_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private const string DetailScope = "$._ext.sample.detail";
        private const string ItemsScope = "$._ext.sample.detail.items[*]";

        private protected TableWritePlan ExtensionPlan { get; private set; } = null!;
        private protected TableWritePlan ItemsPlan { get; private set; } = null!;

        protected void Run(bool detailIsHidden)
        {
            var (plan, extensionPlan, itemsPlan) = RootExtensionChildCollectionTopologyBuilders.BuildPlan(
                childScope: ItemsScope
            );
            ExtensionPlan = extensionPlan;
            ItemsPlan = itemsPlan;

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false),
                detailIsHidden
                    ? RequestHiddenScope(DetailScope)
                    : RequestVisibleAbsentScope(DetailScope, creatable: false)
            );
            ImmutableArray<VisibleStoredCollectionRow> visibleStoredItems = detailIsHidden
                ? []
                : [StoredItem("I1"), StoredItem("I2")];
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [
                    StoredVisiblePresentScope("$"),
                    StoredVisiblePresentScope(ExtensionScope),
                    detailIsHidden ? StoredHiddenScope(DetailScope) : StoredVisiblePresentScope(DetailScope),
                ],
                visibleStoredItems
            );
            var currentState = RootExtensionChildCollectionTopologyBuilders.BuildCurrentState(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Blue"],
                childRows:
                [
                    [901L, DocumentId, 0, "I1"],
                    [902L, DocumentId, 1, "I2"],
                ]
            );

            Synthesize(plan, body, FlattenedWithoutExtension(plan), currentState, request, context);
        }

        private static VisibleStoredCollectionRow StoredItem(string identity) =>
            new(
                new CollectionRowAddress(
                    ItemsScope,
                    new ScopeInstanceAddress(DetailScope, []),
                    RootExtensionChildCollectionTopologyBuilders.Identity(identity)
                ),
                ImmutableArray<string>.Empty
            );
    }

    [TestFixture]
    public class Given_The_Profile_Hides_The_Object
        : Given_An_Extension_With_An_Object_That_Holds_Only_A_Collection_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run(detailIsHidden: true);

        [Test]
        public void It_keeps_the_extension_row_with_the_visible_member_cleared()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, null);
        }

        [Test]
        public void It_keeps_every_item()
        {
            var items = TableState(ItemsPlan);
            items.CurrentRows.Should().HaveCount(2);
            items.MergedRows.Select(RowValues).Should().BeEquivalentTo(items.CurrentRows.Select(RowValues));
        }
    }

    [TestFixture]
    public class Given_The_Profile_Shows_The_Object
        : Given_An_Extension_With_An_Object_That_Holds_Only_A_Collection_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run(detailIsHidden: false);

        [Test]
        public void It_deletes_the_extension_row()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().BeEmpty("every stored item is visible");
        }
    }

    /// <summary>
    /// The extension holds a visible requiredScalar, which the schema requires, a visible
    /// optionalScalar, and a hiddenScalar the profile hides. The request omits the extension.
    /// </summary>
    public abstract class Given_An_Extension_With_A_Required_Visible_Member_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private protected TableWritePlan ExtensionPlan { get; private set; } = null!;

        protected void Run(string? storedHiddenScalar)
        {
            // Scope-relative binding paths, as the write-plan compiler emits them.
            var plan = BuildRootPlusRootExtensionPlanWithScopeRelativeBindingPaths(
                ExtensionScope,
                "sample",
                new RootExtensionBindingSpec(
                    "RequiredScalar",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.requiredScalar"
                ),
                new RootExtensionBindingSpec(
                    "OptionalScalar",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.optionalScalar"
                ),
                new RootExtensionBindingSpec(
                    "HiddenScalar",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.hiddenScalar"
                )
            );
            ExtensionPlan = plan.TablePlansInDependencyOrder[1];

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "hiddenScalar")
            );
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Required", "Optional", storedHiddenScalar]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["requiredScalar"]
            );
        }
    }

    [TestFixture]
    public class Given_The_Hidden_Member_Is_Stored_Beside_The_Required_One
        : Given_An_Extension_With_A_Required_Visible_Member_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run(storedHiddenScalar: "Hidden");

        [Test]
        public void It_keeps_the_required_member_clears_the_optional_one_and_keeps_the_hidden_one()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, "Required", null, "Hidden");
        }
    }

    [TestFixture]
    public class Given_Only_The_Required_Member_Is_Stored
        : Given_An_Extension_With_A_Required_Visible_Member_And_A_Request_Without_The_Extension
    {
        [SetUp]
        public void Setup() => Run(storedHiddenScalar: null);

        [Test]
        public void It_deletes_the_extension_row()
        {
            var extension = TableState(ExtensionPlan);
            extension.CurrentRows.Should().ContainSingle();
            extension.MergedRows.Should().BeEmpty("a stored required value alone does not keep the row");
        }
    }

    /// <summary>
    /// The extension holds favoriteColor, which the profile hides, and a children collection the
    /// schema requires. Both stored children are visible. The request omits the extension.
    /// </summary>
    [TestFixture]
    public class Given_An_Extension_With_A_Required_Visible_Collection_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private TableWritePlan _childPlan = null!;

        [SetUp]
        public void Setup()
        {
            var (plan, extensionPlan, childPlan) = RootExtensionChildCollectionTopologyBuilders.BuildPlan();
            _extensionPlan = extensionPlan;
            _childPlan = childPlan;

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [StoredVisiblePresentScope("$"), StoredVisiblePresentScope(ExtensionScope, "favoriteColor")],
                [StoredChild("C1"), StoredChild("C2")]
            );
            var currentState = RootExtensionChildCollectionTopologyBuilders.BuildCurrentState(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Blue"],
                childRows:
                [
                    [901L, DocumentId, 0, "C1"],
                    [902L, DocumentId, 1, "C2"],
                ]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["children"]
            );
        }

        private static VisibleStoredCollectionRow StoredChild(string identity) =>
            new(
                new CollectionRowAddress(
                    RootExtensionChildCollectionTopologyBuilders.ChildScope,
                    new ScopeInstanceAddress(ExtensionScope, []),
                    RootExtensionChildCollectionTopologyBuilders.Identity(identity)
                ),
                ImmutableArray<string>.Empty
            );

        [Test]
        public void It_keeps_the_extension_row_with_its_hidden_member()
        {
            var extension = TableState(_extensionPlan);
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, "Blue");
        }

        [Test]
        public void It_keeps_every_row_of_the_required_collection_as_stored()
        {
            var children = TableState(_childPlan);
            children.CurrentRows.Should().HaveCount(2);
            children
                .MergedRows.Select(RowValues)
                .Should()
                .BeEquivalentTo(children.CurrentRows.Select(RowValues));
        }
    }

    /// <summary>
    /// The extension unifies a visible memberA, which the schema requires, and a hidden memberB
    /// into one canonical column. memberA has a synthetic presence column. Both members are
    /// stored, and the request omits the extension.
    /// </summary>
    [TestFixture]
    public class Given_A_Required_Key_Unified_Member_And_A_Request_Without_The_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private int _canonicalIndex;
        private int _requiredPresenceIndex;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, canonicalIndex, presenceIndices) =
                BuildRootPlusRootExtensionPlanWithKeyUnification([
                    new KeyUnificationMemberSpec(
                        "$.memberA",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: true
                    ),
                    new KeyUnificationMemberSpec(
                        "$.memberB",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: false
                    ),
                ]);
            _canonicalIndex = canonicalIndex;
            _requiredPresenceIndex = presenceIndices["$.memberA"];

            // Bindings: DocumentId, canonical, memberA presence, memberA value, memberB value.
            // Dropping the two member value bindings leaves the other indices unchanged.
            var doubleExtensionPlan = keyUnifiedPlan.TablePlansInDependencyOrder[1];
            _extensionPlan = doubleExtensionPlan with
            {
                ColumnBindings =
                [
                    .. doubleExtensionPlan.ColumnBindings.Where(binding =>
                        binding.Source is not WriteValueSource.Scalar
                    ),
                ],
            };
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "memberB")
            );

            // Columns: DocumentId, canonical, memberA alias, memberA presence, memberB alias.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, true, 7]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["memberA"]
            );
        }

        [Test]
        public void It_keeps_the_required_member_present_with_its_stored_value()
        {
            var extension = TableState(_extensionPlan);
            extension.MergedRows.Should().ContainSingle();
            var merged = RowValues(extension.MergedRows[0]);
            merged[_canonicalIndex].Should().Be(7);
            merged[_requiredPresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The extension holds a hiddenScalar the profile hides, and an optional detail object that
    /// requires min and max. The request omits the extension, so the row is kept. Paths use the
    /// scope-relative form the write-plan compiler emits.
    /// </summary>
    public abstract class Given_An_Extension_With_An_Optional_Object_That_Requires_Its_Members
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private protected TableWritePlan ExtensionPlan { get; private set; } = null!;

        protected void Run(string? storedHiddenDetailNote)
        {
            var plan = BuildRootPlusRootExtensionPlanWithScopeRelativeBindingPaths(
                ExtensionScope,
                "sample",
                new RootExtensionBindingSpec(
                    "HiddenScalar",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.hiddenScalar"
                ),
                new RootExtensionBindingSpec(
                    "DetailMin",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.detail.min"
                ),
                new RootExtensionBindingSpec(
                    "DetailMax",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.detail.max"
                ),
                new RootExtensionBindingSpec(
                    "DetailNote",
                    RootExtensionBindingKind.Scalar,
                    RelativePath: "$._ext.sample.detail.note"
                )
            );
            ExtensionPlan = plan.TablePlansInDependencyOrder[1];

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "hiddenScalar", "detail.note")
            );
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Hidden", "1", "5", storedHiddenDetailNote]
            );

            // detail itself is optional, so only the members it requires are listed.
            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["detail.min", "detail.max"]
            );
        }
    }

    [TestFixture]
    public class Given_The_Optional_Object_Holds_No_Hidden_Data
        : Given_An_Extension_With_An_Optional_Object_That_Requires_Its_Members
    {
        [SetUp]
        public void Setup() => Run(storedHiddenDetailNote: null);

        [Test]
        public void It_clears_the_object_in_full()
        {
            var extension = TableState(ExtensionPlan);
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, "Hidden", null, null, null);
        }
    }

    [TestFixture]
    public class Given_The_Optional_Object_Holds_Hidden_Data
        : Given_An_Extension_With_An_Optional_Object_That_Requires_Its_Members
    {
        [SetUp]
        public void Setup() => Run(storedHiddenDetailNote: "Note");

        [Test]
        public void It_keeps_the_members_the_object_requires()
        {
            var extension = TableState(ExtensionPlan);
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, "Hidden", "1", "5", "Note");
        }
    }

    /// <summary>
    /// The extension unifies a single visible memberA, which the schema requires, into a canonical
    /// column, and holds a hiddenScalar the profile hides. memberA is the canonical value's only
    /// stored source. The request omits the extension.
    /// </summary>
    /// <remarks>
    /// With a non-nullable canonical column, deciding on the cleared row through the resolver
    /// would trip its non-nullable guardrail before the stored value was kept.
    /// </remarks>
    [TestFixture(true)]
    [TestFixture(false)]
    public class Given_A_Required_Key_Unified_Member_That_Is_The_Only_Source_Of_Its_Canonical_Value(
        bool canonicalIsNullable
    ) : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private int _canonicalIndex;
        private int _presenceIndex;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, canonicalIndex, presenceIndices) =
                BuildRootPlusRootExtensionPlanWithKeyUnification(
                    [
                        new KeyUnificationMemberSpec(
                            "$.memberA",
                            KeyUnificationMemberSourceKind.Scalar,
                            PresenceSynthetic: true
                        ),
                    ],
                    canonicalIsNullable: canonicalIsNullable
                );
            _canonicalIndex = canonicalIndex;
            _presenceIndex = presenceIndices["$.memberA"];

            // Bindings: DocumentId, canonical, memberA presence, memberA value. Drop the member
            // value binding, which production does not bind, and append a hidden scalar.
            var doubleExtensionPlan = keyUnifiedPlan.TablePlansInDependencyOrder[1];
            var hiddenColumn = new DbColumnModel(
                ColumnName: new DbColumnName("HiddenScalar"),
                Kind: ColumnKind.Scalar,
                ScalarType: new RelationalScalarType(ScalarKind.String, 30),
                IsNullable: true,
                SourceJsonPath: null,
                TargetResource: null
            );
            _extensionPlan = doubleExtensionPlan with
            {
                TableModel = doubleExtensionPlan.TableModel with
                {
                    Columns = [.. doubleExtensionPlan.TableModel.Columns, hiddenColumn],
                },
                ColumnBindings =
                [
                    .. doubleExtensionPlan.ColumnBindings.Where(binding =>
                        binding.Source is not WriteValueSource.Scalar
                    ),
                    new WriteColumnBinding(
                        hiddenColumn,
                        new WriteValueSource.Scalar(
                            new JsonPathExpression("$.hiddenScalar", []),
                            new RelationalScalarType(ScalarKind.String, 30)
                        ),
                        "HiddenScalar"
                    ),
                ],
            };
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "hiddenScalar")
            );

            // Columns: DocumentId, canonical, memberA alias, memberA presence, HiddenScalar.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, true, "Hidden"]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["memberA"]
            );
        }

        [Test]
        public void It_keeps_the_canonical_value_and_presence_of_the_required_member()
        {
            var extension = TableState(_extensionPlan);
            extension.MergedRows.Should().ContainSingle();
            var merged = RowValues(extension.MergedRows[0]);
            merged[_canonicalIndex].Should().Be(7);
            merged[_presenceIndex].Should().Be(true);
            merged[^1].Should().Be("Hidden");
        }
    }

    /// <summary>
    /// The extension holds an optional detail object that requires label. Its detail.code is a
    /// key-unified member the profile hides, stored, so its value lives only in the shared
    /// canonical column. The request omits the extension.
    /// </summary>
    [TestFixture]
    public class Given_An_Optional_Object_Kept_Only_By_A_Hidden_Key_Unified_Member
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private int _canonicalIndex;
        private int _presenceIndex;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, canonicalIndex, presenceIndices) =
                BuildRootPlusRootExtensionPlanWithKeyUnification([
                    new KeyUnificationMemberSpec(
                        "$.detail.code",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: true
                    ),
                ]);
            _canonicalIndex = canonicalIndex;
            _presenceIndex = presenceIndices["$.detail.code"];

            // Bindings: DocumentId, canonical, detail.code presence, detail.code value. Drop the
            // member value binding, which production does not bind, and append detail.label.
            var doubleExtensionPlan = keyUnifiedPlan.TablePlansInDependencyOrder[1];
            var labelColumn = new DbColumnModel(
                ColumnName: new DbColumnName("DetailLabel"),
                Kind: ColumnKind.Scalar,
                ScalarType: new RelationalScalarType(ScalarKind.String, 30),
                IsNullable: true,
                SourceJsonPath: null,
                TargetResource: null
            );
            _extensionPlan = doubleExtensionPlan with
            {
                TableModel = doubleExtensionPlan.TableModel with
                {
                    Columns = [.. doubleExtensionPlan.TableModel.Columns, labelColumn],
                },
                ColumnBindings =
                [
                    .. doubleExtensionPlan.ColumnBindings.Where(binding =>
                        binding.Source is not WriteValueSource.Scalar
                    ),
                    new WriteColumnBinding(
                        labelColumn,
                        new WriteValueSource.Scalar(
                            new JsonPathExpression("$.detail.label", []),
                            new RelationalScalarType(ScalarKind.String, 30)
                        ),
                        "DetailLabel"
                    ),
                ],
            };
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "detail.code")
            );

            // Columns: DocumentId, canonical, detail.code alias, detail.code presence, DetailLabel.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, true, "Label"]
            );

            // detail itself is optional, so only the member it requires is listed.
            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["detail.label"]
            );
        }

        [Test]
        public void It_keeps_the_extension_row_with_the_hidden_member_and_the_required_label()
        {
            var extension = TableState(_extensionPlan);
            extension.MergedRows.Should().ContainSingle("the hidden detail.code is stored");
            var merged = RowValues(extension.MergedRows[0]);
            merged[_canonicalIndex].Should().Be(7);
            merged[_presenceIndex].Should().Be(true);
            merged[^1].Should().Be("Label", "the hidden detail.code keeps detail, which requires label");
        }
    }

    /// <summary>
    /// Returns the key-unification double's extension plan shaped like a compiled plan: the
    /// member value bindings, which production does not bind, are dropped, and one scalar binding
    /// is appended at the end so the other binding indices are unchanged.
    /// </summary>
    private protected static TableWritePlan CompiledShapeWithScalar(
        TableWritePlan doubleExtensionPlan,
        string columnName,
        string scopeRelativePath
    )
    {
        var column = new DbColumnModel(
            ColumnName: new DbColumnName(columnName),
            Kind: ColumnKind.Scalar,
            ScalarType: new RelationalScalarType(ScalarKind.String, 30),
            IsNullable: true,
            SourceJsonPath: null,
            TargetResource: null
        );
        return doubleExtensionPlan with
        {
            TableModel = doubleExtensionPlan.TableModel with
            {
                Columns = [.. doubleExtensionPlan.TableModel.Columns, column],
            },
            ColumnBindings =
            [
                .. doubleExtensionPlan.ColumnBindings.Where(binding =>
                    binding.Source is not WriteValueSource.Scalar
                ),
                new WriteColumnBinding(
                    column,
                    new WriteValueSource.Scalar(
                        new JsonPathExpression(scopeRelativePath, []),
                        new RelationalScalarType(ScalarKind.String, 30)
                    ),
                    columnName
                ),
            ],
        };
    }

    /// <summary>
    /// The profile has its own rule for the extension's detail object, so detail has its own
    /// scope states. detail.code is a key-unified member, required, with a non-nullable canonical
    /// column; hiddenScalar is hidden and stored. The request omits the extension.
    /// </summary>
    [TestFixture]
    public class Given_A_Required_Key_Unified_Member_Under_An_Object_With_Its_Own_Scope
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private int _canonicalIndex;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, canonicalIndex, _) = BuildRootPlusRootExtensionPlanWithKeyUnification(
                [
                    new KeyUnificationMemberSpec(
                        "$.detail.code",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: false
                    ),
                ],
                canonicalIsNullable: false
            );
            _canonicalIndex = canonicalIndex;
            _extensionPlan = CompiledShapeWithScalar(
                keyUnifiedPlan.TablePlansInDependencyOrder[1],
                "HiddenScalar",
                "$.hiddenScalar"
            );
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false),
                RequestVisibleAbsentScope($"{ExtensionScope}.detail", creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "hiddenScalar"),
                StoredVisiblePresentScope($"{ExtensionScope}.detail")
            );

            // Columns: DocumentId, canonical, detail.code alias, HiddenScalar.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, "Hidden"]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["detail", "detail.code"]
            );
        }

        [Test]
        public void It_keeps_the_canonical_value_of_the_required_member()
        {
            var merged = RowValues(TableState(_extensionPlan).MergedRows.Single());
            merged[_canonicalIndex].Should().Be(7);
            merged[^1].Should().Be("Hidden");
        }
    }

    /// <summary>
    /// The profile has its own rule for the extension's detail object, and that rule hides the
    /// key-unified detail.code, which is stored. detail requires label. The request omits the
    /// extension.
    /// </summary>
    [TestFixture]
    public class Given_A_Hidden_Key_Unified_Member_Governed_By_The_Scope_Of_Its_Object
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private int _canonicalIndex;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, canonicalIndex, _) = BuildRootPlusRootExtensionPlanWithKeyUnification([
                new KeyUnificationMemberSpec(
                    "$.detail.code",
                    KeyUnificationMemberSourceKind.Scalar,
                    PresenceSynthetic: true
                ),
            ]);
            _canonicalIndex = canonicalIndex;
            _extensionPlan = CompiledShapeWithScalar(
                keyUnifiedPlan.TablePlansInDependencyOrder[1],
                "DetailLabel",
                "$.detail.label"
            );
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false),
                RequestVisibleAbsentScope($"{ExtensionScope}.detail", creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope),
                StoredVisiblePresentScope($"{ExtensionScope}.detail", "code")
            );

            // Columns: DocumentId, canonical, detail.code alias, detail.code presence, DetailLabel.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, true, "Label"]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["detail.label"]
            );
        }

        [Test]
        public void It_keeps_the_hidden_member_and_the_required_label()
        {
            var merged = RowValues(TableState(_extensionPlan).MergedRows.Single());
            merged[_canonicalIndex].Should().Be(7);
            merged[^1].Should().Be("Label");
        }
    }

    /// <summary>
    /// The extension unifies a required memberA into a non-nullable canonical column and holds a
    /// visible scalar. Nothing the profile hides is stored, and the request omits the extension.
    /// </summary>
    [TestFixture]
    public class Given_A_Non_Nullable_Canonical_And_Nothing_Hidden_Under_An_Omitted_Extension
        : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, _, _) = BuildRootPlusRootExtensionPlanWithKeyUnification(
                [
                    new KeyUnificationMemberSpec(
                        "$.memberA",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: false
                    ),
                ],
                canonicalIsNullable: false
            );
            _extensionPlan = CompiledShapeWithScalar(
                keyUnifiedPlan.TablePlansInDependencyOrder[1],
                "VisibleScalar",
                "$.visibleScalar"
            );
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject { ["firstName"] = "Ada" };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(ExtensionScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope)
            );

            // Columns: DocumentId, canonical, memberA alias, VisibleScalar.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, "Visible"]
            );

            Synthesize(
                plan,
                body,
                FlattenedWithoutExtension(plan),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["memberA"]
            );
        }

        [Test]
        public void It_deletes_the_extension_row() =>
            TableState(_extensionPlan).MergedRows.Should().BeEmpty("nothing hidden is stored under it");
    }

    /// <summary>
    /// The extension holds a visible favoriteColor and an optional detail object whose only
    /// members are key-unified: memberA, which detail requires, and memberB, which the profile
    /// hides. They share one canonical column, and memberA has a synthetic presence column. The
    /// request sends the extension's favoriteColor and omits detail.
    /// </summary>
    [TestFixture(true)]
    [TestFixture(false)]
    public class Given_A_Supplied_Extension_That_Omits_An_Object_Holding_Only_Key_Unified_Members(
        bool hiddenMemberIsStored
    ) : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private TableWritePlan _extensionPlan = null!;
        private int _canonicalIndex;
        private int _requiredPresenceIndex;

        [SetUp]
        public void Setup()
        {
            var (keyUnifiedPlan, canonicalIndex, presenceIndices) =
                BuildRootPlusRootExtensionPlanWithKeyUnification([
                    new KeyUnificationMemberSpec(
                        "$.detail.memberA",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: true
                    ),
                    new KeyUnificationMemberSpec(
                        "$.detail.memberB",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: false
                    ),
                ]);
            _canonicalIndex = canonicalIndex;
            _requiredPresenceIndex = presenceIndices["$.detail.memberA"];
            _extensionPlan = CompiledShapeWithScalar(
                keyUnifiedPlan.TablePlansInDependencyOrder[1],
                "FavoriteColor",
                "$.favoriteColor"
            );
            var plan = new ResourceWritePlan(
                keyUnifiedPlan.Model,
                [keyUnifiedPlan.TablePlansInDependencyOrder[0], _extensionPlan]
            );

            var body = new JsonObject
            {
                ["firstName"] = "Ada",
                ["_ext"] = new JsonObject { ["sample"] = new JsonObject { ["favoriteColor"] = "Green" } },
            };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisiblePresentScope(ExtensionScope)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(ExtensionScope, "detail.memberB")
            );

            // Columns: DocumentId, canonical, memberA alias, memberA presence, memberB alias,
            // FavoriteColor. Bindings: DocumentId, canonical, memberA presence, FavoriteColor.
            var currentState = BuildCurrentStateWithRootAndExtensionRow(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, 7, 7, true, hiddenMemberIsStored ? 7 : null, "Blue"]
            );

            // detail itself is optional, so only the member it requires is listed.
            Synthesize(
                plan,
                body,
                BuildFlattenedWriteSetWithExtensionRow(
                    plan,
                    _extensionPlan,
                    ["Ada"],
                    [DocumentId, null, null, "Green"]
                ),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["detail.memberA"]
            );
        }

        [Test]
        public void It_keeps_the_required_member_only_when_the_hidden_member_keeps_the_object()
        {
            var extension = TableState(_extensionPlan);
            extension.MergedRows.Should().ContainSingle();
            var merged = RowValues(extension.MergedRows[0]);
            merged[_canonicalIndex].Should().Be(hiddenMemberIsStored ? 7 : null);
            merged[_requiredPresenceIndex].Should().Be(hiddenMemberIsStored ? true : null);
            merged[^1].Should().Be("Green");
        }
    }

    /// <summary>
    /// The extension holds a visible favoriteColor and an optional detail object whose only
    /// member is an items collection in its own table, which detail requires. Two items are
    /// stored. The request sends the extension's favoriteColor and omits detail.
    /// </summary>
    [TestFixture(true)]
    [TestFixture(false)]
    public class Given_A_Supplied_Extension_That_Omits_An_Object_Holding_Only_A_Collection(
        bool profileHidesAnItem
    ) : ProfileSeparateScopeHiddenDataRetentionTests
    {
        private const string DetailScope = "$._ext.sample.detail";
        private const string ItemsScope = "$._ext.sample.detail.items[*]";

        private TableWritePlan _extensionPlan = null!;
        private TableWritePlan _itemsPlan = null!;

        [SetUp]
        public void Setup()
        {
            var (plan, extensionPlan, itemsPlan) = RootExtensionChildCollectionTopologyBuilders.BuildPlan(
                childScope: ItemsScope
            );
            _extensionPlan = extensionPlan;
            _itemsPlan = itemsPlan;

            var body = new JsonObject
            {
                ["firstName"] = "Ada",
                ["_ext"] = new JsonObject { ["sample"] = new JsonObject { ["favoriteColor"] = "Green" } },
            };
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisiblePresentScope(ExtensionScope),
                RequestVisibleAbsentScope(DetailScope)
            );
            ImmutableArray<VisibleStoredCollectionRow> visibleStoredItems = profileHidesAnItem
                ? [StoredItem("I1")]
                : [StoredItem("I1"), StoredItem("I2")];
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [
                    StoredVisiblePresentScope("$"),
                    StoredVisiblePresentScope(ExtensionScope),
                    StoredVisiblePresentScope(DetailScope),
                ],
                visibleStoredItems
            );
            var currentState = RootExtensionChildCollectionTopologyBuilders.BuildCurrentState(
                plan,
                rootRowValues: ["Ada"],
                extensionRowValues: [DocumentId, "Blue"],
                childRows:
                [
                    [901L, DocumentId, 0, "I1"],
                    [902L, DocumentId, 1, "I2"],
                ]
            );

            Synthesize(
                plan,
                body,
                RootExtensionChildCollectionTopologyBuilders.BuildFlattenedWriteSet(
                    plan,
                    extensionPlan,
                    ["Ada"],
                    [DocumentId, "Green"],
                    childCandidates: []
                ),
                currentState,
                request,
                context,
                requiredExtensionMemberPaths: ["detail.items"]
            );
        }

        private static VisibleStoredCollectionRow StoredItem(string identity) =>
            new(
                new CollectionRowAddress(
                    ItemsScope,
                    new ScopeInstanceAddress(DetailScope, []),
                    RootExtensionChildCollectionTopologyBuilders.Identity(identity)
                ),
                ImmutableArray<string>.Empty
            );

        [Test]
        public void It_takes_the_favorite_color_from_the_request()
        {
            var extension = TableState(_extensionPlan);
            extension.MergedRows.Should().ContainSingle();
            RowValues(extension.MergedRows[0]).Should().Equal(DocumentId, "Green");
        }

        [Test]
        public void It_keeps_every_item_only_when_the_hidden_item_keeps_the_object()
        {
            var items = TableState(_itemsPlan);
            items.CurrentRows.Should().HaveCount(2);
            if (profileHidesAnItem)
            {
                items
                    .MergedRows.Select(RowValues)
                    .Should()
                    .BeEquivalentTo(items.CurrentRows.Select(RowValues));
            }
            else
            {
                items.MergedRows.Should().BeEmpty();
            }
        }
    }
}
