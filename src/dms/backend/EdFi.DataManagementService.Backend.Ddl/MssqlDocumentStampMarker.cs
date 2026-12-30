// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.Ddl;

/// <summary>
/// Emits the SQL Server single-document stamp marker. The marker records "document D already carries
/// ContentVersion V stamped in this transaction" so later stamp-trigger firings in the same transaction
/// whose rows all belong to D can skip the diff, the allocation, the <c>dms.Document</c> update and the
/// mirror write.
/// </summary>
/// <remarks>
/// <para>
/// The marker lives in the session context and names the transaction (<c>CURRENT_TRANSACTION_ID()</c>)
/// and the database (<c>DB_ID()</c>) that recorded it. A later transaction on the same session never
/// matches it. Session context belongs to the connection, and one transaction can change two DMS
/// databases, so a marker recorded in one database must not match a firing in the other.
/// </para>
/// <para>
/// Session context is not transactional: a rollback to a savepoint leaves a stale marker behind. The
/// marker is therefore never trusted on its own; a hit also requires a primary-key seek proving
/// <c>dms.Document</c> still carries the marker version.
/// </para>
/// <para>
/// The keys are distinct from the stamp clock's keys because the clock's transaction key can be
/// refreshed in a later transaction while the marker document and version are stale.
/// </para>
/// </remarks>
internal static class MssqlDocumentStampMarker
{
    public const string TransactionIdKey = "dms.MarkerTransactionId";
    public const string DatabaseIdKey = "dms.MarkerDatabaseId";
    public const string DocumentIdKey = "dms.MarkerDocumentId";
    public const string ContentVersionKey = "dms.MarkerContentVersion";

    /// <summary>
    /// The variable holding the marker document, or NULL when no marker exists for the current
    /// transaction.
    /// </summary>
    public const string DocumentIdVariable = "@markerDocumentId";

    /// <summary>
    /// The variable holding the marker content version.
    /// </summary>
    public const string ContentVersionVariable = "@markerContentVersion";

    /// <summary>
    /// Declares <see cref="DocumentIdVariable"/> and <see cref="ContentVersionVariable"/> and loads
    /// them only when the marker was recorded in the current transaction and the current database.
    /// </summary>
    public static void EmitRead(SqlWriter writer)
    {
        writer.AppendLine($"DECLARE {DocumentIdVariable} bigint;");
        writer.AppendLine($"DECLARE {ContentVersionVariable} bigint;");
        writer.AppendLine(
            $"IF CAST(SESSION_CONTEXT(N'{TransactionIdKey}') AS bigint) = CURRENT_TRANSACTION_ID()"
        );
        using (writer.Indent())
        {
            writer.AppendLine($"AND CAST(SESSION_CONTEXT(N'{DatabaseIdKey}') AS int) = DB_ID()");
        }
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            writer.AppendLine(
                $"SET {DocumentIdVariable} = CAST(SESSION_CONTEXT(N'{DocumentIdKey}') AS bigint);"
            );
            writer.AppendLine(
                $"SET {ContentVersionVariable} = CAST(SESSION_CONTEXT(N'{ContentVersionKey}') AS bigint);"
            );
        }
        writer.AppendLine("END");
    }

    /// <summary>
    /// Appends the "every row of <paramref name="rowImage"/> belongs to the marker document" predicate.
    /// </summary>
    public static void AppendAllRowsBelongToMarker(SqlWriter writer, string rowImage, string quotedKeyColumn)
    {
        writer.Append("NOT EXISTS (SELECT 1 FROM ");
        writer.Append(rowImage);
        writer.Append(" WHERE ");
        writer.Append(quotedKeyColumn);
        writer.Append(" <> ");
        writer.Append(DocumentIdVariable);
        writer.Append(" OR ");
        writer.Append(quotedKeyColumn);
        writer.Append(" IS NULL)");
    }

    /// <summary>
    /// Appends the marker verification predicate: a scalar primary-key seek proving
    /// <c>dms.Document</c> still carries the marker version.
    /// </summary>
    public static void AppendVerified(SqlWriter writer, string documentTable)
    {
        writer.Append("EXISTS (SELECT 1 FROM ");
        writer.Append(documentTable);
        writer.Append(" WHERE [DocumentId] = ");
        writer.Append(DocumentIdVariable);
        writer.Append(" AND [ContentVersion] = ");
        writer.Append(ContentVersionVariable);
        writer.Append(")");
    }

    /// <summary>
    /// Declares the variables of <see cref="EmitSet"/>. A trigger needs them once, however many of its branches
    /// record the marker.
    /// </summary>
    public static void EmitDeclarations(SqlWriter writer)
    {
        // Procedure arguments cannot be function calls, hence the first two.
        writer.AppendLine("DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();");
        writer.AppendLine("DECLARE @newMarkerDatabaseId int = DB_ID();");
        writer.AppendLine("DECLARE @newMarkerDocumentId bigint;");
        writer.AppendLine("DECLARE @newMarkerContentVersion bigint;");
    }

    /// <summary>
    /// Records the marker from the only row of <paramref name="source"/>, a table with the columns
    /// <c>DocumentId</c> and <c>ContentVersion</c> and, if it has more rows, a WHERE clause.
    /// </summary>
    public static void EmitSet(SqlWriter writer, string source)
    {
        writer.AppendLine(
            $"SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM {source};"
        );
        writer.AppendLine(
            $"EXEC sys.sp_set_session_context @key = N'{TransactionIdKey}', @value = @newMarkerTransactionId;"
        );
        writer.AppendLine(
            $"EXEC sys.sp_set_session_context @key = N'{DatabaseIdKey}', @value = @newMarkerDatabaseId;"
        );
        writer.AppendLine(
            $"EXEC sys.sp_set_session_context @key = N'{DocumentIdKey}', @value = @newMarkerDocumentId;"
        );
        writer.AppendLine(
            $"EXEC sys.sp_set_session_context @key = N'{ContentVersionKey}', @value = @newMarkerContentVersion;"
        );
    }
}
