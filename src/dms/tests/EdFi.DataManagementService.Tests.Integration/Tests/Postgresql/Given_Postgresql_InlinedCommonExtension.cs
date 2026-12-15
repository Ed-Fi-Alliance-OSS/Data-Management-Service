// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// A StudentAcademicRecord with both the resource extension and a ClassRanking common extension, as in
/// the Ed-Fi Student Transcript guide, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_InlinedCommonExtension : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.InlinedCommonExtension;

    [Test]
    public Task It_round_trips_the_resource_and_class_ranking_extensions() =>
        InlinedCommonExtensionScenario.It_round_trips_the_resource_and_class_ranking_extensions(Harness);

    [Test]
    public Task It_keeps_the_class_ranking_extension_when_an_update_removes_the_resource_extension() =>
        InlinedCommonExtensionScenario.It_keeps_the_class_ranking_extension_when_an_update_removes_the_resource_extension(
            Harness
        );

    [Test]
    public Task It_keeps_the_resource_extension_when_an_update_removes_the_class_ranking_extension() =>
        InlinedCommonExtensionScenario.It_keeps_the_resource_extension_when_an_update_removes_the_class_ranking_extension(
            Harness
        );

    [Test]
    public Task It_removes_the_class_ranking_extension_with_the_class_ranking() =>
        InlinedCommonExtensionScenario.It_removes_the_class_ranking_extension_with_the_class_ranking(Harness);

    [Test]
    public Task It_rejects_a_class_ranking_extension_without_its_required_descriptor() =>
        InlinedCommonExtensionScenario.It_rejects_a_class_ranking_extension_without_its_required_descriptor(
            Harness
        );

    [Test]
    public Task It_stores_the_required_class_ranking_extension_descriptor_in_a_not_null_column() =>
        InlinedCommonExtensionScenario.It_stores_the_required_class_ranking_extension_descriptor_in_a_not_null_column(
            Harness
        );
}
