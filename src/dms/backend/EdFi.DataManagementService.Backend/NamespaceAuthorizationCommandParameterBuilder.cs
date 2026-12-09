// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Binds runtime parameter values for single-record namespace authorization commands. Distinct from
/// the relationship parameter builder because namespace prefixes bind as a PostgreSQL <c>string[]</c>
/// array (or SQL Server scalar string parameters), never as the long-only claim-EdOrg array path.
/// </summary>
internal static class NamespaceAuthorizationCommandParameterBuilder
{
    public static void AddParameterValues(
        IDictionary<string, object?> parameterValues,
        NamespacePrefixParameterization namespacePrefixParameterization,
        long documentId,
        string? proposedNamespace
    )
    {
        ArgumentNullException.ThrowIfNull(parameterValues);
        ArgumentNullException.ThrowIfNull(namespacePrefixParameterization);

        parameterValues[NamespaceAuthorizationSqlSpecDefaults.DocumentIdParameterName] = documentId;
        parameterValues[NamespaceAuthorizationSqlSpecDefaults.ProposedNamespaceParameterName] =
            proposedNamespace;

        NamespacePrefixParameterValueBinder.Bind(parameterValues, namespacePrefixParameterization);
    }

    /// <summary>
    /// The SQL Server declaration of a write's namespace strings: <c>nvarchar(max)</c>. Prefix patterns are
    /// claim data lengthened by escapes and <c>%</c>, the same rule reads use, and the proposed namespace is a
    /// comparison operand the statement never stores, so <c>max</c> cannot truncate either.
    /// </summary>
    private static readonly Action<DbParameter> _declareWriteNamespaceString =
        MssqlParameterDeclarations.ForString(null);

    private static readonly Action<DbParameter> _typeProposedNamespace = TypeProposedNamespace;

    private static readonly Action<DbParameter> _typeAndDeclareWriteProposedNamespace = dbParameter =>
    {
        TypeProposedNamespace(dbParameter);
        _declareWriteNamespaceString(dbParameter);
    };

    /// <param name="isWrite">
    /// Whether the command authorizes a write. Only then are the SQL Server string parameters declared;
    /// GET-by-ID keeps its declarations.
    /// </param>
    public static RelationalParameter BuildParameter(
        QuerySqlParameter parameter,
        object? value,
        bool isWrite = false
    )
    {
        ArgumentNullException.ThrowIfNull(parameter);

        return parameter.Binding.Kind switch
        {
            QuerySqlParameterBindingKind.Scalar => BuildScalarParameter(parameter, value, isWrite),
            QuerySqlParameterBindingKind.PgsqlArray => new RelationalParameter(
                $"@{parameter.ParameterName}",
                RequireStringList(value, parameter.ParameterName).ToArray()
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(parameter),
                parameter.Binding.Kind,
                "Unsupported namespace authorization parameter binding kind."
            ),
        };
    }

    /// <summary>
    /// The compiler's scalar parameters are the stored <c>DocumentId</c>, the proposed namespace and, on SQL
    /// Server, one <c>LIKE</c> pattern per configured prefix.
    /// </summary>
    private static RelationalParameter BuildScalarParameter(
        QuerySqlParameter parameter,
        object? value,
        bool isWrite
    )
    {
        var name = $"@{parameter.ParameterName}";

        return parameter.ParameterName switch
        {
            NamespaceAuthorizationSqlSpecDefaults.ProposedNamespaceParameterName => new RelationalParameter(
                name,
                value,
                isWrite ? _typeAndDeclareWriteProposedNamespace : _typeProposedNamespace
            ),
            // A non-null long, which SqlClient already declares as bigint.
            NamespaceAuthorizationSqlSpecDefaults.DocumentIdParameterName => new RelationalParameter(
                name,
                value
            ),
            _ => new RelationalParameter(name, value, isWrite ? _declareWriteNamespaceString : null),
        };
    }

    /// <summary>
    /// The compiled check's first use of the proposed namespace is "@p IS NULL OR @p = ''", from which
    /// PostgreSQL cannot infer a null parameter's type (42P08 "could not determine data type of parameter").
    /// Type it explicitly: a null proposed namespace then reaches the ns1|&lt;index&gt;|r branch (a 403
    /// namespace-required denial) instead of failing the write.
    /// </summary>
    private static void TypeProposedNamespace(DbParameter dbParameter) => dbParameter.DbType = DbType.String;

    private static IReadOnlyList<string> RequireStringList(object? value, string parameterName)
    {
        if (value is IReadOnlyList<string> stringValues)
        {
            return stringValues;
        }

        throw new InvalidOperationException(
            $"Namespace authorization array parameter '{parameterName}' requires an IReadOnlyList<string> runtime value."
        );
    }
}
