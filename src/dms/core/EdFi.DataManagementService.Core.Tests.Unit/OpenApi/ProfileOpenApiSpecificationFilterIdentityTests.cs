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
/// School in a profile document derived from the Data Standard 5.2 package, with the resource
/// identity members read from the same package as ApiService reads them. School is identified by
/// its schoolId scalar, which has no UniqueId suffix, and requires nameOfInstitution. The rule
/// lists every other required member of School but neither of these, as the
/// school-includeonly-omits-nameofinstitution integration fixture does. The request and response
/// pipelines keep schoolId whatever the rule, so the profile's schemas must keep it too.
/// </summary>
public abstract class ProfileOpenApiSchoolIdentityTests
{
    protected const string SchoolId = "schoolId";
    protected const string NameOfInstitution = "nameOfInstitution";
    protected const string ProfileName = "School-IncludeOnly-Omits-NameOfInstitution";

    protected JsonObject UnprofiledSchool { get; private set; } = null!;
    protected IReadOnlySet<string> SchoolIdentityMembers { get; private set; } = null!;
    protected JsonNode Profiled { get; private set; } = null!;

    /// <summary>
    /// The rule for School: it lists webSite and the required collections.
    /// </summary>
    protected static readonly ContentTypeDefinition SchoolRules = new(
        MemberSelection.IncludeOnly,
        [new PropertyRule("webSite")],
        [],
        [IncludeAllCollection("educationOrganizationCategories"), IncludeAllCollection("gradeLevels")],
        []
    );

    /// <summary>
    /// The School resource profile under test, with the rules as its read or write content type.
    /// </summary>
    protected abstract ResourceProfile SchoolProfile { get; }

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
        UnprofiledSchool = ProfileOpenApiCourseOfferingReferenceTests.SchemaOf(assembled, "EdFi_School");
        IReadOnlyDictionary<
            (string ProjectEndpointName, string ResourceName),
            IReadOnlySet<string>
        > identity = ProfileOpenApiSpecificationFilter.CollectResourceIdentityMembers(
            nodes,
            NullLogger.Instance
        );
        SchoolIdentityMembers = identity[("ed-fi", "school")];

        Profiled = new ProfileOpenApiSpecificationFilter(
            NullLogger.Instance
        ).CreateProfileSpecificationByProjectResource(
            assembled,
            new ProfileDefinition(ProfileName, [SchoolProfile]),
            identity
        );
    }

    [Test]
    public void It_starts_from_a_School_identified_by_schoolId_that_requires_nameOfInstitution()
    {
        SchoolIdentityMembers.Should().BeEquivalentTo(SchoolId);
        ProfileOpenApiCourseOfferingReferenceTests
            .RequiredNames(UnprofiledSchool)
            .Should()
            .Contain([SchoolId, NameOfInstitution]);
    }

    /// <summary>
    /// The schema an operation's request body or 200 response gives for a media type, found by
    /// following its $ref.
    /// </summary>
    protected JsonObject SchemaOfOperation(string path, string method, string mediaType)
    {
        JsonNode operation = Profiled["paths"]![path]![method]!;
        JsonNode content =
            method == "get"
                ? operation["responses"]!["200"]!["content"]!
                : operation["requestBody"]!["content"]!;
        string reference = content[mediaType]!["schema"]!["$ref"]!.GetValue<string>();

        reference.Should().StartWith("#/components/schemas/");
        return ProfileOpenApiCourseOfferingReferenceTests.SchemaOf(
            Profiled,
            reference["#/components/schemas/".Length..]
        );
    }

    private static CollectionRule IncludeAllCollection(string name) =>
        new(name, MemberSelection.IncludeAll, null, null, null, null, null, null);
}

/// <summary>
/// A write-only rule. A generated client follows each write route to the profile's writable
/// schema, which must require schoolId so that the client sends it.
/// </summary>
[TestFixture]
public class Given_a_write_only_IncludeOnly_School_profile_in_the_DataStandard52_document
    : ProfileOpenApiSchoolIdentityTests
{
    protected override ResourceProfile SchoolProfile { get; } =
        new("School", null, null, SchoolRules) { Project = new ProfileResourceProject("Ed-Fi", "ed-fi") };

    [TestCase("/ed-fi/schools", "post")]
    [TestCase("/ed-fi/schools/{id}", "put")]
    public void It_requires_schoolId_and_omits_nameOfInstitution_in_the_schema_of_each_write_route(
        string path,
        string method
    )
    {
        JsonObject schema = SchemaOfOperation(
            path,
            method,
            $"application/vnd.ed-fi.school.{ProfileName.ToLowerInvariant()}.writable+json"
        );

        ProfileOpenApiCourseOfferingReferenceTests.PropertyNames(schema).Should().Contain(SchoolId);
        ProfileOpenApiCourseOfferingReferenceTests.RequiredNames(schema).Should().Contain(SchoolId);
        ProfileOpenApiCourseOfferingReferenceTests
            .PropertyNames(schema)
            .Should()
            .NotContain(NameOfInstitution);
        ProfileOpenApiCourseOfferingReferenceTests
            .RequiredNames(schema)
            .Should()
            .NotContain(NameOfInstitution);
    }
}

/// <summary>
/// A read-only rule. A GET returns schoolId whatever the rule, so the readable schema keeps it.
/// </summary>
[TestFixture]
public class Given_a_read_only_IncludeOnly_School_profile_in_the_DataStandard52_document
    : ProfileOpenApiSchoolIdentityTests
{
    protected override ResourceProfile SchoolProfile { get; } =
        new("School", null, SchoolRules, null) { Project = new ProfileResourceProject("Ed-Fi", "ed-fi") };

    [Test]
    public void It_keeps_schoolId_and_omits_nameOfInstitution_in_the_readable_schema()
    {
        JsonObject schema = SchemaOfOperation(
            "/ed-fi/schools/{id}",
            "get",
            $"application/vnd.ed-fi.school.{ProfileName.ToLowerInvariant()}.readable+json"
        );

        ProfileOpenApiCourseOfferingReferenceTests.PropertyNames(schema).Should().Contain(SchoolId);
        ProfileOpenApiCourseOfferingReferenceTests.RequiredNames(schema).Should().Contain(SchoolId);
        ProfileOpenApiCourseOfferingReferenceTests
            .PropertyNames(schema)
            .Should()
            .NotContain(NameOfInstitution);
    }
}
