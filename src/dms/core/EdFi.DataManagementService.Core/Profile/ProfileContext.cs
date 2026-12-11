// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// The content type usage for a profile (read or write operations)
/// </summary>
public enum ProfileContentType
{
    Read,
    Write,
}

/// <summary>
/// Profile context for the current request, containing the resolved profile information
/// </summary>
/// <param name="ProfileName">The name of the profile being applied</param>
/// <param name="ContentType">Whether this is for read or write operations</param>
/// <param name="ResourceProfile">The profile rules for the requested resource</param>
/// <param name="WasExplicitlySpecified">True if the profile was specified via header, false if implicitly selected</param>
public record ProfileContext(
    string ProfileName,
    ProfileContentType ContentType,
    ResourceProfile ResourceProfile,
    bool WasExplicitlySpecified
);

/// <summary>
/// A complete parsed profile definition containing rules for one or more resources
/// </summary>
/// <param name="ProfileName">The name of the profile</param>
/// <param name="Resources">The list of resources covered by this profile</param>
public record ProfileDefinition(string ProfileName, IReadOnlyList<ResourceProfile> Resources);

/// <summary>
/// Profile rules for a single resource
/// </summary>
/// <param name="ResourceName">The resource name (e.g., "Student", "School")</param>
/// <param name="LogicalSchema">The project of the resource, as the profile names it, such as
/// "Sample", or null for the core resource (see <see cref="ProfileResourceBinder"/>)</param>
/// <param name="ReadContentType">Rules for read operations, or null if not readable</param>
/// <param name="WriteContentType">Rules for write operations, or null if not writable</param>
public record ResourceProfile(
    string ResourceName,
    string? LogicalSchema,
    ContentTypeDefinition? ReadContentType,
    ContentTypeDefinition? WriteContentType
)
{
    /// <summary>
    /// The project of the API schema resource the rules apply to, which the profile catalog
    /// records when it loads the profile, or null for rules it has not loaded.
    /// </summary>
    /// <remarks>
    /// A property rather than a constructor parameter, so the record keeps the constructor and
    /// <c>Deconstruct</c> signatures that compiled consumers of this package bind to.
    /// </remarks>
    public ProfileResourceProject? Project { get; init; }

    /// <summary>
    /// Whether the catalog applies the rules to the named resource of the named project, the
    /// resource an endpoint serves: the resource the catalog bound them to when it loaded the
    /// profile, so two projects' resources of the same name each get their own rules. Rules the
    /// catalog has not bound apply to no resource.
    /// </summary>
    internal bool AppliesTo(string projectName, string resourceName) =>
        Project is not null
        && Project.ProjectName.Equals(projectName, StringComparison.Ordinal)
        && ResourceName.Equals(resourceName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The project of the API schema resource a profile's rules apply to.
/// </summary>
/// <param name="ProjectName">The project's name, such as "Ed-Fi" or "Homograph".</param>
/// <param name="ProjectEndpointName">The project's segment of the resource's endpoint paths, such
/// as "ed-fi" or "homograph".</param>
public record ProfileResourceProject(string ProjectName, string ProjectEndpointName);
