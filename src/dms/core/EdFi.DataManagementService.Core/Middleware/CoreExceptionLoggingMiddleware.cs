// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Net;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Response;
using EdFi.DataManagementService.Core.Security;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;

namespace EdFi.DataManagementService.Core.Middleware;

/// <summary>
/// Converts exceptions escaping the core pipeline into error responses: 403 for
/// authorization failures, 503 when the backend circuit is open or profile data is unavailable from
/// the Configuration Service, Snapshot Not Found when a read could
/// not acquire a connection to a selected snapshot, 500 otherwise. The 500-path
/// exception is captured on the request so the outer request logging middleware attaches it to the
/// structured request-failure event; this middleware does not log it. The snapshot path is the
/// exception: it logs, and deliberately captures nothing, because the exception it catches carries a
/// connection string in its inner message.
/// </summary>
/// <param name="_circuitBreakDuration">
/// Break duration quoted as <c>Retry-After</c> on a circuit-open 503. Required rather than
/// defaulted: a construction site that forgot it would silently serve the 503 with no retry hint,
/// which is the difference between telling a client when to come back and telling it nothing. Pass
/// null only where the circuit-open path is genuinely out of scope for the caller.
/// </param>
internal class CoreExceptionLoggingMiddleware(ILogger _logger, TimeSpan? _circuitBreakDuration)
    : IPipelineStep
{
    public async Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        try
        {
            _logger.LogDebug(
                "Entering CoreExceptionLoggingMiddleware - {TraceId}",
                requestInfo.FrontendRequest.TraceId.Value
            );
            await next();
        }
        catch (AuthorizationException ex)
        {
            requestInfo.FrontendResponse = new FrontendResponse(
                StatusCode: (int)HttpStatusCode.Forbidden,
                Body: FailureResponse.ForForbidden(
                    traceId: requestInfo.FrontendRequest.TraceId,
                    errors: [ex.Message]
                ),
                Headers: [],
                ContentType: "application/problem+json"
            );
        }
        catch (CustomViewAuthorizationValidationException ex)
        {
            requestInfo.CaughtException = ex;
            requestInfo.FrontendResponse = CreateSystemErrorResponse(requestInfo.FrontendRequest.TraceId);
        }
        catch (BrokenCircuitException)
        {
            // The circuit is open because the backend is shedding load, so the request never reached
            // the database and is safe to replay. Serving it as a retriable 503 with the break
            // duration as Retry-After is what keeps a client from treating a transient outage as a
            // permanent rejection and dropping the document.
            //
            // Deliberately not recorded as a caught exception. This is the designed outcome of a
            // mechanism that already announced itself: the breaker logs the transition once when it
            // opens, and each refusal is visible as a 503 in the request log. Attaching the
            // exception would instead emit one error-level entry carrying a full stack trace for
            // every request refused during the break - under bulk load, thousands of copies of a
            // fact already reported.
            requestInfo.FrontendResponse = new FrontendResponse(
                StatusCode: 503,
                Body: FailureResponse.ForServiceUnavailable(requestInfo.FrontendRequest.TraceId),
                Headers: RetryAfterHeaderFor(_circuitBreakDuration),
                ContentType: "application/problem+json"
            );
        }
        catch (ProfileDataUnavailableException)
        {
            // The Configuration Service could not supply the profile catalog or the application's
            // profile assignments. Answering anything but a retriable 503 would either skip profile
            // enforcement or report an existing profile as unsupported, so this fails closed. No
            // Retry-After: nothing tells us when the Configuration Service will recover.
            //
            // Deliberately not recorded as a caught exception, for the same reason as the circuit-open
            // arm above: the profile provider already logged the cause once per failed fetch, and one
            // failed fetch can serve many joined requests, each visible as a 503 in the request log.
            requestInfo.FrontendResponse = new FrontendResponse(
                StatusCode: 503,
                Body: FailureResponse.ForServiceUnavailable(requestInfo.FrontendRequest.TraceId),
                Headers: [],
                ContentType: "application/problem+json"
            );
        }
        catch (OperationCanceledException) when (requestInfo.RequestCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DatabaseConnectionUnavailableException ex)
        {
            // The one translation point for every read-path connection seam below the two validation
            // middlewares - the repository query, descriptor reads, document hydration - and so for
            // GET-by-id, GET-many, descriptors, /partitions, /deletes, /keyChanges, and
            // /availableChangeVersions alike. Nothing in the backend intercepts this type, which is
            // why one arm here covers all of them instead of an edit at every call site.
            //
            // Caught for every target kind rather than filtered to Snapshot, and the kind is branched
            // on below instead. Only a snapshot's *response* depends on the failure being a connection
            // failure, but no kind's wrapper may reach the generic arm: that arm assigns
            // requestInfo.CaughtException, which RequestResponseLoggingMiddleware passes to LogError
            // with its full message chain, and the provider exception carried as InnerException quotes
            // the offending connection string in its message. Today the guard constructs this wrapper
            // only for a snapshot, so the other branch is unreachable - catching it here is what keeps
            // it unreachable-and-harmless rather than unreachable-until-someone-widens-the-guard.
            //
            // Nothing is recorded as a caught exception on either branch, for the same reason as the
            // circuit-open arm above and the one just given. The engine's log-safe description - the
            // provider's type and its own error code - and the target kind are logged instead.
#pragma warning disable S6667
            _logger.LogWarning(
                "Database connection unavailable ({Failure}) for {TargetKind} target. "
                    + "Answering {Outcome}. TraceId: {TraceId}",
                ex.FailureDescription,
                ex.TargetKind,
                ex.TargetKind == EffectiveTargetKind.Snapshot ? "Snapshot Not Found" : "a server error",
                requestInfo.FrontendRequest.TraceId.Value
            );
#pragma warning restore S6667

            requestInfo.FrontendResponse =
                ex.TargetKind == EffectiveTargetKind.Snapshot
                    ? SnapshotFailureResponse.NotFound(requestInfo.FrontendRequest.TraceId)
                    // The generic 500, not CreateSystemErrorResponse: the two carry different bodies
                    // and content types on purpose, and a Primary or ReadReplica acquisition failure
                    // has always been answered by the unhandled path's.
                    : CreateUnexpectedConditionResponse(requestInfo.FrontendRequest.TraceId);
        }
        catch (Exception ex) when (!ReferenceEquals(ex, requestInfo.BodyReadException))
        {
            requestInfo.CaughtException = ex;
            // Replace the frontend response (if any) with a 500 error
            requestInfo.FrontendResponse = CreateUnexpectedConditionResponse(
                requestInfo.FrontendRequest.TraceId
            );
        }
    }

    /// <summary>
    /// The 500 for an exception the pipeline did not expect. Distinct from
    /// <see cref="CreateSystemErrorResponse" /> in body and content type, which is deliberate and is
    /// why the two are separate rather than one shared helper.
    /// </summary>
    private static FrontendResponse CreateUnexpectedConditionResponse(TraceId traceId) =>
        new(
            StatusCode: 500,
            Body: FailureResponse.ForServerErrorMessageBody(
                "The server encountered an unexpected condition that prevented it from fulfilling the request.",
                traceId
            ),
            Headers: []
        );

    /// <summary>
    /// Formats the configured break duration as whole seconds per RFC 9110 delta-seconds, rounding
    /// up so the hint never expires before the circuit does. It is the full break rather than the
    /// remaining break, which errs late by design: a client that waits too long merely retries
    /// later, while one that returns early adds load to a backend that is still shedding it.
    /// Omitted when no duration is configured, since a header is better absent than guessed.
    /// </summary>
    private static Dictionary<string, string> RetryAfterHeaderFor(TimeSpan? retryAfter) =>
        retryAfter is { } delay && delay > TimeSpan.Zero
            ? new Dictionary<string, string>
            {
                ["Retry-After"] = ((int)Math.Ceiling(delay.TotalSeconds)).ToString(
                    CultureInfo.InvariantCulture
                ),
            }
            : [];

    // ForSystemError emits a ProblemDetails body, so it must be served as problem+json rather than
    // inheriting FrontendResponse's application/json default. The generic 500 above is deliberately
    // left alone: its body is not ProblemDetails.
    private static FrontendResponse CreateSystemErrorResponse(TraceId traceId) =>
        new(
            StatusCode: 500,
            Body: FailureResponse.ForSystemError(traceId),
            Headers: [],
            ContentType: "application/problem+json"
        );
}
