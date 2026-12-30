// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// A decimal key with more integer digits than its column holds is a miss on SQL Server, where the typed
/// parameter would refuse it. PostgreSQL compares it and finds nothing.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_The_Natural_Key_Value_Converter
{
    private static readonly RelationalScalarType _decimalType = new(ScalarKind.Decimal, Decimal: (5, 2));

    [TestCase(SqlDialect.Mssql)]
    [TestCase(SqlDialect.Pgsql)]
    public void It_converts_a_decimal_that_fits_its_column(SqlDialect dialect)
    {
        NaturalKeyValueConverter.ConvertScalar(dialect, "999.99", _decimalType).Should().Be(999.99m);
    }

    [Test]
    public void It_misses_a_decimal_that_does_not_fit_its_column_on_sql_server()
    {
        NaturalKeyValueConverter.ConvertScalar(SqlDialect.Mssql, "1000", _decimalType).Should().BeNull();
        NaturalKeyValueConverter.ConvertScalar(SqlDialect.Pgsql, "1000", _decimalType).Should().Be(1000m);
    }
}
