// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using EdFi.DataManagementService.Backend.External;
using Npgsql;

namespace EdFi.DataManagementService.Backend.Postgresql;

internal sealed class PostgresqlCanonicalWriteCountObserver(DerivedRelationalModelSet model)
    : ICanonicalWriteCountObserver
{
    private const string SavepointName = "dms_canonical_write_observation";
    private CanonicalWriteCountObservation? _baseline;

    public async Task PrepareAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (
            connection is NpgsqlConnection npgsqlConnection
            && new NpgsqlConnectionStringBuilder(npgsqlConnection.ConnectionString).Multiplexing
        )
        {
            // Autocommit preparation and the write transaction must use the same backend session.
            _baseline = new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.MetadataUnavailable
            );
            return;
        }
        // Execute as a separate autocommit command, before BEGIN. PostgreSQL flushes this backend's
        // pending statistics before ReadyForQuery, giving the next transaction a zero baseline.
        // An in-transaction baseline SELECT would acquire its repeatable-read/serializable snapshot
        // before the first business query. Do not batch this command with BEGIN.
        try
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = "SELECT pg_catalog.pg_stat_force_next_flush();";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _baseline = new CanonicalWriteCountObservation(new CanonicalWriteCounts(0, 0), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (connection.State != ConnectionState.Open)
            {
                // BEGIN cannot recover this connection. Keep the provider error available to the
                // normal write-failure mapper instead of replacing it with a closed-connection error.
                throw;
            }
            _baseline = new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.ObservationFailed
            );
        }
    }

    public async Task<CanonicalWriteCountObservation> CompleteAsync(
        IRelationalWriteSession session,
        CanonicalWriteKind kind,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(session);

        if (kind == CanonicalWriteKind.NoOp)
        {
            return new CanonicalWriteCountObservation(new CanonicalWriteCounts(0, 0), null);
        }

        if (_baseline is null || _baseline.Counts is null)
        {
            return new CanonicalWriteCountObservation(
                null,
                _baseline?.Reason ?? CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        CanonicalWriteCountObservation ending = await ReadProtectedObservationAsync(
                session,
                cancellationToken
            )
            .ConfigureAwait(false);
        return Subtract(_baseline, ending);
    }

    private async Task<CanonicalWriteCountObservation> ReadProtectedObservationAsync(
        IRelationalWriteSession session,
        CancellationToken cancellationToken
    )
    {
        RelationalCommand observation = PostgresqlCanonicalWriteObservationCommandBuilder.Build(model);
        await ExecuteAsync(session, $"SAVEPOINT {SavepointName};", cancellationToken).ConfigureAwait(false);
        try
        {
            CanonicalWriteCountObservation result = await ReadObservationAsync(
                    session,
                    observation,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await ExecuteAsync(session, $"RELEASE SAVEPOINT {SavepointName};", cancellationToken)
                .ConfigureAwait(false);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await RecoverObservationAsync(session, exception, cancellationToken).ConfigureAwait(false);
            return new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.ObservationFailed
            );
        }
    }

    internal static CanonicalWriteCountObservation Subtract(
        CanonicalWriteCountObservation baseline,
        CanonicalWriteCountObservation ending
    )
    {
        if (baseline.Counts is not CanonicalWriteCounts start)
        {
            return new CanonicalWriteCountObservation(
                null,
                baseline.Reason ?? CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        if (ending.Counts is not CanonicalWriteCounts end)
        {
            return ending;
        }

        if (end.StampUpdates < start.StampUpdates || end.HistoryInserts < start.HistoryInserts)
        {
            return new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.ObservationFailed
            );
        }

        return new CanonicalWriteCountObservation(
            new CanonicalWriteCounts(
                checked(end.StampUpdates - start.StampUpdates),
                checked(end.HistoryInserts - start.HistoryInserts)
            ),
            null
        );
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<CanonicalWriteCountObservation> ReadObservationAsync(
        IRelationalWriteSession session,
        RelationalCommand observation,
        CancellationToken cancellationToken
    )
    {
        await using DbCommand command = session.CreateCommand(observation);
        await using DbDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ReadObservationAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CanonicalWriteCountObservation> ReadObservationAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        bool trackingEnabled =
            !await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false) && reader.GetBoolean(0);
        if (!trackingEnabled)
        {
            return new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.StatisticsDisabled
            );
        }

        bool inventoryComplete =
            !await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) && reader.GetBoolean(1);
        if (!inventoryComplete)
        {
            return new CanonicalWriteCountObservation(null, CanonicalWriteUnavailableReason.MissingInventory);
        }

        long stampUpdates = reader.GetInt64(2);
        long historyInserts = reader.GetInt64(3);
        return new CanonicalWriteCountObservation(
            new CanonicalWriteCounts(stampUpdates, historyInserts),
            null
        );
    }

    private static async Task RecoverObservationAsync(
        IRelationalWriteSession session,
        Exception originalException,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await ExecuteAsync(session, $"ROLLBACK TO SAVEPOINT {SavepointName};", cancellationToken)
                .ConfigureAwait(false);
            await ExecuteAsync(session, $"RELEASE SAVEPOINT {SavepointName};", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception recoveryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (originalException is DbException databaseFailure)
            {
                session.ReportDatabaseFailure(databaseFailure);
            }
            else if (recoveryException is DbException recoveryFailure)
            {
                session.ReportDatabaseFailure(recoveryFailure);
            }
            ExceptionDispatchInfo.Capture(originalException).Throw();
            throw;
        }
    }

    private static async Task ExecuteAsync(
        IRelationalWriteSession session,
        string commandText,
        CancellationToken cancellationToken
    )
    {
        await using DbCommand command = session.CreateCommand(new RelationalCommand(commandText));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
