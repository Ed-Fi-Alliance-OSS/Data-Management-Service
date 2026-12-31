// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Ddl;

/// <summary>
/// The marker with which the SQL Server write path tells the stamping triggers "this transaction creates
/// document D and has set its stamps". A firing for rows added to D then leaves right away. The triggers stamp
/// every other change: an update, a delete, SQL run by hand, and a foreign-key cascade into another document.
/// </summary>
/// <remarks>
/// <para>
/// The marker names the transaction and the database besides the document. They keep it from matching a later
/// transaction on the same session, or a trigger of another database that the same transaction changes.
/// </para>
/// <para>
/// Unlike <see cref="MssqlDocumentStampMarker"/>, which a trigger records for the firings that follow it,
/// this marker is not verified against <c>dms.Document</c>. That check exists because session context
/// survives a rollback to a savepoint, and the write path uses no savepoints.
/// </para>
/// </remarks>
internal static class MssqlWriterStampMarker
{
    public const string TransactionIdKey = "dms.WriterTransactionId";
    public const string DatabaseIdKey = "dms.WriterDatabaseId";
    public const string DocumentIdKey = "dms.WriterDocumentId";

    private const string TransactionIdVariableName = "dms_writer_transaction_id";
    private const string DatabaseIdVariableName = "dms_writer_database_id";

    private const string DocumentIdVariable = "@writerDocumentId";

    /// <summary>
    /// Bare names of the variables <see cref="BuildSet"/> declares.
    /// </summary>
    public static IReadOnlyList<string> WriterVariableNames { get; } =
    [TransactionIdVariableName, DatabaseIdVariableName];

    /// <summary>
    /// Builds the statements with which the write path records the marker, before it adds a row to any table
    /// that carries a stamping trigger.
    /// </summary>
    /// <remarks>
    /// The write counters count the rows the triggers stamp. While they observe a write, the marker is left
    /// out and the triggers do and report that work. The procedure takes its arguments by position, because the
    /// write path reads every <c>@name</c> of a statement as one of its parameters.
    /// </remarks>
    public static string BuildSet(string documentIdVariable) => $"""
        DECLARE @{TransactionIdVariableName} bigint = CURRENT_TRANSACTION_ID(), @{DatabaseIdVariableName} int = DB_ID();
        IF SESSION_CONTEXT(N'{CanonicalWriteObservationProtocol.SessionContextKey}') IS NULL
        BEGIN
            EXEC sys.sp_set_session_context N'{TransactionIdKey}', @{TransactionIdVariableName};
            EXEC sys.sp_set_session_context N'{DatabaseIdKey}', @{DatabaseIdVariableName};
            EXEC sys.sp_set_session_context N'{DocumentIdKey}', {documentIdVariable};
        END;
        """;

    /// <summary>
    /// Declares the trigger variable that holds the document of the marker, and loads it only when the marker
    /// was recorded in the current transaction and the current database.
    /// </summary>
    public static void EmitRead(SqlWriter writer)
    {
        writer.AppendLine($"DECLARE {DocumentIdVariable} bigint;");
        writer.AppendLine(
            $"IF CAST(SESSION_CONTEXT(N'{TransactionIdKey}') AS bigint) = CURRENT_TRANSACTION_ID()"
        );
        using (writer.Indent())
        {
            writer.AppendLine($"AND CAST(SESSION_CONTEXT(N'{DatabaseIdKey}') AS int) = DB_ID()");
            writer.AppendLine(
                $"SET {DocumentIdVariable} = CAST(SESSION_CONTEXT(N'{DocumentIdKey}') AS bigint);"
            );
        }
    }

    /// <summary>
    /// Emits <c>IF</c> with the predicate "there is a marker, and every inserted row belongs to its document".
    /// </summary>
    public static void EmitIfCoversInsertedRows(SqlWriter writer, string quotedKeyColumn)
    {
        writer.AppendLine($"IF {DocumentIdVariable} IS NOT NULL");
        using (writer.Indent())
        {
            writer.AppendLine(
                $"AND NOT EXISTS (SELECT 1 FROM inserted WHERE {quotedKeyColumn} <> {DocumentIdVariable} OR {quotedKeyColumn} IS NULL)"
            );
        }
    }
}
