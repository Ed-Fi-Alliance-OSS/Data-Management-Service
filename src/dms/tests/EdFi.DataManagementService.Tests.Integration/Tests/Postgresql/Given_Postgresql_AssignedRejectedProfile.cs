// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Requests from a client assigned a profile rejected at load time, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_AssignedRejectedProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Tpdm;

    protected override IReadOnlyList<string> AssignedProfileNames =>
        [RejectedProfileScenario.RejectedProfileName];

    [Test]
    public Task It_refuses_every_request_from_a_client_assigned_the_rejected_profile() =>
        RejectedProfileScenario.It_refuses_every_request_from_a_client_assigned_the_rejected_profile(Harness);
}
