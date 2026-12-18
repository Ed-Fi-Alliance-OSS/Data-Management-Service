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
    /// assignment. When that domain grant would change an extension leaf's policy, grant the
    /// shipped survey leaves directly instead, so extension leaves keep their existing policy.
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

        // A null result means the composed hierarchy could not be read. Like the SQL migrations,
        // fail closed rather than adding a grant whose effect on extension leaves is unknown.
        IReadOnlyList<string[]>? extensionChanges = ExtensionPolicyChanges(nodes.ClaimsHierarchyNode);
        if (extensionChanges is null)
        {
            return composed with
            {
                LoadResult = new ClaimsLoadResult(
                    null,
                    [
                        new ClaimsFailure(
                            ExtensionAccessExpansion,
                            "The composed hierarchy could not be checked for extension access added by the bundled surveyDomain grant. Review the fragment policy before retrying."
                        ),
                    ]
                ),
            };
        }

        if (extensionChanges.Count > 0)
        {
            // The domain grant would change an extension leaf. Grant the shipped survey leaves
            // directly instead; every other leaf keeps its existing policy.
            GrantSurveyLeaves(composedDomain["claims"], embeddedReader, []);
            return composed;
        }

        if (composedDomain["claimSets"] is not JsonArray assignments)
        {
            assignments = [];
            composedDomain["claimSets"] = assignments;
        }
        assignments.Insert(Math.Min(readerIndex, assignments.Count), embeddedReader.DeepClone());
        return composed;
    }

    /// <summary>
    /// Adds the bundled Reader actions to each shipped survey leaf below the root domain, except an
    /// action name the leaf already receives from a Reader grant below the domain. The resolver
    /// takes defaults from the leaf's lineage and the nearest grant of each exact action name, so
    /// each survey leaf resolves as it would under the domain grant, and no other leaf changes.
    /// The SQL migrations apply the same rule.
    /// </summary>
    private static void GrantSurveyLeaves(JsonNode? claims, JsonObject reader, string[] inherited)
    {
        foreach (JsonObject claim in (claims as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            JsonObject? own = ReaderAssignment(claim);
            string[] granted =
            [
                .. inherited,
                .. ((own?["actions"] as JsonArray) ?? [])
                    .Select(a => a?["name"]?.ToString())
                    .OfType<string>(),
            ];
            if (claim["claims"] is JsonArray { Count: > 0 } children)
            {
                GrantSurveyLeaves(children, reader, granted);
                continue;
            }
            if (claim["name"]?.ToString() is not string resource || CanonicalResourceName(resource) is null)
            {
                continue;
            }

            JsonNode[] missing =
            [
                .. reader["actions"]!
                    .AsArray()
                    .Where(a => !granted.Contains(a!["name"]!.ToString(), StringComparer.Ordinal))
                    .Select(a => a!.DeepClone()),
            ];
            if (missing.Length == 0)
            {
                continue;
            }
            if (own is null)
            {
                if (claim["claimSets"] is not JsonArray assignments)
                {
                    assignments = [];
                    claim["claimSets"] = assignments;
                }
                assignments.Add(
                    new JsonObject
                    {
                        ["name"] = reader["name"]!.DeepClone(),
                        ["actions"] = new JsonArray(missing),
                    }
                );
                continue;
            }
            if (own["actions"] is not JsonArray actions)
            {
                actions = [];
                own["actions"] = actions;
            }
            foreach (JsonNode action in missing)
            {
                actions.Add(action);
            }
        }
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
    /// True only when every present survey resource already has the required effective policy,
    /// combining resolved claims with DMS's resource-name comparison.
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
        int targetCount = Descendants(claims)
            .Where(c => CanonicalResourceName(c.Name) is not null)
            .Select(c => c.Name)
            .Distinct(StringComparer.InvariantCultureIgnoreCase)
            .Count();
        var targets = metadata
            .Claims.Where(c => CanonicalResourceName(c.Name) is not null)
            .GroupBy(c => c.Name, StringComparer.InvariantCultureIgnoreCase)
            .ToArray();
        return targets.Length == targetCount && Array.TrueForAll(targets, resource =>
            {
                var actions = resource
                    .SelectMany(c => metadata.Authorizations.Single(a => a.Id == c.AuthorizationId).Actions)
                    .GroupBy(a => a.Name, StringComparer.InvariantCultureIgnoreCase)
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
    /// Locates extension leaves whose combined Reader policy would change when the root grant
    /// is completed, including equivalent claims elsewhere in the hierarchy. Paths identify
    /// occurrences. Defaults are resolved before DMS matching; the document is never mutated.
    /// </summary>
    public static IReadOnlyList<string[]>? ExtensionPolicyChanges(JsonNode hierarchy)
    {
        List<Claim>? claims = ReadHierarchy(hierarchy);
        if (claims is null)
        {
            return null; // SQL retains its conservative guard; source validation reports malformed policy.
        }

        ClaimSetMetadata before = Resolve(claims);
        List<(Claim Claim, string[] Path, Claim Domain, string[] Added)> leaves = [];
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
            string[] added =
            [
                .. _requiredActions.Where(action =>
                    !reader.Actions.Exists(a => CanonicalActionName(a.Name) == action)
                ),
            ];
            leaves.AddRange(
                candidates
                    .Where(l => CanonicalResourceName(l.Claim.Name) is null)
                    .Select(l => (l.Claim, l.Path, domain, added))
            );
            reader.Actions.AddRange(added.Select(action => new ClaimSetAction { Name = action }));
        }
        ClaimSetMetadata after = Resolve(claims);
        List<string[]> changes = [];
        foreach (var leaf in leaves)
        {
            var original = EffectivePolicy(before, leaf.Claim.Name);
            var completed = EffectivePolicy(after, leaf.Claim.Name);
            if (
                completed.Count != original.Count
                || completed.Any(a =>
                    !original.TryGetValue(a.Key, out var strategies)
                    || !strategies.SequenceEqual(a.Value, StringComparer.Ordinal)
                )
                || (
                    OrderDependsOnCulture(after, leaf.Claim.Name, completed)
                    && GainsAction(leaf.Claim, leaf.Domain, leaf.Added)
                )
            )
            {
                changes.Add(leaf.Path);
            }
        }
        return changes;
    }

    /// <summary>
    /// CMS orders resolved claims by name with the serving process's culture, and DMS combines the
    /// strategies of DMS-equivalent claims in that order. When equivalent claims have different
    /// spellings and an action combines more than one strategy, that order, and so which check DMS
    /// reports first, can differ between this process and the serving CMS. A single spelling keeps
    /// hierarchy order, and a single strategy per action has only one possible order.
    /// </summary>
    private static bool OrderDependsOnCulture(
        ClaimSetMetadata metadata,
        string resourceName,
        Dictionary<string, List<string>> policy
    ) =>
        policy.Values.Any(strategies => strategies.Count > 1)
        && metadata
            .Claims.Where(c =>
                string.Equals(c.Name, resourceName, StringComparison.InvariantCultureIgnoreCase)
            )
            .Select(c => c.Name)
            .Distinct(StringComparer.Ordinal)
            .Skip(1)
            .Any();

    /// <summary>
    /// True when the leaf's own resolved policy gains an action added to the domain: the resolver
    /// takes the nearest grant of each exact action name, so a Reader grant between the leaf and
    /// the domain that already names the action keeps the leaf unchanged.
    /// </summary>
    private static bool GainsAction(Claim leaf, Claim domain, string[] added) => Array.Exists(added, action =>
        {
            for (Claim? claim = leaf; claim is not null && claim != domain; claim = claim.Parent)
            {
                ClaimSet? own = claim.ClaimSets.Find(c =>
                    c.Name.Equals(Reader, StringComparison.OrdinalIgnoreCase)
                );
                if (own is not null && own.Actions.Exists(a => a.Name == action))
                {
                    return false;
                }
            }
            return true;
        });

    /// <summary>
    /// Strategies per DMS-equivalent action, in the order DMS combines them across equivalent
    /// claims. DMS reports the first failing check, so the first occurrence of each strategy
    /// fixes its position; a repeated strategy does not change which check fails first.
    /// </summary>
    private static Dictionary<string, List<string>> EffectivePolicy(
        ClaimSetMetadata metadata,
        string resourceName
    )
    {
        Dictionary<string, List<string>> policy = new(StringComparer.InvariantCultureIgnoreCase);
        var actions = metadata
            .Claims.Where(c =>
                string.Equals(c.Name, resourceName, StringComparison.InvariantCultureIgnoreCase)
            )
            .SelectMany(c => metadata.Authorizations.Single(a => a.Id == c.AuthorizationId).Actions);
        foreach (var action in actions)
        {
            if (!policy.TryGetValue(action.Name, out var strategies))
            {
                strategies = [];
                policy.Add(action.Name, strategies);
            }
            foreach (string strategy in action.AuthorizationStrategies.Select(s => s.Name))
            {
                if (!strategies.Contains(strategy, StringComparer.Ordinal))
                {
                    strategies.Add(strategy);
                }
            }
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
