// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// NamespaceBased ProblemDetails for proposed values on POST create, where the omitted-namespace case proves a
/// missing proposed value reaches authorization through the real pipeline rather than being intercepted by JSON
/// schema validation. On PostgreSQL it also proves a null proposed-namespace parameter is accepted.
/// </summary>
public sealed class Given_Postgresql_NamespaceAuthorizationProblemDetails_For_Create
    : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthorizationQuery;

    protected override bool BypassAuthorization => false;

    protected override IReadOnlyList<string> ClientNamespacePrefixes =>
        NamespaceAuthorizationProblemDetailsScenario.ConfiguredPrefixes;

    protected override IClaimSetProvider CreateClaimSetProvider(FixtureContext fixture) =>
        NamespaceAuthorizationProblemDetailsScenario.CreateCreateClaimSetProvider(fixture);

    [Test]
    public Task It_returns_proposed_namespace_required_problem_details_for_post_create() =>
        NamespaceAuthorizationProblemDetailsScenario.It_returns_proposed_namespace_required_problem_details_for_post_create(
            Harness
        );

    [Test]
    public Task It_returns_proposed_namespace_mismatch_problem_details_for_post_create() =>
        NamespaceAuthorizationProblemDetailsScenario.It_returns_proposed_namespace_mismatch_problem_details_for_post_create(
            Harness
        );

    [Test]
    public Task It_returns_proposed_namespace_required_problem_details_for_an_empty_post_namespace() =>
        NamespaceAuthorizationProblemDetailsScenario.It_returns_proposed_namespace_required_problem_details_for_an_empty_post_namespace(
            Harness
        );

    [Test]
    public Task It_returns_proposed_namespace_mismatch_problem_details_for_a_long_post_namespace() =>
        NamespaceAuthorizationProblemDetailsScenario.It_returns_proposed_namespace_mismatch_problem_details_for_a_long_post_namespace(
            Harness
        );

    [Test]
    public Task It_creates_a_resource_with_a_long_matching_post_namespace() =>
        NamespaceAuthorizationProblemDetailsScenario.It_creates_a_resource_with_a_long_matching_post_namespace(
            Harness
        );
}

/// <summary>
/// NamespaceBased GET-by-ID against PostgreSQL for a stored namespace at the field's maximum length.
/// </summary>
public sealed class Given_Postgresql_NamespaceAuthorizationProblemDetails_For_Read
    : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthorizationQuery;

    protected override bool BypassAuthorization => false;

    protected override IReadOnlyList<string> ClientNamespacePrefixes =>
        NamespaceAuthorizationProblemDetailsScenario.ConfiguredPrefixes;

    protected override IClaimSetProvider CreateClaimSetProvider(FixtureContext fixture) =>
        NamespaceAuthorizationProblemDetailsScenario.CreateReadUpdateDeleteClaimSetProvider(fixture);

    [Test]
    public Task It_returns_the_resource_for_get_by_id_when_a_long_stored_namespace_matches() =>
        NamespaceAuthorizationProblemDetailsScenario.It_returns_the_resource_for_get_by_id_when_a_long_stored_namespace_matches(
            Harness
        );
}
