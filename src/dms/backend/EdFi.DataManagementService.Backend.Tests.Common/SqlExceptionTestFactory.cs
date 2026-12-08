// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Tests.Common;

// SqlClient has no public exception constructor. Keep the provider-specific reflection in test code.
internal static class SqlExceptionTestFactory
{
    public static SqlException Create(params byte[] severities)
    {
        var errors = new List<object>();
        foreach (byte errorClass in severities)
        {
            var error = (SqlError)RuntimeHelpers.GetUninitializedObject(typeof(SqlError));
            typeof(SqlError)
                .GetField("_errorClass", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(error, errorClass);
            errors.Add(error);
        }
        var collection = (SqlErrorCollection)
            RuntimeHelpers.GetUninitializedObject(typeof(SqlErrorCollection));
        typeof(SqlErrorCollection)
            .GetField("_errors", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(collection, errors);
        var exception = (SqlException)RuntimeHelpers.GetUninitializedObject(typeof(SqlException));
        typeof(SqlException)
            .GetField("_errors", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(exception, collection);

        return exception;
    }
}
