// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.EducationOrganizationProjection;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Interface;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Handler;
using EdFi.DataManagementService.Core.Identity;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.OpenApi;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.ResourceLoadOrder;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Telemetry;
using EdFi.DataManagementService.Core.Validation;
using EdFi.DataManagementService.CustomValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace EdFi.DataManagementService.Core;

/// <summary>
/// The DMS API service.
/// </summary>
internal class ApiService : IApiService
{
    private readonly IApiSchemaProvider _apiSchemaProvider;
    private readonly IEffectiveApiSchemaProvider _effectiveApiSchemaProvider;
    private readonly IClaimSetProvider _claimSetProvider;
    private readonly IDocumentValidator _documentValidator;
    private readonly IEqualityConstraintValidator _equalityConstraintValidator;
    private readonly IDecimalValidator _decimalValidator;
    private readonly ILogger<ApiService> _logger;
    private readonly ILogger<RequestResponseLoggingMiddleware> _requestResponseLogger;
    private readonly ILogger<ApplicationContextRequirementMiddleware> _applicationContextRequirementLogger;
    private readonly ILogger<SelectEffectiveDataStoreTargetMiddleware> _selectEffectiveTargetLogger;
    private readonly IOptions<AppSettings> _appSettings;
    private readonly ResiliencePipeline _resiliencePipeline;
    private readonly CircuitBreakerSettings _circuitBreakerSettings;
    private readonly ResourceLoadOrderCalculator _resourceLoadCalculator;
    private readonly IServiceProvider _serviceProvider;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly CachedClaimSetProvider _cachedClaimSetProvider;
    private readonly IResourceDependencyGraphMLFactory _resourceDependencyGraphMLFactory;
    private readonly IProfileService _profileService;
    private readonly IdentityTenantSnapshot _identityTenantSnapshot;
    private readonly ILogger<ValidateTenantExistsMiddleware> _validateTenantExistsLogger;
    private readonly ILogger<ValidateClientTenantBindingMiddleware> _validateClientTenantBindingLogger;
    private readonly ILogger<ServiceClaimAuthorizationMiddleware> _serviceClaimAuthorizationLogger;
    private readonly ILogger<IdentityOperationCapabilityMiddleware> _identityOperationCapabilityLogger;
    private readonly ILogger<IdentityHandler> _identityHandlerLogger;
    private readonly ILogger<ParseEducationOrganizationProjectionRequestMiddleware> _parseEducationOrganizationProjectionRequestLogger;
    private readonly ILogger<EducationOrganizationProjectionHandler> _educationOrganizationProjectionHandlerLogger;

    /// <summary>
    /// The sanitized identity provider-execution boundary, shared by both identity
    /// pipelines' capability gate and terminal handler. Stateless beyond its logger, so one instance
    /// safely serves every identity request for the process lifetime.
    /// </summary>
    private readonly IdentityProviderBoundary _identityProviderBoundary;

    /// <summary>
    /// The pipeline steps to satisfy an upsert request
    /// </summary>
    private readonly Lazy<PipelineProvider> _upsertSteps;

    /// <summary>
    /// The pipeline steps to satisfy a get by id request
    /// </summary>
    private readonly Lazy<PipelineProvider> _getByIdSteps;

    /// <summary>
    /// The pipeline steps to satisfy a query request
    /// </summary>
    private readonly Lazy<PipelineProvider> _querySteps;

    /// <summary>
    /// The pipeline steps to satisfy a partitions request
    /// </summary>
    private readonly Lazy<PipelineProvider> _getPartitionsSteps;

    /// <summary>
    /// The pipeline steps to satisfy an update request
    /// </summary>
    private readonly Lazy<PipelineProvider> _updateSteps;

    /// <summary>
    /// The pipeline steps to satisfy a delete by id request
    /// </summary>
    private readonly Lazy<PipelineProvider> _deleteByIdSteps;

    /// <summary>
    /// The pipeline steps to satisfy a get token introspection request
    /// </summary>
    private readonly Lazy<PipelineProvider> _getTokenInfoSteps;

    /// <summary>
    /// The pipeline steps to satisfy a get available change versions request
    /// </summary>
    private readonly Lazy<PipelineProvider> _getAvailableChangeVersionsSteps;

    /// <summary>
    /// The pipeline steps to satisfy a get tracked changes request
    /// </summary>
    private readonly Lazy<PipelineProvider> _getTrackedChangesSteps;

    /// <summary>
    /// The pipeline steps to satisfy a data-route request made with an unsupported HTTP method
    /// </summary>
    private readonly Lazy<PipelineProvider> _methodNotAllowedSteps;

    /// <summary>
    /// The pipeline steps to satisfy a tracked-change route request made with an unsupported
    /// HTTP method
    /// </summary>
    private readonly Lazy<PipelineProvider> _trackedChangeMethodNotAllowedSteps;

    /// <summary>
    /// The OpenAPI specification derived from core and extension ApiSchemas
    /// </summary>
    private readonly Lazy<JsonNode> _resourceOpenApiSpecification;

    /// <summary>
    /// The top-level identity members of each resource, keyed by project endpoint name and resource
    /// name, which profile OpenAPI filtering keeps
    /// </summary>
    private readonly Lazy<
        IReadOnlyDictionary<(string ProjectEndpointName, string ResourceName), IReadOnlySet<string>>
    > _resourceIdentityMembers;

    /// <summary>
    /// The OpenAPI specification derived from core and extension ApiSchemas
    /// </summary>
    private readonly Lazy<JsonNode> _descriptorOpenApiSpecification;

    /// <summary>
    /// The standalone Change-Queries OpenAPI specification from the core ApiSchema, if present
    /// </summary>
    private readonly Lazy<JsonNode?> _changeQueriesOpenApiSpecification;

    /// <summary>
    /// The pipeline steps to satisfy the three JSON-body identity operations (create, find, search)
    /// </summary>
    private readonly Lazy<PipelineProvider> _identityJsonBodySteps;

    /// <summary>
    /// The pipeline steps to satisfy the two body-less identity operations (get-by-id, results)
    /// </summary>
    private readonly Lazy<PipelineProvider> _identityBodylessSteps;

    /// <summary>
    /// The pipeline steps to satisfy an education-organization projection page request
    /// </summary>
    private readonly Lazy<PipelineProvider> _educationOrganizationProjectionSteps;

    public ApiService(
        IApiSchemaProvider apiSchemaProvider,
        IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
        IClaimSetProvider claimSetProvider,
        IDocumentValidator documentValidator,
        IEqualityConstraintValidator equalityConstraintValidator,
        IDecimalValidator decimalValidator,
        ILogger<ApiService> logger,
        ILoggerFactory loggerFactory,
        IOptions<AppSettings> appSettings,
        [FromKeyedServices("backendResiliencePipeline")] ResiliencePipeline resiliencePipeline,
        ResourceLoadOrderCalculator resourceLoadCalculator,
        IServiceProvider serviceProvider,
        IServiceScopeFactory serviceScopeFactory,
        CachedClaimSetProvider cachedClaimSetProvider,
        IResourceDependencyGraphMLFactory resourceDependencyGraphMLFactory,
        IProfileService profileService,
        // Registered by AddDmsDefaultConfiguration. Required rather than optional so the break
        // duration behind the circuit-open 503's Retry-After is always the one the breaker was
        // actually built with, rather than whatever a defaulted instance happens to carry.
        CircuitBreakerSettings circuitBreakerSettings,
        // The process-wide tenant-existence coordinator for the identity pipeline. Deliberately
        // not IIdentityService - identity behavior itself is resolved per request from the scope, not
        // injected here.
        IdentityTenantSnapshot identityTenantSnapshot
    )
    {
        _circuitBreakerSettings = circuitBreakerSettings
            ?? throw new ArgumentNullException(nameof(circuitBreakerSettings));
        _apiSchemaProvider = apiSchemaProvider;
        _effectiveApiSchemaProvider = effectiveApiSchemaProvider;
        _claimSetProvider = claimSetProvider;
        _documentValidator = documentValidator;
        _equalityConstraintValidator = equalityConstraintValidator;
        _decimalValidator = decimalValidator;
        _logger = logger;
        _requestResponseLogger = loggerFactory.CreateLogger<RequestResponseLoggingMiddleware>();
        _applicationContextRequirementLogger =
            loggerFactory.CreateLogger<ApplicationContextRequirementMiddleware>();
        _selectEffectiveTargetLogger = loggerFactory.CreateLogger<SelectEffectiveDataStoreTargetMiddleware>();
        _appSettings = appSettings;
        _resiliencePipeline = resiliencePipeline;
        _resourceLoadCalculator = resourceLoadCalculator;
        _serviceProvider = serviceProvider;
        _serviceScopeFactory = serviceScopeFactory;
        _cachedClaimSetProvider = cachedClaimSetProvider;
        _resourceDependencyGraphMLFactory = resourceDependencyGraphMLFactory;
        _profileService = profileService;
        _identityTenantSnapshot = identityTenantSnapshot;
        _validateTenantExistsLogger = loggerFactory.CreateLogger<ValidateTenantExistsMiddleware>();
        _validateClientTenantBindingLogger =
            loggerFactory.CreateLogger<ValidateClientTenantBindingMiddleware>();
        _serviceClaimAuthorizationLogger = loggerFactory.CreateLogger<ServiceClaimAuthorizationMiddleware>();
        _identityOperationCapabilityLogger =
            loggerFactory.CreateLogger<IdentityOperationCapabilityMiddleware>();
        _identityHandlerLogger = loggerFactory.CreateLogger<IdentityHandler>();
        _parseEducationOrganizationProjectionRequestLogger =
            loggerFactory.CreateLogger<ParseEducationOrganizationProjectionRequestMiddleware>();
        _educationOrganizationProjectionHandlerLogger =
            loggerFactory.CreateLogger<EducationOrganizationProjectionHandler>();
        _identityProviderBoundary = new IdentityProviderBoundary(
            loggerFactory.CreateLogger<IdentityProviderBoundary>()
        );

        // Initialize Lazy instances - pipelines are built once since schema is now stable
        _upsertSteps = new Lazy<PipelineProvider>(CreateUpsertPipeline);
        _getByIdSteps = new Lazy<PipelineProvider>(CreateGetByIdPipeline);
        _querySteps = new Lazy<PipelineProvider>(CreateQueryPipeline);
        _getPartitionsSteps = new Lazy<PipelineProvider>(CreateGetPartitionsPipeline);
        _updateSteps = new Lazy<PipelineProvider>(CreateUpdatePipeline);
        _deleteByIdSteps = new Lazy<PipelineProvider>(CreateDeleteByIdPipeline);
        _getTokenInfoSteps = new Lazy<PipelineProvider>(CreateGetTokenInfoPipeline);
        _getAvailableChangeVersionsSteps = new Lazy<PipelineProvider>(
            CreateGetAvailableChangeVersionsPipeline
        );
        _getTrackedChangesSteps = new Lazy<PipelineProvider>(CreateGetTrackedChangesPipeline);
        _methodNotAllowedSteps = new Lazy<PipelineProvider>(CreateMethodNotAllowedPipeline);
        _trackedChangeMethodNotAllowedSteps = new Lazy<PipelineProvider>(
            CreateTrackedChangeMethodNotAllowedPipeline
        );
        _resourceOpenApiSpecification = new Lazy<JsonNode>(CreateResourceOpenApiSpecification);
        _resourceIdentityMembers = new Lazy<
            IReadOnlyDictionary<(string ProjectEndpointName, string ResourceName), IReadOnlySet<string>>
        >(() =>
            ProfileOpenApiSpecificationFilter.CollectResourceIdentityMembers(
                _apiSchemaProvider.GetApiSchemaNodes(),
                _logger
            )
        );
        _descriptorOpenApiSpecification = new Lazy<JsonNode>(CreateDescriptorOpenApiSpecification);
        _changeQueriesOpenApiSpecification = new Lazy<JsonNode?>(CreateChangeQueriesOpenApiSpecification);
        _identityJsonBodySteps = new Lazy<PipelineProvider>(CreateIdentityJsonBodyPipeline);
        _identityBodylessSteps = new Lazy<PipelineProvider>(CreateIdentityBodylessPipeline);
        _educationOrganizationProjectionSteps = new Lazy<PipelineProvider>(
            CreateEducationOrganizationProjectionPipeline
        );
    }

    private List<IPipelineStep> GetCommonInitialSteps()
    {
        return
        [
            new RequestResponseLoggingMiddleware(_requestResponseLogger),
            new CoreExceptionLoggingMiddleware(
                _logger,
                TimeSpan.FromSeconds(_circuitBreakerSettings.BreakDurationSeconds)
            ),
            new TenantValidationMiddleware(_appSettings.Value.MultiTenancy, _logger),
            _serviceProvider.GetRequiredService<JwtAuthenticationMiddleware>(),
            _serviceProvider.GetRequiredService<ResolveDataStoreMiddleware>(),
        ];
    }

    private List<IPipelineStep> GetRoutedResourceInitialSteps()
    {
        var steps = GetCommonInitialSteps();
        steps.Add(new ParsePathMiddleware(_logger));

        return steps;
    }

    /// <summary>
    /// The endpoint-validation phase: the steps that decide whether the request names a real project
    /// namespace and resource. None of them opens a database connection - they read only
    /// IApiSchemaProvider.IsSchemaValid, the startup-built effective schema documents, and the parsed
    /// path - so this phase runs ahead of the database-validation phase below. That ordering is what
    /// makes an unroutable request answer its endpoint 404 rather than a database availability error.
    /// </summary>
    private List<IPipelineStep> GetEndpointValidationSteps() =>
        [
            new ApiSchemaValidationMiddleware(_apiSchemaProvider, _logger),
            new ProvideApiSchemaMiddleware(_effectiveApiSchemaProvider, _logger),
            new ValidateEndpointMiddleware(_logger),
        ];

    /// <summary>
    /// The step that chooses this pipeline's physical database. Every pipeline that runs the
    /// database-validation phase runs this immediately before it, so fingerprint, resource-key, and
    /// mapping-set validation all describe the database the request is served from. The policy is
    /// supplied per pipeline because a separate pipeline exists per operation, and the HTTP method
    /// alone cannot tell them apart.
    /// </summary>
    private SelectEffectiveDataStoreTargetMiddleware GetSelectEffectiveTargetStep(
        DatabaseAccessIntent accessIntent,
        SnapshotEligibility snapshot,
        ReplicaEligibility replica
    ) => new(new DerivativeRoutingPolicy(accessIntent, snapshot, replica), _selectEffectiveTargetLogger);

    /// <summary>
    /// The database-validation phase, in dependency order. Resource-key validation reads the fingerprint
    /// that fingerprint validation resolves, and mapping-set resolution depends on the validated
    /// fingerprint in turn, so neither can precede it. A pipeline that needs no resource-key or
    /// mapping-set work omits it rather than reordering.
    /// </summary>
    private List<IPipelineStep> GetDatabaseValidationSteps(
        bool includeResourceKeySeed = true,
        bool includeMappingSet = true
    )
    {
        List<IPipelineStep> steps =
        [
            _serviceProvider.GetRequiredService<ValidateDatabaseFingerprintMiddleware>(),
        ];

        if (includeResourceKeySeed)
        {
            steps.Add(_serviceProvider.GetRequiredService<ValidateResourceKeySeedMiddleware>());
        }

        if (includeMappingSet)
        {
            steps.Add(_serviceProvider.GetRequiredService<ResolveMappingSetMiddleware>());
        }

        return steps;
    }

    private PipelineProvider CreateUpsertPipeline()
    {
        var steps = GetRoutedResourceInitialSteps();
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadWrite,
                SnapshotEligibility.RejectedAsMutation,
                ReplicaEligibility.NotApplicable
            )
        );
        steps.Add(new ValidateRouteSemanticsMiddleware(_logger));
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            new ValidateContentTypeMiddleware(_logger),
            new ParseBodyMiddleware(_logger, StringComparer.OrdinalIgnoreCase),
            new RequestInfoBodyLoggingMiddleware(_logger, _appSettings.Value.MaskRequestBodyInLogs),
            new DuplicatePropertiesMiddleware(_logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            _serviceProvider.GetRequiredService<ProfileResolutionMiddleware>(),
            new NormalizeWriteBodyMiddleware(_effectiveApiSchemaProvider),
            new RejectResourceIdentifierMiddleware(_logger),
            new CoerceDateFormatMiddleware(_logger),
            new CoerceDateTimesMiddleware(_logger),
        ]);

        // CoerceRequestValuesMiddleware should be immediately before ValidateDocumentMiddleware
        if (_appSettings.Value.BypassTypeCoercion)
        {
            _logger.LogDebug("Bypassing CoerceRequestValuesMiddleware");
        }
        else
        {
            steps.Add(new CoerceRequestValuesMiddleware(_logger));
        }

        steps.AddRange([
            new ValidateDocumentMiddleware(_logger, _documentValidator),
            new ValidateDecimalMiddleware(_logger, _decimalValidator),
            _serviceProvider.GetRequiredService<ProfileWritePipelineMiddleware>(),
            new ValidateEqualityConstraintMiddleware(_logger, _equalityConstraintValidator),
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            new ExtractDocumentInfoMiddleware(_logger),
            new ReferenceArrayUniquenessValidationMiddleware(_logger),
            new ArrayUniquenessValidationMiddleware(_logger),
            new InjectVersionMetadataToEdFiDocumentMiddleware(_logger),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new CustomResourceValidationMiddleware(_logger, CustomValidationOperation.Upsert),
            new UpsertHandler(_logger, _resiliencePipeline),
        ]);

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateGetByIdPipeline()
    {
        var steps = GetRoutedResourceInitialSteps();
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.Allowed,
                ReplicaEligibility.Allowed
            )
        );
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            _serviceProvider.GetRequiredService<ProfileResolutionMiddleware>(),
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new GetByIdHandler(_logger, _resiliencePipeline),
        ]);

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateQueryPipeline()
    {
        var steps = GetRoutedResourceInitialSteps();
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.Allowed,
                ReplicaEligibility.Allowed
            )
        );
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            _serviceProvider.GetRequiredService<ProfileResolutionMiddleware>(),
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            new ValidateQueryMiddleware(
                _logger,
                _appSettings.Value.MaximumPageSize,
                _cursorParametersRecognized: true,
                _resourceFiltersRecognized: true,
                _serviceProvider.GetRequiredService<ICollectionPagingTelemetry>(),
                _appSettings.Value.UseLegacyDocumentIdOrderingForChangeQueries
            ),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new QueryRequestHandler(
                _logger,
                _resiliencePipeline,
                _serviceProvider.GetRequiredService<ICollectionPagingTelemetry>()
            ),
        ]);

        return new PipelineProvider(steps);
    }

    /// <summary>
    /// The GET-many pipeline with its paging validation and hydrating handler replaced by the
    /// partition equivalents.
    /// </summary>
    /// <remarks>
    /// Every step before the swap is shared with GET-many by construction, which is what makes a
    /// boundary set describe the same authorized candidate relation a page of the same request would be
    /// selected from. ValidateRouteSemanticsMiddleware is deliberately absent: this pipeline only ever
    /// serves GET, and a write method never reaches it — dispatch routes writes to their own pipelines,
    /// where that middleware answers 405 with the partitions Allow set.
    /// </remarks>
    private PipelineProvider CreateGetPartitionsPipeline()
    {
        var steps = GetRoutedResourceInitialSteps();
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.Allowed,
                ReplicaEligibility.Allowed
            )
        );
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            _serviceProvider.GetRequiredService<ProfileResolutionMiddleware>(),
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            new ValidatePartitionQueryMiddleware(
                _logger,
                _appSettings.Value.DefaultPartitionCount,
                _serviceProvider.GetRequiredService<ICollectionPagingTelemetry>(),
                _appSettings.Value.UseLegacyDocumentIdOrderingForChangeQueries
            ),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new PartitionRequestHandler(
                _logger,
                _resiliencePipeline,
                _appSettings.Value.MaximumPageSize,
                _serviceProvider.GetRequiredService<ICollectionPagingTelemetry>()
            ),
        ]);

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateUpdatePipeline()
    {
        var steps = GetRoutedResourceInitialSteps();
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadWrite,
                SnapshotEligibility.RejectedAsMutation,
                ReplicaEligibility.NotApplicable
            )
        );
        steps.Add(new ValidateRouteSemanticsMiddleware(_logger));
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            new ValidateContentTypeMiddleware(_logger),
            new ParseBodyMiddleware(_logger, StringComparer.OrdinalIgnoreCase),
            new RequestInfoBodyLoggingMiddleware(_logger, _appSettings.Value.MaskRequestBodyInLogs),
            new DuplicatePropertiesMiddleware(_logger),
            _serviceProvider.GetRequiredService<ProfileResolutionMiddleware>(),
            new NormalizeWriteBodyMiddleware(_effectiveApiSchemaProvider),
            new NormalizePutIdMiddleware(_logger),
            new CoerceDateFormatMiddleware(_logger),
            new CoerceDateTimesMiddleware(_logger),
        ]);

        // CoerceRequestValuesMiddleware should be immediately before ValidateDocumentMiddleware
        if (_appSettings.Value.BypassTypeCoercion)
        {
            _logger.LogDebug("Bypassing CoerceRequestValuesMiddleware");
        }
        else
        {
            steps.Add(new CoerceRequestValuesMiddleware(_logger));
        }

        steps.AddRange([
            new ValidateDocumentMiddleware(_logger, _documentValidator),
            new ValidateDecimalMiddleware(_logger, _decimalValidator),
            _serviceProvider.GetRequiredService<ProfileWritePipelineMiddleware>(),
            new ValidateEqualityConstraintMiddleware(_logger, _equalityConstraintValidator),
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            new ExtractDocumentInfoMiddleware(_logger),
            new ReferenceArrayUniquenessValidationMiddleware(_logger),
            new ArrayUniquenessValidationMiddleware(_logger),
            new InjectVersionMetadataToEdFiDocumentMiddleware(_logger),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new CustomResourceValidationMiddleware(_logger, CustomValidationOperation.Update),
            new UpdateByIdHandler(_logger, _resiliencePipeline),
        ]);
        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateDeleteByIdPipeline()
    {
        var steps = GetRoutedResourceInitialSteps();
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadWrite,
                SnapshotEligibility.RejectedAsMutation,
                ReplicaEligibility.NotApplicable
            )
        );
        steps.Add(new ValidateRouteSemanticsMiddleware(_logger));
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            // DELETE applies no profile, but a client with a rejected profile assigned is refused,
            // at the point where the other resource pipelines resolve the profile.
            _serviceProvider.GetRequiredService<AssignedProfileGuardMiddleware>(),
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new DeleteByIdHandler(_logger, _resiliencePipeline),
        ]);

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateGetTokenInfoPipeline()
    {
        // Token introspection keeps its existing order: it resolves no endpoint, so its ApiSchema steps
        // stay after database validation rather than joining the endpoint phase.
        var steps = GetCommonInitialSteps();
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.NotApplicable,
                ReplicaEligibility.NotApplicable
            )
        );
        steps.AddRange(GetDatabaseValidationSteps(includeMappingSet: false));
        steps.AddRange([
            new ApiSchemaValidationMiddleware(_apiSchemaProvider, _logger),
            new ProvideApiSchemaMiddleware(_effectiveApiSchemaProvider, _logger),
            _serviceProvider.GetRequiredService<GetTokenInfoHandler>(),
        ]);

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateGetAvailableChangeVersionsPipeline()
    {
        // Intentionally minimal: the common steps supply JWT auth (401) and datastore
        // resolution, and fingerprint validation yields the existing 503 on an unprovisioned
        // database. No ApiSchema or resource-key-seed steps, so availability does not depend on
        // ApiSchema.json or OpenAPI path presence.
        var steps = GetCommonInitialSteps();
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.Allowed,
                ReplicaEligibility.Allowed
            )
        );
        steps.AddRange(GetDatabaseValidationSteps(includeResourceKeySeed: false, includeMappingSet: false));
        steps.Add(_serviceProvider.GetRequiredService<AvailableChangeVersionsHandler>());

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateGetTrackedChangesPipeline()
    {
        var steps = GetCommonInitialSteps();
        steps.Add(new ParseTrackedChangePathMiddleware(_logger));
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.Allowed,
                ReplicaEligibility.Allowed
            )
        );
        steps.AddRange(GetDatabaseValidationSteps());
        steps.AddRange([
            new BuildResourceInfoMiddleware(
                _logger,
                _appSettings.Value.AllowIdentityUpdateOverrides.Split(',').ToList()
            ),
            // This composition takes part in neither the collection-paging metric nor page anchoring.
            // Change Query endpoints do not page by cursor at all — they read PaginationParameters
            // directly — so a /deletes?limit=abc fault is not a collection-paging event, and counting it
            // would pollute a metric that describes live collection reads. The resolved page anchor is
            // inert for the same reason: a tracked-change request travels on its own contract, which
            // carries no anchor. The configured ordering value is still supplied rather than
            // hard-coded, so no composition can resolve the anchor by a different rule than the others.
            //
            // A Change Query neither pages by cursor nor filters on resource fields. The cursor
            // parameters are rejected by name, so a client cannot believe it is walking a cursor. A
            // resource filter is ignored and reported, as the ODS/API ignores it.
            new ValidateQueryMiddleware(
                _logger,
                _appSettings.Value.MaximumPageSize,
                _cursorParametersRecognized: false,
                _resourceFiltersRecognized: false,
                NoOpCollectionPagingTelemetry.Instance,
                _appSettings.Value.UseLegacyDocumentIdOrderingForChangeQueries
            ),
            // A Change Query applies no profile, but a client with a rejected profile assigned, or an
            // Accept header naming a profile that did not load, is refused once the request is known
            // to be well formed.
            _serviceProvider.GetRequiredService<AssignedProfileGuardMiddleware>(),
            new ResourceActionAuthorizationMiddleware(_claimSetProvider, _logger),
            new ApplicationContextRequirementMiddleware(_applicationContextRequirementLogger),
            new ProvideAuthorizationFiltersMiddleware(_logger),
            new TrackedChangeQueryRequestHandler(_logger, _resiliencePipeline),
        ]);

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateMethodNotAllowedPipeline()
    {
        // Deliberately not GetRoutedResourceInitialSteps(): the fingerprint, resource-key-seed and
        // mapping-set steps exist for data access, and this request never reaches a backend.
        // ResolveDataStoreMiddleware (inside the common steps) stays, so an unsupported method
        // cannot answer 405 where the equivalent supported request would answer 403/404 because no
        // authorized or matching instance exists.
        //
        // The step order is the point: ParsePathMiddleware answers 404 on a malformed path shape,
        // ValidateEndpointMiddleware answers 404 on an unknown project namespace or resource, and
        // only then does the terminal answer 405. That reproduces ODS/API's existence-then-method
        // ordering.
        var steps = GetCommonInitialSteps();
        steps.Add(new ParsePathMiddleware(_logger));
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(new MethodNotAllowedMiddleware(_logger, _isTrackedChangeRoute: false));

        return new PipelineProvider(steps);
    }

    private PipelineProvider CreateTrackedChangeMethodNotAllowedPipeline()
    {
        // The tracked-change twin of CreateMethodNotAllowedPipeline. It differs only in the path
        // step: ParseTrackedChangePathMiddleware reads the /deletes or /keyChanges suffix as an
        // operation, where ParsePathMiddleware would read it as a document id and reject it as a
        // malformed UUID. Everything else - and the reason for coming through Core at all - is the
        // same: the common steps authenticate and validate the tenant, and ValidateEndpointMiddleware
        // answers 404 for an unknown project namespace or resource, so the terminal's 405 is reached
        // only once the endpoint is known to exist.
        var steps = GetCommonInitialSteps();
        steps.Add(new ParseTrackedChangePathMiddleware(_logger));
        steps.AddRange(GetEndpointValidationSteps());
        steps.Add(new MethodNotAllowedMiddleware(_logger, _isTrackedChangeRoute: true));

        return new PipelineProvider(steps);
    }

    /// <summary>
    /// The first eight steps shared by both identity pipelines: request/exception
    /// logging, tenant syntax validation, JWT authentication, tenant existence, client-to-tenant
    /// binding, service-claim authorization, and the identity operation-capability gate. Deliberately
    /// not GetCommonInitialSteps(): the identity pipelines never resolve a physical data store or parse
    /// a resource path, so ResolveDataStoreMiddleware and ParsePathMiddleware are absent, and every
    /// identity-specific step below is unique to this route family.
    /// </summary>
    private List<IPipelineStep> GetIdentityCommonSteps() =>
        [
            new RequestResponseLoggingMiddleware(_requestResponseLogger),
            new CoreExceptionLoggingMiddleware(
                _logger,
                TimeSpan.FromSeconds(_circuitBreakerSettings.BreakDurationSeconds)
            ),
            new TenantValidationMiddleware(_appSettings.Value.MultiTenancy, _logger),
            _serviceProvider.GetRequiredService<JwtAuthenticationMiddleware>(),
            new ValidateTenantExistsMiddleware(
                _appSettings.Value.MultiTenancy,
                _identityTenantSnapshot,
                _validateTenantExistsLogger
            ),
            new ValidateClientTenantBindingMiddleware(_validateClientTenantBindingLogger),
            new ServiceClaimAuthorizationMiddleware(
                ServiceClaimRequirement.Identity,
                _claimSetProvider,
                _serviceClaimAuthorizationLogger
            ),
            new IdentityOperationCapabilityMiddleware(
                _identityProviderBoundary,
                _identityOperationCapabilityLogger
            ),
        ];

    /// <summary>
    /// The pipeline for the three JSON-body identity operations: create, find, and search. The first
    /// eight steps from GetIdentityCommonSteps(), then content-type, body parsing, and duplicate-property
    /// checks - all gated behind the capability check, so a request for an unsupported operation never
    /// reaches content-type or body validation - and finally IdentityHandler.
    /// Body parsing and duplicate-property checks answer their 400s as application/problem+json, the
    /// only media type the identity OpenAPI document declares for them; the resource write pipelines
    /// keep those steps' application/json default.
    /// </summary>
    private PipelineProvider CreateIdentityJsonBodyPipeline()
    {
        var steps = GetIdentityCommonSteps();
        steps.AddRange([
            new ValidateContentTypeMiddleware(_logger, ContentTypePolicy.BaselineJsonOnly),
            new ParseBodyMiddleware(
                _logger,
                StringComparer.Ordinal,
                errorContentType: "application/problem+json"
            ),
            new DuplicatePropertiesMiddleware(_logger, errorContentType: "application/problem+json"),
            new IdentityHandler(
                _identityProviderBoundary,
                IdentityHandler.DefaultMaxRequestLineSize,
                _identityHandlerLogger
            ),
        ]);

        return new PipelineProvider(steps);
    }

    /// <summary>
    /// The pipeline for the two body-less identity operations: get-by-id and results polling. The same
    /// first eight steps as the JSON-body pipeline, with no content-type or body parsing since neither
    /// operation carries a request body, then IdentityHandler.
    /// </summary>
    private PipelineProvider CreateIdentityBodylessPipeline()
    {
        var steps = GetIdentityCommonSteps();
        steps.Add(
            new IdentityHandler(
                _identityProviderBoundary,
                IdentityHandler.DefaultMaxRequestLineSize,
                _identityHandlerLogger
            )
        );

        return new PipelineProvider(steps);
    }

    /// <summary>
    /// The pipeline for one page of the education-organization projection. The identity ordering
    /// authenticates the client, checks the tenant and the client's tenant binding, and authorizes the
    /// projection service claim before the request is parsed or a data store is resolved. The target is
    /// then resolved from the request's <c>dataStoreId</c>, not from the client's data-store
    /// assignment, which a projection credential does not have.
    /// </summary>
    /// <remarks>
    /// The projection reads the resolved store's primary database only. Target selection runs with a
    /// policy under which neither a snapshot request nor a configured read replica applies, so it
    /// records the primary as the effective target, which the fingerprint read and the set reader both
    /// read. Without it every database step would fail for want of a target.
    /// </remarks>
    private PipelineProvider CreateEducationOrganizationProjectionPipeline()
    {
        EducationOrganizationProjectionSettings settings = _serviceProvider
            .GetRequiredService<IOptions<EducationOrganizationProjectionSettings>>()
            .Value;
        TimeProvider timeProvider = _serviceProvider.GetRequiredService<TimeProvider>();

        List<IPipelineStep> steps =
        [
            new RequestResponseLoggingMiddleware(_requestResponseLogger),
            new CoreExceptionLoggingMiddleware(
                _logger,
                TimeSpan.FromSeconds(_circuitBreakerSettings.BreakDurationSeconds)
            ),
            new TenantValidationMiddleware(_appSettings.Value.MultiTenancy, _logger),
            _serviceProvider.GetRequiredService<JwtAuthenticationMiddleware>(),
            new ValidateTenantExistsMiddleware(
                _appSettings.Value.MultiTenancy,
                _identityTenantSnapshot,
                _validateTenantExistsLogger
            ),
            new ValidateClientTenantBindingMiddleware(_validateClientTenantBindingLogger),
            new ServiceClaimAuthorizationMiddleware(
                ServiceClaimRequirement.EducationOrganizationProjection,
                _claimSetProvider,
                _serviceClaimAuthorizationLogger
            ),
            new ParseEducationOrganizationProjectionRequestMiddleware(
                settings,
                timeProvider,
                _parseEducationOrganizationProjectionRequestLogger
            ),
            _serviceProvider.GetRequiredService<ResolveEducationOrganizationProjectionTargetMiddleware>(),
            GetSelectEffectiveTargetStep(
                DatabaseAccessIntent.ReadOnly,
                SnapshotEligibility.NotApplicable,
                ReplicaEligibility.NotApplicable
            ),
            _serviceProvider.GetRequiredService<ValidateEducationOrganizationProjectionTargetSchemaMiddleware>(),
            _serviceProvider.GetRequiredService<ResolveEducationOrganizationProjectionMappingSetMiddleware>(),
            new EducationOrganizationProjectionHandler(
                settings,
                timeProvider,
                NoOpProjectionProcessingObserver.Instance,
                _educationOrganizationProjectionHandlerLogger
            ),
        ];

        return new PipelineProvider(steps);
    }

    /// <summary>
    /// The route-qualified `.../identity/v2/identities/results` path (no trailing slash, no token) for
    /// the current request, derived from the incoming request's own path so tenant and route-qualifier
    /// segments carry through unchanged regardless of which of the five identity routes was called.
    /// Falls back to the unqualified segment when the fixed identity route text is not found, which
    /// only happens in a test double that does not model real routing. The segment match is
    /// case-insensitive because ASP.NET Core routing matches these routes case-insensitively, so a
    /// differently-cased request path (for example .../Identity/V2/Identities/find) still locates the
    /// tenant/qualifier prefix boundary correctly. The last occurrence is the real route: tenant or
    /// qualifier values can themselves spell the segment, while the tail after it (empty, "/find",
    /// "/search", an identifier, or "/results/{token}") is a single escaped segment or two and never can.
    /// </summary>
    private static string ComputeIdentityPollPathPrefix(string requestPath)
    {
        const string identitiesSegment = "/identity/v2/identities";
        int segmentIndex = requestPath.LastIndexOf(identitiesSegment, StringComparison.OrdinalIgnoreCase);
        string routeQualifiedBase =
            segmentIndex >= 0 ? requestPath[..(segmentIndex + identitiesSegment.Length)] : identitiesSegment;
        return $"{routeQualifiedBase}/results";
    }

    /// <summary>
    /// Parses the excluded domains configuration setting into an array of domain names
    /// </summary>
    private string[] GetExcludedDomainsFromConfiguration()
    {
        return string.IsNullOrWhiteSpace(_appSettings.Value.DomainsExcludedFromOpenApi)
            ? []
            : _appSettings
                .Value.DomainsExcludedFromOpenApi.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(d => d.Trim())
                .ToArray();
    }

    /// <summary>
    /// The paging values published into the served documents, read from the same configuration the
    /// request pipeline enforces so published metadata cannot disagree with runtime behavior.
    /// </summary>
    private OpenApiPagingSettings GetOpenApiPagingSettingsFromConfiguration()
    {
        return new OpenApiPagingSettings(
            _appSettings.Value.MaximumPageSize,
            _appSettings.Value.DefaultPartitionCount
        );
    }

    private JsonNode CreateResourceOpenApiSpecification()
    {
        string[] excludedDomains = GetExcludedDomainsFromConfiguration();

        OpenApiDocument openApiDocument = new(
            _logger,
            excludedDomains,
            GetOpenApiPagingSettingsFromConfiguration()
        );
        return openApiDocument.CreateDocument(
            _apiSchemaProvider.GetApiSchemaNodes(),
            OpenApiDocument.OpenApiDocumentType.Resource
        );
    }

    private JsonNode CreateDescriptorOpenApiSpecification()
    {
        string[] excludedDomains = GetExcludedDomainsFromConfiguration();

        OpenApiDocument descriptorOpenApiDocument = new(
            _logger,
            excludedDomains,
            GetOpenApiPagingSettingsFromConfiguration()
        );
        return descriptorOpenApiDocument.CreateDocument(
            _apiSchemaProvider.GetApiSchemaNodes(),
            OpenApiDocument.OpenApiDocumentType.Descriptor
        );
    }

    private JsonNode? CreateChangeQueriesOpenApiSpecification()
    {
        OpenApiDocument changeQueriesOpenApiDocument = new(_logger);
        return changeQueriesOpenApiDocument.CreateChangeQueriesDocument(
            _apiSchemaProvider.GetApiSchemaNodes()
        );
    }

    /// <summary>
    /// DMS entry point for API upsert requests
    /// </summary>
    public async Task<IFrontendResponse> Upsert(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.POST,
            scope.ServiceProvider,
            cancellationToken
        );
        await _upsertSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// Which GET pipeline serves a classified resource path.
    /// </summary>
    internal enum GetPipelineKind
    {
        Query,
        GetById,
        Partitions,
    }

    /// <summary>
    /// Selects the GET pipeline from the shared path classification, so dispatch and the pipeline's
    /// own path parsing can never recognize a path differently.
    /// </summary>
    /// <remarks>
    /// Paths that are not recognized are routed to the pipeline that already served them, and every
    /// one of those short-circuits in ParsePathMiddleware before any pipeline-specific step, so the
    /// served response does not depend on this choice.
    /// </remarks>
    internal static GetPipelineKind SelectGetPipelineKind(ResourcePathParseResult parseResult) =>
        parseResult switch
        {
            ResourcePathParseResult.Recognized
            {
                PathComponents.Operation: ResourcePathOperation.Collection,
            } => GetPipelineKind.Query,
            ResourcePathParseResult.Recognized { PathComponents.Operation: ResourcePathOperation.ById } =>
                GetPipelineKind.GetById,
            ResourcePathParseResult.Recognized
            {
                PathComponents.Operation: ResourcePathOperation.Partitions,
            } => GetPipelineKind.Partitions,
            ResourcePathParseResult.InvalidIdentifier => GetPipelineKind.GetById,
            ResourcePathParseResult.Unmatched => GetPipelineKind.Query,
            _ => throw new InvalidOperationException(
                $"Unhandled resource path parse result '{parseResult.GetType().Name}'. A new parse "
                    + "result must choose its GET pipeline explicitly."
            ),
        };

    /// <summary>
    /// DMS entry point for all API GET requests
    /// </summary>
    public async Task<IFrontendResponse> Get(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.GET,
            scope.ServiceProvider,
            cancellationToken
        );

        PipelineProvider steps = SelectGetPipelineKind(ResourcePathParser.Parse(frontendRequest.Path)) switch
        {
            GetPipelineKind.GetById => _getByIdSteps.Value,
            GetPipelineKind.Partitions => _getPartitionsSteps.Value,
            _ => _querySteps.Value,
        };

        await steps.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for all API PUT requests, which are "by id"
    /// </summary>
    public async Task<IFrontendResponse> UpdateById(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.PUT,
            scope.ServiceProvider,
            cancellationToken
        );
        await _updateSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for all API DELETE requests, which are "by id"
    /// </summary>
    public async Task<IFrontendResponse> DeleteById(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.DELETE,
            scope.ServiceProvider,
            cancellationToken
        );
        await _deleteByIdSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the token introspection request
    /// </summary>
    public async Task<IFrontendResponse> GetTokenInfo(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.POST,
            scope.ServiceProvider,
            cancellationToken
        );
        await _getTokenInfoSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the Change Queries availableChangeVersions request
    /// </summary>
    public async Task<IFrontendResponse> GetAvailableChangeVersions(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.GET,
            scope.ServiceProvider,
            cancellationToken
        );
        await _getAvailableChangeVersionsSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for resource-scoped Change Query tracked changes requests
    /// </summary>
    public async Task<IFrontendResponse> GetTrackedChanges(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.GET,
            scope.ServiceProvider,
            cancellationToken
        );
        await _getTrackedChangesSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for a data-route request made with an unsupported HTTP method
    /// </summary>
    public async Task<IFrontendResponse> MethodNotAllowed(
        FrontendRequest frontendRequest,
        string requestMethodName
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(frontendRequest, RequestMethod.UNSUPPORTED, scope.ServiceProvider)
        {
            UnsupportedMethodName = requestMethodName,
        };
        await _methodNotAllowedSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for a tracked-change route request made with an unsupported HTTP method
    /// </summary>
    public async Task<IFrontendResponse> MethodNotAllowedForTrackedChange(
        FrontendRequest frontendRequest,
        string requestMethodName
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(frontendRequest, RequestMethod.UNSUPPORTED, scope.ServiceProvider)
        {
            UnsupportedMethodName = requestMethodName,
        };
        await _trackedChangeMethodNotAllowedSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the identity create request: POST /identity/v2/identities
    /// </summary>
    public async Task<IFrontendResponse> IdentityCreate(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.POST,
            scope.ServiceProvider,
            cancellationToken
        )
        {
            IdentityOperation = Identity.IdentityOperation.Create,
            IdentityPollPathPrefix = ComputeIdentityPollPathPrefix(frontendRequest.Path),
        };
        await _identityJsonBodySteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the identity get-by-id request: GET /identity/v2/identities/{id}
    /// </summary>
    public async Task<IFrontendResponse> IdentityGetById(
        FrontendRequest frontendRequest,
        string uniqueId,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.GET,
            scope.ServiceProvider,
            cancellationToken
        )
        {
            IdentityOperation = Identity.IdentityOperation.GetById,
            IdentityRouteValue = uniqueId,
            IdentityPollPathPrefix = ComputeIdentityPollPathPrefix(frontendRequest.Path),
        };
        await _identityBodylessSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the identity find request: POST /identity/v2/identities/find
    /// </summary>
    public async Task<IFrontendResponse> IdentityFind(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.POST,
            scope.ServiceProvider,
            cancellationToken
        )
        {
            IdentityOperation = Identity.IdentityOperation.Find,
            IdentityPollPathPrefix = ComputeIdentityPollPathPrefix(frontendRequest.Path),
        };
        await _identityJsonBodySteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the identity search request: POST /identity/v2/identities/search
    /// </summary>
    public async Task<IFrontendResponse> IdentitySearch(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.POST,
            scope.ServiceProvider,
            cancellationToken
        )
        {
            IdentityOperation = Identity.IdentityOperation.Search,
            IdentityPollPathPrefix = ComputeIdentityPollPathPrefix(frontendRequest.Path),
        };
        await _identityJsonBodySteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for the identity asynchronous job results poll request:
    /// GET /identity/v2/identities/results/{token}
    /// </summary>
    public async Task<IFrontendResponse> IdentityResults(
        FrontendRequest frontendRequest,
        string requestToken,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.GET,
            scope.ServiceProvider,
            cancellationToken
        )
        {
            IdentityOperation = Identity.IdentityOperation.Results,
            IdentityRouteValue = requestToken,
            IdentityPollPathPrefix = ComputeIdentityPollPathPrefix(frontendRequest.Path),
        };
        await _identityBodylessSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for one page of the education-organization projection:
    /// GET {prefix}/management/education-organizations
    /// </summary>
    public async Task<IFrontendResponse> GetEducationOrganizationProjection(
        FrontendRequest frontendRequest,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        RequestInfo requestInfo = new(
            frontendRequest,
            RequestMethod.GET,
            scope.ServiceProvider,
            cancellationToken
        );
        await _educationOrganizationProjectionSteps.Value.Run(requestInfo);
        return requestInfo.FrontendResponse;
    }

    /// <summary>
    /// DMS entry point for data model information from ApiSchema.json
    /// </summary>
    public IList<IDataModelInfo> GetDataModelInfo()
    {
        ApiSchemaDocuments apiSchemaDocuments = new(_apiSchemaProvider.GetApiSchemaNodes(), _logger);

        IList<IDataModelInfo> result = [];
        foreach (ProjectSchema projectSchema in apiSchemaDocuments.GetAllProjectSchemas())
        {
            result.Add(
                new DataModelInfo(
                    projectSchema.ProjectName.Value,
                    projectSchema.ResourceVersion.Value,
                    projectSchema.Description
                )
            );
        }
        return result;
    }

    /// <summary>
    /// DMS entry point to get resource dependencies
    /// </summary>
    /// <returns>JSON array ordered by dependency sequence</returns>
    public JsonArray GetDependencies()
    {
        return new JsonArray(
            _resourceLoadCalculator
                .GetLoadOrder()
                .Select(loadOrder =>
                    JsonValue.Create(
                        new
                        {
                            resource = loadOrder.Resource,
                            order = loadOrder.Group,
                            operations = loadOrder.Operations,
                        }
                    )
                )
                .ToArray<JsonNode?>()
        );
    }

    /// <summary>
    /// DMS entry point to get resource dependencies in GraphML format
    /// </summary>
    /// <returns>JSON array ordered by dependency sequence</returns>
    public GraphML GetDependenciesAsGraphML()
    {
        return _resourceDependencyGraphMLFactory.CreateGraphML();
    }

    /// <summary>
    /// DMS entry point to get the OpenAPI specification for resources, derived from core and extension ApiSchemas.
    /// Servers array should be provided by the front end.
    /// </summary>
    public JsonNode GetResourceOpenApiSpecification(JsonArray servers)
    {
        return AddEndpointSpecificOpenApiMetadata(_resourceOpenApiSpecification.Value, servers);
    }

    /// <summary>
    /// DMS entry point to get the OpenAPI specification for descriptors, derived from core and extension ApiSchemas
    /// Servers array should be provided by the front end.
    /// </summary>
    public JsonNode GetDescriptorOpenApiSpecification(JsonArray servers)
    {
        return AddEndpointSpecificOpenApiMetadata(_descriptorOpenApiSpecification.Value, servers);
    }

    /// <summary>
    /// DMS entry point to get the standalone Change-Queries OpenAPI specification from the core ApiSchema.
    /// Servers array should be provided by the front end.
    /// </summary>
    public JsonNode? GetChangeQueriesOpenApiSpecification(JsonArray servers)
    {
        if (_changeQueriesOpenApiSpecification.Value is not JsonNode specification)
        {
            return null;
        }

        return AddEndpointSpecificOpenApiMetadata(specification, servers);
    }

    /// <summary>
    /// DMS entry point to determine whether the standalone Change-Queries OpenAPI specification is present.
    /// </summary>
    public bool HasChangeQueriesOpenApiSpecification()
    {
        return _changeQueriesOpenApiSpecification.Value is not null;
    }

    /// <summary>
    /// DMS entry point to get the fixed identity OpenAPI specification. The document
    /// itself is loaded once by <see cref="OpenApi.IdentityOpenApiDocument" />; this method only adds
    /// the request-specific servers array and the shared OAuth2 security section, exactly as every
    /// other served OpenAPI document does.
    /// </summary>
    public JsonNode GetIdentityOpenApiSpecification(JsonArray servers)
    {
        return AddEndpointSpecificOpenApiMetadata(IdentityOpenApiDocument.Document, servers);
    }

    private JsonNode AddEndpointSpecificOpenApiMetadata(JsonNode cachedSpecification, JsonArray servers)
    {
        JsonNode specification = cachedSpecification.DeepClone();
        specification["servers"] = servers.DeepClone();
        AddOAuth2SecuritySection(specification);

        return specification;
    }

    /// <summary>
    /// Adds the OAuth2 security section to the OpenAPI specification.
    /// </summary>
    private void AddOAuth2SecuritySection(JsonNode specification)
    {
        string schemeName = "oauth2_client_credentials";

        string tokenUrl = _appSettings.Value.AuthenticationService!;
        if (specification["components"] is not JsonObject components)
        {
            components = new JsonObject();
            specification["components"] = components;
        }

        if (components["securitySchemes"] is not JsonObject securitySchemes)
        {
            securitySchemes = new JsonObject();
            components["securitySchemes"] = securitySchemes;
        }

        var oauth2Scheme = new JsonObject
        {
            ["type"] = "oauth2",
            ["description"] = "Ed-Fi API OAuth 2.0 Client Credentials Grant Type authorization",
            ["flows"] = new JsonObject
            {
                ["clientCredentials"] = new JsonObject
                {
                    ["tokenUrl"] = tokenUrl,
                    ["scopes"] = new JsonObject(),
                },
            },
        };

        securitySchemes[schemeName] = oauth2Scheme;

        specification["security"] = new JsonArray { new JsonObject { [schemeName] = new JsonArray() } };
    }

    /// <summary>
    /// Reloads the claimsets cache by clearing it and forcing an immediate reload from CMS
    /// </summary>
    /// <param name="tenant">Optional tenant identifier for multi-tenant deployments</param>
    public async Task<IFrontendResponse> ReloadClaimsetsAsync(string? tenant = null)
    {
        _logger.LogInformation("Claimsets reload requested");

        try
        {
            // Clear the cached claim sets for this tenant
            await _cachedClaimSetProvider.InvalidateCacheAsync(tenant);
            _logger.LogInformation("Claimsets cache cleared successfully");

            // Force immediate reload by calling GetAllClaimSets(), which will fetch from CMS and populate the cache
            var claimSets = await _claimSetProvider.GetAllClaimSets(tenant);
            _logger.LogInformation(
                "Claimsets reloaded successfully. Retrieved {ClaimSetCount} claimsets from the Configuration Service",
                claimSets.Count
            );

            return new FrontendResponse(
                StatusCode: 200,
                Body: JsonNode.Parse("""{"message": "Claimsets reloaded successfully"}"""),
                Headers: []
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception occurred during claimsets reload");
            var errorResponse = new JsonObject { ["error"] = $"Error during claimsets reload: {ex.Message}" };
            return new FrontendResponse(StatusCode: 500, Body: errorResponse, Headers: []);
        }
    }

    /// <summary>
    /// Views current claimsets from the provider
    /// </summary>
    /// <param name="tenant">Optional tenant identifier for multi-tenant deployments</param>
    public async Task<IFrontendResponse> ViewClaimsetsAsync(string? tenant = null)
    {
        _logger.LogInformation("Claimsets view requested");

        try
        {
            var claimSets = await _claimSetProvider.GetAllClaimSets(tenant);

            _logger.LogInformation("Retrieved {ClaimSetCount} claimsets", claimSets.Count);

            var claimSetsJson = JsonSerializer.Serialize(
                claimSets,
                new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                }
            );

            return new FrontendResponse(StatusCode: 200, Body: JsonNode.Parse(claimSetsJson), Headers: []);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception occurred during claimsets view");
            var errorResponse = new JsonObject { ["error"] = $"Error retrieving claimsets: {ex.Message}" };
            return new FrontendResponse(StatusCode: 500, Body: errorResponse, Headers: []);
        }
    }

    /// <summary>
    /// Gets all available profile names for a tenant.
    /// </summary>
    /// <param name="tenantId">Optional tenant identifier for multi-tenant deployments</param>
    /// <returns>List of profile names</returns>
    public async Task<IReadOnlyList<string>> GetProfileNamesAsync(string? tenantId)
    {
        return await _profileService.GetProfileNamesAsync(tenantId);
    }

    /// <summary>
    /// Gets the OpenAPI specification for a specific profile.
    /// </summary>
    /// <param name="profileName">The name of the profile</param>
    /// <param name="tenantId">Optional tenant identifier for multi-tenant deployments</param>
    /// <param name="servers">The servers array for the OpenAPI spec</param>
    /// <returns>The filtered OpenAPI specification, or null if profile not found</returns>
    public async Task<JsonNode?> GetProfileOpenApiSpecificationAsync(
        string profileName,
        string? tenantId,
        JsonArray servers
    )
    {
        // Delegate profile filtering and cache ownership to IProfileService. Endpoint-specific OpenAPI
        // metadata is applied after cache retrieval so request-specific server URLs do not leak across requests.
        JsonNode? profileSpecification = await _profileService.GetProfileOpenApiSpecAsync(
            profileName,
            tenantId,
            () => _resourceOpenApiSpecification.Value.DeepClone(),
            _resourceIdentityMembers.Value,
            _apiSchemaProvider.SchemaLoadId
        );

        return profileSpecification is null
            ? null
            : AddEndpointSpecificOpenApiMetadata(profileSpecification, servers);
    }
}
