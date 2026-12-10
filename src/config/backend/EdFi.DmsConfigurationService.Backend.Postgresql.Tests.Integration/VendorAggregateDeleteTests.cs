// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Postgresql.Repositories;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Backend.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration;

[TestFixture(false, false)]
[TestFixture(false, true)]
[TestFixture(true, false)]
[TestFixture(true, true)]
[NonParallelizable]
[Category("CMSAggregateDeleteVendor")]
public class Given_vendor_aggregate_delete(bool adverseOrder, bool multitenant)
{
    private AggregateDeleteTestDatabase _database = null!;
    private long? _partitionTenantId;
    private long? _otherTenantId;
    private TenantContext _context = new TenantContext.NotMultitenant();

    [OneTimeSetUp]
    public async Task DeployDatabase()
    {
        _database = new AggregateDeleteTestDatabase();
        await _database.DeployAsync(adverseOrder);
        await _database.AssertOrderAsync(adverseOrder);

        await using NpgsqlConnection connection = await _database.OpenAsync();
        _otherTenantId = await AggregateDeleteSeed.InsertTenantAsync(connection);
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

    private VendorRepository CreateRepository(TenantContext context) =>
        new(
            Options.Create(
                new DatabaseOptions
                {
                    DatabaseConnection = _database.ConnectionString,
                    EncryptionKey = Configuration.DatabaseOptions.Value.EncryptionKey,
                }
            ),
            NullLogger<VendorRepository>.Instance,
            new TestAuditContext(),
            new TenantContextProvider { Context = context }
        );

    private sealed record Graph(
        int VendorId,
        SeededApplication[] Applications,
        int UnrelatedVendorId,
        SeededApplication Unrelated,
        int OtherPartitionVendorId,
        SeededApplication OtherPartition
    );

    private async Task<int> InsertVendorWithPrefixesAsync(NpgsqlConnection connection, long? tenantId)
    {
        int vendorId = await AggregateDeleteSeed.InsertVendorAsync(connection, tenantId);
        await connection.ExecuteAsync(
            """
            INSERT INTO "dmscs"."VendorNamespacePrefix" ("VendorId", "NamespacePrefix")
            VALUES (@VendorId, 'uri://one.example'), (@VendorId, 'uri://two.example');
            """,
            new { VendorId = vendorId }
        );
        return vendorId;
    }

    private async Task<Graph> SeedAsync(NpgsqlConnection connection)
    {
        var shared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _partitionTenantId);
        int vendorId = await InsertVendorWithPrefixesAsync(connection, _partitionTenantId);
        SeededApplication first = await AggregateDeleteSeed.InsertStandardApplicationAsync(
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

        int unrelatedVendorId = await InsertVendorWithPrefixesAsync(connection, _partitionTenantId);
        SeededApplication unrelated = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            unrelatedVendorId,
            shared
        );

        var otherShared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _otherTenantId);
        int otherVendorId = await InsertVendorWithPrefixesAsync(connection, _otherTenantId);
        SeededApplication other = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            otherVendorId,
            otherShared
        );

        return new Graph(
            vendorId,
            [first, second, clientless],
            unrelatedVendorId,
            unrelated,
            otherVendorId,
            other
        );
    }

    private static async Task<VendorApiClient[]> CurrentClientsAsync(
        NpgsqlConnection connection,
        int vendorId
    ) =>
        [
            .. await connection.QueryAsync<VendorApiClient>(
                """
                SELECT ac."Id", ac."ClientId", ac."ClientUuid", ac."ApplicationId"
                FROM "dmscs"."ApiClient" ac
                JOIN "dmscs"."Application" a ON a."Id" = ac."ApplicationId"
                WHERE a."VendorId" = @VendorId ORDER BY ac."Id";
                """,
                new { VendorId = vendorId }
            ),
        ];

    private static Task<int> PrefixCountAsync(NpgsqlConnection connection, int vendorId) =>
        connection.ExecuteScalarAsync<int>(
            """SELECT COUNT(*) FROM "dmscs"."VendorNamespacePrefix" WHERE "VendorId" = @VendorId;""",
            new { VendorId = vendorId }
        );

    private static async Task<int> VendorCountAsync(NpgsqlConnection connection, int vendorId) =>
        await connection.ExecuteScalarAsync<int>(
            """SELECT COUNT(*) FROM "dmscs"."Vendor" WHERE "Id" = @VendorId;""",
            new { VendorId = vendorId }
        );

    [Test]
    public async Task It_establishes_a_real_legacy_cascade_failure()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);

        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        try
        {
            Func<Task> rawDelete = async () =>
                await connection.ExecuteAsync(
                    """DELETE FROM "dmscs"."VendorNamespacePrefix" WHERE "VendorId" = @Id; DELETE FROM "dmscs"."Vendor" WHERE "Id" = @Id;""",
                    new { Id = graph.VendorId },
                    transaction
                );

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

        (await VendorCountAsync(connection, graph.VendorId)).Should().Be(1);
    }

    [Test]
    public async Task It_removes_all_owned_rows_after_every_client_was_cleaned()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        VendorApiClient[] cleaned = await CurrentClientsAsync(connection, graph.VendorId);
        cleaned.Should().HaveCount(4);
        string before = await AggregateDeleteSeed.SnapshotAsync(
            connection,
            [graph.VendorId],
            graph.Applications
        );
        string unrelatedBefore = await AggregateDeleteSeed.SnapshotAsync(connection, graph.Unrelated);

        VendorDeleteResult result = await CreateRepository(_context).DeleteVendor(graph.VendorId, cleaned);

        result.Should().BeOfType<VendorDeleteResult.Success>();
        (await VendorCountAsync(connection, graph.VendorId)).Should().Be(0);
        (await PrefixCountAsync(connection, graph.VendorId)).Should().Be(0);
        foreach (SeededApplication application in graph.Applications)
        {
            (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, application)).Should().Be(0);
        }

        (await AggregateDeleteSeed.SnapshotAsync(connection, [graph.VendorId], graph.Applications))
            .Should()
            .Be(before);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Unrelated)).Should().BePositive();
        (await PrefixCountAsync(connection, graph.UnrelatedVendorId)).Should().Be(2);
        (await PrefixCountAsync(connection, graph.OtherPartitionVendorId)).Should().Be(2);
        (await AggregateDeleteSeed.SnapshotAsync(connection, graph.Unrelated))
            .Should()
            .NotBe(unrelatedBefore, "the target's rows are part of the unrelated-excluded view");
        await _database.AssertOrderAsync(adverseOrder);
    }

    [Test]
    public async Task It_preserves_every_row_when_a_current_client_was_not_cleaned()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        VendorApiClient[] current = await CurrentClientsAsync(connection, graph.VendorId);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);

        VendorApiClient[] omitted = [.. current.Skip(1)];
        VendorApiClient[] replacedUuid =
        [
            current[0] with
            {
                ClientUuid = Guid.NewGuid(),
            },
            .. current.Skip(1),
        ];

        foreach (VendorApiClient[] cleaned in new[] { omitted, replacedUuid })
        {
            (await CreateRepository(_context).DeleteVendor(graph.VendorId, cleaned))
                .Should()
                .BeOfType<VendorDeleteResult.FailureClientsChanged>();
            (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
            (await PrefixCountAsync(connection, graph.VendorId)).Should().Be(2);
        }

        // Extra obsolete cleaned identities remain allowed.
        VendorApiClient[] withObsolete =
        [
            .. current,
            new VendorApiClient(int.MaxValue, "gone", Guid.NewGuid(), 1),
        ];
        (await CreateRepository(_context).DeleteVendor(graph.VendorId, withObsolete))
            .Should()
            .BeOfType<VendorDeleteResult.Success>();
    }

    [Test]
    public async Task It_does_not_mutate_a_missing_or_foreign_partition_target()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        VendorApiClient[] foreignClients = await CurrentClientsAsync(
            connection,
            graph.OtherPartitionVendorId
        );
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);

        (await CreateRepository(_context).DeleteVendor(int.MaxValue, []))
            .Should()
            .BeOfType<VendorDeleteResult.FailureNotExists>();
        (await CreateRepository(_context).DeleteVendor(graph.OtherPartitionVendorId, foreignClients))
            .Should()
            .BeOfType<VendorDeleteResult.FailureNotExists>();

        (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
        (await PrefixCountAsync(connection, graph.OtherPartitionVendorId)).Should().Be(2);
    }

    [Test]
    public async Task It_removes_a_vendor_without_clients()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        int vendorId = await InsertVendorWithPrefixesAsync(connection, _partitionTenantId);

        (await CreateRepository(_context).DeleteVendor(vendorId, []))
            .Should()
            .BeOfType<VendorDeleteResult.Success>();
        (await VendorCountAsync(connection, vendorId)).Should().Be(0);
    }
}
