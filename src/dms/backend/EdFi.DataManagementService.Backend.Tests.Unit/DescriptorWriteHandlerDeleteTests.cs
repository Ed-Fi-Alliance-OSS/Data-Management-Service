// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.Etag;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Unit.TestSupport;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.External.Security;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
[Parallelizable]
public class Given_Descriptor_Write_Handler_Delete
{
    private static readonly QualifiedResourceName _descriptorResource = new(
        "Ed-Fi",
        "EducationOrganizationCategoryDescriptor"
    );

    // NamespaceBased and OwnershipBased are authorized for descriptors through the relational authorization
    // planner, so only strategies with no descriptor-applicable filter remain fail-closed here.
    [TestCase(AuthorizationStrategyNameConstants.RelationshipsWithEdOrgsOnly)]
    public async Task It_fails_closed_for_descriptor_delete_authorization_without_executing_sql(
        string authorizationStrategyName
    )
    {
        var fixture = new Fixture(SqlDialect.Pgsql);

        var result = await fixture.Sut.HandleDeleteAsync(
            new DescriptorDeleteRequest(
                fixture.MappingSet,
                _descriptorResource,
                new DocumentUuid(Guid.NewGuid()),
                new TraceId("descriptor-delete-auth"),
                [new AuthorizationStrategyEvaluator(authorizationStrategyName, [], FilterOperator.And)]
            )
        );

        result.Should().BeOfType<DeleteResult.DeleteFailureNotImplemented>();
        result
            .As<DeleteResult.DeleteFailureNotImplemented>()
            .FailureMessage.Should()
            .Contain(authorizationStrategyName);
        A.CallTo(() => fixture.SessionFactory.CreateAsync(A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => fixture.SessionFactory.CreateAsync(A<CanonicalWriteContext>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() =>
                fixture.Resolver.TryResolveReferencingResource(A<DerivedRelationalModelSet>._, A<string>._)
            )
            .MustNotHaveHappened();
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_returns_delete_failure_reference_with_the_resolved_resource_name_when_the_resolver_finds_the_owning_resource(
        SqlDialect dialect
    )
    {
        const string constraintName = "FK_School_EdOrgCategoryDescriptor";
        var referencingResource = new QualifiedResourceName("Ed-Fi", "School");
        var fixture = new Fixture(dialect);
        fixture.Classifier.IsForeignKeyViolationToReturn = true;
        fixture.Classifier.ClassificationToReturn =
            new RelationalWriteExceptionClassification.ForeignKeyConstraintViolation(constraintName);
        A.CallTo(() =>
                fixture.Resolver.TryResolveReferencingResource(fixture.MappingSet.Model, constraintName)
            )
            .Returns(referencingResource);

        var result = await fixture.Sut.HandleDeleteAsync(
            new DescriptorDeleteRequest(
                fixture.MappingSet,
                _descriptorResource,
                new DocumentUuid(Guid.NewGuid()),
                new TraceId("descriptor-delete-trace")
            )
        );

        result
            .Should()
            .BeEquivalentTo(new DeleteResult.DeleteFailureReference([referencingResource.ResourceName]));
        fixture.AssertDeleteFailureRolledBack();
        // Match on the exact MappingSet.Model reference — a narrowing of the any-matcher that
        // catches a regression where the handler stops forwarding mappingSet.Model to the
        // resolver (e.g., accidentally wires null or a stale model set from elsewhere). The
        // fake would otherwise accept any DerivedRelationalModelSet and hide the wire-through
        // bug all the way to the end-to-end suite.
        A.CallTo(() =>
                fixture.Resolver.TryResolveReferencingResource(fixture.MappingSet.Model, constraintName)
            )
            .MustHaveHappenedOnceExactly();
        // Match on the log payload so the assertion fails if the FK-resolution Debug log is
        // removed or demoted — an unrelated "Deleting descriptor document..." Debug log is
        // always emitted before the FK path runs, so a bare `r.Level == Debug` check would pass
        // even without the new line.
        fixture
            .Logger.Records.Should()
            .ContainSingle(r =>
                r.Level == LogLevel.Debug
                && r.Message.Contains(constraintName, StringComparison.Ordinal)
                && r.Message.Contains(referencingResource.ResourceName, StringComparison.Ordinal)
            );
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_returns_an_empty_reference_failure_and_logs_information_when_the_classifier_cannot_extract_a_constraint_name(
        SqlDialect dialect
    )
    {
        var fixture = new Fixture(dialect);
        fixture.Classifier.IsForeignKeyViolationToReturn = true;
        fixture.Classifier.ClassificationToReturn = RelationalWriteExceptionClassification
            .UnrecognizedWriteFailure
            .Instance;

        var result = await fixture.Sut.HandleDeleteAsync(
            new DescriptorDeleteRequest(
                fixture.MappingSet,
                _descriptorResource,
                new DocumentUuid(Guid.NewGuid()),
                new TraceId("descriptor-delete-trace")
            )
        );

        result.Should().BeEquivalentTo(new DeleteResult.DeleteFailureReference([]));
        fixture.AssertDeleteFailureRolledBack();
        A.CallTo(() =>
                fixture.Resolver.TryResolveReferencingResource(A<DerivedRelationalModelSet>._, A<string>._)
            )
            .MustNotHaveHappened();
        fixture.Logger.Records.Should().ContainSingle(r => r.Level == LogLevel.Information);
        // Decisions #4 splits Information (missing constraint name) from Warning (unresolved
        // constraint name). A bare Contain(Information) would pass even if a refactor accidentally
        // fired both branches for the same failure — assert Warning is absent to pin the split.
        fixture.Logger.Records.Should().NotContain(r => r.Level == LogLevel.Warning);
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public async Task It_returns_an_empty_reference_failure_and_logs_warning_when_the_resolver_cannot_map_the_constraint_name(
        SqlDialect dialect
    )
    {
        const string constraintName = "FK_Unknown_To_Model";
        var fixture = new Fixture(dialect);
        fixture.Classifier.IsForeignKeyViolationToReturn = true;
        fixture.Classifier.ClassificationToReturn =
            new RelationalWriteExceptionClassification.ForeignKeyConstraintViolation(constraintName);
        A.CallTo(() =>
                fixture.Resolver.TryResolveReferencingResource(fixture.MappingSet.Model, constraintName)
            )
            .Returns((QualifiedResourceName?)null);

        var result = await fixture.Sut.HandleDeleteAsync(
            new DescriptorDeleteRequest(
                fixture.MappingSet,
                _descriptorResource,
                new DocumentUuid(Guid.NewGuid()),
                new TraceId("descriptor-delete-trace")
            )
        );

        result.Should().BeEquivalentTo(new DeleteResult.DeleteFailureReference([]));
        fixture.AssertDeleteFailureRolledBack();
        A.CallTo(() =>
                fixture.Resolver.TryResolveReferencingResource(fixture.MappingSet.Model, constraintName)
            )
            .MustHaveHappenedOnceExactly();
        fixture.Logger.Records.Should().ContainSingle(r => r.Level == LogLevel.Warning);
        // Decisions #4 splits Warning (unresolved constraint name) from Information (missing
        // constraint name). A bare Contain(Warning) would pass even if a refactor accidentally
        // fired both branches for the same failure — assert Information is absent to pin the split.
        fixture.Logger.Records.Should().NotContain(r => r.Level == LogLevel.Information);
    }

    private sealed class Fixture
    {
        public Fixture(SqlDialect dialect)
        {
            Classifier = new ConfigurableRelationalWriteExceptionClassifier();
            Resolver = A.Fake<IRelationalDeleteConstraintResolver>();
            Logger = new RecordingLogger<DescriptorWriteHandler>();
            MappingSet = CreateMappingSet(dialect);
            var deleteException = new StubDbException("FK constraint violation");
            var sessionCommandExecutor = new ThrowingRelationalCommandExecutor(dialect, deleteException);
            Session = A.Fake<IRelationalWriteSession>();
            A.CallTo(() => Session.CreateCommandExecutor()).Returns(sessionCommandExecutor);
            A.CallTo(() => Session.CommitAsync(A<CancellationToken>._)).Returns(Task.CompletedTask);
            A.CallTo(() => Session.RollbackAsync(A<CancellationToken>._)).Returns(Task.CompletedTask);
            SessionFactory = A.Fake<IRelationalWriteSessionFactory>();
            A.CallTo(() => SessionFactory.CreateAsync(A<CancellationToken>._))
                .Returns(Task.FromResult(Session));
            A.CallTo(() => SessionFactory.CreateAsync(A<CanonicalWriteContext>._, A<CancellationToken>._))
                .Returns(Task.FromResult(Session));
            var targetLookupService = A.Fake<IRelationalWriteTargetLookupService>();
            Sut = new DescriptorWriteHandler(
                targetLookupService,
                Classifier,
                Resolver,
                SessionFactory,
                Logger,
                new ServedEtagComposer()
            );
        }

        public ConfigurableRelationalWriteExceptionClassifier Classifier { get; }

        public IRelationalDeleteConstraintResolver Resolver { get; }

        public RecordingLogger<DescriptorWriteHandler> Logger { get; }

        public IRelationalWriteSessionFactory SessionFactory { get; }

        public IRelationalWriteSession Session { get; }

        public MappingSet MappingSet { get; }

        public DescriptorWriteHandler Sut { get; }

        public void AssertDeleteFailureRolledBack()
        {
            A.CallTo(() => SessionFactory.CreateAsync(A<CanonicalWriteContext>._, A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
            A.CallTo(() => Session.CommitAsync(A<CancellationToken>._)).MustNotHaveHappened();
            A.CallTo(() => Session.RollbackAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        }

        private static MappingSet CreateMappingSet(SqlDialect dialect)
        {
            var resourceKey = new ResourceKeyEntry(1, _descriptorResource, "1.0.0", true);
            var rootTable = new DbTableModel(
                new DbTableName(new DbSchemaName("edfi"), "EducationOrganizationCategoryDescriptor"),
                new JsonPathExpression("$", []),
                new TableKey(
                    "PK_EducationOrganizationCategoryDescriptor",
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
            );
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
                        new ConcreteResourceModel(
                            resourceKey,
                            ResourceStorageKind.SharedDescriptorTable,
                            resourceModel
                        ),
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
    }

    private sealed class ThrowingRelationalCommandExecutor(SqlDialect dialect, DbException exception)
        : IRelationalCommandExecutor
    {
        public SqlDialect Dialect { get; } = dialect;

        public Task<TResult> ExecuteReaderAsync<TResult>(
            RelationalCommand command,
            Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw exception;
        }
    }

    private sealed class StubDbException(string message) : DbException(message);
}
