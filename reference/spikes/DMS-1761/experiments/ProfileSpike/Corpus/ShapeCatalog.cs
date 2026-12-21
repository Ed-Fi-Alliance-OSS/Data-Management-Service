// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace ProfileSpike.Corpus;

/// <summary>
/// Enumerates the generated resources and their write profiles. Each resource has one root
/// collection, <c>items</c>. Three factors are crossed in full: the item key (which construct kinds
/// make up the semantic identity), the item filter (what can hide a sibling item), and what is nested
/// under an item. Two more factors, a root object and a root extension, are assigned in rotation so
/// every value of each meets every item key. Nothing here names a bug or a revision.
/// </summary>
public static class ShapeCatalog
{
    public static readonly IReadOnlyList<string> ItemKeys =
    [
        "scalar",
        "descriptor",
        "reference",
        "reference+descriptor",
        "reference+scalar",
    ];

    public static readonly IReadOnlyList<string> ItemFilters = ["none", "key-descriptor", "category"];

    public static readonly IReadOnlyList<string> ItemNestings =
    [
        "none",
        "child-collection",
        "item-extension",
        "item-extension-collection",
    ];

    public static readonly IReadOnlyList<string> RootObjects = ["none", "scalars", "with-collection"];

    public static readonly IReadOnlyList<string> RootExtensions = ["none", "scalars"];

    /// <summary>Descriptor codes that every generated item filter shows.</summary>
    public static readonly IReadOnlyList<string> VisibleCodes = ["A", "B", "C"];

    /// <summary>The descriptor code that every generated item filter hides.</summary>
    public const string HiddenCode = "X";

    public static IReadOnlyList<ResourceShape> Shapes()
    {
        var shapes = new List<ResourceShape>();
        int index = 0;
        foreach (string key in ItemKeys)
        {
            foreach (string filter in ItemFilters)
            {
                if (filter == "key-descriptor" && !key.Contains("descriptor", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (string nesting in ItemNestings)
                {
                    index++;
                    string rootObject = RootObjects[index % RootObjects.Count];
                    string rootExtension = RootExtensions[(index / RootObjects.Count) % RootExtensions.Count];
                    shapes.Add(
                        BuildShape($"Probe{index:D2}", key, filter, nesting, rootObject, rootExtension)
                    );
                }
            }
        }
        return shapes;
    }

    private static ResourceShape BuildShape(
        string resourceName,
        string key,
        string filter,
        string nesting,
        string rootObject,
        string rootExtension
    )
    {
        var itemMembers = new List<ShapeNode>();
        var keyNames = new List<string>();
        foreach (string part in key.Split('+'))
        {
            ShapeNode keyMember = part switch
            {
                "scalar" => new ScalarNode("itemCode"),
                "descriptor" => new DescriptorNode("kindDescriptor", "KindDescriptor"),
                "reference" => new ReferenceNode("targetReference"),
                _ => throw new InvalidOperationException(part),
            };
            itemMembers.Add(keyMember);
            keyNames.Add(keyMember.Name);
        }

        itemMembers.Add(new ScalarNode("itemNote"));
        itemMembers.Add(new ScalarNode("itemExtra"));
        if (filter == "category")
        {
            itemMembers.Add(new DescriptorNode("categoryDescriptor", "CategoryDescriptor"));
        }

        switch (nesting)
        {
            case "child-collection":
                itemMembers.Add(
                    new CollectionNode(
                        "subItems",
                        [new ScalarNode("subCode"), new ScalarNode("subNote")],
                        ["subCode"]
                    )
                );
                break;
            case "item-extension":
                itemMembers.Add(new ExtensionNode([new ScalarNode("extNote"), new ScalarNode("extExtra")]));
                break;
            case "item-extension-collection":
                itemMembers.Add(
                    new ExtensionNode([
                        new ScalarNode("extNote"),
                        new CollectionNode(
                            "extDetails",
                            [new ScalarNode("extDetailCode"), new ScalarNode("extDetailNote")],
                            ["extDetailCode"]
                        ),
                    ])
                );
                break;
        }

        var rootMembers = new List<ShapeNode>
        {
            new ScalarNode("rootNote"),
            new ScalarNode("rootExtra"),
            new CollectionNode("items", itemMembers, keyNames),
        };

        switch (rootObject)
        {
            case "scalars":
                rootMembers.Add(
                    new ObjectNode("detail", [new ScalarNode("detailNote"), new ScalarNode("detailExtra")])
                );
                break;
            case "with-collection":
                rootMembers.Add(
                    new ObjectNode(
                        "detail",
                        [
                            new ScalarNode("detailNote"),
                            new ScalarNode("detailExtra"),
                            new CollectionNode(
                                "lines",
                                [new ScalarNode("lineCode"), new ScalarNode("lineNote")],
                                ["lineCode"]
                            ),
                        ]
                    )
                );
                break;
        }

        if (rootExtension == "scalars")
        {
            rootMembers.Add(
                new ExtensionNode([new ScalarNode("rootExtNote"), new ScalarNode("rootExtExtra")])
            );
        }

        return new ResourceShape(
            resourceName,
            rootMembers,
            new Dictionary<string, string>
            {
                ["itemKey"] = key,
                ["itemFilter"] = filter,
                ["itemNesting"] = nesting,
                ["rootObject"] = rootObject,
                ["rootExtension"] = rootExtension,
            }
        );
    }

    /// <summary>
    /// The write profiles for a resource. Each family varies one or two scopes from an IncludeAll
    /// baseline, and every family that leaves the items visible also carries the resource's item
    /// filter, so hidden siblings meet every other rule. IncludeOnly rules list the item key members
    /// explicitly, which keeps the profiles valid at revisions that do not add them implicitly.
    /// </summary>
    public static IReadOnlyList<ProfileShape> Profiles(ResourceShape shape)
    {
        CollectionNode items = (CollectionNode)shape.Members.Single(member => member.Name == "items");
        string filter = shape.Factors["itemFilter"];
        ShapeNode? nested = items.Members.FirstOrDefault(member => member is CollectionNode or ExtensionNode);
        bool hasObject = shape.Factors["rootObject"] != "none";
        bool hasRootExtension = shape.Factors["rootExtension"] != "none";

        ItemFilter? Filter(FilterMode mode) =>
            filter switch
            {
                "none" => null,
                _ => new ItemFilter(
                    filter == "key-descriptor" ? "kindDescriptor" : "categoryDescriptor",
                    mode,
                    mode == FilterMode.IncludeOnly
                        ? [.. VisibleCodes.Select(code => Uri(filter, code))]
                        : [Uri(filter, HiddenCode)]
                ),
            };

        ScopeRule ItemsRule(
            Selection selection,
            IEnumerable<string> properties,
            FilterMode mode,
            Dictionary<string, ScopeRule>? children = null
        ) => new(selection, [.. properties], children ?? [], Filter(mode));

        ScopeRule Root(
            Selection selection,
            IEnumerable<string> properties,
            Dictionary<string, ScopeRule> children
        ) => new(selection, [.. properties], children);

        var profiles = new List<(string Family, ScopeRule Root)> { ("all", ScopeRule.IncludeAll()) };

        if (filter != "none")
        {
            profiles.Add(
                (
                    "filter",
                    Root(
                        Selection.IncludeAll,
                        [],
                        new() { ["items"] = ItemsRule(Selection.IncludeAll, [], FilterMode.IncludeOnly) }
                    )
                )
            );
        }

        profiles.Add(
            (
                "item-exclude",
                Root(
                    Selection.IncludeAll,
                    [],
                    new()
                    {
                        ["items"] = ItemsRule(Selection.ExcludeOnly, ["itemExtra"], FilterMode.ExcludeOnly),
                    }
                )
            )
        );

        profiles.Add(
            (
                "item-include",
                Root(
                    Selection.IncludeAll,
                    [],
                    new()
                    {
                        // The filtered member must stay visible: an item without it fails an IncludeOnly filter.
                        ["items"] = ItemsRule(
                            Selection.IncludeOnly,
                            [
                                .. items.KeyNames,
                                "itemNote",
                                .. filter == "category" ? ["categoryDescriptor"] : Array.Empty<string>(),
                            ],
                            FilterMode.IncludeOnly
                        ),
                    }
                )
            )
        );

        if (nested is not null)
        {
            ScopeRule partial = nested switch
            {
                CollectionNode => new ScopeRule(
                    Selection.ExcludeOnly,
                    ["subNote"],
                    new Dictionary<string, ScopeRule>()
                ),
                ExtensionNode extension when extension.Members.Any(member => member is CollectionNode) =>
                    new ScopeRule(
                        Selection.IncludeAll,
                        [],
                        new Dictionary<string, ScopeRule>
                        {
                            ["extDetails"] = new(
                                Selection.ExcludeOnly,
                                ["extDetailNote"],
                                new Dictionary<string, ScopeRule>()
                            ),
                        }
                    ),
                _ => new ScopeRule(Selection.ExcludeOnly, ["extExtra"], new Dictionary<string, ScopeRule>()),
            };

            profiles.Add(
                (
                    "nested-partial",
                    Root(
                        Selection.IncludeAll,
                        [],
                        new()
                        {
                            ["items"] = ItemsRule(
                                Selection.IncludeAll,
                                [],
                                FilterMode.ExcludeOnly,
                                new() { [nested.Name] = partial }
                            ),
                        }
                    )
                )
            );

            profiles.Add(
                (
                    "nested-hidden",
                    Root(
                        Selection.IncludeAll,
                        [],
                        new()
                        {
                            ["items"] = ItemsRule(
                                Selection.ExcludeOnly,
                                [],
                                FilterMode.IncludeOnly,
                                new() { [nested.Name] = ScopeRule.IncludeAll() }
                            ),
                        }
                    )
                )
            );
        }

        profiles.Add(
            (
                "root-include",
                Root(
                    Selection.IncludeOnly,
                    [ResourceShape.IdentityName, ResourceShape.MarkerName, "rootNote"],
                    new() { ["items"] = ItemsRule(Selection.IncludeAll, [], FilterMode.ExcludeOnly) }
                )
            )
        );

        if (hasObject)
        {
            profiles.Add(
                (
                    "object-include",
                    Root(
                        Selection.IncludeAll,
                        [],
                        new()
                        {
                            ["detail"] = new ScopeRule(
                                Selection.IncludeOnly,
                                ["detailNote"],
                                new Dictionary<string, ScopeRule>()
                            ),
                            ["items"] = ItemsRule(Selection.IncludeAll, [], FilterMode.IncludeOnly),
                        }
                    )
                )
            );
            // An IncludeOnly parent that names the inlined object with an Object rule of its own.
            profiles.Add(
                (
                    "object-named",
                    Root(
                        Selection.IncludeOnly,
                        [ResourceShape.IdentityName, ResourceShape.MarkerName, "rootNote"],
                        new()
                        {
                            ["detail"] = ScopeRule.IncludeAll(),
                            ["items"] = ItemsRule(Selection.IncludeAll, [], FilterMode.ExcludeOnly),
                        }
                    )
                )
            );
            profiles.Add(
                (
                    "object-unnamed",
                    Root(
                        Selection.ExcludeOnly,
                        ["rootExtra"],
                        new() { ["items"] = ItemsRule(Selection.IncludeAll, [], FilterMode.ExcludeOnly) }
                    )
                )
            );
            profiles.Add(
                (
                    "object-hidden",
                    Root(Selection.ExcludeOnly, [], new() { ["detail"] = ScopeRule.IncludeAll() })
                )
            );
        }

        if (hasRootExtension)
        {
            profiles.Add(
                (
                    "rootext-exclude",
                    Root(
                        Selection.IncludeAll,
                        [],
                        new()
                        {
                            [ExtensionNode.ProjectKey] = new ScopeRule(
                                Selection.ExcludeOnly,
                                ["rootExtExtra"],
                                new Dictionary<string, ScopeRule>()
                            ),
                            ["items"] = ItemsRule(Selection.IncludeAll, [], FilterMode.IncludeOnly),
                        }
                    )
                )
            );
            profiles.Add(
                (
                    "rootext-hidden",
                    Root(
                        Selection.ExcludeOnly,
                        [],
                        new() { [ExtensionNode.ProjectKey] = ScopeRule.IncludeAll() }
                    )
                )
            );
        }

        return
        [
            .. profiles.Select(profile => new ProfileShape(
                $"{shape.ResourceName}-{profile.Family}",
                profile.Family,
                profile.Root
            )),
        ];
    }

    private static string Uri(string filter, string code) =>
        SchemaEmitter.DescriptorUri(
            filter == "key-descriptor" ? "KindDescriptor" : "CategoryDescriptor",
            code
        );
}
