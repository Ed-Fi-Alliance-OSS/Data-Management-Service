// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Profiled updates of an item whose two unified school types the profile shows only one of, through
/// the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_KeyUnifiedHiddenMemberProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    [Test]
    public Task It_refuses_an_update_whose_visible_school_type_disagrees_with_the_hidden_one() =>
        KeyUnifiedHiddenMemberProfileScenario.It_refuses_an_update_whose_visible_school_type_disagrees_with_the_hidden_one(
            Harness
        );

    [Test]
    public Task It_accepts_an_update_whose_visible_school_type_agrees_with_the_hidden_one() =>
        KeyUnifiedHiddenMemberProfileScenario.It_accepts_an_update_whose_visible_school_type_agrees_with_the_hidden_one(
            Harness
        );

    [Test]
    public Task It_keeps_the_hidden_school_type_when_an_update_omits_the_visible_one() =>
        KeyUnifiedHiddenMemberProfileScenario.It_keeps_the_hidden_school_type_when_an_update_omits_the_visible_one(
            Harness
        );

    [Test]
    public Task It_changes_the_visible_school_type_when_the_hidden_one_is_absent() =>
        KeyUnifiedHiddenMemberProfileScenario.It_changes_the_visible_school_type_when_the_hidden_one_is_absent(
            Harness
        );

    [Test]
    public Task It_removes_the_secondary_school_type_through_an_unprofiled_update_that_omits_it() =>
        KeyUnifiedHiddenMemberProfileScenario.It_removes_the_secondary_school_type_through_an_unprofiled_update_that_omits_it(
            Harness
        );
}
