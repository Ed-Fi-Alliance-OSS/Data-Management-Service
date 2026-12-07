// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// PostgreSQL API coverage of the transaction-scoped stamp marker (DMS-1723): the versions one API write
/// allocates, the version its key-change row carries, and when a transaction's version becomes visible
/// to a Change Query client. On PostgreSQL an identity cascade
/// replaces the marker of the document being written, so that case allocates one version more than on
/// SQL Server.
/// </summary>
public sealed class Given_Postgresql_StampOncePerTransaction : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52;

    [Test]
    public Task It_allocates_one_version_for_a_write_that_changes_several_tables() =>
        StampOncePerTransactionScenario.It_allocates_one_version_for_a_write_that_changes_several_tables(
            Harness
        );

    [Test]
    public Task It_allocates_two_versions_for_an_identity_change_that_also_removes_a_collection_row() =>
        StampOncePerTransactionScenario.It_allocates_two_versions_for_an_identity_change_that_also_removes_a_collection_row(
            Harness
        );

    [Test]
    public Task It_allocates_one_version_for_an_identity_change_that_also_adds_a_collection_row() =>
        StampOncePerTransactionScenario.It_allocates_one_version_for_an_identity_change_that_also_adds_a_collection_row(
            Harness
        );

    [Test]
    public Task It_stamps_each_document_of_a_cascading_identity_change_that_also_adds_a_collection_row() =>
        StampOncePerTransactionScenario.It_stamps_each_document_of_a_cascading_identity_change_that_also_adds_a_collection_row(
            Harness
        );

    [Test]
    public Task It_commits_a_two_statement_change_with_the_version_of_its_first_statement() =>
        StampOncePerTransactionScenario.It_commits_a_two_statement_change_with_the_version_of_its_first_statement(
            Harness
        );
}
