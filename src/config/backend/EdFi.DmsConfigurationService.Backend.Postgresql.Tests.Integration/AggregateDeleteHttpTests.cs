// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using Dapper;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Frontend.AspNetCore.Tests.Unit.Infrastructure;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// Application and vendor deletion through the production HTTP pipeline with the real PostgreSQL
/// repositories and advisory locks, on a database whose cascade order is adverse. Only the identity
/// provider is a fake, which keeps missing-client and failure outcomes deterministic; this is not a
/// live Keycloak/OpenIddict deployment test.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
[NonParallelizable]
[Category("CMSAggregateDeleteHttp")]
public class Given_aggregate_deletion_over_HTTP(bool multitenant)
{
    private const string Admin = "edfi_admin_api/full_access";
    private const string TenantName = "tenant-a";

    private AggregateDeleteTestDatabase _database = null!;
    private WebApplicationFactory<Program>? _host;
    private long? _partitionTenantId;
    private long _otherTenantId;

    [OneTimeSetUp]
    public async Task DeployDatabase()
    {
        _database = new AggregateDeleteTestDatabase();
        await _database.DeployAsync(adverseOrder: true);
        await _database.AssertOrderAsync(adverseOrder: true);

        await using NpgsqlConnection connection = await _database.OpenAsync();
        _otherTenantId = await AggregateDeleteSeed.InsertTenantAsync(connection);
        if (multitenant)
        {
            _partitionTenantId = await connection.ExecuteScalarAsync<long>(
                """INSERT INTO "dmscs"."Tenant" ("Name") VALUES (@Name) RETURNING "Id";""",
                new { Name = TenantName }
            );
        }
    }

    [TearDown]
    public async Task DisposeHost()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
    }

    [OneTimeTearDown]
    public async Task DropDatabase()
    {
        await DisposeHost();
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    private HttpClient CreateClient(IIdentityProviderRepository provider)
    {
        _host = ManagedDataStoreApiTestHost.Create(
            services =>
            {
                services.RemoveAll<IIdentityProviderRepository>();
                services.AddSingleton(provider);
            },
            provider: "postgresql",
            connectionString: _database.ConnectionString,
            multitenant: multitenant
        );
        HttpClient client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Scope", Admin);
        if (multitenant)
        {
            client.DefaultRequestHeaders.Add("Tenant", TenantName);
        }

        return client;
    }

    private sealed record Graph(
        int VendorId,
        SeededApplication Target,
        SeededApplication SecondApplication,
        SeededApplication Unrelated,
        Guid[] TargetClientUuids,
        Guid[] VendorClientUuids
    );

    private async Task<Graph> SeedAsync(NpgsqlConnection connection)
    {
        var shared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _partitionTenantId);
        int vendorId = await AggregateDeleteSeed.InsertVendorAsync(connection, _partitionTenantId);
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
        int unrelatedVendor = await AggregateDeleteSeed.InsertVendorAsync(connection, _partitionTenantId);
        SeededApplication unrelated = await AggregateDeleteSeed.InsertStandardApplicationAsync(
            connection,
            unrelatedVendor,
            shared
        );

        int otherVendor = await AggregateDeleteSeed.InsertVendorAsync(connection, _otherTenantId);
        var otherShared = await AggregateDeleteSeed.InsertSharedResourcesAsync(connection, _otherTenantId);
        await AggregateDeleteSeed.InsertStandardApplicationAsync(connection, otherVendor, otherShared);

        return new Graph(
            vendorId,
            target,
            second,
            unrelated,
            await ClientUuidsAsync(connection, target.ClientIds),
            await ClientUuidsAsync(connection, [.. target.ClientIds, .. second.ClientIds])
        );
    }

    private static async Task<Guid[]> ClientUuidsAsync(NpgsqlConnection connection, int[] clientIds) =>
        [
            .. await connection.QueryAsync<Guid>(
                """SELECT "ClientUuid" FROM "dmscs"."ApiClient" WHERE "Id" = ANY(@ClientIds) ORDER BY "Id";""",
                new { ClientIds = clientIds }
            ),
        ];

    private static IIdentityProviderRepository ProviderReturning(ClientDeleteResult result)
    {
        IIdentityProviderRepository provider = A.Fake<IIdentityProviderRepository>();
        A.CallTo(() => provider.DeleteClientAsync(A<string>._)).Returns(Task.FromResult(result));
        return provider;
    }

    private static IEnumerable<string> DeletedUuids(IIdentityProviderRepository provider) =>
        Fake.GetCalls(provider)
            .Where(call => call.Method.Name == nameof(IIdentityProviderRepository.DeleteClientAsync))
            .Select(call => (string)call.Arguments[0]!);

    [Test]
    public async Task It_returns_204_and_removes_each_target_aggregate()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        IIdentityProviderRepository provider = ProviderReturning(new ClientDeleteResult.Success());
        HttpClient client = CreateClient(provider);

        Graph application = await SeedAsync(connection);
        string applicationBefore = await AggregateDeleteSeed.SnapshotAsync(connection, application.Target);
        (await client.DeleteAsync($"/v3/applications/{application.Target.ApplicationId}"))
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, application.Target)).Should().Be(0);
        (await AggregateDeleteSeed.SnapshotAsync(connection, application.Target))
            .Should()
            .Be(applicationBefore);

        Graph vendor = await SeedAsync(connection);
        string vendorBefore = await AggregateDeleteSeed.SnapshotAsync(
            connection,
            [vendor.VendorId],
            vendor.Target,
            vendor.SecondApplication
        );
        (await client.DeleteAsync($"/v3/vendors/{vendor.VendorId}"))
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, vendor.Target)).Should().Be(0);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, vendor.SecondApplication)).Should().Be(0);
        (
            await AggregateDeleteSeed.SnapshotAsync(
                connection,
                [vendor.VendorId],
                vendor.Target,
                vendor.SecondApplication
            )
        )
            .Should()
            .Be(vendorBefore);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, vendor.Unrelated)).Should().BePositive();
        await _database.AssertOrderAsync(adverseOrder: true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_finishes_a_plain_retry_when_provider_clients_are_already_absent(bool vendorDelete)
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        IIdentityProviderRepository provider = ProviderReturning(
            new ClientDeleteResult.FailureClientNotFound("already gone")
        );
        HttpClient client = CreateClient(provider);
        Graph graph = await SeedAsync(connection);
        string route = vendorDelete
            ? $"/v3/vendors/{graph.VendorId}"
            : $"/v3/applications/{graph.Target.ApplicationId}";
        Guid[] expectedClients = vendorDelete ? graph.VendorClientUuids : graph.TargetClientUuids;

        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Target)).Should().BePositive();

        HttpResponseMessage retryResponse = await client.DeleteAsync(route);
        retryResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AggregateDeleteSeed.CountOwnedRowsAsync(connection, graph.Target)).Should().Be(0);
        DeletedUuids(provider).Should().BeEquivalentTo(expectedClients.Select(uuid => uuid.ToString()));

        HttpResponseMessage repeatedResponse = await client.DeleteAsync(route);
        repeatedResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [TestCase(false, "identity-provider", HttpStatusCode.BadGateway)]
    [TestCase(false, "unknown", HttpStatusCode.InternalServerError)]
    [TestCase(false, "throws", HttpStatusCode.InternalServerError)]
    [TestCase(true, "identity-provider", HttpStatusCode.BadGateway)]
    [TestCase(true, "unknown", HttpStatusCode.InternalServerError)]
    [TestCase(true, "throws", HttpStatusCode.InternalServerError)]
    public async Task It_keeps_the_CMS_work_list_on_provider_failure(
        bool vendorDelete,
        string failure,
        HttpStatusCode expected
    )
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        IIdentityProviderRepository provider = A.Fake<IIdentityProviderRepository>();
        switch (failure)
        {
            case "identity-provider":
                A.CallTo(() => provider.DeleteClientAsync(A<string>._))
                    .Returns(
                        new ClientDeleteResult.FailureIdentityProvider(
                            new IdentityProviderError("provider down")
                        )
                    );
                break;
            case "unknown":
                A.CallTo(() => provider.DeleteClientAsync(A<string>._))
                    .Returns(new ClientDeleteResult.FailureUnknown("boom"));
                break;
            default:
                A.CallTo(() => provider.DeleteClientAsync(A<string>._))
                    .Throws(new InvalidOperationException("boom"));
                break;
        }

        HttpClient client = CreateClient(provider);
        Graph graph = await SeedAsync(connection);
        string before = await AggregateDeleteSeed.SnapshotAsync(connection);

        HttpResponseMessage response = await client.DeleteAsync(
            vendorDelete ? $"/v3/vendors/{graph.VendorId}" : $"/v3/applications/{graph.Target.ApplicationId}"
        );

        response.StatusCode.Should().Be(expected);
        (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(before);
        DeletedUuids(provider).Should().HaveCount(1, "later clients are not processed after a failure");
    }

    [Test]
    public async Task It_returns_409_without_child_cleanup_for_new_uncleaned_vendor_clients()
    {
        await using NpgsqlConnection connection = await _database.OpenAsync();
        Graph graph = await SeedAsync(connection);
        int lateClientId = 0;
        string afterInsert = string.Empty;
        int remaining = graph.VendorClientUuids.Length;

        IIdentityProviderRepository provider = A.Fake<IIdentityProviderRepository>();
        A.CallTo(() => provider.DeleteClientAsync(A<string>._))
            .ReturnsLazily(async () =>
            {
                if (--remaining == 0)
                {
                    await using NpgsqlConnection writer = await _database.OpenAsync();
                    lateClientId = await writer.ExecuteScalarAsync<int>(
                        """
                        INSERT INTO "dmscs"."ApiClient" ("ApplicationId", "Name", "IsApproved", "ClientId", "ClientUuid")
                        VALUES (@ApplicationId, @Name, true, @ClientId, @ClientUuid) RETURNING "Id";
                        """,
                        new
                        {
                            ApplicationId = graph.Target.ApplicationId,
                            Name = $"late-{Guid.NewGuid():N}"[..30],
                            ClientId = Guid.NewGuid().ToString(),
                            ClientUuid = Guid.NewGuid(),
                        }
                    );
                    await writer.ExecuteAsync(
                        """
                        INSERT INTO "dmscs"."ApiClientEducationOrganization" ("ApiClientId", "ApplicationId", "EducationOrganizationId")
                        VALUES (@ClientId, @ApplicationId, 1001);
                        """,
                        new { ClientId = lateClientId, ApplicationId = graph.Target.ApplicationId }
                    );
                    afterInsert = await AggregateDeleteSeed.SnapshotAsync(writer);
                }

                return (ClientDeleteResult)new ClientDeleteResult.Success();
            });
        HttpClient client = CreateClient(provider);

        HttpResponseMessage conflictResponse = await client.DeleteAsync($"/v3/vendors/{graph.VendorId}");

        lateClientId.Should().BePositive("the late client must have been committed before the guard");
        conflictResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await AggregateDeleteSeed.SnapshotAsync(connection)).Should().Be(afterInsert);
    }
}
