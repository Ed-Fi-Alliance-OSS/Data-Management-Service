// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Backend;

internal sealed class CanonicalWriteTelemetry : ICanonicalWriteTelemetry
{
    internal const string MeterName = "EdFi.DataManagementService.CanonicalWrite";
    internal const string TransactionDurationName = "edfi.dms.canonical_write.transaction.duration";
    internal const string StampUpdatesName = "edfi.dms.canonical_write.stamp_updates";
    internal const string HistoryInsertsName = "edfi.dms.canonical_write.history_inserts";
    internal const string StampUpdatesPerTransactionName =
        "edfi.dms.canonical_write.stamp_updates_per_transaction";

    private static readonly Meter SharedMeter = new(MeterName);
    private readonly Histogram<double> _transactionDuration;
    private readonly Counter<long> _stampUpdates;
    private readonly Counter<long> _historyInserts;
    private readonly Histogram<long> _stampUpdatesPerTransaction;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _warningGate = new();
    private readonly HashSet<UnavailableWarningKey> _unavailableWarnings = new();
    private long _warningWindowStartedAt;
    private const int MaximumWarningEntries = 1024;
    private static readonly TimeSpan UnavailableWarningInterval = TimeSpan.FromMinutes(5);

    public CanonicalWriteTelemetry(ILogger<CanonicalWriteTelemetry> logger, TimeProvider? timeProvider = null)
        : this(SharedMeter, logger, timeProvider) { }

    internal CanonicalWriteTelemetry(Meter meter, ILogger logger, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(meter);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _warningWindowStartedAt = _timeProvider.GetTimestamp();
        _transactionDuration = meter.CreateHistogram<double>(TransactionDurationName, "ms");
        _stampUpdates = meter.CreateCounter<long>(StampUpdatesName, "{row}");
        _historyInserts = meter.CreateCounter<long>(HistoryInsertsName, "{row}");
        _stampUpdatesPerTransaction = meter.CreateHistogram<long>(StampUpdatesPerTransactionName, "{row}");
    }

    public bool IsCountCollectionEnabled =>
        _stampUpdates.Enabled || _historyInserts.Enabled || _stampUpdatesPerTransaction.Enabled;

    public void RecordDuration(
        CanonicalWriteContext context,
        CanonicalWriteKind kind,
        CanonicalWriteOutcome outcome,
        TimeSpan elapsed
    )
    {
        try
        {
            TagList tags = CreateTags(context);
            tags.Add("outcome", Label(outcome));
            tags.Add("write_kind", Label(kind));
            _transactionDuration.Record(Math.Max(0, elapsed.TotalMilliseconds), tags);
        }
        catch (Exception exception)
        {
            LogFailure(context, "duration", exception);
        }
    }

    public void RecordCommittedCounts(CanonicalWriteContext context, CanonicalWriteCounts counts)
    {
        TagList tags = CreateTags(context);
        if (counts.StampUpdates > 0)
        {
            try
            {
                _stampUpdates.Add(counts.StampUpdates, tags);
            }
            catch (Exception exception)
            {
                LogFailure(context, "stamp_updates", exception);
            }
        }

        if (counts.HistoryInserts > 0)
        {
            try
            {
                _historyInserts.Add(counts.HistoryInserts, tags);
            }
            catch (Exception exception)
            {
                LogFailure(context, "history_inserts", exception);
            }
        }

        try
        {
            _stampUpdatesPerTransaction.Record(counts.StampUpdates, tags);
        }
        catch (Exception exception)
        {
            LogFailure(context, "stamp_updates_per_transaction", exception);
        }
    }

    public void RecordUnavailable(CanonicalWriteContext context, CanonicalWriteUnavailableReason reason)
    {
        try
        {
            string target = DocumentCacheTelemetryTargetLabel.FromTargetKey(context.TargetKey);
            var key = new UnavailableWarningKey(context.MappingSet.Key.Dialect, target, reason);
            lock (_warningGate)
            {
                long now = _timeProvider.GetTimestamp();
                if (_timeProvider.GetElapsedTime(_warningWindowStartedAt, now) >= UnavailableWarningInterval)
                {
                    _unavailableWarnings.Clear();
                    _warningWindowStartedAt = now;
                }

                // Cap both retained state and total warnings, including under target churn.
                if (_unavailableWarnings.Count == MaximumWarningEntries || !_unavailableWarnings.Add(key))
                {
                    return;
                }
            }

            _logger.LogWarning(
                "Canonical write counts unavailable provider {Provider} target {Target} resource {Resource} operation {Operation} reason {Reason}",
                Provider(context.MappingSet.Key.Dialect),
                target,
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    $"{context.Resource.ProjectName}.{context.Resource.ResourceName}"
                ),
                Label(context.Operation),
                Label(reason)
            );
        }
        catch
        {
            // Unavailability diagnostics are best-effort.
        }
    }

    private readonly record struct UnavailableWarningKey(
        SqlDialect Dialect,
        string Target,
        CanonicalWriteUnavailableReason Reason
    );

    private static TagList CreateTags(CanonicalWriteContext context) =>
        [
            new(
                "resource",
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    $"{context.Resource.ProjectName}.{context.Resource.ResourceName}"
                )
            ),
            new("operation", Label(context.Operation)),
            new("provider", Provider(context.MappingSet.Key.Dialect)),
            new("target", DocumentCacheTelemetryTargetLabel.FromTargetKey(context.TargetKey)),
        ];

    private static string Provider(SqlDialect dialect) =>
        dialect switch
        {
            SqlDialect.Pgsql => RelationalProviderToken.Postgresql.Value,
            SqlDialect.Mssql => RelationalProviderToken.SqlServer.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect."),
        };

    private static string Label(CanonicalWriteOperation value) =>
        value switch
        {
            CanonicalWriteOperation.Post => "post",
            CanonicalWriteOperation.Put => "put",
            CanonicalWriteOperation.Delete => "delete",
            _ => throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "Unsupported canonical write operation."
            ),
        };

    private static string Label(CanonicalWriteKind value) =>
        value switch
        {
            CanonicalWriteKind.None => "none",
            CanonicalWriteKind.Applied => "applied",
            CanonicalWriteKind.NoOp => "noop",
            _ => throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "Unsupported canonical write kind."
            ),
        };

    private static string Label(CanonicalWriteOutcome value) =>
        value switch
        {
            CanonicalWriteOutcome.Committed => "committed",
            CanonicalWriteOutcome.RolledBack => "rolled_back",
            CanonicalWriteOutcome.BeginFailed => "begin_failed",
            CanonicalWriteOutcome.CompletionFailed => "completion_failed",
            CanonicalWriteOutcome.Abandoned => "abandoned",
            _ => throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "Unsupported canonical write outcome."
            ),
        };

    private static string Label(CanonicalWriteUnavailableReason value) =>
        DocumentCacheTelemetryLabel.LowerCamel(value);

    private void LogFailure(CanonicalWriteContext context, string instrument, Exception exception)
    {
        try
        {
            _logger.LogWarning(
                "Canonical write telemetry publication failed instrument {Instrument} resource {Resource} operation {Operation} exception {ExceptionType}",
                instrument,
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    $"{context.Resource.ProjectName}.{context.Resource.ResourceName}"
                ),
                Label(context.Operation),
                exception.GetType().Name
            );
        }
        catch
        {
            // Logging cannot replace the write result.
        }
    }
}
