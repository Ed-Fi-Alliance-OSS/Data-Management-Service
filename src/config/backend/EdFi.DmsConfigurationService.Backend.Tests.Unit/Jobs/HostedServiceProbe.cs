// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.Jobs;

/// <summary>Observe only the hosted service's timers, even when its executor shares the fake clock.</summary>
internal sealed class HostedServiceProbe(FakeTimeProvider clock) : TimeProvider
{
    // Real time only bounds a missing signal or hung shutdown. Expiry always fails the test.
    internal static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);
    private readonly Channel<(TimeSpan, TimeSpan)> _timers = Channel.CreateUnbounded<(TimeSpan, TimeSpan)>();

    public HostedServiceProbe()
        : this(new FakeTimeProvider(new DateTimeOffset(2026, 9, 24, 12, 0, 0, TimeSpan.Zero))) { }

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public override long GetTimestamp() => clock.GetTimestamp();

    public override long TimestampFrequency => clock.TimestampFrequency;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        ITimer timer = clock.CreateTimer(callback, state, dueTime, period);
        _timers.Writer.TryWrite((dueTime, period));
        return timer;
    }

    public async Task WaitForTimerAsync(TimeSpan interval, TimeSpan? period = null)
    {
        (TimeSpan dueTime, TimeSpan actualPeriod) = await _timers
            .Reader.ReadAsync()
            .AsTask()
            .WaitAsync(HangGuard);
        dueTime.Should().Be(interval);
        actualPeriod.Should().Be(period ?? Timeout.InfiniteTimeSpan);
    }

    public void AdvanceInterval(TimeSpan interval, Func<int> callCount)
    {
        int before = callCount();
        TimeSpan tick = TimeSpan.FromTicks(1);
        clock.Advance(interval - tick);
        callCount().Should().Be(before, "no further work is due before the interval ends");
        clock.Advance(tick);
    }

    public static async Task StopAsync(BackgroundService service)
    {
        // Keep the host's shutdown token live so a timeout cannot be mistaken for a clean stop.
        await service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }
}
