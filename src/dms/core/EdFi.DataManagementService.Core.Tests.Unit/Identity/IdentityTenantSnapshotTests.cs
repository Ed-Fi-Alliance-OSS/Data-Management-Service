// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.Identity;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Identity;

/// <summary>
/// Pins <see cref="IdentityTenantSnapshot.CheckAsync" />: the 60-second freshness window, the single
/// shared refresh for cold or expired callers, the 5-second failure cooldown, the 30-second refresh
/// budget linked to
/// <see cref="TimeProvider.CreateTimer" /> and <see cref="IHostApplicationLifetime.ApplicationStopping" />,
/// and the datastore independence of the tenant lookup. A <see cref="FakeTimeProvider" /> controls
/// the windows and a blocked tenant load coordinates concurrent requests.
/// </summary>
public class IdentityTenantSnapshotTests
{
    private static readonly TimeSpan Failsafe = TimeSpan.FromSeconds(2);

    // Record the refresh token but keep the provider blocked even if it is cancelled. The
    // snapshot must bound its own wait on shutdown or expiry without help from the provider.
    private sealed class GatedTenantLoad
    {
        private readonly TaskCompletionSource<CancellationToken> _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource<IList<string>> _response = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task<CancellationToken> Entered => _entered.Task;

        public Task<IList<string>> Load(CancellationToken token)
        {
            _entered.TrySetResult(token);
            return _response.Task;
        }

        public void Release(IList<string> tenants) => _response.TrySetResult(tenants);

        public async Task<(TenantExistenceOutcome First, TenantExistenceOutcome Second)> CheckPairAsync(
            IdentityTenantSnapshot snapshot,
            string firstTenant,
            string secondTenant,
            IList<string> tenants
        )
        {
            Task<TenantExistenceOutcome> first = snapshot.CheckAsync(firstTenant, CancellationToken.None);
            Task<TenantExistenceOutcome> second;
            try
            {
                await Entered.WaitAsync(Failsafe);
                second = snapshot.CheckAsync(secondTenant, CancellationToken.None);
                first.IsCompleted.Should().BeFalse();
                second.IsCompleted.Should().BeFalse();
            }
            finally
            {
                Release(tenants);
            }

            return (await first.WaitAsync(Failsafe), await second.WaitAsync(Failsafe));
        }
    }

    private static IHostApplicationLifetime CreateLifetime(CancellationToken stoppingToken = default)
    {
        var lifetime = A.Fake<IHostApplicationLifetime>();
        A.CallTo(() => lifetime.ApplicationStopping).Returns(stoppingToken);
        return lifetime;
    }

    private static IdentityTenantSnapshot CreateSnapshot(
        IDataStoreProvider dataStoreProvider,
        TimeProvider timeProvider,
        IHostApplicationLifetime? lifetime = null
    ) =>
        new(
            dataStoreProvider,
            timeProvider,
            lifetime ?? CreateLifetime(),
            NullLogger<IdentityTenantSnapshot>.Instance
        );

    private static IDataStoreProvider CreateDataStoreProvider(GatedTenantLoad? gate = null)
    {
        var provider = A.Fake<IDataStoreProvider>();
        if (gate is not null)
        {
            A.CallTo(() => provider.LoadTenants(A<CancellationToken>._))
                .ReturnsLazily((CancellationToken token) => gate.Load(token));
        }
        return provider;
    }

    [TestFixture]
    public class Given_A_Fresh_Snapshot_Answering_Multiple_Names : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _northOutcome;
        private TenantExistenceOutcome _southOutcome;
        private TenantExistenceOutcome _eastOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            _northOutcome = await snapshot.CheckAsync("North", CancellationToken.None);
            _southOutcome = await snapshot.CheckAsync("South", CancellationToken.None);
            _eastOutcome = await snapshot.CheckAsync("East", CancellationToken.None);
        }

        [Test]
        public void It_answers_Exists_for_the_known_tenant()
        {
            _northOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_answers_Absent_for_the_first_unknown_tenant()
        {
            _southOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_answers_Absent_for_the_second_unknown_tenant()
        {
            _eastOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_answers_misses_within_the_miss_refresh_interval_without_refetching()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Fresh_Snapshot_With_An_Empty_Tenant_List : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _northOutcome;
        private TenantExistenceOutcome _southOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>([]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            _northOutcome = await snapshot.CheckAsync("North", CancellationToken.None);
            _southOutcome = await snapshot.CheckAsync("South", CancellationToken.None);
        }

        [Test]
        public void It_answers_Absent_for_the_first_name()
        {
            _northOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_answers_Absent_for_the_second_name()
        {
            _southOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_answers_the_miss_within_the_miss_refresh_interval_without_refetching()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Tenant_Created_After_The_Snapshot_Loaded : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _newTenantOutcome;
        private TenantExistenceOutcome _knownTenantOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]))
                .Once()
                .Then.Returns(Task.FromResult<IList<string>>(["North", "South"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(5));
            _newTenantOutcome = await snapshot.CheckAsync("South", CancellationToken.None);
            _knownTenantOutcome = await snapshot.CheckAsync("North", CancellationToken.None);
        }

        [Test]
        public void It_answers_Exists_for_the_new_tenant_while_the_snapshot_is_still_fresh()
        {
            _newTenantOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_answers_Exists_for_the_known_tenant()
        {
            _knownTenantOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_refreshes_only_for_the_miss_and_never_for_a_known_tenant()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedTwiceExactly();
        }
    }

    [TestFixture]
    public class Given_Repeated_Unknown_Names_Around_The_Miss_Refresh_Interval : IdentityTenantSnapshotTests
    {
        private int _loadsAfterFirstMiss;
        private int _loadsJustInsideTheInterval;
        private int _loadsOnceTheIntervalElapses;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            IDataStoreProvider dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]));
            var snapshot = CreateSnapshot(dataStoreProvider, timeProvider);

            await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(5));

            await snapshot.CheckAsync("Unknown-1", CancellationToken.None);
            _loadsAfterFirstMiss = Fake.GetCalls(dataStoreProvider).Count();

            timeProvider.Advance(TimeSpan.FromSeconds(4));
            await snapshot.CheckAsync("Unknown-2", CancellationToken.None);
            _loadsJustInsideTheInterval = Fake.GetCalls(dataStoreProvider).Count();

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await snapshot.CheckAsync("Unknown-3", CancellationToken.None);
            _loadsOnceTheIntervalElapses = Fake.GetCalls(dataStoreProvider).Count();
        }

        [Test]
        public void It_refreshes_for_a_miss_once_the_snapshot_is_older_than_the_interval()
        {
            _loadsAfterFirstMiss.Should().Be(2);
        }

        [Test]
        public void It_does_not_refresh_for_a_miss_inside_the_interval()
        {
            _loadsJustInsideTheInterval.Should().Be(2);
        }

        [Test]
        public void It_refreshes_again_once_the_interval_elapses()
        {
            _loadsOnceTheIntervalElapses.Should().Be(3);
        }
    }

    [TestFixture]
    public class Given_Two_Concurrent_Callers_Missing_From_A_Fresh_Snapshot : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _southOutcome;
        private TenantExistenceOutcome _westOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            var gate = new GatedTenantLoad();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]))
                .Once()
                .Then.ReturnsLazily((CancellationToken token) => gate.Load(token));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(5));

            (_southOutcome, _westOutcome) = await gate.CheckPairAsync(
                snapshot,
                "South",
                "West",
                ["North", "South"]
            );
        }

        [Test]
        public void It_answers_Exists_for_the_tenant_the_shared_refresh_found()
        {
            _southOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_answers_Absent_for_the_tenant_the_shared_refresh_did_not_find()
        {
            _westOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_shares_one_refresh_between_both_misses()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedTwiceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Miss_Refresh_That_Fails : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _failedRefreshOutcome;
        private TenantExistenceOutcome _withinCooldownOutcome;
        private TenantExistenceOutcome _afterCooldownOutcome;
        private int _loadsWithinCooldown;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]))
                .Once()
                .Then.ThrowsAsync(new InvalidOperationException("boom"))
                .Once()
                .Then.Returns(Task.FromResult<IList<string>>(["North", "South"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(5));
            _failedRefreshOutcome = await snapshot.CheckAsync("South", CancellationToken.None);
            _withinCooldownOutcome = await snapshot.CheckAsync("South", CancellationToken.None);
            _loadsWithinCooldown = Fake.GetCalls(_dataStoreProvider).Count();
            timeProvider.Advance(TimeSpan.FromSeconds(5));
            _afterCooldownOutcome = await snapshot.CheckAsync("South", CancellationToken.None);
        }

        [Test]
        public void It_answers_Absent_from_the_still_fresh_snapshot_when_the_refresh_fails()
        {
            _failedRefreshOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_answers_Absent_within_the_cooldown_window()
        {
            _withinCooldownOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_starts_no_refresh_within_the_cooldown_window()
        {
            _loadsWithinCooldown.Should().Be(2);
        }

        [Test]
        public void It_answers_Exists_once_the_cooldown_elapses()
        {
            _afterCooldownOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }
    }

    [TestFixture]
    public class Given_Two_Concurrent_Cold_Callers : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _firstOutcome;
        private TenantExistenceOutcome _secondOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            var gate = new GatedTenantLoad();
            _dataStoreProvider = CreateDataStoreProvider(gate);
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            (_firstOutcome, _secondOutcome) = await gate.CheckPairAsync(
                snapshot,
                "North",
                "South",
                ["North"]
            );
        }

        [Test]
        public void It_answers_Exists_for_the_first_caller()
        {
            _firstOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_answers_Absent_for_the_second_caller()
        {
            _secondOutcome.Should().Be(TenantExistenceOutcome.Absent);
        }

        [Test]
        public void It_calls_LoadTenants_exactly_once()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Snapshot_That_Has_Expired : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(60));
            await snapshot.CheckAsync("North", CancellationToken.None);
        }

        [Test]
        public void It_triggers_a_second_LoadTenants_call_after_expiry()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedTwiceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Refresh_That_Fails : IdentityTenantSnapshotTests
    {
        private TenantExistenceOutcome _outcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            IDataStoreProvider dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .ThrowsAsync(new InvalidOperationException("Configuration Service unavailable"));
            var snapshot = CreateSnapshot(dataStoreProvider, timeProvider);

            _outcome = await snapshot.CheckAsync("North", CancellationToken.None);
        }

        [Test]
        public void It_returns_Unavailable()
        {
            _outcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }
    }

    [TestFixture]
    public class Given_A_Failure_Within_The_Cooldown_Window : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _firstOutcome;
        private TenantExistenceOutcome _secondOutcome;
        private TenantExistenceOutcome _thirdOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .ThrowsAsync(new InvalidOperationException("boom"));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            Task<TenantExistenceOutcome> first = snapshot.CheckAsync("North", CancellationToken.None);
            Task<TenantExistenceOutcome> second = snapshot.CheckAsync("South", CancellationToken.None);

            _firstOutcome = await first;
            _secondOutcome = await second;
            _thirdOutcome = await snapshot.CheckAsync("East", CancellationToken.None);
        }

        [Test]
        public void It_answers_Unavailable_to_the_first_waiter()
        {
            _firstOutcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }

        [Test]
        public void It_answers_Unavailable_to_the_second_waiter()
        {
            _secondOutcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }

        [Test]
        public void It_answers_Unavailable_within_the_cooldown_window()
        {
            _thirdOutcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }

        [Test]
        public void It_calls_LoadTenants_exactly_once()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Call_After_The_Cooldown_Elapses : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _firstOutcome;
        private TenantExistenceOutcome _secondOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .ThrowsAsync(new InvalidOperationException("boom"))
                .Once()
                .Then.Returns(Task.FromResult<IList<string>>(["North"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            _firstOutcome = await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(5));
            _secondOutcome = await snapshot.CheckAsync("North", CancellationToken.None);
        }

        [Test]
        public void It_answers_Unavailable_before_the_cooldown_elapses()
        {
            _firstOutcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }

        [Test]
        public void It_answers_Exists_after_the_cooldown_elapses()
        {
            _secondOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_calls_LoadTenants_twice()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedTwiceExactly();
        }
    }

    [TestFixture]
    public class Given_A_Pre_Cancelled_Request_Token : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private CancellationTokenSource _cancellationTokenSource = null!;
        private Func<Task> _act = null!;

        [SetUp]
        public void Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);
            _cancellationTokenSource = new CancellationTokenSource();
            _cancellationTokenSource.Cancel();

            _act = () => snapshot.CheckAsync("North", _cancellationTokenSource.Token);
        }

        [TearDown]
        public void TearDown()
        {
            _cancellationTokenSource.Dispose();
        }

        [Test]
        public async Task It_throws_OperationCanceledException()
        {
            await _act.Should().ThrowAsync<OperationCanceledException>();
        }

        [Test]
        public async Task It_never_calls_LoadTenants()
        {
            await _act.Should().ThrowAsync<OperationCanceledException>();

            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._)).MustNotHaveHappened();
        }
    }

    [TestFixture]
    public class Given_One_Waiter_Cancelled_While_Another_Still_Waits : IdentityTenantSnapshotTests
    {
        /// <summary>
        /// Mid-flight orchestration: the cancelled waiter must be observed completing before the gate
        /// releases, and the live waiter must be observed still pending at that same moment, so the
        /// gated TaskCompletionSource cannot be moved into SetUp.
        /// </summary>
        [Test]
        public async Task It_completes_the_cancelled_waiter_promptly_while_the_live_waiter_still_receives_Exists()
        {
            var timeProvider = new FakeTimeProvider();
            var gate = new GatedTenantLoad();
            IDataStoreProvider dataStoreProvider = CreateDataStoreProvider(gate);
            var snapshot = CreateSnapshot(dataStoreProvider, timeProvider);

            using var cancelledCallerCts = new CancellationTokenSource();
            Task<TenantExistenceOutcome> cancelledCallerTask = snapshot.CheckAsync(
                "North",
                cancelledCallerCts.Token
            );
            Task<TenantExistenceOutcome> liveCallerTask;
            try
            {
                CancellationToken refreshToken = await gate.Entered.WaitAsync(Failsafe);
                liveCallerTask = snapshot.CheckAsync("North", CancellationToken.None);
                cancelledCallerTask.IsCompleted.Should().BeFalse();
                liveCallerTask.IsCompleted.Should().BeFalse();

                await cancelledCallerCts.CancelAsync();
                Func<Task> act = () => cancelledCallerTask.WaitAsync(Failsafe);
                var cancellation = await act.Should().ThrowAsync<OperationCanceledException>();
                cancellation.Which.CancellationToken.Should().Be(cancelledCallerCts.Token);
                refreshToken.IsCancellationRequested.Should().BeFalse();
                liveCallerTask.IsCompleted.Should().BeFalse();
            }
            finally
            {
                gate.Release(["North"]);
            }

            (await liveCallerTask.WaitAsync(Failsafe)).Should().Be(TenantExistenceOutcome.Exists);
            A.CallTo(() => dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }
    }

    [TestFixture]
    public class Given_The_Only_Waiter_Leaving_An_In_Flight_Refresh : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private CancellationToken _observedCancellationToken;
        private CancellationToken _waiterToken;
        private TenantExistenceOutcome _nextCallerOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            var gate = new GatedTenantLoad();
            _dataStoreProvider = CreateDataStoreProvider(gate);
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            using var waiterCts = new CancellationTokenSource();
            _waiterToken = waiterCts.Token;
            Task<TenantExistenceOutcome> waiterTask = snapshot.CheckAsync("North", _waiterToken);
            Task<TenantExistenceOutcome> nextCaller;
            try
            {
                CancellationToken refreshToken = await gate.Entered.WaitAsync(Failsafe);
                waiterTask.IsCompleted.Should().BeFalse();
                await waiterCts.CancelAsync();
                Func<Task> act = () => waiterTask.WaitAsync(Failsafe);
                var cancellation = await act.Should().ThrowAsync<OperationCanceledException>();
                _observedCancellationToken = cancellation.Which.CancellationToken;
                refreshToken.IsCancellationRequested.Should().BeFalse();

                nextCaller = snapshot.CheckAsync("North", CancellationToken.None);
                nextCaller.IsCompleted.Should().BeFalse();
            }
            finally
            {
                gate.Release(["North"]);
            }

            _nextCallerOutcome = await nextCaller.WaitAsync(Failsafe);
        }

        [Test]
        public void It_ends_the_waiter_with_its_own_cancellation()
        {
            _observedCancellationToken.Should().Be(_waiterToken);
        }

        [Test]
        public void It_answers_the_next_caller_from_the_refresh_the_waiter_left()
        {
            _nextCallerOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_loads_the_tenant_list_exactly_once()
        {
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }
    }

    [TestFixture]
    public class Given_ApplicationStopping_During_An_In_Flight_Refresh : IdentityTenantSnapshotTests
    {
        private TenantExistenceOutcome _outcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            var gate = new GatedTenantLoad();
            IDataStoreProvider dataStoreProvider = CreateDataStoreProvider(gate);
            using var stoppingCts = new CancellationTokenSource();
            IHostApplicationLifetime lifetime = CreateLifetime(stoppingCts.Token);
            var snapshot = CreateSnapshot(dataStoreProvider, timeProvider, lifetime);

            Task<TenantExistenceOutcome> checkTask = snapshot.CheckAsync("North", CancellationToken.None);
            try
            {
                CancellationToken refreshToken = await gate.Entered.WaitAsync(Failsafe);
                refreshToken.IsCancellationRequested.Should().BeFalse();
                checkTask.IsCompleted.Should().BeFalse();

                await stoppingCts.CancelAsync();
                refreshToken.IsCancellationRequested.Should().BeTrue();
                _outcome = await checkTask.WaitAsync(Failsafe);
            }
            finally
            {
                gate.Release(["North"]);
            }
        }

        [Test]
        public void It_returns_Unavailable()
        {
            _outcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }
    }

    [TestFixture]
    public class Given_A_Refresh_That_Exceeds_Its_Budget : IdentityTenantSnapshotTests
    {
        private TenantExistenceOutcome _outcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            var gate = new GatedTenantLoad();
            IDataStoreProvider dataStoreProvider = CreateDataStoreProvider(gate);
            var snapshot = CreateSnapshot(dataStoreProvider, timeProvider);

            Task<TenantExistenceOutcome> checkTask = snapshot.CheckAsync("North", CancellationToken.None);
            try
            {
                CancellationToken refreshToken = await gate.Entered.WaitAsync(Failsafe);
                TimeSpan tick = TimeSpan.FromTicks(1);
                timeProvider.Advance(TimeSpan.FromSeconds(30) - tick);
                refreshToken.IsCancellationRequested.Should().BeFalse();
                checkTask.IsCompleted.Should().BeFalse();

                timeProvider.Advance(tick);
                refreshToken.IsCancellationRequested.Should().BeTrue();
                _outcome = await checkTask.WaitAsync(Failsafe);
            }
            finally
            {
                gate.Release(["North"]);
            }
        }

        [Test]
        public void It_returns_Unavailable()
        {
            _outcome.Should().Be(TenantExistenceOutcome.Unavailable);
        }
    }

    [TestFixture]
    public class Given_The_Datastore_Independence_Requirement : IdentityTenantSnapshotTests
    {
        private TenantExistenceOutcome _outcome;
        private IDataStoreProvider _dataStoreProvider = null!;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new FakeTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            _outcome = await snapshot.CheckAsync("North", CancellationToken.None);
        }

        [Test]
        public void It_returns_Exists_for_the_known_tenant()
        {
            _outcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_calls_nothing_on_the_provider_but_LoadTenants()
        {
            Fake.GetCalls(_dataStoreProvider)
                .Select(call => call.Method.Name)
                .Should()
                .Equal(nameof(IDataStoreProvider.LoadTenants));
        }
    }

    /// <summary>
    /// A <see cref="FakeTimeProvider" /> that runs a one-shot callback the next time the clock is read
    /// after being armed. <see cref="IdentityTenantSnapshot.CheckAsync" /> reads the clock exactly once
    /// between observing its snapshot and entering the refresh gate, so arming the hook lets a test
    /// complete another caller's refresh at precisely that point.
    /// </summary>
    private sealed class InterleavingTimeProvider : FakeTimeProvider
    {
        private Action? _onNextRead;

        public void ArmNextRead(Action onNextRead) => _onNextRead = onNextRead;

        public override DateTimeOffset GetUtcNow()
        {
            Action? onNextRead = _onNextRead;
            _onNextRead = null;
            onNextRead?.Invoke();
            return base.GetUtcNow();
        }
    }

    [TestFixture]
    public class Given_A_Stale_Reader_Entering_The_Gate_After_Another_Refresh_Completed
        : IdentityTenantSnapshotTests
    {
        private IDataStoreProvider _dataStoreProvider = null!;
        private TenantExistenceOutcome _staleReaderOutcome;
        private TenantExistenceOutcome _racingCallerOutcome;

        [SetUp]
        public async Task Setup()
        {
            var timeProvider = new InterleavingTimeProvider();
            _dataStoreProvider = CreateDataStoreProvider();
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .Returns(Task.FromResult<IList<string>>(["North"]));
            var snapshot = CreateSnapshot(_dataStoreProvider, timeProvider);

            // First successful refresh, then let it expire.
            await snapshot.CheckAsync("North", CancellationToken.None);
            timeProvider.Advance(TimeSpan.FromSeconds(61));

            // The stale reader has already read the expired snapshot when its freshness check reads the
            // clock; at that instant a racing caller completes a brand new refresh.
            timeProvider.ArmNextRead(() =>
                _racingCallerOutcome = snapshot
                    .CheckAsync("North", CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()
            );

            _staleReaderOutcome = await snapshot.CheckAsync("North", CancellationToken.None);
        }

        [Test]
        public void It_answers_Exists_for_the_racing_caller()
        {
            _racingCallerOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_answers_Exists_for_the_stale_reader()
        {
            _staleReaderOutcome.Should().Be(TenantExistenceOutcome.Exists);
        }

        [Test]
        public void It_does_not_start_a_redundant_refresh_for_the_stale_reader()
        {
            // One call for the initial fill and one for the racing caller's refresh; the stale reader
            // must reuse the snapshot that refresh just produced.
            A.CallTo(() => _dataStoreProvider.LoadTenants(A<CancellationToken>._))
                .MustHaveHappenedTwiceExactly();
        }
    }
}
