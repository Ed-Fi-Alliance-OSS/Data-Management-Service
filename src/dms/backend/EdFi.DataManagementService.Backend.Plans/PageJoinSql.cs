// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// The shape of every statement that reads tables by the ids of a page: it starts from the page and seeks each
/// table.
/// </summary>
/// <remarks>
/// SQL Server has to be told to follow that shape. Left to itself it may expand every row of a table before
/// joining the page.
/// </remarks>
internal static class PageJoinSql
{
    /// <remarks>
    /// Leave out <c>KEEPFIXED PLAN</c>: it also stops SQL Server from creating statistics on the page's
    /// temporary table, and without them it expects thousands of rows per page and scans.
    /// </remarks>
    private const string MssqlOptionSql = "OPTION (FORCE ORDER, LOOP JOIN)";

    /// <remarks>
    /// The join order alone does not make SQL Server seek: it may still scan the table once per batch of pages
    /// and look for the ids in the result. Every table read this way has an index that starts with the column
    /// joined to the page: the primary key of a root table, and the clustered or foreign-key index of the
    /// tables below it.
    /// </remarks>
    private const string MssqlTableHintSql = " WITH (FORCESEEK)";

    /// <summary>
    /// Appends the <c>FROM</c> clause that starts from the page and joins a table to it.
    /// </summary>
    public static void AppendFrom(
        SqlWriter writer,
        KeysetTableContract keyset,
        string keysetAlias,
        DbTableName table,
        string tableAlias,
        DbColumnName documentIdColumn
    )
    {
        writer.Append("FROM ").AppendRelation(keyset.Table).AppendLine($" {keysetAlias}");
        AppendJoin(writer, table, tableAlias, documentIdColumn, keysetAlias, keyset.DocumentIdColumnName);
    }

    /// <summary>
    /// Appends the join of one more table by a document id already read.
    /// </summary>
    public static void AppendJoin(
        SqlWriter writer,
        DbTableName table,
        string tableAlias,
        DbColumnName documentIdColumn,
        string sourceAlias,
        DbColumnName sourceColumn
    )
    {
        writer.Append("INNER JOIN ").AppendTable(table).Append($" {tableAlias}");

        if (IsMssql(writer))
        {
            writer.Append(MssqlTableHintSql);
        }

        writer
            .Append($" ON {tableAlias}.")
            .AppendQuoted(documentIdColumn.Value)
            .Append($" = {sourceAlias}.")
            .AppendQuoted(sourceColumn.Value)
            .AppendLine();
    }

    /// <summary>
    /// Ends the statement. Append at the start of a line.
    /// </summary>
    public static void AppendEnd(SqlWriter writer)
    {
        if (IsMssql(writer))
        {
            writer.Append(MssqlOptionSql);
        }

        writer.AppendLine(";");
    }

    private static bool IsMssql(SqlWriter writer) => writer.Dialect.Rules.Dialect is SqlDialect.Mssql;
}
