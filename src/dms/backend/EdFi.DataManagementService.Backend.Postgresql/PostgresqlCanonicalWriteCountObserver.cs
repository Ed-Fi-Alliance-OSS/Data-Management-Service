// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Runtime.ExceptionServices;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Postgresql;

internal sealed class PostgresqlCanonicalWriteCountObserver(DerivedRelationalModelSet model)
    : ICanonicalWriteCountObserver
{
    private const string SavepointName = "dms_canonical_write_observation";
    private CanonicalWriteCountObservation? _baseline;

    public async Task PrepareAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            await using DbCommand command = CreateCommand(
                connection,
                PostgresqlCanonicalWriteObservationCommandBuilder.Build(model)
            );
            await using DbDataReader reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            _baseline = await ReadObservationAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (DbException)
        {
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
            return Subtract(_baseline, result);
        }
        catch (DbException exception)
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

    private static DbCommand CreateCommand(DbConnection connection, RelationalCommand command)
    {
        DbCommand dbCommand = connection.CreateCommand();
        dbCommand.CommandText = command.CommandText;
        foreach (RelationalParameter parameter in command.Parameters)
        {
            DbParameter dbParameter = dbCommand.CreateParameter();
            dbParameter.ParameterName = parameter.Name;
            dbParameter.Value = parameter.Value ?? DBNull.Value;
            parameter.ConfigureParameter?.Invoke(dbParameter);
            dbCommand.Parameters.Add(dbParameter);
        }
        return dbCommand;
    }

    private static async Task RecoverObservationAsync(
        IRelationalWriteSession session,
        DbException originalException,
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
        catch
        {
            session.ReportDatabaseFailure(originalException);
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
