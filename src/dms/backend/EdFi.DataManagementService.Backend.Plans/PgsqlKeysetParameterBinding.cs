// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using Npgsql;
using NpgsqlTypes;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// The PostgreSQL page keyset array parameter: its prefixed name, its value, and the configuration that
/// types it as <c>bigint[]</c>.
/// </summary>
/// <param name="ParameterName">The prefixed parameter name.</param>
/// <param name="Value">
/// <see cref="DBNull.Value"/> for a query keyset, or the selected ids in caller order.
/// </param>
/// <param name="ConfigureParameter">
/// Types the provider parameter. Requires an <see cref="NpgsqlParameter"/>.
/// </param>
public sealed record PgsqlKeysetParameterBinding(
    string ParameterName,
    object Value,
    Action<DbParameter> ConfigureParameter
);

/// <summary>
/// The single source of the PostgreSQL page keyset array binding for its production callers: hydration
/// (<c>HydrationBatchBuilder.AddParameters</c>) and the read-acceleration candidate batch. The baseline
/// replay harness owns its binding and checks parity with this one in tests; KeysetSpike obtains this
/// binding through <c>AddParameters</c>.
/// </summary>
internal static class PgsqlKeysetParameterBinder
{
    private static readonly string _parameterName =
        $"@{KeysetTableConventions.PgsqlDocumentIdsParameterName}";

    /// <summary>
    /// The <c>bigint[]</c> parameter type. <see cref="NpgsqlDbType.Array"/> is combined with an element
    /// type by design, though the enum carries no <c>[Flags]</c> attribute.
    /// </summary>
    internal static readonly NpgsqlDbType BigintArrayDbType = (NpgsqlDbType)(
        (int)NpgsqlDbType.Array | (int)NpgsqlDbType.Bigint
    );

    public static PgsqlKeysetParameterBinding Create(PageKeysetSpec keyset)
    {
        ArgumentNullException.ThrowIfNull(keyset);

        return keyset switch
        {
            PageKeysetSpec.Query => new PgsqlKeysetParameterBinding(
                _parameterName,
                DBNull.Value,
                ConfigureParameter
            ),
            PageKeysetSpec.SelectedPage selectedPage => new PgsqlKeysetParameterBinding(
                _parameterName,
                selectedPage.DocumentIds.ToArray(),
                ConfigureParameter
            ),
            PageKeysetSpec.Single => throw new ArgumentException(
                "A single-document keyset binds no PostgreSQL page keyset array.",
                nameof(keyset)
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(keyset),
                keyset,
                "Unexpected PageKeysetSpec variant."
            ),
        };
    }

    private static void ConfigureParameter(DbParameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);

        if (parameter is not NpgsqlParameter npgsqlParameter)
        {
            throw new InvalidOperationException(
                "PostgreSQL page keyset binding requires an NpgsqlParameter instance."
            );
        }

        npgsqlParameter.NpgsqlDbType = BigintArrayDbType;
    }
}
