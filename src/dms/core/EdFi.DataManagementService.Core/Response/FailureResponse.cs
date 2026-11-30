// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using static EdFi.DataManagementService.Core.UtilityService;

namespace EdFi.DataManagementService.Core.Response;

/// <summary>
/// Legacy JSON error-body factory used by handlers and other callers that supply
/// their own outer HTTP response metadata.
/// </summary>
public static class FailureResponse
{
    /// <summary>
    /// The <c>detail</c> that <see cref="Middleware.ValidateDocumentMiddleware" /> and
    /// <see cref="Middleware.CustomResourceValidationMiddleware" /> put on the <c>errors</c> arm of a
    /// write-path 400. Those two share it because custom validation is required to produce a body a
    /// client cannot tell apart from core schema validation's, and two separate copies of the string
    /// would let one of them change alone.
    /// This is deliberately not the codebase-wide source of truth for the literal: other production
    /// call sites across Core and Backend still spell both write-path 400 detail literals out inline,
    /// so changing this constant diverges these two from the rest rather than renaming the value
    /// everywhere.
    /// </summary>
    internal const string ErrorsArmDetail = "The request could not be processed. See 'errors' for details.";

    /// <summary>
    /// The <c>detail</c> a write-path 400 carries on the <c>validationErrors</c> arm. Shared for the
    /// same reason as <see cref="ErrorsArmDetail" />.
    /// </summary>
    internal const string ValidationErrorsArmDetail =
        "Data validation failed. See 'validationErrors' for details.";

    private static readonly string _typePrefix = "urn:ed-fi:api";
    private static readonly string _badRequestTypePrefix = $"{_typePrefix}:bad-request";
    private static readonly string _unauthorizedType = $"{_typePrefix}:unauthorized";
    private static readonly string _authenticationType = $"{_typePrefix}:security:authentication";
    private static readonly string _tooManyTokensType = $"{_authenticationType}:too-many-tokens";
    private static readonly string _gatewayType = $"{_typePrefix}:bad-gateway";
    private static readonly string _dataConflictTypePrefix = $"{_typePrefix}:data-conflict";
    private static readonly string _keyChangeNotSupported =
        $"{_badRequestTypePrefix}:data-validation-failed:key-change-not-supported";
    private static readonly string _methodNotAllowed = $"{_typePrefix}:method-not-allowed";
    private static readonly string _snapshotMethodNotAllowedType =
        $"{_typePrefix}:snapshots:method-not-allowed";
    private static readonly string _forbiddenType = $"{_typePrefix}:security:authorization";
    private static readonly string _authorizationDeniedType = $"{_typePrefix}:authorization-denied";
    private static readonly string _routeResolutionErrorType = $"{_typePrefix}:route-resolution-error";
    private static readonly string _serviceConfigurationErrorType =
        $"{_typePrefix}:service-configuration-error";
    private static readonly string _databaseNotProvisionedType = $"{_typePrefix}:database-not-provisioned";
    private static readonly string _databaseFingerprintValidationErrorType =
        $"{_typePrefix}:database-fingerprint-validation-error";
    private static readonly string _mappingSetUnavailableType = $"{_typePrefix}:mapping-set-unavailable";
    private static readonly string _resourceKeySeedValidationErrorType =
        $"{_typePrefix}:resource-key-seed-validation-error";
    private static readonly string _tagMismatchRequestTypePrefix = $"{_typePrefix}:optimistic-lock-failed";
    private static readonly string _dataPolicyEnforcedType = $"{_typePrefix}:data-policy-enforced";
    private static readonly string _parameterValidationFailedType =
        $"{_badRequestTypePrefix}:parameter-validation-failed";
    private static readonly string _unsupportedMediaTypeType = $"{_typePrefix}:unsupported-media-type";
    private static readonly string _tooManyRequestsType = $"{_typePrefix}:too-many-requests";
    private static readonly string _serviceUnavailableType = $"{_typePrefix}:service-unavailable";

    internal static JsonObject CreateBaseJsonObject(
        string detail,
        string type,
        string title,
        int status,
        string correlationId,
        Dictionary<string, string[]>? validationErrors = null,
        string[]? errors = null
    )
    {
        return new JsonObject
        {
            ["detail"] = detail,
            ["type"] = type,
            ["title"] = title,
            ["status"] = status,
            ["correlationId"] = correlationId,
            ["validationErrors"] =
                validationErrors != null
                    ? JsonSerializer.SerializeToNode(validationErrors, SerializerOptions)
                    : new JsonObject(),
            ["errors"] =
                errors != null ? JsonSerializer.SerializeToNode(errors, SerializerOptions) : new JsonArray(),
        };
    }

    public static JsonNode ForDataValidation(
        string detail,
        TraceId traceId,
        Dictionary<string, string[]> validationErrors,
        string[] errors
    ) =>
        CreateBaseJsonObject(
            detail,
            type: $"{_badRequestTypePrefix}:data-validation-failed",
            title: "Data Validation Failed",
            status: 400,
            correlationId: traceId.Value,
            validationErrors,
            errors
        );

    public static JsonNode ForBadRequest(
        string detail,
        TraceId traceId,
        Dictionary<string, string[]> validationErrors,
        string[] errors
    ) =>
        CreateBaseJsonObject(
            detail,
            type: _badRequestTypePrefix,
            title: "Bad Request",
            status: 400,
            correlationId: traceId.Value,
            validationErrors: validationErrors,
            errors: errors
        );

    public static JsonNode ForParameterValidation(string[] errors, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "Parameters supplied to the request were invalid.",
            type: _parameterValidationFailedType,
            title: "Parameter Validation Failed",
            status: 400,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    public static JsonNode ForETagMisMatch(string detail, TraceId traceId, string[] errors) =>
        CreateBaseJsonObject(
            detail,
            type: _tagMismatchRequestTypePrefix,
            title: "Optimistic Lock Failed",
            status: 412,
            correlationId: traceId.Value,
            errors: errors
        );

    public static JsonNode ForETagMisMatch(ETagPreconditionFailureReason reason, TraceId traceId) =>
        reason switch
        {
            ETagPreconditionFailureReason.TargetDoesNotExist => ForETagMisMatch(
                "The If-Match precondition failed because the resource does not exist.",
                traceId,
                new[]
                {
                    "The 'If-Match' request header requires a current representation of the resource, but none exists. Do not retry with If-Match; create the resource first, or omit If-Match.",
                }
            ),
            ETagPreconditionFailureReason.Concurrency => ForETagMisMatch(
                "The item has been modified by another user.",
                traceId,
                new[]
                {
                    "The resource item's etag value does not match what was specified in the 'If-Match' request header indicating that it has been modified by another client since it was last retrieved.",
                }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
        };

    public static JsonNode ForNotFound(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail,
            type: $"{_typePrefix}:not-found",
            title: "Not Found",
            status: 404,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    public static JsonNode ForIdentityConflict(string[]? errors, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "The identifying value(s) of the item are the same as another item that already exists.",
            type: $"{_dataConflictTypePrefix}:non-unique-identity",
            title: "Identifying Values Are Not Unique",
            status: 409,
            correlationId: traceId.Value,
            validationErrors: [],
            errors
        );

    /// <summary>
    /// The ODS-compatible response for a unique-constraint violation that the backend could not
    /// attribute to a more specific failure.
    /// </summary>
    public static JsonNode ForNonUniqueValues(TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "A value (or a specific set of values) in the item must be unique, but another item with these values already exists.",
            type: $"{_dataConflictTypePrefix}:non-unique-values",
            title: "Non-Unique Values",
            status: 409,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    public static JsonNode ForDataConflict(string[] dependentItemNames, TraceId traceId)
    {
        // The relational delete path can surface an FK violation without a resolvable
        // referencing resource name (constraint name missing from the driver, or not mapped to
        // the compiled model). In that case the backend passes an empty array and the response
        // layer emits a generic fallback — same type/title/status, just no "{names}" segment.
        var detail =
            dependentItemNames.Length == 0
                ? "The requested action cannot be performed because this item is referenced by existing item(s)."
                : $"The requested action cannot be performed because this item is referenced by existing {string.Join(", ", dependentItemNames)} item(s).";

        return CreateBaseJsonObject(
            detail: detail,
            type: $"{_dataConflictTypePrefix}:dependent-item-exists",
            title: "Dependent Item Exists",
            status: 409,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );
    }

    public static JsonNode ForInvalidReferences(
        Dictionary<string, string[]> validationErrors,
        TraceId traceId
    ) =>
        CreateBaseJsonObject(
            detail: "One or more references could not be resolved. See 'validationErrors' for details.",
            type: $"{_dataConflictTypePrefix}:unresolved-reference",
            title: "Unresolved Reference",
            status: 409,
            correlationId: traceId.Value,
            validationErrors: validationErrors,
            errors: []
        );

    public static JsonNode ForImmutableIdentity(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _keyChangeNotSupported,
            title: "Key Change Not Supported",
            status: 400,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    public static JsonNode ForMethodNotAllowed(string[] errors, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "The request construction was invalid.",
            type: _methodNotAllowed,
            title: "Method Not Allowed",
            status: 405,
            correlationId: traceId.Value,
            validationErrors: [],
            errors
        );

    /// <summary>
    /// Produces the 405 problem details for a mutation that asked for a snapshot. It is distinct from
    /// <see cref="ForMethodNotAllowed" /> in type, title, and detail because the rejection is about the
    /// selected target being read-only rather than about the route construction: the same route is
    /// perfectly valid against the primary. Both are 405, so a caller — and every test — must compare
    /// type, title, and detail rather than the status code to tell the two apart.
    /// The response header that accompanies this body is <c>Allow: GET</c>, stating what is permitted in
    /// snapshot context rather than what the route permits on the primary; the header itself is supplied
    /// by the caller that builds the response.
    /// </summary>
    public static JsonNode ForSnapshotMethodNotAllowed(TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "An attempt was made to modify data in a Snapshot, but this data is read-only.",
            type: _snapshotMethodNotAllowedType,
            title: "Method Not Allowed with Snapshots",
            status: 405,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    public static JsonNode ForUnsupportedMediaType(string detail, TraceId traceId, string[] errors) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _unsupportedMediaTypeType,
            title: "Unsupported Media Type",
            status: 415,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    /// <summary>
    /// Produces the 503 problem details served when the backend is shedding load, so a client reads
    /// the failure as retriable rather than as a rejected request. Retry timing is carried by the
    /// Retry-After response header when it is known, so the body stays constant either way, and the
    /// internal reason is logged rather than disclosed.
    /// </summary>
    public static JsonNode ForServiceUnavailable(TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "The service is temporarily unable to handle the request. Retry the request later.",
            type: _serviceUnavailableType,
            title: "Service Unavailable",
            status: 503,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    /// <summary>
    /// Produces the 429 rate-limit rejection problem details. Retry timing is carried by the
    /// Retry-After response header when the limiter supplies it, so the body stays constant
    /// whether or not that metadata is available.
    /// </summary>
    public static JsonNode ForTooManyRequests(TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "The number of allowed requests has been exceeded. Retry the request later.",
            type: _tooManyRequestsType,
            title: "Too Many Requests",
            status: 429,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    /// <summary>
    /// Produces the 429 problem details for an upstream token-limit rejection, which the identity
    /// provider answers when a client already holds its maximum number of active access tokens.
    /// Distinct from <see cref="ForTooManyRequests" />: that one is this service's own rate
    /// limiter, and the two carry different <c>type</c> URIs.
    /// </summary>
    /// <param name="errors">
    /// Built locally by the caller from a DMS-side format string and a parsed integer limit, never
    /// from upstream-authored text.
    /// </param>
    public static JsonNode ForTooManyTokens(TraceId traceId, string[] errors) =>
        CreateBaseJsonObject(
            detail: "The caller has authenticated too many times in too short of a time period.",
            type: _tooManyTokensType,
            title: "Too Many Tokens",
            status: 429,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    public static JsonNode ForUnauthorized(TraceId traceId, string error, string description) =>
        CreateBaseJsonObject(
            detail: description,
            type: _unauthorizedType,
            title: error,
            status: 401,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    /// <summary>
    /// Produces the 401 authentication-failure problem details defined by the design doc
    /// (urn:ed-fi:api:security:authentication), matching the ODS/API type, title, and detail.
    /// Scenario-specific messages are carried in the errors array, and correlationId is
    /// included per the DMS problem-details convention. Unlike <see cref="ForUnauthorized"/>,
    /// no validationErrors member is emitted.
    /// </summary>
    public static JsonNode ForAuthenticationFailure(TraceId traceId, string[] errors) =>
        new JsonObject
        {
            ["detail"] = "The caller could not be authenticated.",
            ["type"] = _authenticationType,
            ["title"] = "Authentication Failed",
            ["status"] = 401,
            ["correlationId"] = traceId.Value,
            ["errors"] = JsonSerializer.SerializeToNode(errors, SerializerOptions),
        };

    public static JsonNode ForForbidden(
        TraceId traceId,
        string[] errors,
        string typeExtension = "",
        string[]? hints = null
    )
    {
        var detail = "Access to the resource could not be authorized.";
        if (hints?.Length > 0)
        {
            detail += " " + string.Join(" ", hints);
        }

        return CreateBaseJsonObject(
            detail: detail,
            type: $"{_forbiddenType}:{typeExtension}",
            title: "Authorization Denied",
            status: 403,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );
    }

    public static JsonNode ForRelationshipAuthorization(
        TraceId traceId,
        RelationshipAuthorizationFailure relationshipFailure
    )
    {
        var problemDetails = RelationshipAuthorizationProblemDetails.Format(relationshipFailure);

        return CreateBaseJsonObject(
            detail: problemDetails.Detail,
            type: problemDetails.Type,
            title: "Authorization Denied",
            status: 403,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: problemDetails.Errors
        );
    }

    public static JsonNode ForAuthorizationDenied(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _authorizationDeniedType,
            title: "Authorization Denied",
            status: 403,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: [detail]
        );

    public static JsonNode ForRouteResolutionError(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _routeResolutionErrorType,
            title: "Route Resolution Error",
            status: 404,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: [detail]
        );

    public static JsonNode ForAmbiguousRouteResolution(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _routeResolutionErrorType,
            title: "Route Resolution Error",
            status: 400,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: [detail]
        );

    public static JsonNode ForServiceConfigurationError(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _serviceConfigurationErrorType,
            title: "Service Configuration Error",
            status: 503,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: [detail]
        );

    public static JsonNode ForDatabaseNotProvisioned(string detail, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _databaseNotProvisionedType,
            title: "Database Not Provisioned",
            status: 503,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: [detail]
        );

    public static JsonNode ForDatabaseFingerprintValidationError(
        string title,
        string detail,
        string[] errors,
        TraceId traceId
    ) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _databaseFingerprintValidationErrorType,
            title: title,
            status: 503,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    public static JsonNode ForMappingSetUnavailable(
        string title,
        string detail,
        string[] errors,
        TraceId traceId
    ) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _mappingSetUnavailableType,
            title: title,
            status: 503,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    public static JsonNode ForResourceKeySeedValidationError(
        string title,
        string detail,
        string[] errors,
        TraceId traceId
    ) =>
        CreateBaseJsonObject(
            detail: detail,
            type: _resourceKeySeedValidationErrorType,
            title: title,
            status: 503,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    public static JsonNode ForGatewayError(TraceId traceId, string detail = "") =>
        CreateBaseJsonObject(
            detail,
            type: _gatewayType,
            title: "Upstream service unavailable",
            status: (int)HttpStatusCode.BadGateway,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    public static JsonNode ForServerErrorMessageBody(string message, TraceId traceId) =>
        new JsonObject { ["message"] = message, ["traceId"] = traceId.Value };

    public static JsonNode ForSystemError(TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "An unexpected problem has occurred.",
            type: $"{_typePrefix}:system",
            title: "System Error",
            status: 500,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    public static JsonNode ForSecurityConfiguration(TraceId traceId, string[] errors) =>
        CreateBaseJsonObject(
            detail: SecurityConfigurationProblemDetails.Detail,
            type: SecurityConfigurationProblemDetails.Type,
            title: SecurityConfigurationProblemDetails.Title,
            status: SecurityConfigurationProblemDetails.Status,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: errors
        );

    /// <summary>
    /// A problem document owned by the education-organization projection endpoint: its fixed
    /// status, type, title and detail, and an empty <c>errors</c> array.
    /// </summary>
    internal static JsonNode ForEducationOrganizationProjection(
        EducationOrganizationProjectionProblem problem,
        TraceId traceId
    ) =>
        CreateBaseJsonObject(
            detail: problem.Detail,
            type: problem.Type,
            title: problem.Title,
            status: problem.Status,
            correlationId: traceId.Value,
            validationErrors: [],
            errors: []
        );

    /// <summary>
    /// A data-policy-enforced response for a writable profile that hides key members of a
    /// collection's items, so a write cannot match request items to stored ones.
    /// </summary>
    /// <param name="profileName">The profile name.</param>
    /// <param name="traceId">The request trace identifier.</param>
    /// <param name="hiddenKeys">Each collection scope, such as <c>$.requiredAssessments[*]</c>,
    /// with the item key members the profile hides, relative to the item.</param>
    public static JsonNode ForDataPolicyEnforcedHiddenCollectionItemKeys(
        string profileName,
        TraceId traceId,
        IEnumerable<(string CollectionScope, IReadOnlyList<string> HiddenKeyMemberPaths)> hiddenKeys
    ) =>
        CreateBaseJsonObject(
            detail: "The data cannot be saved because a data policy has been applied to the request that prevents it.",
            type: _dataPolicyEnforcedType,
            title: "Data Policy Enforced",
            status: 400,
            correlationId: traceId.Value,
            validationErrors: [],
            errors:
            [
                .. hiddenKeys.Select(hidden =>
                    $"The Profile definition for '{profileName}' excludes (or does not include) the key "
                    + $"member(s) '{string.Join("', '", hidden.HiddenKeyMemberPaths)}' of the "
                    + $"'{hidden.CollectionScope}' collection items, which are needed to match request "
                    + "items to stored items."
                ),
            ]
        );

    public static JsonNode ForDataPolicyEnforced(string profileName, TraceId traceId) =>
        CreateBaseJsonObject(
            detail: "The data cannot be saved because a data policy has been applied to the request that prevents it.",
            type: _dataPolicyEnforcedType,
            title: "Data Policy Enforced",
            status: 400,
            correlationId: traceId.Value,
            validationErrors: [],
            errors:
            [
                $"The Profile definition for '{profileName}' excludes (or does not include) one or more required data elements needed to create the resource.",
            ]
        );
}
