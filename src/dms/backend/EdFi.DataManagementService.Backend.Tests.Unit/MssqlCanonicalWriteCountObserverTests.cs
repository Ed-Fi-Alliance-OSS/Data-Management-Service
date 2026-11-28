// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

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
            new CanonicalWriteTelemetry(NullLogger.Instance),
            CancellationToken.None
        );

        CanonicalWriteCountObservation result = await observer.CompleteAsync(
            A.Fake<IRelationalWriteSession>(),
            CanonicalWriteKind.Applied,
            CancellationToken.None
        );

        observer.IsSubscribed.Should().BeFalse();
        result.Counts.Should().BeNull();
        result.Reason.Should().Be(reason);
    }

    [Test]
    public async Task It_accumulates_only_exact_matching_protocol_messages()
    {
        await using var observer = MssqlCanonicalWriteCountObserver.ForTesting(Token);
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

    [Test]
    public async Task It_accumulates_each_protocol_message_from_one_info_message_event()
    {
        await using var observer = MssqlCanonicalWriteCountObserver.ForTesting(Token);
        observer.ObserveMessages([
            "ordinary informational message",
            $"DMS1017|1|{Token}|2|1",
            $"DMS1017|1|{Token}|3|0",
        ]);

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
        await using var observer = MssqlCanonicalWriteCountObserver.ForTesting(Token);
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
        await using var observer = MssqlCanonicalWriteCountObserver.ForTesting(Token);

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
        await using var observer = MssqlCanonicalWriteCountObserver.ForTesting(Token);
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
        await using var observer = MssqlCanonicalWriteCountObserver.ForTesting(Token);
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
        await using var observer = MssqlCanonicalWriteCountObserver.ForTestingUnavailable(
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
    public async Task It_removes_its_info_message_handler_on_disposal()
    {
        using var connection = new SqlConnection();
        var observer = MssqlCanonicalWriteCountObserver.ForTesting(connection, Token);
        observer.IsSubscribed.Should().BeTrue();

        await observer.DisposeAsync();

        observer.IsSubscribed.Should().BeFalse();
    }
}
