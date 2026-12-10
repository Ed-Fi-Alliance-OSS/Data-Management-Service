// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics.Metrics;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Logging;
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
    [TestCase(CanonicalWriteTelemetry.StampUpdatesPerTransactionName)]
    public void It_collects_counts_only_while_a_row_instrument_has_a_listener(string counterName)
    {
        using var meter = new Meter("canonical-write-listener-test");
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        telemetry.IsCountCollectionEnabled.Should().BeFalse();

        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter == meter && instrument.Name == counterName)
                {
                    current.EnableMeasurementEvents(instrument);
                }
            };
            listener.Start();
            telemetry.IsCountCollectionEnabled.Should().BeTrue();
        }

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
                CanonicalWriteTelemetry.HistoryInsertsName,
                CanonicalWriteTelemetry.StampUpdatesPerTransactionName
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
    public void It_omits_unavailable_counts_and_zero_counter_increments_but_records_known_zero_size()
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

        names.Should().Equal(CanonicalWriteTelemetry.StampUpdatesPerTransactionName);
    }

    [TestCase(SqlDialect.Pgsql, "postgresql")]
    [TestCase(SqlDialect.Mssql, "sqlserver")]
    public void It_records_each_acknowledged_attempt_size_without_rolled_back_or_unknown_counts(
        SqlDialect dialect,
        string provider
    )
    {
        using var meter = new Meter("canonical-write-attempt-size-test");
        using var listener = CreateListener(meter);
        var sizes = new List<Measurement>();
        Instrument? sizeInstrument = null;
        var totals = new List<long>();
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                if (instrument.Name == CanonicalWriteTelemetry.StampUpdatesPerTransactionName)
                {
                    sizeInstrument = instrument;
                    sizes.Add(new Measurement(instrument.Name, instrument.Unit, value, tags.ToArray()));
                }
                else if (instrument.Name == CanonicalWriteTelemetry.StampUpdatesName)
                {
                    totals.Add(value);
                }
            }
        );
        listener.Start();
        var telemetry = new CanonicalWriteTelemetry(meter, NullLogger.Instance);
        var context = CreateContext() with
        {
            MappingSet = CandidateProbePlannerInputs.CreateDescriptorMappingSet(dialect),
        };
        void Complete(CanonicalWriteOutcome outcome, CanonicalWriteCounts? counts)
        {
            var attempt = new CanonicalWriteAttempt(context, telemetry, TimeProvider.System);
            attempt.BeginStarting();
            var observation = counts is null
                ? new CanonicalWriteCountObservation(null, CanonicalWriteUnavailableReason.ObservationFailed)
                : new CanonicalWriteCountObservation(counts, null);
            attempt.Complete(outcome, observation);
            attempt.Complete(outcome, observation);
        }

        Complete(CanonicalWriteOutcome.Committed, new CanonicalWriteCounts(12, 3));
        Complete(CanonicalWriteOutcome.RolledBack, new CanonicalWriteCounts(8, 2));
        Complete(CanonicalWriteOutcome.CompletionFailed, new CanonicalWriteCounts(9, 1));
        Complete(CanonicalWriteOutcome.Committed, new CanonicalWriteCounts(3, 1));
        Complete(CanonicalWriteOutcome.Committed, new CanonicalWriteCounts(0, 0));
        Complete(CanonicalWriteOutcome.Committed, null);

        sizeInstrument.Should().BeOfType<Histogram<long>>();
        sizes.Select(measurement => (long)measurement.Value).Should().Equal(12, 3, 0);
        sizes
            .Should()
            .AllSatisfy(measurement =>
            {
                measurement.Unit.Should().Be("{row}");
                measurement
                    .Tags.Should()
                    .Contain(new KeyValuePair<string, object?>("resource", "ed-fi.School"));
                measurement.Tags.Should().Contain(new KeyValuePair<string, object?>("operation", "post"));
                measurement.Tags.Should().Contain(new KeyValuePair<string, object?>("provider", provider));
                measurement
                    .Tags.Should()
                    .Contain(
                        new KeyValuePair<string, object?>(
                            "target",
                            DocumentCacheTelemetryTargetLabel.FromTargetKey(TargetKey)
                        )
                    );
            });
        totals.Should().Equal(12, 3);
    }

    [Test]
    public void It_bounds_unavailable_warnings_per_provider_target_and_reason()
    {
        using var meter = new Meter("canonical-write-unavailable-test");
        var logger = new RecordingLogger();
        var clock = new ManualTimeProvider();
        var telemetry = new CanonicalWriteTelemetry(meter, logger, clock);
        CanonicalWriteContext context = CreateContext();

        for (int i = 0; i < 20; i++)
        {
            var attempt = new CanonicalWriteAttempt(context, telemetry, clock);
            attempt.BeginStarting();
            attempt.SetWriteKind(CanonicalWriteKind.Applied);
            attempt.Complete(
                CanonicalWriteOutcome.Committed,
                new CanonicalWriteCountObservation(null, CanonicalWriteUnavailableReason.StatisticsDisabled)
            );
        }

        logger.Warnings.Should().ContainSingle();
        logger.Warnings[0].Should().Contain("postgresql").And.Contain("statisticsDisabled");
        logger.Warnings[0].Should().Contain(DocumentCacheTelemetryTargetLabel.FromTargetKey(TargetKey));

        telemetry.RecordUnavailable(
            context with
            {
                Resource = new QualifiedResourceName("ed-fi", "Student"),
                Operation = CanonicalWriteOperation.Put,
            },
            CanonicalWriteUnavailableReason.StatisticsDisabled
        );
        logger
            .Warnings.Should()
            .ContainSingle("resource and operation do not multiply prerequisite warnings");

        telemetry.RecordUnavailable(
            context with
            {
                TargetKey = DocumentCacheTargetKey.Create("tenant-b", 8),
            },
            CanonicalWriteUnavailableReason.StatisticsDisabled
        );
        telemetry.RecordUnavailable(context, CanonicalWriteUnavailableReason.ObservationFailed);
        telemetry.RecordUnavailable(
            context with
            {
                MappingSet = CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Mssql),
            },
            CanonicalWriteUnavailableReason.StatisticsDisabled
        );
        logger.Warnings.Should().HaveCount(4);

        clock.Advance(TimeSpan.FromMinutes(5));
        telemetry.RecordUnavailable(context, CanonicalWriteUnavailableReason.StatisticsDisabled);
        logger.Warnings.Should().HaveCount(5, "a persistent prerequisite failure remains diagnosable");
    }

    [Test]
    public void It_coalesces_concurrent_unavailable_warnings()
    {
        using var meter = new Meter("canonical-write-concurrent-warning-test");
        var logger = new RecordingLogger();
        var telemetry = new CanonicalWriteTelemetry(meter, logger);
        CanonicalWriteContext context = CreateContext();

        Parallel.For(0, 20, _ =>
            telemetry.RecordUnavailable(context, CanonicalWriteUnavailableReason.MissingInventory)
        );

        logger.Warnings.Should().ContainSingle();
    }

    [Test]
    public void It_caps_warning_volume_during_target_churn_and_releases_the_budget_next_window()
    {
        using var meter = new Meter("canonical-write-warning-budget-test");
        var logger = new RecordingLogger();
        var clock = new ManualTimeProvider();
        var telemetry = new CanonicalWriteTelemetry(meter, logger, clock);
        CanonicalWriteContext context = CreateContext();

        for (int i = 1; i <= 1100; i++)
        {
            telemetry.RecordUnavailable(
                context with
                {
                    TargetKey = DocumentCacheTargetKey.Create("tenant-a", i),
                },
                CanonicalWriteUnavailableReason.StatisticsDisabled
            );
        }
        logger.Warnings.Should().HaveCount(1024);
        telemetry.RecordUnavailable(context, CanonicalWriteUnavailableReason.ObservationFailed);
        logger.Warnings.Should().HaveCount(1024);

        clock.Advance(TimeSpan.FromMinutes(5));
        telemetry.RecordUnavailable(context, CanonicalWriteUnavailableReason.ObservationFailed);
        logger.Warnings.Should().HaveCount(1025);
        logger.Warnings[^1].Should().Contain("observationFailed");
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
                CanonicalWriteTelemetry.HistoryInsertsName,
                CanonicalWriteTelemetry.StampUpdatesPerTransactionName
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

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (Warnings)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }
    }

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
