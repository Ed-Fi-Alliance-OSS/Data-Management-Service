// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Core.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed class MssqlRelationalWriteSessionFactory : IRelationalWriteSessionFactory
{
    private readonly Func<CancellationToken, Task<MssqlLeasedConnection>> _openConnectionAsync;
    private readonly IsolationLevel _isolationLevel;
    private readonly IDataStoreSelection? _dataStoreSelection;
    private readonly MssqlCanonicalWriteCapabilityCache _capabilityCache;
    private readonly ISqlServerPoolClearing _poolClearing;
    private readonly ICanonicalWriteTelemetry _telemetry;
    private readonly TimeProvider _timeProvider;

    public MssqlRelationalWriteSessionFactory(
        IDataStoreSelection dataStoreSelection,
        IMssqlConnectionAcquisition acquisition,
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<MssqlRelationalWriteSessionFactory> logger,
        MssqlCanonicalWriteCapabilityCache capabilityCache,
        ISqlServerPoolClearing poolClearing,
        ICanonicalWriteTelemetry telemetry,
        TimeProvider timeProvider
    )
    {
        ArgumentNullException.ThrowIfNull(dataStoreSelection);
        ArgumentNullException.ThrowIfNull(acquisition);
        ArgumentNullException.ThrowIfNull(databaseOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _isolationLevel = databaseOptions.Value.IsolationLevel;
        _dataStoreSelection = dataStoreSelection;
        _capabilityCache = capabilityCache ?? throw new ArgumentNullException(nameof(capabilityCache));
        _poolClearing = poolClearing ?? throw new ArgumentNullException(nameof(poolClearing));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

        // The same guarded opener the read seams use. It is a no-op here by construction: a mutation
        // always selects the primary, and the guard wraps only a snapshot, so an open failure stays a
        // DbException for DefaultRelationalWriteExecutor's write-failure mapper to route.
        _openConnectionAsync = cancellationToken =>
            MssqlSeamConnection.OpenAsync(dataStoreSelection, acquisition, logger, cancellationToken);
    }

    internal MssqlRelationalWriteSessionFactory(
        Func<CancellationToken, Task<DbConnection>> openConnectionAsync,
        IsolationLevel isolationLevel,
        IDataStoreSelection? dataStoreSelection = null,
        MssqlCanonicalWriteCapabilityCache? capabilityCache = null,
        ISqlServerPoolClearing? poolClearing = null,
        ICanonicalWriteTelemetry? telemetry = null,
        TimeProvider? timeProvider = null
    )
    {
        ArgumentNullException.ThrowIfNull(openConnectionAsync);

        _openConnectionAsync = async cancellationToken =>
            MssqlLeasedConnection.WithoutLease(
                await openConnectionAsync(cancellationToken).ConfigureAwait(false)
            );
        _isolationLevel = isolationLevel;
        _dataStoreSelection = dataStoreSelection;
        _capabilityCache = capabilityCache ?? new MssqlCanonicalWriteCapabilityCache();
        _poolClearing = poolClearing ?? new SqlClientPoolClearing();
        _telemetry = telemetry
            ?? new CanonicalWriteTelemetry(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CanonicalWriteTelemetry>.Instance
            );
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<IRelationalWriteSession> CreateAsync(CancellationToken cancellationToken = default) =>
        CreateSessionAsync(null, cancellationToken);

    public Task<IRelationalWriteSession> CreateAsync(
        CanonicalWriteContext context,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        return CreateSessionAsync(context, cancellationToken);
    }

    private async Task<IRelationalWriteSession> CreateSessionAsync(
        CanonicalWriteContext? context,
        CancellationToken cancellationToken
    )
    {
        MssqlLeasedConnection leased = await _openConnectionAsync(cancellationToken).ConfigureAwait(false);
        MssqlCanonicalWriteCountObserver? observer = null;
        try
        {
            if (context is not null && _telemetry.IsCountCollectionEnabled)
            {
                observer = await PrepareObserverAsync(leased.Connection, context, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            await MssqlLeasedConnection.DisposeWithoutMaskingAsync(leased).ConfigureAwait(false);
            throw;
        }
        var attempt = context is null ? null : new CanonicalWriteAttempt(context, _telemetry, _timeProvider);
        attempt?.BeginStarting();

        try
        {
            DbTransaction transaction = await leased
                .Connection.BeginTransactionAsync(_isolationLevel, cancellationToken)
                .ConfigureAwait(false);
            return new RelationalWriteSession(
                leased.Connection,
                transaction,
                MssqlTransactionStateProbe.Instance,
                ownedLease: leased.Lease,
                canonicalWriteAttempt: attempt,
                canonicalWriteCountObserver: observer
            );
        }
        catch
        {
            attempt?.Complete(CanonicalWriteOutcome.BeginFailed, null);
            try
            {
                await (observer?.DisposeAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false);
            }
            catch
            {
                // The transaction creation error remains authoritative.
            }
            await MssqlLeasedConnection.DisposeWithoutMaskingAsync(leased).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<MssqlCanonicalWriteCountObserver> PrepareObserverAsync(
        DbConnection connection,
        CanonicalWriteContext context,
        CancellationToken cancellationToken
    )
    {
        if (_dataStoreSelection is null)
        {
            return new MssqlCanonicalWriteCountObserver(
                Guid.NewGuid().ToString("N"),
                CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        CanonicalWriteCapability capability;
        bool validatedOnThisConnection = false;
        try
        {
            capability = await _capabilityCache
                .GetOrValidateAsync(
                    context,
                    _dataStoreSelection.GetEffectiveTarget(),
                    async () =>
                    {
                        validatedOnThisConnection = true;
                        try
                        {
                            return await MssqlCanonicalWriteCapabilityValidator
                                .ValidateAsync(connection, context.MappingSet.Model, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception exception)
                            when (cancellationToken.IsCancellationRequested
                                && (exception is DbException or InvalidOperationException)
                            )
                        {
                            // Classify using the token of the validation owner, before its shared task
                            // reaches the cache. A waiter's token says nothing about this failure.
                            throw new OperationCanceledException(
                                "Canonical write capability validation was canceled.",
                                exception,
                                cancellationToken
                            );
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A cached/coalesced failure can belong to another write's connection. Only a fatal
            // error from this validation, or this connection's state, proves BEGIN cannot proceed.
            if (
                connection.State != ConnectionState.Open
                || (validatedOnThisConnection && MssqlCanonicalWriteCountObserver.HasFatalError(exception))
            )
            {
                throw;
            }
            capability = new CanonicalWriteCapability(
                false,
                CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        if (connection is not SqlConnection sqlConnection)
        {
            return new MssqlCanonicalWriteCountObserver(
                Guid.NewGuid().ToString("N"),
                capability.Reason ?? CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        return await MssqlCanonicalWriteCountObserver
            .PrepareAsync(sqlConnection, context, capability, _poolClearing, _telemetry, cancellationToken)
            .ConfigureAwait(false);
    }
}
