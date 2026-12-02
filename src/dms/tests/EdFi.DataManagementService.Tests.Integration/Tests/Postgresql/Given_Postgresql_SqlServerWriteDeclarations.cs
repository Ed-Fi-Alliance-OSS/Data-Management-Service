// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// PostgreSQL API parity for the SQL Server write-declaration regression: a date-time before
/// 1753 stores and round-trips.
/// </summary>
public sealed class Given_Postgresql_SqlServerWriteDeclarations : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52;

    [Test]
    public Task It_stores_and_returns_a_date_time_before_1753() =>
        SqlServerWriteDeclarationScenario.It_stores_and_returns_a_date_time_before_1753(Harness);
}
