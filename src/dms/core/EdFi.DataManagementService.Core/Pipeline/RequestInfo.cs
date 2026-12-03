// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.EducationOrganizationProjection;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Identity;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Security.Model;
using EdFi.DataManagementService.Identity;

namespace EdFi.DataManagementService.Core.Pipeline;

/// <summary>
/// Data container for API request processing, enriched by pipeline steps and handlers
/// </summary>
internal class RequestInfo(
    FrontendRequest _frontendRequest,
    RequestMethod _method,
    IServiceProvider _scopedServiceProvider,
    CancellationToken _requestCancellationToken = default
)
{
    /// <summary>
    /// An API request sent from the frontend to be processed
    /// </summary>
    public FrontendRequest FrontendRequest
    {
        get => _frontendRequest;
        set => _frontendRequest = value;
    }

    /// <summary>
    /// The request method from a DMS frontend - GET, POST, PUT, DELETE
    /// </summary>
    public RequestMethod Method
    {
        get => _method;
        set => _method = value;
    }

    /// <summary>
    /// The actual HTTP method name of a request whose method is not one of the supported
    /// verbs, e.g. "PATCH". Set only when Method is RequestMethod.UNSUPPORTED.
    /// Read it through <see cref="MethodName"/> rather than directly.
    /// </summary>
    public string? UnsupportedMethodName { get; set; }

    /// <summary>
    /// The HTTP verb to attribute this request to, for the 405 error message and for request
    /// logging. An unsupported-method request carries its real verb on UnsupportedMethodName;
    /// using Method there would surface the literal "UNSUPPORTED", so operators searching logs
    /// for PATCH would find nothing and the 405 body would name the wrong method. Single
    /// accessor so the two readers cannot disagree about whether the name can be absent.
    /// </summary>
    public string MethodName => UnsupportedMethodName ?? Method.ToString();

    /// <summary>
    /// The important parts of the request URL path in object form
    /// </summary>
    public PathComponents PathComponents { get; set; } = No.PathComponents;

    /// <summary>
    /// Provides information from a set of ApiSchema.json documents
    /// </summary>
    public ApiSchemaDocuments ApiSchemaDocuments { get; set; } = No.ApiSchemaDocument;

    /// <summary>
    /// Provides information from the ProjectSchema portion of an ApiSchema.json document
    /// </summary>
    public ProjectSchema ProjectSchema { get; set; } = No.ProjectSchema;

    /// <summary>
    /// Provides information from the ResourceSchema portion of an ApiSchema.json document
    /// </summary>
    public ResourceSchema ResourceSchema { get; set; } = No.ResourceSchema;

    /// <summary>
    /// API resource information for passing along to backends.
    /// </summary>
    public ResourceInfo ResourceInfo { get; set; } = No.ResourceInfo;

    /// <summary>
    /// API document information for passing along to backends.
    /// </summary>
    public DocumentInfo DocumentInfo { get; set; } = No.DocumentInfo;

    /// <summary>
    /// The API response to be returned to the frontend
    /// </summary>
    public IFrontendResponse FrontendResponse { get; set; } = No.FrontendResponse;

    /// <summary>
    /// The exception the pipeline caught and converted into an error response, captured
    /// so the outer request logging middleware can attach it to the structured
    /// request-failure event in the live pipeline order.
    /// </summary>
    public Exception? CaughtException { get; set; }

    /// <summary>
    /// I/O failure raised by the caller's request stream. Let the frontend handle the original
    /// exception so transport-specific responses, such as a request-size rejection, are preserved.
    /// </summary>
    public IOException? BodyReadException { get; set; }

    /// <summary>
    /// Body in Json format
    /// </summary>
    public JsonNode ParsedBody { get; set; } = No.JsonNode;

    /// <summary>
    /// Submitted path of the first duplicate found during parsing, or null when none was found.
    /// </summary>
    public string? DuplicatePropertyPath { get; set; }

    /// <summary>
    /// Pagination parameters for GET by query
    /// </summary>
    public PaginationParameters PaginationParameters { get; set; } = No.PaginationParameters;

    /// <summary>
    /// How a live collection query pages. Set by ValidateQueryMiddleware at a single assignment site,
    /// and only once that middleware's validation succeeds, so a request it rejects never carries a
    /// typed paging choice. <see cref="PaginationParameters"/> gives no such guarantee: it is assigned
    /// as soon as it parses cleanly, ahead of the later validation steps that can still reject the
    /// request. Change Query endpoints keep reading PaginationParameters directly and never page by
    /// cursor.
    /// </summary>
    public CollectionPaging CollectionPaging { get; set; } = No.CollectionPaging;

    /// <summary>
    /// Query elements for GET by query
    /// </summary>
    public QueryElement[] QueryElements { get; set; } = [];

    /// <summary>
    /// The desired partition count for a partitions request: the client's validated value, or the
    /// configured default when the request omitted it. Set by ValidatePartitionQueryMiddleware at a
    /// single assignment site, and only once every one of that middleware's checks succeeds, so a
    /// request it rejects never carries a count a handler could act on. Null on every other pipeline,
    /// which have no partition count to describe.
    /// </summary>
    public int? RequestedPartitionCount { get; set; }

    /// <summary>
    /// The parsed and validated change-version window from the minChangeVersion /
    /// maxChangeVersion query parameters. ChangeVersionRange.None when neither is
    /// supplied. Set by ValidateQueryMiddleware before query-field matching.
    /// </summary>
    public ChangeVersionRange ChangeVersionRange { get; set; } = ChangeVersionRange.None;

    /// <summary>
    /// The page anchor: the ordering key a page's cursor bounds, a partition's boundaries, and the
    /// continuation token this request's response emits are all expressed in. Resolved by
    /// ValidateQueryMiddleware or ValidatePartitionQueryMiddleware from two inputs: this request's
    /// <see cref="ChangeVersionRange"/> and its effective data-store target. It is set alongside the
    /// window, so a request cannot carry one without the other; the target is read from the request
    /// scope, having been recorded by an earlier step.
    /// <para>
    /// The window alone does not determine it. The same min-only window resolves DocumentId against
    /// live data, where an update can move a row later within a still-open window, and ContentVersion
    /// against a frozen snapshot, where nothing moves. A read replica is not frozen and keeps the
    /// live rule. Both inputs are overridden by the UseLegacyDocumentIdOrderingForChangeQueries
    /// switch, which resolves DocumentId for every window shape on every data store.
    /// </para>
    /// <para>
    /// Only the live GET-many and /partitions pipelines act on it. The Change Query pipeline composes
    /// the same validation step and so resolves a value here too — a /deletes request carrying
    /// maxChangeVersion resolves ContentVersion like any other — but nothing on that pipeline reads it:
    /// a tracked-change request travels on its own contract, which carries no anchor. Every remaining
    /// pipeline leaves the PageOrderingMode.DocumentId default in place.
    /// </para>
    /// </summary>
    public PageOrderingMode PageOrderingMode { get; set; } = PageOrderingMode.DocumentId;

    /// <summary>
    /// The parsed resource-scoped Change Query operation for /deletes or /keyChanges.
    /// Null outside the tracked Change Query pipeline.
    /// </summary>
    public ChangeQueryEndpointOperation? ChangeQueryOperation { get; set; }

    /// <summary>
    /// Collection of authorization strategy filters, each specifying
    /// collection of filters and filter operator
    /// </summary>
    public AuthorizationStrategyEvaluator[] AuthorizationStrategyEvaluators { get; set; } = [];

    /// <summary>
    /// ResourceActionAuthStrategies for the request
    /// </summary>
    public IReadOnlyList<string> ResourceActionAuthStrategies { get; set; } = [];

    /// <summary>
    /// What the claim set grants a POST for Create and for Update, kept to render the denial or
    /// security-configuration failure of whichever action the target selects. Null for other methods.
    /// </summary>
    public UpsertActionPolicies? UpsertActionPolicies { get; set; }

    /// <summary>
    /// The Create and Update policies a POST hands the backend, built from
    /// <see cref="UpsertActionPolicies"/>. Null for other methods.
    /// </summary>
    public UpsertActionAuthorization? UpsertActionAuthorization { get; set; }

    /// <summary>
    /// The application context resolved for a request that requires ownership configuration.
    /// Null when the request has not required application context or resolution did not succeed.
    /// </summary>
    public ApplicationContext? ApplicationContext { get; set; }

    /// <summary>
    /// ApiDetails retrieved from the token, used for resource authorization.
    /// This will be null when the frontend passes the request, and will be populated
    /// by the JWT authentication middleware in Core.
    /// </summary>
    public ClientAuthorizations ClientAuthorizations { get; set; } = No.ClientAuthorizations;

    /// <summary>
    /// Route qualifiers extracted from the URL path (e.g., district ID, school year)
    /// that determine which data store to route the request to.
    /// Empty if no route qualifiers are configured.
    /// </summary>
    public Dictionary<RouteQualifierName, RouteQualifierValue> RouteQualifiers { get; set; } = [];

    /// <summary>
    /// Profile context for profile-based data filtering, if a profile applies to this request.
    /// Null if no profile applies (no profile assigned, or not a profiled endpoint).
    /// </summary>
    public ProfileContext? ProfileContext { get; set; }

    /// <summary>
    /// The cached database fingerprint from the dms.EffectiveSchema singleton row.
    /// Set by ValidateDatabaseFingerprintMiddleware.
    /// Null when the request short-circuits before fingerprint validation completes.
    /// </summary>
    public DatabaseFingerprint? DatabaseFingerprint { get; set; }

    /// <summary>
    /// The compiled mapping set for the current request's database instance.
    /// Set by ResolveMappingSetMiddleware.
    /// Supported relational handler paths should have this populated before repository
    /// execution. Null when the request short-circuits before mapping-set resolution completes.
    /// </summary>
    public MappingSet? MappingSet { get; set; }

    /// <summary>
    /// Optional profile write context when a writable profile applies to the current
    /// write request. Produced by ProfileWritePipelineMiddleware. Null when no writable
    /// profile applies or the request is not a write operation.
    /// </summary>
    public BackendProfileWriteContext? BackendProfileWriteContext { get; set; }

    /// <summary>
    /// The service provider for the current request scope.
    /// Used by middlewares and handlers to resolve scoped services.
    /// </summary>
    public IServiceProvider ScopedServiceProvider
    {
        get => _scopedServiceProvider;
        set => _scopedServiceProvider = value;
    }

    /// <summary>
    /// Cancellation token supplied by the frontend for aborting request-scoped work.
    /// </summary>
    public CancellationToken RequestCancellationToken
    {
        get => _requestCancellationToken;
        set => _requestCancellationToken = value;
    }

    /// <summary>
    /// The fixed identity operation this request performs, set by the facade before the identity
    /// pipeline runs. Null on every non-identity pipeline.
    /// </summary>
    public IdentityOperation? IdentityOperation { get; set; }

    /// <summary>
    /// The identity provider instance resolved once per request by
    /// <see cref="Middleware.IdentityOperationCapabilityMiddleware"/> through
    /// <see cref="Identity.IdentityProviderBoundary"/>, immediately after activation succeeds.
    /// Null on every non-identity pipeline and on an identity request whose activation failed - in
    /// that case a provider-configuration 500 is already on <see cref="FrontendResponse"/> and no
    /// operation runs. <see cref="Handler.IdentityHandler"/> invokes the requested operation against
    /// this same instance, so a provider can never observe a <see cref="IdentityCapabilities"/> value
    /// that differs from the one its call was gated on.
    /// </summary>
    public IIdentityService? IdentityProvider { get; set; }

    /// <summary>
    /// The identity provider's <c>Capabilities</c>, captured exactly once by
    /// <see cref="Middleware.IdentityOperationCapabilityMiddleware"/> immediately after
    /// <see cref="IdentityProvider"/> is resolved. <see cref="IdentityCapabilities.None"/> (the
    /// default) on every non-identity pipeline and on an identity request whose capability read
    /// failed. <see cref="Handler.IdentityHandler"/> reads this captured value rather than the
    /// provider's getter again, so the gate and the results-token invariant always agree.
    /// </summary>
    public IdentityCapabilities IdentityCapabilities { get; set; }

    /// <summary>
    /// The identity route value the facade extracted for this request: the UniqueId for
    /// <see cref="Core.Identity.IdentityOperation.GetById"/>, or the request token for
    /// <see cref="Core.Identity.IdentityOperation.Results"/>. Null for Create, Find, and Search, which
    /// carry no route value, and on every non-identity pipeline.
    /// <see cref="Handler.IdentityHandler"/> rejects a present-but-blank value with 400 before
    /// building <see cref="IdentityRequestContext"/>.
    /// </summary>
    public string? IdentityRouteValue { get; set; }

    /// <summary>
    /// The route-qualified <c>.../identity/v2/identities/results</c> path (no trailing slash, no
    /// token), set by the facade for every identity operation. <see cref="Handler.IdentityHandler"/>
    /// appends the escaped request token to this prefix to compose the <c>Location</c> header for an
    /// accepted asynchronous find/search and for an in-progress results poll, and passes it to
    /// <see cref="Identity.IdentityRequestTokenRule.Evaluate"/> as the composed-path budget check's
    /// prefix. Empty string on every non-identity pipeline.
    /// </summary>
    public string IdentityPollPathPrefix { get; set; } = string.Empty;

    /// <summary>
    /// The accepted parameters of an education-organization projection request, set by
    /// <see cref="Middleware.ParseEducationOrganizationProjectionRequestMiddleware"/> only once every
    /// parameter, including any cursor, has been accepted. Null on every other pipeline.
    /// </summary>
    public EducationOrganizationProjectionRequest? EducationOrganizationProjectionRequest { get; set; }
}
