// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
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
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_recovers_a_failed_baseline_or_propagates_when_recovery_fails(bool failRecovery)
    {
        var model = CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model;
        var observer = new PostgresqlCanonicalWriteCountObserver(model);
        IRelationalWriteSession session = A.Fake<IRelationalWriteSession>();
        var failure = new ObservationDbException();
        var commands = new List<string>();
        A.CallTo(() => session.CreateCommand(A<RelationalCommand>._))
            .ReturnsLazily(
                (RelationalCommand command) =>
                {
                    commands.Add(command.CommandText);
                    if (command.CommandText.Contains("pg_stat_xact_all_tables", StringComparison.Ordinal))
                    {
                        throw failure;
                    }
                    if (
                        failRecovery
                        && command.CommandText.StartsWith("ROLLBACK TO SAVEPOINT ", StringComparison.Ordinal)
                    )
                    {
                        throw new ObservationDbException();
                    }
                    return A.Fake<DbCommand>();
                }
            );

        if (failRecovery)
        {
            Func<Task> prepare = () => observer.PrepareAsync(session, CancellationToken.None);
            (await prepare.Should().ThrowAsync<ObservationDbException>()).Which.Should().BeSameAs(failure);
            A.CallTo(() => session.ReportDatabaseFailure(failure)).MustHaveHappenedOnceExactly();
        }
        else
        {
            await observer.PrepareAsync(session, CancellationToken.None);
            int baselineCommands = commands.Count;
            CanonicalWriteCountObservation result = await observer.CompleteAsync(
                session,
                CanonicalWriteKind.Applied,
                CancellationToken.None
            );

            result.Counts.Should().BeNull();
            result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
            commands.Count.Should().Be(baselineCommands, "an unavailable baseline cannot produce a delta");
            commands[^2].Should().StartWith("ROLLBACK TO SAVEPOINT ");
            commands[^1].Should().StartWith("RELEASE SAVEPOINT ");
            A.CallTo(() => session.ReportDatabaseFailure(A<DbException>._)).MustNotHaveHappened();
        }
    }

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

    private sealed class ObservationDbException : DbException;
}
