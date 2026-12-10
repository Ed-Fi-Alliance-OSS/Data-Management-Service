// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Postgresql;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Unit.TestSupport;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.DocumentCache;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// The cutover leaves no coexistence arm: the natural-key resolver is the only reference resolver the backend and
/// its providers can compose.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_The_Backend_And_Provider_Assemblies
{
    [Test]
    public void It_implements_the_reference_resolver_only_with_the_natural_key_resolver()
    {
        Type[] implementations =
        [
            .. new[]
            {
                typeof(NaturalKeyReferenceResolver).Assembly,
                typeof(EdFi.DataManagementService.Backend.Postgresql.PostgresqlNaturalKeyLookupCommandBuilder).Assembly,
                typeof(EdFi.DataManagementService.Backend.Mssql.MssqlNaturalKeyLookupCommandBuilder).Assembly,
            }.SelectMany(assembly =>
                assembly
                    .GetTypes()
                    .Where(type => !type.IsInterface && typeof(IReferenceResolver).IsAssignableFrom(type))
            ),
        ];

        implementations.Should().Equal(typeof(NaturalKeyReferenceResolver));
    }
}

[TestFixture]
[Parallelizable]
public class Given_ReferenceResolver_Service_Collection_Extensions
{
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void It_resolves_enabled_provider_read_acceleration_with_an_optional_supervisor(
        bool sqlServer,
        bool registerSupervisor
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (sqlServer)
        {
            services.AddMssqlReferenceResolver();
        }
        else
        {
            services.AddPostgresqlReferenceResolver();
        }
        services.Configure<DocumentCacheOptions>(options => options.ReadAcceleration.Enabled = true);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(A.Fake<IDataStoreSelection>());
        services.AddSingleton(A.Fake<IDocumentCacheTargetRegistry>());
        services.AddSingleton(A.Fake<IDocumentCacheReadLookupAdapter>());
        services.AddSingleton(A.Fake<IDocumentCacheMaterializer>());
        services.AddSingleton(A.Fake<IDocumentCacheWriter>());
        services.AddSingleton(A.Fake<IDocumentCacheReadTelemetry>());
        services.AddSingleton(A.Fake<IDocumentCacheProjectionTargetDiagnosticSink>());
        if (registerSupervisor)
        {
            services.AddSingleton(A.Fake<IDocumentCacheProjectionSupervisor>());
        }
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        using var scope = provider.CreateScope();

        scope
            .ServiceProvider.GetRequiredService<IDocumentCacheReadAccelerationCoordinator>()
            .Should()
            .BeOfType<DocumentCacheReadAccelerationCoordinator>();
        scope
            .ServiceProvider.GetService<IDocumentCacheProjectionSupervisor>()
            .Should()
            .Be(
                registerSupervisor ? provider.GetRequiredService<IDocumentCacheProjectionSupervisor>() : null
            );
    }

    [Test]
    public void It_routes_unavailable_canonical_write_warnings_to_the_registered_logger()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(A.Fake<IReadableProfileProjector>());
        var logger = new CanonicalWriteRecordingLogger();
        services.AddSingleton<ILogger<CanonicalWriteTelemetry>>(logger);
        services.AddReferenceResolver<
            ThrowingNaturalKeyLookupCommandBuilder,
            TestRelationalCommandExecutor,
            TestRelationalWriteSessionFactory,
            TestDocumentHydrator,
            TestSessionDocumentHydrator
        >();
        using var serviceProvider = BuildServiceProvider(services);

        serviceProvider
            .GetRequiredService<ICanonicalWriteTelemetry>()
            .RecordUnavailable(
                new CanonicalWriteContext(
                    new QualifiedResourceName("ed-fi", "School"),
                    CanonicalWriteOperation.Put,
                    CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql),
                    null
                ),
                CanonicalWriteUnavailableReason.ObservationFailed
            );

        logger
            .Warnings.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("postgresql")
            .And.Contain("ed-fi.School")
            .And.Contain("observationFailed");
    }

    private sealed class CanonicalWriteRecordingLogger : ILogger<CanonicalWriteTelemetry>
    {
        public List<string> Warnings { get; } = [];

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
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Test]
    public void It_registers_the_relational_access_seam_for_dialect_composition()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(A.Fake<IReadableProfileProjector>());

        services.AddReferenceResolver<
            ThrowingNaturalKeyLookupCommandBuilder,
            TestRelationalCommandExecutor,
            TestRelationalWriteSessionFactory,
            TestDocumentHydrator,
            TestSessionDocumentHydrator
        >();

        using var serviceProvider = BuildServiceProvider(services);
        using var scope = serviceProvider.CreateScope();

        var commandExecutor = scope.ServiceProvider.GetRequiredService<IRelationalCommandExecutor>();
        var parameterConfigurator =
            scope.ServiceProvider.GetRequiredService<IRelationalParameterConfigurator>();
        var writeSessionFactory = scope.ServiceProvider.GetRequiredService<IRelationalWriteSessionFactory>();
        var documentHydrator = scope.ServiceProvider.GetRequiredService<IDocumentHydrator>();
        var writeFlattener = scope.ServiceProvider.GetRequiredService<IRelationalWriteFlattener>();
        var sessionDocumentHydrator = scope.ServiceProvider.GetRequiredService<ISessionDocumentHydrator>();
        var readMaterializer = scope.ServiceProvider.GetRequiredService<IRelationalReadMaterializer>();
        var documentCacheMaterializationDataStore =
            scope.ServiceProvider.GetRequiredService<IDocumentCacheMaterializationDataStore>();
        var documentCacheSourceMetadataReader =
            scope.ServiceProvider.GetRequiredService<IDocumentCacheSourceMetadataReader>();
        var documentCacheDescriptorHydrator =
            scope.ServiceProvider.GetRequiredService<IDocumentCacheDescriptorHydrator>();
        var documentCacheMaterializer =
            scope.ServiceProvider.GetRequiredService<IDocumentCacheMaterializer>();
        var documentCacheWriterRetryAdapter =
            scope.ServiceProvider.GetRequiredService<IDocumentCacheWriterRetryAdapter>();
        var readTargetLookupService =
            scope.ServiceProvider.GetRequiredService<IRelationalReadTargetLookupService>();
        var singleRecordRelationshipAuthorizationExecutor =
            scope.ServiceProvider.GetRequiredService<ISingleRecordRelationshipAuthorizationExecutor>();
        var ownershipAuthorizationExecutor =
            scope.ServiceProvider.GetRequiredService<IOwnershipAuthorizationExecutor>();
        var relationshipAuthorizationProviderFailureExtractor =
            scope.ServiceProvider.GetRequiredService<IRelationshipAuthorizationProviderFailureExtractor>();
        var documentCacheReadAccelerationCoordinator =
            scope.ServiceProvider.GetRequiredService<IDocumentCacheReadAccelerationCoordinator>();
        var currentStateLoader =
            scope.ServiceProvider.GetRequiredService<IRelationalWriteCurrentStateLoader>();
        var noProfileMergeSynthesizer =
            scope.ServiceProvider.GetRequiredService<IRelationalWriteNoProfileMergeSynthesizer>();
        var noProfilePersister = scope.ServiceProvider.GetRequiredService<IRelationalWritePersister>();
        var writeExceptionClassifier =
            scope.ServiceProvider.GetRequiredService<IRelationalWriteExceptionClassifier>();
        var deleteConstraintResolver =
            scope.ServiceProvider.GetRequiredService<IRelationalDeleteConstraintResolver>();
        var descriptorReadHandler = scope.ServiceProvider.GetRequiredService<IDescriptorReadHandler>();
        var descriptorWriteHandler = scope.ServiceProvider.GetRequiredService<IDescriptorWriteHandler>();
        var targetLookupService =
            scope.ServiceProvider.GetRequiredService<IRelationalWriteTargetLookupService>();
        var writeExecutor = scope.ServiceProvider.GetRequiredService<IRelationalWriteExecutor>();
        var currentEtagPreconditionChecker =
            scope.ServiceProvider.GetRequiredService<IRelationalCurrentEtagPreconditionChecker>();
        var deleteEtagPreconditionChecker =
            scope.ServiceProvider.GetRequiredService<IRelationalDeleteEtagPreconditionChecker>();
        var edOrgAuthorizationElementResolutionCache =
            scope.ServiceProvider.GetRequiredService<RelationalEdOrgAuthorizationElementResolutionCache>();
        var edOrgAuthorizationSubjectSelector =
            scope.ServiceProvider.GetRequiredService<RelationalEdOrgAuthorizationSubjectSelector>();
        var referenceResolver = scope.ServiceProvider.GetRequiredService<IReferenceResolver>();
        var lookupCommandBuilder =
            scope.ServiceProvider.GetRequiredService<INaturalKeyLookupCommandBuilder>();
        var mapFactory = scope.ServiceProvider.GetRequiredService<IResolvedDocumentReferenceMapFactory>();

        commandExecutor.Should().BeOfType<TestRelationalCommandExecutor>();
        // Registered so the repository's own resolution cannot fail once the ReadSingle gate opens: an
        // unregistered executor would surface as a container error on the first ownership-configured read
        // rather than at composition time.
        ownershipAuthorizationExecutor.Should().BeOfType<OwnershipAuthorizationExecutor>();
        parameterConfigurator.Should().BeOfType<DefaultRelationalParameterConfigurator>();
        writeSessionFactory.Should().BeOfType<TestRelationalWriteSessionFactory>();
        documentHydrator.Should().BeOfType<TestDocumentHydrator>();
        writeFlattener.Should().BeOfType<RelationalWriteFlattener>();
        sessionDocumentHydrator.Should().BeOfType<TestSessionDocumentHydrator>();
        readMaterializer.Should().BeOfType<RelationalReadMaterializer>();
        documentCacheMaterializationDataStore
            .Should()
            .BeOfType<AmbientDocumentCacheMaterializationDataStore>();
        documentCacheSourceMetadataReader.Should().BeOfType<DocumentCacheSourceMetadataReader>();
        documentCacheDescriptorHydrator.Should().BeOfType<DocumentCacheDescriptorHydrator>();
        documentCacheMaterializer.Should().BeOfType<DocumentCacheMaterializer>();
        documentCacheWriterRetryAdapter.Should().BeOfType<DocumentCacheWriterRetryAdapter>();
        scope.ServiceProvider.GetService<IDocumentCacheReadLookupAdapter>().Should().BeNull();
        documentCacheReadAccelerationCoordinator
            .Should()
            .BeSameAs(PassthroughDocumentCacheReadAccelerationCoordinator.Instance);
        scope.ServiceProvider.GetService<IDocumentCacheWriter>().Should().BeNull();
        readTargetLookupService.Should().BeOfType<RelationalReadTargetLookupService>();
        singleRecordRelationshipAuthorizationExecutor
            .Should()
            .BeOfType<SingleRecordRelationshipAuthorizationExecutor>();
        relationshipAuthorizationProviderFailureExtractor
            .Should()
            .BeOfType<DefaultRelationshipAuthorizationProviderFailureExtractor>();
        currentStateLoader.Should().BeOfType<RelationalWriteCurrentStateLoader>();
        noProfileMergeSynthesizer.Should().BeOfType<RelationalWriteNoProfileMergeSynthesizer>();
        noProfilePersister.Should().BeOfType<RelationalWriteNoProfilePersister>();
        writeExceptionClassifier.Should().BeOfType<NoOpRelationalWriteExceptionClassifier>();
        deleteConstraintResolver.Should().BeOfType<RelationalDeleteConstraintResolver>();
        descriptorReadHandler.Should().BeOfType<DescriptorReadHandler>();
        descriptorWriteHandler.Should().BeOfType<DescriptorWriteHandler>();
        targetLookupService.Should().BeOfType<RelationalWriteTargetLookupService>();
        writeExecutor.Should().BeOfType<DefaultRelationalWriteExecutor>();
        currentEtagPreconditionChecker.Should().BeOfType<RelationalCurrentEtagPreconditionChecker>();
        deleteEtagPreconditionChecker.Should().BeOfType<RelationalCurrentEtagPreconditionChecker>();
        deleteEtagPreconditionChecker.Should().BeSameAs(currentEtagPreconditionChecker);
        edOrgAuthorizationElementResolutionCache.Should().NotBeNull();
        edOrgAuthorizationSubjectSelector.Should().NotBeNull();
        referenceResolver.Should().BeOfType<NaturalKeyReferenceResolver>();
        lookupCommandBuilder.Should().BeOfType<ThrowingNaturalKeyLookupCommandBuilder>();
        mapFactory.Should().BeOfType<ResolvedDocumentReferenceMapFactory>();
    }

    [Test]
    public void It_composes_the_natural_key_resolver_as_the_only_reference_resolver()
    {
        var services = new ServiceCollection();

        services.AddReferenceResolver<
            ThrowingNaturalKeyLookupCommandBuilder,
            TestRelationalCommandExecutor,
            TestRelationalWriteSessionFactory,
            TestDocumentHydrator,
            TestSessionDocumentHydrator
        >();

        var resolver = services
            .Should()
            .ContainSingle(d => d.ServiceType == typeof(IReferenceResolver))
            .Subject;
        resolver.Lifetime.Should().Be(ServiceLifetime.Scoped);
        resolver.ImplementationType.Should().Be<NaturalKeyReferenceResolver>();

        var builder = services
            .Should()
            .ContainSingle(d => d.ServiceType == typeof(INaturalKeyLookupCommandBuilder))
            .Subject;
        builder.Lifetime.Should().Be(ServiceLifetime.Singleton);
        builder.ImplementationType.Should().Be<ThrowingNaturalKeyLookupCommandBuilder>();

        var mapFactory = services
            .Should()
            .ContainSingle(d => d.ServiceType == typeof(IResolvedDocumentReferenceMapFactory))
            .Subject;
        mapFactory.Lifetime.Should().Be(ServiceLifetime.Singleton);
        mapFactory.ImplementationType.Should().Be<ResolvedDocumentReferenceMapFactory>();
    }

    [Test]
    public void DocumentCacheMaterializer_ServiceRegistration_registers_the_materializer_without_cross_story_call_sites()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(A.Fake<IReadableProfileProjector>());

        services.AddReferenceResolver<
            ThrowingNaturalKeyLookupCommandBuilder,
            TestRelationalCommandExecutor,
            TestRelationalWriteSessionFactory,
            TestDocumentHydrator,
            TestSessionDocumentHydrator
        >();

        services
            .Where(descriptor =>
                descriptor.ServiceType == typeof(IDocumentCacheMaterializer)
                || descriptor.ServiceType == typeof(IDocumentCacheMaterializationDataStore)
                || descriptor.ServiceType == typeof(IDocumentCacheSourceMetadataReader)
                || descriptor.ServiceType == typeof(IDocumentCacheDescriptorHydrator)
            )
            .Should()
            .AllSatisfy(descriptor => descriptor.Lifetime.Should().Be(ServiceLifetime.Scoped));

        services
            .Select(descriptor => descriptor.ServiceType.FullName ?? descriptor.ServiceType.Name)
            .Should()
            .NotContain(serviceTypeName =>
                serviceTypeName.Contains("DocumentCacheTarget", StringComparison.Ordinal)
                || serviceTypeName.Contains("DocumentProjectionWork", StringComparison.Ordinal)
                || serviceTypeName.Contains("Lifecycle", StringComparison.Ordinal)
                || serviceTypeName.Contains("Kafka", StringComparison.Ordinal)
            );

        using var serviceProvider = BuildServiceProvider(services);
        using var scope = serviceProvider.CreateScope();

        scope
            .ServiceProvider.GetRequiredService<IDocumentCacheSourceMetadataReader>()
            .Should()
            .BeOfType<DocumentCacheSourceMetadataReader>();
        scope
            .ServiceProvider.GetRequiredService<IDocumentCacheDescriptorHydrator>()
            .Should()
            .BeOfType<DocumentCacheDescriptorHydrator>();
        scope
            .ServiceProvider.GetRequiredService<IDocumentCacheMaterializer>()
            .Should()
            .BeOfType<DocumentCacheMaterializer>();
        scope.ServiceProvider.GetService<IDocumentCacheWriter>().Should().BeNull();
    }

    [Test]
    public void DocumentCacheWriter_ServiceRegistration_registers_shared_retry_adapter_without_provider_writer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(A.Fake<IReadableProfileProjector>());

        services.AddReferenceResolver<
            ThrowingNaturalKeyLookupCommandBuilder,
            TestRelationalCommandExecutor,
            TestRelationalWriteSessionFactory,
            TestDocumentHydrator,
            TestSessionDocumentHydrator
        >();

        ServiceDescriptor retryDescriptor = services.Single(descriptor =>
            descriptor.ServiceType == typeof(IDocumentCacheWriterRetryAdapter)
        );

        retryDescriptor.Lifetime.Should().Be(ServiceLifetime.Scoped);
        retryDescriptor.ImplementationType.Should().Be<DocumentCacheWriterRetryAdapter>();
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IDocumentCacheWriter));

        using var serviceProvider = BuildServiceProvider(services);
        using var scope = serviceProvider.CreateScope();

        scope
            .ServiceProvider.GetRequiredService<IDocumentCacheWriterRetryAdapter>()
            .Should()
            .BeOfType<DocumentCacheWriterRetryAdapter>();
        scope.ServiceProvider.GetService<IDocumentCacheWriter>().Should().BeNull();
    }

    [Test]
    public void It_registers_the_delete_constraint_resolver_as_a_singleton_shared_across_scopes()
    {
        // The resolver caches its per-model-set index in a ConditionalWeakTable; registering as
        // Singleton (rather than Scoped, which is the default for this composition surface) is
        // what lets the cache survive beyond a single request. Asserting both lifetime and
        // instance identity pins the decision so a future "make everything Scoped" sweep doesn't
        // silently defeat the cache.
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(A.Fake<IReadableProfileProjector>());

        services.AddReferenceResolver<
            ThrowingNaturalKeyLookupCommandBuilder,
            TestRelationalCommandExecutor,
            TestRelationalWriteSessionFactory,
            TestDocumentHydrator,
            TestSessionDocumentHydrator
        >();

        var descriptor = services.Single(s => s.ServiceType == typeof(IRelationalDeleteConstraintResolver));
        descriptor.Lifetime.Should().Be(ServiceLifetime.Singleton);
        descriptor.ImplementationType.Should().Be<RelationalDeleteConstraintResolver>();

        using var serviceProvider = BuildServiceProvider(services);
        using var firstScope = serviceProvider.CreateScope();
        using var secondScope = serviceProvider.CreateScope();

        var firstResolver =
            firstScope.ServiceProvider.GetRequiredService<IRelationalDeleteConstraintResolver>();
        var secondResolver =
            secondScope.ServiceProvider.GetRequiredService<IRelationalDeleteConstraintResolver>();

        firstResolver.Should().BeSameAs(secondResolver);
    }

    private static ServiceProvider BuildServiceProvider(IServiceCollection services)
    {
        // The Backend's reference-resolver registration tree includes the read materializer,
        // which depends on Core-owned IDocumentLinkSlugResolver and bound ResourceLinksOptions.
        // Provide stubs so the composition surface validates end-to-end without pulling in the
        // full Core DI extension.
        services.TryAddSingleton(new DeadlockRetrySettings());
        services.TryAddSingleton<IDocumentLinkSlugResolver, NoLinkSlugResolver>();
        services.TryAddSingleton<IDocumentCacheProjectionSupervisor, StubDocumentCacheProjectionSupervisor>();
        services.TryAddSingleton<IDocumentCacheTargetRegistry, StubDocumentCacheTargetRegistry>();
        services.TryAddSingleton<IDocumentProjectionWorkPager, StubDocumentProjectionWorkPager>();
        services.TryAddSingleton(A.Fake<IDocumentCacheAdministrativeMutex>());
        services.TryAddSingleton(A.Fake<IDocumentCacheAdministrativePrimitives>());
        services.TryAddSingleton(A.Fake<IDocumentCacheProviderCommandTimeoutClassifier>());
        services.AddOptions<ResourceLinksOptions>();

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
    }

    private sealed class NoLinkSlugResolver : IDocumentLinkSlugResolver
    {
        public DocumentLinkSlugTriple Resolve(MappingSet mappingSet, short resourceKeyId) =>
            throw new InvalidOperationException("NoLinkSlugResolver is unused in composition-surface tests.");
    }

    private sealed class StubDocumentCacheProjectionSupervisor : IDocumentCacheProjectionSupervisor
    {
        public System.Collections.Immutable.ImmutableArray<DocumentCacheProjectionTargetRuntimeContext> CurrentTargetContexts =>
            [];

        public Task<DocumentCacheTargetRegistrySnapshot> RefreshAsync(
            DocumentCacheTargetRefreshReason reason,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Stub supervisor is unused in composition-surface tests.");
    }

    private sealed class StubDocumentCacheTargetRegistry : IDocumentCacheTargetRegistry
    {
        private static readonly DateTimeOffset ObservedAt = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

        public DocumentCacheTargetRegistrySnapshot CurrentSnapshot { get; } = new([], ObservedAt);

        public DocumentCacheTargetRuntimeSnapshot CurrentRuntimeSnapshot { get; } = new([], ObservedAt);

        public Task<DocumentCacheTargetRegistrySnapshot> RefreshAsync(
            DocumentCacheTargetRefreshReason reason,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Stub registry is unused in composition-surface tests.");
    }

    private sealed class StubDocumentProjectionWorkPager : IDocumentProjectionWorkPager
    {
        public RelationalProviderToken ProviderToken => RelationalProviderToken.Postgresql;

        public Task<DocumentProjectionWorkPage> ReadPageAsync(
            DocumentProjectionWorkPageRequest request,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Stub work pager is unused in composition-surface tests.");
    }

    private sealed class TestRelationalCommandExecutor : IRelationalCommandExecutor
    {
        public SqlDialect Dialect => SqlDialect.Pgsql;

        public Task<TResult> ExecuteReaderAsync<TResult>(
            RelationalCommand command,
            Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
            CancellationToken cancellationToken = default
        )
        {
            throw new NotSupportedException();
        }
    }

    private sealed class TestRelationalWriteSessionFactory : IRelationalWriteSessionFactory
    {
        public Task<IRelationalWriteSession> CreateAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class TestSessionDocumentHydrator : ISessionDocumentHydrator
    {
        public Task<HydratedPage> HydrateAsync(
            IRelationalWriteSession writeSession,
            ResourceReadPlan plan,
            PageKeysetSpec keyset,
            HydrationExecutionOptions executionOptions,
            CancellationToken cancellationToken = default
        )
        {
            throw new NotSupportedException();
        }
    }

    private sealed class TestDocumentHydrator : IDocumentHydrator
    {
        public Task<HydratedPage> HydrateAsync(
            ResourceReadPlan plan,
            PageKeysetSpec keyset,
            HydrationExecutionOptions executionOptions,
            CancellationToken ct
        )
        {
            throw new NotSupportedException();
        }
    }
}
