// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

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

    [Test]
    public Task It_refuses_requests_naming_the_rejected_profile_and_changes_nothing() =>
        RejectedProfileScenario.It_refuses_requests_naming_the_rejected_profile_and_changes_nothing(Harness);

    [Test]
    public Task It_still_answers_an_unknown_profile_as_not_supported() =>
        RejectedProfileScenario.It_still_answers_an_unknown_profile_as_not_supported(Harness);
}
