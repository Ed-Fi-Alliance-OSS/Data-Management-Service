// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Ddl;

internal static class MssqlCanonicalWriteObservationEmitter
{
    public static void EmitDeclarations(SqlWriter writer)
    {
        writer.AppendLine("DECLARE @dmsCanonicalStampRows bigint = 0;");
        writer.AppendLine("DECLARE @dmsCanonicalHistoryRows bigint = 0;");
    }

    public static void EmitStampCapture(SqlWriter writer) =>
        writer.AppendLine("SET @dmsCanonicalStampRows += ROWCOUNT_BIG();");

    public static void EmitHistoryCapture(SqlWriter writer) =>
        writer.AppendLine("SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();");

    public static void EmitMessage(SqlWriter writer, string initializationPredicate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initializationPredicate);
        writer.AppendLine(
            $"DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'{CanonicalWriteObservationProtocol.SessionContextKey}'));"
        );
        writer.AppendLine(
            $"IF ({initializationPredicate}) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'"
        );
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            writer.AppendLine(
                $"RAISERROR(N'{CanonicalWriteObservationProtocol.MessagePrefix}%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);"
            );
        }
        writer.AppendLine("END;");
    }
}
