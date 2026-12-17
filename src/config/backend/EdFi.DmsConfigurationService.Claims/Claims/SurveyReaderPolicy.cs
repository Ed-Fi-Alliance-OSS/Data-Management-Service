// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.AuthorizationMetadata;
using EdFi.DmsConfigurationService.Backend.Claims.Models;
using EdFi.DmsConfigurationService.Backend.Models.ClaimsHierarchy;
using EdFi.DmsConfigurationService.Claims.AuthorizationMetadata;
using EdFi.DmsConfigurationService.Claims.Composition;

namespace EdFi.DmsConfigurationService.Claims;

/// <summary>Runtime policy checks for the Publisher Reader survey correction.</summary>
public static class SurveyReaderPolicy
{
    public const string ExtensionAccessExpansion = "SurveyExtensionAccessExpansion";
    private const string Reader = "EdFiAPIPublisherReader";
    private const string Domain = "http://ed-fi.org/identity/claims/domains/surveyDomain";
    private static readonly string[] _requiredActions = ["Read", "ReadChanges"];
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

    public static string? CanonicalActionName(string name) =>
        Array.Find(_requiredActions, a =>
            string.Equals(a, name, StringComparison.InvariantCultureIgnoreCase)
        );

    public static bool IsDmsReaderName(string name) =>
        string.Equals(name, Reader, StringComparison.InvariantCultureIgnoreCase);

    /// <summary>
    /// Compose against the bundled policy before the survey correction so existing fragment
    /// precedence is preserved. Add the bundled grant only when fragments supplied no domain
    /// assignment, and reject any extension access that this added grant would introduce.
    /// Filesystem composition does not use this bundled-policy compatibility step.
    /// </summary>
    public static ClaimsCompositionResult ComposeBundledClaims(
        ClaimsDocument bundled,
        string fragmentsPath,
        Func<ClaimsDocument, string, ClaimsCompositionResult> compose
    )
    {
        JsonObject? domain = RootDomain(bundled.ClaimsHierarchyNode);
        JsonObject? embeddedReader = ReaderAssignment(domain);
        if (embeddedReader is null)
        {
            return compose(bundled, fragmentsPath);
        }

        int readerIndex = domain!["claimSets"]!.AsArray().IndexOf(embeddedReader);
        ClaimsDocument beforeCorrection = new(
            bundled.ClaimSetsNode.DeepClone(),
            bundled.ClaimsHierarchyNode.DeepClone()
        );
        JsonObject originalDomain = RootDomain(beforeCorrection.ClaimsHierarchyNode)!;
        originalDomain["claimSets"]!.AsArray().Remove(ReaderAssignment(originalDomain));
        ClaimsCompositionResult composed = compose(beforeCorrection, fragmentsPath);
        if (composed.LoadResult is not { Nodes: { } nodes, Failures.Count: 0 })
        {
            return composed;
        }

        JsonObject? composedDomain = RootDomain(nodes.ClaimsHierarchyNode);
        if (composedDomain is null || ReaderAssignment(composedDomain) is not null)
        {
            // An explicit fragment assignment has the same actions, overrides and precedence
            // that it had before the bundled correction. It is not a newly inherited grant.
            return composed;
        }

        if (composedDomain["claimSets"] is not JsonArray assignments)
        {
            assignments = [];
            composedDomain["claimSets"] = assignments;
        }
        // A null result means the composed hierarchy could not be read. Like the SQL migrations,
        // fail closed rather than adding a grant whose effect on extension leaves is unknown.
        if (ExtensionPolicyChanges(nodes.ClaimsHierarchyNode) is { Count: 0 })
        {
            assignments.Insert(Math.Min(readerIndex, assignments.Count), embeddedReader.DeepClone());
            return composed;
        }

        return composed with
        {
            LoadResult = new ClaimsLoadResult(
                null,
                [
                    new ClaimsFailure(
                        ExtensionAccessExpansion,
                        "The bundled surveyDomain grant would add Reader access to an extension leaf. Review its intended policy and grant the actions explicitly before retrying."
                    ),
                ]
            ),
        };
    }

    private static JsonObject? RootDomain(JsonNode hierarchy) =>
        (hierarchy as JsonArray)
            ?.OfType<JsonObject>()
            .FirstOrDefault(c =>
                string.Equals(c["name"]?.ToString(), Domain, StringComparison.OrdinalIgnoreCase)
            );

    private static JsonObject? ReaderAssignment(JsonObject? domain) =>
        (domain?["claimSets"] as JsonArray)
            ?.OfType<JsonObject>()
            .FirstOrDefault(c =>
                string.Equals(c["name"]?.ToString(), Reader, StringComparison.OrdinalIgnoreCase)
            );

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
                var actions = metadata
                    .Authorizations.Single(a => a.Id == c.AuthorizationId)
                    .Actions.GroupBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase)
                    .ToArray();
                return actions
                        .Select(a => a.Key)
                        .Order(StringComparer.InvariantCultureIgnoreCase)
                        .SequenceEqual(
                            new[] { "Read", "ReadChanges" },
                            StringComparer.InvariantCultureIgnoreCase
                        )
                    && Array.TrueForAll(actions, a =>
                        a.SelectMany(x => x.AuthorizationStrategies)
                            .Select(s => s.Name)
                            .Distinct(StringComparer.Ordinal)
                            .SequenceEqual(["NamespaceBased"])
                    );
            });
    }

    /// <summary>
    /// Locates extension leaves whose resolved Reader policy would change when the root grant
    /// is completed. Paths identify occurrences, including repeated resource names. Resolving
    /// defaults precedes DMS action matching; the supplied document is never mutated.
    /// </summary>
    public static IReadOnlyList<string[]>? ExtensionPolicyChanges(JsonNode hierarchy)
    {
        List<Claim>? claims = ReadHierarchy(hierarchy);
        if (claims is null)
        {
            return null; // SQL retains its conservative guard; source validation reports malformed policy.
        }

        List<string[]> changes = [];
        for (int index = 0; index < claims.Count; index++)
        {
            Claim domain = claims[index];
            if (!domain.Name.Equals(Domain, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            ClaimSet? reader = domain.ClaimSets.Find(c =>
                c.Name.Equals(Reader, StringComparison.OrdinalIgnoreCase)
            );
            if (reader is null)
            {
                reader = new ClaimSet { Name = Reader };
                domain.ClaimSets.Add(reader);
            }
            string[] domainPath = [index.ToString(CultureInfo.InvariantCulture)];
            // A childless domain is itself the leaf that inherits the added grant.
            IEnumerable<(Claim Claim, string[] Path)> candidates =
                domain.Claims.Count == 0 ? [(domain, domainPath)] : LeafPaths(domain.Claims, domainPath);
            var leaves = candidates.Where(l => CanonicalResourceName(l.Claim.Name) is null).ToArray();
            var before = leaves.Select(l => EffectivePolicy(l.Claim)).ToArray();
            foreach (string action in _requiredActions)
            {
                if (!reader.Actions.Exists(a => CanonicalActionName(a.Name) == action))
                {
                    reader.Actions.Add(new ClaimSetAction { Name = action });
                }
            }
            for (int leafIndex = 0; leafIndex < leaves.Length; leafIndex++)
            {
                var after = EffectivePolicy(leaves[leafIndex].Claim);
                var original = before[leafIndex];
                if (
                    after.Count != original.Count
                    || after.Any(a =>
                        !original.TryGetValue(a.Key, out var strategies) || !strategies.SetEquals(a.Value)
                    )
                )
                {
                    changes.Add(leaves[leafIndex].Path);
                }
            }
        }
        return changes;
    }

    private static Dictionary<string, HashSet<string>> EffectivePolicy(Claim leaf)
    {
        ClaimSetMetadata metadata = Resolve([leaf]);
        Dictionary<string, HashSet<string>> policy = new(StringComparer.InvariantCultureIgnoreCase);
        foreach (var action in metadata.Authorizations.SelectMany(a => a.Actions))
        {
            if (!policy.TryGetValue(action.Name, out var strategies))
            {
                strategies = new HashSet<string>(StringComparer.Ordinal);
                policy.Add(action.Name, strategies);
            }
            strategies.UnionWith(action.AuthorizationStrategies.Select(s => s.Name));
        }
        return policy;
    }

    private static IEnumerable<(Claim Claim, string[] Path)> LeafPaths(List<Claim> claims, string[] parent)
    {
        for (int index = 0; index < claims.Count; index++)
        {
            Claim claim = claims[index];
            string[] path = [.. parent, "claims", index.ToString(CultureInfo.InvariantCulture)];
            if (claim.Claims.Count == 0)
            {
                yield return (claim, path);
            }
            else
            {
                foreach (var leaf in LeafPaths(claim.Claims, path))
                {
                    yield return leaf;
                }
            }
        }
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
