// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Profiled updates of a StudentAssessment whose profile hides a required member of a nested score
/// result, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_NestedHiddenRequiredMemberProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Tpdm;

    [Test]
    public Task It_keeps_the_hidden_required_datatype_of_a_matched_nested_score_result() =>
        NestedHiddenRequiredMemberProfileScenario.It_keeps_the_hidden_required_datatype_of_a_matched_nested_score_result(
            Harness
        );

    [Test]
    public Task It_refuses_a_nested_score_result_an_update_adds_under_a_stored_objective_assessment() =>
        NestedHiddenRequiredMemberProfileScenario.It_refuses_a_nested_score_result_an_update_adds_under_a_stored_objective_assessment(
            Harness
        );

    [Test]
    public Task It_refuses_a_nested_score_result_under_an_objective_assessment_an_update_adds() =>
        NestedHiddenRequiredMemberProfileScenario.It_refuses_a_nested_score_result_under_an_objective_assessment_an_update_adds(
            Harness
        );

    [Test]
    public Task It_adds_an_objective_assessment_without_score_results() =>
        NestedHiddenRequiredMemberProfileScenario.It_adds_an_objective_assessment_without_score_results(
            Harness
        );
}
