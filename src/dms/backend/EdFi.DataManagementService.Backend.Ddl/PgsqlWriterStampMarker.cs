// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.Ddl;

/// <summary>
/// The PostgreSQL form of <see cref="MssqlWriterStampMarker"/>: the marker with which the write path tells
/// the stamping triggers "this transaction creates document D and has set its stamps".
/// </summary>
/// <remarks>
/// <para>
/// The marker is held in two transaction-local settings. A third one holds the version. The triggers do not
/// read it: it carries the value from one statement of the write to the next, as the setting of the document
/// does too. SQL Server uses batch variables for that.
/// </para>
/// <para>
/// A session can set the same names itself, to any text, and such a value outlives its transaction. The
/// triggers therefore compare the settings as text and never cast them; see
/// <see cref="PgsqlDocumentStampMarker"/>.
/// </para>
/// </remarks>
internal static class PgsqlWriterStampMarker
{
    public const string TransactionSetting = "dms.writer_transaction";
    public const string DocumentSetting = "dms.writer_document";
    public const string VersionSetting = "dms.writer_version";

    /// <summary>The document the write path is writing.</summary>
    public const string DocumentIdSql = $"current_setting('{DocumentSetting}')::bigint";

    /// <summary>The version the write path allocated.</summary>
    public const string ContentVersionSql = $"current_setting('{VersionSetting}')::bigint";

    private const string DocumentSettingSql = $"current_setting('{DocumentSetting}', true)";

    private const string IsOfThisTransactionSql =
        $"current_setting('{TransactionSetting}', true) = pg_current_xact_id_if_assigned()::text";

    /// <summary>
    /// Builds the select-list items with which the write path records the marker, before it adds a row to any
    /// table that carries a stamping trigger.
    /// </summary>
    public static string BuildSet(string documentIdSql, string contentVersionSql) => $"""
        set_config('{TransactionSetting}', pg_current_xact_id()::text, true),
        set_config('{DocumentSetting}', ({documentIdSql})::text, true),
        set_config('{VersionSetting}', ({contentVersionSql})::text, true)
        """;

    /// <summary>
    /// The predicate "the marker belongs to this transaction, and the row this row-level firing adds belongs to
    /// its document".
    /// </summary>
    public static string CoversNewRowSql(string quotedKeyColumn) =>
        $"{IsOfThisTransactionSql} AND {DocumentSettingSql} = NEW.{quotedKeyColumn}::text";

    /// <summary>
    /// The predicate "the marker belongs to this transaction, and every row of
    /// <paramref name="transitionTable"/> belongs to its document".
    /// </summary>
    public static string CoversNewRowsSql(string quotedKeyColumn, string transitionTable) =>
        $"{IsOfThisTransactionSql} AND NOT EXISTS (SELECT 1 FROM {transitionTable} t WHERE t.{quotedKeyColumn}::text IS DISTINCT FROM {DocumentSettingSql})";
}
