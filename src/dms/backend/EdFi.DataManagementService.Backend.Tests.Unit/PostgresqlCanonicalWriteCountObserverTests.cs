// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Postgresql;
using EdFi.DataManagementService.Backend.Tests.Common;
using FakeItEasy;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_PostgresqlCanonicalWriteCountObserver
{
    [Test]
    public void It_subtracts_the_attempt_baseline_from_the_ending_statistics()
    {
        CanonicalWriteCountObservation result = PostgresqlCanonicalWriteCountObserver.Subtract(
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(4, 7), null),
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(6, 10), null)
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(2, 3));
        result.Reason.Should().BeNull();
    }

    [Test]
    public void It_marks_decreasing_statistics_as_unavailable()
    {
        CanonicalWriteCountObservation result = PostgresqlCanonicalWriteCountObserver.Subtract(
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(4, 7), null),
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(3, 8), null)
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
    }

    [Test]
    public void It_preserves_an_unavailable_baseline_reason()
    {
        CanonicalWriteCountObservation result = PostgresqlCanonicalWriteCountObserver.Subtract(
            new CanonicalWriteCountObservation(null, CanonicalWriteUnavailableReason.StatisticsDisabled),
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(6, 10), null)
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.StatisticsDisabled);
    }

    [Test]
    public async Task It_returns_known_zero_for_a_no_op_without_running_an_observation_query()
    {
        var model = CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model;
        var observer = new PostgresqlCanonicalWriteCountObserver(model);
        IRelationalWriteSession session = A.Fake<IRelationalWriteSession>();

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            session,
            CanonicalWriteKind.NoOp,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(0, 0));
        result.Reason.Should().BeNull();
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._)).MustNotHaveHappened();
    }
}
