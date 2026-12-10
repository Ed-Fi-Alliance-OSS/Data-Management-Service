// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_CanonicalWriteAttempt
{
    [Test]
    public void It_records_once_and_publishes_counts_only_for_an_acknowledged_commit()
    {
        var clock = new StepTimeProvider();
        var telemetry = new RecordingTelemetry();
        var attempt = new CanonicalWriteAttempt(null!, telemetry, clock);

        attempt.BeginStarting();
        attempt.SetWriteKind(CanonicalWriteKind.Applied);
        clock.Advance(10);
        attempt.Complete(
            CanonicalWriteOutcome.Committed,
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(2, 3), null)
        );
        attempt.Complete(
            CanonicalWriteOutcome.CompletionFailed,
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(7, 11), null)
        );

        telemetry.DurationCount.Should().Be(1);
        telemetry.LastOutcome.Should().Be(CanonicalWriteOutcome.Committed);
        telemetry.LastKind.Should().Be(CanonicalWriteKind.Applied);
        telemetry.LastDuration.Should().Be(TimeSpan.FromMilliseconds(10));
        telemetry.Counts.Should().Be(new CanonicalWriteCounts(2, 3));
    }

    [Test]
    public void It_excludes_work_before_begin_and_does_not_publish_rolled_back_counts()
    {
        var clock = new StepTimeProvider();
        var telemetry = new RecordingTelemetry();
        var attempt = new CanonicalWriteAttempt(null!, telemetry, clock);

        clock.Advance(500);
        attempt.BeginStarting();
        clock.Advance(60);
        attempt.Complete(
            CanonicalWriteOutcome.RolledBack,
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(2, 3), null)
        );

        telemetry.LastDuration.Should().Be(TimeSpan.FromMilliseconds(60));
        telemetry.Counts.Should().BeNull();
    }

    [Test]
    public void It_publishes_only_the_acknowledged_retry_attempt_counts()
    {
        var clock = new StepTimeProvider();
        var telemetry = new RecordingTelemetry();
        var rolledBackAttempt = new CanonicalWriteAttempt(null!, telemetry, clock);
        rolledBackAttempt.BeginStarting();
        rolledBackAttempt.SetWriteKind(CanonicalWriteKind.Applied);
        rolledBackAttempt.Complete(
            CanonicalWriteOutcome.RolledBack,
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(4, 7), null)
        );

        var acknowledgedRetry = new CanonicalWriteAttempt(null!, telemetry, clock);
        acknowledgedRetry.BeginStarting();
        acknowledgedRetry.SetWriteKind(CanonicalWriteKind.Applied);
        acknowledgedRetry.Complete(
            CanonicalWriteOutcome.Committed,
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(1, 2), null)
        );

        telemetry.DurationCount.Should().Be(2);
        telemetry.LastOutcome.Should().Be(CanonicalWriteOutcome.Committed);
        telemetry.Counts.Should().Be(new CanonicalWriteCounts(1, 2));
    }

    [Test]
    public void It_does_not_publish_counts_when_commit_acknowledgement_is_uncertain()
    {
        var clock = new StepTimeProvider();
        var telemetry = new RecordingTelemetry();
        var attempt = new CanonicalWriteAttempt(null!, telemetry, clock);
        attempt.BeginStarting();
        attempt.SetWriteKind(CanonicalWriteKind.Applied);
        attempt.Complete(
            CanonicalWriteOutcome.CompletionFailed,
            new CanonicalWriteCountObservation(new CanonicalWriteCounts(1, 1), null)
        );

        telemetry.LastOutcome.Should().Be(CanonicalWriteOutcome.CompletionFailed);
        telemetry.Counts.Should().BeNull();
    }

    private sealed class RecordingTelemetry : ICanonicalWriteTelemetry
    {
        public bool IsCountCollectionEnabled => true;

        public int DurationCount { get; private set; }
        public CanonicalWriteOutcome LastOutcome { get; private set; }
        public CanonicalWriteKind LastKind { get; private set; }
        public TimeSpan LastDuration { get; private set; }
        public CanonicalWriteCounts? Counts { get; private set; }

        public void RecordDuration(
            CanonicalWriteContext context,
            CanonicalWriteKind kind,
            CanonicalWriteOutcome outcome,
            TimeSpan elapsed
        )
        {
            DurationCount++;
            LastOutcome = outcome;
            LastKind = kind;
            LastDuration = elapsed;
        }

        public void RecordCommittedCounts(CanonicalWriteContext context, CanonicalWriteCounts counts) =>
            Counts = counts;

        public void RecordUnavailable(
            CanonicalWriteContext context,
            CanonicalWriteUnavailableReason reason
        ) => _ = reason;
    }

    private sealed class StepTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _timestamp;

        public void Advance(int milliseconds) => _timestamp += milliseconds;
    }
}
