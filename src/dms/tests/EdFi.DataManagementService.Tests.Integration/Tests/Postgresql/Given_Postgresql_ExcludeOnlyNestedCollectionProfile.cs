// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// A collection listed in an ExcludeOnly rule inside a visible collection item of the Sample Student
/// extension, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_ExcludeOnlyNestedCollectionProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Sample;

    [Test]
    public Task It_keeps_the_excluded_art_media_of_a_matched_favorite_book() =>
        ExcludeOnlyNestedCollectionProfileScenario.It_keeps_the_excluded_art_media_of_a_matched_favorite_book(
            Harness
        );

    [Test]
    public Task It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_omitted_extension() =>
        ExcludeOnlyNestedCollectionProfileScenario.It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_omitted_extension(
            Harness
        );

    [Test]
    public Task It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_empty_collection() =>
        ExcludeOnlyNestedCollectionProfileScenario.It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_empty_collection(
            Harness
        );
}
