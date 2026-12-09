// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.ApiSchema.Helpers;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.OpenApi;

/// <summary>
/// Filters an OpenAPI specification based on profile rules.
/// Creates profile-specific schemas for readable and writable content types.
/// </summary>
public class ProfileOpenApiSpecificationFilter(ILogger logger)
{
    /// <summary>
    /// The property name suffix of a natural key field, which readable and writable schemas
    /// always include.
    /// </summary>
    private const string UniqueIdSuffix = "UniqueId";

    /// <summary>
    /// The property name suffix of a reference object.
    /// </summary>
    private const string ReferenceSuffix = "Reference";

    /// <summary>
    /// Path suffixes that make a path derived from a base collection rather than a resource of its own.
    /// A derived path is associated with its base collection resource, and is retained only when that
    /// resource is readable under the profile.
    /// </summary>
    private static readonly string[] _derivedResourcePathSuffixes =
    [
        "/deletes",
        "/keyChanges",
        "/partitions",
    ];

    /// <summary>
    /// The subset of derived paths whose responses reference the unprofiled resource schema graph, so
    /// that graph must survive profile schema replacement. A partitions response references only the
    /// shared partition-token schema, so it is deliberately absent here.
    /// </summary>
    private static readonly string[] _changeQueryPathSuffixes = ["/deletes", "/keyChanges"];

    private static readonly string[] _httpMethodNames =
    [
        "delete",
        "get",
        "head",
        "options",
        "patch",
        "post",
        "put",
        "trace",
    ];

    /// <summary>
    /// Creates a profile-filtered OpenAPI specification from a base specification.
    /// </summary>
    /// <param name="baseSpecification">The base OpenAPI specification to filter</param>
    /// <param name="profileDefinition">The profile definition containing filter rules</param>
    /// <param name="resourceIdentityMembers">
    /// The top-level members of each resource's identity, keyed by lowercase resource name. An
    /// entry applies to the resource of that name on the paths of every project. For a resource
    /// found here, a reference outside the identity that an ExcludeOnly rule lists in an Object
    /// element is removed. A resource not found here keeps every reference.
    /// </param>
    /// <returns>A new filtered OpenAPI specification</returns>
    public JsonNode CreateProfileSpecification(
        JsonNode baseSpecification,
        ProfileDefinition profileDefinition,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? resourceIdentityMembers = null
    ) =>
        CreateProfileSpecificationWithIdentity(baseSpecification, profileDefinition, (_, resourceName) =>
            resourceIdentityMembers is not null
            && resourceIdentityMembers.TryGetValue(
                resourceName.ToLowerInvariant(),
                out IReadOnlySet<string>? members
            )
                ? members
                : null
        );

    /// <summary>
    /// Creates a profile-filtered OpenAPI specification from a base specification, with the
    /// identity members of each project's resources.
    /// </summary>
    /// <param name="baseSpecification">The base OpenAPI specification to filter</param>
    /// <param name="profileDefinition">The profile definition containing filter rules</param>
    /// <param name="resourceIdentityMembers">
    /// The top-level members of each resource's identity, keyed by the lowercase endpoint name of
    /// the resource's project and the lowercase resource name, such as <c>("homograph", "school")</c>,
    /// as <see cref="CollectResourceIdentityMembers"/> reads them from the ApiSchema. A path's
    /// resource is found by the project segment that starts the path, such as <c>homograph</c> in
    /// <c>/homograph/schools</c>, so same-named resources of different projects each have their own
    /// identity. A resource not found here keeps every reference.
    /// </param>
    /// <returns>A new filtered OpenAPI specification</returns>
    internal JsonNode CreateProfileSpecificationByProjectResource(
        JsonNode baseSpecification,
        ProfileDefinition profileDefinition,
        IReadOnlyDictionary<
            (string ProjectEndpointName, string ResourceName),
            IReadOnlySet<string>
        > resourceIdentityMembers
    ) =>
        CreateProfileSpecificationWithIdentity(
            baseSpecification,
            profileDefinition,
            (projectEndpointName, resourceName) =>
                resourceIdentityMembers.TryGetValue(
                    (projectEndpointName.ToLowerInvariant(), resourceName.ToLowerInvariant()),
                    out IReadOnlySet<string>? members
                )
                    ? members
                    : null
        );

    /// <summary>
    /// Creates a profile-filtered OpenAPI specification, reading the identity members of the
    /// resource of each path from <paramref name="identityMembersOf"/>, given the project segment
    /// that starts the path and the resource name. A null result keeps every reference.
    /// </summary>
    private JsonNode CreateProfileSpecificationWithIdentity(
        JsonNode baseSpecification,
        ProfileDefinition profileDefinition,
        Func<string, string, IReadOnlySet<string>?> identityMembersOf
    )
    {
        // Deep clone the specification to avoid modifying the cached base spec
        JsonNode specification = baseSpecification.DeepClone();

        // Update info.title with profile name
        UpdateInfoTitle(specification, profileDefinition.ProfileName);

        // The profile's rules by resource name. A profile can hold rules for same-named resources of
        // different projects, so a name can have several.
        ILookup<string, ResourceProfile> resourceProfilesByName = profileDefinition.Resources.ToLookup(
            resourceProfile => resourceProfile.ResourceName,
            StringComparer.OrdinalIgnoreCase
        );

        // The resource of each path, read from its GET response before Step 1 removes the GET
        // operations a profile does not allow. Step 1 reads it too. A write-only rule keeps a
        // resource's POST and PUT but not its GET, and Step 4 must still rewrite them.
        Dictionary<string, string> resourceNamesByBasePath = specification["paths"] is JsonObject allPaths
            ? BuildResourceNamesByBasePath(allPaths, logger)
            : new(StringComparer.OrdinalIgnoreCase);

        // Step 1: Filter paths to only include resources covered by the profile and remove disallowed operations
        FilterPaths(specification, resourceProfilesByName, resourceNamesByBasePath);

        HashSet<string> retainedChangeQueryPathKeys = GetRetainedChangeQueryPathKeys(specification, logger);

        // Step 2: Remove unused component parameters now that paths are filtered
        RemoveUnusedParameters(specification);

        // Step 3: Remove schemas not referenced by filtered paths (keep transitive refs)
        RemoveUnusedSchemas(specification);

        // Step 4: Create _readable/_writable schemas and rewrite operations (avoids double suffixes)
        CreateProfileSchemasAndRewriteOperations(
            specification,
            profileDefinition.ProfileName,
            resourceProfilesByName,
            resourceNamesByBasePath,
            identityMembersOf
        );

        // Step 5: Remove base schemas that now have suffixed versions, unless Change Query
        // responses still reference the unprofiled schema graph, or a retained component response
        // points at the base schema. A retained response references the base name, never a suffixed
        // one, so replacing the base out from under it would leave it unresolvable.
        HashSet<string> schemasToPreserve = GetSchemaNamesReachableFromRetainedChangeQueryPaths(
            specification,
            retainedChangeQueryPathKeys
        );
        schemasToPreserve.UnionWith(GetSchemaNamesReachableFromRetainedResponses(specification));
        RemoveBaseSchemasWithSuffixedVersions(specification, schemasToPreserve);

        // Step 6: Final cleanup - remove any schemas orphaned after profile schema creation
        RemoveUnusedSchemas(specification);

        // Step 7: Remove unused tags
        RemoveUnusedTags(specification);

        return specification;
    }

    /// <summary>
    /// Updates the info.title to include the profile name.
    /// </summary>
    private static void UpdateInfoTitle(JsonNode specification, string profileName)
    {
        if (specification["info"] is JsonObject info)
        {
            string? existingTitle = info["title"]?.GetValue<string>();
            info["title"] = $"{profileName} Resources";

            if (!string.IsNullOrEmpty(existingTitle))
            {
                info["description"] = $"Profile-filtered API for {profileName}. Based on: {existingTitle}";
            }
        }
    }

    /// <summary>
    /// Creates _readable/_writable schemas for profile resources and rewrites operations.
    /// Ensures suffixes are only added once to avoid double-suffixing.
    /// </summary>
    /// <param name="resourceNamesByBasePath">The resource of each base path, read before
    /// <see cref="FilterPaths"/> removed any operation, so a path whose GET the profile removed
    /// still has its POST and PUT rewritten.</param>
    private void CreateProfileSchemasAndRewriteOperations(
        JsonNode specification,
        string profileName,
        ILookup<string, ResourceProfile> resourceProfilesByName,
        IReadOnlyDictionary<string, string> resourceNamesByBasePath,
        Func<string, string, IReadOnlySet<string>?> identityMembersOf
    )
    {
        if (
            specification["components"] is not JsonObject components
            || components["schemas"] is not JsonObject schemas
        )
        {
            return;
        }

        if (specification["paths"] is not JsonObject paths)
        {
            return;
        }

        // Track which suffixed schemas have been created to avoid duplicates
        var createdSuffixedSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Process each path and its operations
        foreach ((string pathKey, JsonNode? pathValue) in paths)
        {
            if (pathValue is not JsonObject pathObject)
            {
                continue;
            }

            // A derived path carries no resource schema of its own, so profile schema creation and
            // response-media rewriting must leave it alone.
            if (
                IsStandaloneChangeQueriesPath(pathKey)
                || TryGetDerivedResourceBasePath(pathKey, resourceNamesByBasePath, out string _)
            )
            {
                continue;
            }

            if (!resourceNamesByBasePath.TryGetValue(pathKey, out string? resourceName))
            {
                continue;
            }

            if (
                FindResourceProfile(resourceProfilesByName, pathKey, resourceName)
                is not ResourceProfile resourceProfile
            )
            {
                continue;
            }

            IReadOnlySet<string>? identityMembers = identityMembersOf(
                ProjectEndpointNameOf(pathKey),
                resourceName
            );

            // Process GET operations (readable)
            if (pathObject["get"] is JsonObject getOperation && resourceProfile.ReadContentType is not null)
            {
                ProcessOperationSchemas(
                    schemas,
                    getOperation,
                    "_readable",
                    createdSuffixedSchemas,
                    resourceProfile.ReadContentType,
                    identityMembers,
                    isReadable: true
                );
                UpdateOperationContentType(
                    getOperation,
                    profileName,
                    resourceName,
                    "readable",
                    isRequest: false
                );
            }

            // Process POST operations (writable)
            if (
                pathObject["post"] is JsonObject postOperation
                && resourceProfile.WriteContentType is not null
            )
            {
                ProcessOperationSchemas(
                    schemas,
                    postOperation,
                    "_writable",
                    createdSuffixedSchemas,
                    resourceProfile.WriteContentType,
                    identityMembers,
                    isReadable: false
                );
                UpdateOperationContentType(
                    postOperation,
                    profileName,
                    resourceName,
                    "writable",
                    isRequest: true
                );
            }

            // Process PUT operations (writable)
            if (pathObject["put"] is JsonObject putOperation && resourceProfile.WriteContentType is not null)
            {
                ProcessOperationSchemas(
                    schemas,
                    putOperation,
                    "_writable",
                    createdSuffixedSchemas,
                    resourceProfile.WriteContentType,
                    identityMembers,
                    isReadable: false
                );
                UpdateOperationContentType(
                    putOperation,
                    profileName,
                    resourceName,
                    "writable",
                    isRequest: true
                );
            }
        }
    }

    /// <summary>
    /// Processes an operation's schema references, creating suffixed versions.
    /// </summary>
    private void ProcessOperationSchemas(
        JsonObject schemas,
        JsonObject operation,
        string suffix,
        HashSet<string> createdSuffixedSchemas,
        ContentTypeDefinition contentType,
        IReadOnlySet<string>? identityMembers,
        bool isReadable
    )
    {
        // Collect all schema refs from the operation
        var schemaRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectSchemaRefs(operation, schemaRefs);

        // Create suffixed schemas for each referenced schema
        foreach (string baseSchemaName in schemaRefs)
        {
            CreateSuffixedSchema(
                schemas,
                baseSchemaName,
                suffix,
                createdSuffixedSchemas,
                contentType,
                identityMembers,
                isReadable,
                isRootResource: true
            );
        }
    }

    /// <summary>
    /// Collects all schema $ref names from a JSON node.
    /// </summary>
    private static void CollectSchemaRefs(JsonNode node, HashSet<string> schemaRefs)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach ((string propertyName, JsonNode? child) in obj)
                {
                    if (child is null)
                    {
                        continue;
                    }

                    if (propertyName.Equals("$ref", StringComparison.OrdinalIgnoreCase))
                    {
                        string? refValue = child.GetValue<string?>();
                        if (refValue is null)
                        {
                            continue;
                        }

                        const string SchemaPrefix = "#/components/schemas/";
                        if (refValue.StartsWith(SchemaPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            schemaRefs.Add(refValue[SchemaPrefix.Length..]);
                        }
                        continue;
                    }

                    CollectSchemaRefs(child, schemaRefs);
                }
                break;

            case JsonArray array:
                foreach (JsonNode item in array.Where(item => item is not null)!)
                {
                    CollectSchemaRefs(item, schemaRefs);
                }
                break;
        }
    }

    /// <summary>
    /// Creates a suffixed schema version, avoiding double suffixes.
    /// </summary>
    private void CreateSuffixedSchema(
        JsonObject schemas,
        string baseSchemaName,
        string suffix,
        HashSet<string> createdSuffixedSchemas,
        ContentTypeDefinition? contentType,
        IReadOnlySet<string>? identityMembers,
        bool isReadable,
        bool isRootResource
    )
    {
        // Avoid double suffixes - if already has a profile suffix, skip
        if (HasProfileSuffix(baseSchemaName))
        {
            return;
        }

        string targetName = $"{baseSchemaName}{suffix}";

        // Skip if already created
        if (!createdSuffixedSchemas.Add(targetName))
        {
            return;
        }

        // Get the base schema
        if (
            !schemas.TryGetPropertyValue(baseSchemaName, out JsonNode? baseSchemaNode)
            || baseSchemaNode is not JsonObject baseSchemaObj
        )
        {
            return;
        }

        // Clone the schema
        JsonObject clone = baseSchemaObj.DeepClone().AsObject();

        // Apply property filtering only to root resource schemas (not referenced schemas)
        if (isRootResource && contentType is not null)
        {
            if (isReadable)
            {
                FilterSchemaForReadable(clone, contentType, identityMembers);
            }
            else
            {
                FilterSchemaForWritable(clone, contentType, identityMembers);
            }
        }

        // Collect nested schema refs before updating them
        var nestedRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectSchemaRefs(clone, nestedRefs);

        // Update $refs in the clone to use suffixed versions (avoids double suffixes)
        UpdateSchemaRefsInPlace(clone, suffix);

        // Add the suffixed schema
        schemas[targetName] = clone;
        logger.LogDebug("Created {Suffix} schema '{SchemaName}' for profile", suffix, targetName);

        // Recursively create suffixed versions for nested refs
        foreach (string nestedRef in nestedRefs)
        {
            CreateSuffixedSchema(
                schemas,
                nestedRef,
                suffix,
                createdSuffixedSchemas,
                contentType: null, // Don't apply property filtering to nested schemas
                identityMembers: null,
                isReadable,
                isRootResource: false
            );
        }
    }

    /// <summary>
    /// Checks if a schema name already has a profile suffix.
    /// </summary>
    private static bool HasProfileSuffix(string schemaName)
    {
        return schemaName.EndsWith("_readable", StringComparison.OrdinalIgnoreCase)
            || schemaName.EndsWith("_writable", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Updates $ref values in place, avoiding double suffixes.
    /// </summary>
    private static void UpdateSchemaRefsInPlace(JsonNode node, string suffix)
    {
        switch (node)
        {
            case JsonObject obj:
                if (
                    obj["$ref"] is JsonValue refValue
                    && refValue.GetValueKind() == System.Text.Json.JsonValueKind.String
                )
                {
                    string refString = refValue.GetValue<string>();
                    const string SchemaPrefix = "#/components/schemas/";

                    if (refString.StartsWith(SchemaPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string schemaName = refString[SchemaPrefix.Length..];

                        // Only add suffix if not already suffixed
                        if (!HasProfileSuffix(schemaName))
                        {
                            obj["$ref"] = $"{refString}{suffix}";
                        }
                    }
                }

                foreach (JsonNode? childValue in obj.Select(kvp => kvp.Value).Where(v => v is not null))
                {
                    UpdateSchemaRefsInPlace(childValue!, suffix);
                }
                break;

            case JsonArray arr:
                foreach (JsonNode item in arr.Where(item => item is not null)!)
                {
                    UpdateSchemaRefsInPlace(item, suffix);
                }
                break;
        }
    }

    /// <summary>
    /// Removes base schemas that have suffixed versions (cleanup after profile schema creation).
    /// </summary>
    private static void RemoveBaseSchemasWithSuffixedVersions(
        JsonNode specification,
        HashSet<string> schemaNamesToPreserve
    )
    {
        if (
            specification["components"] is not JsonObject components
            || components["schemas"] is not JsonObject schemas
        )
        {
            return;
        }

        // Find all base schema names that have suffixed versions
        var schemasToRemove = new List<string>();
        var suffixedSchemas = schemas
            .Where(kvp => HasProfileSuffix(kvp.Key))
            .Select(kvp => kvp.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach ((string schemaName, JsonNode? _) in schemas)
        {
            // Skip suffixed schemas
            if (HasProfileSuffix(schemaName))
            {
                continue;
            }

            if (schemaNamesToPreserve.Contains(schemaName))
            {
                continue;
            }

            // Check if suffixed version exists
            string readableName = $"{schemaName}_readable";
            string writableName = $"{schemaName}_writable";

            if (suffixedSchemas.Contains(readableName) || suffixedSchemas.Contains(writableName))
            {
                schemasToRemove.Add(schemaName);
            }
        }

        foreach (string schemaName in schemasToRemove)
        {
            schemas.Remove(schemaName);
        }
    }

    private static HashSet<string> GetRetainedChangeQueryPathKeys(JsonNode specification, ILogger logger)
    {
        var changeQueryPathKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (specification["paths"] is not JsonObject paths)
        {
            return changeQueryPathKeys;
        }

        Dictionary<string, string> resourceNamesByBasePath = BuildResourceNamesByBasePath(paths, logger);

        foreach ((string pathKey, JsonNode? pathValue) in paths)
        {
            if (
                pathValue is not null
                && TryGetChangeQueryBasePath(pathKey, resourceNamesByBasePath, out string _)
            )
            {
                changeQueryPathKeys.Add(pathKey);
            }
        }

        return changeQueryPathKeys;
    }

    /// <summary>
    /// The schema names reachable from the entries left in <c>components.responses</c>.
    /// </summary>
    /// <remarks>
    /// Responses are never pruned, so an entry can outlive every operation that referenced it and still
    /// name a base schema. Preserving what those entries reach is what keeps a retained response
    /// resolvable once base schemas are replaced by their profile-suffixed versions.
    /// </remarks>
    private static HashSet<string> GetSchemaNamesReachableFromRetainedResponses(JsonNode specification)
    {
        var schemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (
            specification["components"] is not JsonObject components
            || components["schemas"] is not JsonObject schemas
            || components["responses"] is not JsonObject responses
        )
        {
            return schemaNames;
        }

        CollectReachableSchemaNames(responses, components, schemas, schemaNames);

        return schemaNames;
    }

    private static HashSet<string> GetSchemaNamesReachableFromRetainedChangeQueryPaths(
        JsonNode specification,
        HashSet<string> retainedChangeQueryPathKeys
    )
    {
        var schemaNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (
            specification["components"] is not JsonObject components
            || components["schemas"] is not JsonObject schemas
            || specification["paths"] is not JsonObject paths
        )
        {
            return schemaNames;
        }

        foreach ((string pathKey, JsonNode? pathValue) in paths)
        {
            if (pathValue is not null && retainedChangeQueryPathKeys.Contains(pathKey))
            {
                CollectReachableSchemaNames(pathValue, components, schemas, schemaNames);
            }
        }

        return schemaNames;
    }

    /// <summary>
    /// Filters paths to only include resources covered by the profile.
    /// Updates Accept/Content-Type headers for profile-specific content types.
    /// </summary>
    /// <param name="resourceNamesByBasePath">The resource of each base path, read from the paths
    /// before any is filtered.</param>
    private void FilterPaths(
        JsonNode specification,
        ILookup<string, ResourceProfile> resourceProfilesByName,
        IReadOnlyDictionary<string, string> resourceNamesByBasePath
    )
    {
        if (specification["paths"] is not JsonObject paths)
        {
            return;
        }

        var pathsToRemove = new List<string>();

        foreach ((string pathKey, JsonNode? pathValue) in paths)
        {
            if (pathValue is not JsonObject pathObject)
            {
                continue;
            }

            if (IsStandaloneChangeQueriesPath(pathKey))
            {
                pathsToRemove.Add(pathKey);
                continue;
            }

            if (TryGetDerivedResourceBasePath(pathKey, resourceNamesByBasePath, out string basePath))
            {
                if (
                    !resourceNamesByBasePath.TryGetValue(basePath, out string? derivedResourceName)
                    || FindResourceProfile(resourceProfilesByName, basePath, derivedResourceName)
                        is not ResourceProfile derivedResourceProfile
                    || derivedResourceProfile.ReadContentType is null
                )
                {
                    pathsToRemove.Add(pathKey);
                }

                continue;
            }

            // The resource of the path (e.g., "/ed-fi/students" -> "student"), read before any GET
            // was removed
            if (!resourceNamesByBasePath.TryGetValue(pathKey, out string? resourceName))
            {
                continue;
            }

            // Check if this resource is covered by the profile
            if (
                FindResourceProfile(resourceProfilesByName, pathKey, resourceName)
                is not ResourceProfile resourceProfile
            )
            {
                pathsToRemove.Add(pathKey);
                continue;
            }

            // Remove disallowed operations based on profile content types without rewriting schemas yet
            RemoveDisallowedOperations(pathObject, resourceProfile, resourceName);
            if (!HasHttpOperation(pathObject))
            {
                pathsToRemove.Add(pathKey);
            }
        }

        // Remove paths for resources not in the profile
        foreach (string pathToRemove in pathsToRemove)
        {
            paths.Remove(pathToRemove);
            logger.LogDebug(
                "Removed path '{Path}' from profile OpenAPI spec - resource not covered by profile",
                pathToRemove
            );
        }
    }

    /// <summary>
    /// Returns the profile's rules for the resource of a path, such as <c>/homograph/contacts</c>:
    /// among the rules for resources of that name, those whose project's endpoint segment starts the
    /// path. A profile can hold rules for same-named resources of different projects, each with its
    /// own paths. Rules the profile catalog did not load record no project and apply to the resource
    /// of their name in every project.
    /// </summary>
    private static ResourceProfile? FindResourceProfile(
        ILookup<string, ResourceProfile> resourceProfilesByName,
        string pathKey,
        string resourceName
    )
    {
        string projectEndpointName = ProjectEndpointNameOf(pathKey);
        return resourceProfilesByName[resourceName]
            .FirstOrDefault(resourceProfile =>
                resourceProfile.Project is null
                || resourceProfile.Project.ProjectEndpointName.Equals(
                    projectEndpointName,
                    StringComparison.OrdinalIgnoreCase
                )
            );
    }

    /// <summary>
    /// The project endpoint segment that starts a path, such as <c>homograph</c> for
    /// <c>/homograph/contacts</c>.
    /// </summary>
    private static string ProjectEndpointNameOf(string pathKey) => pathKey.TrimStart('/').Split('/')[0];

    private static Dictionary<string, string> BuildResourceNamesByBasePath(JsonObject paths, ILogger logger)
    {
        var resourceNamesByBasePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string pathKey, JsonNode? pathValue) in paths)
        {
            if (pathValue is not JsonObject pathObject || IsStandaloneChangeQueriesPath(pathKey))
            {
                continue;
            }

            string? resourceName = ExtractResourceNameFromPath(pathObject, logger);
            if (resourceName is not null)
            {
                resourceNamesByBasePath[pathKey] = resourceName;
            }
        }

        var baseResourceNamesByBasePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string pathKey, string resourceName) in resourceNamesByBasePath)
        {
            if (!TryGetDerivedResourceBasePath(pathKey, resourceNamesByBasePath, out string _))
            {
                baseResourceNamesByBasePath[pathKey] = resourceName;
            }
        }

        return baseResourceNamesByBasePath;
    }

    private static bool TryGetDerivedResourceBasePath(
        string pathKey,
        IReadOnlyDictionary<string, string> resourceNamesByBasePath,
        out string basePath
    ) => TryGetBasePathBySuffix(pathKey, _derivedResourcePathSuffixes, resourceNamesByBasePath, out basePath);

    private static bool TryGetChangeQueryBasePath(
        string pathKey,
        IReadOnlyDictionary<string, string> resourceNamesByBasePath,
        out string basePath
    ) => TryGetBasePathBySuffix(pathKey, _changeQueryPathSuffixes, resourceNamesByBasePath, out basePath);

    private static bool TryGetBasePathBySuffix(
        string pathKey,
        string[] pathSuffixes,
        IReadOnlyDictionary<string, string> resourceNamesByBasePath,
        out string basePath
    )
    {
        string? suffix = Array.Find(pathSuffixes, suffix =>
            pathKey.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
        );

        if (suffix is not null)
        {
            string candidateBasePath = pathKey[..^suffix.Length];
            if (resourceNamesByBasePath.ContainsKey(candidateBasePath))
            {
                basePath = candidateBasePath;
                return true;
            }
        }

        basePath = string.Empty;
        return false;
    }

    private static bool IsStandaloneChangeQueriesPath(string pathKey) =>
        pathKey.Equals("/availableChangeVersions", StringComparison.OrdinalIgnoreCase);

    private static bool HasHttpOperation(JsonObject pathObject) =>
        pathObject.Any(pathProperty =>
            Array.Exists(_httpMethodNames, methodName =>
                pathProperty.Key.Equals(methodName, StringComparison.OrdinalIgnoreCase)
            )
        );

    /// <summary>
    /// Removes operations that are not allowed by the profile (read/write) without rewriting content types.
    /// </summary>
    private void RemoveDisallowedOperations(
        JsonObject pathObject,
        ResourceProfile resourceProfile,
        string resourceName
    )
    {
        if (pathObject["get"] is not null && resourceProfile.ReadContentType is null)
        {
            pathObject.Remove("get");
            logger.LogDebug(
                "Removed GET operation for '{Resource}' - profile has no readable content type",
                resourceName
            );
        }

        if (pathObject["post"] is not null && resourceProfile.WriteContentType is null)
        {
            pathObject.Remove("post");
            logger.LogDebug(
                "Removed POST operation for '{Resource}' - profile has no writable content type",
                resourceName
            );
        }

        if (pathObject["put"] is not null && resourceProfile.WriteContentType is null)
        {
            pathObject.Remove("put");
            logger.LogDebug(
                "Removed PUT operation for '{Resource}' - profile has no writable content type",
                resourceName
            );
        }

        if (pathObject["delete"] is not null && resourceProfile.WriteContentType is null)
        {
            pathObject.Remove("delete");
            logger.LogDebug(
                "Removed DELETE operation for '{Resource}' - profile has no writable content type",
                resourceName
            );
        }
    }

    /// <summary>
    /// Extracts the singular resource name from an OpenAPI path object by inspecting the GET operation's response schema.
    /// </summary>
    private static string? ExtractResourceNameFromPath(JsonObject pathObject, ILogger logger)
    {
        const string SchemaJsonPath = "$.get.responses['200'].content[\"application/json\"].schema";
        const string SchemaPrefix = "#/components/schemas/";

        // Get the schema node
        JsonNode? schemaNode = pathObject.SelectNodeFromPath(SchemaJsonPath, logger);
        if (schemaNode is not JsonObject schemaObj)
        {
            return null;
        }

        // Try direct $ref first (for individual item endpoints)
        string? refString = null;
        if (schemaObj["$ref"] is JsonValue directRefValue)
        {
            refString = directRefValue.GetValue<string>();
        }
        // Try items.$ref for collection endpoints
        else if (schemaObj["items"] is JsonObject itemsObj && itemsObj["$ref"] is JsonValue itemsRefValue)
        {
            refString = itemsRefValue.GetValue<string>();
        }

        if (refString is null || !refString.StartsWith(SchemaPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string schemaName = refString[SchemaPrefix.Length..];
        int underscoreIndex = schemaName.IndexOf('_');
        string resourceName =
            underscoreIndex >= 0
                ? schemaName[(underscoreIndex + 1)..].ToLowerInvariant()
                : schemaName.ToLowerInvariant();

        return resourceName;
    }

    /// <summary>
    /// Updates an operation's content type and schema references.
    /// </summary>
    private static void UpdateOperationContentType(
        JsonObject operation,
        string profileName,
        string resourceName,
        string usageType,
        bool isRequest
    )
    {
        string profileContentType =
            $"application/vnd.ed-fi.{resourceName.ToLowerInvariant()}.{profileName.ToLowerInvariant()}.{usageType}+json";
        string schemaSuffix = $"_{usageType}";

        if (isRequest)
        {
            // Update requestBody content type and schema reference
            if (
                operation["requestBody"] is JsonObject requestBody
                && requestBody["content"] is JsonObject requestContent
                && requestContent["application/json"] is JsonNode jsonContent
            )
            {
                // Clone and update schema $ref
                JsonNode clonedContent = jsonContent.DeepClone();
                UpdateSchemaRef(clonedContent, schemaSuffix);

                requestContent[profileContentType] = clonedContent;
                requestContent.Remove("application/json");
            }
        }
        else
        {
            // Update responses content type and schema references (for Accept header)
            if (operation["responses"] is not JsonObject responses)
            {
                return;
            }

            foreach ((string _, JsonNode? responseValue) in responses)
            {
                if (
                    responseValue is JsonObject response
                    && response["content"] is JsonObject responseContent
                    && responseContent["application/json"] is JsonNode jsonContent
                )
                {
                    // Clone and update schema $ref
                    JsonNode clonedContent = jsonContent.DeepClone();
                    UpdateSchemaRef(clonedContent, schemaSuffix);

                    responseContent[profileContentType] = clonedContent;
                    responseContent.Remove("application/json");
                }
            }
        }
    }

    /// <summary>
    /// Updates $ref values in a JSON node to append a suffix (e.g., _readable or _writable).
    /// Avoids double suffixes by checking if already suffixed.
    /// </summary>
    private static void UpdateSchemaRef(JsonNode node, string suffix)
    {
        if (node is JsonObject obj)
        {
            // Check if this object has a $ref
            if (
                obj["$ref"] is JsonValue refValue
                && refValue.GetValueKind() == System.Text.Json.JsonValueKind.String
            )
            {
                string refString = refValue.GetValue<string>();
                // Update ref from "#/components/schemas/EdFi_Student" to "#/components/schemas/EdFi_Student_readable"
                if (refString.StartsWith("#/components/schemas/"))
                {
                    string schemaName = refString["#/components/schemas/".Length..];
                    // Only add suffix if not already suffixed
                    if (!HasProfileSuffix(schemaName))
                    {
                        obj["$ref"] = $"{refString}{suffix}";
                    }
                }
            }

            // Recurse into all child properties
            foreach (JsonNode? childValue in obj.Select(kvp => kvp.Value).Where(v => v is not null))
            {
                UpdateSchemaRef(childValue!, suffix);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode item in arr.Where(item => item is not null)!)
            {
                UpdateSchemaRef(item, suffix);
            }
        }
    }

    /// <summary>
    /// Filters schema properties for readable (GET response) schemas.
    /// Per Ed-Fi rules:
    /// - MUST include _etag, _lastModifiedDate
    /// - MUST include server-generated id
    /// - MAY include renamed or flattened fields
    /// - References MUST use *_readable variants
    /// </summary>
    private void FilterSchemaForReadable(
        JsonObject schemaObject,
        ContentTypeDefinition contentType,
        IReadOnlySet<string>? identityMembers
    )
    {
        if (schemaObject["properties"] is not JsonObject properties)
        {
            return;
        }

        // Collect property rules from the content type
        var allowedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPropertyRules(contentType, allowedProperties, excludedProperties);

        // Determine which properties to remove based on MemberSelection mode
        var propertiesToRemove = new List<string>();

        foreach ((string propertyName, JsonNode? _) in properties)
        {
            // Readable schemas: Always keep metadata and identifying properties
            if (IsReadableRequiredProperty(propertyName, contentType, identityMembers))
            {
                continue;
            }

            bool shouldRemove = contentType.MemberSelection switch
            {
                MemberSelection.IncludeOnly => !allowedProperties.Contains(propertyName),
                MemberSelection.ExcludeOnly => excludedProperties.Contains(propertyName),
                MemberSelection.IncludeAll => false,
                _ => false,
            };

            if (shouldRemove)
            {
                propertiesToRemove.Add(propertyName);
            }
        }

        // Remove filtered properties
        foreach (string propertyName in propertiesToRemove)
        {
            properties.Remove(propertyName);
            logger.LogDebug("Removed property '{Property}' from readable schema", propertyName);
        }

        // Update required array to remove filtered properties
        UpdateRequiredArray(schemaObject, propertiesToRemove);
    }

    /// <summary>
    /// Removes schemas that are not referenced by any remaining paths or dependent schemas.
    /// </summary>
    private static void RemoveUnusedSchemas(JsonNode specification)
    {
        if (specification["components"] is not JsonObject components)
        {
            return;
        }

        if (components["schemas"] is not JsonObject schemas)
        {
            return;
        }

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Seed references from paths
        if (specification["paths"] is JsonObject paths)
        {
            CollectReachableSchemaNames(paths, components, schemas, keep);
        }

        // Seed references from the retained responses as well. There is no response-pruning step, so a
        // components.responses entry outlives every operation that referenced it; removing the schema it
        // points at would leave that retained entry unresolvable in the served document. Seeded from
        // responses only: request bodies and parameters are deliberately not seeded, because a schema
        // reachable only from those is write-side or off-profile content this filter is meant to drop.
        if (components["responses"] is JsonObject retainedResponses)
        {
            CollectReachableSchemaNames(retainedResponses, components, schemas, keep);
        }

        // Traverse schema graph to include transitive dependencies (handled during enqueue)

        // Remove unreferenced schemas
        var schemasToRemove = schemas.Where(kvp => !keep.Contains(kvp.Key)).Select(kvp => kvp.Key).ToList();

        foreach (string schemaName in schemasToRemove)
        {
            schemas.Remove(schemaName);
        }
    }

    private static void CollectReachableSchemaNames(
        JsonNode node,
        JsonObject components,
        JsonObject schemas,
        HashSet<string> schemaNames
    )
    {
        void EnqueueSchema(string name)
        {
            if (
                schemaNames.Add(name)
                && schemas.TryGetPropertyValue(name, out JsonNode? schemaNode)
                && schemaNode is not null
            )
            {
                ExploreNode(schemaNode);
            }
        }

        void ExploreNode(JsonNode currentNode)
        {
            switch (currentNode)
            {
                case JsonObject obj:
                    foreach ((string propertyName, JsonNode? child) in obj)
                    {
                        if (child is null)
                        {
                            continue;
                        }

                        if (propertyName.Equals("$ref", StringComparison.OrdinalIgnoreCase))
                        {
                            string? refValue = child.GetValue<string?>();
                            if (refValue is null)
                            {
                                continue;
                            }

                            const string SchemaPrefix = "#/components/schemas/";
                            const string ResponsePrefix = "#/components/responses/";
                            const string ParameterPrefix = "#/components/parameters/";
                            const string RequestBodyPrefix = "#/components/requestBodies/";

                            if (refValue.StartsWith(SchemaPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                EnqueueSchema(refValue[SchemaPrefix.Length..]);
                                continue;
                            }

                            if (
                                refValue.StartsWith(ResponsePrefix, StringComparison.OrdinalIgnoreCase)
                                && components["responses"] is JsonObject responses
                                && responses.TryGetPropertyValue(
                                    refValue[ResponsePrefix.Length..],
                                    out JsonNode? response
                                )
                                && response is not null
                            )
                            {
                                ExploreNode(response);
                                continue;
                            }

                            if (
                                refValue.StartsWith(ParameterPrefix, StringComparison.OrdinalIgnoreCase)
                                && components["parameters"] is JsonObject parameters
                                && parameters.TryGetPropertyValue(
                                    refValue[ParameterPrefix.Length..],
                                    out JsonNode? parameter
                                )
                                && parameter is not null
                            )
                            {
                                ExploreNode(parameter);
                                continue;
                            }

                            if (
                                refValue.StartsWith(RequestBodyPrefix, StringComparison.OrdinalIgnoreCase)
                                && components["requestBodies"] is JsonObject requestBodies
                                && requestBodies.TryGetPropertyValue(
                                    refValue[RequestBodyPrefix.Length..],
                                    out JsonNode? requestBody
                                )
                                && requestBody is not null
                            )
                            {
                                ExploreNode(requestBody);
                            }

                            continue;
                        }

                        ExploreNode(child);
                    }
                    break;

                case JsonArray array:
                    foreach (JsonNode item in array.Where(item => item is not null)!)
                    {
                        ExploreNode(item);
                    }
                    break;
            }
        }

        ExploreNode(node);
    }

    /// <summary>
    /// Removes component parameters that are not referenced by any filtered paths.
    /// </summary>
    private static void RemoveUnusedParameters(JsonNode specification)
    {
        if (specification["components"] is not JsonObject components)
        {
            return;
        }

        if (components["parameters"] is not JsonObject parameters)
        {
            return;
        }

        var usedParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ExploreParameters(JsonNode node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach ((string propertyName, JsonNode? child) in obj)
                    {
                        if (child is null)
                        {
                            continue;
                        }

                        if (propertyName.Equals("$ref", StringComparison.OrdinalIgnoreCase))
                        {
                            string? refValue = child.GetValue<string?>();
                            if (refValue is null)
                            {
                                continue;
                            }

                            const string ParameterPrefix = "#/components/parameters/";
                            if (refValue.StartsWith(ParameterPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                usedParameters.Add(refValue[ParameterPrefix.Length..]);
                                continue;
                            }
                        }

                        ExploreParameters(child);
                    }
                    break;

                case JsonArray array:
                    foreach (JsonNode item in array.Where(item => item is not null)!)
                    {
                        ExploreParameters(item);
                    }
                    break;
            }
        }

        if (specification["paths"] is JsonObject paths)
        {
            ExploreParameters(paths);
        }

        var parametersToRemove = parameters
            .Where(kvp => !usedParameters.Contains(kvp.Key))
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (string parameterName in parametersToRemove)
        {
            parameters.Remove(parameterName);
        }
    }

    /// <summary>
    /// Filters schema properties for writable (POST/PUT request) schemas.
    /// Per Ed-Fi rules:
    /// - MUST include natural identity fields (x-Ed-Fi-isIdentity = true)
    /// - MUST NOT include server-generated surrogate id
    /// - MUST exclude _etag, _lastModifiedDate, computed fields
    /// - References MUST use *_writable variants
    /// </summary>
    private void FilterSchemaForWritable(
        JsonObject schemaObject,
        ContentTypeDefinition contentType,
        IReadOnlySet<string>? identityMembers
    )
    {
        if (schemaObject["properties"] is not JsonObject properties)
        {
            return;
        }

        // Collect property rules from the content type
        var allowedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPropertyRules(contentType, allowedProperties, excludedProperties);

        // Determine which properties to remove based on MemberSelection mode
        var propertiesToRemove = new List<string>();

        foreach ((string propertyName, JsonNode? _) in properties)
        {
            // Writable schemas: Always exclude server-generated fields
            if (ServerGeneratedFieldNames.Contains(propertyName))
            {
                propertiesToRemove.Add(propertyName);
                continue;
            }

            // Keep identity fields (identity members, UniqueId, references)
            if (IsAlwaysIncludedProperty(propertyName, contentType, identityMembers))
            {
                continue;
            }

            bool shouldRemove = contentType.MemberSelection switch
            {
                MemberSelection.IncludeOnly => !allowedProperties.Contains(propertyName),
                MemberSelection.ExcludeOnly => excludedProperties.Contains(propertyName),
                MemberSelection.IncludeAll => false,
                _ => false,
            };

            if (shouldRemove)
            {
                propertiesToRemove.Add(propertyName);
            }
        }

        // Remove filtered properties
        foreach (string propertyName in propertiesToRemove)
        {
            properties.Remove(propertyName);
            logger.LogDebug("Removed property '{Property}' from writable schema", propertyName);
        }

        // Update required array to remove filtered properties
        UpdateRequiredArray(schemaObject, propertiesToRemove);
    }

    /// <summary>
    /// Collects property names from content type definition rules.
    /// </summary>
    private static void CollectPropertyRules(
        ContentTypeDefinition contentType,
        HashSet<string> allowedProperties,
        HashSet<string> excludedProperties
    )
    {
        // Add top-level properties
        var propertyNames = contentType.Properties.Select(prop => prop.Name);
        if (contentType.MemberSelection == MemberSelection.ExcludeOnly)
        {
            excludedProperties.UnionWith(propertyNames);
        }
        else
        {
            allowedProperties.UnionWith(propertyNames);
        }

        // Add object rules
        var objectNames = contentType.Objects.Select(obj => obj.Name);
        if (contentType.MemberSelection == MemberSelection.ExcludeOnly)
        {
            excludedProperties.UnionWith(objectNames);
        }
        else
        {
            allowedProperties.UnionWith(objectNames);
        }

        // Add collection rules
        var collectionNames = contentType.Collections.Select(coll => coll.Name);
        if (contentType.MemberSelection == MemberSelection.ExcludeOnly)
        {
            excludedProperties.UnionWith(collectionNames);
        }
        else
        {
            allowedProperties.UnionWith(collectionNames);
        }

        // Add extension rules (extensions are typically under _ext)
        if (contentType.Extensions.Count > 0)
        {
            allowedProperties.Add("_ext");
        }
    }

    /// <summary>
    /// Determines if a property is required in readable schemas.
    /// Readable schemas MUST include metadata fields and server-generated identifiers.
    /// </summary>
    private static bool IsReadableRequiredProperty(
        string propertyName,
        ContentTypeDefinition contentType,
        IReadOnlySet<string>? identityMembers
    )
    {
        return ServerGeneratedFieldNames.Contains(propertyName)
            || IsAlwaysIncludedProperty(propertyName, contentType, identityMembers);
    }

    /// <summary>
    /// Determines if a property is an identity field that readable and writable schemas keep
    /// whatever the profile rules: a top-level member of the resource's identity, such as
    /// schoolId on School, which the request and response pipelines also keep; a natural key
    /// field (UniqueId); or a reference. The one reference that is not kept is one an ExcludeOnly
    /// rule lists in an Object element and that lies outside the resource's identity, such as a
    /// required courseReference on CourseOffering; the request and response pipelines exclude it,
    /// so it follows the profile rules here too. Without the resource's identity members, every
    /// UniqueId field and every reference is kept.
    /// </summary>
    private static bool IsAlwaysIncludedProperty(
        string propertyName,
        ContentTypeDefinition contentType,
        IReadOnlySet<string>? identityMembers
    )
    {
        if (identityMembers is not null && identityMembers.Contains(propertyName))
        {
            return true;
        }

        if (propertyName.EndsWith(ReferenceSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return !IsListedNonIdentityReferenceObject(propertyName, contentType, identityMembers);
        }

        return propertyName.EndsWith(UniqueIdSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines if an ExcludeOnly rule lists a reference in an Object element and the reference
    /// is not one of the resource's top-level identity members.
    /// </summary>
    private static bool IsListedNonIdentityReferenceObject(
        string propertyName,
        ContentTypeDefinition contentType,
        IReadOnlySet<string>? identityMembers
    )
    {
        return identityMembers is not null
            && contentType.MemberSelection == MemberSelection.ExcludeOnly
            && contentType.Objects.Any(objectRule =>
                string.Equals(objectRule.Name, propertyName, StringComparison.OrdinalIgnoreCase)
            )
            && !identityMembers.Contains(propertyName);
    }

    /// <summary>
    /// Reads the top-level members of each resource's identity from the identityJsonPaths of
    /// the ApiSchema, keyed by the lowercase endpoint name of the resource's project and the
    /// lowercase resource name that profile schema creation uses. For example, the core
    /// CourseOffering's identity paths <c>$.localCourseCode</c> and
    /// <c>$.schoolReference.schoolId</c> give <c>localCourseCode</c> and <c>schoolReference</c>
    /// under <c>("ed-fi", "courseoffering")</c>. A resource name that more than one project defines
    /// has an entry for each project. Resource extensions are skipped: their members are part of
    /// the extended resource's paths and schemas.
    /// </summary>
    internal static IReadOnlyDictionary<
        (string ProjectEndpointName, string ResourceName),
        IReadOnlySet<string>
    > CollectResourceIdentityMembers(ApiSchemaDocumentNodes apiSchemaNodes, ILogger logger)
    {
        var membersByResource =
            new Dictionary<(string ProjectEndpointName, string ResourceName), IReadOnlySet<string>>();

        foreach (
            ProjectSchema projectSchema in new ApiSchemaDocuments(
                apiSchemaNodes,
                logger
            ).GetAllProjectSchemas()
        )
        {
            foreach (JsonNode resourceSchemaNode in projectSchema.GetAllResourceSchemaNodes())
            {
                ResourceSchema resourceSchema = new(resourceSchemaNode);
                if (resourceSchema.IsResourceExtension)
                {
                    continue;
                }

                membersByResource[
                    (
                        projectSchema.ProjectEndpointName.Value.ToLowerInvariant(),
                        resourceSchema.ResourceName.Value.ToLowerInvariant()
                    )
                ] = resourceSchema
                    .IdentityJsonPaths.Select(path => TopLevelMemberName(path.Value))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        return membersByResource;
    }

    /// <summary>
    /// Returns the top-level member that an identity JsonPath starts from, such as
    /// <c>schoolReference</c> for <c>$.schoolReference.schoolId</c>.
    /// </summary>
    private static string TopLevelMemberName(string identityJsonPath)
    {
        string member = identityJsonPath.StartsWith("$.", StringComparison.Ordinal)
            ? identityJsonPath[2..]
            : identityJsonPath;
        int end = member.IndexOfAny(['.', '[']);
        return end >= 0 ? member[..end] : member;
    }

    /// <summary>
    /// Updates the required array to remove properties that have been filtered out.
    /// </summary>
    private static void UpdateRequiredArray(JsonObject schemaObject, List<string> removedProperties)
    {
        if (schemaObject["required"] is not JsonArray requiredArray || removedProperties.Count == 0)
        {
            return;
        }

        var removedSet = removedProperties.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var indicesToRemove = new List<int>();

        for (int i = 0; i < requiredArray.Count; i++)
        {
            string? requiredProp = requiredArray[i]?.GetValue<string>();
            if (requiredProp is not null && removedSet.Contains(requiredProp))
            {
                indicesToRemove.Add(i);
            }
        }

        // Remove in reverse order to maintain correct indices
        for (int i = indicesToRemove.Count - 1; i >= 0; i--)
        {
            requiredArray.RemoveAt(indicesToRemove[i]);
        }
    }

    /// <summary>
    /// Removes tags that are not referenced by any remaining paths.
    /// </summary>
    private static void RemoveUnusedTags(JsonNode specification)
    {
        if (specification["tags"] is not JsonArray tags || specification["paths"] is not JsonObject paths)
        {
            return;
        }

        // Collect all tag names used in paths
        var usedTagNames = new HashSet<string>();

        foreach ((string _, JsonNode? pathValue) in paths)
        {
            if (pathValue is not JsonObject pathObject)
            {
                continue;
            }

            foreach ((string _, JsonNode? operationValue) in pathObject)
            {
                if (operationValue is JsonObject operation && operation["tags"] is JsonArray operationTags)
                {
                    foreach (JsonNode? tagNode in operationTags)
                    {
                        string? tagName = tagNode?.GetValue<string>();
                        if (tagName is not null)
                        {
                            usedTagNames.Add(tagName);
                        }
                    }
                }
            }
        }

        // Remove tags that are not used
        var indicesToRemove = new List<int>();
        for (int i = 0; i < tags.Count; i++)
        {
            if (tags[i] is JsonObject tagObject)
            {
                string? tagName = tagObject["name"]?.GetValue<string>();
                if (tagName is not null && !usedTagNames.Contains(tagName))
                {
                    indicesToRemove.Add(i);
                }
            }
        }

        // Remove in reverse order
        for (int i = indicesToRemove.Count - 1; i >= 0; i--)
        {
            tags.RemoveAt(indicesToRemove[i]);
        }
    }
}
