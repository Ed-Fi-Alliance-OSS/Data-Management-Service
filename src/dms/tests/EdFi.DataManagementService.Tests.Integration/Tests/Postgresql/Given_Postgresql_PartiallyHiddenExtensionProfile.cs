// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Profiled updates that send a Sample extension whose profile hides part of it, through the HTTP
/// surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_PartiallyHiddenExtensionProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Sample;

    [Test]
    public Task It_updates_the_contact_extension_and_keeps_its_hidden_lucky_number() =>
        PartiallyHiddenExtensionProfileScenario.It_updates_the_contact_extension_and_keeps_its_hidden_lucky_number(
            Harness
        );

    [Test]
    public Task It_keeps_only_the_hidden_lucky_number_when_an_update_omits_the_contact_extension() =>
        PartiallyHiddenExtensionProfileScenario.It_keeps_only_the_hidden_lucky_number_when_an_update_omits_the_contact_extension(
            Harness
        );

    [Test]
    public Task It_updates_the_address_extension_and_keeps_its_hidden_complex() =>
        PartiallyHiddenExtensionProfileScenario.It_updates_the_address_extension_and_keeps_its_hidden_complex(
            Harness
        );

    [Test]
    public Task It_keeps_the_required_address_extension_members_beside_its_hidden_complex_when_an_update_omits_the_extension() =>
        PartiallyHiddenExtensionProfileScenario.It_keeps_the_required_address_extension_members_beside_its_hidden_complex_when_an_update_omits_the_extension(
            Harness
        );

    [Test]
    public Task It_updates_an_address_extension_sent_without_its_hidden_required_school_districts() =>
        PartiallyHiddenExtensionProfileScenario.It_updates_an_address_extension_sent_without_its_hidden_required_school_districts(
            Harness
        );

    [Test]
    public Task It_keeps_a_term_the_filter_hides_while_an_update_adds_a_term_it_shows() =>
        PartiallyHiddenExtensionProfileScenario.It_keeps_a_term_the_filter_hides_while_an_update_adds_a_term_it_shows(
            Harness
        );

    [Test]
    public Task It_refuses_a_term_the_filter_excludes() =>
        PartiallyHiddenExtensionProfileScenario.It_refuses_a_term_the_filter_excludes(Harness);

    [Test]
    public Task It_refuses_an_address_extension_an_update_adds_when_the_profile_hides_its_required_on_bus_route() =>
        PartiallyHiddenExtensionProfileScenario.It_refuses_an_address_extension_an_update_adds_when_the_profile_hides_its_required_on_bus_route(
            Harness
        );

    [Test]
    public Task It_keeps_the_hidden_required_on_bus_route_when_an_update_changes_the_address_extension() =>
        PartiallyHiddenExtensionProfileScenario.It_keeps_the_hidden_required_on_bus_route_when_an_update_changes_the_address_extension(
            Harness
        );

    [Test]
    public Task It_reuses_the_key_only_student_extension_row_when_an_update_supplies_the_extension_again() =>
        PartiallyHiddenExtensionProfileScenario.It_reuses_the_key_only_student_extension_row_when_an_update_supplies_the_extension_again(
            Harness
        );

    [Test]
    public Task It_clears_the_members_the_profiles_hide_through_an_unprofiled_update_that_omits_them() =>
        PartiallyHiddenExtensionProfileScenario.It_clears_the_members_the_profiles_hide_through_an_unprofiled_update_that_omits_them(
            Harness
        );
}
