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
    private readonly ILogger<MssqlRelationalWriteSessionFactory> _logger;
    private readonly ICanonicalWriteTelemetry _telemetry;
    private readonly TimeProvider _timeProvider;

    public MssqlRelationalWriteSessionFactory(
        IDataStoreSelection dataStoreSelection,
        IMssqlConnectionAcquisition acquisition,
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<MssqlRelationalWriteSessionFactory> logger,
        MssqlCanonicalWriteCapabilityCache? capabilityCache = null,
        ISqlServerPoolClearing? poolClearing = null,
        ICanonicalWriteTelemetry? telemetry = null,
        TimeProvider? timeProvider = null
    )
    {
        ArgumentNullException.ThrowIfNull(dataStoreSelection);
        ArgumentNullException.ThrowIfNull(acquisition);
        ArgumentNullException.ThrowIfNull(databaseOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _isolationLevel = databaseOptions.Value.IsolationLevel;
        _dataStoreSelection = dataStoreSelection;
        _capabilityCache =
            capabilityCache
            ?? new MssqlCanonicalWriteCapabilityCache(
                Microsoft
                    .Extensions
                    .Logging
                    .Abstractions
                    .NullLogger<MssqlCanonicalWriteCapabilityCache>
                    .Instance
            );
        _poolClearing = poolClearing ?? new SqlClientPoolClearing();
        _logger = logger;
        _telemetry = telemetry ?? new CanonicalWriteTelemetry(_logger);
        _timeProvider = timeProvider ?? TimeProvider.System;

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
        _capabilityCache =
            capabilityCache
            ?? new MssqlCanonicalWriteCapabilityCache(
                Microsoft
                    .Extensions
                    .Logging
                    .Abstractions
                    .NullLogger<MssqlCanonicalWriteCapabilityCache>
                    .Instance
            );
        _poolClearing = poolClearing ?? new SqlClientPoolClearing();
        _logger = Microsoft
            .Extensions
            .Logging
            .Abstractions
            .NullLogger<MssqlRelationalWriteSessionFactory>
            .Instance;
        _telemetry = telemetry ?? new CanonicalWriteTelemetry(_logger);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IRelationalWriteSession> CreateAsync(CancellationToken cancellationToken = default)
    {
        var leased = await _openConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var transaction = await leased
                .Connection.BeginTransactionAsync(_isolationLevel, cancellationToken)
                .ConfigureAwait(false);

            // Ownership of the connection and of the claim it was drawn from both transfer to the
            // session, which disposes the connection first and releases the claim second.
            return new RelationalWriteSession(
                leased.Connection,
                transaction,
                MssqlTransactionStateProbe.Instance,
                ownedLease: leased.Lease
            );
        }
        catch
        {
            // Cleanup must not replace the transaction failure the caller needs to see.
            await MssqlLeasedConnection.DisposeWithoutMaskingAsync(leased).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IRelationalWriteSession> CreateAsync(
        CanonicalWriteContext context,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        MssqlLeasedConnection leased = await _openConnectionAsync(cancellationToken).ConfigureAwait(false);
        MssqlCanonicalWriteCountObserver? observer = null;
        try
        {
            if (_telemetry.IsCountCollectionEnabled)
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
        var attempt = new CanonicalWriteAttempt(context, _telemetry, _timeProvider);
        attempt.BeginStarting();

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
            attempt.Complete(CanonicalWriteOutcome.BeginFailed, null);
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
            return MssqlCanonicalWriteCountObserver.ForTestingUnavailable(
                Guid.NewGuid().ToString("N"),
                CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        bool available;
        try
        {
            CanonicalWriteCapability capability = await _capabilityCache
                .GetOrValidateAsync(
                    context,
                    _dataStoreSelection.GetEffectiveTarget(),
                    () =>
                        MssqlCanonicalWriteCapabilityValidator.ValidateAsync(
                            connection,
                            context.MappingSet.Model,
                            cancellationToken
                        )
                )
                .ConfigureAwait(false);
            available = capability.IsAvailable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            available = false;
        }

        if (connection is not SqlConnection sqlConnection)
        {
            return MssqlCanonicalWriteCountObserver.ForTestingUnavailable(
                Guid.NewGuid().ToString("N"),
                CanonicalWriteUnavailableReason.MetadataUnavailable
            );
        }

        return await MssqlCanonicalWriteCountObserver
            .PrepareAsync(sqlConnection, context, available, _poolClearing, _logger, cancellationToken)
            .ConfigureAwait(false);
    }
}
