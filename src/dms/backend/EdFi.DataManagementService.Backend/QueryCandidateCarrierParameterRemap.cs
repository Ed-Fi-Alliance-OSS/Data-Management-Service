// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Moves a planned query parameter off the name of a batch variable the candidate-metadata command
/// declares, for that one command. The SQL Server candidate batch declares its JSON page carrier under the
/// first name no planned parameter takes (compared case-insensitively, as variable names follow the
/// instance collation); moving the colliding parameter first keeps the carrier at its default name, so the
/// candidate command keeps one shape whatever the query fields are named.
/// </summary>
/// <remarks>
/// The result is a local of the candidate command and is never stored or returned to a caller: the
/// hydration batch, the selected-page hydration, and the relational fallback keep the planned query,
/// whose text and binding are unchanged. Only the colliding name and its tokens change; every value,
/// binding, and the order of both parameter inventories are kept.
/// </remarks>
internal static class QueryCandidateCarrierParameterRemap
{
    /// <summary>
    /// Returns <paramref name="plannedQuery" /> itself when no planned parameter is named
    /// <paramref name="carrierBareName" />; otherwise a copy in which that parameter is named the first
    /// <c>&lt;carrier&gt;_&lt;n&gt;</c>, n ≥ 2, that neither parameter inventory nor any parameter value key
    /// takes, compared case-insensitively.
    /// </summary>
    public static PageKeysetSpec.Query MoveOffCarrier(
        PageKeysetSpec.Query plannedQuery,
        string carrierBareName
    )
    {
        ArgumentNullException.ThrowIfNull(plannedQuery);
        ArgumentException.ThrowIfNullOrWhiteSpace(carrierBareName);

        var plan = plannedQuery.Plan;
        QuerySqlParameter[] plannedParameters =
        [
            .. plan.PageParametersInOrder,
            .. plan.TotalCountParametersInOrder ?? [],
        ];

        if (
            !Array.Exists(plannedParameters, parameter => IsCarrier(parameter.ParameterName, carrierBareName))
        )
        {
            return plannedQuery;
        }

        RequireOneColliderDeclaration(plannedParameters, carrierBareName);

        var replacementName = FirstFreeName(
            plannedParameters,
            plannedQuery.ParameterValues.Keys,
            carrierBareName
        );

        string Rename(string name) => IsCarrier(name, carrierBareName) ? replacementName : name;

        QuerySqlParameter Move(QuerySqlParameter parameter) =>
            parameter with
            {
                ParameterName = Rename(parameter.ParameterName),
            };

        // Every planned name maps to itself except the collider, so a token the plan does not declare
        // still fails the strict rewrite instead of passing through unbound. Tokens are looked up
        // case-insensitively, as SQL Server resolves a variable whatever its spelling, so every spelling of
        // the collider moves to the one replacement. A replacement takes the whole token's place, so it
        // carries its own '@'.
        Dictionary<string, string> tokenReplacements = new(StringComparer.OrdinalIgnoreCase);

        foreach (var name in plannedParameters.Select(static parameter => parameter.ParameterName))
        {
            tokenReplacements[name] = $"@{Rename(name)}";
        }

        return plannedQuery with
        {
            Plan = plan with
            {
                // Only the SQL Server candidate batch declares this carrier, so its SQL is SQL Server's.
                PageDocumentIdSql = RelationalParameterTokenRewriter.Rewrite(
                    plan.PageDocumentIdSql,
                    SqlDialect.Mssql,
                    tokenReplacements
                ),
                PageStatementOptionSql = plan.PageStatementOptionSql is null
                    ? null
                    : RelationalParameterTokenRewriter.Rewrite(
                        plan.PageStatementOptionSql,
                        SqlDialect.Mssql,
                        tokenReplacements
                    ),
                TotalCountSql = plan.TotalCountSql is null
                    ? null
                    : RelationalParameterTokenRewriter.Rewrite(
                        plan.TotalCountSql,
                        SqlDialect.Mssql,
                        tokenReplacements
                    ),
                PageParametersInOrder = [.. plan.PageParametersInOrder.Select(Move)],
                TotalCountParametersInOrder = plan.TotalCountParametersInOrder is { } totalCountParameters
                    ? [.. totalCountParameters.Select(Move)]
                    : null,
            },
            ParameterValues = MoveValues(
                plannedQuery.ParameterValues,
                plannedParameters,
                carrierBareName,
                replacementName
            ),
        };
    }

    private static string FirstFreeName(
        IEnumerable<QuerySqlParameter> plannedParameters,
        IEnumerable<string> parameterValueNames,
        string carrierBareName
    )
    {
        // A value key occupies its name even when no inventory declares it, so the collider never moves
        // onto it.
        var takenNames = plannedParameters
            .Select(static parameter => parameter.ParameterName)
            .Concat(parameterValueNames)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suffix = 2;

        while (takenNames.Contains($"{carrierBareName}_{suffix}"))
        {
            suffix++;
        }

        return $"{carrierBareName}_{suffix}";
    }

    /// <summary>
    /// Keys the moved plan's values ordinally by the names it declares. Each declared parameter is resolved
    /// through the caller's own lookup, which may match names its own way, so a value the planned query
    /// binds is still bound. The one entry that supplied the collider moves to the replacement; every
    /// other entry keeps its own key. A declared parameter the caller's lookup cannot resolve gets no
    /// value, so the binder still reports it missing.
    /// </summary>
    private static Dictionary<string, object?> MoveValues(
        IReadOnlyDictionary<string, object?> parameterValues,
        IReadOnlyList<QuerySqlParameter> plannedParameters,
        string carrierBareName,
        string replacementName
    )
    {
        Dictionary<string, object?> moved = new(StringComparer.Ordinal);
        string? colliderName = null;

        // In binding order, so when the inventories spell the collider differently its value is the one
        // the binder looks up first.
        foreach (var name in plannedParameters.Select(static parameter => parameter.ParameterName))
        {
            var isCarrier = IsCarrier(name, carrierBareName);
            colliderName ??= isCarrier ? name : null;

            if (parameterValues.TryGetValue(name, out var value))
            {
                moved.TryAdd(isCarrier ? replacementName : name, value);
            }
        }

        var supplierKey = colliderName is null ? null : FindSupplierKey(parameterValues, colliderName);

        foreach (var (key, value) in parameterValues)
        {
            if (!string.Equals(key, supplierKey, StringComparison.Ordinal))
            {
                moved.TryAdd(key, value);
            }
        }

        return moved;
    }

    /// <summary>
    /// The key of the entry the caller's lookup returns for <paramref name="declaredName" />: the key
    /// spelled exactly like it when there is one, otherwise, under a lookup that matched another
    /// spelling, the only key equal to it ignoring case. <see langword="null" /> when the lookup finds no
    /// value or the entry cannot be told apart.
    /// </summary>
    private static string? FindSupplierKey(
        IReadOnlyDictionary<string, object?> parameterValues,
        string declaredName
    )
    {
        if (!parameterValues.ContainsKey(declaredName))
        {
            return null;
        }

        string[] caseVariants =
        [
            .. parameterValues.Keys.Where(key =>
                string.Equals(key, declaredName, StringComparison.OrdinalIgnoreCase)
            ),
        ];

        return Array.Find(caseVariants, key => string.Equals(key, declaredName, StringComparison.Ordinal))
            ?? (caseVariants.Length == 1 ? caseVariants[0] : null);
    }

    private static bool IsCarrier(string parameterName, string carrierBareName) =>
        string.Equals(parameterName, carrierBareName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Refuses declarations named like the carrier that are not one parameter. The binder treats names
    /// that differ only in case as one parameter and refuses two such declarations unless they are
    /// record-equal; moving them to one suffixed name would otherwise merge them silently, binding the
    /// first one's value for both. Repeated identical declarations are one parameter and stay valid.
    /// </summary>
    private static void RequireOneColliderDeclaration(
        IReadOnlyList<QuerySqlParameter> plannedParameters,
        string carrierBareName
    )
    {
        QuerySqlParameter? first = null;

        foreach (var parameter in plannedParameters)
        {
            if (!IsCarrier(parameter.ParameterName, carrierBareName))
            {
                continue;
            }

            first ??= parameter;

            if (first != parameter)
            {
                throw new InvalidOperationException(
                    $"Query parameters '{first.ParameterName}' and '{parameter.ParameterName}' are named like "
                        + $"the candidate carrier '@{carrierBareName}' with conflicting binding metadata, so "
                        + "they cannot move to one parameter."
                );
            }
        }
    }
}
