// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class MssqlCacheUpgrade
{
    private const string ConvertCache = """
        SELECT DocumentId, DocumentJson, CONVERT(varbinary(64), StreamEtag) AS Etag
        INTO #OriginalCache FROM dms.DocumentCache WITH (TABLOCKX, HOLDLOCK);

        ALTER TABLE dms.DocumentCache DROP CONSTRAINT CK_DocumentCache_IsJsonObject;
        ALTER TABLE dms.DocumentCache ALTER COLUMN DocumentJson json NOT NULL;
        ALTER TABLE dms.DocumentCache WITH CHECK ADD CONSTRAINT CK_DocumentCache_IsJsonObject
            CHECK (ISJSON([DocumentJson], OBJECT) = 1);

        CREATE TABLE dms.MssqlPhysicalSchema (
            SingletonId smallint NOT NULL,
            MssqlPhysicalSchemaVersion varchar(2) NOT NULL,
            CONSTRAINT PK_MssqlPhysicalSchema PRIMARY KEY CLUSTERED (SingletonId),
            CONSTRAINT CK_MssqlPhysicalSchema_Singleton CHECK (SingletonId = 1)
        );
        INSERT INTO dms.MssqlPhysicalSchema (SingletonId, MssqlPhysicalSchemaVersion) VALUES (1, N'v2');
        """;

    internal static void Convert(DbConnection connection, DbTransaction transaction) =>
        connection.Execute(ConvertCache, transaction: transaction, commandTimeout: 0);

    internal static DatabaseInspection? VerifyRows(DbConnection connection, DbTransaction transaction)
    {
        var rows = connection.Query<(
            long? OriginalId,
            long? StoredId,
            byte[] OriginalEtag,
            byte[] StoredEtag,
            string Original,
            string Stored
        )>(
            """
            SELECT o.DocumentId, c.DocumentId, o.Etag, CONVERT(varbinary(64), c.StreamEtag),
                   o.DocumentJson, CONVERT(nvarchar(max), c.DocumentJson)
            FROM #OriginalCache o FULL JOIN dms.DocumentCache c ON c.DocumentId = o.DocumentId
            """,
            transaction: transaction,
            buffered: false,
            commandTimeout: 0
        );
        foreach (var row in rows)
        {
            if (row.OriginalId is null || row.StoredId is null)
            {
                return new(
                    UpgradeState.Blocked,
                    $"DocumentId {row.OriginalId ?? row.StoredId}: the cache ID set changed."
                );
            }
            if (!row.OriginalEtag.AsSpan().SequenceEqual(row.StoredEtag))
            {
                return new(
                    UpgradeState.Blocked,
                    $"DocumentId {row.OriginalId}: the StreamEtag bytes changed."
                );
            }
            if (MssqlCacheDocuments.Compare(row.Original, row.Stored) is { } reason)
            {
                return new(UpgradeState.Blocked, $"DocumentId {row.OriginalId}: {reason}");
            }
        }
        connection.Execute("DROP TABLE #OriginalCache", transaction: transaction);
        return null;
    }
}
