// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Discovers all JSON scope paths from a <see cref="ContentTypeDefinition"/> tree that
/// are not already present in a given set of known scopes. Used to find inlined (non-table-backed)
/// scopes that the profile tree defines but the relational plan does not assign a table to.
/// </summary>
/// <remarks>
/// A rule counts only when the resource schema declares its member as the rule's kind: an
/// <c>&lt;Object&gt;</c> rule must name an object, a <c>&lt;Collection&gt;</c> rule an array of
/// objects, and an <c>&lt;Extension&gt;</c> rule an extension the schema declares. A rule whose
/// member is missing or of another kind defines no scope, and neither do the rules below it, so the profile is applied as if the
/// element were absent (see <see cref="ProfileExcludedRequestMembers"/>).
/// </remarks>
internal static class ContentTypeScopeDiscovery
{
    private const string ExtensionPropertyName = "_ext";

    /// <summary>
    /// Walks the content type tree and returns scope paths (with their kinds) that are
    /// not already in <paramref name="knownScopes"/>.
    /// </summary>
    /// <param name="contentType">The content type whose rules are walked.</param>
    /// <param name="knownScopes">The table-backed scopes, which are not returned.</param>
    /// <param name="insertSchema">The resource's insert schema, which decides whether each rule
    /// names a member of its own kind.</param>
    public static IReadOnlyList<(string JsonScope, ScopeKind Kind)> DiscoverInlinedScopes(
        ContentTypeDefinition contentType,
        IReadOnlySet<string> knownScopes,
        JsonNode insertSchema
    )
    {
        List<(string JsonScope, ScopeKind Kind)> discovered = [];
        WalkObjects("$", insertSchema, contentType.Objects, knownScopes, discovered);
        WalkCollections("$", insertSchema, contentType.Collections, knownScopes, discovered);
        WalkExtensions("$", insertSchema, contentType.Extensions, knownScopes, discovered);
        return discovered;
    }

    private static void WalkObjects(
        string parentScope,
        JsonNode parentSchema,
        IReadOnlyList<ObjectRule>? objects,
        IReadOnlySet<string> knownScopes,
        List<(string JsonScope, ScopeKind Kind)> discovered
    )
    {
        if (objects is null)
        {
            return;
        }

        foreach (var obj in objects)
        {
            if (ObjectMember(parentSchema["properties"], obj.Name) is not JsonObject objectSchema)
            {
                continue;
            }

            var scope = $"{parentScope}.{obj.Name}";
            if (!knownScopes.Contains(scope))
            {
                discovered.Add((scope, ScopeKind.NonCollection));
            }

            WalkObjects(scope, objectSchema, obj.NestedObjects, knownScopes, discovered);
            WalkCollections(scope, objectSchema, obj.Collections, knownScopes, discovered);
            WalkExtensions(scope, objectSchema, obj.Extensions, knownScopes, discovered);
        }
    }

    private static void WalkCollections(
        string parentScope,
        JsonNode parentSchema,
        IReadOnlyList<CollectionRule>? collections,
        IReadOnlySet<string> knownScopes,
        List<(string JsonScope, ScopeKind Kind)> discovered
    )
    {
        if (collections is null)
        {
            return;
        }

        foreach (var coll in collections)
        {
            if (
                parentSchema["properties"]?[coll.Name] is not JsonObject collectionSchema
                || !IsOfType(collectionSchema, "array")
                || collectionSchema["items"] is not JsonObject itemSchema
            )
            {
                continue;
            }

            var scope = $"{parentScope}.{coll.Name}[*]";
            if (!knownScopes.Contains(scope))
            {
                discovered.Add((scope, ScopeKind.Collection));
            }

            WalkObjects(scope, itemSchema, coll.NestedObjects, knownScopes, discovered);
            WalkCollections(scope, itemSchema, coll.NestedCollections, knownScopes, discovered);
            WalkExtensions(scope, itemSchema, coll.Extensions, knownScopes, discovered);
        }
    }

    private static void WalkExtensions(
        string parentScope,
        JsonNode parentSchema,
        IReadOnlyList<ExtensionRule>? extensions,
        IReadOnlySet<string> knownScopes,
        List<(string JsonScope, ScopeKind Kind)> discovered
    )
    {
        if (extensions is null)
        {
            return;
        }

        JsonNode? extensionProperties = parentSchema["properties"]?[ExtensionPropertyName]?["properties"];
        foreach (var ext in extensions)
        {
            if (extensionProperties?[ext.Name] is not JsonObject extensionSchema)
            {
                continue;
            }

            var scope = $"{parentScope}.{ExtensionPropertyName}.{ext.Name}";
            if (!knownScopes.Contains(scope))
            {
                discovered.Add((scope, ScopeKind.NonCollection));
            }

            WalkObjects(scope, extensionSchema, ext.Objects, knownScopes, discovered);
            WalkCollections(scope, extensionSchema, ext.Collections, knownScopes, discovered);
        }
    }

    /// <summary>
    /// Returns the schema of the named member when it is an object, otherwise null.
    /// </summary>
    private static JsonObject? ObjectMember(JsonNode? properties, string name) =>
        properties?[name] is JsonObject memberSchema && IsOfType(memberSchema, "object")
            ? memberSchema
            : null;

    private static bool IsOfType(JsonObject schema, string type) =>
        schema["type"] is JsonValue value && value.TryGetValue(out string? actual) && actual == type;
}
