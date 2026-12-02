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
    /// detail object. The collection table holds period.note and period.detail.beginDate.
    /// </summary>
    [TestFixture]
    public class Given_A_Collection_Item_Rule_Excluding_An_Object_That_Nests_Another_Object
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;
        private TableWritePlan _collectionPlan = null!;

        [SetUp]
        public void Setup()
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

            _collectionPlan = new TableWritePlan(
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
                    new WriteColumnBinding(
                        collectionTable.Columns[2],
                        new WriteValueSource.Ordinal(),
                        "Ordinal"
                    ),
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

            ResourceWritePlan plan = ResourcePlan(rootPlan, _collectionPlan);

            // The profile names period, so period is an inlined scope; detail has no rule.
            CompiledScopeDescriptor[] catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
                plan,
                [("$.addresses[*].period", ScopeKind.NonCollection)]
            );

            var writeContentType = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: [ObjectRuleWithoutChildren("period")],
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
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
                _collectionPlan,
                plan
            );

            _dispositions = ProfileBindingClassificationCore.ClassifyBindingsWithExplicitHiddenPaths(
                plan,
                _collectionPlan,
                ProfileTestDoubles.CreateRequest(
                    scopeStates: ProfileTestDoubles.RequestVisiblePresentScope("$")
                ),
                ProfileBindingClassificationCore.CollectResolverOwnedIndices(_collectionPlan),
                rows.Single().HiddenMemberPaths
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
    /// The same shape on the root table: School has a period object that nests a detail object.
    /// </summary>
    [TestFixture]
    public class Given_A_Root_Rule_Excluding_An_Object_That_Nests_Another_Object
        : ProfileExcludedInlinedObjectBindingTests
    {
        private ImmutableArray<RootBindingDisposition> _dispositions;

        [SetUp]
        public void Setup()
        {
            DbTableModel rootTable = RootTable(
                Column("SchoolId", ColumnKind.Scalar, false, "$.schoolId"),
                Column("PeriodNote", ColumnKind.Scalar, true, "$.period.note"),
                Column("PeriodDetailBeginDate", ColumnKind.Scalar, true, "$.period.detail.beginDate")
            );
            TableWritePlan rootPlan = RootPlan(
                rootTable,
                "$.schoolId",
                "$.period.note",
                "$.period.detail.beginDate"
            );
            ResourceWritePlan plan = ResourcePlan(rootPlan);

            CompiledScopeDescriptor[] catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
                plan,
                [("$.period", ScopeKind.NonCollection)]
            );

            var writeContentType = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [],
                Objects: [ObjectRuleWithoutChildren("period")],
                Collections: [],
                Extensions: []
            );

            StoredSideExistenceLookupResult stored = ClassifyStoredSide(
                writeContentType,
                catalog,
                """
                {
                  "schoolId": 1,
                  "period": { "note": "stored", "detail": { "beginDate": "2020-01-01" } }
                }
                """
            );

            ProfileAppliedWriteRequest request = ProfileTestDoubles.CreateRequest(
                null,
                true,
                ProfileTestDoubles.RequestVisiblePresentScope("$"),
                ProfileTestDoubles.RequestHiddenScope("$.period")
            );

            _dispositions = ProfileBindingClassificationCore.ClassifyBindings(
                plan,
                rootPlan,
                request,
                ProfileTestDoubles.CreateContext(
                    request,
                    storedScopeStates: [.. stored.ClassifiedStoredScopes]
                ),
                ProfileBindingClassificationCore.CollectResolverOwnedIndices(rootPlan)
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
}
