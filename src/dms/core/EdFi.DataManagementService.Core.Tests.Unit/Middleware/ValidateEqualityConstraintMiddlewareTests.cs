// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Utilities;
using EdFi.DataManagementService.Core.Validation;
using FluentAssertions;
using Json.Schema;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Middleware;

public class ValidateEqualityConstraintMiddlewareTests
{
    internal static ApiSchemaDocuments SchemaDocuments()
    {
        var equalityConstraints = new EqualityConstraint[]
        {
            new(
                new JsonPath("$.classPeriods[*].classPeriodReference.schoolId"),
                new JsonPath("$.schoolReference.schoolId")
            ),
        };

        return new ApiSchemaBuilder()
            .WithStartProject()
            .WithStartResource("BellSchedule")
            .WithJsonSchemaForInsert(
                JsonSchema.FromText(
                    """
                    {
                        "properties": {
                            "schoolReference": { "properties": { "schoolId": { "type": "integer" } } },
                            "classPeriods": {
                                "type": "array",
                                "items": {
                                    "properties": {
                                        "classPeriodReference": { "properties": { "schoolId": { "type": "integer" } } }
                                    }
                                }
                            }
                        }
                    }
                    """
                )
            )
            .WithEqualityConstraints(equalityConstraints)
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();
    }

    internal static IPipelineStep Middleware()
    {
        var equalityConstraintValidator = new EqualityConstraintValidator();
        return new ValidateEqualityConstraintMiddleware(NullLogger.Instance, equalityConstraintValidator);
    }

    internal RequestInfo Context(FrontendRequest frontendRequest, RequestMethod method, JsonNode parsedBody)
    {
        RequestInfo _requestInfo = new(frontendRequest, method, No.ServiceProvider)
        {
            ParsedBody = parsedBody,
            ApiSchemaDocuments = SchemaDocuments(),
            PathComponents = new(
                ProjectEndpointName: new("ed-fi"),
                EndpointName: new("bellSchedules"),
                Operation: ResourcePathOperation.Collection.Instance
            ),
        };
        _requestInfo.ProjectSchema = _requestInfo.ApiSchemaDocuments.FindProjectSchemaForProjectNamespace(
            new("ed-fi")
        )!;
        _requestInfo.ResourceSchema = new ResourceSchema(
            _requestInfo.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("bellSchedules"))
                ?? new JsonObject()
        );
        return _requestInfo;
    }

    [TestFixture("schoolReference", "classPeriods", "classPeriodReference", "schoolId")]
    [TestFixture("SchoolReference", "CLASSPERIODS", "ClassPeriodReference", "SCHOOLID")]
    [Parallelizable]
    public class Given_A_BellSchedule_With_School_References(
        string schoolReference,
        string classPeriods,
        string classPeriodReference,
        string schoolId
    ) : ValidateEqualityConstraintMiddlewareTests
    {
        private async Task<(RequestInfo Request, int NextCalls)> ValidateSchoolIds(int classPeriodSchoolId)
        {
            var body = JsonNode.Parse(
                $$"""
                {
                    "{{schoolReference}}": { "{{schoolId}}": 1 },
                    "{{classPeriods}}": [
                        { "{{classPeriodReference}}": { "classPeriodName": "01 - Traditional", "{{schoolId}}": {{classPeriodSchoolId}} } },
                        { "{{classPeriodReference}}": { "classPeriodName": "02 - Traditional", "{{schoolId}}": {{classPeriodSchoolId}} } }
                    ]
                }
                """
            )!;
            var request = Context(No.CreateFrontendRequest("traceId"), RequestMethod.POST, body);
            var lookup = SchemaNameLookup.Build(
                request.ProjectSchema.ProjectName,
                request.ResourceSchema.ResourceName,
                request.ResourceSchema.JsonSchemaForInsert
            );
            WriteBodyNormalizer.Normalize(request.ParsedBody, lookup);
            int nextCalls = 0;
            await Middleware()
                .Execute(request, () =>
                {
                    nextCalls++;
                    return Task.CompletedTask;
                });
            return (request, nextCalls);
        }

        [Test]
        public async Task It_continues_when_the_school_ids_match()
        {
            var (request, nextCalls) = await ValidateSchoolIds(classPeriodSchoolId: 1);

            request.FrontendResponse.Should().Be(No.FrontendResponse);
            nextCalls.Should().Be(1);
        }

        [Test]
        public async Task It_reports_conflicting_school_ids_at_both_schema_paths()
        {
            var (request, nextCalls) = await ValidateSchoolIds(classPeriodSchoolId: 2);

            nextCalls.Should().Be(0);
            request.FrontendResponse.StatusCode.Should().Be(400);
            request.FrontendResponse.Headers.Should().BeEmpty();
            var body = request.FrontendResponse.Body!;
            body["detail"]!
                .GetValue<string>()
                .Should()
                .Be("Data validation failed. See 'validationErrors' for details.");
            body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:bad-request:data-validation-failed");
            body["title"]!.GetValue<string>().Should().Be("Data Validation Failed");
            body["status"]!.GetValue<int>().Should().Be(400);
            body["correlationId"]!.GetValue<string>().Should().Be("traceId");
            body["errors"]!.AsArray().Should().BeEmpty();

            var errors = body["validationErrors"]!.AsObject();
            errors
                .Select(entry => entry.Key)
                .Should()
                .BeEquivalentTo(
                    "$.classPeriods[*].classPeriodReference.schoolId",
                    "$.schoolReference.schoolId"
                );
            foreach (var entry in errors)
            {
                entry
                    .Value!.AsArray()
                    .Select(message => message!.GetValue<string>())
                    .Should()
                    .Equal(
                        "All values supplied for 'schoolId' must match. Review all references (including those higher up in the resource's data) and align the following conflicting values: '2', '1'"
                    );
            }
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Conflicting_Hidden_Collection_Stripped_By_A_Writable_Profile
        : ValidateEqualityConstraintMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private bool _nextCalled;

        [SetUp]
        public async Task Setup()
        {
            // The raw submitted body carries a classPeriods collection whose
            // classPeriodReference.schoolId (2) conflicts with the resource-identity
            // schoolReference.schoolId (1). A writable profile hides classPeriods, so the shaper
            // strips it from the shaped write surface while preserving the identity reference.
            // Equality-constraint validation must run against the shaped body and ignore the hidden
            // conflict rather than reject the request.
            var rawBody = """
                {
                    "schoolReference": { "schoolId": 1 },
                    "bellScheduleName": "Test Schedule",
                    "totalInstructionalTime": 325,
                    "classPeriods": [
                      {
                        "classPeriodReference": {
                          "classPeriodName": "01 - Traditional",
                          "schoolId": 2
                        }
                      }
                    ],
                    "dates": [],
                    "gradeLevels": []
                }
                """;

            var shapedBody = """
                {
                    "schoolReference": { "schoolId": 1 },
                    "bellScheduleName": "Test Schedule",
                    "totalInstructionalTime": 325,
                    "dates": [],
                    "gradeLevels": []
                }
                """;

            var frontEndRequest = new FrontendRequest(
                "ed-fi/bellschedules",
                Form: null,
                Headers: [],
                QueryString: string.Empty,
                TraceId: new TraceId("traceId"),
                RouteQualifiers: []
            );
            _requestInfo = Context(frontEndRequest, RequestMethod.POST, JsonNode.Parse(rawBody)!);
            _requestInfo.BackendProfileWriteContext = new BackendProfileWriteContext(
                Request: new ProfileAppliedWriteRequest(
                    WritableRequestBody: JsonNode.Parse(shapedBody)!,
                    RootResourceCreatable: true,
                    RequestScopeStates: [],
                    VisibleRequestCollectionItems: []
                ),
                ProfileName: "TestProfile",
                CompiledScopeCatalog: [],
                StoredStateProjectionInvoker: null!
            );

            await Middleware()
                .Execute(_requestInfo, () =>
                {
                    _nextCalled = true;
                    return Task.CompletedTask;
                });
        }

        [Test]
        public void It_continues_the_pipeline()
        {
            _nextCalled.Should().BeTrue();
        }

        [Test]
        public void It_provides_no_response()
        {
            _requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
        }
    }
}
