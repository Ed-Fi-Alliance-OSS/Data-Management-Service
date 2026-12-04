// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Tests.Integration.Doubles;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Requests that name a profile rejected at load time, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_RejectedProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Tpdm;

    // Change Queries are gated on ReadChanges, so a Change Query this fixture serves needs it.
    protected override IClaimSetProvider CreateClaimSetProvider(FixtureContext fixture) =>
        new AllowAllClaimSetProvider(fixture, grantReadChanges: true);

    [Test]
    public Task It_refuses_requests_naming_the_rejected_profile_and_changes_nothing() =>
        RejectedProfileScenario.It_refuses_requests_naming_the_rejected_profile_and_changes_nothing(Harness);

    [Test]
    public Task It_still_answers_an_unknown_profile_as_not_supported() =>
        RejectedProfileScenario.It_still_answers_an_unknown_profile_as_not_supported(Harness);

    [Test]
    public Task It_checks_the_profile_named_by_a_change_query_without_applying_it() =>
        RejectedProfileScenario.It_checks_the_profile_named_by_a_change_query_without_applying_it(Harness);

    [Test]
    public Task It_checks_a_profile_listed_after_standard_json_in_accept() =>
        RejectedProfileScenario.It_checks_a_profile_listed_after_standard_json_in_accept(Harness);

    [Test]
    public Task It_ignores_a_rejected_profile_with_quality_zero_in_accept() =>
        RejectedProfileScenario.It_ignores_a_rejected_profile_with_quality_zero_in_accept(Harness);
}
