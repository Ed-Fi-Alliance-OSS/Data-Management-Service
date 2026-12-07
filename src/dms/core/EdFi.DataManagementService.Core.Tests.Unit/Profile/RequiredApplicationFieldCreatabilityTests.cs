// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Validation;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// An Enrollment whose entries items are keyed by entryCode and require an application createDate,
/// and whose sessions items are keyed by sessionCode and require a term object, which requires a
/// beginDate. The writable profile's IncludeOnly entries and sessions rules list only each item's
/// key and note, so they hide each entry's createDate and each session's term. Request validation
/// lets a request omit the createDate, and the beginDate inside the term, which it still requires,
/// so the creation check must refuse a new item that would lack them. The pipeline runs as the
/// profile write middleware runs it, deferring creatability failures: the backend refuses a new
/// item marked not creatable with data-policy-enforced.
/// </summary>
[TestFixture]
public class Given_A_Profile_That_Hides_Required_Application_Fields_Of_Collection_Items
{
    private const string ProfileName = "Item-Notes";
    private static readonly QualifiedResourceName _resource = new("Ed-Fi", "Enrollment");
    private static readonly IReadOnlyList<string> _identityPaths = ["$.enrollmentId"];

    private static readonly ContentTypeDefinition _writeRules = new(
        MemberSelection: MemberSelection.IncludeAll,
        Properties: [],
        Objects: [],
        Collections: [ItemRule("entries", "entryCode"), ItemRule("sessions", "sessionCode")],
        Extensions: []
    );

    private const string StoredEnrollment = """
        {
          "enrollmentId": "E1",
          "entries": [ { "entryCode": "Old", "createDate": "2026-01-05", "note": "stored" } ],
          "sessions": [ { "sessionCode": "Fall", "term": { "beginDate": "2026-08-20" }, "note": "stored" } ]
        }
        """;

    private const string NewItems = """
        {
          "enrollmentId": "E1",
          "entries": [ { "entryCode": "New", "note": "added" } ],
          "sessions": [ { "sessionCode": "Spring", "term": {}, "note": "added" } ]
        }
        """;

    private IEffectiveApiSchemaProvider _schema = null!;
    private MappingSet _mappingSet = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _schema = Schema.CreateEffectiveApiSchemaProvider();
        var compiler = Schema.CreateRuntimeCompiler();
        _mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);
    }

    [TestCase(false, TestName = "It_refuses_a_new_entry_on_create_whose_required_date_the_profile_hides")]
    [TestCase(true, TestName = "It_refuses_a_new_entry_on_update_whose_required_date_the_profile_hides")]
    public void It_refuses_a_new_entry_whose_required_date_the_profile_hides(bool update)
    {
        ProfileWritePipelineResult result = Write(
            """{ "enrollmentId": "E1", "entries": [ { "entryCode": "New", "note": "added" } ] }""",
            update ? StoredEnrollment : null
        );

        NewItemRefusal(result).Should().Be(("$.entries[*]", "New", "createDate"));
    }

    [Test]
    public void It_updates_a_stored_entry_whose_required_date_the_profile_hides()
    {
        ProfileWritePipelineResult result = Write(
            """{ "enrollmentId": "E1", "entries": [ { "entryCode": "Old", "note": "changed" } ] }""",
            StoredEnrollment
        );

        result.Failures.Should().BeEmpty();
        result.DeferredFailures.Should().BeEmpty();
        VisibleRequestCollectionItem item = result
            .Request!.VisibleRequestCollectionItems.Should()
            .ContainSingle()
            .Subject;
        item.Creatable.Should().BeFalse("the item updates the stored entry its key matches");
        result
            .Context!.VisibleStoredCollectionRows.Should()
            .ContainSingle(row => CollectionRowAddressComparer.Instance.Equals(row.Address, item.Address))
            .Which.HiddenMemberPaths.Should()
            .Equal("createDate");
    }

    [Test]
    public void It_refuses_a_new_session_whose_required_term_object_the_profile_hides()
    {
        ProfileWritePipelineResult result = Write(
            """{ "enrollmentId": "E1", "sessions": [ { "sessionCode": "Spring", "term": {}, "note": "added" } ] }""",
            StoredEnrollment
        );

        NewItemRefusal(result).Should().Be(("$.sessions[*]", "Spring", "term"));
    }

    [Test]
    public void It_lets_a_request_omit_the_required_fields_the_profile_hides()
    {
        Validate(NewItems, _writeRules).Should().BeEmpty();
    }

    [Test]
    public void It_requires_those_fields_without_the_profile()
    {
        Validate(NewItems, writeContentType: null)
            .Keys.Should()
            .BeEquivalentTo(
                ["$.0.createDate", "$.term.beginDate"],
                "each item requires its date, and its term requires a beginDate, without the profile"
            );
    }

    /// <summary>
    /// The scope, item key and hidden members of the one deferred category-4 refusal of a new item,
    /// after checking that the request's one item is marked not creatable.
    /// </summary>
    private static (string JsonScope, string ItemKey, string HiddenMembers) NewItemRefusal(
        ProfileWritePipelineResult result
    )
    {
        result.Failures.Should().BeEmpty("creatability failures are deferred");
        result
            .Request!.VisibleRequestCollectionItems.Should()
            .ContainSingle()
            .Which.Creatable.Should()
            .BeFalse("a new item the profile cannot create is marked not creatable");

        VisibleScopeOrItemInsertRejectedWhenNonCreatableCreatabilityViolationFailure failure = result
            .DeferredFailures.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<VisibleScopeOrItemInsertRejectedWhenNonCreatableCreatabilityViolationFailure>()
            .Subject;
        failure.Category.Should().Be(ProfileFailureCategory.CreatabilityViolation);

        return (
            failure.JsonScope,
            failure
                .Diagnostics.OfType<ProfileFailureDiagnostic.CollectionRow>()
                .Single()
                .Address.SemanticIdentityInOrder.Single()
                .Value!.GetValue<string>(),
            string.Join(",", failure.HiddenCreationRequiredMemberPaths)
        );
    }

    private ProfileWritePipelineResult Write(string requestBody, string? storedDocument)
    {
        ResourceWritePlan writePlan = _mappingSet.GetWritePlanOrThrow(_resource);
        JsonNode insertSchema = ResourceSchemaNode()["jsonSchemaForInsert"]!;
        IReadOnlyList<CompiledScopeDescriptor> catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            writePlan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                _writeRules,
                writePlan
                    .TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                insertSchema,
                _identityPaths
            )
        );
        bool isCreate = storedDocument is null;

        return ProfileWritePipeline.Execute(
            canonicalizedRequestBody: JsonNode.Parse(requestBody)!,
            writeContentType: _writeRules,
            resolvedContentType: ProfileContentType.Write,
            scopeCatalog: catalog,
            storedDocument: storedDocument is null ? null : JsonNode.Parse(storedDocument),
            isCreate: isCreate,
            profileName: ProfileName,
            resourceName: _resource.ResourceName,
            method: isCreate ? "POST" : "PUT",
            operation: "write",
            effectiveSchemaRequiredMembersByScope: EffectiveSchemaRequiredMembersBuilder.Build(
                insertSchema,
                catalog
            ),
            deferCreatabilityViolations: true,
            resourceIdentityJsonPaths: _identityPaths
        );
    }

    private Dictionary<string, string[]> Validate(string body, ContentTypeDefinition? writeContentType)
    {
        var requestInfo = new RequestInfo(
            new FrontendRequest(
                Path: "ed-fi/enrollments",
                Body: null,
                Form: null,
                Headers: [],
                QueryParameters: [],
                TraceId: new TraceId("trace"),
                RouteQualifiers: []
            ),
            RequestMethod.POST,
            No.ServiceProvider
        )
        {
            ApiSchemaDocuments = _schema.Documents,
            ParsedBody = JsonNode.Parse(body)!,
            ProjectSchema = _schema.Documents.GetCoreProjectSchema(),
            ResourceSchema = new ResourceSchema(ResourceSchemaNode()),
        };

        if (writeContentType is not null)
        {
            requestInfo.ProfileContext = new ProfileContext(
                ProfileName: ProfileName,
                ContentType: ProfileContentType.Write,
                ResourceProfile: new ResourceProfile(_resource.ResourceName, null, null, writeContentType),
                WasExplicitlySpecified: true
            );
        }

        return new DocumentValidator(new CompiledSchemaCache()).Validate(requestInfo).Item2;
    }

    private JsonNode ResourceSchemaNode() =>
        _schema
            .Documents.GetCoreProjectSchema()
            .FindResourceSchemaNodeByResourceName(new ResourceName(_resource.ResourceName))!;

    private static CollectionRule ItemRule(string collection, string key) =>
        new(
            Name: collection,
            MemberSelection: MemberSelection.IncludeOnly,
            LogicalSchema: null,
            Properties: [new PropertyRule(key), new PropertyRule("note")],
            NestedObjects: null,
            NestedCollections: null,
            Extensions: null,
            ItemFilter: null
        );

    private static readonly CompiledProfileSchema Schema = new(
        """
        {
          "apiSchemaVersion": "1.0.0",
          "projectSchema": {
            "projectName": "Ed-Fi",
            "projectEndpointName": "ed-fi",
            "projectVersion": "1.0.0",
            "isExtensionProject": false,
            "abstractResources": {},
            "resourceNameMapping": { "Enrollment": "enrollments" },
            "caseInsensitiveEndpointNameMapping": { "enrollments": "enrollments" },
            "resourceSchemas": {
              "enrollments": {
                "resourceName": "Enrollment",
                "isDescriptor": false,
                "isResourceExtension": false,
                "isSubclass": false,
                "allowIdentityUpdates": false,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [
                  { "basePath": "$.entries[*]", "paths": ["$.entryCode"] },
                  { "basePath": "$.sessions[*]", "paths": ["$.sessionCode"] }
                ],
                "identityJsonPaths": ["$.enrollmentId"],
                "documentPathsMapping": {
                  "EnrollmentId": { "isReference": false, "isPartOfIdentity": true, "isRequired": true,
                    "path": "$.enrollmentId" }
                },
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "enrollmentId": { "type": "string", "maxLength": 20 },
                    "entries": { "type": "array", "items": { "type": "object", "properties": {
                      "entryCode": { "type": "string", "maxLength": 20 },
                      "createDate": { "type": "string", "format": "date" },
                      "note": { "type": "string", "maxLength": 20 } },
                      "required": ["entryCode", "createDate"] } },
                    "sessions": { "type": "array", "items": { "type": "object", "properties": {
                      "sessionCode": { "type": "string", "maxLength": 20 },
                      "term": { "type": "object", "properties": {
                        "beginDate": { "type": "string", "format": "date" },
                        "endDate": { "type": "string", "format": "date" } },
                        "required": ["beginDate"] },
                      "note": { "type": "string", "maxLength": 20 } },
                      "required": ["sessionCode", "term"] } }
                  },
                  "required": ["enrollmentId"]
                }
              }
            }
          }
        }
        """
    );
}
