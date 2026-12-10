// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Response;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace EdFi.DataManagementService.Core.Handler;

public static class Utility
{
    /// <summary>
    /// ResilienceContext property key for TraceId, used to correlate per-retry log lines.
    /// </summary>
    internal static readonly ResiliencePropertyKey<string> TraceIdKey = new("TraceId");

    /// <summary>
    /// ResilienceContext property key for the operation name (e.g. "upsert", "delete").
    /// </summary>
    internal static readonly ResiliencePropertyKey<string> OperationNameKey = new("OperationName");

    /// <summary>
    /// Returns true if the given result represents a retryable transient failure
    /// (deadlock or serialization conflict). This is the single source of truth
    /// for the retry predicate used by the resilience pipeline and handler logging.
    /// </summary>
    internal static bool IsRetryableResult(object result) =>
        result
            is DeleteResult.DeleteFailureWriteConflict
                or GetResult.GetFailureRetryable
                or PartitionResult.PartitionFailureRetryable
                or QueryResult.QueryFailureRetryable
                or UpdateResult.UpdateFailureWriteConflict
                or UpsertResult.UpsertFailureWriteConflict;

    /// <summary>
    /// Returns the bounded database failure class behind a retryable write conflict, or
    /// <see cref="WriteConflictCause.Unspecified" /> when the result carries none. Diagnostic only.
    /// </summary>
    internal static WriteConflictCause GetWriteConflictCause(object? result) =>
        result switch
        {
            DeleteResult.DeleteFailureWriteConflict conflict => conflict.Cause,
            UpdateResult.UpdateFailureWriteConflict conflict => conflict.Cause,
            UpsertResult.UpsertFailureWriteConflict conflict => conflict.Cause,
            _ => WriteConflictCause.Unspecified,
        };

    /// <summary>
    /// Returns true if the given result represents an unknown backend or system failure. This is the
    /// single source of truth for the circuit-breaker predicate used by the resilience pipeline.
    /// </summary>
    /// <remarks>
    /// Extracted alongside <see cref="IsRetryableResult" /> so the two predicates guarding the same
    /// pipeline are declared the same way and are equally testable. Held here rather than inline at the
    /// composition site because an operation that adds a result type has to extend both, and a
    /// classification that only exists inside a pipeline builder cannot be asserted without building
    /// the pipeline.
    /// </remarks>
    internal static bool IsUnknownFailureResult(object result) =>
        result
            is DeleteResult.UnknownFailure
                or GetResult.UnknownFailure
                or PartitionResult.UnknownPartitionFailure
                or QueryResult.UnknownFailure
                or UpdateResult.UnknownFailure
                or UpsertResult.UnknownFailure;

    /// <summary>
    /// Creates the OnRetry callback used by the deadlock retry policy.
    /// Extracted so the production pipeline and tests share the same implementation.
    /// </summary>
    internal static Func<OnRetryArguments<object>, ValueTask> CreateOnRetryHandler(
        ILogger retryLogger,
        int maxRetryAttempts
    )
    {
        return args =>
        {
            args.Context.Properties.TryGetValue(TraceIdKey, out var traceId);
            args.Context.Properties.TryGetValue(OperationNameKey, out var operationName);

            retryLogger.LogWarning(
                "Deadlock retry attempt {DeadlockRetryAttempt}/{DeadlockRetryMaxAttempts} "
                    + "after {DelayMs}ms. OperationType: {OperationType}, "
                    + "ConflictCause: {ConflictCause}, OperationName: {OperationName} - {TraceId}",
                args.AttemptNumber,
                maxRetryAttempts,
                args.RetryDelay.TotalMilliseconds,
                args.Outcome.Result?.GetType().Name,
                GetWriteConflictCause(args.Outcome.Result),
                operationName ?? "unknown",
                traceId ?? "unknown"
            );

            return ValueTask.CompletedTask;
        };
    }

    /// <summary>
    /// Formats an error result from the given error information and traceId.
    /// This returns only a JSON body rather than a complete middleware
    /// <see cref="FrontendResponse" />.
    /// </summary>
    public static JsonNode? ToJsonError(string errorInfo, TraceId traceId)
    {
        return new JsonObject { ["error"] = errorInfo, ["correlationId"] = traceId.Value };
    }

    /// <summary>
    /// Shapes the response for a backend failure the backend itself could not classify. The failure
    /// message is written for diagnosis and names internal components, so it is logged rather than
    /// served; several producers build it from a caught exception and log nothing else, which makes
    /// this the only record of what went wrong. Being exception-derived is also why it is sanitized
    /// like the request path beside it, at the cost of the punctuation the whitelist drops. The
    /// client receives the standard problem-details envelope in its place. Note that a failure
    /// escaping as an exception instead of a result is answered by
    /// <c>CoreExceptionLoggingMiddleware</c>, whose generic 500 deliberately carries a different,
    /// non-problem-details body, so the two shapes both exist for server-side failures.
    /// </summary>
    internal static FrontendResponse CreateUnknownFailureResponse(
        ILogger logger,
        RequestInfo requestInfo,
        string failureMessage
    )
    {
        logger.LogError(
            "Backend reported an unknown failure for {Method} {Path}: {FailureMessage} - {TraceId}",
            requestInfo.Method,
            LoggingSanitizer.SanitizeInternalValueForLogging(requestInfo.FrontendRequest.Path),
            LoggingSanitizer.SanitizeInternalValueForLogging(failureMessage),
            requestInfo.FrontendRequest.TraceId.Value
        );

        return new FrontendResponse(
            StatusCode: 500,
            Body: FailureResponse.ForSystemError(requestInfo.FrontendRequest.TraceId),
            Headers: [],
            ContentType: "application/problem+json"
        );
    }

    internal static FrontendResponse CreateSecurityConfigurationFailureResponse(
        ILogger logger,
        RequestInfo requestInfo,
        string[] errors,
        SecurityConfigurationFailureDiagnostic[]? diagnostics = null,
        string? cmsAction = null,
        IReadOnlyList<string>? configuredStrategyNames = null
    )
    {
        SecurityConfigurationFailureLogger.Log(
            logger,
            requestInfo,
            errors,
            cmsAction: cmsAction,
            configuredStrategyNames: configuredStrategyNames,
            diagnostics: diagnostics
        );

        return new FrontendResponse(
            StatusCode: 500,
            Body: FailureResponse.ForSecurityConfiguration(requestInfo.FrontendRequest.TraceId, errors),
            Headers: [],
            ContentType: "application/problem+json"
        );
    }

    /// <summary>
    /// Logs at Debug when a write request (POST, PUT, DELETE) carries an If-None-Match header, since
    /// <see cref="Backend.WritePreconditionFactory.Create" /> ignores it (DMS-1576: If-None-Match is a
    /// conditional-read validator only; ODS/API parity). Shared by UpsertHandler, UpdateByIdHandler, and
    /// DeleteByIdHandler so the check and message stay identical across all three. Logs the method and
    /// TraceId only -- never the header's value.
    /// </summary>
    internal static void LogIfNoneMatchIgnoredOnWrite(ILogger logger, RequestInfo requestInfo)
    {
        if (
            logger.IsEnabled(LogLevel.Debug)
            && Backend.WritePreconditionFactory.IsIfNoneMatchIgnored(requestInfo.FrontendRequest.Headers)
        )
        {
            logger.LogDebug(
                "{Method} ignored the If-None-Match header (DMS honors it only on GET) and is processing the request as if it were absent - {TraceId}",
                requestInfo.MethodName,
                requestInfo.FrontendRequest.TraceId.Value
            );
        }
    }

    internal static MappingSet RequireMappingSet(RequestInfo requestInfo, string operationName)
    {
        ArgumentNullException.ThrowIfNull(requestInfo);

        if (requestInfo.MappingSet is null)
        {
            throw new InvalidOperationException(
                "A resolved relational mapping set is required before executing "
                    + $"{operationName} requests. Ensure ResolveMappingSetMiddleware runs before the "
                    + $"{operationName} handler."
            );
        }

        return requestInfo.MappingSet;
    }

    internal static ReadableProfileProjectionContext? CreateReadableProfileProjectionContext(
        RequestInfo requestInfo
    )
    {
        ArgumentNullException.ThrowIfNull(requestInfo);

        var profileContext = requestInfo.ProfileContext;
        if (profileContext is null)
        {
            return null;
        }

        var readContentType = profileContext.ResourceProfile.ReadContentType;
        if (readContentType is null)
        {
            return null;
        }

        var identityPropertyNames = new HashSet<string>(
            IReadableProfileProjector.ExtractIdentityPropertyNames(
                requestInfo.ResourceSchema.IdentityJsonPaths
            ),
            StringComparer.Ordinal
        );

        if (requestInfo.ResourceInfo.IsDescriptor)
        {
            identityPropertyNames.Add("namespace");
            identityPropertyNames.Add("codeValue");
        }

        return new ReadableProfileProjectionContext(readContentType, identityPropertyNames)
        {
            ProfileName = profileContext.ProfileName,
        };
    }

    /// <summary>
    /// Returns the content coding that participates in the served etag. The ASP.NET compression
    /// allowlist contains <c>application/json</c>, while readable-profile media types use a custom
    /// <c>application/vnd...+json</c> type and are therefore served with identity coding.
    /// </summary>
    internal static ResponseContentCoding GetServedEtagContentCoding(RequestInfo requestInfo)
    {
        ArgumentNullException.ThrowIfNull(requestInfo);

        return requestInfo.ProfileContext?.ResourceProfile.ReadContentType is null
            ? requestInfo.FrontendRequest.ResponseContentCoding
            : ResponseContentCoding.Identity;
    }

    /// <summary>
    /// Executes an operation within a resilience pipeline, handling retry logging.
    /// </summary>
    /// <param name="resilienceCancellationToken">
    /// The token the resilience context - and therefore the operation itself - is seeded with.
    /// Defaults to <see cref="CancellationToken.None" />, so the retry loop is not abandonable
    /// unless a caller opts in.
    /// The default is deliberately the conservative direction rather than the convenient one: a
    /// write handler that forgets to opt out would silently drop a non-idempotent write that would
    /// otherwise have been retried and applied, while a read handler that forgets to opt in only
    /// keeps retrying work nobody is waiting for. The failure modes are not symmetric, so the
    /// default protects the one that loses data.
    /// Read handlers therefore pass <see cref="RequestInfo.RequestCancellationToken" /> explicitly.
    /// All three write handlers pass <see cref="CancellationToken.None" /> explicitly rather than
    /// relying on the default, so the durability choice stays visible at the call site and none of
    /// them changes behaviour if this default is ever flipped. No call site relies on the default.
    /// </param>
    internal static async Task<TResult> ExecuteWithRetryLogging<TResult>(
        ResiliencePipeline resiliencePipeline,
        ILogger logger,
        string operationName,
        TraceId traceId,
        Func<TResult, bool> isRetryExhausted,
        Func<TResult, bool> isSuccess,
        Func<CancellationToken, ValueTask<TResult>> operation,
        RequestInfo requestInfo,
        CancellationToken resilienceCancellationToken = default
    )
        where TResult : class
    {
        int attemptCount = 0;
        var context = ResilienceContextPool.Shared.Get(resilienceCancellationToken);
        context.Properties.Set(TraceIdKey, traceId.Value);
        context.Properties.Set(OperationNameKey, operationName);

        try
        {
            var result = await resiliencePipeline.ExecuteAsync(
                async ctx =>
                {
                    attemptCount++;
                    return await operation(ctx.CancellationToken);
                },
                context
            );

            if (isRetryExhausted(result))
            {
                var resourceName = requestInfo.ResourceInfo.ResourceName.Value;
                var documentUuid = requestInfo.PathComponents.DocumentUuid.Value;

                if (attemptCount > 1)
                {
                    logger.LogError(
                        "All deadlock retry attempts exhausted for {OperationName} on resource {ResourceName} "
                            + "(DocumentUuid: {DocumentUuid}) after {AttemptCount} attempts. "
                            + "ConflictCause: {ConflictCause} - {TraceId}",
                        operationName,
                        resourceName,
                        documentUuid,
                        attemptCount,
                        GetWriteConflictCause(result),
                        traceId.Value
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Operation {OperationName} on resource {ResourceName} (DocumentUuid: {DocumentUuid}) "
                            + "returned retryable result but retries are disabled. "
                            + "ConflictCause: {ConflictCause} - {TraceId}",
                        operationName,
                        resourceName,
                        documentUuid,
                        GetWriteConflictCause(result),
                        traceId.Value
                    );
                }
            }
            else if (attemptCount > 1)
            {
                if (isSuccess(result))
                {
                    logger.LogWarning(
                        "Deadlock resolved after {RetryCount} retries for {OperationName} - {TraceId}",
                        attemptCount - 1,
                        operationName,
                        traceId.Value
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Operation {OperationName} ended with non-retryable result {ResultType} after {RetryCount} retries - {TraceId}",
                        operationName,
                        result.GetType().Name,
                        attemptCount - 1,
                        traceId.Value
                    );
                }
            }

            return result;
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }
}
