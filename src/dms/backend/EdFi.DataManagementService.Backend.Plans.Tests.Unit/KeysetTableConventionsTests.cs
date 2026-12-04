// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
public class Given_KeysetTableConventions
{
    [Test]
    public void It_should_return_the_sql_server_keyset_temp_table()
    {
        var keysetContract = KeysetTableConventions.GetKeysetTableContract(SqlDialect.Mssql);

        keysetContract.Table.Should().Be(new SqlRelationRef.TempTable("#page"));
        keysetContract.DocumentIdColumnName.Should().Be(new DbColumnName("DocumentId"));
    }

    [Test]
    public void It_should_return_the_postgresql_page_keyset_relation_over_the_array_and_carrier()
    {
        var keysetContract = KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql);

        keysetContract
            .Table.Should()
            .Be(new SqlRelationRef.PgsqlPageKeyset("page_document_ids", "dms.page_keyset"));
        keysetContract.DocumentIdColumnName.Should().Be(new DbColumnName("DocumentId"));
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_return_deterministic_keyset_table_contract_values_across_calls(SqlDialect dialect)
    {
        var firstContract = KeysetTableConventions.GetKeysetTableContract(dialect);
        var secondContract = KeysetTableConventions.GetKeysetTableContract(dialect);

        secondContract.Should().Be(firstContract);
    }
}
