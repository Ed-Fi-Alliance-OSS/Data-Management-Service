// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Profiled updates of a StudentAcademicRecord whose inlined classRanking carries a common extension,
/// through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_ProfiledInlinedCommonExtension : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.InlinedCommonExtension;

    [Test]
    [Ignore(
        "DMS-1775: a profiled write of the extension of an inlined object that no profile rule names fails with HTTP 500"
    )]
    public Task It_creates_a_class_ranking_extension_through_a_profile_that_does_not_name_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_creates_a_class_ranking_extension_through_a_profile_that_does_not_name_the_class_ranking(
            Harness
        );

    [Test]
    public Task It_keeps_the_hidden_class_ranking_extension_when_an_update_changes_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_keeps_the_hidden_class_ranking_extension_when_an_update_changes_the_class_ranking(
            Harness
        );

    [Test]
    public Task It_keeps_the_required_class_ranking_members_when_an_update_omits_a_class_ranking_whose_extension_is_hidden() =>
        ProfiledInlinedCommonExtensionScenario.It_keeps_the_required_class_ranking_members_when_an_update_omits_a_class_ranking_whose_extension_is_hidden(
            Harness
        );

    [Test]
    [Ignore(
        "DMS-1775: a profiled write of the extension of an inlined object that no profile rule names fails with HTTP 500, and omitting it keeps the row"
    )]
    public Task It_changes_and_deletes_the_class_ranking_extension_through_a_profile_that_does_not_name_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_changes_and_deletes_the_class_ranking_extension_through_a_profile_that_does_not_name_the_class_ranking(
            Harness
        );

    [Test]
    public Task It_keeps_a_hidden_class_ranking_with_its_extension() =>
        ProfiledInlinedCommonExtensionScenario.It_keeps_a_hidden_class_ranking_with_its_extension(Harness);

    [Test]
    public Task It_refuses_a_class_ranking_an_update_adds_when_the_profile_hides_its_required_total() =>
        ProfiledInlinedCommonExtensionScenario.It_refuses_a_class_ranking_an_update_adds_when_the_profile_hides_its_required_total(
            Harness
        );

    [Test]
    public Task It_keeps_the_hidden_required_total_when_an_update_changes_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_keeps_the_hidden_required_total_when_an_update_changes_the_class_ranking(
            Harness
        );

    [Test]
    public Task It_keeps_the_required_rank_beside_the_hidden_total_and_deletes_the_visible_extension_when_an_update_omits_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_keeps_the_required_rank_beside_the_hidden_total_and_deletes_the_visible_extension_when_an_update_omits_the_class_ranking(
            Harness
        );

    [Test]
    public Task It_creates_a_class_ranking_extension_through_a_profile_that_names_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_creates_a_class_ranking_extension_through_a_profile_that_names_the_class_ranking(
            Harness
        );

    [Test]
    public Task It_changes_and_deletes_the_class_ranking_extension_through_a_profile_that_names_the_class_ranking() =>
        ProfiledInlinedCommonExtensionScenario.It_changes_and_deletes_the_class_ranking_extension_through_a_profile_that_names_the_class_ranking(
            Harness
        );
}
