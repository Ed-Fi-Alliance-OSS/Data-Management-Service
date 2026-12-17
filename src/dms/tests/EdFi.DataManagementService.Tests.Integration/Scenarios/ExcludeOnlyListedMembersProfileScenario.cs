// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Npgsql;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// A collection, object or extension that an ExcludeOnly rule lists is excluded in full, whatever the
/// member selection of its own element. Runs the reproduction steps
/// against Data Standard 5.2 with TPDM through the profiles in
/// <c>Fixtures/Profiles/AuthoritativeDs52Tpdm</c>.
/// </summary>
internal static class ExcludeOnlyListedMembersProfileScenario
{
    private const string StandardJsonContentType = "application/json";
    private const string DataPolicyEnforcedType = "urn:ed-fi:api:data-policy-enforced";
    private const string InvalidProfileUsageType = "urn:ed-fi:api:profile:invalid-profile-usage";

    private const string SchoolsEndpoint = "/data/ed-fi/schools";
    private const string LearningStandardsEndpoint = "/data/ed-fi/learningStandards";
    private const string PostSecondaryInstitutionsEndpoint = "/data/ed-fi/postSecondaryInstitutions";
    private const string AssessmentsEndpoint = "/data/ed-fi/assessments";
    private const string GraduationPlansEndpoint = "/data/ed-fi/graduationPlans";
    private const string SchoolYearTypesEndpoint = "/data/ed-fi/schoolYearTypes";
    private const string StudentsEndpoint = "/data/ed-fi/students";
    private const string StudentSchoolAssociationsEndpoint = "/data/ed-fi/studentSchoolAssociations";

    private const string CollectionsReadable =
        "application/vnd.ed-fi.school.sample-profile-resource-excludeonly.readable+json";
    private const string CollectionsWritable =
        "application/vnd.ed-fi.school.sample-profile-resource-excludeonly.writable+json";
    private const string LearningStandardReadable =
        "application/vnd.ed-fi.learningstandard.excludeonly-object-and-extension.readable+json";
    private const string LearningStandardWritable =
        "application/vnd.ed-fi.learningstandard.excludeonly-object-and-extension.writable+json";
    private const string SchoolExtensionReadable =
        "application/vnd.ed-fi.school.excludeonly-object-and-extension.readable+json";
    private const string SchoolExtensionWritable =
        "application/vnd.ed-fi.school.excludeonly-object-and-extension.writable+json";
    private const string GraduationPlanReadable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-excludes-performancelevel.readable+json";
    private const string GraduationPlanWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-excludes-performancelevel.writable+json";
    private const string MismatchedKindsWritable =
        "application/vnd.ed-fi.school.excludeonly-mismatched-kinds.writable+json";
    private const string IncludeOnlyMismatchedKindsWritable =
        "application/vnd.ed-fi.school.includeonly-mismatched-kinds.writable+json";
    private const string AssessmentReferenceWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-excludes-assessmentreference.writable+json";
    private const string AssessmentReferencePropertyWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-excludes-assessmentreference-property.writable+json";
    private const string AssessmentReferenceIncludedWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-includes-assessmentreference.writable+json";
    private const string IncludeOnlyScoresReadable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-includeonly-scores.readable+json";
    private const string IncludeOnlyScoresWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-includeonly-scores.writable+json";
    private const string AssessmentReferenceNamespaceReadable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-assessmentreference-includeonly-namespace.readable+json";
    private const string AssessmentReferenceNamespaceWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-assessmentreference-includeonly-namespace.writable+json";
    private const string UnnamedObjectWritable =
        "application/vnd.ed-fi.learningstandard.excludeonly-collection-beside-unnamed-object.writable+json";
    private const string IncludeOnlyUnnamedObjectWritable =
        "application/vnd.ed-fi.learningstandard.includeonly-description-beside-unnamed-object.writable+json";
    private const string IncludeOnlyObjectRuleWritable =
        "application/vnd.ed-fi.learningstandard.includeonly-object-rule-naming-inlined-object.writable+json";
    private const string ExtensionWithObjectWritable =
        "application/vnd.ed-fi.school.excludeonly-extension-with-object.writable+json";
    private const string ExtensionObjectWritable =
        "application/vnd.ed-fi.school.excludeonly-extension-object.writable+json";
    private const string DataValidationFailedType = "urn:ed-fi:api:bad-request:data-validation-failed";
    private const string UnresolvedReferenceType = "urn:ed-fi:api:data-conflict:unresolved-reference";
    private const string ContentStandardExcludesAuthorsWritable =
        "application/vnd.ed-fi.assessment.assessment-contentstandard-excludes-authors.writable+json";
    private const string SurveysEndpoint = "/data/ed-fi/surveys";
    private const string SurveySchoolYearExcludedWritable =
        "application/vnd.ed-fi.survey.survey-excludes-schoolyeartypereference.writable+json";
    private const string SurveySchoolYearPropertyExcludedWritable =
        "application/vnd.ed-fi.survey.survey-excludes-schoolyeartypereference-property.writable+json";
    private const string BellSchedulesEndpoint = "/data/ed-fi/bellSchedules";
    private const string ClassPeriodsEndpoint = "/data/ed-fi/classPeriods";
    private const string ClassPeriodReferenceWritable =
        "application/vnd.ed-fi.bellschedule.classperiods-excludes-classperiodreference.writable+json";
    private const string IdentityReferenceWritable =
        "application/vnd.ed-fi.studentschoolassociation.excludeonly-identity-reference.writable+json";
    private const string ExcludesNameOfInstitutionWritable =
        "application/vnd.ed-fi.school.school-excludes-nameofinstitution.writable+json";
    private const string IncludeOnlyOmitsNameOfInstitutionWritable =
        "application/vnd.ed-fi.school.school-includeonly-omits-nameofinstitution.writable+json";
    private const string InternationalAddressCountryExcludedWritable =
        "application/vnd.ed-fi.school.school-internationaladdresses-excludes-countrydescriptor.writable+json";
    private const string InternationalAddressHiddenCountryFilterWritable =
        "application/vnd.ed-fi.school.school-internationaladdresses-filter-hidden-countrydescriptor.writable+json";
    private const string PerformanceLevelReportingMethodExcludedWritable =
        "application/vnd.ed-fi.graduationplan.requiredassessment-performancelevel-excludes-reportingmethod.writable+json";
    private const string AddressLocaleFilterReadable =
        "application/vnd.ed-fi.school.school-addresses-filter-localedescriptor.readable+json";
    private const string PropertyGradeLevelsReadable =
        "application/vnd.ed-fi.school.school-excludeonly-property-gradelevels.readable+json";
    private const string PropertyGradeLevelsWritable =
        "application/vnd.ed-fi.school.school-excludeonly-property-gradelevels.writable+json";
    private const string PropertyContentStandardReadable =
        "application/vnd.ed-fi.learningstandard.learningstandard-excludeonly-property-contentstandard.readable+json";
    private const string PropertyContentStandardWritable =
        "application/vnd.ed-fi.learningstandard.learningstandard-excludeonly-property-contentstandard.writable+json";
    private const string IncludeOnlyPropertyGradeLevelsReadable =
        "application/vnd.ed-fi.school.school-includeonly-property-gradelevels.readable+json";
    private const string IncludeOnlyExtensionPropertyReferenceReadable =
        "application/vnd.ed-fi.school.school-includeonly-extension-property-reference.readable+json";
    private const string IncludeOnlyPropertyContentStandardWritable =
        "application/vnd.ed-fi.learningstandard.includeonly-property-rule-naming-inlined-object.writable+json";
    private const string CoursesEndpoint = "/data/ed-fi/courses";
    private const string IncludeOnlyOmitsIdentificationCodesWritable =
        "application/vnd.ed-fi.course.course-includeonly-omits-identificationcodes.writable+json";

    private static readonly string[] _fourGrades =
    [
        "First grade",
        "Second grade",
        "Third grade",
        "Fourth grade",
    ];

    // ---------------------------------------------------------------------------------------------
    // Collections (reproduction steps 1 to 4)
    // ---------------------------------------------------------------------------------------------

    public static async Task It_leaves_out_the_listed_collections_on_read(ApiIntegrationHarness harness)
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593101));

        JsonObject read = await GetAsync(harness, location, CollectionsReadable);

        read.ContainsKey("addresses").Should().BeFalse("the read rule lists addresses: " + read);
        read.ContainsKey("schoolCategories").Should().BeFalse("the read rule lists schoolCategories");
        read.ContainsKey("nameOfInstitution").Should().BeFalse("the read rule lists nameOfInstitution");
        read["gradeLevels"]!.AsArray().Should().HaveCount(4, "the read rule does not list gradeLevels");
        read["internationalAddresses"]!.AsArray().Should().HaveCount(1);
        read["webSite"]!.GetValue<string>().Should().Be("https://original.example.org");
    }

    public static async Task It_keeps_the_listed_collections_as_stored_on_put(ApiIntegrationHarness harness)
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593102));

        // Same-count changes to both listed collections: four different grades and one changed
        // international address.
        JsonObject put = SchoolWithCollections(593102);
        put["id"] = location.Split('/')[^1];
        put["gradeLevels"] = GradeLevels("Second grade", "Third grade", "Fourth grade", "Fifth grade");
        put["internationalAddresses"]![0]!["addressLine1"] = "2 Changed Street";
        put["nameOfInstitution"] = "Changed Name";
        put["shortNameOfInstitution"] = "Changed";
        put["webSite"] = "https://changed.example.org";

        using HttpResponseMessage putResponse = await SendAsync(
            harness,
            HttpMethod.Put,
            location,
            put,
            CollectionsWritable
        );
        putResponse
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        AssertListedCollectionsAsSeeded(stored, 593102);
        stored["nameOfInstitution"]!.GetValue<string>().Should().Be("Changed Name");
        stored["shortNameOfInstitution"]!.GetValue<string>().Should().Be("Original");
        stored["webSite"]!.GetValue<string>().Should().Be("https://original.example.org");
    }

    public static async Task It_keeps_the_listed_collections_when_a_put_changes_their_item_count(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593125));

        // Reproduction step 3: three gradeLevels, an empty internationalAddresses, and new values for
        // nameOfInstitution, shortNameOfInstitution and webSite.
        JsonObject put = SchoolWithCollections(593125, gradeCount: 3, internationalAddresses: false);
        put["id"] = location.Split('/')[^1];
        put["nameOfInstitution"] = "Changed Name";
        put["shortNameOfInstitution"] = "Changed";
        put["webSite"] = "https://changed.example.org";

        using HttpResponseMessage putResponse = await SendAsync(
            harness,
            HttpMethod.Put,
            location,
            put,
            CollectionsWritable
        );
        putResponse
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        AssertListedCollectionsAsSeeded(stored, 593125);
        stored["nameOfInstitution"]!.GetValue<string>().Should().Be("Changed Name");
        stored["shortNameOfInstitution"]!.GetValue<string>().Should().Be("Original");
        stored["webSite"]!.GetValue<string>().Should().Be("https://original.example.org");
    }

    public static async Task It_refuses_a_create_and_accepts_an_update_by_post(ApiIntegrationHarness harness)
    {
        await SeedDescriptorsAsync(harness);

        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                SchoolWithCollections(593103),
                CollectionsWritable
            )
        )
        {
            string body = await createResponse.Content.ReadAsStringAsync();
            createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType);
        }

        JsonArray afterRefusal = await GetManyAsync(harness, $"{SchoolsEndpoint}?schoolId=593103");
        afterRefusal.Should().BeEmpty("a refused create must not store the school");

        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593104));
        JsonObject update = SchoolWithCollections(593104, gradeCount: 1, internationalAddresses: false);
        update["nameOfInstitution"] = "Updated By Post";

        using (
            HttpResponseMessage updateResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                update,
                CollectionsWritable
            )
        )
        {
            updateResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, await updateResponse.Content.ReadAsStringAsync());
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        AssertListedCollectionsAsSeeded(stored, 593104);
        stored["nameOfInstitution"]!.GetValue<string>().Should().Be("Updated By Post");
    }

    public static async Task It_accepts_a_write_that_omits_the_listed_required_collections(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593113));

        // gradeLevels is required, but the profile lists it, so the write keeps it as stored.
        JsonObject put = SchoolWithCollections(593113);
        put.Remove("gradeLevels");
        put.Remove("internationalAddresses");
        put["id"] = location.Split('/')[^1];
        put["nameOfInstitution"] = "Put Without Collections";
        using (
            HttpResponseMessage putResponse = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                CollectionsWritable
            )
        )
        {
            putResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());
        }

        JsonObject afterPut = await GetAsync(harness, location, StandardJsonContentType);
        AssertListedCollectionsAsSeeded(afterPut, 593113);
        afterPut["nameOfInstitution"]!.GetValue<string>().Should().Be("Put Without Collections");

        JsonObject update = SchoolWithCollections(593113);
        update.Remove("gradeLevels");
        update.Remove("internationalAddresses");
        update["nameOfInstitution"] = "Post Without Collections";
        using (
            HttpResponseMessage updateResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                update,
                CollectionsWritable
            )
        )
        {
            updateResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, await updateResponse.Content.ReadAsStringAsync());
        }

        JsonObject afterUpdate = await GetAsync(harness, location, StandardJsonContentType);
        AssertListedCollectionsAsSeeded(afterUpdate, 593113);
        afterUpdate["nameOfInstitution"]!.GetValue<string>().Should().Be("Post Without Collections");

        JsonObject create = SchoolWithCollections(593114);
        create.Remove("gradeLevels");
        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                create,
                CollectionsWritable
            )
        )
        {
            string body = await createResponse.Content.ReadAsStringAsync();
            createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType);
        }

        (await GetManyAsync(harness, $"{SchoolsEndpoint}?schoolId=593114")).Should().BeEmpty();
    }

    /// <summary>
    /// As in the ODS/API, an element excludes the member it names whatever its kind: Object elements
    /// name the gradeLevels collection and the webSite scalar, and a Collection element names the
    /// required nameOfInstitution scalar. A PUT keeps all three as stored whether it changes them or
    /// omits them.
    /// </summary>
    public static async Task It_keeps_every_member_listed_as_another_kind_as_stored(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593118));

        JsonObject omitting = SchoolWithCollections(593118);
        omitting.Remove("gradeLevels");
        omitting.Remove("webSite");
        omitting.Remove("nameOfInstitution");
        JsonObject changing = SchoolWithCollections(593118, gradeCount: 2);
        changing["nameOfInstitution"] = "Changed Name";
        changing["webSite"] = "https://changed.example.org";

        foreach (JsonObject put in new[] { omitting, changing })
        {
            put["id"] = location.Split('/')[^1];
            using HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                MismatchedKindsWritable
            );
            response
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["nameOfInstitution"]!.GetValue<string>().Should().Be("Original Name", stored.ToString());
        stored["webSite"]!.GetValue<string>().Should().Be("https://original.example.org", stored.ToString());
        GradeDescriptors(stored).Should().HaveCount(4, stored.ToString());
    }

    /// <summary>
    /// The rule lists the required gradeLevels collection and nameOfInstitution scalar under elements of
    /// another kind, which still excludes them, so a POST that creates a School is refused.
    /// </summary>
    public static async Task It_refuses_a_create_whose_rule_lists_required_members_as_another_kind(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            SchoolsEndpoint,
            SchoolWithCollections(593121),
            MismatchedKindsWritable
        );
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType, body);
        (await GetManyAsync(harness, $"{SchoolsEndpoint}?schoolId=593121")).Should().BeEmpty();
    }

    /// <summary>
    /// As in the ODS/API, an IncludeOnly rule includes the required gradeLevels collection that it
    /// lists as an Object, so the profile can create a School and stores its grade levels.
    /// </summary>
    public static async Task It_creates_a_school_whose_IncludeOnly_rule_lists_a_required_collection_as_an_object(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            SchoolsEndpoint,
            SchoolWithCollections(593126),
            IncludeOnlyMismatchedKindsWritable
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, LocationPath(response), StandardJsonContentType);
        GradeDescriptors(stored)
            .Should()
            .BeEquivalentTo(GradeDescriptors(SchoolWithCollections(593126)), stored.ToString());
        stored
            .ContainsKey("webSite")
            .Should()
            .BeFalse("the IncludeOnly rule does not list webSite: " + stored);
    }

    // ---------------------------------------------------------------------------------------------
    // Object (reproduction steps 5 to 8)
    // ---------------------------------------------------------------------------------------------

    public static async Task It_leaves_out_and_keeps_the_listed_object(ApiIntegrationHarness harness)
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593107));
        string location = await CreateAsync(
            harness,
            LearningStandardsEndpoint,
            LearningStandard(
                "LISTED-MEMBERS-LS-1",
                "Original description",
                "A",
                mandatingEducationOrganizationId: 593107
            )
        );

        JsonObject read = await GetAsync(harness, location, LearningStandardReadable);
        read.ContainsKey("contentStandard").Should().BeFalse("the read rule lists contentStandard: " + read);
        read["description"]!.GetValue<string>().Should().Be("Original description");

        // The changed object also references an education organization that does not exist, which
        // must not reach reference resolution.
        JsonObject put = LearningStandard(
            "LISTED-MEMBERS-LS-1",
            "Changed description",
            "B",
            mandatingEducationOrganizationId: 999999999
        );
        put["id"] = location.Split('/')[^1];
        using HttpResponseMessage putResponse = await SendAsync(
            harness,
            HttpMethod.Put,
            location,
            put,
            LearningStandardWritable
        );
        putResponse
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["contentStandard"]!["title"]!.GetValue<string>().Should().Be("A");
        stored["contentStandard"]!["version"]!.GetValue<string>().Should().Be("A-version");
        stored["contentStandard"]!["mandatingEducationOrganizationReference"]!["educationOrganizationId"]!
            .GetValue<long>()
            .Should()
            .Be(593107, "the reference inside the listed object keeps its stored binding: " + stored);
        stored["description"]!.GetValue<string>().Should().Be("Changed description");
    }

    public static async Task It_refuses_to_create_a_resource_whose_listed_object_is_required(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            LearningStandardsEndpoint,
            LearningStandard("LISTED-MEMBERS-LS-2", "New", "A"),
            LearningStandardWritable
        );
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType);
        (await GetManyAsync(harness, $"{LearningStandardsEndpoint}?learningStandardId=LISTED-MEMBERS-LS-2"))
            .Should()
            .BeEmpty();
    }

    public static async Task It_accepts_a_write_that_omits_the_listed_required_object(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593115));
        string location = await CreateAsync(
            harness,
            LearningStandardsEndpoint,
            LearningStandard(
                "LISTED-MEMBERS-LS-3",
                "Original description",
                "A",
                mandatingEducationOrganizationId: 593115
            )
        );

        // contentStandard is required, but the profile lists it, so the write keeps it as stored.
        JsonObject put = LearningStandard("LISTED-MEMBERS-LS-3", "Put description", "B");
        put.Remove("contentStandard");
        put["id"] = location.Split('/')[^1];
        using (
            HttpResponseMessage putResponse = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                LearningStandardWritable
            )
        )
        {
            putResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());
        }

        JsonObject afterPut = await GetAsync(harness, location, StandardJsonContentType);
        AssertContentStandardAsSeeded(afterPut, 593115);
        afterPut["description"]!.GetValue<string>().Should().Be("Put description");

        JsonObject update = LearningStandard("LISTED-MEMBERS-LS-3", "Post description", "B");
        update.Remove("contentStandard");
        using (
            HttpResponseMessage updateResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                LearningStandardsEndpoint,
                update,
                LearningStandardWritable
            )
        )
        {
            updateResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, await updateResponse.Content.ReadAsStringAsync());
        }

        JsonObject afterUpdate = await GetAsync(harness, location, StandardJsonContentType);
        AssertContentStandardAsSeeded(afterUpdate, 593115);
        afterUpdate["description"]!.GetValue<string>().Should().Be("Post description");

        JsonObject create = LearningStandard("LISTED-MEMBERS-LS-4", "New", "A");
        create.Remove("contentStandard");
        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                LearningStandardsEndpoint,
                create,
                LearningStandardWritable
            )
        )
        {
            string body = await createResponse.Content.ReadAsStringAsync();
            createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType);
        }

        (await GetManyAsync(harness, $"{LearningStandardsEndpoint}?learningStandardId=LISTED-MEMBERS-LS-4"))
            .Should()
            .BeEmpty();
    }

    public static async Task It_ignores_a_submitted_listed_object_that_would_fail_validation(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593119));
        string location = await CreateAsync(
            harness,
            LearningStandardsEndpoint,
            LearningStandard(
                "LISTED-MEMBERS-LS-5",
                "Original description",
                "A",
                mandatingEducationOrganizationId: 593119
            )
        );

        // contentStandard.title allows 75 characters.
        string tooLongTitle = new('T', 76);

        JsonObject put = LearningStandard("LISTED-MEMBERS-LS-5", "Put description", tooLongTitle);
        put["id"] = location.Split('/')[^1];
        using (
            HttpResponseMessage putResponse = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                LearningStandardWritable
            )
        )
        {
            putResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());
        }

        JsonObject afterPut = await GetAsync(harness, location, StandardJsonContentType);
        AssertContentStandardAsSeeded(afterPut, 593119);
        afterPut["description"]!.GetValue<string>().Should().Be("Put description");

        using (
            HttpResponseMessage updateResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                LearningStandardsEndpoint,
                LearningStandard("LISTED-MEMBERS-LS-5", "Post description", tooLongTitle),
                LearningStandardWritable
            )
        )
        {
            updateResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, await updateResponse.Content.ReadAsStringAsync());
        }

        JsonObject afterUpdate = await GetAsync(harness, location, StandardJsonContentType);
        AssertContentStandardAsSeeded(afterUpdate, 593119);
        afterUpdate["description"]!.GetValue<string>().Should().Be("Post description");

        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                LearningStandardsEndpoint,
                LearningStandard("LISTED-MEMBERS-LS-6", "New", tooLongTitle),
                LearningStandardWritable
            )
        )
        {
            string body = await createResponse.Content.ReadAsStringAsync();
            createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType);
        }
    }

    public static async Task It_rejects_a_profile_whose_listed_object_carries_the_identity(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593112));
        await CreateAsync(
            harness,
            StudentsEndpoint,
            new JsonObject
            {
                ["studentUniqueId"] = "LISTED-MEMBERS-S-1",
                ["firstName"] = "Listed",
                ["lastSurname"] = "Identity",
                ["birthDate"] = "2012-01-01",
            }
        );

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            StudentSchoolAssociationsEndpoint,
            new JsonObject
            {
                ["studentReference"] = new JsonObject { ["studentUniqueId"] = "LISTED-MEMBERS-S-1" },
                ["schoolReference"] = new JsonObject { ["schoolId"] = 593112 },
                ["entryDate"] = "2026-08-01",
                ["entryGradeLevelDescriptor"] = Descriptor("GradeLevelDescriptor", "First grade"),
            },
            IdentityReferenceWritable
        );
        string body = await response.Content.ReadAsStringAsync();

        // Listing schoolReference excludes the association's identity, so the profile is rejected
        // when the catalog loads and a request that names it is refused.
        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable, body);
        JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(InvalidProfileUsageType, body);
        (
            await GetManyAsync(
                harness,
                $"{StudentSchoolAssociationsEndpoint}?studentUniqueId=LISTED-MEMBERS-S-1"
            )
        )
            .Should()
            .BeEmpty("a refused POST must not store the association");
    }

    // ---------------------------------------------------------------------------------------------
    // Extension (reproduction steps 9 to 11)
    // ---------------------------------------------------------------------------------------------

    public static async Task It_leaves_out_and_keeps_the_listed_extension(ApiIntegrationHarness harness)
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, PostSecondaryInstitutionsEndpoint, PostSecondaryInstitution(5931001));

        JsonObject school = SchoolWithCollections(593105);
        school["_ext"] = TpdmExtension(5931001);
        string location = await CreateAsync(harness, SchoolsEndpoint, school);

        JsonObject read = await GetAsync(harness, location, SchoolExtensionReadable);
        read.ContainsKey("_ext").Should().BeFalse("the read rule lists the only extension: " + read);

        // The omitted _ext and the unresolvable reference both stay out of the write, also when the
        // listed extension declares a rule for its object.
        foreach (
            (string contentType, JsonObject? ext, string name) in new[]
            {
                (SchoolExtensionWritable, (JsonObject?)null, "Changed Without Ext"),
                (SchoolExtensionWritable, TpdmExtension(999999999), "Changed With Unknown Ref"),
                (ExtensionWithObjectWritable, null, "Changed Without Ext Object Rule"),
                (
                    ExtensionWithObjectWritable,
                    TpdmExtension(999999999),
                    "Changed With Unknown Ref Object Rule"
                ),
            }
        )
        {
            JsonObject put = SchoolWithCollections(593105);
            put["id"] = location.Split('/')[^1];
            put["nameOfInstitution"] = name;
            if (ext is not null)
            {
                put["_ext"] = ext;
            }

            using HttpResponseMessage putResponse = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                contentType
            );
            putResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["nameOfInstitution"]!
                .GetValue<string>()
                .Should()
                .Be(put["nameOfInstitution"]!.GetValue<string>());
            stored["_ext"]!["tpdm"]!["postSecondaryInstitutionReference"]!["postSecondaryInstitutionId"]!
                .GetValue<long>()
                .Should()
                .Be(5931001, "the write rule lists tpdm: " + stored);
        }
    }

    public static async Task It_accepts_an_update_by_post_and_keeps_the_listed_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, PostSecondaryInstitutionsEndpoint, PostSecondaryInstitution(5931002));

        JsonObject school = SchoolWithCollections(593228);
        school["_ext"] = TpdmExtension(5931002);
        string location = await CreateAsync(harness, SchoolsEndpoint, school);

        // The omitted _ext and the unresolvable reference both stay out of the write, also when the
        // listed extension declares a rule for its object.
        foreach (
            (string contentType, JsonObject? ext, string name) in new[]
            {
                (SchoolExtensionWritable, (JsonObject?)null, "Posted Without Ext"),
                (SchoolExtensionWritable, TpdmExtension(999999999), "Posted With Unknown Ref"),
                (ExtensionWithObjectWritable, null, "Posted Without Ext Object Rule"),
                (
                    ExtensionWithObjectWritable,
                    TpdmExtension(999999999),
                    "Posted With Unknown Ref Object Rule"
                ),
            }
        )
        {
            JsonObject update = SchoolWithCollections(593228);
            update["nameOfInstitution"] = name;
            if (ext is not null)
            {
                update["_ext"] = ext;
            }

            using HttpResponseMessage updateResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                update,
                contentType
            );
            updateResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, await updateResponse.Content.ReadAsStringAsync());

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["nameOfInstitution"]!
                .GetValue<string>()
                .Should()
                .Be(update["nameOfInstitution"]!.GetValue<string>());
            stored["_ext"]!["tpdm"]!["postSecondaryInstitutionReference"]!["postSecondaryInstitutionId"]!
                .GetValue<long>()
                .Should()
                .Be(5931002, "the write rule lists tpdm: " + stored);
        }
    }

    public static async Task It_updates_a_school_whose_visible_extension_lists_its_only_reference(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, PostSecondaryInstitutionsEndpoint, PostSecondaryInstitution(5931003));

        JsonObject school = SchoolWithCollections(593229);
        school["_ext"] = TpdmExtension(5931003);
        string location = await CreateAsync(harness, SchoolsEndpoint, school);
        string id = location.Split('/')[^1];

        // tpdm stays visible and its rule lists postSecondaryInstitutionReference, the only member
        // tpdm has. Sending the reference leaves an empty tpdm object; omitting _ext leaves tpdm
        // absent. Either way the stored reference is kept.
        foreach (
            (HttpMethod method, string path, JsonObject? ext, string name) in new[]
            {
                (HttpMethod.Put, location, TpdmExtension(999999999), "Put With Ext"),
                (HttpMethod.Put, location, (JsonObject?)null, "Put Without Ext"),
                (HttpMethod.Post, SchoolsEndpoint, TpdmExtension(999999999), "Posted With Ext"),
                (HttpMethod.Post, SchoolsEndpoint, null, "Posted Without Ext"),
            }
        )
        {
            JsonObject update = SchoolWithCollections(593229);
            if (method == HttpMethod.Put)
            {
                update["id"] = id;
            }
            update["nameOfInstitution"] = name;
            if (ext is not null)
            {
                update["_ext"] = ext;
            }

            using HttpResponseMessage response = await SendAsync(
                harness,
                method,
                path,
                update,
                ExtensionObjectWritable
            );
            response
                .StatusCode.Should()
                .Be(
                    method == HttpMethod.Put ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                    $"{name}: {await response.Content.ReadAsStringAsync()}"
                );

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["nameOfInstitution"]!.GetValue<string>().Should().Be(name);
            long? storedPostSecondaryInstitutionId = stored["_ext"]
                ?["tpdm"]?["postSecondaryInstitutionReference"]?[
                    "postSecondaryInstitutionId"
                ]?.GetValue<long>();
            storedPostSecondaryInstitutionId
                .Should()
                .Be(5931003, $"{name}: the tpdm rule lists the reference: {stored}");
        }
    }

    public static async Task It_keeps_the_required_title_when_an_update_omits_a_content_standard_with_listed_authors(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            // The listed authors are excluded, so they are kept as stored, and contentStandard
            // with them. contentStandard must then keep its required title.
            string withAuthors = await CreateAsync(
                harness,
                AssessmentsEndpoint,
                AssessmentWithContentStandard($"LISTED-AUTHORS-{method.Method}", withAuthors: true)
            );
            // Nothing the profile hides is stored under contentStandard, so it is removed whole.
            string withoutAuthors = await CreateAsync(
                harness,
                AssessmentsEndpoint,
                AssessmentWithContentStandard($"NO-AUTHORS-{method.Method}", withAuthors: false)
            );

            foreach (string location in new[] { withAuthors, withoutAuthors })
            {
                JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
                JsonObject update = AssessmentWithContentStandard(
                    stored["assessmentIdentifier"]!.GetValue<string>(),
                    withAuthors: false
                );
                update.Remove("contentStandard");
                update["assessmentTitle"] = "Updated";
                string path = AssessmentsEndpoint;
                HttpStatusCode expectedStatus = HttpStatusCode.OK;
                if (method == HttpMethod.Put)
                {
                    update["id"] = location.Split('/')[^1];
                    path = location;
                    expectedStatus = HttpStatusCode.NoContent;
                }

                using HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    path,
                    update,
                    ContentStandardExcludesAuthorsWritable
                );
                response
                    .StatusCode.Should()
                    .Be(expectedStatus, $"{method}: {await response.Content.ReadAsStringAsync()}");
            }

            JsonObject keptAssessment = await GetAsync(harness, withAuthors, StandardJsonContentType);
            keptAssessment["assessmentTitle"]!.GetValue<string>().Should().Be("Updated");
            string? keptTitle = keptAssessment["contentStandard"]?["title"]?.GetValue<string>();
            keptTitle
                .Should()
                .Be("Standard Title", $"{method}: contentStandard requires title: {keptAssessment}");
            keptAssessment["contentStandard"]!["authors"]!
                .AsArray()
                .Select(author => author!["author"]!.GetValue<string>())
                .Should()
                .Equal(["Author One"], $"{method}: the rule lists authors");
            keptAssessment["contentStandard"]!
                .AsObject()
                .ContainsKey("version")
                .Should()
                .BeFalse($"{method}: version is visible and optional: {keptAssessment}");

            JsonObject clearedAssessment = await GetAsync(harness, withoutAuthors, StandardJsonContentType);
            clearedAssessment
                .ContainsKey("contentStandard")
                .Should()
                .BeFalse($"{method}: nothing hidden keeps contentStandard: {clearedAssessment}");

            // The readback is a valid document: submitting it again without a profile succeeds.
            keptAssessment.Remove("_etag");
            keptAssessment.Remove("_lastModifiedDate");
            using HttpResponseMessage resubmit = await SendAsync(
                harness,
                HttpMethod.Put,
                withAuthors,
                keptAssessment,
                StandardJsonContentType
            );
            resubmit
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, $"{method}: {await resubmit.Content.ReadAsStringAsync()}");
        }
    }

    private static JsonObject AssessmentWithContentStandard(string assessmentIdentifier, bool withAuthors)
    {
        var contentStandard = new JsonObject { ["title"] = "Standard Title", ["version"] = "1.0" };
        if (withAuthors)
        {
            contentStandard["authors"] = new JsonArray(new JsonObject { ["author"] = "Author One" });
        }

        return new()
        {
            ["assessmentIdentifier"] = assessmentIdentifier,
            ["namespace"] = "uri://ed-fi.org/Assessment",
            ["assessmentTitle"] = "Original",
            ["academicSubjects"] = new JsonArray(
                new JsonObject
                {
                    ["academicSubjectDescriptor"] = Descriptor("AcademicSubjectDescriptor", "Mathematics"),
                }
            ),
            ["contentStandard"] = contentStandard,
        };
    }

    public static async Task It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference(
        ApiIntegrationHarness harness
    )
    {
        await SeedSchoolYearsAsync(harness);

        // The listed schoolYearTypeReference is excluded, so the request may send or omit it, and a
        // sent value is ignored. Its schoolYear shares a non-nullable column with the absent
        // sessionReference, so the update must take the school year from storage.
        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            foreach (bool sendsReference in new[] { true, false })
            {
                await UpdateSurveyAndExpectStoredSchoolYearAsync(
                    harness,
                    SurveySchoolYearExcludedWritable,
                    $"LISTED-SCHOOL-YEAR-{method.Method}-{(sendsReference ? "SENT" : "OMITTED")}",
                    method,
                    sendsReference
                );
            }
        }
    }

    public static async Task It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference_as_a_property(
        ApiIntegrationHarness harness
    )
    {
        await SeedSchoolYearsAsync(harness);

        // The profile hides the required schoolYearTypeReference, so it cannot create a Survey.
        const string RefusedSurveyIdentifier = "PROPERTY-SCHOOL-YEAR-CREATE";
        JsonObject create = Survey(RefusedSurveyIdentifier, "Original");
        create["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2027 };
        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                SurveysEndpoint,
                create,
                SurveySchoolYearPropertyExcludedWritable
            )
        )
        {
            string body = await createResponse.Content.ReadAsStringAsync();
            createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType);
        }

        JsonArray afterRefusal = await GetManyAsync(
            harness,
            $"{SurveysEndpoint}?surveyIdentifier={RefusedSurveyIdentifier}"
        );
        afterRefusal.Should().BeEmpty("a refused create must not store the survey");

        // A Property rule hides schoolYearTypeReference from the write as well, but request
        // validation still requires the reference, so the request sends one, and its value is
        // ignored. The update must take the school year from storage.
        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            await UpdateSurveyAndExpectStoredSchoolYearAsync(
                harness,
                SurveySchoolYearPropertyExcludedWritable,
                $"PROPERTY-SCHOOL-YEAR-{method.Method}",
                method,
                sendsReference: true
            );
        }

        // The Property rule names a reference object, so it stays a property rule rather than
        // listing a whole object, and an update that omits the required reference is invalid.
        const string OmittingSurveyIdentifier = "PROPERTY-SCHOOL-YEAR-OMITTED";
        JsonObject stored = Survey(OmittingSurveyIdentifier, "Original");
        stored["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2027 };
        string location = await CreateAsync(harness, SurveysEndpoint, stored);
        JsonObject omitting = Survey(OmittingSurveyIdentifier, "Updated");
        omitting["id"] = location.Split('/')[^1];
        using HttpResponseMessage omittingResponse = await SendAsync(
            harness,
            HttpMethod.Put,
            location,
            omitting,
            SurveySchoolYearPropertyExcludedWritable
        );
        string omittingBody = await omittingResponse.Content.ReadAsStringAsync();
        omittingResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, omittingBody);
        JsonNode.Parse(omittingBody)!["type"]!
            .GetValue<string>()
            .Should()
            .Be(DataValidationFailedType, omittingBody);
        omittingBody.Should().Contain("schoolYearTypeReference");
    }

    private static async Task SeedSchoolYearsAsync(ApiIntegrationHarness harness)
    {
        foreach (int year in new[] { 2027, 2028 })
        {
            using HttpResponseMessage schoolYear = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolYearTypesEndpoint,
                new JsonObject
                {
                    ["schoolYear"] = year,
                    ["currentSchoolYear"] = false,
                    ["schoolYearDescription"] = $"{year - 1}-{year}",
                },
                StandardJsonContentType
            );
            schoolYear.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// Creates a Survey with school year 2027 and no sessionReference, updates its title through
    /// <paramref name="writable"/>, optionally sending school year 2028, and expects the stored
    /// school year to stay 2027.
    /// </summary>
    private static async Task UpdateSurveyAndExpectStoredSchoolYearAsync(
        ApiIntegrationHarness harness,
        string writable,
        string surveyIdentifier,
        HttpMethod method,
        bool sendsReference
    )
    {
        JsonObject create = Survey(surveyIdentifier, "Original");
        create["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2027 };
        string location = await CreateAsync(harness, SurveysEndpoint, create);

        JsonObject update = Survey(surveyIdentifier, "Updated");
        if (sendsReference)
        {
            update["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2028 };
        }
        string path = SurveysEndpoint;
        HttpStatusCode expectedStatus = HttpStatusCode.OK;
        if (method == HttpMethod.Put)
        {
            update["id"] = location.Split('/')[^1];
            path = location;
            expectedStatus = HttpStatusCode.NoContent;
        }

        using (HttpResponseMessage response = await SendAsync(harness, method, path, update, writable))
        {
            response
                .StatusCode.Should()
                .Be(expectedStatus, $"{surveyIdentifier}: {await response.Content.ReadAsStringAsync()}");
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["surveyTitle"]!.GetValue<string>().Should().Be("Updated", $"{surveyIdentifier}: {stored}");
        stored
            .ContainsKey("sessionReference")
            .Should()
            .BeFalse($"{surveyIdentifier}: no other reference supplies the school year: {stored}");
        int? storedSchoolYear = stored["schoolYearTypeReference"]?["schoolYear"]?.GetValue<int>();
        storedSchoolYear
            .Should()
            .Be(2027, $"{surveyIdentifier}: the profile hides schoolYearTypeReference: {stored}");
    }

    private static JsonObject Survey(string surveyIdentifier, string title) =>
        new()
        {
            ["surveyIdentifier"] = surveyIdentifier,
            ["namespace"] = "uri://ed-fi.org/Survey",
            ["surveyTitle"] = title,
        };

    // ---------------------------------------------------------------------------------------------
    // Collection inside an object that the profile does not name
    // ---------------------------------------------------------------------------------------------

    public static Task It_updates_by_put_a_collection_inside_an_object_the_profile_does_not_name(
        ApiIntegrationHarness harness
    ) => UpdateACollectionInsideAnUnnamedObjectAsync(harness, HttpMethod.Put);

    public static Task It_updates_by_post_a_collection_inside_an_object_the_profile_does_not_name(
        ApiIntegrationHarness harness
    ) => UpdateACollectionInsideAnUnnamedObjectAsync(harness, HttpMethod.Post);

    /// <summary>
    /// The rule lists academicSubjects and names no rule for contentStandard, so contentStandard
    /// stays visible and so do the rows of its authors collection. The update replaces the authors,
    /// removing a stored one, and keeps the listed academicSubjects as stored.
    /// </summary>
    private static async Task UpdateACollectionInsideAnUnnamedObjectAsync(
        ApiIntegrationHarness harness,
        HttpMethod method
    )
    {
        await SeedDescriptorsAsync(harness);
        string learningStandardId = $"UNNAMED-OBJECT-LS-{method.Method}";
        JsonObject create = LearningStandard(learningStandardId, "Original", "A");
        create["contentStandard"]!["authors"] = Authors("Author 1", "Author 2");
        string location = await CreateAsync(harness, LearningStandardsEndpoint, create);

        string description = $"Updated by {method.Method}";
        JsonObject update = LearningStandard(learningStandardId, description, "A");
        update["contentStandard"]!["authors"] = Authors("Author 2", "Author 3");
        update["academicSubjects"] = new JsonArray(
            new JsonObject
            {
                ["academicSubjectDescriptor"] = Descriptor("AcademicSubjectDescriptor", "Science"),
            }
        );
        string path = LearningStandardsEndpoint;
        HttpStatusCode expectedStatus = HttpStatusCode.OK;
        if (method == HttpMethod.Put)
        {
            update["id"] = location.Split('/')[^1];
            path = location;
            expectedStatus = HttpStatusCode.NoContent;
        }

        using HttpResponseMessage response = await SendAsync(
            harness,
            method,
            path,
            update,
            UnnamedObjectWritable
        );
        response
            .StatusCode.Should()
            .Be(expectedStatus, $"{method}: {await response.Content.ReadAsStringAsync()}");

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["description"]!.GetValue<string>().Should().Be(description, $"{method}: {stored}");
        stored["contentStandard"]!["authors"]!
            .AsArray()
            .Select(item => item!["author"]!.GetValue<string>())
            .Should()
            .Equal(
                ["Author 2", "Author 3"],
                $"{method}: the profile does not name contentStandard, so its authors are visible: {stored}"
            );
        stored["academicSubjects"]!
            .AsArray()
            .Select(item => item!["academicSubjectDescriptor"]!.GetValue<string>())
            .Should()
            .Equal(
                [Descriptor("AcademicSubjectDescriptor", "Mathematics")],
                $"{method}: the rule lists academicSubjects: {stored}"
            );
    }

    public static Task It_keeps_on_put_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name(
        ApiIntegrationHarness harness
    ) => KeepACollectionInsideAnObjectTheIncludeOnlyRuleHidesAsync(harness, HttpMethod.Put);

    public static Task It_keeps_on_post_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name(
        ApiIntegrationHarness harness
    ) => KeepACollectionInsideAnObjectTheIncludeOnlyRuleHidesAsync(harness, HttpMethod.Post);

    /// <summary>
    /// The IncludeOnly rule includes only description and names no rule for contentStandard, so
    /// contentStandard is hidden with its authors. The update omits the required
    /// contentStandard.title, changes description, and keeps contentStandard and its authors as
    /// stored, ignoring the submitted values.
    /// </summary>
    private static async Task KeepACollectionInsideAnObjectTheIncludeOnlyRuleHidesAsync(
        ApiIntegrationHarness harness,
        HttpMethod method
    )
    {
        await SeedDescriptorsAsync(harness);
        string learningStandardId = $"HIDDEN-UNNAMED-OBJECT-LS-{method.Method}";
        JsonObject create = LearningStandard(learningStandardId, "Original", "A");
        create["contentStandard"]!["authors"] = Authors("Author 1", "Author 2");
        string location = await CreateAsync(harness, LearningStandardsEndpoint, create);

        string description = $"Updated by {method.Method}";
        JsonObject update = LearningStandard(learningStandardId, description, "B");
        update["contentStandard"]!.AsObject().Remove("title");
        update["contentStandard"]!["authors"] = Authors("Author 3");
        string path = LearningStandardsEndpoint;
        HttpStatusCode expectedStatus = HttpStatusCode.OK;
        if (method == HttpMethod.Put)
        {
            update["id"] = location.Split('/')[^1];
            path = location;
            expectedStatus = HttpStatusCode.NoContent;
        }

        using HttpResponseMessage response = await SendAsync(
            harness,
            method,
            path,
            update,
            IncludeOnlyUnnamedObjectWritable
        );
        response
            .StatusCode.Should()
            .Be(expectedStatus, $"{method}: {await response.Content.ReadAsStringAsync()}");

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["description"]!.GetValue<string>().Should().Be(description, $"{method}: {stored}");
        stored["contentStandard"]!["title"]!
            .GetValue<string>()
            .Should()
            .Be("A", $"{method}: the IncludeOnly rule hides contentStandard: {stored}");
        stored["contentStandard"]!["version"]!
            .GetValue<string>()
            .Should()
            .Be("A-version", $"{method}: the IncludeOnly rule hides contentStandard: {stored}");
        stored["contentStandard"]!["authors"]!
            .AsArray()
            .Select(item => item!["author"]!.GetValue<string>())
            .Should()
            .Equal(
                ["Author 1", "Author 2"],
                $"{method}: the IncludeOnly rule hides contentStandard and its authors: {stored}"
            );
    }

    /// <summary>
    /// The IncludeOnly rule hides the required contentStandard object, so a POST that creates a
    /// LearningStandard whose contentStandard omits the required title is refused by the data
    /// policy, not by request validation, and stores nothing.
    /// </summary>
    public static async Task It_refuses_a_create_omitting_the_title_of_an_object_an_IncludeOnly_rule_does_not_name(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        const string LearningStandardId = "HIDDEN-UNNAMED-OBJECT-LS-CREATE";
        JsonObject create = LearningStandard(LearningStandardId, "New", "A");
        create["contentStandard"]!.AsObject().Remove("title");

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            LearningStandardsEndpoint,
            create,
            IncludeOnlyUnnamedObjectWritable
        );
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType, body);
        (await GetManyAsync(harness, $"{LearningStandardsEndpoint}?learningStandardId={LearningStandardId}"))
            .Should()
            .BeEmpty("a refused create must not store the learning standard");
    }

    private static JsonArray Authors(params string[] authors) =>
        new([.. authors.Select(author => (JsonNode)new JsonObject { ["author"] = author })]);

    // ---------------------------------------------------------------------------------------------
    // An IncludeOnly rule that names an object stored in its parent's table
    // ---------------------------------------------------------------------------------------------

    public static Task It_updates_by_put_through_an_IncludeOnly_rule_that_names_an_inlined_object(
        ApiIntegrationHarness harness
    ) => UpdateThroughAnIncludeOnlyObjectRuleAsync(harness, HttpMethod.Put);

    public static Task It_updates_by_post_through_an_IncludeOnly_rule_that_names_an_inlined_object(
        ApiIntegrationHarness harness
    ) => UpdateThroughAnIncludeOnlyObjectRuleAsync(harness, HttpMethod.Post);

    /// <summary>
    /// The IncludeOnly rule includes description and names contentStandard, whose members are
    /// columns of the LearningStandard table, with an IncludeAll Object rule. The update changes
    /// description and contentStandard.title, and keeps academicSubjects, which the rule leaves
    /// out, as stored.
    /// </summary>
    private static async Task UpdateThroughAnIncludeOnlyObjectRuleAsync(
        ApiIntegrationHarness harness,
        HttpMethod method
    )
    {
        await SeedDescriptorsAsync(harness);
        string learningStandardId = $"INCLUDEONLY-OBJECT-RULE-LS-{method.Method}";
        string location = await CreateAsync(
            harness,
            LearningStandardsEndpoint,
            LearningStandard(learningStandardId, "Original", "A")
        );

        string description = $"Updated by {method.Method}";
        JsonObject update = LearningStandard(learningStandardId, description, "B");
        update["contentStandard"]!["version"] = "A-version";
        update["academicSubjects"] = new JsonArray(
            new JsonObject
            {
                ["academicSubjectDescriptor"] = Descriptor("AcademicSubjectDescriptor", "Science"),
            }
        );
        string path = LearningStandardsEndpoint;
        HttpStatusCode expectedStatus = HttpStatusCode.OK;
        if (method == HttpMethod.Put)
        {
            update["id"] = location.Split('/')[^1];
            path = location;
            expectedStatus = HttpStatusCode.NoContent;
        }

        using HttpResponseMessage response = await SendAsync(
            harness,
            method,
            path,
            update,
            IncludeOnlyObjectRuleWritable
        );
        response
            .StatusCode.Should()
            .Be(expectedStatus, $"{method}: {await response.Content.ReadAsStringAsync()}");

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["description"]!.GetValue<string>().Should().Be(description, $"{method}: {stored}");
        stored["contentStandard"]!["title"]!
            .GetValue<string>()
            .Should()
            .Be("B", $"{method}: the rule names contentStandard: {stored}");
        stored["contentStandard"]!["version"]!
            .GetValue<string>()
            .Should()
            .Be("A-version", $"{method}: {stored}");
        stored["academicSubjects"]!
            .AsArray()
            .Select(item => item!["academicSubjectDescriptor"]!.GetValue<string>())
            .Should()
            .Equal(
                [Descriptor("AcademicSubjectDescriptor", "Mathematics")],
                $"{method}: the rule does not include academicSubjects: {stored}"
            );
    }

    public static async Task It_creates_a_school_without_the_listed_extension(ApiIntegrationHarness harness)
    {
        await SeedDescriptorsAsync(harness);

        JsonObject school = SchoolWithCollections(593106);
        school["_ext"] = TpdmExtension(999999999);

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            SchoolsEndpoint,
            school,
            SchoolExtensionWritable
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, LocationPath(response), StandardJsonContentType);
        stored.ContainsKey("_ext").Should().BeFalse("the listed extension is not written: " + stored);
    }

    // ---------------------------------------------------------------------------------------------
    // Object inside a visible collection item
    // ---------------------------------------------------------------------------------------------

    public static async Task It_leaves_out_and_keeps_a_listed_object_inside_a_collection_item(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593108));
        await CreateAsync(
            harness,
            SchoolYearTypesEndpoint,
            new JsonObject
            {
                ["schoolYear"] = 2025,
                ["currentSchoolYear"] = false,
                ["schoolYearDescription"] = "2024-2025",
            }
        );
        await CreateAsync(
            harness,
            AssessmentsEndpoint,
            new JsonObject
            {
                ["assessmentIdentifier"] = "LISTED-MEMBERS-A",
                ["namespace"] = "uri://ed-fi.org/Assessment",
                ["assessmentTitle"] = "Listed Members Assessment",
                ["academicSubjects"] = new JsonArray(
                    new JsonObject
                    {
                        ["academicSubjectDescriptor"] = Descriptor(
                            "AcademicSubjectDescriptor",
                            "Mathematics"
                        ),
                    }
                ),
            }
        );
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            GraduationPlan(24, Descriptor("PerformanceLevelDescriptor", "Proficient"), "300")
        );

        JsonObject read = await GetAsync(harness, location, GraduationPlanReadable);
        JsonObject readItem = read["requiredAssessments"]![0]!.AsObject();
        readItem.ContainsKey("assessmentReference").Should().BeTrue("the item stays visible: " + read);
        readItem.ContainsKey("performanceLevel").Should().BeFalse("the item rule lists performanceLevel");

        // The changed object also names a descriptor that does not exist, which must not reach
        // descriptor resolution.
        JsonObject put = GraduationPlan(
            30,
            Descriptor("PerformanceLevelDescriptor", "Not Seeded Level"),
            "1"
        );
        put["id"] = location.Split('/')[^1];
        using HttpResponseMessage putResponse = await SendAsync(
            harness,
            HttpMethod.Put,
            location,
            put,
            GraduationPlanWritable
        );
        putResponse
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["totalRequiredCredits"]!.GetValue<decimal>().Should().Be(30);
        JsonObject performanceLevel = stored["requiredAssessments"]![0]!["performanceLevel"]!.AsObject();
        performanceLevel["minimumScore"]!.GetValue<string>().Should().Be("300", "kept as stored: " + stored);
        performanceLevel["performanceLevelDescriptor"]!
            .GetValue<string>()
            .Should()
            .Be(Descriptor("PerformanceLevelDescriptor", "Proficient"));
    }

    /// <summary>
    /// Asserts that the listed gradeLevels and internationalAddresses still hold the values
    /// <see cref="SchoolWithCollections"/> seeded, so a same-count change to them fails.
    /// </summary>
    private static void AssertListedCollectionsAsSeeded(JsonObject stored, long schoolId)
    {
        JsonObject seeded = SchoolWithCollections(schoolId);

        GradeDescriptors(stored)
            .Should()
            .BeEquivalentTo(GradeDescriptors(seeded), "the write rule lists gradeLevels: " + stored);

        JsonArray storedAddresses = stored["internationalAddresses"]!.AsArray();
        storedAddresses.Should().ContainSingle("the write rule lists internationalAddresses: " + stored);
        JsonNode seededAddress = seeded["internationalAddresses"]![0]!;
        foreach (string field in new[] { "addressTypeDescriptor", "addressLine1", "countryDescriptor" })
        {
            storedAddresses[0]![field]!
                .GetValue<string>()
                .Should()
                .Be(seededAddress[field]!.GetValue<string>(), $"{field} is kept as stored");
        }
    }

    private static void AssertContentStandardAsSeeded(JsonObject stored, long educationOrganizationId)
    {
        stored["contentStandard"]!["title"]!.GetValue<string>().Should().Be("A", "kept as stored: " + stored);
        stored["contentStandard"]!["version"]!.GetValue<string>().Should().Be("A-version");
        stored["contentStandard"]!["mandatingEducationOrganizationReference"]!["educationOrganizationId"]!
            .GetValue<long>()
            .Should()
            .Be(educationOrganizationId);
    }

    private static IEnumerable<string> GradeDescriptors(JsonObject school) =>
        school["gradeLevels"]!.AsArray().Select(item => item!["gradeLevelDescriptor"]!.GetValue<string>());

    // ---------------------------------------------------------------------------------------------
    // Payloads
    // ---------------------------------------------------------------------------------------------

    private static JsonArray GradeLevels(params string[] grades) =>
        new([
            .. grades.Select(grade =>
                (JsonNode)
                    new JsonObject { ["gradeLevelDescriptor"] = Descriptor("GradeLevelDescriptor", grade) }
            ),
        ]);

    private static JsonObject GraduationPlan(
        int totalRequiredCredits,
        string performanceLevelDescriptor,
        string minimumScore
    ) =>
        new()
        {
            ["educationOrganizationReference"] = new JsonObject { ["educationOrganizationId"] = 593108 },
            ["graduationPlanTypeDescriptor"] = Descriptor("GraduationPlanTypeDescriptor", "Standard"),
            ["graduationSchoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2025 },
            ["totalRequiredCredits"] = totalRequiredCredits,
            ["requiredAssessments"] = new JsonArray(
                new JsonObject
                {
                    ["assessmentReference"] = new JsonObject
                    {
                        ["assessmentIdentifier"] = "LISTED-MEMBERS-A",
                        ["namespace"] = "uri://ed-fi.org/Assessment",
                    },
                    ["performanceLevel"] = new JsonObject
                    {
                        ["performanceLevelDescriptor"] = performanceLevelDescriptor,
                        ["assessmentReportingMethodDescriptor"] = Descriptor(
                            "AssessmentReportingMethodDescriptor",
                            "Scale score"
                        ),
                        ["minimumScore"] = minimumScore,
                    },
                }
            ),
        };

    private static string Descriptor(string type, string codeValue) => $"uri://ed-fi.org/{type}#{codeValue}";

    private static JsonObject SchoolWithCollections(
        long schoolId,
        int gradeCount = 4,
        bool internationalAddresses = true
    ) =>
        new()
        {
            ["schoolId"] = schoolId,
            ["nameOfInstitution"] = "Original Name",
            ["shortNameOfInstitution"] = "Original",
            ["webSite"] = "https://original.example.org",
            ["educationOrganizationCategories"] = new JsonArray(
                new JsonObject
                {
                    ["educationOrganizationCategoryDescriptor"] = Descriptor(
                        "EducationOrganizationCategoryDescriptor",
                        "School"
                    ),
                }
            ),
            ["gradeLevels"] = GradeLevels([.. _fourGrades.Take(gradeCount)]),
            ["internationalAddresses"] = internationalAddresses
                ? new JsonArray(
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = Descriptor("AddressTypeDescriptor", "Physical"),
                        ["addressLine1"] = "1 Rue de la Paix",
                        ["countryDescriptor"] = Descriptor("CountryDescriptor", "FR"),
                    }
                )
                : new JsonArray(),
            ["addresses"] = new JsonArray(
                new JsonObject
                {
                    ["addressTypeDescriptor"] = Descriptor("AddressTypeDescriptor", "Physical"),
                    ["city"] = "Austin",
                    ["postalCode"] = "78701",
                    ["stateAbbreviationDescriptor"] = Descriptor("StateAbbreviationDescriptor", "TX"),
                    ["streetNumberName"] = "1 Main St",
                }
            ),
            ["schoolCategories"] = new JsonArray(
                new JsonObject
                {
                    ["schoolCategoryDescriptor"] = Descriptor("SchoolCategoryDescriptor", "High School"),
                }
            ),
        };

    private static JsonObject LearningStandard(
        string id,
        string description,
        string title,
        long? mandatingEducationOrganizationId = null
    )
    {
        var contentStandard = new JsonObject { ["title"] = title, ["version"] = $"{title}-version" };
        if (mandatingEducationOrganizationId is long educationOrganizationId)
        {
            contentStandard["mandatingEducationOrganizationReference"] = new JsonObject
            {
                ["educationOrganizationId"] = educationOrganizationId,
            };
        }

        return new()
        {
            ["learningStandardId"] = id,
            ["namespace"] = "uri://ed-fi.org/LearningStandard",
            ["description"] = description,
            ["contentStandard"] = contentStandard,
            ["gradeLevels"] = new JsonArray(
                new JsonObject
                {
                    ["gradeLevelDescriptor"] = Descriptor("GradeLevelDescriptor", "First grade"),
                }
            ),
            ["academicSubjects"] = new JsonArray(
                new JsonObject
                {
                    ["academicSubjectDescriptor"] = Descriptor("AcademicSubjectDescriptor", "Mathematics"),
                }
            ),
        };
    }

    private static JsonObject PostSecondaryInstitution(long id) =>
        new()
        {
            ["postSecondaryInstitutionId"] = id,
            ["nameOfInstitution"] = "Teacher College",
            ["categories"] = new JsonArray(
                new JsonObject
                {
                    ["educationOrganizationCategoryDescriptor"] = Descriptor(
                        "EducationOrganizationCategoryDescriptor",
                        "Post Secondary Institution"
                    ),
                }
            ),
        };

    private static JsonObject TpdmExtension(long postSecondaryInstitutionId) =>
        new()
        {
            ["tpdm"] = new JsonObject
            {
                ["postSecondaryInstitutionReference"] = new JsonObject
                {
                    ["postSecondaryInstitutionId"] = postSecondaryInstitutionId,
                },
            },
        };

    private static async Task SeedDescriptorsAsync(ApiIntegrationHarness harness)
    {
        (string Type, string Code)[] descriptors =
        [
            ("EducationOrganizationCategoryDescriptor", "School"),
            ("EducationOrganizationCategoryDescriptor", "Post Secondary Institution"),
            ("AddressTypeDescriptor", "Physical"),
            ("AddressTypeDescriptor", "Mailing"),
            ("CountryDescriptor", "FR"),
            ("StateAbbreviationDescriptor", "TX"),
            ("SchoolCategoryDescriptor", "High School"),
            ("AcademicSubjectDescriptor", "Mathematics"),
            ("GraduationPlanTypeDescriptor", "Standard"),
            ("PerformanceLevelDescriptor", "Proficient"),
            ("AssessmentReportingMethodDescriptor", "Scale score"),
            .. _fourGrades.Select(grade => ("GradeLevelDescriptor", grade)),
            ("GradeLevelDescriptor", "Fifth grade"),
        ];

        foreach ((string type, string code) in descriptors)
        {
            await SeedDescriptorAsync(harness, type, code);
        }
    }

    private static async Task SeedDescriptorAsync(ApiIntegrationHarness harness, string type, string code)
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            $"/data/ed-fi/{char.ToLowerInvariant(type[0])}{type[1..]}s",
            new JsonObject
            {
                ["namespace"] = $"uri://ed-fi.org/{type}",
                ["codeValue"] = code,
                ["shortDescription"] = code,
            },
            StandardJsonContentType
        );
        response
            .StatusCode.Should()
            .BeOneOf([HttpStatusCode.Created, HttpStatusCode.OK], await response.Content.ReadAsStringAsync());
    }

    // ---------------------------------------------------------------------------------------------
    // Collection item keys
    // ---------------------------------------------------------------------------------------------

    public static async Task It_refuses_a_write_whose_profile_excludes_the_collection_item_key(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593120);
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            AssessmentKeyedPlan(593120, 24, "LISTED-MEMBERS-B")
        );

        JsonObject put = AssessmentKeyedPlan(593120, 30, "LISTED-MEMBERS-B", "LISTED-MEMBERS-C");
        put["id"] = location.Split('/')[^1];

        // The reference is listed as an Object and, as before this change, as a Property.
        foreach (
            string writable in new[] { AssessmentReferenceWritable, AssessmentReferencePropertyWritable }
        )
        {
            using HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                writable
            );
            string body = await response.Content.ReadAsStringAsync();

            // As in the ODS/API, a rule inside the collection item cannot exclude the item's key
            // members, so the profile is rejected when it loads and the write is refused.
            response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable, writable + ": " + body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(InvalidProfileUsageType, body);
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["totalRequiredCredits"]!.GetValue<decimal>().Should().Be(24);
        stored["requiredAssessments"]!.AsArray().Should().ContainSingle();
    }

    public static async Task It_refuses_a_write_whose_profile_excludes_the_reference_keying_the_collection_items(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593125));
        await CreateAsync(
            harness,
            ClassPeriodsEndpoint,
            new JsonObject
            {
                ["classPeriodName"] = "LISTED-MEMBERS-PERIOD",
                ["schoolReference"] = new JsonObject { ["schoolId"] = 593125 },
            }
        );

        JsonObject BellSchedule(string name) =>
            new()
            {
                ["bellScheduleName"] = name,
                ["schoolReference"] = new JsonObject { ["schoolId"] = 593125 },
                ["classPeriods"] = new JsonArray(
                    new JsonObject
                    {
                        ["classPeriodReference"] = new JsonObject
                        {
                            ["classPeriodName"] = "LISTED-MEMBERS-PERIOD",
                            ["schoolId"] = 593125,
                        },
                    }
                ),
            };

        // The document is valid without the profile.
        string location = await CreateAsync(
            harness,
            BellSchedulesEndpoint,
            BellSchedule("LISTED-MEMBERS-STORED")
        );
        JsonObject put = BellSchedule("LISTED-MEMBERS-STORED");
        put["id"] = location.Split('/')[^1];

        // classPeriods has no uniqueness constraint, so its items are keyed by their one reference.
        // As in the ODS/API, a rule inside the item cannot exclude that key, so the profile is
        // rejected when it loads and both writes are refused.
        foreach (
            (HttpMethod method, string path, JsonObject payload) in new[]
            {
                (HttpMethod.Put, location, put),
                (HttpMethod.Post, BellSchedulesEndpoint, BellSchedule("LISTED-MEMBERS-REFUSED")),
            }
        )
        {
            using HttpResponseMessage response = await SendAsync(
                harness,
                method,
                path,
                payload,
                ClassPeriodReferenceWritable
            );
            string body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable, method + ": " + body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(InvalidProfileUsageType, body);
        }

        (await GetManyAsync(harness, $"{BellSchedulesEndpoint}?bellScheduleName=LISTED-MEMBERS-REFUSED"))
            .Should()
            .BeEmpty();
    }

    public static async Task It_writes_a_collection_whose_IncludeOnly_rule_lists_its_key_reference_as_an_object(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593122);

        // A creating POST, then a PUT that adds an item, both keyed by the listed reference.
        string location;
        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                GraduationPlansEndpoint,
                AssessmentKeyedPlan(593122, 24, "LISTED-MEMBERS-B"),
                AssessmentReferenceIncludedWritable
            )
        )
        {
            createResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.Created, await createResponse.Content.ReadAsStringAsync());
            location = LocationPath(createResponse);
        }

        JsonObject put = AssessmentKeyedPlan(593122, 30, "LISTED-MEMBERS-B", "LISTED-MEMBERS-C");
        put["id"] = location.Split('/')[^1];
        using (
            HttpResponseMessage putResponse = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                AssessmentReferenceIncludedWritable
            )
        )
        {
            putResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["totalRequiredCredits"]!.GetValue<decimal>().Should().Be(30);
        stored["requiredAssessments"]!
            .AsArray()
            .Select(item => item!["assessmentReference"]!["assessmentIdentifier"]!.GetValue<string>())
            .Should()
            .BeEquivalentTo(["LISTED-MEMBERS-B", "LISTED-MEMBERS-C"], stored.ToString());
    }

    public static async Task It_reads_the_item_key_an_IncludeOnly_rule_leaves_out(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593130);
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            ScoredPlan(
                593130,
                24,
                ScoredItem("LISTED-MEMBERS-B", performanceMinimumScore: "100", scoreMinimum: "1"),
                ScoredItem("LISTED-MEMBERS-C", performanceMinimumScore: "200", scoreMinimum: "2")
            )
        );

        JsonObject read = await GetAsync(harness, location, IncludeOnlyScoresReadable);

        // As in the ODS/API, an IncludeOnly rule always includes the item's key members, so each item
        // keeps its whole assessmentReference beside the scores the rule lists.
        JsonArray items = read["requiredAssessments"]!.AsArray();
        items
            .Select(item =>
                (
                    Identifier: item!["assessmentReference"]?["assessmentIdentifier"]?.GetValue<string>(),
                    Namespace: item["assessmentReference"]?["namespace"]?.GetValue<string>(),
                    Score: item["scores"]?[0]?["minimumScore"]?.GetValue<string>()
                )
            )
            .Should()
            .BeEquivalentTo(
                [
                    ("LISTED-MEMBERS-B", "uri://ed-fi.org/Assessment", "1"),
                    ("LISTED-MEMBERS-C", "uri://ed-fi.org/Assessment", "2"),
                ],
                read.ToString()
            );
        items
            .Should()
            .AllSatisfy(item =>
                item!
                    .AsObject()
                    .ContainsKey("performanceLevel")
                    .Should()
                    .BeFalse("the item rule does not list performanceLevel: " + read)
            );
    }

    public static Task It_updates_by_put_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out(
        ApiIntegrationHarness harness
    ) => UpdateItemsKeyedByAMemberTheIncludeOnlyRuleLeavesOutAsync(harness, HttpMethod.Put, 593131);

    public static Task It_updates_by_post_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out(
        ApiIntegrationHarness harness
    ) => UpdateItemsKeyedByAMemberTheIncludeOnlyRuleLeavesOutAsync(harness, HttpMethod.Post, 593132);

    public static async Task It_creates_through_an_IncludeOnly_rule_that_leaves_out_the_item_key(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593133);

        string location;
        using (
            HttpResponseMessage createResponse = await SendAsync(
                harness,
                HttpMethod.Post,
                GraduationPlansEndpoint,
                ScoredPlan(
                    593133,
                    24,
                    ScoredItem("LISTED-MEMBERS-B", performanceMinimumScore: "100", scoreMinimum: "1"),
                    ScoredItem("LISTED-MEMBERS-C", performanceMinimumScore: "200", scoreMinimum: "2")
                ),
                IncludeOnlyScoresWritable
            )
        )
        {
            createResponse
                .StatusCode.Should()
                .Be(HttpStatusCode.Created, await createResponse.Content.ReadAsStringAsync());
            location = LocationPath(createResponse);
        }

        // Each item is stored under its key with its scores; the hidden performanceLevel is not.
        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        JsonArray items = stored["requiredAssessments"]!.AsArray();
        items
            .Select(item =>
                (
                    Identifier: item!["assessmentReference"]!["assessmentIdentifier"]!.GetValue<string>(),
                    Score: item["scores"]![0]!["minimumScore"]!.GetValue<string>()
                )
            )
            .Should()
            .BeEquivalentTo([("LISTED-MEMBERS-B", "1"), ("LISTED-MEMBERS-C", "2")], stored.ToString());
        items
            .Should()
            .AllSatisfy(item =>
                item!
                    .AsObject()
                    .ContainsKey("performanceLevel")
                    .Should()
                    .BeFalse("the write rule does not list performanceLevel: " + stored)
            );
    }

    public static async Task It_reads_and_writes_the_key_member_an_IncludeOnly_object_rule_leaves_out_of_the_reference(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593134);
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593135);
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            ScoredPlan(
                593134,
                24,
                ScoredItem("LISTED-MEMBERS-B", performanceMinimumScore: "100", scoreMinimum: "1"),
                ScoredItem("LISTED-MEMBERS-C", performanceMinimumScore: "200", scoreMinimum: "2")
            )
        );

        // The object rule lists only namespace, but as in the ODS/API an IncludeOnly rule always
        // includes the item's key members, so each reference keeps its assessmentIdentifier.
        JsonObject read = await GetAsync(harness, location, AssessmentReferenceNamespaceReadable);
        read["requiredAssessments"]!
            .AsArray()
            .Select(item => item!["assessmentReference"]?["assessmentIdentifier"]?.GetValue<string>())
            .Should()
            .BeEquivalentTo(["LISTED-MEMBERS-B", "LISTED-MEMBERS-C"], read.ToString());

        // A PUT that drops B, changes C and adds D, then a POST that updates D alone.
        JsonObject put = ScoredPlan(
            593134,
            30,
            ScoredItem("LISTED-MEMBERS-C", performanceMinimumScore: "200", scoreMinimum: "20"),
            ScoredItem("LISTED-MEMBERS-D", performanceMinimumScore: "400", scoreMinimum: "40")
        );
        put["id"] = location.Split('/')[^1];
        JsonObject post = ScoredPlan(
            593134,
            31,
            ScoredItem("LISTED-MEMBERS-D", performanceMinimumScore: "400", scoreMinimum: "41")
        );
        foreach (
            (
                HttpMethod method,
                string path,
                JsonObject payload,
                HttpStatusCode expected,
                string[] scores
            ) in new[]
            {
                (HttpMethod.Put, location, put, HttpStatusCode.NoContent, new[] { "C:20", "D:40" }),
                (HttpMethod.Post, GraduationPlansEndpoint, post, HttpStatusCode.OK, new[] { "D:41" }),
            }
        )
        {
            using (
                HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    path,
                    payload,
                    AssessmentReferenceNamespaceWritable
                )
            )
            {
                response
                    .StatusCode.Should()
                    .Be(expected, $"{method}: {await response.Content.ReadAsStringAsync()}");
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["requiredAssessments"]!
                .AsArray()
                .Select(item =>
                    $"{item!["assessmentReference"]!["assessmentIdentifier"]!.GetValue<string>()[^1]}:"
                    + item["scores"]![0]!["minimumScore"]!.GetValue<string>()
                )
                .Should()
                .BeEquivalentTo(scores, $"{method}: {stored}");
        }

        // A creating POST.
        using HttpResponseMessage createResponse = await SendAsync(
            harness,
            HttpMethod.Post,
            GraduationPlansEndpoint,
            ScoredPlan(
                593135,
                24,
                ScoredItem("LISTED-MEMBERS-B", performanceMinimumScore: "100", scoreMinimum: "1")
            ),
            AssessmentReferenceNamespaceWritable
        );
        createResponse
            .StatusCode.Should()
            .Be(HttpStatusCode.Created, await createResponse.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Updates, through an IncludeOnly rule that lists the scores but not the assessmentReference
    /// keying each requiredAssessments item, a plan whose stored items each carry their own
    /// performanceLevel. The update reorders, changes, drops and adds items, so only matching by the
    /// key keeps each stored performanceLevel with its own item.
    /// </summary>
    private static async Task UpdateItemsKeyedByAMemberTheIncludeOnlyRuleLeavesOutAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        long schoolId
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, schoolId);
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            ScoredPlan(
                schoolId,
                24,
                ScoredItem("LISTED-MEMBERS-B", performanceMinimumScore: "100", scoreMinimum: "1"),
                ScoredItem("LISTED-MEMBERS-C", performanceMinimumScore: "200", scoreMinimum: "2")
            )
        );

        // C moves first with a changed score, B is dropped and D is added. Each item's performanceLevel
        // is hidden, and names a descriptor that does not exist, which must not reach descriptor
        // resolution.
        string notSeededLevel = Descriptor("PerformanceLevelDescriptor", "Not Seeded Level");
        JsonObject update = ScoredPlan(
            schoolId,
            30,
            ScoredItem("LISTED-MEMBERS-C", "999", scoreMinimum: "20", notSeededLevel),
            ScoredItem("LISTED-MEMBERS-D", "999", scoreMinimum: "40", notSeededLevel)
        );
        string path = GraduationPlansEndpoint;
        HttpStatusCode expectedStatus = HttpStatusCode.OK;
        if (method == HttpMethod.Put)
        {
            update["id"] = location.Split('/')[^1];
            path = location;
            expectedStatus = HttpStatusCode.NoContent;
        }

        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                method,
                path,
                update,
                IncludeOnlyScoresWritable
            )
        )
        {
            response
                .StatusCode.Should()
                .Be(expectedStatus, $"{method}: {await response.Content.ReadAsStringAsync()}");
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["totalRequiredCredits"]!.GetValue<decimal>().Should().Be(30);
        stored["requiredAssessments"]!
            .AsArray()
            .Select(item =>
                (
                    Identifier: item!["assessmentReference"]!["assessmentIdentifier"]!.GetValue<string>(),
                    Score: item["scores"]![0]!["minimumScore"]!.GetValue<string>(),
                    PerformanceMinimumScore: item["performanceLevel"]?["minimumScore"]?.GetValue<string>(),
                    PerformanceLevel: item["performanceLevel"]
                        ?["performanceLevelDescriptor"]?.GetValue<string>()
                )
            )
            .Should()
            .BeEquivalentTo(
                [
                    // Matched by its key: the new score is applied, and the hidden performanceLevel is
                    // kept as stored.
                    (
                        "LISTED-MEMBERS-C",
                        "20",
                        (string?)"200",
                        (string?)Descriptor("PerformanceLevelDescriptor", "Proficient")
                    ),
                    // Added: the hidden performanceLevel is not stored.
                    ("LISTED-MEMBERS-D", "40", (string?)null, (string?)null),
                ],
                $"{method}: {stored}"
            );
    }

    /// <summary>
    /// As in the ODS/API, an ExcludeOnly rule that lists the required nameOfInstitution scalar lets a
    /// PUT and a POST that updates omit it: each applies its visible change and keeps the stored name.
    /// </summary>
    public static Task It_updates_a_school_omitting_the_required_scalar_an_ExcludeOnly_rule_lists(
        ApiIntegrationHarness harness
    ) => UpdateOmittingTheHiddenNameAsync(harness, ExcludesNameOfInstitutionWritable, 593136);

    /// <summary>
    /// The ExcludeOnly rule hides the required nameOfInstitution, so a POST that creates a School
    /// without it is refused by the data policy and stores nothing.
    /// </summary>
    public static Task It_refuses_a_create_omitting_the_required_scalar_an_ExcludeOnly_rule_lists(
        ApiIntegrationHarness harness
    ) => RefuseCreateOmittingTheHiddenNameAsync(harness, ExcludesNameOfInstitutionWritable, 593137);

    /// <summary>
    /// As in the ODS/API, an IncludeOnly rule that leaves out the required nameOfInstitution scalar
    /// lets a PUT and a POST that updates omit it: each applies its visible change and keeps the
    /// stored name.
    /// </summary>
    public static Task It_updates_a_school_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out(
        ApiIntegrationHarness harness
    ) => UpdateOmittingTheHiddenNameAsync(harness, IncludeOnlyOmitsNameOfInstitutionWritable, 593138);

    /// <summary>
    /// The IncludeOnly rule hides the required nameOfInstitution, so a POST that creates a School
    /// without it is refused by the data policy and stores nothing.
    /// </summary>
    public static Task It_refuses_a_create_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out(
        ApiIntegrationHarness harness
    ) => RefuseCreateOmittingTheHiddenNameAsync(harness, IncludeOnlyOmitsNameOfInstitutionWritable, 593139);

    /// <summary>
    /// As in the ODS/API, an IncludeOnly rule that leaves out the required identificationCodes
    /// collection hides the required identificationCode of each item, which the compiled model keys
    /// by courseIdentificationSystemDescriptor alone. A PUT and a POST that updates may send an item
    /// with its key and without identificationCode: each applies its visible change and keeps the
    /// stored item. An item without its key is still refused, and changes nothing.
    /// </summary>
    public static async Task It_updates_a_course_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out(
        ApiIntegrationHarness harness
    )
    {
        const long SchoolId = 593145;
        await SeedCoursePrerequisitesAsync(harness, SchoolId);
        string location = await CreateAsync(
            harness,
            CoursesEndpoint,
            Course(SchoolId, "ALG-1", "Original Title", "ALG-1-STATE")
        );

        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            string title = $"{method.Method} Title";
            JsonObject update = Course(SchoolId, "ALG-1", title, identificationCode: null);
            bool isPut = method == HttpMethod.Put;
            if (isPut)
            {
                update["id"] = location.Split('/')[^1];
            }

            using (
                HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : CoursesEndpoint,
                    update,
                    IncludeOnlyOmitsIdentificationCodesWritable
                )
            )
            {
                response
                    .StatusCode.Should()
                    .Be(
                        isPut ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                        await response.Content.ReadAsStringAsync()
                    );
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["courseTitle"]!.GetValue<string>().Should().Be(title, stored.ToString());
            IdentificationCodes(stored)
                .Should()
                .Equal(
                    [(StateCourseCode, "ALG-1-STATE")],
                    "{0} keeps the stored identification code: {1}",
                    method,
                    stored
                );
        }

        JsonObject withoutKey = Course(SchoolId, "ALG-1", "Keyless Title", "ALG-1-CHANGED");
        withoutKey["id"] = location.Split('/')[^1];
        withoutKey["identificationCodes"]![0]!.AsObject().Remove("courseIdentificationSystemDescriptor");
        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                withoutKey,
                IncludeOnlyOmitsIdentificationCodesWritable
            )
        )
        {
            string body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataValidationFailedType, body);
            body.Should().Contain("courseIdentificationSystemDescriptor");
        }

        JsonObject afterRefusal = await GetAsync(harness, location, StandardJsonContentType);
        afterRefusal["courseTitle"]!.GetValue<string>().Should().Be("POST Title", afterRefusal.ToString());
    }

    /// <summary>
    /// The IncludeOnly rule hides the required identificationCodes collection, so a POST that
    /// creates a Course whose item omits the hidden identificationCode passes request validation and
    /// is refused by the data policy, storing nothing.
    /// </summary>
    public static async Task It_refuses_a_create_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out(
        ApiIntegrationHarness harness
    )
    {
        const long SchoolId = 593146;
        await SeedCoursePrerequisitesAsync(harness, SchoolId);

        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                CoursesEndpoint,
                Course(SchoolId, "GEO-1", "Geometry", identificationCode: null),
                IncludeOnlyOmitsIdentificationCodesWritable
            )
        )
        {
            string body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType, body);
        }

        (await GetManyAsync(harness, $"{CoursesEndpoint}?courseCode=GEO-1"))
            .Should()
            .BeEmpty("a refused create must not store the course");
    }

    private static readonly string StateCourseCode = Descriptor(
        "CourseIdentificationSystemDescriptor",
        "State course code"
    );

    /// <summary>
    /// A Course of the school with one identificationCodes item keyed by the state course code
    /// system, without its identificationCode when <paramref name="identificationCode"/> is null.
    /// </summary>
    private static JsonObject Course(
        long schoolId,
        string courseCode,
        string courseTitle,
        string? identificationCode
    )
    {
        var item = new JsonObject { ["courseIdentificationSystemDescriptor"] = StateCourseCode };
        if (identificationCode is not null)
        {
            item["identificationCode"] = identificationCode;
        }

        return new()
        {
            ["courseCode"] = courseCode,
            ["courseTitle"] = courseTitle,
            ["numberOfParts"] = 1,
            ["educationOrganizationReference"] = new JsonObject { ["educationOrganizationId"] = schoolId },
            ["identificationCodes"] = new JsonArray(item),
        };
    }

    private static async Task SeedCoursePrerequisitesAsync(ApiIntegrationHarness harness, long schoolId)
    {
        await SeedDescriptorsAsync(harness);
        await SeedDescriptorAsync(harness, "CourseIdentificationSystemDescriptor", "State course code");
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(schoolId));
    }

    private static List<(string? System, string? Code)> IdentificationCodes(JsonObject course) =>
        [
            .. course["identificationCodes"]!
                .AsArray()
                .Select(item =>
                    (
                        item!["courseIdentificationSystemDescriptor"]?.GetValue<string>(),
                        item["identificationCode"]?.GetValue<string>()
                    )
                ),
        ];

    /// <summary>
    /// As in the ODS/API, an internationalAddresses item that matches a stored item may omit the
    /// required countryDescriptor its rule excludes, and keeps the stored country, while a new item
    /// without it is refused by the data policy.
    /// </summary>
    public static async Task It_keeps_the_excluded_required_descriptor_of_a_matched_item_and_refuses_a_new_item(
        ApiIntegrationHarness harness
    )
    {
        const long SchoolId = 593140;
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(SchoolId));

        JsonObject matched = SchoolWithCollections(SchoolId);
        matched["id"] = location.Split('/')[^1];
        JsonObject physical = matched["internationalAddresses"]![0]!.AsObject();
        physical.Remove("countryDescriptor");
        physical["addressLine1"] = "2 Rue Changed";
        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                matched,
                InternationalAddressCountryExcludedWritable
            )
        )
        {
            response
                .StatusCode.Should()
                .Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        }

        JsonObject afterUpdate = await GetAsync(harness, location, StandardJsonContentType);
        InternationalAddresses(afterUpdate)
            .Should()
            .Equal(
                [("2 Rue Changed", Descriptor("CountryDescriptor", "FR"))],
                "the matched item applies its visible change and keeps its country: {0}",
                afterUpdate
            );

        JsonObject added = SchoolWithCollections(SchoolId);
        added["id"] = location.Split('/')[^1];
        JsonArray addresses = added["internationalAddresses"]!.AsArray();
        addresses[0]!.AsObject().Remove("countryDescriptor");
        addresses[0]!["addressLine1"] = "2 Rue Changed";
        addresses.Add(
            new JsonObject
            {
                ["addressTypeDescriptor"] = Descriptor("AddressTypeDescriptor", "Mailing"),
                ["addressLine1"] = "3 Rue Nouvelle",
            }
        );
        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                added,
                InternationalAddressCountryExcludedWritable
            )
        )
        {
            string body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType, body);
        }

        JsonObject afterRefusal = await GetAsync(harness, location, StandardJsonContentType);
        InternationalAddresses(afterRefusal)
            .Should()
            .Equal(
                [("2 Rue Changed", Descriptor("CountryDescriptor", "FR"))],
                "a refused update must not store the new item: {0}",
                afterRefusal
            );
    }

    /// <summary>
    /// A PUT, or a POST that updates, through the internationalAddresses rule that excludes the required
    /// countryDescriptor is refused when it adds an item without it, and changes nothing: neither the
    /// matched item's addressLine1 nor the nameOfInstitution it also changes (profiles.md, creatability
    /// decision table: new collection item).
    /// </summary>
    public static async Task It_refuses_a_new_item_without_the_excluded_required_descriptor_and_changes_nothing(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (
            (HttpMethod method, long schoolId) in new[]
            {
                (HttpMethod.Put, 593152L),
                (HttpMethod.Post, 593153L),
            }
        )
        {
            string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(schoolId));

            JsonObject update = SchoolWithCollections(schoolId);
            update["nameOfInstitution"] = "Changed Name";
            JsonArray addresses = update["internationalAddresses"]!.AsArray();
            addresses[0]!.AsObject().Remove("countryDescriptor");
            addresses[0]!["addressLine1"] = "2 Rue Changed";
            addresses.Add(
                new JsonObject
                {
                    ["addressTypeDescriptor"] = Descriptor("AddressTypeDescriptor", "Mailing"),
                    ["addressLine1"] = "3 Rue Nouvelle",
                }
            );

            await ProfiledWriteSupport.UpdateExpectingProblemAsync(
                harness,
                method,
                SchoolsEndpoint,
                location,
                update,
                InternationalAddressCountryExcludedWritable,
                HttpStatusCode.BadRequest,
                DataPolicyEnforcedType
            );

            await ProfiledWriteSupport.AssertStoredAsync(
                harness,
                location,
                SchoolWithCollections(schoolId),
                $"{method}: the refused update changes nothing"
            );
        }
    }

    public static Task It_updates_by_put_an_item_whose_filter_tests_a_member_the_rule_hides(
        ApiIntegrationHarness harness
    ) => UpdateAnItemWhoseFilterTestsAHiddenMemberAsync(harness, HttpMethod.Put, 593147);

    public static Task It_updates_by_post_an_item_whose_filter_tests_a_member_the_rule_hides(
        ApiIntegrationHarness harness
    ) => UpdateAnItemWhoseFilterTestsAHiddenMemberAsync(harness, HttpMethod.Post, 593148);

    /// <summary>
    /// An update through an internationalAddresses rule that filters items on the countryDescriptor
    /// it hides, and that sends an item whose country passes the filter, applies the
    /// visible addressLine1 change and keeps the stored country, even when it sends another country
    /// that passes the filter. The write hides the country, so the backend's stored-state projection
    /// must filter the request the profile accepted, not the writable body without the country.
    /// </summary>
    private static async Task UpdateAnItemWhoseFilterTestsAHiddenMemberAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        long schoolId
    )
    {
        await SeedDescriptorsAsync(harness);
        await SeedDescriptorAsync(harness, "CountryDescriptor", "CA");
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(schoolId));

        JsonObject update = SchoolWithCollections(schoolId);
        JsonNode address = update["internationalAddresses"]![0]!;
        address["addressLine1"] = "2 Rue Changed";
        address["countryDescriptor"] = Descriptor("CountryDescriptor", "CA");
        bool isPut = method == HttpMethod.Put;
        if (isPut)
        {
            update["id"] = location.Split('/')[^1];
        }

        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                method,
                isPut ? location : SchoolsEndpoint,
                update,
                InternationalAddressHiddenCountryFilterWritable
            )
        )
        {
            response
                .StatusCode.Should()
                .Be(
                    isPut ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                    await response.Content.ReadAsStringAsync()
                );
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        InternationalAddresses(stored)
            .Should()
            .Equal(
                [("2 Rue Changed", Descriptor("CountryDescriptor", "FR"))],
                "the item that passes the filter applies its visible change and keeps its country: {0}",
                stored
            );
    }

    /// <summary>
    /// As in the ODS/API, an IncludeOnly item filter on the optional localeDescriptor leaves out an
    /// address without a locale, which matches no listed value, even though the catalog adds the
    /// address key to a rule that lists only the locale. A GET returns only the address whose
    /// locale passes the filter, with that key.
    /// </summary>
    public static async Task It_leaves_out_on_read_an_item_without_the_value_its_IncludeOnly_filter_tests(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await SeedDescriptorAsync(harness, "LocaleDescriptor", "City");
        JsonObject school = SchoolWithCollections(593149);
        JsonObject withLocale = school["addresses"]![0]!.AsObject();
        withLocale["localeDescriptor"] = Descriptor("LocaleDescriptor", "City");
        JsonObject withoutLocale = withLocale.DeepClone().AsObject();
        withoutLocale.Remove("localeDescriptor");
        withoutLocale["streetNumberName"] = "2 Side St";
        school["addresses"]!.AsArray().Add(withoutLocale);
        string location = await CreateAsync(harness, SchoolsEndpoint, school);

        JsonObject read = await GetAsync(harness, location, AddressLocaleFilterReadable);

        JsonNode
            .DeepEquals(read["addresses"], new JsonArray(withLocale.DeepClone()))
            .Should()
            .BeTrue("only the address whose locale passes the filter is read, with its key: {0}", read);
    }

    /// <summary>
    /// A PUT, or a POST that updates, through a profile that hides the
    /// assessmentReportingMethodDescriptor a performanceLevel object requires is refused when it adds
    /// a performanceLevel to a stored requiredAssessments item that has none, whether it leaves the
    /// descriptor out or sends one the profile discards. The object lives in the item's table, so
    /// without the check the plan would store it without the required descriptor. The stored item
    /// stays as it was.
    /// </summary>
    public static async Task It_refuses_an_object_a_write_adds_to_a_stored_item_when_the_profile_hides_its_required_member(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593150);
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            AssessmentKeyedPlan(593150, 24, "LISTED-MEMBERS-B")
        );

        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            foreach (bool sendsHiddenDescriptor in new[] { false, true })
            {
                JsonObject update = AssessmentKeyedPlan(593150, 24, "LISTED-MEMBERS-B");
                bool isPut = method == HttpMethod.Put;
                if (isPut)
                {
                    update["id"] = location.Split('/')[^1];
                }
                var performanceLevel = new JsonObject
                {
                    ["performanceLevelDescriptor"] = Descriptor("PerformanceLevelDescriptor", "Proficient"),
                };
                if (sendsHiddenDescriptor)
                {
                    performanceLevel["assessmentReportingMethodDescriptor"] = Descriptor(
                        "AssessmentReportingMethodDescriptor",
                        "Scale score"
                    );
                }
                update["requiredAssessments"]![0]!["performanceLevel"] = performanceLevel;

                using HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : GraduationPlansEndpoint,
                    update,
                    PerformanceLevelReportingMethodExcludedWritable
                );
                string body = await response.Content.ReadAsStringAsync();
                response
                    .StatusCode.Should()
                    .Be(HttpStatusCode.BadRequest, $"{method} sending={sendsHiddenDescriptor}: {body}");
                JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType, body);
            }
        }

        JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
        stored["requiredAssessments"]![0]!
            .AsObject()
            .ContainsKey("performanceLevel")
            .Should()
            .BeFalse($"the refused requests add nothing: {stored}");
    }

    /// <summary>
    /// A PUT, or a POST that updates, through the same profile may leave the hidden
    /// assessmentReportingMethodDescriptor out of the performanceLevel a stored requiredAssessments
    /// item has: it applies the visible change and keeps the stored descriptor.
    /// </summary>
    public static async Task It_updates_the_object_a_stored_item_has_omitting_the_required_member_the_profile_hides(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593151);
        string location = await CreateAsync(
            harness,
            GraduationPlansEndpoint,
            ScoredPlan(593151, 24, ScoredItem("LISTED-MEMBERS-B", "10", "20"))
        );

        foreach (
            (HttpMethod method, string minimumScore) in new[]
            {
                (HttpMethod.Put, "15"),
                (HttpMethod.Post, "16"),
            }
        )
        {
            JsonObject update = AssessmentKeyedPlan(593151, 24, "LISTED-MEMBERS-B");
            bool isPut = method == HttpMethod.Put;
            if (isPut)
            {
                update["id"] = location.Split('/')[^1];
            }
            update["requiredAssessments"]![0]!["performanceLevel"] = new JsonObject
            {
                ["performanceLevelDescriptor"] = Descriptor("PerformanceLevelDescriptor", "Proficient"),
                ["minimumScore"] = minimumScore,
            };

            using (
                HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : GraduationPlansEndpoint,
                    update,
                    PerformanceLevelReportingMethodExcludedWritable
                )
            )
            {
                response
                    .StatusCode.Should()
                    .Be(
                        isPut ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                        $"{method}: {await response.Content.ReadAsStringAsync()}"
                    );
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            JsonNode storedLevel = stored["requiredAssessments"]![0]!["performanceLevel"]!;
            storedLevel["minimumScore"]!.GetValue<string>().Should().Be(minimumScore, stored.ToString());
            storedLevel["assessmentReportingMethodDescriptor"]!
                .GetValue<string>()
                .Should()
                .Be(Descriptor("AssessmentReportingMethodDescriptor", "Scale score"), stored.ToString());
        }
    }

    /// <summary>
    /// A PUT, or a POST that updates, through the profile that hides the assessmentReportingMethodDescriptor
    /// a performanceLevel object requires, and that omits the performanceLevel of a matched
    /// requiredAssessments item, keeps the object for its hidden descriptor. The object keeps the
    /// performanceLevelDescriptor it requires and clears the visible minimumScore, and the item keeps the
    /// scores the IncludeOnly rule leaves out (profiles.md, inlined scope VisibleAbsent kept by hidden data
    /// in a matched collection item; DMS-1745).
    /// </summary>
    public static async Task It_keeps_the_required_members_of_a_performance_level_an_update_omits_when_the_profile_hides_its_reporting_method(
        ApiIntegrationHarness harness
    )
    {
        foreach (
            (HttpMethod method, long schoolId) in new[]
            {
                (HttpMethod.Put, 593154L),
                (HttpMethod.Post, 593155L),
            }
        )
        {
            await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, schoolId);
            string location = await CreateAsync(
                harness,
                GraduationPlansEndpoint,
                ScoredPlan(schoolId, 24, ScoredItem("LISTED-MEMBERS-B", "10", "20"))
            );

            await ProfiledWriteSupport.UpdateExpectingSuccessAsync(
                harness,
                method,
                GraduationPlansEndpoint,
                location,
                AssessmentKeyedPlan(schoolId, 25, "LISTED-MEMBERS-B"),
                PerformanceLevelReportingMethodExcludedWritable
            );

            JsonObject keptItem = ScoredItem("LISTED-MEMBERS-B", "10", "20");
            keptItem["performanceLevel"]!.AsObject().Remove("minimumScore");
            await ProfiledWriteSupport.AssertStoredAsync(
                harness,
                location,
                ScoredPlan(schoolId, 25, keptItem),
                $"{method}: the omitted performanceLevel keeps its required and hidden descriptors"
            );
        }
    }

    /// <summary>
    /// A PUT, or a POST that updates, through the same profile may name a stored requiredAssessments
    /// item by an assessment reference in another letter case. SQL Server resolves the reference to
    /// the stored assessment and matches the stored item, so the request may leave the hidden
    /// assessmentReportingMethodDescriptor out of the performanceLevel that item has, and the item
    /// keeps the stored descriptor, while a performanceLevel added to a stored item that has none is
    /// still refused. Through a profile that shows the item's scores, such a request updates the score
    /// the item has. PostgreSQL compares the identifier ordinally, so it resolves no assessment and
    /// refuses every such request as an unresolved reference.
    /// </summary>
    public static async Task It_matches_a_stored_item_whose_reference_a_write_names_in_another_letter_case(
        ApiIntegrationHarness harness
    )
    {
        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593152);
        JsonObject plan = AssessmentKeyedPlan(593152, 24, "LISTED-MEMBERS-B", "LISTED-MEMBERS-C");
        plan["requiredAssessments"]![0] = ScoredItem("LISTED-MEMBERS-B", "10", "20");
        string location = await CreateAsync(harness, GraduationPlansEndpoint, plan);
        bool isPostgresql = harness.DbConnection is NpgsqlConnection;

        foreach (
            (HttpMethod method, string minimumScore) in new[]
            {
                (HttpMethod.Put, "15"),
                (HttpMethod.Post, "16"),
            }
        )
        {
            JsonObject update = AssessmentKeyedPlan(593152, 24, "listed-members-b", "LISTED-MEMBERS-C");
            update["requiredAssessments"]![0]!["performanceLevel"] = new JsonObject
            {
                ["performanceLevelDescriptor"] = Descriptor("PerformanceLevelDescriptor", "Proficient"),
                ["minimumScore"] = minimumScore,
            };

            await SendToPlanExpectingAsync(
                harness,
                location,
                isPostgresql,
                method,
                update,
                method == HttpMethod.Put ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                expectedSqlServerType: null
            );

            if (!isPostgresql)
            {
                JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
                JsonNode storedLevel = StoredItem(stored, "LISTED-MEMBERS-B")["performanceLevel"]!;
                storedLevel["minimumScore"]!.GetValue<string>().Should().Be(minimumScore, stored.ToString());
                storedLevel["assessmentReportingMethodDescriptor"]!
                    .GetValue<string>()
                    .Should()
                    .Be(Descriptor("AssessmentReportingMethodDescriptor", "Scale score"), stored.ToString());
            }
        }

        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            JsonObject add = AssessmentKeyedPlan(593152, 24, "LISTED-MEMBERS-B", "listed-members-c");
            foreach (JsonNode? item in add["requiredAssessments"]!.AsArray())
            {
                item!["performanceLevel"] = new JsonObject
                {
                    ["performanceLevelDescriptor"] = Descriptor("PerformanceLevelDescriptor", "Proficient"),
                };
            }

            await SendToPlanExpectingAsync(
                harness,
                location,
                isPostgresql,
                method,
                add,
                HttpStatusCode.BadRequest,
                expectedSqlServerType: DataPolicyEnforcedType
            );
        }

        JsonObject afterRefusals = await GetAsync(harness, location, StandardJsonContentType);
        StoredItem(afterRefusals, "LISTED-MEMBERS-C")
            .AsObject()
            .ContainsKey("performanceLevel")
            .Should()
            .BeFalse($"the refused requests add nothing: {afterRefusals}");

        foreach (
            (HttpMethod method, string scoreMinimum) in new[]
            {
                (HttpMethod.Put, "25"),
                (HttpMethod.Post, "26"),
            }
        )
        {
            // The stored item keeps the spelling the last matched request sent, so name it in the other case.
            string storedIdentifier = isPostgresql
                ? "LISTED-MEMBERS-B"
                : StoredItem(await GetAsync(harness, location, StandardJsonContentType), "LISTED-MEMBERS-B")[
                    "assessmentReference"
                ]!["assessmentIdentifier"]!.GetValue<string>();
            string recasedIdentifier =
                storedIdentifier == storedIdentifier.ToUpperInvariant()
                    ? storedIdentifier.ToLowerInvariant()
                    : storedIdentifier.ToUpperInvariant();
            JsonObject scoreUpdate = AssessmentKeyedPlan(593152, 24, recasedIdentifier, "LISTED-MEMBERS-C");
            scoreUpdate["requiredAssessments"]![0]!["scores"] = new JsonArray(
                new JsonObject
                {
                    ["assessmentReportingMethodDescriptor"] = Descriptor(
                        "AssessmentReportingMethodDescriptor",
                        "Scale score"
                    ),
                    ["minimumScore"] = scoreMinimum,
                }
            );

            await SendToPlanExpectingAsync(
                harness,
                location,
                isPostgresql,
                method,
                scoreUpdate,
                method == HttpMethod.Put ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                expectedSqlServerType: null,
                IncludeOnlyScoresWritable
            );

            if (!isPostgresql)
            {
                JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
                JsonNode storedItem = StoredItem(stored, "LISTED-MEMBERS-B");
                storedItem["scores"]!
                    .AsArray()
                    .Select(score => score!["minimumScore"]!.GetValue<string>())
                    .Should()
                    .Equal([scoreMinimum], stored.ToString());
                storedItem["performanceLevel"]!["minimumScore"]!
                    .GetValue<string>()
                    .Should()
                    .Be("16", $"the profile hides the performanceLevel: {stored}");
            }
        }
    }

    /// <summary>
    /// The SQL Server identity collation equates spellings that differ by more than letter case, such as
    /// STRAßE and STRASSE, and resolves a reference named in either to the one stored assessment. A PUT,
    /// or a POST that updates, through the same profile may then name a stored requiredAssessments item
    /// in the other spelling and leave the hidden assessmentReportingMethodDescriptor out of the
    /// performanceLevel that item has, and the item keeps the stored descriptor, while a
    /// performanceLevel added to a stored item named in the other spelling is still refused. PostgreSQL
    /// compares the identifier ordinally, so it resolves no assessment and refuses every such request as
    /// an unresolved reference.
    /// </summary>
    public static async Task It_matches_a_stored_item_whose_reference_a_write_names_in_a_spelling_the_collation_equates(
        ApiIntegrationHarness harness
    )
    {
        const string StrasseWithEszett = "LISTED-MEMBERS-STRA\u00DFE";
        const string StrasseWithDoubleS = "LISTED-MEMBERS-STRASSE";
        const string GrosseWithEszett = "LISTED-MEMBERS-GRO\u00DFE";
        const string GrosseWithDoubleS = "LISTED-MEMBERS-GROSSE";

        await SeedAssessmentKeyedPlanPrerequisitesAsync(harness, 593153);
        await SeedAssessmentAsync(harness, StrasseWithEszett);
        await SeedAssessmentAsync(harness, GrosseWithEszett);
        JsonObject plan = AssessmentKeyedPlan(593153, 24, StrasseWithEszett, GrosseWithEszett);
        plan["requiredAssessments"]![0] = ScoredItem(StrasseWithEszett, "10", "20");
        string location = await CreateAsync(harness, GraduationPlansEndpoint, plan);
        bool isPostgresql = harness.DbConnection is NpgsqlConnection;

        foreach (
            (HttpMethod method, string minimumScore) in new[]
            {
                (HttpMethod.Put, "15"),
                (HttpMethod.Post, "16"),
            }
        )
        {
            // Name the item in the spelling it is not stored in, whichever the previous write left.
            string storedSpelling = ItemIdentifierStartingWith(
                await GetAsync(harness, location, StandardJsonContentType),
                "LISTED-MEMBERS-STRA"
            );
            string otherSpelling =
                storedSpelling == StrasseWithEszett ? StrasseWithDoubleS : StrasseWithEszett;
            JsonObject update = AssessmentKeyedPlan(593153, 24, otherSpelling, GrosseWithEszett);
            update["requiredAssessments"]![0]!["performanceLevel"] = new JsonObject
            {
                ["performanceLevelDescriptor"] = Descriptor("PerformanceLevelDescriptor", "Proficient"),
                ["minimumScore"] = minimumScore,
            };

            await SendToPlanExpectingAsync(
                harness,
                location,
                isPostgresql,
                method,
                update,
                method == HttpMethod.Put ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                expectedSqlServerType: null
            );

            if (!isPostgresql)
            {
                JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
                JsonNode storedLevel = ItemStartingWith(stored, "LISTED-MEMBERS-STRA")["performanceLevel"]!;
                storedLevel["minimumScore"]!.GetValue<string>().Should().Be(minimumScore, stored.ToString());
                storedLevel["assessmentReportingMethodDescriptor"]!
                    .GetValue<string>()
                    .Should()
                    .Be(Descriptor("AssessmentReportingMethodDescriptor", "Scale score"), stored.ToString());
            }
        }

        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            string storedSpelling = ItemIdentifierStartingWith(
                await GetAsync(harness, location, StandardJsonContentType),
                "LISTED-MEMBERS-STRA"
            );
            JsonObject add = AssessmentKeyedPlan(593153, 24, storedSpelling, GrosseWithDoubleS);
            foreach (JsonNode? item in add["requiredAssessments"]!.AsArray())
            {
                item!["performanceLevel"] = new JsonObject
                {
                    ["performanceLevelDescriptor"] = Descriptor("PerformanceLevelDescriptor", "Proficient"),
                };
            }

            await SendToPlanExpectingAsync(
                harness,
                location,
                isPostgresql,
                method,
                add,
                HttpStatusCode.BadRequest,
                expectedSqlServerType: DataPolicyEnforcedType
            );
        }

        JsonObject afterRefusals = await GetAsync(harness, location, StandardJsonContentType);
        ItemStartingWith(afterRefusals, "LISTED-MEMBERS-GRO")
            .AsObject()
            .ContainsKey("performanceLevel")
            .Should()
            .BeFalse($"the refused requests add nothing: {afterRefusals}");
    }

    /// <summary>
    /// Sends <paramref name="payload"/> to the graduation plan at <paramref name="location"/>, as a PUT
    /// to it or a POST that updates it, and checks the answer: on PostgreSQL 409
    /// unresolved-reference, and on SQL Server <paramref name="expectedSqlServerStatus"/> with
    /// <paramref name="expectedSqlServerType"/> when one is given.
    /// </summary>
    private static async Task SendToPlanExpectingAsync(
        ApiIntegrationHarness harness,
        string location,
        bool postgresql,
        HttpMethod method,
        JsonObject payload,
        HttpStatusCode expectedSqlServerStatus,
        string? expectedSqlServerType,
        string contentType = PerformanceLevelReportingMethodExcludedWritable
    )
    {
        bool isPut = method == HttpMethod.Put;
        if (isPut)
        {
            payload["id"] = location.Split('/')[^1];
        }

        using HttpResponseMessage response = await SendAsync(
            harness,
            method,
            isPut ? location : GraduationPlansEndpoint,
            payload,
            contentType
        );
        string body = await response.Content.ReadAsStringAsync();
        response
            .StatusCode.Should()
            .Be(postgresql ? HttpStatusCode.Conflict : expectedSqlServerStatus, $"{method}: {body}");

        string? expectedType = postgresql ? UnresolvedReferenceType : expectedSqlServerType;
        if (expectedType is not null)
        {
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(expectedType, body);
        }
    }

    /// <summary>
    /// The one requiredAssessments item of <paramref name="plan"/> whose assessment identifier starts
    /// with <paramref name="prefix"/>.
    /// </summary>
    private static JsonNode ItemStartingWith(JsonObject plan, string prefix) =>
        plan["requiredAssessments"]!
            .AsArray()
            .Single(item => ItemIdentifier(item!).StartsWith(prefix, StringComparison.Ordinal))!;

    private static string ItemIdentifierStartingWith(JsonObject plan, string prefix) =>
        ItemIdentifier(ItemStartingWith(plan, prefix));

    private static string ItemIdentifier(JsonNode item) =>
        item["assessmentReference"]!["assessmentIdentifier"]!.GetValue<string>();

    /// <summary>
    /// The requiredAssessments item of <paramref name="plan"/> whose assessment identifier equals
    /// <paramref name="assessmentIdentifier"/> in any letter case.
    /// </summary>
    private static JsonNode StoredItem(JsonObject plan, string assessmentIdentifier) =>
        plan["requiredAssessments"]!
            .AsArray()
            .Single(item =>
                string.Equals(
                    item!["assessmentReference"]!["assessmentIdentifier"]!.GetValue<string>(),
                    assessmentIdentifier,
                    StringComparison.OrdinalIgnoreCase
                )
            )!;

    private static async Task UpdateOmittingTheHiddenNameAsync(
        ApiIntegrationHarness harness,
        string writable,
        long schoolId
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(schoolId));

        foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            string webSite = $"https://{method.Method.ToLowerInvariant()}.example.org";
            JsonObject update = SchoolWithCollections(schoolId);
            update.Remove("nameOfInstitution");
            update["webSite"] = webSite;
            bool isPut = method == HttpMethod.Put;
            if (isPut)
            {
                update["id"] = location.Split('/')[^1];
            }

            using (
                HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : SchoolsEndpoint,
                    update,
                    writable
                )
            )
            {
                response
                    .StatusCode.Should()
                    .Be(
                        isPut ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                        await response.Content.ReadAsStringAsync()
                    );
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["webSite"]!.GetValue<string>().Should().Be(webSite, stored.ToString());
            stored["nameOfInstitution"]!.GetValue<string>().Should().Be("Original Name", stored.ToString());
        }
    }

    private static async Task RefuseCreateOmittingTheHiddenNameAsync(
        ApiIntegrationHarness harness,
        string writable,
        long schoolId
    )
    {
        await SeedDescriptorsAsync(harness);
        JsonObject create = SchoolWithCollections(schoolId);
        create.Remove("nameOfInstitution");

        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                create,
                writable
            )
        )
        {
            string body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(DataPolicyEnforcedType, body);
        }

        (await GetManyAsync(harness, $"{SchoolsEndpoint}?schoolId={schoolId}"))
            .Should()
            .BeEmpty("a refused create must not store the school");
    }

    private static List<(string? AddressLine1, string? Country)> InternationalAddresses(JsonObject school) =>
        [
            .. school["internationalAddresses"]!
                .AsArray()
                .Select(address =>
                    (
                        address!["addressLine1"]?.GetValue<string>(),
                        address["countryDescriptor"]?.GetValue<string>()
                    )
                ),
        ];

    /// <summary>
    /// As in the ODS/API, an ExcludeOnly Property element that names the required gradeLevels
    /// collection excludes it in full: a read leaves it out, and a PUT or a POST that updates keeps
    /// the stored grade levels whether it omits them or sends others, while applying a visible change.
    /// </summary>
    public static async Task It_leaves_out_and_keeps_the_collection_an_ExcludeOnly_property_names(
        ApiIntegrationHarness harness
    )
    {
        const long SchoolId = 593141;
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(SchoolId));

        JsonObject read = await GetAsync(harness, location, PropertyGradeLevelsReadable);
        read.ContainsKey("gradeLevels").Should().BeFalse("the read rule lists gradeLevels: " + read);
        read["nameOfInstitution"]!.GetValue<string>().Should().Be("Original Name", read.ToString());

        (HttpMethod Method, bool SendsGradeLevels)[] updates =
        [
            (HttpMethod.Put, false),
            (HttpMethod.Put, true),
            (HttpMethod.Post, false),
            (HttpMethod.Post, true),
        ];
        foreach ((HttpMethod method, bool sendsGradeLevels) in updates)
        {
            string webSite =
                $"https://{method.Method.ToLowerInvariant()}-{(sendsGradeLevels ? "sent" : "omitted")}.example.org";
            JsonObject update = SchoolWithCollections(SchoolId, gradeCount: 2);
            update["webSite"] = webSite;
            if (!sendsGradeLevels)
            {
                update.Remove("gradeLevels");
            }

            bool isPut = method == HttpMethod.Put;
            if (isPut)
            {
                update["id"] = location.Split('/')[^1];
            }

            using (
                HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : SchoolsEndpoint,
                    update,
                    PropertyGradeLevelsWritable
                )
            )
            {
                response
                    .StatusCode.Should()
                    .Be(
                        isPut ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                        $"{method} {sendsGradeLevels}: {await response.Content.ReadAsStringAsync()}"
                    );
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["webSite"]!.GetValue<string>().Should().Be(webSite, stored.ToString());
            GradeDescriptors(stored)
                .Should()
                .HaveCount(4, $"{method} {sendsGradeLevels}: the stored grade levels are kept: {stored}");
        }
    }

    /// <summary>
    /// The ExcludeOnly Property element hides the required gradeLevels collection, so a POST that
    /// creates a School is refused by the data policy and stores nothing, whether it omits the
    /// collection or sends it.
    /// </summary>
    public static async Task It_refuses_a_create_missing_the_collection_an_ExcludeOnly_property_names(
        ApiIntegrationHarness harness
    )
    {
        const long SchoolId = 593142;
        await SeedDescriptorsAsync(harness);

        foreach (bool sendsGradeLevels in new[] { false, true })
        {
            JsonObject create = SchoolWithCollections(SchoolId);
            if (!sendsGradeLevels)
            {
                create.Remove("gradeLevels");
            }

            using HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                create,
                PropertyGradeLevelsWritable
            );
            string body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{sendsGradeLevels}: {body}");
            body.Should().Contain("Profile definition for 'School-ExcludeOnly-Property-GradeLevels'");
            JsonNode.Parse(body)!["type"]!
                .GetValue<string>()
                .Should()
                .Be(DataPolicyEnforcedType, $"{sendsGradeLevels}: {body}");
        }

        (await GetManyAsync(harness, $"{SchoolsEndpoint}?schoolId={SchoolId}"))
            .Should()
            .BeEmpty("a refused create must not store the school");
    }

    /// <summary>
    /// As in the ODS/API, an ExcludeOnly Property element that names the contentStandard object
    /// excludes it in full: a read leaves it out, and a PUT or a POST that updates keeps the stored
    /// object and its authors whether it omits the object or sends another, while applying a visible
    /// change.
    /// </summary>
    public static async Task It_leaves_out_and_keeps_the_object_an_ExcludeOnly_property_names(
        ApiIntegrationHarness harness
    )
    {
        const string LearningStandardId = "PROPERTY-STRUCTURAL-LS-1";
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(
            harness,
            LearningStandardsEndpoint,
            LearningStandardWithAuthors(LearningStandardId, "Original", "A", "Author One")
        );

        JsonObject read = await GetAsync(harness, location, PropertyContentStandardReadable);
        read.ContainsKey("contentStandard").Should().BeFalse("the read rule lists contentStandard: " + read);
        read["description"]!.GetValue<string>().Should().Be("Original", read.ToString());

        (HttpMethod Method, bool SendsContentStandard)[] updates =
        [
            (HttpMethod.Put, false),
            (HttpMethod.Put, true),
            (HttpMethod.Post, false),
            (HttpMethod.Post, true),
        ];
        foreach ((HttpMethod method, bool sendsContentStandard) in updates)
        {
            string description =
                $"{method.Method} {(sendsContentStandard ? "sent" : "omitted")} contentStandard";
            JsonObject update = LearningStandardWithAuthors(
                LearningStandardId,
                description,
                "B",
                "Author Two",
                "Author Three"
            );
            if (!sendsContentStandard)
            {
                update.Remove("contentStandard");
            }

            bool isPut = method == HttpMethod.Put;
            if (isPut)
            {
                update["id"] = location.Split('/')[^1];
            }

            using (
                HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : LearningStandardsEndpoint,
                    update,
                    PropertyContentStandardWritable
                )
            )
            {
                response
                    .StatusCode.Should()
                    .Be(
                        isPut ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                        $"{description}: {await response.Content.ReadAsStringAsync()}"
                    );
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["description"]!.GetValue<string>().Should().Be(description, stored.ToString());
            stored["contentStandard"]!["title"]!.GetValue<string>().Should().Be("A", stored.ToString());
            Authors(stored)
                .Should()
                .Equal(["Author One"], "{0}: the stored authors are kept: {1}", description, stored);
        }
    }

    /// <summary>
    /// The ODS/API rejects a profile whose IncludeOnly Property element names a collection when it
    /// loads, so a GET that names the readable profile is refused.
    /// </summary>
    public static async Task It_refuses_a_read_through_an_IncludeOnly_property_that_names_a_collection(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593143));

        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        request.Headers.TryAddWithoutValidation("Accept", IncludeOnlyPropertyGradeLevelsReadable);
        using HttpResponseMessage response = await harness.HttpClient.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable, body);
        JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(InvalidProfileUsageType, body);
    }

    /// <summary>
    /// A Property element of an IncludeOnly TPDM extension rule names the
    /// postSecondaryInstitutionReference reference object, which a profile treats as a property, so
    /// the profile loads and a GET through it returns the stored reference and only the other
    /// members it includes.
    /// </summary>
    public static async Task It_reads_through_an_IncludeOnly_extension_property_that_names_a_reference(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, PostSecondaryInstitutionsEndpoint, PostSecondaryInstitution(5931004));
        JsonObject school = SchoolWithCollections(593144);
        school["_ext"] = TpdmExtension(5931004);
        string location = await CreateAsync(harness, SchoolsEndpoint, school);

        JsonObject read = await GetAsync(harness, location, IncludeOnlyExtensionPropertyReferenceReadable);

        read["nameOfInstitution"].Should().NotBeNull(read.ToString());
        read.ContainsKey("gradeLevels").Should().BeFalse(read.ToString());
        read.ContainsKey("webSite").Should().BeFalse(read.ToString());
        long? postSecondaryInstitutionId = read["_ext"]
            ?["tpdm"]?["postSecondaryInstitutionReference"]?["postSecondaryInstitutionId"]?.GetValue<long>();
        postSecondaryInstitutionId.Should().Be(5931004, $"the extension rule includes the reference: {read}");
    }

    /// <summary>
    /// The ODS/API rejects a profile whose IncludeOnly Property element names an object when it
    /// loads, so a PUT or a POST that names the writable profile is refused, whether or not the stored
    /// object and the request hold authors, and nothing changes.
    /// </summary>
    public static async Task It_refuses_a_write_through_an_IncludeOnly_property_that_names_an_object(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (bool withAuthors in new[] { false, true })
        {
            string[] authors = withAuthors ? ["Author One"] : [];
            string learningStandardId = $"PROPERTY-STRUCTURAL-LS-{(withAuthors ? "AUTHORS" : "PLAIN")}";
            string location = await CreateAsync(
                harness,
                LearningStandardsEndpoint,
                LearningStandardWithAuthors(learningStandardId, "Original", "A", authors)
            );

            foreach (HttpMethod method in new[] { HttpMethod.Put, HttpMethod.Post })
            {
                string[] sentAuthors = withAuthors ? ["Author Two"] : [];
                JsonObject update = LearningStandardWithAuthors(
                    learningStandardId,
                    "Changed",
                    "B",
                    sentAuthors
                );
                bool isPut = method == HttpMethod.Put;
                if (isPut)
                {
                    update["id"] = location.Split('/')[^1];
                }

                using HttpResponseMessage response = await SendAsync(
                    harness,
                    method,
                    isPut ? location : LearningStandardsEndpoint,
                    update,
                    IncludeOnlyPropertyContentStandardWritable
                );
                string body = await response.Content.ReadAsStringAsync();

                response
                    .StatusCode.Should()
                    .Be(HttpStatusCode.NotAcceptable, $"{method} with authors {withAuthors}: {body}");
                JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(InvalidProfileUsageType, body);
            }

            JsonObject stored = await GetAsync(harness, location, StandardJsonContentType);
            stored["description"]!.GetValue<string>().Should().Be("Original", stored.ToString());
            stored["contentStandard"]!["title"]!.GetValue<string>().Should().Be("A", stored.ToString());
            Authors(stored).Should().Equal(authors, "a refused write changes nothing: {0}", stored);
        }
    }

    private static JsonObject LearningStandardWithAuthors(
        string id,
        string description,
        string title,
        params string[] authors
    )
    {
        JsonObject learningStandard = LearningStandard(id, description, title);
        if (authors.Length > 0)
        {
            learningStandard["contentStandard"]!["authors"] = new JsonArray([
                .. authors.Select(author => (JsonNode)new JsonObject { ["author"] = author }),
            ]);
        }

        return learningStandard;
    }

    private static List<string> Authors(JsonObject learningStandard) =>
        [
            .. (learningStandard["contentStandard"]?["authors"]?.AsArray() ?? []).Select(author =>
                author!["author"]!.GetValue<string>()
            ),
        ];

    public static async Task It_rejects_a_malformed_extension_wrapper_as_invalid_data(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(593123));

        JsonObject create = SchoolWithCollections(593124);
        create["_ext"] = false;
        JsonObject put = SchoolWithCollections(593123);
        put["id"] = location.Split('/')[^1];
        put["_ext"] = false;

        foreach (
            (HttpMethod method, string path, JsonObject payload) in new[]
            {
                (HttpMethod.Post, SchoolsEndpoint, create),
                (HttpMethod.Put, location, put),
            }
        )
        {
            using HttpResponseMessage response = await SendAsync(
                harness,
                method,
                path,
                payload,
                ExtensionObjectWritable
            );
            string body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{method}: {body}");
            JsonNode problem = JsonNode.Parse(body)!;
            problem["type"]!.GetValue<string>().Should().Be(DataValidationFailedType, body);
            problem["validationErrors"]!.AsObject().ContainsKey("$._ext").Should().BeTrue(body);
        }

        (await GetManyAsync(harness, $"{SchoolsEndpoint}?schoolId=593124")).Should().BeEmpty();
    }

    /// <summary>
    /// Creates the school, school year and assessments that <see cref="AssessmentKeyedPlan"/> refers to.
    /// </summary>
    private static async Task SeedAssessmentKeyedPlanPrerequisitesAsync(
        ApiIntegrationHarness harness,
        long schoolId
    )
    {
        await SeedDescriptorsAsync(harness);
        await CreateAsync(harness, SchoolsEndpoint, SchoolWithCollections(schoolId));
        using (
            HttpResponseMessage schoolYear = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolYearTypesEndpoint,
                new JsonObject
                {
                    ["schoolYear"] = 2027,
                    ["currentSchoolYear"] = false,
                    ["schoolYearDescription"] = "2026-2027",
                },
                StandardJsonContentType
            )
        )
        {
            schoolYear.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
        }

        foreach (
            string assessmentIdentifier in new[]
            {
                "LISTED-MEMBERS-B",
                "LISTED-MEMBERS-C",
                "LISTED-MEMBERS-D",
            }
        )
        {
            await SeedAssessmentAsync(harness, assessmentIdentifier);
        }
    }

    private static async Task SeedAssessmentAsync(ApiIntegrationHarness harness, string assessmentIdentifier)
    {
        using HttpResponseMessage assessment = await SendAsync(
            harness,
            HttpMethod.Post,
            AssessmentsEndpoint,
            new JsonObject
            {
                ["assessmentIdentifier"] = assessmentIdentifier,
                ["namespace"] = "uri://ed-fi.org/Assessment",
                ["assessmentTitle"] = assessmentIdentifier,
                ["academicSubjects"] = new JsonArray(
                    new JsonObject
                    {
                        ["academicSubjectDescriptor"] = Descriptor(
                            "AcademicSubjectDescriptor",
                            "Mathematics"
                        ),
                    }
                ),
            },
            StandardJsonContentType
        );
        assessment.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
    }

    /// <summary>
    /// A graduation plan whose requiredAssessments items are keyed by their assessment reference.
    /// </summary>
    private static JsonObject AssessmentKeyedPlan(
        long schoolId,
        int totalRequiredCredits,
        params string[] assessmentIdentifiers
    ) =>
        new()
        {
            ["educationOrganizationReference"] = new JsonObject { ["educationOrganizationId"] = schoolId },
            ["graduationPlanTypeDescriptor"] = Descriptor("GraduationPlanTypeDescriptor", "Standard"),
            ["graduationSchoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2027 },
            ["totalRequiredCredits"] = totalRequiredCredits,
            ["requiredAssessments"] = new JsonArray([
                .. assessmentIdentifiers.Select(identifier =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["assessmentReference"] = new JsonObject
                            {
                                ["assessmentIdentifier"] = identifier,
                                ["namespace"] = "uri://ed-fi.org/Assessment",
                            },
                        }
                ),
            ]),
        };

    /// <summary>
    /// A graduation plan with the given requiredAssessments items, as <see cref="ScoredItem"/> builds them.
    /// </summary>
    private static JsonObject ScoredPlan(long schoolId, int totalRequiredCredits, params JsonObject[] items)
    {
        JsonObject plan = AssessmentKeyedPlan(schoolId, totalRequiredCredits);
        plan["requiredAssessments"] = new JsonArray([.. items]);
        return plan;
    }

    /// <summary>
    /// A requiredAssessments item keyed by its assessment reference, with a performanceLevel object and
    /// one score.
    /// </summary>
    private static JsonObject ScoredItem(
        string assessmentIdentifier,
        string performanceMinimumScore,
        string scoreMinimum,
        string? performanceLevelDescriptor = null
    ) =>
        new()
        {
            ["assessmentReference"] = new JsonObject
            {
                ["assessmentIdentifier"] = assessmentIdentifier,
                ["namespace"] = "uri://ed-fi.org/Assessment",
            },
            ["performanceLevel"] = new JsonObject
            {
                ["performanceLevelDescriptor"] = performanceLevelDescriptor
                    ?? Descriptor("PerformanceLevelDescriptor", "Proficient"),
                ["assessmentReportingMethodDescriptor"] = Descriptor(
                    "AssessmentReportingMethodDescriptor",
                    "Scale score"
                ),
                ["minimumScore"] = performanceMinimumScore,
            },
            ["scores"] = new JsonArray(
                new JsonObject
                {
                    ["assessmentReportingMethodDescriptor"] = Descriptor(
                        "AssessmentReportingMethodDescriptor",
                        "Scale score"
                    ),
                    ["minimumScore"] = scoreMinimum,
                }
            ),
        };

    // ---------------------------------------------------------------------------------------------
    // HTTP
    // ---------------------------------------------------------------------------------------------

    private static async Task<string> CreateAsync(
        ApiIntegrationHarness harness,
        string endpoint,
        JsonObject payload
    )
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            endpoint,
            payload,
            StandardJsonContentType
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return LocationPath(response);
    }

    private static string LocationPath(HttpResponseMessage response) =>
        response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;

    private static async Task<HttpResponseMessage> SendAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string path,
        JsonObject payload,
        string contentType
    )
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, contentType),
        };
        return await harness.HttpClient.SendAsync(request);
    }

    private static async Task<JsonObject> GetAsync(ApiIntegrationHarness harness, string path, string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Clear();
        request.Headers.TryAddWithoutValidation("Accept", accept);
        using HttpResponseMessage response = await harness.HttpClient.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject();
    }

    private static async Task<JsonArray> GetManyAsync(ApiIntegrationHarness harness, string pathAndQuery)
    {
        using HttpResponseMessage response = await harness.HttpClient.GetAsync(pathAndQuery);
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsArray();
    }
}
