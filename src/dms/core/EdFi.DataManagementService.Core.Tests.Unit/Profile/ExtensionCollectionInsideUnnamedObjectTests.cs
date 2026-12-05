// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.Etag;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// A Widget whose Sample extension sits inside <c>box</c>, an object that has no table, and adds
/// the collection <c>box._ext.sample.detail.rows</c>, keyed by rowCode. The relational model
/// compiles the extension at <c>$.box._ext.sample</c> and the rows to a table of their own.
/// </summary>
internal static class ExtensionCollectionInsideUnnamedObjectFixture
{
    public static readonly QualifiedResourceName Widget = new("Ed-Fi", "Widget");

    private const string CoreProjectSchema = """
        {
          "apiSchemaVersion": "1.0.0",
          "projectSchema": {
            "projectName": "Ed-Fi",
            "projectEndpointName": "ed-fi",
            "projectVersion": "1.0.0",
            "isExtensionProject": false,
            "abstractResources": {},
            "resourceNameMapping": { "Widget": "widgets" },
            "caseInsensitiveEndpointNameMapping": { "widgets": "widgets" },
            "resourceSchemas": {
              "widgets": {
                "resourceName": "Widget",
                "isDescriptor": false,
                "isResourceExtension": false,
                "isSubclass": false,
                "allowIdentityUpdates": false,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [],
                "identityJsonPaths": ["$.widgetId"],
                "documentPathsMapping": {
                  "WidgetId": { "isReference": false, "isPartOfIdentity": true, "isRequired": true,
                    "path": "$.widgetId" }
                },
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "widgetId": { "type": "integer" },
                    "box": { "type": "object", "properties": {
                      "label": { "type": "string", "maxLength": 20 } } }
                  },
                  "required": ["widgetId"]
                }
              }
            }
          }
        }
        """;

    private const string SampleProjectSchema = """
        {
          "apiSchemaVersion": "1.0.0",
          "projectSchema": {
            "projectName": "Sample",
            "projectEndpointName": "sample",
            "projectVersion": "1.0.0",
            "isExtensionProject": true,
            "abstractResources": {},
            "resourceNameMapping": { "Widget": "widgets" },
            "caseInsensitiveEndpointNameMapping": { "widgets": "widgets" },
            "resourceSchemas": {
              "widgets": {
                "resourceName": "Widget",
                "isDescriptor": false,
                "isResourceExtension": true,
                "isSubclass": false,
                "allowIdentityUpdates": false,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [
                  { "basePath": "$.box._ext.sample.detail.rows[*]", "paths": ["$.rowCode"] }
                ],
                "identityJsonPaths": [],
                "documentPathsMapping": {},
                "commonExtensionOverrides": [
                  { "insertionLocations": ["$.properties.box"],
                    "schemaFragment": { "type": "object", "properties": {
                      "sample": { "type": "object", "properties": {
                        "detail": { "type": "object", "properties": {
                          "rows": { "type": "array", "items": { "type": "object", "properties": {
                            "rowCode": { "type": "string", "maxLength": 20 },
                            "note": { "type": "string", "maxLength": 20 } },
                            "required": ["rowCode"] } } } } } } } } }
                ],
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "box": { "type": "object", "properties": {
                      "_ext": { "type": "object", "properties": {
                        "sample": { "type": "object", "properties": {
                          "detail": { "type": "object", "properties": {
                            "rows": { "type": "array", "items": { "type": "object", "properties": {
                              "rowCode": { "type": "string", "maxLength": 20 },
                              "note": { "type": "string", "maxLength": 20 } },
                              "required": ["rowCode"] } } } } } } } } } }
                  }
                }
              }
            }
          }
        }
        """;

    public static readonly CompiledProfileSchema Schema = new(CoreProjectSchema, SampleProjectSchema);
}

/// <summary>
/// A PUT that resubmits the Widget's one stored row of <c>$.box._ext.sample.detail.rows[*]</c>
/// with a changed note. No profile rule names <c>box</c>. The scope catalog, request shaping and
/// stored projection are built from the compiled write plan the way the profile write middleware
/// and its stored-state projection build them. The stored document is materialized from the
/// stored rows with the compiled read plan, as the backend materializes it before projecting
/// stored state. The backend then flattens the shaped request and merges it with the same rows.
/// </summary>
public abstract class ExtensionCollectionInsideUnnamedObjectTests
{
    private const string ProfileName = "TestProfile";
    private const string ResourceName = "Widget";
    private const string ExtensionScope = "$.box._ext.sample";
    private const string RowsScope = "$.box._ext.sample.detail.rows[*]";
    private const long DocumentId = 345L;
    private const long StoredRowItemId = 1001L;
    private static readonly IReadOnlyList<string> _identityJsonPaths = ["$.widgetId"];

    private const string RequestBody = """
        {
          "widgetId": 1,
          "box": { "label": "Box", "_ext": { "sample": { "detail": { "rows": [{ "rowCode": "R1", "note": "Changed" }] } } } }
        }
        """;

    private SqlDialect _dialect;
    private ResourceWritePlan _plan = null!;
    private ResourceReadPlan _readPlan = null!;
    private ContentTypeDefinition _writeContentType = null!;
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _requiredMembersByScope = null!;
    private RelationalWriteCurrentState _storedState = null!;

    protected IReadOnlyList<CompiledScopeDescriptor> Catalog { get; private set; } = null!;
    protected ProfileAppliedWriteContext Context { get; private set; } = null!;
    protected JsonNode StoredDocument { get; private set; } = null!;

    protected async Task ShapeThrough(
        ContentTypeDefinition writeContentType,
        string? storedBoxLabel = "Box",
        string requestBody = RequestBody
    )
    {
        var compiler = ExtensionCollectionInsideUnnamedObjectFixture.Schema.CreateRuntimeCompiler();
        MappingSet mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);
        _dialect = mappingSet.Key.Dialect;
        _plan = mappingSet.GetWritePlanOrThrow(ExtensionCollectionInsideUnnamedObjectFixture.Widget);
        _readPlan = mappingSet.GetReadPlanOrThrow(ExtensionCollectionInsideUnnamedObjectFixture.Widget);
        _writeContentType = writeContentType;
        _storedState = StoredState(_readPlan, storedBoxLabel);
        JsonNode insertSchema = ExtensionCollectionInsideUnnamedObjectFixture
            .Schema.CreateEffectiveApiSchemaProvider()
            .Documents.GetCoreProjectSchema()
            .FindResourceSchemaNodeByResourceName(new ResourceName(ResourceName))!["jsonSchemaForInsert"]!;

        Catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            _plan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                writeContentType,
                _plan
                    .TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                insertSchema,
                _identityJsonPaths
            )
        );
        _requiredMembersByScope = EffectiveSchemaRequiredMembersBuilder.Build(insertSchema, Catalog);
        Shape(requestBody);
    }

    /// <summary>
    /// Stores the rows <paramref name="previousPut"/> leaves, as the write persists them and the
    /// next PUT hydrates them, then shapes <paramref name="requestBody"/> against them. A table the
    /// merge leaves out keeps its stored rows.
    /// </summary>
    private protected void ShapeNextPut(RelationalWriteMergeResult previousPut, string requestBody)
    {
        _storedState = _storedState with
        {
            TableRowsInDependencyOrder =
            [
                .. _storedState.TableRowsInDependencyOrder.Select(stored => RowsAfter(stored, previousPut)),
            ],
        };
        Shape(requestBody);
    }

    /// <summary>
    /// The rows of <paramref name="stored"/>'s table after <paramref name="merge"/>, laid out in the
    /// table's column order as hydration returns them: the merged rows when the merge includes the
    /// table, with null in each column the write plan does not bind, or else the stored rows.
    /// </summary>
    private static HydratedTableRows RowsAfter(HydratedTableRows stored, RelationalWriteMergeResult merge)
    {
        RelationalWriteMergedTableState? merged = merge.TablesInDependencyOrder.SingleOrDefault(table =>
            table.TableWritePlan.TableModel.JsonScope.Canonical == stored.TableModel.JsonScope.Canonical
        );
        if (merged is null)
        {
            return stored;
        }

        object?[] HydratedRow(RelationalWriteMergedTableRow row)
        {
            Dictionary<string, object?> valueByColumn = [];
            for (var binding = 0; binding < row.Values.Length; binding++)
            {
                var literal = (FlattenedWriteValue.Literal)row.Values[binding];
                valueByColumn[merged.TableWritePlan.ColumnBindings[binding].Column.ColumnName.Value] =
                    literal.Value;
            }

            return
            [
                .. stored.TableModel.Columns.Select(column =>
                    valueByColumn.GetValueOrDefault(column.ColumnName.Value)
                ),
            ];
        }

        return new HydratedTableRows(stored.TableModel, [.. merged.MergedRows.Select(HydratedRow)]);
    }

    /// <summary>
    /// Materializes the stored document from <see cref="_storedState"/>, then shapes
    /// <paramref name="requestBody"/> and projects the stored document the way the profile write
    /// middleware and its stored-state projection do.
    /// </summary>
    private void Shape(string requestBody)
    {
        StoredDocument = MaterializeStoredDocument(_readPlan);
        ProfileAppliedWriteRequest request = ExecutePipeline(
            _writeContentType,
            JsonNode.Parse(requestBody)!,
            storedDocument: null,
            _requiredMembersByScope
        ).Request!;
        Context = ExecutePipeline(
            _writeContentType,
            request.WritableRequestBody,
            StoredDocument.DeepClone(),
            _requiredMembersByScope
        ).Context!;
        ProfileWriteContractValidator
            .ValidateWriteContext(Context, Catalog, ProfileName, ResourceName, "PUT", "write")
            .Should()
            .BeEmpty();
    }

    protected CollectionRowAddress[] RequestRows() =>
        [
            .. Context
                .Request.VisibleRequestCollectionItems.Select(item => item.Address)
                .Where(address => address.JsonScope == RowsScope),
        ];

    protected CollectionRowAddress[] StoredRows() =>
        [
            .. Context
                .VisibleStoredCollectionRows.Select(row => row.Address)
                .Where(address => address.JsonScope == RowsScope),
        ];

    /// <summary>
    /// Flattens the shaped request and merges it with the stored rows, then returns the collection
    /// item id, rowCode and note of each merged row of the collection. Returns null when the
    /// merge leaves the collection's table out: the write then issues no statement for the table,
    /// and its stored rows stay as they are.
    /// </summary>
    protected (long CollectionItemId, string RowCode, string? Note)[]? MergedRows()
    {
        RelationalWriteMergedTableState? rowsTable = Merge()
            .TablesInDependencyOrder.SingleOrDefault(table =>
                table.TableWritePlan.TableModel.JsonScope.Canonical == RowsScope
            );
        if (rowsTable is null)
        {
            return null;
        }

        return
        [
            .. rowsTable.MergedRows.Select(row =>
                (
                    (long)LiteralOf(rowsTable.TableWritePlan, row, "CollectionItemId")!,
                    (string)LiteralOf(rowsTable.TableWritePlan, row, "RowCode")!,
                    (string?)LiteralOf(rowsTable.TableWritePlan, row, "Note")
                )
            ),
        ];
    }

    /// <summary>
    /// Flattens the shaped request and merges it with the stored rows.
    /// </summary>
    private protected RelationalWriteMergeResult Merge()
    {
        ResolvedReferenceSet resolvedReferences = ResolvedReferenceSets.Create();
        FlattenedWriteSet flattened = new RelationalWriteFlattener().Flatten(
            new FlatteningInput(
                RelationalWriteOperationKind.Put,
                new RelationalWriteTargetContext.ExistingDocument(
                    DocumentId,
                    new DocumentUuid(Guid.NewGuid())
                ),
                _plan,
                Context.Request.WritableRequestBody,
                resolvedReferences,
                emitEmptyExtensionBuffers: true,
                deferRootNonNullableKeyUnificationCheck: true
            )
        );
        ProfileMergeOutcome outcome = new RelationalWriteProfileMergeSynthesizer(
            new ProfileRootTableBindingClassifier(),
            new ProfileRootKeyUnificationResolver(),
            new ProfileSeparateTableBindingClassifier(),
            new ProfileSeparateTableKeyUnificationResolver(),
            new ProfileSeparateTableMergeDecider()
        ).Synthesize(
            new RelationalWriteProfileMergeRequest(
                _plan,
                flattened,
                Context.Request.WritableRequestBody,
                _storedState,
                Context.Request,
                Context,
                resolvedReferences
            )
        );

        outcome.IsRejection.Should().BeFalse();
        outcome.MergeResult.Should().NotBeNull();
        return outcome.MergeResult!;
    }

    /// <summary>
    /// The statements the write owes for <paramref name="merge"/>, in order, each as its kind, such
    /// as <c>insert-scope</c> or <c>delete-collection</c>, and the scope of its table.
    /// </summary>
    private protected (string Kind, string JsonScope)[] Statements(RelationalWriteMergeResult merge) =>
        [
            .. RelationalWriteDmlStatementPlanner
                .Plan(_dialect, merge, RelationalWriteCollectionItemIdBindings.Create(_dialect, merge))
                .StatementsInOrder.Select(statement =>
                    (
                        statement.Label[..statement.Label.IndexOf(':')],
                        statement.TableWritePlan.TableModel.JsonScope.Canonical
                    )
                ),
        ];

    private static object? LiteralOf(
        TableWritePlan tablePlan,
        RelationalWriteMergedTableRow row,
        string column
    )
    {
        int binding = tablePlan
            .ColumnBindings.Select(columnBinding => columnBinding.Column.ColumnName.Value)
            .ToList()
            .IndexOf(column);
        return ((FlattenedWriteValue.Literal)row.Values[binding]).Value;
    }

    private ProfileWritePipelineResult ExecutePipeline(
        ContentTypeDefinition writeContentType,
        JsonNode requestBody,
        JsonNode? storedDocument,
        IReadOnlyDictionary<string, IReadOnlyList<string>> requiredMembersByScope
    ) =>
        ProfileWritePipeline.Execute(
            canonicalizedRequestBody: requestBody,
            writeContentType: writeContentType,
            resolvedContentType: ProfileContentType.Write,
            scopeCatalog: Catalog,
            storedDocument: storedDocument,
            isCreate: false,
            profileName: ProfileName,
            resourceName: ResourceName,
            method: "PUT",
            operation: "update",
            effectiveSchemaRequiredMembersByScope: requiredMembersByScope,
            deferCreatabilityViolations: true,
            resourceIdentityJsonPaths: _identityJsonPaths
        );

    /// <summary>
    /// Materializes the stored document from <see cref="_storedState"/> with the compiled read
    /// plan, the way the backend materializes it before projecting stored state for an update.
    /// </summary>
    private JsonNode MaterializeStoredDocument(ResourceReadPlan readPlan) =>
        new RelationalReadMaterializer(
            A.Fake<IDocumentLinkSlugResolver>(),
            Options.Create(new ResourceLinksOptions()),
            new ServedEtagComposer()
        ).Materialize(
            new RelationalReadMaterializationRequest(
                readPlan,
                _storedState.DocumentMetadata,
                _storedState.TableRowsInDependencyOrder,
                _storedState.DescriptorRowsInPlanOrder,
                RelationalReadMaterializationMode.StoredDocument
            )
        );

    /// <summary>
    /// The stored rows of the Widget, hydrated with the compiled read plan: its root row with
    /// <paramref name="boxLabel"/>, its Sample extension row, and row R1 with the stored note.
    /// </summary>
    private static RelationalWriteCurrentState StoredState(ResourceReadPlan readPlan, string? boxLabel) =>
        new(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.NewGuid(),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                StoredTableRow(
                    readPlan,
                    "$",
                    ("DocumentId", DocumentId),
                    ("BoxLabel", boxLabel),
                    ("WidgetId", 1)
                ),
                StoredTableRow(readPlan, "$.box._ext.sample", ("DocumentId", DocumentId)),
                StoredTableRow(
                    readPlan,
                    RowsScope,
                    ("CollectionItemId", StoredRowItemId),
                    ("Ordinal", 1),
                    ("Widget_DocumentId", DocumentId),
                    ("Note", "Stored"),
                    ("RowCode", "R1")
                ),
            ],
            []
        );

    /// <summary>
    /// One stored row of the table at <paramref name="jsonScope"/>, laid out in the read plan's
    /// column order as hydration returns it, with each named value at its column and null in every
    /// other column.
    /// </summary>
    private static HydratedTableRows StoredTableRow(
        ResourceReadPlan readPlan,
        string jsonScope,
        params (string Column, object? Value)[] values
    )
    {
        DbTableModel table = readPlan
            .TablePlansInDependencyOrder.Single(tablePlan =>
                tablePlan.TableModel.JsonScope.Canonical == jsonScope
            )
            .TableModel;
        List<string> columnNames = [.. table.Columns.Select(column => column.ColumnName.Value)];
        var row = new object?[columnNames.Count];
        foreach ((string column, object? value) in values)
        {
            row[columnNames.IndexOf(column)] = value;
        }

        return new HydratedTableRows(table, [row]);
    }

    /// <summary>
    /// The IncludeAll profile of the reproduction, and the ExcludeOnly profile that lists no
    /// member, leave box and its extension visible. The stored document materializes the extension
    /// inside box, beside its label. Both walkers then reach the row through box,
    /// so the request item and the stored row share an address under detail, and the merge
    /// updates the matched row with the submitted note.
    /// </summary>
    [TestFixture(MemberSelection.IncludeAll)]
    [TestFixture(MemberSelection.ExcludeOnly)]
    public class Given_A_Profile_That_Leaves_The_Object_Around_The_Extension_Visible(
        MemberSelection rootMemberSelection
    ) : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() => ShapeThrough(new ContentTypeDefinition(rootMemberSelection, [], [], [], []));

        [Test]
        public void It_materializes_the_stored_extension_inside_the_object_beside_its_label()
        {
            JsonNode
                .DeepEquals(
                    StoredDocument,
                    JsonNode.Parse(
                        """
                        {
                          "widgetId": 1,
                          "box": { "label": "Box", "_ext": { "sample": { "detail": { "rows": [{ "rowCode": "R1", "note": "Stored" }] } } } }
                        }
                        """
                    )
                )
                .Should()
                .BeTrue(StoredDocument.ToJsonString());
        }

        [Test]
        public void It_catalogs_the_object_and_parents_the_extension_on_it()
        {
            Catalog.Should().Contain(scope => scope.JsonScope == "$.box");
            Catalog
                .Where(scope => scope.JsonScope is "$.box._ext.sample" or RowsScope)
                .Select(scope => (scope.JsonScope, scope.ImmediateParentJsonScope))
                .Should()
                .BeEquivalentTo([("$.box._ext.sample", "$.box"), (RowsScope, "$.box._ext.sample.detail")]);
        }

        [Test]
        public void It_reports_one_request_item_and_one_stored_row_at_the_same_address()
        {
            RequestRows().Should().ContainSingle();
            StoredRows().Should().ContainSingle();
            RequestRows()[0].ParentAddress.JsonScope.Should().Be("$.box._ext.sample.detail");
            CollectionRowAddressComparer.Instance.Equals(RequestRows()[0], StoredRows()[0]).Should().BeTrue();
        }

        [Test]
        public void It_updates_the_matched_row_with_the_submitted_note()
        {
            MergedRows().Should().Equal((StoredRowItemId, "R1", "Changed"));
        }
    }

    /// <summary>
    /// A stored Widget whose box has no label, so the root row emits no member of box and only
    /// the extension holds data there. The stored document still materializes the extension
    /// inside box, and the IncludeAll profile updates the matched row with the submitted note.
    /// </summary>
    [TestFixture]
    public class Given_A_Stored_Object_That_Holds_Only_The_Extension
        : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() =>
            ShapeThrough(
                new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                storedBoxLabel: null
            );

        [Test]
        public void It_materializes_the_stored_extension_inside_the_object()
        {
            JsonNode
                .DeepEquals(
                    StoredDocument,
                    JsonNode.Parse(
                        """
                        {
                          "widgetId": 1,
                          "box": { "_ext": { "sample": { "detail": { "rows": [{ "rowCode": "R1", "note": "Stored" }] } } } }
                        }
                        """
                    )
                )
                .Should()
                .BeTrue(StoredDocument.ToJsonString());
        }

        [Test]
        public void It_updates_the_matched_row_with_the_submitted_note()
        {
            MergedRows().Should().Equal((StoredRowItemId, "R1", "Changed"));
        }
    }

    /// <summary>
    /// Two IncludeAll PUTs. The first sends the collection empty, which deletes R1 and keeps the
    /// extension row, now without data. The stored document then omits the extension, so the
    /// stored side reports it absent, though its row still holds the Widget's key. The second PUT
    /// adds R2 and reuses that row rather than inserting the key again.
    /// </summary>
    [TestFixture]
    public class Given_A_Put_That_Empties_The_Collection_Then_A_Put_That_Adds_A_Row
        : ExtensionCollectionInsideUnnamedObjectTests
    {
        private RelationalWriteMergeResult _emptyingPut = null!;
        private RelationalWriteMergeResult _addingPut = null!;

        [SetUp]
        public async Task Setup()
        {
            await ShapeThrough(
                new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                requestBody: """
                {
                  "widgetId": 1,
                  "box": { "label": "Box", "_ext": { "sample": { "detail": { "rows": [] } } } }
                }
                """
            );
            _emptyingPut = Merge();
            ShapeNextPut(
                _emptyingPut,
                """
                {
                  "widgetId": 1,
                  "box": { "label": "Box", "_ext": { "sample": { "detail": { "rows": [{ "rowCode": "R2", "note": "Added" }] } } } }
                }
                """
            );
            _addingPut = Merge();
        }

        [Test]
        public void It_deletes_the_row_and_keeps_the_extension_row_on_the_first_put()
        {
            Statements(_emptyingPut).Should().Equal(("delete-collection", RowsScope));
            ExtensionDocumentIds(_emptyingPut, table => table.CurrentRows).Should().Equal(DocumentId);
            ExtensionDocumentIds(_emptyingPut, table => table.MergedRows).Should().Equal(DocumentId);
        }

        [Test]
        public void It_materializes_the_stored_document_without_the_extension_and_reports_it_absent()
        {
            JsonNode
                .DeepEquals(
                    StoredDocument,
                    JsonNode.Parse("""{ "widgetId": 1, "box": { "label": "Box" } }""")
                )
                .Should()
                .BeTrue(StoredDocument.ToJsonString());
            Context
                .StoredScopeStates.Single(state => state.Address.JsonScope == ExtensionScope)
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisibleAbsent);
        }

        [Test]
        public void It_reuses_the_stored_extension_row_and_inserts_the_added_row_on_the_second_put()
        {
            Statements(_addingPut).Should().Equal(("insert-collection", RowsScope));
            ExtensionDocumentIds(_addingPut, table => table.CurrentRows).Should().Equal(DocumentId);
            ExtensionDocumentIds(_addingPut, table => table.MergedRows).Should().Equal(DocumentId);
            RelationalWriteMergedTableState rowsTable = _addingPut.TablesInDependencyOrder.Single(table =>
                table.TableWritePlan.TableModel.JsonScope.Canonical == RowsScope
            );
            rowsTable.CurrentRows.Should().BeEmpty();
            rowsTable
                .MergedRows.Select(row =>
                    (
                        LiteralOf(rowsTable.TableWritePlan, row, "RowCode"),
                        LiteralOf(rowsTable.TableWritePlan, row, "Note")
                    )
                )
                .Should()
                .Equal(("R2", "Added"));
        }

        /// <summary>
        /// The DocumentId of each of the extension table's <paramref name="rows"/>, current or
        /// merged, in <paramref name="merge"/>.
        /// </summary>
        private static long[] ExtensionDocumentIds(
            RelationalWriteMergeResult merge,
            Func<RelationalWriteMergedTableState, IEnumerable<RelationalWriteMergedTableRow>> rows
        )
        {
            RelationalWriteMergedTableState extensionTable = merge.TablesInDependencyOrder.Single(table =>
                table.TableWritePlan.TableModel.JsonScope.Canonical == ExtensionScope
            );
            return
            [
                .. rows(extensionTable)
                    .Select(row => (long)LiteralOf(extensionTable.TableWritePlan, row, "DocumentId")!),
            ];
        }
    }

    /// <summary>
    /// A root IncludeOnly rule that names only widgetId hides box, which stays out of the
    /// catalog, and the walkers report no row below it. Both sides report the extension hidden,
    /// so the merge keeps the stored row with its stored note.
    /// </summary>
    [TestFixture]
    public class Given_An_IncludeOnly_Rule_That_Hides_The_Object_Around_The_Extension
        : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() =>
            ShapeThrough(
                new ContentTypeDefinition(
                    MemberSelection.IncludeOnly,
                    [new PropertyRule("widgetId")],
                    [],
                    [],
                    []
                )
            );

        [Test]
        public void It_catalogs_neither_the_object_nor_the_detail_object_below_it()
        {
            Catalog
                .Select(scope => scope.JsonScope)
                .Should()
                .NotContain(["$.box", "$.box._ext.sample.detail"]);
        }

        [Test]
        public void It_reports_no_request_item_or_stored_row()
        {
            RequestRows().Should().BeEmpty();
            StoredRows().Should().BeEmpty();
        }

        [Test]
        public void It_keeps_the_stored_row_and_its_note()
        {
            MergedRows().Should().Equal((StoredRowItemId, "R1", "Stored"));
        }
    }

    /// <summary>
    /// A root ExcludeOnly rule that excludes a property named box keeps box out of the catalog,
    /// as it keeps out an object below such an exclusion elsewhere, and the walkers report no row
    /// below it. The shaped request drops box, and neither side reaches the extension, so the
    /// merge leaves the rows table out and issues no statement for the extension: the stored row
    /// stays as it is.
    /// </summary>
    [TestFixture]
    public class Given_An_ExcludeOnly_Rule_That_Lists_A_Property_Named_Like_The_Object
        : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() =>
            ShapeThrough(
                new ContentTypeDefinition(MemberSelection.ExcludeOnly, [new PropertyRule("box")], [], [], [])
            );

        [Test]
        public void It_catalogs_neither_the_object_nor_the_detail_object_below_it()
        {
            Catalog
                .Select(scope => scope.JsonScope)
                .Should()
                .NotContain(["$.box", "$.box._ext.sample.detail"]);
        }

        [Test]
        public void It_reports_no_request_item_or_stored_row()
        {
            RequestRows().Should().BeEmpty();
            StoredRows().Should().BeEmpty();
        }

        /// <summary>
        /// A merge that deleted the extension row would also skip the rows below it, leaving
        /// the rows table out, while the row's foreign key cascaded the delete to R1. So the
        /// merge must leave the rows table out and issue no statement for the extension.
        /// </summary>
        [Test]
        public void It_leaves_the_rows_table_out_of_the_merge_and_the_extension_row_unchanged()
        {
            Context.Request.WritableRequestBody.AsObject().ContainsKey("box").Should().BeFalse();
            RelationalWriteMergeResult merge = Merge();
            merge
                .TablesInDependencyOrder.Select(table => table.TableWritePlan.TableModel.JsonScope.Canonical)
                .Should()
                .NotContain(RowsScope);
            Statements(merge).Should().NotContain(statement => statement.JsonScope == ExtensionScope);
        }
    }
}
