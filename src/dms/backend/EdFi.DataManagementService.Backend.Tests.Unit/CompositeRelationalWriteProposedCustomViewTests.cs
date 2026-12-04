// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.Composite;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Unit.Composite;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// Owns the proposed custom view-based checks the second command issues: which runs it emits, the order it
/// emits them in relative to <c>NamespaceBased</c>, how a <c>cv1</c> payload maps back to a caller-visible
/// denial, and how a self-basis check is settled without SQL.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_The_Composite_Relational_Write_Proposed_Custom_View_Authorization
{
    private static readonly DocumentUuid ExistingDocumentUuid = new(
        Guid.Parse("cccccccc-1111-2222-3333-dddddddddddd")
    );
    private static readonly DbTableName RootTable = new(new DbSchemaName("edfi"), "School");
    private static readonly DbColumnName BasisColumn = new("SchoolId");
    private static readonly DocumentUuid CreatedDocumentUuid = new(
        Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb")
    );

    [Test]
    public async Task It_emits_one_run_carrying_the_planner_assigned_index()
    {
        // The proposed slice follows the stored one, so its first index is 1 rather than 0. That index is what
        // the payload carries, so it has to survive into the emitted SQL.
        var request = CreateRequest(CreateStoredAndProposedPlan("SchoolWithATag", storedIndex: 0));
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution.ImmediateResult.Should().BeNull();
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().Contain("cv1|1|").And.Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_binds_the_proposed_basis_value_from_the_finalized_root_row()
    {
        var request = CreateRequest(CreateStoredAndProposedPlan("SchoolWithATag", storedIndex: 0));
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        // 255901 is the merged SchoolId, not the stored target's DocumentId: a proposed check authorizes the
        // value that will be persisted.
        session.Commands[0].Parameters.Should().Contain(parameter => Equals(parameter.Value, 255901));
    }

    [Test]
    public async Task It_types_the_proposed_basis_value_parameter_as_bigint_so_a_missing_value_still_binds()
    {
        var request = CreateRequest(CreateStoredAndProposedPlan("SchoolWithATag", storedIndex: 0));
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResultWithMissingSchoolId(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        // The compiled check's first use of the parameter is "@p IS NULL". PostgreSQL cannot infer the type of
        // a null parameter from that (42P08 "could not determine data type of parameter"), so the basis value
        // must carry its type explicitly; the bound column is always a bigint DocumentId/DescriptorId.
        var parameter = session.Commands[0].Parameters.Should().ContainSingle(p => p.Value == null).Subject;
        parameter.ConfigureParameter.Should().NotBeNull();

        var dbParameter = new SqlParameter();
        parameter.ConfigureParameter!(dbParameter);
        dbParameter.DbType.Should().Be(DbType.Int64);
    }

    [Test]
    public async Task It_emits_no_stored_document_id_parameter_for_a_proposed_only_run()
    {
        var request = CreateRequest(CreateStoredAndProposedPlan("SchoolWithATag", storedIndex: 0));
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        session
            .Commands[0]
            .Parameters.Should()
            .NotContain(parameter =>
                parameter.Name.Contains("documentId", StringComparison.OrdinalIgnoreCase)
            );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_emits_the_custom_view_runs_around_the_namespace_check_in_configured_order(
        bool dmlMode
    )
    {
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0), ("SchoolWithALateTag", 2)),
            withNamespace: true
        );
        var session = new ScriptedWriteSession(
            dmlMode
                ? CreateDmlReader(
                    Authorized(),
                    Authorized(),
                    Authorized(),
                    Sentinel(3),
                    PersistObservation(77L)
                )
                : CreateReader(CreateAuthorizedTable(), CreateAuthorizedTable(), CreateAuthorizedTable())
        );

        await CreateSut()
            .ResolveAsync(
                request,
                dmlMode ? CreateChangedMergeResult(request) : CreateMergeResult(request),
                dmlMode
                    ? RelationalWriteSecondCommandMode.Dml
                    : RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        var earlyPosition = commandText.IndexOf("SchoolWithAnEarlyTag", StringComparison.Ordinal);
        var namespacePosition = commandText.IndexOf("namespacePrefixes", StringComparison.Ordinal);
        var latePosition = commandText.IndexOf("SchoolWithALateTag", StringComparison.Ordinal);

        earlyPosition.Should().BePositive();
        earlyPosition.Should().BeLessThan(namespacePosition);
        namespacePosition.Should().BeLessThan(latePosition);
        if (dmlMode)
        {
            latePosition
                .Should()
                .BeLessThan(
                    commandText.IndexOf("update edfi.\"School\"", StringComparison.OrdinalIgnoreCase)
                );
        }
    }

    [Test]
    public async Task It_runs_a_custom_view_configured_before_namespace_before_reporting_a_namespace_planning_failure()
    {
        // The namespace check names a column the write plan does not bind, so its plan cannot be reconciled
        // with the finalized root row. The view configured before NamespaceBased still executes first, so its
        // denial is the answer rather than the later namespace security-configuration failure, and the
        // namespace check itself is never emitted.
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0)),
            withNamespace: true,
            namespaceColumn: new DbColumnName("NotANamespaceColumn")
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(CustomViewFailureExtractor(0))
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        FailureOf(resolution).StrategyName.Should().Be("SchoolWithAnEarlyTag");
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        commandText.Should().Contain("SchoolWithAnEarlyTag");
        commandText.Should().NotContain("namespacePrefixes");
    }

    [Test]
    public async Task It_does_not_plan_a_custom_view_configured_after_namespace_when_namespace_planning_failed()
    {
        // The mirror of the case above. The only custom view is configured after NamespaceBased, and its
        // proposed basis column is unbound, so extracting it would report an invalid plan ahead of the
        // namespace failure that precedes it. It must not be planned at all: the namespace failure stands and
        // no custom-view statement is built.
        var request = CreateRequest(
            CreateProposedOnlyPlanOn(new DbColumnName("NotAColumn"), ("SchoolWithALateTag", 2)),
            withNamespace: true,
            namespaceColumn: new DbColumnName("NotANamespaceColumn")
        );
        var session = new ScriptedWriteSession();

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        var errors = resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>()
            .Subject.Errors;
        // The two families word their failures distinctly, which is what tells the namespace failure apart
        // from the custom-view invalid-plan failure that must not preempt it.
        errors.Should().ContainSingle().Which.Should().StartWith("Proposed namespace authorization");
        errors
            .Should()
            .NotContain(error =>
                error.Contains("Proposed custom view authorization", StringComparison.Ordinal)
            );
        session.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task It_resolves_a_straddling_run_payload_against_the_full_planned_check_list()
    {
        // The later view lands in the second run and carries index 1. Mapping has to use the request's whole
        // planned list, or the denial would name the earlier view.
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0), ("SchoolWithALateTag", 2)),
            withNamespace: true
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(CustomViewFailureExtractor(1))
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        FailureOf(resolution).StrategyName.Should().Be("SchoolWithALateTag");
    }

    [Test]
    public async Task It_maps_a_no_matching_row_payload_to_the_access_denied_failure()
    {
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(CustomViewFailureExtractor(0))
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        var failure = FailureOf(resolution);
        failure.FailureKind.Should().Be(CustomViewAuthorizationFailureKind.NoMatchingRow);
        failure.ValueSource.Should().Be(CustomViewAuthorizationFailureValueSource.Proposed);
        failure.ReadableSecurableElements.Should().Equal("SchoolWithATagElement");
        failure.Hint.Should().Be("You may need a SchoolWithATag hint.");
    }

    [Test]
    public async Task It_maps_a_missing_proposed_value_payload_to_the_element_required_failure()
    {
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(
                CustomViewFailureExtractor(
                    0,
                    CustomViewAuthorizationAuth1FailureKind.ProposedBasisValueMissing
                )
            )
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        FailureOf(resolution)
            .FailureKind.Should()
            .Be(CustomViewAuthorizationFailureKind.ProposedValueMissing);
    }

    [Test]
    public async Task It_maps_a_payload_addressing_no_planned_check_to_a_security_configuration_failure()
    {
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(CustomViewFailureExtractor(7))
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
    }

    [Test]
    public async Task It_denies_a_self_basis_check_on_a_create_without_issuing_a_membership_statement()
    {
        var request = CreateRequest(CreateSelfBasisPlan(("SchoolWithATag", 0)), resolveToCreate: true);
        // The only command the session may see is the view validation; a membership statement would need a
        // result set this script does not offer.
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        var failure = resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureCustomViewNotAuthorized>()
            .Subject.CustomViewFailure;
        failure.StrategyName.Should().Be("SchoolWithATag");
        failure.FailureKind.Should().Be(CustomViewAuthorizationFailureKind.NoMatchingRow);
        failure.ReadableSecurableElements.Should().Equal("SchoolWithATagElement");
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().Contain("pg_catalog");
    }

    /// <summary>
    /// Custom views AND-compose ahead of ownership, so a proposed view denial on a create outranks the
    /// create's ownership failure.
    /// </summary>
    [Test]
    public async Task It_returns_a_proposed_custom_view_denial_ahead_of_the_create_ownership_failure()
    {
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)), resolveToCreate: true) with
        {
            DeferredCreateOwnershipFailureResult = CreateOwnershipDenial(),
        };
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(CustomViewFailureExtractor(0))
            .ResolveAsync(request, CreateMergeResult(request), RelationalWriteSecondCommandMode.Dml, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureCustomViewNotAuthorized>();
        session.Commands.Should().ContainSingle();
    }

    /// <summary>
    /// A self-basis denial is a custom-view denial decided in process, and it too precedes the ownership slot.
    /// </summary>
    [Test]
    public async Task It_returns_a_self_basis_denial_ahead_of_the_create_ownership_failure()
    {
        var request = CreateRequest(CreateSelfBasisPlan(("SchoolWithATag", 0)), resolveToCreate: true) with
        {
            DeferredCreateOwnershipFailureResult = CreateOwnershipDenial(),
        };
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        var resolution = await CreateSut()
            .ResolveAsync(request, CreateMergeResult(request), RelationalWriteSecondCommandMode.Dml, session);

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureCustomViewNotAuthorized>();
    }

    /// <summary>
    /// Once the proposed view authorizes, the create's ownership failure is returned and nothing follows the
    /// view's own command: no <c>dms.Document</c> row and no resource-table statement.
    /// </summary>
    [Test]
    public async Task It_returns_the_create_ownership_failure_once_the_proposed_custom_view_authorizes()
    {
        var deferred = CreateOwnershipDenial();
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)), resolveToCreate: true) with
        {
            DeferredCreateOwnershipFailureResult = deferred,
        };
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        var resolution = await CreateSut()
            .ResolveAsync(request, CreateMergeResult(request), RelationalWriteSecondCommandMode.Dml, session);

        resolution.ImmediateResult.Should().BeSameAs(deferred);
        resolution.PersistResult.Should().BeNull();
        var command = session.Commands.Should().ContainSingle().Subject;
        command.CommandText.Should().NotContainEquivalentOf("insert into dms.\"Document\"");
        command.CommandText.Should().NotContainEquivalentOf("insert into edfi.\"School\"");
    }

    private static RelationalWriteExecutorResult CreateOwnershipDenial() =>
        new RelationalWriteExecutorResult.Upsert(
            new UpsertResult.UpsertFailureOwnershipNotAuthorized(
                new OwnershipAuthorizationFailure(
                    OwnershipAuthorizationFailureKind.OwnershipTokenMismatch,
                    1,
                    "OwnershipBased"
                )
            )
        );

    [Test]
    public async Task It_reports_a_missing_view_rather_than_the_self_basis_denial()
    {
        // Eager validation runs before the 403 precisely so this stays a 500: a view that is absent or does
        // not meet the DocumentId contract is a configuration defect, not an authorization answer.
        var request = CreateRequest(CreateSelfBasisPlan(("SchoolWithATag", 0)), resolveToCreate: true);
        var session = new ScriptedWriteSession(new FakeDbException("relation does not exist", "42P01"));

        var act = async () =>
            await CreateSut()
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
    }

    [Test]
    public async Task It_runs_an_earlier_custom_view_before_settling_a_later_self_basis_denial()
    {
        var request = CreateRequest(
            CreateSelfBasisPlan(("SchoolWithASelfTag", 2), ("SchoolWithAnEarlyTag", 0)),
            resolveToCreate: true
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        // The earlier view denies, so its denial is the one reported and the self-basis check never settles.
        var resolution = await CreateSut(CustomViewFailureExtractor(1))
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureCustomViewNotAuthorized>()
            .Subject.CustomViewFailure.StrategyName.Should()
            .Be("SchoolWithAnEarlyTag");
    }

    [Test]
    public async Task It_does_not_issue_a_custom_view_configured_after_a_self_basis_denial()
    {
        // The denial is deterministic at its configured position, so the run would have aborted before the
        // later view. Issuing it anyway could report that view's denial as the first failure instead.
        var request = CreateRequest(
            CreateSelfBasisPlan(("SchoolWithASelfTag", 0), ("SchoolWithALaterTag", 2)),
            resolveToCreate: true
        );
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Upsert>()
            .Which.Result.Should()
            .BeOfType<UpsertResult.UpsertFailureCustomViewNotAuthorized>()
            .Subject.CustomViewFailure.StrategyName.Should()
            .Be("SchoolWithASelfTag");
        // The one command is the view validation probe, not a membership statement.
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContain("SchoolWithALaterTag");
    }

    [Test]
    public async Task It_does_not_issue_the_namespace_check_a_self_basis_denial_preempts()
    {
        // NamespaceBased is configured after the self-basis view, so the run would have aborted before
        // reaching it. Issuing it anyway could report the wrong first failure.
        var request = CreateRequest(
            CreateSelfBasisPlan(("SchoolWithATag", 0)),
            withNamespace: true,
            resolveToCreate: true
        );
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));

        await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContain("namespacePrefixes");
    }

    [Test]
    public async Task It_treats_a_self_basis_check_as_satisfied_when_a_paired_stored_check_was_planned()
    {
        // An existing target's DocumentId is immutable, so the stored check already authorized the very value
        // the proposed check would bind.
        var request = CreateRequest(CreateSelfBasisPlanWithStoredPair("SchoolWithATag"));
        var session = new ScriptedWriteSession();

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution.ImmediateResult.Should().BeNull();
        session.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task It_fails_closed_when_a_self_basis_check_has_no_paired_stored_check()
    {
        // Nothing authorized the existing row against this view, so treating the check as satisfied would
        // serve a write the strategy restricts.
        var request = CreateRequest(CreateSelfBasisPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession();

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
        session.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task It_fails_closed_when_the_proposed_basis_column_is_not_bound_by_the_write_plan()
    {
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithATag", 0)),
            basisColumn: new DbColumnName("NotAColumn")
        );
        var session = new ScriptedWriteSession();

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
        session.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task It_reports_an_invalid_view_behind_a_failure_that_carries_no_authorization_payload()
    {
        // The command aborted with something that is not an AUTH1 payload. Position cannot say whether the
        // custom-view statement caused it, so the emitted views are probed instead; this one is broken, so the
        // documented configuration 500 is what the caller must see.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(new FakeDbException("relation does not exist", "42P01"));
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("missing authorization view", "42P01")
        );

        var act = async () =>
            await CreateSut(
                    new StubProviderFailureExtractor("42P01", "relation does not exist"),
                    validationExecutor
                )
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        validationExecutor.ExecutedCommands.Should().ContainSingle();
        validationExecutor.ExecutedCommands[0].CommandText.Should().Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_probes_only_the_views_the_failing_command_actually_emitted()
    {
        // The self-basis view is configured after the early one and carries no statement, so this command
        // never touched it. Probing it anyway could blame an unrelated view for the failure.
        var request = CreateRequest(
            CreateSelfBasisPlan(("SchoolWithASelfTag", 2), ("SchoolWithAnEarlyTag", 0)),
            resolveToCreate: true
        );
        var session = new ScriptedWriteSession(new FakeDbException("relation does not exist", "42P01"));
        var validationExecutor = new StubValidationCommandExecutor();

        var act = async () =>
            await CreateSut(
                    new StubProviderFailureExtractor("42P01", "relation does not exist"),
                    validationExecutor
                )
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<DbException>();
        var probed = validationExecutor.ExecutedCommands.Should().ContainSingle().Subject.CommandText;
        probed.Should().Contain("SchoolWithAnEarlyTag").And.NotContain("SchoolWithASelfTag");
    }

    [Test]
    public async Task It_leaves_a_non_authorization_failure_alone_when_the_emitted_views_are_valid()
    {
        // A constraint violation must not be relabelled as a security configuration error just because a
        // custom-view statement shared the command.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var originalFailure = new FakeDbException("duplicate key value", "23505");
        var session = new ScriptedWriteSession(originalFailure);
        var validationExecutor = new StubValidationCommandExecutor();

        var act = async () =>
            await CreateSut(
                    new StubProviderFailureExtractor("23505", "duplicate key value"),
                    validationExecutor
                )
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        (await act.Should().ThrowAsync<DbException>()).Which.Should().BeSameAs(originalFailure);
        validationExecutor.ExecutedCommands.Should().ContainSingle();
    }

    [Test]
    public async Task It_still_reports_a_recognized_custom_view_denial_when_the_emitted_view_conforms()
    {
        // The probe that precedes the denial only reclassifies a broken object. A conforming view leaves the
        // cv1 payload's own answer intact.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateAuth1Failure());
        var validationExecutor = new StubValidationCommandExecutor();

        var resolution = await CreateSut(CustomViewFailureExtractor(0), validationExecutor)
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        FailureOf(resolution).StrategyName.Should().Be("SchoolWithATag");
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_reports_an_invalid_view_rather_than_the_denial_its_own_no_match_payload_carries()
    {
        // A non-view table at auth.{StrategyName} with a compatible DocumentId answers the membership SQL, so
        // a row it does not contain raises the ordinary cv1 no-match — the same payload a conforming view
        // raises. Without probing before the mapping, that object's misconfiguration is served as a 403
        // instead of the documented urn:ed-fi:api:system 500.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateAuth1Failure());
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("invalid custom authorization view DocumentId contract", "P0001")
        );

        var act = async () =>
            await CreateSut(CustomViewFailureExtractor(0), validationExecutor)
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
    }

    [Test]
    public async Task It_probes_no_view_the_denying_check_preempted()
    {
        // The early view denies, so the command aborted before the namespace check and before the view
        // configured after it. Probing that later view would report its contract failure ahead of a namespace
        // answer that precedes it — the ordering the two separate runs exist to preserve.
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0), ("SchoolWithALateTag", 2)),
            withNamespace: true
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());
        var validationExecutor = new StubValidationCommandExecutor();

        var resolution = await CreateSut(CustomViewFailureExtractor(0), validationExecutor)
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        FailureOf(resolution).StrategyName.Should().Be("SchoolWithAnEarlyTag");
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithAnEarlyTag")
            .And.NotContain("SchoolWithALateTag");
    }

    [TestCase(0, false)]
    [TestCase(7, false)]
    [TestCase(0, true)]
    [TestCase(7, true)]
    public async Task It_reports_an_invalid_view_configured_before_the_namespace_check_that_denied(
        int payloadIndex,
        bool dmlMode
    )
    {
        // The namespace denial is a recognized answer from another family, but the view configured before it
        // already ran: a table masquerading as auth.{StrategyName} satisfies the membership SQL and lets the
        // batch reach the namespace statement. Its urn:ed-fi:api:system 500 is owed from the earlier
        // configured position, so the namespace 403 cannot be the caller's answer.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0)), withNamespace: true);
        var session = new ScriptedWriteSession(CreateAuth1Failure());
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("missing authorization view", "42P01")
        );

        var act = async () =>
            await CreateSut(NamespaceFailureExtractor(payloadIndex), validationExecutor)
                .ResolveAsync(
                    request,
                    dmlMode ? CreateChangedMergeResult(request) : CreateMergeResult(request),
                    dmlMode
                        ? RelationalWriteSecondCommandMode.Dml
                        : RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithAnEarlyTag");
    }

    [TestCase(0)]
    [TestCase(7)]
    public async Task It_retains_the_namespace_result_when_the_view_configured_before_it_conforms(
        int payloadIndex
    )
    {
        // The probe that precedes the namespace answer only reclassifies a broken object. A conforming view
        // leaves the namespace payload's own denial intact.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0)), withNamespace: true);
        var session = new ScriptedWriteSession(CreateAuth1Failure());
        var validationExecutor = new StubValidationCommandExecutor();

        var resolution = await CreateSut(NamespaceFailureExtractor(payloadIndex), validationExecutor)
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        var result = resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result;
        if (payloadIndex == 0)
        {
            result.Should().BeOfType<UpdateResult.UpdateFailureNamespaceNotAuthorized>();
        }
        else
        {
            result.Should().BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
        }
        resolution.PersistResult.Should().BeNull();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithAnEarlyTag");
    }

    [Test]
    public async Task It_does_not_probe_a_view_configured_after_the_namespace_check_that_denied()
    {
        // The command aborts at its first AUTH1, so a run emitted behind the namespace statement never
        // executed. Probing that view would report its contract failure ahead of the namespace answer
        // configured before it.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithALateTag", 2)), withNamespace: true);
        var session = new ScriptedWriteSession(CreateAuth1Failure());
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("missing authorization view", "42P01")
        );

        var resolution = await CreateSut(NamespaceFailureExtractor(), validationExecutor)
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureNamespaceNotAuthorized>();
        validationExecutor.ExecutedCommands.Should().BeEmpty();
    }

    [Test]
    public async Task It_reports_an_invalid_emitted_view_before_the_relationship_check_that_denied()
    {
        // The relationship statement is emitted last, so every view the command carried ran ahead of it. A
        // broken object among them owes its 500 before this denial, exactly as it does before a namespace one.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)), withRelationship: true);
        var session = new ScriptedWriteSession(new FakeDbException("AUTH1", "AUTH1"));
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("missing authorization view", "42P01")
        );

        var act = async () =>
            await CreateSut(RelationshipFailureExtractor(), validationExecutor)
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_still_reports_the_relationship_denial_when_the_emitted_view_conforms()
    {
        // The mirror: a conforming view leaves the relationship payload's own denial intact.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)), withRelationship: true);
        var session = new ScriptedWriteSession(new FakeDbException("AUTH1", "AUTH1"));
        var validationExecutor = new StubValidationCommandExecutor();

        var act = async () =>
            await CreateSut(RelationshipFailureExtractor(), validationExecutor)
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<RelationalWriteRelationshipAuthorizationNotAuthorizedException>();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithATag");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_retains_a_relationship_denial_when_no_custom_view_was_emitted(bool dmlMode)
    {
        var request = CreateRequest(CreateProposedOnlyPlan(), withRelationship: true);
        var session = new ScriptedWriteSession(new FakeDbException("AUTH1", "AUTH1"));
        var validationExecutor = new StubValidationCommandExecutor();

        var act = async () =>
            await CreateSut(RelationshipFailureExtractor(), validationExecutor)
                .ResolveAsync(
                    request,
                    dmlMode ? CreateChangedMergeResult(request) : CreateMergeResult(request),
                    dmlMode
                        ? RelationalWriteSecondCommandMode.Dml
                        : RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<RelationalWriteRelationshipAuthorizationNotAuthorizedException>();
        validationExecutor.ExecutedCommands.Should().BeEmpty();
        session.Commands.Should().ContainSingle();
    }

    [Test]
    public async Task It_emits_the_proposed_custom_view_check_before_the_document_and_resource_dml()
    {
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(
            CreateDmlReader(Authorized(), Sentinel(1), PersistObservation(77L))
        );

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateChangedMergeResult(request),
                RelationalWriteSecondCommandMode.Dml,
                session
            );

        resolution.ImmediateResult.Should().BeNull();
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        var checkPosition = commandText.IndexOf("SchoolWithATag", StringComparison.Ordinal);
        var updatePosition = commandText.IndexOf(
            "update edfi.\"School\"",
            StringComparison.OrdinalIgnoreCase
        );

        checkPosition.Should().BePositive();
        updatePosition.Should().BePositive();
        checkPosition.Should().BeLessThan(updatePosition);
    }

    [Test]
    public async Task It_returns_the_proposed_custom_view_denial_before_binding_a_value_wider_than_its_column()
    {
        // Custom view only: a namespace or relationship check would send the checks ahead on its own.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)), dialect: SqlDialect.Mssql);
        var session = new ScriptedWriteSession(CreateAuth1Failure()) { Dialect = SqlDialect.Mssql };
        // SQL Server carries the payload in the message of the error the statement raises.
        var payload = CustomViewAuthorizationAuth1FailurePayloadCodec.Encode(
            new CustomViewAuthorizationAuth1FailurePayload(
                0,
                CustomViewAuthorizationAuth1FailureKind.NoMatchingCustomViewRow
            )
        );

        var resolution = await CreateSut(new StubProviderFailureExtractor("50000", $"AUTH1 - {payload}"))
            .ResolveAsync(
                request,
                CreateChangedMergeResult(request, WiderThanNameColumn),
                RelationalWriteSecondCommandMode.Dml,
                session
            );

        // Co-batched, SQL Server binding would refuse the name (a 500) before the check ran. On its own, the
        // check denies and no DML is sent.
        FailureOf(resolution).FailureKind.Should().Be(CustomViewAuthorizationFailureKind.NoMatchingRow);
        resolution.PersistResult.Should().BeNull();
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        commandText.Should().Contain("SchoolWithATag");
        commandText.Should().NotContainEquivalentOf("update edfi.\"School\"");
    }

    [Test]
    public async Task It_issues_no_dml_when_a_custom_view_run_placed_in_an_earlier_command_denies()
    {
        // A budget of three fits the root row's own parameters but not the check alongside them, so the check
        // becomes its own earlier command. Its denial has to stop the write before any row is touched.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(
                CustomViewFailureExtractor(0),
                commandBudget: new RelationalCommandBudget(3, 1000)
            )
            .ResolveAsync(
                request,
                CreateChangedMergeResult(request),
                RelationalWriteSecondCommandMode.Dml,
                session
            );

        FailureOf(resolution).StrategyName.Should().Be("SchoolWithATag");
        resolution.PersistResult.Should().BeNull();
        session.Commands.Should().ContainSingle();
        session
            .Commands[0]
            .CommandText.Should()
            .NotContainEquivalentOf("update edfi.\"School\"")
            .And.NotContainEquivalentOf("insert into edfi.\"School\"");
    }

    [Test]
    public async Task It_reports_an_invalid_view_behind_a_run_that_answered_without_failing()
    {
        // The run authorized, which is exactly what a table masquerading as auth.{StrategyName} does: it satisfies
        // the membership SQL and raises nothing, so no failure path ever probes it. Validating the emitted run
        // once the command has answered is what turns that into the documented 500 — and the write it shared the
        // transaction with is not committed.
        var request = CreateRequest(CreateProposedOnlyPlan(("SchoolWithATag", 0)));
        var session = new ScriptedWriteSession(CreateReader(CreateAuthorizedTable()));
        var validationExecutor = new StubValidationCommandExecutor(
            new FakeDbException("invalid custom authorization view DocumentId contract", "P0001")
        );

        var act = async () =>
            await CreateSut(customViewValidationCommandExecutor: validationExecutor)
                .ResolveAsync(
                    request,
                    CreateMergeResult(request),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    session
                );

        await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        validationExecutor
            .ExecutedCommands.Should()
            .ContainSingle()
            .Subject.CommandText.Should()
            .Contain("SchoolWithATag");
    }

    [Test]
    public async Task It_runs_both_sql_backed_checks_around_a_self_basis_check_configured_between_them()
    {
        // The self-basis check is settled in C# against its stored pair, so it emits no statement and the run
        // carries request-wide indexes 1 and 3. Both SQL-backed checks still have to run, in configured order:
        // requiring the run's indexes to be consecutive failed a valid configuration before authorization.
        var request = CreateRequest(CreateSelfBasisBetweenProposedPlan());
        var session = new ScriptedWriteSession(
            CreateReader(CreateAuthorizedTable(), CreateAuthorizedTable())
        );

        var resolution = await CreateSut()
            .ResolveAsync(
                request,
                CreateMergeResult(request),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        resolution.ImmediateResult.Should().BeNull();
        var commandText = session.Commands.Should().ContainSingle().Subject.CommandText;
        commandText
            .IndexOf("cv1|1|", StringComparison.Ordinal)
            .Should()
            .BePositive()
            .And.BeLessThan(commandText.IndexOf("cv1|3|", StringComparison.Ordinal));
        // The self-basis check owns index 2 and answers outside SQL, so no statement reports it.
        commandText.Should().NotContain("cv1|2|").And.NotContain("SchoolWithASelfTag");
    }

    [TestCase(0, "SchoolWithAnEarlyTag", true, CustomViewAuthorizationFailureKind.NoMatchingRow, true)]
    [TestCase(1, "SchoolWithALateTag", true, CustomViewAuthorizationFailureKind.NoMatchingRow, true)]
    [TestCase(
        0,
        "SchoolWithAnEarlyTag",
        false,
        CustomViewAuthorizationFailureKind.ProposedValueMissing,
        true
    )]
    [TestCase(1, "SchoolWithALateTag", false, CustomViewAuthorizationFailureKind.ProposedValueMissing, true)]
    [TestCase(0, "SchoolWithAnEarlyTag", true, CustomViewAuthorizationFailureKind.NoMatchingRow, false)]
    [TestCase(1, "SchoolWithALateTag", true, CustomViewAuthorizationFailureKind.NoMatchingRow, false)]
    [TestCase(
        0,
        "SchoolWithAnEarlyTag",
        false,
        CustomViewAuthorizationFailureKind.ProposedValueMissing,
        false
    )]
    [TestCase(1, "SchoolWithALateTag", false, CustomViewAuthorizationFailureKind.ProposedValueMissing, false)]
    public async Task It_corrects_a_deferred_basis_before_and_after_namespace(
        int deniedCheckIndex,
        string deniedStrategyName,
        bool schoolReferenceWasDeferred,
        CustomViewAuthorizationFailureKind expectedFailureKind,
        bool dmlMode
    )
    {
        // The two runs straddle the namespace check in one command; the denying run's own runtime values are
        // what decide whether its null basis was a submitted reference that could not be resolved.
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0), ("SchoolWithALateTag", 2)),
            withNamespace: true,
            schoolReferenceBasis: true
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(
                CustomViewFailureExtractor(
                    deniedCheckIndex,
                    CustomViewAuthorizationAuth1FailureKind.ProposedBasisValueMissing
                )
            )
            .ResolveAsync(
                request,
                CreateNullBasisMergeResult(request, schoolReferenceWasDeferred, changed: dmlMode),
                dmlMode
                    ? RelationalWriteSecondCommandMode.Dml
                    : RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        var failure = FailureOf(resolution);
        failure.FailureKind.Should().Be(expectedFailureKind);
        failure.EmittedAuth1Index.Should().Be(deniedCheckIndex);
        failure.StrategyName.Should().Be(deniedStrategyName);
        failure.ReadableSecurableElements.Should().Equal($"{deniedStrategyName}Element");
        failure.Hint.Should().Be($"You may need a {deniedStrategyName} hint.");
        session.Commands.Should().ContainSingle().Which.CommandText.Should().Contain("namespacePrefixes");
    }

    [Test]
    public async Task It_keeps_runtime_provenance_in_a_budget_split_command()
    {
        // A budget of three places the check in its own command ahead of the DML, so the denial is mapped
        // from that command's recorded run rather than from a co-batched one.
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithATag", 0)),
            schoolReferenceBasis: true
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(
                CustomViewFailureExtractor(
                    0,
                    CustomViewAuthorizationAuth1FailureKind.ProposedBasisValueMissing
                ),
                commandBudget: new RelationalCommandBudget(3, 1000)
            )
            .ResolveAsync(
                request,
                CreateNullBasisMergeResult(request, schoolReferenceWasDeferred: true, changed: true),
                RelationalWriteSecondCommandMode.Dml,
                session
            );

        FailureOf(resolution).FailureKind.Should().Be(CustomViewAuthorizationFailureKind.NoMatchingRow);
        resolution.PersistResult.Should().BeNull();
        session.Commands.Should().ContainSingle();
        session.Commands[0].CommandText.Should().NotContainEquivalentOf("update edfi.\"School\"");
    }

    [Test]
    public async Task It_keeps_runtime_provenance_in_a_custom_view_only_run()
    {
        // The namespace plan cannot be reconciled, so the view configured before it runs as a command of its
        // own and its denial still sees that run's provenance.
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithAnEarlyTag", 0)),
            withNamespace: true,
            namespaceColumn: new DbColumnName("NotANamespaceColumn"),
            schoolReferenceBasis: true
        );
        var session = new ScriptedWriteSession(CreateAuth1Failure());

        var resolution = await CreateSut(
                CustomViewFailureExtractor(
                    0,
                    CustomViewAuthorizationAuth1FailureKind.ProposedBasisValueMissing
                )
            )
            .ResolveAsync(
                request,
                CreateNullBasisMergeResult(request, schoolReferenceWasDeferred: true),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                session
            );

        FailureOf(resolution).FailureKind.Should().Be(CustomViewAuthorizationFailureKind.NoMatchingRow);
        session.Commands.Should().ContainSingle().Which.CommandText.Should().NotContain("namespacePrefixes");
    }

    [Test]
    public async Task It_keeps_invalid_view_and_malformed_payload_outcomes_ahead_of_correction()
    {
        var request = CreateRequest(
            CreateProposedOnlyPlan(("SchoolWithATag", 0)),
            schoolReferenceBasis: true
        );
        var invalidViewExecutor = new StubValidationCommandExecutor(
            new FakeDbException("invalid custom authorization view DocumentId contract", "P0001")
        );

        var invalidView = async () =>
            await CreateSut(
                    CustomViewFailureExtractor(
                        0,
                        CustomViewAuthorizationAuth1FailureKind.ProposedBasisValueMissing
                    ),
                    invalidViewExecutor
                )
                .ResolveAsync(
                    request,
                    CreateNullBasisMergeResult(request, schoolReferenceWasDeferred: true),
                    RelationalWriteSecondCommandMode.AuthorizationOnly,
                    new ScriptedWriteSession(CreateAuth1Failure())
                );

        await invalidView.Should().ThrowAsync<CustomViewAuthorizationValidationException>();

        var unmappable = await CreateSut(
                CustomViewFailureExtractor(
                    7,
                    CustomViewAuthorizationAuth1FailureKind.ProposedBasisValueMissing
                )
            )
            .ResolveAsync(
                request,
                CreateNullBasisMergeResult(request, schoolReferenceWasDeferred: true),
                RelationalWriteSecondCommandMode.AuthorizationOnly,
                new ScriptedWriteSession(CreateAuth1Failure())
            );

        unmappable
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureSecurityConfiguration>();
    }

    private static CustomViewAuthorizationFailure FailureOf(
        RelationalWriteSecondCommandResolution resolution
    ) =>
        resolution
            .ImmediateResult.Should()
            .BeOfType<RelationalWriteExecutorResult.Update>()
            .Which.Result.Should()
            .BeOfType<UpdateResult.UpdateFailureCustomViewNotAuthorized>()
            .Subject.CustomViewFailure;

    private static SingleRecordCustomViewAuthorizationCheckSpec Check(
        int index,
        CustomViewAuthorizationCheckValueSource valueSource,
        string strategyName,
        int rawConfiguredIndex,
        CustomViewAuthorizationCheckTarget target
    ) =>
        new(
            new ConfiguredAuthorizationStrategy(strategyName, rawConfiguredIndex),
            index,
            valueSource,
            new DbTableName(new DbSchemaName("auth"), strategyName),
            new DbColumnName("DocumentId"),
            [new ColumnPathStep(RootTable, new DbColumnName("DocumentId"), null, null)],
            target,
            new QualifiedResourceName("Ed-Fi", "School"),
            [$"{strategyName}Element"],
            $"You may need a {strategyName} hint."
        );

    /// <summary>
    /// The planner seeds one parameter name per check index, so a run carrying two proposed checks needs two
    /// distinct seeds — a single command cannot bind one name to two values.
    /// </summary>
    private static CustomViewAuthorizationCheckTarget ProposedTarget(
        DbColumnName basisColumn,
        string parameterSeed = "cvBasis"
    ) =>
        new CustomViewAuthorizationCheckTarget.Proposed(
            RootTable,
            new CustomViewAuthorizationProposedValueBinding(
                RootTable,
                basisColumn,
                basisColumn.Value,
                parameterSeed
            )
        );

    /// <summary>A PUT plan: the stored check first, then its proposed pair, indexed request-wide.</summary>
    private static RelationalCustomViewAuthorization CreateStoredAndProposedPlan(
        string strategyName,
        int storedIndex
    ) =>
        new([
            Check(
                storedIndex,
                CustomViewAuthorizationCheckValueSource.Stored,
                strategyName,
                0,
                new CustomViewAuthorizationCheckTarget.Stored(RootTable, new DbColumnName("DocumentId"))
            ),
            Check(
                storedIndex + 1,
                CustomViewAuthorizationCheckValueSource.Proposed,
                strategyName,
                0,
                ProposedTarget(BasisColumn)
            ),
        ]);

    private static RelationalCustomViewAuthorization CreateProposedOnlyPlan(
        params (string StrategyName, int RawConfiguredIndex)[] strategies
    ) => CreateProposedOnlyPlanOn(BasisColumn, strategies);

    private static RelationalCustomViewAuthorization CreateProposedOnlyPlanOn(
        DbColumnName basisColumn,
        params (string StrategyName, int RawConfiguredIndex)[] strategies
    ) =>
        new([
            .. strategies.Select(
                (strategy, index) =>
                    Check(
                        index,
                        CustomViewAuthorizationCheckValueSource.Proposed,
                        strategy.StrategyName,
                        strategy.RawConfiguredIndex,
                        ProposedTarget(basisColumn)
                    )
            ),
        ]);

    /// <summary>
    /// The first strategy is the self-basis one; any others are ordinary proposed checks, so the fixture can
    /// place a decidable view before or after the self-basis position.
    /// </summary>
    private static RelationalCustomViewAuthorization CreateSelfBasisPlan(
        params (string StrategyName, int RawConfiguredIndex)[] strategies
    ) =>
        new([
            .. strategies.Select(
                (strategy, index) =>
                    Check(
                        index,
                        CustomViewAuthorizationCheckValueSource.Proposed,
                        strategy.StrategyName,
                        strategy.RawConfiguredIndex,
                        index == 0
                            ? new CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable(RootTable)
                            : ProposedTarget(BasisColumn)
                    )
            ),
        ]);

    /// <summary>
    /// A PUT plan whose self-basis proposed check is configured between two SQL-backed ones, with the stored
    /// pair that settles it. The emitted run therefore skips the index the self-basis check holds.
    /// </summary>
    private static RelationalCustomViewAuthorization CreateSelfBasisBetweenProposedPlan() =>
        new([
            Check(
                0,
                CustomViewAuthorizationCheckValueSource.Stored,
                "SchoolWithASelfTag",
                1,
                new CustomViewAuthorizationCheckTarget.Stored(RootTable, new DbColumnName("DocumentId"))
            ),
            Check(
                1,
                CustomViewAuthorizationCheckValueSource.Proposed,
                "SchoolWithAnEarlyTag",
                0,
                ProposedTarget(BasisColumn, "cvBasisEarly")
            ),
            Check(
                2,
                CustomViewAuthorizationCheckValueSource.Proposed,
                "SchoolWithASelfTag",
                1,
                new CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable(RootTable)
            ),
            Check(
                3,
                CustomViewAuthorizationCheckValueSource.Proposed,
                "SchoolWithALateTag",
                2,
                ProposedTarget(BasisColumn, "cvBasisLate")
            ),
        ]);

    private static RelationalCustomViewAuthorization CreateSelfBasisPlanWithStoredPair(string strategyName) =>
        new([
            Check(
                0,
                CustomViewAuthorizationCheckValueSource.Stored,
                strategyName,
                0,
                new CustomViewAuthorizationCheckTarget.Stored(RootTable, new DbColumnName("DocumentId"))
            ),
            Check(
                1,
                CustomViewAuthorizationCheckValueSource.Proposed,
                strategyName,
                0,
                new CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable(RootTable)
            ),
        ]);

    private static CompositeRelationalWriteSecondCommand CreateSut(
        IRelationshipAuthorizationProviderFailureExtractor? providerFailureExtractor = null,
        IRelationalCommandExecutor? customViewValidationCommandExecutor = null,
        RelationalCommandBudget? commandBudget = null
    ) =>
        new(
            relationalParameterConfigurator: null,
            providerFailureExtractor,
            commandBudget: commandBudget,
            customViewValidationCommandExecutor: customViewValidationCommandExecutor
        );

    private static StubProviderFailureExtractor CustomViewFailureExtractor(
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

    private static StubProviderFailureExtractor NamespaceFailureExtractor(int index = 0) =>
        new(
            NamespaceAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
            NamespaceAuthorizationAuth1FailurePayloadCodec.Encode(
                new NamespaceAuthorizationAuth1FailurePayload(
                    index,
                    NamespaceAuthorizationAuth1FailureKind.ProposedNamespaceMissing
                )
            )
        );

    private static StubProviderFailureExtractor RelationshipFailureExtractor() =>
        new(
            "AUTH1",
            RelationshipAuthorizationAuth1FailurePayloadCodec.Encode(
                new RelationshipAuthorizationAuth1FailurePayload(
                    RelationalWriteExecutorResults.GetRelationshipAuthorizationAuth1Index(
                        RelationalWriteOperationKind.Put
                    ),
                    [
                        new RelationshipAuthorizationAuth1SubjectFailure(
                            0,
                            0,
                            RelationshipAuthorizationAuth1SubjectFailureKind.NoRelationship
                        ),
                    ]
                )
            )
        );

    private static RelationalWriteExecutorRequest CreateRequest(
        RelationalCustomViewAuthorization customViewAuthorization,
        bool withNamespace = false,
        bool resolveToCreate = false,
        DbColumnName? basisColumn = null,
        DbColumnName? namespaceColumn = null,
        bool withRelationship = false,
        bool schoolReferenceBasis = false,
        SqlDialect dialect = SqlDialect.Pgsql
    )
    {
        var rootPlan = Given_Default_Relational_Write_Executor.CreateRootPlan();
        var resourceModel = Given_Default_Relational_Write_Executor.CreateRelationalResourceModel(
            rootPlan.TableModel
        );

        if (schoolReferenceBasis)
        {
            (rootPlan, resourceModel) = WithSchoolReferenceBasis(rootPlan, resourceModel);
        }

        var writePlan = new ResourceWritePlan(resourceModel, [rootPlan]);
        var mappingSet = Given_Default_Relational_Write_Executor.CreateMappingSet(
            resourceModel,
            [rootPlan],
            dialect
        );
        var input = new RelationalWriteExecutorInput(
            mappingSet,
            resolveToCreate ? RelationalWriteOperationKind.Post : RelationalWriteOperationKind.Put,
            resolveToCreate
                ? new RelationalWriteTargetRequest.Post(
                    new DocumentIdentity([new DocumentIdentityElement(new JsonPath("$.schoolId"), "255901")]),
                    CreatedDocumentUuid
                )
                : new RelationalWriteTargetRequest.Put(ExistingDocumentUuid),
            writePlan,
            Given_Default_Relational_Write_Executor.CreateReadPlan(resourceModel, dialect),
            JsonNode.Parse("""{"schoolId":255901,"name":"uri://ed-fi.org/Survey"}""")!,
            allowIdentityUpdates: false,
            new TraceId("composite-proposed-custom-view-test"),
            new ReferenceResolverRequest(mappingSet, resourceModel.Resource, [], [])
        )
        {
            CustomViewAuthorization = basisColumn is { } unboundBasisColumn
                ? CreateProposedOnlyPlanOn(unboundBasisColumn, ("SchoolWithATag", 0))
                : customViewAuthorization,
        };

        if (withNamespace)
        {
            input = input with
            {
                ProposedNamespaceAuthorization = new RelationalWriteNamespaceAuthorization(
                    [
                        new NamespaceAuthorizationCheckSpec(
                            1,
                            NamespaceAuthorizationCheckValueSource.Proposed,
                            rootPlan.TableModel.Table,
                            namespaceColumn ?? new DbColumnName("Name")
                        ),
                    ],
                    NamespacePrefixParameterizationFactory.Create(
                        dialect,
                        ["uri://ed-fi.org/"],
                        "namespacePrefixes"
                    )
                ),
            };
        }

        if (withRelationship)
        {
            input = input with
            {
                ProposedRelationshipAuthorization =
                    Given_Default_Relational_Write_Executor.CreateProposedSchoolIdRelationshipAuthorization(
                        input,
                        null
                    ),
            };
        }

        return input.Resolve(
            resolveToCreate
                ? new RelationalWriteTargetContext.CreateNew(CreatedDocumentUuid)
                : new RelationalWriteTargetContext.ExistingDocument(345L, ExistingDocumentUuid, 44L)
        );
    }

    private static RelationalWriteMergeResult CreateMergeResult(RelationalWriteExecutorRequest request) =>
        Given_Default_Relational_Write_Executor.CreateMergeResult(
            request.WritePlan.TablePlansInDependencyOrder[0],
            currentSchoolId: 255901,
            mergedSchoolId: 255901,
            currentName: "uri://ed-fi.org/Survey",
            mergedName: "uri://ed-fi.org/Survey"
        );

    /// <summary>A root row whose basis column (SchoolId) is unset, as when the request body omits the reference.</summary>
    private static RelationalWriteMergeResult CreateMergeResultWithMissingSchoolId(
        RelationalWriteExecutorRequest request
    )
    {
        FlattenedWriteValue[] values =
        [
            new FlattenedWriteValue.Literal(345L),
            new FlattenedWriteValue.Literal(DBNull.Value),
            new FlattenedWriteValue.Literal("uri://ed-fi.org/Survey"),
        ];
        RelationalWriteMergedTableRow row = new(values, values);

        return new(
            [
                new RelationalWriteMergedTableState(
                    request.WritePlan.TablePlansInDependencyOrder[0],
                    [row],
                    [row]
                ),
            ],
            supportsGuardedNoOp: true
        );
    }

    private const string SchoolReferencePath = "$.schoolReference";

    /// <summary>
    /// Rebinds the basis column as the root <c>schoolReference</c> document FK, so a null finalized basis is
    /// either an omitted reference or a submitted one whose missing-document failure was deferred.
    /// </summary>
    private static (TableWritePlan RootPlan, RelationalResourceModel ResourceModel) WithSchoolReferenceBasis(
        TableWritePlan rootPlan,
        RelationalResourceModel resourceModel
    ) =>
        (
            rootPlan with
            {
                ColumnBindings =
                [
                    rootPlan.ColumnBindings[0],
                    rootPlan.ColumnBindings[1] with
                    {
                        Source = new WriteValueSource.DocumentReference(0),
                    },
                    rootPlan.ColumnBindings[2],
                ],
            },
            resourceModel with
            {
                DocumentReferenceBindings =
                [
                    new DocumentReferenceBinding(
                        IsIdentityComponent: false,
                        new JsonPathExpression(
                            SchoolReferencePath,
                            [new JsonPathSegment.Property("schoolReference")]
                        ),
                        RootTable,
                        BasisColumn,
                        new QualifiedResourceName("Ed-Fi", "School"),
                        []
                    ),
                ],
            }
        );

    /// <summary>
    /// A root row whose basis is null, with the school reference recorded as deferred when it was submitted
    /// but could not be resolved. <paramref name="changed"/> also changes the stored name, so DML mode has a
    /// row to write.
    /// </summary>
    private static RelationalWriteMergeResult CreateNullBasisMergeResult(
        RelationalWriteExecutorRequest request,
        bool schoolReferenceWasDeferred,
        bool changed = false
    )
    {
        FlattenedWriteValue[] currentValues =
        [
            new FlattenedWriteValue.Literal(345L),
            new FlattenedWriteValue.Literal(255901),
            new FlattenedWriteValue.Literal("uri://ed-fi.org/Survey"),
        ];
        FlattenedWriteValue[] mergedValues =
        [
            new FlattenedWriteValue.Literal(345L),
            new FlattenedWriteValue.Literal(null),
            new FlattenedWriteValue.Literal(changed ? "uri://ed-fi.org/Renamed" : "uri://ed-fi.org/Survey"),
        ];

        return new(
            [
                new RelationalWriteMergedTableState(
                    request.WritePlan.TablePlansInDependencyOrder[0],
                    [new RelationalWriteMergedTableRow(currentValues, currentValues)],
                    [new RelationalWriteMergedTableRow(mergedValues, mergedValues)]
                ),
            ],
            supportsGuardedNoOp: true
        )
        {
            DeferredMissingDocumentReferencePaths = new HashSet<string>(
                schoolReferenceWasDeferred ? [SchoolReferencePath] : [],
                StringComparer.Ordinal
            ),
        };
    }

    private static FakeDbException CreateAuth1Failure() => new("custom view denial", "P0001");

    /// <summary>A root row whose merged Name differs from the stored one, so DML mode has a row to write.</summary>
    private static RelationalWriteMergeResult CreateChangedMergeResult(
        RelationalWriteExecutorRequest request,
        string mergedName = "uri://ed-fi.org/Renamed"
    ) =>
        Given_Default_Relational_Write_Executor.CreateMergeResult(
            request.WritePlan.TablePlansInDependencyOrder[0],
            currentSchoolId: 255901,
            mergedSchoolId: 255901,
            currentName: "uri://ed-fi.org/Survey",
            mergedName: mergedName
        );

    /// <summary>
    /// 38 emoji: within the root Name column's maxLength of 75 in text elements, but 76 UTF-16 code units,
    /// one wider than the column on SQL Server.
    /// </summary>
    private static readonly string WiderThanNameColumn = string.Concat(
        Enumerable.Repeat(char.ConvertFromUtf32(0x1F600), 38)
    );

    private static DbDataReader CreateDmlReader(params IReadOnlyList<object?[]>[] resultSets) =>
        new ScriptedDbDataReader(
            resultSets,
            [.. resultSets.Select(static resultSet => ColumnNamesFor(resultSet))]
        );

    private static string[] ColumnNamesFor(IReadOnlyList<object?[]> resultSet) =>
        resultSet.FirstOrDefault()?.Length == 2
            ? ["ContentVersion", "DocumentCacheEnqueueOutcome"]
            : ["AuthorizationResult"];

    private static IReadOnlyList<object?[]> Authorized() =>
        [
            [1],
        ];

    private static IReadOnlyList<object?[]> Sentinel(int ordinal) =>
        [
            [ordinal],
        ];

    private static IReadOnlyList<object?[]> PersistObservation(long contentVersion) =>
        [
            [(object)contentVersion, (int)DocumentCacheEnqueueOutcome.NoWorkQueued],
        ];

    /// <summary>
    /// Stands in for the fresh-connection executor the validation probe uses, recording what it was asked to
    /// run and optionally failing the way a missing view would.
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

    private static DbDataReader CreateReader(params DataTable[] tables) => new DataTableReader(tables);

    private static DataTable CreateAuthorizedTable()
    {
        var table = new DataTable();
        table.Columns.Add("AuthorizationResult", typeof(int));
        table.Rows.Add(1);

        return table;
    }

    private sealed class StubProviderFailureExtractor(string? providerErrorCode, string providerMessage)
        : IRelationshipAuthorizationProviderFailureExtractor
    {
        public RelationshipAuthorizationProviderFailure Extract(DbException exception)
        {
            ArgumentNullException.ThrowIfNull(exception);

            return new RelationshipAuthorizationProviderFailure(providerErrorCode, providerMessage);
        }
    }

    private sealed class FakeDbException(string message, string sqlState) : DbException(message)
    {
        public override string SqlState => sqlState;
    }
}
