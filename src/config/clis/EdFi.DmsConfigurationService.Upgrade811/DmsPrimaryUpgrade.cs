// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class DmsPrimaryUpgrade(
    DmsSchemaIdentity schema,
    Action<DbTransaction>? beforeComparison = null,
    Action<DbTransaction>? beforeCommit = null,
    Action<DbTransaction>? commit = null
)
{
    private readonly Action<DbTransaction> _commit = commit ?? (tx => tx.Commit());

    internal DatabaseInspection Apply(DatabaseSelection database)
    {
        bool commitAttempted = false;
        try
        {
            using var connection = ConnectedDatabaseInspector.CreateConnection(database);
            string expectedDatabase = connection.Database;
            connection.Open();
            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            var facts = ConnectedDatabaseInspector.InspectDatabaseFacts(
                connection,
                expectedDatabase,
                database,
                transaction
            );
            if (facts is not null)
            {
                return facts;
            }
            var source = schema.InspectPrimary(connection, database, transaction);
            if (source.Result.State != UpgradeState.Pending)
            {
                return source.Result;
            }

            if (source.ConvertCache)
            {
                MssqlCacheUpgrade.Convert(connection, transaction);
            }
            IReadOnlyList<InsertedSchoolYear> insertedYears = [];
            if (source.MissingSchoolYears.Count > 0)
            {
                var (inserted, yearInsertFailure) = DmsSchoolYears.Insert(
                    connection,
                    database.Provider,
                    transaction,
                    source.SchoolYearResourceKeyId!.Value,
                    source.MissingSchoolYears
                );
                if (yearInsertFailure is not null)
                {
                    return yearInsertFailure;
                }
                insertedYears = inserted;
            }
            if (source.PendingIndexes?.Apply(connection, database.Provider, transaction) is { } indexFailure)
            {
                return indexFailure;
            }
            if (source.ConvertCache)
            {
                beforeComparison?.Invoke(transaction);
                if (MssqlCacheUpgrade.VerifyRows(connection, transaction) is { } cacheFailure)
                {
                    return new(
                        UpgradeState.Blocked,
                        $"Cache conversion verification failed. {cacheFailure.Detail}"
                    );
                }
            }
            if (
                insertedYears.Count > 0
                && DmsSchoolYears.Verify(
                    connection,
                    database.Provider,
                    transaction,
                    source.SchoolYearResourceKeyId!.Value,
                    source.CacheLifecycleState!,
                    insertedYears
                )
                    is { } yearVerifyFailure
            )
            {
                return yearVerifyFailure;
            }
            var target = schema.InspectPrimary(connection, database, transaction).Result;
            if (target.State != UpgradeState.Target)
            {
                return new(UpgradeState.Blocked, $"Primary verification failed. {target.Detail}");
            }

            beforeCommit?.Invoke(transaction);
            commitAttempted = true;
            _commit(transaction);
            return target;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Disposal rolls back precommit failures. Once commit starts, only a fresh inspection can resolve the outcome.
            return commitAttempted
                ? new(UpgradeState.CommitOutcomeUnknown, "The primary upgrade commit outcome is unknown.")
                : new(UpgradeState.Blocked, "The primary upgrade failed before commit.");
        }
    }
}
