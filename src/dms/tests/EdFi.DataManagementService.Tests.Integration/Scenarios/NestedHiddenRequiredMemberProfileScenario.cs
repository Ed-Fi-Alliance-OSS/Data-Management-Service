// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using static EdFi.DataManagementService.Tests.Integration.Scenarios.ProfiledWriteSupport;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Profiled updates of a StudentAssessment through
/// <c>Fixtures/Profiles/AuthoritativeDs52Tpdm/studentassessment-objective-scoreresults-excludes-datatype.xml</c>,
/// which hides the required resultDatatypeTypeDescriptor of the scoreResults nested in each student
/// objective assessment. Core derives the creatability of a nested item from the profile, top-down
/// through its parent. Every update runs as a PUT and as a POST that updates, each on its own
/// StudentAssessment, and the document read back without a profile must equal one expected document.
/// </summary>
internal static class NestedHiddenRequiredMemberProfileScenario
{
    private const string Resource = "StudentAssessment";
    private const string Endpoint = "/data/ed-fi/studentAssessments";
    private const string Profile = "StudentAssessment-Objective-ScoreResults-Excludes-Datatype";
    private const string AssessmentIdentifier = "NESTED-REQUIRED";
    private const string AssessmentNamespace = "uri://ed-fi.org/Assessment";
    private const string StudentUniqueId = "NESTED-STUDENT";
    private const string ScaleScore = "uri://ed-fi.org/AssessmentReportingMethodDescriptor#Scale score";
    private const string RawScore = "uri://ed-fi.org/AssessmentReportingMethodDescriptor#Raw score";
    private const string Integer = "uri://ed-fi.org/ResultDatatypeTypeDescriptor#Integer";

    /// <summary>
    /// An update of a matched nested score result that leaves out the hidden datatype changes the result
    /// and keeps the stored datatype (profiles.md, collection outcome table: a matched visible row is
    /// updated in place and keeps its hidden bindings).
    /// </summary>
    public static async Task It_keeps_the_hidden_required_datatype_of_a_matched_nested_score_result(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R3A-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "10", Integer)))
            );
            JsonObject read = await GetAsync(harness, location, Readable(Resource, Profile));
            read["studentObjectiveAssessments"]![0]!["scoreResults"]![0]!
                .AsObject()
                .ContainsKey("resultDatatypeTypeDescriptor")
                .Should()
                .BeFalse($"the profile hides the datatype: {read}");

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "12", datatype: null))),
                Writable(Resource, Profile)
            );

            await AssertStoredAsync(
                harness,
                location,
                StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "12", Integer))),
                $"{method}: the result changes and the hidden datatype is kept"
            );
        }
    }

    /// <summary>
    /// An update that adds a score result beside the matched one under a stored objective assessment is
    /// refused, because the profile hides a member the new item's creation requires, and changes nothing,
    /// including the matched result it also changes (profiles.md, creatability decision table: new
    /// collection item).
    /// </summary>
    public static async Task It_refuses_a_nested_score_result_an_update_adds_under_a_stored_objective_assessment(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R3B-{method.Method}";
            JsonObject original = StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "10", Integer)));
            string location = await CreateAsync(harness, Endpoint, original);

            await UpdateExpectingProblemAsync(
                harness,
                method,
                Endpoint,
                location,
                StudentAssessment(
                    id,
                    Objective(
                        "OA-1",
                        Score(ScaleScore, "12", datatype: null),
                        Score(RawScore, "5", datatype: null)
                    )
                ),
                Writable(Resource, Profile),
                HttpStatusCode.BadRequest,
                DataPolicyEnforcedType
            );

            await AssertStoredAsync(
                harness,
                location,
                original,
                $"{method}: the refused update changes nothing"
            );
        }
    }

    public static async Task It_adds_an_objective_assessment_without_score_results(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R3D-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "10", Integer)))
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                StudentAssessment(
                    id,
                    Objective("OA-1", Score(ScaleScore, "12", datatype: null)),
                    Objective("OA-2")
                ),
                Writable(Resource, Profile)
            );

            await AssertStoredAsync(
                harness,
                location,
                StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "12", Integer)), Objective("OA-2")),
                $"{method}: only a new score result needs the hidden datatype"
            );
        }
    }

    /// <summary>
    /// An update that adds an objective assessment carrying a score result is refused, because the new
    /// nested score result is not creatable, and changes nothing, including the stored objective
    /// assessment's result it also changes (profiles.md, worked example 5: top-down creatability).
    /// </summary>
    public static async Task It_refuses_a_nested_score_result_under_an_objective_assessment_an_update_adds(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R3C-{method.Method}";
            JsonObject original = StudentAssessment(id, Objective("OA-1", Score(ScaleScore, "10", Integer)));
            string location = await CreateAsync(harness, Endpoint, original);

            await UpdateExpectingProblemAsync(
                harness,
                method,
                Endpoint,
                location,
                StudentAssessment(
                    id,
                    Objective("OA-1", Score(ScaleScore, "12", datatype: null)),
                    Objective("OA-2", Score(ScaleScore, "7", datatype: null))
                ),
                Writable(Resource, Profile),
                HttpStatusCode.BadRequest,
                DataPolicyEnforcedType
            );

            await AssertStoredAsync(
                harness,
                location,
                original,
                $"{method}: the refused update changes nothing"
            );
        }
    }

    private static JsonObject StudentAssessment(
        string studentAssessmentIdentifier,
        params JsonObject[] objectives
    ) =>
        new()
        {
            ["studentAssessmentIdentifier"] = studentAssessmentIdentifier,
            ["assessmentReference"] = new JsonObject
            {
                ["assessmentIdentifier"] = AssessmentIdentifier,
                ["namespace"] = AssessmentNamespace,
            },
            ["studentReference"] = new JsonObject { ["studentUniqueId"] = StudentUniqueId },
            ["studentObjectiveAssessments"] = new JsonArray([.. objectives]),
        };

    private static JsonObject Objective(string identificationCode, params JsonObject[] scoreResults)
    {
        var objective = new JsonObject
        {
            ["objectiveAssessmentReference"] = new JsonObject
            {
                ["assessmentIdentifier"] = AssessmentIdentifier,
                ["identificationCode"] = identificationCode,
                ["namespace"] = AssessmentNamespace,
            },
        };
        if (scoreResults.Length > 0)
        {
            objective["scoreResults"] = new JsonArray([.. scoreResults]);
        }
        return objective;
    }

    private static JsonObject Score(string reportingMethod, string result, string? datatype)
    {
        var score = new JsonObject
        {
            ["assessmentReportingMethodDescriptor"] = reportingMethod,
            ["result"] = result,
        };
        if (datatype is not null)
        {
            score["resultDatatypeTypeDescriptor"] = datatype;
        }
        return score;
    }

    private static async Task SeedAsync(ApiIntegrationHarness harness)
    {
        (string Descriptor, string Code)[] descriptors =
        [
            ("AcademicSubjectDescriptor", "Mathematics"),
            ("AssessmentReportingMethodDescriptor", "Scale score"),
            ("AssessmentReportingMethodDescriptor", "Raw score"),
            ("ResultDatatypeTypeDescriptor", "Integer"),
        ];
        foreach ((string descriptor, string code) in descriptors)
        {
            await EnsureDescriptorAsync(harness, "ed-fi", "uri://ed-fi.org", descriptor, code);
        }

        await EnsureAsync(
            harness,
            "/data/ed-fi/students",
            new JsonObject
            {
                ["studentUniqueId"] = StudentUniqueId,
                ["firstName"] = "Nested",
                ["lastSurname"] = "Learner",
                ["birthDate"] = "2010-01-01",
            }
        );
        await EnsureAsync(
            harness,
            "/data/ed-fi/assessments",
            new JsonObject
            {
                ["assessmentIdentifier"] = AssessmentIdentifier,
                ["namespace"] = AssessmentNamespace,
                ["assessmentTitle"] = AssessmentIdentifier,
                ["academicSubjects"] = new JsonArray(
                    new JsonObject
                    {
                        ["academicSubjectDescriptor"] =
                            "uri://ed-fi.org/AcademicSubjectDescriptor#Mathematics",
                    }
                ),
            }
        );
        foreach (string identificationCode in new[] { "OA-1", "OA-2" })
        {
            await EnsureAsync(
                harness,
                "/data/ed-fi/objectiveAssessments",
                new JsonObject
                {
                    ["identificationCode"] = identificationCode,
                    ["assessmentReference"] = new JsonObject
                    {
                        ["assessmentIdentifier"] = AssessmentIdentifier,
                        ["namespace"] = AssessmentNamespace,
                    },
                }
            );
        }
    }
}
