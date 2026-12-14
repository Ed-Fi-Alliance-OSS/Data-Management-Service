// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.OpenApi;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// An application's profile assignments, correlated with the current profile catalog.
/// <see cref="ProfilesById"/> holds the assigned profiles that loaded, and
/// <see cref="RejectedProfileNames"/> the assigned profiles the catalog rejected as invalid.
/// An assigned id the catalog does not list is in neither.
/// </summary>
internal sealed record CachedApplicationProfiles(
    IReadOnlyDictionary<long, string> ProfilesById,
    IReadOnlyList<string>? RejectedProfileNames = null
)
{
    /// <summary>
    /// Represents an application with no profiles assigned.
    /// </summary>
    public static CachedApplicationProfiles Empty { get; } = new(new Dictionary<long, string>());

    /// <summary>
    /// Returns true if no usable profiles are assigned to this application.
    /// </summary>
    public bool IsEmpty => ProfilesById.Count == 0;

    /// <summary>
    /// Returns true if a profile assigned to this application failed to load.
    /// </summary>
    public bool HasRejectedProfiles => RejectedProfileNames is { Count: > 0 };

    public bool Contains(long profileId) => ProfilesById.ContainsKey(profileId);

    public IEnumerable<long> AssignedProfileIds => ProfilesById.Keys;

    public IEnumerable<string> AssignedProfileNames => ProfilesById.Values;
}

/// <summary>
/// The raw profile ids CMS assigns to an application, cached apart from the catalog. They are
/// correlated with the catalog on each use, because the two entries expire independently.
/// </summary>
internal sealed record CachedApplicationProfileIds(IReadOnlyList<long> ProfileIds);

/// <summary>
/// Cached profile store containing all profiles for a tenant.
/// Provides O(1) lookup by profile name and by id-to-name mapping.
/// </summary>
/// <param name="DefinitionsByName">The profiles that loaded, by name.</param>
/// <param name="NameById">The names of the profiles that loaded, by CMS id.</param>
/// <param name="RejectedNameById">
/// The CMS names of the profiles that failed parsing or schema validation, by CMS id. They are
/// kept out of <paramref name="DefinitionsByName"/>, so discovery, OpenAPI and profile selection
/// never see them; they are kept here so a request that names or is assigned one is refused as
/// invalid rather than treated as unknown.
/// </param>
internal sealed record CachedProfileStore(
    IReadOnlyDictionary<string, ProfileDefinition> DefinitionsByName,
    IReadOnlyDictionary<long, string> NameById,
    IReadOnlyDictionary<long, string>? RejectedNameById = null
)
{
    public IEnumerable<string> ProfileNames => DefinitionsByName.Keys;

    /// <summary>
    /// Whether a profile with this name (case-insensitive) is in the catalog but failed to load.
    /// The comparison is explicit because a dictionary's comparer does not survive the cache.
    /// </summary>
    public bool IsRejected(string name) =>
        RejectedNameById is not null
        && RejectedNameById.Values.Any(rejectedName =>
            rejectedName.Equals(name, StringComparison.OrdinalIgnoreCase)
        );

    public bool TryGetByName(string name, out ProfileDefinition? definition)
    {
        if (DefinitionsByName.TryGetValue(name, out definition))
        {
            return true;
        }

        ProfileDefinition? matchedDefinition = DefinitionsByName
            .Where(entry => entry.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .FirstOrDefault();

        if (matchedDefinition is not null)
        {
            definition = matchedDefinition;
            return true;
        }

        definition = null;
        return false;
    }

    public bool TryGetById(long id, out ProfileDefinition? definition)
    {
        if (NameById.TryGetValue(id, out string? name))
        {
            return DefinitionsByName.TryGetValue(name, out definition);
        }

        definition = null;
        return false;
    }
}

/// <summary>
/// Profile service with caching and stampede protection.
/// Provides profile resolution for requests, catalog-level access to profiles,
/// and cached profile-filtered OpenAPI specifications.
/// </summary>
/// <remarks>
/// Failures are never cached. A <see cref="ProfileDataUnavailableException" /> from the provider
/// escapes the HybridCache factory, so nothing is stored, every caller joined to that fetch
/// receives the exception, and the next request fetches again. There is no staleness policy: an
/// expired catalog is gone, never served stale, so a failed refresh fails closed (503) rather than
/// falling back to an older catalog or to unprofiled access.
/// </remarks>
internal class CachedProfileService(
    IProfileCmsProvider profileCmsProvider,
    IProfileDataValidator profileDataValidator,
    IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
    IProfileCollectionItemKeyProvider collectionItemKeyProvider,
    HybridCache hybridCache,
    CacheSettings cacheSettings,
    ILogger<CachedProfileService> logger
) : IProfileService
{
    private const string ApplicationProfilesCacheKeyPrefix = "ApplicationProfileIds";
    private const string ProfileCatalogCacheKeyPrefix = "ProfileCatalog";
    private const string ProfileOpenApiCacheKeyPrefix = "ProfileOpenApi";

    /// <summary>
    /// The most profile-definition fetches one catalog build keeps in flight against CMS.
    /// </summary>
    internal const int MaxConcurrentProfileFetches = 8;

    // The loop cancels this token when a fetch fails and it stops admitting new work.
    // Already-started CMS calls still run to completion.
    internal Action<CancellationToken>? ProfileFetchStarted { get; init; }

    private readonly ProfileOpenApiSpecificationFilter profileFilter = new(logger);

    private static string GetApplicationCacheKey(string? tenantId, long applicationId)
    {
        return string.IsNullOrEmpty(tenantId)
            ? $"{ApplicationProfilesCacheKeyPrefix}:{applicationId}"
            : $"{ApplicationProfilesCacheKeyPrefix}:{tenantId}:{applicationId}";
    }

    internal static string GetCatalogCacheKey(string? tenantId) =>
        string.IsNullOrEmpty(tenantId)
            ? ProfileCatalogCacheKeyPrefix
            : $"{ProfileCatalogCacheKeyPrefix}:{tenantId}";

    private static string GetOpenApiCacheKey(string? tenantId, string profileName, Guid apiSchemaLoadId)
    {
        string normalizedProfileName = profileName.ToLowerInvariant();
        return string.IsNullOrEmpty(tenantId)
            ? $"{ProfileOpenApiCacheKeyPrefix}:{normalizedProfileName}:{apiSchemaLoadId}"
            : $"{ProfileOpenApiCacheKeyPrefix}:{tenantId}:{normalizedProfileName}:{apiSchemaLoadId}";
    }

    /// <inheritdoc />
    public async Task<ProfileResolutionResult> ResolveProfileAsync(
        ParsedProfileHeader? parsedHeader,
        RequestMethod method,
        string projectName,
        string resourceName,
        long applicationId,
        string? tenantId
    )
    {
        CachedApplicationProfileIds assignedIds = await GetOrFetchApplicationProfileIdsAsync(
            applicationId,
            tenantId
        );

        // No profiles assigned and no header - no profile applies, and the catalog is not needed.
        if (assignedIds.ProfileIds.Count == 0 && parsedHeader is null)
        {
            return ProfileResolutionResult.NoProfileApplies();
        }

        // One catalog snapshot serves the whole resolution: correlating the assignments with one
        // snapshot and selecting against another could find a profile usable in the first and
        // absent from the second, and serve the request without it.
        CachedProfileStore profileStore = await GetOrFetchProfileStoreAsync(tenantId);
        CachedApplicationProfiles cachedProfiles = CorrelateAssignments(
            assignedIds,
            profileStore,
            applicationId
        );

        // A rejected assigned profile refuses every request from the client, whatever the
        // resource, method or profile header, as the ODS/API does.
        if (cachedProfiles.HasRejectedProfiles)
        {
            return CreateAssignedProfileInvalidError();
        }

        // If no usable profiles are assigned to the application
        if (cachedProfiles.IsEmpty)
        {
            // No profiles assigned - if header was provided, validate the profile exists
            if (parsedHeader is not null)
            {
                // An app without profile assignments can still use a valid explicit profile.
                // Passing null skips assignment enforcement while preserving normal profile
                // validation for existence, resource matching, and method/content-type rules.
                return ValidateExplicitProfile(
                    parsedHeader,
                    method,
                    projectName,
                    resourceName,
                    cachedProfiles: null,
                    profileStore
                );
            }

            // No usable profiles assigned and no header - no profile applies
            return ProfileResolutionResult.NoProfileApplies();
        }

        // Profiles are assigned to this application
        if (parsedHeader is not null)
        {
            // Explicit profile header provided - validate and resolve
            return ValidateExplicitProfile(
                parsedHeader,
                method,
                projectName,
                resourceName,
                cachedProfiles,
                profileStore
            );
        }

        // No header provided - check for implicit profile selection
        return HandleImplicitProfileSelection(
            method,
            projectName,
            resourceName,
            cachedProfiles,
            profileStore
        );
    }

    /// <inheritdoc />
    public async Task<ProfileResolutionResult> CheckProfileUsageAsync(
        ParsedProfileHeader? parsedHeader,
        RequestMethod method,
        long applicationId,
        string? tenantId
    )
    {
        CachedApplicationProfileIds assignedIds = await GetOrFetchApplicationProfileIdsAsync(
            applicationId,
            tenantId
        );

        // No profiles assigned and no header - nothing to check, and the catalog is not needed.
        if (assignedIds.ProfileIds.Count == 0 && parsedHeader is null)
        {
            return ProfileResolutionResult.NoProfileApplies();
        }

        // One catalog snapshot serves both checks, as in ResolveProfileAsync.
        CachedProfileStore profileStore = await GetOrFetchProfileStoreAsync(tenantId);
        if (CorrelateAssignments(assignedIds, profileStore, applicationId).HasRejectedProfiles)
        {
            return CreateAssignedProfileInvalidError();
        }

        if (parsedHeader is null)
        {
            return ProfileResolutionResult.NoProfileApplies();
        }

        if (
            !TryFindNamedProfile(
                parsedHeader.ProfileName,
                method,
                profileStore,
                out _,
                out ProfileResolutionResult? namedFailure
            )
        )
        {
            return namedFailure;
        }

        // A loaded profile is not applied, but its usage must still suit the method, as on
        // ordinary requests.
        return ValidateUsageType(parsedHeader.UsageType, method)
            ?? ProfileResolutionResult.NoProfileApplies();
    }

    /// <inheritdoc />
    public async Task<CachedApplicationProfiles> GetOrFetchApplicationProfilesAsync(
        long applicationId,
        string? tenantId
    )
    {
        CachedApplicationProfileIds assignedIds = await GetOrFetchApplicationProfileIdsAsync(
            applicationId,
            tenantId
        );

        if (assignedIds.ProfileIds.Count == 0)
        {
            return CachedApplicationProfiles.Empty;
        }

        return CorrelateAssignments(assignedIds, await GetOrFetchProfileStoreAsync(tenantId), applicationId);
    }

    /// <summary>
    /// Correlates an application's raw assigned ids with one catalog snapshot. The assignments and
    /// the catalog have independent lifetimes, so this runs on every use rather than at cache fill:
    /// names resolved against an older catalog could miss a profile since rejected or loaded.
    /// </summary>
    private CachedApplicationProfiles CorrelateAssignments(
        CachedApplicationProfileIds assignedIds,
        CachedProfileStore profileStore,
        long applicationId
    )
    {
        if (assignedIds.ProfileIds.Count == 0)
        {
            return CachedApplicationProfiles.Empty;
        }

        var profilesById = new Dictionary<long, string>();
        var rejectedProfileNames = new List<string>();
        foreach (long profileId in assignedIds.ProfileIds)
        {
            if (profileStore.NameById.TryGetValue(profileId, out string? profileName))
            {
                profilesById[profileId] = profileName;
            }
            else if (profileStore.RejectedNameById?.TryGetValue(profileId, out string? rejectedName) == true)
            {
                rejectedProfileNames.Add(rejectedName);
            }
            else
            {
                // An assigned id missing from the catalog CMS returned is dropped. That is not proof
                // the profile was deleted or is invalid: a catalog older or newer than the
                // assignments gives the same result. Debug, because this runs on every request and
                // the state is usually transient.
                logger.LogDebug(
                    "Profile ID {ProfileId} is missing from the profile catalog the Configuration Service returned, for application {ApplicationId}",
                    profileId,
                    applicationId
                );
            }
        }

        return new CachedApplicationProfiles(profilesById, rejectedProfileNames);
    }

    /// <summary>
    /// Gets the raw profile ids assigned to an application, using the cache.
    /// </summary>
    private async Task<CachedApplicationProfileIds> GetOrFetchApplicationProfileIdsAsync(
        long applicationId,
        string? tenantId
    )
    {
        string cacheKey = GetApplicationCacheKey(tenantId, applicationId);

        return await hybridCache.GetOrCreateAsync(
            cacheKey,
            async cancel =>
            {
                logger.LogDebug(
                    "Cache miss for application profiles, fetching from the Configuration Service. ApplicationId: {ApplicationId}",
                    applicationId
                );

                // A failed fetch throws ProfileDataUnavailableException out of this factory, so it
                // is never cached, and a CMS 404 for the application is such a failure. Only a
                // completed fetch reaches the code below.
                ApplicationProfileInfo? appInfo = await profileCmsProvider.GetApplicationProfileInfoAsync(
                    applicationId,
                    tenantId
                );

                IReadOnlyList<long> profileIds = appInfo?.ProfileIds ?? [];

                logger.LogDebug(
                    "Cached {Count} profile assignments for application. ApplicationId: {ApplicationId}",
                    profileIds.Count,
                    applicationId
                );

                return new CachedApplicationProfileIds([.. profileIds]);
            },
            new HybridCacheEntryOptions
            {
                Expiration = TimeSpan.FromSeconds(cacheSettings.ProfileCacheExpirationSeconds),
                LocalCacheExpiration = TimeSpan.FromSeconds(cacheSettings.ProfileCacheExpirationSeconds),
            }
        ) ?? new CachedApplicationProfileIds([]);
    }

    private static ProfileResolutionResult ValidateExplicitProfile(
        ParsedProfileHeader parsedHeader,
        RequestMethod method,
        string projectName,
        string resourceName,
        CachedApplicationProfiles? cachedProfiles,
        CachedProfileStore profileStore
    )
    {
        IReadOnlyList<string> availableProfiles = cachedProfiles is not null
            ? GetAvailableProfileContentTypes(cachedProfiles, profileStore, projectName, resourceName, method)
            : [];
        // Assignment enforcement applies only when at least one assigned profile covers the
        // requested resource and verb. If none apply, the profiles design treats the request
        // as standard behavior rather than blocking an otherwise valid explicit profile.
        bool enforceAssignment = cachedProfiles is not null && availableProfiles.Count > 0;

        if (
            !TryFindNamedProfile(
                parsedHeader.ProfileName,
                method,
                profileStore,
                out ProfileDefinition? profileDefinition,
                out ProfileResolutionResult? namedFailure
            )
        )
        {
            return namedFailure;
        }

        if (
            enforceAssignment
            && !cachedProfiles!.AssignedProfileNames.Contains(
                parsedHeader.ProfileName,
                StringComparer.OrdinalIgnoreCase
            )
        )
        {
            return CreateIncorrectUsageFailure(availableProfiles);
        }

        // Validate resource name in header matches the requested resource
        if (!resourceName.Equals(parsedHeader.ResourceName, StringComparison.OrdinalIgnoreCase))
        {
            return ProfileResolutionResult.Failure(
                new ProfileResolutionError(
                    StatusCode: 400,
                    ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                    Title: "Invalid Profile Usage",
                    Detail: "The request construction was invalid with respect to usage of a data policy.",
                    Errors:
                    [
                        $"The resource specified by the profile-based content type ('{parsedHeader.ResourceName}') does not match the requested resource ('{resourceName}').",
                    ]
                )
            );
        }

        // Validate usage type matches HTTP method
        ProfileResolutionResult? usageValidation = ValidateUsageType(parsedHeader.UsageType, method);
        if (usageValidation is not null)
        {
            return usageValidation;
        }

        // Find the resource profile for the requested resource
        ResourceProfile? resourceProfile = profileDefinition.Resources.FirstOrDefault(r =>
            r.AppliesTo(projectName, resourceName)
        );

        if (resourceProfile is null)
        {
            if (enforceAssignment)
            {
                return CreateIncorrectUsageFailure(availableProfiles);
            }

            return ProfileResolutionResult.Failure(
                new ProfileResolutionError(
                    StatusCode: 400,
                    ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                    Title: "Invalid Profile Usage",
                    Detail: "The request construction was invalid with respect to usage of a data policy. The resource is not contained by the profile used by (or applied to) the request.",
                    Errors:
                    [
                        $"Resource '{resourceName}' is not accessible through the '{parsedHeader.ProfileName}' profile specified by the content type.",
                    ]
                )
            );
        }

        // Validate the resource has the appropriate content type for the operation
        ProfileResolutionResult? contentTypeValidation = ValidateResourceContentType(
            resourceProfile,
            method,
            parsedHeader.ProfileName
        );
        if (contentTypeValidation is not null)
        {
            return contentTypeValidation;
        }

        ProfileContentType contentType =
            method == RequestMethod.GET ? ProfileContentType.Read : ProfileContentType.Write;

        return ProfileResolutionResult.Success(
            new ProfileContext(
                ProfileName: profileDefinition.ProfileName,
                ContentType: contentType,
                ResourceProfile: resourceProfile,
                WasExplicitlySpecified: true
            )
        );
    }

    private static ProfileResolutionResult HandleImplicitProfileSelection(
        RequestMethod method,
        string projectName,
        string resourceName,
        CachedApplicationProfiles cachedProfiles,
        CachedProfileStore profileStore
    )
    {
        IReadOnlyList<string> availableProfiles = GetAvailableProfileContentTypes(
            cachedProfiles,
            profileStore,
            projectName,
            resourceName,
            method
        );
        bool isReadOperation = method == RequestMethod.GET;
        List<(ProfileDefinition Definition, ResourceProfile ResourceProfile)> applicableProfiles =
            cachedProfiles
                .AssignedProfileNames.Select(profileName =>
                    profileStore.TryGetByName(profileName, out ProfileDefinition? definition)
                        ? definition
                        : null
                )
                .Where(definition => definition is not null)
                .Select(definition => new
                {
                    Definition = definition!,
                    ResourceProfile = definition!.Resources.FirstOrDefault(r =>
                        r.AppliesTo(projectName, resourceName)
                    ),
                })
                .Where(x => x.ResourceProfile is not null)
                .Where(x =>
                    isReadOperation
                        ? x.ResourceProfile!.ReadContentType is not null
                        : x.ResourceProfile!.WriteContentType is not null
                )
                .Select(x => (x.Definition, x.ResourceProfile!))
                .ToList();

        if (availableProfiles.Count == 0)
        {
            // No profiles cover this resource - no profile applies
            return ProfileResolutionResult.NoProfileApplies();
        }

        if (availableProfiles.Count == 1)
        {
            // Aligns with the profiles design in reference/design/profiles-DMS-877:
            // if exactly one assigned profile applies to the requested resource and verb,
            // the service implicitly selects it even when other assigned profiles exist.
            (ProfileDefinition profileDefinition, ResourceProfile resourceProfile) = applicableProfiles[0];

            ProfileResolutionResult? contentTypeValidation = ValidateResourceContentType(
                resourceProfile,
                method,
                profileDefinition.ProfileName
            );

            if (contentTypeValidation is not null)
            {
                return contentTypeValidation;
            }

            ProfileContentType contentType =
                method == RequestMethod.GET ? ProfileContentType.Read : ProfileContentType.Write;

            return ProfileResolutionResult.Success(
                new ProfileContext(
                    ProfileName: profileDefinition.ProfileName,
                    ContentType: contentType,
                    ResourceProfile: resourceProfile,
                    WasExplicitlySpecified: false
                )
            );
        }

        // More than one profile covers this resource - client must specify which one
        return CreateIncorrectUsageFailure(availableProfiles);
    }

    /// <summary>
    /// Determines the appropriate ProfileUsageType based on the HTTP method.
    /// GET requests use Readable, all other methods use Writable.
    /// </summary>
    private static ProfileUsageType GetUsageTypeForMethod(RequestMethod method) =>
        method == RequestMethod.GET ? ProfileUsageType.Readable : ProfileUsageType.Writable;

    private static IReadOnlyList<string> GetAvailableProfileContentTypes(
        CachedApplicationProfiles cachedProfiles,
        CachedProfileStore profileStore,
        string projectName,
        string resourceName,
        RequestMethod method
    )
    {
        ProfileUsageType usageType = GetUsageTypeForMethod(method);
        bool isReadOperation = method == RequestMethod.GET;

        return cachedProfiles
            .AssignedProfileNames.Select(profileName =>
                profileStore.TryGetByName(profileName, out ProfileDefinition? definition) ? definition : null
            )
            .Where(definition => definition is not null)
            .Select(definition => new
            {
                definition!.ProfileName,
                ResourceProfile = definition.Resources.FirstOrDefault(r =>
                    r.AppliesTo(projectName, resourceName)
                ),
            })
            .Where(x => x.ResourceProfile is not null)
            .Where(x =>
                isReadOperation
                    ? x.ResourceProfile!.ReadContentType is not null
                    : x.ResourceProfile!.WriteContentType is not null
            )
            .Select(x =>
                $"'{ProfileHeaderParser.BuildProfileContentType(resourceName.ToLowerInvariant(), x.ProfileName, usageType)}'"
            )
            .ToList();
    }

    private static ProfileResolutionResult CreateIncorrectUsageFailure(
        IReadOnlyList<string> availableProfiles
    )
    {
        // Legacy C5 bridge point: direct ProfileResolutionError construction
        // remains here until category-2 typed failures are introduced. Keep any
        // future ProfileFailure -> ProfileResolutionError adaptation local to
        // these helpers; DMS-1104 owns broader client-visible mapping.
        string errorMessage =
            availableProfiles.Count > 0
                ? $"Based on profile assignments, one of the following profile-specific content types is required when requesting this resource: {string.Join(", ", availableProfiles)}"
                : "None of the profiles assigned to the caller provide a profile-specific content type for this resource and method.";

        return ProfileResolutionResult.Failure(
            new ProfileResolutionError(
                StatusCode: 403,
                ErrorType: "urn:ed-fi:api:security:data-policy:incorrect-usage",
                Title: "Data Policy Failure Due to Incorrect Usage",
                Detail: "A data policy failure was encountered. The request was not constructed correctly for the data policy that has been applied to this data for the caller.",
                Errors: [errorMessage]
            )
        );
    }

    private static ProfileResolutionResult? ValidateUsageType(
        ProfileUsageType usageType,
        RequestMethod method
    )
    {
        bool isReadOperation = method == RequestMethod.GET;

        if (usageType == ProfileUsageType.Writable && isReadOperation)
        {
            return ProfileResolutionResult.Failure(
                new ProfileResolutionError(
                    StatusCode: 400,
                    ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                    Title: "Invalid Profile Usage",
                    Detail: "The request construction was invalid with respect to usage of a data policy.",
                    Errors:
                    [
                        "A profile-based content type that is writable cannot be used with GET requests.",
                    ]
                )
            );
        }

        if (usageType == ProfileUsageType.Readable && !isReadOperation)
        {
            string methodName = method.ToString().ToUpperInvariant();
            return ProfileResolutionResult.Failure(
                new ProfileResolutionError(
                    StatusCode: 400,
                    ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                    Title: "Invalid Profile Usage",
                    Detail: "The request construction was invalid with respect to usage of a data policy.",
                    Errors:
                    [
                        $"A profile-based content type that is readable cannot be used with {methodName} requests.",
                    ]
                )
            );
        }

        return null;
    }

    private static ProfileResolutionResult? ValidateResourceContentType(
        ResourceProfile resourceProfile,
        RequestMethod method,
        string profileName
    )
    {
        bool isReadOperation = method == RequestMethod.GET;

        if (isReadOperation && resourceProfile.ReadContentType == null)
        {
            return ProfileResolutionResult.Failure(
                new ProfileResolutionError(
                    StatusCode: 405,
                    ErrorType: "urn:ed-fi:api:profile:method-usage",
                    Title: "Method Not Allowed with Profile",
                    Detail: "The request construction was invalid with respect to usage of a data policy. An attempt was made to access a resource that is not readable using the profile.",
                    Errors:
                    [
                        $"Resource class '{resourceProfile.ResourceName}' is not readable using API profile '{profileName}'.",
                    ]
                )
            );
        }

        if (!isReadOperation && resourceProfile.WriteContentType == null)
        {
            return ProfileResolutionResult.Failure(
                new ProfileResolutionError(
                    StatusCode: 405,
                    ErrorType: "urn:ed-fi:api:profile:method-usage",
                    Title: "Method Not Allowed with Profile",
                    Detail: "The request construction was invalid with respect to usage of a data policy. An attempt was made to access a resource that is not writable using the profile.",
                    Errors:
                    [
                        $"Resource class '{resourceProfile.ResourceName}' is not writable using API profile '{profileName}'.",
                    ]
                )
            );
        }

        return null;
    }

    /// <summary>
    /// Finds the loaded profile a header names, case-insensitively. A name the catalog rejected is
    /// answered as configured but invalid even when a loaded profile has the same name in another
    /// case, because the ODS/API checks rejected names first; a name the catalog does not list is
    /// not supported by this host.
    /// </summary>
    private static bool TryFindNamedProfile(
        string profileName,
        RequestMethod method,
        CachedProfileStore profileStore,
        [NotNullWhen(true)] out ProfileDefinition? definition,
        [NotNullWhen(false)] out ProfileResolutionResult? failure
    )
    {
        if (profileStore.IsRejected(profileName))
        {
            definition = null;
            failure = CreateProfileInvalidError(method);
            return false;
        }

        if (!profileStore.TryGetByName(profileName, out definition) || definition is null)
        {
            failure = CreateProfileNotFoundError(profileName, method);
            return false;
        }

        failure = null;
        return true;
    }

    private static ProfileResolutionResult CreateProfileNotFoundError(
        string profileName,
        RequestMethod method
    )
    {
        bool isReadOperation = method == RequestMethod.GET;
        int statusCode = isReadOperation ? 406 : 415;
        string headerType = isReadOperation ? "Accept" : "Content-Type";

        return ProfileResolutionResult.Failure(
            new ProfileResolutionError(
                StatusCode: statusCode,
                ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                Title: "Invalid Profile Usage",
                Detail: "The request construction was invalid with respect to usage of a data policy.",
                Errors:
                [
                    $"The profile '{profileName}' specified by the content type in the '{headerType}' header is not supported by this host.",
                ]
            )
        );
    }

    /// <summary>
    /// The answer to a profile header that names a profile the catalog rejected as invalid:
    /// 406 for every method, as the ODS/API answers.
    /// </summary>
    private static ProfileResolutionResult CreateProfileInvalidError(RequestMethod method)
    {
        string headerType = method == RequestMethod.GET ? "Accept" : "Content-Type";

        return ProfileResolutionResult.Failure(
            new ProfileResolutionError(
                StatusCode: 406,
                ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                Title: "Invalid Profile Usage",
                Detail: "The request construction was invalid with respect to usage of a data policy.",
                Errors:
                [
                    $"The profile specified by the content type in the '{headerType}' header is configured but invalid.",
                ]
            )
        );
    }

    /// <summary>
    /// The answer to every resource request from a client that has a rejected profile assigned.
    /// The ODS/API also refuses these requests, but through an unhandled exception.
    /// </summary>
    private static ProfileResolutionResult CreateAssignedProfileInvalidError() =>
        ProfileResolutionResult.Failure(
            new ProfileResolutionError(
                StatusCode: 406,
                ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
                Title: "Invalid Profile Usage",
                Detail: "The request construction was invalid with respect to usage of a data policy.",
                Errors: ["A profile assigned to the API client is configured but invalid."]
            )
        );

    #region Catalog Access Methods

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetProfileNamesAsync(string? tenantId)
    {
        CachedProfileStore profileStore = await GetOrFetchProfileStoreAsync(tenantId);
        return profileStore.ProfileNames.ToList();
    }

    /// <inheritdoc />
    public async Task<ProfileDefinition?> GetProfileDefinitionAsync(string profileName, string? tenantId)
    {
        CachedProfileStore profileStore = await GetOrFetchProfileStoreAsync(tenantId);
        return profileStore.TryGetByName(profileName, out ProfileDefinition? definition) ? definition : null;
    }

    /// <summary>
    /// Gets the full profile store for a tenant, using cache with stampede protection.
    /// </summary>
    private async Task<CachedProfileStore> GetOrFetchProfileStoreAsync(string? tenantId)
    {
        string cacheKey = GetCatalogCacheKey(tenantId);

        // HybridCache.GetOrCreateAsync provides stampede protection:
        // Only one concurrent caller executes the factory; others wait for the result
        return await hybridCache.GetOrCreateAsync(
            cacheKey,
            async cancel =>
            {
                logger.LogDebug(
                    "Cache miss for profile catalog, fetching from the Configuration Service for tenant: {Tenant}",
                    LoggingSanitizer.SanitizeInternalValueForLogging(tenantId)
                );

                IReadOnlyList<CmsProfileResponse> profiles = await profileCmsProvider.GetProfilesAsync(
                    tenantId
                );

                if (profiles.Count == 0)
                {
                    logger.LogDebug(
                        "No profiles found for tenant: {Tenant}",
                        LoggingSanitizer.SanitizeInternalValueForLogging(tenantId)
                    );
                    return new CachedProfileStore(
                        new Dictionary<string, ProfileDefinition>(StringComparer.OrdinalIgnoreCase),
                        new Dictionary<long, string>(),
                        new Dictionary<long, string>()
                    );
                }

                // Collection item keys come from the compiled relational model, resolved once for the
                // whole catalog. When the model is unavailable this throws
                // ProfileDataUnavailableException out of this factory, so the catalog is not cached
                // without key validation and the next request tries again.
                ProfileCollectionItemKeys collectionItemKeys = await collectionItemKeyProvider.GetAsync(
                    cancel
                );

                // Fetch the profile definitions with bounded parallelism. Any failed fetch, of the list
                // or of one definition, throws ProfileDataUnavailableException out of this factory, so
                // a partial catalog is never cached. Only a CMS 404 for a definition comes back as
                // null, and that one profile is skipped below.
                //
                // Bounded as load mitigation: the catalog is all-or-nothing, so one failed fetch
                // fails the whole attempt, and the unbounded burst of one request per profile
                // coincided with observed CMS timeouts (their cause is not
                // established). After the first failure no further fetches start, so a failing
                // attempt ends sooner and stops adding load to a struggling CMS.
                var fetchResults = new (long ProfileId, CmsProfileResponse? Response)[profiles.Count];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, profiles.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentProfileFetches },
                    async (index, loopToken) =>
                    {
                        ProfileFetchStarted?.Invoke(loopToken);
                        long profileId = profiles[index].Id;
                        fetchResults[index] = (
                            profileId,
                            await profileCmsProvider.GetProfileAsync(profileId, tenantId)
                        );
                    }
                );

                // Parse all profiles and build the store
                var profilesByName = new Dictionary<string, ProfileDefinition>(
                    StringComparer.OrdinalIgnoreCase
                );
                var nameById = new Dictionary<long, string>();
                var rejectedNameById = new Dictionary<long, string>();

                foreach (var (profileId, profileResponse) in fetchResults)
                {
                    if (profileResponse is null)
                    {
                        logger.LogWarning(
                            "Listed profile was deleted in the Configuration Service before its definition was fetched. ProfileId: {ProfileId}, Tenant: {Tenant}",
                            profileId,
                            LoggingSanitizer.SanitizeInternalValueForLogging(tenantId)
                        );
                        continue;
                    }

                    ProfileDefinitionParseResult parseResult = ProfileDefinitionParser.Parse(
                        profileResponse.Definition
                    );

                    if (!parseResult.IsSuccess || parseResult.Definition is null)
                    {
                        logger.LogWarning(
                            "Failed to parse profile definition. ProfileId: {ProfileId}, Name: {Name}, Error: {Error}",
                            profileResponse.Id,
                            LoggingSanitizer.SanitizeInternalValueForLogging(profileResponse.Name),
                            LoggingSanitizer.SanitizeInternalValueForLogging(
                                parseResult.ErrorMessage ?? "Unknown error"
                            )
                        );
                        rejectedNameById[profileResponse.Id] = profileResponse.Name;
                        continue;
                    }

                    // Match object and collection rules to their members by name, whatever
                    // element names them, as the ODS/API does, before validating them. When several
                    // Object or Collection elements name the same member, the first in the XML
                    // wins; the validated form keeps the others after it, so a rule the cached
                    // profile drops is still checked against the member it names.
                    ProfileValidationResult validationResult = profileDataValidator.Validate(
                        ProfileMemberKindCanonicalizer.Canonicalize(
                            parseResult.Definition,
                            effectiveApiSchemaProvider,
                            keepDisplacedRules: true
                        ),
                        effectiveApiSchemaProvider,
                        collectionItemKeys
                    );

                    // Canonicalizing drops the child rules of a rule that names a scalar, so
                    // server-generated names and _ext wrapper selectors are also checked on the
                    // profile as parsed.
                    ValidationFailure[] parsedNameFailures =
                    [
                        .. ProfileDataValidator
                            .CollectInvalidRuleNameFailures(parseResult.Definition)
                            .Except(validationResult.Failures),
                    ];
                    if (parsedNameFailures.Length > 0)
                    {
                        validationResult = ProfileValidationResult.Failure([
                            .. validationResult.Failures,
                            .. parsedNameFailures,
                        ]);
                    }

                    // Skip profiles with validation errors
                    if (validationResult.HasErrors)
                    {
                        logger.LogError(
                            "Profile validation failed with errors. ProfileId: {ProfileId}, Name: {Name}, Errors: {Errors}",
                            profileResponse.Id,
                            LoggingSanitizer.SanitizeInternalValueForLogging(profileResponse.Name),
                            string.Join(
                                "; ",
                                validationResult
                                    .Failures.Where(f => f.Severity == ValidationSeverity.Error)
                                    .Select(f => LoggingSanitizer.SanitizeInternalValueForLogging(f.Message))
                                    // One mistake can be reported at two paths with the same text.
                                    .Distinct(StringComparer.Ordinal)
                            )
                        );
                        rejectedNameById[profileResponse.Id] = profileResponse.Name;
                        continue;
                    }

                    // Log warnings but still include the profile
                    if (validationResult.HasWarnings)
                    {
                        logger.LogWarning(
                            "Profile validation succeeded with warnings. ProfileId: {ProfileId}, Name: {Name}, Warnings: {Warnings}",
                            profileResponse.Id,
                            LoggingSanitizer.SanitizeInternalValueForLogging(profileResponse.Name),
                            string.Join(
                                "; ",
                                validationResult
                                    .Failures.Where(f => f.Severity == ValidationSeverity.Warning)
                                    .Select(f => LoggingSanitizer.SanitizeInternalValueForLogging(f.Message))
                                    // One mistake can be reported at two paths with the same text.
                                    .Distinct(StringComparer.Ordinal)
                            )
                        );
                    }

                    // Normalize extension rule names to the schema extension keys so the
                    // profile runtime (scope discovery, navigation, request/stored shaping,
                    // read projection) agrees with the schema-derived _ext member casing.
                    // Validation has produced no errors at this point: an unknown extension is
                    // an error that already dropped the profile, except for an IncludeAll
                    // extension rule under an ExcludeOnly or IncludeAll parent, which is a
                    // warning. Such rules can still be present here, and the canonicalizer
                    // drops any that do not resolve to a schema key.
                    //
                    // Then, as in the ODS/API, give each IncludeOnly collection rule the key members
                    // of its items that it leaves out, so reads and writes keep each item's key.
                    //
                    // Last, record the project of the resource each Resource element names, so a
                    // request applies the rules only on that resource's endpoints, as validation and
                    // key inclusion bound them (ProfileResourceBinder).
                    ProfileDefinition canonicalDefinition = ProfileResourceBinder.RecordProjects(
                        ProfileCollectionItemKeyIncluder.Include(
                            ProfileExtensionCanonicalizer.Canonicalize(
                                ProfileMemberKindCanonicalizer.Canonicalize(
                                    parseResult.Definition,
                                    effectiveApiSchemaProvider
                                ),
                                effectiveApiSchemaProvider
                            ),
                            effectiveApiSchemaProvider,
                            collectionItemKeys
                        ),
                        effectiveApiSchemaProvider.Documents
                    );

                    profilesByName[canonicalDefinition.ProfileName] = canonicalDefinition;
                    nameById[profileResponse.Id] = canonicalDefinition.ProfileName;
                }

                logger.LogDebug(
                    "Cached {Count} profiles for tenant: {Tenant}",
                    profilesByName.Count,
                    LoggingSanitizer.SanitizeInternalValueForLogging(tenantId)
                );

                return new CachedProfileStore(profilesByName, nameById, rejectedNameById);
            },
            new HybridCacheEntryOptions
            {
                Expiration = TimeSpan.FromSeconds(cacheSettings.ProfileCacheExpirationSeconds),
                LocalCacheExpiration = TimeSpan.FromSeconds(cacheSettings.ProfileCacheExpirationSeconds),
            }
        )
            ?? new CachedProfileStore(
                new Dictionary<string, ProfileDefinition>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<long, string>(),
                new Dictionary<long, string>()
            );
    }

    #endregion

    #region Profile OpenAPI Methods

    /// <inheritdoc />
    public async Task<JsonNode?> GetProfileOpenApiSpecAsync(
        string profileName,
        string? tenantId,
        Func<JsonNode> baseSpecificationProvider,
        IReadOnlyDictionary<
            (string ProjectEndpointName, string ResourceName),
            IReadOnlySet<string>
        > resourceIdentityMembers,
        Guid apiSchemaLoadId
    )
    {
        // First verify the profile exists in the catalog
        CachedProfileStore profileStore = await GetOrFetchProfileStoreAsync(tenantId);

        if (!profileStore.TryGetByName(profileName, out ProfileDefinition? profileDefinition))
        {
            logger.LogWarning(
                "Profile not found in catalog. ProfileName: {ProfileName}, TenantId: {TenantId}",
                LoggingSanitizer.SanitizeInternalValueForLogging(profileName),
                LoggingSanitizer.SanitizeInternalValueForLogging(tenantId)
            );
            return null;
        }

        // Get or create the cached OpenAPI spec
        // The cache key includes apiSchemaLoadId so specs are regenerated when the schema changes
        string cacheKey = GetOpenApiCacheKey(tenantId, profileName, apiSchemaLoadId);

        // Since we cache JsonNode as string (HybridCache serialization), we need to parse it back
        string? cachedSpec = await hybridCache.GetOrCreateAsync(
            cacheKey,
            async cancel =>
            {
                logger.LogDebug(
                    "Cache miss for profile OpenAPI spec, generating. ProfileName: {ProfileName}, TenantId: {TenantId}, SchemaLoadId: {SchemaLoadId}",
                    LoggingSanitizer.SanitizeInternalValueForLogging(profileName),
                    LoggingSanitizer.SanitizeInternalValueForLogging(tenantId),
                    apiSchemaLoadId
                );

                // Get the base OpenAPI spec from the provider before request-specific endpoint metadata
                JsonNode baseSpecification = baseSpecificationProvider();

                // Apply profile filtering to the OpenAPI spec
                JsonNode filteredSpecification = profileFilter.CreateProfileSpecificationByProjectResource(
                    baseSpecification,
                    profileDefinition!,
                    resourceIdentityMembers
                );

                logger.LogDebug(
                    "Cached profile OpenAPI spec. ProfileName: {ProfileName}, TenantId: {TenantId}",
                    LoggingSanitizer.SanitizeInternalValueForLogging(profileName),
                    LoggingSanitizer.SanitizeInternalValueForLogging(tenantId)
                );

                // Return as string for serialization
                return filteredSpecification.ToJsonString();
            },
            new HybridCacheEntryOptions
            {
                Expiration = TimeSpan.FromSeconds(cacheSettings.ProfileCacheExpirationSeconds),
                LocalCacheExpiration = TimeSpan.FromSeconds(cacheSettings.ProfileCacheExpirationSeconds),
            }
        );

        // Parse the cached string back to JsonNode
        return cachedSpec is not null ? JsonNode.Parse(cachedSpec) : null;
    }

    #endregion
}
