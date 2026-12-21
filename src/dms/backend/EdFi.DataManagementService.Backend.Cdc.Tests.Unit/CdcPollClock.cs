// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Unit;

internal sealed class CdcPollClock(TimeSpan pollInterval, TimeSpan? operationTimeout = null)
    : FakeTimeProvider(DateTimeOffset.UtcNow)
{
    private readonly Channel<TimeSpan> _polls = Channel.CreateUnbounded<TimeSpan>();

    public bool OperationTimerRegistered { get; private set; }
    public bool OperationExpired { get; private set; }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        // Containment starts its own timer with the same duration after admission begins.
        if (dueTime == operationTimeout && !OperationTimerRegistered)
        {
            var deadline = base.CreateTimer(
                value =>
                {
                    callback(value);
                    OperationExpired = true;
                },
                state,
                dueTime,
                period
            );
            OperationTimerRegistered = true;
            return deadline;
        }

        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (dueTime <= pollInterval)
        {
            _polls.Writer.TryWrite(dueTime);
        }
        return timer;
    }

    public async Task WaitForPollAsync(Task operation, TimeSpan? expectedDelay = null)
    {
        var poll = _polls.Reader.ReadAsync().AsTask();
        // Fail if the operation exits before the poll or hangs without scheduling it.
        (await Task.WhenAny(poll, operation).WaitAsync(TimeSpan.FromSeconds(30))).Should().BeSameAs(poll);
        (await poll).Should().Be(expectedDelay ?? pollInterval);
        operation.IsCompleted.Should().BeFalse();
    }
}
