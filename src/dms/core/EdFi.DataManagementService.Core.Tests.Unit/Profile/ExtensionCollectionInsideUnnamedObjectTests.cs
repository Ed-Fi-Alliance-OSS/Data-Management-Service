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

    /// <summary>
    /// The member box of the Widget, with <paramref name="requiredMembers"/>, such as
    /// <c>, "required": ["label"]</c>, following the members of box.
    /// </summary>
    private static string Box(string requiredMembers) => $$"""
        "box": { "type": "object", "properties": {
          "label": { "type": "string", "maxLength": 20 } }{{requiredMembers}} }
        """;

    /// <summary>
    /// The core project schema, with <paramref name="objectMember"/>, the object that holds the
    /// Sample extension or its enclosing object, after widgetId.
    /// </summary>
    private static string CoreProjectSchema(string objectMember) => $$"""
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
                    {{objectMember}}
                  },
                  "required": ["widgetId"]
                }
              }
            }
          }
        }
        """;

    /// <summary>
    /// The Sample extension project schema, with <paramref name="sampleScalars"/>, such as
    /// <c>"code": { "type": "string" }, </c>, before the detail object of the extension, which
    /// sits inside the object at <paramref name="objectPath"/>, such as <c>outer.box</c>.
    /// </summary>
    private static string SampleProjectSchema(string sampleScalars, string objectPath = "box")
    {
        string sample = $$"""
            "sample": { "type": "object", "properties": {
              {{sampleScalars}}"detail": { "type": "object", "properties": {
                "rows": { "type": "array", "items": { "type": "object", "properties": {
                  "rowCode": { "type": "string", "maxLength": 20 },
                  "note": { "type": "string", "maxLength": 20 } },
                  "required": ["rowCode"] } } } } } }
            """;

        // Each object on the path, from the innermost out, wraps the members found so far.
        string objectMember = objectPath
            .Split('.')
            .Reverse()
            .Aggregate(
                $$"""
                "_ext": { "type": "object", "properties": { {{sample}} } }
                """,
                (members, objectName) => $$"""
                    "{{objectName}}": { "type": "object", "properties": { {{members}} } }
                    """
            );

        return $$"""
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
                      { "basePath": "$.{{objectPath}}._ext.sample.detail.rows[*]", "paths": ["$.rowCode"] }
                    ],
                    "identityJsonPaths": [],
                    "documentPathsMapping": {},
                    "commonExtensionOverrides": [
                      { "insertionLocations": ["$.properties.{{objectPath.Replace(".", ".properties.")}}"],
                        "schemaFragment": { "type": "object", "properties": { {{sample}} } } }
                    ],
                    "jsonSchemaForInsert": {
                      "type": "object",
                      "properties": { {{objectMember}} }
                    }
                  }
                }
              }
            }
            """;
    }

    public static readonly CompiledProfileSchema Schema = new(
        CoreProjectSchema(Box("")),
        SampleProjectSchema("")
    );

    /// <summary>
    /// The Widget with a box whose schema requires label, and a Sample extension that also holds
    /// the scalar <c>code</c>, so the extension can hold data without a row of the collection.
    /// </summary>
    public static readonly CompiledProfileSchema SchemaRequiringLabel = new(
        CoreProjectSchema(Box(", \"required\": [\"label\"]")),
        SampleProjectSchema("\"code\": { \"type\": \"string\", \"maxLength\": 20 }, ")
    );

    /// <summary>
    /// The Widget with an object outer whose schema requires label and that holds box, an object
    /// with no members of its own. The Sample extension, which also holds the scalar <c>code</c>,
    /// sits inside box at <c>$.outer.box._ext.sample</c>.
    /// </summary>
    public static readonly CompiledProfileSchema SchemaWithBoxInsideOuter = new(
        CoreProjectSchema(
            """
            "outer": { "type": "object", "properties": {
              "label": { "type": "string", "maxLength": 20 },
              "box": { "type": "object", "properties": {} } },
              "required": ["label"] }
            """
        ),
        SampleProjectSchema("\"code\": { \"type\": \"string\", \"maxLength\": 20 }, ", "outer.box")
    );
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
    private IReadOnlyDictionary<string, IReadOnlySet<string>> _requiredMemberPathsByTableScope = null!;
    private RelationalWriteCurrentState _storedState = null!;
    private string _rowsScope = RowsScope;

    protected IReadOnlyList<CompiledScopeDescriptor> Catalog { get; private set; } = null!;
    protected ProfileAppliedWriteContext Context { get; private set; } = null!;
    protected JsonNode StoredDocument { get; private set; } = null!;

    /// <summary>
    /// Compiles <paramref name="schema"/>, by default the reproduction's schema, stores the Widget's
    /// rows (see <see cref="StoredState"/>), and shapes <paramref name="requestBody"/> against them.
    /// A schema that places the Sample extension elsewhere names its scope in
    /// <paramref name="extensionScope"/>, and the label of the object that holds it in
    /// <paramref name="labelPath"/>.
    /// </summary>
    private protected async Task ShapeThrough(
        ContentTypeDefinition writeContentType,
        string? storedLabel = "Box",
        string requestBody = RequestBody,
        CompiledProfileSchema? schema = null,
        string? storedExtensionCode = null,
        bool storesRow = true,
        string extensionScope = ExtensionScope,
        string labelPath = "$.box.label"
    )
    {
        schema ??= ExtensionCollectionInsideUnnamedObjectFixture.Schema;
        _rowsScope = $"{extensionScope}.detail.rows[*]";
        var compiler = schema.CreateRuntimeCompiler();
        MappingSet mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);
        _dialect = mappingSet.Key.Dialect;
        _plan = mappingSet.GetWritePlanOrThrow(ExtensionCollectionInsideUnnamedObjectFixture.Widget);
        _readPlan = mappingSet.GetReadPlanOrThrow(ExtensionCollectionInsideUnnamedObjectFixture.Widget);
        _writeContentType = writeContentType;
        _storedState = StoredState(
            _readPlan,
            extensionScope,
            _rowsScope,
            labelPath,
            storedLabel,
            storedExtensionCode,
            storesRow
        );
        JsonNode insertSchema = schema
            .CreateEffectiveApiSchemaProvider()
            .Documents.GetCoreProjectSchema()
            .FindResourceSchemaNodeByResourceName(new ResourceName(ResourceName))!["jsonSchemaForInsert"]!;

        HashSet<string> tableScopes =
        [
            .. _plan.TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical),
        ];
        Catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            _plan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                writeContentType,
                tableScopes,
                insertSchema,
                _identityJsonPaths
            )
        );
        _requiredMembersByScope = EffectiveSchemaRequiredMembersBuilder.Build(insertSchema, Catalog);
        _requiredMemberPathsByTableScope =
            EffectiveSchemaRequiredMembersBuilder.BuildRequiredMemberPathsByTableScope(
                insertSchema,
                tableScopes
            );
        Shape(requestBody);
    }

    /// <summary>
    /// Stores the rows <paramref name="previousPut"/> leaves, as the write persists them and the
    /// next PUT hydrates them, then shapes <paramref name="requestBody"/> against them. A table the
    /// merge leaves out keeps its stored rows.
    /// </summary>
    private protected void ShapeNextPut(RelationalWriteMergeResult previousPut, string requestBody)
    {
        StoreRowsAfter(previousPut);
        Shape(requestBody);
    }

    /// <summary>
    /// Stores the rows <paramref name="put"/> leaves, then returns the document an unprofiled GET
    /// reads from them: the stored document the compiled read plan materializes, without the API
    /// metadata.
    /// </summary>
    private protected JsonNode ReadBack(RelationalWriteMergeResult put)
    {
        StoreRowsAfter(put);
        return MaterializeStoredDocument(_readPlan);
    }

    /// <summary>
    /// Replaces <see cref="_storedState"/> with the rows <paramref name="put"/> leaves, as the
    /// write persists them and the next read hydrates them.
    /// </summary>
    private void StoreRowsAfter(RelationalWriteMergeResult put)
    {
        _storedState = _storedState with
        {
            TableRowsInDependencyOrder =
            [
                .. _storedState.TableRowsInDependencyOrder.Select(stored => RowsAfter(stored, put)),
            ],
        };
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
                .Where(address => address.JsonScope == _rowsScope),
        ];

    protected CollectionRowAddress[] StoredRows() =>
        [
            .. Context
                .VisibleStoredCollectionRows.Select(row => row.Address)
                .Where(address => address.JsonScope == _rowsScope),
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
                table.TableWritePlan.TableModel.JsonScope.Canonical == _rowsScope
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
            {
                RequiredMemberPathsByTableScope = _requiredMemberPathsByTableScope,
            }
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

    /// <summary>
    /// The number of stored rows of the table at <paramref name="jsonScope"/>.
    /// </summary>
    private protected int StoredRowCount(string jsonScope) =>
        _storedState
            .TableRowsInDependencyOrder.Single(stored => stored.TableModel.JsonScope.Canonical == jsonScope)
            .Rows.Count;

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
    /// <paramref name="label"/> at <paramref name="labelPath"/>, its Sample extension row at
    /// <paramref name="extensionScope"/>, with <paramref name="extensionCode"/> when it is not
    /// null, and, when <paramref name="storesRow"/>, row R1 of <paramref name="rowsScope"/> with
    /// the stored note.
    /// </summary>
    private static RelationalWriteCurrentState StoredState(
        ResourceReadPlan readPlan,
        string extensionScope,
        string rowsScope,
        string labelPath,
        string? label,
        string? extensionCode,
        bool storesRow
    ) =>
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
                    (
                        TableModel(readPlan, "$")
                            .Columns.Single(column => column.SourceJsonPath?.Canonical == labelPath)
                            .ColumnName.Value,
                        label
                    ),
                    ("WidgetId", 1)
                ),
                StoredTableRow(
                    readPlan,
                    extensionScope,
                    extensionCode is null
                        ? [("DocumentId", DocumentId)]
                        : [("DocumentId", DocumentId), ("Code", extensionCode)]
                ),
                storesRow
                    ? StoredTableRow(
                        readPlan,
                        rowsScope,
                        ("CollectionItemId", StoredRowItemId),
                        ("Ordinal", 1),
                        ("Widget_DocumentId", DocumentId),
                        ("Note", "Stored"),
                        ("RowCode", "R1")
                    )
                    : new HydratedTableRows(TableModel(readPlan, rowsScope), []),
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
        DbTableModel table = TableModel(readPlan, jsonScope);
        List<string> columnNames = [.. table.Columns.Select(column => column.ColumnName.Value)];
        var row = new object?[columnNames.Count];
        foreach ((string column, object? value) in values)
        {
            row[columnNames.IndexOf(column)] = value;
        }

        return new HydratedTableRows(table, [row]);
    }

    private static DbTableModel TableModel(ResourceReadPlan readPlan, string jsonScope) =>
        readPlan
            .TablePlansInDependencyOrder.Single(tablePlan =>
                tablePlan.TableModel.JsonScope.Canonical == jsonScope
            )
            .TableModel;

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
                storedLabel: null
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

    /// <summary>
    /// The stored data of the Sample extension inside box that the profile of
    /// <see cref="ShapeOmittedObject"/> hides: the whole extension, only its code, or nothing.
    /// </summary>
    public enum HiddenExtensionData
    {
        WholeExtension,
        Code,
        None,
    }

    /// <summary>
    /// Shapes a PUT that omits box, of the Widget whose box requires label, under a box rule
    /// that shows only label and hides <paramref name="hiddenData"/>. The Sample extension row
    /// stores <paramref name="storedExtensionCode"/> and no row of its collection.
    /// </summary>
    private protected Task ShapeOmittedObject(HiddenExtensionData hiddenData, string? storedExtensionCode) =>
        ShapeThrough(
            new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [
                    new ObjectRule(
                        "box",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("label")],
                        null,
                        null,
                        hiddenData switch
                        {
                            HiddenExtensionData.Code =>
                            [
                                new ExtensionRule(
                                    "sample",
                                    MemberSelection.ExcludeOnly,
                                    null,
                                    [new PropertyRule("code")],
                                    null,
                                    null
                                ),
                            ],
                            HiddenExtensionData.None =>
                            [
                                new ExtensionRule(
                                    "sample",
                                    MemberSelection.IncludeAll,
                                    null,
                                    null,
                                    null,
                                    null
                                ),
                            ],
                            _ => null,
                        }
                    ),
                ],
                [],
                []
            ),
            requestBody: """{ "widgetId": 1 }""",
            schema: ExtensionCollectionInsideUnnamedObjectFixture.SchemaRequiringLabel,
            storedExtensionCode: storedExtensionCode,
            storesRow: false
        );

    /// <summary>
    /// A box whose schema requires label, under a profile that shows label and hides the code
    /// stored in the Sample extension inside box, by hiding the extension or only its code. The
    /// collection under the extension has no row. A PUT that omits box clears what the profile
    /// shows of it, but the merge keeps the hidden code, so readback still builds box around the
    /// extension, and box must keep the label its schema requires.
    /// </summary>
    [TestFixture(HiddenExtensionData.WholeExtension)]
    [TestFixture(HiddenExtensionData.Code)]
    public class Given_A_Put_That_Omits_An_Object_Whose_Extension_Keeps_Hidden_Data(
        HiddenExtensionData hiddenData
    ) : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() => ShapeOmittedObject(hiddenData, storedExtensionCode: "Kept");

        [Test]
        public void It_reports_the_object_omitted_and_the_stored_code_hidden()
        {
            JsonNode
                .DeepEquals(
                    StoredDocument,
                    JsonNode.Parse(
                        """{ "widgetId": 1, "box": { "label": "Box", "_ext": { "sample": { "code": "Kept" } } } }"""
                    )
                )
                .Should()
                .BeTrue(StoredDocument.ToJsonString());
            Context
                .Request.RequestScopeStates.Single(state => state.Address.JsonScope == "$.box")
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisibleAbsent);
            Context
                .StoredScopeStates.Single(state => state.Address.JsonScope == "$.box")
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisiblePresent);
            StoredScopeState extension = Context.StoredScopeStates.Single(state =>
                state.Address.JsonScope == ExtensionScope
            );
            if (hiddenData is HiddenExtensionData.WholeExtension)
            {
                extension.Visibility.Should().Be(ProfileVisibilityKind.Hidden);
            }
            else
            {
                extension.Visibility.Should().Be(ProfileVisibilityKind.VisiblePresent);
                extension.HiddenMemberPaths.Should().Equal("code");
            }
        }

        [Test]
        public void It_reads_back_the_object_with_its_label_and_the_extension_code()
        {
            JsonNode document = ReadBack(Merge());

            JsonNode
                .DeepEquals(
                    document,
                    JsonNode.Parse(
                        """{ "widgetId": 1, "box": { "label": "Box", "_ext": { "sample": { "code": "Kept" } } } }"""
                    )
                )
                .Should()
                .BeTrue(document.ToJsonString());
        }
    }

    /// <summary>
    /// The same PUT against a Sample extension row that holds only the Widget's key, so the
    /// stored document leaves the extension out of box. Nothing hidden keeps box, so the merge
    /// clears label, and readback leaves box out although the extension row remains.
    /// </summary>
    [TestFixture(HiddenExtensionData.WholeExtension)]
    [TestFixture(HiddenExtensionData.Code)]
    public class Given_A_Put_That_Omits_An_Object_Whose_Extension_Row_Holds_Only_Its_Key(
        HiddenExtensionData hiddenData
    ) : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() => ShapeOmittedObject(hiddenData, storedExtensionCode: null);

        [Test]
        public void It_reads_back_the_document_without_the_object()
        {
            JsonNode
                .DeepEquals(
                    StoredDocument,
                    JsonNode.Parse("""{ "widgetId": 1, "box": { "label": "Box" } }""")
                )
                .Should()
                .BeTrue(StoredDocument.ToJsonString());

            JsonNode document = ReadBack(Merge());

            StoredRowCount(ExtensionScope).Should().Be(1);
            JsonNode
                .DeepEquals(document, JsonNode.Parse("""{ "widgetId": 1 }"""))
                .Should()
                .BeTrue(document.ToJsonString());
        }
    }

    /// <summary>
    /// The same PUT under a profile that shows all of the Sample extension, whose row stores a
    /// code. Nothing hidden keeps the extension or box, so the merge deletes the extension row
    /// and clears label, and readback leaves box out.
    /// </summary>
    [TestFixture]
    public class Given_A_Put_That_Omits_An_Object_Whose_Extension_Holds_Only_Visible_Data
        : ExtensionCollectionInsideUnnamedObjectTests
    {
        [SetUp]
        public Task Setup() => ShapeOmittedObject(HiddenExtensionData.None, storedExtensionCode: "Shown");

        [Test]
        public void It_deletes_the_extension_row_and_reads_back_the_document_without_the_object()
        {
            Context
                .StoredScopeStates.Single(state => state.Address.JsonScope == ExtensionScope)
                .Should()
                .Match<StoredScopeState>(state =>
                    state.Visibility == ProfileVisibilityKind.VisiblePresent
                    && state.HiddenMemberPaths.IsEmpty
                );

            JsonNode document = ReadBack(Merge());

            StoredRowCount(ExtensionScope).Should().Be(0);
            JsonNode
                .DeepEquals(document, JsonNode.Parse("""{ "widgetId": 1 }"""))
                .Should()
                .BeTrue(document.ToJsonString());
        }
    }

    /// <summary>
    /// A Widget whose outer requires label and holds box, which holds the Sample extension, under
    /// an outer rule that excludes box. Neither walker reaches the extension, so both sides report
    /// it absent, and the merge leaves its row and stored code unchanged. A PUT that omits outer
    /// clears what the profile shows of it, but readback still builds outer around the
    /// extension, so outer must keep the label its schema requires.
    /// </summary>
    [TestFixture]
    public class Given_A_Put_That_Omits_An_Object_Whose_Excluded_Member_Holds_An_Extension_With_Data
        : ExtensionCollectionInsideUnnamedObjectTests
    {
        private const string NestedExtensionScope = "$.outer.box._ext.sample";

        [SetUp]
        public Task Setup() =>
            ShapeThrough(
                new ContentTypeDefinition(
                    MemberSelection.IncludeAll,
                    [],
                    [
                        new ObjectRule(
                            "outer",
                            MemberSelection.ExcludeOnly,
                            null,
                            [new PropertyRule("box")],
                            null,
                            null,
                            null
                        ),
                    ],
                    [],
                    []
                ),
                storedLabel: "Outer",
                requestBody: """{ "widgetId": 1 }""",
                schema: ExtensionCollectionInsideUnnamedObjectFixture.SchemaWithBoxInsideOuter,
                storedExtensionCode: "Kept",
                storesRow: false,
                extensionScope: NestedExtensionScope,
                labelPath: "$.outer.label"
            );

        [Test]
        public void It_reports_the_object_omitted_and_the_extension_absent_on_both_sides()
        {
            JsonNode
                .DeepEquals(
                    StoredDocument,
                    JsonNode.Parse(
                        """{ "widgetId": 1, "outer": { "label": "Outer", "box": { "_ext": { "sample": { "code": "Kept" } } } } }"""
                    )
                )
                .Should()
                .BeTrue(StoredDocument.ToJsonString());
            Context
                .Request.RequestScopeStates.Single(state => state.Address.JsonScope == "$.outer")
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisibleAbsent);
            Context
                .StoredScopeStates.Single(state => state.Address.JsonScope == "$.outer")
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisiblePresent);
            Context
                .Request.RequestScopeStates.Single(state => state.Address.JsonScope == NestedExtensionScope)
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisibleAbsent);
            Context
                .StoredScopeStates.Single(state => state.Address.JsonScope == NestedExtensionScope)
                .Visibility.Should()
                .Be(ProfileVisibilityKind.VisibleAbsent);
        }

        [Test]
        public void It_reads_back_the_object_with_its_label_and_the_extension_code()
        {
            JsonNode document = ReadBack(Merge());

            JsonNode
                .DeepEquals(
                    document,
                    JsonNode.Parse(
                        """{ "widgetId": 1, "outer": { "label": "Outer", "box": { "_ext": { "sample": { "code": "Kept" } } } } }"""
                    )
                )
                .Should()
                .BeTrue(document.ToJsonString());
        }
    }
}
