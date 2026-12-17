// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Profiled updates that omit a collection item keyed by a document reference and a descriptor while
/// the profile hides a sibling item by that descriptor, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_ReferenceAndDescriptorKeyedItemProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileCollectionReferenceAndDescriptorKeyed;

    [Test]
    public Task It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_include_only_filter_hides() =>
        ReferenceAndDescriptorKeyedItemProfileScenario.It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_include_only_filter_hides(
            Harness
        );

    [Test]
    public Task It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_exclude_only_filter_hides() =>
        ReferenceAndDescriptorKeyedItemProfileScenario.It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_exclude_only_filter_hides(
            Harness
        );
}
