// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Emits the page-scoping clauses shared by projection source branches. Scoping is split into a
/// from phase and a where phase so a caller can place additional FROM-clause sources between them.
/// </summary>
internal static class ProjectionSourceFilterSql
{
    /// <summary>
    /// Appends the <c>FROM</c> clause of a projection source, joined to the page keyset. The single-document
    /// filter joins nothing and scopes through a <c>WHERE</c> predicate instead.
    /// </summary>
    public static void AppendSourceFrom(
        SqlWriter writer,
        DbTableName table,
        string tableAlias,
        DbColumnName rootScopeLocatorColumn,
        ProjectionSourceFilter sourceFilter
    )
    {
        if (sourceFilter.KeysetTable is null)
        {
            writer.Append("FROM ").AppendTable(table).AppendLine($" {tableAlias}");
            return;
        }

        PageJoinSql.AppendFrom(
            writer,
            sourceFilter.KeysetTable,
            PlanNamingConventions.GetFixedAlias(PlanSqlAliasRole.Keyset),
            table,
            tableAlias,
            rootScopeLocatorColumn
        );
    }

    /// <summary>
    /// Appends the WHERE clause for a projection source: the single-document root-scope predicate
    /// when the filter is not keyset-based, followed by the non-null predicate on the projected
    /// value.
    /// </summary>
    /// <param name="nonNullAlias">
    /// Alias owning the projected value. This is the source table for a single-column branch and
    /// the correlated row-set alias for a branch that expands several columns.
    /// </param>
    public static void AppendSourceWhere(
        SqlWriter writer,
        string tableAlias,
        DbColumnName rootScopeLocatorColumn,
        string nonNullAlias,
        DbColumnName nonNullColumn,
        ProjectionSourceFilter sourceFilter
    )
    {
        writer.Append("WHERE ");

        if (sourceFilter.KeysetTable is null)
        {
            AppendQualifiedColumn(writer, tableAlias, rootScopeLocatorColumn);
            writer.Append(" = ");
            writer.AppendParameter(HydrationSqlConventions.SingleDocumentIdParameterName);
            writer.AppendLine();
            writer.Append("AND ");
        }

        AppendQualifiedColumn(writer, nonNullAlias, nonNullColumn);
        writer.AppendLine(" IS NOT NULL");
    }

    private static void AppendQualifiedColumn(SqlWriter writer, string tableAlias, DbColumnName columnName)
    {
        writer.Append($"{tableAlias}.").AppendQuoted(columnName.Value);
    }
}

internal sealed record ProjectionSourceFilter(KeysetTableContract? KeysetTable)
{
    public static ProjectionSourceFilter SingleDocument { get; } = new(KeysetTable: null);

    public static ProjectionSourceFilter Keyset(KeysetTableContract keysetTable)
    {
        ArgumentNullException.ThrowIfNull(keysetTable);

        return new ProjectionSourceFilter(keysetTable);
    }
}
