// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Handler;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.ResourceLoadOrder;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Telemetry;
using EdFi.DataManagementService.Core.Tests.Unit.Middleware;
using EdFi.DataManagementService.Core.Tests.Unit.Profile;
using EdFi.DataManagementService.Core.Tests.Unit.TestSupport;
using EdFi.DataManagementService.Core.Validation;
using EdFi.DataManagementService.CustomValidation;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Polly;
using Polly.CircuitBreaker;

namespace EdFi.DataManagementService.Core.Tests.Unit.Pipeline;

[TestFixture]
[Parallelizable]
public class PipelineOrderingTests
{
    /// <summary>
    /// The steps a pipeline factory actually built, as constructed instances. Most fixtures here
    /// only compare step types, but a step configured by a constructor argument can only be checked
    /// by exercising the instance the factory produced.
    /// </summary>
    private static List<IPipelineStep> GetSteps(ApiService apiService, string factoryMethodName)
    {
        var method = typeof(ApiService).GetMethod(
            factoryMethodName,
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        method.Should().NotBeNull($"{factoryMethodName} should exist on ApiService");

        var pipeline = (PipelineProvider)method!.Invoke(apiService, null)!;
        var field = typeof(PipelineProvider)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .SingleOrDefault(info => info.FieldType == typeof(List<IPipelineStep>));

        field.Should().NotBeNull("PipelineProvider should store its steps for execution");

        return (List<IPipelineStep>)field!.GetValue(pipeline)!;
    }

    private static List<Type> GetStepTypes(ApiService apiService, string factoryMethodName)
    {
        return GetSteps(apiService, factoryMethodName).Select(step => step.GetType()).ToList();
    }

    /// <summary>
    /// Every zero-argument pipeline factory on <see cref="ApiService" />, found by reflection so
    /// that a gate over "every pipeline that does X" cannot miss one composed later.
    /// </summary>
    private static IEnumerable<string> PipelineFactoryMethodNames() =>
        typeof(ApiService)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(method =>
                method.Name.StartsWith("Create", StringComparison.Ordinal)
                && method.Name.EndsWith("Pipeline", StringComparison.Ordinal)
                && method.GetParameters().Length == 0
                && method.ReturnType == typeof(PipelineProvider)
            )
            .Select(method => method.Name);

    /// <summary>
    /// The steps that decide whether the request names a real project namespace and resource. None of
    /// them opens a database connection.
    /// </summary>
    private static readonly Type[] EndpointValidationPhase =
    [
        typeof(ApiSchemaValidationMiddleware),
        typeof(ProvideApiSchemaMiddleware),
        typeof(ValidateEndpointMiddleware),
    ];

    /// <summary>
    /// The steps that read the selected database, in dependency order.
    /// </summary>
    private static readonly Type[] DatabaseValidationPhase =
    [
        typeof(ValidateDatabaseFingerprintMiddleware),
        typeof(ValidateResourceKeySeedMiddleware),
        typeof(ResolveMappingSetMiddleware),
    ];

    private static int FirstIndexOfPhase(List<Type> stepTypes, Type[] phase)
    {
        int first = phase
            .Select(stepType => stepTypes.IndexOf(stepType))
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();

        first.Should().BeGreaterThanOrEqualTo(0, "the phase must be present to be ordered");
        return first;
    }

    private static int LastIndexOfPhase(List<Type> stepTypes, Type[] phase)
    {
        int last = phase.Select(stepType => stepTypes.IndexOf(stepType)).Max();

        last.Should().BeGreaterThanOrEqualTo(0, "the phase must be present to be ordered");
        return last;
    }

    [TestFixture]
    [Parallelizable]
    public class Given_The_Query_Pipeline : PipelineOrderingTests
    {
        private List<Type> _stepTypes = [];

        [SetUp]
        public void Setup()
        {
            var services = new ServiceCollection();

            services.Configure<JwtAuthenticationOptions>(options => { });
            services.AddTransient<JwtAuthenticationMiddleware>();
            services.AddTransient<IJwtValidationService>(_ => A.Fake<IJwtValidationService>());
            services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
                NullLogger<JwtAuthenticationMiddleware>.Instance
            );

            services.AddTransient<ResolveDataStoreMiddleware>();
            services.AddSingleton<IApplicationContextProvider>(A.Fake<IApplicationContextProvider>());
            services.AddSingleton<IDataStoreProvider>(A.Fake<IDataStoreProvider>());
            services.AddSingleton<IDataStoreSelection>(A.Fake<IDataStoreSelection>());
            services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
                NullLogger<ResolveDataStoreMiddleware>.Instance
            );

            var appSettingsOptions = Options.Create(
                new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
            );
            services.AddSingleton(appSettingsOptions);
            services.AddSingleton<IDatabaseFingerprintReader, NullDatabaseFingerprintReader>();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(new CacheSettings());
            services.AddSingleton<DatabaseFingerprintProvider>();
            services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
            services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
                NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
            );

            TestHelper.AddResourceKeyValidationServices(services);

            TestHelper.AddMappingSetResolutionServices(services);

            TestHelper.AddCollectionPagingTelemetry(services);

            services.AddSingleton<IProfileService>(A.Fake<IProfileService>());
            services.AddTransient<ProfileResolutionMiddleware>();
            services.AddTransient<AssignedProfileGuardMiddleware>();
            services.AddTransient<ILogger<AssignedProfileGuardMiddleware>>(_ =>
                NullLogger<AssignedProfileGuardMiddleware>.Instance
            );
            services.AddTransient<ILogger<ProfileResolutionMiddleware>>(_ =>
                NullLogger<ProfileResolutionMiddleware>.Instance
            );

            var serviceProvider = services.BuildServiceProvider();

            var apiService = new ApiService(
                A.Fake<IApiSchemaProvider>(),
                A.Fake<IEffectiveApiSchemaProvider>(),
                A.Fake<IClaimSetProvider>(),
                A.Fake<IDocumentValidator>(),
                A.Fake<IEqualityConstraintValidator>(),
                A.Fake<IDecimalValidator>(),
                NullLogger<ApiService>.Instance,
                NullLoggerFactory.Instance,
                appSettingsOptions,
                ResiliencePipeline.Empty,
                A.Fake<ResourceLoadOrderCalculator>(),
                serviceProvider,
                A.Fake<IServiceScopeFactory>(),
                A.Fake<CachedClaimSetProvider>(),
                A.Fake<IResourceDependencyGraphMLFactory>(),
                A.Fake<IProfileService>(),
                new CircuitBreakerSettings(),
                TestHelper.CreateNoOpIdentityTenantSnapshot()
            );

            _stepTypes = GetStepTypes(apiService, "CreateQueryPipeline");
        }

        [Test]
        public void It_contains_ValidateDatabaseFingerprintMiddleware()
        {
            _stepTypes.Should().Contain(typeof(ValidateDatabaseFingerprintMiddleware));
        }

        [Test]
        public void It_places_parse_path_after_resolve_data_store()
        {
            var resolveIndex = _stepTypes.IndexOf(typeof(ResolveDataStoreMiddleware));
            var parsePathIndex = _stepTypes.IndexOf(typeof(ParsePathMiddleware));

            resolveIndex.Should().BeGreaterThanOrEqualTo(0);
            parsePathIndex
                .Should()
                .BeGreaterThan(
                    resolveIndex,
                    "ParsePathMiddleware must come after ResolveDataStoreMiddleware"
                );
        }

        [Test]
        public void It_places_fingerprint_validation_after_parse_path()
        {
            var parsePathIndex = _stepTypes.IndexOf(typeof(ParsePathMiddleware));
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));

            parsePathIndex.Should().BeGreaterThanOrEqualTo(0);
            fingerprintIndex
                .Should()
                .BeGreaterThan(
                    parsePathIndex,
                    "ValidateDatabaseFingerprintMiddleware must come after ParsePathMiddleware"
                );
        }

        [Test]
        public void It_places_fingerprint_validation_after_the_endpoint_validation_phase()
        {
            var validateEndpointIndex = _stepTypes.IndexOf(typeof(ValidateEndpointMiddleware));
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));

            validateEndpointIndex.Should().BeGreaterThanOrEqualTo(0);
            fingerprintIndex
                .Should()
                .BeGreaterThan(
                    validateEndpointIndex,
                    "an unroutable request must receive its endpoint 404 rather than a database availability error"
                );
        }

        [Test]
        public void It_contains_ValidateResourceKeySeedMiddleware()
        {
            _stepTypes.Should().Contain(typeof(ValidateResourceKeySeedMiddleware));
        }

        [Test]
        public void It_places_resource_key_validation_after_fingerprint_validation()
        {
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));

            fingerprintIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeGreaterThan(
                    fingerprintIndex,
                    "ValidateResourceKeySeedMiddleware must come after ValidateDatabaseFingerprintMiddleware"
                );
        }

        [Test]
        public void It_places_resource_key_validation_after_the_endpoint_validation_phase()
        {
            var validateEndpointIndex = _stepTypes.IndexOf(typeof(ValidateEndpointMiddleware));
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));

            validateEndpointIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeGreaterThan(
                    validateEndpointIndex,
                    "an unroutable request must receive its endpoint 404 rather than a resource-key seed error"
                );
        }

        [Test]
        public void It_contains_ResolveMappingSetMiddleware()
        {
            _stepTypes.Should().Contain(typeof(ResolveMappingSetMiddleware));
        }

        [Test]
        public void It_places_resolve_mapping_set_after_resource_key_validation()
        {
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));
            var mappingSetIndex = _stepTypes.IndexOf(typeof(ResolveMappingSetMiddleware));

            resourceKeyIndex.Should().BeGreaterThanOrEqualTo(0);
            mappingSetIndex
                .Should()
                .BeGreaterThan(
                    resourceKeyIndex,
                    "ResolveMappingSetMiddleware must come after ValidateResourceKeySeedMiddleware"
                );
        }

        [Test]
        public void It_places_resolve_mapping_set_after_the_endpoint_validation_phase()
        {
            var validateEndpointIndex = _stepTypes.IndexOf(typeof(ValidateEndpointMiddleware));
            var mappingSetIndex = _stepTypes.IndexOf(typeof(ResolveMappingSetMiddleware));

            validateEndpointIndex.Should().BeGreaterThanOrEqualTo(0);
            mappingSetIndex
                .Should()
                .BeGreaterThan(
                    validateEndpointIndex,
                    "an unroutable request must receive its endpoint 404 rather than a mapping-set error"
                );
        }

        /// <summary>
        /// Endpoint validation reads only IApiSchemaProvider.IsSchemaValid, the startup-built effective
        /// schema documents, and the parsed path, so hoisting it ahead of the database phase gives it no
        /// database dependency. Pinning that here keeps a future step from acquiring one silently.
        /// </summary>
        [Test]
        public void It_places_the_whole_endpoint_phase_before_the_whole_database_phase()
        {
            _stepTypes.Should().ContainInOrder(EndpointValidationPhase);
            _stepTypes.Should().ContainInOrder(DatabaseValidationPhase);

            LastIndexOfPhase(_stepTypes, EndpointValidationPhase)
                .Should()
                .BeLessThan(FirstIndexOfPhase(_stepTypes, DatabaseValidationPhase));
        }
    }

    /// <summary>
    /// The partitions pipeline is the GET-many pipeline with its paging validation and hydrating
    /// handler replaced. Asserting the whole composed sequence against the query pipeline's, rather
    /// than spot-checking a few steps, is what makes a boundary set provably calculated over the same
    /// authorized candidate relation a page of the same request would be selected from: a step silently
    /// added to or dropped from either one fails here.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_The_Partitions_Pipeline : PipelineOrderingTests
    {
        private List<Type> _partitionStepTypes = [];
        private List<Type> _queryStepTypes = [];

        [SetUp]
        public void Setup()
        {
            _partitionStepTypes = GetRoutedResourcePipelineStepTypes("CreateGetPartitionsPipeline");
            _queryStepTypes = GetRoutedResourcePipelineStepTypes("CreateQueryPipeline");
        }

        /// <summary>
        /// The two substitutions that turn a query pipeline step into its partitions counterpart.
        /// </summary>
        private static Type SubstitutePartitionStep(Type queryStepType)
        {
            if (queryStepType == typeof(ValidateQueryMiddleware))
            {
                return typeof(ValidatePartitionQueryMiddleware);
            }

            if (queryStepType == typeof(QueryRequestHandler))
            {
                return typeof(PartitionRequestHandler);
            }

            return queryStepType;
        }

        [Test]
        public void It_differs_from_the_query_pipeline_only_in_its_validation_and_handler()
        {
            _partitionStepTypes.Should().Equal([.. _queryStepTypes.Select(SubstitutePartitionStep)]);
        }

        // The candidate relation is authorized before the boundary statement runs, exactly as it is
        // before a page is selected.
        [Test]
        public void It_places_authorization_between_validation_and_the_handler()
        {
            var validationIndex = _partitionStepTypes.IndexOf(typeof(ValidatePartitionQueryMiddleware));
            var authorizationIndex = _partitionStepTypes.IndexOf(
                typeof(ResourceActionAuthorizationMiddleware)
            );
            var filtersIndex = _partitionStepTypes.IndexOf(typeof(ProvideAuthorizationFiltersMiddleware));
            var handlerIndex = _partitionStepTypes.IndexOf(typeof(PartitionRequestHandler));

            validationIndex.Should().BeGreaterThanOrEqualTo(0);
            authorizationIndex.Should().BeGreaterThan(validationIndex);
            filtersIndex.Should().BeGreaterThan(authorizationIndex);
            handlerIndex.Should().BeGreaterThan(filtersIndex);
        }

        // This pipeline only ever serves GET, so the middleware that rejects a method for an operation
        // has nothing to do here. A write method never reaches it: dispatch routes writes to their own
        // pipelines, where that middleware answers with the partitions Allow set.
        [Test]
        public void It_omits_route_semantics_validation()
        {
            _partitionStepTypes.Should().NotContain(typeof(ValidateRouteSemanticsMiddleware));
        }

        [Test]
        public void It_never_validates_page_paging()
        {
            _partitionStepTypes.Should().NotContain(typeof(ValidateQueryMiddleware));
            _partitionStepTypes.Should().NotContain(typeof(QueryRequestHandler));
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_The_Tracked_Changes_Pipeline : PipelineOrderingTests
    {
        private List<Type> _stepTypes = [];

        [SetUp]
        public void Setup()
        {
            var services = new ServiceCollection();

            services.Configure<JwtAuthenticationOptions>(options => { });
            services.AddTransient<JwtAuthenticationMiddleware>();
            services.AddTransient<IJwtValidationService>(_ => A.Fake<IJwtValidationService>());
            services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
                NullLogger<JwtAuthenticationMiddleware>.Instance
            );

            services.AddTransient<ResolveDataStoreMiddleware>();
            services.AddSingleton<IApplicationContextProvider>(A.Fake<IApplicationContextProvider>());
            services.AddSingleton<IDataStoreProvider>(A.Fake<IDataStoreProvider>());
            services.AddSingleton<IDataStoreSelection>(A.Fake<IDataStoreSelection>());
            services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
                NullLogger<ResolveDataStoreMiddleware>.Instance
            );

            var appSettingsOptions = Options.Create(
                new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
            );
            services.AddSingleton(appSettingsOptions);
            services.AddSingleton<IDatabaseFingerprintReader, NullDatabaseFingerprintReader>();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(new CacheSettings());
            services.AddSingleton<DatabaseFingerprintProvider>();
            services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
            services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
                NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
            );

            TestHelper.AddResourceKeyValidationServices(services);

            TestHelper.AddMappingSetResolutionServices(services);

            TestHelper.AddCollectionPagingTelemetry(services);

            services.AddTransient<AssignedProfileGuardMiddleware>();
            services.AddTransient<ILogger<AssignedProfileGuardMiddleware>>(_ =>
                NullLogger<AssignedProfileGuardMiddleware>.Instance
            );
            services.AddSingleton(A.Fake<IProfileService>());

            var serviceProvider = services.BuildServiceProvider();

            var apiService = new ApiService(
                A.Fake<IApiSchemaProvider>(),
                A.Fake<IEffectiveApiSchemaProvider>(),
                A.Fake<IClaimSetProvider>(),
                A.Fake<IDocumentValidator>(),
                A.Fake<IEqualityConstraintValidator>(),
                A.Fake<IDecimalValidator>(),
                NullLogger<ApiService>.Instance,
                NullLoggerFactory.Instance,
                appSettingsOptions,
                ResiliencePipeline.Empty,
                A.Fake<ResourceLoadOrderCalculator>(),
                serviceProvider,
                A.Fake<IServiceScopeFactory>(),
                A.Fake<CachedClaimSetProvider>(),
                A.Fake<IResourceDependencyGraphMLFactory>(),
                A.Fake<IProfileService>(),
                new CircuitBreakerSettings(),
                TestHelper.CreateNoOpIdentityTenantSnapshot()
            );

            _stepTypes = GetStepTypes(apiService, "CreateGetTrackedChangesPipeline");
        }

        [Test]
        public void It_contains_ValidateResourceKeySeedMiddleware()
        {
            _stepTypes.Should().Contain(typeof(ValidateResourceKeySeedMiddleware));
        }

        [Test]
        public void It_places_resource_key_validation_after_fingerprint_validation()
        {
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));

            fingerprintIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeGreaterThan(
                    fingerprintIndex,
                    "ValidateResourceKeySeedMiddleware must come after ValidateDatabaseFingerprintMiddleware"
                );
        }

        [Test]
        public void It_places_resource_key_validation_before_mapping_set_resolution()
        {
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));
            var mappingSetIndex = _stepTypes.IndexOf(typeof(ResolveMappingSetMiddleware));

            resourceKeyIndex.Should().BeGreaterThanOrEqualTo(0);
            mappingSetIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeLessThan(
                    mappingSetIndex,
                    "ValidateResourceKeySeedMiddleware must validate the database seed before mapping-set resolution"
                );
        }

        [Test]
        public void It_places_query_validation_before_the_handler()
        {
            var queryValidationIndex = _stepTypes.IndexOf(typeof(ValidateQueryMiddleware));
            var handlerIndex = _stepTypes.IndexOf(typeof(TrackedChangeQueryRequestHandler));

            queryValidationIndex.Should().BeGreaterThanOrEqualTo(0);
            handlerIndex.Should().BeGreaterThanOrEqualTo(0);
            queryValidationIndex
                .Should()
                .BeLessThan(
                    handlerIndex,
                    "query parameters must be validated before repository request construction"
                );
        }
    }

    /// <summary>
    /// Builds a routed-resource pipeline through the real ApiService factory, so the composed sequence
    /// under test is the one production builds.
    /// </summary>
    private static List<Type> GetRoutedResourcePipelineStepTypes(string factoryMethodName) =>
        GetStepTypes(BuildRoutedResourceApiService(), factoryMethodName);

    /// <summary>
    /// The real ApiService, with <paramref name="collectionPagingTelemetry" /> registered as the
    /// telemetry its pipeline factories resolve.
    /// </summary>
    private static ApiService BuildRoutedResourceApiService(
        ICollectionPagingTelemetry? collectionPagingTelemetry = null,
        IDocumentValidator? documentValidator = null,
        IEffectiveApiSchemaProvider? effectiveApiSchemaProvider = null,
        bool bypassTypeCoercion = false
    )
    {
        var services = new ServiceCollection();

        services.Configure<JwtAuthenticationOptions>(options => { });
        services.AddTransient<JwtAuthenticationMiddleware>();
        services.AddTransient<IJwtValidationService>(_ => A.Fake<IJwtValidationService>());
        services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
            NullLogger<JwtAuthenticationMiddleware>.Instance
        );

        services.AddTransient<ResolveDataStoreMiddleware>();
        services.AddSingleton<IApplicationContextProvider>(A.Fake<IApplicationContextProvider>());
        services.AddSingleton<IDataStoreProvider>(A.Fake<IDataStoreProvider>());
        services.AddSingleton<IDataStoreSelection>(A.Fake<IDataStoreSelection>());
        services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
            NullLogger<ResolveDataStoreMiddleware>.Instance
        );

        var appSettingsOptions = Options.Create(
            new AppSettings
            {
                AllowIdentityUpdateOverrides = "",
                MaskRequestBodyInLogs = false,
                BypassTypeCoercion = bypassTypeCoercion,
            }
        );
        services.AddSingleton(appSettingsOptions);
        services.AddSingleton<IDatabaseFingerprintReader, NullDatabaseFingerprintReader>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new CacheSettings());
        services.AddSingleton<DatabaseFingerprintProvider>();
        services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
        services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
            NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
        );

        TestHelper.AddResourceKeyValidationServices(services);
        TestHelper.AddMappingSetResolutionServices(services);

        services.AddSingleton(collectionPagingTelemetry ?? NoOpCollectionPagingTelemetry.Instance);

        services.AddSingleton<IProfileService>(A.Fake<IProfileService>());
        services.AddTransient<ProfileResolutionMiddleware>();
        services.AddTransient<AssignedProfileGuardMiddleware>();
        services.AddTransient<ILogger<AssignedProfileGuardMiddleware>>(_ =>
            NullLogger<AssignedProfileGuardMiddleware>.Instance
        );
        services.AddTransient<ILogger<ProfileResolutionMiddleware>>(_ =>
            NullLogger<ProfileResolutionMiddleware>.Instance
        );

        services.AddSingleton<ICompiledSchemaCache>(A.Fake<ICompiledSchemaCache>());
        services.AddTransient<ProfileWritePipelineMiddleware>();
        services.AddTransient<ILogger<ProfileWritePipelineMiddleware>>(_ =>
            NullLogger<ProfileWritePipelineMiddleware>.Instance
        );

        // The two pipelines that read the database without resolving a routed resource are built from
        // this same service provider, so every pipeline that selects a target can be compared here.
        services.AddSingleton(A.Fake<ITokenInfoRelationalMappingSetResolver>());
        services.AddSingleton(A.Fake<IClaimSetProvider>());
        services.AddTransient<GetTokenInfoHandler>();
        services.AddTransient<ILogger<GetTokenInfoHandler>>(_ => NullLogger<GetTokenInfoHandler>.Instance);
        services.AddTransient<AvailableChangeVersionsHandler>();
        services.AddTransient<ILogger<AvailableChangeVersionsHandler>>(_ =>
            NullLogger<AvailableChangeVersionsHandler>.Instance
        );

        // The projection pipeline reads the database too, so it is built from the same provider.
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ResolveEducationOrganizationProjectionTargetMiddleware>();
        services.AddSingleton<ValidateEducationOrganizationProjectionTargetSchemaMiddleware>();
        services.AddSingleton<ResolveEducationOrganizationProjectionMappingSetMiddleware>();

        var serviceProvider = services.BuildServiceProvider();

        return new ApiService(
            A.Fake<IApiSchemaProvider>(),
            effectiveApiSchemaProvider ?? A.Fake<IEffectiveApiSchemaProvider>(),
            A.Fake<IClaimSetProvider>(),
            documentValidator ?? A.Fake<IDocumentValidator>(),
            A.Fake<IEqualityConstraintValidator>(),
            A.Fake<IDecimalValidator>(),
            NullLogger<ApiService>.Instance,
            NullLoggerFactory.Instance,
            appSettingsOptions,
            ResiliencePipeline.Empty,
            A.Fake<ResourceLoadOrderCalculator>(),
            serviceProvider,
            A.Fake<IServiceScopeFactory>(),
            A.Fake<CachedClaimSetProvider>(),
            A.Fake<IResourceDependencyGraphMLFactory>(),
            A.Fake<IProfileService>(),
            new CircuitBreakerSettings(),
            TestHelper.CreateNoOpIdentityTenantSnapshot()
        );
    }

    /// <summary>
    /// The resource pipelines that resolve no profile refuse a client with a rejected profile
    /// assigned. The guard sits where the other resource pipelines resolve the profile,
    /// and every resource pipeline runs exactly one of the two.
    /// </summary>
    [TestFixture]
    public class Given_The_Assigned_Profile_Guard : PipelineOrderingTests
    {
        [Test]
        public void It_guards_a_delete_after_database_validation_and_before_resource_authorization()
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes("CreateDeleteByIdPipeline");

            int guardIndex = stepTypes.IndexOf(typeof(AssignedProfileGuardMiddleware));
            guardIndex.Should().BeGreaterThan(stepTypes.IndexOf(typeof(ResolveMappingSetMiddleware)));
            guardIndex.Should().BeLessThan(stepTypes.IndexOf(typeof(BuildResourceInfoMiddleware)));
            guardIndex.Should().BeLessThan(stepTypes.IndexOf(typeof(ResourceActionAuthorizationMiddleware)));
            guardIndex.Should().BeLessThan(stepTypes.IndexOf(typeof(DeleteByIdHandler)));
        }

        [Test]
        public void It_guards_a_change_query_after_query_validation_and_before_resource_authorization()
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes("CreateGetTrackedChangesPipeline");

            int guardIndex = stepTypes.IndexOf(typeof(AssignedProfileGuardMiddleware));
            guardIndex.Should().BeGreaterThan(stepTypes.IndexOf(typeof(ValidateQueryMiddleware)));
            guardIndex.Should().BeLessThan(stepTypes.IndexOf(typeof(ResourceActionAuthorizationMiddleware)));
            guardIndex.Should().BeLessThan(stepTypes.IndexOf(typeof(TrackedChangeQueryRequestHandler)));
        }

        [TestCase("CreateUpsertPipeline", typeof(ProfileResolutionMiddleware))]
        [TestCase("CreateUpdatePipeline", typeof(ProfileResolutionMiddleware))]
        [TestCase("CreateGetByIdPipeline", typeof(ProfileResolutionMiddleware))]
        [TestCase("CreateQueryPipeline", typeof(ProfileResolutionMiddleware))]
        [TestCase("CreateGetPartitionsPipeline", typeof(ProfileResolutionMiddleware))]
        [TestCase("CreateDeleteByIdPipeline", typeof(AssignedProfileGuardMiddleware))]
        [TestCase("CreateGetTrackedChangesPipeline", typeof(AssignedProfileGuardMiddleware))]
        public void It_runs_exactly_one_profile_step_in_each_resource_pipeline(
            string factoryMethodName,
            Type expectedStep
        )
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            stepTypes
                .Where(type =>
                    type == typeof(ProfileResolutionMiddleware)
                    || type == typeof(AssignedProfileGuardMiddleware)
                )
                .Should()
                .Equal(expectedStep);
        }
    }

    /// <summary>
    /// The query-validation step is the only instrumented type with two construction sites, and the
    /// Change Query one must stay uncounted: those endpoints do not page by cursor at all, so a
    /// /deletes?limit=abc fault is not a collection read.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_The_Shared_Query_Validation_Step : PipelineOrderingTests
    {
        /// <summary>
        /// Whether the query-validation step a pipeline factory composed counts its rejections as
        /// collection-paging traffic.
        /// </summary>
        /// <remarks>
        /// Exercises the instance the real factory produced, which is the only way to see a difference
        /// that lives entirely in a constructor argument. The step is executed directly rather than
        /// through the whole pipeline so the assertion depends on nothing before it.
        /// </remarks>
        private static async Task<IReadOnlyList<CollectionPagingMeasurement>> RecordRejectionFrom(
            string factoryMethodName
        )
        {
            RecordingCollectionPagingTelemetry telemetry = new();
            List<IPipelineStep> steps = GetSteps(BuildRoutedResourceApiService(telemetry), factoryMethodName);
            IPipelineStep validation = steps.OfType<ValidateQueryMiddleware>().Single();

            FrontendRequest frontendRequest = new(
                Path: "/ed-fi/academicWeeks",
                Form: null,
                Headers: [],
                QueryParameters: new Dictionary<string, string>(StringComparer.Ordinal) { ["limit"] = "-1" },
                TraceId: new TraceId("pipeline-composition"),
                RouteQualifiers: []
            );
            RequestInfo requestInfo = new(
                frontendRequest,
                RequestMethod.GET,
                TestHelper.ServiceProviderWithEffectiveTarget()
            );

            await validation.Execute(requestInfo, TestHelper.NullNext);

            // Proves the step really answered the request. Without this an empty recorder could mean
            // the fault never reached a rejecting exit at all.
            requestInfo.FrontendResponse.StatusCode.Should().Be(400);

            return telemetry.Measurements;
        }

        [Test]
        public async Task It_counts_a_get_many_rejection()
        {
            IReadOnlyList<CollectionPagingMeasurement> measurements = await RecordRejectionFrom(
                "CreateQueryPipeline"
            );

            measurements.Should().ContainSingle().Which.Outcome.Should().Be("validation_rejected");
        }

        // The guard against a wiring change at the tracked-changes construction site silently folding
        // Change Query faults into the collection-paging rejection rate, which would move every
        // dashboard built on it with no other symptom.
        [Test]
        public async Task It_counts_nothing_for_a_change_query_rejection()
        {
            IReadOnlyList<CollectionPagingMeasurement> measurements = await RecordRejectionFrom(
                "CreateGetTrackedChangesPipeline"
            );

            measurements.Should().BeEmpty();
        }
    }

    /// <summary>
    /// The endpoint phase decides whether the request names a real resource and needs no database; the
    /// database phase reads the selected database. Every pipeline that performs both must run them in
    /// that order, so an unroutable request answers its endpoint 404 rather than whichever database
    /// validation would have failed first. Asserting it per factory rather than once keeps a newly
    /// added or recomposed pipeline from quietly reverting the dependency.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_A_Pipeline_That_Performs_Both_Validation_Phases : PipelineOrderingTests
    {
        private const string Reason =
            "endpoint validation opens no database connection, so it must answer before the database phase";

        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        public void It_places_the_whole_endpoint_phase_before_the_whole_database_phase(
            string factoryMethodName
        )
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            LastIndexOfPhase(stepTypes, EndpointValidationPhase)
                .Should()
                .BeLessThan(FirstIndexOfPhase(stepTypes, DatabaseValidationPhase), Reason);
        }

        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        public void It_keeps_the_endpoint_phase_in_its_declared_order(string factoryMethodName)
        {
            GetRoutedResourcePipelineStepTypes(factoryMethodName)
                .Should()
                .ContainInOrder(EndpointValidationPhase);
        }

        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        public void It_keeps_the_database_phase_in_dependency_order(string factoryMethodName)
        {
            GetRoutedResourcePipelineStepTypes(factoryMethodName)
                .Should()
                .ContainInOrder(DatabaseValidationPhase);
        }

        /// <summary>
        /// Path parsing supplies the components endpoint validation reads, so it stays ahead of both
        /// phases on the pipelines that perform it.
        /// </summary>
        [TestCase("CreateGetByIdPipeline", typeof(ParsePathMiddleware))]
        [TestCase("CreateQueryPipeline", typeof(ParsePathMiddleware))]
        [TestCase("CreateGetPartitionsPipeline", typeof(ParsePathMiddleware))]
        [TestCase("CreateUpsertPipeline", typeof(ParsePathMiddleware))]
        [TestCase("CreateUpdatePipeline", typeof(ParsePathMiddleware))]
        [TestCase("CreateDeleteByIdPipeline", typeof(ParsePathMiddleware))]
        [TestCase("CreateGetTrackedChangesPipeline", typeof(ParseTrackedChangePathMiddleware))]
        public void It_parses_the_path_before_the_endpoint_phase(string factoryMethodName, Type pathStep)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var pathIndex = stepTypes.IndexOf(pathStep);

            pathIndex.Should().BeGreaterThanOrEqualTo(0);
            pathIndex
                .Should()
                .BeLessThan(
                    FirstIndexOfPhase(stepTypes, EndpointValidationPhase),
                    "endpoint validation resolves the project namespace and resource from the parsed path"
                );
        }
    }

    /// <summary>
    /// Every pipeline that reads a database chooses which one before the database phase, and does so
    /// under the routing policy its endpoint declares. The policy lives on the constructed step, so
    /// these assertions read the instance the factory produced rather than only its type.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_A_Pipeline_That_Selects_A_Target : PipelineOrderingTests
    {
        private static readonly string[] ReadFactories =
        [
            "CreateGetByIdPipeline",
            "CreateQueryPipeline",
            "CreateGetPartitionsPipeline",
            "CreateGetTrackedChangesPipeline",
            "CreateGetAvailableChangeVersionsPipeline",
        ];

        private static readonly string[] MutationFactories =
        [
            "CreateUpsertPipeline",
            "CreateUpdatePipeline",
            "CreateDeleteByIdPipeline",
        ];

        private static DerivativeRoutingPolicy PolicyOf(string factoryMethodName)
        {
            var steps = GetSteps(BuildRoutedResourceApiService(), factoryMethodName);
            var selectionSteps = steps.OfType<SelectEffectiveDataStoreTargetMiddleware>().ToList();

            selectionSteps
                .Should()
                .HaveCount(1, "a request must be routed to exactly one database, exactly once");

            var policyField = typeof(SelectEffectiveDataStoreTargetMiddleware)
                .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .SingleOrDefault(info => info.FieldType == typeof(DerivativeRoutingPolicy));

            policyField.Should().NotBeNull("the selection step is configured with a routing policy");

            return (DerivativeRoutingPolicy)policyField!.GetValue(selectionSteps[0])!;
        }

        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        [TestCase("CreateGetTokenInfoPipeline")]
        [TestCase("CreateGetAvailableChangeVersionsPipeline")]
        public void It_selects_a_target_before_the_database_phase(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var selectionIndex = stepTypes.IndexOf(typeof(SelectEffectiveDataStoreTargetMiddleware));

            selectionIndex.Should().BeGreaterThanOrEqualTo(0);
            selectionIndex
                .Should()
                .BeLessThan(
                    FirstIndexOfPhase(stepTypes, DatabaseValidationPhase),
                    "database validation must describe the database the request is served from"
                );
        }

        /// <summary>
        /// The query-validation step resolves the page anchor from the change-version window and the
        /// effective target, reading the target off the request scope with GetRequiredService. That
        /// throws when no target has been recorded, so composing validation ahead of selection would
        /// fault every request these pipelines serve. Pinned structurally because the failure is a
        /// composition-order mistake, not one any single step's own tests could catch.
        /// </summary>
        /// <remarks>
        /// The set is derived rather than listed, for the same reason
        /// <see cref="It_covers_every_pipeline_that_performs_database_validation" /> derives its own: a
        /// pipeline composed later inherits the ordering assertion instead of needing a case remembered
        /// for it. The database-phase gates do not cover this on their own — a pipeline that validates a
        /// query without also validating the database is policed by neither of them.
        /// </remarks>
        [Test]
        public void It_selects_a_target_before_query_validation()
        {
            Type[] queryValidationSteps =
            [
                typeof(ValidateQueryMiddleware),
                typeof(ValidatePartitionQueryMiddleware),
            ];

            string[] expectedQueryValidatingFactories =
            [
                "CreateQueryPipeline",
                "CreateGetPartitionsPipeline",
                "CreateGetTrackedChangesPipeline",
            ];

            List<string> queryValidatingFactories = [];

            foreach (string factoryMethodName in PipelineFactoryMethodNames())
            {
                var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
                var validationIndex = stepTypes.FindIndex(queryValidationSteps.Contains);

                if (validationIndex < 0)
                {
                    continue;
                }

                queryValidatingFactories.Add(factoryMethodName);

                var selectionIndex = stepTypes.IndexOf(typeof(SelectEffectiveDataStoreTargetMiddleware));

                selectionIndex.Should().BeGreaterThanOrEqualTo(0, $"{factoryMethodName} selects a target");
                selectionIndex
                    .Should()
                    .BeLessThan(
                        validationIndex,
                        $"{factoryMethodName} resolves the page anchor from the effective target, "
                            + "which must already be recorded"
                    );
            }

            queryValidatingFactories
                .Should()
                .BeEquivalentTo(
                    expectedQueryValidatingFactories,
                    "the ordering assertion above applies to whatever composes a query-validation step; "
                        + "this list is what makes a pipeline newly acquiring one visible"
                );
        }

        /// <summary>
        /// Selection needs the resolved parent and reads no schema of its own, so it belongs after the
        /// endpoint phase: an unroutable request still answers its endpoint 404.
        /// </summary>
        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        public void It_selects_a_target_after_the_endpoint_phase(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            stepTypes
                .IndexOf(typeof(SelectEffectiveDataStoreTargetMiddleware))
                .Should()
                .BeGreaterThan(LastIndexOfPhase(stepTypes, EndpointValidationPhase));
        }

        /// <summary>
        /// A write that asks for a snapshot is rejected before route semantics, so the answer names the
        /// reason the client can act on rather than a second method complaint about the same request.
        /// </summary>
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        public void It_selects_a_target_before_route_semantics_on_a_mutation(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            stepTypes
                .IndexOf(typeof(SelectEffectiveDataStoreTargetMiddleware))
                .Should()
                .BeLessThan(stepTypes.IndexOf(typeof(ValidateRouteSemanticsMiddleware)));
        }

        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        [TestCase("CreateGetAvailableChangeVersionsPipeline")]
        public void It_gives_a_read_the_snapshot_and_replica_eligible_policy(string factoryMethodName)
        {
            PolicyOf(factoryMethodName)
                .Should()
                .Be(
                    new DerivativeRoutingPolicy(
                        DatabaseAccessIntent.ReadOnly,
                        SnapshotEligibility.Allowed,
                        ReplicaEligibility.Allowed
                    )
                );
        }

        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        public void It_gives_a_mutation_the_snapshot_rejecting_policy(string factoryMethodName)
        {
            PolicyOf(factoryMethodName)
                .Should()
                .Be(
                    new DerivativeRoutingPolicy(
                        DatabaseAccessIntent.ReadWrite,
                        SnapshotEligibility.RejectedAsMutation,
                        ReplicaEligibility.NotApplicable
                    )
                );
        }

        /// <summary>
        /// Token introspection reads the database, but neither derivative applies to it: a snapshot of
        /// client configuration is not something a client asks for, and the read is not one a replica
        /// is meant to serve.
        /// </summary>
        [Test]
        public void It_gives_token_introspection_the_primary_only_policy()
        {
            PolicyOf("CreateGetTokenInfoPipeline")
                .Should()
                .Be(
                    new DerivativeRoutingPolicy(
                        DatabaseAccessIntent.ReadOnly,
                        SnapshotEligibility.NotApplicable,
                        ReplicaEligibility.NotApplicable
                    )
                );
        }

        /// <summary>
        /// The projection reads the primary only: a snapshot request is ignored and a configured read
        /// replica is never chosen, so every page of a walk reads the same database the digest
        /// describes.
        /// </summary>
        [Test]
        public void It_gives_the_education_organization_projection_the_primary_only_policy()
        {
            PolicyOf("CreateEducationOrganizationProjectionPipeline")
                .Should()
                .Be(
                    new DerivativeRoutingPolicy(
                        DatabaseAccessIntent.ReadOnly,
                        SnapshotEligibility.NotApplicable,
                        ReplicaEligibility.NotApplicable
                    )
                );
        }

        /// <summary>
        /// The lists above must between them name every pipeline that runs the database phase, so a
        /// newly added one cannot go unpoliced.
        /// </summary>
        [Test]
        public void It_covers_every_pipeline_that_performs_database_validation()
        {
            string[] policed =
            [
                .. ReadFactories,
                .. MutationFactories,
                "CreateGetTokenInfoPipeline",
                "CreateEducationOrganizationProjectionPipeline",
            ];

            // The projection validates the fingerprint with its own step, which answers in the
            // projection's taxonomy, so both steps mark a pipeline that reads the database.
            var databaseReadingFactories = PipelineFactoryMethodNames()
                .Where(name =>
                {
                    var stepTypes = GetRoutedResourcePipelineStepTypes(name);
                    return stepTypes.Contains(typeof(ValidateDatabaseFingerprintMiddleware))
                        || stepTypes.Contains(
                            typeof(ValidateEducationOrganizationProjectionTargetSchemaMiddleware)
                        );
                })
                .ToList();

            databaseReadingFactories.Should().BeEquivalentTo(policed);
        }
    }

    /// <summary>
    /// A mutation pipeline rejects an invalid route shape before it reads the database, so an invalid
    /// collection DELETE, collection PUT, or item POST answers its route-semantics 405 rather than a
    /// database availability error.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_A_Mutation_Pipeline : PipelineOrderingTests
    {
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        public void It_places_route_semantics_validation_between_the_two_phases(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var routeSemanticsIndex = stepTypes.IndexOf(typeof(ValidateRouteSemanticsMiddleware));

            routeSemanticsIndex.Should().BeGreaterThanOrEqualTo(0);
            routeSemanticsIndex.Should().BeGreaterThan(LastIndexOfPhase(stepTypes, EndpointValidationPhase));
            routeSemanticsIndex
                .Should()
                .BeLessThan(
                    FirstIndexOfPhase(stepTypes, DatabaseValidationPhase),
                    "an invalid mutation route shape must answer 405 without reading the database"
                );
        }
    }

    /// <summary>
    /// The two method-not-allowed pipelines answer without reaching a backend, so they carry the
    /// endpoint phase and none of the database phase. Their terminal is reached only once the endpoint
    /// is known to exist, which is what reproduces ODS/API's existence-then-method ordering.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_A_Method_Not_Allowed_Pipeline : PipelineOrderingTests
    {
        [TestCase("CreateMethodNotAllowedPipeline")]
        [TestCase("CreateTrackedChangeMethodNotAllowedPipeline")]
        public void It_performs_no_database_validation(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            stepTypes.Should().NotContain(DatabaseValidationPhase);
        }

        /// <summary>
        /// These pipelines open no database, so there is nothing to route: adding a selection step
        /// would assign a target nothing reads, and would make a snapshot request on an unsupported
        /// method answer the snapshot rejection instead of 405.
        /// </summary>
        [TestCase("CreateMethodNotAllowedPipeline")]
        [TestCase("CreateTrackedChangeMethodNotAllowedPipeline")]
        public void It_selects_no_target(string factoryMethodName)
        {
            GetRoutedResourcePipelineStepTypes(factoryMethodName)
                .Should()
                .NotContain(typeof(SelectEffectiveDataStoreTargetMiddleware));
        }

        [TestCase("CreateMethodNotAllowedPipeline")]
        [TestCase("CreateTrackedChangeMethodNotAllowedPipeline")]
        public void It_keeps_the_endpoint_phase_before_the_terminal(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            stepTypes.Should().ContainInOrder(EndpointValidationPhase);
            LastIndexOfPhase(stepTypes, EndpointValidationPhase)
                .Should()
                .BeLessThan(
                    stepTypes.IndexOf(typeof(MethodNotAllowedMiddleware)),
                    "an unknown resource answers 404 rather than 405"
                );
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_The_Routed_Resource_Pipelines : PipelineOrderingTests
    {
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        public void It_places_the_application_context_gate_immediately_after_strategy_selection(
            string factoryMethodName
        )
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var authorizationIndex = stepTypes.IndexOf(typeof(ResourceActionAuthorizationMiddleware));
            var requirementIndex = stepTypes.LastIndexOf(typeof(ApplicationContextRequirementMiddleware));

            authorizationIndex.Should().BeGreaterThanOrEqualTo(0);
            requirementIndex
                .Should()
                .Be(
                    authorizationIndex + 1,
                    "the selected strategies must be available before application context is demanded"
                );
        }

        [Test]
        public void It_places_the_POST_demand_after_authentication_and_before_profile_resolution()
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes("CreateUpsertPipeline");
            var authenticationIndex = stepTypes.IndexOf(typeof(JwtAuthenticationMiddleware));
            var requirementIndex = stepTypes.IndexOf(typeof(ApplicationContextRequirementMiddleware));
            var profileIndex = stepTypes.IndexOf(typeof(ProfileResolutionMiddleware));

            requirementIndex.Should().BeGreaterThan(authenticationIndex);
            requirementIndex.Should().BeLessThan(profileIndex);
        }

        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        public void It_places_validate_route_semantics_after_validate_endpoint(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var validateEndpointIndex = stepTypes.IndexOf(typeof(ValidateEndpointMiddleware));
            var validateRouteSemanticsIndex = stepTypes.IndexOf(typeof(ValidateRouteSemanticsMiddleware));

            validateEndpointIndex.Should().BeGreaterThanOrEqualTo(0);
            validateRouteSemanticsIndex.Should().BeGreaterThanOrEqualTo(0);
            validateRouteSemanticsIndex
                .Should()
                .BeGreaterThan(
                    validateEndpointIndex,
                    "ValidateRouteSemanticsMiddleware must run after ValidateEndpointMiddleware"
                );
        }

        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        public void It_places_validate_route_semantics_before_body_parsing_on_body_write_pipelines(
            string factoryMethodName
        )
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var validateRouteSemanticsIndex = stepTypes.IndexOf(typeof(ValidateRouteSemanticsMiddleware));
            var parseBodyIndex = stepTypes.IndexOf(typeof(ParseBodyMiddleware));

            validateRouteSemanticsIndex.Should().BeGreaterThanOrEqualTo(0);
            parseBodyIndex.Should().BeGreaterThanOrEqualTo(0);
            validateRouteSemanticsIndex
                .Should()
                .BeLessThan(
                    parseBodyIndex,
                    "ValidateRouteSemanticsMiddleware must reject invalid write route semantics before request body parsing"
                );
        }

        // "Immediately after authorization filters" and "immediately before the terminal handler"
        // both have to hold for the slot to be pinned exactly: a step merely somewhere after
        // ProvideAuthorizationFiltersMiddleware and somewhere before the handler could still drift
        // to a different position without either relative-ordering test noticing.
        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        public void It_places_custom_resource_validation_immediately_after_authorization_filters_and_immediately_before_the_terminal_handler(
            string factoryMethodName
        )
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            var authorizationFiltersIndex = stepTypes.IndexOf(typeof(ProvideAuthorizationFiltersMiddleware));
            var customValidationIndex = stepTypes.IndexOf(typeof(CustomResourceValidationMiddleware));

            authorizationFiltersIndex.Should().BeGreaterThanOrEqualTo(0);
            customValidationIndex.Should().BeGreaterThanOrEqualTo(0);
            customValidationIndex
                .Should()
                .Be(
                    authorizationFiltersIndex + 1,
                    "CustomResourceValidationMiddleware must run immediately after ProvideAuthorizationFiltersMiddleware"
                );
            customValidationIndex
                .Should()
                .Be(
                    stepTypes.Count - 2,
                    "CustomResourceValidationMiddleware must run immediately before the terminal handler"
                );
        }

        // Custom validation is POST and PUT only. DELETE belongs in this list even though the
        // design treats it as a stated non-goal: without a case for it here, an implementation that
        // added the step to CreateDeleteByIdPipeline would satisfy every other criterion in this
        // epic and still pass.
        [TestCase("CreateGetByIdPipeline")]
        [TestCase("CreateQueryPipeline")]
        [TestCase("CreateDeleteByIdPipeline")]
        [TestCase("CreateGetPartitionsPipeline")]
        [TestCase("CreateGetTokenInfoPipeline")]
        [TestCase("CreateGetAvailableChangeVersionsPipeline")]
        [TestCase("CreateGetTrackedChangesPipeline")]
        [TestCase("CreateMethodNotAllowedPipeline")]
        [TestCase("CreateTrackedChangeMethodNotAllowedPipeline")]
        public void It_is_absent_from_every_non_write_pipeline(string factoryMethodName)
        {
            var stepTypes = GetRoutedResourcePipelineStepTypes(factoryMethodName);

            stepTypes.Should().NotContain(typeof(CustomResourceValidationMiddleware));
        }

        // The enum each write pipeline wires CustomResourceValidationMiddleware with is a
        // constructor argument fixed at the wiring site in ApiService.cs, so a test that news up the
        // middleware directly (as CustomResourceValidationMiddlewareTests does) cannot observe it. A
        // swapped or duplicated mapping between the two pipelines otherwise leaves every other test
        // in this plan green.
        [TestCase("CreateUpsertPipeline", CustomValidationOperation.Upsert)]
        [TestCase("CreateUpdatePipeline", CustomValidationOperation.Update)]
        public async Task It_wires_the_step_with_the_operation_matching_its_own_pipeline(
            string factoryMethodName,
            CustomValidationOperation expectedOperation
        )
        {
            var validator = new CustomResourceValidationMiddlewareTests.FakeValidator
            {
                AppliesTo = [new ValidatedResource("Ed-Fi", "School")],
            };
            var scopedServiceProvider = new ServiceCollection()
                .AddSingleton<ICustomResourceValidator>(validator)
                .BuildServiceProvider();

            IPipelineStep step = GetSteps(BuildRoutedResourceApiService(), factoryMethodName)
                .OfType<CustomResourceValidationMiddleware>()
                .Single();

            RequestInfo requestInfo = CustomResourceValidationMiddlewareTests.BuildRequestInfo(
                scopedServiceProvider
            );

            await step.Execute(requestInfo, TestHelper.NullNext);

            validator.ReceivedOperations.Should().ContainSingle().Which.Should().Be(expectedOperation);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_The_Get_Token_Info_Pipeline : PipelineOrderingTests
    {
        private List<Type> _stepTypes = [];

        [SetUp]
        public void Setup()
        {
            var services = new ServiceCollection();

            services.Configure<JwtAuthenticationOptions>(options => { });
            services.AddTransient<JwtAuthenticationMiddleware>();
            services.AddTransient<IJwtValidationService>(_ => A.Fake<IJwtValidationService>());
            services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
                NullLogger<JwtAuthenticationMiddleware>.Instance
            );

            services.AddTransient<ResolveDataStoreMiddleware>();
            services.AddSingleton<IApplicationContextProvider>(A.Fake<IApplicationContextProvider>());
            services.AddSingleton<IDataStoreProvider>(A.Fake<IDataStoreProvider>());
            services.AddSingleton<IDataStoreSelection>(A.Fake<IDataStoreSelection>());
            services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
                NullLogger<ResolveDataStoreMiddleware>.Instance
            );

            var appSettingsOptions = Options.Create(
                new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
            );
            services.AddSingleton(appSettingsOptions);
            services.AddSingleton<IDatabaseFingerprintReader, NullDatabaseFingerprintReader>();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(new CacheSettings());
            services.AddSingleton<DatabaseFingerprintProvider>();
            services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
            services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
                NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
            );

            TestHelper.AddResourceKeyValidationServices(services);

            var claimSetProvider = A.Fake<IClaimSetProvider>();
            var profileService = A.Fake<IProfileService>();
            services.AddSingleton(A.Fake<ITokenInfoRelationalMappingSetResolver>());

            services.AddSingleton(claimSetProvider);
            services.AddSingleton(profileService);
            services.AddTransient<GetTokenInfoHandler>();
            services.AddTransient<ILogger<GetTokenInfoHandler>>(_ =>
                NullLogger<GetTokenInfoHandler>.Instance
            );

            var serviceProvider = services.BuildServiceProvider();

            var apiService = new ApiService(
                A.Fake<IApiSchemaProvider>(),
                A.Fake<IEffectiveApiSchemaProvider>(),
                claimSetProvider,
                A.Fake<IDocumentValidator>(),
                A.Fake<IEqualityConstraintValidator>(),
                A.Fake<IDecimalValidator>(),
                NullLogger<ApiService>.Instance,
                NullLoggerFactory.Instance,
                appSettingsOptions,
                ResiliencePipeline.Empty,
                A.Fake<ResourceLoadOrderCalculator>(),
                serviceProvider,
                A.Fake<IServiceScopeFactory>(),
                A.Fake<CachedClaimSetProvider>(),
                A.Fake<IResourceDependencyGraphMLFactory>(),
                profileService,
                new CircuitBreakerSettings(),
                TestHelper.CreateNoOpIdentityTenantSnapshot()
            );

            _stepTypes = GetStepTypes(apiService, "CreateGetTokenInfoPipeline");
        }

        [Test]
        public void It_contains_ValidateDatabaseFingerprintMiddleware()
        {
            _stepTypes.Should().Contain(typeof(ValidateDatabaseFingerprintMiddleware));
        }

        [Test]
        public void It_omits_ParsePathMiddleware()
        {
            _stepTypes.Should().NotContain(typeof(ParsePathMiddleware));
        }

        [Test]
        public void It_defers_ResolveMappingSetMiddleware_until_a_relational_lookup_is_needed()
        {
            _stepTypes.Should().NotContain(typeof(ResolveMappingSetMiddleware));
        }

        [Test]
        public void It_places_fingerprint_validation_before_schema_dependent_middleware()
        {
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));
            var apiSchemaValidationIndex = _stepTypes.IndexOf(typeof(ApiSchemaValidationMiddleware));

            fingerprintIndex.Should().BeGreaterThanOrEqualTo(0);
            apiSchemaValidationIndex.Should().BeGreaterThanOrEqualTo(0);
            fingerprintIndex
                .Should()
                .BeLessThan(
                    apiSchemaValidationIndex,
                    "ValidateDatabaseFingerprintMiddleware must run before schema-dependent middleware"
                );
        }

        [Test]
        public void It_places_fingerprint_validation_before_GetTokenInfoHandler()
        {
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));
            var handlerIndex = _stepTypes.IndexOf(typeof(GetTokenInfoHandler));

            fingerprintIndex.Should().BeGreaterThanOrEqualTo(0);
            handlerIndex.Should().BeGreaterThanOrEqualTo(0);
            fingerprintIndex
                .Should()
                .BeLessThan(
                    handlerIndex,
                    "ValidateDatabaseFingerprintMiddleware must run before GetTokenInfoHandler"
                );
        }

        [Test]
        public void It_contains_ValidateResourceKeySeedMiddleware()
        {
            _stepTypes.Should().Contain(typeof(ValidateResourceKeySeedMiddleware));
        }

        [Test]
        public void It_places_resource_key_validation_after_fingerprint_validation()
        {
            var fingerprintIndex = _stepTypes.IndexOf(typeof(ValidateDatabaseFingerprintMiddleware));
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));

            fingerprintIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeGreaterThan(
                    fingerprintIndex,
                    "ValidateResourceKeySeedMiddleware must come after ValidateDatabaseFingerprintMiddleware"
                );
        }

        [Test]
        public void It_places_resource_key_validation_before_schema_dependent_middleware()
        {
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));
            var apiSchemaValidationIndex = _stepTypes.IndexOf(typeof(ApiSchemaValidationMiddleware));

            resourceKeyIndex.Should().BeGreaterThanOrEqualTo(0);
            apiSchemaValidationIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeLessThan(
                    apiSchemaValidationIndex,
                    "ValidateResourceKeySeedMiddleware must run before schema-dependent middleware"
                );
        }

        [Test]
        public void It_places_resource_key_validation_before_GetTokenInfoHandler()
        {
            var resourceKeyIndex = _stepTypes.IndexOf(typeof(ValidateResourceKeySeedMiddleware));
            var handlerIndex = _stepTypes.IndexOf(typeof(GetTokenInfoHandler));

            resourceKeyIndex.Should().BeGreaterThanOrEqualTo(0);
            handlerIndex.Should().BeGreaterThanOrEqualTo(0);
            resourceKeyIndex
                .Should()
                .BeLessThan(
                    handlerIndex,
                    "ValidateResourceKeySeedMiddleware must run before token_info can resolve relational mapping metadata"
                );
        }
    }

    /// <summary>
    /// The two pipelines that answer an unsupported HTTP method. They are near-identical by design and
    /// differ in exactly one step - the path parser - which no other test can see: the terminal's own
    /// unit tests build PathComponents by hand, and the frontend routing tests fake IApiService, so
    /// neither ever runs a parse step.
    ///
    /// The registrations below are deliberately smaller than every fixture above. Neither pipeline
    /// reaches a backend, so the fingerprint, resource-key-seed and mapping-set services are absent and
    /// resolution would fail outright if a future change put those steps back.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_The_Method_Not_Allowed_Pipelines : PipelineOrderingTests
    {
        private const string DataRoutePipeline = "CreateMethodNotAllowedPipeline";
        private const string TrackedChangePipeline = "CreateTrackedChangeMethodNotAllowedPipeline";

        internal static ApiService BuildApiServiceWith(CircuitBreakerSettings circuitBreakerSettings) =>
            BuildApiService(circuitBreakerSettings);

        private static ApiService BuildApiService() => BuildApiService(new CircuitBreakerSettings());

        private static ApiService BuildApiService(CircuitBreakerSettings circuitBreakerSettings)
        {
            var services = new ServiceCollection();

            services.AddTransient<JwtAuthenticationMiddleware>();
            services.AddTransient<IJwtValidationService>(_ => A.Fake<IJwtValidationService>());
            services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
                NullLogger<JwtAuthenticationMiddleware>.Instance
            );

            services.AddTransient<ResolveDataStoreMiddleware>();
            services.AddSingleton<IDataStoreProvider>(A.Fake<IDataStoreProvider>());
            services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
                NullLogger<ResolveDataStoreMiddleware>.Instance
            );

            var appSettingsOptions = Options.Create(
                new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
            );
            services.AddSingleton(appSettingsOptions);

            var serviceProvider = services.BuildServiceProvider();

            var apiService = new ApiService(
                A.Fake<IApiSchemaProvider>(),
                A.Fake<IEffectiveApiSchemaProvider>(),
                A.Fake<IClaimSetProvider>(),
                A.Fake<IDocumentValidator>(),
                A.Fake<IEqualityConstraintValidator>(),
                A.Fake<IDecimalValidator>(),
                NullLogger<ApiService>.Instance,
                NullLoggerFactory.Instance,
                appSettingsOptions,
                ResiliencePipeline.Empty,
                A.Fake<ResourceLoadOrderCalculator>(),
                serviceProvider,
                A.Fake<IServiceScopeFactory>(),
                A.Fake<CachedClaimSetProvider>(),
                A.Fake<IResourceDependencyGraphMLFactory>(),
                A.Fake<IProfileService>(),
                circuitBreakerSettings,
                TestHelper.CreateNoOpIdentityTenantSnapshot()
            );

            return apiService;
        }

        private static List<Type> GetMethodNotAllowedPipelineStepTypes(string factoryMethodName)
        {
            return GetStepTypes(BuildApiService(), factoryMethodName);
        }

        [Test]
        public void It_parses_the_data_path_in_the_data_route_pipeline()
        {
            // ParseTrackedChangePathMiddleware here instead would miss /ed-fi/schools, because its
            // regex requires a third segment, turning every collection-route 405 into a 404.
            GetMethodNotAllowedPipelineStepTypes(DataRoutePipeline)
                .Should()
                .Contain(typeof(ParsePathMiddleware));
        }

        [Test]
        public void It_parses_the_operation_suffix_in_the_tracked_change_pipeline()
        {
            // ParsePathMiddleware here instead would read "deletes" as a document id and reject it as
            // a malformed uuid, turning every tracked-change 405 into a 400.
            GetMethodNotAllowedPipelineStepTypes(TrackedChangePipeline)
                .Should()
                .Contain(typeof(ParseTrackedChangePathMiddleware));
        }

        [TestCase(DataRoutePipeline)]
        [TestCase(TrackedChangePipeline)]
        public void It_answers_405_only_after_the_endpoint_is_known_to_exist(string factoryMethodName)
        {
            var stepTypes = GetMethodNotAllowedPipelineStepTypes(factoryMethodName);
            var validateEndpointIndex = stepTypes.IndexOf(typeof(ValidateEndpointMiddleware));
            var terminalIndex = stepTypes.IndexOf(typeof(MethodNotAllowedMiddleware));

            validateEndpointIndex.Should().BeGreaterThanOrEqualTo(0);
            terminalIndex
                .Should()
                .BeGreaterThan(
                    validateEndpointIndex,
                    "an unknown project namespace or resource must answer 404 rather than 405, matching ODS/API's existence-then-method ordering"
                );
        }

        [TestCase(DataRoutePipeline)]
        [TestCase(TrackedChangePipeline)]
        public void It_contains_ResolveDataStoreMiddleware(string factoryMethodName)
        {
            GetMethodNotAllowedPipelineStepTypes(factoryMethodName)
                .Should()
                .Contain(
                    typeof(ResolveDataStoreMiddleware),
                    "an unsupported method must not answer 405 where the equivalent supported request answers 403 or 404 for want of an authorized or matching instance"
                );
        }

        /// <summary>
        /// The regression guard for the route-family discriminator. MethodNotAllowedMiddleware takes
        /// which family it terminates as a constructor argument, so no assertion over step types can
        /// see it wired, and the middleware's own tests pass the flag in themselves. This runs the
        /// terminal each factory actually built and reads the Allow header back off it, which is the
        /// only place a pipeline constructed with the wrong flag shows up.
        /// </summary>
        [TestCase(DataRoutePipeline, "GET, POST")]
        [TestCase(TrackedChangePipeline, "GET")]
        public async Task It_builds_the_terminal_for_its_own_route_family(
            string factoryMethodName,
            string expectedAllow
        )
        {
            IPipelineStep terminal = GetSteps(BuildApiService(), factoryMethodName)
                .Single(step => step is MethodNotAllowedMiddleware);

            // Both parse steps classify their path as the Collection operation, which is why the
            // terminal cannot read the route family off the request and has to be told at construction.
            RequestInfo requestInfo = No.RequestInfo("method-not-allowed-wiring-trace-id");
            requestInfo.Method = RequestMethod.UNSUPPORTED;
            requestInfo.UnsupportedMethodName = "PATCH";
            requestInfo.PathComponents = new(
                ProjectEndpointName: new("ed-fi"),
                EndpointName: new("schools"),
                Operation: ResourcePathOperation.Collection.Instance
            );

            await terminal.Execute(requestInfo, TestHelper.NullNext);

            requestInfo.FrontendResponse.StatusCode.Should().Be(405);
            requestInfo.FrontendResponse.Headers.Should().Contain("Allow", expectedAllow);
        }
    }

    /// <summary>
    /// The break duration reaches the exception middleware from configuration, and every one of the
    /// circuit-breaker settings is a bare number of seconds, so wiring the wrong one would compile,
    /// pass every other test, and quote a plausible-looking Retry-After that has nothing to do with
    /// how long the circuit stays open. The values below are deliberately distinct so only the
    /// intended setting can produce the expected header.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_The_Pipeline_Is_Built_With_Circuit_Breaker_Settings : PipelineOrderingTests
    {
        [Test]
        public async Task It_quotes_the_break_duration_as_retry_after_not_another_setting()
        {
            var apiService = Given_The_Method_Not_Allowed_Pipelines.BuildApiServiceWith(
                new CircuitBreakerSettings
                {
                    FailureRatio = 0.1,
                    SamplingDurationSeconds = 120,
                    MinimumThroughput = 20,
                    BreakDurationSeconds = 7,
                }
            );

            var exceptionMiddleware = GetSteps(apiService, "CreateMethodNotAllowedPipeline")
                .Single(step => step is CoreExceptionLoggingMiddleware);

            RequestInfo requestInfo = No.RequestInfo("circuit-break-duration-wiring-trace-id");
            await exceptionMiddleware.Execute(requestInfo, () =>
                throw new BrokenCircuitException("circuit is open")
            );

            requestInfo.FrontendResponse.StatusCode.Should().Be(503);
            requestInfo.FrontendResponse.Headers.Should().Contain("Retry-After", "7");
        }
    }

    /// <summary>
    /// The two identity pipelines. Neither reaches a physical data store or
    /// parses a resource path, so this fixture registers only what the identity-specific steps resolve
    /// from the request scope: JwtAuthenticationMiddleware and its IJwtValidationService.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_The_Identity_Pipelines : PipelineOrderingTests
    {
        /// <summary>
        /// The JSON-body identity pipeline's exact step order: the eight shared steps,
        /// then content-type, body parsing, duplicate-property checking, and the terminal handler.
        /// </summary>
        private static readonly Type[] _expectedJsonBodyStepTypes =
        [
            typeof(RequestResponseLoggingMiddleware),
            typeof(CoreExceptionLoggingMiddleware),
            typeof(TenantValidationMiddleware),
            typeof(JwtAuthenticationMiddleware),
            typeof(ValidateTenantExistsMiddleware),
            typeof(ValidateClientTenantBindingMiddleware),
            typeof(ServiceClaimAuthorizationMiddleware),
            typeof(IdentityOperationCapabilityMiddleware),
            typeof(ValidateContentTypeMiddleware),
            typeof(ParseBodyMiddleware),
            typeof(DuplicatePropertiesMiddleware),
            typeof(IdentityHandler),
        ];

        /// <summary>
        /// The body-less identity pipeline's exact step order: the same first eight
        /// steps as the JSON-body pipeline, then directly the terminal handler.
        /// </summary>
        private static readonly Type[] _expectedBodylessStepTypes =
        [
            typeof(RequestResponseLoggingMiddleware),
            typeof(CoreExceptionLoggingMiddleware),
            typeof(TenantValidationMiddleware),
            typeof(JwtAuthenticationMiddleware),
            typeof(ValidateTenantExistsMiddleware),
            typeof(ValidateClientTenantBindingMiddleware),
            typeof(ServiceClaimAuthorizationMiddleware),
            typeof(IdentityOperationCapabilityMiddleware),
            typeof(IdentityHandler),
        ];

        /// <summary>
        /// Steps that must never appear on either identity pipeline: the identity operations are
        /// datastore-independent and resolve no ApiSchema-derived endpoint.
        /// </summary>
        private static readonly Type[] _forbiddenStepTypes =
        [
            typeof(ResolveDataStoreMiddleware),
            typeof(ParsePathMiddleware),
            typeof(SelectEffectiveDataStoreTargetMiddleware),
        ];

        private static ApiService BuildApiService()
        {
            var services = new ServiceCollection();

            services.AddTransient<JwtAuthenticationMiddleware>();
            services.AddTransient<IJwtValidationService>(_ => A.Fake<IJwtValidationService>());
            services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
                NullLogger<JwtAuthenticationMiddleware>.Instance
            );

            var appSettingsOptions = Options.Create(
                new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
            );
            services.AddSingleton(appSettingsOptions);

            var serviceProvider = services.BuildServiceProvider();

            return new ApiService(
                A.Fake<IApiSchemaProvider>(),
                A.Fake<IEffectiveApiSchemaProvider>(),
                A.Fake<IClaimSetProvider>(),
                A.Fake<IDocumentValidator>(),
                A.Fake<IEqualityConstraintValidator>(),
                A.Fake<IDecimalValidator>(),
                NullLogger<ApiService>.Instance,
                NullLoggerFactory.Instance,
                appSettingsOptions,
                ResiliencePipeline.Empty,
                A.Fake<ResourceLoadOrderCalculator>(),
                serviceProvider,
                A.Fake<IServiceScopeFactory>(),
                A.Fake<CachedClaimSetProvider>(),
                A.Fake<IResourceDependencyGraphMLFactory>(),
                A.Fake<IProfileService>(),
                new CircuitBreakerSettings(),
                TestHelper.CreateNoOpIdentityTenantSnapshot()
            );
        }

        [Test]
        public void It_builds_the_JSON_body_pipeline_in_the_exact_documented_order()
        {
            GetStepTypes(BuildApiService(), "CreateIdentityJsonBodyPipeline")
                .Should()
                .Equal(_expectedJsonBodyStepTypes);
        }

        [Test]
        public void It_builds_the_bodyless_pipeline_in_the_exact_documented_order()
        {
            GetStepTypes(BuildApiService(), "CreateIdentityBodylessPipeline")
                .Should()
                .Equal(_expectedBodylessStepTypes);
        }

        [TestCase("CreateIdentityJsonBodyPipeline")]
        [TestCase("CreateIdentityBodylessPipeline")]
        public void It_contains_none_of_the_forbidden_datastore_or_path_steps(string factoryMethodName)
        {
            var stepTypes = GetStepTypes(BuildApiService(), factoryMethodName);

            foreach (Type forbidden in _forbiddenStepTypes)
            {
                stepTypes.Should().NotContain(forbidden);
            }
        }

        [TestCase("CreateIdentityJsonBodyPipeline")]
        [TestCase("CreateIdentityBodylessPipeline")]
        public void It_contains_no_ApiSchema_derived_step(string factoryMethodName)
        {
            var stepTypes = GetStepTypes(BuildApiService(), factoryMethodName);

            stepTypes.Should().NotContain(type => type.Name.Contains("ApiSchema", StringComparison.Ordinal));
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_The_Education_Organization_Projection_Pipeline : PipelineOrderingTests
    {
        /// <summary>
        /// The documented order (spec section 3.4): identity ordering and service-claim authorization
        /// first, then parsing, target resolution, target selection, the projection's schema and
        /// mapping steps, and the handler.
        /// </summary>
        private static readonly Type[] _expectedStepTypes =
        [
            typeof(RequestResponseLoggingMiddleware),
            typeof(CoreExceptionLoggingMiddleware),
            typeof(TenantValidationMiddleware),
            typeof(JwtAuthenticationMiddleware),
            typeof(ValidateTenantExistsMiddleware),
            typeof(ValidateClientTenantBindingMiddleware),
            typeof(ServiceClaimAuthorizationMiddleware),
            typeof(ParseEducationOrganizationProjectionRequestMiddleware),
            typeof(ResolveEducationOrganizationProjectionTargetMiddleware),
            typeof(SelectEffectiveDataStoreTargetMiddleware),
            typeof(ValidateEducationOrganizationProjectionTargetSchemaMiddleware),
            typeof(ResolveEducationOrganizationProjectionMappingSetMiddleware),
            typeof(EducationOrganizationProjectionHandler),
        ];

        [Test]
        public void It_builds_the_pipeline_in_the_exact_documented_order() =>
            GetRoutedResourcePipelineStepTypes("CreateEducationOrganizationProjectionPipeline")
                .Should()
                .Equal(_expectedStepTypes);

        [Test]
        public void It_authorizes_the_projection_service_claim()
        {
            var authorization = GetSteps(
                    BuildRoutedResourceApiService(),
                    "CreateEducationOrganizationProjectionPipeline"
                )
                .OfType<ServiceClaimAuthorizationMiddleware>()
                .Single();

            var requirementField = typeof(ServiceClaimAuthorizationMiddleware)
                .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(info => info.FieldType == typeof(ServiceClaimRequirement));

            requirementField
                .GetValue(authorization)
                .Should()
                .BeSameAs(ServiceClaimRequirement.EducationOrganizationProjection);
        }
    }

    /// <summary>
    /// The body-validation steps answer a malformed body, an empty body or a duplicate property with
    /// 400 in a media type set by a constructor argument. Only the identity JSON-body pipeline opts in
    /// to application/problem+json, the media type its OpenAPI document declares; the resource write
    /// pipelines keep application/json. The difference lives entirely in a constructor argument, so
    /// these tests run the parser and duplicate check from each factory in their production order.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_The_Body_Validation_Steps : PipelineOrderingTests
    {
        private const string IdentityJsonBodyPipeline = "CreateIdentityJsonBodyPipeline";
        private const string ProblemJson = "application/problem+json";
        private const string Json = "application/json";

        [TestCase("CreateUpsertPipeline", "$.SchoolId")]
        [TestCase("CreateUpdatePipeline", "$.SchoolId")]
        [TestCase(IdentityJsonBodyPipeline, null)]
        public async Task It_uses_the_duplicate_comparison_of_its_pipeline_on_the_original_stream(
            string factoryMethodName,
            string? expectedPath
        )
        {
            const string json = """{"schoolId":1,"SchoolId":2}""";
            using Stream stream = PipeReader
                .Create(new ReadOnlySequence<byte>(System.Text.Encoding.UTF8.GetBytes(json)))
                .AsStream();
            stream.CanSeek.Should().BeFalse();
            RequestInfo requestInfo = No.RequestInfo();
            requestInfo.FrontendRequest = requestInfo.FrontendRequest with { BodyStream = stream };
            var steps = GetSteps(BuildRoutedResourceApiService(), factoryMethodName);
            var parser = steps.OfType<ParseBodyMiddleware>().Single();
            var duplicates = steps.OfType<DuplicatePropertiesMiddleware>().Single();
            bool continued = false;

            await parser.Execute(requestInfo, async () =>
            {
                requestInfo.ParsedBody.ToJsonString().Should().Be(json);
                requestInfo.DuplicatePropertyPath.Should().Be(expectedPath);
                // Only the parser has access to the bytes.
                await stream.DisposeAsync();
                await duplicates.Execute(requestInfo, () =>
                {
                    continued = true;
                    return Task.CompletedTask;
                });
            });

            if (expectedPath is null)
            {
                continued.Should().BeTrue();
                requestInfo.FrontendResponse.Should().Be(No.FrontendResponse);
            }
            else
            {
                continued.Should().BeFalse();
                requestInfo.FrontendResponse.StatusCode.Should().Be(400);
                requestInfo.FrontendResponse.Body!["validationErrors"]![expectedPath]![0]!
                    .GetValue<string>()
                    .Should()
                    .Be("An item with the same key has already been added.");
            }
        }

        private static async Task<JsonNode> RejectBody(
            string factoryMethodName,
            byte[] body,
            string expectedMediaType
        )
        {
            using var stream = new MemoryStream(body);
            RequestInfo request = No.RequestInfo();
            request.FrontendRequest = request.FrontendRequest with { BodyStream = stream };
            var pipeline = new PipelineProvider(
                GetSteps(BuildRoutedResourceApiService(), factoryMethodName)
                    .Where(step => step is ParseBodyMiddleware or DuplicatePropertiesMiddleware)
                    .ToList()
            );

            await pipeline.Run(request);

            request.FrontendResponse.StatusCode.Should().Be(400);
            request.FrontendResponse.ContentType.Should().Be(expectedMediaType);
            return request.FrontendResponse.Body!;
        }

        [TestCase(IdentityJsonBodyPipeline, ProblemJson)]
        [TestCase("CreateUpsertPipeline", Json)]
        [TestCase("CreateUpdatePipeline", Json)]
        public async Task It_reports_an_empty_body_for_empty_input_and_literal_null(
            string factoryMethodName,
            string expectedMediaType
        )
        {
            foreach (string json in new[] { "", "null" })
            {
                var problem = await RejectBody(
                    factoryMethodName,
                    Encoding.UTF8.GetBytes(json),
                    expectedMediaType
                );
                problem["errors"]!
                    .AsArray()
                    .Select(e => e!.GetValue<string>())
                    .Should()
                    .Equal("A non-empty request body is required.");
                problem["validationErrors"]!.AsObject().Should().BeEmpty();
            }
        }

        [TestCase(IdentityJsonBodyPipeline, ProblemJson)]
        [TestCase("CreateUpsertPipeline", Json)]
        [TestCase("CreateUpdatePipeline", Json)]
        public async Task It_reports_an_exact_duplicate_at_its_submitted_path(
            string factoryMethodName,
            string expectedMediaType
        )
        {
            var problem = await RejectBody(
                factoryMethodName,
                """{"FirstName":1,"FirstName":2}"""u8.ToArray(),
                expectedMediaType
            );
            var errors = problem["validationErrors"]!.AsObject();
            errors.Select(e => e.Key).Should().Equal("$.FirstName");
            errors["$.FirstName"]!
                .AsArray()
                .Select(e => e!.GetValue<string>())
                .Should()
                .Equal("An item with the same key has already been added.");
        }

        [TestCase(IdentityJsonBodyPipeline, ProblemJson)]
        [TestCase("CreateUpsertPipeline", Json)]
        [TestCase("CreateUpdatePipeline", Json)]
        public async Task It_reports_malformed_json_before_a_duplicate(
            string factoryMethodName,
            string expectedMediaType
        )
        {
            var problem = await RejectBody(
                factoryMethodName,
                """{"FirstName":1,"FirstName":2}!"""u8.ToArray(),
                expectedMediaType
            );
            var errors = problem["validationErrors"]!.AsObject();
            errors.Select(e => e.Key).Should().Equal("$.");
            errors["$."]![0]!.GetValue<string>().Should().Contain("'!' is invalid after a single JSON value");
        }

        [TestCase("CreateUpsertPipeline")]
        [TestCase("CreateUpdatePipeline")]
        public async Task It_reports_invalid_utf8_after_a_case_only_duplicate_on_a_write(
            string factoryMethodName
        )
        {
            byte[] body = [.. "{\"schoolId\":1,\"SchoolId\":2,\"name\":\""u8, 0xFF, .. "\"}"u8];
            var problem = await RejectBody(factoryMethodName, body, Json);

            var errors = problem["validationErrors"]!.AsObject();
            errors.Select(e => e.Key).Should().Equal("$.");
            errors["$."]![0]!.GetValue<string>().Should().Contain("UTF-8");
        }

        [Test]
        public async Task It_reports_an_exact_duplicate_before_a_later_invalid_utf8_value_on_identity()
        {
            byte[] body = [.. "{\"FirstName\":1,\"FirstName\":2,\"LastName\":\""u8, 0xFF, .. "\"}"u8];
            var problem = await RejectBody(IdentityJsonBodyPipeline, body, ProblemJson);

            var errors = problem["validationErrors"]!.AsObject();
            errors.Select(e => e.Key).Should().Equal("$.FirstName");
            errors["$.FirstName"]!
                .AsArray()
                .Select(e => e!.GetValue<string>())
                .Should()
                .Equal("An item with the same key has already been added.");
        }

        /// <summary>
        /// The cases above must name every pipeline that validates a body, so a pipeline composed
        /// later cannot take either step without its media type being decided here.
        /// </summary>
        [Test]
        public void It_covers_every_pipeline_that_validates_a_body()
        {
            PipelineFactoryMethodNames()
                .Where(name =>
                    GetStepTypes(BuildRoutedResourceApiService(), name)
                        .Exists(type =>
                            type == typeof(ParseBodyMiddleware)
                            || type == typeof(DuplicatePropertiesMiddleware)
                        )
                )
                .Should()
                .BeEquivalentTo(IdentityJsonBodyPipeline, "CreateUpsertPipeline", "CreateUpdatePipeline");
        }
    }

    [TestFixture("addresses", "addressTypeDescriptor")]
    [TestFixture("ADDRESSES", "AddressTypeDescriptor")]
    public class Given_A_Writable_Profile_With_An_Address_Filter(
        string addresses,
        string addressTypeDescriptor
    ) : PipelineOrderingTests
    {
        [Test]
        public async Task It_keeps_the_physical_address_in_the_backend_writable_body(
            [Values("POST", "PUT")] string method
        )
        {
            var request = await ApplyProfile(method, "Physical");

            request.FrontendResponse.Should().Be(No.FrontendResponse);
            request.BackendProfileWriteContext.Should().NotBeNull();
            var writableBody = request.BackendProfileWriteContext!.Request.WritableRequestBody;
            JsonNode
                .DeepEquals(
                    writableBody,
                    JsonNode.Parse(
                        """{"addresses":[{"addressTypeDescriptor":"uri://ed-fi.org/AddressType#Physical","city":"Austin"}]}"""
                    )
                )
                .Should()
                .BeTrue(writableBody.ToJsonString());
        }

        [Test]
        public async Task It_reports_the_mailing_address_at_the_canonical_item_path(
            [Values("POST", "PUT")] string method
        )
        {
            var request = await ApplyProfile(method, "Mailing");

            request.BackendProfileWriteContext.Should().BeNull();
            request.FrontendResponse.StatusCode.Should().Be(400);
            var problem = request.FrontendResponse.Body!;
            problem["type"]!
                .GetValue<string>()
                .Should()
                .Be("urn:ed-fi:api:bad-request:data-validation-failed");
            var errors = problem["validationErrors"]!.AsObject();
            errors.Select(entry => entry.Key).Should().Equal("$.addresses[0]");
            errors["$.addresses[0]"]!
                .AsArray()
                .Select(message => message!.GetValue<string>())
                .Should()
                .Equal("Submitted collection item failed the writable profile value filter.");
        }

        private async Task<RequestInfo> ApplyProfile(string method, string addressType)
        {
            var schema = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("Contact")
                .WithJsonSchemaForInsert(
                    Json.Schema.JsonSchema.FromText(
                        """
                        {
                            "properties": {
                                "addresses": {
                                    "type": "array",
                                    "items": {
                                        "type": "object",
                                        "properties": {
                                            "addressTypeDescriptor": { "type": "string" },
                                            "city": { "type": "string" }
                                        }
                                    }
                                }
                            }
                        }
                        """
                    )
                )
                .WithEndResource()
                .WithEndProject();
            var provider = new EffectiveApiSchemaProvider(
                NullLogger<EffectiveApiSchemaProvider>.Instance,
                A.Fake<ICompiledSchemaCache>()
            );
            provider.Initialize(schema.AsApiSchemaNodes());
            var request = ExtractDocumentInfoMiddlewareTests.CreateRequestInfo(
                TestHelper.BuildResourceSchema(provider.Documents, "contacts"),
                Enum.Parse<RequestMethod>(method),
                $$"""
                { "{{addresses}}": [{ "{{addressTypeDescriptor}}": "uri://ed-fi.org/AddressType#{{addressType}}", "city": "Austin" }] }
                """,
                "/ed-fi/contacts"
            );
            request.ProjectSchema = provider.Documents.GetCoreProjectSchema();
            request.ProfileContext = new(
                "PhysicalAddresses",
                ProfileContentType.Write,
                new ResourceProfile(
                    "Contact",
                    null,
                    null,
                    ProfileTestFixtures.BuildAddressesIncludeAllWithPhysicalFilter()
                ),
                WasExplicitlySpecified: true
            );

            var service = BuildRoutedResourceApiService(effectiveApiSchemaProvider: provider);
            string factory =
                request.Method == RequestMethod.POST ? "CreateUpsertPipeline" : "CreateUpdatePipeline";
            var pipeline = new PipelineProvider(
                GetSteps(service, factory)
                    .Where(step => step is NormalizeWriteBodyMiddleware or ProfileWritePipelineMiddleware)
                    .ToList()
            );
            await pipeline.Run(request);
            return request;
        }
    }

    [TestFixture]
    public class Given_The_Put_Id_Normalization_Pipeline : PipelineOrderingTests
    {
        [TestCase("CreateUpsertPipeline", typeof(RejectResourceIdentifierMiddleware))]
        [TestCase("CreateUpdatePipeline", typeof(NormalizePutIdMiddleware))]
        public void It_normalizes_after_profile_resolution_and_immediately_before_the_id_guard(
            string factoryMethodName,
            Type guard
        )
        {
            var types = GetRoutedResourcePipelineStepTypes(factoryMethodName);
            types
                .Should()
                .ContainInOrder(typeof(DuplicatePropertiesMiddleware), typeof(ProfileResolutionMiddleware));
            int normalization = types.IndexOf(typeof(NormalizeWriteBodyMiddleware));
            normalization.Should().Be(types.IndexOf(typeof(ProfileResolutionMiddleware)) + 1);
            int idGuard = types.IndexOf(guard);
            idGuard.Should().Be(normalization + 1);
            idGuard.Should().BeLessThan(types.IndexOf(typeof(CoerceDateFormatMiddleware)));
            idGuard.Should().BeLessThan(types.IndexOf(typeof(CoerceDateTimesMiddleware)));
            idGuard.Should().BeLessThan(types.IndexOf(typeof(CoerceRequestValuesMiddleware)));
            idGuard.Should().BeLessThan(types.IndexOf(typeof(ValidateDocumentMiddleware)));
        }

        [Test]
        public void It_uses_the_url_id_normalizer_only_for_put()
        {
            GetRoutedResourcePipelineStepTypes("CreateUpsertPipeline")
                .Should()
                .NotContain(typeof(NormalizePutIdMiddleware));
        }

        [TestCase("")]
        [TestCase("\"ID\":null,")]
        [TestCase("\"Id\":\"abcdabcd-abcd-abcd-abcd-abcdabcdabcd\",")]
        public async Task It_populates_the_url_id_before_document_validation(string idProperty)
        {
            RequestInfo request = Context(SchoolBody(idProperty));
            var validator = A.Fake<IDocumentValidator>();
            A.CallTo(() => validator.Validate(A<RequestInfo>._))
                .ReturnsLazily(
                    (RequestInfo context) =>
                    {
                        context.ParsedBody["id"]!
                            .GetValue<string>()
                            .Should()
                            .Be(NormalizePutIdMiddlewareTests.UrlId);
                        context
                            .ParsedBody.AsObject()
                            .Select(p => p.Key)
                            .Where(name => name.Equals("id", StringComparison.OrdinalIgnoreCase))
                            .Should()
                            .Equal("id");
                        return new DocumentValidator(new CompiledSchemaCache()).Validate(context);
                    }
                );
            await RunBodyPipeline(request, validator);
            A.CallTo(() => validator.Validate(request)).MustHaveHappenedOnceExactly();
            request.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [Test]
        public async Task It_rejects_a_null_client_assigned_id_on_post()
        {
            RequestInfo request = Context("""{"ID":null}""", RequestMethod.POST);
            var validator = A.Fake<IDocumentValidator>();
            await RunBodyPipeline(request, validator);

            request.FrontendResponse.StatusCode.Should().Be(400);
            request.FrontendResponse.Body!["errors"]!
                .AsArray()
                .Select(message => message!.GetValue<string>())
                .Should()
                .Equal(
                    "Resource identifiers cannot be assigned by the client. The 'id' property should not be included in the request body."
                );
            request.ParsedBody.AsObject().Select(property => property.Key).Should().Equal("id");
            A.CallTo(() => validator.Validate(A<RequestInfo>._)).MustNotHaveHappened();
        }

        [Test]
        public async Task It_allows_an_unknown_post_property_with_a_soft_hyphen_in_its_name()
        {
            RequestInfo request = Context(SchoolBody("\"i\u00add\":null,"), RequestMethod.POST);
            await RunBodyPipeline(request, new DocumentValidator(new CompiledSchemaCache()));
            request.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [TestCase("POST")]
        [TestCase("PUT")]
        public async Task It_rejects_an_invalid_profile_before_a_body_id_error(string method)
        {
            RequestInfo request = Context("""{"Id":"bad"}""", Enum.Parse<RequestMethod>(method));
            request.FrontendRequest.Headers["Content-Type"] = "application/vnd.ed-fi.school.invalid+json";
            var validator = A.Fake<IDocumentValidator>();
            await RunBodyPipeline(request, validator, includeProfileResolution: true);

            request.FrontendResponse.StatusCode.Should().Be(400);
            JsonNode response = request.FrontendResponse.Body!;
            response["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            response["errors"]!
                .AsArray()
                .Select(message => message!.GetValue<string>())
                .Should()
                .Equal("The format of the profile-based content type header was invalid.");
            A.CallTo(() => validator.Validate(A<RequestInfo>._)).MustNotHaveHappened();
        }

        [Test]
        public async Task It_rejects_a_numeric_guid_shaped_id_before_coercion_or_validation()
        {
            const string numericGuid = "12345678901234567890123456789012";
            Guid.TryParse(numericGuid, out _)
                .Should()
                .BeTrue("this input would be a valid ID if converted to a string");
            RequestInfo request = Context(SchoolBody("\"iD\":" + numericGuid + ","));
            var validator = A.Fake<IDocumentValidator>();
            await RunBodyPipeline(request, validator);
            request.FrontendResponse.StatusCode.Should().Be(400);
            request.FrontendResponse.Body!["validationErrors"]!["$.id"]![0]!
                .GetValue<string>()
                .Should()
                .Be("id must be omitted, null, or a valid GUID string.");
            // schoolId would have been coerced to a number if coercion had executed.
            request.ParsedBody["schoolId"]!.GetValue<string>().Should().Be("123");
            A.CallTo(() => validator.Validate(A<RequestInfo>._)).MustNotHaveHappened();
        }

        [TestCase("PUT", """{"id":"bad","id":null}""", "$.id")]
        [TestCase("PUT", """{"Id":null,"ID":"bad"}""", "$.ID")]
        [TestCase("POST", """{"ID":"bad","Id":null}""", "$.Id")]
        public async Task It_rejects_duplicate_ids_before_normalization_or_document_validation(
            string method,
            string body,
            string expectedPath
        )
        {
            RequestInfo request = Context(body, Enum.Parse<RequestMethod>(method));
            var validator = A.Fake<IDocumentValidator>();

            await RunBodyPipeline(request, validator);

            request.FrontendResponse.StatusCode.Should().Be(400);
            JsonNode response = request.FrontendResponse.Body!;
            response["type"]!
                .GetValue<string>()
                .Should()
                .Be("urn:ed-fi:api:bad-request:data-validation-failed");
            response["validationErrors"]!.AsObject().Count.Should().Be(1);
            response["validationErrors"]![expectedPath]!
                .AsArray()
                .Select(message => message!.GetValue<string>())
                .Should()
                .Equal("An item with the same key has already been added.");
            response["errors"]!.AsArray().Should().BeEmpty();
            A.CallTo(() => validator.Validate(A<RequestInfo>._)).MustNotHaveHappened();
        }

        [TestCase("schoolId", "optionalProperty")]
        [TestCase("SCHOOLID", "OPTIONALPROPERTY")]
        public async Task It_coerces_the_school_id_and_prunes_only_the_unknown_property(
            string schoolId,
            string optionalProperty
        )
        {
            var body = SchoolBody(
                $$"""
                "{{optionalProperty}}": "West Campus",
                "unknownProperty": true,
                """,
                schoolId
            );
            var request = Context(body, RequestMethod.POST);

            await RunBodyPipeline(request, new DocumentValidator(new CompiledSchemaCache()));

            request.FrontendResponse.Should().Be(No.FrontendResponse);
            request.ParsedBody["schoolId"]!.GetValue<long>().Should().Be(123);
            request.ParsedBody["optionalProperty"]!.GetValue<string>().Should().Be("West Campus");
            request.ParsedBody.AsObject().ContainsKey("unknownProperty").Should().BeFalse();
        }

        [TestCase("schoolId")]
        [TestCase("SCHOOLID")]
        public async Task It_reports_the_school_id_type_error_when_coercion_is_bypassed(string schoolId)
        {
            var request = Context(SchoolBody("", schoolId), RequestMethod.POST);

            await RunBodyPipeline(
                request,
                new DocumentValidator(new CompiledSchemaCache()),
                bypassTypeCoercion: true
            );

            AssertTypeError(request, "schoolId", "integer");
        }

        [TestCase("educationOrganizationCategories")]
        [TestCase("EDUCATIONORGANIZATIONCATEGORIES")]
        public async Task It_reports_the_array_type_error_at_the_schema_path(string categories)
        {
            var request = Context(SchoolBody($"\"{categories}\":\"School\","));

            await RunBodyPipeline(request, new DocumentValidator(new CompiledSchemaCache()));

            AssertTypeError(request, "educationOrganizationCategories", "array");
        }

        private static void AssertTypeError(RequestInfo request, string property, string expectedType)
        {
            request.FrontendResponse.StatusCode.Should().Be(400);
            var errors = request.FrontendResponse.Body!["validationErrors"]!.AsObject();
            errors.Select(entry => entry.Key).Should().Equal("$." + property);
            errors["$." + property]!
                .AsArray()
                .Select(message => message!.GetValue<string>())
                .Should()
                .Equal($"{property} Value is \"string\" but should be \"{expectedType}\"");
        }

        private static string SchoolBody(string extraProperty, string schoolId = "schoolId") => $$"""
            {
                {{extraProperty}}
                "{{schoolId}}":"123",
                "nameOfInstitution":"School",
                "gradeLevels":{"gradeLevelDescriptor":"uri://example.org/GradeLevelDescriptor#1"}
            }
            """;

        private static RequestInfo Context(string body, RequestMethod method = RequestMethod.PUT)
        {
            const string collectionPath = "ed-fi/schools";
            var frontend = new FrontendRequest(
                method == RequestMethod.PUT
                    ? collectionPath + "/" + NormalizePutIdMiddlewareTests.UrlId
                    : collectionPath,
                Form: null,
                Headers: [],
                QueryParameters: [],
                TraceId: new("write-id"),
                RouteQualifiers: [],
                BodyStream: new MemoryStream(Encoding.UTF8.GetBytes(body))
            );
            RequestInfo request = new ValidateDocumentMiddlewareTests().Context(frontend, method);
            request.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("schools"))!["numericJsonPaths"] =
                new JsonArray("$.schoolId");
            request.ProjectSchema.FindResourceSchemaNodeByEndpointName(new("schools"))![
                "decimalPropertyValidationInfos"
            ] = new JsonArray();
            if (method == RequestMethod.PUT)
            {
                request.PathComponents = request.PathComponents with
                {
                    Operation = new ResourcePathOperation.ById(
                        new DocumentUuid(Guid.Parse(NormalizePutIdMiddlewareTests.UrlId))
                    ),
                };
            }
            return request;
        }

        private static Task RunBodyPipeline(
            RequestInfo request,
            IDocumentValidator validator,
            bool includeProfileResolution = false,
            bool bypassTypeCoercion = false
        )
        {
            var provider = A.Fake<IEffectiveApiSchemaProvider>();
            var project = request.ProjectSchema.ProjectName;
            var resource = request.ResourceSchema.ResourceName;
            A.CallTo(() => provider.GetSchemaNameLookup(project, resource))
                .Returns(
                    SchemaNameLookup.Build(project, resource, request.ResourceSchema.JsonSchemaForInsert)
                );
            var service = BuildRoutedResourceApiService(
                documentValidator: validator,
                effectiveApiSchemaProvider: provider,
                bypassTypeCoercion: bypassTypeCoercion
            );
            string factory =
                request.Method == RequestMethod.POST ? "CreateUpsertPipeline" : "CreateUpdatePipeline";
            var pipeline = new PipelineProvider(
                GetSteps(service, factory)
                    .Where(step =>
                        step
                            is ValidateContentTypeMiddleware
                                or ParseBodyMiddleware
                                or DuplicatePropertiesMiddleware
                                or NormalizeWriteBodyMiddleware
                                or RejectResourceIdentifierMiddleware
                                or NormalizePutIdMiddleware
                                or CoerceRequestValuesMiddleware
                                or ValidateDocumentMiddleware
                        || (includeProfileResolution && step is ProfileResolutionMiddleware)
                    )
                    .ToList()
            );
            return pipeline.Run(request);
        }
    }
}
