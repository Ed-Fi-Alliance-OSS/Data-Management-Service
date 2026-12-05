// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Backend.External.Profile;

/// <summary>
/// Builds a <see cref="CompiledScopeDescriptor"/> array from a <see cref="ResourceWritePlan"/>,
/// bridging backend relational plan types into Core's profile address derivation vocabulary.
/// When additional scopes are provided (e.g. inlined scopes discovered from a profile's content
/// type tree), synthesizes descriptors for them as well.
/// </summary>
/// <remarks>
/// Each column's source path is a member path of exactly one scope: the longest scope that
/// contains it at a segment boundary, the scope the backend assigns the column's binding to.
/// So when a profile rule names <c>$.contentStandard</c>, an object stored in the root table,
/// <c>contentStandard.title</c> is a member path of that scope, not of <c>$</c>.
/// </remarks>
public static class CompiledScopeAdapterFactory
{
    /// <summary>
    /// Builds compiled scope descriptors from the given <see cref="ResourceWritePlan"/>.
    /// When <paramref name="additionalScopes"/> is provided, also produces descriptors for
    /// scopes that have no backing table (inlined into a parent table), ensuring that
    /// <c>IsScopeKnown</c> returns true for them in the profile pipeline.
    /// </summary>
    /// <param name="plan">The resource write plan containing table-backed scopes.</param>
    /// <param name="additionalScopes">
    /// Scopes discovered from the content type tree that are not represented in the table set.
    /// Each entry is a (JsonScope, ScopeKind) tuple. Null or empty to use table plans only.
    /// </param>
    public static CompiledScopeDescriptor[] BuildFromWritePlan(
        ResourceWritePlan plan,
        IReadOnlyList<(string JsonScope, ScopeKind Kind)>? additionalScopes = null
    )
    {
        // Build a lookup of JsonScope canonical string -> ScopeKind for parent resolution.
        // Starts with table-backed scopes; additional scopes are added below.
        var scopeKindByCanonical = plan
            .TablePlansInDependencyOrder.Select(tp => tp.TableModel)
            .ToDictionary(tm => tm.JsonScope.Canonical, tm => ToScopeKind(tm.IdentityMetadata.TableKind));

        // Register additional scopes so parent/ancestor resolution includes them
        if (additionalScopes is { Count: > 0 })
        {
            foreach (var (jsonScope, kind) in additionalScopes)
            {
                scopeKindByCanonical.TryAdd(jsonScope, kind);
            }
        }

        var memberPathsByScope = PartitionMemberPaths(plan, scopeKindByCanonical);

        // Build descriptors for table-backed scopes (existing behavior)
        var descriptors = new List<CompiledScopeDescriptor>(
            plan.TablePlansInDependencyOrder.Select(tp =>
                BuildDescriptor(tp, scopeKindByCanonical, memberPathsByScope)
            )
        );

        // Build descriptors for additional (inlined) scopes
        if (additionalScopes is { Count: > 0 })
        {
            foreach (var (jsonScope, kind) in additionalScopes)
            {
                descriptors.Add(
                    BuildInlinedDescriptor(jsonScope, kind, scopeKindByCanonical, memberPathsByScope)
                );
            }
        }

        return [.. descriptors];
    }

    // ───────────────────────────────────────────────────────────────────────
    //  Member path partitioning
    // ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Assigns the source path of every column with one to the scope that owns it, the longest
    /// scope that equals the path or contains it at a segment boundary, as a path relative to that
    /// scope. A path equal to its scope, such as a reference FK column's when a rule names the
    /// reference, is owned by that scope but is not a member path of it.
    /// </summary>
    private static Dictionary<string, List<string>> PartitionMemberPaths(
        ResourceWritePlan plan,
        IReadOnlyDictionary<string, ScopeKind> scopeKindByCanonical
    )
    {
        var memberPathsByScope = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var tableModel in plan.TablePlansInDependencyOrder.Select(tp => tp.TableModel))
        {
            var tableScope = tableModel.JsonScope.Canonical;
            foreach (var column in tableModel.Columns.Where(c => c.SourceJsonPath.HasValue))
            {
                var path =
                    $"{tableScope}.{ToScopeRelativePath(column.SourceJsonPath!.Value.Canonical, tableScope)}";
                var owner = OwningScope(path, tableScope, scopeKindByCanonical);
                if (path.Length == owner.Length)
                {
                    continue;
                }

                if (!memberPathsByScope.TryGetValue(owner, out var memberPaths))
                {
                    memberPaths = [];
                    memberPathsByScope[owner] = memberPaths;
                }
                memberPaths.Add(path[(owner.Length + 1)..]);
            }
        }

        return memberPathsByScope;
    }

    /// <summary>
    /// Returns the longest scope below or at <paramref name="tableScope"/> that equals
    /// <paramref name="path"/> or contains it at a segment boundary.
    /// </summary>
    private static string OwningScope(
        string path,
        string tableScope,
        IReadOnlyDictionary<string, ScopeKind> scopeKindByCanonical
    )
    {
        for (var end = path.Length; end > tableScope.Length; end = path.LastIndexOf('.', end - 1))
        {
            if (scopeKindByCanonical.ContainsKey(path[..end]))
            {
                return path[..end];
            }
        }

        return tableScope;
    }

    private static ImmutableArray<string> MemberPathsOf(
        string jsonScope,
        IReadOnlyDictionary<string, List<string>> memberPathsByScope
    ) => memberPathsByScope.TryGetValue(jsonScope, out var memberPaths) ? [.. memberPaths.Distinct()] : [];

    // ───────────────────────────────────────────────────────────────────────
    //  Table-backed descriptor building
    // ───────────────────────────────────────────────────────────────────────

    private static CompiledScopeDescriptor BuildDescriptor(
        TableWritePlan tablePlan,
        IReadOnlyDictionary<string, ScopeKind> scopeKindByCanonical,
        IReadOnlyDictionary<string, List<string>> memberPathsByScope
    )
    {
        var tableModel = tablePlan.TableModel;
        var jsonScopeCanonical = tableModel.JsonScope.Canonical;
        var scopeKind = ToScopeKind(tableModel.IdentityMetadata.TableKind);

        var immediateParentJsonScope = ResolveImmediateParentJsonScope(
            jsonScopeCanonical,
            scopeKindByCanonical
        );

        var collectionAncestorsInOrder = BuildCollectionAncestors(
            immediateParentJsonScope,
            scopeKindByCanonical
        );

        var semanticIdentityPaths = BuildSemanticIdentityPaths(
            tablePlan.CollectionMergePlan,
            jsonScopeCanonical
        );

        var canonicalMemberPaths = MemberPathsOf(jsonScopeCanonical, memberPathsByScope);

        return new CompiledScopeDescriptor(
            JsonScope: jsonScopeCanonical,
            ScopeKind: scopeKind,
            ImmediateParentJsonScope: immediateParentJsonScope,
            CollectionAncestorsInOrder: collectionAncestorsInOrder,
            SemanticIdentityRelativePathsInOrder: semanticIdentityPaths,
            CanonicalScopeRelativeMemberPaths: canonicalMemberPaths
        );
    }

    // ───────────────────────────────────────────────────────────────────────
    //  Inlined-scope descriptor building
    // ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a <see cref="CompiledScopeDescriptor"/> for an inlined scope that has
    /// no backing table. Its member paths are those of the closest ancestor table's
    /// columns that it owns (see <see cref="PartitionMemberPaths"/>), including the members of
    /// a reference or of an object nested in it that has no scope of its own.
    /// </summary>
    private static CompiledScopeDescriptor BuildInlinedDescriptor(
        string jsonScope,
        ScopeKind scopeKind,
        IReadOnlyDictionary<string, ScopeKind> scopeKindByCanonical,
        IReadOnlyDictionary<string, List<string>> memberPathsByScope
    )
    {
        var immediateParentJsonScope = ResolveImmediateParentJsonScope(jsonScope, scopeKindByCanonical);

        var collectionAncestorsInOrder = BuildCollectionAncestors(
            immediateParentJsonScope,
            scopeKindByCanonical
        );

        var canonicalMemberPaths = MemberPathsOf(jsonScope, memberPathsByScope);

        return new CompiledScopeDescriptor(
            JsonScope: jsonScope,
            ScopeKind: scopeKind,
            ImmediateParentJsonScope: immediateParentJsonScope,
            CollectionAncestorsInOrder: collectionAncestorsInOrder,
            SemanticIdentityRelativePathsInOrder: [],
            CanonicalScopeRelativeMemberPaths: canonicalMemberPaths
        );
    }

    // ───────────────────────────────────────────────────────────────────────
    //  Shared helpers
    // ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Maps a <see cref="DbTableKind"/> to its corresponding <see cref="ScopeKind"/>.
    /// </summary>
    private static ScopeKind ToScopeKind(DbTableKind tableKind) =>
        tableKind switch
        {
            DbTableKind.Root => ScopeKind.Root,
            DbTableKind.Collection or DbTableKind.ExtensionCollection => ScopeKind.Collection,
            _ => ScopeKind.NonCollection,
        };

    /// <summary>
    /// Resolves the immediate parent JSON scope by walking back through the scope path segments
    /// and finding the closest ancestor that exists in the scope set. Returns null for root.
    /// </summary>
    private static string? ResolveImmediateParentJsonScope(
        string jsonScopeCanonical,
        IReadOnlyDictionary<string, ScopeKind> scopeKindByCanonical
    )
    {
        if (jsonScopeCanonical == "$")
        {
            return null;
        }

        // Split on '.' and walk back segment by segment to find the closest ancestor
        // that is in the scope set.
        // e.g. "$.addresses[*]._ext.sample" -> try "$._ext" (not in set), try "$.addresses[*]" (in set)
        var segments = jsonScopeCanonical.Split('.');

        // Try progressively shorter paths by removing the last dot-segment
        for (var len = segments.Length - 1; len >= 1; len--)
        {
            var candidate = string.Join(".", segments[..len]);
            if (scopeKindByCanonical.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        // Fall back to root
        return "$";
    }

    /// <summary>
    /// Builds the ordered list of collection ancestor JSON scopes, from root-most to
    /// the immediate parent collection ancestor (exclusive of the current scope itself).
    /// </summary>
    private static ImmutableArray<string> BuildCollectionAncestors(
        string? immediateParentJsonScope,
        IReadOnlyDictionary<string, ScopeKind> scopeKindByCanonical
    )
    {
        if (immediateParentJsonScope is null)
        {
            return [];
        }

        // Walk up from immediate parent and collect all collection-kinded ancestors
        var collectionAncestors = new List<string>();
        var current = immediateParentJsonScope;

        while (current is not null)
        {
            if (scopeKindByCanonical.TryGetValue(current, out var kind) && kind == ScopeKind.Collection)
            {
                collectionAncestors.Add(current);
            }

            current = ResolveImmediateParentJsonScope(current, scopeKindByCanonical);
        }

        // Ancestors were collected child-most-first; reverse to root-most-first order
        collectionAncestors.Reverse();
        return [.. collectionAncestors];
    }

    /// <summary>
    /// Extracts semantic identity relative paths from the collection merge plan.
    /// Returns empty for non-collection scopes.
    /// </summary>
    private static ImmutableArray<string> BuildSemanticIdentityPaths(
        CollectionMergePlan? collectionMergePlan,
        string scopeCanonical
    )
    {
        if (collectionMergePlan is null || collectionMergePlan.SemanticIdentityBindings.Length == 0)
        {
            return [];
        }

        return
        [
            .. collectionMergePlan.SemanticIdentityBindings.Select(b =>
                ToScopeRelativePath(b.RelativePath.Canonical, scopeCanonical)
            ),
        ];
    }

    /// <summary>
    /// Converts a <see cref="JsonPathExpression"/> canonical string to a scope-relative
    /// member path by stripping the JSON scope prefix. Core consumers expect bare member
    /// names (e.g., "addressType") rather than JSONPath-prefixed strings ("$.addressType").
    /// </summary>
    private static string ToScopeRelativePath(string canonicalPath, string scopeCanonical)
    {
        string scopePrefix = scopeCanonical + ".";
        if (canonicalPath.StartsWith(scopePrefix, StringComparison.Ordinal))
        {
            return canonicalPath[scopePrefix.Length..];
        }

        // Collection columns: SourceJsonPath is already scope-relative with $ root marker
        return canonicalPath.StartsWith("$.", StringComparison.Ordinal) ? canonicalPath[2..] : canonicalPath;
    }
}
