// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Captures the member-level filter for a single scope: which properties are
/// explicitly named and whether the filter is include-only or exclude-only
/// (or include-all with nothing explicit).
/// </summary>
/// <param name="Mode">The member selection mode for the scope.</param>
/// <param name="ExplicitNames">
/// For IncludeOnly: the set of included property names.
/// For ExcludeOnly: the set of excluded property names.
/// For IncludeAll: empty.
/// </param>
public readonly record struct ScopeMemberFilter(MemberSelection Mode, IReadOnlySet<string> ExplicitNames);

/// <summary>
/// Pre-computes and caches profile visibility for every compiled scope in a resource's
/// scope catalog relative to a writable profile's <see cref="ContentTypeDefinition"/>.
/// Shared primitive consumed by C3 (request validation), C5 (pipeline orchestration),
/// and C6 (stored-state projection).
/// </summary>
public sealed class ProfileVisibilityClassifier
{
    // -----------------------------------------------------------------------
    //  Private cache types
    // -----------------------------------------------------------------------

    /// <summary>
    /// Cached result for a single compiled scope.
    /// </summary>
    /// <param name="IsHidden">True when the profile's member selection hides this scope.</param>
    /// <param name="Node">The navigator result; null when hidden.</param>
    /// <param name="ItemFilter">The collection item filter, or null if none applies.</param>
    private sealed record CachedScopeEntry(
        bool IsHidden,
        ProfileTreeNode? Node,
        CollectionItemFilter? ItemFilter
    );

    // -----------------------------------------------------------------------
    //  Fields
    // -----------------------------------------------------------------------

    private readonly Dictionary<string, CachedScopeEntry> _cache;
    private readonly Dictionary<string, ScopeKind> _scopeKinds;
    private readonly Dictionary<string, List<string>> _childNonCollectionScopes;

    // -----------------------------------------------------------------------
    //  Constructor
    // -----------------------------------------------------------------------

    /// <summary>
    /// Initializes the classifier by pre-computing visibility for every scope in
    /// <paramref name="scopeCatalog"/> against the supplied writable profile definition.
    /// </summary>
    /// <param name="writeContentType">
    /// The writable profile's content-type definition that controls member visibility.
    /// </param>
    /// <param name="scopeCatalog">
    /// The compiled scope descriptors for the resource; determines which scopes exist
    /// and their structural relationships.
    /// </param>
    /// <param name="resourceIdentityJsonPaths">
    /// The resource's identity JSON paths. An object listed in an ExcludeOnly rule stays visible
    /// when it carries resource identity (see <see cref="ProfileTreeNavigator"/>). Null or empty
    /// means no object carries identity.
    /// </param>
    public ProfileVisibilityClassifier(
        ContentTypeDefinition writeContentType,
        IReadOnlyList<CompiledScopeDescriptor> scopeCatalog,
        IReadOnlyList<string>? resourceIdentityJsonPaths = null
    )
    {
        ArgumentNullException.ThrowIfNull(writeContentType);
        ArgumentNullException.ThrowIfNull(scopeCatalog);

        var navigator = new ProfileTreeNavigator(writeContentType, resourceIdentityJsonPaths);

        _cache = new Dictionary<string, CachedScopeEntry>(scopeCatalog.Count);
        _scopeKinds = new Dictionary<string, ScopeKind>(scopeCatalog.Count);
        _childNonCollectionScopes = [];

        foreach (CompiledScopeDescriptor scope in scopeCatalog)
        {
            _scopeKinds[scope.JsonScope] = scope.ScopeKind;

            ProfileTreeNode? node = navigator.Navigate(scope.JsonScope);
            bool isHidden = node is null;

            CollectionItemFilter? itemFilter = null;
            if (!isHidden && scope.ScopeKind == ScopeKind.Collection)
            {
                itemFilter = ResolveItemFilter(navigator, scope.JsonScope);
            }

            _cache[scope.JsonScope] = new CachedScopeEntry(isHidden, node, itemFilter);

            // Build parent → child non-collection scope lookup
            if (scope.ScopeKind == ScopeKind.NonCollection && scope.ImmediateParentJsonScope is not null)
            {
                if (
                    !_childNonCollectionScopes.TryGetValue(
                        scope.ImmediateParentJsonScope,
                        out List<string>? children
                    )
                )
                {
                    children = [];
                    _childNonCollectionScopes[scope.ImmediateParentJsonScope] = children;
                }
                children.Add(scope.JsonScope);
            }
        }
    }

    // -----------------------------------------------------------------------
    //  Public API
    // -----------------------------------------------------------------------

    /// <summary>
    /// Classifies the visibility of a compiled scope given optionally present scope data.
    /// </summary>
    /// <param name="jsonScope">The compiled scope identifier (e.g. "$", "$.classPeriods[*]").</param>
    /// <param name="scopeData">
    /// The JSON node representing the scope's data in the current document, or null if absent.
    /// </param>
    /// <returns>
    /// <see cref="ProfileVisibilityKind.Hidden"/> when the profile excludes the scope;
    /// <see cref="ProfileVisibilityKind.VisiblePresent"/> when visible and data is present;
    /// <see cref="ProfileVisibilityKind.VisibleAbsent"/> when visible but data is absent.
    /// </returns>
    /// <exception cref="KeyNotFoundException">
    /// Thrown when <paramref name="jsonScope"/> is not in the scope catalog this classifier
    /// was constructed with.
    /// </exception>
    public ProfileVisibilityKind ClassifyScope(string jsonScope, JsonNode? scopeData)
    {
        CachedScopeEntry entry = _cache[jsonScope];

        if (entry.IsHidden)
        {
            return ProfileVisibilityKind.Hidden;
        }

        return scopeData is not null
            ? ProfileVisibilityKind.VisiblePresent
            : ProfileVisibilityKind.VisibleAbsent;
    }

    /// <summary>
    /// Determines whether a collection item passes the profile's item-level filter for
    /// the specified collection scope.
    /// </summary>
    /// <param name="jsonScope">
    /// The compiled scope identifier for the collection (e.g. "$.addresses[*]").
    /// </param>
    /// <param name="collectionItem">The JSON node representing a single collection item.</param>
    /// <returns>
    /// True when the item should be included (no filter, or filter is satisfied);
    /// false when the item should be excluded.
    /// </returns>
    public bool PassesCollectionItemFilter(string jsonScope, JsonNode collectionItem)
    {
        CachedScopeEntry entry = _cache[jsonScope];

        if (entry.ItemFilter is null)
        {
            return true;
        }

        CollectionItemFilter filter = entry.ItemFilter;
        string? itemValue = collectionItem[filter.PropertyName]?.GetValue<string>();

        if (itemValue is null)
        {
            // No value for the filter property
            return filter.FilterMode == FilterMode.ExcludeOnly;
        }

        bool matchesFilter = filter.Values.Contains(itemValue);

        return filter.FilterMode switch
        {
            FilterMode.IncludeOnly => matchesFilter,
            FilterMode.ExcludeOnly => !matchesFilter,
            _ => true,
        };
    }

    /// <summary>
    /// Returns the collection item value filter for the specified collection scope,
    /// or null when the scope has no item filter (or is hidden). Used to attach
    /// filter metadata to value-filter validation failures.
    /// </summary>
    /// <param name="jsonScope">The compiled scope identifier for the collection.</param>
    public CollectionItemFilter? GetCollectionItemFilter(string jsonScope) => _cache[jsonScope].ItemFilter;

    /// <summary>
    /// Returns the member names explicitly included at the specified scope as
    /// <c>&lt;Collection&gt;</c>, <c>&lt;Object&gt;</c>, or <c>&lt;Extension&gt;</c> rules
    /// (as opposed to scalar <c>&lt;Property&gt;</c> rules, which appear in the
    /// <see cref="ScopeMemberFilter.ExplicitNames"/> set). Empty when the scope is hidden, and
    /// empty under ExcludeOnly, where the listed members are excluded rather than included.
    /// </summary>
    /// <remarks>
    /// Creatability uses this so that required members included via a collection/object/extension
    /// rule are treated as visible. The scalar member filter only knows property names, so without
    /// this a required collection or embedded object included via its own rule would be
    /// misclassified as hidden.
    /// </remarks>
    /// <param name="jsonScope">The compiled scope identifier.</param>
    public IReadOnlySet<string> GetExplicitChildMemberNames(string jsonScope)
    {
        CachedScopeEntry entry = _cache[jsonScope];

        if (entry.IsHidden || entry.Node is null)
        {
            return _emptyChildMemberNames;
        }

        ProfileTreeNode node = entry.Node.Value;

        // An ExcludeOnly rule excludes the collections, objects and extensions it lists, so
        // none of them is visible.
        if (node.MemberSelection == MemberSelection.ExcludeOnly)
        {
            return _emptyChildMemberNames;
        }

        // A listed name whose scope the catalog holds as another kind names a member of another
        // kind, so the element is ignored (see ContentTypeScopeDiscovery).
        var names = new HashSet<string>(
            node.CollectionsByName.Keys.Where(name =>
                IsScopeOfKind($"{jsonScope}.{name}[*]", ScopeKind.Collection)
            )
        );
        names.UnionWith(
            node.ObjectsByName.Keys.Where(name =>
                IsScopeOfKind($"{jsonScope}.{name}", ScopeKind.NonCollection)
            )
        );
        if (node.ExtensionsByName is not null)
        {
            names.UnionWith(node.ExtensionsByName.Keys);
        }
        return names;
    }

    private static readonly IReadOnlySet<string> _emptyChildMemberNames = new HashSet<string>();

    /// <summary>
    /// Returns the member filter for the specified scope, describing which properties
    /// are explicitly named and whether the mode is include-only, exclude-only, or
    /// include-all.
    /// </summary>
    /// <param name="jsonScope">The compiled scope identifier.</param>
    /// <returns>
    /// A <see cref="ScopeMemberFilter"/> with <see cref="MemberSelection.IncludeAll"/> and an
    /// empty name set when the scope is hidden or the node is null (safe default for hidden scopes).
    /// </returns>
    public ScopeMemberFilter GetMemberFilter(string jsonScope)
    {
        CachedScopeEntry entry = _cache[jsonScope];

        if (entry.IsHidden || entry.Node is null)
        {
            return new ScopeMemberFilter(MemberSelection.IncludeAll, new HashSet<string>());
        }

        return new ScopeMemberFilter(
            entry.Node.Value.MemberSelection,
            entry.Node.Value.ExplicitPropertyNames
        );
    }

    /// <summary>
    /// Returns the member filter that creatability checks required members against. It is
    /// <see cref="GetMemberFilter"/> plus, under ExcludeOnly, the names of the collections and
    /// objects the rule lists, which the rule excludes in full. A listed object that carries
    /// resource identity stays visible, so its name is not added. Nor is a listed name whose
    /// scope the catalog lacks or holds as another kind: the schema does not declare that member
    /// as the element's kind, so the element is ignored (see <see cref="ContentTypeScopeDiscovery"/>).
    /// </summary>
    /// <remarks>
    /// The listed names stay out of <see cref="GetMemberFilter"/>: each listed member is its own
    /// hidden scope, and the backend preserves its bindings under that scope rather than as
    /// hidden member paths of the parent.
    /// </remarks>
    /// <param name="jsonScope">The compiled scope identifier.</param>
    public ScopeMemberFilter GetCreatabilityMemberFilter(string jsonScope)
    {
        ScopeMemberFilter filter = GetMemberFilter(jsonScope);
        CachedScopeEntry entry = _cache[jsonScope];

        if (
            filter.Mode != MemberSelection.ExcludeOnly
            || entry.Node is not ProfileTreeNode node
            || (node.CollectionsByName.Count == 0 && node.ObjectsByName.Count == 0)
        )
        {
            return filter;
        }

        var excludedNames = new HashSet<string>(filter.ExplicitNames);
        excludedNames.UnionWith(
            node.CollectionsByName.Keys.Where(name =>
                IsHiddenScopeOfKind($"{jsonScope}.{name}[*]", ScopeKind.Collection)
            )
        );
        excludedNames.UnionWith(
            node.ObjectsByName.Keys.Where(name =>
                IsHiddenScopeOfKind($"{jsonScope}.{name}", ScopeKind.NonCollection)
            )
        );
        return filter with { ExplicitNames = excludedNames };
    }

    /// <summary>
    /// Returns whether the catalog holds <paramref name="jsonScope"/> as a hidden scope of
    /// <paramref name="kind"/>. A listed member that the catalog lacks, or holds as another kind,
    /// is one the schema does not declare as the element's kind, so the element is ignored.
    /// </summary>
    private bool IsHiddenScopeOfKind(string jsonScope, ScopeKind kind) =>
        IsScopeOfKind(jsonScope, kind) && _cache[jsonScope].IsHidden;

    private bool IsScopeOfKind(string jsonScope, ScopeKind kind) =>
        _scopeKinds.TryGetValue(jsonScope, out ScopeKind actual) && actual == kind;

    /// <summary>
    /// All compiled scope JSON paths known to this classifier (the full scope catalog).
    /// </summary>
    public IEnumerable<string> AllScopeJsonScopes => _cache.Keys;

    /// <summary>
    /// Returns whether the specified scope exists in the scope catalog this classifier
    /// was constructed with.
    /// </summary>
    /// <param name="jsonScope">The compiled scope identifier to look up.</param>
    /// <returns>True when the scope is known; false otherwise.</returns>
    public bool ContainsScope(string jsonScope) => _cache.ContainsKey(jsonScope);

    /// <summary>
    /// Returns the <see cref="ScopeKind"/> for the specified compiled scope.
    /// </summary>
    /// <param name="jsonScope">The compiled scope identifier.</param>
    /// <exception cref="KeyNotFoundException">
    /// Thrown when <paramref name="jsonScope"/> is not in the scope catalog.
    /// </exception>
    public ScopeKind GetScopeKind(string jsonScope) => _scopeKinds[jsonScope];

    /// <summary>
    /// Returns the non-collection child scopes whose immediate parent is the
    /// specified scope. Used by the shaper to emit absent-child scope states
    /// for non-collection scopes not encountered during the JSON walk.
    /// </summary>
    public IReadOnlyList<string> GetChildNonCollectionScopes(string parentJsonScope) =>
        _childNonCollectionScopes.TryGetValue(parentJsonScope, out List<string>? children)
            ? children
            : (IReadOnlyList<string>)[];

    // -----------------------------------------------------------------------
    //  ItemFilter resolution
    // -----------------------------------------------------------------------

    /// <summary>
    /// Resolves the <see cref="CollectionItemFilter"/> for a collection scope by navigating
    /// to the parent scope and looking up the collection rule by name.
    /// </summary>
    /// <remarks>
    /// The <see cref="CollectionItemFilter"/> lives on the <see cref="CollectionRule"/> at the
    /// parent level, not on the <see cref="ProfileTreeNode"/> returned by navigation.
    /// This method navigates the parent, extracts the collection name from the scope path,
    /// and looks up the corresponding <see cref="CollectionRule"/>.
    /// </remarks>
    private static CollectionItemFilter? ResolveItemFilter(ProfileTreeNavigator navigator, string jsonScope)
    {
        // Extract collection name: last segment, strip "[*]" suffix
        // e.g. "$.addresses[*]" → "addresses"
        //      "$.addresses[*].periods[*]" → "periods"
        int lastDot = jsonScope.LastIndexOf('.');
        if (lastDot < 0)
        {
            return null;
        }

        string lastSegment = jsonScope[(lastDot + 1)..];
        if (!lastSegment.EndsWith("[*]", StringComparison.Ordinal))
        {
            return null;
        }

        string collectionName = lastSegment[..^3];

        // Build the parent path: everything before the last dot segment
        string parentPath = jsonScope[..lastDot];

        // Navigate to the parent node
        ProfileTreeNode? parentNode = navigator.Navigate(parentPath);
        if (parentNode is null)
        {
            return null;
        }

        // Look up the collection rule in the parent node
        if (!parentNode.Value.CollectionsByName.TryGetValue(collectionName, out CollectionRule? rule))
        {
            return null;
        }

        return rule.ItemFilter;
    }
}
