// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Result of creation-required member analysis for a single scope.
/// </summary>
/// <param name="HiddenByProfile">Creation-required members hidden by the writable profile.</param>
public sealed record CreationRequiredMemberResult(ImmutableArray<string> HiddenByProfile);

/// <summary>
/// Determines which members are creation-required for a compiled scope and
/// which of those are hidden by the writable profile. Used by the
/// creatability analyzer (C4) to decide whether a new visible instance
/// can be created.
/// </summary>
/// <remarks>
/// Both inputs name application members of the API document. The required members come from the
/// resource's <c>jsonSchemaForInsert</c>, which describes the document a client submits, and the
/// semantic identity comes from the compiled collection key, whose paths are document paths. The
/// values storage manages, such as the document and collection item ids, the <c>_etag</c> and the
/// change version, are neither, so a member is never exempt because of its name: an application
/// field named like one, such as a <c>createDate</c> the insert schema requires, is
/// creation-required like any other.
/// </remarks>
public static class CreationRequiredMemberResolver
{
    /// <summary>
    /// Resolves creation-required members for a scope and identifies which are hidden.
    /// </summary>
    /// <param name="scope">The compiled scope descriptor.</param>
    /// <param name="effectiveSchemaRequiredMembers">
    /// The member names the scope's insert schema lists as required
    /// (see <see cref="EffectiveSchemaRequiredMembersBuilder"/>).
    /// </param>
    /// <param name="memberFilter">
    /// The writable profile's member filter for this scope, from
    /// <see cref="ProfileVisibilityClassifier.GetCreatabilityMemberFilter"/>.
    /// </param>
    /// <param name="implicitlyVisibleMembers">
    /// Top-level member names that are implicitly visible regardless of the profile
    /// filter — resource identity members/references that the shaper preserves. These
    /// are never reported as hidden, matching legacy ODS where identity members are
    /// implicitly included. Null or empty disables the exemption.
    /// </param>
    public static CreationRequiredMemberResult Resolve(
        CompiledScopeDescriptor scope,
        IReadOnlyList<string> effectiveSchemaRequiredMembers,
        ScopeMemberFilter memberFilter,
        IReadOnlySet<string>? implicitlyVisibleMembers = null
    )
    {
        // The members the insert schema requires, and the semantic identity members of a
        // collection scope, without duplicates.
        HashSet<string> creationRequired = [.. effectiveSchemaRequiredMembers];

        // Add semantic identity members for persisted multi-item collections
        if (!scope.SemanticIdentityRelativePathsInOrder.IsEmpty)
        {
            foreach (string identityPath in scope.SemanticIdentityRelativePathsInOrder)
            {
                // A scalar item, such as a descriptor URI, is its own key, bound at the item's
                // scope root: it is the item, not a member the profile could hide.
                if (identityPath == "$")
                {
                    continue;
                }

                // For dotted paths like "schoolReference.schoolId",
                // the top-level member ("schoolReference") is what the profile
                // visibility rules check against.
                creationRequired.Add(MemberPathVisibility.ExtractTopLevelMember(identityPath));
            }
        }

        // Determine which creation-required members are hidden by the profile.
        // Resource identity members/references are implicitly visible (the
        // shaper preserves them), so they are never reported as hidden for creatability.
        ImmutableArray<string>.Builder hiddenBuilder = ImmutableArray.CreateBuilder<string>();
        foreach (string member in creationRequired)
        {
            if (implicitlyVisibleMembers is not null && implicitlyVisibleMembers.Contains(member))
            {
                continue;
            }

            if (!MemberPathVisibility.IsVisible(memberFilter, member))
            {
                hiddenBuilder.Add(member);
            }
        }

        return new CreationRequiredMemberResult(HiddenByProfile: hiddenBuilder.ToImmutable());
    }
}
