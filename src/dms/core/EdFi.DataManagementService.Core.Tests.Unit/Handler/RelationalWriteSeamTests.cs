// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.ApiSchema.Model;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Handler;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Polly;
using static EdFi.DataManagementService.Core.Tests.Unit.TestHelper;

namespace EdFi.DataManagementService.Core.Tests.Unit.Handler;

[TestFixture]
[Parallelizable]
public class Given_Relational_Write_Seam
{
    private const string ProfilePersistPendingMessage =
        "Profile-aware relational merge/persist pending DMS-1124.";

    private RelationalWriteSeamFixture _fixture = null!;

    [SetUp]
    public void Setup()
    {
        _fixture = RelationalWriteSeamFixture.Create();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_routes_post_requests_through_the_relational_seam_for_both_dialects(
        SqlDialect dialect
    )
    {
        var documentInfo = _fixture.CreateDocumentInfo();
        var parsedBody = RelationalWriteSeamFixture.CreateComplexBody();
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: request => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.InsertSuccess(
                    ((RelationalWriteTargetRequest.Post)request.TargetRequest).CandidateDocumentUuid,
                    "\"44\""
                )
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            parsedBody,
            _fixture.CreateSupportedMappingSet(dialect),
            documentInfo
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(201);
        requestInfo.FrontendResponse.Headers["etag"].Should().Be("\"44\"");
        harness.WriteExecutor.Requests.Should().ContainSingle();

        var request = harness.WriteExecutor.Requests.Single();
        var createdDocumentUuid = (
            (RelationalWriteTargetRequest.Post)request.TargetRequest
        ).CandidateDocumentUuid;
        request.OperationKind.Should().Be(RelationalWriteOperationKind.Post);
        request.SelectedBody.Should().BeSameAs(requestInfo.ParsedBody);
        request
            .TargetRequest.Should()
            .BeEquivalentTo(
                new RelationalWriteTargetRequest.Post(
                    documentInfo.DocumentIdentity,
                    ((RelationalWriteTargetRequest.Post)request.TargetRequest).CandidateDocumentUuid
                )
            );
        request.ExistingDocumentReadPlan.Should().NotBeNull();
        request
            .ReferenceResolutionRequest.RequestResource.Should()
            .Be(new QualifiedResourceName("Ed-Fi", "Student"));
        request.ReferenceResolutionRequest.DocumentReferences.Should().HaveCount(3);
        request.ReferenceResolutionRequest.DescriptorReferences.Should().ContainSingle();

        requestInfo
            .FrontendResponse.LocationHeaderPath.Should()
            .Be($"/ed-fi/students/{createdDocumentUuid.Value}");
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_routes_put_requests_through_the_relational_seam_for_both_dialects(SqlDialect dialect)
    {
        var existingDocumentUuid = new DocumentUuid(Guid.Parse("bbbbbbbb-1111-2222-3333-cccccccccccc"));
        var parsedBody = RelationalWriteSeamFixture.CreateComplexBody();
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: request => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UpdateSuccess(
                    ((RelationalWriteTargetRequest.Put)request.TargetRequest).DocumentUuid,
                    "\"44\""
                )
            )
        );

        var requestInfo = await harness.ExecuteUpdateAsync(
            parsedBody,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(),
            existingDocumentUuid
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(204);
        requestInfo.FrontendResponse.Headers["etag"].Should().Be("\"44\"");
        harness.WriteExecutor.Requests.Should().ContainSingle();

        var request = harness.WriteExecutor.Requests.Single();
        request.OperationKind.Should().Be(RelationalWriteOperationKind.Put);
        request
            .TargetRequest.Should()
            .BeEquivalentTo(new RelationalWriteTargetRequest.Put(existingDocumentUuid));
        request.ExistingDocumentReadPlan.Should().NotBeNull();
        request.ReferenceResolutionRequest.DocumentReferences.Should().HaveCount(3);
        request.ReferenceResolutionRequest.DescriptorReferences.Should().ContainSingle();
        requestInfo
            .FrontendResponse.LocationHeaderPath.Should()
            .Be($"/ed-fi/students/{existingDocumentUuid.Value}");
    }

    [Test]
    public async Task It_maps_profiled_post_requests_to_the_executor_level_fenced_500_response()
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UnknownFailure(ProfilePersistPendingMessage)
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            RelationalWriteSeamFixture.CreateComplexBody(),
            _fixture.CreateSupportedMappingSet(SqlDialect.Pgsql),
            _fixture.CreateDocumentInfo(),
            backendProfileWriteContext: CreateBackendProfileWriteContext(
                RelationalWriteSeamFixture.CreateComplexBody()
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(500);
        requestInfo.FrontendResponse.Body!["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:system");
        harness.Logger.JoinedMessages().Should().Contain(ProfilePersistPendingMessage);
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task It_maps_profiled_post_root_creatability_rejections_to_data_policy_enforced_response()
    {
        const string profileName = "test-write-profile";

        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureProfileDataPolicy(profileName)
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            RelationalWriteSeamFixture.CreateComplexBody(),
            _fixture.CreateSupportedMappingSet(SqlDialect.Pgsql),
            _fixture.CreateDocumentInfo(),
            backendProfileWriteContext: CreateBackendProfileWriteContext(
                RelationalWriteSeamFixture.CreateComplexBody()
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(400);
        requestInfo.FrontendResponse.Body!["type"]!
            .GetValue<string>()
            .Should()
            .Be("urn:ed-fi:api:data-policy-enforced");
        requestInfo.FrontendResponse.Body!["errors"]![0]!.GetValue<string>().Should().Contain(profileName);
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task It_maps_profiled_put_requests_to_the_executor_level_fenced_500_response()
    {
        var existingDocumentUuid = new DocumentUuid(Guid.Parse("bbbbbbbb-1111-2222-3333-cccccccccccc"));
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UnknownFailure(ProfilePersistPendingMessage)
            )
        );

        var requestInfo = await harness.ExecuteUpdateAsync(
            RelationalWriteSeamFixture.CreateComplexBody(),
            _fixture.CreateSupportedMappingSet(SqlDialect.Pgsql),
            _fixture.CreateDocumentInfo(),
            existingDocumentUuid,
            backendProfileWriteContext: CreateBackendProfileWriteContext(
                RelationalWriteSeamFixture.CreateComplexBody()
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(500);
        requestInfo.FrontendResponse.Body!["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:system");
        harness.Logger.JoinedMessages().Should().Contain(ProfilePersistPendingMessage);
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_maps_missing_put_targets_to_not_found_for_both_dialects(SqlDialect dialect)
    {
        var requestedDocumentUuid = new DocumentUuid(Guid.Parse("cccccccc-1111-2222-3333-dddddddddddd"));
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UpdateFailureNotExists()
            )
        );

        var requestInfo = await harness.ExecuteUpdateAsync(
            RelationalWriteSeamFixture.CreateComplexBody(),
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(),
            requestedDocumentUuid
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(404);
        requestInfo.FrontendResponse.Body!["detail"]!
            .GetValue<string>()
            .Should()
            .Be("Resource to update was not found");
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_preserves_unresolved_document_reference_problem_details_for_executor_owned_failures(
        SqlDialect dialect
    )
    {
        var invalidReference = DocumentReferenceFailure.From(
            _fixture.CreateRootSchoolReference(),
            DocumentReferenceFailureReason.Missing
        );
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureReference([invalidReference], [])
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            JsonNode.Parse(
                """
                {
                  "schoolYear": 2026,
                  "schoolReference": {
                    "schoolId": 255901
                  }
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: true,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: false
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(409);
        var body = requestInfo.FrontendResponse.Body!.AsObject();
        body["detail"]!
            .GetValue<string>()
            .Should()
            .Be("One or more references could not be resolved. See 'validationErrors' for details.");
        body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:data-conflict:unresolved-reference");
        body["title"]!.GetValue<string>().Should().Be("Unresolved Reference");
        body["status"]!.GetValue<int>().Should().Be(409);
        body["correlationId"]!.GetValue<string>().Should().Be("relational-write-seam");
        body["validationErrors"]!["$.schoolReference"]![0]!
            .GetValue<string>()
            .Should()
            .Be("The referenced School item does not exist.");
        body["errors"]!.AsArray().Should().BeEmpty();
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task It_surfaces_executor_owned_validation_failures_through_the_handler()
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureValidation([
                    new WriteValidationFailure(new JsonPath("$.schoolYear"), "expected scalar kind 'Int32'"),
                ])
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            JsonNode.Parse(
                """
                {
                  "schoolYear": "2026"
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(SqlDialect.Pgsql),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: false,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: false
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(400);
        requestInfo.FrontendResponse.Body!["detail"]!
            .GetValue<string>()
            .Should()
            .Be("Data validation failed. See 'validationErrors' for details.");
        requestInfo.FrontendResponse.Body!["validationErrors"]!["$.schoolYear"]![0]!
            .GetValue<string>()
            .Should()
            .Contain("expected scalar kind 'Int32'");
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_preserves_identity_conflict_problem_details_for_executor_owned_failures(
        SqlDialect dialect
    )
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureIdentityConflict(
                    new ResourceName("Student"),
                    [new KeyValuePair<string, string>("studentUniqueId", "1000")]
                )
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            JsonNode.Parse(
                """
                {
                  "studentUniqueId": "1000"
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: false,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: false
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(409);

        var body = requestInfo.FrontendResponse.Body!.AsObject();
        body["detail"]!
            .GetValue<string>()
            .Should()
            .Be("The identifying value(s) of the item are the same as another item that already exists.");
        body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:data-conflict:non-unique-identity");
        body["title"]!.GetValue<string>().Should().Be("Identifying Values Are Not Unique");
        body["status"]!.GetValue<int>().Should().Be(409);
        body["correlationId"]!.GetValue<string>().Should().Be("relational-write-seam");
        body["validationErrors"]!.AsObject().Should().BeEmpty();
        body["errors"]![0]!
            .GetValue<string>()
            .Should()
            .Contain("A natural key conflict occurred when attempting to create a new resource Student");
        body["errors"]![0]!.GetValue<string>().Should().Contain("(studentUniqueId = 1000)");
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestFixture(SqlDialect.Pgsql)]
    [TestFixture(SqlDialect.Mssql)]
    [Parallelizable]
    public class Given_An_Executor_Owned_Put_Identity_Conflict(SqlDialect dialect)
    {
        private RelationalWriteSeamHarness _harness = null!;
        private RequestInfo _requestInfo = null!;

        private JsonObject Body => _requestInfo.FrontendResponse.Body!.AsObject();

        [SetUp]
        public async Task Setup()
        {
            var fixture = RelationalWriteSeamFixture.Create();
            var existingDocumentUuid = new DocumentUuid(Guid.Parse("bbbbbbbb-1111-2222-3333-cccccccccccc"));
            _harness = RelationalWriteSeamHarness.Create(
                resourceInfo: fixture.ResourceInfo,
                writeResultFactory: _ => new RelationalWriteExecutorResult.Update(
                    new UpdateResult.UpdateFailureIdentityConflict(
                        new ResourceName("Student"),
                        [new KeyValuePair<string, string>("studentUniqueId", "1000")]
                    )
                )
            );

            _requestInfo = await _harness.ExecuteUpdateAsync(
                JsonNode.Parse(
                    """
                    {
                      "studentUniqueId": "1000"
                    }
                    """
                )!,
                fixture.CreateSupportedMappingSet(dialect),
                fixture.CreateDocumentInfo(
                    includeRootSchoolReference: false,
                    includeNestedPeriodReferences: false,
                    includeProgramTypeDescriptor: false
                ),
                existingDocumentUuid
            );
        }

        [Test]
        public void It_returns_status_409()
        {
            _requestInfo.FrontendResponse.StatusCode.Should().Be(409);
        }

        [Test]
        public void It_returns_the_non_unique_identity_detail()
        {
            Body["detail"]!
                .GetValue<string>()
                .Should()
                .Be("The identifying value(s) of the item are the same as another item that already exists.");
        }

        [Test]
        public void It_returns_the_non_unique_identity_problem_type()
        {
            Body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:data-conflict:non-unique-identity");
        }

        [Test]
        public void It_returns_the_non_unique_identity_title()
        {
            Body["title"]!.GetValue<string>().Should().Be("Identifying Values Are Not Unique");
        }

        [Test]
        public void It_returns_status_409_in_the_problem_details()
        {
            Body["status"]!.GetValue<int>().Should().Be(409);
        }

        [Test]
        public void It_returns_the_request_correlation_id()
        {
            Body["correlationId"]!.GetValue<string>().Should().Be("relational-write-seam");
        }

        [Test]
        public void It_returns_no_validation_errors()
        {
            Body["validationErrors"]!.AsObject().Should().BeEmpty();
        }

        [Test]
        public void It_returns_a_single_error()
        {
            Body["errors"]!.AsArray().Should().ContainSingle();
        }

        [Test]
        public void It_returns_the_update_conflict_message_with_duplicate_keys_and_values()
        {
            Body["errors"]![0]!
                .GetValue<string>()
                .Should()
                .Be(
                    "A natural key conflict occurred when attempting to update a resource Student with a duplicate key. "
                        + "The duplicate keys and values are (studentUniqueId = 1000)"
                );
        }

        [Test]
        public void It_invokes_the_write_executor_once()
        {
            _harness.WriteExecutor.Requests.Should().ContainSingle();
        }
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_preserves_descriptor_reference_validation_problem_details_for_executor_owned_failures(
        SqlDialect dialect
    )
    {
        var invalidDescriptorReference = DescriptorReferenceFailure.From(
            _fixture
                .CreateDocumentInfo(
                    includeRootSchoolReference: false,
                    includeNestedPeriodReferences: false,
                    includeProgramTypeDescriptor: true
                )
                .DescriptorReferences.Single(),
            DescriptorReferenceFailureReason.Missing
        );
        var existingDocumentUuid = new DocumentUuid(Guid.Parse("bbbbbbbb-1111-2222-3333-cccccccccccc"));
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UpdateFailureReference([], [invalidDescriptorReference])
            )
        );

        var requestInfo = await harness.ExecuteUpdateAsync(
            JsonNode.Parse(
                """
                {
                  "programTypeDescriptor": "uri://ed-fi.org/programtypedescriptor#stem"
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: false,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: true
            ),
            existingDocumentUuid
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(400);

        var body = requestInfo.FrontendResponse.Body!.AsObject();
        body["detail"]!
            .GetValue<string>()
            .Should()
            .Be("Data validation failed. See 'validationErrors' for details.");
        body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:bad-request");
        body["title"]!.GetValue<string>().Should().Be("Bad Request");
        body["status"]!.GetValue<int>().Should().Be(400);
        body["correlationId"]!.GetValue<string>().Should().Be("relational-write-seam");
        body["validationErrors"]!["$.programTypeDescriptor"]![0]!
            .GetValue<string>()
            .Should()
            .Be("ProgramTypeDescriptor value 'uri://ed-fi.org/programtypedescriptor#stem' does not exist.");
        body["errors"]!.AsArray().Should().BeEmpty();
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_logs_rather_than_serves_unknown_failure_payloads_for_executor_owned_failures(
        SqlDialect dialect
    )
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UnknownFailure("Unexpected write-executor test fallback.")
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            JsonNode.Parse(
                """
                {
                  "studentUniqueId": "1000"
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: false,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: false
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(500);

        var expected = """
{
  "detail": "An unexpected problem has occurred.",
  "type": "urn:ed-fi:api:system",
  "title": "System Error",
  "status": 500,
  "correlationId": "relational-write-seam",
  "validationErrors": {},
  "errors": []
}
""";

        JsonNode
            .DeepEquals(requestInfo.FrontendResponse.Body, JsonNode.Parse(expected))
            .Should()
            .BeTrue(
                $"""
expected: {expected}

actual: {requestInfo.FrontendResponse.Body}
"""
            );

        harness.Logger.JoinedMessages().Should().Contain("Unexpected write-executor test fallback.");
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_keeps_retryable_post_write_conflicts_outside_dms_986_mapping(SqlDialect dialect)
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureWriteConflict()
            )
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            JsonNode.Parse(
                """
                {
                  "studentUniqueId": "1000"
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: false,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: false
            )
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(500);
        var body = requestInfo.FrontendResponse.Body!.AsObject();
        body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:system");
        body["title"]!.GetValue<string>().Should().Be("System Error");
        body["detail"]!.GetValue<string>().Should().Be("An unexpected problem has occurred.");
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_keeps_retryable_put_write_conflicts_outside_dms_986_mapping(SqlDialect dialect)
    {
        var existingDocumentUuid = new DocumentUuid(Guid.Parse("bbbbbbbb-1111-2222-3333-cccccccccccc"));
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UpdateFailureWriteConflict()
            )
        );

        var requestInfo = await harness.ExecuteUpdateAsync(
            JsonNode.Parse(
                """
                {
                  "studentUniqueId": "1000"
                }
                """
            )!,
            _fixture.CreateSupportedMappingSet(dialect),
            _fixture.CreateDocumentInfo(
                includeRootSchoolReference: false,
                includeNestedPeriodReferences: false,
                includeProgramTypeDescriptor: false
            ),
            existingDocumentUuid
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(500);
        var body = requestInfo.FrontendResponse.Body!.AsObject();
        body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:system");
        body["title"]!.GetValue<string>().Should().Be("System Error");
        body["detail"]!.GetValue<string>().Should().Be("An unexpected problem has occurred.");
        harness.WriteExecutor.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task It_treats_the_selected_body_as_the_authoritative_input_at_the_core_seam()
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: request => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.InsertSuccess(
                    ((RelationalWriteTargetRequest.Post)request.TargetRequest).CandidateDocumentUuid,
                    "\"test-etag\""
                )
            )
        );
        var selectedBody = RelationalWriteSeamFixture.CreateSelectedAuthoritativeBody();

        await harness.ExecuteUpsertAsync(
            selectedBody,
            _fixture.CreateSupportedMappingSet(SqlDialect.Pgsql),
            _fixture.CreateDocumentInfo(),
            originalBody: RelationalWriteSeamFixture.CreateOriginalBodyJson()
        );

        harness.WriteExecutor.Requests.Should().ContainSingle();
        harness.WriteExecutor.Requests.Single().SelectedBody.Should().BeSameAs(selectedBody);
    }

    [Test]
    public async Task It_surfaces_missing_write_plan_guard_rails_through_the_handler()
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => throw new AssertionException("Write executor should not be called.")
        );

        var requestInfo = await harness.ExecuteUpsertAsync(
            RelationalWriteSeamFixture.CreateComplexBody(),
            _fixture.CreateMissingWritePlanMappingSet(SqlDialect.Pgsql),
            _fixture.CreateDocumentInfo()
        );

        requestInfo.FrontendResponse.StatusCode.Should().Be(500);
        requestInfo.FrontendResponse.Body!["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:system");
        // Unquoted: the guard-rail message is exception-derived, so the handler logs it through the
        // sanitizer, whose whitelist drops the quotes the message itself puts around the name.
        harness
            .Logger.JoinedMessages()
            .Should()
            .Contain("Write plan lookup failed for resource Ed-Fi.Student");
        harness.WriteExecutor.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task It_keeps_missing_mapping_set_as_a_defensive_invariant_for_direct_handler_calls()
    {
        var harness = RelationalWriteSeamHarness.Create(
            resourceInfo: _fixture.ResourceInfo,
            writeResultFactory: _ => throw new AssertionException("Write executor should not be called.")
        );

        Func<Task> act = async () =>
            _ = await harness.ExecuteUpsertAsync(
                RelationalWriteSeamFixture.CreateComplexBody(),
                null,
                _fixture.CreateDocumentInfo()
            );

        var exception = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        exception.Message.Should().Contain("upsert requests").And.Contain("ResolveMappingSetMiddleware");
    }

    private static BackendProfileWriteContext CreateBackendProfileWriteContext(JsonNode requestBody)
    {
        return new BackendProfileWriteContext(
            Request: new ProfileAppliedWriteRequest(
                WritableRequestBody: requestBody,
                RootResourceCreatable: true,
                RequestScopeStates: [],
                VisibleRequestCollectionItems: []
            ),
            ProfileName: "test-profile",
            CompiledScopeCatalog: [],
            StoredStateProjectionInvoker: A.Fake<IStoredStateProjectionInvoker>()
        );
    }

    private sealed class RelationalWriteSeamHarness
    {
        private readonly IPipelineStep _upsertHandler;
        private readonly IPipelineStep _updateHandler;
        private readonly ResourceInfo _resourceInfo;
        private readonly IServiceProvider _serviceProvider;

        private RelationalWriteSeamHarness(
            ResourceInfo resourceInfo,
            IDocumentStoreRepository repository,
            CapturingWriteExecutor writeExecutor
        )
        {
            _resourceInfo = resourceInfo;
            WriteExecutor = writeExecutor;
            _serviceProvider = new RepositoryServiceProvider(repository);
            _upsertHandler = new UpsertHandler(Logger, ResiliencePipeline.Empty);
            _updateHandler = new UpdateByIdHandler(Logger, ResiliencePipeline.Empty);
        }

        public CapturingWriteExecutor WriteExecutor { get; }

        /// <summary>
        /// An unknown backend failure is logged rather than served, so the diagnostic text the seam
        /// produces is asserted here instead of in the response body.
        /// </summary>
        public CapturingSeamLogger Logger { get; } = new();

        public sealed class CapturingSeamLogger : ILogger
        {
            private readonly List<string> _messages = [];

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                _messages.Add(formatter(state, exception));
            }

            public string JoinedMessages() => string.Join('\n', _messages);
        }

        private sealed class ThrowingDescriptorWriteHandler : IDescriptorWriteHandler
        {
            public Task<UpsertResult> HandlePostAsync(
                DescriptorWriteRequest postRequest,
                UpsertActionAuthorization actionAuthorization,
                CancellationToken cancellationToken = default
            ) => throw new AssertionException("Descriptor POST was not expected.");

            public Task<UpdateResult> HandlePutAsync(
                DescriptorWriteRequest request,
                CancellationToken cancellationToken = default
            ) => throw new AssertionException("Descriptor PUT was not expected.");

            public Task<DeleteResult> HandleDeleteAsync(
                DescriptorDeleteRequest request,
                CancellationToken cancellationToken = default
            ) => throw new AssertionException("Descriptor DELETE was not expected.");
        }

        public static RelationalWriteSeamHarness Create(
            ResourceInfo resourceInfo,
            Func<RelationalWriteExecutorInput, RelationalWriteExecutorResult> writeResultFactory
        )
        {
            var writeExecutor = new CapturingWriteExecutor(writeResultFactory);
            var repository = new RelationalDocumentStoreRepository(
                NullLogger<RelationalDocumentStoreRepository>.Instance,
                writeExecutor,
                A.Fake<IRelationalDeleteEtagPreconditionChecker>(),
                new ThrowingDescriptorWriteHandler(),
                A.Fake<IDescriptorReadHandler>(),
                A.Fake<IReferenceResolver>(),
                A.Fake<IDocumentHydrator>(),
                A.Fake<IRelationalReadTargetLookupService>(),
                A.Fake<IRelationalReadMaterializer>(),
                A.Fake<IReadableProfileProjector>(),
                new NoOpRelationalWriteExceptionClassifier(),
                A.Fake<IRelationalDeleteConstraintResolver>(),
                A.Fake<IRelationalWriteSessionFactory>(),
                new RelationalEdOrgAuthorizationSubjectSelector(
                    new RelationalEdOrgAuthorizationElementResolutionCache()
                ),
                A.Fake<ISingleRecordRelationshipAuthorizationExecutor>(),
                A.Fake<INamespaceAuthorizationExecutor>(),
                A.Fake<ICustomViewAuthorizationExecutor>(),
                A.Fake<IOwnershipAuthorizationExecutor>(),
                A.Fake<IRelationalCommandExecutor>(),
                A.Fake<IDocumentCacheReadAccelerationCoordinator>()
            );

            return new RelationalWriteSeamHarness(resourceInfo, repository, writeExecutor);
        }

        public async Task<RequestInfo> ExecuteUpsertAsync(
            JsonNode parsedBody,
            MappingSet? mappingSet,
            DocumentInfo documentInfo,
            string? originalBody = null,
            BackendProfileWriteContext? backendProfileWriteContext = null
        )
        {
            var requestInfo = CreateRequestInfo(
                RequestMethod.POST,
                parsedBody,
                mappingSet,
                documentInfo,
                No.DocumentUuid,
                originalBody,
                backendProfileWriteContext
            );
            await _upsertHandler.Execute(requestInfo, NullNext);
            return requestInfo;
        }

        public async Task<RequestInfo> ExecuteUpdateAsync(
            JsonNode parsedBody,
            MappingSet? mappingSet,
            DocumentInfo documentInfo,
            DocumentUuid documentUuid,
            string? originalBody = null,
            BackendProfileWriteContext? backendProfileWriteContext = null
        )
        {
            var requestInfo = CreateRequestInfo(
                RequestMethod.PUT,
                parsedBody,
                mappingSet,
                documentInfo,
                documentUuid,
                originalBody,
                backendProfileWriteContext
            );
            await _updateHandler.Execute(requestInfo, NullNext);
            return requestInfo;
        }

        private RequestInfo CreateRequestInfo(
            RequestMethod method,
            JsonNode parsedBody,
            MappingSet? mappingSet,
            DocumentInfo documentInfo,
            DocumentUuid documentUuid,
            string? originalBody,
            BackendProfileWriteContext? backendProfileWriteContext
        )
        {
            var frontendRequest = new FrontendRequest(
                BodyStream: TestHelper.JsonBodyStream(originalBody),
                Form: null,
                Headers: [],
                Path: method == RequestMethod.PUT
                    ? $"/ed-fi/students/{documentUuid.Value}"
                    : "/ed-fi/students",
                QueryString: string.Empty,
                TraceId: new TraceId("relational-write-seam"),
                RouteQualifiers: []
            );

            var requestInfo = new RequestInfo(frontendRequest, method, _serviceProvider)
            {
                ResourceInfo = _resourceInfo,
                DocumentInfo = documentInfo,
                ParsedBody = parsedBody,
                MappingSet = mappingSet,
                BackendProfileWriteContext = backendProfileWriteContext,
                PathComponents = new PathComponents(
                    ProjectEndpointName: new ProjectEndpointName("ed-fi"),
                    EndpointName: new EndpointName("students"),
                    Operation: new ResourcePathOperation.ById(documentUuid)
                ),
            };

            if (method == RequestMethod.POST)
            {
                SetUpsertActionPolicies(requestInfo, NoFurtherAuthorizationRequiredUpsertActionPolicies);
            }

            return requestInfo;
        }
    }

    private sealed class CapturingWriteExecutor(
        Func<RelationalWriteExecutorInput, RelationalWriteExecutorResult> resultFactory
    ) : IRelationalWriteExecutor
    {
        public List<RelationalWriteExecutorInput> Requests { get; } = [];

        public Task<RelationalWriteExecutorResult> ExecuteAsync(
            RelationalWriteExecutorInput input,
            CancellationToken cancellationToken = default
        )
        {
            Requests.Add(input);
            return Task.FromResult(resultFactory(input));
        }
    }

    private sealed class RepositoryServiceProvider(IDocumentStoreRepository repository) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return serviceType == typeof(IDocumentStoreRepository) ? repository : null;
        }
    }
}
