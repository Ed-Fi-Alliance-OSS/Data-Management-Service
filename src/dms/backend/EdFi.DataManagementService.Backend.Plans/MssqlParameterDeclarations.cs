// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using EdFi.DataManagementService.Backend.External;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Declares SQL Server parameters from the column or contract they are bound to, never from their values.
/// </summary>
/// <remarks>
/// SQL Server's plan-cache key includes a batch's parameter declarations. A parameter left to SqlClient
/// inference is declared from its value (a string as <c>nvarchar(value length)</c>, a decimal at the
/// value's precision and scale, a null as <c>nvarchar(4000)</c>), so each new combination of values
/// compiles the batch again. Each declaration here mirrors the column type that
/// <c>SqlDialectBase.RenderColumnType</c> renders for SQL Server, and is the same for a short value, a long
/// value and a null. Every delegate does nothing for a parameter that is not a <see cref="SqlParameter"/>,
/// so other providers keep their own inference. A delegate reads <see cref="DbParameter.Value"/> to refuse a
/// value or round a decimal, so it must run after the binding site assigns the value.
/// </remarks>
internal static class MssqlParameterDeclarations
{
    /// <summary>
    /// The longest <c>nvarchar(n)</c> SQL Server declares without <c>max</c>.
    /// </summary>
    internal const int MaxBoundedNVarCharLength = 4000;

    /// <summary>
    /// The scale SQL Server's <c>datetime2(7)</c> and <c>time(7)</c> columns use.
    /// </summary>
    private const byte VarTimeScale = 7;

    private static readonly ConcurrentDictionary<RelationalScalarType, Action<DbParameter>> _configurators =
        new();

    /// <summary>
    /// Returns the configurator that declares a parameter as <paramref name="scalarType"/> on SQL Server.
    /// Equal types share one cached delegate.
    /// </summary>
    public static Action<DbParameter> For(RelationalScalarType scalarType)
    {
        ArgumentNullException.ThrowIfNull(scalarType);

        return _configurators.GetOrAdd(scalarType, CreateConfigurator);
    }

    /// <summary>
    /// Returns the configurator for a string contract that is not a column, such as a descriptor URI or a
    /// namespace pattern. A null <paramref name="maxLength"/> is unbounded and declares <c>max</c>.
    /// </summary>
    public static Action<DbParameter> ForString(int? maxLength) =>
        For(new RelationalScalarType(ScalarKind.String, maxLength));

    /// <summary>
    /// Declares <paramref name="sqlParameter"/> as <paramref name="scalarType"/>, naming it from its
    /// <see cref="DbParameter.ParameterName"/> in any refusal.
    /// </summary>
    public static void Declare(SqlParameter sqlParameter, RelationalScalarType scalarType)
    {
        ArgumentNullException.ThrowIfNull(sqlParameter);
        ArgumentNullException.ThrowIfNull(scalarType);

        switch (scalarType.Kind)
        {
            case ScalarKind.String:
                DeclareString(sqlParameter, scalarType.MaxLength, sqlParameter.ParameterName);
                break;
            case ScalarKind.Int16:
                sqlParameter.SqlDbType = SqlDbType.SmallInt;
                break;
            case ScalarKind.Int32:
                sqlParameter.SqlDbType = SqlDbType.Int;
                break;
            case ScalarKind.Int64:
                sqlParameter.SqlDbType = SqlDbType.BigInt;
                break;
            case ScalarKind.Decimal:
                DeclareDecimal(sqlParameter, scalarType);
                break;
            case ScalarKind.Boolean:
                sqlParameter.SqlDbType = SqlDbType.Bit;
                break;
            case ScalarKind.Date:
                sqlParameter.SqlDbType = SqlDbType.Date;
                break;
            case ScalarKind.DateTime:
                sqlParameter.SqlDbType = SqlDbType.DateTime2;
                sqlParameter.Scale = VarTimeScale;
                break;
            case ScalarKind.Time:
                sqlParameter.SqlDbType = SqlDbType.Time;
                sqlParameter.Scale = VarTimeScale;
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(scalarType),
                    scalarType.Kind,
                    "Unsupported scalar kind."
                );
        }
    }

    /// <summary>
    /// Declares a SQL Server string parameter from its contract rather than from its value. A contract of
    /// up to 4,000 characters declares exactly that length; a longer or unbounded one declares <c>max</c>.
    /// A null value takes the same declaration.
    /// </summary>
    /// <remarks>
    /// <c>SqlParameter</c> silently truncates a value longer than its declared size, and a truncated value
    /// can match a different row or store a different value, so a value wider than its declared contract is
    /// refused rather than bound. A <c>max</c> declaration cannot truncate, but a bounded contract is still
    /// enforced, so declaring <c>max</c> does not discard it.
    /// </remarks>
    public static void DeclareString(SqlParameter sqlParameter, int? maxLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(sqlParameter);

        if (sqlParameter.Value is string stringValue && RefusesString(maxLength, stringValue))
        {
            throw new MssqlParameterRefusedException(
                $"SQL Server string parameter '{parameterName}' carries a value of "
                    + $"{stringValue.Length} UTF-16 code units, wider than its declared length of "
                    + $"{maxLength}. It is not bound, because the parameter would truncate it."
            );
        }

        sqlParameter.SqlDbType = SqlDbType.NVarChar;
        sqlParameter.Size = maxLength is { } length && length <= MaxBoundedNVarCharLength ? length : -1;
    }

    /// <summary>
    /// Whether declaring a parameter as <paramref name="scalarType"/> refuses <paramref name="value"/> before
    /// execution: a string wider than its length in UTF-16 code units, the unit SQL Server string columns
    /// count, or a decimal with more integer digits than its precision and scale hold. The configurators
    /// throw <see cref="MssqlParameterRefusedException"/> exactly when this is true, so a caller can decide what
    /// a refusal would pre-empt before binding.
    /// </summary>
    public static bool Refuses(RelationalScalarType scalarType, object? value)
    {
        ArgumentNullException.ThrowIfNull(scalarType);

        return scalarType.Kind switch
        {
            ScalarKind.String => RefusesString(scalarType.MaxLength, value),
            ScalarKind.Decimal => value is decimal decimalValue
                && scalarType.Decimal is { } decimalType
                && !TryConvertDecimal(decimalValue, decimalType.Precision, decimalType.Scale, out _),
            _ => false,
        };
    }

    /// <summary>
    /// Converts <paramref name="value"/> to <c>decimal(precision, scale)</c>, rounding half away from zero as
    /// SQL Server rounds an assignment to the column. A <see cref="SqlDecimal"/> covers every SQL Server scale,
    /// beyond CLR <see cref="decimal"/>'s 28. Returns <see langword="false"/> when the value has more integer
    /// digits than the type holds.
    /// </summary>
    public static bool TryConvertDecimal(decimal value, int precision, int scale, out SqlDecimal converted)
    {
        try
        {
            converted = SqlDecimal.ConvertToPrecScale(new SqlDecimal(value), precision, scale);
            return true;
        }
        catch (Exception exception) when (exception is SqlTruncateException or OverflowException)
        {
            converted = SqlDecimal.Null;
            return false;
        }
    }

    /// <summary>
    /// A string wider than <paramref name="maxLength"/> in UTF-16 code units. An unbounded contract refuses
    /// nothing.
    /// </summary>
    private static bool RefusesString(int? maxLength, object? value) =>
        value is string stringValue && stringValue.Length > maxLength;

    private static Action<DbParameter> CreateConfigurator(RelationalScalarType scalarType) =>
        dbParameter =>
        {
            if (dbParameter is SqlParameter sqlParameter)
            {
                Declare(sqlParameter, scalarType);
            }
        };

    /// <summary>
    /// Declares <c>decimal(p,s)</c> and rounds a non-null value to that scale, half away from zero, as SQL
    /// Server rounds an assignment to the column.
    /// </summary>
    /// <remarks>
    /// SqlClient treats a <see cref="SqlParameter.Scale"/> of 0 as unset and would declare the value's own
    /// scale, so the value is rounded first. A <see cref="SqlDecimal"/> covers SQL Server's whole range
    /// (scales above CLR <see cref="decimal"/>'s 28) and binds without a CLR round trip. A value with too
    /// many integer digits for the precision is refused before execution, as <see cref="Refuses"/> reports.
    /// </remarks>
    private static void DeclareDecimal(SqlParameter sqlParameter, RelationalScalarType scalarType)
    {
        if (scalarType.Decimal is not { } decimalType)
        {
            throw new InvalidOperationException(
                $"SQL Server decimal parameter '{sqlParameter.ParameterName}' has no precision and scale."
            );
        }

        var (precision, scale) = decimalType;
        sqlParameter.SqlDbType = SqlDbType.Decimal;
        sqlParameter.Precision = (byte)precision;
        sqlParameter.Scale = (byte)scale;

        if (sqlParameter.Value is decimal value)
        {
            if (!TryConvertDecimal(value, precision, scale, out var converted))
            {
                throw new MssqlParameterRefusedException(
                    $"SQL Server decimal parameter '{sqlParameter.ParameterName}' carries a value with more "
                        + $"integer digits than its declared decimal({precision},{scale}) holds. It is not bound."
                );
            }

            sqlParameter.Value = converted;
        }
    }
}

/// <summary>
/// A client value that <see cref="MssqlParameterDeclarations"/> refuses to bind: a string wider than its
/// column in UTF-16 code units, or a decimal with more integer digits than its column holds. Thrown while the
/// command is built, so no statement runs. Write paths answer it as the unknown failure SQL Server's own
/// rejection of the value produced, and its message names the parameter and sizes, never the value.
/// </summary>
internal sealed class MssqlParameterRefusedException(string message) : InvalidOperationException(message);
