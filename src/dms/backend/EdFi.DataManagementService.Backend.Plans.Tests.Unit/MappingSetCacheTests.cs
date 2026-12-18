// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
public class Given_MappingSetCache
{
    [Test]
    public async Task It_should_compile_only_once_per_key_under_concurrency()
    {
        var key = CreateMappingSetKey(new string('a', 64), SqlDialect.Pgsql, "v1");
        var compiledMappingSet = CreateMappingSet(key);
        var compilationStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseCompilation = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var compileInvocationCount = 0;

        var cache = new MappingSetCache(
            async (cacheKey, _) =>
            {
                Interlocked.Increment(ref compileInvocationCount);
                cacheKey.Should().Be(key);
                compilationStarted.TrySetResult(true);
                await releaseCompilation.Task;
                return compiledMappingSet;
            }
        );

        var callers = Enumerable
            .Range(0, 20)
            .Select(_ => cache.GetOrCreateAsync(key, CancellationToken.None))
            .ToArray();

        await compilationStarted.Task;
        releaseCompilation.SetResult(true);

        var results = await Task.WhenAll(callers);

        compileInvocationCount.Should().Be(1);
        results.Should().OnlyContain(result => ReferenceEquals(result, compiledMappingSet));

        var cachedResult = await cache.GetOrCreateAsync(key, CancellationToken.None);
        cachedResult.Should().BeSameAs(compiledMappingSet);
        compileInvocationCount.Should().Be(1);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_should_evict_before_a_waiter_can_observe_failure(bool explicitZero)
    {
        var key = CreateMappingSetKey(new string('b', 64), SqlDialect.Mssql, "v1");
        var replacement = CreateMappingSet(key);
        using var releaseCompiler = new ManualResetEventSlim();
        using var releasePublisher = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int compilations = 0;

        Task<MappingSet> Compile(MappingSetKey _, CancellationToken token)
        {
            if (Interlocked.Increment(ref compilations) == 1)
            {
                started.SetResult();
                releaseCompiler.Wait();
                throw new InvalidOperationException("first compilation failed");
            }
            return Task.FromResult(replacement);
        }

        var cache = explicitZero
            ? new MappingSetCache(Compile, failureCooldown: TimeSpan.Zero)
            {
                FailurePublished = releasePublisher.Wait,
            }
            : new MappingSetCache(Compile) { FailurePublished = releasePublisher.Wait };
        // The synchronous compiler keeps the initiating call on this thread until publication finishes.
        var publisher = Task.Run(() => cache.GetOrCreateAsync(key));
        try
        {
            await started.Task;
            var waiters = Enumerable.Range(0, 2).Select(_ => cache.GetOrCreateAsync(key)).ToArray();
            releaseCompiler.Set();
            foreach (var waiter in waiters)
            {
                Func<Task> observe = () => waiter;
                await observe
                    .Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("first compilation failed");
            }

            (await cache.GetOrCreateAsync(key)).Should().BeSameAs(replacement);
        }
        finally
        {
            releaseCompiler.Set();
            releasePublisher.Set();
            Func<Task> observe = () => publisher;
            await observe
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("first compilation failed");
        }
        (await cache.GetOrCreateAsync(key)).Should().BeSameAs(replacement);
        compilations.Should().Be(2);
    }

    [Test]
    public async Task It_should_share_a_single_faulted_compile_before_retrying()
    {
        var key = CreateMappingSetKey(new string('e', 64), SqlDialect.Pgsql, "v1");
        var compiledMappingSet = CreateMappingSet(key);
        var compilationStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseCompilation = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var compileInvocationCount = 0;

        var cache = new MappingSetCache(
            async (_, _) =>
            {
                var invocationCount = Interlocked.Increment(ref compileInvocationCount);
                compilationStarted.TrySetResult(true);
                await releaseCompilation.Task;

                if (invocationCount == 1)
                {
                    throw new InvalidOperationException("failed to compile mapping set");
                }

                return compiledMappingSet;
            },
            failureCooldown: TimeSpan.Zero
        );

        var firstCallers = Enumerable
            .Range(0, 8)
            .Select(_ => cache.GetOrCreateAsync(key, CancellationToken.None))
            .ToArray();

        await compilationStarted.Task;
        releaseCompilation.SetResult(true);

        foreach (var caller in firstCallers)
        {
            var failedAct = async () => await caller;
            await failedAct
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("failed to compile mapping set");
        }

        compileInvocationCount.Should().Be(1);

        // With zero cooldown, eviction is synchronous — retry works immediately.
        var retryResult = await cache.GetOrCreateAsync(key, CancellationToken.None);
        retryResult.Should().BeSameAs(compiledMappingSet);
        compileInvocationCount.Should().Be(2);
    }

    [Test]
    public async Task It_should_cancel_waiting_without_canceling_or_poisoning_compilation()
    {
        var key = CreateMappingSetKey(new string('c', 64), SqlDialect.Pgsql, "v1");
        var compiledMappingSet = CreateMappingSet(key);
        var compilationStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseCompilation = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var compileInvocationCount = 0;

        var cache = new MappingSetCache(
            async (_, _) =>
            {
                Interlocked.Increment(ref compileInvocationCount);
                compilationStarted.TrySetResult(true);
                await releaseCompilation.Task;
                return compiledMappingSet;
            }
        );

        using var cancellationSource = new CancellationTokenSource();

        var canceledCallerTask = cache.GetOrCreateAsync(key, cancellationSource.Token);

        await compilationStarted.Task;
        await cancellationSource.CancelAsync();

        var canceledAct = async () => await canceledCallerTask;
        await canceledAct.Should().ThrowAsync<OperationCanceledException>();

        releaseCompilation.SetResult(true);

        var completedResult = await cache.GetOrCreateAsync(key, CancellationToken.None);
        completedResult.Should().BeSameAs(compiledMappingSet);
        compileInvocationCount.Should().Be(1);
    }

    [Test]
    public async Task It_should_evict_and_retry_after_OperationCanceledException()
    {
        var key = CreateMappingSetKey(new string('f', 64), SqlDialect.Pgsql, "v1");
        var compiledMappingSet = CreateMappingSet(key);
        var compileInvocationCount = 0;

        var cache = new MappingSetCache(
            async (_, _) =>
            {
                var invocationCount = Interlocked.Increment(ref compileInvocationCount);
                await Task.Yield();

                if (invocationCount == 1)
                {
                    throw new OperationCanceledException("simulated cancellation");
                }

                return compiledMappingSet;
            }
        );

        var firstAct = async () => await cache.GetOrCreateAsync(key, CancellationToken.None);
        await firstAct.Should().ThrowAsync<OperationCanceledException>();

        // OperationCanceledException evicts immediately (no cooldown), so retry works right away.
        var secondResult = await cache.GetOrCreateAsync(key, CancellationToken.None);
        secondResult.Should().BeSameAs(compiledMappingSet);

        compileInvocationCount.Should().Be(2);
    }

    [Test]
    public async Task It_should_return_cached_failure_during_cooldown_period()
    {
        var key = CreateMappingSetKey(new string('g', 64), SqlDialect.Pgsql, "v1");
        var compileInvocationCount = 0;

        var cache = new MappingSetCache(
            async (_, _) =>
            {
                Interlocked.Increment(ref compileInvocationCount);
                await Task.Yield();
                throw new InvalidOperationException("permanent failure");
            },
            failureCooldown: TimeSpan.FromSeconds(30)
        )
        {
            CooldownClock = new FakeTimeProvider(),
        };

        var firstAct = async () => await cache.GetOrCreateAsync(key, CancellationToken.None);
        await firstAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("permanent failure");

        // With the clock frozen, this call must see the cached failure.
        var secondAct = async () => await cache.GetOrCreateAsync(key, CancellationToken.None);
        await secondAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("permanent failure");

        compileInvocationCount.Should().Be(1, "compilation should happen only once during cooldown");
    }

    [Test]
    public async Task It_should_log_cache_hits_with_the_dialect_and_never_the_hash()
    {
        var key = CreateMappingSetKey(new string('h', 64), SqlDialect.Pgsql, "v1");
        var compiledMappingSet = CreateMappingSet(key);
        var logger = new CapturingLogger<MappingSetCache>();
        var cache = new MappingSetCache((_, _) => Task.FromResult(compiledMappingSet), logger);

        await cache.GetOrCreateAsync(key, CancellationToken.None);

        var cachedResult = await cache.GetOrCreateAsync(key, CancellationToken.None);

        cachedResult.Should().BeSameAs(compiledMappingSet);
        logger
            .Records.Should()
            .ContainSingle(record =>
                record.Level == LogLevel.Debug
                && record.Message == $"Mapping set cache hit for Dialect {key.Dialect}"
            );
        logger.Records.Should().NotContain(record => record.Message.Contains(key.EffectiveSchemaHash));
    }

    [Test]
    public async Task It_should_evict_faulted_entry_after_cooldown_period()
    {
        var key = CreateMappingSetKey(new string('i', 64), SqlDialect.Pgsql, "v1");
        var compiledMappingSet = CreateMappingSet(key);
        var cooldown = TimeSpan.FromMilliseconds(20);
        var clock = new CooldownClock();
        var publishedBeforeRegistration = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var evicted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compileInvocationCount = 0;

        var cache = new MappingSetCache(
            async (_, _) =>
            {
                var invocationCount = Interlocked.Increment(ref compileInvocationCount);
                await Task.Yield();

                if (invocationCount == 1)
                {
                    throw new InvalidOperationException("transient failure");
                }

                return compiledMappingSet;
            },
            failureCooldown: cooldown
        )
        {
            CooldownClock = clock,
            FailurePublished = () =>
                publishedBeforeRegistration.SetResult(!clock.TimerRegistered.Task.IsCompleted),
            CooldownEvicted = evicted.SetResult,
        };

        // Bound missing signals only. The fake clock controls the entire cooldown.
        var hangGuard = TimeSpan.FromSeconds(10);
        Func<Task> get = () => cache.GetOrCreateAsync(key).WaitAsync(hangGuard);
        var firstFailure = await get.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("transient failure");

        (await publishedBeforeRegistration.Task.WaitAsync(hangGuard)).Should().BeTrue();
        (await clock.TimerRegistered.Task.WaitAsync(hangGuard)).Should().Be(cooldown);

        var tick = TimeSpan.FromTicks(1);
        clock.Advance(cooldown - tick);
        evicted.Task.IsCompleted.Should().BeFalse();
        var cachedFailure = await get.Should().ThrowAsync<InvalidOperationException>();
        cachedFailure.Which.Should().BeSameAs(firstFailure.Which);
        compileInvocationCount.Should().Be(1);

        clock.Advance(tick);
        await evicted.Task.WaitAsync(hangGuard);
        (await cache.GetOrCreateAsync(key).WaitAsync(hangGuard)).Should().BeSameAs(compiledMappingSet);
        compileInvocationCount.Should().Be(2);
    }

    private static MappingSetKey CreateMappingSetKey(
        string effectiveSchemaHash,
        SqlDialect dialect,
        string relationalMappingVersion
    )
    {
        return new MappingSetKey(
            EffectiveSchemaHash: effectiveSchemaHash,
            Dialect: dialect,
            RelationalMappingVersion: relationalMappingVersion
        );
    }

    private static MappingSet CreateMappingSet(MappingSetKey key)
    {
        var resource = new QualifiedResourceName("Ed-Fi", "Student");
        var resourceKeyEntry = new ResourceKeyEntry(101, resource, "5.2.0", false);
        var effectiveSchema = new EffectiveSchemaInfo(
            ApiSchemaFormatVersion: "5.2",
            RelationalMappingVersion: key.RelationalMappingVersion,
            EffectiveSchemaHash: key.EffectiveSchemaHash,
            ResourceKeyCount: 1,
            ResourceKeySeedHash: CreateResourceKeySeedHash(),
            SchemaComponentsInEndpointOrder:
            [
                new SchemaComponentInfo(
                    ProjectEndpointName: "ed-fi",
                    ProjectName: "Ed-Fi",
                    ProjectVersion: "5.2.0",
                    IsExtensionProject: false,
                    ProjectHash: new string('d', 64)
                ),
            ],
            ResourceKeysInIdOrder: [resourceKeyEntry]
        );

        var modelSet = new DerivedRelationalModelSet(
            EffectiveSchema: effectiveSchema,
            Dialect: key.Dialect,
            ProjectSchemasInEndpointOrder:
            [
                new ProjectSchemaInfo(
                    ProjectEndpointName: "ed-fi",
                    ProjectName: "Ed-Fi",
                    ProjectVersion: "5.2.0",
                    IsExtensionProject: false,
                    PhysicalSchema: new DbSchemaName("edfi")
                ),
            ],
            ConcreteResourcesInNameOrder: [],
            AbstractIdentityTablesInNameOrder: [],
            AbstractUnionViewsInNameOrder: [],
            IndexesInCreateOrder: [],
            TriggersInCreateOrder: []
        );

        return new MappingSet(
            Key: key,
            Model: modelSet,
            WritePlansByResource: new Dictionary<QualifiedResourceName, ResourceWritePlan>(),
            ReadPlansByResource: new Dictionary<QualifiedResourceName, ResourceReadPlan>(),
            ResourceKeyIdByResource: new Dictionary<QualifiedResourceName, short>
            {
                [resource] = resourceKeyEntry.ResourceKeyId,
            },
            ResourceKeyById: new Dictionary<short, ResourceKeyEntry>
            {
                [resourceKeyEntry.ResourceKeyId] = resourceKeyEntry,
            },
            SecurableElementColumnPathsByResource: new Dictionary<
                QualifiedResourceName,
                IReadOnlyList<ResolvedSecurableElementPath>
            >()
        );
    }

    private static byte[] CreateResourceKeySeedHash()
    {
        var hash = new byte[32];

        for (var index = 0; index < hash.Length; index++)
        {
            hash[index] = (byte)index;
        }

        return hash;
    }

    private sealed class CooldownClock : FakeTimeProvider
    {
        public TaskCompletionSource<TimeSpan> TimerRegistered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerRegistered.SetResult(dueTime);
            return timer;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<LogRecord> _records = [];

        public IReadOnlyList<LogRecord> Records => _records;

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
            ArgumentNullException.ThrowIfNull(formatter);

            _records.Add(new LogRecord(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed record LogRecord(LogLevel Level, string Message, Exception? Exception);
}
