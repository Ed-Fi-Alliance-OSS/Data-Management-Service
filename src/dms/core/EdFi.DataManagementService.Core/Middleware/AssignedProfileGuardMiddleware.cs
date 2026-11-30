// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.Middleware;

/// <summary>
/// Refuses a resource request from a client that has a profile assigned which failed to load,
/// for the resource requests that do not resolve a profile: DELETE and Change Queries. It applies
/// no other profile behavior, so a client with only valid profiles is served as before.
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
        ProfileResolutionResult result = await profileService.CheckAssignedProfilesAsync(
            appContext.ApplicationId,
            requestInfo.FrontendRequest.Tenant
        );

        if (!result.IsSuccess)
        {
            logger.LogDebug(
                "Request refused for a rejected assigned profile - {TraceId}",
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
