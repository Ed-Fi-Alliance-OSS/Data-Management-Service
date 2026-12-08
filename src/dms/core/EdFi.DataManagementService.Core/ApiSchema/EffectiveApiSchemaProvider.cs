// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema.Helpers;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Utilities;
using EdFi.DataManagementService.Core.Validation;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.ApiSchema;

/// <summary>
/// Provides the effective (merged) API schema documents built at startup.
/// This service builds the merged schema view once during initialization and
/// caches it for the lifetime of the application.
/// </summary>
internal class EffectiveApiSchemaProvider : IEffectiveApiSchemaProvider
{
    private const string JsonSchemaForInsertProperties = "$.jsonSchemaForInsert.properties";

    private readonly ILogger _logger;
    private readonly ICompiledSchemaCache _compiledSchemaCache;
    private readonly object _initLock = new();

    private ApiSchemaDocuments? _documents;
    private FrozenDictionary<(ProjectName, ResourceName), SchemaNameLookup> _schemaNameLookups =
        FrozenDictionary<(ProjectName, ResourceName), SchemaNameLookup>.Empty;
    private volatile bool _isInitialized;

    public EffectiveApiSchemaProvider(
        ILogger<EffectiveApiSchemaProvider> logger,
        ICompiledSchemaCache compiledSchemaCache
    )
    {
        _logger = logger;
        _compiledSchemaCache = compiledSchemaCache;
    }

    /// <inheritdoc />
    public ApiSchemaDocuments Documents
    {
        get
        {
            EnsureInitialized();
            return _documents!;
        }
    }

    /// <inheritdoc />
    public bool IsInitialized => _isInitialized;

    /// <inheritdoc />
    public SchemaNameLookup GetSchemaNameLookup(ProjectName projectName, ResourceName resourceName)
    {
        EnsureInitialized();
        return _schemaNameLookups[(projectName, resourceName)];
    }

    /// <summary>
    /// Initializes the effective schema from the provided schema nodes.
    /// This should be called once during application startup.
    /// </summary>
    /// <param name="apiSchemaNodes">The raw schema nodes from the schema provider.</param>
    /// <exception cref="InvalidOperationException">Thrown if already initialized.</exception>
    public void Initialize(ApiSchemaDocumentNodes apiSchemaNodes)
    {
        lock (_initLock)
        {
            if (_isInitialized)
            {
                throw new InvalidOperationException(
                    "EffectiveApiSchemaProvider has already been initialized."
                );
            }

            _logger.LogInformation("Building effective API schema from core and extension schemas");

            // Clone to not mutate the original schema
            var coreApiSchema = apiSchemaNodes.CoreApiSchemaRootNode.DeepClone();

            List<JsonNode> coreResources = coreApiSchema
                .SelectRequiredNodeFromPath("$.projectSchema.resourceSchemas", _logger)
                .SelectNodesFromPropertyValues();

            string[] nodeKeys =
            [
                "$.dateTimeJsonPaths",
                "$.booleanJsonPaths",
                "$.numericJsonPaths",
                "$.documentPathsMapping",
                JsonSchemaForInsertProperties,
                "$.equalityConstraints",
                "$.arrayUniquenessConstraints",
            ];

            int extensionCount = apiSchemaNodes.ExtensionApiSchemaRootNodes.Length;
            _logger.LogInformation(
                "Merging {ExtensionCount} extension schema(s) into core schema",
                extensionCount
            );

            var coreResourceByName = BuildCoreResourceByName(coreResources);

            foreach (JsonNode extension in apiSchemaNodes.ExtensionApiSchemaRootNodes)
            {
                var extensionProjectName = extension
                    .GetRequiredNode("projectSchema")
                    .GetRequiredNode("projectName")
                    .GetValue<string>();
                List<JsonNode> resourceExtensions = extension
                    .SelectRequiredNodeFromPath("$.projectSchema.resourceSchemas", _logger)
                    .SelectNodesFromPropertyValues()
                    .Where(r => r.GetRequiredNode("isResourceExtension").GetValue<bool>())
                    .ToList();

                foreach (var nodeKey in nodeKeys)
                {
                    CopyResourceExtensionNodeToCore(
                        resourceExtensions,
                        coreResourceByName,
                        nodeKey,
                        extensionProjectName,
                        apiSchemaNodes.ExtensionApiSchemaRootNodes
                    );
                }

                ApplyCommonExtensionOverrides(resourceExtensions, coreResourceByName);
            }

            var documents = new ApiSchemaDocuments(
                apiSchemaNodes with
                {
                    CoreApiSchemaRootNode = coreApiSchema,
                },
                _logger
            );
            var schemaNameLookups = BuildSchemaNameLookups(documents);

            _logger.LogInformation("Priming compiled schema cache");
            _compiledSchemaCache.Prime(documents);

            _documents = documents;
            _schemaNameLookups = schemaNameLookups;
            _isInitialized = true;

            _logger.LogInformation("Effective API schema built successfully");
        }
    }

    private static FrozenDictionary<(ProjectName, ResourceName), SchemaNameLookup> BuildSchemaNameLookups(
        ApiSchemaDocuments documents
    )
    {
        Dictionary<(ProjectName, ResourceName), SchemaNameLookup> lookups = [];
        foreach (var project in documents.GetAllProjectSchemas())
        {
            foreach (var node in project.GetAllResourceSchemaNodes())
            {
                var resource = new ResourceSchema(node);
                if (resource.IsResourceExtension)
                {
                    continue; // Already merged into the core resource.
                }

                lookups.Add(
                    (project.ProjectName, resource.ResourceName),
                    SchemaNameLookup.Build(
                        project.ProjectName,
                        resource.ResourceName,
                        resource.JsonSchemaForInsert
                    )
                );
            }
        }

        return lookups.ToFrozenDictionary();
    }

    /// <summary>
    /// Builds a lookup of core resources by name, detecting and throwing on duplicates.
    /// </summary>
    private static Dictionary<string, JsonNode> BuildCoreResourceByName(List<JsonNode> coreResources)
    {
        Dictionary<string, JsonNode> coreResourceByName = [];
        foreach (var coreResource in coreResources)
        {
            var name = coreResource.GetRequiredNode("resourceName").GetValue<string>();
            if (!coreResourceByName.TryAdd(name, coreResource))
            {
                throw new InvalidOperationException(
                    $"Resource '{name}' appears more than once in the core schema. This should not happen since resource names are JSON object keys."
                );
            }
        }

        return coreResourceByName;
    }

    private void EnsureInitialized()
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException(
                "EffectiveApiSchemaProvider has not been initialized. Ensure the startup orchestrator has run."
            );
        }
    }

    /// <summary>
    /// Merges extension resource data into core resources by copying specific nodes identified
    /// by the nodeKey.
    /// </summary>
    private void CopyResourceExtensionNodeToCore(
        List<JsonNode> extensionResources,
        Dictionary<string, JsonNode> coreResourceByName,
        string nodeKey,
        string extensionProjectName,
        JsonNode[] extensionSchemas
    )
    {
        foreach (JsonNode extensionResource in extensionResources)
        {
            var resourceName = extensionResource.GetRequiredNode("resourceName").GetValue<string>();
            if (!coreResourceByName.TryGetValue(resourceName, out var coreResource))
            {
                throw CreateMissingExtensionBaseException(
                    resourceName,
                    extensionProjectName,
                    extensionSchemas
                );
            }

            var sourceExtensionNode = extensionResource.SelectRequiredNodeFromPath(nodeKey, _logger);
            var targetCoreNode = coreResource.SelectRequiredNodeFromPath(nodeKey, _logger);
            var nodeValueKind = targetCoreNode.GetValueKind();

            switch (nodeValueKind)
            {
                case JsonValueKind.Object:
                    var overrideTargetedKeys =
                        nodeKey == JsonSchemaForInsertProperties
                            ? GetOverrideTargetedPropertyKeys(extensionResource)
                            : [];
                    MergeExtensionObjectIntoCore(
                        sourceExtensionNode,
                        targetCoreNode,
                        overrideTargetedKeys,
                        resourceName,
                        nodeKey
                    );
                    break;
                case JsonValueKind.Array:
                    var targetArray = targetCoreNode.AsArray();
                    if (nodeKey == "$.arrayUniquenessConstraints")
                    {
                        MergeArrayUniquenessConstraints(sourceExtensionNode.AsArray(), targetArray);
                    }
                    else
                    {
                        foreach (var sourceItem in sourceExtensionNode.AsArray())
                        {
                            targetArray.Add(sourceItem?.DeepClone());
                        }
                    }
                    break;
                default:
                    throw new InvalidOperationException(
                        $"The value type '{nodeValueKind}' is not supported."
                    );
            }
        }
    }

    private static InvalidOperationException CreateMissingExtensionBaseException(
        string resourceName,
        string extensionProjectName,
        JsonNode[] extensionSchemas
    )
    {
        List<string> candidates = [];

        foreach (var extensionSchema in extensionSchemas)
        {
            var projectSchema = extensionSchema.GetRequiredNode("projectSchema");
            if (!projectSchema.GetRequiredNode("isExtensionProject").GetValue<bool>())
            {
                continue;
            }

            foreach (
                var candidate in projectSchema
                    .GetRequiredNode("resourceSchemas")
                    .SelectNodesFromPropertyValues()
            )
            {
                if (
                    !candidate.GetRequiredNode("isResourceExtension").GetValue<bool>()
                    && string.Equals(
                        candidate.GetRequiredNode("resourceName").GetValue<string>(),
                        resourceName,
                        StringComparison.Ordinal
                    )
                )
                {
                    candidates.Add(
                        $"{projectSchema.GetRequiredNode("projectName").GetValue<string>()}:{resourceName}"
                    );
                }
            }
        }

        var resource = $"{extensionProjectName}:{resourceName}";
        return candidates.Count > 0
            ? new InvalidOperationException(
                $"Resource extension '{resource}' matches standalone extension-project resources: "
                    + $"{string.Join(", ", candidates.OrderBy(name => name, StringComparer.Ordinal))}. "
                    + "Standalone extension-project resources are unsupported as resource-extension bases. "
                    + "Select a core resource as the base."
            )
            : new InvalidOperationException(
                $"Resource extension '{resource}' did not match a concrete base resource."
            );
    }

    /// <summary>
    /// Merges JSON object properties from an extension schema into a core schema object.
    /// </summary>
    private void MergeExtensionObjectIntoCore(
        JsonNode sourceExtensionNode,
        JsonNode targetCoreNode,
        HashSet<string> overrideTargetedKeys,
        string resourceName,
        string nodeKey
    )
    {
        var targetObject = targetCoreNode.AsObject();
        foreach (KeyValuePair<string, JsonNode?> sourceObject in sourceExtensionNode.AsObject())
        {
            // If _ext exists in the target, merge its properties from the source.
            if (
                sourceObject.Key == "_ext"
                && targetObject["_ext"] is JsonObject existingExt
                && sourceObject.Value?.DeepClone() is JsonObject newExt
            )
            {
                MergeExtFragment(existingExt, newExt);
            }
            else if (!targetObject.ContainsKey(sourceObject.Key))
            {
                targetObject.Add(new(sourceObject.Key, sourceObject.Value?.DeepClone()));
            }
            else if (
                nodeKey == JsonSchemaForInsertProperties
                && overrideTargetedKeys.Contains(sourceObject.Key)
            )
            {
                // Duplicate key is expected because it targets a property handled by
                // ApplyCommonExtensionOverrides (e.g., "addresses" when an override inserts
                // _ext at $.properties.addresses.items)
                _logger.LogDebug(
                    "Skipping duplicate key '{Key}' in '{NodeKey}' for resource '{ResourceName}' during extension merge — will be handled by common extension overrides",
                    LoggingSanitizer.SanitizeInternalValueForLogging(sourceObject.Key),
                    LoggingSanitizer.SanitizeInternalValueForLogging(nodeKey),
                    LoggingSanitizer.SanitizeInternalValueForLogging(resourceName)
                );
            }
            else
            {
                throw new InvalidOperationException(
                    $"Duplicate key '{sourceObject.Key}' in '{nodeKey}' for resource '{resourceName}' found during extension merge"
                );
            }
        }
    }

    /// <summary>
    /// Extracts top-level property keys targeted by commonExtensionOverrides insertion
    /// locations. For example, "$.properties.addresses.items" targets the "addresses" key.
    /// Only these keys are allowed as duplicates in jsonSchemaForInsert.properties.
    /// </summary>
    private static HashSet<string> GetOverrideTargetedPropertyKeys(JsonNode extensionResource)
    {
        var result = new HashSet<string>();
        var overrides = extensionResource["commonExtensionOverrides"]?.AsArray();
        if (overrides is null || overrides.Count == 0)
        {
            return result;
        }

        const string Prefix = "$.properties.";
        foreach (var overrideEntry in overrides)
        {
            var locations = overrideEntry?["insertionLocations"]?.AsArray();
            if (locations is null)
            {
                continue;
            }

            foreach (var location in locations)
            {
                var path = location?.GetValue<string>();
                if (path is not null && path.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    var remainder = path[Prefix.Length..];
                    var dotIndex = remainder.IndexOf('.');
                    var key = dotIndex >= 0 ? remainder[..dotIndex] : remainder;
                    if (key.Length > 0)
                    {
                        result.Add(key);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Merges an _ext schema fragment into an existing _ext object, combining properties,
    /// required arrays, and other schema keywords.
    /// </summary>
    private static void MergeExtFragment(JsonObject existingExt, JsonObject newExt)
    {
        // Merge properties
        if (newExt["properties"] is JsonObject newProps)
        {
            if (existingExt["properties"] is JsonObject existingProps)
            {
                foreach (var item in newProps)
                {
                    existingProps[item.Key] = item.Value?.DeepClone();
                }
            }
            else
            {
                existingExt["properties"] = newProps.DeepClone();
            }
        }

        // Merge required arrays
        if (newExt["required"] is JsonArray newRequired)
        {
            if (existingExt["required"] is JsonArray existingRequired)
            {
                var existing = new HashSet<string>(
                    existingRequired.Select(r => r?.GetValue<string>() ?? string.Empty)
                );
                foreach (var req in newRequired)
                {
                    var value = req?.GetValue<string>();
                    if (value is not null && existing.Add(value))
                    {
                        existingRequired.Add(req!.DeepClone());
                    }
                }
            }
            else
            {
                existingExt["required"] = newRequired.DeepClone();
            }
        }

        // Merge additionalProperties (new value wins if present)
        if (newExt.ContainsKey("additionalProperties"))
        {
            existingExt["additionalProperties"] = newExt["additionalProperties"]?.DeepClone();
        }
    }

    /// <summary>
    /// Merges extension arrayUniquenessConstraints into core, combining nestedConstraints
    /// when the top-level paths match rather than creating duplicate entries.
    /// </summary>
    private static void MergeArrayUniquenessConstraints(JsonArray source, JsonArray target)
    {
        // Build an index of existing target constraints by their paths for O(1) lookup
        var targetIndex = new Dictionary<string, JsonNode>();
        foreach (var targetItem in target)
        {
            if (targetItem?["paths"]?.AsArray() is JsonArray paths)
            {
                var key = PathArrayToKey(paths);
                targetIndex.TryAdd(key, targetItem);
            }
        }

        foreach (var sourceItem in source)
        {
            if (sourceItem is null)
            {
                continue;
            }

            // Find a matching core constraint with the same top-level paths
            string? key = null;
            JsonNode? matchingTarget = null;
            if (sourceItem["paths"]?.AsArray() is JsonArray sourcePaths)
            {
                key = PathArrayToKey(sourcePaths);
                targetIndex.TryGetValue(key, out matchingTarget);
            }

            if (matchingTarget is not null)
            {
                // Merge nestedConstraints from extension into the existing core constraint
                var sourceNested = sourceItem["nestedConstraints"]?.AsArray();
                if (sourceNested is not null)
                {
                    var targetNested = matchingTarget["nestedConstraints"]?.AsArray();
                    if (targetNested is null)
                    {
                        matchingTarget.AsObject()["nestedConstraints"] = sourceNested.DeepClone();
                    }
                    else
                    {
                        var existing = new HashSet<string>(
                            targetNested.Select(n => n?.ToJsonString() ?? string.Empty)
                        );
                        foreach (
                            var nestedItem in sourceNested.Where(n =>
                                existing.Add(n?.ToJsonString() ?? string.Empty)
                            )
                        )
                        {
                            targetNested.Add(nestedItem?.DeepClone());
                        }
                    }
                }
            }
            else
            {
                var clone = sourceItem.DeepClone();
                target.Add(clone);
                if (key is not null)
                {
                    targetIndex.TryAdd(key, clone);
                }
            }
        }
    }

    /// <summary>
    /// Creates a stable, order-independent dictionary key from a JSON array of string paths
    /// by sorting and joining the individual string values with a null separator.
    /// </summary>
    private static string PathArrayToKey(JsonArray paths)
    {
        return string.Join(
            '\0',
            paths.Select(p => p?.GetValue<string>() ?? string.Empty).Order(StringComparer.Ordinal)
        );
    }

    /// <summary>
    /// Applies common extension overrides to insert _ext schema fragments into the core
    /// jsonSchemaForInsert at specified insertion locations.
    ///
    /// When an extension project extends a common type (e.g., Sample extends EdFi.Address
    /// used in Contact), the extension schema includes commonExtensionOverrides that specify:
    /// - insertionLocations: JSONPath(s) into the core jsonSchemaForInsert where _ext should be added
    ///   (e.g., $.properties.addresses.items targets the Address items within Contact)
    /// - schemaFragment: the _ext schema to insert (e.g., Address extension fields like complex, onBusRoute)
    /// </summary>
    private void ApplyCommonExtensionOverrides(
        List<JsonNode> extensionResources,
        Dictionary<string, JsonNode> coreResourceByName
    )
    {
        foreach (JsonNode extensionResource in extensionResources)
        {
            var overrides = extensionResource["commonExtensionOverrides"]?.AsArray();
            if (overrides is null || overrides.Count == 0)
            {
                continue;
            }

            var resourceName = extensionResource.GetRequiredNode("resourceName").GetValue<string>();
            if (!coreResourceByName.TryGetValue(resourceName, out var coreResource))
            {
                throw new InvalidOperationException(
                    $"Common extension overrides present for resource '{resourceName}' but no matching core resource found"
                );
            }

            var coreJsonSchemaForInsert = coreResource["jsonSchemaForInsert"];
            if (coreJsonSchemaForInsert is null)
            {
                throw new InvalidOperationException(
                    $"Common extension overrides present for resource '{resourceName}' but core resource has no jsonSchemaForInsert"
                );
            }

            foreach (JsonNode? overrideEntry in overrides)
            {
                if (overrideEntry is null)
                {
                    throw new InvalidOperationException(
                        $"Null override entry found in commonExtensionOverrides for resource '{resourceName}'"
                    );
                }

                var insertionLocations = overrideEntry["insertionLocations"]?.AsArray();
                var schemaFragment = overrideEntry["schemaFragment"];

                if (insertionLocations is null || schemaFragment is null)
                {
                    throw new InvalidOperationException(
                        $"Common extension override for resource '{resourceName}' is missing required insertionLocations or schemaFragment"
                    );
                }

                if (schemaFragment is not JsonObject)
                {
                    throw new InvalidOperationException(
                        $"Common extension override schemaFragment for resource '{resourceName}' must be a JSON object, but was {schemaFragment.GetValueKind()}"
                    );
                }

                foreach (JsonNode? location in insertionLocations)
                {
                    var jsonPath = location?.GetValue<string>();
                    if (string.IsNullOrEmpty(jsonPath))
                    {
                        throw new InvalidOperationException(
                            $"Empty insertion location in commonExtensionOverrides for resource '{resourceName}'"
                        );
                    }

                    // Navigate the JSONPath (e.g., "$.properties.addresses.items")
                    // to find the target node in the core jsonSchemaForInsert
                    var targetNode = coreJsonSchemaForInsert.SelectNodeFromPath(jsonPath, _logger);
                    if (targetNode is null)
                    {
                        throw new InvalidOperationException(
                            $"Common extension override could not be applied: path '{jsonPath}' not found in core jsonSchemaForInsert for resource '{resourceName}'"
                        );
                    }

                    // Insert or merge the _ext property at the target location
                    var targetProperties = targetNode["properties"]?.AsObject();
                    if (targetProperties is null)
                    {
                        throw new InvalidOperationException(
                            $"Target node at '{jsonPath}' for resource '{resourceName}' has no 'properties' object"
                        );
                    }

                    if (
                        targetProperties["_ext"] is JsonObject existingExt
                        && schemaFragment.DeepClone() is JsonObject newFragment
                    )
                    {
                        MergeExtFragment(existingExt, newFragment);
                    }
                    else
                    {
                        targetProperties["_ext"] = schemaFragment.DeepClone();
                    }

                    _logger.LogDebug(
                        "Applied common extension override at '{JsonPath}' for resource '{ResourceName}'",
                        LoggingSanitizer.SanitizeInternalValueForLogging(jsonPath),
                        LoggingSanitizer.SanitizeInternalValueForLogging(resourceName)
                    );
                }
            }
        }
    }
}
