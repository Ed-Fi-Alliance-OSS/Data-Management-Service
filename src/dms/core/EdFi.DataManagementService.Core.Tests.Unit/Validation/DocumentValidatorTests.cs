// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using System.Threading;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Validation;
using FluentAssertions;
using Json.Schema;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Validation;

[TestFixture]
public class DocumentValidatorTests
{
    [Test]
    public void Validate_UsesCompiledSchemaCache()
    {
        var cache = new CountingCompiledSchemaCache();
        var validator = new DocumentValidator(cache);
        RequestInfo requestInfo = CreateRequestInfo();

        validator.Validate(requestInfo);
        validator.Validate(requestInfo);

        cache.FactoryInvocationCount.Should().Be(1);
    }

    private static RequestInfo CreateRequestInfo()
    {
        var schoolSchema = new JsonSchemaBuilder()
            .Type(SchemaValueType.Object)
            .AdditionalProperties(false)
            .Properties(("schoolId", new JsonSchemaBuilder().Type(SchemaValueType.Integer)))
            .Required("schoolId")
            .Build();

        var apiSchema = new ApiSchemaBuilder()
            .WithStartProject()
            .WithStartResource("School")
            .WithJsonSchemaForInsert(schoolSchema)
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();

        var frontendRequest = new FrontendRequest(
            Path: "ed-fi/schools",
            Body: null,
            Form: null,
            Headers: [],
            QueryParameters: [],
            TraceId: new TraceId("trace"),
            RouteQualifiers: []
        );

        var requestInfo = new RequestInfo(frontendRequest, RequestMethod.POST, No.ServiceProvider)
        {
            ApiSchemaDocuments = apiSchema,
            ParsedBody = JsonNode.Parse("""{"schoolId":1}""")!,
            PathComponents = new(
                ProjectEndpointName: new("ed-fi"),
                EndpointName: new("schools"),
                Operation: ResourcePathOperation.Collection.Instance
            ),
        };
        requestInfo.ProjectSchema = requestInfo.ApiSchemaDocuments.FindProjectSchemaForProjectNamespace(
            new("ed-fi")
        )!;
        requestInfo.ResourceSchema = new ResourceSchema(
            requestInfo.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("schools")) ?? new JsonObject()
        );
        return requestInfo;
    }

    // ---------------------------------------------------------------------------------------------
    // Writable profiles that exclude required collections and objects in full
    // ---------------------------------------------------------------------------------------------

    private const string ProfiledSchoolSchema = """
        {
            "type": "object",
            "additionalProperties": false,
            "properties": {
                "schoolId": { "type": "integer" },
                "nameOfInstitution": { "type": "string" },
                "gradeLevels": {
                    "type": "array",
                    "minItems": 1,
                    "items": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": { "gradeLevelDescriptor": { "type": "string" } },
                        "required": ["gradeLevelDescriptor"]
                    }
                },
                "contentStandard": {
                    "type": "object",
                    "additionalProperties": false,
                    "properties": { "title": { "type": "string", "maxLength": 75 } },
                    "required": ["title"]
                },
                "localEducationAgencyReference": {
                    "type": "object",
                    "additionalProperties": false,
                    "properties": { "localEducationAgencyId": { "type": "integer" } },
                    "required": ["localEducationAgencyId"]
                },
                "_ext": {
                    "type": "object",
                    "properties": {
                        "sample": {
                            "type": "object",
                            "additionalProperties": false,
                            "properties": {
                                "isExemplary": { "type": "boolean" },
                                "petPreference": {
                                    "type": "object",
                                    "additionalProperties": false,
                                    "properties": { "minimumWeight": { "type": "integer" } },
                                    "required": ["minimumWeight"]
                                }
                            },
                            "required": ["isExemplary", "petPreference"]
                        }
                    }
                },
                "addresses": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                            "addressType": { "type": "string" },
                            "period": {
                                "type": "object",
                                "additionalProperties": false,
                                "properties": { "beginDate": { "type": "string" } },
                                "required": ["beginDate"]
                            }
                        },
                        "required": ["addressType", "period"]
                    }
                }
            },
            "required": [
                "schoolId",
                "nameOfInstitution",
                "gradeLevels",
                "contentStandard",
                "localEducationAgencyReference"
            ]
        }
        """;

    private static RequestInfo CreateProfiledRequestInfo(
        string body,
        ContentTypeDefinition? writeContentType,
        RequestMethod method = RequestMethod.POST,
        string schema = ProfiledSchoolSchema
    )
    {
        var apiSchema = new ApiSchemaBuilder()
            .WithStartProject()
            .WithStartResource("School")
            .WithIdentityJsonPaths(["$.schoolId", "$.localEducationAgencyReference.localEducationAgencyId"])
            .WithJsonSchemaForInsert(JsonSchema.FromText(schema))
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();

        var requestInfo = new RequestInfo(
            new FrontendRequest(
                Path: "ed-fi/schools",
                Body: null,
                Form: null,
                Headers: [],
                QueryParameters: [],
                TraceId: new TraceId("trace"),
                RouteQualifiers: []
            ),
            method,
            No.ServiceProvider
        )
        {
            ApiSchemaDocuments = apiSchema,
            ParsedBody = JsonNode.Parse(body)!,
            PathComponents = new(
                ProjectEndpointName: new("ed-fi"),
                EndpointName: new("schools"),
                Operation: ResourcePathOperation.Collection.Instance
            ),
        };
        requestInfo.ProjectSchema = requestInfo.ApiSchemaDocuments.FindProjectSchemaForProjectNamespace(
            new("ed-fi")
        )!;
        requestInfo.ResourceSchema = new ResourceSchema(
            requestInfo.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("schools")) ?? new JsonObject()
        );

        if (writeContentType is not null)
        {
            requestInfo.ProfileContext = new ProfileContext(
                ProfileName: "Test-Profile",
                ContentType: ProfileContentType.Write,
                ResourceProfile: new ResourceProfile("School", null, null, writeContentType),
                WasExplicitlySpecified: true
            );
        }

        return requestInfo;
    }

    private static ObjectRule IncludeAllObject(string name) =>
        new(
            Name: name,
            MemberSelection: MemberSelection.IncludeAll,
            LogicalSchema: null,
            Properties: null,
            NestedObjects: null,
            Collections: null,
            Extensions: null
        );

    /// <summary>
    /// ExcludeOnly root listing the gradeLevels collection, the contentStandard object and the
    /// identity-bearing localEducationAgencyReference object.
    /// </summary>
    private static ContentTypeDefinition ExcludeOnlyListingRequiredMembers() =>
        new(
            MemberSelection: MemberSelection.ExcludeOnly,
            Properties: [],
            Objects: [IncludeAllObject("contentStandard"), IncludeAllObject("localEducationAgencyReference")],
            Collections:
            [
                new CollectionRule(
                    Name: "gradeLevels",
                    MemberSelection: MemberSelection.IncludeAll,
                    LogicalSchema: null,
                    Properties: null,
                    NestedObjects: null,
                    NestedCollections: null,
                    Extensions: null,
                    ItemFilter: null
                ),
            ],
            Extensions: []
        );

    /// <summary>
    /// IncludeAll root with an addresses rule whose own ExcludeOnly selection lists the period
    /// object.
    /// </summary>
    private static ContentTypeDefinition IncludeAllRootWithAddressesListingPeriod() =>
        new(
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
                    NestedObjects: [IncludeAllObject("period")],
                    NestedCollections: null,
                    Extensions: null,
                    ItemFilter: null
                ),
            ],
            Extensions: []
        );

    [TestFixture]
    public class Given_An_ExcludeOnly_Profile_Listing_Required_Members
    {
        private Dictionary<string, string[]> _profiledErrors = null!;
        private Dictionary<string, string[]> _unprofiledErrors = null!;

        [SetUp]
        public void Setup()
        {
            const string Body = """{ "schoolId": 1 }""";
            var validator = new DocumentValidator(new CompiledSchemaCache());

            (_, _profiledErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, ExcludeOnlyListingRequiredMembers(), RequestMethod.PUT)
            );
            (_, _unprofiledErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, writeContentType: null, RequestMethod.PUT)
            );
        }

        [Test]
        public void It_accepts_omitting_the_listed_collection_and_object()
        {
            _profiledErrors.Keys.Should().NotContain(["$.gradeLevels", "$.contentStandard"]);
        }

        [Test]
        public void It_still_requires_the_listed_object_that_carries_resource_identity()
        {
            _profiledErrors.Keys.Should().Contain("$.localEducationAgencyReference");
        }

        [Test]
        public void It_still_reports_a_missing_member_the_profile_does_not_list()
        {
            _profiledErrors.Keys.Should().Contain("$.nameOfInstitution");
        }

        [Test]
        public void It_requires_the_listed_members_without_the_profile()
        {
            _unprofiledErrors.Keys.Should().Contain(["$.gradeLevels", "$.contentStandard"]);
        }
    }

    [TestFixture]
    public class Given_A_Collection_Rule_Excluding_A_Required_Object_In_Each_Item
    {
        private Dictionary<string, string[]> _errors = null!;

        [SetUp]
        public void Setup()
        {
            const string Body = """
                {
                    "schoolId": 1,
                    "nameOfInstitution": "School",
                    "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 },
                    "addresses": [{ "addressType": "Physical" }]
                }
                """;

            (_, _errors) = new DocumentValidator(new CompiledSchemaCache()).Validate(
                CreateProfiledRequestInfo(Body, IncludeAllRootWithAddressesListingPeriod())
            );
        }

        [Test]
        public void It_accepts_an_item_that_omits_the_listed_object()
        {
            _errors.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_An_Extension_Rule_Excluding_A_Required_Object
    {
        /// <summary>
        /// IncludeAll root whose rule for the sample extension is ExcludeOnly and lists petPreference.
        /// </summary>
        internal static ContentTypeDefinition ExtensionRuleListingPetPreference() =>
            new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections: [],
                Extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: null,
                        Objects: [IncludeAllObject("petPreference")],
                        Collections: null
                    ),
                ]
            );

        private Dictionary<string, string[]> _profiledErrors = null!;
        private Dictionary<string, string[]> _unprofiledErrors = null!;

        [SetUp]
        public void Setup()
        {
            const string Body = """
                {
                    "schoolId": 1,
                    "nameOfInstitution": "School",
                    "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 },
                    "_ext": { "sample": { "isExemplary": true } }
                }
                """;
            var validator = new DocumentValidator(new CompiledSchemaCache());

            (_, _profiledErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, ExtensionRuleListingPetPreference())
            );
            (_, _unprofiledErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, writeContentType: null)
            );
        }

        [Test]
        public void It_accepts_an_extension_that_omits_the_listed_object()
        {
            _profiledErrors.Should().BeEmpty();
        }

        [Test]
        public void It_requires_the_listed_object_without_the_profile()
        {
            _unprofiledErrors.Should().NotBeEmpty();
        }
    }

    [TestFixture]
    public class Given_A_Malformed_Extension_Wrapper_Under_An_Extension_Rule_Excluding_An_Object
    {
        // The sample extension stays visible and its rule excludes petPreference, so the
        // validator looks for petPreference under _ext.sample before schema validation.
        private static string Body(string extensionWrapper) =>
            $$"""
                {
                    "schoolId": 1,
                    "nameOfInstitution": "School",
                    "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 },
                    "_ext": {{extensionWrapper}}
                }
                """;

        private static Dictionary<string, string[]> Validate(
            string extensionWrapper,
            ContentTypeDefinition? writeContentType
        )
        {
            (_, Dictionary<string, string[]> errors) = new DocumentValidator(
                new CompiledSchemaCache()
            ).Validate(CreateProfiledRequestInfo(Body(extensionWrapper), writeContentType));
            return errors;
        }

        [TestCase("false")]
        [TestCase("\"text\"")]
        public void It_reports_the_malformed_wrapper_as_a_validation_error(string extensionWrapper)
        {
            Validate(
                extensionWrapper,
                Given_An_Extension_Rule_Excluding_A_Required_Object.ExtensionRuleListingPetPreference()
            )
                .Keys.Should()
                .Contain("$._ext");
        }

        [TestCase("false")]
        [TestCase("[]")]
        [TestCase("\"text\"")]
        public void It_validates_the_wrapper_as_without_the_profile(string extensionWrapper)
        {
            Validate(
                    extensionWrapper,
                    Given_An_Extension_Rule_Excluding_A_Required_Object.ExtensionRuleListingPetPreference()
                )
                .Should()
                .BeEquivalentTo(Validate(extensionWrapper, writeContentType: null));
        }
    }

    [TestFixture]
    public class Given_Listed_Elements_Whose_Kind_Does_Not_Match_The_Schema
    {
        private Dictionary<string, string[]> _errors = null!;

        [SetUp]
        public void Setup()
        {
            // A <Collection> naming a scalar and an <Object> naming a collection.
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [],
                Objects: [IncludeAllObject("gradeLevels")],
                Collections:
                [
                    new CollectionRule(
                        Name: "nameOfInstitution",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );
            const string Body = """
                {
                    "schoolId": 1,
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 }
                }
                """;

            (_, _errors) = new DocumentValidator(new CompiledSchemaCache()).Validate(
                CreateProfiledRequestInfo(Body, profile, RequestMethod.PUT)
            );
        }

        [Test]
        public void It_still_requires_the_scalar_named_by_a_collection_element()
        {
            _errors.Keys.Should().Contain("$.nameOfInstitution");
        }

        [Test]
        public void It_still_requires_the_collection_named_by_an_object_element()
        {
            _errors.Keys.Should().Contain("$.gradeLevels");
        }
    }

    [TestFixture]
    public class Given_Submitted_Excluded_Members_That_Would_Fail_Validation
    {
        private RequestInfo _requestInfo = null!;
        private Dictionary<string, string[]> _errors = null!;

        [SetUp]
        public void Setup()
        {
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [],
                Objects: [IncludeAllObject("contentStandard")],
                Collections:
                [
                    new CollectionRule(
                        Name: "gradeLevels",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        Objects: null,
                        Collections: null
                    ),
                ]
            );
            string body = $$"""
                {
                    "schoolId": 1,
                    "nameOfInstitution": "School",
                    "contentStandard": { "title": "{{new string('T', 76)}}" },
                    "gradeLevels": [{ "gradeLevelDescriptor": 9 }],
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 },
                    "_ext": { "sample": { "isExemplary": "not a boolean" } }
                }
                """;

            _requestInfo = CreateProfiledRequestInfo(body, profile);
            (_, _errors) = new DocumentValidator(new CompiledSchemaCache()).Validate(_requestInfo);
        }

        [Test]
        public void It_does_not_validate_the_excluded_members()
        {
            _errors.Should().BeEmpty();
        }

        [Test]
        public void It_removes_the_excluded_members_from_the_request_body()
        {
            JsonObject body = _requestInfo.ParsedBody.AsObject();

            body.Select(member => member.Key)
                .Should()
                .BeEquivalentTo("schoolId", "nameOfInstitution", "localEducationAgencyReference");
        }
    }

    [TestFixture]
    public class Given_Excluded_Members_Whose_Schema_Omits_Their_Type
    {
        private const string UntypedSchema = """
            {
                "$schema": "https://json-schema.org/draft/2020-12/schema",
                "additionalProperties": false,
                "type": "object",
                "properties": {
                    "schoolId": { "type": "integer" },
                    "contentStandard": {
                        "additionalProperties": false,
                        "properties": { "title": { "type": "string", "maxLength": 75 } },
                        "required": ["title"]
                    },
                    "gradeLevels": {
                        "items": {
                            "additionalProperties": false,
                            "properties": { "gradeLevelDescriptor": { "type": "string" } },
                            "required": ["gradeLevelDescriptor"]
                        },
                        "minItems": 1
                    }
                },
                "required": ["schoolId", "contentStandard", "gradeLevels"]
            }
            """;

        private static ContentTypeDefinition ExcludeOnlyListingBoth() =>
            new(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [],
                Objects: [IncludeAllObject("contentStandard")],
                Collections:
                [
                    new CollectionRule(
                        Name: "gradeLevels",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

        private Dictionary<string, string[]> _omittedErrors = null!;
        private Dictionary<string, string[]> _invalidErrors = null!;
        private RequestInfo _invalidRequest = null!;

        [SetUp]
        public void Setup()
        {
            var validator = new DocumentValidator(new CompiledSchemaCache());

            (_, _omittedErrors) = validator.Validate(
                CreateProfiledRequestInfo(
                    """{ "schoolId": 1 }""",
                    ExcludeOnlyListingBoth(),
                    RequestMethod.POST,
                    UntypedSchema
                )
            );

            _invalidRequest = CreateProfiledRequestInfo(
                $$"""
                {
                    "schoolId": 1,
                    "contentStandard": { "title": "{{new string('T', 76)}}" },
                    "gradeLevels": [{ "gradeLevelDescriptor": 9 }]
                }
                """,
                ExcludeOnlyListingBoth(),
                RequestMethod.POST,
                UntypedSchema
            );
            (_, _invalidErrors) = validator.Validate(_invalidRequest);
        }

        [Test]
        public void It_accepts_omitting_the_required_listed_members()
        {
            _omittedErrors.Should().BeEmpty();
        }

        [Test]
        public void It_does_not_validate_the_submitted_listed_members()
        {
            _invalidErrors.Should().BeEmpty();
        }

        [Test]
        public void It_removes_the_submitted_listed_members_from_the_request_body()
        {
            _invalidRequest.ParsedBody.AsObject().Select(member => member.Key).Should().Equal("schoolId");
        }
    }

    [TestFixture]
    public class Given_Writes_Under_Different_Profiles
    {
        private CountingCompiledSchemaCache _cache = null!;

        [SetUp]
        public void Setup()
        {
            const string Body = """{ "schoolId": 1 }""";
            _cache = new CountingCompiledSchemaCache();
            var validator = new DocumentValidator(_cache);

            validator.Validate(CreateProfiledRequestInfo(Body, writeContentType: null));
            validator.Validate(CreateProfiledRequestInfo(Body, ExcludeOnlyListingRequiredMembers()));
            validator.Validate(CreateProfiledRequestInfo(Body, ExcludeOnlyListingRequiredMembers()));
            validator.Validate(CreateProfiledRequestInfo(Body, IncludeAllRootWithAddressesListingPeriod()));
        }

        [Test]
        public void It_compiles_one_schema_per_distinct_relaxation()
        {
            // The unprofiled schema, then one per profile; a repeated profile reuses its schema.
            _cache.FactoryInvocationCount.Should().Be(3);
        }
    }

    private sealed class CountingCompiledSchemaCache : ICompiledSchemaCache
    {
        private readonly CompiledSchemaCache _inner = new();
        private int _factoryInvocationCount;

        public int FactoryInvocationCount => _factoryInvocationCount;

        public JsonSchema GetOrAdd(
            ProjectName projectName,
            ResourceName resourceName,
            RequestMethod method,
            string variantKey,
            Func<JsonSchema> schemaFactory
        )
        {
            return _inner.GetOrAdd(
                projectName,
                resourceName,
                method,
                variantKey,
                () =>
                {
                    Interlocked.Increment(ref _factoryInvocationCount);
                    return schemaFactory();
                }
            );
        }

        public void Prime(ApiSchemaDocuments documents) => _inner.Prime(documents);
    }
}
