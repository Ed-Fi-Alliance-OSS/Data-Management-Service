// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Adds to the rules of each collection of a profile the key members of the collection's items that
/// an IncludeOnly rule leaves out, so a profile always reads and writes a collection item's key, as
/// the ODS/API does.
/// </summary>
/// <remarks>
/// <para>
/// The ODS/API adds a class's identifying members to every IncludeOnly member filter it builds,
/// and builds one for each collection item class (<c>ProfileResourceMembersFilterProvider</c> and
/// <c>FilterContext</c>). A collection item's identifying members are its key members, so an
/// IncludeOnly rule inside the item that does not list them still reads and writes them, and a
/// write matches the items by them. Every DMS consumer of a profile reads the rules as listed, so
/// the key members are added to the loaded profile itself, after it is validated and its rules are
/// canonicalized, where the read projection and every stage of the write see them alike.
/// </para>
/// <para>
/// The keys are the semantic identity bindings of the deployment's compiled relational model (see
/// <see cref="ProfileCollectionItemKeys"/>). Each key path is followed from the collection rule down
/// the rules it lists, whatever the collection rule's member selection:
/// </para>
/// <list type="bullet">
///   <item>A member an <c>Object</c> rule names, such as a reference listed as an object, is
///   governed by that rule, as every consumer reads it, so the rest of the key path is followed
///   beneath it the same way. A key path that ends at the object, or an object an ExcludeOnly rule
///   lists, is left as it is: validation rejects an ExcludeOnly rule that lists a key member or an
///   object holding one.</item>
///   <item>A member an IncludeOnly rule does not name is added to it as a <c>Property</c> rule.
///   DMS reads a <c>Property</c> rule that names a reference, such as <c>assessmentReference</c>,
///   as that reference, and the compiled keys are scalars, descriptors and reference members of
///   the item itself.</item>
///   <item>Any other member is already visible: a <c>Property</c> rule of an IncludeOnly rule
///   lists it, or an IncludeAll or ExcludeOnly rule shows it.</item>
/// </list>
/// <para>
/// A scalar item, such as a descriptor URI, is its own key, and only the rule that lists the whole
/// collection reaches it, so it adds nothing. Only rules on a key path change, and the rules above
/// them are rebuilt to hold them. Rules are rebuilt through their constructors rather than with
/// <c>with</c>, which would copy the name lookups an earlier reader may have already computed.
/// </para>
/// </remarks>
internal static class ProfileCollectionItemKeyIncluder
{
    private const string ExtensionPropertyName = "_ext";

    /// <summary>
    /// Returns a copy of <paramref name="definition"/> whose collection rules show the key members
    /// of their items, or the original instance when every rule already does.
    /// </summary>
    /// <param name="definition">A validated profile, canonicalized by
    /// <see cref="ProfileMemberKindCanonicalizer"/> and <see cref="ProfileExtensionCanonicalizer"/>,
    /// so that its rule kinds and extension names match the schema.</param>
    /// <param name="effectiveApiSchemaProvider">Provides the schema of each resource.</param>
    /// <param name="collectionItemKeys">The key members of each resource's collection items.</param>
    public static ProfileDefinition Include(
        ProfileDefinition definition,
        IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
        ProfileCollectionItemKeys collectionItemKeys
    )
    {
        ApiSchemaDocuments apiSchemaDocuments = effectiveApiSchemaProvider.Documents;
        ProjectSchema[] projectSchemas =
        [
            apiSchemaDocuments.GetCoreProjectSchema(),
            .. apiSchemaDocuments.GetExtensionProjectSchemas(),
        ];

        bool changed = false;
        List<ResourceProfile> resources = new(definition.Resources.Count);

        foreach (ResourceProfile resourceProfile in definition.Resources)
        {
            Dictionary<string, List<string[]>> keysByItemPath = KeysByItemPath(
                resourceProfile.ResourceName,
                projectSchemas,
                collectionItemKeys
            );
            ContentTypeDefinition? read = IncludeInContentType(
                resourceProfile.ReadContentType,
                keysByItemPath
            );
            ContentTypeDefinition? write = IncludeInContentType(
                resourceProfile.WriteContentType,
                keysByItemPath
            );

            if (
                ReferenceEquals(read, resourceProfile.ReadContentType)
                && ReferenceEquals(write, resourceProfile.WriteContentType)
            )
            {
                resources.Add(resourceProfile);
                continue;
            }

            changed = true;
            resources.Add(resourceProfile with { ReadContentType = read, WriteContentType = write });
        }

        return changed ? definition with { Resources = resources } : definition;
    }

    /// <summary>
    /// Returns the key paths of the resource's collection items, each split into its segments
    /// beneath the item and grouped by the item's path, such as <c>$.requiredAssessments[]</c>.
    /// A resource that the schema or the compiled model does not know has none.
    /// </summary>
    private static Dictionary<string, List<string[]>> KeysByItemPath(
        string resourceName,
        ProjectSchema[] projectSchemas,
        ProfileCollectionItemKeys collectionItemKeys
    )
    {
        Dictionary<string, List<string[]>> keysByItemPath = new(StringComparer.Ordinal);

        foreach (ProjectSchema projectSchema in projectSchemas)
        {
            JsonNode? resourceNode = projectSchema.FindResourceSchemaNodeByResourceName(
                new ResourceName(resourceName)
            );
            if (resourceNode is null)
            {
                continue;
            }

            if (
                collectionItemKeys.TryGetKeyPaths(
                    new QualifiedResourceName(
                        projectSchema.ProjectName.Value,
                        new ResourceSchema(resourceNode).ResourceName.Value
                    ),
                    out IReadOnlyList<CollectionItemKeyPath> keyPaths
                )
            )
            {
                foreach (CollectionItemKeyPath keyPath in keyPaths)
                {
                    // A scalar item is keyed by itself: its key path is the item's own path.
                    if (!keyPath.KeyPath.StartsWith(keyPath.ItemPrefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string itemPath = keyPath.ItemPrefix[..^1];
                    if (!keysByItemPath.TryGetValue(itemPath, out List<string[]>? keys))
                    {
                        keys = [];
                        keysByItemPath[itemPath] = keys;
                    }

                    keys.Add(keyPath.KeyPath[keyPath.ItemPrefix.Length..].Split('.'));
                }
            }

            break;
        }

        return keysByItemPath;
    }

    /// <summary>The rules one profile node lists.</summary>
    private sealed record Members(
        IReadOnlyList<PropertyRule>? Properties,
        IReadOnlyList<ObjectRule>? Objects,
        IReadOnlyList<CollectionRule>? Collections,
        IReadOnlyList<ExtensionRule>? Extensions
    );

    private static ContentTypeDefinition? IncludeInContentType(
        ContentTypeDefinition? contentType,
        Dictionary<string, List<string[]>> keysByItemPath
    )
    {
        if (contentType is null || keysByItemPath.Count == 0)
        {
            return contentType;
        }

        Members members = new(
            contentType.Properties,
            contentType.Objects,
            contentType.Collections,
            contentType.Extensions
        );
        Members included = IncludeInChildren(members, "$", keysByItemPath);

        return ReferenceEquals(included, members)
            ? contentType
            : new ContentTypeDefinition(
                contentType.MemberSelection,
                included.Properties ?? [],
                included.Objects ?? [],
                included.Collections ?? [],
                included.Extensions ?? []
            );
    }

    /// <summary>
    /// Visits the object, collection and extension rules of one node at <paramref name="path"/>.
    /// Returns <paramref name="members"/> itself when no rule beneath it changes.
    /// </summary>
    private static Members IncludeInChildren(
        Members members,
        string path,
        Dictionary<string, List<string[]>> keysByItemPath
    )
    {
        IReadOnlyList<ObjectRule>? objects = IncludeInEach(members.Objects, rule =>
            IncludeInObject(rule, $"{path}.{rule.Name}", keysByItemPath)
        );
        IReadOnlyList<CollectionRule>? collections = IncludeInEach(members.Collections, rule =>
            IncludeInCollection(rule, $"{path}.{rule.Name}[]", keysByItemPath)
        );
        IReadOnlyList<ExtensionRule>? extensions = IncludeInEach(members.Extensions, rule =>
            IncludeInExtension(rule, $"{path}.{ExtensionPropertyName}.{rule.Name}", keysByItemPath)
        );

        return
            ReferenceEquals(objects, members.Objects)
            && ReferenceEquals(collections, members.Collections)
            && ReferenceEquals(extensions, members.Extensions)
            ? members
            : members with
            {
                Objects = objects,
                Collections = collections,
                Extensions = extensions,
            };
    }

    /// <summary>
    /// Applies <paramref name="include"/> to each rule, returning <paramref name="rules"/> itself
    /// when no rule changes.
    /// </summary>
    private static IReadOnlyList<T>? IncludeInEach<T>(IReadOnlyList<T>? rules, Func<T, T> include)
        where T : class
    {
        if (rules is null)
        {
            return null;
        }

        List<T>? changed = null;
        for (int index = 0; index < rules.Count; index++)
        {
            T included = include(rules[index]);
            if (changed is null && !ReferenceEquals(included, rules[index]))
            {
                changed = [.. rules.Take(index)];
            }

            changed?.Add(included);
        }

        return changed ?? rules;
    }

    private static CollectionRule IncludeInCollection(
        CollectionRule rule,
        string itemPath,
        Dictionary<string, List<string[]>> keysByItemPath
    )
    {
        Members members = new(rule.Properties, rule.NestedObjects, rule.NestedCollections, rule.Extensions);
        Members included = IncludeInChildren(members, itemPath, keysByItemPath);

        if (keysByItemPath.TryGetValue(itemPath, out List<string[]>? keys))
        {
            foreach (string[] key in keys)
            {
                included = IncludeKey(included, rule.MemberSelection, key, 0);
            }
        }

        return ReferenceEquals(included, members)
            ? rule
            : new CollectionRule(
                rule.Name,
                rule.MemberSelection,
                rule.LogicalSchema,
                included.Properties,
                included.Objects,
                included.Collections,
                included.Extensions,
                rule.ItemFilter
            )
            {
                SourceOrder = rule.SourceOrder,
            };
    }

    private static ObjectRule IncludeInObject(
        ObjectRule rule,
        string objectPath,
        Dictionary<string, List<string[]>> keysByItemPath
    )
    {
        Members members = new(rule.Properties, rule.NestedObjects, rule.Collections, rule.Extensions);
        Members included = IncludeInChildren(members, objectPath, keysByItemPath);

        return ReferenceEquals(included, members) ? rule : NewObjectRule(rule, included);
    }

    private static ExtensionRule IncludeInExtension(
        ExtensionRule rule,
        string extensionPath,
        Dictionary<string, List<string[]>> keysByItemPath
    )
    {
        Members members = new(rule.Properties, rule.Objects, rule.Collections, Extensions: null);
        Members included = IncludeInChildren(members, extensionPath, keysByItemPath);

        return ReferenceEquals(included, members)
            ? rule
            : new ExtensionRule(
                rule.Name,
                rule.MemberSelection,
                rule.LogicalSchema,
                included.Properties,
                included.Objects,
                included.Collections
            );
    }

    /// <summary>
    /// Makes the key path <paramref name="key"/>, from <paramref name="index"/> on, visible under
    /// the members of a rule with <paramref name="memberSelection"/>. Returns
    /// <paramref name="members"/> itself when it already is.
    /// </summary>
    private static Members IncludeKey(
        Members members,
        MemberSelection memberSelection,
        string[] key,
        int index
    )
    {
        string memberName = key[index];

        // An object rule governs the member it names, as it does for every consumer, whatever
        // Property rule also names it.
        ObjectRule? objectRule = members.Objects?.FirstOrDefault(rule => rule.Name == memberName);
        if (objectRule is not null)
        {
            // An ExcludeOnly rule excludes a listed object in full, and validation rejects one that
            // holds a key member; a key that ends at the object shows it in full.
            if (memberSelection == MemberSelection.ExcludeOnly || index == key.Length - 1)
            {
                return members;
            }

            Members objectMembers = new(
                objectRule.Properties,
                objectRule.NestedObjects,
                objectRule.Collections,
                objectRule.Extensions
            );
            Members includedObjectMembers = IncludeKey(
                objectMembers,
                objectRule.MemberSelection,
                key,
                index + 1
            );
            if (ReferenceEquals(includedObjectMembers, objectMembers))
            {
                return members;
            }

            ObjectRule includedObject = NewObjectRule(objectRule, includedObjectMembers);
            return members with
            {
                Objects =
                [
                    .. members.Objects!.Select(rule =>
                        ReferenceEquals(rule, objectRule) ? includedObject : rule
                    ),
                ],
            };
        }

        // Only an IncludeOnly rule hides a member it does not name: an IncludeAll rule shows it, and
        // validation rejects an ExcludeOnly rule that lists a key member. A key never passes through
        // a collection, so a collection rule naming the member leaves the key as it is.
        if (
            memberSelection != MemberSelection.IncludeOnly
            || members.Properties?.Any(rule => rule.Name == memberName) == true
            || members.Collections?.Any(rule => rule.Name == memberName) == true
        )
        {
            return members;
        }

        return members with
        {
            Properties = [.. members.Properties ?? [], new PropertyRule(memberName)],
        };
    }

    private static ObjectRule NewObjectRule(ObjectRule rule, Members members) =>
        new(
            rule.Name,
            rule.MemberSelection,
            rule.LogicalSchema,
            members.Properties,
            members.Objects,
            members.Collections,
            members.Extensions
        )
        {
            SourceOrder = rule.SourceOrder,
        };
}
