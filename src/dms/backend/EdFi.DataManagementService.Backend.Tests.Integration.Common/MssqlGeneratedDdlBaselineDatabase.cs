// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Tests.Integration.Common;

public sealed class MssqlGeneratedDdlBaselineDatabase : IAsyncDisposable
{
    private const int DefaultCommandTimeoutSeconds = 300;
    private const int SnapshotDropMaxAttempts = 6;
    private static readonly TimeSpan[] SnapshotDropRetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    ];

    private static readonly object _sync = new();
    private static readonly Dictionary<string, SharedBaselineEntry> _sharedBaselines = new(
        StringComparer.Ordinal
    );

    private readonly SharedBaselineEntry _sharedBaselineEntry;
    private bool _disposed;

    private MssqlGeneratedDdlBaselineDatabase(
        string fixtureSignature,
        SharedBaselineEntry sharedBaselineEntry
    )
    {
        FixtureSignature = fixtureSignature;
        _sharedBaselineEntry = sharedBaselineEntry;
    }

    public string FixtureSignature { get; }

    public static Task<MssqlGeneratedDdlBaselineDatabase> CreateAsync(
        string fixtureSignature,
        string generatedDdl,
        int commandTimeoutSeconds = DefaultCommandTimeoutSeconds,
        [CallerMemberName] string callerMemberName = "",
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixtureSignature);
        ArgumentException.ThrowIfNullOrWhiteSpace(generatedDdl);

        var generatedDdlHash = MssqlProvisioningTimingRecorder.ComputeGeneratedDdlHash(generatedDdl);
        var timingContext = new MssqlProvisioningTimingContext(
            fixtureSignature,
            generatedDdlHash,
            MssqlGeneratedDdlLeaseStrategy.SnapshotSlot,
            callerMemberName,
            callerFilePath,
            callerLineNumber
        );
        SharedBaselineEntry sharedBaselineEntry;

        lock (_sync)
        {
            if (_sharedBaselines.TryGetValue(fixtureSignature, out var existingEntry))
            {
                sharedBaselineEntry = existingEntry;

                if (
                    !string.Equals(
                        sharedBaselineEntry.GeneratedDdlHash,
                        generatedDdlHash,
                        StringComparison.Ordinal
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Fixture signature '{fixtureSignature}' is already associated with different generated DDL."
                    );
                }

                sharedBaselineEntry.ManagerHandleCount++;
            }
            else
            {
                sharedBaselineEntry = new(
                    generatedDdlHash,
                    generatedDdl,
                    commandTimeoutSeconds,
                    timingContext
                );
                _sharedBaselines[fixtureSignature] = sharedBaselineEntry;
            }
        }

        return Task.FromResult(new MssqlGeneratedDdlBaselineDatabase(fixtureSignature, sharedBaselineEntry));
    }

    public async Task<MssqlGeneratedDdlBaselineLease> AcquireRestoredDatabaseAsync(
        int? commandTimeoutSeconds = null
    )
    {
        var resolvedCommandTimeoutSeconds = commandTimeoutSeconds
            ?? _sharedBaselineEntry.SlotCommandTimeoutSeconds;
        SharedBaselineSlot? leasedSlot = null;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sharedBaselineEntry.ActiveSlotLeaseCount++;

            if (_sharedBaselineEntry.IdleSlots.Count != 0)
            {
                leasedSlot = _sharedBaselineEntry.IdleSlots.Pop();
            }
        }

        try
        {
            if (leasedSlot is null)
            {
                leasedSlot = await CreateSharedBaselineSlotAsync(
                    _sharedBaselineEntry.TimingContext,
                    _sharedBaselineEntry.GeneratedDdl,
                    resolvedCommandTimeoutSeconds
                );
            }
            else
            {
                await RestoreSnapshotAsync(
                    _sharedBaselineEntry.TimingContext,
                    leasedSlot.Database.DatabaseName,
                    leasedSlot.SnapshotName,
                    resolvedCommandTimeoutSeconds
                );
                await leasedSlot.Database.RefreshResetPlanAsync(resolvedCommandTimeoutSeconds);
            }

            var acquiredSlot = leasedSlot;

            return new(acquiredSlot.Database, acquiredSlot.SnapshotName, () => ReturnSlotAsync(acquiredSlot));
        }
        catch (Exception primaryException)
        {
            List<Exception> cleanupExceptions = [];
            try
            {
                await ReleaseFaultedSlotAsync(leasedSlot);
            }
            catch (Exception cleanupException)
            {
                cleanupExceptions.Add(cleanupException);
            }

            MssqlLifecycleExceptionAggregator.Throw(primaryException, cleanupExceptions);
            throw new UnreachableException();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisposeSlotsAsync(ReleaseManagerHandle());
    }

    private List<SharedBaselineSlot> ReleaseManagerHandle()
    {
        lock (_sync)
        {
            if (
                !_sharedBaselines.TryGetValue(FixtureSignature, out var currentEntry)
                || !ReferenceEquals(currentEntry, _sharedBaselineEntry)
            )
            {
                return [];
            }

            _sharedBaselineEntry.ManagerHandleCount--;
            return CollectDisposableIdleSlotsIfUnused();
        }
    }

    private async ValueTask ReturnSlotAsync(SharedBaselineSlot slot)
    {
        await DisposeSlotsAsync(ReleaseSlot(slot));
    }

    private async ValueTask ReleaseFaultedSlotAsync(SharedBaselineSlot? slot)
    {
        await DisposeSlotsAsync(ReleaseFaultedSlot(slot));
    }

    private List<SharedBaselineSlot> ReleaseSlot(SharedBaselineSlot slot)
    {
        lock (_sync)
        {
            if (
                !_sharedBaselines.TryGetValue(FixtureSignature, out var currentEntry)
                || !ReferenceEquals(currentEntry, _sharedBaselineEntry)
            )
            {
                return [slot];
            }

            _sharedBaselineEntry.ActiveSlotLeaseCount--;

            if (
                _sharedBaselineEntry.ManagerHandleCount == 0
                && _sharedBaselineEntry.ActiveSlotLeaseCount == 0
            )
            {
                List<SharedBaselineSlot> slotsToDispose = [slot, .. _sharedBaselineEntry.IdleSlots];
                _sharedBaselineEntry.IdleSlots.Clear();
                _sharedBaselines.Remove(FixtureSignature);
                return slotsToDispose;
            }

            _sharedBaselineEntry.IdleSlots.Push(slot);
            return [];
        }
    }

    private List<SharedBaselineSlot> ReleaseFaultedSlot(SharedBaselineSlot? slot)
    {
        lock (_sync)
        {
            List<SharedBaselineSlot> slotsToDispose = slot is not null ? [slot] : [];

            if (
                !_sharedBaselines.TryGetValue(FixtureSignature, out var currentEntry)
                || !ReferenceEquals(currentEntry, _sharedBaselineEntry)
            )
            {
                return slotsToDispose;
            }

            _sharedBaselineEntry.ActiveSlotLeaseCount--;
            slotsToDispose.AddRange(CollectDisposableIdleSlotsIfUnused());
            return slotsToDispose;
        }
    }

    private List<SharedBaselineSlot> CollectDisposableIdleSlotsIfUnused()
    {
        if (_sharedBaselineEntry.ManagerHandleCount != 0 || _sharedBaselineEntry.ActiveSlotLeaseCount != 0)
        {
            return [];
        }

        List<SharedBaselineSlot> slotsToDispose = [.. _sharedBaselineEntry.IdleSlots];
        _sharedBaselineEntry.IdleSlots.Clear();
        _sharedBaselines.Remove(FixtureSignature);
        return slotsToDispose;
    }

    private static async Task<SharedBaselineSlot> CreateSharedBaselineSlotAsync(
        MssqlProvisioningTimingContext context,
        string generatedDdl,
        int commandTimeoutSeconds
    )
    {
        var database = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
            generatedDdl,
            commandTimeoutSeconds,
            context
        );
        var snapshotName = $"{database.DatabaseName}_baseline";

        try
        {
            await CreateSnapshotAsync(context, database.DatabaseName, snapshotName, commandTimeoutSeconds);
            SharedBaselineSlot slot = new(snapshotName, database);
            database.RelinquishDatabaseOwnership();
            return slot;
        }
        catch (Exception primaryException)
        {
            List<Exception> cleanupExceptions = [];
            try
            {
                await database.DisposeAsync();
            }
            catch (Exception cleanupException)
            {
                cleanupExceptions.Add(cleanupException);
            }

            MssqlLifecycleExceptionAggregator.Throw(primaryException, cleanupExceptions);
            throw new UnreachableException();
        }
    }

    private static async Task CreateSnapshotAsync(
        MssqlProvisioningTimingContext context,
        string databaseName,
        string snapshotName,
        int commandTimeoutSeconds
    )
    {
        var stopwatch = Stopwatch.StartNew();
        var outcome = "Succeeded";

        try
        {
            await MssqlDatabaseLifecycleCoordinator.ExecuteAsync(async connection =>
            {
                await DropSnapshotIfExistsWithRetryAsync(connection, snapshotName, commandTimeoutSeconds);

                IReadOnlyList<MssqlSnapshotSourceFile> snapshotFiles = await GetSnapshotFilesAsync(
                    connection,
                    databaseName,
                    commandTimeoutSeconds
                );
                var snapshotFileDefinitions = string.Join(
                    "," + Environment.NewLine,
                    snapshotFiles.Select(file =>
                        $"""    ( NAME = N'{EscapeSqlLiteral(file.LogicalName)}', FILENAME = N'{EscapeSqlLiteral(file.SnapshotPath)}' )"""
                    )
                );
                var sql = $"""
                    CREATE DATABASE {QuoteIdentifier(snapshotName)}
                    ON
                    {snapshotFileDefinitions}
                    AS SNAPSHOT OF {QuoteIdentifier(databaseName)};
                    """;

                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = commandTimeoutSeconds;
                await command.ExecuteNonQueryAsync();
            });
        }
        catch
        {
            outcome = "Failed";
            throw;
        }
        finally
        {
            stopwatch.Stop();
            MssqlProvisioningTimingRecorder.Record(
                outcome,
                stopwatch.Elapsed,
                databaseName,
                commandTimeoutSeconds,
                context.FixtureSignature,
                context.GeneratedDdlHash,
                "create-snapshot",
                context.LeaseStrategy,
                context.CallerMemberName,
                context.CallerFilePath,
                context.CallerLineNumber
            );
        }
    }

    private static async Task RestoreSnapshotAsync(
        MssqlProvisioningTimingContext context,
        string databaseName,
        string snapshotName,
        int commandTimeoutSeconds
    )
    {
        var stopwatch = Stopwatch.StartNew();
        var outcome = "Succeeded";

        try
        {
            SqlConnection.ClearAllPools();

            var sql = $"""
                BEGIN TRY
                    ALTER DATABASE {QuoteIdentifier(databaseName)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    RESTORE DATABASE {QuoteIdentifier(databaseName)} FROM DATABASE_SNAPSHOT = N'{EscapeSqlLiteral(
                    snapshotName
                )}';
                    ALTER DATABASE {QuoteIdentifier(databaseName)} SET MULTI_USER;
                END TRY
                BEGIN CATCH
                    BEGIN TRY
                        ALTER DATABASE {QuoteIdentifier(databaseName)} SET MULTI_USER;
                    END TRY
                    BEGIN CATCH
                    END CATCH;

                    THROW;
                END CATCH;
                """;

            await MssqlDatabaseLifecycleCoordinator.ExecuteAsync(async connection =>
            {
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = commandTimeoutSeconds;
                await command.ExecuteNonQueryAsync();
            });
        }
        catch
        {
            outcome = "Failed";
            throw;
        }
        finally
        {
            stopwatch.Stop();
            MssqlProvisioningTimingRecorder.Record(
                outcome,
                stopwatch.Elapsed,
                databaseName,
                commandTimeoutSeconds,
                context.FixtureSignature,
                context.GeneratedDdlHash,
                "restore-snapshot",
                context.LeaseStrategy,
                context.CallerMemberName,
                context.CallerFilePath,
                context.CallerLineNumber
            );
        }
    }

    private static async Task DropSnapshotIfExistsWithRetryAsync(
        SqlConnection connection,
        string snapshotName,
        int commandTimeoutSeconds
    )
    {
        Exception? lastException = null;

        for (var attempt = 1; attempt <= SnapshotDropMaxAttempts; attempt++)
        {
            try
            {
                await MssqlTestDatabaseHelper.DropSnapshotIfExistsAsync(
                    connection,
                    snapshotName,
                    commandTimeoutSeconds
                );

                if (!await SnapshotExistsAsync(connection, snapshotName, commandTimeoutSeconds))
                {
                    return;
                }
            }
            catch (Exception exception)
            {
                lastException = exception;
            }

            if (attempt <= SnapshotDropRetryDelays.Length)
            {
                await Task.Delay(SnapshotDropRetryDelays[attempt - 1]);
            }
        }

        var message =
            $"SQL Server snapshot '{snapshotName}' still exists after {SnapshotDropMaxAttempts} drop attempts; "
            + "the source database was not dropped so the snapshot cleanup failure is preserved.";

        throw lastException is null
            ? new InvalidOperationException(message)
            : new InvalidOperationException(message, lastException);
    }

    private static async Task<bool> SnapshotExistsAsync(
        SqlConnection connection,
        string snapshotName,
        int commandTimeoutSeconds
    )
    {
        const string sql = """
            SELECT CAST(
                CASE
                    WHEN EXISTS (SELECT 1 FROM sys.databases WHERE [name] = @snapshotName) THEN 1
                    ELSE 0
                END
                AS int
            );
            """;

        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = commandTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@snapshotName", snapshotName));

        return (int)(await command.ExecuteScalarAsync() ?? 0) == 1;
    }

    private static async Task<IReadOnlyList<MssqlSnapshotSourceFile>> GetSnapshotFilesAsync(
        SqlConnection connection,
        string databaseName,
        int commandTimeoutSeconds
    )
    {
        const string sql = """
            SELECT [file_id], [name], [physical_name]
            FROM sys.master_files
            WHERE [database_id] = DB_ID(@databaseName)
              AND [type_desc] = N'ROWS'
            ORDER BY [file_id];
            """;

        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = commandTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@databaseName", databaseName));

        List<MssqlSnapshotSourceFile> files = [];
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var fileId = reader.GetInt32(0);
            var logicalName = reader.GetString(1);
            var physicalName = reader.GetString(2);
            var snapshotPath = BuildSnapshotPath(physicalName, databaseName, fileId, logicalName);

            files.Add(new(LogicalName: logicalName, SnapshotPath: snapshotPath));
        }

        return files.Count != 0
            ? files
            : throw new InvalidOperationException(
                $"Could not locate data files for SQL Server database '{databaseName}'."
            );
    }

    public static string BuildSnapshotPath(
        string physicalName,
        string databaseName,
        int fileId,
        string logicalName
    )
    {
        var lastForwardSlashIndex = physicalName.LastIndexOf('/');
        var lastBackslashIndex = physicalName.LastIndexOf('\\');
        var lastSeparatorIndex = Math.Max(lastForwardSlashIndex, lastBackslashIndex);

        if (lastSeparatorIndex < 0)
        {
            throw new InvalidOperationException(
                $"Could not determine the data file directory for database '{databaseName}'."
            );
        }

        var snapshotFileName = $"{databaseName}_baseline_{fileId}_{SanitizeFileName(logicalName)}.ss";
        var separator = physicalName[lastSeparatorIndex];

        return lastSeparatorIndex == 0
            ? $"{separator}{snapshotFileName}"
            : $"{physicalName[..lastSeparatorIndex]}{separator}{snapshotFileName}";
    }

    private static async ValueTask DisposeSlotsAsync(IEnumerable<SharedBaselineSlot> slots)
    {
        List<Exception> exceptions = [];

        foreach (var slot in slots)
        {
            try
            {
                await slot.DisposeAsync();
            }
            catch (Exception exception)
            {
                exceptions.Add(exception);
            }
        }

        if (exceptions.Count == 0)
        {
            return;
        }

        if (exceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }

        throw new AggregateException(exceptions);
    }

    private static string QuoteIdentifier(string value)
    {
        return $"[{value.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    private static string EscapeSqlLiteral(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static string SanitizeFileName(string value)
    {
        return new([
            .. value.Select(character =>
                char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_'
            ),
        ]);
    }

    private sealed class SharedBaselineEntry(
        string generatedDdlHash,
        string generatedDdl,
        int slotCommandTimeoutSeconds,
        MssqlProvisioningTimingContext timingContext
    )
    {
        public string GeneratedDdlHash { get; } = generatedDdlHash;

        public string GeneratedDdl { get; } = generatedDdl;

        public int SlotCommandTimeoutSeconds { get; } = slotCommandTimeoutSeconds;

        public MssqlProvisioningTimingContext TimingContext { get; } = timingContext;

        public int ManagerHandleCount { get; set; } = 1;

        public int ActiveSlotLeaseCount { get; set; }

        public Stack<SharedBaselineSlot> IdleSlots { get; } = new();
    }

    private sealed class SharedBaselineSlot(string snapshotName, MssqlGeneratedDdlTestDatabase database)
        : IAsyncDisposable
    {
        public string SnapshotName { get; } = snapshotName;

        public MssqlGeneratedDdlTestDatabase Database { get; } = database;

        public async ValueTask DisposeAsync()
        {
            await MssqlDatabaseLifecycleCoordinator.ExecuteAsync(connection =>
                DropSnapshotIfExistsWithRetryAsync(connection, SnapshotName, DefaultCommandTimeoutSeconds)
            );
            await MssqlTestDatabaseHelper.DropDatabaseUnderLifecycleGateAsync(
                Database.DatabaseName,
                DefaultCommandTimeoutSeconds
            );
        }
    }

    private sealed record MssqlSnapshotSourceFile(string LogicalName, string SnapshotPath);
}

public sealed class MssqlGeneratedDdlBaselineLease : IAsyncDisposable
{
    private readonly Func<ValueTask> _releaseLeaseAsync;
    private bool _disposed;

    public MssqlGeneratedDdlBaselineLease(
        MssqlGeneratedDdlTestDatabase database,
        string snapshotName,
        Func<ValueTask> releaseLeaseAsync
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotName);
        ArgumentNullException.ThrowIfNull(releaseLeaseAsync);

        Database = database;
        SnapshotName = snapshotName;
        _releaseLeaseAsync = releaseLeaseAsync;
    }

    public MssqlGeneratedDdlTestDatabase Database { get; }

    public string SnapshotName { get; }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _releaseLeaseAsync();
    }
}
