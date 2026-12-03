// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Derives ScopeInstanceAddress and CollectionRowAddress from a pre-indexed compiled
/// scope catalog plus caller-provided JSON context, implementing the normative 7-step
/// algorithm from profiles.md.
/// </summary>
public class AddressDerivationEngine(IReadOnlyList<CompiledScopeDescriptor> scopeCatalog)
{
    private readonly IReadOnlyDictionary<string, CompiledScopeDescriptor> _scopesByJsonScope =
        scopeCatalog.ToDictionary(s => s.JsonScope);

    /// <summary>
    /// Derives a ScopeInstanceAddress for a non-collection scope.
    /// </summary>
    /// <param name="jsonScope">The compiled JsonScope to address.</param>
    /// <param name="ancestorItems">
    /// Caller-provided concrete collection items on the traversal path, one per
    /// ancestor collection scope.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the scope is not found in the catalog or is a Collection scope.
    /// </exception>
    public ScopeInstanceAddress DeriveScopeInstanceAddress(
        string jsonScope,
        IReadOnlyList<AncestorItemContext> ancestorItems
    )
    {
        var descriptor = ResolveDescriptor(jsonScope);

        if (descriptor.ScopeKind == ScopeKind.Collection)
        {
            throw new InvalidOperationException(
                $"Cannot derive ScopeInstanceAddress for Collection scope '{jsonScope}'. "
                    + "Use DeriveCollectionRowAddress instead."
            );
        }

        var ancestors = DeriveAncestorCollectionInstances(
            descriptor.CollectionAncestorsInOrder,
            ancestorItems
        );
        return new ScopeInstanceAddress(jsonScope, ancestors);
    }

    /// <summary>
    /// Derives a CollectionRowAddress for a collection scope item.
    /// </summary>
    /// <param name="jsonScope">The compiled JsonScope of the collection.</param>
    /// <param name="collectionItem">The concrete JSON collection item being addressed.</param>
    /// <param name="ancestorItems">
    /// Caller-provided concrete collection items on the traversal path, one per
    /// ancestor collection scope.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the scope is not found or is not a Collection scope.
    /// </exception>
    public CollectionRowAddress DeriveCollectionRowAddress(
        string jsonScope,
        JsonNode collectionItem,
        IReadOnlyList<AncestorItemContext> ancestorItems
    )
    {
        var descriptor = ResolveDescriptor(jsonScope);

        if (descriptor.ScopeKind != ScopeKind.Collection)
        {
            throw new InvalidOperationException(
                $"Cannot derive CollectionRowAddress for non-Collection scope '{jsonScope}'. "
                    + "Use DeriveScopeInstanceAddress instead."
            );
        }

        var parentAddress = DeriveParentAddress(descriptor.ImmediateParentJsonScope!, ancestorItems);

        var semanticIdentity = ReadSemanticIdentity(
            descriptor.SemanticIdentityRelativePathsInOrder,
            collectionItem
        );

        return new CollectionRowAddress(jsonScope, parentAddress, semanticIdentity);
    }

    /// <summary>
    /// Derives the parent ScopeInstanceAddress for a collection row.
    /// When the immediate parent is itself a collection scope, the parent address
    /// carries the collection's JsonScope and includes the collection instance itself
    /// as the last entry in AncestorCollectionInstances.
    /// </summary>
    private ScopeInstanceAddress DeriveParentAddress(
        string parentJsonScope,
        IReadOnlyList<AncestorItemContext> ancestorItems
    )
    {
        var parentDescriptor = ResolveDescriptor(parentJsonScope);

        if (parentDescriptor.ScopeKind != ScopeKind.Collection)
        {
            // Non-collection parent: standard path
            return DeriveScopeInstanceAddress(parentJsonScope, ancestorItems);
        }

        // Collection parent: build ancestors = parent's own ancestors + the parent instance itself
        var parentAncestors = DeriveAncestorCollectionInstances(
            parentDescriptor.CollectionAncestorsInOrder,
            ancestorItems
        );

        var parentItem = FindAncestorItem(parentJsonScope, ancestorItems);
        var parentIdentity = ReadSemanticIdentity(
            parentDescriptor.SemanticIdentityRelativePathsInOrder,
            parentItem
        );
        var parentInstance = new AncestorCollectionInstance(parentJsonScope, parentIdentity);

        var combined = parentAncestors.Add(parentInstance);
        return new ScopeInstanceAddress(parentJsonScope, combined);
    }

    /// <summary>
    /// Returns whether the specified scope has collection ancestors in its traversal path.
    /// Scopes with collection ancestors require concrete ancestor item context for address
    /// derivation and cannot be addressed with an empty ancestor list.
    /// </summary>
    public bool HasCollectionAncestors(string jsonScope) =>
        _scopesByJsonScope.TryGetValue(jsonScope, out var descriptor)
        && !descriptor.CollectionAncestorsInOrder.IsEmpty;

    private CompiledScopeDescriptor ResolveDescriptor(string jsonScope)
    {
        if (!_scopesByJsonScope.TryGetValue(jsonScope, out var descriptor))
        {
            throw new InvalidOperationException(
                $"Compiled scope descriptor not found for JsonScope '{jsonScope}'."
            );
        }
        return descriptor;
    }

    private ImmutableArray<AncestorCollectionInstance> DeriveAncestorCollectionInstances(
        ImmutableArray<string> collectionAncestorsInOrder,
        IReadOnlyList<AncestorItemContext> ancestorItems
    )
    {
        if (collectionAncestorsInOrder.IsEmpty)
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<AncestorCollectionInstance>(
            collectionAncestorsInOrder.Length
        );

        foreach (var ancestorJsonScope in collectionAncestorsInOrder)
        {
            var ancestorDescriptor = ResolveDescriptor(ancestorJsonScope);

            var ancestorItem = FindAncestorItem(ancestorJsonScope, ancestorItems);

            var identity = ReadSemanticIdentity(
                ancestorDescriptor.SemanticIdentityRelativePathsInOrder,
                ancestorItem
            );

            builder.Add(new AncestorCollectionInstance(ancestorJsonScope, identity));
        }

        return builder.MoveToImmutable();
    }

    private static JsonNode FindAncestorItem(
        string ancestorJsonScope,
        IReadOnlyList<AncestorItemContext> ancestorItems
    )
    {
        for (int i = 0; i < ancestorItems.Count; i++)
        {
            if (ancestorItems[i].JsonScope == ancestorJsonScope)
            {
                return ancestorItems[i].Item;
            }
        }

        throw new InvalidOperationException(
            $"No AncestorItemContext provided for ancestor collection scope '{ancestorJsonScope}'."
        );
    }

    private static ImmutableArray<SemanticIdentityPart> ReadSemanticIdentity(
        ImmutableArray<string> relativePathsInOrder,
        JsonNode item
    )
    {
        if (relativePathsInOrder.IsEmpty)
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<SemanticIdentityPart>(relativePathsInOrder.Length);

        foreach (var relativePath in relativePathsInOrder)
        {
            // A scalar item, such as a descriptor URI, is keyed by its own value, bound at the
            // item's scope root.
            if (relativePath == "$")
            {
                builder.Add(new SemanticIdentityPart(relativePath, item.DeepClone(), true));
                continue;
            }

            if (TryNavigateRelativePath(item, relativePath, out var present, out var leaf))
            {
                builder.Add(new SemanticIdentityPart(relativePath, leaf?.DeepClone(), present));
            }
            else
            {
                builder.Add(new SemanticIdentityPart(relativePath, null, false));
            }
        }

        return builder.MoveToImmutable();
    }

    private static bool TryNavigateRelativePath(
        JsonNode startNode,
        string relativePath,
        out bool present,
        out JsonNode? leafValue
    )
    {
        present = false;
        leafValue = null;

        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        var segments = relativePath.Split('.');
        JsonNode? cursor = startNode;

        for (var i = 0; i < segments.Length; i++)
        {
            if (cursor is not JsonObject objNode)
            {
                return false;
            }

            if (!objNode.TryGetPropertyValue(segments[i], out var next))
            {
                return false;
            }

            if (i == segments.Length - 1)
            {
                present = true;
                leafValue = next;
                return true;
            }

            cursor = next;
        }

        return false;
    }
}
