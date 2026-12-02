// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// A PUT that resubmits the stored parent of <c>$.parents[*].detail.children[*]</c> without its
/// <c>detail</c> object. The scope catalog, request shaping and stored projection are built the
/// way the profile write middleware and its stored-state projection build them, then the backend
/// flattens the shaped request and merges it with the stored rows. The resource is read back by
/// reconstituting the rows the write would persist.
/// </summary>
public abstract class CollectionInsideUnnamedObjectMergeTests
{
    private const string ProfileName = "TestProfile";
    private const string ResourceName = "NestedTest";
    private const long DocumentId = 345L;
    private const long ParentAItemId = 100L;

    private const string InsertSchema = """
        {
          "type": "object",
          "properties": {
            "parents": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "identityField0": { "type": "string" },
                  "detail": {
                    "type": "object",
                    "properties": {
                      "children": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": { "identityField0": { "type": "string" } },
                          "required": ["identityField0"]
                        }
                      }
                    }
                  }
                },
                "required": ["identityField0"]
              }
            }
          }
        }
        """;

    private const string RequestBody = """
        { "parents": [{ "identityField0": "A" }] }
        """;

    private const string StoredBody = """
        {
          "parents": [
            {
              "identityField0": "A",
              "detail": { "children": [{ "identityField0": "A1" }, { "identityField0": "A2" }] }
            }
          ]
        }
        """;

    private ResourceWritePlan _plan = null!;
    private IReadOnlyList<CompiledScopeDescriptor> _catalog = null!;
    private ProfileMergeOutcome _outcome;

    protected void MergeThrough(ContentTypeDefinition writeContentType)
    {
        var (plan, parentsPlan, childrenPlan) =
            NestedCollectionWritePlans.BuildRootParentsAndDetailChildrenPlan();
        _plan = plan;
        JsonNode insertSchema = JsonNode.Parse(InsertSchema)!;

        _catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            plan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                writeContentType,
                plan.TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                insertSchema,
                []
            )
        );
        IReadOnlyDictionary<string, IReadOnlyList<string>> requiredMembersByScope =
            EffectiveSchemaRequiredMembersBuilder.Build(insertSchema, _catalog);

        ProfileAppliedWriteRequest request = ExecutePipeline(
            writeContentType,
            JsonNode.Parse(RequestBody)!,
            storedDocument: null,
            requiredMembersByScope
        ).Request!;
        ProfileAppliedWriteContext context = ExecutePipeline(
            writeContentType,
            request.WritableRequestBody,
            JsonNode.Parse(StoredBody),
            requiredMembersByScope
        ).Context!;
        ProfileWriteContractValidator
            .ValidateWriteContext(context, _catalog, ProfileName, ResourceName, "PUT", "write")
            .Should()
            .BeEmpty();

        ResolvedReferenceSet resolvedReferences = ResolvedReferenceSets.Create();
        FlattenedWriteSet flattened = new RelationalWriteFlattener().Flatten(
            new FlatteningInput(
                RelationalWriteOperationKind.Put,
                new RelationalWriteTargetContext.ExistingDocument(
                    DocumentId,
                    new DocumentUuid(Guid.NewGuid())
                ),
                plan,
                context.Request.WritableRequestBody,
                resolvedReferences,
                emitEmptyExtensionBuffers: true,
                deferRootNonNullableKeyUnificationCheck: true
            )
        );

        _outcome = new RelationalWriteProfileMergeSynthesizer(
            new ProfileRootTableBindingClassifier(),
            new ProfileRootKeyUnificationResolver(),
            new ProfileSeparateTableBindingClassifier(),
            new ProfileSeparateTableKeyUnificationResolver(),
            new ProfileSeparateTableMergeDecider()
        ).Synthesize(
            new RelationalWriteProfileMergeRequest(
                plan,
                flattened,
                context.Request.WritableRequestBody,
                StoredRows(plan.TablePlansInDependencyOrder[0], parentsPlan, childrenPlan),
                context.Request,
                context,
                resolvedReferences
            )
        );
    }

    /// <summary>
    /// Reads the resource back from the rows the write would persist, through the same table
    /// models and keys.
    /// </summary>
    protected JsonNode ReadBack()
    {
        _outcome.MergeResult.Should().NotBeNull();
        var readPlan = new ResourceReadPlan(
            _plan.Model,
            KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql),
            _plan.TablePlansInDependencyOrder.Select(table => new TableReadPlan(
                table.TableModel,
                "SELECT 1"
            )),
            [],
            []
        );
        return DocumentReconstituter.Reconstitute(
            DocumentId,
            readPlan,
            [
                .. _outcome.MergeResult!.TablesInDependencyOrder.Select(table => new HydratedTableRows(
                    table.TableWritePlan.TableModel,
                    [.. table.MergedRows.Select(row => PersistedRow(table.TableWritePlan, row))]
                )),
            ],
            new Dictionary<int, string>()
        );
    }

    /// <summary>
    /// Places each merged binding value at its column, as the table stores it.
    /// </summary>
    private static object?[] PersistedRow(TableWritePlan tablePlan, RelationalWriteMergedTableRow row)
    {
        List<DbColumnName> columnNames =
        [
            .. tablePlan.TableModel.Columns.Select(column => column.ColumnName),
        ];
        var values = new object?[columnNames.Count];
        for (int binding = 0; binding < tablePlan.ColumnBindings.Length; binding++)
        {
            values[columnNames.IndexOf(tablePlan.ColumnBindings[binding].Column.ColumnName)] = (
                (FlattenedWriteValue.Literal)row.Values[binding]
            ).Value;
        }

        return values;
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
            scopeCatalog: _catalog,
            storedDocument: storedDocument,
            isCreate: false,
            profileName: ProfileName,
            resourceName: ResourceName,
            method: "PUT",
            operation: "update",
            effectiveSchemaRequiredMembersByScope: requiredMembersByScope,
            deferCreatabilityViolations: true,
            resourceIdentityJsonPaths: []
        );

    /// <summary>
    /// The stored rows of <see cref="StoredBody"/>: parent A with children A1 and A2.
    /// </summary>
    private static RelationalWriteCurrentState StoredRows(
        TableWritePlan rootPlan,
        TableWritePlan parentsPlan,
        TableWritePlan childrenPlan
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
                new HydratedTableRows(
                    rootPlan.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    parentsPlan.TableModel,
                    [
                        [ParentAItemId, DocumentId, 1, "A"],
                    ]
                ),
                new HydratedTableRows(
                    childrenPlan.TableModel,
                    [
                        [1001L, ParentAItemId, 1, "A1", DocumentId],
                        [1002L, ParentAItemId, 2, "A2", DocumentId],
                    ]
                ),
            ],
            []
        );

    /// <summary>
    /// The root ExcludeOnly rule excludes a property named parents, which the navigator does not
    /// apply to the parents collection, so the matched parent stays visible. The inferred detail
    /// scope must not cross that exclusion: the children inside the omitted detail object stay
    /// unreported, and the merge keeps them.
    /// </summary>
    [TestFixture]
    public class Given_A_Property_Exclusion_Above_An_Unnamed_Object_Holding_A_Collection
        : CollectionInsideUnnamedObjectMergeTests
    {
        [SetUp]
        public void Setup()
        {
            MergeThrough(
                new ContentTypeDefinition(
                    MemberSelection.ExcludeOnly,
                    [new PropertyRule("parents")],
                    [],
                    [],
                    []
                )
            );
        }

        [Test]
        public void It_does_not_catalog_the_object_below_the_exclusion()
        {
            _catalog
                .Select(scope => scope.JsonScope)
                .Should()
                .NotContain(NestedCollectionWritePlans.DetailScope);
        }

        [Test]
        public void It_keeps_the_stored_children_of_a_matched_parent_that_omits_the_object()
        {
            JsonNode
                .DeepEquals(
                    ReadBack(),
                    JsonNode.Parse(
                        """
                        {
                          "parents": [
                            {
                              "identityField0": "A",
                              "detail": { "children": [{ "identityField0": "A1" }, { "identityField0": "A2" }] }
                            }
                          ]
                        }
                        """
                    )
                )
                .Should()
                .BeTrue(ReadBack().ToJsonString());
        }
    }

    /// <summary>
    /// Control: with no exclusion on the path, detail is visible, so omitting it from the matched
    /// parent deletes the children inside it.
    /// </summary>
    [TestFixture]
    public class Given_No_Exclusion_Above_An_Unnamed_Object_Holding_A_Collection
        : CollectionInsideUnnamedObjectMergeTests
    {
        [SetUp]
        public void Setup()
        {
            MergeThrough(new ContentTypeDefinition(MemberSelection.ExcludeOnly, [], [], [], []));
        }

        [Test]
        public void It_deletes_the_stored_children_of_a_matched_parent_that_omits_the_object()
        {
            JsonNode
                .DeepEquals(ReadBack(), JsonNode.Parse("""{ "parents": [{ "identityField0": "A" }] }"""))
                .Should()
                .BeTrue(ReadBack().ToJsonString());
        }
    }
}
