// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Security.Model;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using static EdFi.DataManagementService.Core.Tests.Unit.Security.ConfigurationServiceTokenHandlerTests;

namespace EdFi.DataManagementService.Core.Tests.Unit.Security;

/// <summary>
/// Tests verifying stampede protection for claim sets and application contexts, and the
/// token handler's single-flight grant for the Configuration Service bearer. Under concurrent load,
/// only one request should do the work while others wait for its result.
/// </summary>
[TestFixture]
public class StampedeProtectionTests
{
    protected static HybridCache CreateHybridCache()
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddHybridCache();
        var serviceProvider = services.BuildServiceProvider();
        return serviceProvider.GetRequiredService<HybridCache>();
    }

    protected static IMemoryCache CreateMemoryCache() => new MemoryCache(new MemoryCacheOptions());

    protected static CacheSettings CreateCacheSettings() => new();

    [TestFixture]
    [Parallelizable]
    public class Given_Concurrent_ClaimSet_Requests : StampedeProtectionTests
    {
        [TestCase(10)]
        [TestCase(5)]
        public async Task It_Should_Share_One_Fetch_And_Result_Under_Concurrent_Load(int callers)
        {
            IList<ClaimSet> claims = [new("TestClaimSet", [])];
            var provider = new GatedClaimSetProvider(claims);
            var cachedProvider = new CachedClaimSetProvider(
                provider,
                CreateMemoryCache(),
                CreateCacheSettings(),
                new FakeTimeProvider(),
                NullLogger<CachedClaimSetProvider>.Instance
            );

            Task<IList<ClaimSet>>[] tasks;
            try
            {
                tasks = [.. Enumerable.Range(0, callers).Select(_ => cachedProvider.GetAllClaimSets())];
                await provider.Entered.WaitAsync(Failsafe);
                tasks.Should().OnlyContain(task => !task.IsCompleted);
                provider.Calls.Should().Be(1);
            }
            finally
            {
                provider.Release();
            }

            var results = await Task.WhenAll(tasks).WaitAsync(Failsafe);
            results.Should().HaveCount(callers).And.AllSatisfy(result => result.Should().BeSameAs(claims));
            provider.Calls.Should().Be(1);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Concurrent_ApplicationContext_Requests : StampedeProtectionTests
    {
        private IConfigurationServiceApplicationProvider _mockProvider = null!;
        private HybridCache _cache = null!;

        [SetUp]
        public void Setup()
        {
            _mockProvider = A.Fake<IConfigurationServiceApplicationProvider>();
            _cache = CreateHybridCache();
        }

        private CachedApplicationContextProvider CreateScope() =>
            new(
                _mockProvider,
                _cache,
                CreateCacheSettings(),
                NullLogger<CachedApplicationContextProvider>.Instance
            );

        private async Task<ApplicationContextResult[]> FetchConcurrently(
            int expectedFetches,
            params Func<Task<ApplicationContextResult>>[] requests
        )
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0;

            A.CallTo(() =>
                    _mockProvider.GetApplicationByClientIdAsync(
                        A<string>._,
                        A<string?>._,
                        A<CancellationToken>._
                    )
                )
                .ReturnsLazily(
                    async Task<ApplicationContextResult> (
                        string clientId,
                        string? _,
                        CancellationToken token
                    ) =>
                    {
                        if (Interlocked.Increment(ref fetches) == expectedFetches)
                        {
                            entered.SetResult();
                        }
                        await release.Task.WaitAsync(token);
                        return new ApplicationContextResult.Success(
                            new ApplicationContext(1, 100, clientId, Guid.NewGuid(), [1, 2, 3], null, [])
                        );
                    }
                );

            Task<ApplicationContextResult>[] tasks;
            try
            {
                tasks = [.. requests.Select(request => request())];
                await entered.Task.WaitAsync(Failsafe);
                tasks.Should().OnlyContain(task => !task.IsCompleted);
                fetches.Should().Be(expectedFetches);
            }
            finally
            {
                release.TrySetResult();
            }

            var results = await Task.WhenAll(tasks).WaitAsync(Failsafe);
            fetches.Should().Be(expectedFetches);
            return results;
        }

        [Test]
        public async Task It_Should_Memoize_Each_Result_By_Client_And_Tenant_In_The_Same_Scope()
        {
            var provider = CreateScope();
            var results = await FetchConcurrently(
                3,
                () => provider.GetApplicationByClientIdAsync("first-client", tenant: null),
                () => provider.GetApplicationByClientIdAsync("second-client", "north"),
                () => provider.GetApplicationByClientIdAsync("third-client", "south")
            );

            results
                .Should()
                .AllSatisfy(result => result.Should().BeOfType<ApplicationContextResult.Success>());
            (await provider.GetApplicationByClientIdAsync("first-client", tenant: null).WaitAsync(Failsafe))
                .Should()
                .BeSameAs(results[0]);
            (await provider.GetApplicationByClientIdAsync("second-client", "north").WaitAsync(Failsafe))
                .Should()
                .BeSameAs(results[1]);
            (await provider.GetApplicationByClientIdAsync("third-client", "south").WaitAsync(Failsafe))
                .Should()
                .BeSameAs(results[2]);
            A.CallTo(() =>
                    _mockProvider.GetApplicationByClientIdAsync(
                        "first-client",
                        tenant: null,
                        A<CancellationToken>._
                    )
                )
                .MustHaveHappenedOnceExactly();
            A.CallTo(() =>
                    _mockProvider.GetApplicationByClientIdAsync(
                        "second-client",
                        "north",
                        A<CancellationToken>._
                    )
                )
                .MustHaveHappenedOnceExactly();
            A.CallTo(() =>
                    _mockProvider.GetApplicationByClientIdAsync(
                        "third-client",
                        "south",
                        A<CancellationToken>._
                    )
                )
                .MustHaveHappenedOnceExactly();
        }

        [Test]
        public async Task It_Should_Coalesce_The_Same_Key_Across_Independent_Scopes()
        {
            var results = await FetchConcurrently(
                1,
                () => CreateScope().GetApplicationByClientIdAsync("client-id", tenant: null),
                () => CreateScope().GetApplicationByClientIdAsync("client-id", tenant: null)
            );

            var applicationContexts = results
                .Select(result =>
                    result.Should().BeOfType<ApplicationContextResult.Success>().Subject.ApplicationContext
                )
                .ToArray();
            applicationContexts.Should().AllBeEquivalentTo(applicationContexts[0]);
        }

        [Test]
        public async Task It_Should_Execute_Factories_Independently_For_Distinct_Keys_Across_Scopes()
        {
            var results = await FetchConcurrently(
                3,
                () => CreateScope().GetApplicationByClientIdAsync("client1", tenant: null),
                () => CreateScope().GetApplicationByClientIdAsync("client2", tenant: null),
                () => CreateScope().GetApplicationByClientIdAsync("client3", tenant: null)
            );

            results
                .Select(result =>
                    result
                        .Should()
                        .BeOfType<ApplicationContextResult.Success>()
                        .Subject.ApplicationContext.ClientId
                )
                .Should()
                .Equal("client1", "client2", "client3");
        }
    }

    /// <summary>
    /// Two waves of callers against a grant held pending by a deterministic signal. Each wave shares
    /// one grant and one result; no grant is sent before the 540-second cutoff of a 600-second token,
    /// and exactly one at it.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_Concurrent_Token_Requests : StampedeProtectionTests
    {
        private const int CallersPerWave = 10;

        private ServiceProvider _provider = null!;
        private GatedTransport _transport = null!;
        private int _attemptsWhileFirstWavePending;
        private string[] _firstWave = [];
        private string _tokenJustBeforeCutoff = null!;
        private int _attemptsJustBeforeCutoff;
        private int _attemptsWhileSecondWavePending;
        private (string? Token, Exception? Failure)[] _secondWave = [];
        private int _attemptsAfterSecondWave;

        [SetUp]
        public async Task Setup()
        {
            var fakeTime = new FakeTimeProvider();
            _transport = new GatedTransport();
            _provider = BuildRegisteredProvider(
                new RecordingLoggerProvider(),
                fakeTime,
                _transport,
                _transport
            );

            Task<string>[] firstWave =
            [
                .. Enumerable.Range(0, CallersPerWave).Select(_ => RequestToken(_provider)),
            ];
            PendingRequest firstGrant = await _transport.NextAsync() ?? throw new TimeoutException();
            _attemptsWhileFirstWavePending = _transport.Count;
            firstGrant.Answer(HttpStatusCode.OK, ValidGrantBody("first-wave-token", 600));
            _firstWave = await Task.WhenAll(firstWave).WaitAsync(Failsafe);

            fakeTime.Advance(TimeSpan.FromSeconds(540) - OneTick);
            _tokenJustBeforeCutoff = await RequestToken(_provider).WaitAsync(Failsafe);
            _attemptsJustBeforeCutoff = _transport.Count;

            fakeTime.Advance(OneTick);
            Task<string>[] secondWave =
            [
                .. Enumerable.Range(0, CallersPerWave).Select(_ => RequestToken(_provider)),
            ];
            PendingRequest? secondGrant = await _transport.NextAsync();
            _attemptsWhileSecondWavePending = _transport.Count;
            secondGrant?.Answer(HttpStatusCode.OK, ValidGrantBody("second-wave-token", 600));
            _secondWave = await Task.WhenAll(secondWave.Select(CaptureResult));
            _attemptsAfterSecondWave = _transport.Count;
        }

        [TearDown]
        public void TearDown() => _provider.Dispose();

        [Test]
        public void It_sends_one_grant_for_the_cold_wave() => _attemptsWhileFirstWavePending.Should().Be(1);

        [Test]
        public void It_shares_the_first_result_with_the_cold_wave() =>
            _firstWave
                .Should()
                .HaveCount(CallersPerWave)
                .And.OnlyContain(token => token == "first-wave-token");

        [Test]
        public void It_sends_no_grant_before_the_cutoff()
        {
            _attemptsJustBeforeCutoff.Should().Be(1);
            _tokenJustBeforeCutoff.Should().Be("first-wave-token");
        }

        [Test]
        public void It_sends_exactly_one_grant_for_the_expired_wave()
        {
            _attemptsWhileSecondWavePending.Should().Be(2);
            _attemptsAfterSecondWave.Should().Be(2);
        }

        [Test]
        public void It_shares_the_replacement_with_the_expired_wave() =>
            _secondWave
                .Select(result => result.Token)
                .Should()
                .HaveCount(CallersPerWave)
                .And.OnlyContain(token => token == "second-wave-token");
    }

    /// <summary>
    /// A caller that cancels its own wait leaves the shared grant intact for the remaining caller.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_A_Canceled_Token_Waiter : StampedeProtectionTests
    {
        private ServiceProvider _provider = null!;
        private GatedTransport _transport = null!;
        private Exception? _canceledFailure;
        private bool _sharedGrantCanceled;
        private string? _remainingToken;

        [SetUp]
        public async Task Setup()
        {
            _transport = new GatedTransport();
            _provider = BuildRegisteredProvider(
                new RecordingLoggerProvider(),
                new FakeTimeProvider(),
                _transport,
                _transport
            );
            using var waiterCancellation = new CancellationTokenSource();

            Task<string> canceled = RequestToken(_provider, waiterCancellation.Token);
            Task<string> remaining = RequestToken(_provider);
            PendingRequest grant = await _transport.NextAsync() ?? throw new TimeoutException();

            await waiterCancellation.CancelAsync();
            _canceledFailure = await CaptureFailure(() => canceled);
            _sharedGrantCanceled = grant.CancellationToken.IsCancellationRequested;

            grant.Answer(HttpStatusCode.OK, ValidGrantBody("shared-token", 600));
            _remainingToken = (await CaptureResult(remaining)).Token;
        }

        [TearDown]
        public void TearDown() => _provider.Dispose();

        [Test]
        public void It_ends_the_canceled_wait() =>
            _canceledFailure.Should().BeAssignableTo<OperationCanceledException>();

        [Test]
        public void It_keeps_the_shared_grant_running() => _sharedGrantCanceled.Should().BeFalse();

        [Test]
        public void It_delivers_the_result_to_the_remaining_caller() =>
            _remainingToken.Should().Be("shared-token");

        [Test]
        public void It_sends_one_grant() => _transport.Count.Should().Be(1);
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Tenant_Specific_ClaimSet_Stampede : StampedeProtectionTests
    {
        [Test]
        public async Task It_Should_Execute_Factory_Once_Per_Tenant_Under_Concurrent_Load()
        {
            var first = new GatedClaimSetProvider([new("Tenant1ClaimSet", [])]);
            var second = new GatedClaimSetProvider([new("Tenant2ClaimSet", [])]);
            var provider = A.Fake<IConfigurationServiceClaimSetProvider>();
            A.CallTo(() => provider.GetAllClaimSets("tenant1", A<CancellationToken>._))
                .ReturnsLazily(
                    (string? tenant, CancellationToken token) => first.GetAllClaimSets(tenant, token)
                );
            A.CallTo(() => provider.GetAllClaimSets("tenant2", A<CancellationToken>._))
                .ReturnsLazily(
                    (string? tenant, CancellationToken token) => second.GetAllClaimSets(tenant, token)
                );
            var cachedProvider = new CachedClaimSetProvider(
                provider,
                CreateMemoryCache(),
                CreateCacheSettings(),
                new FakeTimeProvider(),
                NullLogger<CachedClaimSetProvider>.Instance
            );

            Task<IList<ClaimSet>>[] Requests(string tenant) =>
                [.. Enumerable.Range(0, 5).Select(_ => cachedProvider.GetAllClaimSets(tenant))];

            Task<IList<ClaimSet>>[] secondWave;
            try
            {
                var firstWave = Requests("tenant1");
                secondWave = Requests("tenant2");
                await Task.WhenAll(first.Entered, second.Entered).WaitAsync(Failsafe);
                firstWave.Concat(secondWave).Should().OnlyContain(task => !task.IsCompleted);
                first.Calls.Should().Be(1);
                second.Calls.Should().Be(1);

                first.Release();
                var results = await Task.WhenAll(firstWave).WaitAsync(Failsafe);
                results
                    .Should()
                    .AllSatisfy(result =>
                        result.Should().ContainSingle().Which.Name.Should().Be("Tenant1ClaimSet")
                    );
                secondWave.Should().OnlyContain(task => !task.IsCompleted);
            }
            finally
            {
                first.Release();
                second.Release();
            }

            var secondResults = await Task.WhenAll(secondWave).WaitAsync(Failsafe);
            secondResults
                .Should()
                .AllSatisfy(result =>
                    result.Should().ContainSingle().Which.Name.Should().Be("Tenant2ClaimSet")
                );
            first.Calls.Should().Be(1);
            second.Calls.Should().Be(1);
        }
    }
}
