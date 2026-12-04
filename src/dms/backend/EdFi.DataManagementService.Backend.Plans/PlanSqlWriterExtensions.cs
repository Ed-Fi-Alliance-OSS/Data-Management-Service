// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Shared SQL writer helpers for plan/query SQL generation.
/// </summary>
public static partial class PlanSqlWriterExtensions
{
    private const string BareParameterNamePattern = "^[a-zA-Z_][a-zA-Z0-9_]*$";

    // A dotted custom setting name; it is embedded in a string literal, so it must not contain a quote.
    private const string CarrierSettingNamePattern = "^[a-z_][a-z0-9_]*(\\.[a-z_][a-z0-9_]*)+$";

    // The keyset relations expose the document-id column the keyset contract names for every dialect.
    private const string KeysetDocumentIdColumnName = KeysetTableConventions.DocumentIdColumnNameValue;

    /// <summary>
    /// Appends a parameter placeholder (<c>@name</c>) from a bare parameter name.
    /// </summary>
    /// <param name="writer">The SQL writer.</param>
    /// <param name="bareName">Bare parameter name without prefix (for example, <c>offset</c>).</param>
    /// <returns>The same writer for fluent chaining.</returns>
    public static SqlWriter AppendParameter(this SqlWriter writer, string bareName)
    {
        ArgumentNullException.ThrowIfNull(writer);

        ValidateBareParameterName(bareName, nameof(bareName));
        return writer.Append($"@{bareName}");
    }

    /// <summary>
    /// Appends a relation reference using canonical qualification rules.
    /// </summary>
    /// <param name="writer">The SQL writer.</param>
    /// <param name="relation">The relation reference to append.</param>
    /// <returns>The same writer for fluent chaining.</returns>
    public static SqlWriter AppendRelation(this SqlWriter writer, SqlRelationRef relation)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(relation);

        return relation switch
        {
            SqlRelationRef.PhysicalTable physicalTable => writer.AppendTable(physicalTable.Table),
            SqlRelationRef.TempTable tempTable => writer.AppendQuoted(tempTable.Name),
            SqlRelationRef.PgsqlPageKeyset pageKeyset => AppendPgsqlPageKeyset(writer, pageKeyset),
            SqlRelationRef.PgsqlSingleDocumentKeyset singleDocumentKeyset => AppendPgsqlSingleDocumentKeyset(
                writer,
                singleDocumentKeyset
            ),
            SqlRelationRef.MssqlJsonPageKeyset jsonPageKeyset => AppendMssqlJsonPageKeyset(
                writer,
                jsonPageKeyset
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(relation),
                relation,
                "Unsupported relation reference."
            ),
        };
    }

    /// <summary>
    /// Renders the PostgreSQL page keyset as a one-line derived table with the keyset table's columns.
    /// A bound array supplies the ids in its order, with a 0-based ordinal; a <c>NULL</c> array reads the
    /// transaction-local carrier instead, with a <c>NULL</c> ordinal. The text stays on one line and holds
    /// no comment, no dollar quote, and no prefixed literal, because plan-shape and replay tooling parse
    /// the statements that embed it.
    /// </summary>
    private static SqlWriter AppendPgsqlPageKeyset(SqlWriter writer, SqlRelationRef.PgsqlPageKeyset relation)
    {
        RequireRelationDialect(writer, relation, SqlDialect.Pgsql);
        ValidateBareParameterName(relation.DocumentIdsParameterName, nameof(relation));
        ValidateCarrierSettingName(relation.CarrierSettingName, nameof(relation));

        var documentId = writer.Dialect.QuoteIdentifier(KeysetDocumentIdColumnName);
        var ordinal = writer.Dialect.QuoteIdentifier(HydrationSqlConventions.SelectedPageOrdinalColumnName);
        var ids = $"CAST(@{relation.DocumentIdsParameterName} AS bigint[])";

        return writer.Append(
            $"(SELECT u.{documentId}, CASE WHEN {ids} IS NULL THEN NULL ELSE CAST(u.{ordinal} - 1 AS int) END AS {ordinal} "
                + $"FROM unnest(COALESCE({ids}, CAST(string_to_array(current_setting('{relation.CarrierSettingName}', true), ',') AS bigint[]))) "
                + $"WITH ORDINALITY AS u({documentId}, {ordinal}))"
        );
    }

    /// <summary>
    /// Renders a PostgreSQL single-document keyset as a one-line, one-row derived table with the keyset
    /// table's columns. The row is filtered by the guard predicate when one is supplied, so a false guard
    /// yields no row; no array parameter and no carrier are read.
    /// </summary>
    private static SqlWriter AppendPgsqlSingleDocumentKeyset(
        SqlWriter writer,
        SqlRelationRef.PgsqlSingleDocumentKeyset relation
    )
    {
        RequireRelationDialect(writer, relation, SqlDialect.Pgsql);
        ValidateBareParameterName(relation.DocumentIdParameterName, nameof(relation));

        if (
            relation.GuardPredicateSql is { } guard
            && (string.IsNullOrWhiteSpace(guard) || guard.IndexOfAny('\r', '\n') >= 0)
        )
        {
            throw new ArgumentException(
                "Guard predicate cannot be whitespace or contain carriage return or newline characters.",
                nameof(relation)
            );
        }

        var documentId = writer.Dialect.QuoteIdentifier(KeysetDocumentIdColumnName);
        var ordinal = writer.Dialect.QuoteIdentifier(HydrationSqlConventions.SelectedPageOrdinalColumnName);

        // A one-row derived table rather than an array: the composite statement rewriter's lexer reads a
        // '[' as the start of a bracketed identifier, so a parameter inside ARRAY[...] would be hidden
        // from the rewrite that substitutes it.
        writer.Append(
            $"(SELECT CAST(@{relation.DocumentIdParameterName} AS bigint) AS {documentId}, CAST(NULL AS int) AS {ordinal}"
        );

        if (relation.GuardPredicateSql is { } guardPredicate)
        {
            writer.Append($" WHERE {guardPredicate}");
        }

        return writer.Append(")");
    }

    /// <summary>
    /// Renders the SQL Server candidate-metadata page keyset as a one-line derived table with the keyset
    /// table's columns, read from the JSON batch variable with <c>OPENJSON</c>, with a <c>NULL</c> ordinal.
    /// </summary>
    private static SqlWriter AppendMssqlJsonPageKeyset(
        SqlWriter writer,
        SqlRelationRef.MssqlJsonPageKeyset relation
    )
    {
        RequireRelationDialect(writer, relation, SqlDialect.Mssql);
        ValidateBareParameterName(relation.CarrierVariableName, nameof(relation));

        var documentId = writer.Dialect.QuoteIdentifier(KeysetDocumentIdColumnName);
        var ordinal = writer.Dialect.QuoteIdentifier(HydrationSqlConventions.SelectedPageOrdinalColumnName);

        return writer.Append(
            $"(SELECT kj.{documentId}, CAST(NULL AS int) AS {ordinal} FROM OPENJSON(@{relation.CarrierVariableName}) "
                + $"WITH ({documentId} bigint '$.{KeysetDocumentIdColumnName}') kj)"
        );
    }

    /// <summary>
    /// Validates a dotted custom setting name before it is embedded in a string literal.
    /// </summary>
    internal static void ValidateCarrierSettingName(string carrierSettingName, string paramName)
    {
        if (!CarrierSettingNameRegex().IsMatch(carrierSettingName))
        {
            throw new ArgumentException(
                $"Carrier setting name must match pattern '{CarrierSettingNamePattern}'.",
                paramName
            );
        }
    }

    private static void RequireRelationDialect(SqlWriter writer, SqlRelationRef relation, SqlDialect dialect)
    {
        if (writer.Dialect.Rules.Dialect != dialect)
        {
            throw new InvalidOperationException(
                $"Relation '{relation.GetType().Name}' renders only for {dialect}, not for "
                    + $"{writer.Dialect.Rules.Dialect}."
            );
        }
    }

    /// <summary>
    /// Appends a multi-line <c>WHERE</c> clause using canonical uppercase keywords and indentation.
    /// </summary>
    /// <param name="writer">The SQL writer.</param>
    /// <param name="predicateCount">Number of predicates to emit.</param>
    /// <param name="appendPredicateSql">Callback that appends each predicate SQL fragment by index.</param>
    /// <returns>The same writer for fluent chaining.</returns>
    public static SqlWriter AppendWhereClause(
        this SqlWriter writer,
        int predicateCount,
        Action<SqlWriter, int> appendPredicateSql
    )
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(appendPredicateSql);

        if (predicateCount < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(predicateCount),
                predicateCount,
                "Predicate count cannot be negative."
            );
        }

        if (predicateCount == 0)
        {
            return writer;
        }

        writer.AppendLine("WHERE");

        using (writer.Indent())
        {
            for (var index = 0; index < predicateCount; index++)
            {
                writer.Append(index == 0 ? "(" : "AND (");
                appendPredicateSql(writer, index);
                writer.AppendLine(")");
            }
        }

        return writer;
    }

    /// <summary>
    /// Appends a multi-line <c>WHERE</c> clause using canonical uppercase keywords and indentation.
    /// </summary>
    /// <param name="writer">The SQL writer.</param>
    /// <param name="predicates">Predicate SQL fragments without surrounding parentheses.</param>
    /// <returns>The same writer for fluent chaining.</returns>
    public static SqlWriter AppendWhereClause(this SqlWriter writer, IReadOnlyList<string> predicates)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(predicates);

        return writer.AppendWhereClause(
            predicates.Count,
            (predicateWriter, index) => predicateWriter.Append(ValidateAndTrimPredicate(predicates, index))
        );
    }

    private static string ValidateAndTrimPredicate(IReadOnlyList<string> predicates, int index)
    {
        var predicate = predicates[index];

        if (predicate is null)
        {
            throw new ArgumentException(
                $"Predicate at index {index} cannot be null or whitespace.",
                nameof(predicates)
            );
        }

        if (predicate.IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException(
                $"Predicate at index {index} cannot contain carriage return or newline characters.",
                nameof(predicates)
            );
        }

        if (string.IsNullOrWhiteSpace(predicate))
        {
            throw new ArgumentException(
                $"Predicate at index {index} cannot be null or whitespace.",
                nameof(predicates)
            );
        }

        return predicate.Trim();
    }

    /// <summary>
    /// Validates a bare parameter name.
    /// </summary>
    /// <param name="bareName">Bare parameter name to validate.</param>
    /// <param name="argumentName">Argument name used for thrown exceptions.</param>
    /// <exception cref="ArgumentException">Thrown when the value is null/whitespace or violates the allowed pattern.</exception>
    public static void ValidateBareParameterName(string bareName, string argumentName)
    {
        if (string.IsNullOrWhiteSpace(bareName))
        {
            throw new ArgumentException("Parameter name cannot be null or whitespace.", argumentName);
        }

        if (!BareParameterNameRegex().IsMatch(bareName))
        {
            throw new ArgumentException(
                $"Parameter name must match pattern '{BareParameterNamePattern}'.",
                argumentName
            );
        }
    }

    /// <summary>
    /// Gets the compiled regular expression used to validate bare parameter names.
    /// </summary>
    [GeneratedRegex(BareParameterNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex BareParameterNameRegex();

    [GeneratedRegex(CarrierSettingNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex CarrierSettingNameRegex();
}
