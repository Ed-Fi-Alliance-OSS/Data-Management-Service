// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend;

internal sealed class CanonicalWriteAttempt(
    CanonicalWriteContext context,
    ICanonicalWriteTelemetry telemetry,
    TimeProvider timeProvider
)
{
    private long _startedAt;
    private bool _started;
    private CanonicalWriteKind _kind;
    private bool _completed;

    public void BeginStarting()
    {
        if (!_started)
        {
            _startedAt = timeProvider.GetTimestamp();
            _started = true;
        }
    }

    public void SetWriteKind(CanonicalWriteKind kind) => _kind = kind;

    public void Complete(CanonicalWriteOutcome outcome, CanonicalWriteCountObservation? observation)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        if (!_started)
        {
            return;
        }

        TimeSpan elapsed = timeProvider.GetElapsedTime(_startedAt, timeProvider.GetTimestamp());
        try
        {
            // Keep this boundary even when the default sink contains its own failures:
            // an injected sink must not turn an acknowledged commit into a write failure.
            telemetry.RecordDuration(context, _kind, outcome, elapsed);
        }
        catch
        {
            // Instrumentation is never allowed to alter the database result.
        }

        if (outcome != CanonicalWriteOutcome.Committed || observation is null)
        {
            return;
        }

        try
        {
            if (observation.Counts is { } counts)
            {
                telemetry.RecordCommittedCounts(context, counts);
            }
            else if (observation.Reason is { } reason)
            {
                telemetry.RecordUnavailable(context, reason);
            }
        }
        catch
        {
            // Count telemetry is best-effort after the physical commit has succeeded.
        }
    }
}
