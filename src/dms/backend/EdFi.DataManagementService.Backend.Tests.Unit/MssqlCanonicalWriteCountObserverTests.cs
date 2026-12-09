// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Tests.Common;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_Mssql_CanonicalWriteObservation
{
    private const string Token = "d682f7f608784d948034c34d3dd098a7";

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_propagates_inflight_provider_cancellation_only_after_disarming_or_retiring_the_pool(
        bool cleanupFails
    )
    {
        using var connection = new SqlConnection();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var poolClearing = A.Fake<ISqlServerPoolClearing>();
        var telemetry = A.Fake<ICanonicalWriteTelemetry>();
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("ed-fi", "School"),
            CanonicalWriteOperation.Put,
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Mssql),
            null
        );
        var commands = new List<string>();
        Task<MssqlCanonicalWriteCountObserver> prepare = MssqlCanonicalWriteCountObserver.PrepareAsync(
            connection,
            context,
            new CanonicalWriteCapability(true, null),
            poolClearing,
            telemetry,
            cancellation.Token,
            executeNonQueryAsync: (command, token) =>
            {
                commands.Add(command.CommandText);
                if (commands.Count == 1)
                {
                    token.Should().Be(cancellation.Token);
                    started.TrySetResult();
                    return reply.Task;
                }
                token.Should().Be(CancellationToken.None, "cleanup must not inherit the cancelled token");
                return cleanupFails
                    ? Task.FromException<int>(SqlExceptionTestFactory.Create(16))
                    : Task.FromResult(0);
            }
        );
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync();
            reply.SetException(SqlExceptionTestFactory.Create(11));
            Func<Task> attempt = async () => await prepare.WaitAsync(TimeSpan.FromSeconds(10));
            (await attempt.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should()
                .Be(cancellation.Token);
            commands.Should().HaveCount(2);
            A.CallTo(() =>
                    telemetry.RecordUnavailable(context, CanonicalWriteUnavailableReason.ObservationFailed)
                )
                .MustNotHaveHappened();
            commands[1].Should().Be("EXEC sys.sp_set_session_context @key = @contextKey, @value = NULL;");
            if (cleanupFails)
            {
                A.CallTo(() => poolClearing.ClearPool(connection)).MustHaveHappenedOnceExactly();
            }
            else
            {
                A.CallTo(() => poolClearing.ClearPool(connection)).MustNotHaveHappened();
            }
        }
        finally
        {
            reply.TrySetCanceled();
        }
    }

    [TestCase(16, false)]
    [TestCase(19, false)]
    [TestCase(20, true)]
    [TestCase(25, true)]
    public void It_recognizes_fatal_cleanup_errors_even_before_the_public_connection_state_changes(
        byte severity,
        bool expectedDiscarded
    )
    {
        // SqlException.Class exposes only the first error. A later fatal error still breaks the session.
        SqlException exception = SqlExceptionTestFactory.Create(16, severity);

        MssqlCanonicalWriteCountObserver
            .IsSessionDiscarded(true, ConnectionState.Open, exception)
            .Should()
            .Be(expectedDiscarded);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_retries_failed_arming_cleanup_only_when_pool_retirement_also_failed(
        bool failFirstRetirement
    )
    {
        // A closed connection deterministically fails both arming and SQL cleanup.
        using var connection = new SqlConnection();
        var poolClearing = A.Fake<ISqlServerPoolClearing>();
        int retirements = 0;
        A.CallTo(() => poolClearing.ClearPool(connection))
            .Invokes(() =>
            {
                retirements++;
                if (failFirstRetirement && retirements == 1)
                {
                    throw new InvalidOperationException("Pool retirement failed.");
                }
            });
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("ed-fi", "School"),
            CanonicalWriteOperation.Put,
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Mssql),
            null
        );
        var observer = await MssqlCanonicalWriteCountObserver.PrepareAsync(
            connection,
            context,
            new CanonicalWriteCapability(true, null),
            poolClearing,
            A.Fake<ICanonicalWriteTelemetry>(),
            CancellationToken.None
        );
        retirements.Should().Be(1, "failed arming must attempt cleanup before returning");

        await observer.DisposeAsync();
#pragma warning disable S3966 // Repeated disposal is deliberate: idempotence is the assertion.
        await observer.DisposeAsync();
#pragma warning restore S3966

        retirements.Should().Be(failFirstRetirement ? 2 : 1);
        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );
        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ObservationFailed);
    }

    [TestCase(true, ConnectionState.Closed, true)]
    [TestCase(true, ConnectionState.Broken, true)]
    [TestCase(true, ConnectionState.Open, false)]
    [TestCase(false, ConnectionState.Closed, false)]
    public void It_skips_pool_retirement_only_when_an_opened_session_was_discarded(
        bool openWhenPrepared,
        ConnectionState currentState,
        bool expectedDiscarded
    )
    {
        MssqlCanonicalWriteCountObserver
            .IsSessionDiscarded(openWhenPrepared, currentState)
            .Should()
            .Be(expectedDiscarded);
    }

    [TestCase("MissingInventory")]
    [TestCase("InvalidDefinition")]
    [TestCase("MetadataUnavailable")]
    public async Task It_preserves_the_unavailable_capability_without_arming_the_protocol(
        string unavailableReason
    )
    {
        var reason = Enum.Parse<CanonicalWriteUnavailableReason>(unavailableReason);
        using var connection = new SqlConnection();
        var context = new CanonicalWriteContext(
            new QualifiedResourceName("ed-fi", "School"),
            CanonicalWriteOperation.Put,
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Mssql),
            null
        );
        await using var observer = await MssqlCanonicalWriteCountObserver.PrepareAsync(
            connection,
            context,
            new CanonicalWriteCapability(false, reason),
            new SqlClientPoolClearing(),
            new CanonicalWriteTelemetry(NullLogger<CanonicalWriteTelemetry>.Instance),
            CancellationToken.None
        );

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(reason);
    }

    [Test]
    public async Task It_accumulates_only_exact_matching_protocol_messages()
    {
        await using var observer = new MssqlCanonicalWriteCountObserver(Token);
        observer.ObserveMessage("ordinary informational message");
        observer.ObserveMessage($"DMS1017|1|{Token}|2|1");
        observer.ObserveMessage($"DMS1017|1|{Token}|3|0");

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(5, 1));
        result.Reason.Should().BeNull();
    }

    [TestCase("DMS1017|2|d682f7f608784d948034c34d3dd098a7|2|1")]
    [TestCase("DMS1017|1|00000000000000000000000000000000|2|1")]
    [TestCase("DMS1017|1|d682f7f608784d948034c34d3dd098a7|-1|1")]
    [TestCase("DMS1017|1|d682f7f608784d948034c34d3dd098a7|9223372036854775808|1")]
    [TestCase("DMS1017|1|d682f7f608784d948034c34d3dd098a7|1")]
    public async Task It_invalidates_malformed_or_mismatched_protocol_messages(string message)
    {
        await using var observer = new MssqlCanonicalWriteCountObserver(Token);
        observer.ObserveMessage($"DMS1017|1|{Token}|1|0");
        observer.ObserveMessage(message);

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ProtocolInvalid);
    }

    [Test]
    public async Task It_reports_noop_as_known_zero_without_a_protocol_message()
    {
        await using var observer = new MssqlCanonicalWriteCountObserver(Token);

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.NoOp,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(0, 0));
    }

    [Test]
    public async Task It_does_not_hide_invalid_protocol_messages_behind_a_noop()
    {
        await using var observer = new MssqlCanonicalWriteCountObserver(Token);
        observer.ObserveMessage($"DMS1017|1|{Token}|-1|0");

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.NoOp,
            CancellationToken.None
        );

        result.Counts.Should().BeNull();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.ProtocolInvalid);
    }

    [Test]
    public async Task It_preserves_observed_work_even_if_the_owner_marks_a_noop()
    {
        await using var observer = new MssqlCanonicalWriteCountObserver(Token);
        observer.ObserveMessage($"DMS1017|1|{Token}|1|2");

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.NoOp,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(1, 2));
    }

    [Test]
    public async Task It_preserves_known_noop_zero_when_protocol_setup_was_unavailable()
    {
        await using var observer = new MssqlCanonicalWriteCountObserver(
            Token,
            CanonicalWriteUnavailableReason.MissingInventory
        );

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.NoOp,
            CancellationToken.None
        );

        result.Counts.Should().Be(new CanonicalWriteCounts(0, 0));
        result.Reason.Should().BeNull();
    }

    [Test]
    public async Task It_ignores_late_observations_after_disposal()
    {
        using var connection = new SqlConnection();
        var observer = new MssqlCanonicalWriteCountObserver(
            connection,
            Token,
            new SqlClientPoolClearing(),
            _ => { }
        );
        observer.ObserveMessage($"DMS1017|1|{Token}|2|1");

        await observer.DisposeAsync();

        observer.ObserveMessage($"DMS1017|1|{Token}|3|4");
        var result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );
        result.Counts.Should().Be(new CanonicalWriteCounts(2, 1));
    }
}
