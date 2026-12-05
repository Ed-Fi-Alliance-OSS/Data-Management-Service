// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.Etag;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.DocumentCache;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.External.Security;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
[Parallelizable]
[Category("DocumentCacheEnqueueTelemetry")]
public class Given_DescriptorWriteHandler_DocumentCacheEnqueueTelemetry
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 8, 17, 16, 0, 0, TimeSpan.Zero);
    private static readonly QualifiedResourceName DescriptorResource = new("Ed-Fi", "SchoolTypeDescriptor");
    private static readonly DocumentCacheTargetKey TargetKey = DocumentCacheTargetKey.Create("Tenant-A", 99);

    [Test]
    public async Task It_records_descriptor_insert_success_after_the_enqueue_enabled_transaction_commits()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService
        {
            PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid),
        };
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(42L)]);
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);

        var result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
            CreatePostRequest(CreateMappingSet(SqlDialect.Pgsql), documentUuid)
        );

        result.Should().BeOfType<UpsertResult.InsertSuccess>();
        sessionFactory.Session.CommitCallCount.Should().Be(1);
        CanonicalWriteContext canonicalWriteContext = sessionFactory
            .ObservedContexts.Should()
            .ContainSingle()
            .Which;
        canonicalWriteContext.Resource.Should().Be(DescriptorResource);
        canonicalWriteContext.Operation.Should().Be(CanonicalWriteOperation.Post);
        canonicalWriteContext.MappingSet.Key.Dialect.Should().Be(SqlDialect.Pgsql);
        canonicalWriteContext.TargetKey.Should().Be(TargetKey);
        sessionFactory.Session.CanonicalWriteKind.Should().Be(CanonicalWriteKind.Applied);
        telemetry.Successes.Should().ContainSingle();
        telemetry.Successes[0].CommitCallCountAtRecord.Should().Be(1);
        telemetry.Successes[0].Context.TargetKey.Should().Be(TargetKey);
        telemetry.Successes[0].Context.ProviderToken.Should().Be(RelationalProviderToken.Postgresql);
        telemetry
            .Successes[0]
            .Context.CanonicalOperation.Should()
            .Be(DocumentCacheEnqueueTelemetryCanonicalOperation.Insert);
        telemetry
            .Successes[0]
            .Context.ResourceKind.Should()
            .Be(DocumentCacheEnqueueTelemetryResourceKind.Descriptor);
        telemetry.Failures.Should().BeEmpty();
    }

    [Test]
    public async Task It_records_descriptor_insert_success_for_committed_already_satisfied_enqueue_outcome()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService
        {
            PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid),
        };
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreateContentVersionResultSet(42L, DocumentCacheEnqueueOutcome.AlreadySatisfied),
        ]);
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);

        await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
            CreatePostRequest(CreateMappingSet(SqlDialect.Pgsql), documentUuid)
        );

        sessionFactory.Session.CommitCallCount.Should().Be(1);
        telemetry.Successes.Should().ContainSingle();
        telemetry.Successes[0].CommitCallCountAtRecord.Should().Be(1);
        telemetry.Successes[0].Context.TargetKey.Should().Be(TargetKey);
    }

    [Test]
    public async Task It_does_not_record_descriptor_insert_success_when_registry_is_enabled_but_transaction_reports_no_work()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService
        {
            PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid),
        };
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreateContentVersionResultSet(42L, DocumentCacheEnqueueOutcome.NoWorkQueued),
        ]);
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);

        var result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
            CreatePostRequest(CreateMappingSet(SqlDialect.Pgsql), documentUuid)
        );

        result.Should().BeOfType<UpsertResult.InsertSuccess>();
        sessionFactory.Session.CommitCallCount.Should().Be(1);
        telemetry.Successes.Should().BeEmpty();
        telemetry.Failures.Should().BeEmpty();
    }

    [TestCase(DescriptorWritePath.PostAsUpdate)]
    [TestCase(DescriptorWritePath.PutUpdate)]
    public async Task It_records_descriptor_update_success_after_the_enqueue_enabled_transaction_commits(
        DescriptorWritePath writePath
    )
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreatePersistedDescriptorResultSet(description: "Previous Description"),
        ]);
        sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);

        if (writePath == DescriptorWritePath.PostAsUpdate)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );

            await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else
        {
            targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );

            await sut.HandlePutAsync(
                CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
            );
        }

        sessionFactory.Session.CommitCallCount.Should().Be(1);
        telemetry.Successes.Should().ContainSingle();
        telemetry.Successes[0].CommitCallCountAtRecord.Should().Be(1);
        telemetry
            .Successes[0]
            .Context.CanonicalOperation.Should()
            .Be(DocumentCacheEnqueueTelemetryCanonicalOperation.Update);
        telemetry
            .Successes[0]
            .Context.ResourceKind.Should()
            .Be(DocumentCacheEnqueueTelemetryResourceKind.Descriptor);
        telemetry.Successes[0].Context.TargetKey.Should().Be(TargetKey);
        telemetry.Failures.Should().BeEmpty();
    }

    [TestCase(DescriptorWritePath.PostInsert, typeof(UpsertResult.InsertSuccess))]
    [TestCase(DescriptorWritePath.PostAsUpdate, typeof(UpsertResult.UpdateSuccess))]
    [TestCase(DescriptorWritePath.PutUpdate, typeof(UpdateResult.UpdateSuccess))]
    public async Task It_preserves_the_committed_descriptor_result_when_enqueue_success_telemetry_throws(
        DescriptorWritePath writePath,
        Type expectedResultType
    )
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        IDocumentCacheEnqueueTelemetry telemetry = A.Fake<IDocumentCacheEnqueueTelemetry>();
        A.CallTo(() => telemetry.RecordSuccess(A<DocumentCacheEnqueueTelemetryContext>._))
            .Throws(new InvalidOperationException("telemetry sink failed"));
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);

        object result;
        if (writePath == DescriptorWritePath.PostInsert)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(46L)]);

            result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else if (writePath == DescriptorWritePath.PostAsUpdate)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

            result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else
        {
            targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

            result = await sut.HandlePutAsync(
                CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
            );
        }

        result.Should().BeOfType(expectedResultType);
        sessionFactory.Session.CommitCallCount.Should().Be(1);
        sessionFactory.Session.RollbackCallCount.Should().Be(0);
        A.CallTo(() => telemetry.RecordSuccess(A<DocumentCacheEnqueueTelemetryContext>._))
            .MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task It_does_not_record_descriptor_enqueue_success_for_no_op_put_rollbacks()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService
        {
            PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(345L, documentUuid, 44L),
        };
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([CreatePersistedDescriptorResultSet()]);
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);

        await sut.HandlePutAsync(CreatePutRequest(CreateMappingSet(SqlDialect.Pgsql), documentUuid));

        sessionFactory.Session.CommitCallCount.Should().Be(0);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        sessionFactory.Session.CanonicalWriteKind.Should().Be(CanonicalWriteKind.NoOp);
        telemetry.Successes.Should().BeEmpty();
        telemetry.Failures.Should().BeEmpty();
    }

    [Test]
    public async Task It_records_and_retains_descriptor_enqueue_failures_under_the_exact_current_target()
    {
        DocumentCacheTargetKey peerTargetKey = DocumentCacheTargetKey.Create("Tenant-B", 99);
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService
        {
            PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid),
        };
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ExceptionToThrow = new StubDbException(
            "insert or update on table \"DocumentProjectionWork\" violates foreign key constraint"
        );
        var targetRegistry = new StaticTargetRegistry([
            CreateDocumentCacheTargetObservation(TargetKey),
            CreateDocumentCacheTargetObservation(peerTargetKey),
        ]);
        DocumentCacheEnqueueTelemetry telemetry = CreateTelemetry(targetRegistry);
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            targetRegistry,
            tenantKey: peerTargetKey.TenantKey
        );

        var result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
            CreatePostRequest(
                CreateMappingSet(SqlDialect.Pgsql),
                documentUuid,
                tenantKey: peerTargetKey.TenantKey
            )
        );

        result.Should().BeOfType<UpsertResult.UnknownFailure>();
        sessionFactory.Session.CommitCallCount.Should().Be(0);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.GetFailureSnapshot(TargetKey).RecentEvents.Should().BeEmpty();

        DocumentCacheEnqueueFailureSnapshot snapshot = telemetry.GetFailureSnapshot(peerTargetKey);
        snapshot.RecentEvents.Should().ContainSingle();
        snapshot.RecentEvents[0].TargetKey.Should().Be(peerTargetKey);
        snapshot
            .RecentEvents[0]
            .Category.Should()
            .Be(DocumentCacheEnqueueFailureCategory.WorkPersistenceFailed);
        snapshot
            .RecentEvents[0]
            .CanonicalOperation.Should()
            .Be(DocumentCacheEnqueueTelemetryCanonicalOperation.Insert);
        snapshot
            .RecentEvents[0]
            .ResourceKind.Should()
            .Be(DocumentCacheEnqueueTelemetryResourceKind.Descriptor);
    }

    [TestCase(DescriptorWritePath.PostInsert, typeof(UpsertResult.UnknownFailure))]
    [TestCase(DescriptorWritePath.PostAsUpdate, typeof(UpsertResult.UnknownFailure))]
    [TestCase(DescriptorWritePath.PutUpdate, typeof(UpdateResult.UnknownFailure))]
    public async Task It_does_not_record_descriptor_enqueue_telemetry_when_commit_outcome_is_indeterminate(
        DescriptorWritePath writePath,
        Type expectedResultType
    )
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.CommitExceptionToThrow = new StubDbException(
            "insert or update on table \"DocumentProjectionWork\" violates foreign key constraint"
        );
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(targetLookupService, sessionFactory, telemetry);
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);

        object result;
        if (writePath == DescriptorWritePath.PostInsert)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(46L)]);

            result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else if (writePath == DescriptorWritePath.PostAsUpdate)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

            result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else
        {
            targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

            result = await sut.HandlePutAsync(
                CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
            );
        }

        result.Should().BeOfType(expectedResultType);
        sessionFactory.Session.CommitCallCount.Should().Be(1);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.Successes.Should().BeEmpty();
        telemetry.Failures.Should().BeEmpty();
    }

    [Test]
    public async Task It_records_descriptor_enqueue_provider_timeout_only_from_timeout_classifier()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(null);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(
            new StubDbException("command timeout while applying canonical descriptor write")
        );
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            writeExceptionClassifier: new TransientRelationalWriteExceptionClassifier(),
            documentCacheProviderCommandTimeoutClassifier: new StubDocumentCacheProviderCommandTimeoutClassifier(
                isProviderCommandTimeout: true
            )
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);
        targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
            345L,
            documentUuid,
            44L
        );
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreatePersistedDescriptorResultSet(description: "Previous Description"),
        ]);
        sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

        var result = await sut.HandlePutAsync(
            CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
        );

        result.Should().BeOfType<UpdateResult.UpdateFailureWriteConflict>();
        sessionFactory.Session.CommitCallCount.Should().Be(0);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.Failures.Should().ContainSingle();
        telemetry.Failures[0].Category.Should().Be(DocumentCacheEnqueueFailureCategory.ProviderTimeout);
    }

    [Test]
    public async Task It_records_descriptor_enqueue_provider_unavailable_without_enqueue_artifacts()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(null);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(
            new StubDbException("connection reset while applying canonical descriptor write")
        );
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            writeExceptionClassifier: new TransientRelationalWriteExceptionClassifier()
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);
        targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
            345L,
            documentUuid,
            44L
        );
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreatePersistedDescriptorResultSet(description: "Previous Description"),
        ]);
        sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

        var result = await sut.HandlePutAsync(
            CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
        );

        result.Should().BeOfType<UpdateResult.UpdateFailureWriteConflict>();
        sessionFactory.Session.CommitCallCount.Should().Be(0);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.Failures.Should().ContainSingle();
        telemetry.Failures[0].Category.Should().Be(DocumentCacheEnqueueFailureCategory.ProviderUnavailable);
        telemetry
            .Failures[0]
            .Context.ResourceKind.Should()
            .Be(DocumentCacheEnqueueTelemetryResourceKind.Descriptor);
    }

    [Test]
    public async Task It_records_descriptor_transient_projection_work_failures_as_work_persistence_failures()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(null);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(
            new StubDbException("deadlock detected while inserting into dms.DocumentProjectionWork")
        );
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            writeExceptionClassifier: new TransientRelationalWriteExceptionClassifier(),
            documentCacheProviderCommandTimeoutClassifier: new StubDocumentCacheProviderCommandTimeoutClassifier()
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);
        targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
            345L,
            documentUuid,
            44L
        );
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreatePersistedDescriptorResultSet(description: "Previous Description"),
        ]);
        sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

        var result = await sut.HandlePutAsync(
            CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
        );

        result.Should().BeOfType<UpdateResult.UpdateFailureWriteConflict>();
        sessionFactory.Session.CommitCallCount.Should().Be(0);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.Failures.Should().ContainSingle();
        telemetry.Failures[0].Category.Should().Be(DocumentCacheEnqueueFailureCategory.WorkPersistenceFailed);
    }

    [Test]
    public async Task It_preserves_mapped_descriptor_write_failure_when_enqueue_failure_telemetry_throws()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(null);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(
            new StubDbException("deadlock detected while inserting into dms.DocumentProjectionWork")
        );
        var telemetry = new ThrowingFailureDocumentCacheEnqueueTelemetry();
        CapturingLogger<DescriptorWriteHandler> logger = new();
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            logger: logger,
            writeExceptionClassifier: new TransientRelationalWriteExceptionClassifier()
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);
        targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
            345L,
            documentUuid,
            44L
        );
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreatePersistedDescriptorResultSet(description: "Previous Description"),
        ]);

        var result = await sut.HandlePutAsync(
            CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
        );

        result.Should().BeOfType<UpdateResult.UpdateFailureWriteConflict>();
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.RecordFailureCallCount.Should().Be(1);
        logger.JoinedMessages().Should().Contain("DocumentCache enqueue failure telemetry failed");
    }

    [Test]
    public async Task It_preserves_mapped_descriptor_write_failure_when_enqueue_failure_telemetry_and_warning_logger_throw()
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(null);
        sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(
            new StubDbException("deadlock detected while inserting into dms.DocumentProjectionWork")
        );
        var telemetry = new ThrowingFailureDocumentCacheEnqueueTelemetry();
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            logger: new ThrowingWarningLogger<DescriptorWriteHandler>(),
            writeExceptionClassifier: new TransientRelationalWriteExceptionClassifier()
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);
        targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
            345L,
            documentUuid,
            44L
        );
        sessionFactory.Session.ScalarResults.Enqueue(44L);
        sessionFactory.Session.Executor.ResultSets.Enqueue([
            CreatePersistedDescriptorResultSet(description: "Previous Description"),
        ]);

        var result = await sut.HandlePutAsync(
            CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
        );

        result.Should().BeOfType<UpdateResult.UpdateFailureWriteConflict>();
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.RecordFailureCallCount.Should().Be(1);
    }

    [TestCase(DescriptorWritePath.PostInsert, typeof(UpsertResult.UpsertFailureWriteConflict))]
    [TestCase(DescriptorWritePath.PostAsUpdate, typeof(UpsertResult.UpsertFailureWriteConflict))]
    [TestCase(DescriptorWritePath.PutUpdate, typeof(UpdateResult.UpdateFailureWriteConflict))]
    public async Task It_does_not_record_descriptor_enqueue_failure_when_commit_throws_transient_exception_without_enqueue_artifacts(
        DescriptorWritePath writePath,
        Type expectedResultType
    )
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        sessionFactory.Session.CommitExceptionToThrow = new StubDbException(
            "deadlock detected while committing the canonical descriptor row"
        );
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            writeExceptionClassifier: new TransientRelationalWriteExceptionClassifier()
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);

        object result;
        if (writePath == DescriptorWritePath.PostInsert)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(46L)]);

            result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else if (writePath == DescriptorWritePath.PostAsUpdate)
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

            result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                CreatePostRequest(mappingSet, documentUuid)
            );
        }
        else
        {
            targetLookupService.PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                345L,
                documentUuid,
                44L
            );
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionResultSet(45L)]);

            result = await sut.HandlePutAsync(
                CreatePutRequest(mappingSet, documentUuid, description: "Updated Description")
            );
        }

        result.Should().BeOfType(expectedResultType);
        sessionFactory.Session.CommitCallCount.Should().Be(1);
        sessionFactory.Session.RollbackCallCount.Should().Be(1);
        telemetry.Successes.Should().BeEmpty();
        telemetry.Failures.Should().BeEmpty();
    }

    /// <summary>
    /// A write OwnershipBased refuses reaches no data-modifying statement, so it enqueues no cache work and
    /// records no enqueue telemetry: a create whose creator token the client does not hold is refused before a
    /// session opens, and an update the stored-stamp check denies is rolled back inside the locked session.
    /// </summary>
    [TestCase(DescriptorWritePath.PostInsert)]
    [TestCase(DescriptorWritePath.PostAsUpdate)]
    [TestCase(DescriptorWritePath.PutUpdate)]
    public async Task It_records_no_descriptor_enqueue_telemetry_for_a_write_ownership_denies(
        DescriptorWritePath writePath
    )
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var targetLookupService = new StubRelationalWriteTargetLookupService();
        var sessionFactory = new RecordingRelationalWriteSessionFactory(SqlDialect.Pgsql);
        var telemetry = new RecordingDocumentCacheEnqueueTelemetry(
            () => sessionFactory.Session.CommitCallCount,
            () => sessionFactory.Session.RollbackCallCount
        );
        // The stored-stamp check aborts with the AUTH1 mismatch payload, decoded by the real ownership mapper.
        var sut = CreateSut(
            targetLookupService,
            sessionFactory,
            telemetry,
            providerFailureExtractor: new OwnershipAuthStubProviderFailureExtractor(
                OwnershipAuthorizationAuth1FailurePayloadCodec.ProviderFailureCode,
                OwnershipAuthTestDoubles.EncodePayload(
                    0,
                    OwnershipAuthorizationAuth1FailureKind.OwnershipTokenMismatch
                )
            )
        );
        var mappingSet = CreateMappingSet(SqlDialect.Pgsql);
        var nonOwner = new RelationalAuthorizationContext(
            [],
            [],
            creatorOwnershipTokenId: 42,
            ownershipTokenIds: [7]
        );
        AuthorizationStrategyEvaluator[] ownershipBased =
        [
            new(AuthorizationStrategyNameConstants.OwnershipBased, [], FilterOperator.And),
        ];

        if (writePath is not DescriptorWritePath.PostInsert)
        {
            var existing = new RelationalWriteTargetLookupResult.ExistingDocument(345L, documentUuid, 44L);
            targetLookupService.PostResult = existing;
            targetLookupService.PutResult = existing;
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorResultSet(description: "Previous Description"),
            ]);
            // The persisted-row read succeeds; the ownership check that follows it aborts.
            sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(null);
            sessionFactory.Session.Executor.ExceptionsToThrow.Enqueue(new StubDbException("AUTH1"));
        }
        else
        {
            targetLookupService.PostResult = new RelationalWriteTargetLookupResult.CreateNew(documentUuid);
        }

        object result =
            writePath is DescriptorWritePath.PutUpdate
                ? await sut.HandlePutAsync(
                    CreatePutRequest(mappingSet, documentUuid, description: "Updated Description") with
                    {
                        AuthorizationStrategyEvaluators = ownershipBased,
                        RelationalAuthorizationContext = nonOwner,
                    }
                )
                : await sut.HandlePostAsync(
                    CreatePostRequest(mappingSet, documentUuid) with
                    {
                        RelationalAuthorizationContext = nonOwner,
                    },
                    UpsertActionAuthorization.SamePolicyForCreateAndUpdate(ownershipBased)
                );

        result
            .Should()
            .BeOfType(
                writePath is DescriptorWritePath.PutUpdate
                    ? typeof(UpdateResult.UpdateFailureOwnershipNotAuthorized)
                    : typeof(UpsertResult.UpsertFailureOwnershipNotAuthorized)
            );
        sessionFactory.Session.CommitCallCount.Should().Be(0);
        sessionFactory
            .Session.RollbackCallCount.Should()
            .Be(writePath is DescriptorWritePath.PostInsert ? 0 : 1);
        telemetry.Successes.Should().BeEmpty();
        telemetry.Failures.Should().BeEmpty();
    }

    public enum DescriptorWritePath
    {
        PostInsert,
        PostAsUpdate,
        PutUpdate,
    }

    private static DescriptorWriteHandler CreateSut(
        IRelationalWriteTargetLookupService targetLookupService,
        IRelationalWriteSessionFactory writeSessionFactory,
        IDocumentCacheEnqueueTelemetry telemetry,
        IDocumentCacheTargetRegistry? targetRegistry = null,
        string tenantKey = TargetKeyTenant,
        IRelationalWriteExceptionClassifier? writeExceptionClassifier = null,
        IDocumentCacheProviderCommandTimeoutClassifier? documentCacheProviderCommandTimeoutClassifier = null,
        ILogger<DescriptorWriteHandler>? logger = null,
        IRelationshipAuthorizationProviderFailureExtractor? providerFailureExtractor = null
    )
    {
        return new DescriptorWriteHandler(
            targetLookupService,
            writeExceptionClassifier ?? new NoOpRelationalWriteExceptionClassifier(),
            A.Fake<IRelationalDeleteConstraintResolver>(),
            writeSessionFactory,
            logger ?? NullLogger<DescriptorWriteHandler>.Instance,
            new ServedEtagComposer(),
            relationshipAuthorizationProviderFailureExtractor: providerFailureExtractor,
            dataStoreSelection: CreateSelectedDataStoreSelection(tenantKey),
            documentCacheEnqueueTelemetry: telemetry,
            documentCacheTargetRegistry: targetRegistry
                ?? CreateTargetRegistry(CreateDocumentCacheTargetObservation()),
            documentCacheProviderCommandTimeoutClassifier: documentCacheProviderCommandTimeoutClassifier
        );
    }

    private const string TargetKeyTenant = "Tenant-A";

    private static IDataStoreSelection CreateSelectedDataStoreSelection(string tenantKey)
    {
        var selection = new DataStoreSelection();
        selection.SetSelectedDataStore(
            new DataStore(
                99,
                "postgresql",
                $"document-cache-enqueue-telemetry-{tenantKey}",
                "Host=localhost;Database=document-cache-enqueue-telemetry",
                [],
                RelationalProviderToken.Postgresql,
                RelationalProviderMetadataStatus.Supported
            )
        );

        return selection;
    }

    private static DocumentCacheEnqueueTelemetry CreateTelemetry(IDocumentCacheTargetRegistry targetRegistry)
    {
        DocumentCacheOptions options = new();
        options.Projector.PageSize = 10;

        return new(
            Options.Create(options),
            new FixedTimeProvider(ObservedAt),
            NullLogger<DocumentCacheEnqueueTelemetry>.Instance,
            targetRegistry
        );
    }

    private static IDocumentCacheTargetRegistry CreateTargetRegistry(
        params DocumentCacheTargetObservation[] targets
    ) => new StaticTargetRegistry([.. targets]);

    private static DescriptorWriteRequest CreatePostRequest(
        MappingSet mappingSet,
        DocumentUuid documentUuid,
        string description = "Charter",
        string tenantKey = TargetKeyTenant
    )
    {
        return new DescriptorWriteRequest(
            mappingSet,
            DescriptorResource,
            CreateRequestBody(description),
            documentUuid,
            new TraceId("descriptor-post-enqueue-telemetry"),
            tenantKey: tenantKey
        );
    }

    private static DescriptorWriteRequest CreatePutRequest(
        MappingSet mappingSet,
        DocumentUuid documentUuid,
        string description = "Charter",
        string tenantKey = TargetKeyTenant
    )
    {
        return new DescriptorWriteRequest(
            mappingSet,
            DescriptorResource,
            CreateRequestBody(description),
            documentUuid,
            new TraceId("descriptor-put-enqueue-telemetry"),
            tenantKey: tenantKey
        );
    }

    private static JsonNode CreateRequestBody(string description)
    {
        return JsonNode.Parse(
            $$"""
            {
              "namespace": "uri://ed-fi.org/SchoolTypeDescriptor",
              "codeValue": "Charter",
              "shortDescription": "Charter",
              "description": "{{description}}",
              "effectiveBeginDate": "2024-01-01"
            }
            """
        )!;
    }

    private static InMemoryRelationalResultSet CreateContentVersionResultSet(
        long contentVersion,
        DocumentCacheEnqueueOutcome enqueueOutcome = DocumentCacheEnqueueOutcome.AlreadySatisfied
    ) =>
        InMemoryRelationalResultSet.Create(
            new Dictionary<string, object?>
            {
                ["ContentVersion"] = contentVersion,
                ["DocumentCacheEnqueueOutcome"] = (int)enqueueOutcome,
            }
        );

    private static InMemoryRelationalResultSet CreatePersistedDescriptorResultSet(
        string description = "Charter"
    )
    {
        return InMemoryRelationalResultSet.Create(
            new Dictionary<string, object?>
            {
                ["Namespace"] = "uri://ed-fi.org/SchoolTypeDescriptor",
                ["CodeValue"] = "Charter",
                ["ShortDescription"] = "Charter",
                ["Description"] = description,
                ["EffectiveBeginDate"] = new DateOnly(2024, 1, 1),
                ["EffectiveEndDate"] = DBNull.Value,
                ["ContentVersion"] = 44L,
            }
        );
    }

    private static MappingSet CreateMappingSet(SqlDialect dialect)
    {
        var resourceKey = new ResourceKeyEntry(1, DescriptorResource, "1.0.0", true);
        var rootTable = CreateRootTable();
        var resourceModel = new RelationalResourceModel(
            Resource: resourceKey.Resource,
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.SharedDescriptorTable,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable],
            DocumentReferenceBindings: [],
            DescriptorEdgeSources: []
        );

        return new MappingSet(
            Key: new MappingSetKey("schema-hash", dialect, "v1"),
            Model: new DerivedRelationalModelSet(
                EffectiveSchema: new EffectiveSchemaInfo(
                    ApiSchemaFormatVersion: "1.0",
                    RelationalMappingVersion: "v1",
                    EffectiveSchemaHash: "schema-hash",
                    ResourceKeyCount: 1,
                    ResourceKeySeedHash: [1, 2, 3],
                    SchemaComponentsInEndpointOrder:
                    [
                        new SchemaComponentInfo("ed-fi", "Ed-Fi", "1.0.0", false, "component-hash"),
                    ],
                    ResourceKeysInIdOrder: [resourceKey]
                ),
                Dialect: dialect,
                ProjectSchemasInEndpointOrder:
                [
                    new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, new DbSchemaName("edfi")),
                ],
                ConcreteResourcesInNameOrder:
                [
                    new ConcreteResourceModel(resourceKey, resourceModel.StorageKind, resourceModel),
                ],
                AbstractIdentityTablesInNameOrder: [],
                AbstractUnionViewsInNameOrder: [],
                IndexesInCreateOrder: [],
                TriggersInCreateOrder: []
            ),
            WritePlansByResource: new Dictionary<QualifiedResourceName, ResourceWritePlan>(),
            ReadPlansByResource: new Dictionary<QualifiedResourceName, ResourceReadPlan>(),
            ResourceKeyIdByResource: new Dictionary<QualifiedResourceName, short>
            {
                [resourceKey.Resource] = resourceKey.ResourceKeyId,
            },
            ResourceKeyById: new Dictionary<short, ResourceKeyEntry>
            {
                [resourceKey.ResourceKeyId] = resourceKey,
            },
            SecurableElementColumnPathsByResource: new Dictionary<
                QualifiedResourceName,
                IReadOnlyList<ResolvedSecurableElementPath>
            >()
        );
    }

    private static DbTableModel CreateRootTable()
    {
        return new DbTableModel(
            new DbTableName(new DbSchemaName("edfi"), "SchoolTypeDescriptor"),
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_SchoolTypeDescriptor",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            [
                new DbColumnModel(
                    new DbColumnName("DocumentId"),
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    false,
                    null,
                    null,
                    new ColumnStorage.Stored()
                ),
            ],
            []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                DbTableKind.Root,
                [new DbColumnName("DocumentId")],
                [new DbColumnName("DocumentId")],
                [],
                []
            ),
        };
    }

    private static DocumentCacheTargetObservation CreateDocumentCacheTargetObservation(
        DocumentCacheTargetKey? targetKey = null
    ) =>
        DocumentCacheTargetObservation.ResolvedEligible(
            targetKey ?? TargetKey,
            new DocumentCacheTargetEffectiveSettings(
                readAccelerationEnabled: true,
                directFillTimeout: TimeSpan.FromMilliseconds(250),
                projectorPollInterval: TimeSpan.FromSeconds(5),
                projectorPageSize: 10,
                projectorMaxConcurrentTargets: 1,
                projectorFailureBackoff: TimeSpan.FromSeconds(30),
                projectorBaselineHighWaterMark: 1000,
                administrationWorkflowTimeout: TimeSpan.FromHours(24)
            ),
            new DocumentCacheTargetContextGeneration(1),
            RelationalProviderToken.Postgresql,
            new DocumentCachePhysicalSourceFingerprint(
                "sha256:1111111111111111111111111111111111111111111111111111111111111111"
            ),
            new DocumentCacheLifecycleObservation(
                DocumentCacheLifecycleState.Tracking,
                CacheAheadRecoveryRequired: false
            ),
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

    private sealed class RecordingDocumentCacheEnqueueTelemetry(
        Func<int> commitCallCountAccessor,
        Func<int> rollbackCallCountAccessor
    ) : IDocumentCacheEnqueueTelemetry
    {
        public List<RecordedEnqueueSuccess> Successes { get; } = [];

        public List<RecordedEnqueueFailure> Failures { get; } = [];

        public void RecordSuccess(DocumentCacheEnqueueTelemetryContext context) =>
            Successes.Add(new RecordedEnqueueSuccess(context, commitCallCountAccessor()));

        public void RecordFailure(
            DocumentCacheEnqueueTelemetryContext context,
            DocumentCacheEnqueueFailureCategory category
        ) => Failures.Add(new RecordedEnqueueFailure(context, category, rollbackCallCountAccessor()));
    }

    private sealed record RecordedEnqueueSuccess(
        DocumentCacheEnqueueTelemetryContext Context,
        int CommitCallCountAtRecord
    );

    private sealed record RecordedEnqueueFailure(
        DocumentCacheEnqueueTelemetryContext Context,
        DocumentCacheEnqueueFailureCategory Category,
        int RollbackCallCountAtRecord
    );

    private sealed class ThrowingFailureDocumentCacheEnqueueTelemetry : IDocumentCacheEnqueueTelemetry
    {
        public int RecordFailureCallCount { get; private set; }

        public void RecordSuccess(DocumentCacheEnqueueTelemetryContext context) =>
            throw new InvalidOperationException("unexpected success telemetry call");

        public void RecordFailure(
            DocumentCacheEnqueueTelemetryContext context,
            DocumentCacheEnqueueFailureCategory category
        )
        {
            RecordFailureCallCount++;
            throw new InvalidOperationException("telemetry sink failed");
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];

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
            _messages.Add($"{formatter(state, exception)} {exception?.Message}");
        }

        public string JoinedMessages() => string.Join('\n', _messages);
    }

    private sealed class ThrowingWarningLogger<T> : ILogger<T>
    {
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
            if (logLevel is LogLevel.Warning)
            {
                throw new InvalidOperationException("warning logger failed");
            }
        }
    }

    private sealed class TransientRelationalWriteExceptionClassifier : IRelationalWriteExceptionClassifier
    {
        public bool TryClassify(
            DbException exception,
            [NotNullWhen(true)] out RelationalWriteExceptionClassification? classification
        )
        {
            classification = null;
            return false;
        }

        public bool IsForeignKeyViolation(DbException exception) => false;

        public bool IsUniqueConstraintViolation(DbException exception) => false;

        public bool IsTransientFailure(DbException exception) => true;
    }

    private sealed class StubDocumentCacheProviderCommandTimeoutClassifier(
        bool isProviderCommandTimeout = false
    ) : IDocumentCacheProviderCommandTimeoutClassifier
    {
        public bool IsProviderCommandTimeout(Exception exception) => isProviderCommandTimeout;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StaticTargetRegistry(ImmutableArray<DocumentCacheTargetObservation> targets)
        : IDocumentCacheTargetRegistry
    {
        public DocumentCacheTargetRegistrySnapshot CurrentSnapshot { get; } = new(targets, ObservedAt);

        public DocumentCacheTargetRuntimeSnapshot CurrentRuntimeSnapshot { get; } = new([], ObservedAt);

        public Task<DocumentCacheTargetRegistrySnapshot> RefreshAsync(
            DocumentCacheTargetRefreshReason reason,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(CurrentSnapshot);
    }

    private sealed class RecordingRelationalCommandExecutor(SqlDialect dialect) : IRelationalCommandExecutor
    {
        public SqlDialect Dialect { get; } = dialect;

        public Queue<IReadOnlyList<InMemoryRelationalResultSet>> ResultSets { get; } = [];

        public Queue<DbException?> ExceptionsToThrow { get; } = [];

        public DbException? ExceptionToThrow { get; set; }

        public async Task<TResult> ExecuteReaderAsync<TResult>(
            RelationalCommand command,
            Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            DbException? exceptionToThrow =
                ExceptionsToThrow.Count == 0 ? ExceptionToThrow : ExceptionsToThrow.Dequeue();
            if (exceptionToThrow is not null)
            {
                throw exceptionToThrow;
            }

            IReadOnlyList<InMemoryRelationalResultSet> resultSets =
                ResultSets.Count == 0 ? [] : ResultSets.Dequeue();

            await using var reader = new InMemoryRelationalCommandReader(resultSets);
            return await readAsync(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class RecordingRelationalWriteSessionFactory(SqlDialect dialect)
        : IRelationalWriteSessionFactory
    {
        public RecordingRelationalWriteSession Session { get; } = new(dialect);

        public List<CanonicalWriteContext> ObservedContexts { get; } = [];

        public Task<IRelationalWriteSession> CreateAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IRelationalWriteSession>(Session);
        }

        public Task<IRelationalWriteSession> CreateAsync(
            CanonicalWriteContext context,
            CancellationToken cancellationToken = default
        )
        {
            ObservedContexts.Add(context);
            return CreateAsync(cancellationToken);
        }
    }

    private sealed class RecordingRelationalWriteSession : IRelationalWriteSession
    {
        private readonly RecordingDbConnection _connection = new(
            new RecordingDbCommand(new DataTable().CreateDataReader())
        );
        private readonly RecordingDbTransaction _transaction;

        public RecordingRelationalWriteSession(SqlDialect dialect)
        {
            _transaction = new RecordingDbTransaction(_connection, IsolationLevel.ReadCommitted);
            Executor = new RecordingRelationalCommandExecutor(dialect);
        }

        public DbConnection Connection => _connection;

        public DbTransaction Transaction => _transaction;

        public RecordingRelationalCommandExecutor Executor { get; }

        public Queue<object?> ScalarResults { get; } = [];

        public int CommitCallCount { get; private set; }

        public int RollbackCallCount { get; private set; }

        public CanonicalWriteKind CanonicalWriteKind { get; private set; }

        public DbException? CommitExceptionToThrow { get; set; }

        public DbCommand CreateCommand(RelationalCommand command)
        {
            var dbCommand = new RecordingDbCommand(new DataTable().CreateDataReader())
            {
                CommandText = command.CommandText,
                ScalarResult = ScalarResults.Count == 0 ? null : ScalarResults.Dequeue(),
            };

            foreach (var parameter in command.Parameters)
            {
                var dbParameter = dbCommand.CreateParameter();
                dbParameter.ParameterName = parameter.Name;
                dbParameter.Value = parameter.Value ?? DBNull.Value;
                parameter.ConfigureParameter?.Invoke(dbParameter);
                dbCommand.Parameters.Add((RecordingDbParameter)dbParameter);
            }

            return dbCommand;
        }

        public IRelationalCommandExecutor CreateCommandExecutor() => Executor;

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CommitCallCount++;
            if (CommitExceptionToThrow is not null)
            {
                throw CommitExceptionToThrow;
            }

            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RollbackCallCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void SetCanonicalWriteKind(CanonicalWriteKind kind) => CanonicalWriteKind = kind;
    }

    private sealed class StubRelationalWriteTargetLookupService : IRelationalWriteTargetLookupService
    {
        public RelationalWriteTargetLookupResult PostResult { get; set; } =
            new RelationalWriteTargetLookupResult.NotFound();

        public RelationalWriteTargetLookupResult PutResult { get; set; } =
            new RelationalWriteTargetLookupResult.NotFound();

        public Task<RelationalWriteTargetLookupResult> ResolveDescriptorForPostAsync(
            MappingSet mappingSet,
            QualifiedResourceName resource,
            string descriptorUri,
            DocumentUuid candidateDocumentUuid,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(PostResult);
        }

        public Task<RelationalWriteTargetLookupResult> ResolveForPutAsync(
            MappingSet mappingSet,
            QualifiedResourceName resource,
            DocumentUuid documentUuid,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(PutResult);
        }
    }

    private sealed class StubDbException(string message) : DbException(message);
}
