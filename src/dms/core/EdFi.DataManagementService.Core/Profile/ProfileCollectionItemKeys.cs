// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// A key member of a collection item. <paramref name="ItemPrefix"/> is the path of the item it
/// keys, such as <c>$.addresses[].</c>, and <paramref name="KeyPath"/> the key member's path
/// beneath it, such as <c>$.addresses[].city</c>, or the item's own path, such as
/// <c>$.gradeLevelDescriptors[]</c>, when a scalar item is its own key. Collection segments are
/// written <c>[]</c>.
/// </summary>
internal sealed record CollectionItemKeyPath(string ItemPrefix, string KeyPath);

/// <summary>
/// The key members of every collection item of every concrete resource, as the compiled relational
/// model resolves them. The model decides each collection's semantic identity once, from an array
/// uniqueness constraint, including one an extension declares and aligns to a base collection,
/// or, for a collection with none, from the identity of its one document reference. Profile
/// loading reads that result rather than inferring keys from the API schema: validation checks
/// ExcludeOnly rules against it, and <see cref="ProfileCollectionItemKeyIncluder"/> adds the keys
/// an IncludeOnly collection rule leaves out. Request validation reads the keys of the requested
/// resource alone (<see cref="KeyPathsOf"/>), so they stay required in the items of a collection
/// that an IncludeOnly rule leaves out (see <see cref="ProfileExcludedRequestMembers"/>).
/// </summary>
internal sealed class ProfileCollectionItemKeys
{
    private readonly IReadOnlyDictionary<
        QualifiedResourceName,
        IReadOnlyList<CollectionItemKeyPath>
    > _keysByResource;

    private ProfileCollectionItemKeys(
        IReadOnlyDictionary<QualifiedResourceName, IReadOnlyList<CollectionItemKeyPath>> keysByResource
    )
    {
        _keysByResource = keysByResource;
    }

    /// <summary>
    /// Reads the semantic identity bindings of every persisted collection scope in
    /// <paramref name="model"/>. A binding's path is relative to its table's JSON scope.
    /// </summary>
    public static ProfileCollectionItemKeys FromModel(DerivedRelationalModelSet model)
    {
        Dictionary<QualifiedResourceName, IReadOnlyList<CollectionItemKeyPath>> keysByResource = [];

        foreach (ConcreteResourceModel resource in model.ConcreteResourcesInNameOrder)
        {
            keysByResource[resource.ResourceKey.Resource] = KeyPathsOf(resource);
        }

        return new ProfileCollectionItemKeys(keysByResource);
    }

    /// <summary>
    /// Reads the semantic identity bindings of every persisted collection scope of one compiled
    /// resource. A binding's path is relative to its table's JSON scope.
    /// </summary>
    public static IReadOnlyList<CollectionItemKeyPath> KeyPathsOf(ConcreteResourceModel resource)
    {
        List<CollectionItemKeyPath> keyPaths = [];

        foreach (DbTableModel table in resource.RelationalModel.TablesInDependencyOrder)
        {
            string itemPath = ToProfilePath(table.JsonScope.Canonical);
            string itemPrefix = $"{itemPath}.";

            foreach (
                CollectionSemanticIdentityBinding binding in table.IdentityMetadata.SemanticIdentityBindings
            )
            {
                // A relative path is written from the scope's own root, such as $.city. A scalar
                // item, such as a descriptor URI, is keyed by its own value, written $: the key
                // is the item itself, which only a rule listing the whole collection reaches.
                string relativePath = ToProfilePath(binding.RelativePath.Canonical);
                keyPaths.Add(
                    new CollectionItemKeyPath(
                        itemPrefix,
                        relativePath == "$" ? itemPath : itemPrefix + relativePath[2..]
                    )
                );
            }
        }

        return keyPaths;
    }

    /// <summary>
    /// Keys given directly, for tests of validation that do not compile a relational model.
    /// </summary>
    internal static ProfileCollectionItemKeys From(
        IReadOnlyDictionary<QualifiedResourceName, IReadOnlyList<CollectionItemKeyPath>> keysByResource
    ) => new(keysByResource);

    /// <summary>
    /// The key members of <paramref name="resource"/>'s collection items; false when the compiled
    /// model has no such concrete resource.
    /// </summary>
    public bool TryGetKeyPaths(
        QualifiedResourceName resource,
        out IReadOnlyList<CollectionItemKeyPath> keyPaths
    )
    {
        if (_keysByResource.TryGetValue(resource, out IReadOnlyList<CollectionItemKeyPath>? found))
        {
            keyPaths = found;
            return true;
        }

        keyPaths = [];
        return false;
    }

    private static string ToProfilePath(string canonicalJsonPath) =>
        canonicalJsonPath.Replace("[*]", "[]", StringComparison.Ordinal);
}
