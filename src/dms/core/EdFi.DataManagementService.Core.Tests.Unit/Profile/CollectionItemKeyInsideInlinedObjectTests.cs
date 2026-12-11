// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// A profile whose IncludeOnly things rule lists only thingName, for the Widget of
/// <see cref="InlinedObjectKeyFixture"/>, whose things items are keyed by the schoolReference and
/// the code inside their details object. The profile is loaded as the profile catalog
/// caches it, so it reads and writes the key members inside details, and details' note stays
/// hidden. The scope catalog, request shaping and stored projection are built the way the profile
/// write middleware builds them, from the compiled write plan.
/// </summary>
[TestFixture]
public class Given_A_Profile_That_Leaves_Out_An_Inlined_Object_Holding_An_Item_Key
{
    private const string ProfileXml = """
        <Profile name="Things">
            <Resource name="Widget">
                <ReadContentType memberSelection="IncludeOnly">
                    <Collection name="things" memberSelection="IncludeOnly">
                        <Property name="thingName"/>
                    </Collection>
                </ReadContentType>
                <WriteContentType memberSelection="IncludeOnly">
                    <Collection name="things" memberSelection="IncludeOnly">
                        <Property name="thingName"/>
                    </Collection>
                </WriteContentType>
            </Resource>
        </Profile>
        """;

    private const string StoredBody = """
        {
          "widgetId": 1,
          "things": [
            {
              "thingName": "Stored",
              "details": { "code": "C1", "note": "Stored note", "schoolReference": { "schoolId": 7 } }
            }
          ]
        }
        """;

    private const string RequestBody = """
        {
          "widgetId": 1,
          "things": [
            {
              "thingName": "Sent",
              "details": { "code": "C1", "note": "Sent note", "schoolReference": { "schoolId": 7 } }
            }
          ]
        }
        """;

    private static readonly IReadOnlyList<string> _identityPaths = ["$.widgetId"];

    private IEffectiveApiSchemaProvider _schema = null!;
    private ResourceProfile _resourceProfile = null!;
    private JsonNode _insertSchema = null!;
    private IReadOnlyList<CompiledScopeDescriptor> _catalog = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _schema = InlinedObjectKeyFixture.CreateEffectiveApiSchemaProvider();
        var compiler = InlinedObjectKeyFixture.CreateRuntimeCompiler();
        MappingSet mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);
        ResourceWritePlan writePlan = mappingSet.GetWritePlanOrThrow(InlinedObjectKeyFixture.Widget);

        ProfileDefinitionParseResult parsed = ProfileDefinitionParser.Parse(ProfileXml);
        parsed.IsSuccess.Should().BeTrue(parsed.ErrorMessage);

        // The profile as the profile catalog caches it.
        _resourceProfile = ProfileCollectionItemKeyIncluder
            .Include(
                ProfileExtensionCanonicalizer.Canonicalize(
                    ProfileMemberKindCanonicalizer.Canonicalize(parsed.Definition!, _schema),
                    _schema
                ),
                _schema,
                ProfileCollectionItemKeys.FromModel(mappingSet.Model)
            )
            .Resources[0];

        _insertSchema = _schema
            .Documents.GetCoreProjectSchema()
            .FindResourceSchemaNodeByResourceName(new ResourceName("Widget"))!["jsonSchemaForInsert"]!;
        _catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            writePlan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                _resourceProfile.WriteContentType!,
                writePlan
                    .TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                _insertSchema,
                _identityPaths
            )
        );
    }

    [Test]
    public void It_reads_only_the_key_members_of_the_object()
    {
        JsonNode stored = JsonNode.Parse(StoredBody)!;
        stored["id"] = "00000000-0000-0000-0000-000000000001";
        stored["things"]![0]!["details"]!["schoolReference"]!["link"] = new JsonObject
        {
            ["rel"] = "School",
            ["href"] = "/ed-fi/schools/1",
        };

        JsonNode projected = new ReadableProfileProjector().Project(
            stored,
            _resourceProfile.ReadContentType!,
            new HashSet<string> { "widgetId" }
        );

        JsonNode
            .DeepEquals(
                projected["things"],
                JsonNode.Parse(
                    """
                    [
                      {
                        "thingName": "Stored",
                        "details": {
                          "code": "C1",
                          "schoolReference": {
                            "schoolId": 7,
                            "link": { "rel": "School", "href": "/ed-fi/schools/1" }
                          }
                        }
                      }
                    ]
                    """
                )
            )
            .Should()
            .BeTrue(projected.ToJsonString());
    }

    [Test]
    public void It_writes_only_the_key_members_of_the_object()
    {
        ProfileWritePipelineResult result = ExecuteUpdate();

        result.Failures.Should().BeEmpty();
        JsonNode
            .DeepEquals(
                result.Request!.WritableRequestBody["things"],
                JsonNode.Parse(
                    """
                    [
                      {
                        "thingName": "Sent",
                        "details": { "code": "C1", "schoolReference": { "schoolId": 7 } }
                      }
                    ]
                    """
                )
            )
            .Should()
            .BeTrue(result.Request.WritableRequestBody.ToJsonString());
        result
            .Request.VisibleRequestCollectionItems.Should()
            .ContainSingle()
            .Which.Address.SemanticIdentityInOrder.Select(part => part.Value!.ToJsonString())
            .Should()
            .BeEquivalentTo("\"C1\"", "7");
        ProfileWriteContractValidator
            .ValidateRequestContract(result.Request, _catalog, "Things", "Widget", "PUT", "write")
            .Should()
            .BeEmpty("the backend accepts the details scope that holds the item's key members");
    }

    /// <summary>
    /// The matched item's stored details object is visible with its note hidden, so the backend
    /// keeps the stored note when it merges the write into the stored item, and the backend accepts
    /// the write context.
    /// </summary>
    [Test]
    public void It_reports_the_stored_note_as_hidden_for_the_merge_to_keep()
    {
        ProfileAppliedWriteContext context = ExecuteUpdate().Context!;

        StoredScopeState details = context
            .StoredScopeStates.Should()
            .ContainSingle(state => state.Address.JsonScope == "$.things[*].details")
            .Subject;
        details.Visibility.Should().Be(ProfileVisibilityKind.VisiblePresent);
        details.HiddenMemberPaths.Should().Equal("note");
        JsonNode
            .DeepEquals(
                context.VisibleStoredBody["things"]![0]!["details"],
                JsonNode.Parse("""{ "code": "C1", "schoolReference": { "schoolId": 7 } }""")
            )
            .Should()
            .BeTrue(context.VisibleStoredBody.ToJsonString());
        ProfileWriteContractValidator
            .ValidateWriteContext(context, _catalog, "Things", "Widget", "PUT", "write")
            .Should()
            .BeEmpty();
    }

    /// <summary>
    /// The request item has the stored item's address, keyed by the code and schoolReference
    /// inside details, so the write updates the stored item, and keeps its hidden note, rather
    /// than replacing it with a new item.
    /// </summary>
    [Test]
    public void It_matches_the_request_item_to_the_stored_item()
    {
        ProfileAppliedWriteContext context = ExecuteUpdate().Context!;

        VisibleRequestCollectionItem requestItem = context
            .Request.VisibleRequestCollectionItems.Should()
            .ContainSingle()
            .Subject;
        VisibleStoredCollectionRow storedRow = context
            .VisibleStoredCollectionRows.Should()
            .ContainSingle(row => row.Address.JsonScope == "$.things[*]")
            .Subject;
        CollectionRowAddressComparer
            .Instance.Equals(requestItem.Address, storedRow.Address)
            .Should()
            .BeTrue(
                "the request item {0} matches the stored item {1}",
                string.Join(", ", requestItem.Address.SemanticIdentityInOrder.Select(part => part.Value)),
                string.Join(", ", storedRow.Address.SemanticIdentityInOrder.Select(part => part.Value))
            );
    }

    /// <summary>Runs the write pipeline for a PUT of the request body over the stored body.</summary>
    private ProfileWritePipelineResult ExecuteUpdate() =>
        ProfileWritePipeline.Execute(
            canonicalizedRequestBody: JsonNode.Parse(RequestBody)!,
            writeContentType: _resourceProfile.WriteContentType!,
            resolvedContentType: ProfileContentType.Write,
            scopeCatalog: _catalog,
            storedDocument: JsonNode.Parse(StoredBody),
            isCreate: false,
            profileName: "Things",
            resourceName: "Widget",
            method: "PUT",
            operation: "write",
            effectiveSchemaRequiredMembersByScope: EffectiveSchemaRequiredMembersBuilder.Build(
                _insertSchema,
                _catalog
            ),
            deferCreatabilityViolations: true,
            resourceIdentityJsonPaths: _identityPaths
        );
}
