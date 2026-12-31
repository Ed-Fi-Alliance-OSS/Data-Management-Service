// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

[TestFixture]
[Category(MssqlCiShards.Shard4)]
public class Given_Mssql_CanonicalWriteObservation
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

    private MssqlGeneratedDdlTestDatabase _database = null!;
    private MssqlGeneratedDdlFixture _fixture = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore("SQL Server integration tests require a MssqlAdmin connection string.");
        }

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _database = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(_fixture.GeneratedDdl);
    }

    [SetUp]
    public async Task SetUp()
    {
        await _database.ResetAsync();
        await _database.ExecuteNonQueryAsync(
            "UPDATE [dms].[DocumentCacheState] SET [ProjectionLifecycleState] = 'Tracking';"
        );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_recognizes_the_generated_trigger_inventory_as_observable()
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();

        CanonicalWriteCapability capability = await MssqlCanonicalWriteCapabilityValidator.ValidateAsync(
            connection,
            _fixture.MappingSet.Model,
            CancellationToken.None
        );

        capability.IsAvailable.Should().BeTrue();
        capability.Reason.Should().BeNull();
    }

    [TestCase("TR_SchoolAddress_Stamp")]
    [TestCase("TR_School_Stamp")]
    public async Task It_rejects_a_trigger_that_does_not_fire_for_every_event(string trigger)
    {
        const string Events = "AFTER INSERT, UPDATE, DELETE";

        string definition = await _database.ExecuteScalarAsync<string>(
            "SELECT OBJECT_DEFINITION(OBJECT_ID(@trigger));",
            new SqlParameter("@trigger", $"edfi.{trigger}")
        );
        definition.Should().Contain(Events);

        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "BEGIN TRANSACTION;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"DROP TRIGGER [edfi].[{trigger}]; EXEC sp_executesql @definition;";
        command.Parameters.AddWithValue("@definition", definition.Replace(Events, "AFTER INSERT, UPDATE"));
        await command.ExecuteNonQueryAsync();

        CanonicalWriteCapability capability = await MssqlCanonicalWriteCapabilityValidator.ValidateAsync(
            connection,
            _fixture.MappingSet.Model,
            CancellationToken.None
        );
        command.Parameters.Clear();
        command.CommandText = "ROLLBACK;";
        await command.ExecuteNonQueryAsync();

        capability.IsAvailable.Should().BeFalse();
        capability.Reason.Should().Be(CanonicalWriteUnavailableReason.InvalidDefinition);
    }

    private async Task<long> SeedSchoolWithAddressAsync(int schoolId = 1017)
    {
        short resourceKeyId = await _database.ExecuteScalarAsync<short>(
            "SELECT [ResourceKeyId] FROM [dms].[ResourceKey] WHERE [ProjectName] = 'Ed-Fi' AND [ResourceName] = 'School';"
        );
        long documentId = await _database.ExecuteScalarAsync<long>(
            """
            DECLARE @Inserted TABLE ([DocumentId] bigint);
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            OUTPUT INSERTED.[DocumentId] INTO @Inserted ([DocumentId])
            VALUES (@documentUuid, @resourceKeyId);
            SELECT TOP (1) [DocumentId] FROM @Inserted;
            """,
            new SqlParameter("@documentUuid", Guid.NewGuid()),
            new SqlParameter("@resourceKeyId", resourceKeyId)
        );
        await _database.ExecuteNonQueryAsync(
            "INSERT INTO [edfi].[School] ([DocumentId], [SchoolId]) VALUES (@documentId, @schoolId);",
            new SqlParameter("@schoolId", schoolId),
            new SqlParameter("@documentId", documentId)
        );
        long collectionItemId = await _database.ExecuteScalarAsync<long>(
            """
            DECLARE @Inserted TABLE ([CollectionItemId] bigint);
            INSERT INTO [edfi].[SchoolAddress] ([Ordinal], [School_DocumentId], [City])
            OUTPUT INSERTED.[CollectionItemId] INTO @Inserted ([CollectionItemId])
            VALUES (1, @documentId, 'San Jose');
            SELECT TOP (1) [CollectionItemId] FROM @Inserted;
            """,
            new SqlParameter("@documentId", documentId)
        );
        await _database.ExecuteNonQueryAsync(
            "INSERT INTO [edfi].[SchoolAddressPeriod] ([Ordinal], [ParentCollectionItemId], [School_DocumentId], [PeriodName]) VALUES (1, @collectionItemId, @documentId, 'Original');",
            new SqlParameter("@collectionItemId", collectionItemId),
            new SqlParameter("@documentId", documentId)
        );
        return documentId;
    }

    [TestCase(false, 0L)]
    [TestCase(true, 1L)]
    public async Task It_counts_real_trigger_deltas_without_a_result_set(
        bool changeIdentity,
        long expectedHistory
    )
    {
        long schoolDocumentId = await SeedSchoolWithAddressAsync();
        long historyBefore = await _database.ExecuteScalarAsync<long>(
            "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];"
        );
        await using SqlConnection connection = new(_database.ConnectionString);
        await connection.OpenAsync();

        await using MssqlCanonicalWriteCountObserver observer =
            await MssqlCanonicalWriteCountObserver.PrepareAsync(
                connection,
                new CanonicalWriteContext(
                    new QualifiedResourceName("Ed-Fi", "School"),
                    CanonicalWriteOperation.Put,
                    _fixture.MappingSet,
                    null
                ),
                new CanonicalWriteCapability(true, null),
                new SqlClientPoolClearing(),
                new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
                CancellationToken.None
            );

        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new RelationalWriteSession(
            connection,
            transaction,
            canonicalWriteCountObserver: observer
        );
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await using (SqlCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = changeIdentity
                ? """
                    UPDATE [edfi].[School]
                    SET [SchoolId] = [SchoolId] + 1
                    WHERE [DocumentId] = @schoolDocumentId;
                    """
                : """
                    UPDATE [edfi].[SchoolAddress]
                    SET [City] = [City] + '-observed'
                    WHERE [School_DocumentId] = @schoolDocumentId;
                    """;
            command.Parameters.AddWithValue("@schoolDocumentId", schoolDocumentId);
            await using SqlDataReader reader = await command.ExecuteReaderAsync();
            do
            {
                reader.FieldCount.Should().Be(0, "trigger telemetry must not add a result set");
                (await reader.ReadAsync()).Should().BeFalse();
            } while (await reader.NextResultAsync());
            await reader.CloseAsync();
            reader.RecordsAffected.Should().Be(1);
        }

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(1, expectedHistory));
        result.Reason.Should().BeNull();
        await using (SqlCommand history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText = "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];";
            long historyAfter = (long)(await history.ExecuteScalarAsync())!;
            (historyAfter - historyBefore).Should().Be(expectedHistory);
        }
        await transaction.RollbackAsync();
    }

    [Test]
    public async Task It_acknowledges_an_applied_update_that_changes_no_stored_value_with_zero_counts()
    {
        long schoolDocumentId = await SeedSchoolWithAddressAsync();
        await using SqlConnection connection = new(_database.ConnectionString);
        await connection.OpenAsync();

        await using MssqlCanonicalWriteCountObserver observer =
            await MssqlCanonicalWriteCountObserver.PrepareAsync(
                connection,
                new CanonicalWriteContext(
                    new QualifiedResourceName("Ed-Fi", "School"),
                    CanonicalWriteOperation.Put,
                    _fixture.MappingSet,
                    null
                ),
                new CanonicalWriteCapability(true, null),
                new SqlClientPoolClearing(),
                new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
                CancellationToken.None
            );

        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new RelationalWriteSession(
            connection,
            transaction,
            canonicalWriteCountObserver: observer
        );
        session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await using (SqlCommand command = connection.CreateCommand())
        {
            // The statement touches the row, so the trigger fires, but no stored value differs.
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE [edfi].[SchoolAddress]
                SET [City] = [City]
                WHERE [School_DocumentId] = @schoolDocumentId;
                """;
            command.Parameters.AddWithValue("@schoolDocumentId", schoolDocumentId);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(0, 0));
        result.Reason.Should().BeNull();
        await transaction.RollbackAsync();
    }

    [TestCase(16, true)]
    [TestCase(20, false)]
    public async Task It_retires_only_reusable_sessions_when_cleanup_faults_before_state_changes(
        byte severity,
        bool shouldClearPool
    )
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var poolClearing = new RecordingPoolClearing();
        int calls = 0;
        var observer = await MssqlCanonicalWriteCountObserver.PrepareAsync(
            connection,
            new CanonicalWriteContext(
                new QualifiedResourceName("Ed-Fi", "School"),
                CanonicalWriteOperation.Put,
                _fixture.MappingSet,
                null
            ),
            new CanonicalWriteCapability(true, null),
            poolClearing,
            new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
            CancellationToken.None,
            executeNonQueryAsync: (_, _) =>
                ++calls == 1
                    ? Task.FromResult(0)
                    : Task.FromException<int>(SqlExceptionTestFactory.Create(16, severity))
        );

        await observer.DisposeAsync();
#pragma warning disable S3966 // Repeated disposal verifies cleanup is idempotent.
        await observer.DisposeAsync();
#pragma warning restore S3966

        connection.State.Should().Be(ConnectionState.Open, "the deferred close has not run");
        calls.Should().Be(2);
        if (shouldClearPool)
        {
            poolClearing.ClearedConnections.Should().ContainSingle().Which.Should().BeSameAs(connection);
        }
        else
        {
            poolClearing.ClearedConnections.Should().BeEmpty();
        }
        poolClearing.ClearedConnectionStrings.Should().BeEmpty();
    }

    [TestCase(16, 16, false)]
    [TestCase(20, 16, true)]
    [TestCase(16, 20, true)]
    public async Task It_preserves_setup_errors_when_setup_or_cleanup_discards_the_session(
        byte setupSeverity,
        byte cleanupSeverity,
        bool shouldThrow
    )
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        var poolClearing = new RecordingPoolClearing();
        SqlException setupFailure = SqlExceptionTestFactory.Create(16, setupSeverity);
        SqlException cleanupFailure = SqlExceptionTestFactory.Create(16, cleanupSeverity);
        int calls = 0;
        Task<MssqlCanonicalWriteCountObserver> PrepareAsync() =>
            MssqlCanonicalWriteCountObserver.PrepareAsync(
                connection,
                new CanonicalWriteContext(
                    new QualifiedResourceName("Ed-Fi", "School"),
                    CanonicalWriteOperation.Put,
                    _fixture.MappingSet,
                    null
                ),
                new CanonicalWriteCapability(true, null),
                poolClearing,
                new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
                CancellationToken.None,
                executeNonQueryAsync: (_, _) =>
                    Task.FromException<int>(++calls == 1 ? setupFailure : cleanupFailure)
            );

        if (shouldThrow)
        {
            Func<Task> prepare = async () => await PrepareAsync();
            (await prepare.Should().ThrowAsync<SqlException>()).Which.Should().BeSameAs(setupFailure);
        }
        else
        {
            await using var observer = await PrepareAsync();
            poolClearing.ClearedConnections.Should().ContainSingle().Which.Should().BeSameAs(connection);
        }
        connection.State.Should().Be(ConnectionState.Open, "the deferred close has not run");
        calls.Should().Be(setupSeverity >= 20 ? 1 : 2);
        if (shouldThrow)
        {
            poolClearing.ClearedConnections.Should().BeEmpty();
        }
        poolClearing.ClearedConnectionStrings.Should().BeEmpty();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_a_terminated_sessions_pool_and_original_setup_failure(bool failSetup)
    {
        var settings = new SqlConnectionStringBuilder(_database.ConnectionString) { ConnectRetryCount = 0 };
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        var poolClearing = new RecordingPoolClearing();
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("Ed-Fi", "School"),
            CanonicalWriteOperation.Put,
            _fixture.MappingSet,
            null
        );
        Task<MssqlCanonicalWriteCountObserver> PrepareAsync() =>
            MssqlCanonicalWriteCountObserver.PrepareAsync(
                connection,
                context,
                new CanonicalWriteCapability(true, null),
                poolClearing,
                new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
                CancellationToken.None
            );
        MssqlCanonicalWriteCountObserver? observer = failSetup ? null : await PrepareAsync();
        try
        {
            // KILL completes on a separate session before the observer's next command. No sleeps or
            // polling are needed, and the victim remains leased while disposal discovers the failure.
            await using var control = new SqlConnection(_database.ConnectionString);
            await control.OpenAsync();
            await using var kill = control.CreateCommand();
            kill.CommandText = $"KILL {connection.ServerProcessId};";
            await kill.ExecuteNonQueryAsync();

            if (failSetup)
            {
                Func<Task> prepare = async () => await PrepareAsync();
                await prepare.Should().ThrowAsync<SqlException>();
            }
        }
        finally
        {
            if (observer is not null)
            {
                await observer.DisposeAsync();
            }
        }
        poolClearing.ClearedConnections.Should().BeEmpty();
        poolClearing.ClearedConnectionStrings.Should().BeEmpty();
    }

    [Test]
    public async Task It_clears_the_live_connections_exact_pool_when_disarming_fails()
    {
        var settings = new SqlConnectionStringBuilder(_database.ConnectionString)
        {
            PersistSecurityInfo = false,
        };
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        if (!settings.IntegratedSecurity && !string.IsNullOrEmpty(settings.Password))
        {
            new SqlConnectionStringBuilder(connection.ConnectionString).Password.Should().BeEmpty();
        }
        var poolClearing = new RecordingPoolClearing();
        var observer = await MssqlCanonicalWriteCountObserver.PrepareAsync(
            connection,
            new CanonicalWriteContext(
                new QualifiedResourceName("Ed-Fi", "School"),
                CanonicalWriteOperation.Put,
                _fixture.MappingSet,
                null
            ),
            new CanonicalWriteCapability(true, null),
            poolClearing,
            new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
            CancellationToken.None
        );

        // An open local transaction makes a command without its transaction fail. Keep the
        // connection open so clearing happens before it could return to its pool.
        await using var transaction = await connection.BeginTransactionAsync();
        await observer.DisposeAsync();

        poolClearing.ClearedConnections.Should().ContainSingle().Which.Should().BeSameAs(connection);
        poolClearing.ClearedConnectionStrings.Should().BeEmpty();
        await transaction.RollbackAsync();
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task It_publishes_only_committed_counts_through_the_factory_and_capability_validator(
        bool commit,
        bool delete
    )
    {
        long documentId = await SeedSchoolWithAddressAsync();
        long historyBefore = await _database.ExecuteScalarAsync<long>(
            "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];"
        );
        using var meter = new Meter("canonical-write-sqlserver-factory-test");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter == meter)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        var counts = new List<(string Instrument, long Value)>();
        var sizes = new List<long>();
        var durations = new List<double>();
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, _, _) =>
            {
                if (instrument.Name == CanonicalWriteTelemetry.StampUpdatesPerTransactionName)
                {
                    sizes.Add(value);
                }
                else
                {
                    counts.Add((instrument.Name, value));
                }
            }
        );
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => durations.Add(value));
        listener.Start();
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        var selection = new DataStoreSelection();
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary(_database.ConnectionString));
        var factory = new MssqlRelationalWriteSessionFactory(
            async cancellationToken =>
            {
                var connection = new SqlConnection(_database.ConnectionString);
                await connection.OpenAsync(cancellationToken);
                return connection;
            },
            IsolationLevel.ReadCommitted,
            selection,
            telemetry: telemetry
        );
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("Ed-Fi", "School"),
            delete ? CanonicalWriteOperation.Delete : CanonicalWriteOperation.Put,
            _fixture.MappingSet,
            null
        );

        await using (IRelationalWriteSession session = await factory.CreateAsync(context))
        {
            await using (
                DbCommand command = session.CreateCommand(
                    new RelationalCommand(
                        delete
                            ? "DELETE FROM [edfi].[School] WHERE [DocumentId] = @documentId;"
                            : "UPDATE [edfi].[School] SET [SchoolId] = [SchoolId] + 1 WHERE [DocumentId] = @documentId;",
                        [new RelationalParameter("documentId", documentId)]
                    )
                )
            )
            {
                (await command.ExecuteNonQueryAsync()).Should().Be(1);
            }
            if (delete)
            {
                // The resource trigger must emit its tombstone while Document still exists.
                await using DbCommand command = session.CreateCommand(
                    new RelationalCommand(
                        "DELETE FROM [dms].[Document] WHERE [DocumentId] = @documentId;",
                        [new RelationalParameter("documentId", documentId)]
                    )
                );
                (await command.ExecuteNonQueryAsync()).Should().Be(1);
            }
            session.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
            counts.Should().BeEmpty("counts must wait for commit acknowledgement");
            sizes.Should().BeEmpty("attempt size must wait for commit acknowledgement");
            if (commit)
            {
                await session.CommitAsync();
                counts
                    .Should()
                    .Equal(
                        (CanonicalWriteTelemetry.StampUpdatesName, 1L),
                        (CanonicalWriteTelemetry.HistoryInsertsName, 1L)
                    );
                sizes.Should().Equal(1L);
            }
            else
            {
                await session.RollbackAsync();
                counts.Should().BeEmpty();
                sizes.Should().BeEmpty();
            }
        }

        durations.Should().ContainSingle();
        long historyAfter = await _database.ExecuteScalarAsync<long>(
            "SELECT COUNT_BIG(*) FROM [tracked_changes_edfi].[School];"
        );
        (historyAfter - historyBefore).Should().Be(commit ? 1L : 0L);
        if (delete)
        {
            foreach (
                string table in new[]
                {
                    "[dms].[Document]",
                    "[edfi].[School]",
                    "[edfi].[SchoolAddress]",
                    "[edfi].[SchoolAddressPeriod]",
                }
            )
            {
                (await _database.ExecuteScalarAsync<long>($"SELECT COUNT_BIG(*) FROM {table};"))
                    .Should()
                    .Be(commit ? 0L : 1L, "the graph is removed only by a committed canonical DELETE");
            }
        }
    }

    private sealed class RecordingPoolClearing : ISqlServerPoolClearing
    {
        public List<SqlConnection> ClearedConnections { get; } = [];
        public List<string> ClearedConnectionStrings { get; } = [];

        public void ClearPool(string effectiveConnectionString)
        {
            ClearedConnectionStrings.Add(effectiveConnectionString);
            new SqlClientPoolClearing().ClearPool(effectiveConnectionString);
        }

        public void ClearPool(SqlConnection connection)
        {
            ClearedConnections.Add(connection);
            SqlConnection.ClearPool(connection);
        }
    }
}
