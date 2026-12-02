// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using FluentAssertions;
using static EdFi.DataManagementService.Tests.Integration.Scenarios.KeyChangeCascadeScenario;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Public HTTP regression for SQL Server write-parameter declarations: a date-time column binds
/// as <c>datetime2(7)</c>, the column's own type. Left to SqlClient's inference, a UTC
/// <see cref="DateTime"/> binds as legacy <c>datetime</c>, which rejects years before 1753
/// before the command executes, and the POST fails with a 500. PostgreSQL already stores such a
/// value, so the PostgreSQL lane guards parity.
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
}
