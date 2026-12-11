// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.Middleware;

/// <summary>
/// Middleware that resolves and validates API profile headers, populating ProfileContext in RequestInfo
/// </summary>
internal class ProfileResolutionMiddleware(
    IProfileService profileService,
    ILogger<ProfileResolutionMiddleware> logger
) : IPipelineStep
{
    public async Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        logger.LogDebug(
            "Entering ProfileResolutionMiddleware - {TraceId}",
            requestInfo.FrontendRequest.TraceId.Value
        );

        ProfileHeaderParseResult? parseResult = ParseProfileHeader(requestInfo, logger);
        if (parseResult is null)
        {
            return;
        }

        // Fail closed: profile resolution requires application context, whether the client named a
        // profile explicitly or has profiles assigned for implicit selection.
        ApplicationContext? appContext = await ResolveApplicationContextAsync(requestInfo, logger);
        if (appContext is null)
        {
            return;
        }

        // Get tenant ID if multi-tenancy is enabled
        string? tenantId = requestInfo.FrontendRequest.Tenant;

        // Resolve the profile. A ProfileDataUnavailableException is deliberately not caught here: it
        // must reach CoreExceptionLoggingMiddleware's 503 arm and never become "no profile applies".
        // The endpoint's project selects among a profile's rules for same-named resources of
        // different projects, as the write plan does.
        ProfileResolutionResult resolutionResult = await profileService.ResolveProfileAsync(
            parseResult.ParsedHeader,
            requestInfo.Method,
            requestInfo.ProjectSchema.ProjectName.Value,
            requestInfo.ResourceSchema.ResourceName.Value,
            appContext.ApplicationId,
            tenantId
        );

        if (!resolutionResult.IsSuccess)
        {
            logger.LogDebug(
                "Profile resolution failed: {Error} - {TraceId}",
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    resolutionResult.Error?.Title ?? "Unknown error"
                ),
                requestInfo.FrontendRequest.TraceId.Value
            );

            requestInfo.FrontendResponse = CreateProfileError(
                resolutionResult.Error!,
                requestInfo.FrontendRequest.TraceId
            );
            return;
        }

        // Set profile context if a profile applies
        if (resolutionResult.ProfileContext is not null)
        {
            requestInfo.ProfileContext = resolutionResult.ProfileContext;
            logger.LogDebug(
                "Profile resolved successfully. Profile: {ProfileName}, Explicit: {WasExplicit} - {TraceId}",
                LoggingSanitizer.SanitizeInternalValueForLogging(resolutionResult.ProfileContext.ProfileName),
                resolutionResult.ProfileContext.WasExplicitlySpecified,
                requestInfo.FrontendRequest.TraceId.Value
            );
        }
        else
        {
            logger.LogDebug(
                "No profile applies to this request - {TraceId}",
                requestInfo.FrontendRequest.TraceId.Value
            );
        }

        await next();
    }

    /// <summary>
    /// Parses the profile header of the request: Accept for GET, Content-Type for POST and PUT, and
    /// none for other methods. When the header is malformed, sets the 400 response and returns
    /// null, so the caller stops.
    /// </summary>
    internal static ProfileHeaderParseResult? ParseProfileHeader(RequestInfo requestInfo, ILogger logger)
    {
        ProfileHeaderParseResult parseResult = ProfileHeaderParser.Parse(GetProfileHeader(requestInfo));
        if (parseResult.IsSuccess)
        {
            return parseResult;
        }

        logger.LogDebug(
            "Profile header parse failed: {Error} - {TraceId}",
            LoggingSanitizer.SanitizeInternalValueForLogging(parseResult.ErrorMessage ?? "Unknown error"),
            requestInfo.FrontendRequest.TraceId.Value
        );

        requestInfo.FrontendResponse = CreateProfileError(
            new ProfileResolutionError(
                StatusCode: 400,
                ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                Title: "Invalid Profile Usage",
                Detail: "The request construction was invalid with respect to usage of a data policy.",
                Errors: [parseResult.ErrorMessage ?? "Invalid profile header format."]
            ),
            requestInfo.FrontendRequest.TraceId
        );
        return null;
    }

    private static string? GetProfileHeader(RequestInfo requestInfo)
    {
        // GET uses Accept header, POST/PUT use Content-Type header
        string? headerName = requestInfo.Method switch
        {
            RequestMethod.GET => "Accept",
            RequestMethod.POST => "Content-Type",
            RequestMethod.PUT => "Content-Type",
            _ => null,
        };

        if (headerName is null)
        {
            return null;
        }

        return requestInfo.FrontendRequest.Headers.TryGetValue(headerName, out var value) ? value : null;
    }

    /// <summary>
    /// Resolves the client's application context and stores it on the request. When it cannot be
    /// resolved, sets the failure response and returns null, so the caller fails closed.
    /// </summary>
    internal static async Task<ApplicationContext?> ResolveApplicationContextAsync(
        RequestInfo requestInfo,
        ILogger logger
    )
    {
        var applicationContextProvider =
            requestInfo.ScopedServiceProvider.GetRequiredService<IApplicationContextProvider>();
        ApplicationContextResult applicationContextResult =
            await applicationContextProvider.GetApplicationByClientIdAsync(
                requestInfo.ClientAuthorizations.ClientId,
                requestInfo.FrontendRequest.Tenant,
                requestInfo.RequestCancellationToken
            );

        if (applicationContextResult is not ApplicationContextResult.Success success)
        {
            logger.LogWarning(
                "Application context could not be resolved for the client, so its profiles could not be checked - {TraceId}",
                requestInfo.FrontendRequest.TraceId.Value
            );

            requestInfo.FrontendResponse = ApplicationContextFailureResponseFactory.Create(
                applicationContextResult,
                requestInfo.FrontendRequest.TraceId
            );
            return null;
        }

        requestInfo.ApplicationContext = success.ApplicationContext;
        return success.ApplicationContext;
    }

    /// <summary>
    /// Builds the problem-details response for a profile resolution failure.
    /// </summary>
    internal static FrontendResponse CreateProfileError(ProfileResolutionError error, TraceId traceId)
    {
        JsonObject responseBody = new()
        {
            ["detail"] = error.Detail,
            ["type"] = error.ErrorType,
            ["title"] = error.Title,
            ["status"] = error.StatusCode,
            ["correlationId"] = traceId.Value,
            ["errors"] = JsonSerializer.SerializeToNode(error.Errors, UtilityService.SerializerOptions),
        };

        return new FrontendResponse(
            StatusCode: error.StatusCode,
            Body: responseBody,
            Headers: [],
            ContentType: "application/problem+json"
        );
    }
}
