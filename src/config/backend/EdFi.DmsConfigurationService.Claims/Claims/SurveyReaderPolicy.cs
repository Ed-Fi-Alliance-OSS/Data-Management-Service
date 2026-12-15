// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.AuthorizationMetadata;
using EdFi.DmsConfigurationService.Backend.Models.ClaimsHierarchy;
using EdFi.DmsConfigurationService.Claims.AuthorizationMetadata;

namespace EdFi.DmsConfigurationService.Claims;

/// <summary>Runtime policy checks for the Publisher Reader survey correction.</summary>
public static class SurveyReaderPolicy
{
    private const string Reader = "EdFiAPIPublisherReader";
    private const string Domain = "http://ed-fi.org/identity/claims/domains/surveyDomain";
    private static readonly string[] _resources =
    [
        "survey",
        "surveyQuestion",
        "surveyQuestionResponse",
        "surveyResponse",
        "surveySection",
        "surveySectionResponse",
        "surveyResponsePersonTargetAssociation",
        "surveySectionResponsePersonTargetAssociation",
        "surveySectionAggregateResponse",
    ];

    // DMS uses this comparison for resource URIs, independently of database collation.
    public static string? CanonicalResourceName(string name) =>
        _resources
            .Select(r => $"http://ed-fi.org/identity/claims/ed-fi/{r}")
            .FirstOrDefault(r => string.Equals(r, name, StringComparison.InvariantCultureIgnoreCase));

    /// <summary>
    /// True only when every present survey resource already has the required effective policy.
    /// SQL still validates the stored structure and ambiguity before using this no-edit result.
    /// </summary>
    public static bool HasRequiredAccess(JsonNode hierarchy)
    {
        List<Claim>? claims = ReadHierarchy(hierarchy);
        if (claims is null)
        {
            return false;
        }

        ClaimSetMetadata metadata = Resolve(claims);
        int targetCount = Descendants(claims).Count(c => CanonicalResourceName(c.Name) is not null);
        var targets = metadata.Claims.Where(c => CanonicalResourceName(c.Name) is not null).ToArray();
        return targets.Length == targetCount && Array.TrueForAll(targets, c =>
            {
                var actions = metadata.Authorizations.Single(a => a.Id == c.AuthorizationId).Actions;
                return actions.Length == 2
                    && actions
                        .Select(a => a.Name)
                        .Order(StringComparer.Ordinal)
                        .SequenceEqual(new[] { "Read", "ReadChanges" }, StringComparer.Ordinal)
                    && Array.TrueForAll(actions, a =>
                        a.AuthorizationStrategies.Length == 1
                        && a.AuthorizationStrategies[0].Name == "NamespaceBased"
                    );
            });
    }

    /// <summary>
    /// Hybrid fragments must explicitly grant the Reader each action that the new embedded root
    /// grant would otherwise add to an extension leaf. Check the completed composition, so grants
    /// in later fragments count too. The supplied document is never mutated.
    /// </summary>
    public static bool ExpandsExtensionAccess(JsonNode hierarchy)
    {
        List<Claim>? claims = ReadHierarchy(hierarchy);
        if (claims is null)
        {
            return false; // Existing source validation reports malformed compositions.
        }
        foreach (Claim domain in claims.Where(c => c.Name.Equals(Domain, StringComparison.OrdinalIgnoreCase)))
        {
            ClaimSet? reader = domain.ClaimSets.Find(c =>
                c.Name.Equals(Reader, StringComparison.OrdinalIgnoreCase)
            );
            if (reader is null)
            {
                continue;
            }

            string[] addedActions = reader
                .Actions.Where(a => a.Name is "Read" or "ReadChanges")
                .Select(a => a.Name)
                .ToArray();
            domain.ClaimSets.Remove(reader);
            foreach (
                Claim leaf in Descendants(domain.Claims)
                    .Where(c => c.Claims.Count == 0 && CanonicalResourceName(c.Name) is null)
            )
            {
                HashSet<string> originalActions = new(StringComparer.Ordinal);
                for (Claim? current = leaf; current is not null; current = current.Parent)
                {
                    ClaimSet? grant = current.ClaimSets.Find(c =>
                        c.Name.Equals(Reader, StringComparison.OrdinalIgnoreCase)
                    );
                    if (grant is not null)
                    {
                        originalActions.UnionWith(grant.Actions.Select(a => a.Name));
                    }
                }
                if (addedActions.Except(originalActions, StringComparer.Ordinal).Any())
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<Claim>? ReadHierarchy(JsonNode hierarchy)
    {
        if (!HasValidChildren(hierarchy))
        {
            return null;
        }
        try
        {
            List<Claim>? claims = hierarchy.Deserialize<List<Claim>>();
            return claims is not null && HasValidCollections(claims) ? claims : null;
        }
        catch (JsonException)
        {
            return null; // SQL/source validation retains its existing malformed-policy diagnostic.
        }
    }

    private static ClaimSetMetadata Resolve(List<Claim> claims) =>
        AuthorizationMetadataResolver.Resolve([Reader], claims).ClaimSets.Single();

    private static IEnumerable<Claim> Descendants(IEnumerable<Claim> claims) =>
        claims.SelectMany(c => new[] { c }.Concat(Descendants(c.Claims)));

    // Claim.Claims's deserialization setter assigns Parent on each child. Reject null
    // collections/children before invoking it; SQL supplies the stored-shape diagnostic.
    private static bool HasValidChildren(JsonNode? hierarchy) =>
        hierarchy is JsonArray claims
        && claims.All(node =>
            node is JsonObject claim && (!claim.ContainsKey("claims") || HasValidChildren(claim["claims"]))
        );

    private static bool HasValidCollections(IEnumerable<Claim> claims) =>
        claims.All(c =>
            c is not null
            && c.Name is not null
            && c.Claims is not null
            && c.ClaimSets is not null
            && (
                c.DefaultAuthorization is null
                || c.DefaultAuthorization.Actions is not null
                    && c.DefaultAuthorization.Actions.TrueForAll(a =>
                        a is not null
                        && a.Name is not null
                        && a.AuthorizationStrategies is not null
                        && a.AuthorizationStrategies.TrueForAll(s => s is not null && s.Name is not null)
                    )
            )
            && c.ClaimSets.TrueForAll(cs =>
                cs is not null
                && cs.Name is not null
                && cs.Actions is not null
                && cs.Actions.TrueForAll(a =>
                    a is not null
                    && a.Name is not null
                    && a.AuthorizationStrategyOverrides is not null
                    && a.AuthorizationStrategyOverrides.TrueForAll(s => s is not null && s.Name is not null)
                )
            )
            && HasValidCollections(c.Claims)
        );
}
