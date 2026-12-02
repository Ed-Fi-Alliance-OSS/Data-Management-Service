// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

internal static class MssqlParameterDeclarationsTestSupport
{
    public const string ParameterName = "@p0";

    public static SqlParameter Configure(Action<DbParameter> configure, object? value)
    {
        using var command = new SqlCommand();
        var parameter = command.CreateParameter();
        parameter.ParameterName = ParameterName;
        parameter.Value = value ?? DBNull.Value;
        configure(parameter);
        return parameter;
    }

    public static (SqlDbType SqlDbType, int Size, byte Precision, byte Scale) Declaration(
        SqlParameter parameter
    ) => (parameter.SqlDbType, parameter.Size, parameter.Precision, parameter.Scale);
}

/// <summary>
/// A SQL Server string parameter declares its contract's length up to 4,000 and <c>max</c> above it, the
/// same for every value, and refuses a value it would truncate.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Parameter_Declarations_For_Strings
{
    [TestCase(1, 1)]
    [TestCase(30, 30)]
    [TestCase(4000, 4000)]
    [TestCase(4001, -1)]
    [TestCase(null, -1)]
    public void It_declares_the_contract_length_whatever_the_value(int? maxLength, int expectedSize)
    {
        string atBound = new('a', maxLength ?? 9000);

        foreach (string? value in new[] { "a", atBound, "", null })
        {
            var parameter = MssqlParameterDeclarationsTestSupport.Configure(
                MssqlParameterDeclarations.ForString(maxLength),
                value
            );

            MssqlParameterDeclarationsTestSupport
                .Declaration(parameter)
                .Should()
                .Be((SqlDbType.NVarChar, expectedSize, (byte)0, (byte)0));
            parameter.Value.Should().Be((object?)value ?? DBNull.Value);
        }
    }

    [Test]
    public void It_declares_a_string_column_like_a_string_contract_of_its_length()
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.String, 75)),
            null
        );

        MssqlParameterDeclarationsTestSupport
            .Declaration(parameter)
            .Should()
            .Be((SqlDbType.NVarChar, 75, (byte)0, (byte)0));
    }

    [TestCase(30, 31)]
    [TestCase(5000, 5001)]
    public void It_refuses_a_value_wider_than_its_contract_naming_the_parameter(int maxLength, int width)
    {
        var configure = () =>
            MssqlParameterDeclarationsTestSupport.Configure(
                MssqlParameterDeclarations.ForString(maxLength),
                new string('x', width)
            );

        configure
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*'{MssqlParameterDeclarationsTestSupport.ParameterName}'*{width} UTF-16 code units*"
                    + $"declared length of {maxLength}*"
            )
            .Which.Message.Should()
            .NotContain(new string('x', width));
    }

    [Test]
    public void It_counts_a_surrogate_pair_as_two_code_units()
    {
        // 16 supplementary characters fill nvarchar(32) exactly; 17 are 34 UTF-16 code units.
        var atBound = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.ForString(32),
            string.Concat(Enumerable.Repeat("\U0001F600", 16))
        );
        var overBound = () =>
            MssqlParameterDeclarationsTestSupport.Configure(
                MssqlParameterDeclarations.ForString(32),
                string.Concat(Enumerable.Repeat("\U0001F600", 17))
            );

        atBound.Size.Should().Be(32);
        overBound.Should().Throw<InvalidOperationException>().WithMessage("*34 UTF-16 code units*");
    }

    [Test]
    public void It_does_not_refuse_any_length_for_an_unbounded_contract()
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.ForString(null),
            new string('x', 100_000)
        );

        parameter.Size.Should().Be(-1);
    }
}

/// <summary>
/// Every scalar kind declares the SQL Server column type that DDL renders for it, for a null and for a
/// value of the CLR type the write path binds.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Parameter_Declarations_For_Each_Scalar_Kind
{
    private static IEnumerable<TestCaseData> Kinds()
    {
        yield return Case(new(ScalarKind.Int16), (short)7, (SqlDbType.SmallInt, 0, 0, 0));
        yield return Case(new(ScalarKind.Int32), 7, (SqlDbType.Int, 0, 0, 0));
        yield return Case(new(ScalarKind.Int64), 7L, (SqlDbType.BigInt, 0, 0, 0));
        yield return Case(new(ScalarKind.Decimal, Decimal: (9, 2)), 1.25m, (SqlDbType.Decimal, 0, 9, 2));
        yield return Case(new(ScalarKind.Boolean), true, (SqlDbType.Bit, 0, 0, 0));
        yield return Case(new(ScalarKind.Date), new DateOnly(2026, 12, 2), (SqlDbType.Date, 0, 0, 0));
        yield return Case(
            new(ScalarKind.DateTime),
            new DateTime(2026, 12, 2, 8, 30, 0, DateTimeKind.Utc),
            (SqlDbType.DateTime2, 0, 0, 7)
        );
        yield return Case(new(ScalarKind.Time), new TimeOnly(8, 30, 15), (SqlDbType.Time, 0, 0, 7));
        yield return Case(new(ScalarKind.String, 20), "Grand Bend", (SqlDbType.NVarChar, 20, 0, 0));

        static TestCaseData Case(
            RelationalScalarType scalarType,
            object value,
            (SqlDbType, int, int, int) expected
        ) =>
            new TestCaseData(
                scalarType,
                value,
                (expected.Item1, expected.Item2, (byte)expected.Item3, (byte)expected.Item4)
            ).SetName($"{{m}}({scalarType.Kind})");
    }

    [TestCaseSource(nameof(Kinds))]
    public void It_declares_a_null_as_the_column_type(
        RelationalScalarType scalarType,
        object value,
        (SqlDbType, int, byte, byte) expected
    )
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.For(scalarType),
            null
        );

        MssqlParameterDeclarationsTestSupport.Declaration(parameter).Should().Be(expected);
        parameter.Value.Should().Be(DBNull.Value);
    }

    [TestCaseSource(nameof(Kinds))]
    public void It_declares_a_value_as_the_column_type(
        RelationalScalarType scalarType,
        object value,
        (SqlDbType, int, byte, byte) expected
    )
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.For(scalarType),
            value
        );

        MssqlParameterDeclarationsTestSupport.Declaration(parameter).Should().Be(expected);
    }

    [Test]
    public void It_refuses_a_decimal_kind_without_precision_and_scale()
    {
        var configure = () =>
            MssqlParameterDeclarationsTestSupport.Configure(
                MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal)),
                1.25m
            );

        configure
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*'{MssqlParameterDeclarationsTestSupport.ParameterName}'*precision and scale*");
    }
}

/// <summary>
/// A decimal declares the column's precision and scale and binds the value rounded half away from zero to
/// that scale, as SQL Server rounds an assignment to the column. Without the rounding, SqlClient would
/// declare a scale-0 column at the value's own scale.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Parameter_Declarations_For_Decimals
{
    [TestCase(0, "1", "1")]
    [TestCase(0, "1.2", "1")]
    [TestCase(0, "1.239", "1")]
    [TestCase(0, "2.5", "3")]
    [TestCase(0, "-2.5", "-3")]
    [TestCase(2, "1", "1.00")]
    [TestCase(2, "1.2", "1.20")]
    [TestCase(2, "1.239", "1.24")]
    [TestCase(2, "1.235", "1.24")]
    [TestCase(2, "-1.235", "-1.24")]
    [TestCase(2, "2.5", "2.50")]
    [TestCase(2, "-2.5", "-2.50")]
    public void It_declares_the_column_scale_and_rounds_the_value_half_away_from_zero(
        int scale,
        string value,
        string expectedBound
    )
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (5, scale))),
            decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
        );

        MssqlParameterDeclarationsTestSupport
            .Declaration(parameter)
            .Should()
            .Be((SqlDbType.Decimal, 0, (byte)5, (byte)scale));
        parameter.Value.Should().BeOfType<SqlDecimal>().Which.ToString().Should().Be(expectedBound);
    }

    [TestCase(0)]
    [TestCase(2)]
    public void It_declares_a_null_at_the_column_precision_and_scale(int scale)
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (5, scale))),
            null
        );

        MssqlParameterDeclarationsTestSupport
            .Declaration(parameter)
            .Should()
            .Be((SqlDbType.Decimal, 0, (byte)5, (byte)scale));
        parameter.Value.Should().Be(DBNull.Value);
    }

    [Test]
    public void It_binds_a_scale_beyond_clr_decimal_without_throwing()
    {
        var parameter = MssqlParameterDeclarationsTestSupport.Configure(
            MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (38, 30))),
            1.25m
        );

        MssqlParameterDeclarationsTestSupport
            .Declaration(parameter)
            .Should()
            .Be((SqlDbType.Decimal, 0, (byte)38, (byte)30));
        var bound = parameter.Value.Should().BeOfType<SqlDecimal>().Subject;
        bound.Scale.Should().Be(30);
        (bound == new SqlDecimal(1.25m)).IsTrue.Should().BeTrue();
    }

    [Test]
    public void It_refuses_a_value_with_more_integer_digits_than_the_column_before_execution()
    {
        var configure = () =>
            MssqlParameterDeclarationsTestSupport.Configure(
                MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (5, 2))),
                1000m
            );

        configure.Should().Throw<SqlTruncateException>();
    }
}

/// <summary>
/// The declarations are SQL Server only: a PostgreSQL parameter passes through every delegate unchanged.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Parameter_Declarations_On_A_Postgresql_Parameter
{
    private static IEnumerable<TestCaseData> Configurators()
    {
        yield return Case("String", MssqlParameterDeclarations.ForString(30), "Grand Bend");
        yield return Case("UnboundedString", MssqlParameterDeclarations.ForString(null), "uri://ed-fi.org");
        yield return Case("Int16", MssqlParameterDeclarations.For(new(ScalarKind.Int16)), (short)7);
        yield return Case("Int32", MssqlParameterDeclarations.For(new(ScalarKind.Int32)), 7);
        yield return Case("Int64", MssqlParameterDeclarations.For(new(ScalarKind.Int64)), 7L);
        yield return Case(
            "Decimal",
            MssqlParameterDeclarations.For(new(ScalarKind.Decimal, Decimal: (5, 2))),
            1.239m
        );
        yield return Case("Boolean", MssqlParameterDeclarations.For(new(ScalarKind.Boolean)), true);
        yield return Case(
            "Date",
            MssqlParameterDeclarations.For(new(ScalarKind.Date)),
            new DateOnly(2026, 12, 2)
        );
        yield return Case(
            "DateTime",
            MssqlParameterDeclarations.For(new(ScalarKind.DateTime)),
            new DateTime(2026, 12, 2, 8, 30, 0, DateTimeKind.Utc)
        );
        yield return Case(
            "Time",
            MssqlParameterDeclarations.For(new(ScalarKind.Time)),
            new TimeOnly(8, 30, 15)
        );

        static TestCaseData Case(string name, Action<DbParameter> configure, object value) =>
            new TestCaseData(configure, value).SetName($"{{m}}({name})");
    }

    [TestCaseSource(nameof(Configurators))]
    public void It_leaves_the_parameter_unchanged(Action<DbParameter> configure, object value)
    {
        foreach (object boundValue in new[] { value, DBNull.Value })
        {
            using var command = new NpgsqlCommand();
            var parameter = command.CreateParameter();
            parameter.ParameterName = MssqlParameterDeclarationsTestSupport.ParameterName;
            parameter.Value = boundValue;
            var before = Describe(parameter);

            configure(parameter);

            Describe(parameter).Should().Be(before);
        }
    }

    private static (DbType, NpgsqlTypes.NpgsqlDbType, int, object?) Describe(NpgsqlParameter parameter) =>
        (parameter.DbType, parameter.NpgsqlDbType, parameter.Size, parameter.Value);
}

/// <summary>
/// One delegate serves every equal type, so binding a write does not allocate a configurator per parameter.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Parameter_Declarations_Configurator_Cache
{
    [Test]
    public void It_returns_the_same_delegate_for_equal_types()
    {
        MssqlParameterDeclarations
            .For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 2)))
            .Should()
            .BeSameAs(
                MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 2)))
            );
        MssqlParameterDeclarations
            .ForString(60)
            .Should()
            .BeSameAs(MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.String, 60)));
        MssqlParameterDeclarations
            .ForString(null)
            .Should()
            .BeSameAs(MssqlParameterDeclarations.ForString(null));
    }

    [Test]
    public void It_returns_different_delegates_for_different_types()
    {
        MssqlParameterDeclarations
            .ForString(60)
            .Should()
            .NotBeSameAs(MssqlParameterDeclarations.ForString(61));
        MssqlParameterDeclarations
            .For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 2)))
            .Should()
            .NotBeSameAs(
                MssqlParameterDeclarations.For(new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 3)))
            );
    }
}
