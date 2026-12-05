// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// An ExcludeOnly rule that lists an <c>&lt;Object&gt;</c> excludes it in full, so an update must
/// keep every stored column of that object, including the columns of an object nested inside it
/// that no profile rule names. The object's columns live on its owning table: the root table, or
/// a collection table when the object sits in a collection item. Each fixture runs Core's stored
/// side classification and the backend's binding classification for one owning table.
/// </summary>
public abstract class ProfileExcludedInlinedObjectBindingTests
{
    private static readonly DbSchemaName _schema = new("edfi");

    protected static JsonPathExpression Path(string canonical) => new(canonical, []);

    protected static DbColumnModel Column(
        string columnName,
        ColumnKind kind,
        bool isNullable,
        string? sourceJsonPath = null
    ) =>
        new(
            ColumnName: new DbColumnName(columnName),
            Kind: kind,
            ScalarType: kind == ColumnKind.Scalar ? new RelationalScalarType(ScalarKind.String, 30) : null,
            IsNullable: isNullable,
            SourceJsonPath: sourceJsonPath is null ? null : Path(sourceJsonPath),
            TargetResource: null,
            Storage: new ColumnStorage.Stored()
        );

    protected static WriteColumnBinding ScalarBinding(DbColumnModel column, string relativePath) =>
        new(
            column,
            new WriteValueSource.Scalar(Path(relativePath), new RelationalScalarType(ScalarKind.String, 30)),
            column.ColumnName.Value
        );

    protected static DbTableModel RootTable(params DbColumnModel[] scalarColumns) =>
        new(
            Table: new DbTableName(_schema, "School"),
            JsonScope: Path("$"),
            Key: new TableKey(
                "PK_School",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns: [Column("DocumentId", ColumnKind.ParentKeyPart, false), .. scalarColumns],
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Root,
                PhysicalRowIdentityColumns: [new DbColumnName("DocumentId")],
                RootScopeLocatorColumns: [new DbColumnName("DocumentId")],
                ImmediateParentScopeLocatorColumns: [],
                SemanticIdentityBindings: []
            ),
        };

    protected static TableWritePlan RootPlan(DbTableModel table, params string[] scalarRelativePaths) =>
        new(
            TableModel: table,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, table.Columns.Count, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(table.Columns[0], new WriteValueSource.DocumentId(), "DocumentId"),
                .. scalarRelativePaths.Select((path, index) => ScalarBinding(table.Columns[index + 1], path)),
            ],
            KeyUnificationPlans: []
        );

    protected static ResourceWritePlan ResourcePlan(params TableWritePlan[] tablePlans) =>
        new(
            new RelationalResourceModel(
                Resource: new QualifiedResourceName("Ed-Fi", "School"),
                PhysicalSchema: _schema,
                StorageKind: ResourceStorageKind.RelationalTables,
                Root: tablePlans[0].TableModel,
                TablesInDependencyOrder: [.. tablePlans.Select(plan => plan.TableModel)],
                DocumentReferenceBindings: [],
                DescriptorEdgeSources: []
            ),
            tablePlans
        );

    protected static StoredSideExistenceLookupResult ClassifyStoredSide(
        ContentTypeDefinition writeContentType,
        IReadOnlyList<CompiledScopeDescriptor> catalog,
        string storedDocument
    )
    {
        var classifier = new ProfileVisibilityClassifier(writeContentType, catalog, ["$.schoolId"]);
        return StoredSideExistenceLookupBuilder.Build(
            JsonNode.Parse(storedDocument),
            catalog,
            classifier,
            new AddressDerivationEngine(catalog)
        );
    }

    protected static ObjectRule ObjectRuleWithoutChildren(string name) =>
        new(name, MemberSelection.IncludeAll, null, null, null, null, null);

    /// <summary>
    /// School has an addresses collection whose items carry a period object, and period nests a
    /// detail object. The collection table holds addressType, period.note and
    /// period.detail.beginDate, bound at indexes 3 to 5. Classifies the stored item's row through
    /// <paramref name="addressesRule"/>, which names period, after folding in the hidden paths of
    /// period's own state.
    /// </summary>
    private protected static ImmutableArray<RootBindingDisposition> ClassifyAddressRowThroughRule(
        CollectionRule addressesRule
    )
    {
        DbTableModel rootTable = RootTable(Column("SchoolId", ColumnKind.Scalar, false, "$.schoolId"));
        TableWritePlan rootPlan = RootPlan(rootTable, "$.schoolId");

        DbTableModel collectionTable = new(
            Table: new DbTableName(_schema, "SchoolAddress"),
            JsonScope: Path("$.addresses[*]"),
            Key: new TableKey(
                "PK_SchoolAddress",
                [new DbKeyColumn(new DbColumnName("CollectionItemId"), ColumnKind.CollectionKey)]
            ),
            Columns:
            [
                Column("CollectionItemId", ColumnKind.CollectionKey, false),
                Column("School_DocumentId", ColumnKind.ParentKeyPart, false),
                Column("Ordinal", ColumnKind.Ordinal, false),
                Column("AddressType", ColumnKind.Scalar, false, "$.addresses[*].addressType"),
                Column("PeriodNote", ColumnKind.Scalar, true, "$.addresses[*].period.note"),
                Column(
                    "PeriodDetailBeginDate",
                    ColumnKind.Scalar,
                    true,
                    "$.addresses[*].period.detail.beginDate"
                ),
            ],
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Collection,
                PhysicalRowIdentityColumns: [new DbColumnName("CollectionItemId")],
                RootScopeLocatorColumns: [new DbColumnName("School_DocumentId")],
                ImmediateParentScopeLocatorColumns: [new DbColumnName("School_DocumentId")],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(
                        Path("$.addressType"),
                        new DbColumnName("AddressType")
                    ),
                ]
            ),
        };

        TableWritePlan collectionPlan = new(
            TableModel: collectionTable,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, collectionTable.Columns.Count, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(
                    collectionTable.Columns[0],
                    new WriteValueSource.Precomputed(),
                    "CollectionItemId"
                ),
                new WriteColumnBinding(
                    collectionTable.Columns[1],
                    new WriteValueSource.DocumentId(),
                    "School_DocumentId"
                ),
                new WriteColumnBinding(collectionTable.Columns[2], new WriteValueSource.Ordinal(), "Ordinal"),
                ScalarBinding(collectionTable.Columns[3], "$.addressType"),
                ScalarBinding(collectionTable.Columns[4], "$.period.note"),
                ScalarBinding(collectionTable.Columns[5], "$.period.detail.beginDate"),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings:
                [
                    new CollectionMergeSemanticIdentityBinding(Path("$.addressType"), 3),
                ],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE",
                DeleteByStableRowIdentitySql: "DELETE",
                OrdinalBindingIndex: 2,
                CompareBindingIndexesInOrder: [3, 4, 5, 2]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(
                new DbColumnName("CollectionItemId"),
                0
            )
        );

        ResourceWritePlan plan = ResourcePlan(rootPlan, collectionPlan);

        // The rule names period, so period is an inlined scope; detail has no rule.
        CompiledScopeDescriptor[] catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            plan,
            [("$.addresses[*].period", ScopeKind.NonCollection)]
        );

        var writeContentType = new ContentTypeDefinition(
            MemberSelection: MemberSelection.IncludeAll,
            Properties: [],
            Objects: [],
            Collections: [addressesRule],
            Extensions: []
        );

        StoredSideExistenceLookupResult stored = ClassifyStoredSide(
            writeContentType,
            catalog,
            """
            {
              "schoolId": 1,
              "addresses": [
                {
                  "addressType": "Home",
                  "period": { "note": "stored", "detail": { "beginDate": "2020-01-01" } }
                }
              ]
            }
            """
        );

        ImmutableArray<VisibleStoredCollectionRow> rows = ProfileCollectionRowHiddenPathExpander.Expand(
            stored.ClassifiedStoredCollectionRows,
            stored.ClassifiedStoredScopes,
            "$.addresses[*]",
            collectionPlan,
            plan
        );

        return ProfileBindingClassificationCore.ClassifyBindingsWithExplicitHiddenPaths(
            plan,
            collectionPlan,
            ProfileTestDoubles.CreateRequest(scopeStates: ProfileTestDoubles.RequestVisiblePresentScope("$")),
            ProfileBindingClassificationCore.CollectResolverOwnedIndices(collectionPlan),
            rows.Single().HiddenMemberPaths
        );
    }

    /// <summary>
    /// The ExcludeOnly addresses rule lists period, so the row keeps period and the detail object
    /// nested in it.
    /// </summary>
    [TestFixture]
    public class Given_A_Collection_Item_Rule_Excluding_An_Object_That_Nests_Another_Object
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            _dispositions = ClassifyAddressRowThroughRule(
                new CollectionRule(
                    Name: "addresses",
                    MemberSelection: MemberSelection.ExcludeOnly,
                    LogicalSchema: null,
                    Properties: null,
                    NestedObjects: [ObjectRuleWithoutChildren("period")],
                    NestedCollections: null,
                    Extensions: null,
                    ItemFilter: null
                )
            );
        }

        [Test]
        public void It_keeps_the_excluded_objects_own_member()
        {
            _dispositions[4].Should().Be(RootBindingDisposition.HiddenPreserved);
        }

        [Test]
        public void It_keeps_the_member_of_the_object_nested_in_the_excluded_object()
        {
            _dispositions[5].Should().Be(RootBindingDisposition.HiddenPreserved);
        }

        [Test]
        public void It_writes_the_visible_member()
        {
            _dispositions[3].Should().Be(RootBindingDisposition.VisibleWritable);
        }
    }

    /// <summary>
    /// The IncludeOnly addresses rule includes addressType and names period with an IncludeAll
    /// Object rule, so period's rule governs period and the detail object nested in it.
    /// </summary>
    [TestFixture]
    public class Given_A_Collection_Item_IncludeOnly_Rule_Naming_An_Object_That_Nests_Another_Object
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            _dispositions = ClassifyAddressRowThroughRule(
                new CollectionRule(
                    Name: "addresses",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("addressType")],
                    NestedObjects: [ObjectRuleWithoutChildren("period")],
                    NestedCollections: null,
                    Extensions: null,
                    ItemFilter: null
                )
            );
        }

        [Test]
        public void It_writes_the_named_objects_own_member()
        {
            _dispositions[4].Should().Be(RootBindingDisposition.VisibleWritable);
        }

        [Test]
        public void It_writes_the_member_of_the_object_nested_in_the_named_object()
        {
            _dispositions[5].Should().Be(RootBindingDisposition.VisibleWritable);
        }
    }

    /// <summary>
    /// The same shape on the root table: School has a period object that nests a detail object.
    /// The root table holds schoolId, period.note, period.detail.beginDate and periodName, bound at
    /// indexes 1 to 4. Classifies the root bindings through <paramref name="writeContentType"/>,
    /// which names period, with <paramref name="periodRequestState"/> as period's request state.
    /// </summary>
    private protected static ImmutableArray<RootBindingDisposition> ClassifyRootThroughRule(
        ContentTypeDefinition writeContentType,
        RequestScopeState periodRequestState
    )
    {
        DbTableModel rootTable = RootTable(
            Column("SchoolId", ColumnKind.Scalar, false, "$.schoolId"),
            Column("PeriodNote", ColumnKind.Scalar, true, "$.period.note"),
            Column("PeriodDetailBeginDate", ColumnKind.Scalar, true, "$.period.detail.beginDate"),
            Column("PeriodName", ColumnKind.Scalar, true, "$.periodName")
        );

        return ClassifyRootThroughRule(
            ResourcePlan(
                RootPlan(
                    rootTable,
                    "$.schoolId",
                    "$.period.note",
                    "$.period.detail.beginDate",
                    "$.periodName"
                )
            ),
            writeContentType,
            periodRequestState,
            """
            {
              "schoolId": 1,
              "periodName": "stored",
              "period": { "note": "stored", "detail": { "beginDate": "2020-01-01" } }
            }
            """
        );
    }

    /// <summary>
    /// Classifies the bindings of <paramref name="plan"/>'s root table, whose catalog adds the
    /// inlined period scope, through <paramref name="writeContentType"/> against
    /// <paramref name="storedDocument"/>. The classification fails on a hidden member path that
    /// no binding under its scope matches.
    /// </summary>
    private protected static ImmutableArray<RootBindingDisposition> ClassifyRootThroughRule(
        ResourceWritePlan plan,
        ContentTypeDefinition writeContentType,
        RequestScopeState periodRequestState,
        string storedDocument
    )
    {
        TableWritePlan rootPlan = plan.TablePlansInDependencyOrder[0];

        CompiledScopeDescriptor[] catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            plan,
            [("$.period", ScopeKind.NonCollection)]
        );

        StoredSideExistenceLookupResult stored = ClassifyStoredSide(
            writeContentType,
            catalog,
            storedDocument
        );

        ProfileAppliedWriteRequest request = ProfileTestDoubles.CreateRequest(
            null,
            true,
            ProfileTestDoubles.RequestVisiblePresentScope("$"),
            periodRequestState
        );

        return ProfileBindingClassificationCore.ClassifyBindings(
            plan,
            rootPlan,
            request,
            ProfileTestDoubles.CreateContext(request, storedScopeStates: [.. stored.ClassifiedStoredScopes]),
            ProfileBindingClassificationCore.CollectResolverOwnedIndices(rootPlan)
        );
    }

    /// <summary>
    /// An IncludeOnly root rule that includes schoolId and names period with
    /// <paramref name="periodRule"/>.
    /// </summary>
    protected static ContentTypeDefinition IncludeSchoolIdAndName(ObjectRule periodRule) =>
        new(
            MemberSelection: MemberSelection.IncludeOnly,
            Properties: [new PropertyRule("schoolId")],
            Objects: [periodRule],
            Collections: [],
            Extensions: []
        );

    /// <summary>
    /// An IncludeOnly Object rule on period that includes only note.
    /// </summary>
    protected static ObjectRule PeriodIncludingOnlyNote =>
        new(
            Name: "period",
            MemberSelection: MemberSelection.IncludeOnly,
            LogicalSchema: null,
            Properties: [new PropertyRule("note")],
            NestedObjects: null,
            Collections: null,
            Extensions: null
        );

    [TestFixture]
    public class Given_A_Root_Rule_Excluding_An_Object_That_Nests_Another_Object
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            _dispositions = ClassifyRootThroughRule(
                new ContentTypeDefinition(
                    MemberSelection: MemberSelection.ExcludeOnly,
                    Properties: [],
                    Objects: [ObjectRuleWithoutChildren("period")],
                    Collections: [],
                    Extensions: []
                ),
                ProfileTestDoubles.RequestHiddenScope("$.period")
            );
        }

        [Test]
        public void It_keeps_the_excluded_objects_own_member()
        {
            _dispositions[2].Should().Be(RootBindingDisposition.HiddenPreserved);
        }

        [Test]
        public void It_keeps_the_member_of_the_object_nested_in_the_excluded_object()
        {
            _dispositions[3].Should().Be(RootBindingDisposition.HiddenPreserved);
        }
    }

    /// <summary>
    /// The IncludeOnly root rule names period with an IncludeAll Object rule, so period's rule
    /// governs period and the detail object nested in it, and periodName, which shares period's
    /// name as a prefix, stays with the root rule.
    /// </summary>
    [TestFixture]
    public class Given_A_Root_IncludeOnly_Rule_Naming_An_Object_That_Nests_Another_Object
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            _dispositions = ClassifyRootThroughRule(
                IncludeSchoolIdAndName(ObjectRuleWithoutChildren("period")),
                ProfileTestDoubles.RequestVisiblePresentScope("$.period")
            );
        }

        [Test]
        public void It_writes_the_named_objects_own_member()
        {
            _dispositions[2].Should().Be(RootBindingDisposition.VisibleWritable);
        }

        [Test]
        public void It_writes_the_member_of_the_object_nested_in_the_named_object()
        {
            _dispositions[3].Should().Be(RootBindingDisposition.VisibleWritable);
        }

        [Test]
        public void It_keeps_the_root_member_the_rule_leaves_out()
        {
            _dispositions[4].Should().Be(RootBindingDisposition.HiddenPreserved);
        }
    }

    /// <summary>
    /// The IncludeOnly root rule names period with an IncludeOnly Object rule that includes only
    /// note, so the update keeps the detail object nested in period.
    /// </summary>
    [TestFixture]
    public class Given_A_Root_IncludeOnly_Rule_Naming_An_Object_With_An_IncludeOnly_Rule
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            _dispositions = ClassifyRootThroughRule(
                IncludeSchoolIdAndName(PeriodIncludingOnlyNote),
                ProfileTestDoubles.RequestVisiblePresentScope("$.period")
            );
        }

        [Test]
        public void It_writes_the_listed_member()
        {
            _dispositions[2].Should().Be(RootBindingDisposition.VisibleWritable);
        }

        [Test]
        public void It_keeps_the_member_of_the_object_nested_in_the_named_object()
        {
            _dispositions[3].Should().Be(RootBindingDisposition.HiddenPreserved);
        }
    }

    /// <summary>
    /// period also nests sessionReference, a reference stored in the root table that no rule names,
    /// and the IncludeOnly Object rule on period leaves it out. period owns the reference's identity
    /// path, which the reference's bindings match from its root, so the update keeps the reference.
    /// </summary>
    [TestFixture]
    public class Given_A_Root_IncludeOnly_Rule_Naming_An_Object_Whose_Rule_Leaves_Out_A_Reference
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            // Bindings: [0] = FK for $.period.sessionReference, [1] = derived sessionName.
            _dispositions = ClassifyRootThroughRule(
                ProfileTestDoubles.BuildRootPlanWithDocumentReferenceBindings(
                    "$.period.sessionReference",
                    ["$.period.sessionReference.sessionName"]
                ),
                IncludeSchoolIdAndName(PeriodIncludingOnlyNote),
                ProfileTestDoubles.RequestVisiblePresentScope("$.period"),
                """{ "period": { "note": "stored", "sessionReference": { "sessionName": "stored" } } }"""
            );
        }

        [Test]
        public void It_keeps_the_reference_and_its_identity_member()
        {
            _dispositions
                .Should()
                .Equal(RootBindingDisposition.HiddenPreserved, RootBindingDisposition.HiddenPreserved);
        }
    }
}
