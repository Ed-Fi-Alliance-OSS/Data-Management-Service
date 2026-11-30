// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Finds the required collections and objects that a writable profile excludes in full, and
/// removes them from a resource's request JSON schema, so that a request may omit them.
/// </summary>
/// <remarks>
/// <para>
/// An ExcludeOnly rule excludes each collection and object it lists in full (see
/// <see cref="ProfileTreeNavigator"/>). A PUT, or a POST that updates, keeps such a member as
/// stored, and a POST that creates is refused with <c>data-policy-enforced</c> by creatability.
/// Neither outcome depends on the request carrying the member, so schema validation must not
/// require it.
/// </para>
/// <para>
/// Only members listed as a <c>&lt;Collection&gt;</c> or <c>&lt;Object&gt;</c> rule and hidden by
/// navigation are relaxed. An object that carries resource identity stays visible, so it stays
/// required. Scalar members and references filtered through <c>&lt;Property&gt;</c> rules are not
/// relaxed.
/// </para>
/// </remarks>
internal static class ProfileRequiredMemberRelaxer
{
    /// <summary>
    /// Returns the required members the profile excludes in full, each as
    /// <c>{jsonScope}|{memberName}</c>, in ordinal order. Empty when the schema needs no change.
    /// The schema is not modified.
    /// </summary>
    public static IReadOnlyList<string> FindRelaxedMembers(
        JsonNode requestSchema,
        ContentTypeDefinition writeContentType,
        IReadOnlyList<string> resourceIdentityJsonPaths
    )
    {
        List<string> relaxed = [];
        Walk(
            requestSchema,
            writeContentType,
            resourceIdentityJsonPaths,
            (_, jsonScope, memberName) => relaxed.Add($"{jsonScope}|{memberName}")
        );
        relaxed.Sort(StringComparer.Ordinal);
        return relaxed;
    }

    /// <summary>
    /// Returns a copy of <paramref name="requestSchema"/> without the required members the
    /// profile excludes in full. The input schema is not modified.
    /// </summary>
    public static JsonNode Relax(
        JsonNode requestSchema,
        ContentTypeDefinition writeContentType,
        IReadOnlyList<string> resourceIdentityJsonPaths
    )
    {
        JsonNode relaxedSchema = requestSchema.DeepClone();
        Walk(
            relaxedSchema,
            writeContentType,
            resourceIdentityJsonPaths,
            (objectSchema, _, memberName) => RemoveRequired(objectSchema, memberName)
        );
        return relaxedSchema;
    }

    private static void Walk(
        JsonNode requestSchema,
        ContentTypeDefinition writeContentType,
        IReadOnlyList<string> resourceIdentityJsonPaths,
        Action<JsonObject, string, string> onRelaxed
    )
    {
        if (requestSchema is not JsonObject rootSchema)
        {
            return;
        }

        var navigator = new ProfileTreeNavigator(writeContentType, resourceIdentityJsonPaths);
        WalkScope(rootSchema, ProfileTreeNode.From(writeContentType), "$", navigator, onRelaxed);
    }

    /// <summary>
    /// Visits the members a profile node lists at one scope. Members it does not list are
    /// visible with no rules below them, so nothing under them is relaxed.
    /// </summary>
    private static void WalkScope(
        JsonObject objectSchema,
        ProfileTreeNode node,
        string jsonScope,
        ProfileTreeNavigator navigator,
        Action<JsonObject, string, string> onRelaxed
    )
    {
        if (objectSchema["properties"] is not JsonObject properties)
        {
            return;
        }

        foreach (string collectionName in node.CollectionsByName.Keys)
        {
            VisitMember(
                objectSchema,
                collectionName,
                $"{jsonScope}.{collectionName}[*]",
                properties[collectionName]?["items"] as JsonObject,
                jsonScope,
                navigator,
                onRelaxed
            );
        }

        foreach (string objectName in node.ObjectsByName.Keys)
        {
            VisitMember(
                objectSchema,
                objectName,
                $"{jsonScope}.{objectName}",
                properties[objectName] as JsonObject,
                jsonScope,
                navigator,
                onRelaxed
            );
        }

        if (node.ExtensionsByName is null || properties["_ext"]?["properties"] is not JsonObject extensions)
        {
            return;
        }

        foreach (string extensionName in node.ExtensionsByName.Keys)
        {
            string extensionScope = $"{jsonScope}._ext.{extensionName}";
            if (
                extensions[extensionName] is JsonObject extensionSchema
                && navigator.Navigate(extensionScope) is ProfileTreeNode extensionNode
            )
            {
                WalkScope(extensionSchema, extensionNode, extensionScope, navigator, onRelaxed);
            }
        }
    }

    private static void VisitMember(
        JsonObject parentSchema,
        string memberName,
        string memberScope,
        JsonObject? memberObjectSchema,
        string parentScope,
        ProfileTreeNavigator navigator,
        Action<JsonObject, string, string> onRelaxed
    )
    {
        if (navigator.Navigate(memberScope) is ProfileTreeNode memberNode)
        {
            if (memberObjectSchema is not null)
            {
                WalkScope(memberObjectSchema, memberNode, memberScope, navigator, onRelaxed);
            }
            return;
        }

        if (IsRequired(parentSchema, memberName))
        {
            onRelaxed(parentSchema, parentScope, memberName);
        }
    }

    private static bool IsRequired(JsonObject objectSchema, string memberName) =>
        objectSchema["required"] is JsonArray required
        && required.Any(entry => entry?.GetValue<string>() == memberName);

    private static void RemoveRequired(JsonObject objectSchema, string memberName)
    {
        if (objectSchema["required"] is not JsonArray required)
        {
            return;
        }

        for (int index = required.Count - 1; index >= 0; index--)
        {
            if (required[index]?.GetValue<string>() == memberName)
            {
                required.RemoveAt(index);
            }
        }
    }
}
