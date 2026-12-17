// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace ProfileSpike.Corpus;

/// <summary>
/// Emits a core and an extension ApiSchema document from resource shapes. Every section that must
/// agree with another (documentPathsMapping, identityJsonPaths, jsonSchemaForInsert and
/// arrayUniquenessConstraints) is derived from the same tree walk. The shapes follow the
/// conventions of the hand-written fixtures and of the Data Standard 5.2 ApiSchema, and every
/// default the integration harness would otherwise add is written explicitly, so the corpus needs
/// no harness-side materialization.
/// </summary>
public static class SchemaEmitter
{
    public const string CoreProjectName = "Ed-Fi";
    public const string CoreProjectEndpoint = "ed-fi";
    public const string ExtensionProjectName = "Spike";
    public const string ExtensionProjectEndpoint = ExtensionNode.ProjectKey;
    public const string TargetResourceName = "Target";
    public const string TargetEndpoint = "targets";
    public const string DescriptorNamespacePrefix = "uri://spike.ed-fi.org/";

    public static readonly IReadOnlyList<string> DescriptorResources =
    [
        "KindDescriptor",
        "CategoryDescriptor",
    ];

    private const int ScalarMaxLength = 60;
    private const int DescriptorMaxLength = 306;

    public static string DescriptorEndpoint(string descriptorResource) =>
        char.ToLowerInvariant(descriptorResource[0]) + descriptorResource[1..] + "s";

    public static string DescriptorUri(string descriptorResource, string code) =>
        $"{DescriptorNamespacePrefix}{descriptorResource}#{code}";

    public static (JsonObject Core, JsonObject Extension) Emit(IReadOnlyList<ResourceShape> shapes)
    {
        var coreResources = new JsonObject { [TargetEndpoint] = TargetResourceSchema() };
        foreach (string descriptor in DescriptorResources)
        {
            coreResources[DescriptorEndpoint(descriptor)] = DescriptorResourceSchema(descriptor);
        }

        var extensionResources = new JsonObject();

        foreach (ResourceShape shape in shapes)
        {
            coreResources[shape.EndpointName] = CoreResourceSchema(shape);
            if (ContainsExtension(shape.Members))
            {
                extensionResources[shape.EndpointName] = ExtensionResourceSchema(shape);
            }
        }

        return (
            ProjectDocument(CoreProjectName, CoreProjectEndpoint, isExtension: false, coreResources),
            ProjectDocument(
                ExtensionProjectName,
                ExtensionProjectEndpoint,
                isExtension: true,
                extensionResources
            )
        );
    }

    private static JsonObject ProjectDocument(
        string projectName,
        string endpointName,
        bool isExtension,
        JsonObject resourceSchemas
    )
    {
        // Endpoint routing reads these maps; resource extensions have no endpoint of their own.
        var resourceNameMapping = new JsonObject();
        var endpointMapping = new JsonObject();
        foreach ((string endpoint, JsonNode? resource) in resourceSchemas)
        {
            if (resource!["isResourceExtension"]!.GetValue<bool>())
            {
                continue;
            }
            resourceNameMapping[resource["resourceName"]!.GetValue<string>()] = endpoint;
            endpointMapping[endpoint.ToLowerInvariant()] = endpoint;
        }

        var projectSchema = new JsonObject
        {
            ["projectName"] = projectName,
            ["projectEndpointName"] = endpointName,
            ["projectVersion"] = "1.0.0",
            ["isExtensionProject"] = isExtension,
            ["description"] = string.Empty,
            ["abstractResources"] = new JsonObject(),
            ["resourceNameMapping"] = resourceNameMapping,
            ["caseInsensitiveEndpointNameMapping"] = endpointMapping,
            ["educationOrganizationHierarchy"] = new JsonObject(),
            ["educationOrganizationTypes"] = new JsonArray(),
            ["domains"] = new JsonArray(),
            ["resourceSchemas"] = resourceSchemas,
        };

        if (!isExtension)
        {
            projectSchema["openApiBaseDocuments"] = new JsonObject
            {
                ["resources"] = OpenApiBaseDocument(),
                ["descriptors"] = OpenApiBaseDocument(),
            };
        }

        return new JsonObject { ["apiSchemaVersion"] = "1.0.0", ["projectSchema"] = projectSchema };
    }

    private static JsonObject OpenApiBaseDocument()
    {
        var parameters = new JsonObject();
        foreach (
            (string key, string name) in new[]
            {
                ("limit", "limit"),
                ("pageToken", "pageToken"),
                ("pageSize", "pageSize"),
                ("numberOfPartitions", "number"),
            }
        )
        {
            parameters[key] = new JsonObject
            {
                ["name"] = name,
                ["in"] = "query",
                ["schema"] = new JsonObject(),
            };
        }

        return new JsonObject
        {
            ["paths"] = new JsonObject(),
            ["components"] = new JsonObject { ["schemas"] = new JsonObject(), ["parameters"] = parameters },
        };
    }

    private static JsonObject ResourceSchemaBase(
        string resourceName,
        bool isDescriptor,
        bool isResourceExtension,
        JsonObject documentPathsMapping,
        JsonArray identityJsonPaths,
        JsonArray arrayUniquenessConstraints,
        JsonObject jsonSchemaForInsert
    ) =>
        new()
        {
            ["resourceName"] = resourceName,
            ["isDescriptor"] = isDescriptor,
            ["isResourceExtension"] = isResourceExtension,
            ["isSubclass"] = false,
            ["isSchoolYearEnumeration"] = false,
            ["allowIdentityUpdates"] = false,
            ["documentPathsMapping"] = documentPathsMapping,
            ["identityJsonPaths"] = identityJsonPaths,
            ["arrayUniquenessConstraints"] = arrayUniquenessConstraints,
            ["equalityConstraints"] = new JsonArray(),
            ["decimalPropertyValidationInfos"] = new JsonArray(),
            ["booleanJsonPaths"] = new JsonArray(),
            ["numericJsonPaths"] = new JsonArray(),
            ["dateJsonPaths"] = new JsonArray(),
            ["dateTimeJsonPaths"] = new JsonArray(),
            ["authorizationPathways"] = new JsonArray(),
            ["queryFieldMapping"] = new JsonObject(),
            ["securableElements"] = new JsonObject
            {
                ["Namespace"] = new JsonArray(),
                ["EducationOrganization"] = new JsonArray(),
                ["Student"] = new JsonArray(),
                ["Contact"] = new JsonArray(),
                ["Staff"] = new JsonArray(),
            },
            ["jsonSchemaForInsert"] = jsonSchemaForInsert,
        };

    private static JsonObject StringSchema(int maxLength, int? minLength = null)
    {
        var schema = new JsonObject { ["type"] = "string", ["maxLength"] = maxLength };
        if (minLength is { } min)
        {
            schema["minLength"] = min;
        }
        return schema;
    }

    private static JsonObject ScalarMapping(string path, bool isPartOfIdentity, bool isRequired) =>
        new()
        {
            ["isReference"] = false,
            ["isPartOfIdentity"] = isPartOfIdentity,
            ["isRequired"] = isRequired,
            ["path"] = path,
            ["type"] = "string",
        };

    private static JsonObject TargetResourceSchema()
    {
        string identity = ReferenceNode.TargetIdentityName;
        return ResourceSchemaBase(
            TargetResourceName,
            isDescriptor: false,
            isResourceExtension: false,
            new JsonObject
            {
                ["TargetCode"] = ScalarMapping($"$.{identity}", isPartOfIdentity: true, isRequired: true),
            },
            new JsonArray($"$.{identity}"),
            new JsonArray(),
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    [identity] = StringSchema(ScalarMaxLength),
                    ["targetName"] = StringSchema(ScalarMaxLength),
                },
                ["required"] = new JsonArray(identity),
            }
        );
    }

    private static JsonObject DescriptorResourceSchema(string descriptorResource) =>
        ResourceSchemaBase(
            descriptorResource,
            isDescriptor: true,
            isResourceExtension: false,
            new JsonObject
            {
                ["Namespace"] = ScalarMapping("$.namespace", isPartOfIdentity: true, isRequired: true),
                ["CodeValue"] = ScalarMapping("$.codeValue", isPartOfIdentity: true, isRequired: true),
                ["ShortDescription"] = ScalarMapping(
                    "$.shortDescription",
                    isPartOfIdentity: false,
                    isRequired: true
                ),
                ["Description"] = ScalarMapping("$.description", isPartOfIdentity: false, isRequired: false),
            },
            new JsonArray("$.namespace", "$.codeValue"),
            new JsonArray(),
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["namespace"] = StringSchema(255, 1),
                    ["codeValue"] = StringSchema(50, 1),
                    ["shortDescription"] = StringSchema(75, 1),
                    ["description"] = StringSchema(1024),
                },
                ["required"] = new JsonArray("namespace", "codeValue", "shortDescription"),
            }
        );

    private static JsonObject CoreResourceSchema(ResourceShape shape)
    {
        var mapping = new JsonObject
        {
            ["DocumentKey"] = ScalarMapping(
                $"$.{ResourceShape.IdentityName}",
                isPartOfIdentity: true,
                isRequired: true
            ),
        };
        var constraints = new JsonArray();
        var walker = new MappingWalker(mapping, constraints, insideExtension: false);
        walker.Walk(shape.Members, "$", nearestCollection: null);

        JsonObject properties = CoreProperties(shape.Members);
        properties[ResourceShape.IdentityName] = StringSchema(ScalarMaxLength);
        properties[ResourceShape.MarkerName] = StringSchema(ScalarMaxLength);

        return ResourceSchemaBase(
            shape.ResourceName,
            isDescriptor: false,
            isResourceExtension: false,
            mapping,
            new JsonArray($"$.{ResourceShape.IdentityName}"),
            constraints,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(ResourceShape.IdentityName),
            }
        );
    }

    private static JsonObject ExtensionResourceSchema(ResourceShape shape)
    {
        var mapping = new JsonObject();
        var constraints = new JsonArray();
        var walker = new MappingWalker(mapping, constraints, insideExtension: true);
        walker.Walk(shape.Members, "$", nearestCollection: null);

        var overrides = new JsonArray();
        JsonObject schema = ResourceSchemaBase(
            shape.ResourceName,
            isDescriptor: false,
            isResourceExtension: true,
            mapping,
            new JsonArray(),
            constraints,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = ExtensionProperties(shape.Members, "$.properties", overrides)!,
            }
        );
        if (overrides.Count > 0)
        {
            schema["commonExtensionOverrides"] = overrides;
        }
        return schema;
    }

    private static bool ContainsExtension(IReadOnlyList<ShapeNode> members) =>
        members.Any(member =>
            member switch
            {
                ExtensionNode => true,
                ObjectNode objectNode => ContainsExtension(objectNode.Members),
                CollectionNode collection => ContainsExtension(collection.Members),
                _ => false,
            }
        );

    /// <summary>The core project's JSON schema for a member list: everything outside extensions.</summary>
    private static JsonObject CoreProperties(IReadOnlyList<ShapeNode> members)
    {
        var properties = new JsonObject();
        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ExtensionNode:
                    break;
                case ObjectNode objectNode:
                    properties[member.Name] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = CoreProperties(objectNode.Members),
                    };
                    break;
                case CollectionNode collection:
                    properties[member.Name] = ArraySchema(
                        CoreProperties(collection.Members),
                        collection.KeyNames
                    );
                    break;
                default:
                    properties[member.Name] = LeafSchema(member);
                    break;
            }
        }
        return properties;
    }

    /// <summary>
    /// The extension project's JSON schema for a member list: the path from the scope down to each
    /// extension site, then the extension members in full. Null when no extension is below. An
    /// extension inside a core collection item is also declared as a common extension override at
    /// that item, which is how MetaEd emits the Sample address extension: the core collection key is
    /// then an expected duplicate when Core merges the extension into the core schema.
    /// </summary>
    private static JsonObject? ExtensionProperties(
        IReadOnlyList<ShapeNode> members,
        string location,
        JsonArray overrides
    )
    {
        var properties = new JsonObject();
        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ExtensionNode extension:
                    properties["_ext"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = ExtensionFragment(extension),
                    };
                    break;
                case ObjectNode objectNode
                    when ExtensionProperties(
                        objectNode.Members,
                        $"{location}.{member.Name}.properties",
                        overrides
                    )
                        is { } nested:
                    properties[member.Name] = new JsonObject { ["type"] = "object", ["properties"] = nested };
                    break;
                case CollectionNode collection
                    when ExtensionProperties(
                        collection.Members,
                        $"{location}.{member.Name}.items.properties",
                        overrides
                    )
                        is { } nested:
                    properties[member.Name] = ArraySchema(nested, []);
                    if (collection.Members.OfType<ExtensionNode>().FirstOrDefault() is { } itemExtension)
                    {
                        overrides.Add(
                            new JsonObject
                            {
                                ["insertionLocations"] = new JsonArray($"{location}.{member.Name}.items"),
                                ["projectEndpointName"] = ExtensionProjectEndpoint,
                                ["schemaFragment"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = ExtensionFragment(itemExtension),
                                },
                            }
                        );
                    }
                    break;
            }
        }
        return properties.Count == 0 ? null : properties;
    }

    private static JsonObject ExtensionFragment(ExtensionNode extension) =>
        new()
        {
            [ExtensionNode.ProjectKey] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = FullProperties(extension.Members),
            },
        };

    /// <summary>The JSON schema for members that all belong to one project, extensions included.</summary>
    private static JsonObject FullProperties(IReadOnlyList<ShapeNode> members)
    {
        var properties = new JsonObject();
        foreach (ShapeNode member in members)
        {
            properties[member.Name] = member switch
            {
                ObjectNode objectNode => new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = FullProperties(objectNode.Members),
                },
                CollectionNode collection => ArraySchema(
                    FullProperties(collection.Members),
                    collection.KeyNames
                ),
                ExtensionNode => throw new InvalidOperationException("Nested extensions are not generated."),
                _ => LeafSchema(member),
            };
        }
        return properties;
    }

    private static JsonObject ArraySchema(JsonObject itemProperties, IReadOnlyList<string> required)
    {
        var item = new JsonObject { ["type"] = "object", ["properties"] = itemProperties };
        if (required.Count > 0)
        {
            item["required"] = new JsonArray([.. required.Select(name => (JsonNode)JsonValue.Create(name))]);
        }
        return new JsonObject { ["type"] = "array", ["items"] = item };
    }

    private static JsonObject LeafSchema(ShapeNode member) =>
        member switch
        {
            ScalarNode => StringSchema(ScalarMaxLength),
            DescriptorNode => StringSchema(DescriptorMaxLength),
            ReferenceNode => new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    [ReferenceNode.TargetIdentityName] = StringSchema(ScalarMaxLength),
                },
                ["required"] = new JsonArray(ReferenceNode.TargetIdentityName),
            },
            _ => throw new InvalidOperationException($"Not a leaf: {member}"),
        };

    /// <summary>
    /// Writes documentPathsMapping entries for references and descriptors, and the
    /// arrayUniquenessConstraints of each collection, for either the core project (outside
    /// extensions) or the extension project (inside them). A collection's constraint is top-level
    /// when no collection of the same project encloses it, and nested otherwise, as in the
    /// hand-written aligned-extension fixture and in Data Standard 5.2.
    /// </summary>
    private sealed class MappingWalker(JsonObject mapping, JsonArray constraints, bool insideExtension)
    {
        private readonly Dictionary<string, JsonObject> _constraintByItemPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<string>> _keyPathsByItemPath = new(
            StringComparer.Ordinal
        );
        private readonly Dictionary<string, string?> _parentByItemPath = new(StringComparer.Ordinal);

        public void Walk(IReadOnlyList<ShapeNode> members, string scopePath, string? nearestCollection) =>
            Walk(members, scopePath, nearestCollection, inExtension: false, keyNames: []);

        private void Walk(
            IReadOnlyList<ShapeNode> members,
            string scopePath,
            string? nearestCollection,
            bool inExtension,
            IReadOnlyList<string> keyNames
        )
        {
            bool emitsHere = inExtension == insideExtension;
            foreach (ShapeNode member in members)
            {
                string memberPath = $"{scopePath}.{member.Name}";
                switch (member)
                {
                    case ExtensionNode extension:
                        Walk(
                            extension.Members,
                            $"{scopePath}._ext.{ExtensionNode.ProjectKey}",
                            nearestCollection,
                            inExtension: true,
                            keyNames: []
                        );
                        break;
                    case ObjectNode objectNode:
                        Walk(objectNode.Members, memberPath, nearestCollection, inExtension, []);
                        break;
                    case CollectionNode collection:
                    {
                        string itemPath = $"{memberPath}[*]";
                        _keyPathsByItemPath[itemPath] =
                        [
                            .. collection.KeyNames.Select(key => $"{itemPath}.{KeyPath(collection, key)}"),
                        ];
                        _parentByItemPath[itemPath] = nearestCollection;
                        if (emitsHere)
                        {
                            AddConstraint(itemPath, nearestCollection);
                        }
                        Walk(collection.Members, itemPath, itemPath, inExtension, collection.KeyNames);
                        break;
                    }
                    case DescriptorNode descriptor when emitsHere:
                        mapping[MappingKey(memberPath)] = new JsonObject
                        {
                            ["isReference"] = true,
                            ["isDescriptor"] = true,
                            ["isPartOfIdentity"] = keyNames.Contains(member.Name),
                            ["isRequired"] = keyNames.Contains(member.Name),
                            ["path"] = memberPath,
                            ["projectName"] = CoreProjectName,
                            ["resourceName"] = descriptor.DescriptorResource,
                            ["type"] = "string",
                        };
                        break;
                    case ReferenceNode when emitsHere:
                        mapping[MappingKey(memberPath)] = new JsonObject
                        {
                            ["isReference"] = true,
                            ["isDescriptor"] = false,
                            ["isPartOfIdentity"] = keyNames.Contains(member.Name),
                            ["isRequired"] = keyNames.Contains(member.Name),
                            ["projectName"] = CoreProjectName,
                            ["resourceName"] = TargetResourceName,
                            ["referenceJsonPaths"] = new JsonArray(
                                new JsonObject
                                {
                                    ["identityJsonPath"] = $"$.{ReferenceNode.TargetIdentityName}",
                                    ["referenceJsonPath"] =
                                        $"{memberPath}.{ReferenceNode.TargetIdentityName}",
                                    ["type"] = "string",
                                }
                            ),
                        };
                        break;
                }
            }
        }

        /// <summary>
        /// A collection with no enclosing collection gets a top-level constraint. A nested collection
        /// is added to its outermost ancestor's constraint, with its key paths relative to its parent
        /// item. When the ancestor belongs to the other project (an extension collection under a core
        /// item), the ancestor's key is repeated in this project, as the Sample extension does for
        /// the address extension's collections.
        /// </summary>
        private JsonObject ConstraintFor(string itemPath)
        {
            if (_constraintByItemPath.TryGetValue(itemPath, out JsonObject? existing))
            {
                return existing;
            }

            string? parent = _parentByItemPath[itemPath];
            if (parent is null)
            {
                var constraint = new JsonObject
                {
                    ["paths"] = new JsonArray([
                        .. _keyPathsByItemPath[itemPath].Select(path => (JsonNode)JsonValue.Create(path)),
                    ]),
                    ["nestedConstraints"] = new JsonArray(),
                };
                constraints.Add(constraint);
                _constraintByItemPath[itemPath] = constraint;
                return constraint;
            }

            JsonObject root = ConstraintFor(parent);
            AddNested(root, itemPath, parent);
            _constraintByItemPath[itemPath] = root;
            return root;
        }

        private void AddConstraint(string itemPath, string? nearestCollection)
        {
            if (nearestCollection is null)
            {
                ConstraintFor(itemPath);
                return;
            }

            JsonObject root = ConstraintFor(nearestCollection);
            AddNested(root, itemPath, nearestCollection);
            _constraintByItemPath[itemPath] = root;
        }

        private void AddNested(JsonObject root, string itemPath, string parentItemPath) =>
            root["nestedConstraints"]!
                .AsArray()
                .Add(
                    new JsonObject
                    {
                        ["basePath"] = parentItemPath,
                        ["paths"] = new JsonArray([
                            .. _keyPathsByItemPath[itemPath]
                                .Select(path =>
                                    (JsonNode)JsonValue.Create("$" + path[parentItemPath.Length..])
                                ),
                        ]),
                    }
                );

        private static string KeyPath(CollectionNode collection, string keyName) =>
            collection.Members.Single(member => member.Name == keyName) is ReferenceNode
                ? $"{keyName}.{ReferenceNode.TargetIdentityName}"
                : keyName;

        private string MappingKey(string memberPath)
        {
            string key = string.Join(
                ".",
                memberPath
                    .Replace("[*]", string.Empty, StringComparison.Ordinal)
                    .Split('.')
                    .Where(segment => segment is not "$" and not "_ext")
                    .Select(segment => char.ToUpperInvariant(segment[0]) + segment[1..])
            );
            string candidate = key;
            for (int suffix = 2; mapping.ContainsKey(candidate); suffix++)
            {
                candidate = $"{key}{suffix}";
            }
            return candidate;
        }
    }
}
