// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.OpenApi;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Tests.Unit.ApiSchema;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.OpenApi;

/// <summary>
/// Reference objects of CourseOffering in a profile document derived from the Data Standard 5.2
/// package, with the resource identity members read from the same package as ApiService reads
/// them. CourseOffering requires courseReference, which lies outside its identity, and its
/// identity includes schoolReference and sessionReference.
/// </summary>
public abstract class ProfileOpenApiCourseOfferingReferenceTests
{
    protected const string CourseReference = "courseReference";
    protected const string SchoolReference = "schoolReference";
    protected const string SessionReference = "sessionReference";

    protected JsonObject UnprofiledCourseOffering { get; private set; } = null!;
    protected IReadOnlyDictionary<
        (string ProjectEndpointName, string ResourceName),
        IReadOnlySet<string>
    > IdentityMembers { get; private set; } = null!;
    protected JsonObject ReadableCourseOffering { get; private set; } = null!;
    protected JsonObject WritableCourseOffering { get; private set; } = null!;

    /// <summary>
    /// The read and write rules for CourseOffering.
    /// </summary>
    protected abstract ContentTypeDefinition CourseOfferingRules { get; }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        ApiSchemaDocumentNodes nodes = new(
            PackagedApiSchemaContract.LoadPackagedRootNode("DataStandard52ApiSchemaPackageRoot"),
            []
        );
        JsonNode assembled = new OpenApiDocument(NullLogger.Instance).CreateDocument(
            nodes,
            OpenApiDocument.OpenApiDocumentType.Resource
        );
        UnprofiledCourseOffering = SchemaOf(assembled, "EdFi_CourseOffering");
        IdentityMembers = ProfileOpenApiSpecificationFilter.CollectResourceIdentityMembers(
            nodes,
            NullLogger.Instance
        );

        JsonNode profiled = new ProfileOpenApiSpecificationFilter(
            NullLogger.Instance
        ).CreateProfileSpecificationByProjectResource(
            assembled,
            new ProfileDefinition(
                "CourseOffering-References",
                [new ResourceProfile("CourseOffering", null, CourseOfferingRules, CourseOfferingRules)]
            ),
            IdentityMembers
        );

        ReadableCourseOffering = SchemaOf(profiled, "EdFi_CourseOffering_readable");
        WritableCourseOffering = SchemaOf(profiled, "EdFi_CourseOffering_writable");
    }

    protected static ObjectRule ReferenceRule(string name) =>
        new(name, MemberSelection.IncludeAll, null, null, null, null, null);

    internal static JsonObject SchemaOf(JsonNode document, string schemaName) =>
        document["components"]!["schemas"]![schemaName]!.AsObject();

    internal static IEnumerable<string> PropertyNames(JsonObject schema) =>
        schema["properties"]!.AsObject().Select(property => property.Key);

    internal static IEnumerable<string> RequiredNames(JsonObject schema) =>
        schema["required"]!.AsArray().Select(name => name!.GetValue<string>());
}

/// <summary>
/// An ExcludeOnly rule that lists courseReference and the identity schoolReference in Object
/// elements. The request and response pipelines exclude courseReference and keep the identity
/// reference, so the readable and writable schemas remove courseReference and keep
/// schoolReference and sessionReference.
/// </summary>
[TestFixture]
public class Given_an_ExcludeOnly_profile_listing_CourseOffering_references_in_the_DataStandard52_document
    : ProfileOpenApiCourseOfferingReferenceTests
{
    protected override ContentTypeDefinition CourseOfferingRules { get; } =
        new(
            MemberSelection.ExcludeOnly,
            [],
            [ReferenceRule(CourseReference), ReferenceRule(SchoolReference)],
            [],
            []
        );

    [Test]
    public void It_starts_from_a_document_that_requires_the_non_identity_reference()
    {
        PropertyNames(UnprofiledCourseOffering).Should().Contain(CourseReference);
        RequiredNames(UnprofiledCourseOffering).Should().Contain(CourseReference);
        IdentityMembers[("ed-fi", "courseoffering")]
            .Should()
            .BeEquivalentTo("localCourseCode", SchoolReference, SessionReference);
    }

    [Test]
    public void It_removes_the_non_identity_reference_from_the_writable_schema()
    {
        PropertyNames(WritableCourseOffering).Should().NotContain(CourseReference);
        RequiredNames(WritableCourseOffering).Should().NotContain(CourseReference);
    }

    [Test]
    public void It_removes_the_non_identity_reference_from_the_readable_schema()
    {
        PropertyNames(ReadableCourseOffering).Should().NotContain(CourseReference);
        RequiredNames(ReadableCourseOffering).Should().NotContain(CourseReference);
    }

    [Test]
    public void It_keeps_the_identity_references_in_the_writable_schema()
    {
        PropertyNames(WritableCourseOffering).Should().Contain([SchoolReference, SessionReference]);
        RequiredNames(WritableCourseOffering).Should().Contain([SchoolReference, SessionReference]);
    }

    [Test]
    public void It_keeps_the_identity_references_in_the_readable_schema()
    {
        PropertyNames(ReadableCourseOffering).Should().Contain([SchoolReference, SessionReference]);
        RequiredNames(ReadableCourseOffering).Should().Contain([SchoolReference, SessionReference]);
    }
}

/// <summary>
/// An ExcludeOnly rule that lists courseReference in a Collection element, the wrong kind for a
/// reference object. Writes ignore the element and still require courseReference, so the
/// writable schema keeps it.
/// </summary>
[TestFixture]
public class Given_an_ExcludeOnly_profile_listing_the_CourseOffering_course_reference_as_a_collection
    : ProfileOpenApiCourseOfferingReferenceTests
{
    protected override ContentTypeDefinition CourseOfferingRules { get; } =
        new(
            MemberSelection.ExcludeOnly,
            [],
            [],
            [
                new CollectionRule(
                    CourseReference,
                    MemberSelection.IncludeAll,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null
                ),
            ],
            []
        );

    [Test]
    public void It_keeps_the_reference_in_the_writable_schema()
    {
        PropertyNames(WritableCourseOffering).Should().Contain(CourseReference);
        RequiredNames(WritableCourseOffering).Should().Contain(CourseReference);
    }
}

/// <summary>
/// A custom resource whose OpenAPI fragment does not mark its identity: Widget's identity is
/// widgetCode and schoolReference by its identityJsonPaths, and neither reference in its
/// schema carries x-Ed-Fi-isIdentity. An ExcludeOnly rule lists both references.
/// </summary>
public abstract class ProfileOpenApiUnmarkedIdentityReferenceTests
{
    protected const string SchoolReference = "schoolReference";
    protected const string CourseReference = "courseReference";

    private JsonObject _readableWidget = null!;
    private JsonObject _writableWidget = null!;

    /// <summary>
    /// The identity members handed to the filter, or null for a caller without them.
    /// </summary>
    protected abstract IReadOnlyDictionary<string, IReadOnlySet<string>>? IdentityMembers { get; }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        ContentTypeDefinition listsBothReferences = new(
            MemberSelection.ExcludeOnly,
            [],
            [
                new ObjectRule(SchoolReference, MemberSelection.IncludeAll, null, null, null, null, null),
                new ObjectRule(CourseReference, MemberSelection.IncludeAll, null, null, null, null, null),
            ],
            [],
            []
        );

        JsonNode profiled = new ProfileOpenApiSpecificationFilter(
            NullLogger.Instance
        ).CreateProfileSpecification(
            WidgetSpecification(),
            new ProfileDefinition(
                "Widget-Excludes-References",
                [new ResourceProfile("Widget", null, listsBothReferences, listsBothReferences)]
            ),
            IdentityMembers
        );

        _readableWidget = ProfileOpenApiCourseOfferingReferenceTests.SchemaOf(
            profiled,
            "EdFi_Widget_readable"
        );
        _writableWidget = ProfileOpenApiCourseOfferingReferenceTests.SchemaOf(
            profiled,
            "EdFi_Widget_writable"
        );
    }

    protected void AssertKept(string reference)
    {
        foreach (JsonObject schema in new[] { _readableWidget, _writableWidget })
        {
            ProfileOpenApiCourseOfferingReferenceTests.PropertyNames(schema).Should().Contain(reference);
            ProfileOpenApiCourseOfferingReferenceTests.RequiredNames(schema).Should().Contain(reference);
        }
    }

    protected void AssertRemoved(string reference)
    {
        foreach (JsonObject schema in new[] { _readableWidget, _writableWidget })
        {
            ProfileOpenApiCourseOfferingReferenceTests.PropertyNames(schema).Should().NotContain(reference);
            ProfileOpenApiCourseOfferingReferenceTests.RequiredNames(schema).Should().NotContain(reference);
        }
    }

    /// <summary>
    /// Widget's identity members, as the collector reads them from a custom ApiSchema that has no
    /// OpenAPI fragments at all, keyed by resource name alone, as a caller of the public
    /// <see cref="ProfileOpenApiSpecificationFilter.CreateProfileSpecification"/> passes them.
    /// </summary>
    protected static IReadOnlyDictionary<string, IReadOnlySet<string>> WidgetIdentityMembers() =>
        new Dictionary<string, IReadOnlySet<string>>
        {
            ["widget"] = ProfileOpenApiSpecificationFilter.CollectResourceIdentityMembers(
                new ApiSchemaBuilder()
                    .WithStartProject("ed-fi", "5.0.0")
                    .WithStartResource("Widget")
                    .WithIdentityJsonPaths(["$.widgetCode", "$.schoolReference.schoolId"])
                    .WithEndResource()
                    .WithEndProject()
                    .AsApiSchemaNodes(),
                NullLogger.Instance
            )[("ed-fi", "widget")],
        };

    private static JsonNode WidgetSpecification()
    {
        JsonObject WidgetOperation(string method) =>
            method == "get"
                ? new JsonObject
                {
                    ["responses"] = new JsonObject
                    {
                        ["200"] = new JsonObject
                        {
                            ["content"] = new JsonObject
                            {
                                ["application/json"] = new JsonObject
                                {
                                    ["schema"] = new JsonObject
                                    {
                                        ["$ref"] = "#/components/schemas/EdFi_Widget",
                                    },
                                },
                            },
                        },
                    },
                }
                : new JsonObject
                {
                    ["requestBody"] = new JsonObject
                    {
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/EdFi_Widget" },
                            },
                        },
                    },
                    ["responses"] = new JsonObject { ["204"] = new JsonObject { ["description"] = "Done" } },
                };

        return new JsonObject
        {
            ["openapi"] = "3.0.0",
            ["info"] = new JsonObject { ["title"] = "Ed-Fi Resources API", ["version"] = "1.0.0" },
            ["paths"] = new JsonObject
            {
                ["/ed-fi/widgets"] = new JsonObject
                {
                    ["get"] = WidgetOperation("get"),
                    ["post"] = WidgetOperation("post"),
                },
                ["/ed-fi/widgets/{id}"] = new JsonObject
                {
                    ["get"] = WidgetOperation("get"),
                    ["put"] = WidgetOperation("put"),
                },
            },
            ["components"] = new JsonObject
            {
                ["schemas"] = new JsonObject
                {
                    ["EdFi_Widget"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("widgetCode", SchoolReference, CourseReference),
                        ["properties"] = new JsonObject
                        {
                            ["id"] = new JsonObject { ["type"] = "string" },
                            ["widgetCode"] = new JsonObject { ["type"] = "string" },
                            [SchoolReference] = new JsonObject
                            {
                                ["$ref"] = "#/components/schemas/EdFi_School_Reference",
                            },
                            [CourseReference] = new JsonObject
                            {
                                ["$ref"] = "#/components/schemas/EdFi_Course_Reference",
                            },
                        },
                    },
                    ["EdFi_School_Reference"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["schoolId"] = new JsonObject { ["type"] = "integer" },
                        },
                    },
                    ["EdFi_Course_Reference"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["courseCode"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
        };
    }
}

/// <summary>
/// With Widget's identity members, the unmarked identity reference is kept and the other
/// reference is removed.
/// </summary>
[TestFixture]
public class Given_a_profile_listing_an_unmarked_identity_reference_with_the_resource_identity_members
    : ProfileOpenApiUnmarkedIdentityReferenceTests
{
    protected override IReadOnlyDictionary<string, IReadOnlySet<string>>? IdentityMembers { get; } =
        WidgetIdentityMembers();

    [Test]
    public void It_reads_the_identity_members_from_the_identity_json_paths()
    {
        IdentityMembers!["widget"].Should().BeEquivalentTo("widgetCode", SchoolReference);
    }

    [Test]
    public void It_keeps_the_unmarked_identity_reference() => AssertKept(SchoolReference);

    [Test]
    public void It_removes_the_non_identity_reference() => AssertRemoved(CourseReference);
}

/// <summary>
/// Without identity members, every reference is kept, as before the filter used them.
/// </summary>
[TestFixture]
public class Given_a_profile_listing_references_without_the_resource_identity_members
    : ProfileOpenApiUnmarkedIdentityReferenceTests
{
    protected override IReadOnlyDictionary<string, IReadOnlySet<string>>? IdentityMembers => null;

    [Test]
    public void It_keeps_the_identity_reference() => AssertKept(SchoolReference);

    [Test]
    public void It_keeps_the_non_identity_reference() => AssertKept(CourseReference);
}
