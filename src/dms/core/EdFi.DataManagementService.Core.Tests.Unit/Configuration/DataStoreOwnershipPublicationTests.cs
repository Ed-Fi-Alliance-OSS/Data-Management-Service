// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Tests.Unit.TestSupport;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Configuration;

/// <summary>
/// The Core-owned publication seam: what a reconciler is handed after a successful configuration load,
/// when it is not handed anything at all, and what ordering the provider guarantees between overlapping
/// tenant loads.
/// </summary>
[TestFixture]
public class DataStoreOwnershipPublicationTests
{
    private const string EncryptionKey = "TestEncryptionKey123456789012345678901234567890";

    private const string TenantAPrimary = "host=tenant-a;database=edfi;";
    private const string TenantBPrimary = "host=tenant-b;database=edfi;";
    private const string SharedReplica = "host=shared-replica;database=edfi;";
    private const string SnapshotConnection = "host=snapshot;database=edfi;";

    private static string Encrypt(string plainText)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(EncryptionKey.PadRight(32, '0')[..32]);
        using var aes = Aes.Create();
        aes.Key = keyBytes;
        aes.GenerateIV();

        using var encryptor = aes.CreateEncryptor();
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

        byte[] result = new byte[aes.IV.Length + cipherBytes.Length];
        Buffer.BlockCopy(aes.IV, 0, result, 0, aes.IV.Length);
        Buffer.BlockCopy(cipherBytes, 0, result, aes.IV.Length, cipherBytes.Length);

        return Convert.ToBase64String(result);
    }

    private static object Derivative(string derivativeType, string connectionString) =>
        new
        {
            Id = 10L,
            DataStoreId = 1L,
            DerivativeType = derivativeType,
            ConnectionString = Encrypt(connectionString),
        };

    private static object DataStoreJson(
        long id,
        string name,
        string? primaryConnectionString,
        params object[] derivatives
    ) =>
        new
        {
            Id = id,
            DataStoreType = "Production",
            Name = name,
            ConnectionString = primaryConnectionString is null ? null : Encrypt(primaryConnectionString),
            DataStoreContexts = Array.Empty<object>(),
            DataStoreDerivatives = derivatives,
        };

    /// <summary>Records every snapshot it is given, in the order it was given them.</summary>
    private sealed class RecordingReconciler(Action<DataStoreOwnershipSnapshot>? onReconcile = null)
        : IDataStoreOwnershipReconciler
    {
        private readonly List<DataStoreOwnershipSnapshot> _snapshots = [];

        public IReadOnlyList<DataStoreOwnershipSnapshot> Snapshots
        {
            get
            {
                lock (_snapshots)
                {
                    return [.. _snapshots];
                }
            }
        }

        public void Reconcile(DataStoreOwnershipSnapshot snapshot)
        {
            onReconcile?.Invoke(snapshot);

            lock (_snapshots)
            {
                _snapshots.Add(snapshot);
            }
        }
    }

    private sealed class ThrowingReconciler(Exception exception) : IDataStoreOwnershipReconciler
    {
        public int Calls { get; private set; }

        public void Reconcile(DataStoreOwnershipSnapshot snapshot)
        {
            Calls++;
            throw exception;
        }
    }

    private sealed class ResponseHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(_respond(request));
    }

    /// <summary>
    /// Serves a per-tenant body, so one provider can load two tenants with different configuration.
    /// The tenant is read from the header the provider sends.
    /// </summary>
    private static HttpMessageHandler HandlerFor(IReadOnlyDictionary<string, object> responsesByTenant) =>
        new ResponseHandler(request =>
        {
            string tenant = request.Headers.TryGetValues("Tenant", out IEnumerable<string>? values)
                ? values.FirstOrDefault() ?? string.Empty
                : string.Empty;

            return responsesByTenant.TryGetValue(tenant, out object? response)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(response)),
                }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{}"),
                };
        });

    private static ConfigurationServiceDataStoreProvider CreateProvider(
        HttpMessageHandler handler,
        ILogger<ConfigurationServiceDataStoreProvider> logger,
        params IDataStoreOwnershipReconciler[] reconcilers
    )
    {
        var tokenHandler = A.Fake<IConfigurationServiceTokenHandler>();
        A.CallTo(() =>
                tokenHandler.GetTokenAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._)
            )
            .Returns(new ConfigurationServiceTokenLease("valid-token", 1));

        HttpClient httpClient = new(handler) { BaseAddress = new Uri("https://api.example.com/") };

        return new ConfigurationServiceDataStoreProvider(
            new ConfigurationServiceApiClient(httpClient),
            tokenHandler,
            new ConfigurationServiceContext("clientId", "secret", "scope"),
            logger,
            new ConnectionStringDecryptionService(EncryptionKey),
            cacheSettings: null,
            timeProvider: null,
            reconcilers: reconcilers
        );
    }

    private static IEnumerable<string> ConnectionStringsOf(DataStoreOwnershipSnapshot snapshot) =>
        snapshot.Owners.Select(owner => owner.ConfiguredConnectionString);

    [TestFixture]
    public class Given_Two_Tenants_Loaded_In_Turn : DataStoreOwnershipPublicationTests
    {
        private RecordingReconciler _reconciler = null!;

        [SetUp]
        public async Task Setup()
        {
            _reconciler = new RecordingReconciler();

            Dictionary<string, object> responses = new()
            {
                ["tenant-a"] = new[]
                {
                    DataStoreJson(1, "A", TenantAPrimary, Derivative("ReadReplica", SharedReplica)),
                },
                ["tenant-b"] = new[]
                {
                    DataStoreJson(2, "B", TenantBPrimary, Derivative("Snapshot", SnapshotConnection)),
                },
            };

            var provider = CreateProvider(
                HandlerFor(responses),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                _reconciler
            );

            await provider.LoadDataStores("tenant-a");
            await provider.LoadDataStores("tenant-b");
        }

        [Test]
        public void It_reconciles_once_per_publication()
        {
            _reconciler.Snapshots.Should().HaveCount(2);
        }

        [Test]
        public void It_versions_monotonically()
        {
            _reconciler.Snapshots.Select(snapshot => snapshot.Version).Should().Equal(1L, 2L);
        }

        /// <summary>
        /// The second publication carries both tenants, not only the one that was loaded. A consumer
        /// deciding what it may stop owning cannot answer that from one tenant's configuration.
        /// </summary>
        [Test]
        public void It_publishes_the_union_of_every_loaded_tenant()
        {
            ConnectionStringsOf(_reconciler.Snapshots[1])
                .Should()
                .BeEquivalentTo(TenantAPrimary, SharedReplica, TenantBPrimary, SnapshotConnection);
        }

        [Test]
        public void It_publishes_only_the_first_tenant_before_the_second_is_loaded()
        {
            ConnectionStringsOf(_reconciler.Snapshots[0])
                .Should()
                .BeEquivalentTo(TenantAPrimary, SharedReplica);
        }

        [Test]
        public void It_names_the_tenant_and_data_store_of_each_owner()
        {
            _reconciler
                .Snapshots[1]
                .Owners.Should()
                .Contain(owner =>
                    owner.TenantKey == "tenant-b"
                    && owner.ParentDataStoreId == 2
                    && owner.Kind == EffectiveTargetKind.Snapshot
                    && owner.ConfiguredConnectionString == SnapshotConnection
                );
        }
    }

    /// <summary>
    /// Two tenants configured with the same connection string both own it. A consumer must see both
    /// claims, or dropping one tenant would look like the string becoming unowned.
    /// </summary>
    [TestFixture]
    public class Given_Two_Tenants_Sharing_A_Connection_String : DataStoreOwnershipPublicationTests
    {
        [Test]
        public async Task It_publishes_one_owner_per_claiming_tenant()
        {
            RecordingReconciler reconciler = new();

            Dictionary<string, object> responses = new()
            {
                ["tenant-a"] = new[] { DataStoreJson(1, "A", SharedReplica) },
                ["tenant-b"] = new[] { DataStoreJson(2, "B", SharedReplica) },
            };

            var provider = CreateProvider(
                HandlerFor(responses),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                reconciler
            );

            await provider.LoadDataStores("tenant-a");
            await provider.LoadDataStores("tenant-b");

            ImmutableArray<ConfiguredTargetOwner> owners = reconciler.Snapshots[1].Owners;

            owners.Should().HaveCount(2);
            owners.Select(owner => owner.TenantKey).Should().BeEquivalentTo("tenant-a", "tenant-b");
            owners.Should().OnlyContain(owner => owner.ConfiguredConnectionString == SharedReplica);
        }
    }

    [TestFixture]
    public class Given_A_Failed_Configuration_Load : DataStoreOwnershipPublicationTests
    {
        private RecordingReconciler _reconciler = null!;
        private ConfigurationServiceDataStoreProvider _provider = null!;

        [SetUp]
        public void Setup()
        {
            _reconciler = new RecordingReconciler();

            _provider = CreateProvider(
                new ResponseHandler(_ => throw new HttpRequestException("the service is down")),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                _reconciler
            );
        }

        [Test]
        public async Task It_fails_the_load()
        {
            Func<Task> load = () => _provider.LoadDataStores("tenant-a");

            await load.Should().ThrowAsync<InvalidOperationException>();
        }

        /// <summary>
        /// Nothing was published, so nothing may be reconciled: a reconciler that acted on a failed
        /// load would retire owners the configuration still claims.
        /// </summary>
        [Test]
        public async Task It_reconciles_nothing()
        {
            try
            {
                await _provider.LoadDataStores("tenant-a");
            }
            catch (InvalidOperationException)
            {
                // The throw is asserted separately.
            }

            _reconciler.Snapshots.Should().BeEmpty();
        }

        /// <summary>
        /// And it consumes no version, so the next successful load is still version 1 - a reconciler
        /// that rejects non-increasing versions must not be handed a gap it reads as a lost snapshot.
        /// </summary>
        [Test]
        public async Task It_consumes_no_version()
        {
            try
            {
                await _provider.LoadDataStores("tenant-a");
            }
            catch (InvalidOperationException)
            {
                // Asserted separately.
            }

            RecordingReconciler reconciler = new();
            var provider = CreateProvider(
                HandlerFor(
                    new Dictionary<string, object>
                    {
                        ["tenant-a"] = new[] { DataStoreJson(1, "A", TenantAPrimary) },
                    }
                ),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                reconciler
            );

            await provider.LoadDataStores("tenant-a");

            reconciler.Snapshots[0].Version.Should().Be(1);
        }
    }

    [TestFixture]
    public class Given_A_Reconciler_That_Throws : DataStoreOwnershipPublicationTests
    {
        /// <summary>
        /// Every rendered message, every structured property value, and every attached exception, so a
        /// secret cannot hide in any of the three.
        /// </summary>
        private static IEnumerable<string> AllLoggedText(
            RecordingLogger<ConfigurationServiceDataStoreProvider> logger
        ) =>
            [
                .. logger.Records.Select(record => record.Message),
                .. logger.Records.SelectMany(record =>
                    record.Properties.Values.Select(value => value?.ToString() ?? string.Empty)
                ),
                .. logger.Records.Select(record => record.Exception?.ToString() ?? string.Empty),
            ];

        /// <summary>
        /// An exception carrying configured connection material in every place one can hide: the
        /// message, the inner exception, and the data dictionary. A reconciler is arbitrary code that
        /// was just handed every configured string, so an exception quoting one back is the expected
        /// case rather than a contrived one.
        /// </summary>
        private static Exception LeakyException()
        {
            InvalidOperationException inner = new($"inner names the snapshot: {SnapshotConnection}");
            InvalidOperationException exception = new($"reconciler failed against {TenantAPrimary}", inner);
            exception.Data["connection"] = SharedReplica;
            return exception;
        }

        private RecordingLogger<ConfigurationServiceDataStoreProvider> _logger = null!;
        private ThrowingReconciler _throwing = null!;
        private RecordingReconciler _after = null!;
        private IList<DataStore> _loaded = null!;

        [SetUp]
        public async Task Setup()
        {
            _logger = new RecordingLogger<ConfigurationServiceDataStoreProvider>();
            _throwing = new ThrowingReconciler(LeakyException());
            _after = new RecordingReconciler();

            var provider = CreateProvider(
                HandlerFor(
                    new Dictionary<string, object>
                    {
                        ["tenant-a"] = new[]
                        {
                            DataStoreJson(
                                1,
                                "A",
                                TenantAPrimary,
                                Derivative("Snapshot", SnapshotConnection),
                                Derivative("ReadReplica", SharedReplica)
                            ),
                        },
                    }
                ),
                _logger,
                _throwing,
                _after
            );

            _loaded = await provider.LoadDataStores("tenant-a");
        }

        [Test]
        public void It_does_not_fail_the_load()
        {
            _loaded.Should().ContainSingle();
        }

        /// <summary>
        /// The configuration is already published and correct by the time reconcilers run, so one
        /// failing must not deprive the others of a snapshot they can act on.
        /// </summary>
        [Test]
        public void It_still_invokes_the_next_reconciler()
        {
            _throwing.Calls.Should().Be(1);
            _after.Snapshots.Should().ContainSingle();
        }

        [Test]
        public void It_warns_naming_the_reconciler_and_the_exception_type()
        {
            // The fixture's values are legacy, so each also logs the legacy-format warning.
            LogRecord warning = _logger
                .Records.Where(record =>
                    record.Level == LogLevel.Warning && !record.Message.Contains("legacy AES-CBC format")
                )
                .Should()
                .ContainSingle()
                .Subject;

            warning.Message.Should().Contain("ThrowingReconciler");
            warning.Message.Should().Contain(nameof(InvalidOperationException));
        }

        /// <summary>
        /// Nothing the reconciler put in its exception reaches the log: not the message, not the inner
        /// exception, not the data dictionary, and not the exception object itself, which the logger
        /// would render in full.
        /// </summary>
        [Test]
        public void It_logs_no_connection_material()
        {
            IEnumerable<string> loggedText = AllLoggedText(_logger);

            loggedText.Should().NotContain(text => text.Contains(TenantAPrimary, StringComparison.Ordinal));
            loggedText
                .Should()
                .NotContain(text => text.Contains(SnapshotConnection, StringComparison.Ordinal));
            loggedText.Should().NotContain(text => text.Contains(SharedReplica, StringComparison.Ordinal));
        }

        /// <summary>
        /// Stated separately because it is the mechanism: attaching the exception at all would render
        /// its message, inner exception, and stack into the log regardless of the message template.
        /// </summary>
        [Test]
        public void It_attaches_no_exception_to_the_warning()
        {
            _logger
                .Records.Where(record => record.Level == LogLevel.Warning)
                .Should()
                .OnlyContain(record => record.Exception == null);
        }
    }

    [TestFixture]
    public class Given_Overlapping_Tenant_Publications : DataStoreOwnershipPublicationTests
    {
        /// <summary>
        /// Two loads, both genuinely in flight, whose fetches are released one at a time so the test
        /// chooses which tenant publishes first. The first reconciliation is then held until the other
        /// load's fetch has completed, so the second load is past its I/O and heading for publication
        /// while the first is still inside the critical section.
        /// </summary>
        /// <remarks>
        /// Every step is driven by a gate rather than by elapsed time. The timeouts exist only so a
        /// broken or deadlocked implementation fails instead of hanging the suite; none of them
        /// creates the interleaving, and none of them is what an assertion reads.
        ///
        /// Run for both completion orders and for shared as well as distinct configured strings,
        /// because the union and the ownership count differ between those two shapes.
        /// </remarks>
        [TestCase("tenant-a", "tenant-b", true)]
        [TestCase("tenant-b", "tenant-a", true)]
        [TestCase("tenant-a", "tenant-b", false)]
        [TestCase("tenant-b", "tenant-a", false)]
        public async Task It_publishes_in_the_order_the_fetches_complete(
            string firstTenant,
            string secondTenant,
            bool shareConnectionString
        )
        {
            static Task WithTimeout(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10));

            Dictionary<string, TaskCompletionSource> fetchGates = new()
            {
                [firstTenant] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                [secondTenant] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            Dictionary<string, TaskCompletionSource> fetchCompleted = new()
            {
                [firstTenant] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                [secondTenant] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            };

            string aConnection = TenantAPrimary;
            string bConnection = shareConnectionString ? TenantAPrimary : TenantBPrimary;

            Dictionary<string, object> responses = new()
            {
                ["tenant-a"] = new[] { DataStoreJson(1, "A", aConnection) },
                ["tenant-b"] = new[] { DataStoreJson(2, "B", bConnection) },
            };

            // The handler holds each tenant's fetch until the test releases it, and announces when it
            // has returned, so completion order is chosen rather than raced for.
            HttpMessageHandler handler = new GatedResponseHandler(responses, fetchGates, fetchCompleted);

            using ManualResetEventSlim releaseFirstReconcile = new(initialState: false);
            TaskCompletionSource firstReconcileEntered = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            int inside = 0;
            int maxInside = 0;
            List<long> versions = [];

            RecordingReconciler reconciler = new(_ =>
            {
                int now = Interlocked.Increment(ref inside);
                InterlockedMax(ref maxInside, now);

                if (firstReconcileEntered.TrySetResult())
                {
                    // Held open until the test says otherwise. Nothing about the duration matters:
                    // the test releases it only once the other load has finished its fetch.
                    releaseFirstReconcile.Wait(TimeSpan.FromSeconds(10));
                }

                Interlocked.Decrement(ref inside);
            });

            var provider = CreateProvider(
                handler,
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                reconciler
            );

            Task<IList<DataStore>> firstLoad = Task.Run(() => provider.LoadDataStores(firstTenant));
            Task<IList<DataStore>> secondLoad = Task.Run(() => provider.LoadDataStores(secondTenant));

            // Let the first tenant's fetch complete, and wait until its reconciliation is inside.
            fetchGates[firstTenant].SetResult();
            await WithTimeout(fetchCompleted[firstTenant].Task);
            await WithTimeout(firstReconcileEntered.Task);

            // Now let the second tenant's fetch complete. It is past its I/O and heading for
            // publication while the first reconciliation is still inside.
            fetchGates[secondTenant].SetResult();
            await WithTimeout(fetchCompleted[secondTenant].Task);

            releaseFirstReconcile.Set();
            await WithTimeout(Task.WhenAll(firstLoad, secondLoad));

            lock (versions)
            {
                versions.AddRange(reconciler.Snapshots.Select(snapshot => snapshot.Version));
            }

            // Exact order, unsorted: the tenant whose fetch completed first must be version 1.
            versions.Should().Equal(1L, 2L);
            maxInside.Should().Be(1, "publication is serialized by the provider-wide lock");

            reconciler.Snapshots[0].Owners.Select(owner => owner.TenantKey).Should().Equal(firstTenant);

            // The last snapshot is the full union either way; with a shared string both tenants own it.
            reconciler
                .Snapshots[1]
                .Owners.Select(owner => owner.TenantKey)
                .Should()
                .BeEquivalentTo("tenant-a", "tenant-b");

            ConnectionStringsOf(reconciler.Snapshots[1])
                .Should()
                .BeEquivalentTo(
                    shareConnectionString ? [aConnection, aConnection] : [aConnection, bConnection]
                );
        }

        private static void InterlockedMax(ref int target, int candidate)
        {
            int observed = Volatile.Read(ref target);

            while (candidate > observed)
            {
                int exchanged = Interlocked.CompareExchange(ref target, candidate, observed);

                if (exchanged == observed)
                {
                    return;
                }

                observed = exchanged;
            }
        }

        /// <summary>
        /// Holds each tenant's response until that tenant's gate is released, then announces that the
        /// fetch has returned.
        /// </summary>
        private sealed class GatedResponseHandler(
            IReadOnlyDictionary<string, object> responses,
            IReadOnlyDictionary<string, TaskCompletionSource> gates,
            IReadOnlyDictionary<string, TaskCompletionSource> completed
        ) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken
            )
            {
                string tenant = request.Headers.TryGetValues("Tenant", out IEnumerable<string>? values)
                    ? values.FirstOrDefault() ?? string.Empty
                    : string.Empty;

                if (gates.TryGetValue(tenant, out TaskCompletionSource? gate))
                {
                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }

                string content = responses.TryGetValue(tenant, out object? response)
                    ? JsonSerializer.Serialize(response)
                    : "[]";

                HttpResponseMessage message = new(HttpStatusCode.OK) { Content = new StringContent(content) };

                completed.TryGetValue(tenant, out TaskCompletionSource? done);
                done?.TrySetResult();

                return message;
            }
        }
    }

    [TestFixture]
    public class Given_A_Refresh_That_Triggers_A_Publication : DataStoreOwnershipPublicationTests
    {
        /// <summary>
        /// The expiry refresh takes its per-tenant lock and then calls the load, which takes the
        /// publication lock. The order is always tenant then publication and there is no inverse path,
        /// so the nesting cannot deadlock. This drives it end to end rather than reasoning about it.
        /// </summary>
        [Test]
        public async Task It_publishes_without_deadlocking()
        {
            var time = new FakeTimeProvider();
            RecordingReconciler reconciler = new();
            var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRefresh = new TaskCompletionSource<ConfigurationServiceTokenLease>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var lease = new ConfigurationServiceTokenLease("valid-token", 1);
            var tokenHandler = A.Fake<IConfigurationServiceTokenHandler>();
            A.CallTo(() =>
                    tokenHandler.GetTokenAsync(A<string>._, A<string>._, A<string>._, A<CancellationToken>._)
                )
                .Returns(lease)
                .Once()
                .Then.ReturnsLazily(() =>
                {
                    refreshEntered.TrySetResult();
                    return releaseRefresh.Task;
                });

            Dictionary<string, object> responses = new()
            {
                ["tenant-a"] = new[] { DataStoreJson(1, "A", TenantAPrimary) },
            };
            using HttpClient httpClient = new(HandlerFor(responses))
            {
                BaseAddress = new Uri("https://api.example.com/"),
            };

            ConfigurationServiceDataStoreProvider provider = new(
                new ConfigurationServiceApiClient(httpClient),
                tokenHandler,
                new ConfigurationServiceContext("clientId", "secret", "scope"),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                new ConnectionStringDecryptionService(EncryptionKey),
                new CacheSettings
                {
                    DataStoreCacheRefreshEnabled = true,
                    DataStoreCacheExpirationSeconds = 60,
                },
                time,
                [reconciler]
            );

            TimeSpan failsafe = TimeSpan.FromSeconds(10);
            TimeSpan tick = TimeSpan.FromTicks(1);
            await provider.LoadDataStores("tenant-a").WaitAsync(failsafe);
            responses["tenant-a"] = new[] { DataStoreJson(1, "A", SnapshotConnection) };

            // Force a real suspension inside the tenant lock. An immediately available token
            // could let the load publish synchronously even if the refresh forgot to await it.
            Task refresh;
            try
            {
                time.Advance(TimeSpan.FromSeconds(60) - tick);
                await provider.RefreshInstancesIfExpiredAsync("tenant-a").WaitAsync(failsafe);
                refreshEntered.Task.IsCompleted.Should().BeFalse();

                time.Advance(tick);
                refresh = provider.RefreshInstancesIfExpiredAsync("tenant-a");
                await refreshEntered.Task.WaitAsync(failsafe);
                refresh.IsCompleted.Should().BeFalse("the refresh must await the new configuration");
                reconciler.Snapshots.Select(snapshot => snapshot.Version).Should().Equal(1L);
                ConnectionStringsOf(reconciler.Snapshots[0]).Should().Equal(TenantAPrimary);
            }
            finally
            {
                releaseRefresh.TrySetResult(lease);
            }

            await refresh.WaitAsync(failsafe);
            reconciler.Snapshots.Select(snapshot => snapshot.Version).Should().Equal(1L, 2L);
            ConnectionStringsOf(reconciler.Snapshots[1]).Should().Equal(SnapshotConnection);
        }
    }

    [TestFixture]
    public class Given_A_Provider_Invalid_Derivative : DataStoreOwnershipPublicationTests
    {
        /// <summary>
        /// Publication copies strings and parses nothing, so a configured value no provider could open
        /// is published like any other owner. Parsing here would abort the publication of an entire
        /// tenant over one bad derivative.
        /// </summary>
        [Test]
        public async Task It_is_published_verbatim()
        {
            const string NotAConnectionString = "  this is not a connection string at all ;; ";
            RecordingReconciler reconciler = new();

            var provider = CreateProvider(
                HandlerFor(
                    new Dictionary<string, object>
                    {
                        ["tenant-a"] = new[]
                        {
                            DataStoreJson(
                                1,
                                "A",
                                TenantAPrimary,
                                Derivative("ReadReplica", NotAConnectionString)
                            ),
                        },
                    }
                ),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>(),
                reconciler
            );

            await provider.LoadDataStores("tenant-a");

            reconciler
                .Snapshots[0]
                .Owners.Should()
                .Contain(owner =>
                    owner.Kind == EffectiveTargetKind.ReadReplica
                    && owner.ConfiguredConnectionString == NotAConnectionString
                );
        }
    }

    [TestFixture]
    public class Given_No_Registered_Reconcilers : DataStoreOwnershipPublicationTests
    {
        /// <summary>
        /// How this unit ships: the seam exists and versions advance, but nothing consumes it yet.
        /// </summary>
        [Test]
        public async Task It_loads_normally()
        {
            var provider = CreateProvider(
                HandlerFor(
                    new Dictionary<string, object>
                    {
                        ["tenant-a"] = new[] { DataStoreJson(1, "A", TenantAPrimary) },
                    }
                ),
                new RecordingLogger<ConfigurationServiceDataStoreProvider>()
            );

            IList<DataStore> loaded = await provider.LoadDataStores("tenant-a");

            loaded.Should().ContainSingle();
            provider.GetById(1, "tenant-a").Should().NotBeNull();
        }
    }
}
