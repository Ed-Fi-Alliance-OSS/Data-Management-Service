// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Mssql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Mssql;

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override bool EnableDocumentCacheReadAcceleration => true;

    protected override bool RecordDocumentCacheReadTelemetry => true;

    protected override string DocumentCacheReadAccelerationDirectFillTimeout => "00:00:05";

    [Test]
    public Task It_serves_cached_get_and_query_for_ordinary_resources() =>
        DocumentCacheReadAccelerationScenario.It_serves_cached_get_and_query_for_ordinary_resources(Harness);

    [Test]
    public Task It_falls_back_relationally_when_cache_row_is_missing_or_stale() =>
        DocumentCacheReadAccelerationScenario.It_falls_back_relationally_when_cache_row_is_missing_or_stale(
            Harness
        );

    [Test]
    public Task It_shapes_cached_profile_and_descriptor_conditional_get() =>
        DocumentCacheReadAccelerationScenario.It_shapes_cached_profile_and_descriptor_conditional_get(
            Harness
        );
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_An_Oversized_Candidate
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;
    protected override bool EnableDocumentCacheReadAcceleration => true;
    protected override bool RecordDocumentCacheReadTelemetry => true;
    protected override string DocumentCacheReadAccelerationDirectFillTimeout => "00:00:05";

    protected override void ConfigureAdditionalServices(IServiceCollection services) =>
        DocumentCacheReadAccelerationScenario.ConfigureOversizedCacheCandidate(services);

    [Test]
    public Task It_serves_the_document_relationally_and_projects_following_work() =>
        DocumentCacheReadAccelerationScenario.It_serves_relationally_and_projects_following_work_when_native_json_is_too_large(
            Harness
        );
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_Invalid_Physical_Marker
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;
    protected override bool EnableDocumentCacheReadAcceleration => true;
    protected override bool RecordDocumentCacheReadTelemetry => true;

    protected override async Task<string> LeaseDatabaseAsync(FixtureContext fixture)
    {
        var connectionString = await base.LeaseDatabaseAsync(fixture);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dms.DocumentCacheState SET ProjectionLifecycleState = 'Tracking' WHERE StateId = 1;
            UPDATE dms.MssqlPhysicalSchema SET MssqlPhysicalSchemaVersion = 'v1';
            """;
        await command.ExecuteNonQueryAsync();
        return connectionString;
    }

    [Test]
    public Task It_rejects_projection_and_direct_fill_while_serving_the_selected_target_relationally() =>
        DocumentCacheReadAccelerationScenario.It_serves_relationally_when_physical_admission_fails(Harness);
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_DescriptorRuntime
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.DescriptorRuntime;

    protected override bool EnableDocumentCacheReadAcceleration => true;

    [Test]
    public Task It_serves_descriptor_query_from_cache_and_falls_back_for_incomplete_pages() =>
        DocumentCacheReadAccelerationScenario.It_serves_descriptor_query_from_cache_and_falls_back_for_incomplete_pages(
            Harness
        );
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_ResourceLinks_Disabled
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override bool EnableDocumentCacheReadAcceleration => true;

    protected override bool ResourceLinksEnabled => false;

    [Test]
    public Task It_strips_links_from_cached_resource_when_resource_links_are_disabled() =>
        DocumentCacheReadAccelerationScenario.It_strips_links_from_cached_resource_when_resource_links_are_disabled(
            Harness
        );
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_Unavailable_Cache_Acquisition
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override bool EnableDocumentCacheReadAcceleration => true;

    protected override bool ForceDocumentCacheReadLookupAdapterAcquisitionFailure => true;

    [Test]
    public Task It_falls_back_relationally_when_cache_adapter_acquisition_fails() =>
        DocumentCacheReadAccelerationScenario.It_falls_back_relationally_when_cache_adapter_acquisition_fails(
            Harness
        );
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_DirectFillTimeout
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override bool EnableDocumentCacheReadAcceleration => true;

    protected override bool ForceDocumentCacheDirectFillTimeout => true;

    protected override FakeTimeProvider TimeProviderOverride { get; } = new(DateTimeOffset.UtcNow);

    protected override string DocumentCacheReadAccelerationDirectFillTimeout =>
        DocumentCacheReadAccelerationScenario.DirectFillTimeout.ToString();

    [Test]
    public Task It_times_out_direct_fill_without_replacing_relational_response() =>
        DocumentCacheReadAccelerationScenario.It_times_out_direct_fill_without_replacing_relational_response(
            Harness,
            TimeProviderOverride
        );
}

[Category("DocumentCacheReadAcceleration")]
public sealed class Given_Mssql_DocumentCacheReadAcceleration_With_Read_Authorization_Denied
    : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override bool EnableDocumentCacheReadAcceleration => true;

    protected override bool BypassAuthorization => false;

    protected override IClaimSetProvider CreateClaimSetProvider(FixtureContext fixture) =>
        DocumentCacheReadAccelerationScenario.CreateStudentCreateOnlyClaimSetProvider();

    [Test]
    public Task It_does_not_serve_cached_body_when_read_authorization_is_denied() =>
        DocumentCacheReadAccelerationScenario.It_does_not_serve_cached_body_when_read_authorization_is_denied(
            Harness
        );
}
