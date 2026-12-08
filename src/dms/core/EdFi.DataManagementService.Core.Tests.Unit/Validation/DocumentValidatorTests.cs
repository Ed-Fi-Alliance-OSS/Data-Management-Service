// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using System.Threading;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Tests.Unit.Profile;
using EdFi.DataManagementService.Core.Validation;
using FakeItEasy;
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
            Form: null,
            Headers: [],
            QueryString: string.Empty,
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
                "webSite": { "type": "string" },
                "sessionReference": {
                    "type": "object",
                    "additionalProperties": false,
                    "properties": {
                        "sessionName": { "type": "string" },
                        "schoolYear": { "type": "integer" }
                    },
                    "required": ["sessionName", "schoolYear"]
                },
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
                    "properties": {
                        "title": { "type": "string", "maxLength": 75 },
                        "edition": {
                            "type": "object",
                            "additionalProperties": false,
                            "properties": { "name": { "type": "string" } },
                            "required": ["name"]
                        }
                    },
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
            .WithStartDocumentPathsMapping()
            .WithDocumentPathReference(
                "Session",
                [
                    new("$.sessionName", "$.sessionReference.sessionName"),
                    new("$.schoolYear", "$.sessionReference.schoolYear"),
                ]
            )
            .WithEndDocumentPathsMapping()
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();

        var requestInfo = new RequestInfo(
            new FrontendRequest(
                Path: "ed-fi/schools",
                Form: null,
                Headers: [],
                QueryString: string.Empty,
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
        private static string Body(string extensionWrapper) => $$"""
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

        // The loaded profile moves each element to the kind the schema declares (see
        // ProfileMemberKindCanonicalizer), so a write through it may omit both members. These rules
        // are not moved, and request validation ignores an element whose kind does not match.
        [Test]
        public void It_ignores_the_collection_element_that_names_a_scalar()
        {
            _errors.Keys.Should().Contain("$.nameOfInstitution");
        }

        [Test]
        public void It_ignores_the_object_element_that_names_a_collection()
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

    // ---------------------------------------------------------------------------------------------
    // Writable profiles that hide required scalars
    // ---------------------------------------------------------------------------------------------

    private const string BodyWithoutSchoolIdOrName = """
        {
            "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
            "contentStandard": { "title": "Standard" },
            "localEducationAgencyReference": { "localEducationAgencyId": 2 }
        }
        """;

    private static CollectionRule IncludeAllCollection(string name) =>
        new(
            Name: name,
            MemberSelection: MemberSelection.IncludeAll,
            LogicalSchema: null,
            Properties: null,
            NestedObjects: null,
            NestedCollections: null,
            Extensions: null,
            ItemFilter: null
        );

    /// <summary>
    /// A root rule that hides the required nameOfInstitution scalar: an ExcludeOnly rule that lists
    /// it, or an IncludeOnly rule that leaves it and the schoolId identity scalar out.
    /// </summary>
    private static ContentTypeDefinition HidingNameOfInstitution(string memberSelection) =>
        memberSelection switch
        {
            "ExcludeOnly" => new(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [new PropertyRule("nameOfInstitution")],
                Objects: [],
                Collections: [],
                Extensions: []
            ),
            "IncludeOnly" => new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [],
                Objects: [IncludeAllObject("contentStandard")],
                Collections: [IncludeAllCollection("gradeLevels")],
                Extensions: []
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(memberSelection)),
        };

    [TestFixture]
    public class Given_Profiles_That_Hide_A_Required_Scalar
    {
        private static Dictionary<string, string[]> Validate(
            string body,
            ContentTypeDefinition? writeContentType
        ) =>
            new DocumentValidator(new CompiledSchemaCache())
                .Validate(CreateProfiledRequestInfo(body, writeContentType))
                .Item2;

        [TestCase("ExcludeOnly")]
        [TestCase("IncludeOnly")]
        public void It_does_not_require_the_hidden_scalar(string memberSelection)
        {
            Validate(BodyWithoutSchoolIdOrName, HidingNameOfInstitution(memberSelection))
                .Keys.Should()
                .NotContain("$.nameOfInstitution");
        }

        [TestCase("ExcludeOnly")]
        [TestCase("IncludeOnly")]
        public void It_still_requires_the_scalar_that_identifies_the_resource(string memberSelection)
        {
            Validate(BodyWithoutSchoolIdOrName, HidingNameOfInstitution(memberSelection))
                .Keys.Should()
                .Contain("$.schoolId");
        }

        [Test]
        public void It_requires_the_scalar_without_the_profile()
        {
            Validate(BodyWithoutSchoolIdOrName, writeContentType: null)
                .Keys.Should()
                .Contain("$.nameOfInstitution");
        }

        [Test]
        public void It_still_requires_the_collections_and_objects_an_IncludeOnly_rule_leaves_out()
        {
            var listsNothing = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            Validate("""{ "schoolId": 1 }""", listsNothing)
                .Keys.Should()
                .BeEquivalentTo(
                    ["$.gradeLevels", "$.contentStandard", "$.localEducationAgencyReference"],
                    "only the hidden nameOfInstitution scalar stops being required"
                );
        }

        [TestCase("ExcludeOnly")]
        [TestCase("IncludeOnly")]
        public void It_still_validates_and_keeps_a_submitted_hidden_scalar(string memberSelection)
        {
            RequestInfo requestInfo = CreateProfiledRequestInfo(
                """
                {
                    "schoolId": 1,
                    "nameOfInstitution": 5,
                    "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 }
                }
                """,
                HidingNameOfInstitution(memberSelection)
            );

            (_, Dictionary<string, string[]> errors) = new DocumentValidator(
                new CompiledSchemaCache()
            ).Validate(requestInfo);

            errors.Keys.Should().Equal("$.nameOfInstitution");
            requestInfo.ParsedBody["nameOfInstitution"]!.GetValue<int>().Should().Be(5);
        }
    }

    [TestFixture]
    public class Given_Rules_That_Hide_Required_Scalars_Below_The_Root
    {
        private const string Body = """
            {
                "schoolId": 1,
                "nameOfInstitution": "School",
                "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                "contentStandard": {},
                "localEducationAgencyReference": { "localEducationAgencyId": 2 },
                "addresses": [{ "period": { "beginDate": "2026-08-01" } }],
                "_ext": { "sample": { "petPreference": { "minimumWeight": 1 } } }
            }
            """;

        /// <summary>
        /// IncludeAll root whose rules hide a required scalar of an object, of each collection
        /// item and of an extension: an IncludeOnly contentStandard rule that lists nothing, an
        /// ExcludeOnly addresses rule that lists addressType, and an ExcludeOnly sample rule that
        /// lists isExemplary.
        /// </summary>
        private static ContentTypeDefinition HidingNestedScalars() =>
            new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects:
                [
                    new ObjectRule(
                        Name: "contentStandard",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                Collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("addressType")],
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
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("isExemplary")],
                        Objects: null,
                        Collections: null
                    ),
                ]
            );

        private Dictionary<string, string[]> _profiledErrors = null!;
        private Dictionary<string, string[]> _unprofiledErrors = null!;

        [SetUp]
        public void Setup()
        {
            var validator = new DocumentValidator(new CompiledSchemaCache());

            (_, _profiledErrors) = validator.Validate(CreateProfiledRequestInfo(Body, HidingNestedScalars()));
            (_, _unprofiledErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, writeContentType: null)
            );
        }

        [Test]
        public void It_does_not_require_the_hidden_scalars()
        {
            _profiledErrors.Should().BeEmpty();
        }

        [Test]
        public void It_requires_the_scalars_without_the_profile()
        {
            _unprofiledErrors
                .Keys.Should()
                .BeEquivalentTo(
                    ["$.contentStandard.title", "$.0.addressType", "$.sample.isExemplary"],
                    "each hidden scalar is required without the profile"
                );
        }
    }

    /// <summary>
    /// IncludeAll write rules over a request whose contentStandard omits its required title. An
    /// IncludeAll rule with no rule below it hides nothing, while an Object rule below one can.
    /// </summary>
    [TestFixture]
    public class Given_IncludeAll_Write_Rules
    {
        private const string Body = """
            {
                "schoolId": 1,
                "nameOfInstitution": "School",
                "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                "contentStandard": {},
                "localEducationAgencyReference": { "localEducationAgencyId": 2 }
            }
            """;

        private static Dictionary<string, string[]> Validate(ContentTypeDefinition writeContentType) =>
            new DocumentValidator(new CompiledSchemaCache())
                .Validate(CreateProfiledRequestInfo(Body, writeContentType))
                .Item2;

        [Test]
        public void It_validates_as_without_the_profile_when_no_rule_is_below_the_root()
        {
            ContentTypeDefinition unrestricted = new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [new PropertyRule("nameOfInstitution")],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            Validate(unrestricted).Keys.Should().Equal("$.contentStandard.title");
        }

        [Test]
        public void It_does_not_require_a_scalar_that_an_object_rule_below_the_root_hides()
        {
            ContentTypeDefinition hidingTheTitle = new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects:
                [
                    new ObjectRule(
                        Name: "contentStandard",
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("title")],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                Collections: [],
                Extensions: []
            );

            Validate(hidingTheTitle).Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_IncludeOnly_Rules_That_Leave_Out_Objects_With_Required_Scalars
    {
        /// <summary>
        /// An IncludeOnly root that lists only gradeLevels, so it leaves out the required
        /// contentStandard object, the edition object inside it, and both references.
        /// </summary>
        private static readonly ContentTypeDefinition IncludeOnlyRoot = new(
            MemberSelection: MemberSelection.IncludeOnly,
            Properties: [],
            Objects: [],
            Collections: [IncludeAllCollection("gradeLevels")],
            Extensions: []
        );

        /// <summary>
        /// An IncludeAll root whose IncludeOnly addresses rule lists only addressType, so it leaves
        /// out the required period object of each item.
        /// </summary>
        private static readonly ContentTypeDefinition IncludeOnlyAddressesRule = new(
            MemberSelection: MemberSelection.IncludeAll,
            Properties: [],
            Objects: [],
            Collections:
            [
                new CollectionRule(
                    Name: "addresses",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("addressType")],
                    NestedObjects: null,
                    NestedCollections: null,
                    Extensions: null,
                    ItemFilter: null
                ),
            ],
            Extensions: []
        );

        private static Dictionary<string, string[]> Validate(
            string contentStandard,
            string addresses,
            ContentTypeDefinition? writeContentType,
            string localEducationAgencyReference = """{ "localEducationAgencyId": 2 }""",
            string sessionReference = """{ "sessionName": "Fall", "schoolYear": 2026 }"""
        ) =>
            new DocumentValidator(new CompiledSchemaCache())
                .Validate(
                    CreateProfiledRequestInfo(
                        $$"""
                        {
                            "schoolId": 1,
                            "nameOfInstitution": "School",
                            "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                            "contentStandard": {{contentStandard}},
                            "localEducationAgencyReference": {{localEducationAgencyReference}},
                            "sessionReference": {{sessionReference}},
                            "addresses": {{addresses}}
                        }
                        """,
                        writeContentType
                    )
                )
                .Item2;

        private const string ContentStandardWithoutScalars = """{ "edition": {} }""";
        private const string AddressWithoutBeginDate = """[{ "addressType": "Home", "period": {} }]""";

        [Test]
        public void It_does_not_require_the_scalars_inside_the_objects_the_root_rule_leaves_out()
        {
            Validate(ContentStandardWithoutScalars, "[]", IncludeOnlyRoot).Should().BeEmpty();
        }

        [Test]
        public void It_does_not_require_the_scalars_inside_the_object_an_item_rule_leaves_out()
        {
            Validate("""{ "title": "Standard" }""", AddressWithoutBeginDate, IncludeOnlyAddressesRule)
                .Should()
                .BeEmpty();
        }

        [Test]
        public void It_requires_the_scalars_without_the_profile()
        {
            Validate(ContentStandardWithoutScalars, AddressWithoutBeginDate, writeContentType: null)
                .Keys.Should()
                .BeEquivalentTo(
                    ["$.contentStandard.title", "$.edition.name", "$.period.beginDate"],
                    "each hidden scalar is required without the profile"
                );
        }

        [Test]
        public void It_still_validates_a_submitted_scalar_inside_an_object_the_rule_leaves_out()
        {
            Validate($$"""{ "title": "{{new string('T', 76)}}" }""", "[]", IncludeOnlyRoot)
                .Keys.Should()
                .Equal("$.title");
        }

        [Test]
        public void It_still_requires_the_identity_inside_the_references_the_rule_leaves_out()
        {
            Validate(
                ContentStandardWithoutScalars,
                "[]",
                IncludeOnlyRoot,
                localEducationAgencyReference: "{}",
                sessionReference: """{ "sessionName": "Fall" }"""
            )
                .Keys.Should()
                .BeEquivalentTo(
                    [
                        "$.localEducationAgencyReference.localEducationAgencyId",
                        "$.sessionReference.schoolYear",
                    ],
                    "the scalars of a reference identify it"
                );
        }
    }

    [TestFixture]
    public class Given_An_Object_Rule_That_Hides_Part_Of_A_Reference
    {
        private Dictionary<string, string[]> _errors = null!;

        [SetUp]
        public void Setup()
        {
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects:
                [
                    new ObjectRule(
                        Name: "sessionReference",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("sessionName")],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                Collections: [],
                Extensions: []
            );
            const string Body = """
                {
                    "schoolId": 1,
                    "nameOfInstitution": "School",
                    "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 },
                    "sessionReference": { "sessionName": "Fall" }
                }
                """;

            (_, _errors) = new DocumentValidator(new CompiledSchemaCache()).Validate(
                CreateProfiledRequestInfo(Body, profile)
            );
        }

        [Test]
        public void It_still_requires_the_reference_identity_the_rule_leaves_out()
        {
            _errors.Keys.Should().Equal("$.sessionReference.schoolYear");
        }
    }

    [TestFixture]
    public class Given_An_IncludeOnly_Item_Rule_That_Leaves_Out_The_Item_Key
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
                    "addresses": [{ "period": { "beginDate": "2026-08-01" } }]
                }
                """;
            RequestInfo requestInfo = CreateProfiledRequestInfo(Body, writeContentType: null);

            // The addresses rule lists only the period object; the loaded profile adds the
            // addressType key of each item.
            var writeContentType = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [],
                        NestedObjects: [IncludeAllObject("period")],
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );
            var schema = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schema.Documents).Returns(requestInfo.ApiSchemaDocuments);
            ProfileDefinition loaded = ProfileCollectionItemKeyIncluder.Include(
                new ProfileDefinition(
                    "Test-Profile",
                    [new ResourceProfile("School", null, null, writeContentType)]
                ),
                schema,
                TestProfileCollectionItemKeys.For(schema, ("School", "$.addresses[].addressType"))
            );
            requestInfo.ProfileContext = new ProfileContext(
                ProfileName: "Test-Profile",
                ContentType: ProfileContentType.Write,
                ResourceProfile: loaded.Resources[0],
                WasExplicitlySpecified: true
            );

            (_, _errors) = new DocumentValidator(new CompiledSchemaCache()).Validate(requestInfo);
        }

        [Test]
        public void It_still_requires_the_item_key()
        {
            _errors.Keys.Should().Equal("$.0.addressType");
        }
    }

    [TestFixture]
    public class Given_A_Descriptor_Profile_That_Leaves_Out_Its_Identity
    {
        private Dictionary<string, string[]> _errors = null!;

        [SetUp]
        public void Setup()
        {
            // The API schema does not list the descriptor's identity in identityJsonPaths.
            var apiSchema = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("GradeLevelDescriptor", isDescriptor: true)
                .WithJsonSchemaForInsert(
                    JsonSchema.FromText(
                        """
                        {
                            "type": "object",
                            "additionalProperties": false,
                            "properties": {
                                "namespace": { "type": "string" },
                                "codeValue": { "type": "string" },
                                "shortDescription": { "type": "string" },
                                "description": { "type": "string" }
                            },
                            "required": ["namespace", "codeValue", "shortDescription"]
                        }
                        """
                    )
                )
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            var requestInfo = new RequestInfo(
                new FrontendRequest(
                    Path: "ed-fi/gradeLevelDescriptors",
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
                ApiSchemaDocuments = apiSchema,
                ParsedBody = JsonNode.Parse("""{ "description": "First grade" }""")!,
                PathComponents = new(
                    ProjectEndpointName: new("ed-fi"),
                    EndpointName: new("gradeLevelDescriptors"),
                    Operation: ResourcePathOperation.Collection.Instance
                ),
            };
            requestInfo.ProjectSchema = apiSchema.FindProjectSchemaForProjectNamespace(new("ed-fi"))!;
            requestInfo.ResourceSchema = new ResourceSchema(
                requestInfo.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("gradeLevelDescriptors"))
                    ?? new JsonObject()
            );
            requestInfo.ProfileContext = new ProfileContext(
                ProfileName: "Test-Profile",
                ContentType: ProfileContentType.Write,
                ResourceProfile: new ResourceProfile(
                    "GradeLevelDescriptor",
                    null,
                    null,
                    new ContentTypeDefinition(
                        MemberSelection: MemberSelection.IncludeOnly,
                        Properties: [new PropertyRule("description")],
                        Objects: [],
                        Collections: [],
                        Extensions: []
                    )
                ),
                WasExplicitlySpecified: true
            );

            (_, _errors) = new DocumentValidator(new CompiledSchemaCache()).Validate(requestInfo);
        }

        [Test]
        public void It_still_requires_the_namespace_and_code_value_but_not_the_hidden_description()
        {
            _errors
                .Keys.Should()
                .BeEquivalentTo(["$.namespace", "$.codeValue"], "a descriptor is identified by them");
        }
    }

    [TestFixture]
    public class Given_Writes_Under_Profiles_That_Hide_Scalars
    {
        private CountingCompiledSchemaCache _cache = null!;
        private Dictionary<string, string[]> _unprofiledErrors = null!;
        private Dictionary<string, string[]> _optionalOnlyErrors = null!;

        [SetUp]
        public void Setup()
        {
            const string Body = """
                {
                    "schoolId": 1,
                    "gradeLevels": [{ "gradeLevelDescriptor": "First grade" }],
                    "contentStandard": { "title": "Standard" },
                    "localEducationAgencyReference": { "localEducationAgencyId": 2 }
                }
                """;
            var excludesOptionalScalar = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [new PropertyRule("webSite")],
                Objects: [],
                Collections: [],
                Extensions: []
            );
            _cache = new CountingCompiledSchemaCache();
            var validator = new DocumentValidator(_cache);

            validator.Validate(CreateProfiledRequestInfo(Body, HidingNameOfInstitution("ExcludeOnly")));
            validator.Validate(CreateProfiledRequestInfo(Body, HidingNameOfInstitution("IncludeOnly")));
            (_, _unprofiledErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, writeContentType: null)
            );
            (_, _optionalOnlyErrors) = validator.Validate(
                CreateProfiledRequestInfo(Body, excludesOptionalScalar)
            );
        }

        [Test]
        public void It_shares_one_schema_among_profiles_that_hide_the_same_required_scalar()
        {
            // The relaxed schema, then the unprofiled one, which a profile hiding only an optional
            // scalar reuses.
            _cache.FactoryInvocationCount.Should().Be(2);
        }

        [Test]
        public void It_still_requires_the_scalar_without_the_profile()
        {
            _unprofiledErrors.Keys.Should().Equal("$.nameOfInstitution");
        }

        [Test]
        public void It_still_requires_the_scalar_under_a_profile_that_hides_only_an_optional_one()
        {
            _optionalOnlyErrors.Keys.Should().Equal("$.nameOfInstitution");
        }
    }

    /// <summary>
    /// A Course whose required identificationCodes items are keyed by system and require a code, and
    /// hold parts items keyed by partNumber that require a partName, and whose optional catalog
    /// object holds entries items keyed by entryKey that require a label. An IncludeOnly rule that
    /// lists only courseTitle leaves all of them out. The item keys come from the relational model
    /// compiled from the schema, as for a request.
    /// </summary>
    [TestFixture]
    public class Given_An_IncludeOnly_Rule_That_Leaves_Out_Keyed_Collections
    {
        private const string CourseProjectSchema = """
            {
              "apiSchemaVersion": "1.0.0",
              "projectSchema": {
                "projectName": "Ed-Fi",
                "projectEndpointName": "ed-fi",
                "projectVersion": "1.0.0",
                "isExtensionProject": false,
                "abstractResources": {},
                "resourceNameMapping": { "Course": "courses" },
                "caseInsensitiveEndpointNameMapping": { "courses": "courses" },
                "resourceSchemas": {
                  "courses": {
                    "resourceName": "Course",
                    "isDescriptor": false,
                    "isResourceExtension": false,
                    "isSubclass": false,
                    "allowIdentityUpdates": false,
                    "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                    "arrayUniquenessConstraints": [
                      { "paths": ["$.identificationCodes[*].system"],
                        "nestedConstraints": [
                          { "basePath": "$.identificationCodes[*]", "paths": ["$.parts[*].partNumber"] } ] },
                      { "paths": ["$.catalog.entries[*].entryKey"] }
                    ],
                    "identityJsonPaths": ["$.courseCode"],
                    "documentPathsMapping": {
                      "CourseCode": { "isReference": false, "isPartOfIdentity": true, "isRequired": true,
                        "path": "$.courseCode" }
                    },
                    "jsonSchemaForInsert": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "courseCode": { "type": "string", "maxLength": 20 },
                        "courseTitle": { "type": "string", "maxLength": 20 },
                        "identificationCodes": { "type": "array", "items": {
                          "type": "object", "additionalProperties": false,
                          "properties": {
                            "system": { "type": "string", "maxLength": 20 },
                            "code": { "type": "string", "maxLength": 10 },
                            "parts": { "type": "array", "items": {
                              "type": "object", "additionalProperties": false,
                              "properties": {
                                "partNumber": { "type": "integer" },
                                "partName": { "type": "string", "maxLength": 10 } },
                              "required": ["partNumber", "partName"] } } },
                          "required": ["system", "code"] } },
                        "catalog": { "type": "object", "additionalProperties": false,
                          "properties": {
                            "publisher": { "type": "string", "maxLength": 20 },
                            "entries": { "type": "array", "items": {
                              "type": "object", "additionalProperties": false,
                              "properties": {
                                "entryKey": { "type": "string", "maxLength": 20 },
                                "label": { "type": "string", "maxLength": 10 } },
                              "required": ["entryKey", "label"] } } } }
                      },
                      "required": ["courseCode", "courseTitle", "identificationCodes"]
                    }
                  }
                }
              }
            }
            """;

        private static readonly ContentTypeDefinition IncludesOnlyTheTitle = new(
            MemberSelection: MemberSelection.IncludeOnly,
            Properties: [new PropertyRule("courseTitle")],
            Objects: [],
            Collections: [],
            Extensions: []
        );

        private IEffectiveApiSchemaProvider _schema = null!;
        private MappingSet _mappingSet = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            var compiledSchema = new CompiledProfileSchema(CourseProjectSchema);
            _schema = compiledSchema.CreateEffectiveApiSchemaProvider();
            RuntimeMappingSetCompiler compiler = compiledSchema.CreateRuntimeCompiler();
            _mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);
        }

        /// <summary>
        /// A Course whose identificationCodes item, parts item and catalog entries item each have
        /// <paramref name="item"/>, <paramref name="part"/> and <paramref name="entry"/> as members.
        /// </summary>
        private static string Course(string item, string part, string entry) => $$"""
            {
                "courseCode": "ALG-1",
                "courseTitle": "Algebra",
                "identificationCodes": [{ {{item}}, "parts": [{ {{part}} }] }],
                "catalog": { "entries": [{ {{entry}} }] }
            }
            """;

        private Dictionary<string, string[]> Validate(string body, bool withMappingSet = true)
        {
            var requestInfo = new RequestInfo(
                new FrontendRequest(
                    Path: "ed-fi/courses",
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
                PathComponents = new(
                    ProjectEndpointName: new("ed-fi"),
                    EndpointName: new("courses"),
                    Operation: ResourcePathOperation.Collection.Instance
                ),
            };
            requestInfo.ProjectSchema = requestInfo.ApiSchemaDocuments.FindProjectSchemaForProjectNamespace(
                new("ed-fi")
            )!;
            requestInfo.ResourceSchema = new ResourceSchema(
                requestInfo.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("courses"))!
            );
            requestInfo.ProfileContext = new ProfileContext(
                ProfileName: "Test-Profile",
                ContentType: ProfileContentType.Write,
                ResourceProfile: new ResourceProfile("Course", null, null, IncludesOnlyTheTitle),
                WasExplicitlySpecified: true
            );
            if (withMappingSet)
            {
                requestInfo.MappingSet = _mappingSet;
            }

            (_, Dictionary<string, string[]> errors) = new DocumentValidator(
                new CompiledSchemaCache()
            ).Validate(requestInfo);
            return errors;
        }

        private static IEnumerable<string> Messages(Dictionary<string, string[]> errors) =>
            errors.Values.SelectMany(static messages => messages);

        [Test]
        public void It_does_not_require_the_hidden_scalars_of_the_items_it_leaves_out()
        {
            Validate(Course("\"system\": \"State\"", "\"partNumber\": 1", "\"entryKey\": \"E\""))
                .Should()
                .BeEmpty();
        }

        [Test]
        public void It_still_requires_each_item_key()
        {
            Messages(Validate(Course("\"code\": \"S-1\"", "\"partName\": \"One\"", "\"label\": \"L\"")))
                .Should()
                .BeEquivalentTo("system is required.", "partNumber is required.", "entryKey is required.");
        }

        [Test]
        public void It_still_requires_the_collection_it_leaves_out()
        {
            Messages(Validate("""{ "courseCode": "ALG-1", "courseTitle": "Algebra" }"""))
                .Should()
                .Equal("identificationCodes is required.");
        }

        [Test]
        public void It_still_validates_a_submitted_hidden_scalar()
        {
            string tooLong = new('X', 11);
            Validate(
                Course(
                    $"\"system\": \"State\", \"code\": \"{tooLong}\"",
                    $"\"partNumber\": 1, \"partName\": \"{tooLong}\"",
                    $"\"entryKey\": \"E\", \"label\": \"{tooLong}\""
                )
            )
                .Keys.Should()
                .HaveCount(3);
        }

        [Test]
        public void It_requires_the_hidden_scalars_of_items_without_the_compiled_keys()
        {
            Messages(
                    Validate(
                        Course("\"system\": \"State\"", "\"partNumber\": 1", "\"entryKey\": \"E\""),
                        withMappingSet: false
                    )
                )
                .Should()
                .BeEquivalentTo("code is required.", "partName is required.", "label is required.");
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
            return _inner.GetOrAdd(projectName, resourceName, method, variantKey, () =>
            {
                Interlocked.Increment(ref _factoryInvocationCount);
                return schemaFactory();
            });
        }

        public void Prime(ApiSchemaDocuments documents) => _inner.Prime(documents);
    }
}
