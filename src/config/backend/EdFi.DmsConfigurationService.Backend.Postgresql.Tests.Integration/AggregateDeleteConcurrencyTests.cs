// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Postgresql.Repositories;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Backend.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration;

public enum AggregateTarget
{
    Application,
    Vendor,
}

public enum VendorWriterScenario
{
    NewApplicationWithClient,
    ClientInClientlessApplication,
    MappingClientMovedIn,
}

/// <summary>
/// Rollback and concurrent-writer safeguards of aggregate deletion on a database with the adverse
/// cascade order. Concurrency is synchronized only by observing real lock waits in
/// pg_blocking_pids; elapsed time is merely a failure bound.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("CMSAggregateDeleteConcurrency")]
public class Given_aggregate_deletion_under_concurrency
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private AggregateDeleteTestDatabase _database = null!;
    private string _boundedConnectionString = null!;
    private CapturingLogger<ApplicationRepository> _applicationLogger = null!;
    private CapturingLogger<VendorRepository> _vendorLogger = null!;

    [OneTimeSetUp]
    public async Task DeployDatabase()
    {
        _database = new AggregateDeleteTestDatabase();
        await _database.DeployAsync(adverseOrder: true);
        await _database.AssertOrderAsync(adverseOrder: true);
        _boundedConnectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            CommandTimeout = (int)Bound.TotalSeconds,
        }.ConnectionString;
    }

    [SetUp]
    public void CreateLoggers()
    {
        _applicationLogger = new CapturingLogger<ApplicationRepository>();
        _vendorLogger = new CapturingLogger<VendorRepository>();
    }

    [OneTimeTearDown]
    public async Task DropDatabase()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    // ---- infrastructure -------------------------------------------------------------------------

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<Exception> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (exception is not null)
            {
                Exceptions.Add(exception);
            }
        }
    }

    private ApplicationRepository ApplicationRepositoryForTest() =>
        new(
            _database.CreateDatabaseOptions(_boundedConnectionString),
            _applicationLogger,
            new TestAuditContext(),
            new TenantContextProvider()
        );

    private VendorRepository VendorRepositoryForTest() =>
        new(
            _database.CreateDatabaseOptions(_boundedConnectionString),
            _vendorLogger,
            new TestAuditContext(),
            new TenantContextProvider()
        );

    private async Task<NpgsqlConnection> OpenBoundedAsync()
    {
        NpgsqlConnection connection = new(_boundedConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>
    /// Waits until a session blocked by <paramref name="holderPid"/> (and, when given, being
    /// <paramref name="waiterPid"/>) exists, and returns that blocked session's pid. The operation must
    /// still be running; a failure bound is the only use of time.
    /// </summary>
    private async Task<int> WaitForBlockedSessionAsync(
        Task operation,
        int holderPid,
        int? waiterPid,
        CancellationToken cancellationToken = default
    )
    {
        await using NpgsqlConnection monitor = await OpenBoundedAsync();
        using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        bound.CancelAfter(Bound);
        while (true)
        {
            int? blocked = await monitor.ExecuteScalarAsync<int?>(
                """
                SELECT pid FROM pg_stat_activity
                WHERE @Holder::int = ANY(pg_blocking_pids(pid))
                  AND (@Waiter::int IS NULL OR pid = @Waiter::int)
                ORDER BY pid LIMIT 1;
                """,
                new { Holder = holderPid, Waiter = waiterPid }
            );
            if (blocked is not null)
            {
                operation.IsCompleted.Should().BeFalse("the operation must still be waiting on the lock");
                return blocked.Value;
            }

            operation.IsCompleted.Should().BeFalse("the operation must wait on the lock, not finish");
            await Task.Delay(TimeSpan.FromMilliseconds(20), bound.Token);
        }
    }

    private static async Task RollbackQuietlyAsync(NpgsqlTransaction? transaction)
    {
        if (transaction is null)
        {
            return;
        }

        try
        {
            await transaction.RollbackAsync();
        }
        catch (Exception)
        {
            // The connection may already be broken; disposal is the backstop.
        }
    }

    private static async Task DrainAsync(params Task?[] tasks)
    {
        foreach (Task? task in tasks)
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.WaitAsync(Bound);
            }
            catch (TimeoutException)
            {
                throw;
            }
            catch (Exception)
            {
                // The outcome was asserted by the test; draining only prevents a stranded session.
            }
        }
    }

    // ---- seed -------------------------------------------------------------------------------------

    private sealed record Graph(
        int VendorId,
        SeededApplication Target,
        SeededApplication Second,
        SeededApplication Clientless,
        SeededApplication ForeignWithMapping,
        SeededApplication MoveSource,
        VendorApiClient[] CleanedClients
    );

    private static async Task<Graph> SeedAsync(NpgsqlConnection connection)
    {
        var shared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, null);
        int vendorId = await AggregateDeleteSeed.InsertVendorAsync(connection, null);
        await connection.ExecuteAsync(
            """INSERT INTO "dmscs"."VendorNamespacePrefix" ("VendorId", "NamespacePrefix") VALUES (@VendorId, 'uri://one.example');""",
            new { VendorId = vendorId }
        );
        SeededApplication target = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            vendorId,
            shared
        );
        SeededApplication second = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            vendorId,
            shared
        );
        SeededApplication clientless = await AggregateDeleteSeed.InsertApplicationAsync(
            connection,
            vendorId,
            [1001],
            shared
        );

        int otherVendor = await AggregateDeleteSeed.InsertVendorAsync(connection, null);
        SeededApplication foreign = await AggregateDeleteSeed.InsertApplicationAsync(
            connection,
            otherVendor,
            [1001, 1002, 1003],
            shared,
            (true, [1001])
        );
        SeededApplication moveSource = await AggregateDeleteSeed.InsertApplicationAsync(
            connection,
            otherVendor,
            [],
            shared,
            (true, [])
        );

        VendorApiClient[] cleaned = await AggregateDeleteSeed.CurrentVendorClientsAsync(connection, vendorId);
        return new Graph(vendorId, target, second, clientless, foreign, moveSource, cleaned);
    }

    private static SeededApplication[] VendorApplications(Graph graph) =>
        [graph.Target, graph.Second, graph.Clientless];

    private Task<object> StartDelete(AggregateTarget target, Graph graph) =>
        Task.Run<object>(async () =>
            target == AggregateTarget.Application
                ? await ApplicationRepositoryForTest().DeleteApplication(graph.Target.ApplicationId)
                : await VendorRepositoryForTest().DeleteVendor(graph.VendorId, graph.CleanedClients)
        );

    private static void AssertDeleteSucceeded(object result)
    {
        if (result is ApplicationDeleteResult application)
        {
            application.Should().BeOfType<ApplicationDeleteResult.Success>();
        }
        else
        {
            result.Should().BeOfType<VendorDeleteResult.Success>();
        }
    }

    private static async Task AssertAggregateGoneAsync(
        NpgsqlConnection connection,
        AggregateTarget target,
        Graph graph
    )
    {
        SeededApplication[] applications =
            target == AggregateTarget.Application ? [graph.Target] : VendorApplications(graph);
        foreach (SeededApplication application in applications)
        {
            (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, application)).Should().Be(0);
        }

        if (target == AggregateTarget.Vendor)
        {
            (
                await connection.ExecuteScalarAsync<int>(
                    """SELECT COUNT(*) FROM "dmscs"."Vendor" WHERE "Id" = @Id;""",
                    new { Id = graph.VendorId }
                )
            )
                .Should()
                .Be(0);
        }
    }

    private static Task InsertMappingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        int clientId,
        int applicationId,
        long educationOrganizationId
    ) =>
        connection.ExecuteAsync(
            """
            INSERT INTO "dmscs"."ApiClientEducationOrganization" ("ApiClientId", "ApplicationId", "EducationOrganizationId")
            VALUES (@ClientId, @ApplicationId, @EducationOrganizationId);
            """,
            new
            {
                ClientId = clientId,
                ApplicationId = applicationId,
                EducationOrganizationId = educationOrganizationId,
            },
            transaction
        );

    // ---- R1/R2/R3: rollback --------------------------------------------------------------------

    private const string TriggerName = "dms1690_inject";

    private static async Task InstallTriggerAsync(
        NpgsqlConnection connection,
        AggregateTarget target,
        int id,
        string afterCleanupStatement
    )
    {
        string table = target == AggregateTarget.Application ? "Application" : "Vendor";
        string remaining =
            target == AggregateTarget.Application
                ? "\"ApplicationId\" = OLD.\"Id\""
                : "\"ApplicationId\" IN (SELECT \"Id\" FROM dmscs.\"Application\" WHERE \"VendorId\" = OLD.\"Id\")";
        string sql =
            $"CREATE FUNCTION dmscs.{TriggerName}() RETURNS trigger LANGUAGE plpgsql AS $f$\n"
            + "BEGIN\n"
            + $"    IF EXISTS (SELECT 1 FROM dmscs.\"ApiClientEducationOrganization\" WHERE {remaining}) THEN\n"
            + "        RAISE EXCEPTION 'cleanup_not_reached' USING ERRCODE = 'P0001';\n"
            + "    END IF;\n"
            + $"    {afterCleanupStatement}\n"
            + "END\n"
            + "$f$;\n"
            + $"CREATE TRIGGER {TriggerName} BEFORE DELETE ON dmscs.\"{table}\"\n"
            + $"    FOR EACH ROW WHEN (OLD.\"Id\" = {id}) EXECUTE FUNCTION dmscs.{TriggerName}();";
        await connection.ExecuteAsync(sql);
    }

    private static Task RemoveTriggerAsync(NpgsqlConnection connection, AggregateTarget target)
    {
        string table = target == AggregateTarget.Application ? "Application" : "Vendor";
        return connection.ExecuteAsync(
            $"DROP TRIGGER IF EXISTS {TriggerName} ON dmscs.\"{table}\"; DROP FUNCTION IF EXISTS dmscs.{TriggerName}();"
        );
    }

    [TestCase(AggregateTarget.Application)]
    [TestCase(AggregateTarget.Vendor)]
    public async Task It_restores_the_complete_application_or_vendor_graph_after_parent_failure(
        AggregateTarget target
    )
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);
        int id = target == AggregateTarget.Application ? graph.Target.ApplicationId : graph.VendorId;
        await InstallTriggerAsync(
            connection,
            target,
            id,
            "RAISE EXCEPTION 'injected_after_cleanup' USING ERRCODE = 'P0001';"
        );
        try
        {
            object result = await StartDelete(target, graph);

            if (target == AggregateTarget.Application)
            {
                result.Should().BeOfType<ApplicationDeleteResult.FailureUnknown>();
            }
            else
            {
                result.Should().BeOfType<VendorDeleteResult.FailureUnknown>();
            }

            IEnumerable<Exception> logged =
                target == AggregateTarget.Application
                    ? _applicationLogger.Exceptions
                    : _vendorLogger.Exceptions;
            PostgresException failure = logged
                .Should()
                .ContainSingle()
                .Which.Should()
                .BeOfType<PostgresException>()
                .Subject;
            failure.SqlState.Should().Be("P0001");
            failure
                .MessageText.Should()
                .Be("injected_after_cleanup", "cleanup must have run before the failure");

            (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
            (
                await connection.ExecuteScalarAsync<int>(
                    """SELECT COUNT(*) FROM "dmscs"."VendorNamespacePrefix" WHERE "VendorId" = @Id;""",
                    new { Id = graph.VendorId }
                )
            )
                .Should()
                .Be(1);
        }
        finally
        {
            await RemoveTriggerAsync(connection, target);
        }

        AssertDeleteSucceeded(await StartDelete(target, graph));
        await AssertAggregateGoneAsync(connection, target, graph);
    }

    [Test]
    public async Task It_restores_the_application_graph_when_parent_delete_affects_zero_rows()
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);
        await InstallTriggerAsync(
            connection,
            AggregateTarget.Application,
            graph.Target.ApplicationId,
            "RETURN NULL;"
        );
        try
        {
            object result = await StartDelete(AggregateTarget.Application, graph);

            result.Should().BeOfType<ApplicationDeleteResult.FailureNotExists>();
            _applicationLogger
                .Exceptions.Should()
                .BeEmpty("no exception may stand in for the zero-row result");
            (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
            (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Target)).Should().BePositive();
        }
        finally
        {
            await RemoveTriggerAsync(connection, AggregateTarget.Application);
        }

        AssertDeleteSucceeded(await StartDelete(AggregateTarget.Application, graph));
        await AssertAggregateGoneAsync(connection, AggregateTarget.Application, graph);
    }

    [Test]
    public async Task It_restores_the_vendor_graph_when_parent_delete_affects_zero_rows()
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);
        await InstallTriggerAsync(connection, AggregateTarget.Vendor, graph.VendorId, "RETURN NULL;");
        try
        {
            object result = await StartDelete(AggregateTarget.Vendor, graph);

            result.Should().BeOfType<VendorDeleteResult.FailureNotExists>();
            _vendorLogger.Exceptions.Should().BeEmpty("no exception may stand in for the zero-row result");
            (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
            (
                await connection.ExecuteScalarAsync<int>(
                    """SELECT COUNT(*) FROM "dmscs"."VendorNamespacePrefix" WHERE "VendorId" = @Id;""",
                    new { Id = graph.VendorId }
                )
            )
                .Should()
                .Be(1);
        }
        finally
        {
            await RemoveTriggerAsync(connection, AggregateTarget.Vendor);
        }

        AssertDeleteSucceeded(await StartDelete(AggregateTarget.Vendor, graph));
        await AssertAggregateGoneAsync(connection, AggregateTarget.Vendor, graph);
    }

    // ---- deadlock victim --------------------------------------------------------------------------

    private static bool IsRetriable(object result) =>
        result is ApplicationDeleteResult.FailureRetriable or VendorDeleteResult.FailureClientsChanged;

    [TestCase(AggregateTarget.Application)]
    [TestCase(AggregateTarget.Vendor)]
    public async Task It_reports_a_deadlock_victim_delete_as_retryable_and_changes_nothing(
        AggregateTarget target
    )
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);
        int id = target == AggregateTarget.Application ? graph.Target.ApplicationId : graph.VendorId;
        await InstallTriggerAsync(
            connection,
            target,
            id,
            "RAISE EXCEPTION 'injected_deadlock' USING ERRCODE = '40P01';"
        );
        try
        {
            IsRetriable(await StartDelete(target, graph))
                .Should()
                .BeTrue("a deadlock victim rolls back and can be retried");
            (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
        }
        finally
        {
            await RemoveTriggerAsync(connection, target);
        }

        AssertDeleteSucceeded(await StartDelete(target, graph));
        await AssertAggregateGoneAsync(connection, target, graph);
    }

    [TestCase(AggregateTarget.Application)]
    [TestCase(AggregateTarget.Vendor)]
    public async Task It_resolves_a_real_lock_cycle_with_either_participant_as_the_victim(
        AggregateTarget target
    )
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);
        await using NpgsqlConnection holder = await OpenBoundedAsync();
        await using NpgsqlTransaction holderTransaction = await holder.BeginTransactionAsync();
        Task<object>? delete = null;
        Task? crossing = null;
        object result;
        PostgresException? holderFailure = null;
        try
        {
            // A client writer holds its client row; the delete then waits on it while holding the
            // application rows, and the writer's own application lock request closes the cycle.
            await holder.ExecuteAsync(
                """SELECT 1 FROM "dmscs"."ApiClient" WHERE "Id" = @Id FOR UPDATE;""",
                new { Id = graph.Target.ClientIds[0] },
                holderTransaction
            );

            delete = StartDelete(target, graph);
            await WaitForBlockedSessionAsync(delete, holder.ProcessID, null);

            crossing = holder.ExecuteAsync(
                """SELECT 1 FROM "dmscs"."Application" WHERE "Id" = @Id FOR UPDATE;""",
                new { Id = graph.Target.ApplicationId },
                holderTransaction
            );

            // PostgreSQL chooses the victim; both outcomes are valid and the other side proceeds.
            result = await delete.WaitAsync(Bound);
            try
            {
                await crossing.WaitAsync(Bound);
            }
            catch (PostgresException ex)
            {
                holderFailure = ex;
            }
        }
        finally
        {
            await RollbackQuietlyAsync(holderTransaction);
            await DrainAsync(delete, crossing);
        }

        if (holderFailure is not null)
        {
            holderFailure.SqlState.Should().Be(PostgresErrorCodes.DeadlockDetected);
            AssertDeleteSucceeded(result);
            await AssertAggregateGoneAsync(connection, target, graph);
            return;
        }

        IsRetriable(result).Should().BeTrue("the delete was the deadlock victim");
        (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
        AssertDeleteSucceeded(await StartDelete(target, graph));
        await AssertAggregateGoneAsync(connection, target, graph);
    }

    // ---- C1: prior mapping insert ----------------------------------------------------------------

    [TestCase(AggregateTarget.Application)]
    [TestCase(AggregateTarget.Vendor)]
    public async Task It_waits_for_prior_mappings(AggregateTarget target)
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        await using NpgsqlConnection writer = await OpenBoundedAsync();
        await using NpgsqlTransaction writerTransaction = await writer.BeginTransactionAsync();
        Task<object>? delete = null;
        try
        {
            // The narrowed client gains one more valid mapping, uncommitted.
            await InsertMappingAsync(
                writer,
                writerTransaction,
                graph.Target.ClientIds[1],
                graph.Target.ApplicationId,
                1001
            );

            delete = StartDelete(target, graph);
            await WaitForBlockedSessionAsync(delete, writer.ProcessID, null);

            await writerTransaction.CommitAsync();
            AssertDeleteSucceeded(await delete.WaitAsync(Bound));
        }
        finally
        {
            await RollbackQuietlyAsync(writerTransaction);
            await DrainAsync(delete);
        }

        await AssertAggregateGoneAsync(connection, target, graph);
    }

    // ---- C2: prior client insert / move (application) ---------------------------------------------

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_sees_prior_client_inserts_and_moves(bool move)
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        int movedClientId = graph.MoveSource.ClientIds[0];
        await using NpgsqlConnection writer = await OpenBoundedAsync();
        await using NpgsqlTransaction writerTransaction = await writer.BeginTransactionAsync();
        Task<object>? delete = null;
        int insertedClientId = 0;
        try
        {
            if (move)
            {
                await writer.ExecuteAsync(
                    """UPDATE "dmscs"."ApiClient" SET "ApplicationId" = @ApplicationId WHERE "Id" = @Id;""",
                    new { ApplicationId = graph.Target.ApplicationId, Id = movedClientId },
                    writerTransaction
                );
            }
            else
            {
                insertedClientId = await AggregateDeleteSeed.InsertClientAsync(
                    writer,
                    graph.Target.ApplicationId,
                    writerTransaction
                );
            }

            delete = StartDelete(AggregateTarget.Application, graph);
            await WaitForBlockedSessionAsync(delete, writer.ProcessID, null);

            await writerTransaction.CommitAsync();
            AssertDeleteSucceeded(await delete.WaitAsync(Bound));
        }
        finally
        {
            await RollbackQuietlyAsync(writerTransaction);
            await DrainAsync(delete);
        }

        await AssertAggregateGoneAsync(connection, AggregateTarget.Application, graph);
        (
            await connection.ExecuteScalarAsync<int>(
                """SELECT COUNT(*) FROM "dmscs"."ApiClient" WHERE "Id" = ANY(@Ids);""",
                new { Ids = new[] { move ? movedClientId : insertedClientId } }
            )
        )
            .Should()
            .Be(0, "a client that became visible after the parent-lock wait is part of the aggregate");
        (
            await connection.ExecuteScalarAsync<int>(
                """SELECT COUNT(*) FROM "dmscs"."Application" WHERE "Id" = @Id;""",
                new { Id = graph.MoveSource.ApplicationId }
            )
        )
            .Should()
            .Be(1, "the application a client was moved from survives");
    }

    // ---- C3: prior uncleaned client (vendor) ----------------------------------------------------------

    [TestCase(VendorWriterScenario.NewApplicationWithClient)]
    [TestCase(VendorWriterScenario.ClientInClientlessApplication)]
    [TestCase(VendorWriterScenario.MappingClientMovedIn)]
    public async Task It_rejects_new_vendor_clients_seen_after_a_wait(VendorWriterScenario scenario)
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        await using NpgsqlConnection writer = await OpenBoundedAsync();
        await using NpgsqlTransaction writerTransaction = await writer.BeginTransactionAsync();
        Task<object>? delete = null;
        string afterWriter;
        try
        {
            switch (scenario)
            {
                case VendorWriterScenario.NewApplicationWithClient:
                    int newApplicationId = await writer.ExecuteScalarAsync<int>(
                        """
                        INSERT INTO "dmscs"."Application" ("ApplicationName", "VendorId", "ClaimSetName")
                        VALUES (@Name, @VendorId, 'Test Claim Set') RETURNING "Id";
                        """,
                        new { Name = $"late-{Guid.NewGuid():N}", graph.VendorId },
                        writerTransaction
                    );
                    await AggregateDeleteSeed.InsertClientAsync(writer, newApplicationId, writerTransaction);
                    break;
                case VendorWriterScenario.ClientInClientlessApplication:
                    await AggregateDeleteSeed.InsertClientAsync(
                        writer,
                        graph.Clientless.ApplicationId,
                        writerTransaction
                    );
                    break;
                default:
                    // A mapping-bearing client moves in with a valid transactional rewrite of its rows.
                    int movedClientId = graph.ForeignWithMapping.ClientIds[0];
                    await writer.ExecuteAsync(
                        """DELETE FROM "dmscs"."ApiClientEducationOrganization" WHERE "ApiClientId" = @Id;""",
                        new { Id = movedClientId },
                        writerTransaction
                    );
                    await writer.ExecuteAsync(
                        """UPDATE "dmscs"."ApiClient" SET "ApplicationId" = @ApplicationId WHERE "Id" = @Id;""",
                        new { ApplicationId = graph.Clientless.ApplicationId, Id = movedClientId },
                        writerTransaction
                    );
                    await InsertMappingAsync(
                        writer,
                        writerTransaction,
                        movedClientId,
                        graph.Clientless.ApplicationId,
                        1001
                    );
                    break;
            }

            delete = StartDelete(AggregateTarget.Vendor, graph);
            await WaitForBlockedSessionAsync(delete, writer.ProcessID, null);

            await writerTransaction.CommitAsync();
            afterWriter = await AggregateDeleteSeed.SnapshotAsync(connection);
            (await delete.WaitAsync(Bound)).Should().BeOfType<VendorDeleteResult.FailureClientsChanged>();
        }
        finally
        {
            await RollbackQuietlyAsync(writerTransaction);
            await DrainAsync(delete);
        }

        (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(afterWriter);
        (
            await connection.ExecuteScalarAsync<int>(
                """SELECT COUNT(*) FROM "dmscs"."Vendor" WHERE "Id" = @Id;""",
                new { Id = graph.VendorId }
            )
        )
            .Should()
            .Be(1);
    }

    // ---- C4: late client insert / move ------------------------------------------------------------------

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_blocks_late_client_creation(bool move)
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        int movedClientId = graph.MoveSource.ClientIds[0];
        await using NpgsqlConnection holder = await OpenBoundedAsync();
        await using NpgsqlTransaction holderTransaction = await holder.BeginTransactionAsync();
        await using NpgsqlConnection writer = await OpenBoundedAsync();
        Task<object>? delete = null;
        Task? lateWriter = null;
        try
        {
            await holder.ExecuteAsync(
                """UPDATE "dmscs"."ApiClient" SET "Name" = 'Held Client' WHERE "Id" = @Id;""",
                new { Id = graph.Target.ClientIds[0] },
                holderTransaction
            );

            delete = StartDelete(AggregateTarget.Application, graph);
            int deletePid = await WaitForBlockedSessionAsync(delete, holder.ProcessID, null);

            lateWriter = move
                ? writer.ExecuteAsync(
                    """UPDATE "dmscs"."ApiClient" SET "ApplicationId" = @ApplicationId WHERE "Id" = @Id;""",
                    new { ApplicationId = graph.Target.ApplicationId, Id = movedClientId }
                )
                : AggregateDeleteSeed.InsertClientAsync(writer, graph.Target.ApplicationId);
            await WaitForBlockedSessionAsync(lateWriter, deletePid, writer.ProcessID);

            await holderTransaction.CommitAsync();
            AssertDeleteSucceeded(await delete.WaitAsync(Bound));

            Task writerTask = lateWriter;
            Func<Task> late = async () => await writerTask.WaitAsync(Bound);
            PostgresException failure = (await late.Should().ThrowAsync<PostgresException>()).Which;
            failure.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }
        finally
        {
            await RollbackQuietlyAsync(holderTransaction);
            await DrainAsync(delete, lateWriter);
        }

        await AssertAggregateGoneAsync(connection, AggregateTarget.Application, graph);
        (
            await connection.ExecuteScalarAsync<int>(
                """SELECT COUNT(*) FROM "dmscs"."ApiClient" WHERE "ApplicationId" = @Id;""",
                new { Id = graph.MoveSource.ApplicationId }
            )
        )
            .Should()
            .Be(1, "a failed move leaves its client under the source application");
    }

    // ---- C5: late client-first mapping writer -------------------------------------------------------------

    [TestCase(AggregateTarget.Application)]
    [TestCase(AggregateTarget.Vendor)]
    public async Task It_blocks_late_mapping_creation(AggregateTarget target)
    {
        await using NpgsqlConnection connection = await OpenBoundedAsync();
        Graph graph = await SeedAsync(connection);
        int clientId = graph.Target.ClientIds[1];
        await using NpgsqlConnection holder = await OpenBoundedAsync();
        await using NpgsqlTransaction holderTransaction = await holder.BeginTransactionAsync();
        await using NpgsqlConnection writer = await OpenBoundedAsync();
        await using NpgsqlTransaction writerTransaction = await writer.BeginTransactionAsync();
        Task<object>? delete = null;
        Task<int?>? clientFirst = null;
        try
        {
            // Only CreatedBy changes, so the held row's foreign keys are not touched.
            await holder.ExecuteAsync(
                """
                UPDATE "dmscs"."ApiClientEducationOrganization" SET "CreatedBy" = 'held'
                WHERE "ApiClientId" = @Id AND "EducationOrganizationId" = 1002;
                """,
                new { Id = clientId },
                holderTransaction
            );

            delete = StartDelete(target, graph);
            int deletePid = await WaitForBlockedSessionAsync(delete, holder.ProcessID, null);

            // The writer takes the client's key-share lock first, as the schedule prescribes.
            clientFirst = writer.ExecuteScalarAsync<int?>(
                """SELECT "Id" FROM "dmscs"."ApiClient" WHERE "Id" = @Id FOR KEY SHARE;""",
                new { Id = clientId },
                writerTransaction
            );
            await WaitForBlockedSessionAsync(clientFirst, deletePid, writer.ProcessID);

            await holderTransaction.CommitAsync();
            AssertDeleteSucceeded(await delete.WaitAsync(Bound));

            (await clientFirst.WaitAsync(Bound)).Should().BeNull("the client vanished with its application");
            Func<Task> lateMapping = async () =>
                await InsertMappingAsync(
                    writer,
                    writerTransaction,
                    clientId,
                    graph.Target.ApplicationId,
                    1001
                );
            PostgresException failure = (await lateMapping.Should().ThrowAsync<PostgresException>()).Which;
            failure.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }
        finally
        {
            await RollbackQuietlyAsync(holderTransaction);
            await RollbackQuietlyAsync(writerTransaction);
            await DrainAsync(delete, clientFirst);
        }

        await AssertAggregateGoneAsync(connection, target, graph);
    }
}
