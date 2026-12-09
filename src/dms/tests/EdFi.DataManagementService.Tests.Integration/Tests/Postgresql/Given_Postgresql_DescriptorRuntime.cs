// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

public sealed class Given_Postgresql_DescriptorRuntime : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.DescriptorRuntime;

    [Test]
    public Task It_creates_and_reads_a_descriptor() =>
        DescriptorRuntimeScenario.It_creates_and_reads_a_descriptor(Harness);

    [Test]
    public Task It_returns_not_modified_for_a_matching_descriptor_if_none_match() =>
        DescriptorRuntimeScenario.It_returns_not_modified_for_a_matching_descriptor_if_none_match(Harness);

    [Test]
    public Task It_updates_descriptor_non_identity_fields_and_advances_metadata() =>
        DescriptorRuntimeScenario.It_updates_descriptor_non_identity_fields_and_advances_metadata(Harness);

    [Test]
    public Task It_ignores_a_wildcard_if_none_match_on_a_descriptor_put() =>
        DescriptorRuntimeScenario.It_ignores_a_wildcard_if_none_match_on_a_descriptor_put(Harness);

    [Test]
    public Task It_preserves_metadata_for_unchanged_descriptor_put() =>
        DescriptorRuntimeScenario.It_preserves_metadata_for_unchanged_descriptor_put(Harness);

    [Test]
    public Task It_rejects_descriptor_identity_changes() =>
        DescriptorRuntimeScenario.It_rejects_descriptor_identity_changes(Harness);

    [Test]
    public Task It_filters_and_pages_descriptor_queries() =>
        DescriptorRuntimeScenario.It_filters_and_pages_descriptor_queries(Harness);

    [Test]
    public Task It_deletes_a_descriptor() => DescriptorRuntimeScenario.It_deletes_a_descriptor(Harness);

    [Test]
    public Task It_rejects_descriptor_delete_when_referenced() =>
        DescriptorRuntimeScenario.It_rejects_descriptor_delete_when_referenced(Harness);

    [Test]
    public Task It_requires_descriptor_reference_resolution_before_resource_write() =>
        DescriptorRuntimeScenario.It_requires_descriptor_reference_resolution_before_resource_write(Harness);

    [Test]
    public Task It_uses_the_url_id_for_descriptor_puts() =>
        PutBodyIdScenario.It_uses_the_url_id_for_descriptor_puts(Harness);

    [Test]
    public Task It_rejects_nul_in_descriptor_identity_components() =>
        DescriptorRuntimeScenario.It_rejects_nul_in_descriptor_identity_components(Harness);

    [Test]
    public Task It_rejects_nul_in_a_descriptor_reference() =>
        DescriptorRuntimeScenario.It_rejects_nul_in_a_descriptor_reference(Harness);

    [Test]
    public Task It_returns_the_same_write_body_errors_through_core_and_http() =>
        BodyValidationScenario.It_returns_the_same_write_body_errors_through_core_and_http(Harness);

    [Test]
    public Task It_rejects_unpaired_surrogate_escapes_as_malformed_bodies() =>
        DescriptorRuntimeScenario.It_rejects_unpaired_surrogate_escapes_as_malformed_bodies(Harness);
}
