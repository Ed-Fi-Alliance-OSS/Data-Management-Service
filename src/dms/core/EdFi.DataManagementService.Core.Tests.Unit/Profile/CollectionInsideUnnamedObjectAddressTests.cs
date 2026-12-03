// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// A table-backed collection inside an object that has no table and that no profile rule names:
/// contentStandard.authors on the root, and detail.children inside a parents item. Each fixture
/// builds the scope catalog the way the profile write middleware does, then shapes a request and
/// classifies a stored document against it, so the request items and stored rows of each
/// collection can be compared.
/// </summary>
public abstract class CollectionInsideUnnamedObjectAddressTests
{
    private const string AuthorsScope = "$.contentStandard.authors[*]";
    private const string ChildrenScope = NestedCollectionWritePlans.DetailChildrenScope;
    private static readonly DbSchemaName _schema = new("edfi");
    private static readonly string[] _identityJsonPaths = ["$.learningStandardId"];

    private const string RequestBody = """
        {
          "learningStandardId": "LS-1",
          "contentStandard": { "title": "Title", "authors": [{ "author": "Author 2" }, { "author": "Author 3" }] },
          "parents": [{ "identityField0": "P1", "detail": { "children": [{ "identityField0": "C2" }] } }]
        }
        """;

    private const string StoredBody = """
        {
          "learningStandardId": "LS-1",
          "contentStandard": { "title": "Title", "authors": [{ "author": "Author 1" }, { "author": "Author 2" }] },
          "parents": [
            {
              "identityField0": "P1",
              "detail": { "children": [{ "identityField0": "C1" }, { "identityField0": "C2" }] }
            }
          ]
        }
        """;

    protected IReadOnlyList<CompiledScopeDescriptor> Catalog { get; private set; } = null!;
    protected WritableRequestShapingResult Request { get; private set; } = null!;
    protected StoredSideExistenceLookupResult Stored { get; private set; } = null!;

    protected void ShapeThrough(ContentTypeDefinition writeContentType)
    {
        ResourceWritePlan plan = BuildPlan();
        IReadOnlyList<(string JsonScope, ScopeKind Kind)> inlinedScopes =
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                writeContentType,
                plan.TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                JsonNode.Parse("""{ "type": "object" }""")!,
                _identityJsonPaths
            );
        Catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(plan, inlinedScopes);

        var classifier = new ProfileVisibilityClassifier(writeContentType, Catalog, _identityJsonPaths);
        var addressEngine = new AddressDerivationEngine(Catalog);
        Request = new WritableRequestShaper(
            classifier,
            addressEngine,
            "TestProfile",
            "LearningStandard",
            "PUT",
            "update",
            _identityJsonPaths
        ).Shape(JsonNode.Parse(RequestBody)!);
        Stored = StoredSideExistenceLookupBuilder.Build(
            JsonNode.Parse(StoredBody),
            Catalog,
            classifier,
            addressEngine
        );
    }

    protected CollectionRowAddress[] RequestRows(string jsonScope) =>
        [
            .. Request
                .VisibleRequestCollectionItems.Select(item => item.Address)
                .Where(address => address.JsonScope == jsonScope),
        ];

    protected CollectionRowAddress[] StoredRows(string jsonScope) =>
        [
            .. Stored
                .ClassifiedStoredCollectionRows.Select(row => row.Address)
                .Where(address => address.JsonScope == jsonScope),
        ];

    protected static string[] Identities(IEnumerable<CollectionRowAddress> addresses) =>
        [.. addresses.Select(address => address.SemanticIdentityInOrder.Single().Value!.GetValue<string>())];

    // -----------------------------------------------------------------------------------------
    //  Write plan: the root table holds contentStandard.title, and authors has a table of its
    //  own. Parents and children use the shared nested collection plans.
    // -----------------------------------------------------------------------------------------

    private static JsonPathExpression Path(string canonical) => new(canonical, []);

    private static DbColumnModel Column(string name, ColumnKind kind, string? sourceJsonPath = null) =>
        new(
            ColumnName: new DbColumnName(name),
            Kind: kind,
            ScalarType: kind == ColumnKind.Scalar ? new RelationalScalarType(ScalarKind.String, 60) : null,
            IsNullable: false,
            SourceJsonPath: sourceJsonPath is null ? null : Path(sourceJsonPath),
            TargetResource: null
        );

    private static WriteColumnBinding ScalarBinding(DbColumnModel column, string relativePath) =>
        new(
            column,
            new WriteValueSource.Scalar(Path(relativePath), new RelationalScalarType(ScalarKind.String, 60)),
            column.ColumnName.Value
        );

    private static ResourceWritePlan BuildPlan()
    {
        DbTableModel rootTable = new(
            Table: new DbTableName(_schema, "LearningStandard"),
            JsonScope: Path("$"),
            Key: new TableKey(
                "PK_LearningStandard",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                Column("DocumentId", ColumnKind.ParentKeyPart),
                Column("LearningStandardId", ColumnKind.Scalar, "$.learningStandardId"),
                Column("ContentStandardTitle", ColumnKind.Scalar, "$.contentStandard.title"),
            ],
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
        TableWritePlan rootPlan = new(
            TableModel: rootTable,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, rootTable.Columns.Count, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(rootTable.Columns[0], new WriteValueSource.DocumentId(), "DocumentId"),
                ScalarBinding(rootTable.Columns[1], "$.learningStandardId"),
                ScalarBinding(rootTable.Columns[2], "$.contentStandard.title"),
            ],
            KeyUnificationPlans: []
        );

        TableWritePlan[] tablePlans =
        [
            rootPlan,
            AuthorsPlan(),
            NestedCollectionWritePlans.BuildParentsCollectionPlan(),
            NestedCollectionWritePlans.BuildDetailChildrenCollectionPlan(),
        ];

        return new ResourceWritePlan(
            new RelationalResourceModel(
                Resource: new QualifiedResourceName("Ed-Fi", "LearningStandard"),
                PhysicalSchema: _schema,
                StorageKind: ResourceStorageKind.RelationalTables,
                Root: rootTable,
                TablesInDependencyOrder: [.. tablePlans.Select(plan => plan.TableModel)],
                DocumentReferenceBindings: [],
                DescriptorEdgeSources: []
            ),
            tablePlans
        );
    }

    private static TableWritePlan AuthorsPlan()
    {
        const string tableName = "LearningStandardAuthor";
        const string identityPath = "$.author";
        DbTableModel table = new(
            Table: new DbTableName(_schema, tableName),
            JsonScope: Path(AuthorsScope),
            Key: new TableKey(
                $"PK_{tableName}",
                [new DbKeyColumn(new DbColumnName("CollectionItemId"), ColumnKind.CollectionKey)]
            ),
            Columns:
            [
                Column("CollectionItemId", ColumnKind.CollectionKey),
                Column("ParentId", ColumnKind.ParentKeyPart),
                Column("Ordinal", ColumnKind.Ordinal),
                Column("Identity", ColumnKind.Scalar, identityPath),
            ],
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Collection,
                PhysicalRowIdentityColumns: [new DbColumnName("CollectionItemId")],
                RootScopeLocatorColumns: [new DbColumnName("ParentId")],
                ImmediateParentScopeLocatorColumns: [new DbColumnName("ParentId")],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(Path(identityPath), new DbColumnName("Identity")),
                ]
            ),
        };

        return new TableWritePlan(
            TableModel: table,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, table.Columns.Count, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(
                    table.Columns[0],
                    new WriteValueSource.Precomputed(),
                    "CollectionItemId"
                ),
                new WriteColumnBinding(table.Columns[1], new WriteValueSource.DocumentId(), "ParentId"),
                new WriteColumnBinding(table.Columns[2], new WriteValueSource.Ordinal(), "Ordinal"),
                ScalarBinding(table.Columns[3], identityPath),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings: [new CollectionMergeSemanticIdentityBinding(Path(identityPath), 3)],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE",
                DeleteByStableRowIdentitySql: "DELETE",
                OrdinalBindingIndex: 2,
                CompareBindingIndexesInOrder: [3, 2]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(
                new DbColumnName("CollectionItemId"),
                0
            )
        );
    }

    [TestFixture(MemberSelection.ExcludeOnly)]
    [TestFixture(MemberSelection.IncludeAll)]
    public class Given_A_Profile_That_Leaves_The_Unnamed_Objects_Visible(MemberSelection rootMemberSelection)
        : CollectionInsideUnnamedObjectAddressTests
    {
        [SetUp]
        public void Setup()
        {
            ShapeThrough(new ContentTypeDefinition(rootMemberSelection, [], [], [], []));
        }

        [Test]
        public void It_parents_each_collection_on_the_object_that_holds_it()
        {
            Catalog
                .Where(scope => scope.JsonScope is AuthorsScope or ChildrenScope)
                .Select(scope => (scope.JsonScope, scope.ImmediateParentJsonScope))
                .Should()
                .BeEquivalentTo([
                    (AuthorsScope, "$.contentStandard"),
                    (ChildrenScope, "$.parents[*].detail"),
                ]);
        }

        [Test]
        public void It_reports_the_request_items_and_stored_rows_of_the_collection_inside_the_object()
        {
            Identities(RequestRows(AuthorsScope)).Should().Equal("Author 2", "Author 3");
            Identities(StoredRows(AuthorsScope)).Should().Equal("Author 1", "Author 2");
            RequestRows(AuthorsScope)
                .Concat(StoredRows(AuthorsScope))
                .Should()
                .AllSatisfy(address =>
                {
                    address.ParentAddress.JsonScope.Should().Be("$.contentStandard");
                    address.ParentAddress.AncestorCollectionInstances.Should().BeEmpty();
                });
        }

        [Test]
        public void It_gives_an_item_the_request_keeps_the_same_address_as_its_stored_row()
        {
            CollectionRowAddress requestAuthor = RequestRows(AuthorsScope)[0];
            CollectionRowAddress storedAuthor = StoredRows(AuthorsScope)[1];
            CollectionRowAddressComparer.Instance.Equals(requestAuthor, storedAuthor).Should().BeTrue();
        }

        [Test]
        public void It_addresses_a_collection_inside_an_object_of_a_collection_item_on_both_sides()
        {
            Identities(RequestRows(ChildrenScope)).Should().Equal("C2");
            Identities(StoredRows(ChildrenScope)).Should().Equal("C1", "C2");

            CollectionRowAddress requestChild = RequestRows(ChildrenScope)[0];
            requestChild.ParentAddress.JsonScope.Should().Be("$.parents[*].detail");
            requestChild
                .ParentAddress.AncestorCollectionInstances.Select(ancestor =>
                    (ancestor.JsonScope, ancestor.SemanticIdentityInOrder.Single().Value!.GetValue<string>())
                )
                .Should()
                .Equal(("$.parents[*]", "P1"));
            CollectionRowAddressComparer
                .Instance.Equals(requestChild, StoredRows(ChildrenScope)[1])
                .Should()
                .BeTrue();
        }
    }

    /// <summary>
    /// The root IncludeOnly rule names no contentStandard rule, and the parents IncludeOnly rule
    /// names no detail rule, so both objects are hidden with the collections inside them.
    /// </summary>
    [TestFixture]
    public class Given_IncludeOnly_Rules_That_Name_Neither_Object : CollectionInsideUnnamedObjectAddressTests
    {
        [SetUp]
        public void Setup()
        {
            ShapeThrough(
                new ContentTypeDefinition(
                    MemberSelection.IncludeOnly,
                    [new PropertyRule("learningStandardId")],
                    [],
                    [
                        new CollectionRule(
                            "parents",
                            MemberSelection.IncludeOnly,
                            null,
                            [new PropertyRule("identityField0")],
                            null,
                            null,
                            null,
                            null
                        ),
                    ],
                    []
                )
            );
        }

        [Test]
        public void It_catalogs_neither_hidden_object()
        {
            Catalog
                .Select(scope => scope.JsonScope)
                .Should()
                .NotContain(["$.contentStandard", "$.parents[*].detail"]);
        }

        [Test]
        public void It_reports_no_request_item_or_stored_row_of_a_collection_inside_a_hidden_object()
        {
            RequestRows(AuthorsScope).Should().BeEmpty();
            StoredRows(AuthorsScope).Should().BeEmpty();
            RequestRows(ChildrenScope).Should().BeEmpty();
            StoredRows(ChildrenScope).Should().BeEmpty();
        }
    }
}
