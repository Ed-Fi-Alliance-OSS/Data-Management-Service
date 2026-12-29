// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// One bulk insert into a database made for it.
/// </summary>
/// <param name="Evidence">The insert.</param>
/// <param name="ResetMs">The untimed work before it: copying, checking and warming.</param>
internal sealed record PerfTrackedChangeWriteSample(PerfTrackedChangeWriteEvidence Evidence, double ResetMs);

/// <summary>
/// How every insert into one table was prepared, for the evidence.
/// </summary>
/// <param name="Table">The tracked table.</param>
/// <param name="Reset">How each execution gets its database.</param>
/// <param name="CachePreparation">What is read into memory before each insert.</param>
/// <param name="ServerSettings">
/// Version, memory and logging settings the times depend on, read once when the templates were made.
/// </param>
/// <param name="DatabaseFiles">
/// The size of each file that a copy of a variant starts with, on SQL Server, and the data pages in the
/// backup it is restored from. PostgreSQL has none to report.
/// </param>
/// <param name="PinnedState">What every copy of a variant is held to before its insert.</param>
internal sealed partial record PerfTrackedChangeWriteSetup(
    string Table,
    string Reset,
    string CachePreparation,
    IReadOnlyList<string> ServerSettings,
    IReadOnlyDictionary<PerfVariant, IReadOnlyList<string>> DatabaseFiles,
    IReadOnlyDictionary<PerfVariant, IReadOnlyList<PerfPhysicalObject>> PinnedState
)
{
    /// <summary>
    /// The least free data space and the least log size of a SQL Server template, so that no insert waits for
    /// a file to grow. The other tables are still full when the data file is sized, so it has more free space
    /// than this once they are empty. A sample during which a file grew is refused.
    /// </summary>
    public const int MssqlFreeDataMegabytes = 512;
    public const int MssqlLogMegabytes = 1_024;

    private const string BackupPagesLabel = "backup data pages = ";

    public static string ResetOf(PerfProvider provider) =>
        provider == PerfProvider.Postgresql
            ? "new database per execution: CREATE DATABASE TEMPLATE STRATEGY FILE_COPY"
            : "new database per execution: RESTORE DATABASE from one backup, "
                + $"at least {MssqlFreeDataMegabytes} MB data free and at least {MssqlLogMegabytes} MB log";

    public static string CachePreparationOf(PerfProvider provider) =>
        provider == PerfProvider.Postgresql
            ? "pg_prewarm of the inputs and of every index of the table; EXPLAIN of the insert"
            : "scan of the inputs and of every secondary index of the table; CHECKPOINT";

    /// <summary>
    /// How <see cref="DatabaseFiles"/> says how large the backup of a template is.
    /// </summary>
    public static string DescribeBackup(long dataPages) => $"{BackupPagesLabel}{dataPages}";

    /// <summary>
    /// What this lacks to show that every insert started from a restored physical state, or null when
    /// nothing does. It holds the setup to the method of its provider and not to another record of the
    /// same state, which could lack the same.
    /// </summary>
    /// <param name="provider">The provider the inserts ran on.</param>
    /// <param name="inputs">Every input of <see cref="Table"/>, which each copy holds.</param>
    public string? FindGap(PerfProvider provider, IReadOnlyList<PerfTrackedChangeWriteInput> inputs)
    {
        if (Reset != ResetOf(provider))
        {
            return $"they were reset by '{Reset}'";
        }

        if (CachePreparation != CachePreparationOf(provider))
        {
            return $"their cache was prepared by '{CachePreparation}'";
        }

        string target = $"tracked_changes_edfi.{Table}";
        string[] candidateIndexes =
        [
            .. PerfTrackedIndexDefinition
                .FromOverlay(provider)
                .Where(index => index.Table == Table)
                .Select(index => index.Name),
        ];
        foreach (PerfVariant variant in Enum.GetValues<PerfVariant>())
        {
            IReadOnlyList<PerfPhysicalObject> state = PinnedState.GetValueOrDefault(variant, []);
            if (!PerfTrackedChangeIndexPhysicalState.HasDatabase(state))
            {
                return $"the {variant} has no state of its database";
            }

            if (
                inputs
                    .Select(input => input.Table.Table.ToString())
                    .Prepend(target)
                    .FirstOrDefault(table =>
                        !PerfTrackedChangeIndexPhysicalState.HasTable(provider, state, table)
                    ) is
                { } missing
            )
            {
                return $"the {variant} has no state of {missing}";
            }

            if (
                Array.Find(candidateIndexes, index =>
                    PerfTrackedChangeIndexPhysicalState.HasIndex(provider, state, target, index)
                    != (variant == PerfVariant.Candidate)
                ) is
                { } unexpected
            )
            {
                return $"the {variant} has {(variant == PerfVariant.Candidate ? "no" : "a")} state of {unexpected}";
            }

            if (
                !DatabaseFiles.TryGetValue(variant, out IReadOnlyList<string>? files)
                || !(provider == PerfProvider.Postgresql ? files.Count == 0 : DescribesBackup(files))
            )
            {
                return $"the {variant} has the files [{string.Join(", ", files ?? [])}]";
            }
        }

        return null;
    }

    /// <summary>
    /// Whether these are data and log files of at least the size a template is given, and one backup.
    /// </summary>
    private static bool DescribesBackup(IReadOnlyList<string> files)
    {
        Match[] sizes = [.. files.Select(file => DatabaseFile().Match(file)).Where(match => match.Success)];
        string[] backups =
        [
            .. files.Where(file => file.StartsWith(BackupPagesLabel, StringComparison.Ordinal)),
        ];
        return sizes.Length + backups.Length == files.Count
            && HasFiles("ROWS", MssqlFreeDataMegabytes)
            && HasFiles("LOG", MssqlLogMegabytes)
            && backups is [{ } backup]
            && ParseCount(backup[BackupPagesLabel.Length..]) > 0;

        bool HasFiles(string type, int leastMegabytes)
        {
            Match[] ofType = [.. sizes.Where(size => size.Groups["type"].Value == type)];
            return ofType.Length > 0
                && Array.TrueForAll(ofType, size => ParseCount(size.Groups["size"].Value) >= leastMegabytes);
        }
    }

    private static long ParseCount(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long count) ? count : 0;

    [GeneratedRegex(@"^(?<type>ROWS|LOG) [0-9]+ MB = (?<size>[0-9]+)\z", RegexOptions.ExplicitCapture)]
    private static partial Regex DatabaseFile();
}

/// <summary>
/// Runs the bulk inserts of one tracked table, each in a database of its own that is copied from the same
/// template of its variant and dropped afterwards. A template holds the table and its two inputs; every
/// other table is empty, so that a copy is small.
/// <para>
/// SQL Server restores a backup and does not revert a database snapshot. While a snapshot exists, every
/// first change of a page costs more, also after reverts. In a probe that raised a candidate's write ratio
/// from about 4 to about 7 with little spread, which the noise check cannot see.
/// </para>
/// </summary>
internal sealed class PerfTrackedChangeWriteBench : IAsyncDisposable
{
    private const int MssqlFreeDataMegabytes = PerfTrackedChangeWriteSetup.MssqlFreeDataMegabytes;
    private const int MssqlLogMegabytes = PerfTrackedChangeWriteSetup.MssqlLogMegabytes;

    private const string PostgresqlSettingsSql = """
        SELECT name || ' = ' || current_setting(name)
        FROM pg_settings
        WHERE name IN ('server_version', 'shared_buffers', 'effective_cache_size', 'work_mem', 'wal_level',
            'max_wal_size', 'checkpoint_timeout', 'full_page_writes', 'synchronous_commit', 'fsync', 'jit')
        ORDER BY name;
        """;

    private const string MssqlSettingsSql = """
        SELECT CONCAT('version = ', CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)))
        UNION ALL
        SELECT CONCAT(name, ' = ', CAST(value_in_use AS nvarchar(64))) COLLATE DATABASE_DEFAULT
        FROM sys.configurations
        WHERE name IN ('max server memory (MB)', 'max degree of parallelism', 'cost threshold for parallelism')
        UNION ALL
        SELECT CONCAT('memory target MB = ', committed_target_kb / 1024) FROM sys.dm_os_sys_info;
        """;

    private const string MssqlFilesSql = """
        SELECT CONCAT(type_desc, ' ', file_id, ' MB = ', size / 128) FROM sys.database_files ORDER BY file_id;
        """;

    private readonly PerfReadConfiguration _configuration;
    private readonly PerfTrackedChangeIndexFixture _fixture;
    private readonly PerfTrackedChangeWriteInput[] _inputs;
    private readonly HashSet<string> _retainedTables;
    private readonly Dictionary<PerfVariant, PerfTrackedChangeIndexTemplate> _templates = [];
    private readonly Dictionary<PerfVariant, IReadOnlyList<PerfPhysicalObject>> _pinnedState = [];
    private readonly Dictionary<PerfVariant, IReadOnlyList<string>> _databaseFiles = [];
    private IReadOnlyList<string> _serverSettings = [];

    private PerfTrackedChangeWriteBench(
        PerfReadConfiguration configuration,
        PerfTrackedChangeIndexFixture fixture,
        string resourceName
    )
    {
        _configuration = configuration;
        _fixture = fixture;
        _inputs = [.. fixture.WriteInputs.Where(input => input.Shape.ResourceName == resourceName)];
        if (_inputs.Length == 0)
        {
            throw new ArgumentException($"'{resourceName}' has no bulk inserts.", nameof(resourceName));
        }

        Table = resourceName;
        _retainedTables =
        [
            $"tracked_changes_edfi.{resourceName}",
            .. _inputs.Select(input => input.Table.Table.ToString()),
        ];
    }

    public string Table { get; }

    public PerfTrackedChangeWriteSetup Setup =>
        new(
            Table,
            PerfTrackedChangeWriteSetup.ResetOf(_configuration.Provider),
            PerfTrackedChangeWriteSetup.CachePreparationOf(_configuration.Provider),
            _serverSettings,
            _databaseFiles,
            _pinnedState
        );

    private bool IsPostgresql => _configuration.Provider == PerfProvider.Postgresql;

    /// <param name="configuration">The configuration both variants run in.</param>
    /// <param name="sources">The settled databases to copy. No connection to them may be open.</param>
    /// <param name="fixture">The data they hold.</param>
    /// <param name="resourceName">The tracked table to insert into.</param>
    public static async Task<PerfTrackedChangeWriteBench> CreateAsync(
        PerfReadConfiguration configuration,
        IReadOnlyDictionary<PerfVariant, PerfTrackedChangeIndexDatabase> sources,
        PerfTrackedChangeIndexFixture fixture,
        string resourceName
    )
    {
        PerfTrackedChangeWriteBench bench = new(configuration, fixture, resourceName);
        try
        {
            foreach (PerfVariant variant in Enum.GetValues<PerfVariant>())
            {
                await bench.AddTemplateAsync(variant, await sources[variant].CloneAsync());
            }

            PerfTrackedChangeIndexPhysicalState.RequireEquivalent(
                bench._pinnedState[PerfVariant.Baseline],
                bench._pinnedState[PerfVariant.Candidate],
                PerfTrackedIndexDefinition
                    .FromOverlay(configuration.Provider)
                    .Select(index => index.Name)
                    .ToHashSet()
            );
            // Found only when the run is verified, it would cost the whole run.
            return bench.Setup.FindGap(configuration.Provider, bench._inputs) is { } gap
                ? throw new PerfObservationException($"The inserts into {resourceName} lack evidence: {gap}.")
                : bench;
        }
        catch (Exception failure)
        {
            await OwnedResource.ReleaseAfterAsync(failure, bench);
            throw;
        }
    }

    /// <summary>
    /// Makes a database, inserts one input into it once, and drops it, whatever happened.
    /// </summary>
    public async Task<PerfTrackedChangeWriteSample> InsertAsync(
        PerfTrackedWriteShape shape,
        PerfVariant variant
    )
    {
        PerfTrackedChangeWriteInput input = Array.Find(_inputs, candidate => candidate.Shape == shape)
            ?? throw new ArgumentException($"'{shape.Id}' is not an insert into {Table}.", nameof(shape));
        long started = Stopwatch.GetTimestamp();
        await using PerfTrackedChangeIndexDatabase database = await _templates[variant].CloneAsync();
        await using DbConnection connection = await database.OpenConnectionAsync();
        await RequirePinnedStateAsync(connection, variant);
        await WarmAsync(connection, input);
        long filePages = await ReadFilePagesAsync(connection);
        TimeSpan reset = Stopwatch.GetElapsedTime(started);

        PerfTrackedChangeWriteEvidence evidence = await PerfTrackedChangeWriteEvidence.CaptureAsync(
            connection,
            input,
            variant
        );
        long filePagesAfter = await ReadFilePagesAsync(connection);
        return filePagesAfter == filePages
            ? new PerfTrackedChangeWriteSample(evidence, reset.TotalMilliseconds)
            : throw new PerfObservationException(
                $"The evidence of '{shape.Id}' is refused: its files grew from {filePages} to {filePagesAfter} pages."
            );
    }

    /// <summary>
    /// Measures and decides one insert by the paired protocol.
    /// </summary>
    public Task<PerfWriteShapeDecision> MeasureAsync(
        PerfTrackedWriteShape shape,
        Func<PerfScheduledExecution, PerfTrackedChangeWriteSample, Task> recordAsync
    ) =>
        PerfWriteShapeDecision.MeasureAsync(
            _configuration,
            shape,
            variant => InsertAsync(shape, variant),
            recordAsync
        );

    public async ValueTask DisposeAsync()
    {
        List<Exception> failures = [];
        foreach (PerfTrackedChangeIndexTemplate template in _templates.Values)
        {
            try
            {
                await template.DisposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        _templates.Clear();
        if (failures.Count > 0)
        {
            throw new AggregateException("A template may be left behind.", failures);
        }
    }

    /// <summary>
    /// Empties a copy but for the measured table and its inputs, holds those to what they were, and makes
    /// the template of a variant from it. The copy is dropped if any of that fails.
    /// </summary>
    private async Task AddTemplateAsync(PerfVariant variant, PerfTrackedChangeIndexDatabase copy)
    {
        IReadOnlyList<string> databaseFiles;
        try
        {
            await using DbConnection connection = await copy.OpenConnectionAsync();
            await copy.RequireIndexesAsync(connection, variant == PerfVariant.Candidate);
            IReadOnlyList<PerfPhysicalObject> before = await ReadStateAsync(connection);
            await ReduceAsync(connection);
            IReadOnlyList<PerfPhysicalObject> after = await ReadStateAsync(connection);
            PerfTrackedChangeIndexPhysicalState.RequireEquivalent(before, after, new HashSet<string>());
            await RequireCacheAsync(connection);
            _pinnedState.Add(variant, after);
            databaseFiles = IsPostgresql ? [] : await ReadLinesAsync(connection, MssqlFilesSql);
            if (_serverSettings.Count == 0)
            {
                _serverSettings = await ReadLinesAsync(
                    connection,
                    IsPostgresql ? PostgresqlSettingsSql : MssqlSettingsSql
                );
            }
        }
        catch (Exception failure)
        {
            await OwnedResource.ReleaseAfterAsync(failure, copy);
            throw;
        }

        PerfTrackedChangeIndexTemplate template = await copy.FreezeAsync();
        _templates.Add(variant, template);
        _databaseFiles.Add(
            variant,
            template.BackupPages is { } pages
                ? [.. databaseFiles, PerfTrackedChangeWriteSetup.DescribeBackup(pages)]
                : databaseFiles
        );
    }

    private static async Task<IReadOnlyList<string>> ReadLinesAsync(DbConnection connection, string sql) =>
        [.. (await PerfTrackedChangeIndexPhysicalState.QueryAsync(connection, sql)).Select(row => row[0])];

    private async Task ReduceAsync(DbConnection connection)
    {
        string retained = string.Join(", ", _retainedTables.Select(table => $"'{table}'"));
        string statements = IsPostgresql
            ? $"""
                SELECT 'CREATE EXTENSION pg_prewarm SCHEMA {PerfTrackedChangeWriteInput.InputSchema}; TRUNCATE '
                    || string_agg(format('%I.%I', n.nspname, c.relname), ', ') || ';'
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relkind = 'r' AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
                    AND concat(n.nspname, '.', c.relname) NOT IN ({retained});
                """
            // A table that a foreign key refers to cannot be truncated, however empty the other one is. The
            // log can only shrink to a multiple of its parts, so it is made at least as large as wanted.
            : $"""
                SELECT statement FROM (
                    SELECT 0 AS ordinal, CONCAT('ALTER TABLE ', QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)),
                        '.', QUOTENAME(OBJECT_NAME(parent_object_id)), ' DROP CONSTRAINT ', QUOTENAME(name), ';')
                        AS statement
                    FROM sys.foreign_keys
                    UNION ALL
                    SELECT 1, CONCAT('TRUNCATE TABLE ', QUOTENAME(s.name), '.', QUOTENAME(t.name), ';')
                    FROM sys.tables t
                    JOIN sys.schemas s ON s.schema_id = t.schema_id
                    WHERE CONCAT(s.name, '.', t.name) NOT IN ({retained}) AND EXISTS (
                        SELECT 1 FROM sys.dm_db_partition_stats p
                        WHERE p.object_id = t.object_id AND p.row_count > 0)
                    UNION ALL
                    SELECT 2, CONCAT('CHECKPOINT; DBCC SHRINKFILE (', QUOTENAME(name), ', {MssqlLogMegabytes}) WITH NO_INFOMSGS;')
                    FROM sys.database_files WHERE type = 1 AND size / 128 > {MssqlLogMegabytes}
                    UNION ALL
                    SELECT 3, CONCAT('IF (SELECT size / 128 FROM sys.database_files WHERE file_id = ', file_id,
                        ') < ', wanted, ' ALTER DATABASE CURRENT MODIFY FILE (NAME = ', QUOTENAME(name),
                        ', SIZE = ', wanted, ' MB);')
                    FROM (
                        SELECT file_id, name, CASE type WHEN 1 THEN {MssqlLogMegabytes}
                            ELSE FILEPROPERTY(name, 'SpaceUsed') / 128 + {MssqlFreeDataMegabytes} END AS wanted
                        FROM sys.database_files
                    ) files
                ) steps
                ORDER BY ordinal, statement;
                """;
        foreach (
            string[] statement in await PerfTrackedChangeIndexPhysicalState.QueryAsync(connection, statements)
        )
        {
            await PerfSeederDatabase.ExecuteNonQueryAsync(connection, statement[0]);
        }
    }

    private async Task RequirePinnedStateAsync(DbConnection connection, PerfVariant variant)
    {
        PerfTrackedChangeIndexPhysicalState.RequireEquivalent(
            _pinnedState[variant],
            await ReadStateAsync(connection),
            new HashSet<string>()
        );
        long highestVersion = await PerfSeederDatabase.ExecuteScalarAsync(
            connection,
            $"SELECT MAX(\"ChangeVersion\") FROM \"tracked_changes_edfi\".\"{Table}\";"
        );
        if (highestVersion != _fixture.HighestTrackedChangeVersion)
        {
            throw new PerfFixtureLoadException([
                $"{Table} ends at ChangeVersion {highestVersion} before an insert, not {_fixture.HighestTrackedChangeVersion}.",
            ]);
        }
    }

    /// <summary>
    /// The state of the database, the measured table and its inputs. The other tables are not compared,
    /// because emptying them is meant to change them.
    /// </summary>
    private async Task<IReadOnlyList<PerfPhysicalObject>> ReadStateAsync(DbConnection connection) =>
        [
            .. (
                await PerfTrackedChangeIndexPhysicalState.ReadAsync(connection, _configuration.Provider)
            ).Where(item => item.Table.Length == 0 || _retainedTables.Contains(item.Table)),
        ];

    /// <summary>
    /// A new database has nothing in the server's memory. This reads what the insert will read, for both
    /// variants alike. The table's own rows are left out: an insert only needs its last page.
    /// </summary>
    private async Task WarmAsync(DbConnection connection, PerfTrackedChangeWriteInput input)
    {
        if (IsPostgresql)
        {
            await PerfSeederDatabase.ExecuteScalarAsync(
                connection,
                $"SELECT SUM(\"{PerfTrackedChangeWriteInput.InputSchema}\".pg_prewarm(relation)) FROM ({WarmedRelationsSql}) warmed;"
            );
            await PerfSeederDatabase.ExecuteNonQueryAsync(connection, $"EXPLAIN {input.InsertSql}");
            return;
        }

        List<string[]> scans = await PerfTrackedChangeIndexPhysicalState.QueryAsync(
            connection,
            $"""
            SELECT CONCAT('SELECT COUNT_BIG(*) FROM ', QUOTENAME(OBJECT_SCHEMA_NAME(object_id)), '.',
                QUOTENAME(OBJECT_NAME(object_id)), ' WITH (INDEX (', index_id, '));')
            FROM ({WarmedRelationsSql}) warmed;
            """
        );
        foreach (string[] scan in scans)
        {
            await PerfSeederDatabase.ExecuteScalarAsync(connection, scan[0]);
        }

        await PerfSeederDatabase.ExecuteNonQueryAsync(connection, "CHECKPOINT;");
    }

    private string WarmedRelationsSql =>
        IsPostgresql
            ? $"""
                SELECT c.oid::regclass AS relation, pg_relation_size(c.oid) AS bytes
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                LEFT JOIN pg_index x ON x.indexrelid = c.oid
                WHERE (n.nspname = '{PerfTrackedChangeWriteInput.InputSchema}' AND c.relkind IN ('r', 'i')
                        AND c.relpages > 0)
                    OR x.indrelid = '"tracked_changes_edfi"."{Table}"'::regclass
                """
            : $"""
                SELECT i.object_id, i.index_id, (
                    SELECT SUM(p.used_page_count) * 8192 FROM sys.dm_db_partition_stats p
                    WHERE p.object_id = i.object_id AND p.index_id = i.index_id) AS bytes
                FROM sys.indexes i
                JOIN sys.dm_db_partition_stats r ON r.object_id = i.object_id AND r.index_id = i.index_id
                WHERE r.row_count > 0 AND (
                    OBJECT_SCHEMA_NAME(i.object_id) = '{PerfTrackedChangeWriteInput.InputSchema}'
                    OR (i.object_id = OBJECT_ID('tracked_changes_edfi.{Table}') AND i.index_id > 1))
                """;

    /// <summary>
    /// Refuses a server whose memory cannot hold twice what is warmed, because it would drop part of it
    /// again before the insert, and more of the candidate's.
    /// </summary>
    private async Task RequireCacheAsync(DbConnection connection)
    {
        long warmed = await PerfSeederDatabase.ExecuteScalarAsync(
            connection,
            $"SELECT SUM(bytes) FROM ({WarmedRelationsSql}) warmed;"
        );
        long cache = await PerfSeederDatabase.ExecuteScalarAsync(
            connection,
            IsPostgresql
                ? "SELECT pg_size_bytes(current_setting('shared_buffers'));"
                : "SELECT committed_target_kb * 1024 FROM sys.dm_os_sys_info;"
        );
        if (warmed * 2 > cache)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The inserts into {Table} need {warmed} bytes in memory and the server's cache has {cache}, less than twice that."
                )
            );
        }
    }

    private async Task<long> ReadFilePagesAsync(DbConnection connection) =>
        IsPostgresql
            ? 0
            : await PerfSeederDatabase.ExecuteScalarAsync(
                connection,
                "SELECT SUM(CAST(size AS bigint)) FROM sys.database_files;"
            );
}
