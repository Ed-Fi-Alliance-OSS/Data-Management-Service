// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using EdFi.DataManagementService.Core.DocumentCache.Cdc;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Ddl = EdFi.DataManagementService.Backend.Ddl;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Unit;

[TestFixture(Ddl.CdcProvider.Postgresql)]
[TestFixture(Ddl.CdcProvider.SqlServer)]
[Platform(Exclude = "Win", Reason = "Local CDC state requires Unix owner-only permissions.")]
internal class Given_CdcConnectorRegistration(Ddl.CdcProvider provider) : CdcRegistrationTestBase(provider)
{
    [Test]
    public async Task It_rejects_a_worker_without_native_document_cache_qualification_before_registration()
    {
        var jsonType = Provider == Ddl.CdcProvider.SqlServer ? "json" : "jsonb";
        var sources = CdcConnectorTemplateTestData
            .BuildRequiredSourceTableInventory(Provider)
            .Select(table =>
                table.TableKind == Ddl.CdcSourceTableKind.DocumentCache
                    ? new Ddl.CdcSourceTableInventory(
                        table.TableKind,
                        table.TableName,
                        table.EmittedQuotedTableName,
                        [
                            .. table.Columns,
                            CdcConnectorTemplateTestData.BuildColumn(Provider, "DocumentJson", 2, jsonType),
                        ]
                    )
                    : table
            )
            .ToArray();
        var executor = A.Fake<Ddl.ICdcProviderDatabaseExecutor>();
        IReadOnlyList<IReadOnlyDictionary<string, string?>> rows =
        [
            new Dictionary<string, string?> { ["physical_schema_version"] = "v2" },
        ];
        A.CallTo(() => executor.QueryAsync(A<string>._, A<CancellationToken>._)).Returns(rows);
        _request = CdcDeploymentRequestTestData.Request(
            Provider,
            worker: Provider == Ddl.CdcProvider.SqlServer
                ? CdcDeploymentRequestTestData.Worker()
                : _request.WorkerPolicy,
            sourceInventory: Provider == Ddl.CdcProvider.SqlServer
                ? sources
                : _request.ProviderSetup.ExpectedSourceInventory,
            databaseExecutor: executor
        );

        _trace.Clear();

        var result = await RunAsync();

        if (Provider == Ddl.CdcProvider.Postgresql)
        {
            result.State.Should().Be(CdcTransportEvidenceState.Observed);
            A.CallTo(() => executor.QueryAsync(A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
            _posts.Should().Be(1);
            return;
        }

        result.State.Should().Be(CdcTransportEvidenceState.Unavailable);
        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.NativeDocumentCacheWorkerRequired);
        result.Diagnostics[0].Message.Should().Contain("worker qualified for native DocumentJson");
        A.CallTo(() => executor.QueryAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        _trace.Should().BeEmpty();
        _posts.Should().Be(0);
        ReadJournal().Operations.Should().NotContain(o => o.Effect == CdcWorkflowEffect.RegisterConnector);
    }

    [TestCase(CdcDeploymentFailure.Unavailable, false)]
    [TestCase(CdcDeploymentFailure.Timeout, false)]
    [TestCase(CdcDeploymentFailure.Unavailable, true)]
    public async Task It_retries_transient_registration_reads_without_repeating_creation(
        CdcDeploymentFailure failure,
        bool loseCreateResponse
    )
    {
        var clock = await UseRegistrationClockAsync();
        if (loseCreateResponse)
        {
            _onCall = name =>
            {
                if (name == "post-after")
                {
                    throw new TimeoutException();
                }
            };
        }
        SetRegistrationConfigurationReads(read =>
        {
            if (read <= 2)
            {
                AssertRegistrationPending();
            }
            return read == 1
                ? new CdcTransportResult<IReadOnlyDictionary<string, string>>.Unavailable(
                    new(CdcDeploymentComponent.Connect, failure)
                )
                : Observed<IReadOnlyDictionary<string, string>>(_live);
        });

        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
        clock.PollDelays.Should().Be(1);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.RegisterConnector)
            .Completions.Should()
            .ContainSingle();
        AssertNoIncident();
    }

    [Test]
    public async Task It_retries_a_registration_read_that_exceeds_its_call_timeout()
    {
        ShortTiming(100);
        var clock = await UseRegistrationClockAsync();
        int reads = 0;
        A.CallTo(() => _connect.ReadConfigurationAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(
                async (CdcDeploymentRequest _, CancellationToken token) =>
                {
                    if (!_connectorExists)
                    {
                        return new CdcTransportResult<IReadOnlyDictionary<string, string>>.Absent();
                    }
                    if (++reads == 1)
                    {
                        AssertRegistrationPending();
                        clock.AdvanceDeadline(_request.Timing.CallTimeout - TimeSpan.FromTicks(1));
                        token.IsCancellationRequested.Should().BeFalse();
                        clock.AdvanceDeadline(TimeSpan.FromTicks(1));
                        token.IsCancellationRequested.Should().BeTrue();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    return Observed<IReadOnlyDictionary<string, string>>(_live);
                }
            );

        (await RunWithWatchdogAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
        clock.PollDelays.Should().Be(1);
    }

    [TestCase(CdcDeploymentFailure.Unavailable)]
    [TestCase(CdcDeploymentFailure.Timeout)]
    public async Task It_bounds_persistent_registration_read_failures_by_the_original_deadline(
        CdcDeploymentFailure failure
    )
    {
        ShortTiming(100);
        var clock = await UseRegistrationClockAsync();
        SetRegistrationConfigurationReads(_ => new CdcTransportResult<
            IReadOnlyDictionary<string, string>
        >.Unavailable(new(CdcDeploymentComponent.Connect, failure)));
        clock.OnPoll = () =>
        {
            if (clock.PollDelays == 3)
            {
                clock.AdvanceDeadline(_request.Timing.WaitTimeout - clock.Elapsed);
            }
        };

        var result = await RunWithWatchdogAsync();

        result.Diagnostics.Should().ContainSingle().Which.Failure.Should().Be(CdcDeploymentFailure.Timeout);
        result.Diagnostics[0].Component.Should().Be(CdcDeploymentComponent.Connect);
        clock.Elapsed.Should().Be(_request.Timing.WaitTimeout);
        clock.PollDelays.Should().Be(3);
        _posts.Should().Be(1);
        AssertRegistrationPending();
    }

    [Test]
    public async Task It_cancels_registration_read_polling_without_completing_or_repeating_creation()
    {
        var clock = await UseRegistrationClockAsync();
        using var cancellation = new CancellationTokenSource();
        SetRegistrationConfigurationReads(_ => new CdcTransportResult<
            IReadOnlyDictionary<string, string>
        >.Unavailable(new(CdcDeploymentComponent.Connect, CdcDeploymentFailure.Unavailable)));
        clock.OnPoll = cancellation.Cancel;

        Func<Task> run = () => RunAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(3));
        await run.Should().ThrowAsync<OperationCanceledException>();

        clock.PollDelays.Should().Be(1);
        _posts.Should().Be(1);
        AssertRegistrationPending();
        SetRegistrationConfigurationReads(_ => Observed<IReadOnlyDictionary<string, string>>(_live));
        clock.OnPoll = () => { };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
    }

    [Test]
    public async Task It_rejects_configuration_drift_after_a_transient_registration_read_failure()
    {
        var clock = await UseRegistrationClockAsync();
        SetRegistrationConfigurationReads(read =>
            read == 1
                ? new CdcTransportResult<IReadOnlyDictionary<string, string>>.Unavailable(
                    new(CdcDeploymentComponent.Connect, CdcDeploymentFailure.Unavailable)
                )
                : Observed<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>(_live) { ["tasks.max"] = "2" }
                )
        );

        var result = await RunAsync();

        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.ValidationFailed);
        clock.PollDelays.Should().Be(1);
        _posts.Should().Be(1);
        AssertRegistrationPending();
    }

    [TestCase(CdcDeploymentFailure.AuthenticationFailed)]
    [TestCase(CdcDeploymentFailure.ValidationFailed)]
    [TestCase(CdcDeploymentFailure.Conflict)]
    public async Task It_does_not_retry_definitive_registration_read_failures(CdcDeploymentFailure failure)
    {
        var clock = await UseRegistrationClockAsync();
        int reads = 0;
        SetRegistrationConfigurationReads(_ =>
        {
            reads++;
            return new CdcTransportResult<IReadOnlyDictionary<string, string>>.Unavailable(
                new(CdcDeploymentComponent.Connect, failure)
            );
        });

        var result = await RunAsync();

        result.Diagnostics.Should().ContainSingle().Which.Failure.Should().Be(failure);
        reads.Should().Be(1);
        clock.PollDelays.Should().Be(0);
        _posts.Should().Be(1);
        AssertRegistrationPending();
    }

    private void SetRegistrationConfigurationReads(
        Func<int, CdcTransportResult<IReadOnlyDictionary<string, string>>> read
    )
    {
        int reads = 0;
        A.CallTo(() => _connect.ReadConfigurationAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
                _connectorExists
                    ? read(++reads)
                    : new CdcTransportResult<IReadOnlyDictionary<string, string>>.Absent()
            );
    }

    private void AssertRegistrationPending()
    {
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.RegisterConnector)
            .Completions.Should()
            .BeEmpty();
        ReadJournal().Operations.Should().NotContain(o => o.Effect == CdcWorkflowEffect.EstablishConnector);
        _offsetReads.Should().Be(0);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_distinguishes_the_kafka_acl_deadline_from_caller_cancellation_before_post(
        bool cancelCaller
    )
    {
        var clock = await UseRegistrationClockAsync();
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pending = new TaskCompletionSource<CdcTransportResult<CdcKafkaAclEvidence>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        A.CallTo(() => _kafka.InspectAclsAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .Invokes((CdcDeploymentRequest _, CancellationToken token) => entered.SetResult(token))
            .Returns(pending.Task);

        // Only guard against a missing entry signal or a hung registration. The deadline uses fake time.
        var hangGuard = TimeSpan.FromSeconds(30);
        try
        {
            var registration = RunAsync(caller.Token);
            var aclToken = await entered.Task.WaitAsync(hangGuard);
            aclToken.IsCancellationRequested.Should().BeFalse();
            _posts.Should().Be(0);
            if (cancelCaller)
            {
                await caller.CancelAsync().WaitAsync(hangGuard);
                aclToken.IsCancellationRequested.Should().BeTrue();
                Func<Task> run = () => registration.WaitAsync(hangGuard);
                await run.Should().ThrowAsync<OperationCanceledException>();
                clock.Elapsed.Should().Be(TimeSpan.Zero);
            }
            else
            {
                var timing = _request.Timing;
                clock.AdvanceDeadline(timing.CallTimeout - TimeSpan.FromTicks(1));
                registration.IsCompleted.Should().BeFalse();
                aclToken.IsCancellationRequested.Should().BeFalse();
                _posts.Should().Be(0);
                clock.AdvanceDeadline(TimeSpan.FromTicks(1));
                aclToken.IsCancellationRequested.Should().BeTrue();

                var result = await registration.WaitAsync(hangGuard);
                caller.IsCancellationRequested.Should().BeFalse();
                clock.Elapsed.Should().Be(timing.CallTimeout).And.BeLessThan(timing.WaitTimeout);
                result.State.Should().Be(CdcTransportEvidenceState.Unavailable);
                var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
                diagnostic.Component.Should().Be(CdcDeploymentComponent.Kafka);
                diagnostic.Failure.Should().Be(CdcDeploymentFailure.Unavailable);
            }
            _posts.Should().Be(0);
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [TestCase("acls", 1)]
    [TestCase("worker", 2)]
    public async Task It_returns_timeout_for_expired_pre_registration_evidence_before_post(
        string stage,
        int occurrence
    )
    {
        var clock = await UseRegistrationClockAsync();
        int calls = 0;
        _onCall = name =>
        {
            if (name == stage && ++calls == occurrence)
            {
                clock.Advance(_request.Timing.MaximumObservationAge + TimeSpan.FromSeconds(1));
            }
        };
        var result = await RunAsync();
        result.Diagnostics.Should().ContainSingle().Which.Failure.Should().Be(CdcDeploymentFailure.Timeout);
        result
            .Diagnostics[0]
            .Component.Should()
            .Be(stage == "acls" ? CdcDeploymentComponent.Kafka : CdcDeploymentComponent.Worker);
        _posts.Should().Be(0);
        _trace.Should().NotContain("status");
        ReadJournal().Operations.Should().NotContain(o => o.Effect == CdcWorkflowEffect.EstablishConnector);
        _onCall = _ => { };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
    }

    [TestCase("provider", 2)]
    [TestCase("worker", 4)]
    public async Task It_reobserves_expired_establishment_passes_without_repeating_post(
        string stage,
        int occurrence
    )
    {
        var clock = await UseRegistrationClockAsync();
        int calls = 0;
        _onCall = name =>
        {
            if (name == stage && ++calls == occurrence)
            {
                clock.Advance(_request.Timing.MaximumObservationAge + TimeSpan.FromSeconds(1));
            }
            if (name == "offset" && _offsetReads == 2)
            {
                AssertEstablishmentPending();
                clock.PollDelays.Should().Be(1);
            }
        };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _offsetReads.Should().Be(2);
        _posts.Should().Be(1);
        clock.PollDelays.Should().Be(1);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .ContainSingle();
        AssertNoIncident();
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task It_reobserves_expired_status_at_each_establishment_checkpoint(int expiredRead)
    {
        var clock = await UseRegistrationClockAsync();
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                var status = Status();
                if (++reads > expiredRead)
                {
                    AssertEstablishmentPending();
                    clock.PollDelays.Should().Be(1);
                }
                return Observed(
                    new CdcConnectStatus(
                        status.Runtime with
                        {
                            ObservedAt =
                                clock.GetUtcNow()
                                - (
                                    reads == expiredRead
                                        ? _request.Timing.MaximumObservationAge + TimeSpan.FromSeconds(1)
                                        : TimeSpan.Zero
                                ),
                        },
                        status.WorkerId,
                        status.Tasks
                    )
                );
            });
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        reads.Should().Be(expiredRead + 3);
        _offsetReads.Should().Be(expiredRead == 1 ? 1 : 2);
        _posts.Should().Be(1);
        AssertNoIncident();
    }

    [TestCase("provider")]
    [TestCase("worker")]
    [TestCase("status")]
    public async Task It_bounds_persistent_observation_expiry_by_the_original_deadline(string stage)
    {
        ShortTiming(100);
        var clock = await UseRegistrationClockAsync();
        var timing = _request.Timing;
        SetPersistentExpiry(clock, stage);
        clock.OnPoll = () =>
        {
            if (clock.PollDelays == 3)
            {
                clock.AdvanceDeadline(timing.WaitTimeout - clock.Elapsed);
            }
        };
        var result = await RunWithWatchdogAsync();
        result.Diagnostics.Should().ContainSingle().Which.Failure.Should().Be(CdcDeploymentFailure.Timeout);
        clock.Elapsed.Should().Be(timing.WaitTimeout);
        clock.PollDelays.Should().Be(3);
        _request.Timing.Should().Be(timing);
        _posts.Should().Be(1);
        AssertEstablishmentPending();
        AssertNoIncident();
    }

    [Test]
    public async Task It_cancels_the_expiry_poll_and_preserves_reconcilable_provenance()
    {
        var clock = await UseRegistrationClockAsync();
        using var cancellation = new CancellationTokenSource();
        SetPersistentExpiry(clock, "status");
        clock.OnPoll = cancellation.Cancel;
        Func<Task> run = () => RunAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(3));
        await run.Should().ThrowAsync<OperationCanceledException>();
        AssertEstablishmentPending();
        _posts.Should().Be(1);
        AssertNoIncident();
        await UseRegistrationClockAsync();
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task It_rejects_future_status_evidence_without_polling(int futureRead)
    {
        var clock = await UseRegistrationClockAsync();
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                var status = Status();
                return Observed(
                    new CdcConnectStatus(
                        status.Runtime with
                        {
                            ObservedAt =
                                clock.GetUtcNow()
                                + (++reads == futureRead ? TimeSpan.FromMinutes(1) : TimeSpan.Zero),
                        },
                        status.WorkerId,
                        status.Tasks
                    )
                );
            });
        var result = await RunAsync();
        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.ValidationFailed);
        reads.Should().Be(futureRead);
        clock.PollDelays.Should().Be(0);
        AssertEstablishmentPending();
    }

    [TestCase("acls", 1)]
    [TestCase("worker", 2)]
    [TestCase("provider", 2)]
    [TestCase("worker", 4)]
    public async Task It_rejects_future_pass_evidence_without_polling(string stage, int occurrence)
    {
        var clock = await UseRegistrationClockAsync();
        int calls = 0;
        _onCall = name =>
        {
            if (name == stage && ++calls == occurrence)
            {
                clock.Advance(-TimeSpan.FromMinutes(1));
            }
        };
        var result = await RunAsync();
        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.ValidationFailed);
        clock.PollDelays.Should().Be(0);
        _posts.Should().Be(stage == "acls" || stage == "worker" && occurrence == 2 ? 0 : 1);
        ReadJournal()
            .Operations.Should()
            .NotContain(o => o.Effect == CdcWorkflowEffect.EstablishConnector && !o.Completions.IsEmpty);
    }

    [Test]
    public async Task It_preserves_established_offset_provenance_across_an_expired_pass()
    {
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        var journal = JsonSerializer.Serialize(ReadJournal());
        var clock = await UseRegistrationClockAsync();
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                var status = Status();
                return Observed(
                    new CdcConnectStatus(
                        status.Runtime with
                        {
                            ObservedAt =
                                clock.GetUtcNow()
                                - (
                                    ++reads == 1
                                        ? _request.Timing.MaximumObservationAge + TimeSpan.FromSeconds(1)
                                        : TimeSpan.Zero
                                ),
                        },
                        status.WorkerId,
                        status.Tasks
                    )
                );
            });
        _offsetState = CdcConnectOffsetState.Missing;
        _offsetReads = 0;
        var result = await RunAsync();
        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.ValidationFailed);
        reads.Should().Be(2);
        clock.PollDelays.Should().Be(1);
        _offsetReads.Should().Be(1);
        _posts.Should().Be(1);
        JsonSerializer.Serialize(ReadJournal()).Should().Be(journal);
        AssertNoIncident();
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task It_rejects_changed_worker_assignment_even_when_status_has_expired(int changedRead)
    {
        var clock = await UseRegistrationClockAsync();
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                var status = Status();
                bool changed = ++reads == changedRead;
                return Observed(
                    new CdcConnectStatus(
                        status.Runtime with
                        {
                            ObservedAt =
                                clock.GetUtcNow()
                                - (
                                    changed
                                        ? _request.Timing.MaximumObservationAge + TimeSpan.FromSeconds(1)
                                        : TimeSpan.Zero
                                ),
                        },
                        changed ? "other-worker:8083" : status.WorkerId,
                        status.Tasks
                    )
                );
            });
        var result = await RunAsync();
        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.ValidationFailed);
        reads.Should().Be(changedRead);
        clock.PollDelays.Should().Be(0);
        AssertEstablishmentPending();
    }

    // A hung registration fails the test independently of the fake call and poll deadlines.
    private Task<CdcTransportResult<CdcConnectorRegistrationReceipt>> RunWithWatchdogAsync() =>
        RunAsync().WaitAsync(TimeSpan.FromSeconds(30));

    private async Task<RegistrationClock> UseRegistrationClockAsync()
    {
        var clock = new RegistrationClock();
        ObservationTime = clock;
        await _services.DisposeAsync();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddCdcConnectorTemplates()
            .AddDmsCdcControlPlane();
        services.Configure<CdcBindingStateStoreOptions>(options => options.RootPath = _root);
        _services = services.BuildServiceProvider();
        var database = await _runtime.ObserveInitialDatabaseAsync(CancellationToken.None);
        A.CallTo(() => _runtime.ObserveInitialDatabaseAsync(A<CancellationToken>._))
            .ReturnsLazily(() => database with { ObservedAt = clock.GetUtcNow() });
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                Trace("status");
                var status = Status();
                return Observed(
                    new CdcConnectStatus(
                        status.Runtime with
                        {
                            ObservedAt = clock.GetUtcNow(),
                        },
                        status.WorkerId,
                        status.Tasks
                    )
                );
            });
        _controller = new(
            _store,
            _services.GetRequiredService<ICdcBindingLifecycleService>(),
            _provider,
            _templates,
            _kafka,
            _connect,
            _worker,
            clock
        )
        {
            PollDelayAsync = clock.DelayAsync,
        };
        return clock;
    }

    private void SetPersistentExpiry(RegistrationClock clock, string stage)
    {
        int workers = 0;
        _onCall = name =>
        {
            if (
                (stage == "provider" && name == "provider" && _posts > 0)
                || (stage == "worker" && name == "worker" && ++workers >= 4 && workers % 2 == 0)
            )
            {
                clock.Advance(_request.Timing.MaximumObservationAge + TimeSpan.FromSeconds(1));
            }
        };
        if (stage == "status")
        {
            A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
                .ReturnsLazily(() =>
                {
                    var status = Status();
                    return Observed(
                        new CdcConnectStatus(
                            status.Runtime with
                            {
                                ObservedAt =
                                    clock.GetUtcNow()
                                    - _request.Timing.MaximumObservationAge
                                    - TimeSpan.FromSeconds(1),
                            },
                            status.WorkerId,
                            status.Tasks
                        )
                    );
                });
        }
    }

    private void AssertEstablishmentPending() =>
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .BeEmpty();

    private void AssertNoIncident() =>
        Directory
            .GetFiles(_root, "*.json", SearchOption.AllDirectories)
            .Should()
            .NotContain(path => path.Contains("incidents", StringComparison.Ordinal));

    private sealed class RegistrationClock : TimeProvider
    {
        private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
        private TimeSpan _advance;
        public int PollDelays { get; private set; }
        public Action OnPoll { get; set; } = () => { };
        public TimeSpan Elapsed => _time.GetUtcNow() - _time.Start;

        public override DateTimeOffset GetUtcNow() => _time.GetUtcNow() + _advance;

        public override long TimestampFrequency => _time.TimestampFrequency;

        public override long GetTimestamp() => _time.GetTimestamp();

        // These observation-expiry cases deliberately move wall time without spending a call budget.
        public void Advance(TimeSpan elapsed) => _advance += elapsed;

        public void AdvanceDeadline(TimeSpan elapsed) => _time.Advance(elapsed);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => _time.CreateTimer(callback, state, dueTime, period);

        public Task DelayAsync(TimeSpan delay, TimeProvider clock, CancellationToken token)
        {
            delay.Should().BePositive();
            clock.Should().BeSameAs(this);
            PollDelays++;
            OnPoll();
            token.ThrowIfCancellationRequested();
            _time.Advance(delay);
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task It_establishes_only_after_policy_live_configuration_running_and_streaming_offsets()
    {
        var bindingPath = Directory
            .GetFiles(Path.Combine(_root, "bindings"), "*.json", SearchOption.AllDirectories)
            .Single();
        var before = await File.ReadAllBytesAsync(bindingPath);
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _trace.IndexOf("preflight").Should().BeLessThan(_trace.IndexOf("post-before"));
        _trace.IndexOf("acls").Should().BeLessThan(_trace.IndexOf("post-before"));
        _trace.IndexOf("status").Should().BeLessThan(_trace.IndexOf("offset"));
        _posts.Should().Be(1);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Single()
            .Evidence.Should()
            .Be(new CdcWorkflowCompletion.Connector(Offsets().SourcePartitionHash));
        _calls.Should().OnlyContain(c => c.Mode == Ddl.CdcProviderSetupMode.ValidateOnly);
        _calls[0].RequireUnconsumedInitialSlot.Should().BeTrue();
        _calls[^1].RequireUnconsumedInitialSlot.Should().BeFalse();
        (await File.ReadAllBytesAsync(bindingPath)).Should().Equal(before);
        ReadJournal().WriterPublicationAuthorized.Should().BeFalse();
    }

    [TestCase(CdcConnectorRuntimeState.Unassigned, 0, 1)]
    [TestCase(CdcConnectorRuntimeState.Running, 0, 1)]
    [TestCase(CdcConnectorRuntimeState.Running, 1, 1)]
    [TestCase(CdcConnectorRuntimeState.Running, 0, 2)]
    [TestCase(CdcConnectorRuntimeState.Unassigned, 0, 3)]
    [TestCase(CdcConnectorRuntimeState.Running, 1, 2)]
    public async Task It_waits_for_task_assignment_before_reading_offsets(
        CdcConnectorRuntimeState connectorState,
        int taskCount,
        int unassignedRead
    )
    {
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                var status = Status();
                if (++reads == unassignedRead)
                {
                    _offsetReads.Should().Be(unassignedRead == 1 ? 0 : 1);
                    status = new(
                        status.Runtime with
                        {
                            ConnectorState = connectorState,
                            TaskCount = taskCount,
                            RunningTaskCount = 0,
                            SoleTaskState =
                                taskCount == 0
                                    ? CdcConnectorRuntimeState.Unknown
                                    : CdcConnectorRuntimeState.Unassigned,
                        },
                        status.WorkerId,
                        taskCount == 0 ? [] : [new(0, CdcConnectorRuntimeState.Unassigned, "worker:8083")]
                    );
                }
                return Observed(status);
            });
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        reads.Should().BeGreaterThan(unassignedRead);
        if (unassignedRead > 1)
        {
            _offsetReads
                .Should()
                .BeGreaterThan(1, "a late unassigned task discards the earlier offset observation");
        }
        _offsetReads.Should().BeGreaterThan(0);
        _posts.Should().Be(1);
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task It_waits_for_initial_status_store_publication_without_recreating_the_connector(
        int absentRead
    )
    {
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
                ++reads == absentRead ? new CdcTransportResult<CdcConnectStatus>.Absent() : Observed(Status())
            );
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
        reads.Should().BeGreaterThan(absentRead);
        _offsetReads.Should().Be(absentRead == 1 ? 1 : 2);
    }

    [Test]
    public async Task It_rejects_missing_status_after_durable_establishment()
    {
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .Returns(new CdcTransportResult<CdcConnectStatus>.Absent());
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(1);
    }

    [TestCase(CdcConnectorRuntimeState.Failed, 2)]
    [TestCase(CdcConnectorRuntimeState.Stopped, 2)]
    [TestCase(CdcConnectorRuntimeState.Paused, 3)]
    public async Task It_rejects_late_failed_stopped_or_paused_tasks_without_establishment(
        CdcConnectorRuntimeState state,
        int changedRead
    )
    {
        int reads = 0;
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                if (++reads == changedRead)
                {
                    _runtimeState = state;
                }
                return Observed(Status());
            });
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _offsetReads.Should().Be(1);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .BeEmpty();
        A.CallTo(() => _connect.ResumeAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _connect.RestartAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Test]
    public async Task It_reconciles_an_existing_exact_connector_without_creation_or_rewriting_establishment()
    {
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        var before = JsonSerializer.Serialize(ReadJournal());
        _calls.Clear();
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
        _calls
            .Should()
            .OnlyContain(c =>
                c.Mode == Ddl.CdcProviderSetupMode.ValidateOnly && !c.RequireUnconsumedInitialSlot
            );
        JsonSerializer.Serialize(ReadJournal()).Should().Be(before);
    }

    [TestCase("post-before")]
    [TestCase("post-after")]
    public async Task It_reconciles_an_uncertain_post_by_independent_readback(string stage)
    {
        _onCall = name =>
        {
            if (name == stage)
            {
                throw new HttpRequestException("private-secret");
            }
        };
        var result = await RunAsync();
        result
            .State.Should()
            .Be(
                stage == "post-after"
                    ? CdcTransportEvidenceState.Observed
                    : CdcTransportEvidenceState.Unavailable
            );
        _onCall = _ => { };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(stage == "post-after" ? 1 : 2);
    }

    [TestCase("post-before")]
    [TestCase("post-after")]
    [TestCase("status")]
    [TestCase("offset")]
    public async Task It_preserves_cancellation_and_reconciles_on_a_new_invocation(string stage)
    {
        using var cancellation = new CancellationTokenSource();
        _onCall = name =>
        {
            if (name == stage)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
        };
        Func<Task> run = () => RunAsync(cancellation.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
        _onCall = _ => { };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(stage == "post-before" ? 2 : 1);
    }

    [TestCase(CdcConnectOffsetState.Missing)]
    [TestCase(CdcConnectOffsetState.AwaitingStreaming)]
    public async Task It_retains_initial_awaiting_offset_state_and_resumes_without_recreation(
        CdcConnectOffsetState state
    )
    {
        ShortTiming();
        _offsetState = state;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.RegisterConnector)
            .Completions.Should()
            .ContainSingle();
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .BeEmpty();
        _offsetState = CdcConnectOffsetState.Streaming;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(1);
    }

    [TestCase(CdcConnectOffsetState.Missing)]
    [TestCase(CdcConnectOffsetState.AwaitingStreaming)]
    public async Task It_rejects_established_offset_loss_without_wait_or_repair(CdcConnectOffsetState state)
    {
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _offsetState = state;
        _offsetReads = 0;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _offsetReads.Should().Be(1);
        _posts.Should().Be(1);
    }

    [TestCase(CdcConnectOffsetState.Snapshot)]
    [TestCase(CdcConnectOffsetState.Null)]
    [TestCase(CdcConnectOffsetState.Multiple)]
    [TestCase(CdcConnectOffsetState.Malformed)]
    [TestCase(CdcConnectOffsetState.SourcePartitionMismatch)]
    public async Task It_rejects_non_streaming_offset_evidence(CdcConnectOffsetState state)
    {
        ShortTiming();
        _offsetState = state;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .BeEmpty();
    }

    [TestCase("tasks.max", "2")]
    [TestCase("table.include.list", "dms.Document")]
    [TestCase("snapshot.mode", "always")]
    [TestCase("heartbeat.interval.ms", "0")]
    [TestCase("transforms", "foreign")]
    [TestCase("producer.override.max.request.size", "1")]
    [TestCase("database.hostname", "other-source")]
    [TestCase("unrecognized.reserved.key", "secret")]
    public async Task It_rejects_live_drift_before_waiting_or_mutating(string key, string value)
    {
        await RegisterIntentAsync();
        _connectorExists = true;
        _live[key] = value;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(0);
        _offsetReads.Should().Be(0);
    }

    [Test]
    public async Task It_accepts_masked_live_credentials_using_existing_template_rules()
    {
        await RegisterIntentAsync();
        _connectorExists = true;
        _live["database.password"] = "********";
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _posts.Should().Be(0);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_refuses_changed_payload_on_retry_even_if_live_configuration_matches(
        bool connectorPresent
    )
    {
        await RegisterIntentAsync();
        _connectorExists = connectorPresent;
        _request = CdcDeploymentRequestTestData.Request(
            Provider,
            worker: _request.WorkerPolicy,
            password: "${env:OTHER_PASSWORD}"
        );
        _live["database.password"] = "${env:OTHER_PASSWORD}";
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(0);
    }

    [Test]
    public async Task It_does_not_adopt_an_unjournaled_connector()
    {
        _connectorExists = true;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal().Operations.Should().NotContain(o => o.Effect == CdcWorkflowEffect.RegisterConnector);
    }

    [TestCase("workflows")]
    [TestCase("source-history")]
    [TestCase("bindings")]
    public async Task It_rejects_missing_provenance_before_connect_calls(string folder)
    {
        Directory.Delete(Path.Combine(_root, folder), true);
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _trace.Should().NotContain("preflight");
        _posts.Should().Be(0);
    }

    [TestCase(CdcConnectorRuntimeState.Failed)]
    [TestCase(CdcConnectorRuntimeState.Stopped)]
    [TestCase(CdcConnectorRuntimeState.Paused)]
    public async Task It_does_not_read_offsets_or_resume_failed_or_stopped_tasks(
        CdcConnectorRuntimeState state
    )
    {
        _runtimeState = state;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _offsetReads.Should().Be(0);
        A.CallTo(() => _connect.ResumeAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _connect.RestartAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [TestCase("")]
    [TestCase("private-other-broker:9092")]
    public async Task It_rejects_missing_or_different_worker_broker_before_registration(string endpoint)
    {
        ChangeWorkerBootstrap(endpoint);
        var result = await RunAsync();
        result.State.Should().Be(CdcTransportEvidenceState.Unavailable);
        result
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Component.Should()
            .Be(CdcDeploymentComponent.Worker);
        _posts.Should().Be(0);
        _trace.Should().NotContain("preflight");
        JsonSerializer.Serialize(result).Should().NotContain("private-other-broker");
    }

    [TestCase("image")]
    [TestCase("heap")]
    [TestCase("bootstrap.servers")]
    [TestCase("group.id")]
    [TestCase("offset.storage.topic")]
    [TestCase("connector.client.config.override.policy")]
    public async Task It_rejects_worker_drift_before_creation(string field)
    {
        var config = new Dictionary<string, string>(_workerEvidence.EffectiveConfiguration);
        if (field is not ("image" or "heap"))
        {
            config[field] = "wrong";
        }
        _workerEvidence = new(
            _workerEvidence.ProcessIdentity,
            _workerEvidence.MetricsEndpoint,
            config,
            field == "image" ? "sha256:" + new string('b', 64) : _workerEvidence.ImageDigest,
            field == "heap" ? 1 : _workerEvidence.HeapBytes,
            _workerEvidence.ConnectWorkerId
        );
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(0);
    }

    [TestCase("offset")]
    [TestCase("post-before")]
    public async Task It_rejects_worker_replacement_during_registration(string stage)
    {
        _onCall = name =>
        {
            if (name == stage)
            {
                _workerEvidence = new(
                    "jvm-replaced",
                    _workerEvidence.MetricsEndpoint,
                    _workerEvidence.EffectiveConfiguration,
                    _workerEvidence.ImageDigest,
                    _workerEvidence.HeapBytes,
                    _workerEvidence.ConnectWorkerId
                );
            }
        };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .BeEmpty();
    }

    [TestCase("topic")]
    [TestCase("brokers")]
    [TestCase("acls")]
    [TestCase("preflight")]
    [TestCase("worker")]
    public async Task It_sanitizes_unavailable_prerequisites_and_prevents_creation(string stage)
    {
        _onCall = name =>
        {
            if (name == stage)
            {
                throw new IOException("private-secret-source");
            }
        };
        var result = await RunAsync();
        result.State.Should().Be(CdcTransportEvidenceState.Unavailable);
        JsonSerializer.Serialize(result).Should().NotContain("private-secret-source");
        _posts.Should().Be(0);
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    public async Task It_reconciles_each_atomic_journal_boundary_after_a_crash(int write)
    {
        foreach (var boundary in Enum.GetValues<CdcWorkflowWriteBoundary>())
        {
            // Each iteration needs its own original managed workflow.
            if (boundary != Enum.GetValues<CdcWorkflowWriteBoundary>()[0])
            {
                await Teardown();
                await Setup();
            }
            int count = 0;
            _onWrite = current =>
            {
                if (current == boundary && ++count == write)
                {
                    throw new IOException("crash-secret");
                }
            };
            (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
            _onWrite = _ => { };
            ResetController();
            (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
            _posts.Should().Be(1);
            ReadJournal()
                .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
                .Completions.Should()
                .ContainSingle();
        }
    }

    [Test]
    public async Task It_does_not_treat_active_history_before_establishment_replacement_as_awaiting_first_offset()
    {
        int writes = 0;
        _onWrite = b =>
        {
            if (b == CdcWorkflowWriteBoundary.AfterAtomicReplacement && ++writes == 4)
            {
                throw new IOException();
            }
        };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _onWrite = _ => { };
        _offsetState = CdcConnectOffsetState.Missing;
        _offsetReads = 0;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _offsetReads.Should().Be(1);
    }

    [Test]
    public async Task It_bounds_unresponsive_calls_and_releases_the_controller_lock()
    {
        ShortTiming();
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() => new TaskCompletionSource<CdcTransportResult<CdcConnectStatus>>().Task);
        var result = await RunAsync();
        result.Diagnostics.Should().ContainSingle().Which.Failure.Should().Be(CdcDeploymentFailure.Timeout);
        await using var session = await _store.AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(5),
            CancellationToken.None
        );
    }

    [Test]
    public async Task It_holds_the_controller_lock_across_external_effects()
    {
        A.CallTo(() =>
                _connect.ValidateConfigurationAsync(
                    A<CdcDeploymentRequest>._,
                    A<CdcKafkaConnectRegistrationPayload>._,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(
                async (
                    CdcDeploymentRequest _,
                    CdcKafkaConnectRegistrationPayload payload,
                    CancellationToken _
                ) =>
                {
                    Func<Task> compete = async () =>
                    {
                        await using var session = await new LocalCdcWorkflowJournalStore(_root).AcquireAsync(
                            TimeSpan.FromMilliseconds(25),
                            TimeSpan.FromMilliseconds(5),
                            CancellationToken.None
                        );
                    };
                    await compete
                        .Should()
                        .ThrowAsync<CdcWorkflowStateException>()
                        .Where(e => e.Failure == CdcWorkflowStateFailure.LockTimeout);
                    return Observed<IReadOnlyDictionary<string, string>>(payload.Config);
                }
            );
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
    }

    [TestCase(CdcConnectOffsetState.Missing)]
    [TestCase(CdcConnectOffsetState.Snapshot)]
    [TestCase(CdcConnectOffsetState.AwaitingStreaming)]
    public async Task It_waits_for_initial_streaming_offsets_without_resetting(CdcConnectOffsetState initial)
    {
        ShortTiming(500);
        _offsetState = initial;
        _onCall = stage =>
        {
            if (stage == "offset" && _offsetReads == 2)
            {
                _offsetState = CdcConnectOffsetState.Streaming;
            }
        };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _offsetReads.Should().Be(2);
        A.CallTo(() => _connect.DeleteOffsetsAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [TestCase(CdcWorkflowEffect.StopConnector)]
    [TestCase(CdcWorkflowEffect.ResumeConnector)]
    [TestCase(CdcWorkflowEffect.Retire)]
    [TestCase(CdcWorkflowEffect.AuthorizeWriterPublication)]
    public async Task It_does_not_reenter_initial_registration_after_lifecycle_or_publication(
        CdcWorkflowEffect effect
    )
    {
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        await CompleteAsync(effect);
        _trace.Clear();
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _trace.Should().BeEmpty();
    }

    [Test]
    public async Task It_rejects_a_missing_previously_registered_connector_without_recreating()
    {
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Observed);
        _connectorExists = false;
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(1);
    }

    [Test]
    public void It_keeps_full_live_template_validation_requiring_actual_partition_evidence()
    {
        var config = new CdcConnectorTemplateEffectiveConfigValidationRequest(
            _handoff.TemplateRequest,
            _live,
            _handoff.TemplateRequest.ProviderSetupEvidence
        );
        _templates
            .ValidateLiveConfigurationReadBack(config)
            .Outcome.Should()
            .Be(CdcConnectorTemplateOutcome.Rendered);
        _templates
            .ValidateLiveReadBack(config)
            .Outcome.Should()
            .Be(CdcConnectorTemplateOutcome.ValidationFailed);
    }

    [Test]
    public async Task It_rejects_legacy_registration_intent_without_payload_identity()
    {
        await using (
            var session = await _store.AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(5),
                CancellationToken.None
            )
        )
        {
            var journal = await session.ReadAsync(Target, CancellationToken.None);
            await session.RecordIntentAsync(
                Target,
                journal.WorkflowId,
                Guid.NewGuid(),
                CdcWorkflowEffect.RegisterConnector,
                [],
                CancellationToken.None
            );
        }
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(0);
    }

    [TestCase("topic")]
    [TestCase("brokers")]
    [TestCase("acls")]
    [TestCase("preflight")]
    public async Task It_requires_affirmative_live_policy_before_post(string component)
    {
        if (component == "topic")
        {
            A.CallTo(() =>
                    _kafka.InspectTopicAsync(A<CdcDeploymentRequest>._, A<string>._, A<CancellationToken>._)
                )
                .Returns(
                    Observed(
                        new CdcKafkaTopicEvidence(
                            "wrong",
                            new Dictionary<int, IReadOnlyList<int>>(),
                            new Dictionary<string, CdcKafkaConfigurationValue>()
                        )
                    )
                );
        }
        if (component == "brokers")
        {
            A.CallTo(() => _kafka.InspectBrokersAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
                .Returns(Observed(new CdcKafkaBrokerEvidence(true, [new(0, 1, 1, 1)])));
        }
        if (component == "acls")
        {
            A.CallTo(() => _kafka.InspectAclsAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
                .Returns(Observed(new CdcKafkaAclEvidence(true, true, false, [], [])));
        }
        if (component == "preflight")
        {
            A.CallTo(() =>
                    _connect.ValidateConfigurationAsync(
                        A<CdcDeploymentRequest>._,
                        A<CdcKafkaConnectRegistrationPayload>._,
                        A<CancellationToken>._
                    )
                )
                .Returns(
                    Observed<IReadOnlyDictionary<string, string>>(
                        new Dictionary<string, string>(_live) { ["producer.override.max.request.size"] = "1" }
                    )
                );
        }
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _posts.Should().Be(0);
        ReadJournal().Operations.Should().NotContain(o => o.Effect == CdcWorkflowEffect.RegisterConnector);
    }

    [Test]
    public async Task It_reconciles_create_conflicts_but_rejects_changed_readback()
    {
        A.CallTo(() =>
                _connect.CreateAsync(
                    A<CdcDeploymentRequest>._,
                    A<CdcKafkaConnectRegistrationPayload>._,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(() =>
            {
                _connectorExists = true;
                _live["tasks.max"] = "2";
                return new CdcTransportResult<CdcTransportAcknowledgement>.Unavailable(
                    new(CdcDeploymentComponent.Connect, CdcDeploymentFailure.Conflict)
                );
            });
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.RegisterConnector)
            .Completions.Should()
            .BeEmpty();
        _offsetReads.Should().Be(0);
    }

    [Test]
    public async Task It_requires_actual_readback_after_a_create_acknowledgement()
    {
        A.CallTo(() =>
                _connect.CreateAsync(
                    A<CdcDeploymentRequest>._,
                    A<CdcKafkaConnectRegistrationPayload>._,
                    A<CancellationToken>._
                )
            )
            .Returns(Observed(new CdcTransportAcknowledgement()));
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.RegisterConnector)
            .Completions.Should()
            .BeEmpty();
        _offsetReads.Should().Be(0);
    }

    [Test]
    public async Task It_rejects_changed_provider_identity_after_the_running_wait()
    {
        _onCall = name =>
        {
            if (name == "offset")
            {
                _identity = new('b', 64);
            }
        };
        (await RunAsync()).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        ReadJournal()
            .Operations.Single(o => o.Effect == CdcWorkflowEffect.EstablishConnector)
            .Completions.Should()
            .BeEmpty();
    }

    [Test]
    public async Task It_does_not_persist_payload_source_identifiers_offsets_or_readiness()
    {
        var result = await RunAsync();
        result.State.Should().Be(CdcTransportEvidenceState.Observed);
        string journal = JsonSerializer.Serialize(ReadJournal());
        journal
            .Should()
            .NotContain("private-source-host")
            .And.NotContain("DATABASE_PASSWORD")
            .And.NotContain("database.password")
            .And.NotContain("lsn_proc")
            .And.NotContain("commit_lsn")
            .And.NotContain("Ready");
        JsonSerializer
            .Serialize(result)
            .Should()
            .NotContain("private-source-host")
            .And.NotContain("database.password");
    }
}
