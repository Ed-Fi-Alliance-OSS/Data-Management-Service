// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.Backend;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Response;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using static EdFi.DataManagementService.Core.External.Backend.DeleteResult;
using static EdFi.DataManagementService.Core.Handler.Utility;

namespace EdFi.DataManagementService.Core.Handler;

/// <summary>
/// Handles a delete request that has made it through the middleware pipeline steps.
/// </summary>
internal class DeleteByIdHandler(ILogger _logger, ResiliencePipeline _resiliencePipeline) : IPipelineStep
{
    public async Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        _logger.LogDebug("Entering DeleteByIdHandler - {TraceId}", requestInfo.FrontendRequest.TraceId.Value);
        LogIfNoneMatchIgnoredOnWrite(_logger, requestInfo);

        // Resolve repository from the per-request scoped service provider
        var documentStoreRepository =
            requestInfo.ScopedServiceProvider.GetRequiredService<IDocumentStoreRepository>();
        var mappingSet = RequireMappingSet(requestInfo, "delete");

        var deleteResult = await ExecuteWithRetryLogging(
            _resiliencePipeline,
            _logger,
            "delete",
            requestInfo.FrontendRequest.TraceId,
            r => IsRetryableResult(r),
            r => r is DeleteSuccess,
            async ct =>
                await documentStoreRepository.DeleteDocumentById(
                    new DeleteRequest(
                        DocumentUuid: requestInfo.PathComponents.DocumentUuid,
                        ResourceInfo: requestInfo.ResourceInfo,
                        TraceId: requestInfo.FrontendRequest.TraceId,
                        Headers: requestInfo.FrontendRequest.Headers,
                        MappingSet: mappingSet
                    )
                    {
                        TenantKey = requestInfo.FrontendRequest.Tenant ?? string.Empty,
                        AuthorizationContext = RelationalAuthorizationContext.Create(
                            requestInfo.ClientAuthorizations,
                            requestInfo.ApplicationContext?.CreatorOwnershipTokenId,
                            requestInfo.ApplicationContext?.OwnershipTokenIds
                        ),
                        AuthorizationStrategyEvaluators = requestInfo.AuthorizationStrategyEvaluators,
                    }
                ),
            requestInfo,
            // A delete is a write, so the resilience context must not be abandonable: a delete
            // abandoned mid-retry can leave the document in place while the client believes it is
            // gone. Passed explicitly rather than relying on the default, matching UpsertHandler and
            // UpdateByIdHandler, so all three write handlers keep the durability choice visible at
            // the call site and none of them changes behaviour if that default is ever flipped.
            CancellationToken.None
        );
        _logger.LogDebug(
            "Document store DeleteDocumentById returned {DeleteResult}- {TraceId}",
            deleteResult.GetType().FullName,
            requestInfo.FrontendRequest.TraceId.Value
        );

        requestInfo.FrontendResponse = deleteResult switch
        {
            DeleteSuccess => new FrontendResponse(StatusCode: 204, Body: null, Headers: []),
            DeleteFailureNotExists => new FrontendResponse(StatusCode: 404, Body: null, Headers: []),
            DeleteFailureNotAuthorized notAuthorized => new FrontendResponse(
                StatusCode: 403,
                Body: FailureResponse.ForForbidden(
                    traceId: requestInfo.FrontendRequest.TraceId,
                    errors: notAuthorized.ErrorMessages,
                    hints: notAuthorized.Hints
                ),
                Headers: []
            ),
            DeleteFailureRelationshipNotAuthorized notAuthorized => new FrontendResponse(
                StatusCode: 403,
                Body: FailureResponse.ForRelationshipAuthorization(
                    requestInfo.FrontendRequest.TraceId,
                    notAuthorized.RelationshipFailure
                ),
                Headers: [],
                ContentType: "application/problem+json"
            ),
            DeleteFailureNamespaceNotAuthorized notAuthorized => new FrontendResponse(
                StatusCode: 403,
                Body: NamespaceAuthorizationFailureResponse.ForFailure(
                    notAuthorized.NamespaceFailure,
                    requestInfo.FrontendRequest.TraceId
                ),
                Headers: [],
                ContentType: "application/problem+json"
            ),
            DeleteFailureCustomViewNotAuthorized notAuthorized => new FrontendResponse(
                StatusCode: 403,
                Body: CustomViewAuthorizationFailureResponse.ForFailure(
                    notAuthorized.CustomViewFailure,
                    requestInfo.FrontendRequest.TraceId
                ),
                Headers: [],
                ContentType: "application/problem+json"
            ),
            DeleteFailureOwnershipNotAuthorized notAuthorized => new FrontendResponse(
                StatusCode: 403,
                Body: OwnershipAuthorizationFailureResponse.ForFailure(
                    notAuthorized.OwnershipFailure,
                    requestInfo.FrontendRequest.TraceId
                ),
                Headers: [],
                ContentType: "application/problem+json"
            ),
            DeleteFailureNotImplemented failure => new FrontendResponse(
                StatusCode: 501,
                Body: ToJsonError(failure.FailureMessage, requestInfo.FrontendRequest.TraceId),
                Headers: []
            ),
            DeleteFailureSecurityConfiguration failure => CreateSecurityConfigurationFailureResponse(
                _logger,
                requestInfo,
                failure.Errors,
                failure.Diagnostics
            ),
            DeleteFailureReference failure => new FrontendResponse(
                StatusCode: 409,
                Body: FailureResponse.ForDataConflict(
                    failure.ReferencingDocumentResourceNames,
                    traceId: requestInfo.FrontendRequest.TraceId
                ),
                Headers: []
            ),
            // Returns 500 to match ODS/API behavior: after retries are exhausted for a deadlock,
            // the client receives a generic system error rather than a retryable status code.
            DeleteFailureWriteConflict => new FrontendResponse(
                StatusCode: 500,
                Body: FailureResponse.ForSystemError(requestInfo.FrontendRequest.TraceId),
                Headers: [],
                ContentType: "application/problem+json"
            ),
            DeleteFailureETagMisMatch mismatch => new FrontendResponse(
                StatusCode: 412,
                Body: FailureResponse.ForETagMisMatch(mismatch.Reason, requestInfo.FrontendRequest.TraceId),
                Headers: []
            ),
            UnknownFailure failure => CreateUnknownFailureResponse(
                _logger,
                requestInfo,
                failure.FailureMessage
            ),
            _ => new(
                StatusCode: 500,
                Body: ToJsonError("Unknown DeleteResult", requestInfo.FrontendRequest.TraceId),
                Headers: []
            ),
        };
    }
}
