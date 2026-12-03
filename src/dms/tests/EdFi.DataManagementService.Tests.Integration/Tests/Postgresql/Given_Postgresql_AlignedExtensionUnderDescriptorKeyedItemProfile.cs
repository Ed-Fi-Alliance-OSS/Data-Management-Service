// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Profiled updates of a Sample Contact address, keyed by descriptors, that has a stored extension
/// row, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_AlignedExtensionUnderDescriptorKeyedItemProfile
    : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Sample;

    [Test]
    public Task It_updates_a_contact_whose_address_has_a_stored_extension() =>
        AlignedExtensionUnderDescriptorKeyedItemProfileScenario.It_updates_a_contact_whose_address_has_a_stored_extension(
            Harness
        );

    [Test]
    public Task It_deletes_the_visible_address_extension_that_an_update_omits() =>
        AlignedExtensionUnderDescriptorKeyedItemProfileScenario.It_deletes_the_visible_address_extension_that_an_update_omits(
            Harness
        );

    [Test]
    public Task It_keeps_the_hidden_school_districts_and_required_on_bus_route_when_an_update_omits_the_extension() =>
        AlignedExtensionUnderDescriptorKeyedItemProfileScenario.It_keeps_the_hidden_school_districts_and_required_on_bus_route_when_an_update_omits_the_extension(
            Harness
        );

    [Test]
    public Task It_adds_a_second_address_with_an_extension_through_the_profile() =>
        AlignedExtensionUnderDescriptorKeyedItemProfileScenario.It_adds_a_second_address_with_an_extension_through_the_profile(
            Harness
        );

    [Test]
    public Task It_deletes_an_omitted_address_and_its_extension_beside_a_kept_address() =>
        AlignedExtensionUnderDescriptorKeyedItemProfileScenario.It_deletes_an_omitted_address_and_its_extension_beside_a_kept_address(
            Harness
        );
}
