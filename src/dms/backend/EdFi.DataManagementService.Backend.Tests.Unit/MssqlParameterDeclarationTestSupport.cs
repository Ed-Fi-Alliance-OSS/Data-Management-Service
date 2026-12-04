// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// Binds <see cref="RelationalParameter"/>s to real <see cref="SqlParameter"/>s the way the command executors do
/// (name, value, then the configurator), so tests read the declaration a provider would send. No connection
/// is opened.
/// </summary>
internal static class MssqlParameterDeclarationTestSupport
{
    public static SqlParameter BindSql(RelationalParameter parameter)
    {
        using var command = new SqlCommand();
        return (SqlParameter)Bind(command, parameter);
    }

    public static (SqlDbType SqlDbType, int Size, byte Precision, byte Scale) Declaration(
        RelationalParameter parameter
    )
    {
        var sqlParameter = BindSql(parameter);
        return (sqlParameter.SqlDbType, sqlParameter.Size, sqlParameter.Precision, sqlParameter.Scale);
    }

    /// <summary>The SQL Server declaration of every parameter of <paramref name="command"/>, by name.</summary>
    public static Dictionary<
        string,
        (SqlDbType SqlDbType, int Size, byte Precision, byte Scale)
    > Declarations(RelationalCommand command) =>
        command.Parameters.ToDictionary(parameter => parameter.Name, Declaration, StringComparer.Ordinal);

    private static DbParameter Bind(DbCommand command, RelationalParameter parameter)
    {
        var dbParameter = command.CreateParameter();
        dbParameter.ParameterName = parameter.Name;
        dbParameter.Value = parameter.Value ?? DBNull.Value;
        parameter.ConfigureParameter?.Invoke(dbParameter);
        return dbParameter;
    }
}
