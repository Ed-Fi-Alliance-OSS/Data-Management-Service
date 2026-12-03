// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Builds the per-scope schema-required-members map consumed by the
/// <see cref="CreatabilityAnalyzer"/>. The analyzer evaluates required members
/// per <c>jsonScope</c> for non-collection scopes and collection items, so a
/// root-only entry (<c>{ "$": [...] }</c>) is insufficient: a hidden required
/// non-identity member at a nested or collection scope must still surface a
/// creatability violation.
/// </summary>
/// <remarks>
/// The builder navigates the resource's fully dereferenced/expanded
/// <c>jsonSchemaForInsert</c> for each scope in the catalog, parsing the
/// canonical <c>JsonScope</c> (e.g. <c>$.classPeriods[*]</c>,
/// <c>$._ext.sample</c>, <c>$.classPeriods[*]._ext.sample</c>) into a sequence
/// of property/items navigations and then reading the <c>"required"</c> array
/// at the resolved schema node. The builder fails closed when a catalog scope
/// cannot be resolved in the schema by throwing
/// <see cref="InvalidOperationException"/>: silently omitting such scopes
/// would let the analyzer fall through to "no schema-required members," which
/// can wrongly mark a new nested or extension-child scope as creatable when a
/// hidden required non-identity member would otherwise reject the insert.
/// </remarks>
internal static class EffectiveSchemaRequiredMembersBuilder
{
    /// <summary>
    /// Produces a map of scope <c>JsonScope</c> → schema-required member names
    /// for every scope in <paramref name="scopeCatalog"/> against the supplied
    /// insert schema.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Build(
        JsonNode jsonSchemaForInsert,
        IReadOnlyList<CompiledScopeDescriptor> scopeCatalog
    )
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

#pragma warning disable S3267 // Loop builds a dictionary and throws fail-closed on unresolved scopes; LINQ rewrite would obscure intent.
        foreach (CompiledScopeDescriptor scope in scopeCatalog)
        {
            JsonNode? schemaNode = NavigateToScopeSchemaNode(jsonSchemaForInsert, scope.JsonScope);
            if (schemaNode is null)
            {
                throw new InvalidOperationException(
                    $"Compiled scope '{scope.JsonScope}' is present in the scope catalog "
                        + "but could not be resolved in jsonSchemaForInsert. The scope catalog "
                        + "and schema must agree; missing entries would silently fail open on "
                        + "creatability decisions for hidden required non-identity members in "
                        + "nested/extension-child shapes."
                );
            }

            IReadOnlyList<string> required = ExtractRequiredMembers(schemaNode);
            result[scope.JsonScope] = required;
        }
#pragma warning restore S3267

        return result;
    }

    /// <summary>
    /// Produces a map of table scope <c>JsonScope</c> → the paths, relative to that scope, of
    /// the members the schema requires of their own parent object. The paths reach into nested
    /// objects stored in the same table, such as <c>period.beginDate</c>, whether or not the
    /// object itself is required, and name a required collection without descending into it.
    /// Extensions are skipped because each one has its own table scope.
    /// </summary>
    /// <remarks>
    /// The backend uses these paths when data the profile hides keeps a stored row, or an object
    /// stored in a row, that the request omits. Each listed member whose parent object survives
    /// in it keeps its stored value. A listed collection whose parent object survives keeps its
    /// stored rows. So the stored document stays valid.
    /// </remarks>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> BuildRequiredMemberPathsByTableScope(
        JsonNode jsonSchemaForInsert,
        IEnumerable<string> tableScopes
    )
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

        foreach (string tableScope in tableScopes)
        {
            JsonNode schemaNode =
                NavigateToScopeSchemaNode(jsonSchemaForInsert, tableScope)
                ?? throw new InvalidOperationException(
                    $"Table scope '{tableScope}' could not be resolved in jsonSchemaForInsert. The write "
                        + "plan and schema must agree."
                );

            var paths = new HashSet<string>(StringComparer.Ordinal);
            CollectRequiredMemberPaths(schemaNode, prefix: "", paths);
            result[tableScope] = paths;
        }

        return result;
    }

    private static void CollectRequiredMemberPaths(
        JsonNode objectSchema,
        string prefix,
        HashSet<string> paths
    )
    {
        foreach (string member in ExtractRequiredMembers(objectSchema))
        {
            paths.Add(prefix + member);
        }

        if (objectSchema["properties"] is not JsonObject properties)
        {
            return;
        }

        foreach ((string name, JsonNode? propertySchema) in properties)
        {
            if (
                name == "_ext"
                || propertySchema?["properties"] is null
                || propertySchema["type"]?.GetValue<string>() == "array"
            )
            {
                continue;
            }

            CollectRequiredMemberPaths(propertySchema, $"{prefix}{name}.", paths);
        }
    }

    /// <summary>
    /// Walks <paramref name="root"/> to the schema node corresponding to a
    /// canonical <c>JsonScope</c>. Returns <c>null</c> when the scope cannot be
    /// resolved against the schema (missing property, missing items child, etc.).
    /// </summary>
    private static JsonNode? NavigateToScopeSchemaNode(JsonNode root, string jsonScope)
    {
        if (jsonScope == "$")
        {
            return root;
        }

        if (!jsonScope.StartsWith("$.", StringComparison.Ordinal))
        {
            return null;
        }

        string remainder = jsonScope[2..];
        string[] segments = remainder.Split('.');
        JsonNode current = root;

        foreach (string segment in segments)
        {
            bool isCollectionItem = segment.EndsWith("[*]", StringComparison.Ordinal);
            string memberName = isCollectionItem ? segment[..^3] : segment;

            JsonNode? properties = current["properties"];
            if (properties is null)
            {
                return null;
            }

            JsonNode? memberNode = properties[memberName];
            if (memberNode is null)
            {
                return null;
            }

            if (isCollectionItem)
            {
                JsonNode? items = memberNode["items"];
                if (items is null)
                {
                    return null;
                }
                current = items;
            }
            else
            {
                current = memberNode;
            }
        }

        return current;
    }

    /// <summary>
    /// Reads the <c>"required"</c> array (if any) from a schema node into a
    /// list of member names, ignoring non-string entries defensively.
    /// </summary>
    private static IReadOnlyList<string> ExtractRequiredMembers(JsonNode schemaNode)
    {
        if (schemaNode["required"] is not JsonArray requiredArray)
        {
            return [];
        }

        List<string> members = new(requiredArray.Count);
        foreach (JsonNode? entry in requiredArray)
        {
            if (entry is JsonValue value && value.TryGetValue(out string? name))
            {
                members.Add(name);
            }
        }

        return members;
    }
}
