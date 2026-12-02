// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.RelationalModel.Schema;

namespace EdFi.DataManagementService.Backend.Tests.Common;

/// <summary>
/// Compiler-shaped write plans for nested collections, shared by the backend merge tests and the
/// Core tests that run the profile write pipeline into the backend merge. Each collection table
/// starts its columns with [CollectionItemId, ParentKey, Ordinal, IdentityField0], with the
/// semantic identity at <c>$.identityField0</c> relative to the collection item; the nested
/// children table then adds its root-scope locator. Table scopes and column source paths are
/// absolute and compiled, so the same table models serve the read plan.
/// </summary>
public static class NestedCollectionWritePlans
{
    private static readonly DbSchemaName _schema = new("edfi");
    public const string ParentsScope = "$.parents[*]";
    public const string DetailScope = "$.parents[*].detail";
    public const string DetailChildrenScope = "$.parents[*].detail.children[*]";

    // Relative to the collection item, as the write bindings and semantic identity bindings
    // carry it. The identity columns' SourceJsonPath is absolute, as the read plan expects.
    private static readonly JsonPathExpression _identityPath = new(
        "$.identityField0",
        [new JsonPathSegment.Property("identityField0")]
    );

    /// <summary>
    /// A root, a parents collection at <c>$.parents[*]</c>, and a children collection that
    /// hangs off the inlined non-collection scope <c>$.parents[*].detail</c> rather than
    /// directly off the parent collection scope. The <c>detail</c> object has no backing
    /// table plan, so this fixture exercises the inlined-parent-collection traversal path
    /// where the nearest table-backed ancestor of <c>$.parents[*].detail.children[*]</c>
    /// is the parents collection at <c>$.parents[*]</c>.
    /// </summary>
    /// <param name="childrenScope">The children collection's scope, below one or more objects
    /// inside a parents item, such as <c>$.parents[*].outer.inner.rows[*]</c>.</param>
    public static (
        ResourceWritePlan Plan,
        TableWritePlan ParentsPlan,
        TableWritePlan ChildrenPlan
    ) BuildRootParentsAndDetailChildrenPlan(string childrenScope = DetailChildrenScope)
    {
        var rootPlan = BuildMinimalRootPlan();
        var parentsPlan = BuildParentsCollectionPlan();
        var childrenPlan = BuildDetailChildrenCollectionPlan(childrenScope);

        var resourceWritePlan = new ResourceWritePlan(
            new RelationalResourceModel(
                Resource: new QualifiedResourceName("Ed-Fi", "NestedTest"),
                PhysicalSchema: new DbSchemaName("edfi"),
                StorageKind: ResourceStorageKind.RelationalTables,
                Root: rootPlan.TableModel,
                TablesInDependencyOrder:
                [
                    rootPlan.TableModel,
                    parentsPlan.TableModel,
                    childrenPlan.TableModel,
                ],
                DocumentReferenceBindings: [],
                DescriptorEdgeSources: []
            ),
            [rootPlan, parentsPlan, childrenPlan]
        );
        return (resourceWritePlan, parentsPlan, childrenPlan);
    }

    public static TableWritePlan BuildMinimalRootPlan()
    {
        var docIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("DocumentId"),
            Kind: ColumnKind.ParentKeyPart,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        var rootTableModel = new DbTableModel(
            Table: new DbTableName(_schema, "NestedTest"),
            JsonScope: new JsonPathExpression("$", []),
            Key: new TableKey(
                "PK_NestedTest",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns: [docIdColumn],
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
        return new TableWritePlan(
            TableModel: rootTableModel,
            InsertSql: "INSERT INTO edfi.\"NestedTest\" DEFAULT VALUES",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, 1, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(docIdColumn, new WriteValueSource.DocumentId(), "DocumentId"),
            ],
            KeyUnificationPlans: []
        );
    }

    public static TableWritePlan BuildParentsCollectionPlan()
    {
        // Layout: [ParentItemId, ParentDocumentId, Ordinal, IdentityField0].
        var parentItemIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ParentItemId"),
            Kind: ColumnKind.CollectionKey,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        var parentDocIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ParentDocumentId"),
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
        var identityColumn = new DbColumnModel(
            ColumnName: new DbColumnName("IdentityField0"),
            Kind: ColumnKind.Scalar,
            ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 60),
            IsNullable: false,
            SourceJsonPath: JsonPathExpressionCompiler.Compile($"{ParentsScope}.identityField0"),
            TargetResource: null
        );
        DbColumnModel[] columns = [parentItemIdColumn, parentDocIdColumn, ordinalColumn, identityColumn];

        var tableModel = new DbTableModel(
            Table: new DbTableName(_schema, "ParentsTable"),
            JsonScope: JsonPathExpressionCompiler.Compile(ParentsScope),
            Key: new TableKey(
                "PK_ParentsTable",
                [new DbKeyColumn(new DbColumnName("ParentItemId"), ColumnKind.CollectionKey)]
            ),
            Columns: columns,
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Collection,
                PhysicalRowIdentityColumns: [new DbColumnName("ParentItemId")],
                RootScopeLocatorColumns: [new DbColumnName("ParentDocumentId")],
                ImmediateParentScopeLocatorColumns: [new DbColumnName("ParentDocumentId")],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(_identityPath, identityColumn.ColumnName),
                ]
            ),
        };

        return new TableWritePlan(
            TableModel: tableModel,
            InsertSql: "INSERT INTO edfi.\"ParentsTable\" VALUES (@ParentItemId)",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, columns.Length, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(
                    parentItemIdColumn,
                    new WriteValueSource.Precomputed(),
                    "ParentItemId"
                ),
                new WriteColumnBinding(
                    parentDocIdColumn,
                    new WriteValueSource.DocumentId(),
                    "ParentDocumentId"
                ),
                new WriteColumnBinding(ordinalColumn, new WriteValueSource.Ordinal(), "Ordinal"),
                new WriteColumnBinding(
                    identityColumn,
                    new WriteValueSource.Scalar(
                        _identityPath,
                        new RelationalScalarType(ScalarKind.String, MaxLength: 60)
                    ),
                    "IdentityField0"
                ),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings: [new CollectionMergeSemanticIdentityBinding(_identityPath, 3)],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE edfi.\"ParentsTable\" SET X = @X WHERE \"ParentItemId\" = @ParentItemId",
                DeleteByStableRowIdentitySql: "DELETE FROM edfi.\"ParentsTable\" WHERE \"ParentItemId\" = @ParentItemId",
                OrdinalBindingIndex: 2,
                CompareBindingIndexesInOrder: [3, 2]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(
                new DbColumnName("ParentItemId"),
                0
            )
        );
    }

    public static TableWritePlan BuildDetailChildrenCollectionPlan(string childrenScope = DetailChildrenScope)
    {
        // Layout: [ChildItemId, ParentItemId, Ordinal, IdentityField0, RootDocumentId]. The
        // table's JsonScope places the array under an inlined `detail` property of the parent
        // collection row: $.parents[*].detail.children[*]. The `detail` scope is NOT
        // table-backed (no plan in the write plan), so traversal must reach the children
        // table from the nearest table-backed ancestor ($.parents[*]) through the inlined
        // intermediate scope.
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
        var identityColumn = new DbColumnModel(
            ColumnName: new DbColumnName("IdentityField0"),
            Kind: ColumnKind.Scalar,
            ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 60),
            IsNullable: false,
            SourceJsonPath: JsonPathExpressionCompiler.Compile($"{childrenScope}.identityField0"),
            TargetResource: null
        );
        // The root-scope locator the compiler gives every nested collection table, which reads
        // group rows by. It follows the identity so the other columns keep their positions.
        var rootDocumentIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("RootDocumentId"),
            Kind: ColumnKind.ParentKeyPart,
            ScalarType: null,
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        );
        DbColumnModel[] columns =
        [
            childItemIdColumn,
            parentItemIdColumn,
            ordinalColumn,
            identityColumn,
            rootDocumentIdColumn,
        ];

        var tableModel = new DbTableModel(
            Table: new DbTableName(_schema, "ChildrenTable"),
            JsonScope: JsonPathExpressionCompiler.Compile(childrenScope),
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
                RootScopeLocatorColumns: [new DbColumnName("RootDocumentId")],
                ImmediateParentScopeLocatorColumns: [new DbColumnName("ParentItemId")],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(_identityPath, identityColumn.ColumnName),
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
                    identityColumn,
                    new WriteValueSource.Scalar(
                        _identityPath,
                        new RelationalScalarType(ScalarKind.String, MaxLength: 60)
                    ),
                    "IdentityField0"
                ),
                new WriteColumnBinding(
                    rootDocumentIdColumn,
                    new WriteValueSource.DocumentId(),
                    "RootDocumentId"
                ),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings: [new CollectionMergeSemanticIdentityBinding(_identityPath, 3)],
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
}
