// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Discovers all JSON scope paths from a <see cref="ContentTypeDefinition"/> tree that
/// are not already present in a given set of known scopes. Used to find inlined (non-table-backed)
/// scopes that the profile tree defines but the relational plan does not assign a table to, and
/// the visible objects that no rule names but that hold a table-backed collection.
/// </summary>
/// <remarks>
/// A rule whose member the resource schema declares as another kind defines no scope, and
/// neither do the rules below it: an <c>&lt;Object&gt;</c> rule naming an array or a scalar, or a
/// <c>&lt;Collection&gt;</c> rule naming an object or a scalar. The profile is applied as if the
/// element were absent (see <see cref="ProfileExcludedRequestMembers"/>). A rule whose member the
/// schema does not declare still defines its scope, as do the rules below it.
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
    /// names a member of another kind.</param>
    /// <param name="resourceIdentityJsonPaths">The resource's identity JSON paths, which keep an
    /// object that an ExcludeOnly rule lists visible when it carries identity (see
    /// <see cref="ProfileTreeNavigator"/>). Null or empty means no object carries identity.</param>
    public static IReadOnlyList<(string JsonScope, ScopeKind Kind)> DiscoverInlinedScopes(
        ContentTypeDefinition contentType,
        IReadOnlySet<string> knownScopes,
        JsonNode insertSchema,
        IReadOnlyList<string>? resourceIdentityJsonPaths = null
    )
    {
        List<(string JsonScope, ScopeKind Kind)> discovered = [];
        WalkObjects("$", insertSchema, contentType.Objects, knownScopes, discovered);
        WalkCollections("$", insertSchema, contentType.Collections, knownScopes, discovered);
        WalkExtensions("$", insertSchema, contentType.Extensions, knownScopes, discovered);
        DiscoverVisibleObjectsHoldingCollections(
            contentType,
            knownScopes,
            resourceIdentityJsonPaths,
            discovered
        );
        return discovered;
    }

    /// <summary>
    /// Adds each object that holds a table-backed collection, has no table and is named by no
    /// rule, such as <c>$.contentStandard</c> for <c>$.contentStandard.authors[*]</c>, when the
    /// profile leaves it visible. The collection's immediate parent is then that object, the
    /// scope the backend keys the collection's rows by, and the profile walkers reach the
    /// collection through it. The same applies to an object above a registered scope on the
    /// collection's path, such as <c>$.box</c> above the extension <c>$.box._ext.sample</c> of
    /// <c>$.box._ext.sample.detail.rows[*]</c>: the walkers reach the extension only through it.
    /// An object the profile hides is left out, as are the objects below it, and so is an
    /// object below an ExcludeOnly rule that excludes a property named after the object or one
    /// of its ancestors: the walkers treat an unregistered object as a member of its parent.
    /// </summary>
    private static void DiscoverVisibleObjectsHoldingCollections(
        ContentTypeDefinition contentType,
        IReadOnlySet<string> knownScopes,
        IReadOnlyList<string>? resourceIdentityJsonPaths,
        List<(string JsonScope, ScopeKind Kind)> discovered
    )
    {
        var registered = new HashSet<string>(knownScopes, StringComparer.Ordinal);
        registered.UnionWith(discovered.Select(scope => scope.JsonScope));
        var navigator = new ProfileTreeNavigator(contentType, resourceIdentityJsonPaths);

        foreach (
            string collectionScope in knownScopes
                .Where(scope => scope.EndsWith("[*]", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
        )
        {
            foreach (string objectScope in UnregisteredObjectsAbove(collectionScope, registered))
            {
                if (!IsVisibleObject(navigator, objectScope))
                {
                    break;
                }

                registered.Add(objectScope);
                discovered.Add((objectScope, ScopeKind.NonCollection));
            }
        }
    }

    /// <summary>
    /// Returns the unregistered objects above <paramref name="collectionScope"/>, outermost
    /// first. The walk crosses registered scopes up to the root, stepping over a registered
    /// extension together with its <c>_ext</c> wrapper, so it also returns <c>$.box</c> above
    /// the registered extension of <c>$.box._ext.sample.detail.rows[*]</c>. The walk stops at an
    /// unregistered segment that is not an object property: a collection, the <c>_ext</c>
    /// wrapper or an extension name. It then returns only the objects below the last registered
    /// scope it crossed, or none when it crossed no registered scope.
    /// </summary>
    private static List<string> UnregisteredObjectsAbove(string collectionScope, HashSet<string> registered)
    {
        List<string> objects = [];
        int objectsBelowRegisteredScope = 0;
        string current = ParentPath(collectionScope);
        while (current != "$")
        {
            if (registered.Contains(current))
            {
                objectsBelowRegisteredScope = objects.Count;
                current = IsExtensionScope(current) ? ParentPath(ParentPath(current)) : ParentPath(current);
                continue;
            }

            if (!EndsWithObjectProperty(current))
            {
                objects.RemoveRange(objectsBelowRegisteredScope, objects.Count - objectsBelowRegisteredScope);
                break;
            }

            objects.Add(current);
            current = ParentPath(current);
        }

        objects.Reverse();
        return objects;
    }

    /// <summary>
    /// Returns whether the profile leaves the object at <paramref name="objectScope"/> visible
    /// and no ExcludeOnly rule along its path excludes a property named after the object or one
    /// of its ancestors, such as a root rule excluding a property named parents above
    /// <c>$.parents[*].detail</c>. The navigator does not apply such a rule to a collection or
    /// object, so registering the object would report the stored rows below it as visible, and
    /// a request that omits the object would then delete them.
    /// </summary>
    private static bool IsVisibleObject(ProfileTreeNavigator navigator, string objectScope)
    {
        if (navigator.Navigate(objectScope) is null)
        {
            return false;
        }

        for (string member = objectScope; member != "$"; member = ParentPath(member))
        {
            string name = member[(member.LastIndexOf('.') + 1)..];
            if (
                navigator.Navigate(ParentPath(member))
                    is { MemberSelection: MemberSelection.ExcludeOnly } parentNode
                && parentNode.ExplicitPropertyNames.Contains(StripArraySuffix(name))
            )
            {
                return false;
            }
        }

        return true;
    }

    private static string StripArraySuffix(string segment) =>
        segment.EndsWith("[*]", StringComparison.Ordinal) ? segment[..^3] : segment;

    /// <summary>
    /// Returns whether the last segment of <paramref name="jsonScope"/> is an object property
    /// rather than a collection, the <c>_ext</c> wrapper or an extension name.
    /// </summary>
    private static bool EndsWithObjectProperty(string jsonScope)
    {
        string[] segments = jsonScope.Split('.');
        return !segments[^1].EndsWith("[*]", StringComparison.Ordinal)
            && segments[^1] != ExtensionPropertyName
            && !IsExtensionScope(jsonScope);
    }

    /// <summary>
    /// Returns whether <paramref name="jsonScope"/> names an extension, such as
    /// <c>$.box._ext.sample</c>.
    /// </summary>
    private static bool IsExtensionScope(string jsonScope)
    {
        string[] segments = jsonScope.Split('.');
        return segments.Length > 2 && segments[^2] == ExtensionPropertyName;
    }

    private static string ParentPath(string jsonScope)
    {
        int lastDot = jsonScope.LastIndexOf('.');
        return lastDot <= 0 ? "$" : jsonScope[..lastDot];
    }

    private static void WalkObjects(
        string parentScope,
        JsonNode? parentSchema,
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
            JsonObject? objectSchema = MemberSchema(parentSchema, obj.Name);
            if (objectSchema is not null && !ProfileSchemaKind.IsObject(objectSchema))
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
        JsonNode? parentSchema,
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
            JsonObject? collectionSchema = MemberSchema(parentSchema, coll.Name);
            JsonObject? itemSchema = collectionSchema?["items"] as JsonObject;
            if (
                collectionSchema is not null
                && (!ProfileSchemaKind.IsArray(collectionSchema) || itemSchema is null)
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
        JsonNode? parentSchema,
        IReadOnlyList<ExtensionRule>? extensions,
        IReadOnlySet<string> knownScopes,
        List<(string JsonScope, ScopeKind Kind)> discovered
    )
    {
        if (extensions is null)
        {
            return;
        }

        JsonObject? extensionWrapper = MemberSchema(parentSchema, ExtensionPropertyName);
        foreach (var ext in extensions)
        {
            JsonObject? extensionSchema = MemberSchema(extensionWrapper, ext.Name);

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
    /// Returns the schema of the named member, or null when the parent schema is unknown or does
    /// not declare the member.
    /// </summary>
    private static JsonObject? MemberSchema(JsonNode? parentSchema, string name) =>
        parentSchema?["properties"]?[name] as JsonObject;
}
