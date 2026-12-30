// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.Composite;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Unit.Composite;
using EdFi.DataManagementService.Backend.Tests.Unit.TestSupport;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FakeItEasy;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
[Parallelizable]
public class Given_The_Composite_Relational_Write_First_Phase
{
    private static readonly DocumentUuid CandidateDocumentUuid = new(
        Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb")
    );

    private static readonly DocumentUuid ExistingDocumentUuid = new(
        Guid.Parse("cccccccc-1111-2222-3333-dddddddddddd")
    );

    [Test]
    public async Task It_resolves_post_create_from_one_vacuous_composite_command()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post);
        var session = new ScriptedWriteSession(CreateCompositeReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        resolution.Outcome.LockedTarget.Should().BeNull();
        resolution.Outcome.CurrentState.Should().BeNull();
        session.Commands.Should().ContainSingle();
    }

    [TestCase(RelationalWriteOperationKind.Post)]
    [TestCase(RelationalWriteOperationKind.Put)]
    public async Task It_resolves_an_existing_target_and_hydrates_the_captured_content_version(
        RelationalWriteOperationKind operationKind
    )
    {
        var input = CreateInput(operationKind);
        var session = new ScriptedWriteSession(
            CreateCompositeReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value))
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.ExistingDocument>();
        resolution.Outcome.CurrentState!.DocumentMetadata.ContentVersion.Should().Be(44L);
        resolution.Outcome.LockedTarget!.DocumentId.Should().Be(345L);
        resolution.Outcome.LockedTarget.ObservedContentVersion.Should().Be(44L);
        resolution.Outcome.LockedTarget.IsHeldBy(session).Should().BeTrue();
        resolution.Outcome.LockedTarget.IsHeldBy(new ScriptedWriteSession()).Should().BeFalse();
        session.Commands.Should().ContainSingle();
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task It_hydrates_descriptor_uris_for_profiles_or_deferred_etag_checks(
        bool profiled,
        bool deferredPrecondition
    )
    {
        const string descriptorUri = "uri://ed-fi.org/GradeLevelDescriptor#Eleventh grade";
        var readPlan = Given_Relational_Write_Current_State_Loader.CreateReadPlanWithDescriptor();
        var descriptorPlan = readPlan.DescriptorProjectionPlansInOrder.Single() with
        {
            SelectBySingleDocumentSql = """
                SELECT d."DescriptorId", d."Namespace" || '#' || d."CodeValue" AS "Uri"
                FROM dms."Descriptor" d
                JOIN edfi."School" s ON s."EntryGradeLevelDescriptor_DescriptorId" = d."DescriptorId"
                WHERE s."DocumentId" = @DocumentId
                """,
        };
        readPlan = readPlan with { DescriptorProjectionPlansInOrder = [descriptorPlan] };
        var rootPlan = Given_Relational_Write_Current_State_Loader.CreateRootPlanWithDescriptor(
            new QualifiedResourceName("Ed-Fi", "GradeLevelDescriptor")
        );
        var writePlan = new ResourceWritePlan(readPlan.Model, [rootPlan]);
        var mappingSet = Given_Default_Relational_Write_Executor.CreateMappingSet(readPlan.Model, [rootPlan]);
        var body = JsonNode.Parse($$"""{"entryGradeLevelDescriptor":"{{descriptorUri}}"}""")!;
        var input = new RelationalWriteExecutorInput(
            mappingSet,
            RelationalWriteOperationKind.Put,
            new RelationalWriteTargetRequest.Put(ExistingDocumentUuid),
            writePlan,
            readPlan,
            body,
            allowIdentityUpdates: false,
            new TraceId("composite-descriptor-hydration"),
            new ReferenceResolverRequest(mappingSet, readPlan.Model.Resource, [], []),
            profileWriteContext: profiled
                ? Given_Default_Relational_Write_Executor.BuildVisiblePresentRootProfileWriteContext(
                    body,
                    writePlan
                )
                : null,
            writePrecondition: new WritePrecondition.IfMatch("\"44-schema.j._.l.i\""),
            proposedRelationshipAuthorization: deferredPrecondition
                ? new RelationshipAuthorizationResult.NoAuthorizationRequired([])
                : null
        );
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var rootRows = new DataTable();
        rootRows.Columns.Add("DocumentId", typeof(long));
        rootRows.Columns.Add("EntryGradeLevelDescriptor_DescriptorId", typeof(int));
        rootRows.Rows.Add(345L, 601);
        List<DataTable> resultSets =
        [
            CreateCaptureTable(target),
            CreateDocumentMetadataTable(target, 44L),
            rootRows,
        ];
        if (profiled || deferredPrecondition)
        {
            var descriptors = new DataTable();
            descriptors.Columns.Add("DescriptorId", typeof(int));
            descriptors.Columns.Add("Uri", typeof(string));
            descriptors.Rows.Add(601, descriptorUri);
            resultSets.Add(descriptors);
        }
        var session = new ScriptedWriteSession(CreateReader(resultSets.ToArray()));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        var currentState = resolution.Outcome!.CurrentState!;
        currentState.DocumentMetadata.ContentVersion.Should().Be(44L);
        currentState
            .TableRowsInDependencyOrder.Should()
            .ContainSingle()
            .Which.Rows.Should()
            .ContainSingle()
            .Which.Should()
            .Equal(345L, 601);
        var commandText = session.Commands.Should().ContainSingle().Which.CommandText;
        commandText.Should().NotContainEquivalentOf("CREATE TEMP TABLE");
        if (profiled || deferredPrecondition)
        {
            currentState
                .DescriptorRowsInPlanOrder.Should()
                .ContainSingle()
                .Which.Rows.Should()
                .ContainSingle()
                .Which.Should()
                .Be(new DescriptorUriRow(601, descriptorUri));
            commandText.Should().Contain("d.\"Namespace\" || '#' || d.\"CodeValue\"");
        }
        else
        {
            currentState.DescriptorRowsInPlanOrder.Should().ContainSingle().Which.Rows.Should().BeEmpty();
            commandText.Should().NotContain("FROM dms.\"Descriptor\"");
        }
    }

    [Test]
    public async Task It_returns_missing_put_without_decoding_absent_hydration_as_current_state()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put);
        var session = new ScriptedWriteSession(CreateCompositeReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .Be(new RelationalWriteExecutorResult.Update(new UpdateResult.UpdateFailureNotExists()));
        resolution.Outcome.Should().BeNull();
        session.Commands.Should().ContainSingle();
    }

    [Test]
    public async Task It_returns_missing_put_before_a_deferred_relationship_denial_in_the_segmented_path()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put) with
        {
            StoredRelationshipAuthorization = new RelationshipAuthorizationResult.NoClaims([], []),
        };
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .Be(new RelationalWriteExecutorResult.Update(new UpdateResult.UpdateFailureNotExists()));
        resolution.Outcome.Should().BeNull();
        session.Commands.Should().ContainSingle();
    }

    [Test]
    public async Task It_selects_the_post_create_immediate_result_before_reference_or_hydration_execution()
    {
        var expected = RelationalWriteExecutorResults.BuildUnknownFailureResult(
            RelationalWriteOperationKind.Post,
            "create plan denied"
        );
        var input = CreateInput(RelationalWriteOperationKind.Post) with
        {
            PostRelationshipAuthorizationPlans = CreatePostPlans(expected),
        };
        var lookupCommandBuilder = new ThrowingNaturalKeyLookupCommandBuilder();
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut(lookupCommandBuilder).ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeSameAs(expected);
        resolution.Outcome.Should().BeNull();
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContain("current-state-hydration");
    }

    [Test]
    public async Task It_selects_the_existing_post_authorization_plan_after_capture()
    {
        var createImmediate = RelationalWriteExecutorResults.BuildUnknownFailureResult(
            RelationalWriteOperationKind.Post,
            "create branch only"
        );
        var input = CreateInput(RelationalWriteOperationKind.Post) with
        {
            PostRelationshipAuthorizationPlans = CreatePostPlans(createImmediate),
        };
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var session = new ScriptedWriteSession(
            CreateCaptureReader(target),
            CreateReader(CreateDocumentMetadataTable(target, 44L), CreateRootTable(target))
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.ExistingDocument>();
        resolution.Outcome.ExecutionRequest.PostRelationshipAuthorizationPlans.Should().BeNull();
        resolution
            .Outcome.ExecutionRequest.StoredRelationshipAuthorization.Should()
            .BeOfType<RelationshipAuthorizationResult.NoAuthorizationRequired>();
        session.Commands.Should().HaveCount(2);
    }

    [Test]
    public async Task It_returns_the_update_branch_result_right_after_capturing_an_existing_target()
    {
        var updateImmediate = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureTargetActionNotPermitted(UpsertTargetAction.Update)
        );
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(EmptyBranchInputs()),
            new PostBranchAuthorization.Immediate(updateImmediate)
        );
        var lookupCommandBuilder = new ThrowingNaturalKeyLookupCommandBuilder();
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value))
        );

        var resolution = await CreateSut(lookupCommandBuilder).ResolveAsync(input, session);

        resolution.Outcome.Should().BeNull();
        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .Be(new UpsertResult.UpsertFailureTargetActionNotPermitted(UpsertTargetAction.Update));
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContain("current-state-hydration");
    }

    [Test]
    public async Task It_returns_the_create_branch_result_right_after_capturing_no_target()
    {
        var createImmediate = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureTargetActionNotPermitted(UpsertTargetAction.Create)
        );
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Immediate(createImmediate),
            new PostBranchAuthorization.Authorized(EmptyBranchInputs())
        );
        var lookupCommandBuilder = new ThrowingNaturalKeyLookupCommandBuilder();
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut(lookupCommandBuilder).ResolveAsync(input, session);

        resolution.Outcome.Should().BeNull();
        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .Be(new UpsertResult.UpsertFailureTargetActionNotPermitted(UpsertTargetAction.Create));
        session.Commands.Should().ContainSingle();
    }

    [Test]
    public async Task It_applies_the_create_branch_authorization_when_no_target_is_captured()
    {
        var createNamespace = CreateStoredNamespaceAuthorization();
        var updateNamespace = CreateStoredNamespaceAuthorization();
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    ProposedNamespaceAuthorization = createNamespace,
                }
            ),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    ProposedNamespaceAuthorization = updateNamespace,
                }
            )
        );
        var session = new ScriptedWriteSession(CreateCompositeReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.ProposedNamespaceAuthorization.Should()
            .BeSameAs(createNamespace);
    }

    [Test]
    public async Task It_applies_the_update_branch_authorization_when_an_existing_target_is_captured()
    {
        var createNamespace = CreateStoredNamespaceAuthorization();
        var updateNamespace = CreateStoredNamespaceAuthorization();
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    ProposedNamespaceAuthorization = createNamespace,
                }
            ),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    ProposedNamespaceAuthorization = updateNamespace,
                }
            )
        );
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var session = new ScriptedWriteSession(CreateCompositeReader(target));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.ProposedNamespaceAuthorization.Should()
            .BeSameAs(updateNamespace);
    }

    [Test]
    public async Task It_runs_the_update_branch_stored_check_against_a_captured_existing_target()
    {
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Immediate(
                new RelationalWriteExecutorResult.Upsert(
                    new UpsertResult.UpsertFailureTargetActionNotPermitted(UpsertTargetAction.Create)
                )
            ),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
                }
            ),
            includeReadPlan: false
        );
        var payload = NamespaceAuthorizationAuth1FailurePayloadCodec.Encode(
            new NamespaceAuthorizationAuth1FailurePayload(
                0,
                NamespaceAuthorizationAuth1FailureKind.NamespaceMismatch
            )
        );
        var extractor = new TestProviderFailureExtractor(
            NamespaceAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
            payload
        );
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            new FakeDbException("namespace denial")
        );

        var resolution = await CreateSut(providerFailureExtractor: extractor).ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureNamespaceNotAuthorized>();
        session.Commands.Should().HaveCount(2);
        session.Commands[0].CommandText.Should().NotContain("AUTH1");
        session.Commands[1].CommandText.Should().Contain("AUTH1");
    }

    [Test]
    public async Task It_co_batches_the_capture_when_both_branches_are_authorized()
    {
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(EmptyBranchInputs()),
            new PostBranchAuthorization.Authorized(EmptyBranchInputs())
        );
        var session = new ScriptedWriteSession(
            CreateCompositeReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value))
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        session.Commands.Should().ContainSingle();
    }

    [Test]
    public async Task It_captures_a_new_post_target_without_validating_an_update_only_custom_view()
    {
        // Co-batched, the update branch's view would be validated and sent before the capture decides the
        // target, applying that branch's configuration to a create.
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(EmptyBranchInputs()),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
                }
            ),
            includeReadPlan: false
        );
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("invalid custom authorization view DocumentId contract")
        );

        var resolution = await CreateSut(customViewValidationCommandExecutor: validationExecutor)
            .ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        resolution.Outcome.ExecutionRequest.CustomViewAuthorization.Should().BeNull();
        validationExecutor.ExecutedCommands.Should().BeEmpty();
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContain("SchoolWithATag");
    }

    [Test]
    public async Task It_validates_an_update_only_custom_view_after_capturing_an_existing_post_target()
    {
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(EmptyBranchInputs()),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
                }
            ),
            includeReadPlan: false
        );
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value))
        );
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("invalid custom authorization view DocumentId contract")
        );

        var act = async () =>
            await CreateSut(customViewValidationCommandExecutor: validationExecutor)
                .ResolveAsync(input, session);

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithATag");
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContain("SchoolWithATag");
    }

    [Test]
    public async Task It_runs_an_update_only_custom_view_as_its_own_segment_after_capturing_an_existing_post_target()
    {
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(EmptyBranchInputs()),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
                }
            ),
            includeReadPlan: false
        );
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            CreateReader(CreateAuthorizationTable())
        );
        var validationExecutor = new StubValidationCommandExecutor();

        await CreateSut(customViewValidationCommandExecutor: validationExecutor).ResolveAsync(input, session);

        validationExecutor.ExecutedCommands.Should().ContainSingle();
        session.Commands.Should().HaveCount(2);
        session.Commands[0].CommandText.Should().NotContain("SchoolWithATag");
        session.Commands[1].CommandText.Should().Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_keeps_co_batching_a_custom_view_shared_by_both_post_actions()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        var session = new ScriptedWriteSession(
            CreateReader(
                CreateCaptureTable(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
                CreateAuthorizationTable()
            )
        );
        var validationExecutor = new StubValidationCommandExecutor();

        await CreateSut(customViewValidationCommandExecutor: validationExecutor).ResolveAsync(input, session);

        validationExecutor.ExecutedCommands.Should().ContainSingle();
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_attributes_a_co_batched_stored_security_configuration_failure_on_a_post_to_update()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        var session = new ScriptedWriteSession(new FakeDbException("custom view denial"));

        // Index 4 addresses no planned check, so the stored check's payload is a configuration defect.
        var resolution = await CreateSut(providerFailureExtractor: CustomViewFailureExtractor(4))
            .ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureSecurityConfiguration>();
        TargetActionOf(resolution.ImmediateResult).Should().Be(UpsertTargetAction.Update);
    }

    [Test]
    public async Task It_attributes_a_post_branch_security_configuration_result_to_the_selected_action()
    {
        var securityConfiguration = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureSecurityConfiguration(["misconfigured"])
        );
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Immediate(securityConfiguration),
            new PostBranchAuthorization.Immediate(securityConfiguration)
        );
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        TargetActionOf(resolution.ImmediateResult).Should().Be(UpsertTargetAction.Create);
    }

    [Test]
    public async Task It_leaves_a_post_denial_unattributed()
    {
        var denial = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureTargetActionNotPermitted(UpsertTargetAction.Create)
        );
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Immediate(denial),
            new PostBranchAuthorization.Authorized(EmptyBranchInputs())
        );
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeSameAs(denial);
    }

    [Test]
    public void It_defers_the_unresolved_precondition_when_only_the_create_branch_authorizes_proposed_values()
    {
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    ProposedNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
                }
            ),
            new PostBranchAuthorization.Authorized(EmptyBranchInputs())
        ) with
        {
            WritePrecondition = new WritePrecondition.IfMatch("\"etag\""),
        };

        RelationalWriteExecutionStateResolver
            .GetEtagPreconditionEvaluation(input)
            .Should()
            .Be(EtagPreconditionEvaluation.DeferredUntilAfterProposedAuthorization);
    }

    [Test]
    public void It_evaluates_the_unresolved_precondition_before_authorization_when_neither_branch_authorizes()
    {
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(EmptyBranchInputs()),
            new PostBranchAuthorization.Authorized(EmptyBranchInputs())
        ) with
        {
            WritePrecondition = new WritePrecondition.IfMatch("\"etag\""),
        };

        RelationalWriteExecutionStateResolver
            .GetEtagPreconditionEvaluation(input)
            .Should()
            .Be(EtagPreconditionEvaluation.BeforeProposedAuthorization);
    }

    /// <summary>
    /// The unresolved decision shapes only the hydration of an existing target, which never owes the create
    /// ownership verdict, so the verdict — shared or carried by the create branch alone — leaves it, and with
    /// it the first-phase command, unchanged. The resolved create request is what defers the If-Match 412.
    /// </summary>
    [Test]
    public void It_does_not_defer_the_unresolved_precondition_for_a_pending_create_ownership_verdict()
    {
        var denial = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureOwnershipNotAuthorized(
                new OwnershipAuthorizationFailure(
                    OwnershipAuthorizationFailureKind.OwnershipTokenMismatch,
                    0,
                    "OwnershipBased"
                )
            )
        );
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    DeferredCreateOwnershipFailureResult = denial,
                }
            ),
            new PostBranchAuthorization.Authorized(EmptyBranchInputs())
        ) with
        {
            WritePrecondition = new WritePrecondition.IfMatch("\"etag\""),
            DeferredCreateOwnershipFailureResult = denial,
        };

        RelationalWriteExecutionStateResolver
            .GetEtagPreconditionEvaluation(input)
            .Should()
            .Be(EtagPreconditionEvaluation.BeforeProposedAuthorization);
    }

    private static RelationalWriteExecutorInput CreatePostInputWithBranches(
        PostBranchAuthorization createNew,
        PostBranchAuthorization existingDocument,
        bool includeReadPlan = true
    )
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan) with
        {
            PostTargetAuthorizationBundles = new PostTargetAuthorizationBundles(createNew, existingDocument),
        };

        // As the repository preflight hands it over: the input's own members are the existing-document
        // branch's, which is what any check emitted before the target is known must use.
        return existingDocument is PostBranchAuthorization.Authorized authorized
            ? input.WithPostBranchInputs(authorized.Inputs)
            : input;
    }

    private static PostBranchAuthorizationInputs EmptyBranchInputs() =>
        new(null, null, null, null, null, null, null, null, null);

    [Test]
    public async Task It_keeps_stored_authorization_and_hydration_vacuous_after_an_absent_capture()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
        };
        var session = new ScriptedWriteSession(
            CreateReader(CreateCaptureTable(target: null), CreateAuthorizationTable())
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        resolution.Outcome.CurrentState.Should().BeNull();
        session.Commands.Should().ContainSingle();
    }

    /// <summary>
    /// On SQL Server a command whose capture found no target skips the checks and the hydration of an update,
    /// so a create reads no result set but the capture's.
    /// </summary>
    [Test]
    public async Task It_skips_stored_authorization_and_hydration_on_sql_server_after_an_absent_capture()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, dialect: SqlDialect.Mssql) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(SqlDialect.Mssql),
            StoredOwnershipAuthorization = CreateStoredOwnershipAuthorization(dialect: SqlDialect.Mssql),
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        input = input with
        {
            StoredRelationshipAuthorization =
                Given_Default_Relational_Write_Executor.CreateStoredSchoolIdRelationshipAuthorization(
                    input,
                    [255901L]
                ),
        };
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null))
        {
            Dialect = SqlDialect.Mssql,
        };

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        resolution.Outcome.LockedTarget.Should().BeNull();
        resolution.Outcome.CurrentState.Should().BeNull();

        var guardedParts = session
            .Commands.Should()
            .ContainSingle()
            .Subject.CommandText.Split("IF @dms_composite_target_documentid IS NOT NULL\nBEGIN\n");

        // The capture, then the custom view, namespace, ownership and relationship checks and the hydration.
        guardedParts.Should().HaveCount(6);
        guardedParts[0].Should().Contain("WITH (UPDLOCK, ROWLOCK)");
        guardedParts[1].Should().Contain("SchoolWithATag");
        guardedParts[2].Should().Contain("namespacePrefixes");
        guardedParts[3].Should().Contain("CreatedByOwnershipTokenId");
        guardedParts[4].Should().Contain("AUTH1").And.NotContain("CreatedByOwnershipTokenId");
        guardedParts[5].Should().Contain("[ContentLastModifiedAt]");
        guardedParts[1..].Should().OnlyContain(part => part.Contains("\nEND;"));
    }

    [Test]
    public async Task It_declares_the_stored_namespace_prefix_patterns_as_nvarchar_max_on_sql_server()
    {
        var input = CreateInput(
            RelationalWriteOperationKind.Post,
            includeReadPlan: false,
            dialect: SqlDialect.Mssql
        ) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(SqlDialect.Mssql),
        };
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null))
        {
            Dialect = SqlDialect.Mssql,
        };

        var resolution = await CreateSut().ResolveAsync(input, session);

        // The first phase builds the stored check as a write, so its prefix patterns keep one declaration
        // whatever the caller's claims, and the co-batched capture keeps one plan.
        resolution.ImmediateResult.Should().BeNull();
        MssqlParameterDeclarationTestSupport
            .Declarations(session.Commands.Should().ContainSingle().Subject)
            .Where(declaration =>
                declaration.Key.Contains("namespacePrefixes", StringComparison.OrdinalIgnoreCase)
            )
            .Select(declaration => declaration.Value)
            .Should()
            .NotBeEmpty()
            .And.AllBeEquivalentTo((SqlDbType.NVarChar, -1, (byte)0, (byte)0));
    }

    [Test]
    public async Task It_declares_the_standalone_stored_namespace_prefix_patterns_as_nvarchar_max_on_sql_server()
    {
        // A deferred no-claims relationship denial sends the request to ordered segments, so the stored
        // namespace check runs as a command of its own rather than co-batched with the capture.
        var input = CreateInput(
            RelationalWriteOperationKind.Put,
            includeReadPlan: false,
            dialect: SqlDialect.Mssql
        ) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(SqlDialect.Mssql),
        };
        input = input with
        {
            StoredRelationshipAuthorization =
                Given_Default_Relational_Write_Executor.CreateStoredSchoolIdNoClaimsAuthorization(input),
        };
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            CreateReader(CreateAuthorizationTable())
        )
        {
            Dialect = SqlDialect.Mssql,
        };

        await CreateSut().ResolveAsync(input, session);

        // The standalone check is built as a write too, so its prefix patterns keep one declaration whatever
        // the caller's claims.
        session.Commands.Should().HaveCount(2);
        MssqlParameterDeclarationTestSupport
            .Declarations(session.Commands[1])
            .Where(declaration =>
                declaration.Key.Contains("namespacePrefixes", StringComparison.OrdinalIgnoreCase)
            )
            .Select(declaration => declaration.Value)
            .Should()
            .NotBeEmpty()
            .And.AllBeEquivalentTo((SqlDbType.NVarChar, -1, (byte)0, (byte)0));
    }

    [Test]
    public async Task It_rejects_missing_hydration_metadata_for_a_captured_target()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put);
        var session = new ScriptedWriteSession(
            CreateCompositeReader(
                new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value),
                includeMetadata: false
            )
        );

        Func<Task> act = async () => await CreateSut().ResolveAsync(input, session);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no metadata*345*");
    }

    [Test]
    public async Task It_rejects_hydration_content_version_misalignment()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put);
        var session = new ScriptedWriteSession(
            CreateCompositeReader(
                new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value),
                hydratedContentVersion: 45L
            )
        );

        Func<Task> act = async () => await CreateSut().ResolveAsync(input, session);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*45*44*misaligned*");
    }

    [Test]
    public async Task It_preserves_provider_failures()
    {
        var expected = new FakeDbException("provider failed");
        var input = CreateInput(RelationalWriteOperationKind.Post);
        var session = new ScriptedWriteSession(expected);

        Func<Task> act = async () => await CreateSut().ResolveAsync(input, session);

        (await act.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(expected);
    }

    [Test]
    public async Task It_propagates_cancellation()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post);
        var session = new ScriptedWriteSession(CreateCompositeReader(target: null));
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();

        Func<Task> act = async () => await CreateSut().ResolveAsync(input, session, cancellationSource.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task It_maps_namespace_auth1_denial_before_deferred_relationship_denial()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            StoredRelationshipAuthorization = new RelationshipAuthorizationResult.NoClaims([], []),
        };
        var payload = NamespaceAuthorizationAuth1FailurePayloadCodec.Encode(
            new NamespaceAuthorizationAuth1FailurePayload(
                0,
                NamespaceAuthorizationAuth1FailureKind.NamespaceMismatch
            )
        );
        var extractor = new TestProviderFailureExtractor(
            NamespaceAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
            payload
        );
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            new FakeDbException("namespace denial")
        );

        var resolution = await CreateSut(providerFailureExtractor: extractor).ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureNamespaceNotAuthorized>();
        session.Commands.Should().HaveCount(2);
        session.Commands[1].CommandText.Should().Contain("AUTH1");
    }

    [Test]
    public async Task It_maps_an_invalid_namespace_auth1_payload_to_security_configuration_failure()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
        };
        var extractor = new TestProviderFailureExtractor(
            NamespaceAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
            "ns1|9|m"
        );
        var session = new ScriptedWriteSession(new FakeDbException("invalid AUTH1 payload"));

        var resolution = await CreateSut(providerFailureExtractor: extractor).ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
        resolution.Outcome.Should().BeNull();
    }

    [Test]
    public async Task It_binds_the_decoded_target_to_a_structured_relationship_fallback()
    {
        long[] claimIds = [.. Enumerable.Range(1, 2000).Select(static value => (long)value)];
        var configurator = A.Fake<IRelationalParameterConfigurator>();
        var input = CreateInput(
            RelationalWriteOperationKind.Put,
            includeReadPlan: true,
            dialect: SqlDialect.Mssql
        );
        input = input with
        {
            StoredRelationshipAuthorization =
                Given_Default_Relational_Write_Executor.CreateStoredSchoolIdRelationshipAuthorization(
                    input,
                    claimIds
                ),
        };
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var session = new ScriptedWriteSession(
            CreateCaptureReader(target),
            CreateReader(CreateStoredRelationshipAuthorizationTable(target)),
            CreateReader(CreateDocumentMetadataTable(target, 44L), CreateRootTable(target))
        );

        var resolution = await CreateSut(parameterConfigurator: configurator).ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution.Outcome!.LockedTarget!.IsHeldBy(session).Should().BeTrue();
        session.Commands.Should().HaveCount(3);
        session
            .Commands[1]
            .Parameters.Single(parameter =>
                parameter.Name.Equals("@DocumentId", StringComparison.OrdinalIgnoreCase)
            )
            .Value.Should()
            .Be(target.DocumentId);
        session.Commands[1].CommandText.Should().NotContain("@dms_composite_target_documentid");
        var structuredParameter = session
            .Commands[1]
            .Parameters.Single(parameter => parameter.Value is DataTable);
        var table = (DataTable)structuredParameter.Value!;
        table
            .Columns.Cast<DataColumn>()
            .Select(column => (column.ColumnName, column.DataType))
            .Should()
            .Equal(("Id", typeof(long)));
        table.Rows.Cast<DataRow>().Select(row => (long)row[0]).Should().Equal(claimIds);
        var providerParameter = new ScriptedDbParameter();
        structuredParameter.ConfigureParameter.Should().NotBeNull();
        structuredParameter.ConfigureParameter!(providerParameter);
        A.CallTo(() =>
                configurator.ConfigureParameter(
                    providerParameter,
                    A<QuerySqlParameter>.That.Matches(parameter =>
                        parameter.Binding.Kind == QuerySqlParameterBindingKind.MssqlStructured
                        && parameter.Binding.StructuredTypeName == "dms.BigIntTable"
                        && parameter.Binding.StructuredColumnName == "Id"
                    )
                )
            )
            .MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task It_retains_an_authorized_stored_relationship_result_in_the_composite_path()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put);
        input = input with
        {
            StoredRelationshipAuthorization =
                Given_Default_Relational_Write_Executor.CreateStoredSchoolIdRelationshipAuthorization(
                    input,
                    [255901L]
                ),
        };
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var session = new ScriptedWriteSession(
            CreateReader(
                CreateCaptureTable(target),
                CreateStoredRelationshipAuthorizationTable(target),
                CreateDocumentMetadataTable(target, 44L),
                CreateRootTable(target)
            )
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution.Outcome!.CurrentState!.DocumentMetadata.ContentVersion.Should().Be(44L);
        resolution.Outcome.LockedTarget!.IsHeldBy(session).Should().BeTrue();
        session.Commands.Should().ContainSingle().Which.CommandText.Should().Contain("AUTH1");
    }

    [Test]
    public void It_accepts_an_exact_guarded_no_op_lock_proof_from_the_current_session()
    {
        var session = new ScriptedWriteSession();
        var proof = CreateLockProof(session, documentId: 345L, contentVersion: 44L);
        var target = new RelationalWriteTargetContext.ExistingDocument(345L, ExistingDocumentUuid, 44L);

        Action act = () =>
            DefaultRelationalWriteExecutor.ValidateGuardedNoOpLockProof(proof, target, session);

        act.Should().NotThrow();
    }

    [Test]
    public void It_rejects_a_guarded_no_op_lock_proof_from_another_session()
    {
        var originatingSession = new ScriptedWriteSession();
        var currentSession = new ScriptedWriteSession();
        var proof = CreateLockProof(originatingSession, documentId: 345L, contentVersion: 44L);
        var target = new RelationalWriteTargetContext.ExistingDocument(345L, ExistingDocumentUuid, 44L);

        Action act = () =>
            DefaultRelationalWriteExecutor.ValidateGuardedNoOpLockProof(proof, target, currentSession);

        act.Should().Throw<InvalidOperationException>().WithMessage("*current write session*");
    }

    [Test]
    public void It_rejects_a_missing_guarded_no_op_lock_proof()
    {
        var session = new ScriptedWriteSession();
        var target = new RelationalWriteTargetContext.ExistingDocument(345L, ExistingDocumentUuid, 44L);

        Action act = () => DefaultRelationalWriteExecutor.ValidateGuardedNoOpLockProof(null, target, session);

        act.Should().Throw<InvalidOperationException>().WithMessage("*matching capture lock proof*");
    }

    [TestCase(346L, 44L)]
    [TestCase(345L, 45L)]
    public void It_rejects_a_guarded_no_op_lock_proof_that_disagrees_with_the_target(
        long documentId,
        long contentVersion
    )
    {
        var session = new ScriptedWriteSession();
        var proof = CreateLockProof(session, documentId, contentVersion);
        var target = new RelationalWriteTargetContext.ExistingDocument(345L, ExistingDocumentUuid, 44L);

        Action act = () =>
            DefaultRelationalWriteExecutor.ValidateGuardedNoOpLockProof(proof, target, session);

        act.Should().Throw<InvalidOperationException>().WithMessage("*matching capture lock proof*");
    }

    [TestCase(3, 1)]
    [TestCase(2, 3)]
    public async Task It_preflights_exact_fit_and_one_over_budget_before_selecting_a_segment(
        int parameterBudget,
        int expectedCommandCount
    )
    {
        var input = CreateInput(RelationalWriteOperationKind.Post) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
        };
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var scripts =
            parameterBudget == 3
                ? new object[]
                {
                    CreateReader(
                        CreateCaptureTable(target),
                        CreateAuthorizationTable(),
                        CreateDocumentMetadataTable(target, 44L),
                        CreateRootTable(target)
                    ),
                }
                :
                [
                    CreateCaptureReader(target),
                    CreateReader(CreateAuthorizationTable()),
                    CreateReader(CreateDocumentMetadataTable(target, 44L), CreateRootTable(target)),
                ];
        var session = new ScriptedWriteSession(scripts);
        var sut = CreateSut(
            commandBudget: new RelationalCommandBudget(parameterBudget, MaxRowsPerStatement: 1000)
        );

        var resolution = await sut.ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        session.Commands.Should().HaveCount(expectedCommandCount);
        session
            .Commands[0]
            .CommandText.Contains("Namespace", StringComparison.OrdinalIgnoreCase)
            .Should()
            .Be(parameterBudget == 3);

        if (parameterBudget == 2)
        {
            session
                .Commands[1]
                .Parameters.Single(parameter =>
                    parameter.Name.Equals("@documentId", StringComparison.OrdinalIgnoreCase)
                )
                .Value.Should()
                .Be(target.DocumentId);
        }
    }

    [TestCase(5, true)]
    [TestCase(4, false)]
    public async Task It_preflights_the_combined_capture_authorization_and_reference_budget(
        int parameterBudget,
        bool expectCompositeReferenceLookup
    )
    {
        var input = CreateInput(
            RelationalWriteOperationKind.Post,
            includeReadPlan: true,
            descriptorReferences: [CreateSchoolTypeDescriptorReference()]
        ) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
        };
        var lookupCommandBuilder = new MarkerNaturalKeyLookupCommandBuilder();
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        object[] scripts = expectCompositeReferenceLookup
            ?
            [
                CreateReader(
                    CreateCaptureTable(target),
                    CreateAuthorizationTable(),
                    CreateNaturalKeyLookupTable(),
                    CreateDocumentMetadataTable(target, 44L),
                    CreateRootTable(target)
                ),
            ]
            :
            [
                CreateCaptureReader(target),
                CreateReader(CreateAuthorizationTable()),
                CreateReader(CreateNaturalKeyLookupTable()),
                CreateReader(CreateDocumentMetadataTable(target, 44L), CreateRootTable(target)),
            ];
        var session = new ScriptedWriteSession(scripts);
        var sut = CreateSut(
            lookupCommandBuilder,
            commandBudget: new RelationalCommandBudget(parameterBudget, MaxRowsPerStatement: 1000)
        );

        var resolution = await sut.ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        session.Commands.Should().HaveCount(expectCompositeReferenceLookup ? 1 : 4);
        session
            .Commands[0]
            .CommandText.Contains(
                MarkerNaturalKeyLookupCommandBuilder.EmbeddableMarker,
                StringComparison.Ordinal
            )
            .Should()
            .Be(expectCompositeReferenceLookup);
        lookupCommandBuilder.EmbeddableBuildCount.Should().Be(1);
        lookupCommandBuilder.StandaloneBuildCount.Should().Be(expectCompositeReferenceLookup ? 0 : 1);

        if (!expectCompositeReferenceLookup)
        {
            session
                .Commands[1]
                .Parameters.Single(parameter =>
                    parameter.Name.Equals("@documentId", StringComparison.OrdinalIgnoreCase)
                )
                .Value.Should()
                .Be(target.DocumentId);

            // The standalone lookup runs once, on the session, ahead of hydration.
            session
                .Commands.Select(command => command.CommandText)
                .Where(text =>
                    text.Contains(
                        MarkerNaturalKeyLookupCommandBuilder.StandaloneMarker,
                        StringComparison.Ordinal
                    )
                )
                .Should()
                .ContainSingle();
            session
                .Commands[2]
                .CommandText.Should()
                .Contain(MarkerNaturalKeyLookupCommandBuilder.StandaloneMarker);
        }

        resolution
            .Outcome!.ResolvedReferences.InvalidDescriptorReferences.Select(failure => failure.Reason)
            .Should()
            .Equal(DescriptorReferenceFailureReason.Missing);
    }

    [TestCase(SqlDialect.Pgsql, 3, true)]
    [TestCase(SqlDialect.Pgsql, 2, false)]
    [TestCase(SqlDialect.Mssql, 3, true)]
    [TestCase(SqlDialect.Mssql, 2, false)]
    public async Task It_runs_stored_relationship_authorization_when_capture_consumes_the_remaining_budget(
        SqlDialect dialect,
        int parameterBudget,
        bool expectComposite
    )
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: true, dialect: dialect);
        input = input with
        {
            StoredRelationshipAuthorization =
                Given_Default_Relational_Write_Executor.CreateStoredSchoolIdRelationshipAuthorization(
                    input,
                    [255901L]
                ),
        };
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        object[] scripts = expectComposite
            ?
            [
                CreateReader(
                    CreateCaptureTable(target),
                    CreateStoredRelationshipAuthorizationTable(target),
                    CreateDocumentMetadataTable(target, 44L),
                    CreateRootTable(target)
                ),
            ]
            :
            [
                CreateCaptureReader(target),
                CreateReader(CreateStoredRelationshipAuthorizationTable(target)),
                CreateReader(CreateDocumentMetadataTable(target, 44L), CreateRootTable(target)),
            ];
        var session = new ScriptedWriteSession(scripts);

        var resolution = await CreateSut(
                commandBudget: new RelationalCommandBudget(parameterBudget, MaxRowsPerStatement: 1000)
            )
            .ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution.Outcome!.CurrentState!.DocumentMetadata.ContentVersion.Should().Be(44L);
        resolution.Outcome.LockedTarget!.IsHeldBy(session).Should().BeTrue();
        session.Commands.Should().HaveCount(expectComposite ? 1 : 3);
        session.Commands.Should().OnlyContain(command => command.Parameters.Count <= parameterBudget);
        session.Commands[expectComposite ? 0 : 1].CommandText.Should().Contain("AUTH1");
        if (!expectComposite)
        {
            // Authorization runs against the captured document on the same session before hydration.
            session
                .Commands[1]
                .Parameters.Single(parameter =>
                    parameter.Name.Equals("@DocumentId", StringComparison.OrdinalIgnoreCase)
                )
                .Value.Should()
                .Be(target.DocumentId);
            session.Commands[1].CommandText.Should().NotContain("@dms_composite_target_documentid");
        }
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_resolves_unequal_descriptor_and_document_ids_from_one_composite_command(
        SqlDialect dialect
    )
    {
        var reference = CreateSchoolTypeDescriptorReference();
        var input = CreateInput(
            RelationalWriteOperationKind.Post,
            dialect: dialect,
            descriptorReferences: [reference]
        );
        var lookupTable = CreateNaturalKeyLookupTable();
        lookupTable.Rows.Add(1, 1, 3_000_000_003L, 17, (short)13);
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var session = new ScriptedWriteSession(
            CreateReader(
                CreateCaptureTable(target),
                lookupTable,
                CreateDocumentMetadataTable(target, 44L),
                CreateRootTable(target)
            )
        );

        var resolution = await CreateSut(CreateNaturalKeyLookupCommandBuilder(dialect))
            .ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        var resolvedDescriptor = resolution.Outcome!.ResolvedReferences.SuccessfulDescriptorReferencesByPath[
            reference.Path
        ];
        resolvedDescriptor.DescriptorId.Should().Be(17);
        resolvedDescriptor.DocumentId.Should().Be(3_000_000_003L);
        resolvedDescriptor.ResourceKeyId.Should().Be(13);
        session.Commands.Should().ContainSingle();
        session
            .Commands[0]
            .CommandText.Should()
            .Contain(dialect is SqlDialect.Pgsql ? "unnest(@" : "FROM (VALUES (1, @g1_k1_");
    }

    [TestCase(SqlDialect.Pgsql, false)]
    [TestCase(SqlDialect.Mssql, false)]
    [TestCase(SqlDialect.Pgsql, true)]
    [TestCase(SqlDialect.Mssql, true)]
    public async Task It_classifies_an_unmatchable_descriptor_as_missing_without_sending_a_lookup(
        SqlDialect dialect,
        bool segmented
    )
    {
        // No stored URI is this long, so the value is never bound and the attempt sends no lookup statement.
        var reference = CreateSchoolTypeDescriptorReference(
            "uri://ed-fi.org/SchoolTypeDescriptor#" + new string('x', 4100)
        );
        var input = CreateInput(
            RelationalWriteOperationKind.Post,
            dialect: dialect,
            descriptorReferences: [reference]
        );
        if (segmented)
        {
            input = input with
            {
                StoredRelationshipAuthorization = new RelationshipAuthorizationResult.NoClaims([], []),
            };
        }
        // SQL Server skips the hydration when there is no target.
        var session = new ScriptedWriteSession(
            segmented || dialect is SqlDialect.Mssql
                ? CreateCaptureReader(target: null)
                : CreateCompositeReader(target: null)
        );

        var resolution = await CreateSut(new ThrowingNaturalKeyLookupCommandBuilder())
            .ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ResolvedReferences.InvalidDescriptorReferences.Should()
            .Equal(DescriptorReferenceFailure.From(reference, DescriptorReferenceFailureReason.Missing));
        session.Commands.Should().ContainSingle();
    }

    /// <summary>
    /// A SQL Server POST of a Program, whose natural key holds an abstract reference and a descriptor,
    /// captures through the forced-order statement on the single composite path and decodes its one result set.
    /// </summary>
    [Test]
    public async Task It_captures_a_sql_server_reference_key_post_with_the_forced_order_statement_in_one_composite_command()
    {
        var input = CreateProgramPostInput();
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        resolution.Outcome.LockedTarget.Should().BeNull();
        ShouldCarryTheForcedOrderProgramCapture(
            session.Commands.Should().ContainSingle().Subject.CommandText
        );
    }

    /// <summary>
    /// A deferred stored-ownership failure sends the same POST down the ordered-segments path. For an existing
    /// target, its capture-only first command carries the forced-order statement, the target it decodes selects
    /// Update, and the deferred failure is returned in the ownership slot with no other command sent. Only that
    /// slot returns the deferred failure, so the result shows which path ran.
    /// </summary>
    [Test]
    public async Task It_captures_a_sql_server_reference_key_post_with_the_forced_order_statement_in_the_ordered_segments_first_command()
    {
        var deferred = RelationalWriteExecutorResults.BuildSecurityConfigurationFailureResult(
            RelationalWriteOperationKind.Post,
            ["ownership token cap"]
        );
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var input = CreateProgramPostInput() with { DeferredStoredOwnershipFailureResult = deferred };
        var session = new ScriptedWriteSession(CreateCaptureReader(target));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().Be(AttributedTo(deferred, UpsertTargetAction.Update));
        resolution.Outcome.Should().BeNull();
        ShouldCarryTheForcedOrderProgramCapture(
            session.Commands.Should().ContainSingle().Subject.CommandText
        );
    }

    private static RelationalWriteExecutorInput CreateProgramPostInput()
    {
        var mappingSet = NaturalKeyLookupTestMappingSets.Ds52(SqlDialect.Mssql);

        return CreateInput(
            RelationalWriteOperationKind.Post,
            includeReadPlan: false,
            mappingSet: mappingSet,
            writePlan: mappingSet.WritePlansByResource[NaturalKeyCaptureTestIdentities.Program],
            target: new RelationalWriteTargetRequest.Post(
                NaturalKeyCaptureTestIdentities.ProgramIdentity(),
                CandidateDocumentUuid
            )
        );
    }

    private static void ShouldCarryTheForcedOrderProgramCapture(string commandText)
    {
        commandText
            .Should()
            .Contain("FROM (SELECT (SELECT t1.[DocumentId] FROM [edfi].[EducationOrganizationIdentity] t1")
            .And.Contain("CROSS APPLY (SELECT (SELECT root.[DocumentId] FROM [edfi].[Program] root")
            .And.Contain(
                "INNER JOIN [dms].[Document] d WITH (UPDLOCK, ROWLOCK) ON d.[DocumentId] = nk.[DocumentId]"
            )
            .And.Contain("OPTION (FORCE ORDER);");
    }

    private static CompositeRelationalWriteFirstPhase CreateSut(
        INaturalKeyLookupCommandBuilder? lookupCommandBuilder = null,
        IRelationshipAuthorizationProviderFailureExtractor? providerFailureExtractor = null,
        RelationalCommandBudget? commandBudget = null,
        IRelationalCommandExecutor? customViewValidationCommandExecutor = null,
        IRelationalWriteExceptionClassifier? writeExceptionClassifier = null,
        IRelationalParameterConfigurator? parameterConfigurator = null
    ) =>
        new(
            lookupCommandBuilder ?? new ThrowingNaturalKeyLookupCommandBuilder(),
            new ResolvedDocumentReferenceMapFactory(),
            relationalParameterConfigurator: parameterConfigurator,
            relationshipAuthorizationProviderFailureExtractor: providerFailureExtractor,
            commandBudget: commandBudget,
            customViewValidationCommandExecutor: customViewValidationCommandExecutor,
            writeExceptionClassifier: writeExceptionClassifier
        );

    private static RelationalWriteLockedTarget CreateLockProof(
        IRelationalWriteSession session,
        long documentId,
        long contentVersion
    ) =>
        RelationalWriteLockedTarget.FromCaptureOutcome(
            new RelationalCompositeStatementOutcome(
                0,
                "capture-target",
                new RelationalCompositeCapturedTarget(documentId, contentVersion, ExistingDocumentUuid.Value)
            ),
            session
        );

    private static RelationalWriteExecutorInput CreateInput(
        RelationalWriteOperationKind operationKind,
        bool includeReadPlan = true,
        SqlDialect dialect = SqlDialect.Pgsql,
        IReadOnlyList<DocumentReference>? documentReferences = null,
        IReadOnlyList<DescriptorReference>? descriptorReferences = null,
        MappingSet? mappingSet = null,
        ResourceWritePlan? writePlan = null,
        RelationalWriteTargetRequest? target = null
    )
    {
        var rootPlan = Given_Default_Relational_Write_Executor.CreateRootPlan();
        var resourceModel = writePlan?.Model
            ?? Given_Default_Relational_Write_Executor.CreateRelationalResourceModel(rootPlan.TableModel);
        writePlan ??= new ResourceWritePlan(resourceModel, [rootPlan]);
        mappingSet ??= Given_Default_Relational_Write_Executor.CreateMappingSet(
            resourceModel,
            [rootPlan],
            dialect
        );

        return new RelationalWriteExecutorInput(
            mappingSet,
            operationKind,
            target
                ?? (
                    operationKind is RelationalWriteOperationKind.Put
                        ? new RelationalWriteTargetRequest.Put(ExistingDocumentUuid)
                        : new RelationalWriteTargetRequest.Post(
                            new DocumentIdentity([
                                new DocumentIdentityElement(new JsonPath("$.schoolId"), "255901"),
                            ]),
                            CandidateDocumentUuid
                        )
                ),
            writePlan,
            includeReadPlan
                ? Given_Default_Relational_Write_Executor.CreateReadPlan(
                    resourceModel,
                    mappingSet.Key.Dialect
                )
                : null,
            JsonNode.Parse("""{"schoolId":255901,"name":"Lincoln High"}""")!,
            allowIdentityUpdates: false,
            new TraceId("composite-first-phase-test"),
            new ReferenceResolverRequest(
                mappingSet,
                resourceModel.Resource,
                documentReferences ?? [],
                descriptorReferences ?? []
            )
        );
    }

    private static PostRelationshipAuthorizationPlans CreatePostPlans(
        RelationalWriteExecutorResult createNewImmediateResult
    )
    {
        var noAuthorizationRequired = new RelationshipAuthorizationResult.NoAuthorizationRequired([]);

        return new PostRelationshipAuthorizationPlans(
            new RelationshipAuthorizationUpdatePlan(noAuthorizationRequired, noAuthorizationRequired, [], []),
            CreateNewProposedRelationshipAuthorization: null,
            createNewImmediateResult
        );
    }

    [Test]
    public async Task It_emits_the_stored_custom_view_checks_in_the_opening_command()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        var session = new ScriptedWriteSession(
            CreateReader(
                CreateCaptureTable(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
                CreateAuthorizationTable()
            )
        );

        await CreateSut().ResolveAsync(input, session);

        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_maps_a_stored_custom_view_auth1_denial_to_the_custom_view_failure()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        // One composite command carries capture and checks, so the abort is that command's failure.
        var session = new ScriptedWriteSession(new FakeDbException("custom view denial"));

        var resolution = await CreateSut(providerFailureExtractor: CustomViewFailureExtractor(0))
            .ResolveAsync(input, session);

        var failure = resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureCustomViewNotAuthorized>()
            .Subject;
        failure.CustomViewFailure.StrategyName.Should().Be("SchoolWithATag");
        failure.CustomViewFailure.Hint.Should().Be("You may need a SchoolWithATag hint.");
    }

    [Test]
    public async Task It_maps_a_stored_custom_view_denial_on_a_post_to_the_upsert_failure()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        // One composite command carries capture and checks, so the abort is that command's failure.
        var session = new ScriptedWriteSession(new FakeDbException("custom view denial"));

        var resolution = await CreateSut(providerFailureExtractor: CustomViewFailureExtractor(0))
            .ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureCustomViewNotAuthorized>();
    }

    [Test]
    public async Task It_maps_an_unmappable_custom_view_payload_to_security_configuration_failure()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        // One composite command carries capture and checks, so the abort is that command's failure.
        var session = new ScriptedWriteSession(new FakeDbException("custom view denial"));

        // Index 4 addresses no planned check, so the payload is a configuration defect, not a denial.
        var resolution = await CreateSut(providerFailureExtractor: CustomViewFailureExtractor(4))
            .ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
    }

    [Test]
    public async Task It_attributes_a_non_auth1_failure_in_a_custom_view_command_to_the_configured_view()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        var session = new ScriptedWriteSession(new FakeDbException("relation does not exist"));

        var act = async () =>
            await CreateSut(providerFailureExtractor: new TestProviderFailureExtractor("42P01", "missing"))
                .ResolveAsync(input, session);

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
    }

    [Test]
    public async Task It_maps_a_transient_failure_in_a_custom_view_command_to_a_write_conflict()
    {
        // A deadlock at reader-open carries no AUTH1 payload either, but it proves nothing about the
        // configured view: it must keep the retryable 409 write-conflict classification instead of being
        // relabelled as a custom-view validation 500.
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        var session = new ScriptedWriteSession(new FakeDbException("deadlock detected"));
        var classifier = new ConfigurableRelationalWriteExceptionClassifier
        {
            IsTransientFailureToReturn = true,
        };

        var resolution = await CreateSut(
                providerFailureExtractor: new TestProviderFailureExtractor("40P01", "deadlock detected"),
                writeExceptionClassifier: classifier
            )
            .ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureWriteConflict>();
    }

    [Test]
    public async Task It_validates_a_co_batched_custom_view_before_running_the_opening_command()
    {
        // The view's statement rides the opening command, so a table masquerading as auth.{StrategyName} would
        // answer it silently. Its contract is settled before that command is sent, which is also what keeps the
        // 500 ahead of anything the command decides.
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithATag", 0)),
        };
        var session = new ScriptedWriteSession(
            CreateReader(
                CreateCaptureTable(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
                CreateAuthorizationTable()
            )
        );
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("invalid custom authorization view DocumentId contract")
        );

        var act = async () =>
            await CreateSut(customViewValidationCommandExecutor: validationExecutor)
                .ResolveAsync(input, session);

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithATag");
        session.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task It_declines_the_single_composite_plan_for_a_custom_view_run_after_the_namespace_check()
    {
        // Nothing else here forces ordered segments: the run configured after NamespaceBased does, because its
        // view may be validated only once that check has passed, which one command cannot express. Co-batched
        // behind the namespace statement, a table masquerading as the view would answer the membership SQL and
        // the request would proceed on it.
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(
                ("SchoolWithAnEarlyTag", 0),
                ("SchoolWithALateTag", 2)
            ),
        };
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            CreateReader(CreateAuthorizationTable()),
            CreateReader(CreateAuthorizationTable()),
            CreateReader(CreateAuthorizationTable())
        );

        await CreateSut().ResolveAsync(input, session);

        session.Commands.Should().HaveCount(4);
        session.Commands[0].CommandText.Should().NotContain("SchoolWith");
        session.Commands[1].CommandText.Should().Contain("SchoolWithAnEarlyTag");
        session.Commands[2].CommandText.Should().Contain("namespacePrefixes");
        session.Commands[3].CommandText.Should().Contain("SchoolWithALateTag");
    }

    [Test]
    public async Task It_runs_the_custom_view_runs_around_the_namespace_segment_in_the_ordered_path()
    {
        // A deferred no-claims relationship denial sends the request to ordered segments, so every stored
        // check runs as its own command. Configured order still has to hold: the view configured before
        // NamespaceBased, then the namespace check, then the view configured after it.
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(
                ("SchoolWithAnEarlyTag", 0),
                ("SchoolWithALateTag", 2)
            ),
        };
        input = input with
        {
            StoredRelationshipAuthorization =
                Given_Default_Relational_Write_Executor.CreateStoredSchoolIdNoClaimsAuthorization(input),
        };
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            CreateReader(CreateAuthorizationTable()),
            CreateReader(CreateAuthorizationTable()),
            CreateReader(CreateAuthorizationTable())
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        var failure = resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureRelationshipNotAuthorized>()
            .Which.RelationshipFailure;
        failure.ValueSource.Should().Be(RelationshipAuthorizationFailureValueSource.Stored);
        failure.ClaimEducationOrganizationIds.Should().BeEmpty();
        failure
            .FailedStrategies.Should()
            .ContainSingle()
            .Which.StrategyName.Should()
            .Be("RelationshipsWithEdOrgsOnly");
        resolution.Outcome.Should().BeNull();

        session.Commands.Should().HaveCount(4);
        session.Commands[0].CommandText.Should().NotContain("SchoolWith");
        session.Commands[1].CommandText.Should().Contain("SchoolWithAnEarlyTag");
        session.Commands[2].CommandText.Should().Contain("namespacePrefixes");
        session.Commands[3].CommandText.Should().Contain("SchoolWithALateTag");
    }

    [Test]
    public async Task It_denies_from_a_segmented_after_namespace_custom_view_run_with_a_request_wide_index()
    {
        // The after-namespace run is its own segment carrying a non-zero request-wide index. The namespace
        // segment has already passed, so the reported denial must be the later view's, resolved against the
        // full planned list, and nothing downstream may run.
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(
                ("SchoolWithAnEarlyTag", 0),
                ("SchoolWithALateTag", 2)
            ),
            StoredRelationshipAuthorization = new RelationshipAuthorizationResult.NoClaims([], []),
        };
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            CreateReader(CreateAuthorizationTable()),
            CreateReader(CreateAuthorizationTable()),
            new FakeDbException("late custom view denial")
        );

        var resolution = await CreateSut(providerFailureExtractor: CustomViewFailureExtractor(1))
            .ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureCustomViewNotAuthorized>()
            .Subject.CustomViewFailure.StrategyName.Should()
            .Be("SchoolWithALateTag");
        // Capture, the early view, the namespace segment, then the denying late view — and nothing after it,
        // so the deferred relationship denial, reference lookup, and hydration never ran.
        session.Commands.Should().HaveCount(4);
        session.Commands[3].CommandText.Should().Contain("SchoolWithALateTag");
    }

    [Test]
    public async Task It_denies_from_a_segmented_custom_view_run_before_the_namespace_segment_runs()
    {
        var input = CreateInput(RelationalWriteOperationKind.Put, includeReadPlan: false) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            CustomViewAuthorization = CreateStoredCustomViewAuthorization(("SchoolWithAnEarlyTag", 0)),
            StoredRelationshipAuthorization = new RelationshipAuthorizationResult.NoClaims([], []),
        };
        var session = new ScriptedWriteSession(
            CreateCaptureReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value)),
            new FakeDbException("custom view denial")
        );

        var resolution = await CreateSut(providerFailureExtractor: CustomViewFailureExtractor(0))
            .ResolveAsync(input, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureCustomViewNotAuthorized>()
            .Subject.CustomViewFailure.StrategyName.Should()
            .Be("SchoolWithAnEarlyTag");
        // The namespace segment never ran: the earlier view's denial is the one reported.
        session.Commands.Should().HaveCount(2);
        session
            .Commands.Should()
            .AllSatisfy(command => command.CommandText.Should().NotContain("namespacePrefixes"));
    }

    /// <summary>
    /// One stored custom-view check per configured strategy, indexed across the request the way the planner
    /// assigns them. A self-basis path keeps the fixture independent of any reference model.
    /// </summary>
    private static RelationalCustomViewAuthorization CreateStoredCustomViewAuthorization(
        params (string StrategyName, int RawConfiguredIndex)[] strategies
    ) =>
        new([
            .. strategies.Select(
                (strategy, index) =>
                    new SingleRecordCustomViewAuthorizationCheckSpec(
                        new ConfiguredAuthorizationStrategy(
                            strategy.StrategyName,
                            strategy.RawConfiguredIndex
                        ),
                        index,
                        CustomViewAuthorizationCheckValueSource.Stored,
                        new DbTableName(new DbSchemaName("auth"), strategy.StrategyName),
                        new DbColumnName("DocumentId"),
                        [
                            new ColumnPathStep(
                                new DbTableName(new DbSchemaName("edfi"), "School"),
                                new DbColumnName("DocumentId"),
                                null,
                                null
                            ),
                        ],
                        new CustomViewAuthorizationCheckTarget.Stored(
                            new DbTableName(new DbSchemaName("edfi"), "School"),
                            new DbColumnName("DocumentId")
                        ),
                        new QualifiedResourceName("Ed-Fi", "School"),
                        [$"{strategy.StrategyName}Element"],
                        $"You may need a {strategy.StrategyName} hint."
                    )
            ),
        ]);

    private static TestProviderFailureExtractor CustomViewFailureExtractor(
        int index,
        CustomViewAuthorizationAuth1FailureKind failureKind =
            CustomViewAuthorizationAuth1FailureKind.NoMatchingCustomViewRow
    ) =>
        new(
            CustomViewAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
            CustomViewAuthorizationAuth1FailurePayloadCodec.Encode(
                new CustomViewAuthorizationAuth1FailurePayload(index, failureKind)
            )
        );

    private static RelationalWriteNamespaceAuthorization CreateStoredNamespaceAuthorization(
        SqlDialect dialect = SqlDialect.Pgsql
    ) =>
        new(
            [
                new NamespaceAuthorizationCheckSpec(
                    0,
                    NamespaceAuthorizationCheckValueSource.Stored,
                    new DbTableName(new DbSchemaName("edfi"), "School"),
                    new DbColumnName("Name")
                ),
            ],
            NamespacePrefixParameterizationFactory.Create(dialect, ["uri://ed-fi.org/"], "namespacePrefixes")
        );

    private static DescriptorReference CreateSchoolTypeDescriptorReference(
        string uri = "uri://ed-fi.org/SchoolTypeDescriptor#Alternative"
    ) => RelationalAccessTestData.CreateDescriptorReference(uri, "$.schoolTypeDescriptor");

    private static INaturalKeyLookupCommandBuilder CreateNaturalKeyLookupCommandBuilder(SqlDialect dialect) =>
        dialect is SqlDialect.Pgsql
            ? new EdFi.DataManagementService.Backend.Postgresql.PostgresqlNaturalKeyLookupCommandBuilder()
            : new EdFi.DataManagementService.Backend.Mssql.MssqlNaturalKeyLookupCommandBuilder();

    // ----- Ownership --------------------------------------------------------

    /// <summary>
    /// The ownership statement lands after the namespace one, matching auth.md: ownership is the last AND
    /// filter. Statement order is precedence order because the command aborts at its first AUTH1; the
    /// relative order against the relationship statement is asserted by the composite append fixture.
    /// </summary>
    [TestCase(RelationalWriteOperationKind.Post)]
    [TestCase(RelationalWriteOperationKind.Put)]
    public async Task It_emits_the_ownership_statement_after_namespace_and_before_hydration(
        RelationalWriteOperationKind operationKind
    )
    {
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var input = CreateInput(operationKind) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            StoredOwnershipAuthorization = CreateStoredOwnershipAuthorization(),
        };
        var session = new ScriptedWriteSession(
            CreateReader(
                CreateCaptureTable(target),
                // One row set for the namespace check, one for the ownership check.
                CreateAuthorizationTable(),
                CreateAuthorizationTable(),
                CreateDocumentMetadataTable(target, 44L),
                CreateRootTable(target)
            )
        );

        await CreateSut().ResolveAsync(input, session);

        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        // The prefix parameter is emitted only by the namespace check; both checks are SELECT CASE, so a
        // shared marker would make this comparison hold either way.
        var namespaceIndex = commandText.IndexOf("namespacePrefixes", StringComparison.Ordinal);
        var ownershipIndex = commandText.IndexOf("CreatedByOwnershipTokenId", StringComparison.Ordinal);
        namespaceIndex.Should().BePositive();
        ownershipIndex.Should().BePositive();
        namespaceIndex.Should().BeLessThan(ownershipIndex);
        // Hydration follows both checks, which is what puts the ownership decision ahead of reading the row
        // it authorizes.
        ownershipIndex
            .Should()
            .BeLessThan(commandText.LastIndexOf("ContentVersion", StringComparison.Ordinal));
    }

    /// <summary>
    /// The stored-token statement cannot deny a POST that resolves to a create: it carries the carrier's row
    /// guard, so with no captured target it produces no rows and none of its branches — the AUTH1 abort device
    /// included — evaluates. Asserted with the caller holding zero ownership tokens, which is the configuration
    /// most likely to deny if the guard were missing. A create is decided instead by the create-side verdict,
    /// which the second command returns in its ownership slot.
    /// </summary>
    [Test]
    public async Task It_keeps_the_ownership_statement_vacuous_for_a_create_with_no_tokens()
    {
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            StoredOwnershipAuthorization = CreateStoredOwnershipAuthorization(ownershipTokenIds: []),
        };
        var session = new ScriptedWriteSession(
            CreateReader(CreateCaptureTable(target: null), CreateAuthorizationTable())
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        // The check is present and guarded: an empty token list renders a constant-false membership
        // predicate, and the row guard is what stops the statement producing a row to abort on.
        commandText.Should().Contain("CreatedByOwnershipTokenId");
        commandText.Should().Contain("1 = 0");
        commandText
            .Should()
            .Contain(
                IRelationalCompositeCommandDialect
                    .Create(SqlDialect.Pgsql)
                    .Carrier.CapturedTargetPresentPredicate
            );
    }

    /// <summary>
    /// The failure a POST deferred from preflight is owed only to an upsert-as-update, and in the ownership
    /// slot: after the namespace segment, before the relationship check and the hydration, so no DML follows.
    /// The request takes the ordered-segments path, which is what keeps the relationship statement and the
    /// hydration from riding ahead of the failure inside one composite command.
    /// </summary>
    [Test]
    public async Task It_returns_the_deferred_ownership_failure_for_an_existing_post_target_after_the_namespace_segment()
    {
        var deferred = RelationalWriteExecutorResults.BuildSecurityConfigurationFailureResult(
            RelationalWriteOperationKind.Post,
            ["ownership token cap"]
        );
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var input = CreateInput(RelationalWriteOperationKind.Post) with
        {
            StoredNamespaceAuthorization = CreateStoredNamespaceAuthorization(),
            DeferredStoredOwnershipFailureResult = deferred,
        };
        var session = new ScriptedWriteSession(
            CreateCaptureReader(target),
            CreateReader(CreateAuthorizationTable())
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        // The owed failure is the existing-document branch's configuration, so it is attributed to Update.
        resolution.ImmediateResult.Should().Be(AttributedTo(deferred, UpsertTargetAction.Update));
        resolution.Outcome.Should().BeNull();
        // Capture, then the namespace segment, then the deferred failure in the ownership slot: no
        // relationship, reference or hydration command follows it.
        session.Commands.Should().HaveCount(2);
        session.Commands[1].CommandText.Should().Contain("namespacePrefixes");
        session
            .Commands.Should()
            .NotContain(command => command.CommandText.Contains("CreatedByOwnershipTokenId"));
    }

    /// <summary>
    /// A create never sees the stored-side deferred failure, which is owed only to an existing target, and the
    /// over-limit list is never parameterized, so the first phase proceeds with no ownership statement or
    /// parameter at all. The cap reaches a create through its own create-side deferral instead.
    /// </summary>
    [Test]
    public async Task It_ignores_the_deferred_ownership_failure_for_a_post_create()
    {
        var deferred = RelationalWriteExecutorResults.BuildSecurityConfigurationFailureResult(
            RelationalWriteOperationKind.Post,
            ["ownership token cap"]
        );
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            DeferredStoredOwnershipFailureResult = deferred,
        };
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        commandText.Should().NotContain("CreatedByOwnershipTokenId");
        commandText.Should().NotContain("ownershipTokenIds");
    }

    /// <summary>
    /// The create-side deferral reaches the resolved request of a create through <c>Resolve</c>, and the first
    /// phase neither returns it nor emits anything for it: it is decided in C# and consumed after the proposed
    /// filters, so the capture remains the only command.
    /// </summary>
    [Test]
    public async Task It_carries_the_deferred_create_ownership_failure_to_a_post_create_without_returning_it()
    {
        var deferred = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureOwnershipNotAuthorized(
                new OwnershipAuthorizationFailure(
                    OwnershipAuthorizationFailureKind.StoredOwnershipTokenUninitialized,
                    0,
                    "OwnershipBased"
                )
            )
        );
        var input = CreateInput(RelationalWriteOperationKind.Post, includeReadPlan: false) with
        {
            DeferredCreateOwnershipFailureResult = deferred,
        };
        var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.CreateNew>();
        resolution.Outcome.ExecutionRequest.DeferredCreateOwnershipFailureResult.Should().BeSameAs(deferred);
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        commandText.Should().NotContain("CreatedByOwnershipTokenId");
        commandText.Should().NotContain("ownershipTokenIds");
    }

    /// <summary>
    /// Unlike the stored deferral, the create-side one does not route an upsert-as-update through the
    /// ordered segments: it affects no statement the first phase emits, so the single composite command still
    /// captures and hydrates, and nothing is returned in the ownership slot.
    /// </summary>
    [Test]
    public async Task It_keeps_the_single_composite_command_for_an_existing_post_target_with_a_deferred_create_ownership_failure()
    {
        var deferred = RelationalWriteExecutorResults.BuildSecurityConfigurationFailureResult(
            RelationalWriteOperationKind.Post,
            ["ownership token cap"]
        );
        var input = CreateInput(RelationalWriteOperationKind.Post) with
        {
            DeferredCreateOwnershipFailureResult = deferred,
        };
        var session = new ScriptedWriteSession(
            CreateCompositeReader(new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value))
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.TargetContext.Should()
            .BeOfType<RelationalWriteTargetContext.ExistingDocument>();
        resolution.Outcome.CurrentState!.DocumentMetadata.ContentVersion.Should().Be(44L);
        session.Commands.Should().ContainSingle();
    }

    /// <summary>
    /// The parameter budget alone decides whether a create's stored-token statement co-batches with the
    /// capture, and the create-side deferral takes no part in it. At exact fit and one parameter over, on SQL
    /// Server where each token binds its own parameter, a create sends the same commands, text and parameters
    /// alike, whether or not the verdict is carried.
    /// </summary>
    [TestCase(0)]
    [TestCase(1)]
    public async Task It_selects_the_same_budget_fallback_for_a_post_create_with_or_without_the_create_ownership_verdict(
        int parametersOverBudget
    )
    {
        var input = CreateInput(
            RelationalWriteOperationKind.Post,
            includeReadPlan: false,
            dialect: SqlDialect.Mssql
        ) with
        {
            StoredOwnershipAuthorization = CreateStoredOwnershipAuthorization(
                ownershipTokenIds: [11, 12, 13],
                dialect: SqlDialect.Mssql
            ),
        };
        var deferred = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureOwnershipNotAuthorized(
                new OwnershipAuthorizationFailure(
                    OwnershipAuthorizationFailureKind.StoredOwnershipTokenUninitialized,
                    1,
                    "OwnershipBased"
                )
            )
        );

        // Without a target SQL Server skips the stored-token check, so only the capture returns a result set.
        var probe = new ScriptedWriteSession(CreateCaptureReader(target: null));
        await CreateSut().ResolveAsync(input, probe);
        var exactFit = probe.Commands.Should().ContainSingle().Subject.Parameters.Count;
        var budget = new RelationalCommandBudget(exactFit - parametersOverBudget, MaxRowsPerStatement: 1000);

        var withoutVerdict = await RecordFirstPhaseAsync(input);
        var withVerdict = await RecordFirstPhaseAsync(
            input with
            {
                DeferredCreateOwnershipFailureResult = deferred,
            }
        );

        withVerdict.Should().BeEquivalentTo(withoutVerdict, options => options.WithStrictOrdering());
        withVerdict
            .Should()
            .ContainSingle()
            .Which.CommandText.Contains("CreatedByOwnershipTokenId", StringComparison.Ordinal)
            .Should()
            .Be(parametersOverBudget == 0, "only a fit co-batches the stored-token check with the capture");

        async Task<
            IReadOnlyList<(string CommandText, (string Name, object? Value)[] Parameters)>
        > RecordFirstPhaseAsync(RelationalWriteExecutorInput recordedInput)
        {
            var session = new ScriptedWriteSession(CreateCaptureReader(target: null));

            var resolution = await CreateSut(commandBudget: budget).ResolveAsync(recordedInput, session);

            resolution.ImmediateResult.Should().BeNull();
            resolution
                .Outcome!.ExecutionRequest.TargetContext.Should()
                .BeOfType<RelationalWriteTargetContext.CreateNew>();

            return
            [
                .. session.Commands.Select(static command =>
                    (
                        command.CommandText,
                        command
                            .Parameters.Select(static parameter => (parameter.Name, parameter.Value))
                            .ToArray()
                    )
                ),
            ];
        }
    }

    /// <summary>
    /// With differing policies each branch plans its own create-side deferral, and the input arrives holding
    /// the ExistingDocument branch's. The capture's overlay through <c>WithPostBranchInputs</c> must replace it
    /// with the Create branch's for a create — a member the overlay dropped would leave the Update policy's
    /// verdict deciding the create — and keep the ExistingDocument branch's for an upsert-as-update.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_overlays_the_deferred_create_ownership_failure_from_the_selected_post_branch(
        bool targetExists
    )
    {
        var createBranchDeferred = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureOwnershipNotAuthorized(
                new OwnershipAuthorizationFailure(
                    OwnershipAuthorizationFailureKind.OwnershipTokenMismatch,
                    0,
                    "OwnershipBased"
                )
            )
        );
        var existingBranchDeferred = new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureOwnershipNotAuthorized(
                new OwnershipAuthorizationFailure(
                    OwnershipAuthorizationFailureKind.StoredOwnershipTokenUninitialized,
                    1,
                    "OwnershipBased"
                )
            )
        );
        var input = CreatePostInputWithBranches(
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    DeferredCreateOwnershipFailureResult = createBranchDeferred,
                }
            ),
            new PostBranchAuthorization.Authorized(
                EmptyBranchInputs() with
                {
                    DeferredCreateOwnershipFailureResult = existingBranchDeferred,
                }
            )
        );
        var session = new ScriptedWriteSession(
            CreateCompositeReader(
                targetExists ? new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value) : null
            )
        );

        var resolution = await CreateSut().ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();
        resolution
            .Outcome!.ExecutionRequest.DeferredCreateOwnershipFailureResult.Should()
            .BeSameAs(targetExists ? existingBranchDeferred : createBranchDeferred);
    }

    /// <summary>
    /// An ownership denial on the co-batched command maps to the operation's own ownership failure rather
    /// than a generic write failure, for both verbs.
    /// </summary>
    [TestCase(RelationalWriteOperationKind.Post)]
    [TestCase(RelationalWriteOperationKind.Put)]
    public async Task It_maps_a_co_batched_ownership_denial_to_the_operations_ownership_failure(
        RelationalWriteOperationKind operationKind
    )
    {
        var input = CreateInput(operationKind) with
        {
            StoredOwnershipAuthorization = CreateStoredOwnershipAuthorization(rawConfiguredIndex: 1),
        };
        var extractor = new TestProviderFailureExtractor(
            OwnershipAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
            OwnershipAuthorizationAuth1FailurePayloadCodec.Encode(
                new OwnershipAuthorizationAuth1FailurePayload(
                    1,
                    OwnershipAuthorizationAuth1FailureKind.OwnershipTokenMismatch
                )
            )
        );
        var session = new ScriptedWriteSession(new FakeDbException("ownership denial"));

        var resolution = await CreateSut(providerFailureExtractor: extractor).ResolveAsync(input, session);

        var immediate = resolution.ImmediateResult.Should().NotBeNull().And.Subject;

        if (operationKind is RelationalWriteOperationKind.Post)
        {
            immediate
                .Should()
                .BeOfType<RelationalWriteExecutorResult.Upsert>()
                .Which.Result.Should()
                .BeOfType<UpsertResult.UpsertFailureOwnershipNotAuthorized>()
                .Which.OwnershipFailure.ConfiguredStrategyIndex.Should()
                .Be(1);
        }
        else
        {
            immediate
                .Should()
                .BeOfType<RelationalWriteExecutorResult.Update>()
                .Which.Result.Should()
                .BeOfType<UpdateResult.UpdateFailureOwnershipNotAuthorized>()
                .Which.OwnershipFailure.ConfiguredStrategyIndex.Should()
                .Be(1);
        }
    }

    /// <summary>
    /// A token list that does not fit the command's budget sends the whole request to the ordered-segments
    /// path, as a namespace non-fit already does. That path executes and validates every check in configured
    /// order, so ownership still runs after the namespace check and before the relationship one.
    /// </summary>
    /// <remarks>
    /// SQL Server-shaped deliberately, and asserted at both token counts against one budget. PostgreSQL
    /// binds any token count as a single array parameter, so a PostgreSQL fallback could only ever be caused
    /// by something other than the token list — the capture's own parameters, say — which would make this
    /// test pass while proving nothing. Here the token count is the only thing that differs between the two
    /// cases.
    /// </remarks>
    [TestCase(2, true)]
    [TestCase(6, false)]
    public async Task It_co_batches_ownership_only_while_its_scalar_tokens_fit_the_budget(
        int ownershipTokenCount,
        bool expectsCoBatch
    )
    {
        var target = new CapturedTarget(345L, 44L, ExistingDocumentUuid.Value);
        var input = CreateInput(RelationalWriteOperationKind.Put, dialect: SqlDialect.Mssql) with
        {
            StoredOwnershipAuthorization = CreateStoredOwnershipAuthorization(
                dialect: SqlDialect.Mssql,
                ownershipTokenIds:
                [
                    .. Enumerable.Range(1, ownershipTokenCount).Select(static tokenId => (short)tokenId),
                ]
            ),
        };
        var session = expectsCoBatch
            ? new ScriptedWriteSession(
                CreateReader(
                    CreateCaptureTable(target),
                    CreateAuthorizationTable(),
                    CreateDocumentMetadataTable(target, 44L),
                    CreateRootTable(target)
                )
            )
            : new ScriptedWriteSession(
                CreateCaptureReader(target),
                // The ownership segment authorizes, then hydration runs.
                CreateReader(CreateAuthorizationTable()),
                CreateReader(CreateDocumentMetadataTable(target, 44L), CreateRootTable(target))
            );

        var resolution = await CreateSut(
                commandBudget: new RelationalCommandBudget(
                    MaxParametersPerCommand: 4,
                    MaxRowsPerStatement: 1000
                )
            )
            .ResolveAsync(input, session);

        resolution.ImmediateResult.Should().BeNull();

        if (expectsCoBatch)
        {
            session.Commands.Should().ContainSingle();
            session.Commands[0].CommandText.Should().Contain("CreatedByOwnershipTokenId");
            return;
        }

        session.Commands.Count.Should().BeGreaterThan(1);
        session.Commands[0].CommandText.Should().NotContain("CreatedByOwnershipTokenId");
        session
            .Commands.Skip(1)
            .Should()
            .Contain(command => command.CommandText.Contains("CreatedByOwnershipTokenId"));
    }

    private static RelationalOwnershipAuthorization CreateStoredOwnershipAuthorization(
        int rawConfiguredIndex = 1,
        IReadOnlyList<short>? ownershipTokenIds = null,
        SqlDialect dialect = SqlDialect.Pgsql
    ) =>
        new(
            new OwnershipAuthorizationCheckSpec(rawConfiguredIndex),
            OwnershipTokenParameterizationFactory.Create(
                dialect,
                ownershipTokenIds ?? [11],
                "ownershipTokenIds"
            )
        );

    private static DbDataReader CreateCompositeReader(
        CapturedTarget? target,
        bool includeMetadata = true,
        long hydratedContentVersion = 44L
    ) =>
        CreateReader(
            CreateCaptureTable(target),
            CreateDocumentMetadataTable(
                target is not null && includeMetadata ? target : null,
                hydratedContentVersion
            ),
            CreateRootTable(target is null || !includeMetadata ? null : target)
        );

    private static DbDataReader CreateCaptureReader(CapturedTarget? target) =>
        CreateReader(CreateCaptureTable(target));

    private static DbDataReader CreateReader(params DataTable[] tables) => new DataTableReader(tables);

    private static DataTable CreateCaptureTable(CapturedTarget? target)
    {
        var table = new DataTable();
        table.Columns.Add("DocumentId", typeof(long));
        table.Columns.Add("ContentVersion", typeof(long));
        table.Columns.Add("DocumentUuid", typeof(Guid));

        if (target is not null)
        {
            table.Rows.Add(target.DocumentId, target.ContentVersion, target.DocumentUuid);
        }
        else
        {
            table.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value);
        }

        return table;
    }

    private static DataTable CreateAuthorizationTable()
    {
        var table = new DataTable();
        table.Columns.Add("Authorized", typeof(int));
        return table;
    }

    private static DataTable CreateStoredRelationshipAuthorizationTable(CapturedTarget target)
    {
        var table = new DataTable();
        table.Columns.Add("AuthorizationResult", typeof(int));
        table.Columns.Add("ContentVersion", typeof(long));
        table.Rows.Add(1, target.ContentVersion);
        return table;
    }

    private static DataTable CreateNaturalKeyLookupTable()
    {
        var table = new DataTable();
        table.Columns.Add(NaturalKeyLookupColumns.GroupOrdinal, typeof(int));
        table.Columns.Add(NaturalKeyLookupColumns.Ordinal, typeof(int));
        table.Columns.Add(NaturalKeyLookupColumns.DocumentId, typeof(long));
        table.Columns.Add(NaturalKeyLookupColumns.DescriptorId, typeof(int));
        table.Columns.Add(NaturalKeyLookupColumns.ResourceKeyId, typeof(short));
        return table;
    }

    private static DataTable CreateDocumentMetadataTable(CapturedTarget? target, long hydratedContentVersion)
    {
        var table = new DataTable();
        table.Columns.Add("DocumentId", typeof(long));
        table.Columns.Add("DocumentUuid", typeof(Guid));
        table.Columns.Add("ContentVersion", typeof(long));
        table.Columns.Add("ContentLastModifiedAt", typeof(DateTimeOffset));
        table.Columns.Add("ResourceKeyId", typeof(short));

        if (target is not null)
        {
            table.Rows.Add(
                target.DocumentId,
                target.DocumentUuid,
                hydratedContentVersion,
                DateTimeOffset.UnixEpoch,
                (short)1
            );
        }

        return table;
    }

    private static DataTable CreateRootTable(CapturedTarget? target)
    {
        var table = new DataTable();
        table.Columns.Add("DocumentId", typeof(long));
        table.Columns.Add("SchoolId", typeof(int));
        table.Columns.Add("Name", typeof(string));

        if (target is not null)
        {
            table.Rows.Add(target.DocumentId, 255901, "Lincoln High");
        }

        return table;
    }

    private sealed record CapturedTarget(long DocumentId, long ContentVersion, Guid DocumentUuid);

    /// <summary>
    /// Builds fixed two-parameter lookup commands whose text names the form that was built, so a test can see
    /// which form an attempt chose and where it ran.
    /// </summary>
    private sealed class MarkerNaturalKeyLookupCommandBuilder : INaturalKeyLookupCommandBuilder
    {
        public const string EmbeddableMarker = "EmbeddedLookupMarker";
        public const string StandaloneMarker = "StandaloneLookupMarker";

        public int EmbeddableBuildCount { get; private set; }

        public int StandaloneBuildCount { get; private set; }

        public RelationalCommand BuildCommand(NaturalKeyLookupRequest request)
        {
            StandaloneBuildCount++;
            return CreateCommand(StandaloneMarker);
        }

        public RelationalCommand BuildEmbeddableCommand(NaturalKeyLookupRequest request)
        {
            EmbeddableBuildCount++;
            return CreateCommand(EmbeddableMarker);
        }

        private static RelationalCommand CreateCommand(string marker) =>
            new(
                $"SELECT @lookup0 AS \"{marker}0\", @lookup1 AS \"{marker}1\" WHERE FALSE",
                [new RelationalParameter("@lookup0", 1), new RelationalParameter("@lookup1", 2)]
            );
    }

    /// <summary>
    /// Stands in for the fresh-connection executor the custom-view validation probe uses, recording what it was
    /// asked to run and optionally failing the way an object that is not a conforming view would.
    /// </summary>
    private sealed class StubValidationCommandExecutor(DbException? failure = null)
        : IRelationalCommandExecutor
    {
        public SqlDialect Dialect => SqlDialect.Pgsql;

        public List<RelationalCommand> ExecutedCommands { get; } = [];

        public Task<TResult> ExecuteReaderAsync<TResult>(
            RelationalCommand command,
            Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
            CancellationToken cancellationToken = default
        )
        {
            ExecutedCommands.Add(command);

            return failure is null
                ? Task.FromResult(default(TResult)!)
                : Task.FromException<TResult>(failure);
        }
    }

    private sealed class TestProviderFailureExtractor(string? providerErrorCode, string providerMessage)
        : IRelationshipAuthorizationProviderFailureExtractor
    {
        public RelationshipAuthorizationProviderFailure Extract(DbException exception) =>
            new(providerErrorCode, providerMessage);
    }

    private sealed class FakeDbException(string message) : DbException(message);

    /// <summary>
    /// <paramref name="result"/>'s security-configuration failure with <paramref name="action"/> as the action
    /// it is attributed to.
    /// </summary>
    private static RelationalWriteExecutorResult AttributedTo(
        RelationalWriteExecutorResult result,
        UpsertTargetAction action
    )
    {
        var upsert = (RelationalWriteExecutorResult.Upsert)result;
        return upsert with
        {
            Result = ((UpsertResult.UpsertFailureSecurityConfiguration)upsert.Result) with
            {
                TargetAction = action,
            },
        };
    }

    private static UpsertTargetAction? TargetActionOf(RelationalWriteExecutorResult? result) =>
        result
            .Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureSecurityConfiguration>()
            .Which.TargetAction;
}
