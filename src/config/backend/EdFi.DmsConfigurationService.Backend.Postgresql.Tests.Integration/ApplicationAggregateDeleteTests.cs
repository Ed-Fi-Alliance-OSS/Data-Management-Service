// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DmsConfigurationService.Backend.Postgresql.Repositories;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Backend.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration;

[TestFixture(false, false)]
[TestFixture(false, true)]
[TestFixture(true, false)]
[TestFixture(true, true)]
[NonParallelizable]
[Category("CMSAggregateDeleteApplication")]
public class Given_application_aggregate_delete(bool adverseOrder, bool multitenant)
{
    private AggregateDeleteTestDatabase _database = null!;
    private long? _partitionTenantId;
    private long? _otherTenantId;
    private TenantContext _context = new TenantContext.NotMultitenant();
    private TenantContext _otherContext = null!;

    [OneTimeSetUp]
    public async Task DeployDatabase()
    {
        _database = new AggregateDeleteTestDatabase();
        await _database.DeployAsync(adverseOrder);
        await _database.AssertOrderAsync(adverseOrder);

        await using NpgsqlConnection connection = await _database.OpenAsync();
        _otherTenantId = await AggregateDeleteSeed.InsertTenantAsync(connection);
        _otherContext = new TenantContext.Multitenant(_otherTenantId.Value, "other");
        if (multitenant)
        {
            _partitionTenantId = await AggregateDeleteSeed.InsertTenantAsync(connection);
            _context = new TenantContext.Multitenant(_partitionTenantId.Value, "partition");
        }
    }

    [OneTimeTearDown]
    public async Task DropDatabase()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    private ApplicationRepository CreateRepository(TenantContext context) =>
        new(
            _database.CreateDatabaseOptions(),
            NullLogger<ApplicationRepository>.Instance,
            new TestAuditContext(),
            new TenantContextProvider { Context = context }
        );

    private sealed record Graph(
        SeededApplication Target,
        SeededApplication Sibling,
        SeededApplication OtherPartition
    );

    private async Task<Graph> SeedAsync(NpgsqlConnection connection)
    {
        int vendor = await AggregateDeleteSeed.InsertVendorAsync(connection, _partitionTenantId);
        int unrelatedVendor = await AggregateDeleteSeed.InsertVendorAsync(connection, _partitionTenantId);
        var shared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _partitionTenantId);
        SeededApplication target = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            vendor,
            shared
        );
        SeededApplication sibling = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            unrelatedVendor,
            shared
        );

        int otherVendor = await AggregateDeleteSeed.InsertVendorAsync(connection, _otherTenantId);
        var otherShared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _otherTenantId);
        SeededApplication other = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            otherVendor,
            otherShared
        );
        return new Graph(target, sibling, other);
    }

    [Test]
    public async Task It_removes_the_populated_application_and_only_its_owned_rows()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Target)).Should().BePositive();
        string before = await AggregateDeleteSeed.SnapshotAsync(connection, graph.Target);

        ApplicationDeleteResult result = await CreateRepository(_context)
            .DeleteApplication(graph.Target.ApplicationId);

        result.Should().BeOfType<ApplicationDeleteResult.Success>();
        await _database.AssertOrderAsync(adverseOrder);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Target)).Should().Be(0);
        (await AggregateDeleteSeed.SnapshotAsync(connection, graph.Target)).Should().Be(before);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Sibling)).Should().BePositive();
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.OtherPartition))
            .Should()
            .BePositive();
    }

    [Test]
    public async Task It_establishes_a_real_legacy_cascade_failure()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);

        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync())
        {
            try
            {
                Func<Task> rawDelete = async () =>
                    await new NpgsqlCommand(
                        """DELETE FROM "dmscs"."Application" WHERE "Id" = @Id;""",
                        connection,
                        transaction
                    )
                    {
                        Parameters = { new NpgsqlParameter("Id", graph.Target.ApplicationId) },
                    }.ExecuteNonQueryAsync();

                if (adverseOrder)
                {
                    PostgresException legacyException = (
                        await rawDelete.Should().ThrowAsync<PostgresException>()
                    ).Which;
                    legacyException.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
                    legacyException.ConstraintName.Should().Be("FK_ApiClientEducationOrganization_ApiClient");
                }
                else
                {
                    await rawDelete.Should().NotThrowAsync();
                }
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }

        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Target)).Should().BePositive();
    }

    [Test]
    public async Task It_does_not_attempt_cleanup_for_a_missing_or_foreign_partition_target()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);

        // Snapshot equality alone would also pass if an unscoped cleanup were rolled back after
        // the parent DELETE returned zero. Reject any attempted child deletion to pin partition
        // scoping at the cleanup statement itself.
        await using NpgsqlCommand installTrigger = new(
            """
            CREATE FUNCTION dmscs.reject_partition_cleanup() RETURNS trigger LANGUAGE plpgsql AS $f$
            BEGIN
                RAISE EXCEPTION 'foreign_partition_cleanup_attempted';
            END;
            $f$;
            CREATE TRIGGER reject_partition_cleanup
                BEFORE DELETE ON dmscs."ApiClientEducationOrganization"
                FOR EACH ROW EXECUTE FUNCTION dmscs.reject_partition_cleanup();
            """,
            connection
        );
        await installTrigger.ExecuteNonQueryAsync();
        try
        {
            ApplicationDeleteResult missing = await CreateRepository(_context)
                .DeleteApplication(int.MaxValue);
            ApplicationDeleteResult foreign = await CreateRepository(_context)
                .DeleteApplication(graph.OtherPartition.ApplicationId);
            ApplicationDeleteResult targetFromOtherTenant = await CreateRepository(_otherContext)
                .DeleteApplication(graph.Target.ApplicationId);

            missing.Should().BeOfType<ApplicationDeleteResult.FailureNotExists>();
            foreign.Should().BeOfType<ApplicationDeleteResult.FailureNotExists>();
            targetFromOtherTenant.Should().BeOfType<ApplicationDeleteResult.FailureNotExists>();
            (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
        }
        finally
        {
            await using NpgsqlCommand removeTrigger = new(
                """
                DROP TRIGGER IF EXISTS reject_partition_cleanup ON dmscs."ApiClientEducationOrganization";
                DROP FUNCTION IF EXISTS dmscs.reject_partition_cleanup();
                """,
                connection
            );
            await removeTrigger.ExecuteNonQueryAsync();
        }
    }

    [Test]
    public async Task It_retains_not_found_after_success_and_handles_empty_graphs()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        ApplicationRepository repository = CreateRepository(_context);

        (await repository.DeleteApplication(graph.Target.ApplicationId))
            .Should()
            .BeOfType<ApplicationDeleteResult.Success>();
        (await repository.DeleteApplication(graph.Target.ApplicationId))
            .Should()
            .BeOfType<ApplicationDeleteResult.FailureNotExists>();

        int vendor = await AggregateDeleteSeed.InsertVendorAsync(connection, _partitionTenantId);
        var shared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _partitionTenantId);
        SeededApplication clientless = await AggregateDeleteSeed.InsertApplicationAsync(
            connection,
            vendor,
            [1001],
            shared
        );
        SeededApplication noEducationOrganizations = await AggregateDeleteSeed.InsertApplicationAsync(
            connection,
            vendor,
            [],
            shared,
            (true, [])
        );

        (await repository.DeleteApplication(clientless.ApplicationId))
            .Should()
            .BeOfType<ApplicationDeleteResult.Success>();
        (await repository.DeleteApplication(noEducationOrganizations.ApplicationId))
            .Should()
            .BeOfType<ApplicationDeleteResult.Success>();
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, clientless)).Should().Be(0);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, noEducationOrganizations)).Should().Be(0);
    }
}
