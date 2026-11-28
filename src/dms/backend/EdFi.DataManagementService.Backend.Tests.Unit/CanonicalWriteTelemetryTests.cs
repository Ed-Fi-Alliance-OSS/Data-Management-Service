// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics.Metrics;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
[NonParallelizable]
public class Given_CanonicalWriteTelemetry
{
    private static readonly QualifiedResourceName Resource = new("ed-fi", "School");
    private static readonly DocumentCacheTargetKey TargetKey = DocumentCacheTargetKey.Create("tenant-a", 7);

    [TestCase(CanonicalWriteTelemetry.StampUpdatesName)]
    [TestCase(CanonicalWriteTelemetry.HistoryInsertsName)]
    public void It_collects_counts_only_while_a_row_counter_has_a_listener(string counterName)
    {
        using var meter = new Meter("canonical-write-listener-test");
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        telemetry.IsCountCollectionEnabled.Should().BeFalse();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter == meter && instrument.Name == counterName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.Start();
        telemetry.IsCountCollectionEnabled.Should().BeTrue();

        listener.Dispose();
        telemetry.IsCountCollectionEnabled.Should().BeFalse();
    }

    [Test]
    public void It_records_exact_names_units_and_origin_tags()
    {
        using var meter = new Meter(CanonicalWriteTelemetry.MeterName);
        using var listener = CreateListener(meter);
        List<Measurement> measurements = [];
        listener.SetMeasurementEventCallback<double>(
            (instrument, value, tags, _) =>
                measurements.Add(new Measurement(instrument.Name, instrument.Unit, value, tags.ToArray()))
        );
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
                measurements.Add(new Measurement(instrument.Name, instrument.Unit, value, tags.ToArray()))
        );
        listener.Start();

        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        var context = CreateContext();
        telemetry.RecordDuration(
            context,
            CanonicalWriteKind.Applied,
            CanonicalWriteOutcome.Committed,
            TimeSpan.FromMilliseconds(12)
        );
        telemetry.RecordCommittedCounts(context, new CanonicalWriteCounts(2, 3));

        measurements
            .Select(m => m.Name)
            .Should()
            .BeEquivalentTo(
                CanonicalWriteTelemetry.TransactionDurationName,
                CanonicalWriteTelemetry.StampUpdatesName,
                CanonicalWriteTelemetry.HistoryInsertsName
            );
        Measurement duration = measurements.Single(m =>
            m.Name == CanonicalWriteTelemetry.TransactionDurationName
        );
        duration.Unit.Should().Be("ms");
        duration.Tags.Should().Contain(new KeyValuePair<string, object?>("resource", "ed-fi.School"));
        duration.Tags.Should().Contain(new KeyValuePair<string, object?>("operation", "post"));
        duration.Tags.Should().Contain(new KeyValuePair<string, object?>("provider", "postgresql"));
        duration
            .Tags.Should()
            .Contain(
                new KeyValuePair<string, object?>(
                    "target",
                    DocumentCacheTelemetryTargetLabel.FromTargetKey(TargetKey)
                )
            );
        duration.Tags.Should().Contain(new KeyValuePair<string, object?>("outcome", "committed"));
        duration.Tags.Should().Contain(new KeyValuePair<string, object?>("write_kind", "applied"));
    }

    [Test]
    public void It_omits_unavailable_counts_and_does_not_emit_zero_increments()
    {
        using var meter = new Meter(CanonicalWriteTelemetry.MeterName);
        using var listener = CreateListener(meter);
        List<string> names = [];
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => names.Add(instrument.Name));
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => names.Add(instrument.Name));
        listener.Start();

        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        telemetry.RecordCommittedCounts(CreateContext(), new CanonicalWriteCounts(0, 0));
        telemetry.RecordUnavailable(CreateContext(), CanonicalWriteUnavailableReason.ObservationFailed);

        names.Should().BeEmpty();
    }

    [Test]
    public void It_contains_sink_and_warning_logger_failures()
    {
        using var meter = new Meter(CanonicalWriteTelemetry.MeterName);
        using var listener = CreateListener(meter);
        List<string> attempted = [];
        listener.SetMeasurementEventCallback<double>(
            (instrument, _, _, _) =>
            {
                attempted.Add(instrument.Name);
                throw new InvalidOperationException("sink failed");
            }
        );
        listener.SetMeasurementEventCallback<long>(
            (instrument, _, _, _) =>
            {
                attempted.Add(instrument.Name);
                throw new InvalidOperationException("sink failed");
            }
        );
        listener.Start();
        var telemetry = new CanonicalWriteTelemetry(meter, new ThrowingLogger());

        Action record = () =>
        {
            telemetry.RecordDuration(
                CreateContext(),
                CanonicalWriteKind.None,
                CanonicalWriteOutcome.BeginFailed,
                TimeSpan.FromMilliseconds(1)
            );
            telemetry.RecordCommittedCounts(CreateContext(), new CanonicalWriteCounts(1, 1));
            telemetry.RecordUnavailable(CreateContext(), CanonicalWriteUnavailableReason.ObservationFailed);
        };

        record.Should().NotThrow();
        attempted
            .Should()
            .BeEquivalentTo(
                CanonicalWriteTelemetry.TransactionDurationName,
                CanonicalWriteTelemetry.StampUpdatesName,
                CanonicalWriteTelemetry.HistoryInsertsName
            );
    }

    private static CanonicalWriteContext CreateContext() =>
        new(
            Resource,
            CanonicalWriteOperation.Post,
            CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql),
            TargetKey
        );

    private static MeterListener CreateListener(Meter meter)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (ReferenceEquals(instrument.Meter, meter))
            {
                target.EnableMeasurementEvents(instrument);
            }
        };
        return listener;
    }

    private sealed record Measurement(
        string Name,
        string? Unit,
        object Value,
        KeyValuePair<string, object?>[] Tags
    );

    private sealed class ThrowingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => throw new InvalidOperationException("logger failed");
    }
}
