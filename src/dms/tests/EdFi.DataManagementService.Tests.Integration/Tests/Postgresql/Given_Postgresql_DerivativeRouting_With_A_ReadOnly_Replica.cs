// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Tests.Integration.Doubles;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;
using FluentAssertions;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Reads routed to a PostgreSQL read replica whose database refuses every write, as a hot standby or a
/// read-only deployment does.
/// </summary>
/// <remarks>
/// The replica is seeded while it is still writable, then made read-only at the database level, so
/// every session opened afterwards starts its transactions read-only. Every session that predates the
/// setting, including one the setup holds open for the purpose, is terminated and its termination is
/// verified, so no request can reach the replica through a writable session. The PostgreSQL GET-many
/// therefore has to select its page keyset without DDL: a GET-many that staged the keyset in a
/// temporary table fails here with <c>25006: cannot execute DROP TABLE in a read-only transaction</c>.
/// <see cref="PostgresqlReadOnlyReplicaSupport"/> makes the switch and undoes it.
/// </remarks>
public sealed class Given_Postgresql_DerivativeRouting_With_A_ReadOnly_Replica
    : PostgresqlApiIntegrationTestBase
{
    private MutableInstanceProvider _provider = null!;

    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    // The snapshot is leased only because the shared seeding writes all three databases, which keeps the
    // replica's marker and count distinguishable from the primary's. No request here selects it.
    protected override IReadOnlyList<DataStoreDerivativeType> LeasedDerivatives =>
        [DataStoreDerivativeType.ReadReplica, DataStoreDerivativeType.Snapshot];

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
        await DerivativeRoutingSupport.SeedDistinguishableStudentsAsync(
            Harness,
            _provider,
            ExternalDoublesConstants.StableDataStoreId,
            RelationalProviderToken.Postgresql,
            PrimaryConnectionString,
            ReplicaConnectionString,
            DerivativeConnectionString(DataStoreDerivativeType.Snapshot)
        );

        // The replica is already in use when it turns read-only: the host has built its data source for
        // it, and the switch ends every connection that predates it, pooled or not.
        using (
            HttpResponseMessage warming = await DerivativeRoutingSupport.SendAsync(
                Harness,
                HttpMethod.Get,
                DerivativeRoutingSupport.StudentsEndpoint
            )
        )
        {
            (await DerivativeRoutingSupport.ReadServingDatabaseAsync(warming))
                .Should()
                .Be(DerivativeRoutingSupport.ReplicaStudentUniqueId);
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
    public async Task It_serves_get_many_with_a_total_count_from_the_read_only_replica()
    {
        using HttpResponseMessage response = await DerivativeRoutingSupport.SendAsync(
            Harness,
            HttpMethod.Get,
            $"{DerivativeRoutingSupport.StudentsEndpoint}?totalCount=true"
        );

        // Asserts 200 with the body as the reason, so a regression reports the server's answer.
        IReadOnlyList<string> studentUniqueIds = await DerivativeRoutingSupport.ReadStudentUniqueIdsAsync(
            response
        );

        studentUniqueIds
            .Should()
            .BeEquivalentTo(
                [
                    DerivativeRoutingSupport.ReplicaStudentUniqueId,
                    $"{DerivativeRoutingSupport.ReplicaStudentUniqueId}-1",
                ],
                "a read with no snapshot request is served by the replica, which holds exactly these Students"
            );

        response
            .Headers.GetValues(CursorContractSupport.TotalCountHeaderName)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                DerivativeRoutingSupport.ReplicaStudentCount.ToString(CultureInfo.InvariantCulture),
                "the total count is computed on the replica too"
            );
    }
}
