// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed class MssqlCanonicalWriteCountObserver : ICanonicalWriteCountObserver
{
    private readonly SqlConnection? _connection;
    private readonly ISqlServerPoolClearing? _poolClearing;
    private readonly Action<CanonicalWriteUnavailableReason>? _reportUnavailable;
    private readonly string _token;
    private readonly bool _openWhenPrepared;
    private readonly object _gate = new();
    private readonly SqlInfoMessageEventHandler? _handler;
    private readonly Func<SqlCommand, CancellationToken, Task<int>> _executeNonQueryAsync = static (
        command,
        cancellationToken
    ) => command.ExecuteNonQueryAsync(cancellationToken);
    private long _stampUpdates;
    private long _historyInserts;
    private bool _sawObservation;
    private bool _invalid;
    private bool _armed;
    private bool _subscribed;
    private bool _disposed;
    private CanonicalWriteCountObservation? _completedObservation;

    internal MssqlCanonicalWriteCountObserver(
        string token,
        CanonicalWriteUnavailableReason? unavailableReason = null
    )
    {
        _token = token;
        _completedObservation = unavailableReason is null
            ? null
            : new CanonicalWriteCountObservation(null, unavailableReason);
    }

    internal MssqlCanonicalWriteCountObserver(
        SqlConnection connection,
        string token,
        ISqlServerPoolClearing poolClearing,
        Action<CanonicalWriteUnavailableReason> reportUnavailable,
        Func<SqlCommand, CancellationToken, Task<int>>? executeNonQueryAsync = null
    )
        : this(token)
    {
        _connection = connection;
        _openWhenPrepared = connection.State == ConnectionState.Open;
        _poolClearing = poolClearing;
        _reportUnavailable = reportUnavailable;
        _executeNonQueryAsync = executeNonQueryAsync ?? _executeNonQueryAsync;
        _handler = OnInfoMessage;
        connection.InfoMessage += _handler;
        _subscribed = true;
    }

    internal static async Task<MssqlCanonicalWriteCountObserver> PrepareAsync(
        SqlConnection connection,
        CanonicalWriteContext context,
        CanonicalWriteCapability capability,
        ISqlServerPoolClearing poolClearing,
        ICanonicalWriteTelemetry telemetry,
        CancellationToken cancellationToken,
        Func<SqlCommand, CancellationToken, Task<int>>? executeNonQueryAsync = null
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(poolClearing);
        ArgumentNullException.ThrowIfNull(telemetry);

        if (!capability.IsAvailable)
        {
            return new MssqlCanonicalWriteCountObserver(Guid.NewGuid().ToString("N"), capability.Reason);
        }

        string token = Guid.NewGuid().ToString("N");
        var observer = new MssqlCanonicalWriteCountObserver(
            connection,
            token,
            poolClearing,
            reason => telemetry.RecordUnavailable(context, reason),
            executeNonQueryAsync
        );

        try
        {
            // If cancellation or a command error interrupts the two-statement setup, assume the
            // private key may have been set and require explicit disarm/pool retirement.
            observer._armed = true;
            await observer.SetSessionTokenAsync(connection, token, cancellationToken).ConfigureAwait(false);
            return observer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await observer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            observer._invalid = true;
            observer._completedObservation = new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.ObservationFailed
            );
            bool sessionDiscarded = HasFatalError(exception);
            if (sessionDiscarded)
            {
                // SqlClient discards this physical session, even if its asynchronous close has not
                // updated the public State yet. There is no reusable session to disarm or retire.
                observer._armed = false;
            }
            else
            {
                sessionDiscarded = await observer
                    .ClearSessionContextSafelyAsync(CanonicalWriteUnavailableReason.CleanupFailed)
                    .ConfigureAwait(false);
            }
            connection.InfoMessage -= observer._handler;
            observer._subscribed = false;
            if (cancellationToken.IsCancellationRequested)
            {
                // SqlClient can report in-flight cancellation as a provider error. Preserve cleanup
                // above, since the interrupted setup may already have installed the session token.
                throw new OperationCanceledException(
                    "Canonical write observation setup was canceled.",
                    exception,
                    cancellationToken
                );
            }
            observer.LogUnavailable(CanonicalWriteUnavailableReason.ObservationFailed);
            if (exception is DbException && (connection.State != ConnectionState.Open || sessionDiscarded))
            {
                throw;
            }
            return observer;
        }
    }

    internal void ObserveMessage(string message)
    {
        if (
            string.IsNullOrEmpty(message)
            || !message.StartsWith(
                CanonicalWriteObservationProtocol.MessageNamespace,
                StringComparison.Ordinal
            )
        )
        {
            return;
        }

        lock (_gate)
        {
            if (_invalid || _disposed)
            {
                return;
            }

            string[] fields = message.Split('|');
            if (
                fields.Length != 5
                || fields[1]
                    != CanonicalWriteObservationProtocol.Version.ToString(CultureInfo.InvariantCulture)
                || !string.Equals(fields[2], _token, StringComparison.Ordinal)
                || !long.TryParse(
                    fields[3],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long stampUpdates
                )
                || !long.TryParse(
                    fields[4],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long historyInserts
                )
            )
            {
                _invalid = true;
                return;
            }

            try
            {
                _stampUpdates = checked(_stampUpdates + stampUpdates);
                _historyInserts = checked(_historyInserts + historyInserts);
                _sawObservation = true;
            }
            catch (OverflowException)
            {
                _invalid = true;
            }
        }
    }

    public Task<CanonicalWriteCountObservation> CompleteAsync(
        IRelationalWriteSession session,
        CanonicalWriteKind kind,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (kind == CanonicalWriteKind.NoOp && !_invalid && !_sawObservation)
            {
                _completedObservation = new CanonicalWriteCountObservation(
                    new CanonicalWriteCounts(0, 0),
                    null
                );
            }

            if (_completedObservation is not null)
            {
                return Task.FromResult(_completedObservation);
            }

            if (_invalid)
            {
                _completedObservation = new CanonicalWriteCountObservation(
                    null,
                    CanonicalWriteUnavailableReason.ProtocolInvalid
                );
            }
            else if (_sawObservation)
            {
                _completedObservation = new CanonicalWriteCountObservation(
                    new CanonicalWriteCounts(_stampUpdates, _historyInserts),
                    null
                );
            }
            else
            {
                _completedObservation = new CanonicalWriteCountObservation(
                    null,
                    CanonicalWriteUnavailableReason.ObservationFailed
                );
            }

            return Task.FromResult(_completedObservation);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _disposed = true;
        }

        if (_connection is not null && _handler is not null && _subscribed)
        {
            _connection.InfoMessage -= _handler;
            _subscribed = false;
        }

        if (_armed)
        {
            await ClearSessionContextSafelyAsync(CanonicalWriteUnavailableReason.CleanupFailed)
                .ConfigureAwait(false);
        }
    }

    private void OnInfoMessage(object sender, SqlInfoMessageEventArgs eventArgs)
    {
        try
        {
            foreach (SqlError error in eventArgs.Errors)
            {
                ObserveMessage(error.Message);
            }
        }
        catch
        {
            lock (_gate)
            {
                _invalid = true;
            }
        }
    }

    private async Task SetSessionTokenAsync(
        SqlConnection connection,
        string? token,
        CancellationToken cancellationToken
    )
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText =
            "EXEC sys.sp_set_session_context @key = @contextKey, @value = NULL; "
            + "EXEC sys.sp_set_session_context @key = @contextKey, @value = @contextValue;";
        command.Parameters.Add("@contextKey", SqlDbType.NVarChar, 128).Value =
            CanonicalWriteObservationProtocol.SessionContextKey;
        command.Parameters.Add("@contextValue", SqlDbType.NVarChar, 32).Value = (object?)token
            ?? DBNull.Value;
        await _executeNonQueryAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ClearSessionContextSafelyAsync(CanonicalWriteUnavailableReason reason)
    {
        if (_connection is null)
        {
            return false;
        }

        try
        {
            await using SqlCommand command = _connection.CreateCommand();
            command.CommandText = "EXEC sys.sp_set_session_context @key = @contextKey, @value = NULL;";
            command.Parameters.Add("@contextKey", SqlDbType.NVarChar, 128).Value =
                CanonicalWriteObservationProtocol.SessionContextKey;
            await _executeNonQueryAsync(command, CancellationToken.None).ConfigureAwait(false);
            _armed = false;
            return false;
        }
        catch (Exception exception)
        {
            bool sessionDiscarded = false;
            try
            {
                sessionDiscarded = IsSessionDiscarded(_openWhenPrepared, _connection.State, exception);
                if (sessionDiscarded)
                {
                    // SqlClient discards the broken physical session, so the token cannot reach
                    // another request and retiring the pool would only evict healthy connections.
                    _armed = false;
                }
                else if (_poolClearing is not null)
                {
                    _poolClearing.ClearPool(_connection);
                    _armed = false;
                }
            }
            catch
            {
                // Cleanup is best-effort telemetry. Never replace the write result or its exception.
            }

            LogUnavailable(reason);
            return sessionDiscarded;
        }
    }

    /// <summary>
    /// Fatal SqlClient errors discard the physical session before the public State necessarily changes.
    /// Otherwise, require evidence that a previously open connection is no longer open.
    /// </summary>
    internal static bool IsSessionDiscarded(
        bool openWhenPrepared,
        ConnectionState currentState,
        Exception? exception = null
    ) => HasFatalError(exception) || (openWhenPrepared && currentState != ConnectionState.Open);

    internal static bool HasFatalError(Exception? exception) =>
        exception is SqlException sqlException
        && sqlException.Errors.Cast<SqlError>().Any(error => error.Class >= 20);

    private void LogUnavailable(CanonicalWriteUnavailableReason reason)
    {
        try
        {
            _reportUnavailable?.Invoke(reason);
        }
        catch
        {
            // Telemetry logging must never change the canonical write result.
        }
    }
}
