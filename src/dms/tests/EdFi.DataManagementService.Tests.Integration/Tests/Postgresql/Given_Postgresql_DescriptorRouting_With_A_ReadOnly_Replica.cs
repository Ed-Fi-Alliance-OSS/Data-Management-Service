// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Tests.Integration.Doubles;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;
using FluentAssertions;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Descriptor reads routed to a PostgreSQL read replica whose database refuses every write, as a hot
/// standby or a read-only deployment does.
/// </summary>
/// <remarks>
/// The primary and the replica each get their own School Type descriptor while both are writable, then
/// <see cref="PostgresqlReadOnlyReplicaSupport"/> makes the replica read-only at the database level and
/// ends every session that predates the switch. The descriptor GET-many therefore has to select its page
/// without DDL: one that staged its page in a temporary table fails here with SQLSTATE <c>25006</c>. The
/// fixture uses the descriptor-runtime schema because it maps the shared descriptor query fields, which
/// the Student fixture's schema leaves out.
/// </remarks>
public sealed class Given_Postgresql_DescriptorRouting_With_A_ReadOnly_Replica
    : PostgresqlApiIntegrationTestBase
{
    /// <summary>The code value of the one School Type descriptor the primary holds.</summary>
    private const string PrimaryCodeValue = "derivative-routing-primary";

    /// <summary>The code value of the one School Type descriptor the replica holds.</summary>
    private const string ReplicaCodeValue = "derivative-routing-replica";

    private MutableInstanceProvider _provider = null!;

    protected override FixtureKey Fixture => FixtureKey.DescriptorRuntime;

    protected override IReadOnlyList<DataStoreDerivativeType> LeasedDerivatives =>
        [DataStoreDerivativeType.ReadReplica];

    protected override IDataStoreProvider? CreateDataStoreProvider(
        FixtureContext fixture,
        string primaryConnectionString
    )
    {
        _provider = FakeDataStoreProvider.Mutable([
            DerivativeRoutingSupport.ParentOnly(
                ExternalDoublesConstants.StableDataStoreId,
                primaryConnectionString,
                RelationalProviderToken.Postgresql
            ),
        ]);

        return _provider;
    }

    private string ReplicaConnectionString => DerivativeConnectionString(DataStoreDerivativeType.ReadReplica);

    [SetUp]
    public async Task SeedThenMakeTheReplicaReadOnly()
    {
        // Each database is seeded by pointing the parent at it, through the production write path.
        PublishParentOnly(ReplicaConnectionString);
        await DerivativeRoutingSupport.PostSchoolTypeDescriptorAsync(Harness, ReplicaCodeValue);

        PublishParentOnly(PrimaryConnectionString);
        await DerivativeRoutingSupport.PostSchoolTypeDescriptorAsync(Harness, PrimaryCodeValue);

        _provider.Publish([
            DerivativeRoutingSupport.ParentWith(
                ExternalDoublesConstants.StableDataStoreId,
                PrimaryConnectionString,
                RelationalProviderToken.Postgresql,
                new Dictionary<DataStoreDerivativeType, string>
                {
                    [DataStoreDerivativeType.ReadReplica] = ReplicaConnectionString,
                }
            ),
        ]);

        // The replica is already in use when it turns read-only: the host has built its data source for
        // it, and the switch ends every connection that predates it, pooled or not.
        using (HttpResponseMessage warming = await GetSchoolTypeDescriptorsAsync())
        {
            (await ReadCodeValuesAsync(warming))
                .Should()
                .Equal([ReplicaCodeValue], "a read with no snapshot request is routed to the replica");
        }

        await PostgresqlReadOnlyReplicaSupport.MakeReadOnlyAsync(ReplicaConnectionString);
    }

    /// <summary>
    /// Runs whenever the setup above started, including after a failed assertion, so the leased
    /// replica never keeps the setting past this test. The base teardown drops it afterwards.
    /// </summary>
    [TearDown]
    public Task RestoreTheReplicaSetting() =>
        PostgresqlReadOnlyReplicaSupport.RestoreWritableAsync(ReplicaConnectionString);

    [Test]
    public async Task It_serves_descriptor_get_many_with_a_total_count_from_the_read_only_replica()
    {
        using HttpResponseMessage response = await GetSchoolTypeDescriptorsAsync();

        (await ReadCodeValuesAsync(response))
            .Should()
            .Equal(
                [ReplicaCodeValue],
                "a read with no snapshot request is served by the replica, which holds exactly this descriptor"
            );

        response
            .Headers.GetValues(CursorContractSupport.TotalCountHeaderName)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("1", "the total count is computed on the replica too");
    }

    private void PublishParentOnly(string connectionString) =>
        _provider.Publish([
            DerivativeRoutingSupport.ParentOnly(
                ExternalDoublesConstants.StableDataStoreId,
                connectionString,
                RelationalProviderToken.Postgresql
            ),
        ]);

    private Task<HttpResponseMessage> GetSchoolTypeDescriptorsAsync() =>
        DerivativeRoutingSupport.SendAsync(
            Harness,
            HttpMethod.Get,
            $"{DerivativeRoutingSupport.SchoolTypeDescriptorsEndpoint}?totalCount=true"
        );

    /// <summary>
    /// The code values a descriptor GET-many response carries, in response order. Asserts 200 with the
    /// body as the reason, so a regression reports the server's answer, and that every descriptor is in
    /// the marker namespace.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadCodeValuesAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        JsonArray descriptors = JsonNode.Parse(body)!.AsArray();
        descriptors
            .Select(descriptor => descriptor!["namespace"]!.GetValue<string>())
            .Should()
            .OnlyContain(ns => ns == DerivativeRoutingSupport.MarkerSchoolTypeDescriptorNamespace, body);

        return [.. descriptors.Select(descriptor => descriptor!["codeValue"]!.GetValue<string>())];
    }
}
