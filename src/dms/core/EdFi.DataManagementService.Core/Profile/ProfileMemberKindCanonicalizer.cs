// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;
using static EdFi.DataManagementService.Core.Profile.ProfileExtensionSchemaResolver;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Moves each <c>Object</c> and <c>Collection</c> rule of a profile to the kind of the member it
/// names, so a profile matches members by name whatever element names them, as the ODS/API does,
/// and drops such rules that name no member under a read IncludeAll rule.
/// </summary>
/// <remarks>
/// <para>
/// The ODS/API builds a rule's member list from the names of its <c>Property</c>,
/// <c>Collection</c> and <c>Object</c> elements alike, and gives a collection or embedded object
/// the rule of the element that names it, whatever that element's kind. So
/// <c>&lt;Object name="gradeLevels"&gt;</c> applies to the <c>gradeLevels</c> collection, and
/// <c>&lt;Collection name="webSite"&gt;</c> lists the <c>webSite</c> scalar. Every DMS consumer
/// of a profile keys rules by kind, so this rewrite runs once, when the profile loads and before it
/// is validated:
/// </para>
/// <list type="bullet">
///   <item>A rule that names a collection becomes a <see cref="CollectionRule"/>, one that names an
///   object an <see cref="ObjectRule"/>, each keeping its member selection and child rules. A
///   collection item filter is dropped when the member is not a collection, as the ODS/API filters
///   only collections.</item>
///   <item>A rule that names a scalar becomes a <see cref="PropertyRule"/>; its child rules select
///   nothing.</item>
///   <item>A rule whose member the schema does not declare is left as it is, for validation to
///   reject, except directly under a read IncludeAll rule, at the root or nested. That rule keeps
///   every member, so a child rule naming no member applies to nothing, and every such rule is
///   dropped, even when several name the same member. A write keeps it, because DMS builds a scope for every written
///   Object and Collection rule and validation rejects one that does not resolve.</item>
///   <item>When an <c>Object</c> and a <c>Collection</c> element name the same member, the rule
///   whose element comes first in the XML wins, whichever kind it is, as the ODS/API takes the first
///   element that names a member. The other is dropped. To validate the profile,
///   <c>keepDisplacedRules</c> instead keeps a displaced object or collection rule after the rule
///   that wins, so validation checks it against the member it names as if it applied.</item>
///   <item>Inside a moved rule, at any depth, the first of several object or collection rules that
///   name one member wins the same way. Before the move those rules applied to nothing, and every
///   consumer keys rules by name, so keeping two would fail the first request that reaches the
///   member. <c>keepDisplacedRules</c> keeps the others for validation as above.</item>
///   <item>A moved rule that names a scalar already listed by a <c>Property</c> rule is dropped.</item>
///   <item>Under a write IncludeOnly rule, an <c>Object</c> rule that names an array of scalar
///   items, such as descriptor URIs, is dropped rather than moved, so the write leaves the array out
///   as it did before rules were moved by kind. The relational backend stores only object items.
///   Validation still checks the rule as a collection rule.</item>
///   <item>Under an ExcludeOnly rule, a <c>Property</c> rule that names a collection, or an object
///   that is not a reference object, becomes an IncludeAll rule of that kind with no child rules,
///   unless a rule of that kind already names the member, so the member is excluded in full, as in
///   the ODS/API. Reference objects are found by their full JSON path, from the resource's document
///   references (see <see cref="ProfileStructuralMembers"/>). Validation checks the
///   <c>Property</c> rule as written, and rejects one that names a collection or an embedded object
///   under an IncludeOnly rule.</item>
/// </list>
/// <para>
/// Other <c>Property</c> rules and extension rule names are not changed here; extension names are
/// canonicalized after validation by <see cref="ProfileExtensionCanonicalizer"/>.
/// </para>
/// </remarks>
internal static class ProfileMemberKindCanonicalizer
{
    /// <summary>
    /// Returns a copy of <paramref name="definition"/> whose object and collection rules match the
    /// kind of the members they name, or the original instance when every rule already does.
    /// </summary>
    /// <param name="definition">The profile as parsed.</param>
    /// <param name="effectiveApiSchemaProvider">Provides the schema of each resource.</param>
    /// <param name="keepDisplacedRules">
    /// When true, an object or collection rule that another element of the same member displaces is
    /// kept after the rule that wins instead of being dropped. The result is for validation only: it
    /// can list two rules for one member, which the profile runtime does not accept.
    /// </param>
    public static ProfileDefinition Canonicalize(
        ProfileDefinition definition,
        IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
        bool keepDisplacedRules = false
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
            JsonNode? resourceNode = FindResourceSchemaNode(resourceProfile.ResourceName, projectSchemas);
            JsonObject? rootProperties =
                (resourceNode?["jsonSchemaForInsert"] as JsonObject)?["properties"] as JsonObject;
            IReadOnlySet<string> referenceObjectPaths = resourceNode is null
                ? new HashSet<string>()
                : ProfileStructuralMembers.ReferenceObjectPaths(resourceNode);
            ContentTypeDefinition? read = CanonicalizeContentType(
                resourceProfile.ReadContentType,
                rootProperties,
                new Options(keepDisplacedRules, Readable: true, referenceObjectPaths)
            );
            ContentTypeDefinition? write = CanonicalizeContentType(
                resourceProfile.WriteContentType,
                rootProperties,
                new Options(keepDisplacedRules, Readable: false, referenceObjectPaths)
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

    private static JsonNode? FindResourceSchemaNode(string resourceName, ProjectSchema[] projectSchemas)
    {
        foreach (ProjectSchema projectSchema in projectSchemas)
        {
            JsonNode? resourceNode = projectSchema.FindResourceSchemaNodeByResourceName(
                new ResourceName(resourceName)
            );
            if (resourceNode?["jsonSchemaForInsert"] is JsonObject)
            {
                return resourceNode;
            }
        }

        return null;
    }

    /// <param name="KeepDisplacedRules">See <see cref="Canonicalize"/>.</param>
    /// <param name="Readable">Whether the rules belong to a read content type.</param>
    /// <param name="ReferenceObjectPaths">
    /// The JSON paths of the resource's reference objects, from
    /// <see cref="ProfileStructuralMembers.ReferenceObjectPaths"/>.
    /// </param>
    /// <param name="ResolvesDuplicates">
    /// Whether the rules are inside a rule moved to another kind, where every member that several
    /// object or collection rules name keeps only the first, as a member a moved rule names does.
    /// </param>
    private sealed record Options(
        bool KeepDisplacedRules,
        bool Readable,
        IReadOnlySet<string> ReferenceObjectPaths,
        bool ResolvesDuplicates = false
    )
    {
        /// <summary>
        /// Whether a rule with <paramref name="memberSelection"/> drops its child Object and
        /// Collection rules that name no member: true for a read IncludeAll rule, which keeps every
        /// member, so such a child rule applies to nothing.
        /// </summary>
        public bool DropsAbsentRulesUnder(MemberSelection memberSelection) =>
            Readable && memberSelection == MemberSelection.IncludeAll;

        /// <summary>
        /// Whether a rule with <paramref name="memberSelection"/> drops a child Object rule that
        /// names an array of scalar items: true for a write IncludeOnly rule, outside validation.
        /// Before Object rules were moved by member kind, such a rule left the array out of the
        /// write, and the relational backend cannot store scalar items, so the write keeps leaving
        /// it out.
        /// </summary>
        public bool DropsObjectRulesForScalarArraysUnder(MemberSelection memberSelection) =>
            !Readable && !KeepDisplacedRules && memberSelection == MemberSelection.IncludeOnly;

        /// <summary>
        /// Whether a rule with <paramref name="memberSelection"/> turns each child Property rule
        /// that names a collection or an embedded object into a rule of that kind: true for an
        /// ExcludeOnly rule, outside validation. Validation checks the Property rule as written.
        /// </summary>
        public bool ConvertsStructuralPropertiesUnder(MemberSelection memberSelection) =>
            !KeepDisplacedRules && memberSelection == MemberSelection.ExcludeOnly;
    }

    /// <summary>The rules one profile node lists, with the schema properties at its location.</summary>
    private sealed record Members(
        IReadOnlyList<PropertyRule>? Properties,
        IReadOnlyList<ObjectRule>? Objects,
        IReadOnlyList<CollectionRule>? Collections,
        IReadOnlyList<ExtensionRule>? Extensions
    );

    private static ContentTypeDefinition? CanonicalizeContentType(
        ContentTypeDefinition? contentType,
        JsonObject? schemaProperties,
        Options options
    )
    {
        if (contentType is null)
        {
            return null;
        }

        Members members = new(
            contentType.Properties,
            contentType.Objects,
            contentType.Collections,
            contentType.Extensions
        );
        Members canonical = CanonicalizeMembers(
            members,
            schemaProperties,
            "$",
            options,
            contentType.MemberSelection
        );

        return ReferenceEquals(canonical, members)
            ? contentType
            : contentType with
            {
                Properties = canonical.Properties ?? [],
                Objects = canonical.Objects ?? [],
                Collections = canonical.Collections ?? [],
                Extensions = canonical.Extensions ?? [],
            };
    }

    /// <summary>
    /// Sorts the object and collection rules of one node by the kind of the member each names,
    /// recursing into every rule against its member's schema. Returns <paramref name="members"/>
    /// itself when nothing changes.
    /// </summary>
    /// <param name="members">The rules of the node.</param>
    /// <param name="schemaProperties">The schema properties at the node's location.</param>
    /// <param name="scope">
    /// The JSON path of the node's location, such as <c>$</c>, <c>$.contentStandard</c>,
    /// <c>$.addresses[*]</c> or <c>$._ext.sample</c>.
    /// </param>
    /// <param name="options">How the rules are canonicalized.</param>
    /// <param name="memberSelection">The member selection of the node.</param>
    private static Members CanonicalizeMembers(
        Members members,
        JsonObject? schemaProperties,
        string scope,
        Options options,
        MemberSelection memberSelection
    )
    {
        bool dropAbsentRules = options.DropsAbsentRulesUnder(memberSelection);
        bool changed = false;
        List<PropertyRule> properties = [.. members.Properties ?? []];
        (List<ObjectRule> structuralObjects, List<CollectionRule> structuralCollections) =
            options.ConvertsStructuralPropertiesUnder(memberSelection)
                ? ConvertStructuralProperties(properties, schemaProperties, scope, options)
                : ([], []);
        changed |= structuralObjects.Count + structuralCollections.Count > 0;
        List<ObjectRule> objects = [];
        List<CollectionRule> collections = [];
        List<ObjectRule> movedObjects = [];
        List<CollectionRule> movedCollections = [];
        List<PropertyRule> movedProperties = [];

        foreach (ObjectRule rule in members.Objects ?? [])
        {
            switch (KindOf(schemaProperties, rule.Name))
            {
                case MemberKind.ScalarCollection
                    when options.DropsObjectRulesForScalarArraysUnder(memberSelection):
                    changed = true;
                    break;
                case MemberKind.Collection or MemberKind.ScalarCollection:
                    changed = true;
                    movedCollections.Add(
                        CanonicalizeCollection(
                            new CollectionRule(
                                rule.Name,
                                rule.MemberSelection,
                                rule.LogicalSchema,
                                rule.Properties,
                                rule.NestedObjects,
                                rule.Collections,
                                rule.Extensions,
                                ItemFilter: null
                            )
                            {
                                SourceOrder = rule.SourceOrder,
                            },
                            schemaProperties,
                            scope,
                            options with
                            {
                                ResolvesDuplicates = true,
                            }
                        )
                    );
                    break;
                case MemberKind.Scalar:
                    changed = true;
                    movedProperties.Add(new PropertyRule(rule.Name));
                    break;
                case MemberKind.Unknown when dropAbsentRules:
                    changed = true;
                    break;
                default:
                    ObjectRule canonical = CanonicalizeObject(rule, schemaProperties, scope, options);
                    changed |= !ReferenceEquals(canonical, rule);
                    objects.Add(canonical);
                    break;
            }
        }

        foreach (CollectionRule rule in members.Collections ?? [])
        {
            switch (KindOf(schemaProperties, rule.Name))
            {
                case MemberKind.Object:
                    changed = true;
                    movedObjects.Add(
                        CanonicalizeObject(
                            new ObjectRule(
                                rule.Name,
                                rule.MemberSelection,
                                rule.LogicalSchema,
                                rule.Properties,
                                rule.NestedObjects,
                                rule.NestedCollections,
                                rule.Extensions
                            )
                            {
                                SourceOrder = rule.SourceOrder,
                            },
                            schemaProperties,
                            scope,
                            options with
                            {
                                ResolvesDuplicates = true,
                            }
                        )
                    );
                    break;
                case MemberKind.Scalar:
                    changed = true;
                    movedProperties.Add(new PropertyRule(rule.Name));
                    break;
                case MemberKind.Unknown when dropAbsentRules:
                    changed = true;
                    break;
                default:
                    CollectionRule canonical = CanonicalizeCollection(rule, schemaProperties, scope, options);
                    changed |= !ReferenceEquals(canonical, rule);
                    collections.Add(canonical);
                    break;
            }
        }

        List<ExtensionRule>? extensions = null;
        if (members.Extensions is not null)
        {
            extensions = [];
            foreach (ExtensionRule rule in members.Extensions)
            {
                ExtensionRule canonical = CanonicalizeExtension(rule, schemaProperties, scope, options);
                changed |= !ReferenceEquals(canonical, rule);
                extensions.Add(canonical);
            }
        }

        // Inside a moved rule, a member several rules of one kind name was never reached before the
        // move, so it keeps only the first rule, as the runtime keys rules by name.
        changed |=
            options.ResolvesDuplicates
            && (
                HasDuplicateNames(objects, rule => rule.Name)
                || HasDuplicateNames(collections, rule => rule.Name)
            );

        if (!changed)
        {
            return members;
        }

        objects = MergeBySourceOrder(
            objects,
            movedObjects,
            rule => rule.Name,
            rule => rule.SourceOrder,
            options
        );
        collections = MergeBySourceOrder(
            collections,
            movedCollections,
            rule => rule.Name,
            rule => rule.SourceOrder,
            options
        );

        // A property rule has no child rules to validate, so a displaced one is always dropped.
        AddUnlessNamed(properties, movedProperties, rule => rule.Name);

        // A member an object or collection rule already names keeps that rule. Under ExcludeOnly,
        // both rules exclude the member in full.
        AddUnlessNamed(objects, structuralObjects, rule => rule.Name);
        AddUnlessNamed(collections, structuralCollections, rule => rule.Name);

        return new Members(
            members.Properties is null && properties.Count == 0 ? null : properties,
            members.Objects is null && objects.Count == 0 ? null : objects,
            members.Collections is null && collections.Count == 0 ? null : collections,
            extensions
        );
    }

    /// <summary>
    /// Merges the rules a node lists for one kind with the rules moved to that kind, in XML order.
    /// For a member that a moved rule names, or any member inside a moved rule
    /// (<see cref="Options.ResolvesDuplicates"/>), the rule whose element comes first wins and every
    /// other rule of that member is displaced: dropped, or kept after the winners when
    /// <see cref="Options.KeepDisplacedRules"/> is true. Rules parsed from XML have distinct
    /// positions; rules without one keep the listed rules ahead of the moved ones.
    /// </summary>
    private static List<T> MergeBySourceOrder<T>(
        List<T> listed,
        List<T> moved,
        Func<T, string> nameOf,
        Func<T, int> sourceOrderOf,
        Options options
    )
    {
        // Elsewhere, listed rules of a member no rule moves to are all kept, as they are when no
        // rule moves.
        HashSet<string> movedNames = moved.Select(nameOf).ToHashSet(StringComparer.Ordinal);
        HashSet<string> wonNames = new(StringComparer.Ordinal);
        List<T> winners = [];
        List<T> displaced = [];

        foreach (T rule in listed.Concat(moved).OrderBy(sourceOrderOf))
        {
            string name = nameOf(rule);
            if ((options.ResolvesDuplicates || movedNames.Contains(name)) && !wonNames.Add(name))
            {
                displaced.Add(rule);
                continue;
            }

            winners.Add(rule);
        }

        return options.KeepDisplacedRules ? [.. winners, .. displaced] : winners;
    }

    /// <summary>
    /// Removes from <paramref name="properties"/> each rule that names a collection or an embedded
    /// object, and returns an IncludeAll rule of that kind, with no child rules, for each. As in the
    /// ODS/API, an ExcludeOnly rule then excludes the member in full, because the profile runtime
    /// and request validation find collections and objects among the rules of that kind. A rule that
    /// names a reference object, a descriptor or a scalar stays a Property rule.
    /// </summary>
    private static (List<ObjectRule> Objects, List<CollectionRule> Collections) ConvertStructuralProperties(
        List<PropertyRule> properties,
        JsonObject? schemaProperties,
        string scope,
        Options options
    )
    {
        List<ObjectRule> objects = [];
        List<CollectionRule> collections = [];

        properties.RemoveAll(rule =>
        {
            switch (
                ProfileStructuralMembers.KindOf(
                    schemaProperties,
                    rule.Name,
                    $"{scope}.{rule.Name}",
                    options.ReferenceObjectPaths
                )
            )
            {
                case ProfileStructuralKind.Collection:
                    collections.Add(
                        new CollectionRule(
                            rule.Name,
                            MemberSelection.IncludeAll,
                            LogicalSchema: null,
                            Properties: null,
                            NestedObjects: null,
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        )
                    );
                    return true;
                case ProfileStructuralKind.Object:
                    objects.Add(
                        new ObjectRule(
                            rule.Name,
                            MemberSelection.IncludeAll,
                            LogicalSchema: null,
                            Properties: null,
                            NestedObjects: null,
                            Collections: null,
                            Extensions: null
                        )
                    );
                    return true;
                default:
                    return false;
            }
        });

        return (objects, collections);
    }

    private static bool HasDuplicateNames<T>(List<T> rules, Func<T, string> nameOf) =>
        rules.Select(nameOf).Distinct(StringComparer.Ordinal).Count() != rules.Count;

    private static void AddUnlessNamed<T>(List<T> target, List<T> moved, Func<T, string> nameOf)
    {
        HashSet<string> names = target.Select(nameOf).ToHashSet(StringComparer.Ordinal);
        target.AddRange(moved.Where(rule => names.Add(nameOf(rule))));
    }

    private static ObjectRule CanonicalizeObject(
        ObjectRule rule,
        JsonObject? parentProperties,
        string parentScope,
        Options options
    )
    {
        Members members = new(rule.Properties, rule.NestedObjects, rule.Collections, rule.Extensions);
        Members canonical = CanonicalizeMembers(
            members,
            MemberProperties(parentProperties, rule.Name),
            $"{parentScope}.{rule.Name}",
            options,
            rule.MemberSelection
        );

        return ReferenceEquals(canonical, members)
            ? rule
            : rule with
            {
                Properties = canonical.Properties,
                NestedObjects = canonical.Objects,
                Collections = canonical.Collections,
                Extensions = canonical.Extensions,
            };
    }

    private static CollectionRule CanonicalizeCollection(
        CollectionRule rule,
        JsonObject? parentProperties,
        string parentScope,
        Options options
    )
    {
        Members members = new(rule.Properties, rule.NestedObjects, rule.NestedCollections, rule.Extensions);
        Members canonical = CanonicalizeMembers(
            members,
            CollectionItemProperties(parentProperties, rule.Name),
            $"{parentScope}.{rule.Name}[*]",
            options,
            rule.MemberSelection
        );

        return ReferenceEquals(canonical, members)
            ? rule
            : rule with
            {
                Properties = canonical.Properties,
                NestedObjects = canonical.Objects,
                NestedCollections = canonical.Collections,
                Extensions = canonical.Extensions,
            };
    }

    /// <summary>
    /// Canonicalizes the members of an extension rule against the extension's schema, resolving its
    /// name as <see cref="ProfileExtensionCanonicalizer"/> will. A rule that resolves to no
    /// extension is left as it is.
    /// </summary>
    private static ExtensionRule CanonicalizeExtension(
        ExtensionRule rule,
        JsonObject? parentProperties,
        string parentScope,
        Options options
    )
    {
        if (!TryResolveExtensionKey(ExtensionPropertiesAt(parentProperties), rule.Name, out string key))
        {
            return rule;
        }

        Members members = new(rule.Properties, rule.Objects, rule.Collections, Extensions: null);
        Members canonical = CanonicalizeMembers(
            members,
            MemberProperties(ExtensionPropertiesAt(parentProperties), key),
            $"{parentScope}._ext.{key}",
            options,
            rule.MemberSelection
        );

        return ReferenceEquals(canonical, members)
            ? rule
            : rule with
            {
                Properties = canonical.Properties,
                Objects = canonical.Objects,
                Collections = canonical.Collections,
            };
    }

    private enum MemberKind
    {
        Unknown,
        Scalar,
        Object,
        Collection,

        /// <summary>An array whose items are not objects, such as descriptor URIs.</summary>
        ScalarCollection,
    }

    /// <summary>
    /// Classifies a named member the way scope discovery and request validation do: an array with
    /// an item schema is a collection, an object is an object, and any other declared member is a
    /// scalar. A collection whose items are not objects is told apart only so that
    /// <see cref="Options.DropsObjectRulesForScalarArraysUnder"/> can apply; it is otherwise moved
    /// and kept as any collection.
    /// </summary>
    private static MemberKind KindOf(JsonObject? schemaProperties, string memberName)
    {
        if (schemaProperties?[memberName] is not JsonObject memberSchema)
        {
            return MemberKind.Unknown;
        }

        if (ProfileSchemaKind.IsArray(memberSchema))
        {
            if (memberSchema["items"] is not JsonObject items)
            {
                return MemberKind.Scalar;
            }

            return ProfileSchemaKind.IsObject(items) ? MemberKind.Collection : MemberKind.ScalarCollection;
        }

        return ProfileSchemaKind.IsObject(memberSchema) ? MemberKind.Object : MemberKind.Scalar;
    }
}
