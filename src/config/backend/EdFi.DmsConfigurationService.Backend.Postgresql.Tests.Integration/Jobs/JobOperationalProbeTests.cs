// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration.Jobs;

/// <summary>
/// DMS-1437 step 0.2 operational assessment (spec §6.2). Each fixture creates the scratch schema
/// <c>dmscs_probe</c> with the <c>Job</c> and <c>JobSchedule</c> shapes and indexes of spec §3 in its own database,
/// runs the spec's SQL (D-3, D-4, D-6, D-8, D-9, D-17, including the amendments adopted at the step 0.2 review:
/// the index-ordered claim, the inline D-9 form, and bounded exhaust batches) through raw Npgsql commands, and drops
/// the schema afterwards. Nothing here touches repositories, options, hosted services, or the <c>dmscs</c> schema.
/// </summary>
/// <remarks>
/// <para>
/// The PostgreSQL job runs this assembly unfiltered, so <c>[Explicit]</c> on every concrete fixture is what keeps
/// these probes off pull-request CI. Run them with
/// <c>dotnet test … --filter "Category=OperationalProbe"</c>. The server comes from
/// <c>ConnectionStrings__JobProbePostgresql</c> when set, otherwise from <c>DatabaseSettings:DatabaseConnection</c>;
/// the probe database <c>edfi_cms_job_probe</c> is created on that server when absent. Set
/// <c>CONFIGURATION_SERVICE_JOB_PROBE_RESULTS</c> to a file path to append every measurement as a tab-separated line.
/// </para>
/// <para>
/// Absolute latencies are hardware-dependent evidence. The assertions are the spec §6.2 acceptance thresholds and
/// the correctness invariants each probe exists to exercise.
/// </para>
/// </remarks>
[Category("OperationalProbe")]
[NonParallelizable]
public abstract class JobOperationalProbeBase
{
    protected const string ProbeDatabaseName = "edfi_cms_job_probe";
    protected const int MaxAttempts = 5;
    protected const int LeaseSeconds = 300;
    protected const int ClaimCommandTimeoutSeconds = 5;

    /// <summary>
    /// The candidate RenewalTimeout (RenewalInterval / 2). It must exceed the 5 s WriteLockWait: with the two equal,
    /// the client-side timeout races the server's lock timeout and Npgsql's cancellation wait (CancellationTimeout,
    /// 2 s by default) delays or replaces the lock-timeout error.
    /// </summary>
    protected const int OwnershipWriteCommandTimeoutSeconds = 30;
    protected const int RetentionCommandTimeoutSeconds = 30;
    protected const string ExhaustedMessage = "The job exceeded the maximum number of attempts.";

    /// <summary>The fixed D-6 batch bound adopted at the step 0.2 review (A4).</summary>
    protected const int ExhaustBatchSize = 1_000;

    private static readonly object _resultsFileLock = new();
    private NpgsqlDataSource? _dataSource;

    protected NpgsqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("The probe schema has not been created.");

    private static string ServerConnectionString =>
        Environment.GetEnvironmentVariable("ConnectionStrings__JobProbePostgresql")
            is { Length: > 0 } configured
            ? configured
            : Configuration.DatabaseOptions.Value.DatabaseConnection;

    [OneTimeSetUp]
    public async Task CreateProbeSchema()
    {
        NpgsqlConnectionStringBuilder server = new(ServerConnectionString);
        NpgsqlConnectionStringBuilder admin = new(server.ConnectionString)
        {
            Database = "postgres",
            Pooling = false,
        };

        await using (NpgsqlConnection connection = new(admin.ConnectionString))
        {
            await connection.OpenAsync();
            await using NpgsqlCommand exists = new(
                "SELECT 1 FROM pg_database WHERE datname = @Name",
                connection
            );
            exists.Parameters.AddWithValue("Name", ProbeDatabaseName);
            if (await exists.ExecuteScalarAsync() is null)
            {
                await using NpgsqlCommand create = new(
                    $"CREATE DATABASE \"{ProbeDatabaseName}\"",
                    connection
                );
                await create.ExecuteNonQueryAsync();
            }
        }

        NpgsqlConnectionStringBuilder probe = new(server.ConnectionString)
        {
            Database = ProbeDatabaseName,
            ApplicationName = "EdFi.DmsConfigurationService.JobOperationalProbe",
            MaxPoolSize = 50,
        };
        _dataSource = NpgsqlDataSource.Create(probe.ConnectionString);

        await ExecuteAsync(JobProbeSql.DropSchema);
        await ExecuteAsync(JobProbeSql.CreateSchema);
    }

    [OneTimeTearDown]
    public async Task DropProbeSchema()
    {
        if (_dataSource is null)
        {
            return;
        }

        await ExecuteAsync(JobProbeSql.DropSchema);
        await _dataSource.DisposeAsync();
        _dataSource = null;
    }

    protected async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 300 };
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await command.ExecuteNonQueryAsync();
    }

    protected async Task<long> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 300 };
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Seeds <paramref name="count"/> jobs in one statement. Creation times are one millisecond apart and end
    /// <paramref name="createdAgeSeconds"/> before now so that FIFO order is the insertion order. Active rows get
    /// <c>NextAttemptAt = CreatedAt</c>, as every enqueue path sets it (A1).
    /// </summary>
    protected Task SeedJobsAsync(
        string status,
        int count,
        int attemptCount,
        int createdAgeSeconds = 0,
        int finishedAgeSeconds = 0,
        int leaseRemainingSeconds = LeaseSeconds,
        string leaseOwner = "probe-seed"
    ) =>
        ExecuteAsync(
            JobProbeSql.SeedJobs,
            ("Status", status),
            ("Count", count),
            ("AttemptCount", attemptCount),
            ("CreatedAgeSeconds", createdAgeSeconds),
            ("FinishedAgeSeconds", finishedAgeSeconds),
            ("LeaseRemainingSeconds", leaseRemainingSeconds),
            ("LeaseOwner", leaseOwner)
        );

    protected Task AnalyzeAsync() =>
        ExecuteAsync("ANALYZE \"dmscs_probe\".\"Job\"; ANALYZE \"dmscs_probe\".\"JobSchedule\";");

    protected static NpgsqlCommand Command(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        int timeoutSeconds = ClaimCommandTimeoutSeconds
    ) => new(sql, connection, transaction) { CommandTimeout = timeoutSeconds };

    /// <summary>
    /// D-3: one claim statement in its own (implicit) transaction.
    /// </summary>
    protected static async Task<ClaimedProbeJob?> ClaimAsync(NpgsqlConnection connection, string owner)
    {
        await using NpgsqlCommand claim = Command(connection, null, JobProbeSql.Claim);
        claim.Parameters.AddWithValue("Owner", owner);
        claim.Parameters.AddWithValue("LeaseSeconds", LeaseSeconds);
        claim.Parameters.AddWithValue("MaxAttempts", MaxAttempts);
        await using NpgsqlDataReader reader = await claim.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        return new ClaimedProbeJob(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2));
    }

    /// <summary>
    /// D-4 lock-then-validate: bounded row lock first, then the guarded write as a separate statement whose
    /// <c>clock_timestamp()</c> is evaluated after the lock is held.
    /// </summary>
    protected static async Task<ProbeWriteOutcome> OwnershipWriteAsync(
        NpgsqlConnection connection,
        string guardedUpdateSql,
        long id,
        string owner,
        long token
    )
    {
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        try
        {
            await using (
                NpgsqlCommand lockWait = Command(
                    connection,
                    transaction,
                    JobProbeSql.SetWriteLockWait,
                    OwnershipWriteCommandTimeoutSeconds
                )
            )
            {
                await lockWait.ExecuteNonQueryAsync();
            }

            await using (
                NpgsqlCommand lockRow = Command(
                    connection,
                    transaction,
                    JobProbeSql.LockJobRow,
                    OwnershipWriteCommandTimeoutSeconds
                )
            )
            {
                lockRow.Parameters.AddWithValue("Id", id);
                await lockRow.ExecuteScalarAsync();
            }

            object? written;
            await using (
                NpgsqlCommand guarded = Command(
                    connection,
                    transaction,
                    guardedUpdateSql,
                    OwnershipWriteCommandTimeoutSeconds
                )
            )
            {
                guarded.Parameters.AddWithValue("Id", id);
                guarded.Parameters.AddWithValue("Owner", owner);
                guarded.Parameters.AddWithValue("Token", token);
                guarded.Parameters.AddWithValue("LeaseSeconds", LeaseSeconds);
                written = await guarded.ExecuteScalarAsync();
            }

            await transaction.CommitAsync();
            return written is null ? ProbeWriteOutcome.OwnershipLost : ProbeWriteOutcome.Success;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            await transaction.RollbackAsync();
            return ProbeWriteOutcome.LockTimeout;
        }
    }

    /// <summary>
    /// D-6 as adopted (A4): batches of at most <see cref="ExhaustBatchSize"/> rows, each committed in its own
    /// transaction, with a cancellation check before every batch. The sweep ends at the first batch that comes back
    /// short. <paramref name="afterBatchCommitted"/> runs after each commit.
    /// </summary>
    protected static async Task<IReadOnlyList<ExhaustBatch>> ExhaustSweepAsync(
        NpgsqlConnection connection,
        int maxAttempts = MaxAttempts,
        CancellationToken cancellationToken = default,
        Action<ExhaustBatch>? afterBatchCommitted = null
    )
    {
        List<ExhaustBatch> batches = [];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            long start = Stopwatch.GetTimestamp();
            int rows;
            await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync())
            {
                await using NpgsqlCommand exhaust = Command(connection, transaction, JobProbeSql.Exhaust);
                exhaust.Parameters.AddWithValue("MaxAttempts", maxAttempts);
                exhaust.Parameters.AddWithValue("Message", ExhaustedMessage);
                exhaust.Parameters.AddWithValue("Owner", "probe-exhaust");
                exhaust.Parameters.AddWithValue("BatchSize", ExhaustBatchSize);
                rows = await exhaust.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            ExhaustBatch batch = new(rows, ElapsedMilliseconds(start));
            batches.Add(batch);
            afterBatchCommitted?.Invoke(batch);
            if (rows < ExhaustBatchSize)
            {
                return batches;
            }
        }
    }

    protected static double ElapsedMilliseconds(long start) =>
        Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    protected static void Report(string probe, string metric, object value)
    {
        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        TestContext.Progress.WriteLine($"PROBE postgresql {probe} {metric} {text}");

        if (
            Environment.GetEnvironmentVariable("CONFIGURATION_SERVICE_JOB_PROBE_RESULTS") is
            { Length: > 0 } path
        )
        {
            lock (_resultsFileLock)
            {
                File.AppendAllText(path, $"postgresql\t{probe}\t{metric}\t{text}{Environment.NewLine}");
            }
        }
    }

    protected static void Report(string probe, string metric, LatencySummary summary) =>
        Report(probe, metric, summary.ToString());
}

public enum ProbeWriteOutcome
{
    Success,
    OwnershipLost,
    LockTimeout,
}

/// <summary>One committed <c>Exhaust</c> batch: rows changed and the batch transaction's duration.</summary>
public sealed record ExhaustBatch(int Rows, double Milliseconds);

public sealed record ClaimedProbeJob(long Id, long FencingToken, int AttemptCount);

public sealed record LatencySummary(int Count, double P50, double P95, double P99, double Max)
{
    /// <summary>
    /// Nearest-rank percentiles.
    /// </summary>
    public static LatencySummary From(IEnumerable<double> samples)
    {
        double[] sorted = [.. samples.Order()];
        if (sorted.Length == 0)
        {
            return new LatencySummary(0, 0, 0, 0, 0);
        }

        double Rank(double percentile) =>
            sorted[Math.Max(0, (int)Math.Ceiling(percentile / 100 * sorted.Length) - 1)];

        return new LatencySummary(sorted.Length, Rank(50), Rank(95), Rank(99), sorted[^1]);
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"n={Count} p50={P50:F2}ms p95={P95:F2}ms p99={P99:F2}ms max={Max:F2}ms"
        );
}

/// <summary>
/// The spec's statements as amended at the step 0.2 review. Table and index shapes follow spec §3 with the schema
/// renamed to <c>dmscs_probe</c>.
/// </summary>
internal static class JobProbeSql
{
    public const string DropSchema = """DROP SCHEMA IF EXISTS "dmscs_probe" CASCADE;""";

    public const string CreateSchema = """
        CREATE SCHEMA "dmscs_probe";

        CREATE TABLE "dmscs_probe"."Tenant" (
            "Id" BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "TenantName" VARCHAR(256) NOT NULL
        );

        INSERT INTO "dmscs_probe"."Tenant" ("TenantName") VALUES ('probe-a'), ('probe-b'), ('probe-c');

        CREATE TABLE "dmscs_probe"."JobSchedule" (
            "Id" BIGINT GENERATED ALWAYS AS IDENTITY,
            "TenantId" BIGINT NULL,
            "ScheduleType" VARCHAR(100) NOT NULL,
            "JobType" VARCHAR(100) NOT NULL,
            "PayloadVersion" SMALLINT NOT NULL,
            "Payload" VARCHAR(4000) NOT NULL,
            "IntervalMinutes" INT NOT NULL,
            "Enabled" BOOLEAN NOT NULL,
            "NextRunAt" TIMESTAMP NOT NULL,
            "LastEnqueuedOccurrence" TIMESTAMP NULL,
            "LeaseOwner" VARCHAR(200) NULL,
            "LeaseExpiresAt" TIMESTAMP NULL,
            "FencingToken" BIGINT NOT NULL DEFAULT 0,
            "CreatedAt" TIMESTAMP NOT NULL DEFAULT (now() AT TIME ZONE 'UTC'),
            "CreatedBy" VARCHAR(256),
            "LastModifiedAt" TIMESTAMP,
            "ModifiedBy" VARCHAR(256),
            CONSTRAINT "PK_JobSchedule" PRIMARY KEY ("Id"),
            CONSTRAINT "FK_JobSchedule_Tenant" FOREIGN KEY ("TenantId") REFERENCES "dmscs_probe"."Tenant" ("Id") ON DELETE RESTRICT,
            CONSTRAINT "CK_JobSchedule_Payload_Object" CHECK (jsonb_typeof(("Payload")::jsonb) = 'object'),
            CONSTRAINT "CK_JobSchedule_IntervalMinutes" CHECK ("IntervalMinutes" BETWEEN 1 AND 527040)
        );

        CREATE UNIQUE INDEX "UX_JobSchedule_Tenant_Type" ON "dmscs_probe"."JobSchedule" ("TenantId", "ScheduleType") WHERE "TenantId" IS NOT NULL;
        CREATE UNIQUE INDEX "UX_JobSchedule_SingleTenant_Type" ON "dmscs_probe"."JobSchedule" ("ScheduleType") WHERE "TenantId" IS NULL;
        CREATE INDEX "IX_JobSchedule_Due" ON "dmscs_probe"."JobSchedule" ("Enabled", "NextRunAt");
        CREATE INDEX "IX_JobSchedule_TenantId" ON "dmscs_probe"."JobSchedule" ("TenantId");

        CREATE TABLE "dmscs_probe"."Job" (
            "Id" BIGINT GENERATED ALWAYS AS IDENTITY,
            "JobId" VARCHAR(150) NOT NULL,
            "TenantId" BIGINT NULL,
            "JobType" VARCHAR(100) NOT NULL,
            "PayloadVersion" SMALLINT NOT NULL,
            "Payload" VARCHAR(4000) NOT NULL,
            "SourceScheduleId" BIGINT NULL,
            "ScheduledOccurrence" TIMESTAMP NULL,
            "Status" VARCHAR(20) NOT NULL,
            "CreatedAt" TIMESTAMP NOT NULL DEFAULT (now() AT TIME ZONE 'UTC'),
            "FinishedAt" TIMESTAMP NULL,
            "NextAttemptAt" TIMESTAMP NULL,
            "LeaseExpiresAt" TIMESTAMP NULL,
            "ErrorMessage" VARCHAR(1000) NULL,
            "AttemptCount" INT NOT NULL DEFAULT 0,
            "LeaseOwner" VARCHAR(200) NULL,
            "FencingToken" BIGINT NOT NULL DEFAULT 0,
            "CreatedBy" VARCHAR(256),
            "LastModifiedAt" TIMESTAMP,
            "ModifiedBy" VARCHAR(256),
            CONSTRAINT "PK_Job" PRIMARY KEY ("Id"),
            CONSTRAINT "FK_Job_Tenant" FOREIGN KEY ("TenantId") REFERENCES "dmscs_probe"."Tenant" ("Id") ON DELETE RESTRICT,
            CONSTRAINT "FK_Job_JobSchedule" FOREIGN KEY ("SourceScheduleId") REFERENCES "dmscs_probe"."JobSchedule" ("Id") ON DELETE RESTRICT,
            CONSTRAINT "CK_Job_Payload_Object" CHECK (jsonb_typeof(("Payload")::jsonb) = 'object'),
            CONSTRAINT "CK_Job_Occurrence_Pairing" CHECK (("SourceScheduleId" IS NULL) = ("ScheduledOccurrence" IS NULL)),
            CONSTRAINT "CK_Job_Status" CHECK ("Status" IN ('Pending', 'InProgress', 'Completed', 'Error')),
            CONSTRAINT "CK_Job_AttemptCount" CHECK ("AttemptCount" >= 0),
            CONSTRAINT "CK_Job_NextAttemptAt_Active" CHECK ("Status" IN ('Completed', 'Error') OR "NextAttemptAt" IS NOT NULL)
        );

        CREATE UNIQUE INDEX "UX_Job_JobId" ON "dmscs_probe"."Job" ("JobId");
        CREATE UNIQUE INDEX "UX_Job_SourceScheduleId_ScheduledOccurrence" ON "dmscs_probe"."Job" ("SourceScheduleId", "ScheduledOccurrence")
            WHERE "SourceScheduleId" IS NOT NULL AND "ScheduledOccurrence" IS NOT NULL;
        CREATE INDEX "IX_Job_Claim" ON "dmscs_probe"."Job" ("NextAttemptAt", "Id") WHERE "Status" IN ('Pending', 'InProgress');
        CREATE INDEX "IX_Job_Retention" ON "dmscs_probe"."Job" ("Status", "FinishedAt") WHERE "Status" IN ('Completed', 'Error');
        CREATE INDEX "IX_Job_TenantId" ON "dmscs_probe"."Job" ("TenantId");
        """;

    public const string SeedJobs = """
        INSERT INTO "dmscs_probe"."Job" (
            "JobId", "TenantId", "JobType", "PayloadVersion", "Payload", "Status", "CreatedAt", "NextAttemptAt",
            "FinishedAt", "LeaseExpiresAt", "ErrorMessage", "AttemptCount", "LeaseOwner", "FencingToken", "CreatedBy")
        SELECT
            replace(gen_random_uuid()::text, '-', ''),
            CASE WHEN g % 4 = 0 THEN NULL ELSE 1 + g % 3 END,
            'DataStore.RefreshEducationOrganizations',
            1,
            '{"dataStoreId":' || g || '}',
            @Status,
            (now() AT TIME ZONE 'UTC') - (@Count - g) * interval '1 millisecond' - @CreatedAgeSeconds * interval '1 second',
            CASE WHEN @Status IN ('Pending', 'InProgress')
                THEN (now() AT TIME ZONE 'UTC') - (@Count - g) * interval '1 millisecond' - @CreatedAgeSeconds * interval '1 second'
            END,
            CASE WHEN @Status IN ('Completed', 'Error') THEN (now() AT TIME ZONE 'UTC') - @FinishedAgeSeconds * interval '1 second' END,
            CASE WHEN @Status = 'InProgress' THEN (clock_timestamp() AT TIME ZONE 'UTC') + @LeaseRemainingSeconds * interval '1 second' END,
            CASE WHEN @Status = 'Error' THEN 'The job handler failed.' END,
            @AttemptCount,
            CASE WHEN @Status = 'InProgress' THEN @LeaseOwner END,
            @AttemptCount,
            'probe'
        FROM generate_series(1, @Count) AS g;
        """;

    /// <summary>
    /// D-3 as adopted (A1): an ordered walk of <c>IX_Job_Claim (NextAttemptAt, Id)</c>. The redundant
    /// <c>Status IN</c> conjunct is required on SQL Server to match the filtered index and kept here for parity.
    /// </summary>
    public const string Claim = $"""
        WITH candidate AS (
            SELECT "Id"
            FROM "dmscs_probe"."Job"
            WHERE (("Status" = 'Pending' AND "NextAttemptAt" <= (now() AT TIME ZONE 'UTC'))
                OR ("Status" = 'InProgress' AND "LeaseExpiresAt" <= (now() AT TIME ZONE 'UTC')))
              AND "Status" IN ('Pending', 'InProgress')
              AND "AttemptCount" < @MaxAttempts
            ORDER BY "NextAttemptAt", "Id"
            LIMIT 1
            FOR UPDATE SKIP LOCKED
        )
        {ClaimUpdate}
        """;

    private const string ClaimUpdate = """
        UPDATE "dmscs_probe"."Job" AS j
        SET "Status" = 'InProgress',
            "LeaseOwner" = @Owner,
            "LeaseExpiresAt" = (now() AT TIME ZONE 'UTC') + @LeaseSeconds * interval '1 second',
            "FencingToken" = j."FencingToken" + 1,
            "AttemptCount" = j."AttemptCount" + 1,
            "LastModifiedAt" = (now() AT TIME ZONE 'UTC'),
            "ModifiedBy" = @Owner
        FROM candidate
        WHERE j."Id" = candidate."Id"
        RETURNING j."Id", j."FencingToken", j."AttemptCount", j."LeaseExpiresAt", (now() AT TIME ZONE 'UTC') AS "DbNow";
        """;

    /// <summary>D-4 step 1 (the fixed 5 s WriteLockWait).</summary>
    public const string SetWriteLockWait = "SET LOCAL lock_timeout = '5000ms';";

    /// <summary>D-4 step 2.</summary>
    public const string LockJobRow = """SELECT "Id" FROM "dmscs_probe"."Job" WHERE "Id" = @Id FOR UPDATE;""";

    private const string OwnershipPredicate = """
        "Id" = @Id AND "LeaseOwner" = @Owner AND "FencingToken" = @Token AND "Status" = 'InProgress'
          AND "LeaseExpiresAt" > (clock_timestamp() AT TIME ZONE 'UTC')
        """;

    /// <summary>D-4 step 3 for Renew.</summary>
    public const string Renew = $"""
        UPDATE "dmscs_probe"."Job"
        SET "LeaseExpiresAt" = (clock_timestamp() AT TIME ZONE 'UTC') + @LeaseSeconds * interval '1 second',
            "LastModifiedAt" = (clock_timestamp() AT TIME ZONE 'UTC'),
            "ModifiedBy" = @Owner
        WHERE {OwnershipPredicate}
        RETURNING "LeaseExpiresAt";
        """;

    /// <summary>D-4 step 3 for Complete.</summary>
    public const string Complete = $"""
        UPDATE "dmscs_probe"."Job"
        SET "Status" = 'Completed',
            "FinishedAt" = (clock_timestamp() AT TIME ZONE 'UTC'),
            "LeaseOwner" = NULL,
            "LeaseExpiresAt" = NULL,
            "LastModifiedAt" = (clock_timestamp() AT TIME ZONE 'UTC'),
            "ModifiedBy" = @Owner
        WHERE {OwnershipPredicate}
        RETURNING "Id";
        """;

    /// <summary>
    /// D-6 <c>Exhaust</c> as adopted (A4): one batch of at most <c>@BatchSize</c> rows, skipping locked rows.
    /// </summary>
    public const string Exhaust = """
        WITH exhaust_batch AS MATERIALIZED (
            SELECT "Id"
            FROM "dmscs_probe"."Job"
            WHERE "AttemptCount" >= @MaxAttempts
              AND ("Status" = 'Pending'
                OR ("Status" = 'InProgress' AND "LeaseExpiresAt" <= (now() AT TIME ZONE 'UTC')))
              AND "Status" IN ('Pending', 'InProgress')
            LIMIT @BatchSize
            FOR UPDATE SKIP LOCKED
        )
        UPDATE "dmscs_probe"."Job" AS j
        SET "Status" = 'Error',
            "FinishedAt" = (now() AT TIME ZONE 'UTC'),
            "ErrorMessage" = @Message,
            "FencingToken" = j."FencingToken" + 1,
            "LeaseOwner" = NULL,
            "LeaseExpiresAt" = NULL,
            "LastModifiedAt" = (now() AT TIME ZONE 'UTC'),
            "ModifiedBy" = @Owner
        FROM exhaust_batch
        WHERE j."Id" = exhaust_batch."Id";
        """;

    /// <summary>D-17: one bounded batch.</summary>
    public const string RetentionBatch = """
        DELETE FROM "dmscs_probe"."Job"
        WHERE "Id" IN (
            SELECT "Id"
            FROM "dmscs_probe"."Job"
            WHERE "Status" IN ('Completed', 'Error')
              AND "FinishedAt" <= (now() AT TIME ZONE 'UTC') - @RetentionSeconds * interval '1 second'
            LIMIT @BatchSize
            FOR UPDATE SKIP LOCKED
        );
        """;

    /// <summary>
    /// D-9 coalescing expression: estimate <c>j0</c> from the elapsed seconds, then choose the boundary if it is in
    /// the future, else the next one. The same text serves the live advancing UPDATE and the injected-time vectors.
    /// </summary>
    /// <remarks>
    /// Written inline in <c>SET</c> (A2): the original <c>UPDATE … FROM t, LATERAL (SELECT "IntervalMinutes" …)</c>
    /// form is rejected by PostgreSQL because a FROM item cannot reference the UPDATE target
    /// ("invalid reference to FROM-clause entry").
    /// </remarks>
    public static string Advance(string nextRunAt, string intervalMinutes, string now)
    {
        string interval = $"({intervalMinutes} * interval '1 minute')";
        string boundary =
            $"({nextRunAt} + GREATEST(floor(extract(epoch from ({now} - {nextRunAt})) / ({intervalMinutes} * 60)), 0) * {interval})";
        return $"CASE WHEN {boundary} > {now} THEN {boundary} ELSE {boundary} + {interval} END";
    }

    public static readonly string AdvanceWithInjectedNow =
        $"SELECT {Advance("@NextRunAt", "@IntervalMinutes", "@Now")};";

    /// <summary>D-8 step 1.</summary>
    public const string LockDueSchedule = """
        SELECT "Id", "TenantId", "JobType", "PayloadVersion", "Payload", "IntervalMinutes", "NextRunAt", "FencingToken"
        FROM "dmscs_probe"."JobSchedule"
        WHERE "Enabled"
          AND "NextRunAt" <= (clock_timestamp() AT TIME ZONE 'UTC')
          AND ("LeaseExpiresAt" IS NULL OR "LeaseExpiresAt" <= (clock_timestamp() AT TIME ZONE 'UTC'))
        ORDER BY "NextRunAt", "Id"
        LIMIT 1
        FOR UPDATE SKIP LOCKED;
        """;

    /// <summary>D-8 step 2.</summary>
    public const string LeaseSchedule = """
        UPDATE "dmscs_probe"."JobSchedule"
        SET "LeaseOwner" = @Owner,
            "LeaseExpiresAt" = (clock_timestamp() AT TIME ZONE 'UTC') + @LeaseSeconds * interval '1 second',
            "FencingToken" = "FencingToken" + 1
        WHERE "Id" = @Id
        RETURNING "FencingToken";
        """;

    /// <summary>
    /// D-8 step 3. <c>NextAttemptAt</c> takes the same <c>now()</c> value as the <c>CreatedAt</c> default (A1).
    /// </summary>
    public const string InsertOccurrence = """
        INSERT INTO "dmscs_probe"."Job" (
            "JobId", "TenantId", "JobType", "PayloadVersion", "Payload", "SourceScheduleId", "ScheduledOccurrence",
            "Status", "NextAttemptAt", "CreatedBy")
        VALUES (@JobId, @TenantId, @JobType, @PayloadVersion, @Payload, @Id, @Occurrence, 'Pending',
            (now() AT TIME ZONE 'UTC'), 'system')
        ON CONFLICT ("SourceScheduleId", "ScheduledOccurrence")
            WHERE "SourceScheduleId" IS NOT NULL AND "ScheduledOccurrence" IS NOT NULL
        DO NOTHING;
        """;

    /// <summary>D-8 step 4, the coalescing decision point, with one time sample.</summary>
    public static readonly string AdvanceSchedule = $"""
        WITH t AS (SELECT (clock_timestamp() AT TIME ZONE 'UTC') AS now)
        UPDATE "dmscs_probe"."JobSchedule" AS s
        SET "LastEnqueuedOccurrence" = s."NextRunAt",
            "NextRunAt" = {Advance("s.\"NextRunAt\"", "s.\"IntervalMinutes\"", "t.now")},
            "LeaseOwner" = NULL,
            "LeaseExpiresAt" = NULL,
            "LastModifiedAt" = t.now,
            "ModifiedBy" = @Owner
        FROM t
        WHERE s."Id" = @Id
          AND s."LeaseOwner" = @Owner
          AND s."FencingToken" = @Token
          AND s."LeaseExpiresAt" > t.now
          AND s."Enabled"
        RETURNING s."NextRunAt", t.now;
        """;
}

/// <summary>
/// Probe 1: claim latency with 10 000 pending rows and three concurrent claimers, then idle-poll latency against a
/// queue whose remaining rows are all leased.
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_three_claimers_draining_a_backlog_of_10000_pending_jobs : JobOperationalProbeBase
{
    private const int PendingJobs = 10_000;
    private const int Claimers = 3;
    private const int ClaimsPerClaimer = 1_000;
    private const int IdlePollsPerClaimer = 100;

    private readonly ConcurrentBag<double> _claimLatencies = [];
    private readonly ConcurrentBag<double> _idlePollLatencies = [];
    private readonly ConcurrentBag<long> _claimedIds = [];
    private int _emptyClaimsWithBacklog;
    private int _idlePollsReturningRows;
    private long _claimedRowsInDatabase;
    private long _claimedRowsWithFirstAttemptTokens;

    [OneTimeSetUp]
    public async Task Setup()
    {
        await SeedJobsAsync("Pending", PendingJobs, attemptCount: 0, createdAgeSeconds: 60);
        await AnalyzeAsync();
        Report("claim", "plan", await ExplainClaimAsync());

        long started = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, Claimers).Select(ClaimBacklogAsync));
        double wallMilliseconds = ElapsedMilliseconds(started);

        _claimedRowsInDatabase = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "Status" = 'InProgress' AND "LeaseOwner" LIKE 'probe-claimer-%'"""
        );
        _claimedRowsWithFirstAttemptTokens = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "Status" = 'InProgress' AND "FencingToken" = 1 AND "AttemptCount" = 1"""
        );

        await ExecuteAsync(
            """
            UPDATE "dmscs_probe"."Job"
            SET "Status" = 'InProgress', "LeaseOwner" = 'probe-busy', "AttemptCount" = 1, "FencingToken" = 1,
                "LeaseExpiresAt" = (now() AT TIME ZONE 'UTC') + interval '1 hour'
            WHERE "Status" = 'Pending';
            """
        );
        await AnalyzeAsync();
        await Task.WhenAll(Enumerable.Range(0, Claimers).Select(PollIdleQueueAsync));

        Report("claim", "backlog_claims", LatencySummary.From(_claimLatencies));
        Report(
            "claim",
            "backlog_throughput_claims_per_s",
            (_claimedIds.Count / (wallMilliseconds / 1000)).ToString("F0", CultureInfo.InvariantCulture)
        );
        Report("claim", "empty_claims_with_backlog", _emptyClaimsWithBacklog);
        Report("claim", "idle_polls_10000_leased", LatencySummary.From(_idlePollLatencies));
    }

    /// <summary>
    /// The plan's node lines, for the assessment record: the adopted claim must walk <c>IX_Job_Claim</c> in order
    /// under <c>LockRows</c> and <c>Limit</c>, with no sort of the eligible rows.
    /// </summary>
    private async Task<string> ExplainClaimAsync()
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlCommand explain = Command(
            connection,
            null,
            "EXPLAIN (COSTS OFF) " + JobProbeSql.Claim
        );
        explain.Parameters.AddWithValue("Owner", "probe-explain");
        explain.Parameters.AddWithValue("LeaseSeconds", LeaseSeconds);
        explain.Parameters.AddWithValue("MaxAttempts", MaxAttempts);
        List<string> nodes = [];
        await using NpgsqlDataReader reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            string line = reader.GetString(0).Trim().TrimStart('-', '>', ' ');
            if (!line.Contains(':'))
            {
                nodes.Add(line);
            }
        }
        return string.Join(" / ", nodes);
    }

    private async Task ClaimBacklogAsync(int claimer)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        string owner = $"probe-claimer-{claimer}";
        for (int i = 0; i < ClaimsPerClaimer; i++)
        {
            long start = Stopwatch.GetTimestamp();
            ClaimedProbeJob? claimed = await ClaimAsync(connection, owner);
            _claimLatencies.Add(ElapsedMilliseconds(start));
            if (claimed is null)
            {
                Interlocked.Increment(ref _emptyClaimsWithBacklog);
                continue;
            }
            _claimedIds.Add(claimed.Id);
        }
    }

    private async Task PollIdleQueueAsync(int claimer)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        for (int i = 0; i < IdlePollsPerClaimer; i++)
        {
            long start = Stopwatch.GetTimestamp();
            ClaimedProbeJob? claimed = await ClaimAsync(connection, $"probe-idle-{claimer}");
            _idlePollLatencies.Add(ElapsedMilliseconds(start));
            if (claimed is not null)
            {
                Interlocked.Increment(ref _idlePollsReturningRows);
            }
        }
    }

    [Test]
    public void It_claims_the_backlog_with_p99_at_or_below_250_ms() =>
        LatencySummary.From(_claimLatencies).P99.Should().BeLessThanOrEqualTo(250);

    [Test]
    public void It_never_claims_the_same_job_twice()
    {
        _claimedIds.Should().HaveCount(Claimers * ClaimsPerClaimer);
        _claimedIds.Distinct().Should().HaveCount(Claimers * ClaimsPerClaimer);
        _claimedRowsInDatabase.Should().Be(Claimers * ClaimsPerClaimer);
        _claimedRowsWithFirstAttemptTokens.Should().Be(Claimers * ClaimsPerClaimer);
    }

    [Test]
    public void It_never_returns_an_empty_claim_while_eligible_jobs_remain() =>
        _emptyClaimsWithBacklog.Should().Be(0);

    [Test]
    public void It_polls_a_fully_leased_queue_with_p99_at_or_below_250_ms()
    {
        _idlePollsReturningRows.Should().Be(0);
        LatencySummary.From(_idlePollLatencies).P99.Should().BeLessThanOrEqualTo(250);
    }
}

/// <summary>
/// Probe 2: lock-then-validate renewal while another session holds the job row lock. The spec's literal 5 s hold
/// equals the fixed 5 s WriteLockWait, so the probe brackets it: a 4 s hold (the renewal must wait, then succeed),
/// a 6 s hold (the renewal must report a lock timeout), and a 3 s hold over a lease that expires after 2 s (the
/// renewal must be rejected by the fresh-time predicate once it holds the lock).
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_renewals_waiting_on_a_job_row_lock_held_by_another_session : JobOperationalProbeBase
{
    private const string Owner = "probe-renewer";
    private const int ConcurrentRows = 10;
    private const int LiveRounds = 10;
    private const int ExpiringRows = 20;
    private static readonly TimeSpan _shortHold = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan _longHold = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan _expiringHold = TimeSpan.FromSeconds(3);

    private readonly List<RenewalSample> _liveSamples = [];
    private RenewalSample[] _expiredSamples = [];
    private RenewalSample[] _timedOutSamples = [];
    private long _expiredRowsRenewed;

    private sealed record RenewalSample(
        ProbeWriteOutcome Outcome,
        bool LeaseLiveWhenContended,
        double TotalMilliseconds,
        double AfterReleaseMilliseconds
    );

    [OneTimeSetUp]
    public async Task Setup()
    {
        await SeedJobsAsync("InProgress", ConcurrentRows, attemptCount: 1, leaseOwner: Owner);
        long[] liveIds = await IdsAsync(Owner);
        for (int round = 0; round < LiveRounds; round++)
        {
            _liveSamples.AddRange(await ContendAsync(liveIds, _shortHold));
        }

        await ExecuteAsync("""DELETE FROM "dmscs_probe"."Job";""");
        await SeedJobsAsync("InProgress", ExpiringRows, attemptCount: 1, leaseOwner: Owner);
        long[] expiringIds = await IdsAsync(Owner);
        _expiredSamples = await ContendAsync(expiringIds, _expiringHold, leaseSecondsBeforeLock: 2);
        _expiredRowsRenewed = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "LeaseExpiresAt" > (clock_timestamp() AT TIME ZONE 'UTC')"""
        );

        await ExecuteAsync("""DELETE FROM "dmscs_probe"."Job";""");
        await SeedJobsAsync("InProgress", ConcurrentRows, attemptCount: 1, leaseOwner: Owner);
        _timedOutSamples = await ContendAsync(await IdsAsync(Owner), _longHold);

        Report(
            "renewal",
            "after_release_4s_hold",
            LatencySummary.From(_liveSamples.Select(sample => sample.AfterReleaseMilliseconds))
        );
        Report(
            "renewal",
            "total_4s_hold",
            LatencySummary.From(_liveSamples.Select(sample => sample.TotalMilliseconds))
        );
        Report("renewal", "outcomes_4s_hold", Outcomes(_liveSamples));
        Report("renewal", "outcomes_expired_during_3s_hold", Outcomes(_expiredSamples));
        Report("renewal", "outcomes_6s_hold", Outcomes(_timedOutSamples));
        Report(
            "renewal",
            "time_to_lock_timeout_6s_hold",
            LatencySummary.From(_timedOutSamples.Select(sample => sample.TotalMilliseconds))
        );
    }

    private static string Outcomes(IEnumerable<RenewalSample> samples) =>
        string.Join(
            ",",
            samples
                .GroupBy(sample => sample.Outcome)
                .OrderBy(group => group.Key)
                .Select(group => $"{group.Key}={group.Count()}")
        );

    private async Task<long[]> IdsAsync(string owner)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        await using NpgsqlCommand command = new(
            """SELECT "Id" FROM "dmscs_probe"."Job" WHERE "LeaseOwner" = @Owner ORDER BY "Id";""",
            connection
        );
        command.Parameters.AddWithValue("Owner", owner);
        List<long> ids = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }
        return [.. ids];
    }

    /// <summary>
    /// Opens every connection first, optionally resets the leases, then starts one holder/renewer pair per row with
    /// holder starts staggered by 100 ms so that no two releases coincide.
    /// </summary>
    private async Task<RenewalSample[]> ContendAsync(
        IReadOnlyList<long> ids,
        TimeSpan hold,
        int? leaseSecondsBeforeLock = null
    )
    {
        List<(NpgsqlConnection Holder, NpgsqlConnection Renewer)> pairs = [];
        try
        {
            foreach (long _ in ids)
            {
                pairs.Add((await DataSource.OpenConnectionAsync(), await DataSource.OpenConnectionAsync()));
            }

            if (leaseSecondsBeforeLock is { } leaseSeconds)
            {
                await ExecuteAsync(
                    """
                    UPDATE "dmscs_probe"."Job"
                    SET "LeaseExpiresAt" = (clock_timestamp() AT TIME ZONE 'UTC') + @Seconds * interval '1 second'
                    WHERE "LeaseOwner" = @Owner;
                    """,
                    ("Seconds", leaseSeconds),
                    ("Owner", Owner)
                );
            }

            return await Task.WhenAll(
                ids.Select(
                    (id, index) =>
                        ContendOneAsync(
                            id,
                            pairs[index].Holder,
                            pairs[index].Renewer,
                            leaseSecondsBeforeLock is null
                                ? TimeSpan.FromMilliseconds(100 * index)
                                : TimeSpan.Zero,
                            hold
                        )
                )
            );
        }
        finally
        {
            foreach ((NpgsqlConnection holder, NpgsqlConnection renewer) in pairs)
            {
                await holder.DisposeAsync();
                await renewer.DisposeAsync();
            }
        }
    }

    private static async Task<RenewalSample> ContendOneAsync(
        long id,
        NpgsqlConnection holder,
        NpgsqlConnection renewer,
        TimeSpan stagger,
        TimeSpan hold
    )
    {
        await Task.Delay(stagger);
        await using NpgsqlTransaction holderTransaction = await holder.BeginTransactionAsync();

        bool leaseLive;
        await using (
            NpgsqlCommand lockRow = Command(
                holder,
                holderTransaction,
                """
                SELECT "LeaseExpiresAt" > (clock_timestamp() AT TIME ZONE 'UTC')
                FROM "dmscs_probe"."Job" WHERE "Id" = @Id FOR UPDATE;
                """
            )
        )
        {
            lockRow.Parameters.AddWithValue("Id", id);
            leaseLive = (bool)(await lockRow.ExecuteScalarAsync())!;
        }

        long started = Stopwatch.GetTimestamp();
        Task<(ProbeWriteOutcome Outcome, long Finished)> renewal = Task.Run(async () =>
        {
            ProbeWriteOutcome outcome = await OwnershipWriteAsync(
                renewer,
                JobProbeSql.Renew,
                id,
                Owner,
                token: 1
            );
            return (outcome, Stopwatch.GetTimestamp());
        });

        await Task.Delay(hold);
        long released = Stopwatch.GetTimestamp();
        await holderTransaction.CommitAsync();

        (ProbeWriteOutcome outcome, long finished) = await renewal;
        return new RenewalSample(
            outcome,
            leaseLive,
            Stopwatch.GetElapsedTime(started, finished).TotalMilliseconds,
            Stopwatch.GetElapsedTime(released, finished).TotalMilliseconds
        );
    }

    [Test]
    public void It_contends_only_while_the_lease_is_live() =>
        _liveSamples
            .Concat(_expiredSamples)
            .Concat(_timedOutSamples)
            .Should()
            .OnlyContain(sample => sample.LeaseLiveWhenContended);

    [Test]
    public void It_waits_for_the_holder_before_renewing() =>
        _liveSamples
            .Should()
            .OnlyContain(sample => sample.TotalMilliseconds >= _shortHold.TotalMilliseconds - 50);

    [Test]
    public void It_renews_every_live_lease_after_the_lock_is_released()
    {
        _liveSamples.Should().HaveCount(ConcurrentRows * LiveRounds);
        _liveSamples.Should().OnlyContain(sample => sample.Outcome == ProbeWriteOutcome.Success);
    }

    [Test]
    public void It_renews_within_100_ms_of_the_lock_release_at_p99() =>
        LatencySummary
            .From(_liveSamples.Select(sample => sample.AfterReleaseMilliseconds))
            .P99.Should()
            .BeLessThanOrEqualTo(100);

    [Test]
    public void It_rejects_every_renewal_whose_lease_expired_during_the_wait()
    {
        _expiredSamples.Should().HaveCount(ExpiringRows);
        _expiredSamples.Should().OnlyContain(sample => sample.Outcome == ProbeWriteOutcome.OwnershipLost);
        _expiredRowsRenewed.Should().Be(0);
    }

    [Test]
    public void It_reports_a_lock_timeout_when_the_holder_outlasts_the_write_lock_wait() =>
        _timedOutSamples.Should().OnlyContain(sample => sample.Outcome == ProbeWriteOutcome.LockTimeout);
}

/// <summary>
/// Probe 3: bounded <c>Exhaust</c> sweeps (A4) over 100 000 rows (80 000 finished, 10 000 pending under the limit,
/// 9 900 leased under the limit, 50 pending and 50 expired-leased at the limit): the first sweep, 50 steady-state
/// sweeps that find nothing, then the sweep after <c>MaxAttempts</c> is lowered to 1, which must exhaust the 10 000
/// pending rows in committed batches of at most 1 000, stop at a cancellation between batches, resume, and leave
/// every live lease alone.
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_bounded_exhaust_sweeps_over_100000_jobs : JobOperationalProbeBase
{
    private const int SteadyStateSweeps = 50;
    private const int LoweredLimitRows = 10_000;
    private const int LiveLeases = 9_900;

    private double _firstSweepMilliseconds;
    private IReadOnlyList<ExhaustBatch> _firstSweep = [];
    private readonly List<double> _steadyStateSweeps = [];
    private readonly List<IReadOnlyList<ExhaustBatch>> _steadyStateBatches = [];
    private long _exhaustedRows;
    private long _untouchedActiveRows;
    private readonly List<ExhaustBatch> _cancelledSweep = [];
    private bool _cancellationObserved;
    private long _exhaustedWhenCancelled;
    private IReadOnlyList<ExhaustBatch> _resumedSweep = [];
    private long _loweredLimitRowsLeft;
    private long _loweredLimitRowsExhausted;
    private long _liveLeasesPreserved;

    [OneTimeSetUp]
    public async Task Setup()
    {
        await SeedJobsAsync(
            "Completed",
            40_000,
            attemptCount: 1,
            createdAgeSeconds: 86_400,
            finishedAgeSeconds: 86_000
        );
        await SeedJobsAsync(
            "Error",
            40_000,
            attemptCount: 5,
            createdAgeSeconds: 86_400,
            finishedAgeSeconds: 86_000
        );
        await SeedJobsAsync("Pending", LoweredLimitRows, attemptCount: 2, createdAgeSeconds: 600);
        await SeedJobsAsync("InProgress", LiveLeases, attemptCount: 2, createdAgeSeconds: 600);
        await SeedJobsAsync("Pending", 50, attemptCount: MaxAttempts, createdAgeSeconds: 600);
        await SeedJobsAsync(
            "InProgress",
            50,
            attemptCount: MaxAttempts,
            createdAgeSeconds: 600,
            leaseRemainingSeconds: -60
        );
        await AnalyzeAsync();

        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();

        long start = Stopwatch.GetTimestamp();
        _firstSweep = await ExhaustSweepAsync(connection);
        _firstSweepMilliseconds = ElapsedMilliseconds(start);

        for (int i = 0; i < SteadyStateSweeps; i++)
        {
            start = Stopwatch.GetTimestamp();
            _steadyStateBatches.Add(await ExhaustSweepAsync(connection));
            _steadyStateSweeps.Add(ElapsedMilliseconds(start));
        }

        _exhaustedRows = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Status" = 'Error' AND "ErrorMessage" = @Message AND "LeaseOwner" IS NULL
              AND "LeaseExpiresAt" IS NULL AND "FencingToken" = @Token
            """,
            ("Message", ExhaustedMessage),
            ("Token", (long)MaxAttempts + 1)
        );
        _untouchedActiveRows = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "Status" IN ('Pending', 'InProgress') AND "AttemptCount" = 2"""
        );

        using (CancellationTokenSource cancellation = new())
        {
            try
            {
                await ExhaustSweepAsync(
                    connection,
                    maxAttempts: 1,
                    cancellation.Token,
                    batch =>
                    {
                        _cancelledSweep.Add(batch);
                        cancellation.Cancel();
                    }
                );
            }
            catch (OperationCanceledException)
            {
                _cancellationObserved = true;
            }
        }
        _exhaustedWhenCancelled = await CountLoweredLimitRowsExhaustedAsync();

        _resumedSweep = await ExhaustSweepAsync(connection, maxAttempts: 1);

        _loweredLimitRowsLeft = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "Status" = 'Pending' AND "AttemptCount" >= 1"""
        );
        _loweredLimitRowsExhausted = await CountLoweredLimitRowsExhaustedAsync();
        _liveLeasesPreserved = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Status" = 'InProgress' AND "AttemptCount" = 2 AND "FencingToken" = 2
              AND "LeaseOwner" = 'probe-seed' AND "LeaseExpiresAt" > (now() AT TIME ZONE 'UTC')
            """
        );

        IEnumerable<ExhaustBatch> loweredLimitBatches = _cancelledSweep.Concat(_resumedSweep);
        Report(
            "exhaust",
            "first_sweep_ms",
            _firstSweepMilliseconds.ToString("F2", CultureInfo.InvariantCulture)
        );
        Report("exhaust", "first_sweep_batches", string.Join(",", _firstSweep.Select(batch => batch.Rows)));
        Report("exhaust", "steady_state_sweeps", LatencySummary.From(_steadyStateSweeps));
        Report(
            "exhaust",
            "lowered_limit_batches",
            string.Join(",", loweredLimitBatches.Select(batch => batch.Rows))
        );
        Report(
            "exhaust",
            "lowered_limit_batch_transactions",
            LatencySummary.From(loweredLimitBatches.Select(batch => batch.Milliseconds))
        );
        Report("exhaust", "exhausted_when_cancelled_after_first_batch", _exhaustedWhenCancelled);
        Report("exhaust", "live_leases_preserved", _liveLeasesPreserved);
    }

    private Task<long> CountLoweredLimitRowsExhaustedAsync() =>
        ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Status" = 'Error' AND "ErrorMessage" = @Message AND "AttemptCount" = 2 AND "FencingToken" = 3
            """,
            ("Message", ExhaustedMessage)
        );

    [Test]
    public void It_exhausts_exactly_the_rows_at_the_limit()
    {
        _firstSweep.Select(batch => batch.Rows).Should().Equal(100);
        _exhaustedRows.Should().Be(100);
        _steadyStateBatches.Should().OnlyContain(sweep => sweep.Count == 1 && sweep[0].Rows == 0);
    }

    [Test]
    public void It_leaves_rows_under_the_limit_untouched() =>
        _untouchedActiveRows.Should().Be(LoweredLimitRows + LiveLeases);

    [Test]
    public void It_runs_the_first_sweep_at_or_below_500_ms() =>
        _firstSweepMilliseconds.Should().BeLessThanOrEqualTo(500);

    [Test]
    public void It_runs_steady_state_sweeps_with_p99_at_or_below_500_ms() =>
        LatencySummary.From(_steadyStateSweeps).P99.Should().BeLessThanOrEqualTo(500);

    [Test]
    public void It_commits_the_first_batch_and_stops_at_the_cancellation_check()
    {
        _cancellationObserved.Should().BeTrue();
        _cancelledSweep.Select(batch => batch.Rows).Should().Equal(ExhaustBatchSize);
        _exhaustedWhenCancelled.Should().Be(ExhaustBatchSize);
    }

    [Test]
    public void It_exhausts_a_lowered_limit_in_batches_of_at_most_1000()
    {
        int[] expected = [.. Enumerable.Repeat(ExhaustBatchSize, 10), 0];
        _cancelledSweep.Concat(_resumedSweep).Select(batch => batch.Rows).Should().Equal(expected);
        _loweredLimitRowsExhausted.Should().Be(LoweredLimitRows);
        _loweredLimitRowsLeft.Should().Be(0);
    }

    [Test]
    public void It_commits_each_lowered_limit_batch_at_or_below_500_ms() =>
        _cancelledSweep.Concat(_resumedSweep).Should().OnlyContain(batch => batch.Milliseconds <= 500);

    [Test]
    public void It_preserves_every_live_lease() => _liveLeasesPreserved.Should().Be(LiveLeases);
}

/// <summary>
/// Probe 4: retention batches of 500 over 100 000 finished rows (60 000 past the seven-day window, 40 000 inside
/// it) plus 2 000 old active rows that the predicate must never delete.
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_retention_batches_over_100000_finished_jobs : JobOperationalProbeBase
{
    private const int BatchSize = 500;
    private const int Batches = 20;
    private const int RetentionSeconds = 7 * 86_400;

    private readonly List<double> _batchLatencies = [];
    private readonly List<int> _batchRows = [];
    private long _remainingExpired;
    private long _remainingRecent;
    private long _remainingActive;

    [OneTimeSetUp]
    public async Task Setup()
    {
        const int thirtyDays = 30 * 86_400;
        await SeedJobsAsync(
            "Completed",
            30_000,
            1,
            createdAgeSeconds: thirtyDays,
            finishedAgeSeconds: 8 * 86_400
        );
        await SeedJobsAsync(
            "Error",
            30_000,
            5,
            createdAgeSeconds: thirtyDays,
            finishedAgeSeconds: 8 * 86_400
        );
        await SeedJobsAsync(
            "Completed",
            20_000,
            1,
            createdAgeSeconds: 2 * 86_400,
            finishedAgeSeconds: 86_400
        );
        await SeedJobsAsync("Error", 20_000, 5, createdAgeSeconds: 2 * 86_400, finishedAgeSeconds: 86_400);
        await SeedJobsAsync("Pending", 1_000, 1, createdAgeSeconds: thirtyDays);
        await SeedJobsAsync("InProgress", 1_000, 1, createdAgeSeconds: thirtyDays);
        await AnalyzeAsync();

        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        for (int i = 0; i < Batches; i++)
        {
            await using NpgsqlCommand batch = Command(
                connection,
                null,
                JobProbeSql.RetentionBatch,
                RetentionCommandTimeoutSeconds
            );
            batch.Parameters.AddWithValue("RetentionSeconds", RetentionSeconds);
            batch.Parameters.AddWithValue("BatchSize", BatchSize);
            long start = Stopwatch.GetTimestamp();
            _batchRows.Add(await batch.ExecuteNonQueryAsync());
            _batchLatencies.Add(ElapsedMilliseconds(start));
        }

        _remainingExpired = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Status" IN ('Completed', 'Error') AND "FinishedAt" <= (now() AT TIME ZONE 'UTC') - interval '7 days'
            """
        );
        _remainingRecent = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Status" IN ('Completed', 'Error') AND "FinishedAt" > (now() AT TIME ZONE 'UTC') - interval '7 days'
            """
        );
        _remainingActive = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "Status" IN ('Pending', 'InProgress')"""
        );

        Report("retention", "batch_500", LatencySummary.From(_batchLatencies));
    }

    [Test]
    public void It_deletes_exactly_one_batch_per_statement() =>
        _batchRows.Should().OnlyContain(rows => rows == BatchSize);

    [Test]
    public void It_deletes_only_finished_rows_past_the_window()
    {
        _remainingExpired.Should().Be(60_000 - (BatchSize * Batches));
        _remainingRecent.Should().Be(40_000);
        _remainingActive.Should().Be(2_000);
    }

    [Test]
    public void It_deletes_each_batch_at_or_below_1_s() =>
        _batchLatencies.Should().OnlyContain(milliseconds => milliseconds <= 1_000);
}

/// <summary>
/// Probe 5: three sessions each loop claim → renew → complete over a shared queue, running a bounded
/// <c>Exhaust</c> sweep every tenth iteration as a worker poll would, until at least 1 000 claim/renew/complete
/// operations have run.
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_three_sessions_running_1000_mixed_claim_renew_complete_operations : JobOperationalProbeBase
{
    private const int Sessions = 3;
    private const int SeededJobs = 500;
    private const int TargetOperations = 1_000;

    private long _operations;
    private int _deadlocks;
    private int _lockTimeouts;
    private int _ownershipLost;
    private int _exhaustedRows;
    private int _emptyClaims;
    private readonly ConcurrentBag<string> _unexpectedErrors = [];
    private readonly ConcurrentBag<long> _claimedIds = [];
    private readonly ConcurrentBag<long> _completedIds = [];
    private readonly ConcurrentDictionary<string, ConcurrentBag<double>> _latencies = new();
    private long _completedRowsInDatabase;
    private long _rowsClaimedMoreThanOnce;

    [OneTimeSetUp]
    public async Task Setup()
    {
        await SeedJobsAsync("Pending", SeededJobs, attemptCount: 0, createdAgeSeconds: 60);
        await AnalyzeAsync();

        await Task.WhenAll(Enumerable.Range(0, Sessions).Select(RunSessionAsync));

        _completedRowsInDatabase = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Status" = 'Completed' AND "AttemptCount" = 1 AND "FencingToken" = 1 AND "LeaseOwner" IS NULL
            """
        );
        _rowsClaimedMoreThanOnce = await ScalarAsync(
            """SELECT count(*) FROM "dmscs_probe"."Job" WHERE "AttemptCount" > 1 OR "FencingToken" > 1"""
        );

        foreach ((string operation, ConcurrentBag<double> samples) in _latencies.OrderBy(pair => pair.Key))
        {
            Report("mixed", operation, LatencySummary.From(samples));
        }
        Report("mixed", "operations", _operations);
        Report("mixed", "deadlocks", _deadlocks);
        Report("mixed", "lock_timeouts", _lockTimeouts);
        Report("mixed", "ownership_lost", _ownershipLost);
        Report("mixed", "empty_claims_while_jobs_remain", _emptyClaims);
        Report("mixed", "unexpected_errors", _unexpectedErrors.Count);
    }

    private async Task RunSessionAsync(int session)
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        string owner = $"probe-session-{session}";
        int iteration = 0;

        while (Interlocked.Read(ref _operations) < TargetOperations)
        {
            try
            {
                if (++iteration % 10 == 0)
                {
                    int exhausted = await TimeAsync(
                        "exhaust",
                        async () => (await ExhaustSweepAsync(connection)).Sum(batch => batch.Rows)
                    );
                    Interlocked.Add(ref _exhaustedRows, exhausted);
                }

                ClaimedProbeJob? claim = await TimeAsync("claim", () => ClaimAsync(connection, owner));
                Interlocked.Increment(ref _operations);
                if (claim is not { } claimed)
                {
                    Interlocked.Increment(ref _emptyClaims);
                    continue;
                }
                _claimedIds.Add(claimed.Id);

                foreach (
                    (string operation, string sql) in new[]
                    {
                        ("renew", JobProbeSql.Renew),
                        ("complete", JobProbeSql.Complete),
                    }
                )
                {
                    ProbeWriteOutcome outcome = await TimeAsync(
                        operation,
                        () => OwnershipWriteAsync(connection, sql, claimed.Id, owner, claimed.FencingToken)
                    );
                    Interlocked.Increment(ref _operations);
                    if (outcome == ProbeWriteOutcome.OwnershipLost)
                    {
                        Interlocked.Increment(ref _ownershipLost);
                    }
                    else if (outcome == ProbeWriteOutcome.LockTimeout)
                    {
                        Interlocked.Increment(ref _lockTimeouts);
                    }
                    else if (operation == "complete")
                    {
                        _completedIds.Add(claimed.Id);
                    }
                }
            }
            catch (PostgresException exception)
                when (exception.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                Interlocked.Increment(ref _deadlocks);
            }
            catch (PostgresException exception)
            {
                _unexpectedErrors.Add(exception.SqlState);
            }
        }
    }

    private async Task<T> TimeAsync<T>(string operation, Func<Task<T>> action)
    {
        long start = Stopwatch.GetTimestamp();
        T result = await action();
        _latencies.GetOrAdd(operation, _ => []).Add(ElapsedMilliseconds(start));
        return result;
    }

    [Test]
    public void It_runs_at_least_1000_operations() =>
        _operations.Should().BeGreaterThanOrEqualTo(TargetOperations);

    [Test]
    public void It_records_zero_deadlocks() => _deadlocks.Should().Be(0);

    [Test]
    public void It_never_returns_an_empty_claim_while_jobs_remain() => _emptyClaims.Should().Be(0);

    [Test]
    public void It_records_zero_lost_updates()
    {
        _ownershipLost.Should().Be(0);
        _lockTimeouts.Should().Be(0);
        _unexpectedErrors.Should().BeEmpty();
        _exhaustedRows.Should().Be(0);
        _rowsClaimedMoreThanOnce.Should().Be(0);
    }

    [Test]
    public void It_completes_every_claimed_job_exactly_once()
    {
        _claimedIds.Distinct().Should().HaveCount(_claimedIds.Count);
        _completedIds.Should().BeEquivalentTo(_claimedIds);
        _completedRowsInDatabase.Should().Be(_claimedIds.Count);
    }
}

/// <summary>
/// Probe 6: the D-9 coalescing expression. Part one evaluates the exact expression text with an injected time over
/// fixed vectors (the review's worked example, boundaries 100 ms before, at, and after, sub-millisecond boundaries,
/// multi-interval downtime, the maximum interval, and a not-yet-due row). Part two runs the whole D-8
/// materialization transaction against due schedules and compares every advance with the reference computed from
/// the database time the statement returned.
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_schedule_coalescing_vectors_and_live_materializations : JobOperationalProbeBase
{
    private const string Owner = "probe-scheduler";
    private static readonly DateTime _day = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    public sealed record CoalescingVector(
        string Name,
        int IntervalMinutes,
        DateTime NextRunAt,
        DateTime Now,
        DateTime Expected
    );

    private static DateTime At(string timeOfDay) =>
        _day + TimeSpan.ParseExact(timeOfDay, @"hh\:mm\:ss\.FFFFFFF", CultureInfo.InvariantCulture);

    private static readonly CoalescingVector[] _vectors =
    [
        new("worked_example", 1, At("12:00:00.900"), At("12:01:00.100"), At("12:01:00.900")),
        new("before_boundary_100ms", 1, At("12:00:00.000"), At("12:00:59.900"), At("12:01:00.000")),
        new("at_boundary", 1, At("12:00:00.000"), At("12:01:00.000"), At("12:02:00.000")),
        new("after_boundary_100ms", 1, At("12:00:00.000"), At("12:01:00.100"), At("12:02:00.000")),
        new(
            "fractional_before_boundary_100ms",
            1,
            At("12:00:00.900"),
            At("12:01:00.800"),
            At("12:01:00.900")
        ),
        new("fractional_at_boundary", 1, At("12:00:00.900"), At("12:01:00.900"), At("12:02:00.900")),
        new("fractional_after_boundary_100ms", 1, At("12:00:00.900"), At("12:01:01.000"), At("12:02:00.900")),
        new("second_count_below_elapsed", 1, At("12:00:00.900"), At("12:00:59.950"), At("12:01:00.900")),
        new("second_count_above_elapsed", 1, At("12:00:00.100"), At("12:01:00.050"), At("12:01:00.100")),
        new(
            "microsecond_before_boundary",
            1,
            At("12:00:00.999999"),
            At("12:01:00.999998"),
            At("12:01:00.999999")
        ),
        new(
            "microsecond_at_boundary",
            1,
            At("12:00:00.999999"),
            At("12:01:00.999999"),
            At("12:02:00.999999")
        ),
        new("due_exactly_now", 5, At("12:00:00.250"), At("12:00:00.250"), At("12:05:00.250")),
        new(
            "downtime_663_intervals",
            5,
            At("00:00:00.250"),
            new DateTime(2026, 1, 3, 7, 15, 42, 125, DateTimeKind.Unspecified),
            new DateTime(2026, 1, 3, 7, 20, 0, 250, DateTimeKind.Unspecified)
        ),
        new(
            "daily_three_and_a_half_intervals",
            1440,
            At("06:00:00.000"),
            new DateTime(2026, 1, 4, 18, 0, 0, DateTimeKind.Unspecified),
            new DateTime(2026, 1, 5, 6, 0, 0, DateTimeKind.Unspecified)
        ),
        new(
            "maximum_interval",
            527_040,
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Unspecified),
            new DateTime(2026, 3, 12, 0, 0, 0, DateTimeKind.Unspecified),
            new DateTime(2027, 1, 3, 0, 0, 0, DateTimeKind.Unspecified)
        ),
        new("not_yet_due", 1, At("12:00:00.500"), At("12:00:00.400"), At("12:00:00.500")),
    ];

    private static readonly (int IntervalMinutes, TimeSpan Overdue)[] _liveSchedules =
    [
        (1, TimeSpan.FromMilliseconds(100)),
        (1, TimeSpan.FromMilliseconds(59_900)),
        (1, TimeSpan.FromMilliseconds(60_000)),
        (1, TimeSpan.FromMilliseconds(60_100)),
        (1, TimeSpan.FromMinutes(3.5)),
        (5, TimeSpan.FromMilliseconds(100)),
        (5, TimeSpan.FromMinutes(4.999)),
        (5, TimeSpan.FromMinutes(100) + TimeSpan.FromMilliseconds(250)),
        (60, TimeSpan.FromHours(7.25)),
        (1440, TimeSpan.FromDays(3.5)),
        (1440, TimeSpan.FromMilliseconds(1)),
        (527_040, TimeSpan.FromDays(800)),
    ];

    private readonly Dictionary<string, DateTime> _databaseResults = [];
    private readonly List<Materialization> _materializations = [];
    private long _occurrencesMatchingSchedules;
    private long _schedulesWithRecordedOccurrence;
    private long _occurrencesEligibleAtEnqueue;
    private readonly List<long> _materializedJobIds = [];
    private readonly List<long> _claimedMaterializedJobIds = [];

    private sealed record Materialization(
        long ScheduleId,
        int IntervalMinutes,
        DateTime OriginalNextRunAt,
        DateTime AdvancedNextRunAt,
        DateTime DatabaseNow,
        bool Inserted,
        double Milliseconds
    );

    /// <summary>
    /// The C# reference for D-9: the smallest boundary <c>NextRunAt + j·Interval</c> strictly after <c>now</c>, or
    /// <c>NextRunAt</c> unchanged when it is already in the future.
    /// </summary>
    public static DateTime AdvanceReference(DateTime nextRunAt, int intervalMinutes, DateTime now)
    {
        long intervalTicks = TimeSpan.FromMinutes(intervalMinutes).Ticks;
        long elapsedTicks = now.Ticks - nextRunAt.Ticks;
        if (elapsedTicks < 0)
        {
            return nextRunAt;
        }
        return new DateTime(
            nextRunAt.Ticks + ((elapsedTicks / intervalTicks) + 1) * intervalTicks,
            DateTimeKind.Unspecified
        );
    }

    [OneTimeSetUp]
    public async Task Setup()
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();

        foreach (CoalescingVector vector in _vectors)
        {
            await using NpgsqlCommand advance = Command(connection, null, JobProbeSql.AdvanceWithInjectedNow);
            advance.Parameters.Add(
                new NpgsqlParameter("NextRunAt", NpgsqlDbType.Timestamp) { Value = vector.NextRunAt }
            );
            advance.Parameters.Add(new NpgsqlParameter("Now", NpgsqlDbType.Timestamp) { Value = vector.Now });
            advance.Parameters.AddWithValue("IntervalMinutes", vector.IntervalMinutes);
            _databaseResults[vector.Name] = (DateTime)(await advance.ExecuteScalarAsync())!;
        }

        for (int i = 0; i < _liveSchedules.Length; i++)
        {
            (int intervalMinutes, TimeSpan overdue) = _liveSchedules[i];
            await using NpgsqlCommand seed = Command(
                connection,
                null,
                """
                INSERT INTO "dmscs_probe"."JobSchedule" (
                    "TenantId", "ScheduleType", "JobType", "PayloadVersion", "Payload", "IntervalMinutes", "Enabled",
                    "NextRunAt", "CreatedBy")
                VALUES (NULL, @ScheduleType, 'DataStore.RefreshEducationOrganizations', 1, '{"dataStoreId":1}',
                    @IntervalMinutes, TRUE,
                    (clock_timestamp() AT TIME ZONE 'UTC') - @OverdueMicroseconds * interval '1 microsecond', 'probe');
                """
            );
            seed.Parameters.AddWithValue("ScheduleType", $"probe.schedule.{i}");
            seed.Parameters.AddWithValue("IntervalMinutes", intervalMinutes);
            seed.Parameters.AddWithValue("OverdueMicroseconds", overdue.Ticks / 10);
            await seed.ExecuteNonQueryAsync();
        }

        for (int guard = 0; guard < _liveSchedules.Length * 2; guard++)
        {
            Materialization? materialization = await MaterializeNextAsync(connection);
            if (materialization is null)
            {
                break;
            }
            _materializations.Add(materialization);
        }

        _occurrencesMatchingSchedules = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job" j
            JOIN "dmscs_probe"."JobSchedule" s ON s."Id" = j."SourceScheduleId"
            WHERE j."ScheduledOccurrence" = s."LastEnqueuedOccurrence" AND j."Status" = 'Pending' AND j."CreatedBy" = 'system'
            """
        );
        _schedulesWithRecordedOccurrence = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."JobSchedule"
            WHERE "LastEnqueuedOccurrence" IS NOT NULL AND "LeaseOwner" IS NULL AND "LeaseExpiresAt" IS NULL
              AND "FencingToken" = 1
            """
        );

        _occurrencesEligibleAtEnqueue = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "SourceScheduleId" IS NOT NULL AND "NextAttemptAt" = "CreatedAt"
            """
        );
        await using (
            NpgsqlCommand jobs = Command(
                connection,
                null,
                """SELECT "Id" FROM "dmscs_probe"."Job" WHERE "SourceScheduleId" IS NOT NULL ORDER BY "Id";"""
            )
        )
        await using (NpgsqlDataReader reader = await jobs.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                _materializedJobIds.Add(reader.GetInt64(0));
            }
        }
        for (int guard = 0; guard <= _liveSchedules.Length; guard++)
        {
            if (await ClaimAsync(connection, "probe-worker") is not { } claimed)
            {
                break;
            }
            _claimedMaterializedJobIds.Add(claimed.Id);
        }

        Report("coalescing", "vectors", _vectors.Length);
        Report(
            "coalescing",
            "vector_mismatches",
            _vectors.Count(vector => _databaseResults[vector.Name] != vector.Expected)
        );
        Report("coalescing", "live_materializations", _materializations.Count);
        Report(
            "coalescing",
            "live_mismatches",
            _materializations.Count(m =>
                m.AdvancedNextRunAt != AdvanceReference(m.OriginalNextRunAt, m.IntervalMinutes, m.DatabaseNow)
            )
        );
        Report(
            "coalescing",
            "materialization_transaction",
            LatencySummary.From(_materializations.Select(m => m.Milliseconds))
        );
    }

    /// <summary>
    /// D-8 as one bounded transaction: lock a due row, lease it, insert the occurrence, advance with a fresh time
    /// sample, commit.
    /// </summary>
    private static async Task<Materialization?> MaterializeNextAsync(NpgsqlConnection connection)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        long start = Stopwatch.GetTimestamp();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(deadline.Token);

        long id;
        long? tenantId;
        string jobType;
        short payloadVersion;
        string payload;
        int intervalMinutes;
        DateTime nextRunAt;
        await using (NpgsqlCommand lockDue = Command(connection, transaction, JobProbeSql.LockDueSchedule))
        await using (NpgsqlDataReader reader = await lockDue.ExecuteReaderAsync(deadline.Token))
        {
            if (!await reader.ReadAsync(deadline.Token))
            {
                await reader.CloseAsync();
                await transaction.RollbackAsync(deadline.Token);
                return null;
            }
            id = reader.GetInt64(0);
            tenantId = await reader.IsDBNullAsync(1, deadline.Token) ? null : reader.GetInt64(1);
            jobType = reader.GetString(2);
            payloadVersion = reader.GetInt16(3);
            payload = reader.GetString(4);
            intervalMinutes = reader.GetInt32(5);
            nextRunAt = reader.GetDateTime(6);
        }

        long token;
        await using (NpgsqlCommand lease = Command(connection, transaction, JobProbeSql.LeaseSchedule))
        {
            lease.Parameters.AddWithValue("Id", id);
            lease.Parameters.AddWithValue("Owner", Owner);
            lease.Parameters.AddWithValue("LeaseSeconds", 30);
            token = (long)(await lease.ExecuteScalarAsync(deadline.Token))!;
        }

        int inserted;
        await using (NpgsqlCommand insert = Command(connection, transaction, JobProbeSql.InsertOccurrence))
        {
            insert.Parameters.AddWithValue("JobId", Guid.NewGuid().ToString("N"));
            insert.Parameters.Add(
                new NpgsqlParameter("TenantId", NpgsqlDbType.Bigint)
                {
                    Value = (object?)tenantId ?? DBNull.Value,
                }
            );
            insert.Parameters.AddWithValue("JobType", jobType);
            insert.Parameters.AddWithValue("PayloadVersion", payloadVersion);
            insert.Parameters.AddWithValue("Payload", payload);
            insert.Parameters.AddWithValue("Id", id);
            insert.Parameters.Add(
                new NpgsqlParameter("Occurrence", NpgsqlDbType.Timestamp) { Value = nextRunAt }
            );
            inserted = await insert.ExecuteNonQueryAsync(deadline.Token);
        }

        DateTime advanced;
        DateTime databaseNow;
        await using (NpgsqlCommand advance = Command(connection, transaction, JobProbeSql.AdvanceSchedule))
        {
            advance.Parameters.AddWithValue("Id", id);
            advance.Parameters.AddWithValue("Owner", Owner);
            advance.Parameters.AddWithValue("Token", token);
            await using NpgsqlDataReader reader = await advance.ExecuteReaderAsync(deadline.Token);
            if (!await reader.ReadAsync(deadline.Token))
            {
                throw new InvalidOperationException(
                    "The advancing UPDATE lost ownership of a schedule it had just leased."
                );
            }
            advanced = reader.GetDateTime(0);
            databaseNow = reader.GetDateTime(1);
        }

        await transaction.CommitAsync(deadline.Token);
        return new Materialization(
            id,
            intervalMinutes,
            nextRunAt,
            advanced,
            databaseNow,
            inserted == 1,
            ElapsedMilliseconds(start)
        );
    }

    [Test]
    public void It_agrees_with_the_reference_on_every_vector() =>
        _vectors
            .Should()
            .OnlyContain(vector =>
                AdvanceReference(vector.NextRunAt, vector.IntervalMinutes, vector.Now) == vector.Expected
            );

    [Test]
    public void It_matches_every_vector_exactly_in_the_database()
    {
        foreach (CoalescingVector vector in _vectors)
        {
            _databaseResults[vector.Name].Should().Be(vector.Expected, vector.Name);
        }
    }

    [Test]
    public void It_materializes_every_due_schedule_once()
    {
        _materializations.Should().HaveCount(_liveSchedules.Length);
        _materializations.Select(m => m.ScheduleId).Distinct().Should().HaveCount(_liveSchedules.Length);
        _materializations.Should().OnlyContain(m => m.Inserted);
        _occurrencesMatchingSchedules.Should().Be(_liveSchedules.Length);
        _schedulesWithRecordedOccurrence.Should().Be(_liveSchedules.Length);
    }

    [Test]
    public void It_makes_each_materialized_job_eligible_at_its_enqueue_time() =>
        _occurrencesEligibleAtEnqueue.Should().Be(_liveSchedules.Length);

    [Test]
    public void It_lets_a_worker_claim_every_materialized_job_in_enqueue_order()
    {
        _materializedJobIds.Should().HaveCount(_liveSchedules.Length);
        _claimedMaterializedJobIds.Should().Equal(_materializedJobIds);
    }

    [Test]
    public void It_advances_every_live_schedule_to_the_first_boundary_after_the_sampled_time()
    {
        foreach (Materialization m in _materializations)
        {
            m.AdvancedNextRunAt.Should()
                .Be(AdvanceReference(m.OriginalNextRunAt, m.IntervalMinutes, m.DatabaseNow));
            m.AdvancedNextRunAt.Should().BeAfter(m.DatabaseNow);
            (m.AdvancedNextRunAt - TimeSpan.FromMinutes(m.IntervalMinutes))
                .Should()
                .BeOnOrBefore(m.DatabaseNow);
        }
    }
}

/// <summary>
/// Probe 7 (step 0.2 review follow-up): the adopted claim (A1) keeps the planned semantics. Claims come in
/// <c>NextAttemptAt, Id</c> order (the planned <c>COALESCE(NextAttemptAt, CreatedAt), Id</c> order for rows that
/// all carry <c>NextAttemptAt</c>); a retry in backoff, a live lease, and a row at the attempt limit are skipped; an
/// expired lease is reclaimed with a new attempt and token; and <c>CK_Job_NextAttemptAt_Active</c> rejects an active
/// row without <c>NextAttemptAt</c>, on insert and on update.
/// </summary>
[TestFixture]
[Explicit("Operational probe (DMS-1437 step 0.2); run manually with --filter Category=OperationalProbe.")]
public class Given_claims_over_fresh_retried_released_and_reclaimable_jobs : JobOperationalProbeBase
{
    private const string CheckViolation = "23514";

    private static readonly (
        string Name,
        string Status,
        int Attempt,
        int NextOffsetSeconds,
        int? LeaseOffsetSeconds
    )[] _rows =
    [
        ("fresh_a", "Pending", 0, -30, null),
        ("retry_in_backoff", "Pending", 1, 3_600, null),
        ("reclaimable", "InProgress", 1, -50, -1),
        ("live_lease", "InProgress", 1, -60, 300),
        ("released", "Pending", 2, -40, null),
        ("at_attempt_limit", "Pending", MaxAttempts, -70, null),
        ("fresh_b", "Pending", 0, -30, null),
    ];

    private readonly Dictionary<string, long> _ids = [];
    private readonly List<ClaimedProbeJob> _claims = [];
    private long _skippedRowsUntouched;
    private string? _insertWithoutNextAttemptAt;
    private string? _updateToNullNextAttemptAt;

    [OneTimeSetUp]
    public async Task Setup()
    {
        await using NpgsqlConnection connection = await DataSource.OpenConnectionAsync();
        DateTime now;
        await using (NpgsqlCommand clock = Command(connection, null, "SELECT (now() AT TIME ZONE 'UTC');"))
        {
            now = (DateTime)(await clock.ExecuteScalarAsync())!;
        }

        foreach ((string name, string status, int attempt, int nextOffset, int? leaseOffset) in _rows)
        {
            _ids[name] = await InsertAsync(
                connection,
                status,
                attempt,
                now.AddSeconds(nextOffset),
                leaseOffset is { } seconds ? now.AddSeconds(seconds) : null
            );
        }

        for (int guard = 0; guard <= _rows.Length; guard++)
        {
            if (await ClaimAsync(connection, "probe-worker") is not { } claimed)
            {
                break;
            }
            _claims.Add(claimed);
        }

        _skippedRowsUntouched = await ScalarAsync(
            """
            SELECT count(*) FROM "dmscs_probe"."Job"
            WHERE "Id" IN (@RetryId, @LiveId, @LimitId) AND "FencingToken" = "AttemptCount"
              AND ("LeaseOwner" IS NULL OR "LeaseOwner" = 'probe-other')
            """,
            ("RetryId", _ids["retry_in_backoff"]),
            ("LiveId", _ids["live_lease"]),
            ("LimitId", _ids["at_attempt_limit"])
        );

        try
        {
            await InsertAsync(connection, "Pending", 0, null, null);
        }
        catch (PostgresException exception)
        {
            _insertWithoutNextAttemptAt = exception.SqlState;
        }

        try
        {
            await ExecuteAsync(
                """UPDATE "dmscs_probe"."Job" SET "NextAttemptAt" = NULL WHERE "Id" = @Id;""",
                ("Id", _ids["reclaimable"])
            );
        }
        catch (PostgresException exception)
        {
            _updateToNullNextAttemptAt = exception.SqlState;
        }

        Report(
            "ordering",
            "claim_order",
            string.Join(",", _claims.Select(claim => _ids.Single(pair => pair.Value == claim.Id).Key))
        );
    }

    private static async Task<long> InsertAsync(
        NpgsqlConnection connection,
        string status,
        int attempt,
        DateTime? nextAttemptAt,
        DateTime? leaseExpiresAt
    )
    {
        await using NpgsqlCommand insert = Command(
            connection,
            null,
            """
            INSERT INTO "dmscs_probe"."Job" (
                "JobId", "JobType", "PayloadVersion", "Payload", "Status", "NextAttemptAt", "LeaseExpiresAt",
                "LeaseOwner", "AttemptCount", "FencingToken", "CreatedBy")
            VALUES (@JobId, 'DataStore.RefreshEducationOrganizations', 1, '{"dataStoreId":1}', @Status,
                @NextAttemptAt, @LeaseExpiresAt, @LeaseOwner, @Attempt, @Attempt, 'probe')
            RETURNING "Id";
            """
        );
        insert.Parameters.AddWithValue("JobId", Guid.NewGuid().ToString("N"));
        insert.Parameters.AddWithValue("Status", status);
        insert.Parameters.AddWithValue("Attempt", attempt);
        insert.Parameters.Add(
            new NpgsqlParameter("NextAttemptAt", NpgsqlDbType.Timestamp)
            {
                Value = (object?)nextAttemptAt ?? DBNull.Value,
            }
        );
        insert.Parameters.Add(
            new NpgsqlParameter("LeaseExpiresAt", NpgsqlDbType.Timestamp)
            {
                Value = (object?)leaseExpiresAt ?? DBNull.Value,
            }
        );
        insert.Parameters.Add(
            new NpgsqlParameter("LeaseOwner", NpgsqlDbType.Varchar)
            {
                Value = leaseExpiresAt is null ? DBNull.Value : (object)"probe-other",
            }
        );
        return (long)(await insert.ExecuteScalarAsync())!;
    }

    [Test]
    public void It_claims_in_next_attempt_order_with_ties_broken_by_id() =>
        _claims
            .Select(claim => claim.Id)
            .Should()
            .Equal(_ids["reclaimable"], _ids["released"], _ids["fresh_a"], _ids["fresh_b"]);

    [Test]
    public void It_reclaims_an_expired_lease_with_a_new_attempt_and_token()
    {
        ClaimedProbeJob reclaimed = _claims.Single(claim => claim.Id == _ids["reclaimable"]);
        reclaimed.AttemptCount.Should().Be(2);
        reclaimed.FencingToken.Should().Be(2);
    }

    [Test]
    public void It_skips_a_retry_in_backoff_a_live_lease_and_a_row_at_the_attempt_limit()
    {
        _claims.Should().HaveCount(4);
        _skippedRowsUntouched.Should().Be(3);
    }

    [Test]
    public void It_rejects_an_active_row_without_next_attempt_at()
    {
        _insertWithoutNextAttemptAt.Should().Be(CheckViolation);
        _updateToNullNextAttemptAt.Should().Be(CheckViolation);
    }
}
