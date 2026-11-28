// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed class MssqlCanonicalWriteCountObserver : ICanonicalWriteCountObserver
{
    private readonly SqlConnection? _connection;
    private readonly ISqlServerPoolClearing? _poolClearing;
    private readonly ILogger? _logger;
    private readonly string _token;
    private readonly string? _effectiveConnectionString;
    private readonly object _gate = new();
    private readonly SqlInfoMessageEventHandler? _handler;
    private long _stampUpdates;
    private long _historyInserts;
    private bool _sawObservation;
    private bool _invalid;
    private bool _armed;
    private bool _subscribed;
    private bool _disposed;
    private CanonicalWriteCountObservation? _completedObservation;

    private MssqlCanonicalWriteCountObserver(
        string token,
        CanonicalWriteUnavailableReason? unavailableReason = null
    )
    {
        _token = token;
        _completedObservation = unavailableReason is null
            ? null
            : new CanonicalWriteCountObservation(null, unavailableReason);
    }

    private MssqlCanonicalWriteCountObserver(
        SqlConnection connection,
        string token,
        ISqlServerPoolClearing poolClearing,
        ILogger logger
    )
        : this(token)
    {
        _connection = connection;
        _poolClearing = poolClearing;
        _logger = logger;
        _effectiveConnectionString = connection.ConnectionString;
        _handler = OnInfoMessage;
    }

    internal static MssqlCanonicalWriteCountObserver ForTesting(string token) => new(token);

    internal static MssqlCanonicalWriteCountObserver ForTesting(SqlConnection connection, string token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var observer = new MssqlCanonicalWriteCountObserver(
            connection,
            token,
            new SqlClientPoolClearing(),
            NullLogger<MssqlCanonicalWriteCountObserver>.Instance
        );
        connection.InfoMessage += observer._handler;
        observer._subscribed = true;
        return observer;
    }

    internal bool IsSubscribed => _subscribed;

    internal static MssqlCanonicalWriteCountObserver ForTestingUnavailable(
        string token,
        CanonicalWriteUnavailableReason reason
    ) => new(token, reason);

    internal static async Task<MssqlCanonicalWriteCountObserver> PrepareAsync(
        SqlConnection connection,
        CanonicalWriteContext context,
        bool capabilityAvailable,
        ISqlServerPoolClearing poolClearing,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(poolClearing);
        ArgumentNullException.ThrowIfNull(logger);

        if (!capabilityAvailable)
        {
            return new MssqlCanonicalWriteCountObserver(
                Guid.NewGuid().ToString("N"),
                CanonicalWriteUnavailableReason.MissingInventory
            );
        }

        string token = Guid.NewGuid().ToString("N");
        var observer = new MssqlCanonicalWriteCountObserver(connection, token, poolClearing, logger);
        connection.InfoMessage += observer._handler;
        observer._subscribed = true;

        try
        {
            // If cancellation or a command error interrupts the two-statement setup, assume the
            // private key may have been set and require explicit disarm/pool retirement.
            observer._armed = true;
            await SetSessionTokenAsync(connection, token, cancellationToken).ConfigureAwait(false);
            return observer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await observer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            observer._invalid = true;
            observer._completedObservation = new CanonicalWriteCountObservation(
                null,
                CanonicalWriteUnavailableReason.ObservationFailed
            );
            await observer
                .ClearSessionContextSafelyAsync(CanonicalWriteUnavailableReason.CleanupFailed)
                .ConfigureAwait(false);
            connection.InfoMessage -= observer._handler;
            observer._subscribed = false;
            observer.LogUnavailable(CanonicalWriteUnavailableReason.ObservationFailed);
            return observer;
        }
    }

    internal void ObserveMessage(string message)
    {
        if (string.IsNullOrEmpty(message) || !message.StartsWith("DMS1017|", StringComparison.Ordinal))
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
                || fields[0] != "DMS1017"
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

    internal void ObserveMessages(IEnumerable<string> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        foreach (string message in messages)
        {
            ObserveMessage(message);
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
            if (kind == CanonicalWriteKind.NoOp && _completedObservation?.Counts is null)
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

            if (kind == CanonicalWriteKind.NoOp)
            {
                _completedObservation = new CanonicalWriteCountObservation(
                    new CanonicalWriteCounts(0, 0),
                    null
                );
            }
            else if (_invalid)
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
            _armed = false;
        }
    }

    private void OnInfoMessage(object sender, SqlInfoMessageEventArgs eventArgs)
    {
        try
        {
            List<string> messages = [];
            foreach (SqlError error in eventArgs.Errors)
            {
                messages.Add(error.Message);
            }

            ObserveMessages(messages);
        }
        catch
        {
            lock (_gate)
            {
                _invalid = true;
            }
        }
    }

    private static async Task SetSessionTokenAsync(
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
        command.Parameters.Add("@contextValue", SqlDbType.NVarChar, 32).Value =
            (object?)token ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ClearSessionContextSafelyAsync(CanonicalWriteUnavailableReason reason)
    {
        if (_connection is null)
        {
            return;
        }

        try
        {
            await using SqlCommand command = _connection.CreateCommand();
            command.CommandText = "EXEC sys.sp_set_session_context @key = @contextKey, @value = NULL;";
            command.Parameters.Add("@contextKey", SqlDbType.NVarChar, 128).Value =
                CanonicalWriteObservationProtocol.SessionContextKey;
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                _poolClearing?.ClearPool(_effectiveConnectionString ?? _connection.ConnectionString);
            }
            catch
            {
                // Cleanup is best-effort telemetry. Never replace the write result or its exception.
            }

            LogUnavailable(reason);
        }
    }

    private void LogUnavailable(CanonicalWriteUnavailableReason reason)
    {
        try
        {
            _logger?.LogWarning(
                "Canonical write row observation unavailable for SQL Server ({Reason}).",
                reason
            );
        }
        catch
        {
            // Telemetry logging must never change the canonical write result.
        }
    }
}
