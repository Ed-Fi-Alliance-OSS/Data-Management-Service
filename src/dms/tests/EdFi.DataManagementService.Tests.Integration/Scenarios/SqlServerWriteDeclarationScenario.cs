// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using static EdFi.DataManagementService.Tests.Integration.Scenarios.KeyChangeCascadeScenario;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Public HTTP regressions for SQL Server write-parameter declarations:
/// <list type="bullet">
/// <item>A date-time column binds as <c>datetime2(7)</c>, the column's own type. Left to SqlClient's
/// inference, a UTC <see cref="DateTime"/> binds as legacy <c>datetime</c>, which rejects years before
/// 1753 before the command executes, and the POST fails with a 500.</item>
/// <item>The descriptor identity probe binds its URI <c>nvarchar(max)</c>, so SQL Server still decides a
/// collation alias wider than 4,000 UTF-16 code units, and POST and PUT keep the stored identity.</item>
/// </list>
///
/// Bound to <c>FixtureKey.AuthoritativeDs52</c>, where <c>studentAssessment.administrationDate</c>
/// is the only top-level date-time property.
/// </summary>
internal static class SqlServerWriteDeclarationScenario
{
    private const string AcademicSubjectDescriptorsEndpoint = "/data/ed-fi/academicSubjectDescriptors";
    private const string AssessmentsEndpoint = "/data/ed-fi/assessments";
    private const string StudentAssessmentsEndpoint = "/data/ed-fi/studentAssessments";
    private const string Pre1753AdministrationDate = "1700-01-01T00:00:00Z";

    public static async Task It_stores_and_returns_a_date_time_before_1753(ApiIntegrationHarness harness)
    {
        string suffix = NewSuffix();
        string namespaceUri = $"uri://ed-fi.org/SqlServerWriteDeclarations/{suffix}";
        string studentUniqueId = $"stu-{suffix}";
        string assessmentIdentifier = $"ASMT-{suffix}";
        string assessmentNamespace = $"{namespaceUri}/Assessment";

        await SeedDescriptorAsync(
            harness,
            AcademicSubjectDescriptorsEndpoint,
            namespaceUri: $"{namespaceUri}/AcademicSubjectDescriptor",
            codeValue: "Mathematics",
            shortDescription: "Mathematics"
        );
        await SeedStudentAsync(harness, studentUniqueId);

        var assessmentPayload = new JsonObject
        {
            ["assessmentIdentifier"] = assessmentIdentifier,
            ["namespace"] = assessmentNamespace,
            ["assessmentTitle"] = $"Assessment {suffix}",
            ["academicSubjects"] = new JsonArray(
                new JsonObject
                {
                    ["academicSubjectDescriptor"] = $"{namespaceUri}/AcademicSubjectDescriptor#Mathematics",
                }
            ),
        };
        await PostExpectingCreatedAsync(harness, AssessmentsEndpoint, assessmentPayload);

        var studentAssessmentPayload = new JsonObject
        {
            ["studentAssessmentIdentifier"] = $"SA-{suffix}",
            ["assessmentReference"] = new JsonObject
            {
                ["assessmentIdentifier"] = assessmentIdentifier,
                ["namespace"] = assessmentNamespace,
            },
            ["studentReference"] = new JsonObject { ["studentUniqueId"] = studentUniqueId },
            ["administrationDate"] = Pre1753AdministrationDate,
        };
        string studentAssessmentLocationPath = await PostExpectingCreatedAsync(
            harness,
            StudentAssessmentsEndpoint,
            studentAssessmentPayload
        );

        JsonObject studentAssessment = await GetJsonObjectAsync(harness, studentAssessmentLocationPath);
        studentAssessment["administrationDate"]!.GetValue<string>().Should().Be(Pre1753AdministrationDate);
    }

    /// <summary>
    /// Code value <c>A</c> followed by one emoji ZWJ sequence passes the code value's <c>maxLength</c> of 50
    /// (two text elements) but makes a URI over 4,000 UTF-16 code units. SQL Server's identity collation
    /// leaves the emoji and joiners unweighted, so it is an alias of the stored <c>A</c>: POST updates that
    /// descriptor and PUT accepts it, both keeping the stored code value.
    /// </summary>
    public static async Task It_keeps_the_stored_identity_for_a_descriptor_alias_wider_than_4000_code_units(
        ApiIntegrationHarness harness
    )
    {
        string namespaceUri =
            $"uri://ed-fi.org/SqlServerWriteDeclarations/{NewSuffix()}/AcademicSubjectDescriptor";
        string alias =
            "A"
            + string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F600) + (char)0x200D, 1400))
            + char.ConvertFromUtf32(0x1F600);
        $"{namespaceUri}#{alias}".Length.Should().BeGreaterThan(4000);

        string seededPath = await PostExpectingCreatedAsync(
            harness,
            AcademicSubjectDescriptorsEndpoint,
            DescriptorBody(namespaceUri, "A", "Seeded")
        );

        using (
            HttpResponseMessage post = await SendAsync(
                harness,
                HttpMethod.Post,
                AcademicSubjectDescriptorsEndpoint,
                DescriptorBody(namespaceUri, alias, "Posted through the alias")
            )
        )
        {
            post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
            post.Headers.Location.Should().NotBeNull();
            Uri location = post.Headers.Location!;
            (location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString)
                .Should()
                .Be(seededPath, "the alias POST updates the seeded descriptor");
        }

        await AssertStoredAsync(harness, seededPath, "Posted through the alias");

        JsonObject putBody = DescriptorBody(namespaceUri, alias, "Put through the alias");
        putBody["id"] = seededPath.Split('/')[^1];

        using (HttpResponseMessage put = await SendAsync(harness, HttpMethod.Put, seededPath, putBody))
        {
            put.StatusCode.Should().Be(HttpStatusCode.NoContent, await put.Content.ReadAsStringAsync());
        }

        await AssertStoredAsync(harness, seededPath, "Put through the alias");
    }

    private static async Task AssertStoredAsync(
        ApiIntegrationHarness harness,
        string path,
        string expectedShortDescription
    )
    {
        JsonObject descriptor = await GetJsonObjectAsync(harness, path);
        descriptor["codeValue"]!.GetValue<string>().Should().Be("A");
        descriptor["shortDescription"]!.GetValue<string>().Should().Be(expectedShortDescription);
    }

    private static JsonObject DescriptorBody(
        string namespaceUri,
        string codeValue,
        string shortDescription
    ) =>
        new()
        {
            ["namespace"] = namespaceUri,
            ["codeValue"] = codeValue,
            ["shortDescription"] = shortDescription,
        };

    private static async Task<HttpResponseMessage> SendAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string path,
        JsonObject body
    )
    {
        using HttpRequestMessage request = new(method, path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        return await harness.HttpClient.SendAsync(request);
    }
}
