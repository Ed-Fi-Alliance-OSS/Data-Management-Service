// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.Middleware;

/// <summary>
/// Checks the profiles of the resource requests that do not resolve a profile: DELETE and Change
/// Queries. It refuses a client that has a profile assigned which failed to load and, on a Change
/// Query GET, an Accept header that is malformed, names a profile the catalog rejected or does not
/// list, or names a loaded profile as writable, as the ODS/API does. It applies no other profile
/// behavior, so a client with only valid profiles, or a readable header that names a loaded
/// profile, is served as before.
/// </summary>
internal class AssignedProfileGuardMiddleware(
    IProfileService profileService,
    ILogger<AssignedProfileGuardMiddleware> logger
) : IPipelineStep
{
    public async Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        logger.LogDebug(
            "Entering AssignedProfileGuardMiddleware - {TraceId}",
            requestInfo.FrontendRequest.TraceId.Value
        );

        // DELETE has no profile header; a Change Query GET reads Accept.
        ProfileHeaderParseResult? parseResult = ProfileResolutionMiddleware.ParseProfileHeader(
            requestInfo,
            logger
        );
        if (parseResult is null)
        {
            return;
        }

        ApplicationContext? appContext = await ProfileResolutionMiddleware.ResolveApplicationContextAsync(
            requestInfo,
            logger
        );
        if (appContext is null)
        {
            return;
        }

        // A ProfileDataUnavailableException is deliberately not caught here: it must reach
        // CoreExceptionLoggingMiddleware's 503 arm, as it does from profile resolution.
        ProfileResolutionResult result = await profileService.CheckProfileUsageAsync(
            parseResult.ParsedHeader,
            requestInfo.Method,
            appContext.ApplicationId,
            requestInfo.FrontendRequest.Tenant
        );

        if (!result.IsSuccess)
        {
            logger.LogDebug(
                "Request refused by the profile checks: {Title} - {TraceId}",
                LoggingSanitizer.SanitizeInternalValueForLogging(result.Error?.Title ?? "Unknown error"),
                requestInfo.FrontendRequest.TraceId.Value
            );
            requestInfo.FrontendResponse = ProfileResolutionMiddleware.CreateProfileError(
                result.Error!,
                requestInfo.FrontendRequest.TraceId
            );
            return;
        }

        await next();
    }
}
