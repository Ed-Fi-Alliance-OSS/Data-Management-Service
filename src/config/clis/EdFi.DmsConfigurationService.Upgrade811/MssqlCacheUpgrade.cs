// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class MssqlCacheUpgrade(
    DmsSchemaIdentity schema,
    Action<SqlTransaction>? beforeComparison = null,
    Action<SqlTransaction>? beforeCommit = null,
    Action<SqlTransaction>? commit = null
)
{
    private readonly Action<SqlTransaction> _commit = commit ?? (tx => tx.Commit());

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

    internal DatabaseInspection Apply(DatabaseSelection database)
    {
        bool commitAttempted = false;
        try
        {
            using var connection = new SqlConnection(database.ConnectionString);
            string expectedDatabase = connection.Database;
            connection.Open();
            // Hold the rechecked fingerprint, component rows and source cache stable through commit.
            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            var source = ConnectedDatabaseInspector.InspectDatabaseFacts(
                connection,
                expectedDatabase,
                database,
                transaction
            ) ?? schema.InspectSchema(connection, database, transaction);
            if (source.State != UpgradeState.Pending)
            {
                transaction.Rollback();
                return source;
            }

            connection.Execute(ConvertCache, transaction: transaction, commandTimeout: 0);
            beforeComparison?.Invoke(transaction);
            var target = CompareRows(connection, transaction)
                ?? MssqlCacheSchema.Inspect(connection, MssqlCacheTarget.NativeJson, transaction);
            if (target.State != UpgradeState.Target)
            {
                transaction.Rollback();
                return new(UpgradeState.Blocked, $"Cache conversion verification failed. {target.Detail}");
            }

            connection.Execute("DROP TABLE #OriginalCache", transaction: transaction);
            beforeCommit?.Invoke(transaction);
            commitAttempted = true;
            _commit(transaction);
            return target;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Disposing the local transaction rolls back precommit failures. Once commit starts,
            // the client cannot infer whether the server committed from a provider exception.
            return commitAttempted
                ? new(
                    UpgradeState.CommitOutcomeUnknown,
                    "The cache conversion commit outcome is unknown. Keep services offline and rerun dry-run over the whole selection."
                )
                : new(UpgradeState.Blocked, "The SQL Server cache conversion failed before commit.");
        }
    }

    private static DatabaseInspection? CompareRows(SqlConnection connection, SqlTransaction transaction)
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
        return null;
    }
}
