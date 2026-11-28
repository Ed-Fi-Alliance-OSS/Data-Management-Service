// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Postgresql;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Configuration;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// Proves that PostgreSQL non-root statement-level stamping (DMS-1208) allocates one
/// <c>dms.ChangeVersionSequence</c> value per distinct affected root document rather than one per
/// affected source row. Provisions the focused stable-key fixture (root <c>edfi.School</c>, child
/// <c>edfi.SchoolAddress</c>, collection-aligned <c>_ext</c> <c>sample.SchoolExtensionAddress</c>) and
/// exercises multi-row DML against a real PostgreSQL server.
/// </summary>
[TestFixture]
[Category("DatabaseIntegration")]
[Category("PostgresqlIntegration")]
public class Given_A_Provisioned_Postgresql_Database_With_NonRoot_Statement_Level_Stamping
{
    private static readonly string FixtureRelativePath = Path.Combine(
        "src",
        "dms",
        "backend",
        "EdFi.DataManagementService.Backend.Ddl.Tests.Unit",
        "Fixtures",
        "focused",
        "stable-key-extension-child-collections"
    );

    private PostgresqlGeneratedDdlTestDatabase _database = null!;
    private DerivedRelationalModelSet _model = null!;
    private MappingSet _mappingSet = null!;
    private string _generatedDdl = null!;
    private int _costSchoolId = 1_100_000;

    // Whole microseconds, so the value round-trips exactly through timestamp with time zone.
    private static readonly DateTime CreatedAtSentinel = new DateTime(
        2000,
        2,
        3,
        4,
        5,
        6,
        DateTimeKind.Utc
    ).AddTicks(1_234_560);

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        var fixture = PostgresqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _model = fixture.MappingSet.Model;
        _mappingSet = fixture.MappingSet;
        _generatedDdl = fixture.GeneratedDdl;
        _database = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);
    }

    [SetUp]
    public async Task Setup()
    {
        await _database.ResetAsync();
        await _database.ExecuteNonQueryAsync(
            """UPDATE "dms"."DocumentCacheState" SET "ProjectionLifecycleState" = 'Tracking';"""
        );
    }

    [OneTimeTearDown]
    public async Task TearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_counts_transaction_local_stamp_and_history_rows_for_a_child_update()
    {
        long documentId = await SeedSchoolWithFullDescendantGraphAsync(975, 1);
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var observer = new PostgresqlCanonicalWriteCountObserver(_model);
        await using var transaction = await connection.BeginTransactionAsync();
        await using var session = new RelationalWriteSession(connection, transaction);
        await observer.PrepareAsync(session, CancellationToken.None);

        await using (
            var update = session.CreateCommand(
                new RelationalCommand(
                    "UPDATE \"edfi\".\"SchoolAddress\" SET \"City\" = \"City\" || '-observed' WHERE \"School_DocumentId\" = @documentId"
                )
            )
        )
        {
            update.Parameters.Add(new NpgsqlParameter("documentId", documentId));
            (await update.ExecuteNonQueryAsync()).Should().Be(1);
        }

        CanonicalWriteCountObservation observation = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        observation.Counts.Should().NotBeNull();
        observation.Counts!.Value.StampUpdates.Should().Be(1);
        observation.Counts.Value.HistoryInserts.Should().Be(0);
        await transaction.CommitAsync();
    }

    [Test]
    public async Task It_counts_transaction_local_history_rows_for_a_tracked_root_identity_update()
    {
        long documentId = await SeedSchoolWithFullDescendantGraphAsync(976, 1);
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var observer = new PostgresqlCanonicalWriteCountObserver(_model);
        await using var transaction = await connection.BeginTransactionAsync();
        await using var session = new RelationalWriteSession(connection, transaction);
        await observer.PrepareAsync(session, CancellationToken.None);

        await using (
            var update = session.CreateCommand(
                new RelationalCommand(
                    "UPDATE \"edfi\".\"School\" SET \"SchoolId\" = \"SchoolId\" + 1 WHERE \"DocumentId\" = @documentId"
                )
            )
        )
        {
            update.Parameters.Add(new NpgsqlParameter("documentId", documentId));
            (await update.ExecuteNonQueryAsync()).Should().Be(1);
        }

        CanonicalWriteCountObservation observation = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        observation.Counts.Should().Be(new CanonicalWriteCounts(1, 1));
        await transaction.CommitAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_excludes_prior_committed_writes_on_a_reused_connection(bool flushBeforeBegin)
    {
        long documentId = await SeedSchoolWithFullDescendantGraphAsync(977, 1);
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();

        if (flushBeforeBegin)
        {
            // Keep the prior update, sample and flush request in one implicit transaction.
            // The sample must see nonzero pending work; ReadyForQuery then forces it out
            // before the next BEGIN, independently of the ordinary flush interval.
            await using var priorWrite = new NpgsqlCommand(
                """
                UPDATE "edfi"."School" SET "SchoolId" = "SchoolId" + 1 WHERE "DocumentId" = @documentId;
                SELECT pg_stat_get_xact_tuples_updated('"dms"."Document"'::regclass),
                       pg_stat_get_xact_tuples_inserted('"tracked_changes_edfi"."School"'::regclass);
                SELECT pg_stat_force_next_flush();
                """,
                connection
            );
            priorWrite.Parameters.AddWithValue("documentId", documentId);
            await using var reader = await priorWrite.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt64(0).Should().BeGreaterThan(0);
            reader.GetInt64(1).Should().BeGreaterThan(0);
            (await reader.NextResultAsync()).Should().BeTrue();
            (await reader.NextResultAsync()).Should().BeFalse();
        }
        else
        {
            await using var firstTransaction = await connection.BeginTransactionAsync();
            await using var update = new NpgsqlCommand(
                "UPDATE \"edfi\".\"School\" SET \"SchoolId\" = \"SchoolId\" + 1 WHERE \"DocumentId\" = @documentId",
                connection,
                firstTransaction
            );
            update.Parameters.AddWithValue("documentId", documentId);
            (await update.ExecuteNonQueryAsync()).Should().Be(1);
            await firstTransaction.CommitAsync();
        }

        var observer = new PostgresqlCanonicalWriteCountObserver(_model);
        await using (var secondTransaction = await connection.BeginTransactionAsync())
        {
            await using var session = new RelationalWriteSession(connection, secondTransaction);
            await observer.PrepareAsync(session, CancellationToken.None);
            // Request a flush explicitly. PostgreSQL must defer it until this transaction ends,
            // so pending counts cannot disappear between the two samples.
            await using (
                var forceFlush = session.CreateCommand(
                    new RelationalCommand("SELECT pg_stat_force_next_flush();")
                )
            )
            {
                await forceFlush.ExecuteNonQueryAsync();
            }
            await using var update = session.CreateCommand(
                new RelationalCommand(
                    "UPDATE \"edfi\".\"SchoolAddress\" SET \"City\" = \"City\" || '-observed' WHERE \"School_DocumentId\" = @documentId"
                )
            );
            update.Parameters.Add(new NpgsqlParameter("documentId", documentId));
            (await update.ExecuteNonQueryAsync()).Should().Be(1);

            CanonicalWriteCountObservation observation = await observer.CompleteAsync(
                session,
                CanonicalWriteKind.Applied,
                CancellationToken.None
            );

            observation
                .Counts.Should()
                .Be(
                    new CanonicalWriteCounts(1, 0),
                    "the second attempt must publish only its own child update despite the prior commit"
                );
            await secondTransaction.CommitAsync();
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task It_commits_only_after_observation_errors_are_safely_recovered(
        bool failRecovery,
        bool failSavepoint
    )
    {
        long documentId = await SeedSchoolWithFullDescendantGraphAsync(978, 1);
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var innerObserver = new PostgresqlCanonicalWriteCountObserver(_model);
        var observer = new FaultingObservationObserver(innerObserver, failRecovery, failSavepoint);
        var telemetry = new ObservationRecordingTelemetry();
        var attempt = new CanonicalWriteAttempt(
            new CanonicalWriteContext(
                new QualifiedResourceName("Ed-Fi", "School"),
                CanonicalWriteOperation.Put,
                _mappingSet,
                null
            ),
            telemetry,
            TimeProvider.System
        );
        attempt.BeginStarting();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var session = new RelationalWriteSession(
            connection,
            transaction,
            canonicalWriteAttempt: attempt,
            canonicalWriteCountObserver: observer
        );
        await innerObserver.PrepareAsync(session, CancellationToken.None);
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await using (
            var update = session.CreateCommand(
                new RelationalCommand(
                    "UPDATE \"edfi\".\"School\" SET \"SchoolId\" = 979 WHERE \"DocumentId\" = @documentId"
                )
            )
        )
        {
            update.Parameters.Add(new NpgsqlParameter("documentId", documentId));
            (await update.ExecuteNonQueryAsync()).Should().Be(1);
        }

        if (failRecovery || failSavepoint)
        {
            Func<Task> commit = () => session.CommitAsync();
            (await commit.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22012");
            connection.State.Should().Be(ConnectionState.Open);
            await session.RollbackAsync();
            telemetry.Outcomes.Should().Equal(CanonicalWriteOutcome.CompletionFailed);
            telemetry.Unavailable.Should().BeEmpty();
        }
        else
        {
            await session.CommitAsync();
            telemetry.Outcomes.Should().Equal(CanonicalWriteOutcome.Committed);
            telemetry.Unavailable.Should().Equal(CanonicalWriteUnavailableReason.ObservationFailed);
        }

        telemetry.Counts.Should().BeEmpty();
        (
            await _database.ExecuteScalarAsync<int>(
                "SELECT \"SchoolId\" FROM \"edfi\".\"School\" WHERE \"DocumentId\" = @documentId;",
                new NpgsqlParameter("documentId", documentId)
            )
        )
            .Should()
            .Be(failRecovery || failSavepoint ? 978 : 979);
        (
            await _database.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM \"tracked_changes_edfi\".\"School\";"
            )
        )
            .Should()
            .Be(failRecovery || failSavepoint ? 0L : 1L);
    }

    private sealed class FaultingObservationObserver(
        PostgresqlCanonicalWriteCountObserver inner,
        bool failRecovery,
        bool failSavepoint
    ) : ICanonicalWriteCountObserver
    {
        public Task<CanonicalWriteCountObservation> CompleteAsync(
            IRelationalWriteSession session,
            CanonicalWriteKind kind,
            CancellationToken cancellationToken
        ) =>
            inner.CompleteAsync(
                new FaultingObservationSession(session, failRecovery, failSavepoint),
                kind,
                cancellationToken
            );

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class FaultingObservationSession(
        IRelationalWriteSession inner,
        bool failRecovery,
        bool failSavepoint
    ) : IRelationalWriteSession
    {
        public DbConnection Connection => inner.Connection;
        public DbTransaction Transaction => inner.Transaction;

        public DbCommand CreateCommand(RelationalCommand command)
        {
            // Execute real server errors while leaving the connection open. A failed recovery
            // leaves the transaction aborted, where COMMIT would silently act as ROLLBACK.
            if (
                command.CommandText.Contains("pg_stat_xact_all_tables", StringComparison.Ordinal)
                || (failSavepoint && command.CommandText.StartsWith("SAVEPOINT ", StringComparison.Ordinal))
            )
            {
                return inner.CreateCommand(new RelationalCommand("SELECT 1 / 0;"));
            }
            if (
                failRecovery
                && command.CommandText.StartsWith("ROLLBACK TO SAVEPOINT ", StringComparison.Ordinal)
            )
            {
                return inner.CreateCommand(new RelationalCommand("SELECT 1;"));
            }
            return inner.CreateCommand(command);
        }

        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            inner.CommitAsync(cancellationToken);

        public Task RollbackAsync(CancellationToken cancellationToken = default) =>
            inner.RollbackAsync(cancellationToken);

        public void ReportDatabaseFailure(DbException exception) => inner.ReportDatabaseFailure(exception);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ObservationRecordingTelemetry : ICanonicalWriteTelemetry
    {
        public bool IsCountCollectionEnabled => true;

        public List<CanonicalWriteOutcome> Outcomes { get; } = [];
        public List<CanonicalWriteCounts> Counts { get; } = [];
        public List<CanonicalWriteUnavailableReason> Unavailable { get; } = [];

        public void RecordDuration(
            CanonicalWriteContext context,
            CanonicalWriteKind kind,
            CanonicalWriteOutcome outcome,
            TimeSpan elapsed
        ) => Outcomes.Add(outcome);

        public void RecordCommittedCounts(CanonicalWriteContext context, CanonicalWriteCounts counts) =>
            Counts.Add(counts);

        public void RecordUnavailable(
            CanonicalWriteContext context,
            CanonicalWriteUnavailableReason reason
        ) => Unavailable.Add(reason);
    }

    [Test]
    [Explicit("Observation cost gate; records 500 writes per condition for nested and cascade scenarios.")]
    [NonParallelizable]
    public async Task It_reports_observation_cost_for_nested_and_cascaded_writes()
    {
        await using var observedDatabase = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
            _generatedDdl
        );
        await using var unobservedDatabase = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
            _generatedDdl
        );
        await SetTrackingAsync(observedDatabase);
        await SetTrackingAsync(unobservedDatabase);

        await MeasureObservationCostAsync(
            "nested",
            CanonicalWriteOperation.Put,
            observedDatabase,
            unobservedDatabase,
            PrepareNestedWriteAsync,
            UpdateNestedWriteAsync
        );
        await observedDatabase.ResetAsync();
        await unobservedDatabase.ResetAsync();
        await SetTrackingAsync(observedDatabase);
        await SetTrackingAsync(unobservedDatabase);
        await MeasureObservationCostAsync(
            "cascade",
            CanonicalWriteOperation.Delete,
            observedDatabase,
            unobservedDatabase,
            _ => SeedSchoolWithFullDescendantGraphAsync(Interlocked.Increment(ref _costSchoolId), 1),
            DeleteSchoolAsync
        );
    }

    private static Task SetTrackingAsync(PostgresqlGeneratedDdlTestDatabase database) =>
        database.ExecuteNonQueryAsync(
            "UPDATE \"dms\".\"DocumentCacheState\" SET \"ProjectionLifecycleState\" = 'Tracking';"
        );

    private async Task MeasureObservationCostAsync(
        string scenario,
        CanonicalWriteOperation operation,
        PostgresqlGeneratedDdlTestDatabase observedDatabase,
        PostgresqlGeneratedDdlTestDatabase unobservedDatabase,
        Func<int, Task<long>> prepareAsync,
        Func<IRelationalWriteSession, long, int, Task> writeAsync
    )
    {
        const int warmups = 10;
        const int writesPerPair = 100;
        const int pairCount = 5;
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("Ed-Fi", "School"),
            operation,
            _mappingSet,
            DocumentCacheTargetKey.Create(string.Empty, 1)
        );
        var observedFactory = CreateFactory(observedDatabase);
        var unobservedFactory = CreateFactory(unobservedDatabase);
        string observedEngineVersion = await observedDatabase.ExecuteScalarAsync<string>(
            "SHOW server_version;"
        );
        string unobservedEngineVersion = await unobservedDatabase.ExecuteScalarAsync<string>(
            "SHOW server_version;"
        );
        await TestContext.Progress.WriteLineAsync(
            $"scenario={scenario}; observed_engine={observedEngineVersion}; unobserved_engine={unobservedEngineVersion}; isolated_databases=true; reset_before_scenario=true; actual_round_trips=not_instrumented; lock_plan_comparison=not_captured"
        );
        var observed = new List<double>(pairCount * writesPerPair);
        var unobserved = new List<double>(pairCount * writesPerPair);

        foreach (bool observe in new[] { true, false })
        {
            for (var iteration = 0; iteration < warmups; iteration++)
            {
                long documentId = await PrepareForDatabaseAsync(observe, iteration);
                await MeasureOneAsync(observe, documentId, iteration);
            }
        }

        for (var pair = 0; pair < pairCount; pair++)
        {
            bool observedFirst = pair % 2 == 0;
            foreach (bool observe in observedFirst ? new[] { true, false } : new[] { false, true })
            {
                List<double> samples = observe ? observed : unobserved;
                for (var iteration = 0; iteration < writesPerPair; iteration++)
                {
                    int ordinal = warmups + pair * writesPerPair + iteration;
                    long documentId = await PrepareForDatabaseAsync(observe, ordinal);
                    samples.Add(await MeasureOneAsync(observe, documentId, ordinal));
                }
            }
        }

        observed.Should().HaveCount(500);
        unobserved.Should().HaveCount(500);
        await WriteCostSamplesAsync(scenario, "observed", observed);
        await WriteCostSamplesAsync(scenario, "unobserved", unobserved);

        async Task<double> MeasureOneAsync(bool observe, long documentId, int iteration)
        {
            long started = Stopwatch.GetTimestamp();
            await using (
                IRelationalWriteSession session = observe
                    ? await observedFactory.CreateAsync(context)
                    : await unobservedFactory.CreateAsync()
            )
            {
                session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
                await writeAsync(session, documentId, iteration);
                await session.CommitAsync();
            }

            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        async Task<long> PrepareForDatabaseAsync(bool observe, int iteration)
        {
            PostgresqlGeneratedDdlTestDatabase previousDatabase = _database;
            _database = observe ? observedDatabase : unobservedDatabase;
            try
            {
                return await prepareAsync(iteration);
            }
            finally
            {
                _database = previousDatabase;
            }
        }

        PostgresqlRelationalWriteSessionFactory CreateFactory(PostgresqlGeneratedDdlTestDatabase database) =>
            new(
                async cancellationToken =>
                {
                    var connection = new NpgsqlConnection(database.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    return connection;
                },
                IsolationLevel.ReadCommitted,
                new ObservationRecordingTelemetry()
            );
    }

    private Task<long> PrepareNestedWriteAsync(int iteration) =>
        SeedSchoolWithFullDescendantGraphAsync(Interlocked.Increment(ref _costSchoolId), 1);

    private static async Task UpdateNestedWriteAsync(
        IRelationalWriteSession session,
        long documentId,
        int iteration
    )
    {
        await using var command = new NpgsqlCommand(
            "UPDATE \"edfi\".\"SchoolAddressPeriod\" SET \"PeriodName\" = @periodName WHERE \"School_DocumentId\" = @documentId",
            (NpgsqlConnection)session.Connection,
            (NpgsqlTransaction)session.Transaction
        );
        command.Parameters.AddWithValue("periodName", $"Changed-{documentId}-{iteration}");
        command.Parameters.AddWithValue("documentId", documentId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1, "the nested value changes for each request");
    }

    private static async Task DeleteSchoolAsync(
        IRelationalWriteSession session,
        long documentId,
        int iteration
    )
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM \"dms\".\"Document\" WHERE \"DocumentId\" = @documentId",
            (NpgsqlConnection)session.Connection,
            (NpgsqlTransaction)session.Transaction
        );
        command.Parameters.AddWithValue("documentId", documentId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1, "the seeded graph is deleted");
    }

    private static async Task WriteCostSamplesAsync(
        string scenario,
        string mode,
        IReadOnlyList<double> samples
    )
    {
        var sorted = samples.Order().ToArray();
        string raw = string.Join(
            ",",
            samples.Select(value => value.ToString("F3", CultureInfo.InvariantCulture))
        );
        await TestContext.Progress.WriteLineAsync(
            $"scenario={scenario}; mode={mode}; n={samples.Count}; median_ms={sorted[sorted.Length / 2]:F3}; p95_ms={sorted[(int)Math.Ceiling(samples.Count * 0.95) - 1]:F3}; mean_ms={samples.Average():F3}; extra_observation_commands={(mode == "observed" ? 6 : 0)}; dml_commands_per_write=1; raw_ms={raw}"
        );
    }

    [Test]
    public async Task It_provisions_only_authoritative_owner_timestamps_and_retains_document_versions()
    {
        var columns = await _database.QueryRowsAsync(
            """
            SELECT table_schema, table_name, column_name, data_type, is_nullable
            FROM information_schema.columns
            WHERE (table_schema, table_name) IN (('dms', 'Document'), ('dms', 'Descriptor'), ('edfi', 'School'))
              AND column_name IN ('ContentVersion', 'ContentLastModifiedAt', 'ContentCreatedAt')
            ORDER BY table_schema, table_name, column_name;
            """
        );
        columns
            .Select(row =>
                $"{row["table_schema"]}.{row["table_name"]}.{row["column_name"]}:{row["data_type"]}:{row["is_nullable"]}"
            )
            .Should()
            .Equal(
                "dms.Descriptor.ContentCreatedAt:timestamp with time zone:NO",
                "dms.Descriptor.ContentLastModifiedAt:timestamp with time zone:NO",
                "dms.Descriptor.ContentVersion:bigint:NO",
                "dms.Document.ContentVersion:bigint:NO",
                "edfi.School.ContentCreatedAt:timestamp with time zone:NO",
                "edfi.School.ContentLastModifiedAt:timestamp with time zone:NO",
                "edfi.School.ContentVersion:bigint:NO"
            );
    }

    [Test]
    public async Task It_initializes_the_root_timestamp_without_allocating_an_extra_document_version()
    {
        var documentId = await InsertDocumentAsync("Ed-Fi", "School");
        var version = await ReadDocumentContentVersionAsync(documentId);
        var watermark = await ReadMaxChangeVersionAsync();
        var insertTimestamp = await _database.ExecuteScalarAsync<DateTime>(
            """
            INSERT INTO "edfi"."School" ("DocumentId", "SchoolId", "ContentLastModifiedAt", "ContentCreatedAt")
            VALUES (@documentId, 900, '2000-01-01T00:00:00Z', '2000-01-01T00:00:00Z')
            RETURNING now();
            """,
            new NpgsqlParameter("documentId", documentId)
        );
        var after = await ReadStampPairAsync(documentId);
        after.DocumentVersion.Should().Be(version);
        // The trigger overrides both supplied timestamps with the inserting transaction's now().
        after.Owner.Should().Be(new StampValues(version, insertTimestamp, insertTimestamp));
        (await ReadMaxChangeVersionAsync()).Should().Be(watermark);
    }

    [TestCase("edfi", "School", "SchoolId", "DocumentId", "\"SchoolId\" + 1")]
    [TestCase(
        "edfi",
        "SchoolAddressPeriod",
        "PeriodName",
        "School_DocumentId",
        "\"PeriodName\" || '-changed'"
    )]
    [TestCase("sample", "SchoolExtension", "CampusCode", "DocumentId", "\"CampusCode\" || '-changed'")]
    public async Task It_stamps_root_nested_child_and_root_extension_changes_once(
        string schema,
        string table,
        string column,
        string ownerColumn,
        string value
    )
    {
        var documentId = await SeedSchoolWithFullDescendantGraphAsync(800, 3);
        await BackdateOwnerTimestampAsync(documentId);
        await SetOwnerCreatedAtSentinelAsync(documentId);
        var before = await ReadStampPairAsync(documentId);
        var watermark = await ReadMaxChangeVersionAsync();
        await _database.ExecuteNonQueryAsync(
            $"""
            UPDATE "{schema}"."{table}" SET "{column}" = {value} WHERE "{ownerColumn}" = @documentId;
            """,
            new NpgsqlParameter("documentId", documentId)
        );
        var after = await ReadStampPairAsync(documentId);
        after.DocumentVersion.Should().Be(watermark + 1);
        after.Owner.ContentVersion.Should().Be(after.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().BeAfter(before.Owner.ContentLastModifiedAt);
        after.Owner.ContentCreatedAt.Should().Be(CreatedAtSentinel);
        (await ReadMaxChangeVersionAsync()).Should().Be(watermark + 1);
    }

    [TestCase("edfi", "School", "SchoolId", "DocumentId")]
    [TestCase("edfi", "SchoolAddress", "City", "School_DocumentId")]
    [TestCase("edfi", "SchoolAddressPeriod", "PeriodName", "School_DocumentId")]
    [TestCase("sample", "SchoolExtension", "CampusCode", "DocumentId")]
    [TestCase("sample", "SchoolExtensionAddress", "Zone", "School_DocumentId")]
    public async Task It_preserves_exact_stamps_and_projection_work_on_no_op_updates(
        string schema,
        string table,
        string column,
        string ownerColumn
    )
    {
        var documentId = await SeedSchoolWithFullDescendantGraphAsync(700, 3);
        await BackdateOwnerTimestampAsync(documentId);
        await SetOwnerCreatedAtSentinelAsync(documentId);
        var before = await ReadStampPairAsync(documentId);
        var watermark = await ReadMaxChangeVersionAsync();
        var beforeWork = await _database.QueryRowsAsync(
            """SELECT * FROM "dms"."DocumentProjectionWork" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
        await _database.ExecuteNonQueryAsync(
            $"""
            UPDATE "{schema}"."{table}" SET "{column}" = "{column}" WHERE "{ownerColumn}" = @documentId;
            """,
            new NpgsqlParameter("documentId", documentId)
        );
        (await ReadStampPairAsync(documentId)).Should().Be(before);
        (await ReadMaxChangeVersionAsync()).Should().Be(watermark);
        var afterWork = await _database.QueryRowsAsync(
            """SELECT * FROM "dms"."DocumentProjectionWork" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
        afterWork.Should().BeEquivalentTo(beforeWork);
    }

    [Test]
    public async Task It_should_allocate_one_content_version_for_a_multi_row_single_statement_child_insert()
    {
        var schoolDocumentId = await InsertDocumentAsync("Ed-Fi", "School");
        await InsertSchoolAsync(schoolDocumentId, schoolId: 170);
        await BackdateOwnerTimestampAsync(schoolDocumentId);
        await SetOwnerCreatedAtSentinelAsync(schoolDocumentId);
        var before = await ReadStampPairAsync(schoolDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        // Multiple child rows for the same root in one INSERT statement exercise the ins-trigger
        // SELECT DISTINCT dedupe — the seed helpers insert one row per statement, so this is the only
        // coverage of a multi-row single-statement insert.
        var insertedRows = await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO "edfi"."SchoolAddress" ("Ordinal", "School_DocumentId", "City")
            VALUES (1, @schoolDocumentId, 'City-170-1'),
                   (2, @schoolDocumentId, 'City-170-2'),
                   (3, @schoolDocumentId, 'City-170-3');
            """,
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var after = await ReadStampPairAsync(schoolDocumentId);

        insertedRows.Should().Be(3, "the single statement must insert all three child rows");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(
                1L,
                "a multi-row single-statement child insert touching one root must allocate exactly one content version, not one per inserted row"
            );
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().BeAfter(before.Owner.ContentLastModifiedAt);
        after
            .Owner.ContentVersion.Should()
            .Be(after.DocumentVersion, "the root mirror ContentVersion must equal dms.Document");
        after
            .Owner.ContentCreatedAt.Should()
            .Be(CreatedAtSentinel, "a child insert stamps an existing root and never restarts its lifetime");
    }

    [Test]
    public async Task It_should_preserve_the_root_creation_timestamp_on_a_root_extension_insert()
    {
        var schoolDocumentId = await InsertDocumentAsync("Ed-Fi", "School");
        await InsertSchoolAsync(schoolDocumentId, schoolId: 175);
        await BackdateOwnerTimestampAsync(schoolDocumentId);
        await SetOwnerCreatedAtSentinelAsync(schoolDocumentId);
        var before = await ReadStampPairAsync(schoolDocumentId);
        var watermark = await ReadMaxChangeVersionAsync();

        await InsertSchoolExtensionAsync(schoolDocumentId, "Campus-175");

        var after = await ReadStampPairAsync(schoolDocumentId);
        after.DocumentVersion.Should().Be(watermark + 1);
        after.Owner.ContentVersion.Should().Be(after.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().BeAfter(before.Owner.ContentLastModifiedAt);
        after.Owner.ContentCreatedAt.Should().Be(CreatedAtSentinel);
    }

    [Test]
    public async Task It_should_allocate_one_content_version_for_a_multi_row_child_update()
    {
        var schoolDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 100, addressCount: 3);
        await BackdateOwnerTimestampAsync(schoolDocumentId);
        var before = await ReadStampPairAsync(schoolDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        var changedRows = await _database.ExecuteNonQueryAsync(
            """
            UPDATE "edfi"."SchoolAddress"
            SET "City" = "City" || '-changed'
            WHERE "School_DocumentId" = @schoolDocumentId;
            """,
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var after = await ReadStampPairAsync(schoolDocumentId);

        changedRows.Should().Be(3, "the single statement must change all three child rows");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(
                1L,
                "a multi-row child update touching one root must allocate exactly one content version, not one per row"
            );
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().BeAfter(before.Owner.ContentLastModifiedAt);
        after
            .Owner.ContentVersion.Should()
            .Be(after.DocumentVersion, "the root mirror ContentVersion must equal dms.Document");
    }

    [Test]
    public async Task It_should_allocate_one_content_version_for_a_multi_row_collection_aligned_extension_update()
    {
        var schoolDocumentId = await SeedSchoolWithExtensionAddressesAsync(schoolId: 110, addressCount: 3);
        await BackdateOwnerTimestampAsync(schoolDocumentId);
        var before = await ReadStampPairAsync(schoolDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        var changedRows = await _database.ExecuteNonQueryAsync(
            """
            UPDATE "sample"."SchoolExtensionAddress"
            SET "Zone" = "Zone" || '-changed'
            WHERE "School_DocumentId" = @schoolDocumentId;
            """,
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var after = await ReadStampPairAsync(schoolDocumentId);

        changedRows.Should().Be(3, "the single statement must change all three collection-aligned _ext rows");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(
                1L,
                "a multi-row collection-aligned _ext update touching one root must allocate exactly one content version"
            );
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().BeAfter(before.Owner.ContentLastModifiedAt);
        after.Owner.ContentVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_should_not_allocate_a_content_version_for_a_no_op_child_update()
    {
        var schoolDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 120, addressCount: 3);
        await BackdateOwnerTimestampAsync(schoolDocumentId);
        var before = await ReadStampPairAsync(schoolDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        await _database.ExecuteNonQueryAsync(
            """
            UPDATE "edfi"."SchoolAddress"
            SET "City" = "City"
            WHERE "School_DocumentId" = @schoolDocumentId;
            """,
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var after = await ReadStampPairAsync(schoolDocumentId);

        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(0L, "a no-op update whose stored values do not change must not allocate a content version");
        after.DocumentVersion.Should().Be(before.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().Be(before.Owner.ContentLastModifiedAt);
        after.Owner.ContentVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_should_stamp_both_old_and_new_roots_on_a_child_locator_change()
    {
        var oldRootDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 130, addressCount: 2);
        var newRootDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 131, addressCount: 0);
        await BackdateOwnerTimestampAsync(oldRootDocumentId);
        var beforeOld = await ReadStampPairAsync(oldRootDocumentId);
        await BackdateOwnerTimestampAsync(newRootDocumentId);
        var beforeNew = await ReadStampPairAsync(newRootDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        // Reparent both child rows from the old root to the new root in one statement.
        var changedRows = await _database.ExecuteNonQueryAsync(
            """
            UPDATE "edfi"."SchoolAddress"
            SET "School_DocumentId" = @newRootDocumentId
            WHERE "School_DocumentId" = @oldRootDocumentId;
            """,
            new NpgsqlParameter("newRootDocumentId", newRootDocumentId),
            new NpgsqlParameter("oldRootDocumentId", oldRootDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var afterOld = await ReadStampPairAsync(oldRootDocumentId);
        var afterNew = await ReadStampPairAsync(newRootDocumentId);

        changedRows.Should().Be(2, "both child rows must be reparented by the single statement");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(2L, "a locator change must stamp the old and the new owning root exactly once each");
        afterOld.DocumentVersion.Should().BeGreaterThan(beforeOld.DocumentVersion);
        afterNew.DocumentVersion.Should().BeGreaterThan(beforeNew.DocumentVersion);
        afterOld.Owner.ContentLastModifiedAt.Should().BeAfter(beforeOld.Owner.ContentLastModifiedAt);
        afterNew.Owner.ContentLastModifiedAt.Should().BeAfter(beforeNew.Owner.ContentLastModifiedAt);
        afterOld.Owner.ContentVersion.Should().Be(afterOld.DocumentVersion);
        afterNew.Owner.ContentVersion.Should().Be(afterNew.DocumentVersion);
        afterOld
            .DocumentVersion.Should()
            .NotBe(afterNew.DocumentVersion, "each distinct root must receive a distinct content version");
    }

    [Test]
    public async Task It_should_allocate_one_distinct_version_per_root_for_a_multi_root_child_update()
    {
        var firstRootDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 140, addressCount: 2);
        var secondRootDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 141, addressCount: 2);
        await BackdateOwnerTimestampAsync(firstRootDocumentId);
        await BackdateOwnerTimestampAsync(secondRootDocumentId);
        var beforeFirst = await ReadStampPairAsync(firstRootDocumentId);
        var beforeSecond = await ReadStampPairAsync(secondRootDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        // One statement changes child rows belonging to two different roots.
        var changedRows = await _database.ExecuteNonQueryAsync(
            """
            UPDATE "edfi"."SchoolAddress"
            SET "City" = "City" || '-changed'
            WHERE "School_DocumentId" IN (@firstRootDocumentId, @secondRootDocumentId);
            """,
            new NpgsqlParameter("firstRootDocumentId", firstRootDocumentId),
            new NpgsqlParameter("secondRootDocumentId", secondRootDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var afterFirst = await ReadStampPairAsync(firstRootDocumentId);
        var afterSecond = await ReadStampPairAsync(secondRootDocumentId);

        changedRows.Should().Be(4, "the statement changes two child rows for each of the two roots");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(2L, "two distinct affected roots must each receive exactly one content version");
        afterFirst.Owner.ContentLastModifiedAt.Should().BeAfter(beforeFirst.Owner.ContentLastModifiedAt);
        afterSecond.Owner.ContentLastModifiedAt.Should().BeAfter(beforeSecond.Owner.ContentLastModifiedAt);
        afterFirst.Owner.ContentVersion.Should().Be(afterFirst.DocumentVersion);
        afterSecond.Owner.ContentVersion.Should().Be(afterSecond.DocumentVersion);
        afterFirst
            .DocumentVersion.Should()
            .NotBe(
                afterSecond.DocumentVersion,
                "each root must pull a distinct nextval — a per-statement cache would collide"
            );
    }

    [Test]
    public async Task It_should_allocate_one_content_version_for_a_multi_row_child_delete()
    {
        var schoolDocumentId = await SeedSchoolWithAddressesAsync(schoolId: 150, addressCount: 3);
        await BackdateOwnerTimestampAsync(schoolDocumentId);
        var before = await ReadStampPairAsync(schoolDocumentId);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        var deletedRows = await _database.ExecuteNonQueryAsync(
            """
            DELETE FROM "edfi"."SchoolAddress"
            WHERE "School_DocumentId" = @schoolDocumentId;
            """,
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var after = await ReadStampPairAsync(schoolDocumentId);

        deletedRows.Should().Be(3, "the single statement must delete all three child rows");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(
                1L,
                "a multi-row child delete against one surviving root must allocate exactly one content version, not one per deleted row"
            );
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.Owner.ContentLastModifiedAt.Should().BeAfter(before.Owner.ContentLastModifiedAt);
        after
            .Owner.ContentVersion.Should()
            .Be(after.DocumentVersion, "the root mirror ContentVersion must equal dms.Document");
    }

    [Test]
    public async Task It_should_not_advance_the_root_watermark_past_the_tombstone_on_a_cascaded_root_delete()
    {
        // Seed the full descendant graph (child, nested-child, root _ext, collection-aligned _ext) so the
        // cascading root delete fires every non-root statement-level DELETE trigger under its
        // root-existence guard.
        var schoolDocumentId = await SeedSchoolWithFullDescendantGraphAsync(schoolId: 160, addressCount: 3);
        var beforeMaxChangeVersion = await ReadMaxChangeVersionAsync();

        // Delete the owning root. The row-level BEFORE-DELETE root trigger stamps the tombstone
        // ChangeVersion onto dms.Document; the row deletion then cascades to every descendant, and each
        // descendant AFTER-STATEMENT stamp trigger must observe the already-removed root and skip its stamp.
        await _database.ExecuteNonQueryAsync(
            """
            DELETE FROM "edfi"."School"
            WHERE "DocumentId" = @schoolDocumentId;
            """,
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId)
        );

        var afterMaxChangeVersion = await ReadMaxChangeVersionAsync();
        var documentContentVersion = await ReadDocumentContentVersionAsync(schoolDocumentId);
        var tombstoneChangeVersion = await ReadDeleteTombstoneChangeVersionAsync(schoolDocumentId);

        (await ReadSchoolRowCountAsync(schoolDocumentId))
            .Should()
            .Be(0L, "the cascading root delete must remove the root row");
        (afterMaxChangeVersion - beforeMaxChangeVersion)
            .Should()
            .Be(
                1L,
                "only the root tombstone may allocate a content version; the cascaded child/nested-child/_ext deletes must not"
            );
        documentContentVersion
            .Should()
            .Be(
                tombstoneChangeVersion,
                "the root ContentVersion must remain at the tombstone's ChangeVersion after the cascade"
            );
        documentContentVersion
            .Should()
            .Be(
                afterMaxChangeVersion,
                "no descendant delete may advance the visible watermark past the root tombstone's ChangeVersion"
            );
    }

    private async Task<long> SeedSchoolWithAddressesAsync(int schoolId, int addressCount)
    {
        var schoolDocumentId = await InsertDocumentAsync("Ed-Fi", "School");
        await InsertSchoolAsync(schoolDocumentId, schoolId);
        for (var ordinal = 1; ordinal <= addressCount; ordinal++)
        {
            await InsertSchoolAddressAsync(schoolDocumentId, ordinal, $"City-{schoolId}-{ordinal}");
        }
        return schoolDocumentId;
    }

    private async Task<long> SeedSchoolWithExtensionAddressesAsync(int schoolId, int addressCount)
    {
        var schoolDocumentId = await InsertDocumentAsync("Ed-Fi", "School");
        await InsertSchoolAsync(schoolDocumentId, schoolId);
        await InsertSchoolExtensionAsync(schoolDocumentId, $"Campus-{schoolId}");
        for (var ordinal = 1; ordinal <= addressCount; ordinal++)
        {
            var addressCollectionItemId = await InsertSchoolAddressAsync(
                schoolDocumentId,
                ordinal,
                $"City-{schoolId}-{ordinal}"
            );
            await InsertSchoolExtensionAddressAsync(
                addressCollectionItemId,
                schoolDocumentId,
                $"Zone-{schoolId}-{ordinal}"
            );
        }
        return schoolDocumentId;
    }

    private async Task<long> SeedSchoolWithFullDescendantGraphAsync(int schoolId, int addressCount)
    {
        var schoolDocumentId = await InsertDocumentAsync("Ed-Fi", "School");
        await InsertSchoolAsync(schoolDocumentId, schoolId);
        await InsertSchoolExtensionAsync(schoolDocumentId, $"Campus-{schoolId}");
        for (var ordinal = 1; ordinal <= addressCount; ordinal++)
        {
            var addressCollectionItemId = await InsertSchoolAddressAsync(
                schoolDocumentId,
                ordinal,
                $"City-{schoolId}-{ordinal}"
            );
            await InsertSchoolAddressPeriodAsync(
                addressCollectionItemId,
                schoolDocumentId,
                ordinal,
                $"Period-{schoolId}-{ordinal}"
            );
            await InsertSchoolExtensionAddressAsync(
                addressCollectionItemId,
                schoolDocumentId,
                $"Zone-{schoolId}-{ordinal}"
            );
        }
        return schoolDocumentId;
    }

    private async Task<short> GetResourceKeyIdAsync(string projectName, string resourceName)
    {
        return await _database.ExecuteScalarAsync<short>(
            """
            SELECT "ResourceKeyId"
            FROM "dms"."ResourceKey"
            WHERE "ProjectName" = @projectName
              AND "ResourceName" = @resourceName;
            """,
            new NpgsqlParameter("projectName", projectName),
            new NpgsqlParameter("resourceName", resourceName)
        );
    }

    private async Task<long> InsertDocumentAsync(string projectName, string resourceName)
    {
        var resourceKeyId = await GetResourceKeyIdAsync(projectName, resourceName);

        return await _database.ExecuteScalarAsync<long>(
            """
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId")
            VALUES (@documentUuid, @resourceKeyId)
            RETURNING "DocumentId";
            """,
            new NpgsqlParameter("documentUuid", Guid.NewGuid()),
            new NpgsqlParameter("resourceKeyId", resourceKeyId)
        );
    }

    private async Task InsertSchoolAsync(long documentId, int schoolId)
    {
        await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO "edfi"."School" ("DocumentId", "SchoolId")
            VALUES (@documentId, @schoolId);
            """,
            new NpgsqlParameter("documentId", documentId),
            new NpgsqlParameter("schoolId", schoolId)
        );
    }

    private async Task InsertSchoolExtensionAsync(long documentId, string campusCode)
    {
        await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO "sample"."SchoolExtension" ("DocumentId", "CampusCode")
            VALUES (@documentId, @campusCode);
            """,
            new NpgsqlParameter("documentId", documentId),
            new NpgsqlParameter("campusCode", campusCode)
        );
    }

    private async Task<long> InsertSchoolAddressAsync(long schoolDocumentId, int ordinal, string city)
    {
        return await _database.ExecuteScalarAsync<long>(
            """
            INSERT INTO "edfi"."SchoolAddress" ("Ordinal", "School_DocumentId", "City")
            VALUES (@ordinal, @schoolDocumentId, @city)
            RETURNING "CollectionItemId";
            """,
            new NpgsqlParameter("ordinal", ordinal),
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId),
            new NpgsqlParameter("city", city)
        );
    }

    private async Task InsertSchoolAddressPeriodAsync(
        long parentCollectionItemId,
        long schoolDocumentId,
        int ordinal,
        string periodName
    )
    {
        await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO "edfi"."SchoolAddressPeriod" ("Ordinal", "ParentCollectionItemId", "School_DocumentId", "PeriodName")
            VALUES (@ordinal, @parentCollectionItemId, @schoolDocumentId, @periodName);
            """,
            new NpgsqlParameter("ordinal", ordinal),
            new NpgsqlParameter("parentCollectionItemId", parentCollectionItemId),
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId),
            new NpgsqlParameter("periodName", periodName)
        );
    }

    private async Task InsertSchoolExtensionAddressAsync(
        long baseCollectionItemId,
        long schoolDocumentId,
        string zone
    )
    {
        await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO "sample"."SchoolExtensionAddress" ("BaseCollectionItemId", "School_DocumentId", "Zone")
            VALUES (@baseCollectionItemId, @schoolDocumentId, @zone);
            """,
            new NpgsqlParameter("baseCollectionItemId", baseCollectionItemId),
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId),
            new NpgsqlParameter("zone", zone)
        );
    }

    private async Task<long> ReadMaxChangeVersionAsync()
    {
        return await _database.ExecuteScalarAsync<long>("""SELECT "dms"."GetMaxChangeVersion"();""");
    }

    private async Task<long> ReadDocumentContentVersionAsync(long documentId)
    {
        return await _database.ExecuteScalarAsync<long>(
            """SELECT "ContentVersion" FROM "dms"."Document" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
    }

    private async Task<long> ReadDeleteTombstoneChangeVersionAsync(long documentId)
    {
        return await _database.ExecuteScalarAsync<long>(
            """
            SELECT tc."ChangeVersion"
            FROM "tracked_changes_edfi"."School" tc
            INNER JOIN "dms"."Document" d ON d."DocumentUuid" = tc."Id"
            WHERE d."DocumentId" = @documentId;
            """,
            new NpgsqlParameter("documentId", documentId)
        );
    }

    private async Task<long> ReadSchoolRowCountAsync(long documentId)
    {
        return await _database.ExecuteScalarAsync<long>(
            """SELECT COUNT(*) FROM "edfi"."School" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
    }

    private async Task<StampPair> ReadStampPairAsync(long documentId)
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT
                doc."ContentVersion" AS "DocumentContentVersion",
                school."ContentVersion" AS "OwnerContentVersion",
                school."ContentLastModifiedAt" AS "OwnerContentLastModifiedAt",
                school."ContentCreatedAt" AS "OwnerContentCreatedAt"
            FROM "dms"."Document" doc
            INNER JOIN "edfi"."School" school ON school."DocumentId" = doc."DocumentId"
            WHERE doc."DocumentId" = @documentId;
            """,
            new NpgsqlParameter("documentId", documentId)
        );
        var row = rows.Single();
        var requiredVersion = await _database.ExecuteScalarAsync<long>(
            """SELECT "RequiredContentVersion" FROM "dms"."DocumentProjectionWork" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
        requiredVersion.Should().Be(Convert.ToInt64(row["DocumentContentVersion"]));
        return new StampPair(
            Convert.ToInt64(row["DocumentContentVersion"]),
            new StampValues(
                Convert.ToInt64(row["OwnerContentVersion"]),
                Convert.ToDateTime(row["OwnerContentLastModifiedAt"]),
                Convert.ToDateTime(row["OwnerContentCreatedAt"])
            )
        );
    }

    private async Task SetOwnerCreatedAtSentinelAsync(long documentId)
    {
        // Stamp-only maintenance is excluded from representation stamping.
        await _database.ExecuteNonQueryAsync(
            """
            UPDATE "edfi"."School"
            SET "ContentCreatedAt" = @createdAt
            WHERE "DocumentId" = @documentId;
            """,
            new NpgsqlParameter("createdAt", CreatedAtSentinel),
            new NpgsqlParameter("documentId", documentId)
        );
    }

    private async Task BackdateOwnerTimestampAsync(long documentId)
    {
        await _database.ExecuteNonQueryAsync(
            """
            UPDATE "edfi"."School"
            SET "ContentLastModifiedAt" = '2000-01-01T00:00:00Z'
            WHERE "DocumentId" = @documentId;
            """,
            new NpgsqlParameter("documentId", documentId)
        );
    }

    private sealed record StampPair(long DocumentVersion, StampValues Owner);

    private sealed record StampValues(
        long ContentVersion,
        DateTime ContentLastModifiedAt,
        DateTime ContentCreatedAt
    );
}
