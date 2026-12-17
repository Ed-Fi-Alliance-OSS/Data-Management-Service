// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace ProfileSpike.Corpus;

/// <summary>
/// A member of a generated resource. The same tree drives the ApiSchema, the profile XML, the
/// documents and the expectations, so the four always agree.
/// </summary>
public abstract record ShapeNode(string Name);

/// <summary>An optional string scalar.</summary>
public sealed record ScalarNode(string Name) : ShapeNode(Name);

/// <summary>A descriptor-valued member, stored as a descriptor id.</summary>
public sealed record DescriptorNode(string Name, string DescriptorResource) : ShapeNode(Name);

/// <summary>
/// A reference to a <c>Target</c> document, whose identity is the single string part
/// <c>targetCode</c>. Several references may point at the same target document.
/// </summary>
public sealed record ReferenceNode(string Name) : ShapeNode(Name)
{
    public const string TargetIdentityName = "targetCode";
}

/// <summary>An optional embedded object, inlined into its parent table.</summary>
public sealed record ObjectNode(string Name, IReadOnlyList<ShapeNode> Members) : ShapeNode(Name);

/// <summary>
/// An optional collection whose items are matched by <see cref="KeyNames"/>: the names of scalar,
/// descriptor or reference members of the item.
/// </summary>
public sealed record CollectionNode(
    string Name,
    IReadOnlyList<ShapeNode> Members,
    IReadOnlyList<string> KeyNames
) : ShapeNode(Name);

/// <summary>
/// The extension project's members at this site, written as <c>_ext.spike</c>.
/// </summary>
public sealed record ExtensionNode(IReadOnlyList<ShapeNode> Members) : ShapeNode(ExtensionNode.ProjectKey)
{
    public const string ProjectKey = "spike";
}

/// <summary>
/// A generated resource. Every resource has the string identity <c>documentKey</c> and the visible
/// scalar <c>marker</c>, which each update changes so that a case can prove the update reached storage.
/// </summary>
public sealed record ResourceShape(
    string ResourceName,
    IReadOnlyList<ShapeNode> Members,
    IReadOnlyDictionary<string, string> Factors
)
{
    public const string IdentityName = "documentKey";
    public const string MarkerName = "marker";

    public string EndpointName => char.ToLowerInvariant(ResourceName[0]) + ResourceName[1..] + "s";
}

public enum Selection
{
    IncludeAll,
    IncludeOnly,
    ExcludeOnly,
}

public enum FilterMode
{
    IncludeOnly,
    ExcludeOnly,
}

/// <summary>An item value filter on a descriptor member of the collection item.</summary>
public sealed record ItemFilter(string PropertyName, FilterMode Mode, IReadOnlyList<string> Values);

/// <summary>
/// A profile rule for one scope. <see cref="Children"/> holds the rules for child objects,
/// collections and extensions by member name; the extension's name is
/// <see cref="ExtensionNode.ProjectKey"/>.
/// </summary>
public sealed record ScopeRule(
    Selection Selection,
    IReadOnlyList<string> Properties,
    IReadOnlyDictionary<string, ScopeRule> Children,
    ItemFilter? Filter = null
)
{
    public static ScopeRule IncludeAll() =>
        new(Selection.IncludeAll, [], new Dictionary<string, ScopeRule>());
}

/// <summary>A generated write profile for one resource.</summary>
public sealed record ProfileShape(string Name, string Family, ScopeRule Root);
