// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Response;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.Middleware;

/// <summary>
/// Middleware that invokes Core's ProfileWritePipeline.Execute() for POST/PUT requests
/// governed by a writable profile, and attaches the resulting BackendProfileWriteContext
/// to the request for downstream backend consumption.
/// </summary>
internal class ProfileWritePipelineMiddleware(ILogger<ProfileWritePipelineMiddleware> logger) : IPipelineStep
{
    public async Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        // Short-circuit: not a write operation
        if (requestInfo.Method is not (RequestMethod.POST or RequestMethod.PUT))
        {
            await next();
            return;
        }

        // Short-circuit: no profile context
        if (requestInfo.ProfileContext is null)
        {
            await next();
            return;
        }

        var mappingSet = requestInfo.MappingSet
            ?? throw new InvalidOperationException(
                "A resolved relational mapping set is required before executing profile write requests. "
                    + "Ensure ResolveMappingSetMiddleware runs before ProfileWritePipelineMiddleware."
            );

        var profileContext = requestInfo.ProfileContext;
        var writeContentType = profileContext.ResourceProfile.WriteContentType;

        // No writable profile content type — pass through
        if (writeContentType is null)
        {
            await next();
            return;
        }

        var profileName = profileContext.ProfileName;
        var resourceName = profileContext.ResourceProfile.ResourceName;
        var method = requestInfo.Method == RequestMethod.POST ? "POST" : "PUT";
        var operation = requestInfo.Method == RequestMethod.POST ? "upsert" : "update";
        var isCreate = requestInfo.Method == RequestMethod.POST;

        logger.LogDebug(
            "ProfileWritePipelineMiddleware: Executing profile write pipeline for profile {ProfileName}, "
                + "resource {ResourceName}, method {Method}. TraceId: {TraceId}",
            LoggingSanitizer.SanitizeInternalValueForLogging(profileName),
            LoggingSanitizer.SanitizeInternalValueForLogging(resourceName),
            method,
            LoggingSanitizer.SanitizeCorrelationId(requestInfo.FrontendRequest.TraceId.Value)
        );

        // Resolve the write plan from the mapping set.
        // Derive the qualified resource name from ProjectSchema/ResourceSchema — both are populated
        // by ProvideApiSchemaMiddleware / ValidateEndpointMiddleware earlier in the pipeline, whereas
        // requestInfo.ResourceInfo is not populated until BuildResourceInfoMiddleware runs after this one.
        var qualifiedResourceName = new QualifiedResourceName(
            requestInfo.ProjectSchema.ProjectName.Value,
            requestInfo.ResourceSchema.ResourceName.Value
        );

        ResourceWritePlan writePlan;
        try
        {
            writePlan = mappingSet.GetWritePlanOrThrow(qualifiedResourceName);
        }
        catch (Exception ex) when (ex is NotSupportedException or MissingWritePlanLookupGuardRailException)
        {
            logger.LogWarning(
                ex,
                "ProfileWritePipelineMiddleware: Write plan not available for resource {ResourceName}. "
                    + "Rejecting writable profile request. TraceId: {TraceId}",
                LoggingSanitizer.SanitizeInternalValueForLogging(resourceName),
                LoggingSanitizer.SanitizeCorrelationId(requestInfo.FrontendRequest.TraceId.Value)
            );
            requestInfo.FrontendResponse = new FrontendResponse(
                StatusCode: 400,
                Body: FailureResponse.ForDataPolicyEnforced(profileName, requestInfo.FrontendRequest.TraceId),
                Headers: []
            );
            return;
        }

        // Resource identity JSON paths drive identity preservation: identity
        // members/references hidden by the writable profile are still implicitly
        // included in the shaped write so the resource identity can be computed.
        IReadOnlyList<string> resourceIdentityJsonPaths =
        [
            .. requestInfo.ResourceSchema.IdentityJsonPaths.Select(static path => path.Value),
        ];

        // Build scope catalog from the write plan, augmented with any inlined scopes
        // discovered from the content type tree that have no backing table, and with the
        // visible objects that hold a table-backed collection
        var tableScopeSet = new HashSet<string>(
            writePlan.TablePlansInDependencyOrder.Select(tp => tp.TableModel.JsonScope.Canonical)
        );
        var inlinedScopes = ContentTypeScopeDiscovery.DiscoverInlinedScopes(
            writeContentType,
            tableScopeSet,
            requestInfo.ResourceSchema.JsonSchemaForInsert,
            resourceIdentityJsonPaths
        );
        var scopeCatalog = CompiledScopeAdapterFactory.BuildFromWritePlan(writePlan, inlinedScopes);

        // Build the per-scope schema-required map by walking jsonSchemaForInsert
        // for every scope in the catalog. CreatabilityAnalyzer evaluates required
        // members per jsonScope (not just root), so a root-only entry would let a
        // hidden required non-identity member at a nested or collection scope slip
        // through as Creatable=true. The same map is captured for the stored-state
        // projection rerun below so child-create decisions during POST-as-update
        // and update flows see the same required-member metadata.
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope =
            EffectiveSchemaRequiredMembersBuilder.Build(
                requestInfo.ResourceSchema.JsonSchemaForInsert,
                scopeCatalog
            );

        // Execute the profile write pipeline (request-side only, no stored document yet).
        // This middleware only runs for POST/PUT with a writable profile (guarded above),
        // so the resolved content type is always Write.
        ProfileWritePipelineResult result = ProfileWritePipeline.Execute(
            canonicalizedRequestBody: requestInfo.ParsedBody,
            writeContentType: writeContentType,
            resolvedContentType: ProfileContentType.Write,
            scopeCatalog: scopeCatalog,
            storedDocument: null,
            isCreate: isCreate,
            profileName: profileName,
            resourceName: resourceName,
            method: method,
            operation: operation,
            effectiveSchemaRequiredMembersByScope: effectiveSchemaRequiredMembersByScope,
            deferCreatabilityViolations: true,
            resourceIdentityJsonPaths: resourceIdentityJsonPaths
        );

        // Handle failures
        if (result.HasProfile && !result.Failures.IsEmpty)
        {
            logger.LogDebug(
                "ProfileWritePipelineMiddleware: Profile pipeline returned {FailureCount} failures "
                    + "for profile {ProfileName}, resource {ResourceName}. TraceId: {TraceId}",
                result.Failures.Length,
                LoggingSanitizer.SanitizeInternalValueForLogging(profileName),
                LoggingSanitizer.SanitizeInternalValueForLogging(resourceName),
                LoggingSanitizer.SanitizeCorrelationId(requestInfo.FrontendRequest.TraceId.Value)
            );

            // Collection value-filter violations and duplicate visible
            // collection-item collisions are request data validation failures
            // (data-validation-failed); creatability and other profile-policy failures
            // remain data-policy-enforced; internal categories surface as server errors.
            requestInfo.FrontendResponse = ProfileWriteFailureResponseMapper.Map(
                result.Failures,
                profileName,
                requestInfo.FrontendRequest.TraceId
            );
            return;
        }

        // No profile applies from the pipeline's perspective
        if (!result.HasProfile || result.Request is null)
        {
            await next();
            return;
        }

        // Build the backend profile write context with a captured stored-state projection invoker.
        // The same per-scope required-members map is captured here so the projection rerun
        // (isCreate: false, but child-create decisions still depend on required members)
        // sees identical schema metadata to the request-side analysis above. The invoker also
        // captures a snapshot of the request body this pass shaped, taken now because later
        // middleware adds members to the parsed body.
        var invoker = new CapturedStoredStateProjectionInvoker(
            requestInfo.ParsedBody.DeepClone(),
            writeContentType,
            profileName,
            resourceName,
            method,
            effectiveSchemaRequiredMembersByScope,
            resourceIdentityJsonPaths
        );

        requestInfo.BackendProfileWriteContext = new BackendProfileWriteContext(
            Request: result.Request,
            ProfileName: profileContext.ProfileName,
            CompiledScopeCatalog: scopeCatalog,
            StoredStateProjectionInvoker: invoker,
            SchemaRequiredMemberPathsByTableScope: EffectiveSchemaRequiredMembersBuilder.BuildRequiredMemberPathsByTableScope(
                requestInfo.ResourceSchema.JsonSchemaForInsert,
                tableScopeSet
            )
        );

        await next();
    }

    /// <summary>
    /// Captured invoker that re-executes the profile write pipeline with a stored
    /// document to produce the stored-state projection (ProfileAppliedWriteContext).
    /// </summary>
    /// <remarks>
    /// The rerun shapes <paramref name="canonicalizedRequestBody"/>, the request body the
    /// request-side pass shaped, not the writable body that pass produced. Shaping reads only
    /// the request and the profile, so the rerun produces the same writable body. The writable
    /// body has lost the members the profile hides, so a collection item filter that tests a
    /// hidden member, such as a <c>countryDescriptor</c> the rule leaves out, would reject an
    /// item the request-side pass accepted.
    /// </remarks>
    private sealed class CapturedStoredStateProjectionInvoker(
        JsonNode canonicalizedRequestBody,
        ContentTypeDefinition writeContentType,
        string profileName,
        string resourceName,
        string method,
        IReadOnlyDictionary<string, IReadOnlyList<string>> effectiveSchemaRequiredMembersByScope,
        IReadOnlyList<string> resourceIdentityJsonPaths
    ) : IStoredStateProjectionInvoker
    {
        public ProfileAppliedWriteContext ProjectStoredState(
            JsonNode storedDocument,
            ProfileAppliedWriteRequest request,
            IReadOnlyList<CompiledScopeDescriptor> scopeCatalog
        )
        {
            var operation = method == "POST" ? "upsert" : "update";

            ProfileWritePipelineResult result = ProfileWritePipeline.Execute(
                canonicalizedRequestBody: canonicalizedRequestBody,
                writeContentType: writeContentType,
                resolvedContentType: ProfileContentType.Write,
                scopeCatalog: scopeCatalog,
                storedDocument: storedDocument,
                isCreate: false,
                profileName: profileName,
                resourceName: resourceName,
                method: method,
                operation: operation,
                effectiveSchemaRequiredMembersByScope: effectiveSchemaRequiredMembersByScope,
                deferCreatabilityViolations: true,
                resourceIdentityJsonPaths: resourceIdentityJsonPaths
            );

            if (result.Context is not null)
            {
                return result.Context;
            }

            var failureDetail =
                result.Failures.Length > 0
                    ? $" Failures ({result.Failures.Length}): {LoggingSanitizer.SanitizeInternalValueForLogging(string.Join("; ", result.Failures.Select(f => f.Message)))}"
                    : string.Empty;

            throw new InvalidOperationException(
                $"Profile pipeline did not produce a ProfileAppliedWriteContext for stored-state projection. "
                    + $"Profile: {LoggingSanitizer.SanitizeInternalValueForLogging(profileName)}, Resource: {LoggingSanitizer.SanitizeInternalValueForLogging(resourceName)}, Method: {method}.{failureDetail}"
            );
        }
    }
}
