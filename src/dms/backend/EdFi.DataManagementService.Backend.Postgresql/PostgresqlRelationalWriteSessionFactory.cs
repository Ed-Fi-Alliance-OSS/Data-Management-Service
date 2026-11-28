// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.Postgresql;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EdFi.DataManagementService.Backend.Postgresql;

internal sealed class PostgresqlRelationalWriteSessionFactory : IRelationalWriteSessionFactory
{
    private readonly Func<CancellationToken, Task<DbConnection>> _openConnectionAsync;
    private readonly IsolationLevel _isolationLevel;
    private readonly ICanonicalWriteTelemetry _telemetry;
    private readonly TimeProvider _timeProvider;

    public PostgresqlRelationalWriteSessionFactory(
        NpgsqlDataSourceProvider dataSourceProvider,
        IOptions<DatabaseOptions> databaseOptions,
        ICanonicalWriteTelemetry telemetry,
        TimeProvider timeProvider
    )
    {
        ArgumentNullException.ThrowIfNull(dataSourceProvider);
        ArgumentNullException.ThrowIfNull(databaseOptions);

        _isolationLevel = databaseOptions.Value.IsolationLevel;
        _telemetry = telemetry;
        _timeProvider = timeProvider;
        _openConnectionAsync = async cancellationToken =>
            await dataSourceProvider.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    internal PostgresqlRelationalWriteSessionFactory(
        Func<CancellationToken, Task<DbConnection>> openConnectionAsync,
        IsolationLevel isolationLevel,
        ICanonicalWriteTelemetry? telemetry = null,
        TimeProvider? timeProvider = null
    )
    {
        _openConnectionAsync =
            openConnectionAsync ?? throw new ArgumentNullException(nameof(openConnectionAsync));
        _isolationLevel = isolationLevel;
        _telemetry = telemetry ?? new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IRelationalWriteSession> CreateAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _openConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var transaction = await connection
                .BeginTransactionAsync(_isolationLevel, cancellationToken)
                .ConfigureAwait(false);
            return new RelationalWriteSession(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IRelationalWriteSession> CreateAsync(
        CanonicalWriteContext context,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        DbConnection connection = await _openConnectionAsync(cancellationToken).ConfigureAwait(false);
        var observer = _telemetry.IsCountCollectionEnabled
            ? new PostgresqlCanonicalWriteCountObserver(context.MappingSet.Model)
            : null;
        var attempt = new CanonicalWriteAttempt(context, _telemetry, _timeProvider);
        RelationalWriteSession? session = null;

        try
        {
            attempt.BeginStarting();
            DbTransaction transaction = await connection
                .BeginTransactionAsync(_isolationLevel, cancellationToken)
                .ConfigureAwait(false);
            session = new RelationalWriteSession(
                connection,
                transaction,
                canonicalWriteAttempt: attempt,
                canonicalWriteCountObserver: observer
            );
            if (observer is not null)
            {
                await observer.PrepareAsync(session, cancellationToken).ConfigureAwait(false);
            }
            return session;
        }
        catch
        {
            attempt.Complete(
                session is null ? CanonicalWriteOutcome.BeginFailed : CanonicalWriteOutcome.CompletionFailed,
                null
            );
            try
            {
                if (session is not null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // Preserve the begin or observation setup error.
            }
            throw;
        }
    }
}
