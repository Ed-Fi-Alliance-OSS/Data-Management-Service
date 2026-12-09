// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Backend;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// The target each first-phase attempt locked: its <c>DocumentId</c>, or <see langword="null"/> when the
/// capture found none and the attempt took the create path. The repository retries a write once, so every
/// attempt is kept in order.
/// </summary>
internal sealed class FirstPhaseLockedTargetRecorder
{
    private readonly ConcurrentQueue<long?> _lockedTargetDocumentIds = new();

    public IReadOnlyList<long?> LockedTargetDocumentIds => [.. _lockedTargetDocumentIds];

    public void Record(long? lockedTargetDocumentId) =>
        _lockedTargetDocumentIds.Enqueue(lockedTargetDocumentId);
}

/// <summary>
/// Runs the production first phase and records the target its capture locked, so a test can assert which
/// document the capture selected apart from how the write then ended.
/// </summary>
internal sealed class LockedTargetRecordingWriteFirstPhase(
    IRelationalWriteFirstPhase inner,
    FirstPhaseLockedTargetRecorder recorder
) : IRelationalWriteFirstPhase
{
    public async Task<RelationalWriteFirstPhaseResolution> ResolveAsync(
        RelationalWriteExecutorInput input,
        IRelationalWriteSession writeSession,
        CancellationToken cancellationToken = default
    )
    {
        var resolution = await inner.ResolveAsync(input, writeSession, cancellationToken);

        if (resolution.Outcome is { } outcome)
        {
            recorder.Record(outcome.LockedTarget?.DocumentId);
        }

        return resolution;
    }
}

internal static class MssqlReadCommittedSnapshotDatabase
{
    /// <summary>
    /// Provisions a dedicated database, never the shared baseline cache, and turns read committed snapshot
    /// isolation on, as DMS provisioning does for the SQL Server databases it creates; the capture's one
    /// snapshot read is defined under it. No other fixture sees the setting. If turning it on fails, the
    /// database is dropped before the failure propagates, as the provisioner does when its own setup fails.
    /// </summary>
    public static async Task<MssqlGeneratedDdlTestDatabase> CreateProvisionedAsync(
        MssqlGeneratedDdlFixture fixture
    )
    {
        var database = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);

        try
        {
            SqlConnection.ClearAllPools();
            await MssqlTestDatabaseHelper.ExecuteAdminNonQueryAsync(
                $"""
                ALTER DATABASE {MssqlTestDatabaseHelper.QuoteIdentifier(database.DatabaseName)}
                SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
                """
            );
            SqlConnection.ClearAllPools();

            (
                await database.ExecuteScalarAsync<bool>(
                    "SELECT [is_read_committed_snapshot_on] FROM [sys].[databases] WHERE [database_id] = DB_ID();"
                )
            )
                .Should()
                .BeTrue();

            return database;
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
}

file static class PostNaturalKeyCaptureConcurrencyTestSupport
{
    // Bounds every coordination wait, so a request that faults or blocks fails the test instead of hanging
    // the shard.
    public static readonly TimeSpan CoordinationTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The write path with the production first phase wrapped by the locked-target recorder, and the
    /// provider's session factory wrapped by the command recorder and, when a coordinator is given, by the
    /// gate that holds the first write session.
    /// </summary>
    public static ServiceProvider CreateServiceProvider(ConcurrentPostCreateRaceCoordinator? raceCoordinator)
    {
        ServiceCollection services = [];

        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<IDataStoreSelection, DataStoreSelection>();
        services.Configure<DatabaseOptions>(options => options.IsolationLevel = IsolationLevel.ReadCommitted);
        services.AddTestReadableProfileProjector();
        services.AddScoped<RelationalDocumentStoreRepository>();
        services.AddSingleton<RelationalWriteSessionCommandRecorder>();
        services.AddSingleton<FirstPhaseLockedTargetRecorder>();
        services.AddMssqlBackendIntegrationTestServices();

        services.AddScoped<IRelationalWriteSessionFactory>(serviceProvider =>
        {
            IRelationalWriteSessionFactory factory =
                ActivatorUtilities.CreateInstance<MssqlRelationalWriteSessionFactory>(serviceProvider);

            if (raceCoordinator is not null)
            {
                factory = new GatedFirstWriteSessionFactory(factory, raceCoordinator);
            }

            return new RecordingRelationalWriteSessionFactory(
                factory,
                serviceProvider.GetRequiredService<RelationalWriteSessionCommandRecorder>()
            );
        });

        // DefaultRelationalWriteExecutor takes this as its optional first phase.
        services.AddScoped<IRelationalWriteFirstPhase>(
            serviceProvider => new LockedTargetRecordingWriteFirstPhase(
                ActivatorUtilities.CreateInstance<CompositeRelationalWriteFirstPhase>(serviceProvider),
                serviceProvider.GetRequiredService<FirstPhaseLockedTargetRecorder>()
            )
        );

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
    }

    public static async Task<UpsertResult> UpsertAsync(
        ServiceProvider serviceProvider,
        MssqlGeneratedDdlTestDatabase database,
        UpsertRequest request
    )
    {
        await using var scope = serviceProvider.CreateAsyncScope();

        scope
            .ServiceProvider.GetRequiredService<IDataStoreSelection>()
            .SetSelectedDataStore(
                new DataStore(
                    Id: 1,
                    DataStoreType: "test",
                    Name: "MssqlPostNaturalKeyCaptureConcurrency",
                    ConnectionString: database.ConnectionString,
                    RouteContext: []
                )
            );

        return await scope
            .ServiceProvider.GetRequiredService<RelationalDocumentStoreRepository>()
            .UpsertDocument(request);
    }

    public static UpsertRequest CreateUpsertRequest(
        MappingSet mappingSet,
        ResourceInfo resourceInfo,
        DocumentInfo documentInfo,
        string requestBodyJson,
        DocumentUuid documentUuid
    ) =>
        new(
            ResourceInfo: resourceInfo,
            DocumentInfo: documentInfo,
            MappingSet: mappingSet,
            EdfiDoc: JsonNode.Parse(requestBodyJson)!,
            Headers: [],
            TraceId: new TraceId($"mssql-post-natural-key-capture-{documentUuid.Value}"),
            DocumentUuid: documentUuid
        )
        {
            ActionAuthorization =
                UpsertActionAuthorizationTestSupport.NoFurtherAuthorizationRequiredForCreateAndUpdate,
        };

    /// <summary>
    /// Starts <paramref name="gatedPost"/>, which the coordinator holds at its write session before its first
    /// phase runs, then runs <paramref name="whileHeld"/>, releases it, runs <paramref name="afterRelease"/>
    /// and returns its result. Every wait is bounded, and the gate is released however the choreography ends.
    /// </summary>
    public static async Task<UpsertResult> RunGatedPostAsync(
        ConcurrentPostCreateRaceCoordinator coordinator,
        Func<Task<UpsertResult>> gatedPost,
        Func<Task> whileHeld,
        Func<Task<UpsertResult>, Task>? afterRelease = null
    )
    {
        var gatedTask = gatedPost();

        try
        {
            using (var readinessTimeout = new CancellationTokenSource(CoordinationTimeout))
            {
                var readiness = coordinator.WaitUntilFirstWriteSessionIsPendingAsync(readinessTimeout.Token);

                if (await Task.WhenAny(readiness, gatedTask) == gatedTask)
                {
                    await gatedTask;
                    throw new InvalidOperationException("The gated POST completed before reaching the gate.");
                }

                await readiness;
            }

            await whileHeld();
            coordinator.ReleaseFirstWriteSession();

            if (afterRelease is not null)
            {
                await afterRelease(gatedTask);
            }

            return await gatedTask.WaitAsync(CoordinationTimeout);
        }
        finally
        {
            coordinator.ReleaseFirstWriteSession();

            if (!gatedTask.IsCompleted)
            {
                try
                {
                    await gatedTask.WaitAsync(CoordinationTimeout);
                }
                catch
                {
                    // The choreography's own failure is the reported error; this only drains the request.
                }
            }
        }
    }

    public static async Task<long> ReadDocumentIdAsync(
        MssqlGeneratedDdlTestDatabase database,
        Guid documentUuid
    ) =>
        await database.ExecuteScalarAsync<long>(
            "SELECT [DocumentId] FROM [dms].[Document] WHERE [DocumentUuid] = @documentUuid;",
            new SqlParameter("@documentUuid", documentUuid)
        );

    public static async Task<long> ReadContentVersionAsync(
        MssqlGeneratedDdlTestDatabase database,
        long documentId
    ) =>
        await database.ExecuteScalarAsync<long>(
            "SELECT [ContentVersion] FROM [dms].[Document] WHERE [DocumentId] = @documentId;",
            new SqlParameter("@documentId", documentId)
        );

    public static async Task<long> ReadDocumentCountAsync(MssqlGeneratedDdlTestDatabase database) =>
        await database.ExecuteScalarAsync<long>("SELECT COUNT_BIG(*) FROM [dms].[Document];");
}

[TestFixture]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard2)]
public class Given_A_Mssql_Relational_Post_With_A_Reference_Natural_Key
{
    private const string FixtureRelativePath =
        "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/small/identity-references";

    private static readonly BaseResourceInfo StudentReferenceResourceInfo = new(
        new ProjectName("Ed-Fi"),
        new ResourceName("Student"),
        false
    );

    private static readonly ResourceInfo StudentResourceInfo = new(
        ProjectName: new ProjectName("Ed-Fi"),
        ResourceName: new ResourceName("Student"),
        IsDescriptor: false,
        ResourceVersion: new SemVer("1.0.0"),
        AllowIdentityUpdates: true
    );

    private static readonly ResourceInfo ResourceAResourceInfo = new(
        ProjectName: new ProjectName("Ed-Fi"),
        ResourceName: new ResourceName("ResourceA"),
        IsDescriptor: false,
        ResourceVersion: new SemVer("1.0.0"),
        AllowIdentityUpdates: false
    );

    private MappingSet _mappingSet = null!;
    private MssqlGeneratedDdlTestDatabase _database = null!;
    private ServiceProvider _seedServiceProvider = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        var fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _mappingSet = fixture.MappingSet;
        _database = await MssqlReadCommittedSnapshotDatabase.CreateProvisionedAsync(fixture);
        _seedServiceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            raceCoordinator: null
        );
    }

    [SetUp]
    public Task SetUp() => _database.ResetAsync();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_seedServiceProvider is not null)
        {
            await _seedServiceProvider.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_converts_a_stale_create_candidate_into_post_as_update_with_the_winners_uuid()
    {
        await SeedStudentAsync("RACE-K1");
        var winnerUuid = NewUuid();
        var staleCandidateUuid = NewUuid();
        var coordinator = new ConcurrentPostCreateRaceCoordinator();
        await using var serviceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            coordinator
        );
        UpsertResult winnerResult = null!;

        var staleCandidateResult = await PostNaturalKeyCaptureConcurrencyTestSupport.RunGatedPostAsync(
            coordinator,
            () => PostResourceAAsync(serviceProvider, "RACE-A", "RACE-K1", staleCandidateUuid),
            whileHeld: async () =>
                winnerResult = await PostResourceAAsync(serviceProvider, "RACE-A", "RACE-K1", winnerUuid)
        );

        winnerResult
            .Should()
            .BeOfType<UpsertResult.InsertSuccess>()
            .Which.NewDocumentUuid.Should()
            .Be(winnerUuid);
        staleCandidateResult
            .Should()
            .BeOfType<UpsertResult.UpdateSuccess>()
            .Which.ExistingDocumentUuid.Should()
            .Be(winnerUuid);
        (await ReadResourceACountAsync()).Should().Be(1);
        (
            await _database.ExecuteScalarAsync<long>(
                "SELECT COUNT_BIG(*) FROM [dms].[Document] WHERE [DocumentUuid] = @documentUuid;",
                new SqlParameter("@documentUuid", staleCandidateUuid.Value)
            )
        )
            .Should()
            .Be(0);
    }

    [Test]
    public async Task It_creates_a_new_document_in_two_commands()
    {
        await SeedStudentAsync("CREATE-K1");
        await using var serviceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            raceCoordinator: null
        );
        var documentUuid = NewUuid();

        var result = await PostResourceAAsync(serviceProvider, "CREATE-A", "CREATE-K1", documentUuid);

        result
            .Should()
            .BeOfType<UpsertResult.InsertSuccess>()
            .Which.NewDocumentUuid.Should()
            .Be(documentUuid);
        // The first phase, capture included, then the DML command.
        serviceProvider
            .GetRequiredService<RelationalWriteSessionCommandRecorder>()
            .ShouldHaveCommandCount(2);
    }

    [Test]
    public async Task It_finds_the_existing_document_among_many_of_the_same_student()
    {
        const int LoadedCount = 50_000;
        var studentDocumentId = await SeedStudentAsync("LOAD-K1");
        await LoadResourceARowsAsync(studentDocumentId, "LOAD-K1", LoadedCount);
        var existingUuid = await _database.ExecuteScalarAsync<Guid>(
            """
            SELECT d.[DocumentUuid]
            FROM [edfi].[ResourceA] r
            INNER JOIN [dms].[Document] d ON d.[DocumentId] = r.[DocumentId]
            WHERE r.[ResourceAId] = N'LOAD-25000';
            """
        );
        await using var serviceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            raceCoordinator: null
        );

        var existingResult = await PostResourceAAsync(serviceProvider, "LOAD-25000", "LOAD-K1", NewUuid());
        var newUuid = NewUuid();
        var newResult = await PostResourceAAsync(serviceProvider, "LOAD-NEW", "LOAD-K1", newUuid);

        existingResult
            .Should()
            .BeOfType<UpsertResult.UpdateSuccess>()
            .Which.ExistingDocumentUuid.Value.Should()
            .Be(existingUuid);
        newResult.Should().BeOfType<UpsertResult.InsertSuccess>().Which.NewDocumentUuid.Should().Be(newUuid);
        (await ReadResourceACountAsync()).Should().Be(LoadedCount + 1);
    }

    [Test]
    public async Task It_updates_the_dependent_that_holds_the_key_after_a_committed_move()
    {
        var keyMove = await SeedKeyMoveAsync("MOVE1");
        var coordinator = new ConcurrentPostCreateRaceCoordinator();
        await using var serviceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            coordinator
        );
        long documentCountBeforePost = 0;
        long a1ContentVersionBeforePost = 0;

        var result = await PostNaturalKeyCaptureConcurrencyTestSupport.RunGatedPostAsync(
            coordinator,
            () => PostResourceAAsync(serviceProvider, keyMove.ResourceAId, keyMove.K1, NewUuid()),
            whileHeld: async () =>
            {
                await using var session2 = new SqlConnection(_database.ConnectionString);
                await session2.OpenAsync();
                await using var transaction = (SqlTransaction)await session2.BeginTransactionAsync();
                await MoveKeyAsync(session2, transaction, keyMove);
                await transaction.CommitAsync();

                documentCountBeforePost =
                    await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentCountAsync(_database);
                a1ContentVersionBeforePost =
                    await PostNaturalKeyCaptureConcurrencyTestSupport.ReadContentVersionAsync(
                        _database,
                        keyMove.A1DocumentId
                    );
            }
        );

        serviceProvider
            .GetRequiredService<FirstPhaseLockedTargetRecorder>()
            .LockedTargetDocumentIds.Should()
            .Equal(keyMove.A2DocumentId);
        result
            .Should()
            .BeOfType<UpsertResult.UpdateSuccess>()
            .Which.ExistingDocumentUuid.Should()
            .Be(keyMove.A2Uuid);
        (
            await PostNaturalKeyCaptureConcurrencyTestSupport.ReadContentVersionAsync(
                _database,
                keyMove.A1DocumentId
            )
        )
            .Should()
            .Be(a1ContentVersionBeforePost);
        (await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentCountAsync(_database))
            .Should()
            .Be(documentCountBeforePost);
    }

    [Test]
    public async Task It_locks_the_dependent_that_held_the_key_when_the_move_is_uncommitted_as_the_capture_starts()
    {
        var keyMove = await SeedKeyMoveAsync("MOVE3");
        var coordinator = new ConcurrentPostCreateRaceCoordinator();
        await using var serviceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            coordinator
        );
        await using var session2 = new SqlConnection(_database.ConnectionString);
        await session2.OpenAsync();
        await using var transaction = (SqlTransaction)await session2.BeginTransactionAsync();
        long documentCountBeforePost =
            await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentCountAsync(_database);
        long a1ContentVersionAfterMove = 0;
        long a2ContentVersionAfterMove = 0;

        var result = await PostNaturalKeyCaptureConcurrencyTestSupport.RunGatedPostAsync(
            coordinator,
            () => PostResourceAAsync(serviceProvider, keyMove.ResourceAId, keyMove.K1, NewUuid()),
            whileHeld: async () =>
            {
                try
                {
                    await MoveKeyAsync(session2, transaction, keyMove);
                    a1ContentVersionAfterMove = await ReadContentVersionInSessionAsync(
                        session2,
                        transaction,
                        keyMove.A1DocumentId
                    );
                    a2ContentVersionAfterMove = await ReadContentVersionInSessionAsync(
                        session2,
                        transaction,
                        keyMove.A2DocumentId
                    );
                }
                catch
                {
                    // Release the move's locks, so the helper's drain does not wait on them.
                    await transaction.RollbackAsync();
                    throw;
                }
            },
            afterRelease: async postTask =>
            {
                try
                {
                    var session2Spid = await ReadSessionIdAsync(session2, transaction);
                    await WaitUntilBlockedInsideTheCaptureAsync(session2Spid, postTask);
                }
                catch
                {
                    // Release the POST this session blocks, so the helper's drain does not wait on our own lock.
                    await transaction.RollbackAsync();
                    throw;
                }

                await transaction.CommitAsync();
            }
        );

        // The capture read its snapshot, where K1 still named S1, then waited for A1's document lock: it
        // selects A1, whose key the committed move has since changed. The inline predicate selected A1 as
        // well; the test pins the outcome.
        serviceProvider
            .GetRequiredService<FirstPhaseLockedTargetRecorder>()
            .LockedTargetDocumentIds.Should()
            .Equal(keyMove.A1DocumentId);
        // The request's K1 now resolves to S2, so writing it to A1 would change A1's identity.
        result.Should().BeOfType<UpsertResult.UpsertFailureImmutableIdentity>();
        // Nothing changed after the move: neither dependent was restamped and no document was created.
        (
            await PostNaturalKeyCaptureConcurrencyTestSupport.ReadContentVersionAsync(
                _database,
                keyMove.A1DocumentId
            )
        )
            .Should()
            .Be(a1ContentVersionAfterMove);
        (
            await PostNaturalKeyCaptureConcurrencyTestSupport.ReadContentVersionAsync(
                _database,
                keyMove.A2DocumentId
            )
        )
            .Should()
            .Be(a2ContentVersionAfterMove);
        (await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentCountAsync(_database))
            .Should()
            .Be(documentCountBeforePost);
    }

    private static DocumentUuid NewUuid() => new(Guid.NewGuid());

    private Task<UpsertResult> PostResourceAAsync(
        ServiceProvider serviceProvider,
        string resourceAId,
        string studentUniqueId,
        DocumentUuid documentUuid
    ) =>
        PostNaturalKeyCaptureConcurrencyTestSupport.UpsertAsync(
            serviceProvider,
            _database,
            PostNaturalKeyCaptureConcurrencyTestSupport.CreateUpsertRequest(
                _mappingSet,
                ResourceAResourceInfo,
                ResourceADocumentInfo(resourceAId, studentUniqueId),
                $$"""
                {
                  "resourceAId": "{{resourceAId}}",
                  "studentReference": {
                    "studentUniqueId": "{{studentUniqueId}}"
                  }
                }
                """,
                documentUuid
            )
        );

    private async Task<long> SeedStudentAsync(string studentUniqueId)
    {
        var documentUuid = NewUuid();

        var result = await PostNaturalKeyCaptureConcurrencyTestSupport.UpsertAsync(
            _seedServiceProvider,
            _database,
            PostNaturalKeyCaptureConcurrencyTestSupport.CreateUpsertRequest(
                _mappingSet,
                StudentResourceInfo,
                new DocumentInfo(
                    DocumentIdentity: StudentIdentity(studentUniqueId),
                    DocumentReferences: [],
                    DocumentReferenceArrays: [],
                    DescriptorReferences: [],
                    SuperclassIdentity: null
                ),
                $$"""
                {
                  "studentUniqueId": "{{studentUniqueId}}",
                  "firstName": "Casey"
                }
                """,
                documentUuid
            )
        );

        result.Should().BeOfType<UpsertResult.InsertSuccess>();

        return await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentIdAsync(
            _database,
            documentUuid.Value
        );
    }

    private async Task<(long DocumentId, DocumentUuid Uuid)> SeedResourceAAsync(
        string resourceAId,
        string studentUniqueId
    )
    {
        var documentUuid = NewUuid();

        (await PostResourceAAsync(_seedServiceProvider, resourceAId, studentUniqueId, documentUuid))
            .Should()
            .BeOfType<UpsertResult.InsertSuccess>();

        return (
            await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentIdAsync(
                _database,
                documentUuid.Value
            ),
            documentUuid
        );
    }

    /// <summary>
    /// Students S1 (key K1) and S2 (key K2), and the dependents A1 = (A, S1) and A2 = (A, S2).
    /// </summary>
    private async Task<KeyMove> SeedKeyMoveAsync(string prefix)
    {
        var k1 = $"{prefix}-K1";
        var k2 = $"{prefix}-K2";
        var s1DocumentId = await SeedStudentAsync(k1);
        var s2DocumentId = await SeedStudentAsync(k2);
        var resourceAId = $"{prefix}-A";
        var a1 = await SeedResourceAAsync(resourceAId, k1);
        var a2 = await SeedResourceAAsync(resourceAId, k2);

        return new KeyMove(
            resourceAId,
            k1,
            $"{prefix}-KX",
            s1DocumentId,
            s2DocumentId,
            a1.DocumentId,
            a2.DocumentId,
            a2.Uuid
        );
    }

    /// <summary>
    /// Moves S1 to KX, then S2 to K1, as an identity update does: the key cascades to each student's
    /// dependents and the stamp triggers restamp their documents.
    /// </summary>
    private static async Task MoveKeyAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        KeyMove keyMove
    )
    {
        await using var command = new SqlCommand(
            """
            UPDATE [edfi].[Student] SET [StudentUniqueId] = @kx WHERE [DocumentId] = @s1;
            UPDATE [edfi].[Student] SET [StudentUniqueId] = @k1 WHERE [DocumentId] = @s2;
            """,
            connection,
            transaction
        );
        command.Parameters.AddWithValue("@kx", keyMove.KX);
        command.Parameters.AddWithValue("@k1", keyMove.K1);
        command.Parameters.AddWithValue("@s1", keyMove.S1DocumentId);
        command.Parameters.AddWithValue("@s2", keyMove.S2DocumentId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ReadContentVersionInSessionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long documentId
    )
    {
        await using var command = new SqlCommand(
            "SELECT [ContentVersion] FROM [dms].[Document] WHERE [DocumentId] = @documentId;",
            connection,
            transaction
        );
        command.Parameters.AddWithValue("@documentId", documentId);

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<short> ReadSessionIdAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = new SqlCommand("SELECT @@SPID;", connection, transaction);

        return Convert.ToInt16(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Polls, within the coordination timeout, for another session's request that session 2 blocks and whose
    /// current statement is the capture assignment: the POST is then waiting inside the capture, on a
    /// document lock session 2 holds.
    /// </summary>
    private async Task WaitUntilBlockedInsideTheCaptureAsync(short session2Spid, Task<UpsertResult> postTask)
    {
        using var timeout = new CancellationTokenSource(
            PostNaturalKeyCaptureConcurrencyTestSupport.CoordinationTimeout
        );

        while (true)
        {
            if (postTask.IsCompleted)
            {
                await postTask;
                throw new InvalidOperationException(
                    "The POST completed while session 2 still held its uncommitted key move."
                );
            }

            var blockedCount = await _database.ExecuteScalarAsync<int>(
                """
                SELECT COUNT(*)
                FROM [sys].[dm_exec_requests] r
                CROSS APPLY [sys].[dm_exec_sql_text](r.[sql_handle]) t
                WHERE r.[blocking_session_id] = @session2
                    AND r.[session_id] <> @session2
                    AND CHARINDEX(
                        N'@dms_composite_target_documentid = d.[DocumentId]',
                        SUBSTRING(
                            t.[text],
                            r.[statement_start_offset] / 2 + 1,
                            (
                                CASE r.[statement_end_offset]
                                    WHEN -1 THEN DATALENGTH(t.[text])
                                    ELSE r.[statement_end_offset]
                                END - r.[statement_start_offset]
                            ) / 2 + 1
                        )
                    ) > 0;
                """,
                new SqlParameter("@session2", session2Spid)
            );

            if (blockedCount > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private Task LoadResourceARowsAsync(long studentDocumentId, string studentUniqueId, int count) =>
        _database.ExecuteNonQueryAsync(
            """
            CREATE TABLE #load ([Ordinal] int NOT NULL PRIMARY KEY, [DocumentUuid] uniqueidentifier NOT NULL);

            INSERT INTO #load ([Ordinal], [DocumentUuid])
            SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), NEWID()
            FROM [sys].[all_objects] a CROSS JOIN [sys].[all_objects] b;

            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            SELECT [DocumentUuid], @resourceKeyId FROM #load;

            INSERT INTO [edfi].[ResourceA] (
                [DocumentId], [StudentReference_DocumentId], [StudentReference_StudentUniqueId], [ResourceAId]
            )
            SELECT d.[DocumentId], @studentDocumentId, @studentUniqueId, CONCAT(N'LOAD-', l.[Ordinal])
            FROM #load l
            INNER JOIN [dms].[Document] d ON d.[DocumentUuid] = l.[DocumentUuid];
            """,
            new SqlParameter("@count", count),
            new SqlParameter(
                "@resourceKeyId",
                _mappingSet.ResourceKeyIdByResource[new QualifiedResourceName("Ed-Fi", "ResourceA")]
            ),
            new SqlParameter("@studentDocumentId", studentDocumentId),
            new SqlParameter("@studentUniqueId", studentUniqueId)
        );

    private Task<long> ReadResourceACountAsync() =>
        _database.ExecuteScalarAsync<long>("SELECT COUNT_BIG(*) FROM [edfi].[ResourceA];");

    private static DocumentIdentity StudentIdentity(string studentUniqueId) =>
        new([new DocumentIdentityElement(new JsonPath("$.studentUniqueId"), studentUniqueId)]);

    private static DocumentInfo ResourceADocumentInfo(string resourceAId, string studentUniqueId) =>
        new(
            DocumentIdentity: new DocumentIdentity([
                new DocumentIdentityElement(new JsonPath("$.resourceAId"), resourceAId),
                new DocumentIdentityElement(
                    new JsonPath("$.studentReference.studentUniqueId"),
                    studentUniqueId
                ),
            ]),
            DocumentReferences:
            [
                new DocumentReference(
                    StudentReferenceResourceInfo,
                    StudentIdentity(studentUniqueId),
                    new JsonPath("$.studentReference")
                ),
            ],
            DocumentReferenceArrays: [],
            DescriptorReferences: [],
            SuperclassIdentity: null
        );

    private sealed record KeyMove(
        string ResourceAId,
        string K1,
        string KX,
        long S1DocumentId,
        long S2DocumentId,
        long A1DocumentId,
        long A2DocumentId,
        DocumentUuid A2Uuid
    );
}

[TestFixture]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard2)]
public class Given_A_Mssql_Relational_Post_With_A_Descriptor_Natural_Key
{
    private const string FixtureRelativePath =
        "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/focused/compact-descriptor";

    private const string SchoolTypeNamespace = "uri://ed-fi.org/SchoolTypeDescriptor";

    private static readonly QualifiedResourceName SchoolTypeDescriptor = new("Ed-Fi", "SchoolTypeDescriptor");

    private static readonly BaseResourceInfo SchoolTypeDescriptorReferenceInfo = new(
        new ProjectName("Ed-Fi"),
        new ResourceName("SchoolTypeDescriptor"),
        true
    );

    private static readonly ResourceInfo StudentResourceInfo = new(
        ProjectName: new ProjectName("Ed-Fi"),
        ResourceName: new ResourceName("Student"),
        IsDescriptor: false,
        ResourceVersion: new SemVer("1.0.0"),
        AllowIdentityUpdates: false
    );

    private MappingSet _mappingSet = null!;
    private MssqlGeneratedDdlTestDatabase _database = null!;
    private ServiceProvider _seedServiceProvider = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        var fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _mappingSet = fixture.MappingSet;
        _database = await MssqlReadCommittedSnapshotDatabase.CreateProvisionedAsync(fixture);
        _seedServiceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            raceCoordinator: null
        );
    }

    [SetUp]
    public Task SetUp() => _database.ResetAsync();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_seedServiceProvider is not null)
        {
            await _seedServiceProvider.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_updates_the_student_whose_descriptor_holds_the_uri_after_a_committed_move()
    {
        var x1DescriptorId = await SeedSchoolTypeDescriptorAsync("A");
        var x2DescriptorId = await SeedSchoolTypeDescriptorAsync("B");
        var studentX1 = await SeedStudentAsync("S-1", $"{SchoolTypeNamespace}#A", "Original");
        var studentX2 = await SeedStudentAsync("S-1", $"{SchoolTypeNamespace}#B", "Original");
        var coordinator = new ConcurrentPostCreateRaceCoordinator();
        await using var serviceProvider = PostNaturalKeyCaptureConcurrencyTestSupport.CreateServiceProvider(
            coordinator
        );

        var result = await PostNaturalKeyCaptureConcurrencyTestSupport.RunGatedPostAsync(
            coordinator,
            () => PostStudentAsync(serviceProvider, "S-1", $"{SchoolTypeNamespace}#A", "Updated", NewUuid()),
            whileHeld: () =>
                _database.ExecuteNonQueryAsync(
                    """
                    BEGIN TRANSACTION;
                    UPDATE [dms].[Descriptor] SET [CodeValue] = N'Z' WHERE [DescriptorId] = @x1;
                    UPDATE [dms].[Descriptor] SET [CodeValue] = N'A' WHERE [DescriptorId] = @x2;
                    COMMIT TRANSACTION;
                    """,
                    new SqlParameter("@x1", x1DescriptorId),
                    new SqlParameter("@x2", x2DescriptorId)
                )
        );

        serviceProvider
            .GetRequiredService<FirstPhaseLockedTargetRecorder>()
            .LockedTargetDocumentIds.Should()
            .Equal(studentX2.DocumentId);
        result
            .Should()
            .BeOfType<UpsertResult.UpdateSuccess>()
            .Which.ExistingDocumentUuid.Should()
            .Be(studentX2.Uuid);
        (await ReadFirstNameAsync(studentX2.DocumentId)).Should().Be("Updated");
        (await ReadFirstNameAsync(studentX1.DocumentId)).Should().Be("Original");
    }

    private static DocumentUuid NewUuid() => new(Guid.NewGuid());

    private async Task<int> SeedSchoolTypeDescriptorAsync(string codeValue) =>
        await _database.ExecuteScalarAsync<int>(
            """
            DECLARE @document TABLE ([DocumentId] bigint NOT NULL);
            DECLARE @descriptor TABLE ([DescriptorId] int NOT NULL);

            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            OUTPUT inserted.[DocumentId] INTO @document
            VALUES (NEWID(), @resourceKeyId);

            INSERT INTO [dms].[Descriptor] ([DocumentId], [ResourceKeyId], [Namespace], [CodeValue], [ShortDescription])
            OUTPUT inserted.[DescriptorId] INTO @descriptor
            SELECT [DocumentId], @resourceKeyId, @namespace, @codeValue, @codeValue FROM @document;

            SELECT [DescriptorId] FROM @descriptor;
            """,
            new SqlParameter("@resourceKeyId", _mappingSet.ResourceKeyIdByResource[SchoolTypeDescriptor]),
            new SqlParameter("@namespace", SchoolTypeNamespace),
            new SqlParameter("@codeValue", codeValue)
        );

    private async Task<(long DocumentId, DocumentUuid Uuid)> SeedStudentAsync(
        string studentUniqueId,
        string schoolTypeDescriptorUri,
        string firstName
    )
    {
        var documentUuid = NewUuid();

        (
            await PostStudentAsync(
                _seedServiceProvider,
                studentUniqueId,
                schoolTypeDescriptorUri,
                firstName,
                documentUuid
            )
        )
            .Should()
            .BeOfType<UpsertResult.InsertSuccess>();

        return (
            await PostNaturalKeyCaptureConcurrencyTestSupport.ReadDocumentIdAsync(
                _database,
                documentUuid.Value
            ),
            documentUuid
        );
    }

    private Task<UpsertResult> PostStudentAsync(
        ServiceProvider serviceProvider,
        string studentUniqueId,
        string schoolTypeDescriptorUri,
        string firstName,
        DocumentUuid documentUuid
    ) =>
        PostNaturalKeyCaptureConcurrencyTestSupport.UpsertAsync(
            serviceProvider,
            _database,
            PostNaturalKeyCaptureConcurrencyTestSupport.CreateUpsertRequest(
                _mappingSet,
                StudentResourceInfo,
                new DocumentInfo(
                    DocumentIdentity: new DocumentIdentity([
                        new DocumentIdentityElement(new JsonPath("$.studentUniqueId"), studentUniqueId),
                        new DocumentIdentityElement(
                            new JsonPath("$.schoolTypeDescriptor"),
                            schoolTypeDescriptorUri
                        ),
                    ]),
                    DocumentReferences: [],
                    DocumentReferenceArrays: [],
                    DescriptorReferences:
                    [
                        new DescriptorReference(
                            SchoolTypeDescriptorReferenceInfo,
                            new DocumentIdentity([
                                new DocumentIdentityElement(
                                    DocumentIdentity.DescriptorIdentityJsonPath,
                                    schoolTypeDescriptorUri
                                ),
                            ]),
                            new JsonPath("$.schoolTypeDescriptor")
                        ),
                    ],
                    SuperclassIdentity: null
                ),
                $$"""
                {
                  "studentUniqueId": "{{studentUniqueId}}",
                  "firstName": "{{firstName}}",
                  "schoolTypeDescriptor": "{{schoolTypeDescriptorUri}}"
                }
                """,
                documentUuid
            )
        );

    private Task<string> ReadFirstNameAsync(long documentId) =>
        _database.ExecuteScalarAsync<string>(
            "SELECT [FirstName] FROM [edfi].[Student] WHERE [DocumentId] = @documentId;",
            new SqlParameter("@documentId", documentId)
        );
}
