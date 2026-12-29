// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Tests.Integration.Common;

public sealed class MssqlGeneratedDdlBackupBaselineDatabase : IAsyncDisposable
{
    private const int DefaultCommandTimeoutSeconds = 300;
    private static readonly object _sync = new();
    private static readonly Dictionary<string, SharedBackupEntry> _sharedBackups = new(
        StringComparer.Ordinal
    );

    private readonly SharedBackupEntry _sharedBackupEntry;
    private bool _disposed;

    private MssqlGeneratedDdlBackupBaselineDatabase(
        string fixtureSignature,
        SharedBackupEntry sharedBackupEntry
    )
    {
        FixtureSignature = fixtureSignature;
        _sharedBackupEntry = sharedBackupEntry;
    }

    public string FixtureSignature { get; }

    public static Task<MssqlGeneratedDdlBackupBaselineDatabase> CreateAsync(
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
            MssqlGeneratedDdlLeaseStrategy.BackupRestore,
            callerMemberName,
            callerFilePath,
            callerLineNumber
        );
        SharedBackupEntry sharedBackupEntry;

        lock (_sync)
        {
            if (_sharedBackups.TryGetValue(fixtureSignature, out var existingEntry))
            {
                sharedBackupEntry = existingEntry;

                if (
                    !string.Equals(
                        sharedBackupEntry.GeneratedDdlHash,
                        generatedDdlHash,
                        StringComparison.Ordinal
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Fixture signature '{fixtureSignature}' is already associated with different generated DDL."
                    );
                }

                sharedBackupEntry.ManagerHandleCount++;
            }
            else
            {
                sharedBackupEntry = new(generatedDdlHash, generatedDdl, commandTimeoutSeconds, timingContext);
                _sharedBackups[fixtureSignature] = sharedBackupEntry;
            }
        }

        return Task.FromResult(
            new MssqlGeneratedDdlBackupBaselineDatabase(fixtureSignature, sharedBackupEntry)
        );
    }

    public async Task<MssqlGeneratedDdlBackupBaselineLease> AcquireRestoredDatabaseAsync(
        int? commandTimeoutSeconds = null
    )
    {
        var resolvedCommandTimeoutSeconds = commandTimeoutSeconds
            ?? _sharedBackupEntry.LeaseCommandTimeoutSeconds;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sharedBackupEntry.ActiveLeaseCount++;
        }

        var databaseName = "";

        try
        {
            MssqlBackupBaselineState backupState = await _sharedBackupEntry.BackupState.Value;
            databaseName = MssqlTestDatabaseHelper.GenerateUniqueDatabaseName();

            await RestoreBackupAsync(
                _sharedBackupEntry.TimingContext,
                backupState.BackupPath,
                databaseName,
                backupState.Files,
                resolvedCommandTimeoutSeconds
            );

            var restoredDatabase = MssqlGeneratedDdlTestDatabase.AttachExisting(
                databaseName,
                FixtureSignature,
                _sharedBackupEntry.GeneratedDdlHash,
                MssqlGeneratedDdlLeaseStrategy.BackupRestore,
                backupState.ResetPlan
            );

            return new(restoredDatabase, () => ReturnLeaseAsync(restoredDatabase));
        }
        catch (Exception primaryException)
        {
            List<Exception> cleanupExceptions = [];
            if (!string.IsNullOrWhiteSpace(databaseName))
            {
                try
                {
                    await MssqlTestDatabaseHelper.DropDatabaseUnderLifecycleGateAsync(databaseName);
                }
                catch (Exception cleanupException)
                {
                    cleanupExceptions.Add(cleanupException);
                }
            }

            ReleaseActiveLease();
            MssqlLifecycleExceptionAggregator.Throw(primaryException, cleanupExceptions);
            throw new UnreachableException();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        ReleaseManagerHandle();
        return ValueTask.CompletedTask;
    }

    public static async Task<IReadOnlyList<MssqlDatabaseFileMetadata>> ReadDatabaseFilesAsync(
        string databaseName,
        int commandTimeoutSeconds = DefaultCommandTimeoutSeconds
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        const string sql = """
            SELECT [file_id], [name], [type_desc], [physical_name]
            FROM sys.master_files
            WHERE [database_id] = DB_ID(@databaseName)
            ORDER BY [file_id];
            """;

        await using SqlConnection connection = new(BaselineDatabaseConfiguration.MssqlAdminConnectionString!);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = commandTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@databaseName", databaseName));

        List<MssqlDatabaseFileMetadata> files = [];
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            files.Add(
                new(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2).Equals("LOG", StringComparison.OrdinalIgnoreCase) ? "L" : "D",
                    reader.GetString(3)
                )
            );
        }

        return files.Count != 0
            ? files
            : throw new InvalidOperationException(
                $"Could not locate SQL Server database files for '{databaseName}'."
            );
    }

    /// <summary>
    /// Copies a database through a checksummed backup, so the copy has the same pages, statistics, options
    /// and file sizes. The backup file is deleted afterwards.
    /// </summary>
    public static async Task<MssqlGeneratedDdlTestDatabase> CloneAsync(
        string sourceDatabaseName,
        int commandTimeoutSeconds
    )
    {
        CloneSource source = await CloneSource.BackUpAsync(sourceDatabaseName, commandTimeoutSeconds);
        return await OwnedResource.ReplaceAsync(source, () => source.RestoreAsync());
    }

    /// <summary>
    /// The backup of one of this run's databases, from which any number of copies can be made, each under a
    /// new name. It no longer needs the database it came from. Every backup has a file of its own, also when
    /// one database is backed up twice. Disposing deletes that file and none of the copies, and may be
    /// repeated.
    /// </summary>
    public sealed class CloneSource : IAsyncDisposable
    {
        private readonly string _backupPath;
        private readonly IReadOnlyList<MssqlDatabaseFileMetadata> _files;
        private readonly int _commandTimeoutSeconds;

        private CloneSource(
            string backupPath,
            IReadOnlyList<MssqlDatabaseFileMetadata> files,
            int commandTimeoutSeconds
        )
        {
            _backupPath = backupPath;
            _files = files;
            _commandTimeoutSeconds = commandTimeoutSeconds;
        }

        /// <summary>
        /// Backs up a database whose tables were just emptied, once that has freed their pages. SQL Server
        /// frees them in the background, up to seconds after the statement, and a backup taken before then
        /// holds them all, as does every copy made from it. Nothing is moved or shrunk to get there.
        /// </summary>
        /// <returns>The backup and the number of data pages in it.</returns>
        /// <exception cref="TimeoutException">
        /// The time was over before the pages were known to be free. Nothing was backed up.
        /// </exception>
        public static async Task<(CloneSource Source, long DataPages)> BackUpReducedAsync(
            string sourceDatabaseName,
            int commandTimeoutSeconds,
            TimeSpan settleTimeout
        )
        {
            RequireRunOwned(sourceDatabaseName);
            long mostPages = await WaitForFreedPagesAsync(
                sourceDatabaseName,
                commandTimeoutSeconds,
                settleTimeout
            );
            CloneSource source = await BackUpAsync(sourceDatabaseName, commandTimeoutSeconds);
            try
            {
                long dataPages = await source.ReadDataPagesAsync();
                return dataPages <= mostPages
                    ? (source, dataPages)
                    : throw new InvalidOperationException(
                        $"The backup of '{sourceDatabaseName}' has {dataPages} data pages and its tables "
                            + $"account for {mostPages} at most."
                    );
            }
            catch (Exception failure)
            {
                await OwnedResource.ReleaseAfterAsync(failure, source);
                throw;
            }
        }

        /// <summary>
        /// Waits until no dropped storage is left and no more pages are allocated than the tables have.
        /// Returns the most data pages that a backup may then hold: those of the tables, twice the one extent
        /// in 64 MB of file that keeps track of free space, and 1 MB for the rest.
        /// </summary>
        private static async Task<long> WaitForFreedPagesAsync(
            string databaseName,
            int commandTimeoutSeconds,
            TimeSpan settleTimeout
        )
        {
            if (settleTimeout <= TimeSpan.Zero)
            {
                throw new TimeoutException(
                    $"There is no time to wait for the pages of emptied tables in '{databaseName}': {settleTimeout}."
                );
            }

            // Type 0 is storage that was dropped and is not freed yet. An uncommitted change is read too, so
            // that one which is never committed ends in the timeout below and not in a wait for its locks.
            string sql = $"""
                EXEC {MssqlTestDatabaseHelper.QuoteIdentifier(databaseName)}.sys.sp_executesql N'
                    SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
                    SELECT
                        (SELECT COUNT_BIG(*) FROM sys.allocation_units WHERE type = 0),
                        (SELECT SUM(allocated_extent_page_count) FROM sys.dm_db_file_space_usage),
                        (SELECT SUM(total_pages) FROM sys.allocation_units WHERE type <> 0)
                            + (SELECT SUM(CAST(size AS bigint)) FROM sys.database_files WHERE type = 0) / 500 + 128;';
                """;
            string lastSeen = "nothing read";
            long started = Stopwatch.GetTimestamp();
            using CancellationTokenSource deadline = new(settleTimeout);
            // The clock is read as well, because the cancellation comes from a timer that can be late.
            bool IsOver() =>
                deadline.IsCancellationRequested || Stopwatch.GetElapsedTime(started) >= settleTimeout;
            try
            {
                await using SqlConnection connection = new(
                    BaselineDatabaseConfiguration.MssqlAdminConnectionString!
                );
                await connection.OpenAsync(deadline.Token);
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = commandTimeoutSeconds;
                while (true)
                {
                    await using (SqlDataReader reader = await command.ExecuteReaderAsync(deadline.Token))
                    {
                        await reader.ReadAsync(deadline.Token);
                        long dropped = reader.GetInt64(0);
                        long allocated = reader.GetInt64(1);
                        long mostPages = reader.GetInt64(2);
                        lastSeen =
                            $"{dropped} dropped allocation units, {allocated} pages allocated, "
                            + $"{mostPages} expected at most";
                        if (IsOver())
                        {
                            throw new OperationCanceledException();
                        }

                        if (dropped == 0 && allocated <= mostPages)
                        {
                            return mostPages;
                        }
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
                }
            }
            // SqlClient reports a cancelled command as a SqlException, not as a cancellation.
            catch (Exception failure) when (IsOver())
            {
                throw new TimeoutException(
                    $"The pages of emptied tables in '{databaseName}' were not free within {settleTimeout}: {lastSeen}.",
                    failure
                );
            }
        }

        /// <summary>
        /// Reads from the backup file how many pages of data, not of log, it holds.
        /// </summary>
        public async Task<long> ReadDataPagesAsync()
        {
            await using SqlConnection connection = new(
                BaselineDatabaseConfiguration.MssqlAdminConnectionString!
            );
            await connection.OpenAsync();
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText =
                $"RESTORE FILELISTONLY FROM DISK = N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(_backupPath)}';";
            command.CommandTimeout = _commandTimeoutSeconds;
            await using SqlDataReader reader = await command.ExecuteReaderAsync();
            int type = reader.GetOrdinal("Type");
            int size = reader.GetOrdinal("BackupSizeInBytes");
            long bytes = 0;
            while (await reader.ReadAsync())
            {
                bytes += reader.GetString(type) == "D" ? reader.GetInt64(size) : 0;
            }

            return bytes / 8_192;
        }

        public static async Task<CloneSource> BackUpAsync(
            string sourceDatabaseName,
            int commandTimeoutSeconds
        )
        {
            RequireRunOwned(sourceDatabaseName);
            IReadOnlyList<MssqlDatabaseFileMetadata> files = await ReadDatabaseFilesAsync(
                sourceDatabaseName,
                commandTimeoutSeconds
            );
            // Not named after the source: the file is overwritten and later deleted by its name.
            CloneSource source = new(
                MssqlTestDatabaseHelper.BuildSiblingFilePath(
                    files.First(file => file.Type == "D").PhysicalName,
                    $"{MssqlTestDatabaseHelper.RunOwnedDatabasePrefix}{Guid.NewGuid():N}_clone.bak"
                ),
                files,
                commandTimeoutSeconds
            );
            try
            {
                await SharedBackupEntry.BackupDatabaseAsync(
                    sourceDatabaseName,
                    source._backupPath,
                    commandTimeoutSeconds
                );
                return source;
            }
            catch (Exception failure)
            {
                // It may have written part of the file.
                await OwnedResource.ReleaseAfterAsync(failure, source);
                throw;
            }
        }

        private static void RequireRunOwned(string sourceDatabaseName)
        {
            if (
                !sourceDatabaseName.StartsWith(
                    MssqlTestDatabaseHelper.RunOwnedDatabasePrefix,
                    StringComparison.Ordinal
                )
            )
            {
                throw new ArgumentException(
                    $"'{sourceDatabaseName}' is not a database of this run.",
                    nameof(sourceDatabaseName)
                );
            }
        }

        public async Task<MssqlGeneratedDdlTestDatabase> RestoreAsync(
            [CallerMemberName] string callerMemberName = "",
            [CallerFilePath] string callerFilePath = "",
            [CallerLineNumber] int callerLineNumber = 0
        )
        {
            MssqlGeneratedDdlTestDatabase clone = MssqlGeneratedDdlTestDatabase.AttachExisting(
                MssqlTestDatabaseHelper.GenerateUniqueDatabaseName(),
                leaseStrategy: MssqlGeneratedDdlLeaseStrategy.BackupRestore
            );
            try
            {
                await RestoreBackupAsync(
                    new MssqlProvisioningTimingContext(
                        "",
                        "",
                        MssqlGeneratedDdlLeaseStrategy.BackupRestore,
                        callerMemberName,
                        callerFilePath,
                        callerLineNumber
                    ),
                    _backupPath,
                    clone.DatabaseName,
                    _files,
                    _commandTimeoutSeconds
                );
                return clone;
            }
            catch (Exception failure)
            {
                await OwnedResource.ReleaseAfterAsync(failure, clone);
                throw;
            }
        }

        public async ValueTask DisposeAsync() =>
            // Deletes nothing and does not fail when the file is already gone.
            await MssqlTestDatabaseHelper.ExecuteAdminNonQueryAsync(
                $"EXEC master.sys.xp_delete_files N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(_backupPath)}';",
                _commandTimeoutSeconds
            );
    }

    private async ValueTask ReturnLeaseAsync(MssqlGeneratedDdlTestDatabase database)
    {
        try
        {
            await database.DisposeAsync();
        }
        finally
        {
            ReleaseActiveLease();
        }
    }

    private void ReleaseManagerHandle()
    {
        lock (_sync)
        {
            if (
                !_sharedBackups.TryGetValue(FixtureSignature, out var currentEntry)
                || !ReferenceEquals(currentEntry, _sharedBackupEntry)
            )
            {
                return;
            }

            _sharedBackupEntry.ManagerHandleCount--;
            RemoveSharedEntryIfUnused();
        }
    }

    private void ReleaseActiveLease()
    {
        lock (_sync)
        {
            if (
                !_sharedBackups.TryGetValue(FixtureSignature, out var currentEntry)
                || !ReferenceEquals(currentEntry, _sharedBackupEntry)
            )
            {
                return;
            }

            _sharedBackupEntry.ActiveLeaseCount--;
            RemoveSharedEntryIfUnused();
        }
    }

    private void RemoveSharedEntryIfUnused()
    {
        if (_sharedBackupEntry.ManagerHandleCount != 0 || _sharedBackupEntry.ActiveLeaseCount != 0)
        {
            return;
        }

        // SQL Server has no safe file-delete primitive here; backup files live in the container
        // data directory and are cleaned up when the local or CI SQL Server container is removed.
        _sharedBackups.Remove(FixtureSignature);
    }

    private static async Task RestoreBackupAsync(
        MssqlProvisioningTimingContext context,
        string backupPath,
        string databaseName,
        IReadOnlyList<MssqlDatabaseFileMetadata> files,
        int commandTimeoutSeconds
    )
    {
        var stopwatch = Stopwatch.StartNew();
        var outcome = "Succeeded";

        try
        {
            SqlConnection.ClearAllPools();

            List<string> restoreOptions = ["CHECKSUM"];
            restoreOptions.AddRange(
                files.Select(file =>
                    $"MOVE N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(file.LogicalName)}' TO N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(file.BuildRestorePath(databaseName))}'"
                )
            );
            restoreOptions.Add("RECOVERY");
            restoreOptions.Add("REPLACE");

            var sql = $"""
                BEGIN TRY
                    IF DB_ID(N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(databaseName)}') IS NOT NULL
                    BEGIN
                        ALTER DATABASE {MssqlTestDatabaseHelper.QuoteIdentifier(databaseName)}
                            SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    END;

                    RESTORE DATABASE {MssqlTestDatabaseHelper.QuoteIdentifier(databaseName)}
                    FROM DISK = N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(backupPath)}'
                    WITH {string.Join("," + Environment.NewLine + "    ", restoreOptions)};

                    ALTER DATABASE {MssqlTestDatabaseHelper.QuoteIdentifier(databaseName)} SET MULTI_USER;
                END TRY
                BEGIN CATCH
                    BEGIN TRY
                        IF DB_ID(N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(databaseName)}') IS NOT NULL
                        BEGIN
                            ALTER DATABASE {MssqlTestDatabaseHelper.QuoteIdentifier(
                    databaseName
                )} SET MULTI_USER;
                        END;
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
                "restore-backup",
                context.LeaseStrategy,
                context.CallerMemberName,
                context.CallerFilePath,
                context.CallerLineNumber
            );
        }
    }

    private sealed class SharedBackupEntry
    {
        private readonly string _generatedDdl;

        public SharedBackupEntry(
            string generatedDdlHash,
            string generatedDdl,
            int leaseCommandTimeoutSeconds,
            MssqlProvisioningTimingContext timingContext
        )
        {
            GeneratedDdlHash = generatedDdlHash;
            _generatedDdl = generatedDdl;
            LeaseCommandTimeoutSeconds = leaseCommandTimeoutSeconds;
            TimingContext = timingContext;
            BackupState = new(BuildBackupBaselineStateAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public string GeneratedDdlHash { get; }

        public int LeaseCommandTimeoutSeconds { get; }

        public MssqlProvisioningTimingContext TimingContext { get; }

        public Lazy<Task<MssqlBackupBaselineState>> BackupState { get; }

        public int ManagerHandleCount { get; set; } = 1;

        public int ActiveLeaseCount { get; set; }

        private async Task<MssqlBackupBaselineState> BuildBackupBaselineStateAsync()
        {
            var stopwatch = Stopwatch.StartNew();
            var outcome = "Succeeded";
            var databaseName = "";
            MssqlGeneratedDdlTestDatabase? baselineDatabase = null;
            MssqlBackupBaselineState backupBaselineState;

            try
            {
                baselineDatabase = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
                    _generatedDdl,
                    LeaseCommandTimeoutSeconds,
                    TimingContext
                );
                databaseName = baselineDatabase.DatabaseName;

                await ApplyBackupReadyDatabaseOptionsAsync(databaseName, LeaseCommandTimeoutSeconds);
                IReadOnlyList<MssqlDatabaseFileMetadata> databaseFiles = await ReadDatabaseFilesAsync(
                    databaseName,
                    LeaseCommandTimeoutSeconds
                );
                MssqlDatabaseFileMetadata dataFile = databaseFiles.First(file =>
                    file.Type.Equals("D", StringComparison.OrdinalIgnoreCase)
                );
                var backupPath = MssqlDatabaseFileMetadata.BuildBackupPath(
                    databaseName,
                    dataFile.PhysicalName
                );

                await BackupDatabaseAsync(databaseName, backupPath, LeaseCommandTimeoutSeconds);
                IReadOnlyList<MssqlDatabaseFileMetadata> backupFiles = await ReadBackupFileListAsync(
                    backupPath,
                    LeaseCommandTimeoutSeconds
                );

                backupBaselineState = new(backupPath, backupFiles, baselineDatabase.ResetPlan);
            }
            catch (Exception primaryException)
            {
                outcome = "Failed";
                List<Exception> cleanupExceptions = [];
                if (baselineDatabase is not null)
                {
                    MssqlGeneratedDdlTestDatabase cleanupDatabase = baselineDatabase;
                    baselineDatabase = null;
                    try
                    {
                        await cleanupDatabase.DisposeAsync();
                    }
                    catch (Exception cleanupException)
                    {
                        cleanupExceptions.Add(cleanupException);
                    }
                }

                MssqlLifecycleExceptionAggregator.Throw(primaryException, cleanupExceptions);
                throw new UnreachableException();
            }
            finally
            {
                stopwatch.Stop();
                MssqlProvisioningTimingRecorder.Record(
                    outcome,
                    stopwatch.Elapsed,
                    databaseName,
                    LeaseCommandTimeoutSeconds,
                    TimingContext.FixtureSignature,
                    TimingContext.GeneratedDdlHash,
                    "backup-baseline",
                    TimingContext.LeaseStrategy,
                    TimingContext.CallerMemberName,
                    TimingContext.CallerFilePath,
                    TimingContext.CallerLineNumber
                );

                if (baselineDatabase is not null)
                {
                    await baselineDatabase.DisposeAsync();
                }
            }

            return backupBaselineState;
        }

        private static Task ApplyBackupReadyDatabaseOptionsAsync(
            string databaseName,
            int commandTimeoutSeconds
        )
        {
            var quotedDatabaseName = MssqlTestDatabaseHelper.QuoteIdentifier(databaseName);
            var sql = $"""
                ALTER DATABASE {quotedDatabaseName} SET RECOVERY SIMPLE;
                ALTER DATABASE {quotedDatabaseName} SET AUTO_CLOSE OFF;
                ALTER DATABASE {quotedDatabaseName} SET AUTO_SHRINK OFF;
                USE {quotedDatabaseName};
                CHECKPOINT;
                """;

            return MssqlTestDatabaseHelper.ExecuteAdminNonQueryAsync(sql, commandTimeoutSeconds);
        }

        public static Task BackupDatabaseAsync(
            string databaseName,
            string backupPath,
            int commandTimeoutSeconds
        )
        {
            var quotedDatabaseName = MssqlTestDatabaseHelper.QuoteIdentifier(databaseName);
            var escapedBackupPath = MssqlTestDatabaseHelper.EscapeSqlLiteral(backupPath);
            var escapedBackupName = MssqlTestDatabaseHelper.EscapeSqlLiteral(
                $"{databaseName} generated-DDL baseline"
            );
            var sql = $"""
                BACKUP DATABASE {quotedDatabaseName}
                TO DISK = N'{escapedBackupPath}'
                WITH COPY_ONLY, CHECKSUM, COMPRESSION, FORMAT, INIT, NAME = N'{escapedBackupName}';
                """;

            return MssqlTestDatabaseHelper.ExecuteAdminNonQueryAsync(sql, commandTimeoutSeconds);
        }

        public static async Task<IReadOnlyList<MssqlDatabaseFileMetadata>> ReadBackupFileListAsync(
            string backupPath,
            int commandTimeoutSeconds
        )
        {
            var sql = $"""
                RESTORE FILELISTONLY
                FROM DISK = N'{MssqlTestDatabaseHelper.EscapeSqlLiteral(backupPath)}';
                """;

            await using SqlConnection connection = new(
                BaselineDatabaseConfiguration.MssqlAdminConnectionString!
            );
            await connection.OpenAsync();
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = commandTimeoutSeconds;

            List<MssqlDatabaseFileMetadata> files = [];
            await using var reader = await command.ExecuteReaderAsync();
            var fileIdOrdinal = reader.GetOrdinal("FileId");
            var logicalNameOrdinal = reader.GetOrdinal("LogicalName");
            var typeOrdinal = reader.GetOrdinal("Type");
            var physicalNameOrdinal = reader.GetOrdinal("PhysicalName");

            while (await reader.ReadAsync())
            {
                files.Add(
                    new(
                        Convert.ToInt32(reader.GetValue(fileIdOrdinal), CultureInfo.InvariantCulture),
                        reader.GetString(logicalNameOrdinal),
                        reader.GetString(typeOrdinal),
                        reader.GetString(physicalNameOrdinal)
                    )
                );
            }

            return files.Count != 0
                ? files
                : throw new InvalidOperationException(
                    $"Could not locate SQL Server backup file metadata for '{backupPath}'."
                );
        }
    }

    private sealed record MssqlBackupBaselineState(
        string BackupPath,
        IReadOnlyList<MssqlDatabaseFileMetadata> Files,
        MssqlDatabaseResetPlan ResetPlan
    );
}

public sealed class MssqlGeneratedDdlBackupBaselineLease : IAsyncDisposable
{
    private readonly Func<ValueTask> _releaseLeaseAsync;
    private bool _disposed;

    public MssqlGeneratedDdlBackupBaselineLease(
        MssqlGeneratedDdlTestDatabase database,
        Func<ValueTask> releaseLeaseAsync
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(releaseLeaseAsync);

        Database = database;
        _releaseLeaseAsync = releaseLeaseAsync;
    }

    public MssqlGeneratedDdlTestDatabase Database { get; }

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
