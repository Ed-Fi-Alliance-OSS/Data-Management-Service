// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.DocumentCache;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
[Parallelizable]
[Category("DocumentCacheReadAccelerationCoordinator")]
public class Given_DocumentCacheReadAccelerationCoordinator
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DocumentCacheTargetKey TargetKey = DocumentCacheTargetKey.Create("TenantA", 7);
    private static readonly DocumentUuid DocumentUuid = new(
        Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb")
    );
    private static readonly DocumentUuid SecondDocumentUuid = new(
        Guid.Parse("cccccccc-1111-2222-3333-dddddddddddd")
    );
    private static readonly QualifiedResourceName Resource = new("Ed-Fi", "Student");
    private static readonly MappingSet MappingSet = RelationalAccessTestData.CreateMappingSet(Resource);
    private static readonly DocumentCachePhysicalSourceFingerprint Fingerprint = new(
        "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
    );

    [TestCase("dataStoreSelection")]
    [TestCase("targetRegistry")]
    [TestCase("lookupAdapter")]
    [TestCase("materializer")]
    [TestCase("cacheWriter")]
    [TestCase("readTelemetry")]
    [TestCase("targetDiagnosticSink")]
    [TestCase("timeProvider")]
    [TestCase("logger")]
    public void It_requires_production_dependencies_at_construction(string dependencyName)
    {
        Action act = () => CreateCoordinatorWithNullDependency(dependencyName);

        act.Should().Throw<ArgumentNullException>().WithParameterName(dependencyName);
    }

    [Test]
    public async Task It_bypasses_cache_when_the_selected_target_is_unresolved()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new GetResult.GetFailureNotExists();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry());

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
    }

    [Test]
    public async Task It_bypasses_cache_when_the_selected_data_store_is_unavailable()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new GetResult.GetFailureNotExists();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            selectDataStore: false
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
    }

    [Test]
    public async Task It_bypasses_cache_when_the_request_target_key_is_invalid()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new GetResult.GetFailureNotExists();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()));

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(
                _ =>
                {
                    return Task.FromResult<GetResult>(fallbackResult);
                },
                tenantKey: " TenantA"
            )
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
    }

    [TestCase("provider")]
    [TestCase("connection")]
    public async Task It_bypasses_cache_when_the_resolved_target_signature_does_not_match_the_selected_data_store(
        string mismatch
    )
    {
        var cachedResult = new GetResult.GetSuccess(
            DocumentUuid,
            JsonNode.Parse("""{"id":"old-cache"}""")!,
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            JsonNode.Parse("""{"id":"selected-store"}""")!,
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Hit(cachedResult),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        DataStore selectedDataStore =
            mismatch == "provider"
                ? SelectedDataStore(RelationalProviderToken.SqlServer, "Host=localhost")
                : SelectedDataStore(RelationalProviderToken.Postgresql, "Host=changed");
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer,
            readTelemetry: telemetry,
            selectedDataStore: selectedDataStore
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedTargetMismatch));
    }

    [Test]
    public async Task It_hydrates_query_fallback_when_the_resolved_target_connection_does_not_match_the_selected_data_store()
    {
        var cachedResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"old-cache"}""")!],
            1,
            HighestSelectedAnchor: 345
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"selected-store"}""")!],
            1,
            HighestSelectedAnchor: 345
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.Hit(cachedResult),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer,
            readTelemetry: telemetry,
            selectedDataStore: SelectedDataStore(RelationalProviderToken.Postgresql, "Host=changed")
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ =>
            {
                return Task.FromResult<QueryResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.QueryAttempts.Should().Be(0);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedTargetMismatch));
    }

    [TestCaseSource(nameof(TargetResolutionDirectFillSkipCases))]
    public async Task It_records_get_by_id_direct_fill_skip_telemetry_for_target_resolution_fallbacks(
        TargetResolutionFallbackScenario scenario,
        string expectedFallbackReasonName,
        string expectedDirectFillOutcome
    )
    {
        var expectedFallbackReason = Enum.Parse<DocumentCacheReadAccelerationFallbackReason>(
            expectedFallbackReasonName
        );
        var lookupAdapter = new RecordingLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var fallbackResult = new GetResult.GetFailureNotExists();
        var sut = CreateCoordinatorForTargetResolutionScenario(
            scenario,
            lookupAdapter,
            materializer,
            writer,
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(
                _ =>
                {
                    return Task.FromResult<GetResult>(fallbackResult);
                },
                tenantKey: TenantKeyForTargetResolutionScenario(scenario)
            )
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().Contain(("fallback", expectedFallbackReason.ToString()));
        telemetry.Events.Should().Contain(("directFill", expectedDirectFillOutcome));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
    }

    [TestCaseSource(nameof(TargetResolutionDirectFillSkipCases))]
    public async Task It_records_query_direct_fill_skip_telemetry_for_target_resolution_fallbacks(
        TargetResolutionFallbackScenario scenario,
        string expectedFallbackReasonName,
        string expectedDirectFillOutcome
    )
    {
        var expectedFallbackReason = Enum.Parse<DocumentCacheReadAccelerationFallbackReason>(
            expectedFallbackReasonName
        );
        var lookupAdapter = new RecordingLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var fallbackResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"relational"}""")!],
            1,
            HighestSelectedAnchor: 345
        );
        var sut = CreateCoordinatorForTargetResolutionScenario(
            scenario,
            lookupAdapter,
            materializer,
            writer,
            telemetry
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ =>
                {
                    return Task.FromResult<QueryResult>(fallbackResult);
                },
                tenantKey: TenantKeyForTargetResolutionScenario(scenario)
            )
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.QueryAttempts.Should().Be(0);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().Contain(("fallback", expectedFallbackReason.ToString()));
        telemetry.Events.Should().Contain(("directFill", expectedDirectFillOutcome));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
    }

    [Test]
    public async Task It_uses_the_cache_lookup_adapter_for_an_authorized_external_get_on_an_exact_target()
    {
        var cachedResult = new GetResult.GetSuccess(
            DocumentUuid,
            JsonNode.Parse("""{"id":"cached"}""")!,
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Hit(cachedResult),
        };
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(executionContext));
        using var cancellationSource = new CancellationTokenSource();

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists())),
            cancellationSource.Token
        );

        result.Should().BeSameAs(cachedResult);
        lookupAdapter.GetByIdAttempts.Should().Be(1);
        lookupAdapter.LastGetByIdTargetContext.Should().BeSameAs(executionContext);
        lookupAdapter.LastGetByIdCancellationToken.Should().Be(cancellationSource.Token);
    }

    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupMiss))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupStale))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupSourceDrift))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupFenced))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupUnavailable))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupInvariantFailure))]
    public async Task It_preserves_relational_get_results_for_cache_lookup_fallbacks(
        string fallbackReasonName
    )
    {
        var fallbackReason = Enum.Parse<DocumentCacheReadAccelerationFallbackReason>(fallbackReasonName);
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Fallback(fallbackReason),
        };
        var telemetry = new RecordingReadTelemetry();
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(executionContext),
            readTelemetry: telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.GetByIdAttempts.Should().Be(1);
        telemetry.Events.Should().Contain(("fallback", fallbackReason.ToString()));
        if (fallbackReason == DocumentCacheReadAccelerationFallbackReason.CacheLookupUnavailable)
        {
            telemetry.Events.Should().Contain(("cacheUnavailable", fallbackReason.ToString()));
            telemetry.Events.Should().NotContain(("adapterAcquisitionFailure", fallbackReason.ToString()));
        }
    }

    [Test]
    public async Task It_records_target_health_diagnostic_for_cache_lookup_invariant_fallback()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupInvariantFailure,
                invariantDiagnostic: DocumentCacheReadInvariantDiagnostic.CacheHitResponseShaping(
                    DocumentCacheReadResponseShapingFailureReason.InvalidDocumentJson
                )
            ),
        };
        DocumentCacheProjectionObservationStore observationStore = new(new FixedTimeProvider(ObservedAt));
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        ObserveCurrentTarget(observationStore, executionContext);
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(executionContext),
            projectionObservationSink: observationStore,
            timeProvider: new FixedTimeProvider(ObservedAt)
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        DocumentCacheProjectionTargetHealthSnapshot? health =
            observationStore.CurrentSnapshot.GetCurrentTarget(executionContext.TargetKey);
        health.Should().NotBeNull();
        AssertTargetInvariantDiagnostic(health!, "InvalidCachedJson");
    }

    [Test]
    public async Task It_returns_relational_fallback_and_records_target_diagnostic_for_stream_etag_mismatch()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupInvariantFailure,
                invariantDiagnostic: DocumentCacheReadInvariantDiagnostic.CacheHitResponseShaping(
                    DocumentCacheReadResponseShapingFailureReason.StreamEtagMismatch
                ),
                rawLookupOutcome: DocumentCacheReadLookupOutcome.DeterministicInvariantFailure
            ),
        };
        var telemetry = new RecordingReadTelemetry();
        DocumentCacheProjectionObservationStore observationStore = new(new FixedTimeProvider(ObservedAt));
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        ObserveCurrentTarget(observationStore, executionContext);
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(executionContext),
            readTelemetry: telemetry,
            projectionObservationSink: observationStore,
            timeProvider: new FixedTimeProvider(ObservedAt)
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        telemetry
            .Events.Should()
            .Contain(("miss", nameof(DocumentCacheReadLookupOutcome.DeterministicInvariantFailure)));
        DocumentCacheProjectionTargetHealthSnapshot? health =
            observationStore.CurrentSnapshot.GetCurrentTarget(executionContext.TargetKey);
        health.Should().NotBeNull();
        AssertTargetInvariantDiagnostic(health!, "FixedStreamEtagMismatch");
    }

    [Test]
    public async Task It_returns_query_relational_fallback_and_records_target_diagnostic_for_stream_etag_mismatch()
    {
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            TotalCount: 1
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupInvariantFailure,
                invariantDiagnostic: DocumentCacheReadInvariantDiagnostic.CacheHitResponseShaping(
                    DocumentCacheReadResponseShapingFailureReason.StreamEtagMismatch
                ),
                rawLookupOutcome: DocumentCacheReadLookupOutcome.DeterministicInvariantFailure
            ),
        };
        var telemetry = new RecordingReadTelemetry();
        DocumentCacheProjectionObservationStore observationStore = new(new FixedTimeProvider(ObservedAt));
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        ObserveCurrentTarget(observationStore, executionContext);
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(executionContext),
            readTelemetry: telemetry,
            projectionObservationSink: observationStore,
            timeProvider: new FixedTimeProvider(ObservedAt)
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ =>
            {
                return Task.FromResult<QueryResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        telemetry
            .Events.Should()
            .Contain(("miss", nameof(DocumentCacheReadLookupOutcome.DeterministicInvariantFailure)));
        DocumentCacheProjectionTargetHealthSnapshot? health =
            observationStore.CurrentSnapshot.GetCurrentTarget(executionContext.TargetKey);
        health.Should().NotBeNull();
        AssertTargetInvariantDiagnostic(health!, "FixedStreamEtagMismatch");
    }

    [Test]
    public async Task It_records_query_target_diagnostic_and_skips_direct_fill_for_mixed_page_invariant()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        DocumentCacheReadBatchLookupResult batchResult = DocumentCacheReadBatchLookupResult.FromDocuments([
            new DocumentCacheReadDocumentLookupResult.Fallback(
                DocumentCacheReadLookupOutcome.MissingCacheRow,
                first,
                "DocumentCache row is missing."
            ),
            new DocumentCacheReadDocumentLookupResult.Fallback(
                DocumentCacheReadLookupOutcome.DeterministicInvariantFailure,
                second,
                "DocumentCache row has invalid matching-version metadata."
            ),
        ]);
        var fallbackResult = new QueryResult.QuerySuccess(
            [
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
                new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() },
            ],
            2,
            HighestSelectedAnchor: 346
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                batchResult.Outcome,
                [first],
                DocumentCacheReadInvariantDiagnostic.CacheLookupInvariant(
                    batchResult.InvariantDiagnosticMessage
                        ?? DocumentCacheReadLookupDiagnosticText.GenericInvariantDiagnosticMessage
                )
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        DocumentCacheProjectionObservationStore observationStore = new(new FixedTimeProvider(ObservedAt));
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        ObserveCurrentTarget(observationStore, executionContext);
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(executionContext),
            materializer,
            writer,
            telemetry,
            projectionObservationSink: observationStore,
            timeProvider: new FixedTimeProvider(ObservedAt)
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ =>
                {
                    return Task.FromResult<QueryResult>(fallbackResult);
                },
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        batchResult.Outcome.Should().Be(DocumentCacheReadLookupOutcome.DeterministicInvariantFailure);
        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.QueryAttempts.Should().Be(1);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("miss", nameof(DocumentCacheReadLookupOutcome.DeterministicInvariantFailure)));
        telemetry
            .Events.Should()
            .Contain(
                ("fallback", nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupInvariantFailure))
            );
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
        AssertTargetInvariantDiagnostic(
            observationStore.CurrentSnapshot.GetCurrentTarget(executionContext.TargetKey)!,
            "DocumentCache row has invalid matching-version metadata."
        );
    }

    [Test]
    public async Task It_propagates_caller_cancellation_from_cache_lookup()
    {
        using var cancellationSource = new CancellationTokenSource();
        await cancellationSource.CancelAsync();
        var lookupAdapter = new RecordingLookupAdapter
        {
            ExceptionToThrow = new OperationCanceledException(cancellationSource.Token),
        };
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()));

        Func<Task> act = async () =>
            await sut.GetByIdAsync(
                CreateGetByIdRequest(_ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists())),
                cancellationSource.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        lookupAdapter.GetByIdAttempts.Should().Be(1);
    }

    [Test]
    public async Task It_propagates_request_abort_disposal_from_cache_lookup()
    {
        var lookupAdapter = new RecordingLookupAdapter
        {
            ExceptionToThrow = new ObjectDisposedException("request"),
        };
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()));
        var fallbackAttempts = 0;

        Func<Task> act = async () =>
            await sut.GetByIdAsync(
                CreateGetByIdRequest(_ =>
                {
                    fallbackAttempts++;
                    return Task.FromResult<GetResult>(new GetResult.GetFailureNotExists());
                })
            );

        await act.Should().ThrowAsync<ObjectDisposedException>();
        lookupAdapter.GetByIdAttempts.Should().Be(1);
        fallbackAttempts.Should().Be(0);
    }

    [Test]
    public async Task It_propagates_unexpected_programming_exceptions_from_cache_lookup()
    {
        var lookupAdapter = new RecordingLookupAdapter
        {
            ExceptionToThrow = new InvalidOperationException("programming failure"),
        };
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            readTelemetry: telemetry
        );

        Func<Task> act = async () =>
            await sut.GetByIdAsync(
                CreateGetByIdRequest(_ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists()))
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("programming failure");
        telemetry
            .Events.Should()
            .Contain(("unexpectedException", DocumentCacheReadTelemetryLabel.UnexpectedException));
    }

    [Test]
    public async Task It_uses_one_cache_lookup_for_an_authorized_query_page_on_an_exact_target()
    {
        var cachedResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"cached"}""")!],
            2,
            HighestSelectedAnchor: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.Hit(cachedResult),
        };
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(executionContext));
        using var cancellationSource = new CancellationTokenSource();
        var candidatePage = CandidatePage(
            [Candidate(documentId: 345, contentVersion: 91), Candidate(documentId: 346, contentVersion: 92)],
            totalCount: 2,
            highestSelectedDocumentId: null
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(new QueryResult.QueryFailureKnownError("fallback")),
                candidatePage
            ),
            cancellationSource.Token
        );

        result.Should().BeSameAs(cachedResult);
        result.Should().BeOfType<QueryResult.QuerySuccess>().Which.HighestSelectedAnchor.Should().BeNull();
        lookupAdapter.QueryAttempts.Should().Be(1);
        lookupAdapter.LastQueryCandidateSelection!.AuthorizedCandidatePage.Should().Be(candidatePage);
        lookupAdapter.LastQueryTargetContext.Should().BeSameAs(executionContext);
        lookupAdapter.LastQueryCancellationToken.Should().Be(cancellationSource.Token);
    }

    [Test]
    public async Task It_hydrates_the_complete_authorized_query_page_when_lookup_falls_back()
    {
        var fallbackResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"relational"}""")!],
            2,
            HighestSelectedAnchor: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupStale
            ),
        };
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(executionContext));
        var candidatePage = CandidatePage(
            [Candidate(documentId: 345, contentVersion: 91), Candidate(documentId: 346, contentVersion: 92)],
            totalCount: 2,
            highestSelectedDocumentId: null
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ =>
                {
                    return Task.FromResult<QueryResult>(fallbackResult);
                },
                candidatePage
            )
        );

        result.Should().BeSameAs(fallbackResult);
        result.Should().BeOfType<QueryResult.QuerySuccess>().Which.HighestSelectedAnchor.Should().BeNull();
        lookupAdapter.QueryAttempts.Should().Be(1);
    }

    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupMiss))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupStale))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupSourceDrift))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupFenced))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupUnavailable))]
    [TestCase(nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupInvariantFailure))]
    public async Task It_preserves_relational_query_results_for_cache_lookup_fallbacks(
        string fallbackReasonName
    )
    {
        var fallbackReason = Enum.Parse<DocumentCacheReadAccelerationFallbackReason>(fallbackReasonName);
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            1,
            HighestSelectedAnchor: 345
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.Fallback(fallbackReason, [Candidate()]),
        };
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(executionContext));

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ =>
            {
                return Task.FromResult<QueryResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        lookupAdapter.QueryAttempts.Should().Be(1);
    }

    private static IEnumerable<TestCaseData> CompleteGetSelectionResults()
    {
        yield return new TestCaseData(new GetResult.GetFailureNotExists()).SetName("GET complete not-exists");
        yield return new TestCaseData(new GetResult.GetFailureNotAuthorized(["denied"])).SetName(
            "GET complete authorization-denied"
        );
        yield return new TestCaseData(
            new GetResult.GetFailureNotImplemented("unsupported authorization")
        ).SetName("GET complete unsupported-authorization");
        yield return new TestCaseData(new GetResult.GetFailureRetryable()).SetName("GET complete retry");
        yield return new TestCaseData(new GetResult.GetFailureSecurityConfiguration(["security"])).SetName(
            "GET complete security-configuration"
        );
    }

    [TestCaseSource(nameof(CompleteGetSelectionResults))]
    public async Task It_returns_complete_get_selection_result_before_runtime_target_resolution(
        GetResult completeResult
    )
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var selectionAttempts = 0;
        var fallbackAttempts = 0;
        StaticTargetRegistry registry = CreateConfiguredOnlyRegistry();
        var sut = CreateCoordinator(lookupAdapter, registry, materializer, writer, telemetry);

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(
                _ =>
                {
                    fallbackAttempts++;
                    return Task.FromResult<GetResult>(new GetResult.UnknownFailure("fallback"));
                },
                selectAuthorizedCandidate: _ =>
                {
                    selectionAttempts++;
                    return Task.FromResult<DocumentCacheReadAccelerationGetByIdSelectionResult>(
                        new DocumentCacheReadAccelerationGetByIdSelectionResult.Complete(completeResult)
                    );
                }
            )
        );

        result.Should().BeSameAs(completeResult);
        selectionAttempts.Should().Be(1);
        fallbackAttempts.Should().Be(0);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
        registry.CurrentSnapshotAccesses.Should().Be(1);
        registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().BeEmpty();
        telemetry.DurationEvents.Should().BeEmpty();
    }

    private static IEnumerable<TestCaseData> CompleteQuerySelectionResults()
    {
        yield return new TestCaseData(
            new QueryResult.QueryFailureNotImplemented("unsupported authorization")
        ).SetName("QUERY complete unsupported-authorization");
        yield return new TestCaseData(new QueryResult.QueryFailureRetryable()).SetName(
            "QUERY complete retry"
        );
        yield return new TestCaseData(
            new QueryResult.QueryFailureSecurityConfiguration(["security"])
        ).SetName("QUERY complete security-configuration");
    }

    [TestCaseSource(nameof(CompleteQuerySelectionResults))]
    public async Task It_returns_complete_query_selection_result_before_runtime_target_resolution(
        QueryResult completeResult
    )
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var selectionAttempts = 0;
        var fallbackAttempts = 0;
        StaticTargetRegistry registry = CreateConfiguredOnlyRegistry();
        var sut = CreateCoordinator(lookupAdapter, registry, materializer, writer, telemetry);

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ =>
                {
                    fallbackAttempts++;
                    return Task.FromResult<QueryResult>(new QueryResult.QueryFailureKnownError("fallback"));
                },
                selectAuthorizedCandidatePage: _ =>
                {
                    selectionAttempts++;
                    return Task.FromResult<DocumentCacheReadAccelerationQuerySelectionResult>(
                        new DocumentCacheReadAccelerationQuerySelectionResult.Complete(completeResult)
                    );
                }
            )
        );

        result.Should().BeSameAs(completeResult);
        selectionAttempts.Should().Be(1);
        fallbackAttempts.Should().Be(0);
        lookupAdapter.QueryAttempts.Should().Be(0);
        registry.CurrentSnapshotAccesses.Should().Be(1);
        registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().BeEmpty();
        telemetry.DurationEvents.Should().BeEmpty();
    }

    [Test]
    public async Task It_does_not_select_a_get_candidate_when_the_exact_target_is_not_configured()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new GetResult.GetFailureNotExists();
        var selectionAttempts = 0;
        StaticTargetRegistry registry = CreateRegistry();
        var sut = CreateCoordinator(lookupAdapter, registry);

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(
                _ =>
                {
                    return Task.FromResult<GetResult>(fallbackResult);
                },
                selectAuthorizedCandidate: _ =>
                {
                    selectionAttempts++;
                    return Task.FromResult<DocumentCacheReadAccelerationGetByIdSelectionResult>(
                        new DocumentCacheReadAccelerationGetByIdSelectionResult.Complete(
                            new GetResult.UnknownFailure("candidate selection should not run")
                        )
                    );
                }
            )
        );

        result.Should().BeSameAs(fallbackResult);
        selectionAttempts.Should().Be(0);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
        registry.CurrentSnapshotAccesses.Should().Be(1);
        registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
    }

    [Test]
    public async Task It_does_not_select_a_query_candidate_page_when_the_exact_target_is_not_configured()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            TotalCount: 1
        );
        var selectionAttempts = 0;
        StaticTargetRegistry registry = CreateRegistry();
        var sut = CreateCoordinator(lookupAdapter, registry);

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ =>
                {
                    return Task.FromResult<QueryResult>(fallbackResult);
                },
                selectAuthorizedCandidatePage: _ =>
                {
                    selectionAttempts++;
                    return Task.FromResult<DocumentCacheReadAccelerationQuerySelectionResult>(
                        new DocumentCacheReadAccelerationQuerySelectionResult.Complete(
                            new QueryResult.QueryFailureKnownError("candidate selection should not run")
                        )
                    );
                }
            )
        );

        result.Should().BeSameAs(fallbackResult);
        selectionAttempts.Should().Be(0);
        lookupAdapter.QueryAttempts.Should().Be(0);
        registry.CurrentSnapshotAccesses.Should().Be(1);
        registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
    }

    [Test]
    public async Task It_selects_a_get_candidate_before_runtime_resolution_for_a_configured_target()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new GetResult.GetFailureNotExists();
        var selectionAttempts = 0;
        StaticTargetRegistry registry = CreateConfiguredOnlyRegistry();
        var sut = CreateCoordinator(lookupAdapter, registry);

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(
                _ =>
                {
                    return Task.FromResult<GetResult>(fallbackResult);
                },
                selectAuthorizedCandidate: _ =>
                {
                    selectionAttempts++;
                    registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
                    return Task.FromResult<DocumentCacheReadAccelerationGetByIdSelectionResult>(
                        new DocumentCacheReadAccelerationGetByIdSelectionResult.Candidate(
                            Candidate(),
                            cancellationToken =>
                            {
                                return Task.FromResult<GetResult>(fallbackResult);
                            }
                        )
                    );
                }
            )
        );

        result.Should().BeSameAs(fallbackResult);
        selectionAttempts.Should().Be(1);
        lookupAdapter.GetByIdAttempts.Should().Be(0);
        registry.CurrentSnapshotAccesses.Should().Be(1);
        registry.CurrentRuntimeSnapshotAccesses.Should().Be(1);
    }

    [Test]
    public async Task It_selects_a_query_candidate_page_before_runtime_resolution_for_a_configured_target()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            TotalCount: 1
        );
        var selectionAttempts = 0;
        StaticTargetRegistry registry = CreateConfiguredOnlyRegistry();
        var sut = CreateCoordinator(lookupAdapter, registry);

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ =>
                {
                    return Task.FromResult<QueryResult>(fallbackResult);
                },
                selectAuthorizedCandidatePage: _ =>
                {
                    selectionAttempts++;
                    registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
                    return Task.FromResult<DocumentCacheReadAccelerationQuerySelectionResult>(
                        new DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage(
                            CandidatePage([Candidate()], totalCount: 1, highestSelectedDocumentId: 345),
                            cancellationToken =>
                            {
                                return Task.FromResult<QueryResult>(fallbackResult);
                            }
                        )
                    );
                }
            )
        );

        result.Should().BeSameAs(fallbackResult);
        selectionAttempts.Should().Be(1);
        lookupAdapter.QueryAttempts.Should().Be(0);
        registry.CurrentSnapshotAccesses.Should().Be(1);
        registry.CurrentRuntimeSnapshotAccesses.Should().Be(1);
    }

    [Test]
    public async Task It_selects_an_authorized_get_candidate_before_target_resolution_and_lookup()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        StaticTargetRegistry registry = CreateRegistry(executionContext);
        var sut = CreateCoordinator(lookupAdapter, registry);
        var selectedCandidate = Candidate() with { DocumentId = 987, ContentVersion = 654 };
        var selectionAttempts = 0;

        await sut.GetByIdAsync(
            CreateGetByIdRequest(
                _ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists()),
                selectAuthorizedCandidate: _ =>
                {
                    selectionAttempts++;
                    registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
                    return Task.FromResult<DocumentCacheReadAccelerationGetByIdSelectionResult>(
                        new DocumentCacheReadAccelerationGetByIdSelectionResult.Candidate(
                            selectedCandidate,
                            _ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists())
                        )
                    );
                }
            )
        );

        selectionAttempts.Should().Be(1);
        lookupAdapter.GetByIdAttempts.Should().Be(1);
        lookupAdapter.LastGetByIdCandidateSelection!.AuthorizedCandidate.Should().Be(selectedCandidate);
        lookupAdapter.LastGetByIdTargetContext.Should().BeSameAs(executionContext);
    }

    [Test]
    public async Task It_selects_an_authorized_query_candidate_page_before_target_resolution_and_lookup()
    {
        var lookupAdapter = new RecordingLookupAdapter();
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        StaticTargetRegistry registry = CreateRegistry(executionContext);
        var sut = CreateCoordinator(lookupAdapter, registry);
        var selectedCandidatePage = CandidatePage(
            [Candidate(documentId: 987, contentVersion: 654)],
            totalCount: 1,
            highestSelectedDocumentId: 987
        );
        var selectionAttempts = 0;

        await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(new QueryResult.QueryFailureKnownError("fallback")),
                selectAuthorizedCandidatePage: _ =>
                {
                    selectionAttempts++;
                    registry.CurrentRuntimeSnapshotAccesses.Should().Be(0);
                    return Task.FromResult<DocumentCacheReadAccelerationQuerySelectionResult>(
                        new DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage(
                            selectedCandidatePage,
                            _ =>
                                Task.FromResult<QueryResult>(
                                    new QueryResult.QueryFailureKnownError("fallback")
                                )
                        )
                    );
                }
            )
        );

        selectionAttempts.Should().Be(1);
        lookupAdapter.QueryAttempts.Should().Be(1);
        lookupAdapter.LastQueryCandidateSelection!.AuthorizedCandidatePage.Should().Be(selectedCandidatePage);
        lookupAdapter.LastQueryTargetContext.Should().BeSameAs(executionContext);
    }

    [Test]
    public async Task It_direct_fills_get_by_id_after_successful_relational_fallback_for_a_document_miss()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingCacheRow,
                [Candidate()]
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()), materializer, writer);

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        DocumentCacheMaterializationRequest materializationRequest = materializer
            .Requests.Should()
            .ContainSingle()
            .Which;
        materializationRequest.DocumentId.Should().Be(345);
        materializationRequest.Purpose.Should().Be(DocumentCacheMaterializationPurpose.DirectFill);
        materializationRequest.SelectedRequiredContentVersion.Should().Be(91);

        DocumentCacheWriterRequest writerRequest = writer.Requests.Should().ContainSingle().Which;
        writerRequest.DocumentId.Should().Be(345);
        writerRequest.Purpose.Should().Be(DocumentCacheWriterPurpose.DirectFill);
        writerRequest.Candidate.Should().NotBeNull();
        writerRequest.Candidate!.DocumentId.Should().Be(345);
    }

    [TestCase(nameof(DocumentCacheReadLookupOutcome.MissingCacheRow))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.StaleCacheRow))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.SourceDrift))]
    public async Task It_direct_fills_get_by_id_only_when_lookup_supplies_a_direct_fill_candidate(
        string rawLookupOutcomeName
    )
    {
        var rawLookupOutcome = Enum.Parse<DocumentCacheReadLookupOutcome>(rawLookupOutcomeName);
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                rawLookupOutcome,
                [Candidate()]
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle().Which.DocumentId.Should().Be(345);
        writer.Requests.Should().ContainSingle().Which.DocumentId.Should().Be(345);
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
    }

    [Test]
    public async Task It_skips_get_by_id_direct_fill_for_missing_source_row()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingSourceRow
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
    }

    [Test]
    public async Task It_records_read_telemetry_for_lookup_fallback_and_direct_fill()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingCacheRow,
                [Candidate()]
            ),
        };
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            new RecordingMaterializer(),
            new RecordingCacheWriter(),
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        telemetry.Events.Should().Contain(("attempt", DocumentCacheReadTelemetryLabel.Attempted));
        telemetry.Events.Should().Contain(("miss", nameof(DocumentCacheReadLookupOutcome.MissingCacheRow)));
        telemetry
            .Events.Should()
            .Contain(("fallback", nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupMiss)));
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Succeeded));
        string[] durationMetrics =
        [
            .. telemetry.DurationEvents.Select(durationEvent => durationEvent.Metric),
        ];
        durationMetrics.Should().Contain(DocumentCacheReadTelemetry.CacheLookupDurationName);
        durationMetrics.Should().Contain(DocumentCacheReadTelemetry.DirectFillDurationName);
    }

    [Test]
    public async Task It_records_failed_direct_fill_duration_when_an_earlier_query_candidate_fails_and_a_later_candidate_succeeds()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
                new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() },
            ],
            2,
            HighestSelectedAnchor: 346
        );
        var materializer = new RecordingMaterializer
        {
            ResultFactory = request =>
                Task.FromResult<DocumentCacheMaterializationResult?>(
                    request.DocumentId == first.DocumentId
                        ? DocumentCacheMaterializationResult.MissingSource.Instance
                        : null
                ),
        };
        var telemetry = new RecordingReadTelemetry();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [first, second]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        writer.Requests.Should().ContainSingle().Which.DocumentId.Should().Be(second.DocumentId);
        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345, 346);
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Failed));
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Succeeded));
        AssertSingleDirectFillDurationOutcome(telemetry, DocumentCacheReadTelemetryLabel.Failed);
    }

    [Test]
    public async Task It_records_timed_out_direct_fill_duration_when_timeout_occurs_after_a_successful_candidate()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
                new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() },
            ],
            2,
            HighestSelectedAnchor: 346
        );
        var timeout = TimeSpan.FromMilliseconds(25);
        var fill = new PendingDirectFill();
        var writer = new RecordingCacheWriter();
        var materializer = new RecordingMaterializer
        {
            ResultFactory = request =>
            {
                if (request.DocumentId == first.DocumentId)
                {
                    fill.Clock.Advance(TimeSpan.FromMilliseconds(5));
                    return Task.FromResult<DocumentCacheMaterializationResult?>(null);
                }

                return fill.WaitAsync(request);
            },
        };
        var telemetry = new RecordingReadTelemetry();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [first, second]
                ),
            },
            CreateRegistry(ExecutionContext(directFillTimeout: timeout)),
            materializer,
            writer,
            telemetry,
            timeProvider: fill.Clock,
            logger: logger
        );

        Task<QueryResult> query = sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        QueryResult result = await fill.ExpireAsync(query, timeout);

        result.Should().BeSameAs(fallbackResult);
        writer.Requests.Should().ContainSingle().Which.DocumentId.Should().Be(first.DocumentId);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345, 346);
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Succeeded));
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.TimedOut));
        AssertSingleDirectFillDurationOutcome(telemetry, DocumentCacheReadTelemetryLabel.TimedOut);
        AssertDirectFillSkippedLog(
            logger.Entries.Should().ContainSingle().Subject,
            DocumentCacheReadTelemetryLabel.TimedOut
        );
    }

    [Test]
    public async Task It_records_caller_canceled_direct_fill_duration_when_caller_cancels_after_a_failed_candidate()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
                new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() },
            ],
            2,
            HighestSelectedAnchor: 346
        );
        using var cancellationSource = new CancellationTokenSource();
        var materializer = new RecordingMaterializer
        {
            ResultFactory = request =>
            {
                if (request.DocumentId == first.DocumentId)
                {
                    return Task.FromResult<DocumentCacheMaterializationResult?>(
                        DocumentCacheMaterializationResult.MissingSource.Instance
                    );
                }

                cancellationSource.Cancel();
                return Task.FromCanceled<DocumentCacheMaterializationResult?>(request.CancellationToken);
            },
        };
        var telemetry = new RecordingReadTelemetry();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [first, second]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            new RecordingCacheWriter(),
            telemetry,
            timeProvider: new FakeTimeProvider(ObservedAt),
            logger: logger
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            ),
            cancellationSource.Token
        );

        result.Should().BeSameAs(fallbackResult);
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Failed));
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.CallerCanceled));
        AssertSingleDirectFillDurationOutcome(telemetry, DocumentCacheReadTelemetryLabel.CallerCanceled);
        AssertDirectFillSkippedLog(
            logger.Entries.Should().ContainSingle().Subject,
            DocumentCacheReadTelemetryLabel.CallerCanceled
        );
    }

    [TestCase(nameof(DocumentCacheReadLookupOutcome.LifecycleDisabled))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.LifecycleResetting))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.LifecycleRebuilding))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.CacheAheadRecoveryRequired))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.MissingCacheRow))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.MissingSourceRow))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.SourceDrift))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.StaleCacheRow))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.MissingLifecycleState))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.InvalidLifecycleState))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.ProjectionTargetIneligible))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.ProviderPrerequisiteIneligible))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.CacheUnavailable))]
    [TestCase(nameof(DocumentCacheReadLookupOutcome.DeterministicInvariantFailure))]
    public async Task It_records_raw_lookup_outcomes_for_cache_miss_telemetry(string rawLookupOutcomeName)
    {
        var rawLookupOutcome = Enum.Parse<DocumentCacheReadLookupOutcome>(rawLookupOutcomeName);
        DocumentCacheReadAccelerationFallbackReason expectedFallbackReason =
            DocumentCacheReadLookupOutcomeMapper.MapFallbackReason(rawLookupOutcome);
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                rawLookupOutcome,
                [Candidate()]
            ),
        };
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            readTelemetry: telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(new GetResult.GetFailureNotExists());
            })
        );

        result.Should().BeOfType<GetResult.GetFailureNotExists>();
        telemetry.Events.Should().Contain(("miss", rawLookupOutcome.ToString()));
        telemetry.Events.Should().Contain(("fallback", expectedFallbackReason.ToString()));
        telemetry
            .DurationEvents.Should()
            .Contain((DocumentCacheReadTelemetry.CacheLookupDurationName, rawLookupOutcome.ToString()));
    }

    [Test]
    public async Task It_records_adapter_acquisition_failure_only_for_cache_acquisition_failures()
    {
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.CacheUnavailable,
                [Candidate()],
                isAdapterAcquisitionFailure: true
            ),
        };
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            readTelemetry: telemetry
        );

        await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists()))
        );

        telemetry.Events.Should().Contain(("miss", nameof(DocumentCacheReadLookupOutcome.CacheUnavailable)));
        telemetry
            .Events.Should()
            .Contain(("cacheUnavailable", nameof(DocumentCacheReadLookupOutcome.CacheUnavailable)));
        telemetry
            .Events.Should()
            .Contain(("adapterAcquisitionFailure", nameof(DocumentCacheReadLookupOutcome.CacheUnavailable)));
        telemetry
            .Events.Should()
            .Contain(
                ("fallback", nameof(DocumentCacheReadAccelerationFallbackReason.CacheLookupUnavailable))
            );
    }

    [Test]
    public async Task It_records_cache_unavailable_direct_fill_skip_after_get_adapter_acquisition_failure()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.CacheUnavailable,
                [Candidate()],
                isAdapterAcquisitionFailure: true
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("adapterAcquisitionFailure", nameof(DocumentCacheReadLookupOutcome.CacheUnavailable)));
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedCacheUnavailable));
        telemetry
            .Events.Should()
            .NotContain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
    }

    [Test]
    public async Task It_records_cache_unavailable_direct_fill_skip_after_query_adapter_acquisition_failure()
    {
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            1,
            HighestSelectedAnchor: 345
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.CacheUnavailable,
                [Candidate()],
                isAdapterAcquisitionFailure: true
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ =>
            {
                return Task.FromResult<QueryResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("adapterAcquisitionFailure", nameof(DocumentCacheReadLookupOutcome.CacheUnavailable)));
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedCacheUnavailable));
        telemetry
            .Events.Should()
            .NotContain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
    }

    [Test]
    public async Task It_skips_direct_fill_when_relational_get_fallback_is_not_successful()
    {
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupMiss
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()), materializer, writer);

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists()))
        );

        result.Should().BeOfType<GetResult.GetFailureNotExists>();
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task It_direct_fills_only_query_miss_candidates_that_survive_relational_fallback()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var candidatePage = CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346);
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() }],
            2,
            HighestSelectedAnchor: 346
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingCacheRow,
                [first, second]
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()), materializer, writer);

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ => Task.FromResult<QueryResult>(fallbackResult), candidatePage)
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(346);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(346);
    }

    [Test]
    public async Task It_direct_fills_surviving_query_candidates_from_mixed_missing_source_pages()
    {
        DocumentCacheReadAccelerationCandidate missingSource = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate missingCache = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() }],
            2,
            HighestSelectedAnchor: 346
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingSourceRow,
                [missingCache]
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()), materializer, writer);

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([missingSource, missingCache], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(346);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(346);
    }

    [Test]
    public async Task It_skips_tracking_query_direct_fill_for_page_level_fallback()
    {
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            1,
            HighestSelectedAnchor: 345
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupFenced
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()), materializer, writer);

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ => Task.FromResult<QueryResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
    }

    [Test]
    public async Task It_direct_fills_get_by_id_in_rebuilding_after_a_fenced_cache_read()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.LifecycleRebuilding
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(345);
    }

    [Test]
    public async Task It_direct_fills_query_page_in_rebuilding_after_a_fenced_cache_read()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
                new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() },
            ],
            2,
            HighestSelectedAnchor: 346
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.LifecycleRebuilding
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345, 346);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(345, 346);
    }

    [TestCase(DocumentCacheLifecycleState.Disabled, false)]
    [TestCase(DocumentCacheLifecycleState.Resetting, false)]
    [TestCase(DocumentCacheLifecycleState.Tracking, true)]
    public async Task It_direct_fills_get_by_id_when_raw_rebuilding_is_observed_with_a_stale_target_snapshot(
        DocumentCacheLifecycleState lifecycleState,
        bool cacheAheadRecoveryRequired
    )
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.LifecycleRebuilding
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(
                ExecutionContext(
                    lifecycleState: lifecycleState,
                    cacheAheadRecoveryRequired: cacheAheadRecoveryRequired
                )
            ),
            materializer,
            writer
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(345);
    }

    [TestCase(DocumentCacheLifecycleState.Disabled, false)]
    [TestCase(DocumentCacheLifecycleState.Resetting, false)]
    [TestCase(DocumentCacheLifecycleState.Tracking, true)]
    public async Task It_direct_fills_surviving_query_candidates_when_raw_rebuilding_is_observed_with_a_stale_target_snapshot(
        DocumentCacheLifecycleState lifecycleState,
        bool cacheAheadRecoveryRequired
    )
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() }],
            2,
            HighestSelectedAnchor: 346
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.LifecycleRebuilding
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(
                ExecutionContext(
                    lifecycleState: lifecycleState,
                    cacheAheadRecoveryRequired: cacheAheadRecoveryRequired
                )
            ),
            materializer,
            writer
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(346);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(346);
    }

    [TestCaseSource(nameof(NonRebuildingRawLookupOutcomesThatSkipDirectFill))]
    public async Task It_skips_tracking_direct_fill_for_non_rebuilding_raw_lookup_outcomes(
        object rawLookupOutcomeValue
    )
    {
        var rawLookupOutcome = (DocumentCacheReadLookupOutcome)rawLookupOutcomeValue;
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                rawLookupOutcome
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Tracking)),
            materializer,
            writer,
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
    }

    [TestCaseSource(nameof(FencedLookupOutcomesExceptRebuilding))]
    public async Task It_skips_get_by_id_direct_fill_in_rebuilding_when_raw_lookup_outcome_is_not_rebuilding(
        object rawLookupOutcomeValue
    )
    {
        var rawLookupOutcome = (DocumentCacheReadLookupOutcome)rawLookupOutcomeValue;
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                rawLookupOutcome
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer,
            telemetry
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                return Task.FromResult<GetResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
    }

    [TestCaseSource(nameof(FencedLookupOutcomesExceptRebuilding))]
    public async Task It_skips_query_direct_fill_in_rebuilding_when_raw_lookup_outcome_is_not_rebuilding(
        object rawLookupOutcomeValue
    )
    {
        var rawLookupOutcome = (DocumentCacheReadLookupOutcome)rawLookupOutcomeValue;
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            1,
            HighestSelectedAnchor: 345
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                rawLookupOutcome
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer,
            telemetry
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ =>
            {
                return Task.FromResult<QueryResult>(fallbackResult);
            })
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedNoCandidates));
    }

    [Test]
    public async Task It_direct_fills_only_rebuilding_query_candidates_that_survive_relational_fallback()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() }],
            2,
            HighestSelectedAnchor: 346
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.LifecycleRebuilding
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext(lifecycleState: DocumentCacheLifecycleState.Rebuilding)),
            materializer,
            writer
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            )
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(346);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(346);
    }

    [Test]
    public async Task It_skips_direct_fill_after_cache_unavailable_fallback()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Fallback(
                DocumentCacheReadAccelerationFallbackReason.CacheLookupUnavailable
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(lookupAdapter, CreateRegistry(ExecutionContext()), materializer, writer);

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
    }

    [TestCase(DocumentCacheLifecycleState.Disabled, false)]
    [TestCase(DocumentCacheLifecycleState.Resetting, false)]
    [TestCase(DocumentCacheLifecycleState.Tracking, true)]
    public async Task It_direct_fills_get_by_id_when_live_tracking_lookup_is_observed_with_a_stale_target_snapshot(
        DocumentCacheLifecycleState lifecycleState,
        bool cacheAheadRecoveryRequired
    )
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingCacheRow,
                [Candidate()]
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(
                ExecutionContext(
                    lifecycleState: lifecycleState,
                    cacheAheadRecoveryRequired: cacheAheadRecoveryRequired
                )
            ),
            materializer,
            writer
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(345);
    }

    [TestCase(DocumentCacheLifecycleState.Disabled, false)]
    [TestCase(DocumentCacheLifecycleState.Resetting, false)]
    [TestCase(DocumentCacheLifecycleState.Tracking, true)]
    public async Task It_direct_fills_query_when_live_tracking_lookup_is_observed_with_a_stale_target_snapshot(
        DocumentCacheLifecycleState lifecycleState,
        bool cacheAheadRecoveryRequired
    )
    {
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            1,
            HighestSelectedAnchor: 345
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                DocumentCacheReadLookupOutcome.MissingCacheRow,
                [Candidate()]
            ),
        };
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(
                ExecutionContext(
                    lifecycleState: lifecycleState,
                    cacheAheadRecoveryRequired: cacheAheadRecoveryRequired
                )
            ),
            materializer,
            writer
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ => Task.FromResult<QueryResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(345);
    }

    [Test]
    public async Task It_returns_relational_result_when_direct_fill_materializer_fails()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var materializer = new RecordingMaterializer
        {
            ExceptionToThrow = new InvalidOperationException(
                $"projection failure for DocumentId 345 {DocumentUuid.Value} DocumentJson Host=localhost"
            ),
        };
        var writer = new RecordingCacheWriter();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            logger: logger
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle();
        writer.Requests.Should().BeEmpty();
        AssertDirectFillWarningIsSanitized(
            logger.Entries.Should().ContainSingle().Subject,
            typeof(InvalidOperationException),
            DocumentCacheReadTelemetryLabel.UnexpectedException
        );
    }

    [Test]
    public async Task It_records_target_health_diagnostic_for_direct_fill_materializer_target_failure()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        DocumentCacheProjectionObservationStore observationStore = new(new FixedTimeProvider(ObservedAt));
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        ObserveCurrentTarget(observationStore, executionContext);
        var materializer = new RecordingMaterializer
        {
            ExceptionToThrow = new DocumentCacheTargetMappingException(
                DocumentCacheTargetMappingFailureReason.ResourceKeyMetadataMismatch,
                FailureMetadata(documentId: 345)
            ),
        };
        var writer = new RecordingCacheWriter();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(executionContext),
            materializer,
            writer,
            projectionObservationSink: observationStore,
            timeProvider: new FixedTimeProvider(ObservedAt),
            logger: logger
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle();
        writer.Requests.Should().BeEmpty();
        AssertTargetInvariantDiagnostic(
            observationStore.CurrentSnapshot.GetCurrentTarget(executionContext.TargetKey)!,
            nameof(DocumentCacheTargetMappingFailureReason.ResourceKeyMetadataMismatch)
        );
        AssertDirectFillWarningIsSanitized(
            logger.Entries.Should().ContainSingle().Subject,
            typeof(DocumentCacheTargetMappingException),
            nameof(DocumentCacheTargetMappingFailureReason.ResourceKeyMetadataMismatch)
        );
    }

    [Test]
    public async Task It_returns_relational_result_when_direct_fill_writer_fails()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter
        {
            ExceptionToThrow = new InvalidOperationException(
                $"writer failure for DocumentId 345 {DocumentUuid.Value} DocumentJson Host=localhost"
            ),
        };
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            logger: logger
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle();
        writer.Requests.Should().ContainSingle();
        AssertDirectFillWarningIsSanitized(
            logger.Entries.Should().ContainSingle().Subject,
            typeof(InvalidOperationException),
            DocumentCacheReadTelemetryLabel.UnexpectedException
        );
    }

    [Test]
    public async Task It_records_target_health_diagnostic_for_direct_fill_writer_invariant_outcome()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        DocumentCacheProjectionObservationStore observationStore = new(new FixedTimeProvider(ObservedAt));
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        ObserveCurrentTarget(observationStore, executionContext);
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter
        {
            Result = new DocumentCacheWriterResult.DeterministicInvariantOrTargetFailure(
                DocumentCacheWriterInvariantFailureReason.TargetMappingMismatch,
                currentContentVersion: 91,
                candidateContentVersion: 91
            ),
        };
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(executionContext),
            materializer,
            writer,
            telemetry,
            projectionObservationSink: observationStore,
            timeProvider: new FixedTimeProvider(ObservedAt)
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle();
        writer.Requests.Should().ContainSingle();
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Failed));
        AssertTargetInvariantDiagnostic(
            observationStore.CurrentSnapshot.GetCurrentTarget(executionContext.TargetKey)!,
            nameof(DocumentCacheWriterInvariantFailureReason.TargetMappingMismatch)
        );
    }

    [Test]
    public async Task It_returns_relational_result_when_direct_fill_is_canceled_after_response_selection()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        using var cancellationSource = new CancellationTokenSource();
        var materializer = new RecordingMaterializer
        {
            OnMaterialize = request =>
            {
                cancellationSource.Cancel();
                request.CancellationToken.ThrowIfCancellationRequested();
            },
        };
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry,
            timeProvider: new FakeTimeProvider(ObservedAt),
            logger: logger
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult)),
            cancellationSource.Token
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.CallerCanceled));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.TimedOut));
        AssertSingleDirectFillDurationOutcome(telemetry, DocumentCacheReadTelemetryLabel.CallerCanceled);
        AssertDirectFillSkippedLog(
            logger.Entries.Should().ContainSingle().Subject,
            DocumentCacheReadTelemetryLabel.CallerCanceled
        );
    }

    [Test]
    public async Task It_records_caller_cancellation_when_query_direct_fill_is_canceled_between_candidates()
    {
        DocumentCacheReadAccelerationCandidate first = Candidate(documentId: 345, contentVersion: 91);
        DocumentCacheReadAccelerationCandidate second = Candidate(
            documentId: 346,
            contentVersion: 92,
            documentUuid: SecondDocumentUuid
        );
        var fallbackResult = new QueryResult.QuerySuccess(
            [
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
                new JsonObject { ["id"] = SecondDocumentUuid.Value.ToString() },
            ],
            2,
            HighestSelectedAnchor: 346
        );
        using var cancellationSource = new CancellationTokenSource();
        var materializationAttempts = 0;
        var materializer = new RecordingMaterializer
        {
            OnMaterialize = _ =>
            {
                materializationAttempts++;
                if (materializationAttempts == 1)
                {
                    cancellationSource.Cancel();
                }
            },
        };
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [first, second]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            telemetry,
            timeProvider: new FakeTimeProvider(ObservedAt)
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(
                _ => Task.FromResult<QueryResult>(fallbackResult),
                CandidatePage([first, second], totalCount: 2, highestSelectedDocumentId: 346)
            ),
            cancellationSource.Token
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Select(request => request.DocumentId).Should().Equal(345);
        writer.Requests.Select(request => request.DocumentId).Should().Equal(345);
        writer.Requests.Single().CancellationToken.IsCancellationRequested.Should().BeTrue();
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.CallerCanceled));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.TimedOut));
    }

    [Test]
    public async Task It_stops_query_direct_fill_when_timeout_budget_is_exhausted()
    {
        var fallbackResult = new QueryResult.QuerySuccess(
            [new JsonObject { ["id"] = DocumentUuid.Value.ToString() }],
            1,
            HighestSelectedAnchor: 345
        );
        var timeout = TimeSpan.FromMilliseconds(10);
        var fill = new PendingDirectFill();
        var materializer = new RecordingMaterializer { ResultFactory = fill.WaitAsync };
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        using var caller = new CancellationTokenSource();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                QueryResult = DocumentCacheReadLookupResult<QueryResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(ExecutionContext(directFillTimeout: timeout)),
            materializer,
            writer,
            telemetry,
            timeProvider: fill.Clock,
            logger: logger
        );

        Task<QueryResult> query = sut.QueryAsync(
            CreateQueryRequest(_ => Task.FromResult<QueryResult>(fallbackResult)),
            caller.Token
        );

        QueryResult result = await fill.ExpireAsync(query, timeout);

        caller.IsCancellationRequested.Should().BeFalse();
        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().ContainSingle();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.TimedOut));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.CallerCanceled));
        AssertSingleDirectFillDurationOutcome(telemetry, DocumentCacheReadTelemetryLabel.TimedOut);
        AssertDirectFillSkippedLog(
            logger.Entries.Should().ContainSingle().Subject,
            DocumentCacheReadTelemetryLabel.TimedOut
        );
    }

    [Test]
    public async Task It_returns_relational_result_when_direct_fill_timeout_exceeds_cancel_after_limit()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var logger = new CapturingLogger<DocumentCacheReadAccelerationCoordinator>();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(ExecutionContext(directFillTimeout: TimeSpan.FromMilliseconds(4_294_967_295D))),
            materializer,
            writer,
            telemetry,
            logger: logger
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(fallbackResult))
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry.Events.Should().Contain(("directFill", DocumentCacheReadTelemetryLabel.Failed));
        telemetry
            .DurationEvents.Should()
            .Contain(
                (DocumentCacheReadTelemetry.DirectFillDurationName, DocumentCacheReadTelemetryLabel.Failed)
            );
        AssertDirectFillWarningIsSanitized(
            logger.Entries.Should().ContainSingle().Subject,
            typeof(ArgumentOutOfRangeException),
            DocumentCacheReadTelemetryLabel.UnexpectedException
        );
    }

    [Test]
    public async Task It_skips_direct_fill_when_request_is_canceled_before_fill_starts()
    {
        var fallbackResult = new GetResult.GetSuccess(
            DocumentUuid,
            new JsonObject { ["id"] = DocumentUuid.Value.ToString() },
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        using var cancellationSource = new CancellationTokenSource();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var sut = CreateCoordinator(
            new RecordingLookupAdapter
            {
                GetByIdResult = DocumentCacheReadLookupResult<GetResult>.FallbackFromLookupOutcome(
                    DocumentCacheReadLookupOutcome.MissingCacheRow,
                    [Candidate()]
                ),
            },
            CreateRegistry(ExecutionContext()),
            materializer,
            writer
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ =>
            {
                cancellationSource.Cancel();
                return Task.FromResult<GetResult>(fallbackResult);
            }),
            cancellationSource.Token
        );

        result.Should().BeSameAs(fallbackResult);
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
    }

    /// <summary>
    /// The DocumentCache is materialized from, and keyed by, the parent database. A snapshot or read
    /// replica is a different database whose rows the parent's cache does not describe, and it carries
    /// its own dms.DocumentCache that a routed request must not read, compare against, or fill. Serving
    /// the parent's cache for a derivative request would hand one database's documents to a caller who
    /// asked for another's.
    /// </summary>
    [TestCase(EffectiveTargetKind.Snapshot)]
    [TestCase(EffectiveTargetKind.ReadReplica)]
    public async Task It_bypasses_the_cache_entirely_for_a_derivative_get_by_id(EffectiveTargetKind kind)
    {
        var lookupAdapter = new FailFastLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var relationalResult = new GetResult.GetSuccess(
            DocumentUuid,
            JsonNode.Parse("""{"id":"derivative-relational"}""")!,
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );

        // Read acceleration is enabled and the target resolves, so nothing but the derivative guard can
        // account for the bypass.
        DocumentCacheReadAccelerationCoordinator sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            readTelemetry: telemetry,
            dataStoreSelection: DerivativeSelection(kind)
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(relationalResult))
        );

        result.Should().BeSameAs(relationalResult, "the derivative's own rows are what was asked for");
        lookupAdapter.Invocations.Should().BeEmpty("no cache lookup may be attempted at all");
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty("the derivative's own cache must be left untouched");
        telemetry
            .Events.Should()
            .Contain(
                ("fallback", DocumentCacheReadAccelerationFallbackReason.DerivativeTargetSelected.ToString())
            );
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedDerivativeTarget));
        telemetry.Events.Should().NotContain(("directFill", DocumentCacheReadTelemetryLabel.Attempted));
    }

    [TestCase(EffectiveTargetKind.Snapshot)]
    [TestCase(EffectiveTargetKind.ReadReplica)]
    public async Task It_bypasses_the_cache_entirely_for_a_derivative_query(EffectiveTargetKind kind)
    {
        var lookupAdapter = new FailFastLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var relationalResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"derivative-relational"}""")!],
            1,
            HighestSelectedAnchor: 345
        );

        DocumentCacheReadAccelerationCoordinator sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            readTelemetry: telemetry,
            dataStoreSelection: DerivativeSelection(kind)
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ => Task.FromResult<QueryResult>(relationalResult))
        );

        result.Should().BeSameAs(relationalResult);
        lookupAdapter.Invocations.Should().BeEmpty();
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(
                ("fallback", DocumentCacheReadAccelerationFallbackReason.DerivativeTargetSelected.ToString())
            );
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedDerivativeTarget));
    }

    /// <summary>
    /// Target selection is fail-fast by design: every request pipeline that resolves a data store
    /// also selects an effective target before any database work, and the relational path refuses to
    /// read without one. A coordinator invoked without one is therefore a composition defect, and
    /// serving the parent's cache anyway would hide that defect behind a cache hit. The cache is
    /// bypassed instead, so the relational read surfaces whatever the missing selection really means.
    /// </summary>
    [Test]
    public async Task It_bypasses_the_cache_when_no_effective_target_was_selected_for_a_get_by_id()
    {
        var lookupAdapter = new FailFastLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var relationalResult = new GetResult.GetFailureNotExists();

        DataStoreSelection selection = new();
        selection.SetSelectedDataStore(SelectedDataStore());

        DocumentCacheReadAccelerationCoordinator sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            readTelemetry: telemetry,
            dataStoreSelection: selection
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(relationalResult))
        );

        result.Should().BeSameAs(relationalResult);
        lookupAdapter.Invocations.Should().BeEmpty("no cache lookup may be attempted at all");
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(
                (
                    "fallback",
                    DocumentCacheReadAccelerationFallbackReason.EffectiveTargetNotSelected.ToString()
                )
            );
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedEffectiveTargetNotSelected));
    }

    [Test]
    public async Task It_bypasses_the_cache_when_no_effective_target_was_selected_for_a_query()
    {
        var lookupAdapter = new FailFastLookupAdapter();
        var materializer = new RecordingMaterializer();
        var writer = new RecordingCacheWriter();
        var telemetry = new RecordingReadTelemetry();
        var relationalResult = new QueryResult.QuerySuccess(
            [JsonNode.Parse("""{"id":"relational"}""")!],
            1,
            HighestSelectedAnchor: 345
        );

        DataStoreSelection selection = new();
        selection.SetSelectedDataStore(SelectedDataStore());

        DocumentCacheReadAccelerationCoordinator sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            materializer,
            writer,
            readTelemetry: telemetry,
            dataStoreSelection: selection
        );

        QueryResult result = await sut.QueryAsync(
            CreateQueryRequest(_ => Task.FromResult<QueryResult>(relationalResult))
        );

        result.Should().BeSameAs(relationalResult);
        lookupAdapter.Invocations.Should().BeEmpty();
        materializer.Requests.Should().BeEmpty();
        writer.Requests.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(
                (
                    "fallback",
                    DocumentCacheReadAccelerationFallbackReason.EffectiveTargetNotSelected.ToString()
                )
            );
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedEffectiveTargetNotSelected));
    }

    /// <summary>
    /// The guard turns away derivatives, not routing itself. A request that selected the parent still
    /// reaches the cache exactly as it did before this bypass existed.
    /// </summary>
    [Test]
    public async Task It_still_serves_the_cache_when_the_selected_target_is_the_primary()
    {
        var cachedResult = new GetResult.GetSuccess(
            DocumentUuid,
            JsonNode.Parse("""{"id":"cached"}""")!,
            new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedTraceId: null
        );
        var lookupAdapter = new RecordingLookupAdapter
        {
            GetByIdResult = DocumentCacheReadLookupResult<GetResult>.Hit(cachedResult),
        };
        DataStoreSelection selection = new();
        DataStore parent = SelectedDataStore();
        selection.SetSelectedDataStore(parent);
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary(parent.ConnectionString!));

        DocumentCacheReadAccelerationCoordinator sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            dataStoreSelection: selection
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(new GetResult.GetFailureNotExists()))
        );

        result.Should().BeSameAs(cachedResult);
        lookupAdapter.GetByIdAttempts.Should().Be(1);
    }

    /// <summary>
    /// The target-signature check compares the database this request will read, not the parent. The
    /// derivative guard makes that distinction unreachable for a derivative, so this arranges the only
    /// other way the two can differ - a Primary effective target whose string is not the parent's - to
    /// state the rule at this seam independently of the guard.
    /// </summary>
    [Test]
    public async Task It_bypasses_the_cache_when_the_registry_target_is_not_the_database_being_read()
    {
        var lookupAdapter = new FailFastLookupAdapter();
        var telemetry = new RecordingReadTelemetry();
        var relationalResult = new GetResult.GetFailureNotExists();

        DataStoreSelection selection = new();
        selection.SetSelectedDataStore(SelectedDataStore());
        selection.SetEffectiveTarget(EffectiveDataStoreTarget.Primary("Host=somewhere-else"));

        // The registry's execution context carries the parent's connection string, which the old
        // comparison would have accepted.
        DocumentCacheReadAccelerationCoordinator sut = CreateCoordinator(
            lookupAdapter,
            CreateRegistry(ExecutionContext()),
            readTelemetry: telemetry,
            dataStoreSelection: selection
        );

        GetResult result = await sut.GetByIdAsync(
            CreateGetByIdRequest(_ => Task.FromResult<GetResult>(relationalResult))
        );

        result.Should().BeSameAs(relationalResult);
        lookupAdapter.Invocations.Should().BeEmpty();
        telemetry
            .Events.Should()
            .Contain(("directFill", DocumentCacheReadTelemetryLabel.SkippedTargetMismatch));
    }

    /// <summary>
    /// A parent selection with a derivative effective target, for a coordinator whose registry and
    /// settings would otherwise let the cache serve the request.
    /// </summary>
    private static DataStoreSelection DerivativeSelection(EffectiveTargetKind kind)
    {
        DataStoreSelection selection = new();
        selection.SetSelectedDataStore(SelectedDataStore());
        selection.SetEffectiveTarget(new EffectiveDataStoreTarget(kind, "Host=derivative"));

        return selection;
    }

    /// <summary>
    /// Fails the test if the cache is consulted at all. Recording an attempt and asserting it is zero
    /// would pass just as well; throwing here also names the path that reached it.
    /// </summary>
    private sealed class FailFastLookupAdapter : IDocumentCacheReadLookupAdapter
    {
        private readonly List<string> _invocations = [];

        public IReadOnlyList<string> Invocations => _invocations;

        public Task<DocumentCacheReadLookupResult<GetResult>> TryGetByIdAsync(
            DocumentCacheReadAccelerationGetByIdRequest request,
            DocumentCacheReadAccelerationGetByIdSelectionResult.Candidate candidateSelection,
            DocumentCacheTargetExecutionContext targetContext,
            CancellationToken cancellationToken = default
        )
        {
            _invocations.Add(nameof(TryGetByIdAsync));
            throw new InvalidOperationException(
                "The DocumentCache must not be consulted for a derivative target."
            );
        }

        public Task<DocumentCacheReadLookupResult<QueryResult>> TryQueryAsync(
            DocumentCacheReadAccelerationQueryRequest request,
            DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage candidateSelection,
            DocumentCacheTargetExecutionContext targetContext,
            CancellationToken cancellationToken = default
        )
        {
            _invocations.Add(nameof(TryQueryAsync));
            throw new InvalidOperationException(
                "The DocumentCache must not be consulted for a derivative target."
            );
        }
    }

    private static DocumentCacheReadAccelerationCoordinator CreateCoordinator(
        IDocumentCacheReadLookupAdapter lookupAdapter,
        IDocumentCacheTargetRegistry registry,
        IDocumentCacheMaterializer? materializer = null,
        IDocumentCacheWriter? cacheWriter = null,
        IDocumentCacheReadTelemetry? readTelemetry = null,
        bool selectDataStore = true,
        IDocumentCacheProjectionTargetDiagnosticSink? projectionObservationSink = null,
        TimeProvider? timeProvider = null,
        DataStore? selectedDataStore = null,
        IDataStoreSelection? dataStoreSelection = null,
        ILogger<DocumentCacheReadAccelerationCoordinator>? logger = null
    )
    {
        IDataStoreSelection requestDataStoreSelection = dataStoreSelection ?? CreateDataStoreSelection();

        return new DocumentCacheReadAccelerationCoordinator(
            requestDataStoreSelection,
            registry,
            lookupAdapter,
            materializer ?? new RecordingMaterializer(),
            cacheWriter ?? new RecordingCacheWriter(),
            readTelemetry ?? NoOpDocumentCacheReadTelemetry.Instance,
            projectionObservationSink
                ?? new DocumentCacheProjectionObservationStore(timeProvider ?? TimeProvider.System),
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<DocumentCacheReadAccelerationCoordinator>.Instance
        );

        IDataStoreSelection CreateDataStoreSelection()
        {
            DataStoreSelection defaultDataStoreSelection = new();
            if (selectDataStore)
            {
                // Both phases, matching the request pipelines: the resolver records the parent, then
                // target selection records the effective Primary the coordinator requires.
                DataStore parent = selectedDataStore ?? SelectedDataStore();
                defaultDataStoreSelection.SetSelectedDataStore(parent);
                defaultDataStoreSelection.SetEffectiveTarget(
                    EffectiveDataStoreTarget.Primary(parent.ConnectionString!)
                );
            }

            return defaultDataStoreSelection;
        }
    }

    private static void CreateCoordinatorWithNullDependency(string dependencyName)
    {
        DataStoreSelection dataStoreSelection = new();
        dataStoreSelection.SetSelectedDataStore(SelectedDataStore());
        IDocumentCacheTargetRegistry targetRegistry = CreateRegistry(ExecutionContext());
        var lookupAdapter = new RecordingLookupAdapter();
        var materializer = new RecordingMaterializer();
        var cacheWriter = new RecordingCacheWriter();
        IDocumentCacheReadTelemetry readTelemetry = NoOpDocumentCacheReadTelemetry.Instance;
        IDocumentCacheProjectionTargetDiagnosticSink targetDiagnosticSink =
            new DocumentCacheProjectionObservationStore(new FixedTimeProvider(ObservedAt));
        TimeProvider timeProvider = TimeProvider.System;
        ILogger<DocumentCacheReadAccelerationCoordinator> logger =
            NullLogger<DocumentCacheReadAccelerationCoordinator>.Instance;

        _ = new DocumentCacheReadAccelerationCoordinator(
            dependencyName == "dataStoreSelection" ? null! : dataStoreSelection,
            dependencyName == "targetRegistry" ? null! : targetRegistry,
            dependencyName == "lookupAdapter" ? null! : lookupAdapter,
            dependencyName == "materializer" ? null! : materializer,
            dependencyName == "cacheWriter" ? null! : cacheWriter,
            dependencyName == "readTelemetry" ? null! : readTelemetry,
            dependencyName == "targetDiagnosticSink" ? null! : targetDiagnosticSink,
            dependencyName == "timeProvider" ? null! : timeProvider,
            dependencyName == "logger" ? null! : logger
        );
    }

    private static DataStore SelectedDataStore(
        RelationalProviderToken? providerToken = null,
        string connectionString = "Host=localhost"
    ) =>
        new(
            TargetKey.DataStoreId,
            providerToken == RelationalProviderToken.SqlServer ? "sqlserver" : "postgresql",
            "Primary",
            connectionString,
            [],
            providerToken ?? RelationalProviderToken.Postgresql,
            RelationalProviderMetadataStatus.Supported
        );

    private static void ObserveCurrentTarget(
        DocumentCacheProjectionObservationStore observationStore,
        DocumentCacheTargetExecutionContext executionContext
    )
    {
        observationStore.ObserveTarget(
            new DocumentCacheProjectionTargetHealthSnapshot(
                executionContext.TargetKey,
                executionContext.Generation,
                executionContext.EffectiveSettings.ProjectorPageSize,
                ObservedAt,
                providerToken: executionContext.ProviderToken,
                physicalSourceFingerprint: executionContext.PhysicalSourceFingerprint,
                lifecycleFence: DocumentCacheProjectionLifecycleFenceSnapshotFactory.FromLifecycle(
                    executionContext.Lifecycle,
                    ObservedAt
                )
            )
        );
    }

    private static DocumentCacheMaterializerFailureMetadata FailureMetadata(long documentId) =>
        new(
            new DocumentCacheProjectionTargetKey(TargetKey.TenantKey, new DataStoreId(TargetKey.DataStoreId)),
            MappingSet.Key,
            DocumentCacheMaterializationPurpose.DirectFill,
            documentId
        )
        {
            ResourceKeyId = 1,
            ProjectName = Resource.ProjectName,
            ResourceName = Resource.ResourceName,
            ResourceVersion = "1.0",
        };

    private static void AssertTargetInvariantDiagnostic(
        DocumentCacheProjectionTargetHealthSnapshot health,
        string expectedReason
    )
    {
        DocumentCacheTargetDiagnostic diagnostic = health.TargetDiagnostics.Should().ContainSingle().Subject;
        diagnostic.Category.Should().Be(DocumentCacheTargetDiagnosticCategory.DeterministicInvariantFailure);
        diagnostic.Message.Should().Contain(expectedReason);
        diagnostic.Message.Should().NotContain(DocumentUuid.Value.ToString());
        diagnostic.Message.Should().NotContain(SecondDocumentUuid.Value.ToString());
        diagnostic.Message.Should().NotContain("DocumentId");
        diagnostic.Message.Should().NotContain("DocumentJson");
        diagnostic.Message.Should().NotContain("Host=localhost");
        health.FailureDiagnostics.DocumentIds.Should().BeEmpty();
    }

    private static void AssertDirectFillWarningIsSanitized(
        CapturedLogEntry logEntry,
        Type exceptionType,
        string expectedFailureReason
    )
    {
        logEntry.Level.Should().Be(LogLevel.Warning);
        logEntry.Exception.Should().BeNull();
        logEntry.Message.Should().Contain(exceptionType.Name);
        logEntry.Message.Should().Contain(expectedFailureReason);
        logEntry.Message.Should().NotContain(DocumentUuid.Value.ToString());
        logEntry.Message.Should().NotContain("DocumentId");
        logEntry.Message.Should().NotContain("DocumentJson");
        logEntry.Message.Should().NotContain("Host=localhost");
    }

    private static void AssertSingleDirectFillDurationOutcome(
        RecordingReadTelemetry telemetry,
        string expectedOutcome
    ) =>
        telemetry
            .DurationEvents.Where(durationEvent =>
                durationEvent.Metric == DocumentCacheReadTelemetry.DirectFillDurationName
            )
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(expectedOutcome);

    private static void AssertDirectFillSkippedLog(CapturedLogEntry logEntry, string expectedReason)
    {
        logEntry.Level.Should().Be(LogLevel.Debug);
        logEntry.Exception.Should().BeNull();
        logEntry.Message.Should().Contain(expectedReason);
        logEntry.Message.Should().NotContain(DocumentUuid.Value.ToString());
        logEntry.Message.Should().NotContain("DocumentId");
        logEntry.Message.Should().NotContain("DocumentJson");
        logEntry.Message.Should().NotContain("Host=localhost");
    }

    private static DocumentCacheReadAccelerationGetByIdRequest CreateGetByIdRequest(
        Func<CancellationToken, Task<GetResult>> fallback,
        Func<
            CancellationToken,
            Task<DocumentCacheReadAccelerationGetByIdSelectionResult>
        >? selectAuthorizedCandidate = null,
        string? tenantKey = null
    )
    {
        selectAuthorizedCandidate ??= _ =>
            Task.FromResult<DocumentCacheReadAccelerationGetByIdSelectionResult>(
                new DocumentCacheReadAccelerationGetByIdSelectionResult.Candidate(Candidate(), fallback)
            );

        return new DocumentCacheReadAccelerationGetByIdRequest(
            tenantKey ?? TargetKey.TenantKey,
            MappingSet,
            Resource,
            DocumentUuid,
            DocumentCacheReadAccelerationResourceKind.Resource,
            fallback,
            selectAuthorizedCandidate
        );
    }

    private static DocumentCacheReadAccelerationQueryRequest CreateQueryRequest(
        Func<CancellationToken, Task<QueryResult>> fallback,
        DocumentCacheReadAccelerationCandidatePage? candidatePage = null,
        Func<
            CancellationToken,
            Task<DocumentCacheReadAccelerationQuerySelectionResult>
        >? selectAuthorizedCandidatePage = null,
        string? tenantKey = null
    )
    {
        candidatePage ??= CandidatePage();
        selectAuthorizedCandidatePage ??= _ =>
            Task.FromResult<DocumentCacheReadAccelerationQuerySelectionResult>(
                new DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage(candidatePage, fallback)
            );

        return new DocumentCacheReadAccelerationQueryRequest(
            tenantKey ?? TargetKey.TenantKey,
            MappingSet,
            Resource,
            DocumentCacheReadAccelerationResourceKind.Resource,
            fallback,
            selectAuthorizedCandidatePage
        );
    }

    private static DocumentCacheReadAccelerationCandidate Candidate(
        long documentId = 345,
        long contentVersion = 91,
        DocumentUuid? documentUuid = null
    ) =>
        new(
            documentId,
            documentUuid ?? DocumentUuid,
            ResourceKeyId: 1,
            ContentVersion: contentVersion,
            ContentLastModifiedAt: ObservedAt
        );

    private static DocumentCacheReadAccelerationCandidatePage CandidatePage(
        IReadOnlyList<DocumentCacheReadAccelerationCandidate>? candidates = null,
        long? totalCount = 1,
        long? highestSelectedDocumentId = null,
        bool? includesTotalCount = null
    ) =>
        new(
            candidates ?? [Candidate()],
            totalCount,
            highestSelectedDocumentId,
            includesTotalCount ?? (totalCount is not null)
        );

    private static IEnumerable<DocumentCacheReadLookupOutcome> FencedLookupOutcomesExceptRebuilding()
    {
        yield return DocumentCacheReadLookupOutcome.LifecycleDisabled;
        yield return DocumentCacheReadLookupOutcome.LifecycleResetting;
        yield return DocumentCacheReadLookupOutcome.CacheAheadRecoveryRequired;
        yield return DocumentCacheReadLookupOutcome.MissingLifecycleState;
        yield return DocumentCacheReadLookupOutcome.InvalidLifecycleState;
        yield return DocumentCacheReadLookupOutcome.ProjectionTargetIneligible;
        yield return DocumentCacheReadLookupOutcome.ProviderPrerequisiteIneligible;
    }

    private static IEnumerable<DocumentCacheReadLookupOutcome> NonRebuildingRawLookupOutcomesThatSkipDirectFill()
    {
        foreach (DocumentCacheReadLookupOutcome outcome in FencedLookupOutcomesExceptRebuilding())
        {
            yield return outcome;
        }

        yield return DocumentCacheReadLookupOutcome.CacheUnavailable;
        yield return DocumentCacheReadLookupOutcome.DeterministicInvariantFailure;
    }

    public enum TargetResolutionFallbackScenario
    {
        SelectedDataStoreUnavailable,
        UnresolvedTarget,
        InvalidTargetKey,
        TargetRegistryUnavailable,
        TargetReadAccelerationDisabled,
    }

    private static IEnumerable<TestCaseData> TargetResolutionDirectFillSkipCases()
    {
        yield return new TestCaseData(
            TargetResolutionFallbackScenario.SelectedDataStoreUnavailable,
            nameof(DocumentCacheReadAccelerationFallbackReason.SelectedDataStoreUnavailable),
            DocumentCacheReadTelemetryLabel.SkippedSelectedDataStoreUnavailable
        );
        yield return new TestCaseData(
            TargetResolutionFallbackScenario.UnresolvedTarget,
            nameof(DocumentCacheReadAccelerationFallbackReason.UnresolvedTarget),
            DocumentCacheReadTelemetryLabel.SkippedUnresolvedTarget
        );
        yield return new TestCaseData(
            TargetResolutionFallbackScenario.InvalidTargetKey,
            nameof(DocumentCacheReadAccelerationFallbackReason.InvalidTargetKey),
            DocumentCacheReadTelemetryLabel.SkippedInvalidTargetKey
        );
        yield return new TestCaseData(
            TargetResolutionFallbackScenario.TargetRegistryUnavailable,
            nameof(DocumentCacheReadAccelerationFallbackReason.UnresolvedTarget),
            DocumentCacheReadTelemetryLabel.SkippedTargetRegistryUnavailable
        );
        yield return new TestCaseData(
            TargetResolutionFallbackScenario.TargetReadAccelerationDisabled,
            nameof(DocumentCacheReadAccelerationFallbackReason.ReadAccelerationDisabled),
            DocumentCacheReadTelemetryLabel.SkippedTargetReadAccelerationDisabled
        );
    }

    private static DocumentCacheReadAccelerationCoordinator CreateCoordinatorForTargetResolutionScenario(
        TargetResolutionFallbackScenario scenario,
        RecordingLookupAdapter lookupAdapter,
        RecordingMaterializer materializer,
        RecordingCacheWriter writer,
        RecordingReadTelemetry telemetry
    ) =>
        CreateCoordinator(
            lookupAdapter,
            RegistryForTargetResolutionScenario(scenario),
            materializer,
            writer,
            readTelemetry: telemetry,
            selectDataStore: scenario != TargetResolutionFallbackScenario.SelectedDataStoreUnavailable
        );

    private static IDocumentCacheTargetRegistry RegistryForTargetResolutionScenario(
        TargetResolutionFallbackScenario scenario
    ) =>
        scenario switch
        {
            TargetResolutionFallbackScenario.UnresolvedTarget => CreateConfiguredOnlyRegistry(),
            TargetResolutionFallbackScenario.TargetRegistryUnavailable => CreateRegistry(),
            TargetResolutionFallbackScenario.TargetReadAccelerationDisabled => CreateRegistry(
                ExecutionContext(readAccelerationEnabled: false)
            ),
            _ => CreateRegistry(ExecutionContext()),
        };

    private static string? TenantKeyForTargetResolutionScenario(TargetResolutionFallbackScenario scenario) =>
        scenario == TargetResolutionFallbackScenario.InvalidTargetKey ? " TenantA" : null;

    private static StaticTargetRegistry CreateRegistry(
        DocumentCacheTargetExecutionContext? executionContext = null
    )
    {
        DocumentCacheTargetRuntimeSnapshot runtimeSnapshot = executionContext is null
            ? new DocumentCacheTargetRuntimeSnapshot([], ObservedAt)
            : new DocumentCacheTargetRuntimeSnapshot([executionContext], ObservedAt);

        DocumentCacheTargetRegistrySnapshot snapshot = executionContext is null
            ? new DocumentCacheTargetRegistrySnapshot([], ObservedAt)
            : new DocumentCacheTargetRegistrySnapshot(
                [
                    DocumentCacheTargetObservation.ResolvedEligible(
                        executionContext.TargetKey,
                        executionContext.EffectiveSettings,
                        executionContext.Generation,
                        executionContext.ProviderToken,
                        executionContext.PhysicalSourceFingerprint,
                        executionContext.Lifecycle,
                        executionContext.Inventory,
                        executionContext.EnqueueTrigger,
                        executionContext.SqlServerPrerequisites
                    ),
                ],
                ObservedAt
            );

        return new StaticTargetRegistry(snapshot, runtimeSnapshot);
    }

    private static StaticTargetRegistry CreateConfiguredOnlyRegistry()
    {
        DocumentCacheTargetExecutionContext executionContext = ExecutionContext();
        DocumentCacheTargetRegistrySnapshot snapshot = new(
            [DocumentCacheTargetObservation.Configured(TargetKey, executionContext.EffectiveSettings)],
            ObservedAt
        );
        DocumentCacheTargetRuntimeSnapshot runtimeSnapshot = new([], ObservedAt);

        return new StaticTargetRegistry(snapshot, runtimeSnapshot);
    }

    private static DocumentCacheTargetExecutionContext ExecutionContext(
        DocumentCacheLifecycleState lifecycleState = DocumentCacheLifecycleState.Tracking,
        bool cacheAheadRecoveryRequired = false,
        TimeSpan? directFillTimeout = null,
        bool readAccelerationEnabled = true
    ) =>
        new(
            TargetKey,
            new DocumentCacheTargetContextGeneration(1),
            new DocumentCacheTargetEffectiveSettings(
                readAccelerationEnabled,
                directFillTimeout: directFillTimeout ?? TimeSpan.FromMilliseconds(250),
                projectorPollInterval: TimeSpan.FromSeconds(5),
                projectorPageSize: 3,
                projectorMaxConcurrentTargets: 2,
                projectorFailureBackoff: TimeSpan.FromSeconds(10),
                projectorBaselineHighWaterMark: 1000,
                administrationWorkflowTimeout: TimeSpan.FromHours(24)
            ),
            new DocumentCacheTargetDataStoreMetadata(TargetKey.DataStoreId, "postgresql"),
            new DocumentCacheTargetConnectionInput(RelationalProviderToken.Postgresql, "Host=localhost"),
            Fingerprint,
            new DocumentCacheLifecycleObservation(lifecycleState, cacheAheadRecoveryRequired),
            new DocumentCacheInventoryValidationResult(
                DocumentCacheInventoryStatus.Satisfied,
                "Inventory satisfied."
            ),
            new DocumentCacheEnqueueTriggerValidationResult(
                DocumentCacheEnqueueTriggerStatus.Satisfied,
                "Enqueue trigger satisfied."
            ),
            DocumentCacheSqlServerPrerequisiteDetails.NotApplicable()
        );

    private sealed class RecordingLookupAdapter : IDocumentCacheReadLookupAdapter
    {
        public int GetByIdAttempts { get; private set; }

        public int QueryAttempts { get; private set; }

        public DocumentCacheTargetExecutionContext? LastGetByIdTargetContext { get; private set; }

        public DocumentCacheTargetExecutionContext? LastQueryTargetContext { get; private set; }

        public CancellationToken LastGetByIdCancellationToken { get; private set; }

        public CancellationToken LastQueryCancellationToken { get; private set; }

        public DocumentCacheReadAccelerationGetByIdRequest? LastGetByIdRequest { get; private set; }

        public DocumentCacheReadAccelerationQueryRequest? LastQueryRequest { get; private set; }

        public DocumentCacheReadAccelerationGetByIdSelectionResult.Candidate? LastGetByIdCandidateSelection
        {
            get;
            private set;
        }

        public DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage? LastQueryCandidateSelection
        {
            get;
            private set;
        }

        public DocumentCacheReadLookupResult<GetResult> GetByIdResult { get; init; } =
            DocumentCacheReadLookupResult<GetResult>.Fallback();

        public DocumentCacheReadLookupResult<QueryResult> QueryResult { get; init; } =
            DocumentCacheReadLookupResult<QueryResult>.Fallback();

        public Exception? ExceptionToThrow { get; init; }

        public Task<DocumentCacheReadLookupResult<GetResult>> TryGetByIdAsync(
            DocumentCacheReadAccelerationGetByIdRequest request,
            DocumentCacheReadAccelerationGetByIdSelectionResult.Candidate candidateSelection,
            DocumentCacheTargetExecutionContext targetContext,
            CancellationToken cancellationToken = default
        )
        {
            GetByIdAttempts++;
            LastGetByIdTargetContext = targetContext;
            LastGetByIdCancellationToken = cancellationToken;
            LastGetByIdRequest = request;
            LastGetByIdCandidateSelection = candidateSelection;
            if (ExceptionToThrow is not null)
            {
                return Task.FromException<DocumentCacheReadLookupResult<GetResult>>(ExceptionToThrow);
            }

            return Task.FromResult(GetByIdResult);
        }

        public Task<DocumentCacheReadLookupResult<QueryResult>> TryQueryAsync(
            DocumentCacheReadAccelerationQueryRequest request,
            DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage candidateSelection,
            DocumentCacheTargetExecutionContext targetContext,
            CancellationToken cancellationToken = default
        )
        {
            QueryAttempts++;
            LastQueryTargetContext = targetContext;
            LastQueryCancellationToken = cancellationToken;
            LastQueryRequest = request;
            LastQueryCandidateSelection = candidateSelection;
            if (ExceptionToThrow is not null)
            {
                return Task.FromException<DocumentCacheReadLookupResult<QueryResult>>(ExceptionToThrow);
            }

            return Task.FromResult(QueryResult);
        }
    }

    private sealed class PendingDirectFill
    {
        private readonly TaskCompletionSource<CancellationToken> _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public FakeTimeProvider Clock { get; } = new(ObservedAt);

        public async Task<DocumentCacheMaterializationResult?> WaitAsync(
            DocumentCacheMaterializationRequest request
        )
        {
            Task pending = _release.Task.WaitAsync(request.CancellationToken);
            _started.SetResult(request.CancellationToken);
            await pending;
            return null;
        }

        public async Task<QueryResult> ExpireAsync(Task<QueryResult> query, TimeSpan timeout)
        {
            // The real-time guard only fails a hung test. Fake time drives the shared query budget.
            var guard = TimeSpan.FromSeconds(5);
            try
            {
                CancellationToken token = await _started.Task.WaitAsync(guard);
                TimeSpan remaining = ObservedAt + timeout - Clock.GetUtcNow();
                Clock.Advance(remaining - TimeSpan.FromTicks(1));
                token.IsCancellationRequested.Should().BeFalse();
                query.IsCompleted.Should().BeFalse();

                Clock.Advance(TimeSpan.FromTicks(1));
                token.IsCancellationRequested.Should().BeTrue();
                return await query.WaitAsync(guard);
            }
            finally
            {
                _release.TrySetResult();
            }
        }
    }

    private sealed class RecordingMaterializer : IDocumentCacheMaterializer
    {
        public delegate Task<DocumentCacheMaterializationResult?> MaterializationResultFactory(
            DocumentCacheMaterializationRequest request
        );

        public List<DocumentCacheMaterializationRequest> Requests { get; } = [];

        public Exception? ExceptionToThrow { get; init; }

        public Action<DocumentCacheMaterializationRequest>? OnMaterialize { get; init; }

        public MaterializationResultFactory? ResultFactory { get; init; }

        public async Task<DocumentCacheMaterializationResult> MaterializeAsync(
            DocumentCacheMaterializationRequest request
        )
        {
            Requests.Add(request);
            OnMaterialize?.Invoke(request);

            if (ResultFactory is not null)
            {
                DocumentCacheMaterializationResult? result = await ResultFactory(request)
                    .ConfigureAwait(false);
                if (result is not null)
                {
                    return result;
                }
            }

            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return new DocumentCacheMaterializationResult.Success(MaterializedCandidate(request));
        }

        private static DocumentCacheMaterializationCandidate MaterializedCandidate(
            DocumentCacheMaterializationRequest request
        ) =>
            new(
                request.DocumentId,
                DocumentUuid,
                Resource.ProjectName,
                Resource.ResourceName,
                "1.0",
                request.SelectedRequiredContentVersion ?? 91,
                ObservedAt,
                new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero),
                $"stream-{request.DocumentId}",
                new JsonObject { ["id"] = DocumentUuid.Value.ToString() }
            );
    }

    private sealed class RecordingCacheWriter : IDocumentCacheWriter
    {
        public List<DocumentCacheWriterRequest> Requests { get; } = [];

        public Exception? ExceptionToThrow { get; init; }

        public DocumentCacheWriterResult? Result { get; init; }

        public Task<DocumentCacheWriterResult> WriteAsync(DocumentCacheWriterRequest request)
        {
            Requests.Add(request);
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return Task.FromResult<DocumentCacheWriterResult>(
                Result
                    ?? new DocumentCacheWriterResult.CandidateWrittenAcknowledged(
                        request.Candidate!,
                        request.Candidate!.ContentVersion
                    )
            );
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingReadTelemetry : IDocumentCacheReadTelemetry
    {
        public List<(string Metric, string Outcome)> Events { get; } = [];

        public List<(string Metric, string Outcome)> DurationEvents { get; } = [];

        public void RecordAttempt(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("attempt", context.Outcome));

        public void RecordHit(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("hit", context.Outcome));

        public void RecordPageHit(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("pageHit", context.Outcome));

        public void RecordMiss(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("miss", context.Outcome));

        public void RecordFallback(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("fallback", context.Outcome));

        public void RecordCacheUnavailable(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("cacheUnavailable", context.Outcome));

        public void RecordAdapterAcquisitionFailure(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("adapterAcquisitionFailure", context.Outcome));

        public void RecordUnexpectedException(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("unexpectedException", context.Outcome));

        public void RecordDirectFill(DocumentCacheReadTelemetryContext context) =>
            Events.Add(("directFill", context.Outcome));

        public void RecordCacheLookupDuration(DocumentCacheReadTelemetryContext context, TimeSpan duration) =>
            DurationEvents.Add((DocumentCacheReadTelemetry.CacheLookupDurationName, context.Outcome));

        public void RecordDirectFillDuration(DocumentCacheReadTelemetryContext context, TimeSpan duration) =>
            DurationEvents.Add((DocumentCacheReadTelemetry.DirectFillDurationName, context.Outcome));
    }

    private sealed record CapturedLogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<CapturedLogEntry> Entries { get; } = [];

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
            Entries.Add(new CapturedLogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class StaticTargetRegistry(
        DocumentCacheTargetRegistrySnapshot snapshot,
        DocumentCacheTargetRuntimeSnapshot runtimeSnapshot
    ) : IDocumentCacheTargetRegistry
    {
        public int CurrentSnapshotAccesses { get; private set; }

        public int CurrentRuntimeSnapshotAccesses { get; private set; }

        public DocumentCacheTargetRegistrySnapshot CurrentSnapshot
        {
            get
            {
                CurrentSnapshotAccesses++;
                return snapshot;
            }
        }

        public DocumentCacheTargetRuntimeSnapshot CurrentRuntimeSnapshot
        {
            get
            {
                CurrentRuntimeSnapshotAccesses++;
                return runtimeSnapshot;
            }
        }

        public Task<DocumentCacheTargetRegistrySnapshot> RefreshAsync(
            DocumentCacheTargetRefreshReason reason,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(snapshot);
    }
}
