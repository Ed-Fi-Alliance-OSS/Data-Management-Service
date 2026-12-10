// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// A member that a writable profile hides at one scope of the request: a collection, object or
/// extension that it excludes in full, or a required scalar.
/// </summary>
/// <param name="ParentScope">The scope that holds the member, such as <c>$</c> or
/// <c>$.requiredAssessments[*]</c>.</param>
/// <param name="MemberName">The member's name. An extension is named <c>_ext.{name}</c>.</param>
/// <param name="IsRequired">True when the request schema requires the member at its scope.</param>
/// <param name="IsScalar">True for a required scalar. Request validation stops requiring it but
/// still validates a submitted value, as it does for a hidden optional scalar, so it stays in the
/// request body.</param>
internal sealed record ExcludedRequestMember(
    string ParentScope,
    string MemberName,
    bool IsRequired,
    bool IsScalar = false
);

/// <summary>
/// Finds the collections, objects and extensions that a writable profile excludes in full, so that
/// request validation neither requires nor validates them, and the required scalars it hides, so
/// that request validation does not require them.
/// </summary>
/// <remarks>
/// <para>
/// An ExcludeOnly rule excludes each collection, object and extension it lists in full (see
/// <see cref="ProfileTreeNavigator"/>). A PUT, or a POST that updates, keeps such a member as
/// stored whatever the request sends for it, and a POST that creates is refused with
/// <c>data-policy-enforced</c> by creatability when the member is required. Neither outcome depends
/// on what the request carries for the member, so validation must not reject the request because
/// the member is missing or invalid.
/// </para>
/// <para>
/// A member counts only when its element kind matches the schema: a <c>&lt;Collection&gt;</c>
/// rule must name an array and an <c>&lt;Object&gt;</c> rule an object. A mismatched element is
/// ignored here, so the request is validated as without a profile. An object that carries resource
/// identity stays visible, so it is still required and validated.
/// </para>
/// <para>
/// As in the ODS/API, a required scalar, such as a descriptor, that a rule hides at a visible scope
/// (an ExcludeOnly rule lists it, or an IncludeOnly rule leaves it out) is not required either. The
/// write keeps its stored value on update, and creatability refuses a create, or a new collection
/// item or object, that needs it. A scalar that identifies the resource, or a reference the request
/// holds, stays required: the write keeps resource identity, and a reference needs its whole identity.
/// A collection item's key members stay required too: the loaded profile lists them in each
/// collection rule (see <see cref="ProfileCollectionItemKeyIncluder"/>), and the compiled relational
/// model gives them for every collection (see <see cref="ProfileCollectionItemKeys"/>). A submitted
/// value is still validated, as for a hidden optional scalar. An object, a reference or a collection
/// that an IncludeOnly rule leaves out, or a reference that a <c>&lt;Property&gt;</c> rule lists, stays
/// required. The write keeps an object or a collection that an IncludeOnly rule leaves out as stored,
/// so the required scalars inside it, and inside the objects and collection items nested in it, are
/// hidden too and not required, by the same exceptions. Without the compiled keys, collections left
/// out are not followed, so the scalars of their items stay required. Extensions left out are not
/// followed either. A <c>&lt;Property&gt;</c> rule of an ExcludeOnly rule that names a collection or an
/// embedded object reaches here as a collection or object rule (see
/// <see cref="ProfileMemberKindCanonicalizer"/>), so the member counts as listed.
/// </para>
/// </remarks>
internal static class ProfileExcludedRequestMembers
{
    private const string ExtensionPropertyName = "_ext";

    /// <summary>The filter of a hidden object, under which none of its members is visible.</summary>
    private static readonly ScopeMemberFilter HidesEveryMember = new(
        MemberSelection.IncludeOnly,
        new HashSet<string>()
    );

    /// <summary>
    /// Returns the members the profile excludes in full and the required scalars it hides, found
    /// against the resource's insert schema.
    /// </summary>
    /// <param name="insertSchema">The resource's insert schema.</param>
    /// <param name="writeContentType">The loaded writable profile's content type.</param>
    /// <param name="resourceIdentityJsonPaths">The paths of the scalars that identify the
    /// resource.</param>
    /// <param name="referenceIdentityJsonPaths">The paths of the scalars that identify each document
    /// reference of the resource, such as <c>$.requiredAssessments[*].assessmentReference.namespace</c>.
    /// </param>
    /// <param name="collectionItemKeyJsonPaths">The paths of the key members of the resource's
    /// collection items in the compiled relational model, such as
    /// <c>$.identificationCodes[*].courseIdentificationSystemDescriptor</c>, or null when they are not
    /// known. Without them, no collection an IncludeOnly rule leaves out is followed.</param>
    public static IReadOnlyList<ExcludedRequestMember> Find(
        JsonNode insertSchema,
        ContentTypeDefinition writeContentType,
        IReadOnlyList<string> resourceIdentityJsonPaths,
        IEnumerable<string> referenceIdentityJsonPaths,
        IEnumerable<string>? collectionItemKeyJsonPaths
    )
    {
        List<ExcludedRequestMember> excluded = [];
        if (insertSchema is JsonObject rootSchema)
        {
            var identityJsonPaths = new HashSet<string>(resourceIdentityJsonPaths, StringComparer.Ordinal);
            identityJsonPaths.UnionWith(referenceIdentityJsonPaths);
            if (collectionItemKeyJsonPaths is not null)
            {
                identityJsonPaths.UnionWith(collectionItemKeyJsonPaths);
            }

            var walk = new Walk(
                new ProfileTreeNavigator(writeContentType, resourceIdentityJsonPaths),
                identityJsonPaths,
                FollowsCollectionsLeftOut: collectionItemKeyJsonPaths is not null,
                excluded
            );
            WalkScope(rootSchema, ProfileTreeNode.From(writeContentType), "$", walk);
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
    /// Removes the members excluded in full from every instance of their scope in the request body.
    /// The write discards them anyway; removing them first keeps validation from rejecting them.
    /// Hidden scalars stay in the body.
    /// </summary>
    /// <returns>True when the body changed.</returns>
    public static bool RemoveFrom(JsonNode requestBody, IReadOnlyList<ExcludedRequestMember> excludedMembers)
    {
        bool removed = false;
        foreach (ExcludedRequestMember member in excludedMembers.Where(static member => !member.IsScalar))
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
    /// What one <see cref="Find"/> walk shares: the navigator, the paths of the scalars that stay
    /// required (those that identify the resource, a reference or a collection item), whether the
    /// collection item keys are known so that collections left out can be followed, and the members
    /// found so far.
    /// </summary>
    private sealed record Walk(
        ProfileTreeNavigator Navigator,
        IReadOnlySet<string> IdentityJsonPaths,
        bool FollowsCollectionsLeftOut,
        List<ExcludedRequestMember> Excluded
    );

    /// <summary>
    /// Finds the required scalars a profile node hides at one scope, and under IncludeOnly those
    /// inside each object and collection item the node leaves out, then follows the collection,
    /// object and extension rules the node lists, to find the members an ExcludeOnly rule excludes in
    /// full. Only a listed member can be excluded in full or have a rule that hides a scalar, so no
    /// other member is visited for that. Under IncludeOnly an unlisted member is hidden, but, like any
    /// collection or object an IncludeOnly rule leaves out, it is still required and validated; under
    /// ExcludeOnly and IncludeAll it is visible with no rule below it.
    /// </summary>
    private static void WalkScope(JsonObject objectSchema, ProfileTreeNode node, string jsonScope, Walk walk)
    {
        if (objectSchema["properties"] is not JsonObject properties)
        {
            return;
        }

        var filter = new ScopeMemberFilter(node.MemberSelection, node.ExplicitPropertyNames);
        AddHiddenRequiredScalars(objectSchema, properties, filter, jsonScope, walk);

        if (node.MemberSelection == MemberSelection.IncludeOnly)
        {
            WalkMembersLeftOut(properties, node, filter, jsonScope, walk);
        }

        foreach (string collectionName in node.CollectionsByName.Keys)
        {
            if (
                properties[collectionName] is JsonObject collectionSchema
                && ProfileSchemaKind.IsArray(collectionSchema)
                && collectionSchema["items"] is JsonObject itemSchema
            )
            {
                VisitMember(
                    objectSchema,
                    collectionName,
                    jsonScope,
                    $"{jsonScope}.{collectionName}[*]",
                    itemSchema,
                    walk
                );
            }
        }

        foreach (string objectName in node.ObjectsByName.Keys)
        {
            if (properties[objectName] is JsonObject memberSchema && ProfileSchemaKind.IsObject(memberSchema))
            {
                VisitMember(
                    objectSchema,
                    objectName,
                    jsonScope,
                    $"{jsonScope}.{objectName}",
                    memberSchema,
                    walk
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
            if (walk.Navigator.Navigate(extensionScope) is ProfileTreeNode extensionNode)
            {
                WalkScope(extensionSchema, extensionNode, extensionScope, walk);
            }
            else
            {
                walk.Excluded.Add(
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
        Walk walk
    )
    {
        if (walk.Navigator.Navigate(memberScope) is ProfileTreeNode memberNode)
        {
            WalkScope(memberObjectSchema, memberNode, memberScope, walk);
            return;
        }

        walk.Excluded.Add(
            new ExcludedRequestMember(parentScope, memberName, IsRequired(parentSchema, memberName))
        );
    }

    /// <summary>
    /// Finds the required scalars inside each object and collection item an IncludeOnly rule leaves
    /// out. The write keeps such an object or collection as stored, so none of its scalars is
    /// required, but the object or collection stays required and a submitted value is still
    /// validated. A reference that a <c>&lt;Property&gt;</c> rule lists is visible, so it is skipped;
    /// the scalars of a hidden reference identify it, and an item's key members identify the item,
    /// so they stay required. Extensions are not followed.
    /// </summary>
    private static void WalkMembersLeftOut(
        JsonObject properties,
        ProfileTreeNode node,
        ScopeMemberFilter filter,
        string jsonScope,
        Walk walk
    )
    {
        foreach ((string memberName, JsonNode? memberNode) in properties)
        {
            if (
                memberName != ExtensionPropertyName
                && memberNode is JsonObject memberSchema
                && !node.ObjectsByName.ContainsKey(memberName)
                && !node.CollectionsByName.ContainsKey(memberName)
                && !MemberPathVisibility.IsVisible(filter, memberName)
                && HiddenScope(memberSchema, memberName, jsonScope, walk)
                    is (JsonObject hiddenSchema, string hiddenScope)
            )
            {
                WalkHidden(hiddenSchema, hiddenScope, walk);
            }
        }
    }

    /// <summary>
    /// Adds each required scalar of a hidden object or collection item and of the objects and
    /// collection items nested in it, unless it identifies the resource, a reference or a collection
    /// item.
    /// </summary>
    private static void WalkHidden(JsonObject objectSchema, string jsonScope, Walk walk)
    {
        if (objectSchema["properties"] is not JsonObject properties)
        {
            return;
        }

        AddHiddenRequiredScalars(objectSchema, properties, HidesEveryMember, jsonScope, walk);

        foreach ((string memberName, JsonNode? memberNode) in properties)
        {
            if (
                memberName != ExtensionPropertyName
                && memberNode is JsonObject memberSchema
                && HiddenScope(memberSchema, memberName, jsonScope, walk)
                    is (JsonObject hiddenSchema, string hiddenScope)
            )
            {
                WalkHidden(hiddenSchema, hiddenScope, walk);
            }
        }
    }

    /// <summary>
    /// The schema and scope of a hidden member whose scalars the walk follows: an object, or the
    /// object items of a collection when the walk knows the collection item keys. Null for a scalar,
    /// an array of scalar items, or a collection the walk does not follow.
    /// </summary>
    private static (JsonObject Schema, string Scope)? HiddenScope(
        JsonObject memberSchema,
        string memberName,
        string parentScope,
        Walk walk
    )
    {
        if (ProfileSchemaKind.IsObject(memberSchema))
        {
            return (memberSchema, $"{parentScope}.{memberName}");
        }

        return
            walk.FollowsCollectionsLeftOut
            && ProfileSchemaKind.IsArray(memberSchema)
            && memberSchema["items"] is JsonObject itemSchema
            && ProfileSchemaKind.IsObject(itemSchema)
            ? (itemSchema, $"{parentScope}.{memberName}[*]")
            : null;
    }

    /// <summary>
    /// Adds each required scalar of a scope that <paramref name="filter"/> hides, by the visibility
    /// test the write applies to the scope's members, unless it identifies the resource or a
    /// reference.
    /// </summary>
    private static void AddHiddenRequiredScalars(
        JsonObject objectSchema,
        JsonObject properties,
        ScopeMemberFilter filter,
        string jsonScope,
        Walk walk
    )
    {
        if (objectSchema["required"] is not JsonArray required)
        {
            return;
        }

        foreach (
            string memberName in required.Select(static entry => entry?.GetValue<string>()).OfType<string>()
        )
        {
            if (
                properties[memberName] is JsonObject memberSchema
                && !ProfileSchemaKind.IsObject(memberSchema)
                && !ProfileSchemaKind.IsArray(memberSchema)
                && !MemberPathVisibility.IsVisible(filter, memberName)
                && !walk.IdentityJsonPaths.Contains($"{jsonScope}.{memberName}")
            )
            {
                walk.Excluded.Add(
                    new ExcludedRequestMember(jsonScope, memberName, IsRequired: true, IsScalar: true)
                );
            }
        }
    }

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
