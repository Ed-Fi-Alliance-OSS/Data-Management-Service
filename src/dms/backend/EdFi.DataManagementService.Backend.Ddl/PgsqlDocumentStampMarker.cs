// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.Ddl;

/// <summary>
/// Emits the PostgreSQL single-document stamp marker. The marker records "document D already carries
/// ContentVersion V stamped in this transaction" in three transaction-local custom settings, so later
/// stamp-trigger firings in the same transaction whose rows all belong to D can skip the diff, the
/// allocation, the <c>dms.Document</c> update and the mirror write.
/// </summary>
/// <remarks>
/// <para>
/// The triggers write the settings transaction-local, so their own marker ends with the transaction. A
/// session can still set the same names itself, and such a value outlives its transaction. The marker
/// therefore names the transaction that recorded it, and a firing reads the document and the version
/// only when that transaction is the current one. The transaction comparison is text against text, so a
/// value that does not carry the current transaction's id can neither match nor fail a cast.
/// </para>
/// <para>
/// The two casts run as statements of their own, after the transaction comparison. PostgreSQL may
/// evaluate a cast inside a larger boolean expression even when an earlier term is false.
/// </para>
/// <para>
/// A hit also requires a primary-key seek proving <c>dms.Document</c> still carries the marker version,
/// so the marker is never trusted without the row agreeing.
/// </para>
/// </remarks>
internal static class PgsqlDocumentStampMarker
{
    public const string TransactionSetting = "dms.stamped_transaction";
    public const string DocumentSetting = "dms.stamped_document";
    public const string VersionSetting = "dms.stamped_version";

    /// <summary>
    /// The variable holding the marker document, or NULL when the current transaction recorded no marker.
    /// </summary>
    public const string DocumentIdVariable = "_markerDocumentId";

    /// <summary>
    /// The variable holding the marker content version.
    /// </summary>
    public const string ContentVersionVariable = "_markerContentVersion";

    /// <summary>
    /// Declares <see cref="DocumentIdVariable"/> and <see cref="ContentVersionVariable"/>. Emit inside
    /// the function's <c>DECLARE</c> section.
    /// </summary>
    public static void EmitDeclarations(SqlWriter writer)
    {
        writer.AppendLine($"{DocumentIdVariable} bigint;");
        writer.AppendLine($"{ContentVersionVariable} bigint;");
    }

    /// <summary>
    /// Loads the marker variables only when the marker was recorded in the current transaction.
    /// </summary>
    /// <remarks>
    /// <c>pg_current_xact_id_if_assigned()</c> assigns no transaction id, so a firing that changes
    /// nothing leaves a read-only transaction read-only. It returns NULL until the transaction has
    /// written, and no marker can exist before that.
    /// </remarks>
    public static void EmitRead(SqlWriter writer)
    {
        writer.AppendLine(
            $"IF current_setting('{TransactionSetting}', true) = pg_current_xact_id_if_assigned()::text THEN"
        );
        using (writer.Indent())
        {
            writer.AppendLine($"{DocumentIdVariable} := current_setting('{DocumentSetting}', true)::bigint;");
            writer.AppendLine(
                $"{ContentVersionVariable} := current_setting('{VersionSetting}', true)::bigint;"
            );
        }
        writer.AppendLine("END IF;");
    }

    /// <summary>
    /// Appends the marker verification predicate: a primary-key seek proving <c>dms.Document</c> still
    /// carries the marker version.
    /// </summary>
    public static void AppendVerified(SqlWriter writer, string documentTable)
    {
        writer.Append("EXISTS (SELECT 1 FROM ");
        writer.Append(documentTable);
        writer.Append(" md WHERE md.\"DocumentId\" = ");
        writer.Append(DocumentIdVariable);
        writer.Append(" AND md.\"ContentVersion\" = ");
        writer.Append(ContentVersionVariable);
        writer.Append(")");
    }

    /// <summary>
    /// Records the marker (transaction-local) for the current transaction.
    /// </summary>
    public static void EmitSet(SqlWriter writer, string documentIdExpression, string versionExpression)
    {
        writer.AppendLine($"PERFORM set_config('{TransactionSetting}', pg_current_xact_id()::text, true);");
        writer.AppendLine($"PERFORM set_config('{DocumentSetting}', {documentIdExpression}::text, true);");
        writer.AppendLine($"PERFORM set_config('{VersionSetting}', {versionExpression}::text, true);");
    }
}
