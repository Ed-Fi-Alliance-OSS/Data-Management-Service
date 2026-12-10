// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Pre-runtime validation gate that rejects writable profile definitions hiding
/// compiled semantic-identity fields for persisted multi-item collection scopes.
/// Implements Core responsibility #12 per profiles.md.
/// </summary>
/// <remarks>
/// <para>
/// This validator consumes the compiled-scope adapter contract from C1 and the
/// typed error contract from C8. It is a pure function: callers provide compiled
/// scope descriptors and a profile definition, and receive back a list of
/// structured failures (empty if the profile is valid).
/// </para>
/// <para>
/// Integration: This gate runs before request-time merge execution. C5 (pipeline
/// orchestration) or the production adapter factory (DMS-1106) calls this when
/// a writable profile is first associated with a resource's compiled scope catalog.
/// </para>
/// <para>
/// A profile from the profile catalog does not fail this gate: validation rejects an
/// ExcludeOnly rule inside an item that excludes a key member, and
/// <see cref="ProfileCollectionItemKeyIncluder"/> adds the key members an IncludeOnly collection
/// rule leaves out. The gate stays as an invariant check.
/// </para>
/// </remarks>
internal static class SemanticIdentityCompatibilityValidator
{
    /// <summary>
    /// Validates that a writable profile definition does not hide semantic identity
    /// members for any persisted multi-item collection scope in the compiled adapter.
    /// </summary>
    /// <param name="profileDefinition">The profile definition to validate.</param>
    /// <param name="resourceName">The resource name whose compiled scopes are being checked.</param>
    /// <param name="compiledScopes">The compiled scope descriptors for the resource.</param>
    /// <param name="resourceIdentityJsonPaths">
    /// The resource's identity JSON paths. An object listed in an ExcludeOnly rule stays visible
    /// when it carries resource identity (see <see cref="ProfileTreeNavigator"/>), so the
    /// collections beneath it are checked. Null or empty means no object carries identity.
    /// </param>
    /// <returns>
    /// An empty list if the profile is valid; one
    /// <see cref="HiddenSemanticIdentityMembersProfileDefinitionFailure"/> per
    /// incompatible collection scope otherwise.
    /// </returns>
    public static IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> Validate(
        ProfileDefinition profileDefinition,
        string resourceName,
        IReadOnlyList<CompiledScopeDescriptor> compiledScopes,
        IReadOnlyList<string>? resourceIdentityJsonPaths = null
    )
    {
        ArgumentNullException.ThrowIfNull(profileDefinition);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        ArgumentNullException.ThrowIfNull(compiledScopes);

        ContentTypeDefinition? writeContent = profileDefinition
            .Resources.FirstOrDefault(r =>
                r.ResourceName.Equals(resourceName, StringComparison.OrdinalIgnoreCase)
            )
            ?.WriteContentType;

        if (writeContent is null)
        {
            return [];
        }

        var navigator = new ProfileTreeNavigator(writeContent, resourceIdentityJsonPaths);

        List<HiddenSemanticIdentityMembersProfileDefinitionFailure>? failures = null;

        foreach (CompiledScopeDescriptor scope in compiledScopes)
        {
            if (scope.ScopeKind != ScopeKind.Collection)
            {
                continue;
            }

            if (scope.SemanticIdentityRelativePathsInOrder.IsDefaultOrEmpty)
            {
                continue;
            }

            ProfileTreeNode? node = navigator.Navigate(scope.JsonScope);

            // Scope is hidden by the profile — skip it
            if (node is null)
            {
                continue;
            }

            // All members visible, with no object rule below that could hide one
            if (
                node.Value.MemberSelection == MemberSelection.IncludeAll
                && node.Value.ObjectsByName.Count == 0
            )
            {
                continue;
            }

            ImmutableArray<string> hiddenMembers = GetHiddenSemanticIdentityMembers(
                node.Value,
                scope.SemanticIdentityRelativePathsInOrder
            );

            if (!hiddenMembers.IsEmpty)
            {
                failures ??= [];
                failures.Add(
                    ProfileFailures.HiddenSemanticIdentityMembers(
                        profileName: profileDefinition.ProfileName,
                        resourceName: resourceName,
                        jsonScope: scope.JsonScope,
                        hiddenCanonicalMemberPaths: hiddenMembers
                    )
                );
            }
        }

        return (IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure>?)failures ?? [];
    }

    // -----------------------------------------------------------------------
    //  Member visibility
    // -----------------------------------------------------------------------

    /// <summary>
    /// Returns the subset of semantic identity paths that are hidden by the
    /// profile tree node's member selection, or by the <c>&lt;Object&gt;</c> rules
    /// a nested path passes through.
    /// </summary>
    /// <remarks>
    /// Under IncludeOnly, an <c>&lt;Object&gt;</c> rule includes the object it names. So a nested
    /// path, such as <c>assessmentReference.assessmentIdentifier</c>, whose top-level object is
    /// listed as an <c>&lt;Object&gt;</c> is not hidden by the property filter; the object's own
    /// rule decides, at each level of the path. A nested path passes through an object, so the
    /// element's kind matches the schema; an element of another kind is ignored (see
    /// <see cref="ContentTypeScopeDiscovery"/>).
    /// </remarks>
    private static ImmutableArray<string> GetHiddenSemanticIdentityMembers(
        ProfileTreeNode node,
        ImmutableArray<string> semanticIdentityPaths
    )
    {
        ImmutableArray<string>.Builder? hidden = null;

        ScopeMemberFilter filter = new(node.MemberSelection, node.ExplicitPropertyNames);

        foreach (string path in semanticIdentityPaths)
        {
            // A scalar item, such as a descriptor URI, is its own key, bound at the item's scope
            // root. No rule inside the item can hide it, so it is visible with the collection.
            if (path == "$")
            {
                continue;
            }

            bool isHidden =
                !(MemberPathVisibility.IsVisible(filter, path) || IsIncludedObjectPath(node, path))
                || IsHiddenByObjectRule(node, path);

            if (isHidden)
            {
                hidden ??= ImmutableArray.CreateBuilder<string>();
                hidden.Add(path);
            }
        }

        return hidden?.ToImmutable() ?? [];
    }

    /// <summary>
    /// Returns whether an IncludeOnly node lists the top-level object of a nested path as an
    /// <c>&lt;Object&gt;</c>, which includes that object.
    /// </summary>
    private static bool IsIncludedObjectPath(ProfileTreeNode node, string path) =>
        node.MemberSelection == MemberSelection.IncludeOnly
        && path.Contains('.')
        && node.ObjectsByName.ContainsKey(MemberPathVisibility.ExtractTopLevelMember(path));

    /// <summary>
    /// Returns whether a nested semantic identity path, such as
    /// <c>assessmentReference.assessmentIdentifier</c>, passes through an
    /// <c>&lt;Object&gt;</c> rule that hides it. Under an ExcludeOnly rule, a listed
    /// object is excluded in full; otherwise the object's own rule filters the next
    /// segment, including an object it lists as an IncludeOnly <c>&lt;Object&gt;</c>. A
    /// segment with no object rule is governed by the property rules, which
    /// <see cref="MemberPathVisibility"/> already checks.
    /// </summary>
    private static bool IsHiddenByObjectRule(ProfileTreeNode node, string path)
    {
        string[] segments = path.Split('.');
        ProfileTreeNode current = node;

        for (int index = 0; index < segments.Length - 1; index++)
        {
            if (!current.ObjectsByName.TryGetValue(segments[index], out ObjectRule? objectRule))
            {
                return false;
            }

            if (current.MemberSelection == MemberSelection.ExcludeOnly)
            {
                return true;
            }

            current = ProfileTreeNode.From(objectRule);
            ScopeMemberFilter objectFilter = new(current.MemberSelection, current.ExplicitPropertyNames);
            string remainingPath = string.Join('.', segments, index + 1, segments.Length - index - 1);
            if (
                !MemberPathVisibility.IsVisible(objectFilter, remainingPath)
                && !IsIncludedObjectPath(current, remainingPath)
            )
            {
                return true;
            }
        }

        return false;
    }
}
