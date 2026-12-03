// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Mssql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Mssql;

/// <summary>
/// SQL Server API regressions: a date-time before 1753 is declared <c>datetime2(7)</c> from its
/// column, so it stores and round-trips instead of failing as an inferred <c>datetime</c>; and the
/// descriptor identity probe declares its URI <c>nvarchar(max)</c>, so a collation alias wider than
/// 4,000 code units still matches the stored descriptor.
/// </summary>
public sealed class Given_Mssql_SqlServerWriteDeclarations : MssqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52;

    [Test]
    public Task It_stores_and_returns_a_date_time_before_1753() =>
        SqlServerWriteDeclarationScenario.It_stores_and_returns_a_date_time_before_1753(Harness);

    [Test]
    public Task It_keeps_the_stored_identity_for_a_descriptor_alias_wider_than_4000_code_units() =>
        SqlServerWriteDeclarationScenario.It_keeps_the_stored_identity_for_a_descriptor_alias_wider_than_4000_code_units(
            Harness
        );
}
