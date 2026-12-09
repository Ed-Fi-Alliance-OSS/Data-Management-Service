// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Exercises Core's handling of repeated cursor parameters through HTTP. Query validation follows
/// database fingerprint resolution, so this provider-neutral behavior is tested with a PostgreSQL lease.
/// </summary>
public sealed class Given_Postgresql_CursorParameterCanonicalization : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52;

    [Test]
    public Task It_selects_the_validation_phase_from_the_last_case_variant_value() =>
        CursorParameterCanonicalizationScenario.It_selects_the_validation_phase_from_the_last_case_variant_value(
            Harness
        );

    [Test]
    public Task It_validates_the_last_case_variant_value_within_a_phase() =>
        CursorParameterCanonicalizationScenario.It_validates_the_last_case_variant_value_within_a_phase(
            Harness
        );
}
