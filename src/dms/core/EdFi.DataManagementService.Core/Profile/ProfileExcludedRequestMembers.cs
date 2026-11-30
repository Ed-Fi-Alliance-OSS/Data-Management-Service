// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// A collection, object or extension that a writable profile excludes in full, found at one scope
/// of the request.
/// </summary>
/// <param name="ParentScope">The scope that holds the member, such as <c>$</c> or
/// <c>$.requiredAssessments[*]</c>.</param>
/// <param name="MemberName">The member's name. An extension is named <c>_ext.{name}</c>.</param>
/// <param name="IsRequired">True when the request schema requires the member at its scope.</param>
internal sealed record ExcludedRequestMember(string ParentScope, string MemberName, bool IsRequired);

/// <summary>
/// Finds the collections, objects and extensions that a writable profile excludes in full, so that
/// request validation neither requires nor validates them.
/// </summary>
/// <remarks>
/// <para>
/// An ExcludeOnly rule excludes each collection, object and extension it lists in full (see
/// <see cref="ProfileTreeNavigator"/>). A PUT, or a POST that updates, keeps such a member as
/// stored whatever the request sends for it, and a POST that creates is refused with
/// <c>data-policy-enforced</c> by creatability when the member is required. Neither outcome depends
/// on what the request carries for the member, so, as in the ODS/API, validation must not reject
/// the request because the member is missing or invalid.
/// </para>
/// <para>
/// A member counts only when its element kind matches the schema: a <c>&lt;Collection&gt;</c>
/// rule must name an array and an <c>&lt;Object&gt;</c> rule an object. A mismatched element is
/// ignored here, so the request is validated as without a profile. An object that carries resource
/// identity stays visible, so it is still required and validated. Scalar members and references
/// filtered through <c>&lt;Property&gt;</c> rules are not affected.
/// </para>
/// </remarks>
internal static class ProfileExcludedRequestMembers
{
    private const string ExtensionPropertyName = "_ext";

    /// <summary>
    /// Returns the members the profile excludes in full, found against the resource's insert schema.
    /// </summary>
    public static IReadOnlyList<ExcludedRequestMember> Find(
        JsonNode insertSchema,
        ContentTypeDefinition writeContentType,
        IReadOnlyList<string> resourceIdentityJsonPaths
    )
    {
        List<ExcludedRequestMember> excluded = [];
        if (insertSchema is JsonObject rootSchema)
        {
            var navigator = new ProfileTreeNavigator(writeContentType, resourceIdentityJsonPaths);
            WalkScope(rootSchema, ProfileTreeNode.From(writeContentType), "$", navigator, excluded);
        }

        return excluded;
    }

    /// <summary>
    /// Identifies the schema adjustment for the excluded members: the required ones, each as
    /// <c>{scope}|{name}</c> in ordinal order, joined by new lines. Empty when no excluded member
    /// is required.
    /// </summary>
    public static string RequiredMembersKey(IReadOnlyList<ExcludedRequestMember> excludedMembers) =>
        string.Join(
            '\n',
            excludedMembers
                .Where(static member => member.IsRequired)
                .Select(static member => $"{member.ParentScope}|{member.MemberName}")
                .Order(StringComparer.Ordinal)
        );

    /// <summary>
    /// Returns a copy of <paramref name="requestSchema"/> that does not require the excluded
    /// members. The input schema is not modified.
    /// </summary>
    public static JsonNode RelaxRequired(
        JsonNode requestSchema,
        IReadOnlyList<ExcludedRequestMember> excludedMembers
    )
    {
        JsonNode relaxedSchema = requestSchema.DeepClone();
        foreach (ExcludedRequestMember member in excludedMembers.Where(static member => member.IsRequired))
        {
            if (SchemaAt(relaxedSchema, member.ParentScope)?["required"] is JsonArray required)
            {
                for (int index = required.Count - 1; index >= 0; index--)
                {
                    if (required[index]?.GetValue<string>() == member.MemberName)
                    {
                        required.RemoveAt(index);
                    }
                }
            }
        }

        return relaxedSchema;
    }

    /// <summary>
    /// Removes the excluded members from every instance of their scope in the request body. The
    /// write discards them anyway; removing them first keeps validation from rejecting them.
    /// </summary>
    /// <returns>True when the body changed.</returns>
    public static bool RemoveFrom(JsonNode requestBody, IReadOnlyList<ExcludedRequestMember> excludedMembers)
    {
        bool removed = false;
        foreach (ExcludedRequestMember member in excludedMembers)
        {
            foreach (JsonObject instance in InstancesAt(requestBody, member.ParentScope))
            {
                removed |= RemoveMember(instance, member.MemberName);
            }
        }

        return removed;
    }

    // -----------------------------------------------------------------------
    //  Finding excluded members
    // -----------------------------------------------------------------------

    /// <summary>
    /// Follows the collection, object and extension rules a profile node lists at one scope, to
    /// find the members an ExcludeOnly rule excludes in full. Only a listed member can be excluded
    /// in full, so members the node does not list are not visited. Under IncludeOnly such a member
    /// is hidden, but, like any member an IncludeOnly rule leaves out, it is still required and
    /// validated; under ExcludeOnly and IncludeAll it is visible with no rule below it.
    /// </summary>
    private static void WalkScope(
        JsonObject objectSchema,
        ProfileTreeNode node,
        string jsonScope,
        ProfileTreeNavigator navigator,
        List<ExcludedRequestMember> excluded
    )
    {
        if (objectSchema["properties"] is not JsonObject properties)
        {
            return;
        }

        foreach (string collectionName in node.CollectionsByName.Keys)
        {
            if (
                properties[collectionName] is JsonObject collectionSchema
                && IsOfType(collectionSchema, "array")
                && collectionSchema["items"] is JsonObject itemSchema
            )
            {
                VisitMember(
                    objectSchema,
                    collectionName,
                    jsonScope,
                    $"{jsonScope}.{collectionName}[*]",
                    itemSchema,
                    navigator,
                    excluded
                );
            }
        }

        foreach (string objectName in node.ObjectsByName.Keys)
        {
            if (properties[objectName] is JsonObject memberSchema && IsOfType(memberSchema, "object"))
            {
                VisitMember(
                    objectSchema,
                    objectName,
                    jsonScope,
                    $"{jsonScope}.{objectName}",
                    memberSchema,
                    navigator,
                    excluded
                );
            }
        }

        if (
            node.ExtensionsByName is null
            || properties[ExtensionPropertyName]?["properties"] is not JsonObject extensions
        )
        {
            return;
        }

        foreach (string extensionName in node.ExtensionsByName.Keys)
        {
            if (extensions[extensionName] is not JsonObject extensionSchema)
            {
                continue;
            }

            string extensionScope = $"{jsonScope}.{ExtensionPropertyName}.{extensionName}";
            if (navigator.Navigate(extensionScope) is ProfileTreeNode extensionNode)
            {
                WalkScope(extensionSchema, extensionNode, extensionScope, navigator, excluded);
            }
            else
            {
                excluded.Add(
                    new ExcludedRequestMember(jsonScope, $"{ExtensionPropertyName}.{extensionName}", false)
                );
            }
        }
    }

    private static void VisitMember(
        JsonObject parentSchema,
        string memberName,
        string parentScope,
        string memberScope,
        JsonObject memberObjectSchema,
        ProfileTreeNavigator navigator,
        List<ExcludedRequestMember> excluded
    )
    {
        if (navigator.Navigate(memberScope) is ProfileTreeNode memberNode)
        {
            WalkScope(memberObjectSchema, memberNode, memberScope, navigator, excluded);
            return;
        }

        excluded.Add(
            new ExcludedRequestMember(parentScope, memberName, IsRequired(parentSchema, memberName))
        );
    }

    private static bool IsOfType(JsonObject schema, string type) =>
        schema["type"] is JsonValue value && value.TryGetValue(out string? actual) && actual == type;

    private static bool IsRequired(JsonObject objectSchema, string memberName) =>
        objectSchema["required"] is JsonArray required
        && required.Any(entry => entry?.GetValue<string>() == memberName);

    // -----------------------------------------------------------------------
    //  Scope navigation
    // -----------------------------------------------------------------------

    /// <summary>
    /// Returns the object schema for a scope found by <see cref="Find"/>, or null.
    /// </summary>
    private static JsonObject? SchemaAt(JsonNode schema, string jsonScope)
    {
        JsonNode? current = schema;
        string[] segments = jsonScope.Split('.');
        int index = 1;
        while (index < segments.Length && current is not null)
        {
            string segment = segments[index++];
            if (segment == ExtensionPropertyName && index < segments.Length)
            {
                current = current["properties"]?[ExtensionPropertyName]?["properties"]?[segments[index++]];
            }
            else if (segment.EndsWith("[*]", StringComparison.Ordinal))
            {
                current = current["properties"]?[segment[..^3]]?["items"];
            }
            else
            {
                current = current["properties"]?[segment];
            }
        }

        return current as JsonObject;
    }

    /// <summary>
    /// Returns every object in the request body at a scope found by <see cref="Find"/>.
    /// </summary>
    private static IEnumerable<JsonObject> InstancesAt(JsonNode requestBody, string jsonScope)
    {
        IEnumerable<JsonObject> current = requestBody is JsonObject root ? [root] : [];
        string[] segments = jsonScope.Split('.');
        int index = 1;
        while (index < segments.Length)
        {
            string segment = segments[index++];
            if (segment == ExtensionPropertyName && index < segments.Length)
            {
                string extensionName = segments[index++];
                // Schema validation reports a malformed _ext later; skip an instance whose _ext is
                // not an object rather than index into it.
                current = current
                    .Select(instance =>
                        instance[ExtensionPropertyName] is JsonObject extensions
                            ? extensions[extensionName]
                            : null
                    )
                    .OfType<JsonObject>();
            }
            else if (segment.EndsWith("[*]", StringComparison.Ordinal))
            {
                string collectionName = segment[..^3];
                current = current
                    .Select(instance => instance[collectionName])
                    .OfType<JsonArray>()
                    .SelectMany(items => items.OfType<JsonObject>());
            }
            else
            {
                current = current.Select(instance => instance[segment]).OfType<JsonObject>();
            }
        }

        // Materialize before the caller removes members from the instances.
        return [.. current];
    }

    private static bool RemoveMember(JsonObject instance, string memberName)
    {
        if (!memberName.StartsWith($"{ExtensionPropertyName}.", StringComparison.Ordinal))
        {
            return instance.Remove(memberName);
        }

        if (instance[ExtensionPropertyName] is not JsonObject extensions)
        {
            return false;
        }

        bool removed = extensions.Remove(memberName[(ExtensionPropertyName.Length + 1)..]);
        if (removed && extensions.Count == 0)
        {
            instance.Remove(ExtensionPropertyName);
        }

        return removed;
    }
}
