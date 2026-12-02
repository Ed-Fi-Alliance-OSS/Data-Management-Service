// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using EdFi.DataManagementService.Backend.Ddl;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using CoreCdc = EdFi.DataManagementService.Core.DocumentCache.Cdc;
using Kind = EdFi.DataManagementService.Core.DocumentCache.Cdc.CdcGovernedArtifactKind;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Unit;

[TestFixture(CdcProvider.Postgresql)]
[TestFixture(CdcProvider.SqlServer)]
public class Given_CdcArtifactCleanupKafka(CdcProvider provider)
{
    private FakeTimeProvider _clock = null!;
    private CdcArtifactCleanupScope _scope = null!;
    private IAdminClient _client = null!;
    private ICdcKafkaAuthorizationInspection _authorization = null!;
    private CdcKafkaAdminAdapter _adapter = null!;
    private CdcDeploymentKafkaPolicyPlan _plan = null!;
    private HashSet<string> _topics = null!;
    private List<AclBinding> _grants = null!;
    private List<string> _deleted = null!;
    private List<AclBindingFilter> _filters = null!;
    private bool _lostResponse;
    private bool _readbackFails;

    [SetUp]
    public void Setup()
    {
        _clock = new FakeTimeProvider();
        _scope = CdcArtifactCleanupTestData.Scope(
            CdcDeploymentRequestTestData.Request(
                provider,
                worker: CdcDeploymentRequestTestData.Worker(
                    authorization: CdcKafkaAuthorizationProfile.AuthorizationEnabled
                )
            ),
            _clock
        );
        _plan = CdcDeploymentKafkaPolicy.Build(_scope.Request);
        _client = A.Fake<IAdminClient>(options => options.Strict());
        _authorization = A.Fake<ICdcKafkaAuthorizationInspection>();
        _adapter = new(_client, _authorization)
        {
            DescribeCluster = _ =>
                Task.FromResult(new DescribeClusterResult { AuthorizedOperations = [AclOperation.Describe] }),
        };
        _topics = _plan
            .BindingTopics.Append(_plan.OffsetStore)
            .Select(topic => topic.Name)
            .Append("peer-topic")
            .ToHashSet();
        _grants = _plan.BindingGrants.Concat(_plan.OffsetStoreGrants).Select(Binding).ToList();
        _grants.Add(
            Binding(new("peer", CdcKafkaAclResourceType.Topic, "peer-topic", CdcKafkaAclOperation.Read))
        );
        _deleted = [];
        _filters = [];
        _lostResponse = false;
        _readbackFails = false;
        A.CallTo(() => _client.Dispose()).DoesNothing();
        A.CallTo(() => _client.GetMetadata(A<TimeSpan>._)).ReturnsLazily(() => Metadata("peer-topic"));
        A.CallTo(() => _client.GetMetadata(A<string>._, A<TimeSpan>._))
            .ReturnsLazily(
                (string topic, TimeSpan _) =>
                {
                    if (_readbackFails && _deleted.Count > 0)
                    {
                        return Metadata(topic, ErrorCode.TopicAuthorizationFailed);
                    }
                    return Metadata(topic);
                }
            );
        A.CallTo(() =>
                _client.DescribeConfigsAsync(A<IEnumerable<ConfigResource>>._, A<DescribeConfigsOptions>._)
            )
            .ReturnsLazily(
                (IEnumerable<ConfigResource> resources, DescribeConfigsOptions _) =>
                    resources
                        .Select(resource => new DescribeConfigsResult
                        {
                            ConfigResource = resource,
                            Entries = _plan
                                .BindingTopics.Append(_plan.OffsetStore)
                                .Single(topic => topic.Name == resource.Name)
                                .Configuration.ToDictionary(
                                    pair => pair.Key,
                                    pair => new ConfigEntryResult
                                    {
                                        Name = pair.Key,
                                        Value = pair.Value,
                                        Source = ConfigSource.DynamicTopicConfig,
                                    }
                                ),
                        })
                        .ToList()
            );
        A.CallTo(() => _authorization.InspectAsync(A<IReadOnlyList<int>>._, A<CancellationToken>._))
            .Returns(
                new CdcTransportResult<CdcKafkaAuthorizationDeploymentEvidence>.Observed(
                    new(true, [new(0, true, false, [])], [])
                )
            );
        A.CallTo(() => _client.DescribeAclsAsync(A<AclBindingFilter>._, A<DescribeAclsOptions>._))
            .ReturnsLazily(() =>
            {
                if (_readbackFails && _filters.Count > 0)
                {
                    throw new KafkaException(new Error(ErrorCode.ClusterAuthorizationFailed, "secret"));
                }
                return new DescribeAclsResult { AclBindings = _grants.ToList() };
            });
        A.CallTo(() => _client.DeleteTopicsAsync(A<IEnumerable<string>>._, A<DeleteTopicsOptions>._))
            .ReturnsLazily(
                (IEnumerable<string> topics, DeleteTopicsOptions _) =>
                {
                    foreach (string topic in topics)
                    {
                        _deleted.Add(topic);
                        _topics.Remove(topic);
                    }
                    return _lostResponse
                        ? Task.FromException(new TimeoutException("secret"))
                        : Task.CompletedTask;
                }
            );
        A.CallTo(() => _client.DeleteAclsAsync(A<IEnumerable<AclBindingFilter>>._, A<DeleteAclsOptions>._))
            .ReturnsLazily(
                (IEnumerable<AclBindingFilter> filters, DeleteAclsOptions _) =>
                {
                    foreach (var filter in filters)
                    {
                        _filters.Add(filter);
                        _grants.RemoveAll(grant =>
                            grant.Pattern.Type == filter.PatternFilter.Type
                            && grant.Pattern.Name == filter.PatternFilter.Name
                            && grant.Pattern.ResourcePatternType == filter.PatternFilter.ResourcePatternType
                            && grant.Entry.Principal == filter.EntryFilter.Principal
                            && grant.Entry.Host == filter.EntryFilter.Host
                            && grant.Entry.Operation == filter.EntryFilter.Operation
                            && grant.Entry.PermissionType == filter.EntryFilter.PermissionType
                        );
                    }
                    return _lostResponse
                        ? Task.FromException<List<DeleteAclsResult>>(new TimeoutException("secret"))
                        : Task.FromResult(new List<DeleteAclsResult>());
                }
            );
    }

    [TearDown]
    public void Teardown()
    {
        _adapter.Dispose();
        _client.Dispose();
    }

    private Metadata Metadata(
        string topic,
        ErrorCode? error = null,
        ErrorCode partitionError = ErrorCode.NoError
    ) =>
        new(
            [new(0, "private-broker", 9092)],
            [
                new(
                    topic,
                    [new(0, 0, [0], [0], new(partitionError))],
                    new(error ?? (_topics.Contains(topic) ? ErrorCode.NoError : ErrorCode.UnknownTopicOrPart))
                ),
            ],
            0,
            "private-broker"
        );

    private static AclBinding Binding(CdcKafkaAclGrant grant) =>
        new()
        {
            Pattern = new()
            {
                Type = Enum.Parse<ResourceType>(grant.ResourceType.ToString()),
                Name = grant.ResourceName,
                ResourcePatternType = Enum.Parse<ResourcePatternType>(grant.Pattern.ToString()),
            },
            Entry = new()
            {
                Principal = grant.Principal,
                Host = grant.Host,
                Operation = Enum.Parse<AclOperation>(grant.Operation.ToString()),
                PermissionType = Enum.Parse<AclPermissionType>(grant.Permission.ToString()),
            },
        };

    private Task<CdcTransportResult<CoreCdc.CdcGovernedArtifact>> Delete(Kind kind) =>
        _adapter.DeleteAsync(_scope, kind, CancellationToken.None);

    [TestCase(Kind.PublicTopic, false)]
    [TestCase(Kind.PublicTopic, true)]
    [TestCase(Kind.PublicTopicAcls, false)]
    [TestCase(Kind.PublicTopicAcls, true)]
    public async Task It_CdcBindingRetirement_inspects_never_reserved_Kafka_artifacts_without_deletion(
        Kind kind,
        bool exists
    )
    {
        _scope = new(
            _scope.Request,
            _scope.Request.Binding.ToCompleteBindingIdentity(),
            _scope.Inventory,
            requireAbsence: true
        );
        if (!exists)
        {
            _topics.Clear();
            _grants.Clear();
        }
        (await _adapter.DeleteAsync(_scope, kind, default))
            .State.Should()
            .Be(exists ? CdcTransportEvidenceState.Unavailable : CdcTransportEvidenceState.Observed);
        _deleted.Should().BeEmpty();
        _filters.Should().BeEmpty();
    }

    [Test]
    public async Task It_rechecks_progress_topic_metadata_when_configuration_disappears_after_deletion()
    {
        _scope = CdcArtifactCleanupTestData.Scope(_scope.Request);
        string topic = _scope.Artifact(Kind.ProgressTopic).Name;
        // Both the initial lookup and the first readback still see the topic.
        A.CallTo(() => _client.GetMetadata(topic, A<TimeSpan>._)).Returns(Metadata(topic)).NumberOfTimes(2);
        A.CallTo(() =>
                _client.DescribeConfigsAsync(A<IEnumerable<ConfigResource>>._, A<DescribeConfigsOptions>._)
            )
            .WhenArgumentsMatch(_ => _deleted.Contains(topic))
            .Throws(
                new DescribeConfigsException([
                    new()
                    {
                        ConfigResource = new() { Type = ResourceType.Topic, Name = topic },
                        Error = new(ErrorCode.UnknownTopicOrPart),
                    },
                ])
            );

        var result = await Delete(Kind.ProgressTopic);

        result
            .Should()
            .BeOfType<CdcTransportResult<CoreCdc.CdcGovernedArtifact>.Observed>()
            .Which.Value.CleanupState.Should()
            .Be(CoreCdc.CdcCleanupState.Deleted);
        _deleted.Should().Equal(topic);
        A.CallTo(() => _client.GetMetadata(topic, A<TimeSpan>._)).MustHaveHappened(3, Times.Exactly);
    }

    [Test]
    public async Task It_reports_only_a_timeout_when_the_deadline_expires_between_readbacks()
    {
        var timing = _scope.Request.Timing;
        var remaining = timing.PollInterval / 2;
        var clock = new PollDelayClock(timing.PollInterval);
        _scope = CdcArtifactCleanupTestData.Scope(_scope.Request, clock);
        string topic = _scope.Artifact(Kind.ProgressTopic).Name;
        A.CallTo(() => _client.GetMetadata(topic, A<TimeSpan>._)).Returns(Metadata(topic)).NumberOfTimes(2);
        A.CallTo(() =>
                _client.DescribeConfigsAsync(A<IEnumerable<ConfigResource>>._, A<DescribeConfigsOptions>._)
            )
            .WhenArgumentsMatch(_ => _deleted.Contains(topic))
            .Invokes(() => clock.Advance(timing.WaitTimeout - remaining))
            .ThrowsAsync(new KafkaException(new Error(ErrorCode.UnknownTopicOrPart)));

        var cleanup = Delete(Kind.ProgressTopic);
        (await Task.WhenAny(clock.PollStarted.Task, cleanup)).Should().BeSameAs(clock.PollStarted.Task);
        clock.Advance(remaining);

        var diagnostic = (await cleanup).Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Operation.Should().Be(CdcKafkaOperation.TopicAbsenceReadback);
        diagnostic.Failure.Should().Be(CdcDeploymentFailure.Timeout);
        diagnostic.KafkaErrorCode.Should().BeNull();
        A.CallTo(() => _client.GetMetadata(topic, A<TimeSpan>._)).MustHaveHappened(2, Times.Exactly);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task It_preserves_the_delete_and_readback_errors_only_when_absence_is_unverified(
        bool removed,
        bool faultDuringReadback
    )
    {
        string name = _scope.Request.Binding.TopicName;
        var error = new DeleteTopicsException([
            new() { Topic = name, Error = new(ErrorCode.PolicyViolation, "private-delete") },
        ]);
        A.CallTo(() => _client.DeleteTopicsAsync(A<IEnumerable<string>>._, A<DeleteTopicsOptions>._))
            .ReturnsLazily(() =>
            {
                _deleted.Add(name);
                if (removed)
                {
                    _topics.Remove(name);
                }
                if (!faultDuringReadback)
                {
                    throw error;
                }
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                A.CallTo(() => _client.GetMetadata(name, A<TimeSpan>._))
                    .ReturnsLazily(() =>
                    {
                        pending.SetException(error);
                        return removed
                            ? Metadata(name)
                            : throw new KafkaException(new Error(ErrorCode.TopicAuthorizationFailed));
                    });
                _clock.Advance(_scope.Request.Timing.CallTimeout);
                return pending.Task;
            });
        _scope.KafkaCall = new(CdcRetirementStepKind.PublicTopic, CdcKafkaOperation.TopicLookup);
        _readbackFails = !removed;
        var result = await Delete(Kind.PublicTopic);
        if (removed)
        {
            result.State.Should().Be(CdcTransportEvidenceState.Observed);
            result.Diagnostics.Should().BeEmpty();
        }
        else
        {
            result
                .Diagnostics.Select(d => d.KafkaErrorCode)
                .Should()
                .Equal(ErrorCode.TopicAuthorizationFailed, ErrorCode.PolicyViolation);
            result
                .Diagnostics.Select(d => d.Operation)
                .Should()
                .Equal(CdcKafkaOperation.TopicAbsenceReadback, CdcKafkaOperation.TopicDeleteRequest);
            result
                .Diagnostics.Should()
                .OnlyContain(d => d.RetirementStep == CdcRetirementStepKind.PublicTopic);
            // The controller can time out after the adapter has already classified the metadata error.
            _scope
                .KafkaCall.Diagnostics(new(CdcDeploymentComponent.Kafka, CdcDeploymentFailure.Timeout))
                .Select(d => d.KafkaErrorCode)
                .Should()
                .Equal(ErrorCode.TopicAuthorizationFailed, ErrorCode.PolicyViolation);
        }
    }

    [TestCase(CdcKafkaOperation.TopicLookup, ErrorCode.TopicAuthorizationFailed)]
    [TestCase(CdcKafkaOperation.TopicDeleteRequest, ErrorCode.PolicyViolation)]
    [TestCase(CdcKafkaOperation.TopicAbsenceReadback, ErrorCode.TopicAuthorizationFailed)]
    public void It_reports_the_faulted_native_operation_when_the_deadline_wins(
        CdcKafkaOperation operation,
        ErrorCode code
    )
    {
        var call = new CdcKafkaRetirementCall(CdcRetirementStepKind.PublicTopic, operation);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (operation == CdcKafkaOperation.TopicDeleteRequest)
        {
            call.TrackDelete(pending.Task);
        }
        else
        {
            call.TrackLookup(pending.Task);
        }
        pending.SetException(new KafkaException(new Error(code)));

        var diagnostics = call.Diagnostics(new(CdcDeploymentComponent.Kafka, CdcDeploymentFailure.Timeout));
        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Operation.Should().Be(operation);
        diagnostic.RetirementStep.Should().Be(CdcRetirementStepKind.PublicTopic);
        diagnostic.Failure.Should().Be(CdcDeploymentFailure.Timeout);
        diagnostic.KafkaErrorCode.Should().Be(code);
    }

    [Test]
    public void It_reports_a_pending_retry_without_the_previous_lookup_error()
    {
        var call = new CdcKafkaRetirementCall(
            CdcRetirementStepKind.ProgressTopic,
            CdcKafkaOperation.TopicAbsenceReadback
        );
        call.RecordLookupFailure(
            CdcKafkaAdminAdapter.ClassifyException(
                new KafkaException(new Error(ErrorCode.UnknownTopicOrPart))
            )
        );
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        call.TrackLookup(pending.Task);

        var diagnostic = call.Diagnostics(new(CdcDeploymentComponent.Kafka, CdcDeploymentFailure.Timeout))
            .Single();
        diagnostic.KafkaErrorCode.Should().BeNull();
    }

    [TestCase(ErrorCode.TopicAuthorizationFailed, ErrorCode.NoError)]
    [TestCase(ErrorCode.NoError, ErrorCode.TopicAuthorizationFailed)]
    public async Task It_retains_a_returned_metadata_error_after_the_lookup_wait_expires(
        ErrorCode topicError,
        ErrorCode partitionError
    )
    {
        string topic = _scope.Request.Binding.TopicName;
        var reply = new TaskCompletionSource<Metadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _client.GetMetadata(topic, A<TimeSpan>._))
            .ReturnsLazily(() => reply.Task.GetAwaiter().GetResult());
        var call = _scope.KafkaCall = new(CdcRetirementStepKind.PublicTopic, CdcKafkaOperation.TopicLookup);
        using var nativeCalls = new CdcOperationDrain();
        try
        {
            var lookup = Delete(Kind.PublicTopic);
            _clock.Advance(_scope.Request.Timing.CallTimeout);
            var timeout = (await lookup).Diagnostics.Single();
            timeout.Failure.Should().Be(CdcDeploymentFailure.Timeout);
            timeout.KafkaErrorCode.Should().BeNull();
        }
        finally
        {
            reply.SetResult(Metadata(topic, topicError, partitionError));
            await nativeCalls.DrainAsync();
        }
        var diagnostic = call.Diagnostics(new(CdcDeploymentComponent.Kafka, CdcDeploymentFailure.Timeout))
            .Single();
        diagnostic.KafkaErrorCode.Should().Be(ErrorCode.TopicAuthorizationFailed);
    }

    [Test]
    public async Task It_reports_a_pending_readback_without_a_broker_code_at_the_deadline()
    {
        var pending = new TaskCompletionSource<List<DescribeConfigsResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        A.CallTo(() => _client.DeleteTopicsAsync(A<IEnumerable<string>>._, A<DeleteTopicsOptions>._))
            .ReturnsLazily(() =>
            {
                A.CallTo(() =>
                        _client.DescribeConfigsAsync(
                            A<IEnumerable<ConfigResource>>._,
                            A<DescribeConfigsOptions>._
                        )
                    )
                    .ReturnsLazily(() =>
                    {
                        _clock.Advance(_scope.Request.Timing.WaitTimeout);
                        return pending.Task;
                    });
                throw new KafkaException(new Error(ErrorCode.PolicyViolation));
            });
        try
        {
            var result = await Delete(Kind.PublicTopic);
            result
                .Diagnostics.Select(d => d.Operation)
                .Should()
                .Equal(CdcKafkaOperation.TopicAbsenceReadback, CdcKafkaOperation.TopicDeleteRequest);
            result
                .Diagnostics.Select(d => d.Failure)
                .Should()
                .Equal(CdcDeploymentFailure.Timeout, CdcDeploymentFailure.Unavailable);
            result.Diagnostics.Select(d => d.KafkaErrorCode).Should().Equal(null, ErrorCode.PolicyViolation);
        }
        finally
        {
            pending.SetResult([]);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_retains_the_first_failing_acl_result_code_in_broker_order(bool faultDuringReadback)
    {
        var error = new DeleteAclsException([
            new() { Error = new(ErrorCode.NoError), AclBindings = [] },
            new() { Error = new(ErrorCode.PolicyViolation), AclBindings = [] },
            new() { Error = new(ErrorCode.TopicAuthorizationFailed), AclBindings = [] },
        ]);
        A.CallTo(() => _client.DeleteAclsAsync(A<IEnumerable<AclBindingFilter>>._, A<DeleteAclsOptions>._))
            .ReturnsLazily(() =>
            {
                if (!faultDuringReadback)
                {
                    return Task.FromException<List<DeleteAclsResult>>(error);
                }
                var pending = new TaskCompletionSource<List<DeleteAclsResult>>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                A.CallTo(() => _client.DescribeAclsAsync(A<AclBindingFilter>._, A<DescribeAclsOptions>._))
                    .ReturnsLazily(() =>
                    {
                        pending.SetException(error);
                        return new DescribeAclsResult { AclBindings = _grants.ToList() };
                    });
                _clock.Advance(_scope.Request.Timing.CallTimeout);
                return pending.Task;
            });
        var result = await Delete(Kind.PublicTopicAcls);
        result.Diagnostics.Select(d => d.KafkaErrorCode).Should().Equal(null, ErrorCode.PolicyViolation);
        result
            .Diagnostics.Select(d => d.Failure)
            .Should()
            .Equal(CdcDeploymentFailure.Unavailable, CdcDeploymentFailure.AuthenticationFailed);
        result
            .Diagnostics.Should()
            .OnlyContain(d =>
                d.Operation == CdcKafkaOperation.AclCleanup
                && d.RetirementStep == CdcRetirementStepKind.PublicTopicAcls
            );
    }

    [Test]
    public async Task It_omits_a_broker_code_for_locally_inferred_missing_acl_permission()
    {
        using var adapter = new CdcKafkaAdminAdapter(_client, _authorization)
        {
            DescribeCluster = _ => Task.FromResult(new DescribeClusterResult { AuthorizedOperations = [] }),
        };
        var result = await adapter.DeleteAsync(_scope, Kind.PublicTopicAcls, default);
        var diagnostic = result.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Failure.Should().Be(CdcDeploymentFailure.AuthenticationFailed);
        diagnostic.KafkaErrorCode.Should().BeNull();
        diagnostic.Operation.Should().Be(CdcKafkaOperation.AclCleanup);
    }

    [Test]
    public async Task It_deletes_only_the_binding_topic_inventory()
    {
        foreach (
            var artifact in _scope.Inventory.Where(item =>
                item.Kind is Kind.PublicTopic or Kind.ProgressTopic or Kind.SchemaHistoryTopic
            )
        )
        {
            (await Delete(artifact.Kind)).State.Should().Be(CdcTransportEvidenceState.Observed);
        }
        _topics.Should().BeEquivalentTo(_scope.Request.WorkerPolicy.OffsetStorageTopic.Value, "peer-topic");
    }

    [TestCase(Kind.PublicTopic)]
    [TestCase(Kind.ProgressTopic)]
    [TestCase(Kind.PublicTopicAcls)]
    [TestCase(Kind.ProgressTopicAcls)]
    public async Task It_reconciles_a_lost_delete_response(Kind kind)
    {
        _lostResponse = true;
        (await Delete(kind)).State.Should().Be(CdcTransportEvidenceState.Observed);
    }

    [TestCase(Kind.PublicTopic)]
    [TestCase(Kind.PublicTopicAcls)]
    public async Task It_does_not_accept_acknowledgement_without_live_absence(Kind kind)
    {
        _readbackFails = true;
        var result = await Delete(kind);
        result.State.Should().Be(CdcTransportEvidenceState.Unavailable);
        result.Diagnostics[0].Failure.Should().Be(CdcDeploymentFailure.AuthenticationFailed);
    }

    [Test]
    public async Task It_leaves_shared_peer_and_group_grants_untouched()
    {
        var retained = _grants
            .Where(grant =>
                grant.Pattern.Type == ResourceType.Group
                || grant.Pattern.Name == "peer-topic"
                || grant.Pattern.Name == _scope.Request.WorkerPolicy.OffsetStorageTopic.Value
            )
            .ToArray();
        foreach (
            var artifact in _scope.Inventory.Where(item =>
                item.Kind is Kind.PublicTopicAcls or Kind.ProgressTopicAcls or Kind.SchemaHistoryTopicAcls
            )
        )
        {
            (await Delete(artifact.Kind)).State.Should().Be(CdcTransportEvidenceState.Observed);
        }
        _grants.Should().BeEquivalentTo(retained);
        _filters
            .Should()
            .OnlyContain(filter =>
                filter.PatternFilter.Type == ResourceType.Topic
                && filter.PatternFilter.ResourcePatternType == ResourcePatternType.Literal
                && !string.IsNullOrEmpty(filter.EntryFilter.Principal)
                && !string.IsNullOrEmpty(filter.EntryFilter.Host)
                && filter.EntryFilter.Operation != AclOperation.Any
                && filter.EntryFilter.PermissionType == AclPermissionType.Allow
            );
    }

    [TestCase("wildcard")]
    [TestCase("prefix")]
    [TestCase("peer")]
    [TestCase("deny")]
    [TestCase("host")]
    public async Task It_rejects_ungoverned_grants_without_broad_deletion(string change)
    {
        var grant = Binding(
            _plan.BindingGrants.First(item => item.ResourceName == _scope.Request.Binding.TopicName)
        );
        switch (change)
        {
            case "wildcard":
                grant.Pattern.Name = "*";
                break;
            case "prefix":
                grant.Pattern.Name = _scope.Request.Binding.TopicName[..4];
                grant.Pattern.ResourcePatternType = ResourcePatternType.Prefixed;
                break;
            case "peer":
                grant.Entry.Principal = "peer-principal";
                break;
            case "deny":
                grant.Entry.PermissionType = AclPermissionType.Deny;
                break;
            case "host":
                grant.Entry.Host = "private-other-host";
                break;
        }
        _grants.Add(grant);
        (await Delete(Kind.PublicTopicAcls)).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _filters.Should().BeEmpty();
    }

    [Test]
    public async Task It_keeps_inherited_grants_unverified_when_native_deletion_cannot_remove_them()
    {
        var inherited = _plan.BindingGrants.First(item =>
            item.ResourceName == _scope.Request.Binding.TopicName
        );
        A.CallTo(() => _authorization.InspectAsync(A<IReadOnlyList<int>>._, A<CancellationToken>._))
            .Returns(
                new CdcTransportResult<CdcKafkaAuthorizationDeploymentEvidence>.Observed(
                    new(true, [new(0, true, false, [])], [inherited])
                )
            );
        (await Delete(Kind.PublicTopicAcls)).State.Should().Be(CdcTransportEvidenceState.Unavailable);
    }

    [Test]
    public async Task It_accepts_authoritative_absence_without_deleting()
    {
        _topics.Remove(_scope.Request.Binding.TopicName);
        (await Delete(Kind.PublicTopic)).State.Should().Be(CdcTransportEvidenceState.Observed);
        _deleted.Should().BeEmpty();
    }

    [Test]
    public async Task It_rejects_unknown_authorization_without_effects()
    {
        A.CallTo(() => _authorization.InspectAsync(A<IReadOnlyList<int>>._, A<CancellationToken>._))
            .Returns(
                new CdcTransportResult<CdcKafkaAuthorizationDeploymentEvidence>.Unavailable(
                    new(CdcDeploymentComponent.Kafka, CdcDeploymentFailure.Unavailable)
                )
            );
        (await Delete(Kind.PublicTopicAcls)).State.Should().Be(CdcTransportEvidenceState.Unavailable);
        _filters.Should().BeEmpty();
    }

    [Test]
    public async Task It_bounds_unconfirmed_topic_deletion_and_retains_the_topic()
    {
        _scope = CdcArtifactCleanupTestData.Scope(CdcArtifactCleanupTestData.WithTiming(_scope.Request));
        A.CallTo(() => _client.DeleteTopicsAsync(A<IEnumerable<string>>._, A<DeleteTopicsOptions>._))
            .Returns(Task.CompletedTask);
        (await Delete(Kind.PublicTopic))
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .Be(CdcDeploymentFailure.Timeout);
        _topics.Should().Contain(_scope.Request.Binding.TopicName);
    }

    [Test]
    public async Task It_accepts_explicit_authorization_disabled_absence_without_deleting_grants()
    {
        _scope = CdcArtifactCleanupTestData.Scope(CdcDeploymentRequestTestData.Request(provider));
        A.CallTo(() => _authorization.InspectAsync(A<IReadOnlyList<int>>._, A<CancellationToken>._))
            .Returns(
                new CdcTransportResult<CdcKafkaAuthorizationDeploymentEvidence>.Observed(
                    new(true, [new(0, false, false, [])], [])
                )
            );
        (await Delete(Kind.PublicTopicAcls)).State.Should().Be(CdcTransportEvidenceState.Observed);
        _filters.Should().BeEmpty();
        A.CallTo(() => _client.DescribeAclsAsync(A<AclBindingFilter>._, A<DescribeAclsOptions>._))
            .MustNotHaveHappened();
    }

    [Test]
    public async Task It_preserves_cancellation_before_effects()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Func<Task> act = () => _adapter.DeleteAsync(_scope, Kind.PublicTopic, cancellation.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        _deleted.Should().BeEmpty();
    }

    private sealed class PollDelayClock(TimeSpan pollInterval) : FakeTimeProvider
    {
        public TaskCompletionSource PollStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == pollInterval)
            {
                PollStarted.TrySetResult();
            }
            return timer;
        }
    }
}
