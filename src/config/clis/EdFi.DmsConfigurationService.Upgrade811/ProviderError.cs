// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class ProviderError
{
    // Provider messages and exception data can contain connection details or document contents.
    internal static string AppendCode(string detail, Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            switch (error)
            {
                case SqlException sql:
                    return $"{detail} SQL Server error {sql.Number}.";
                case PostgresException { SqlState: { Length: 5 } state }
                    when state.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)):
                    return $"{detail} PostgreSQL SQLSTATE {state}.";
            }
        }
        return detail;
    }
}
