// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Model;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Result of profile resolution
/// </summary>
/// <remarks>
/// This remains the current middleware-facing bridge surface for profile usage
/// checks until C5 adopts category-2 <see cref="ProfileFailure" /> emission.
/// Any future adaptation from typed failures should stay inside the profile
/// service boundary; DMS-1104 owns public mapping beyond this envelope.
/// </remarks>
public record ProfileResolutionResult(
    bool IsSuccess,
    ProfileContext? ProfileContext,
    ProfileResolutionError? Error
)
{
    public static ProfileResolutionResult Success(ProfileContext context) => new(true, context, null);

    public static ProfileResolutionResult NoProfileApplies() => new(true, null, null);

    public static ProfileResolutionResult Failure(ProfileResolutionError error) => new(false, null, error);
}

/// <summary>
/// Error information for profile resolution failures
/// </summary>
/// <param name="StatusCode">HTTP status code to return</param>
/// <param name="ErrorType">Error type URN (e.g., "urn:ed-fi:api:profile:invalid-profile-usage")</param>
/// <param name="Title">Short error title</param>
/// <param name="Detail">Detailed error description</param>
/// <param name="Errors">Specific error messages</param>
/// <remarks>
/// This is the existing profile-resolution error envelope used by current
/// middleware. Do not expand it into a general typed-failure mapper; when C5
/// adopts category-2 <see cref="ProfileFailureCategory.InvalidProfileUsage" />
/// failures, keep translation to this envelope in a narrow internal bridge
/// until DMS-1104 centralizes client-visible mapping.
/// </remarks>
public record ProfileResolutionError(
    int StatusCode,
    string ErrorType,
    string Title,
    string Detail,
    string[] Errors
);

/// <summary>
/// Service for resolving and validating API profiles for requests.
/// Also provides cached access to profile catalog and profile-filtered OpenAPI specifications.
/// </summary>
internal interface IProfileService
{
    /// <summary>
    /// Resolves the profile for a request based on headers and client authorization
    /// </summary>
    /// <param name="parsedHeader">The parsed profile header, or null if no profile header was provided</param>
    /// <param name="method">The HTTP request method</param>
    /// <param name="projectName">The name of the project of the resource being requested, such as
    /// "Ed-Fi", from the endpoint. A profile's rules for a resource of the same name in another
    /// project do not apply.</param>
    /// <param name="resourceName">The resource name being requested (singular form from path)</param>
    /// <param name="applicationId">The application ID from client authorization</param>
    /// <param name="tenantId">Optional tenant ID for multi-tenant deployments</param>
    /// <returns>Profile resolution result containing context or error information</returns>
    Task<ProfileResolutionResult> ResolveProfileAsync(
        ParsedProfileHeader? parsedHeader,
        RequestMethod method,
        string projectName,
        string resourceName,
        long applicationId,
        string? tenantId
    );

    /// <summary>
    /// Checks a resource request that does not resolve a profile, such as DELETE and Change
    /// Queries, without otherwise applying a profile. Refuses a client that has a profile assigned
    /// which failed to load, a profile header that names a profile the catalog rejected (whatever
    /// the case of a loaded profile's name) or does not list, and a header whose usage does not
    /// suit the method, with the same answers as <see cref="ResolveProfileAsync"/>. All checks use
    /// one catalog snapshot.
    /// </summary>
    /// <param name="parsedHeader">The parsed profile header, or null if the request has none</param>
    /// <param name="method">The HTTP request method</param>
    /// <param name="applicationId">The application ID from client authorization</param>
    /// <param name="tenantId">Optional tenant ID for multi-tenant deployments</param>
    /// <returns>
    /// A failure when an assigned profile was rejected, or the header names no loaded profile or
    /// the wrong usage; otherwise a result with no profile.
    /// </returns>
    Task<ProfileResolutionResult> CheckProfileUsageAsync(
        ParsedProfileHeader? parsedHeader,
        RequestMethod method,
        long applicationId,
        string? tenantId
    );

    /// <summary>
    /// Gets an application's profile assignments, correlated with the current profile catalog. The
    /// assigned ids and the catalog are cached independently and fetched from the CMS when absent.
    /// </summary>
    /// <param name="applicationId">The unique identifier of the application.</param>
    /// <param name="tenantId">The tenant identifier, or <c>null</c> for single-tenant scenarios.</param>
    /// <returns>
    /// A <see cref="CachedApplicationProfiles"/> with the names of the assigned profiles that loaded,
    /// and of those the catalog rejected as invalid.
    /// </returns>
    Task<CachedApplicationProfiles> GetOrFetchApplicationProfilesAsync(long applicationId, string? tenantId);

    /// Gets all available profile names for a tenant (cached).
    /// </summary>
    /// <param name="tenantId">Optional tenant identifier for multi-tenant scenarios.</param>
    /// <returns>List of profile names in original case.</returns>
    Task<IReadOnlyList<string>> GetProfileNamesAsync(string? tenantId);

    /// <summary>
    /// Gets a profile definition by name (cached, case-insensitive).
    /// </summary>
    /// <param name="profileName">The profile name to look up.</param>
    /// <param name="tenantId">Optional tenant identifier for multi-tenant scenarios.</param>
    /// <returns>The profile definition, or null if not found.</returns>
    Task<ProfileDefinition?> GetProfileDefinitionAsync(string profileName, string? tenantId);

    /// <summary>
    /// Gets the OpenAPI specification for a specific profile (cached).
    /// The spec is filtered based on profile rules and cached with composite key
    /// including tenant and API schema version.
    /// </summary>
    /// <param name="profileName">The name of the profile</param>
    /// <param name="tenantId">Optional tenant identifier for multi-tenant deployments</param>
    /// <param name="baseSpecificationProvider">A function that returns the base OpenAPI specification before request-specific endpoint metadata is applied</param>
    /// <param name="resourceIdentityMembers">The top-level identity members of each resource, keyed by lowercase project endpoint name and lowercase resource name, from the same API schema as the base specification</param>
    /// <param name="apiSchemaLoadId">The API schema version/load ID for cache invalidation</param>
    /// <returns>The filtered OpenAPI specification, or null if profile not found</returns>
    Task<JsonNode?> GetProfileOpenApiSpecAsync(
        string profileName,
        string? tenantId,
        Func<JsonNode> baseSpecificationProvider,
        IReadOnlyDictionary<
            (string ProjectEndpointName, string ResourceName),
            IReadOnlySet<string>
        > resourceIdentityMembers,
        Guid apiSchemaLoadId
    );
}
