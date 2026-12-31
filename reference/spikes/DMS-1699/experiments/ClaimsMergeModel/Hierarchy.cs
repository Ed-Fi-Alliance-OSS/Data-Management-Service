// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.Models.ClaimsHierarchy;
using EdFi.DmsConfigurationService.Claims.AuthorizationMetadata;

namespace ClaimsMergeModel;

/// <summary>One claim of the hierarchy. Grants and default strategies are kept as text, so they compare by value.</summary>
internal sealed class ClaimNode
{
    public required string Name { get; init; }
    public string Defaults { get; set; } = "";
    public SortedDictionary<string, string> Grants { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ClaimNode> Children { get; init; } = [];

    public ClaimNode Clone() =>
        new()
        {
            Name = Name,
            Defaults = Defaults,
            Grants = new(Grants, StringComparer.OrdinalIgnoreCase),
            Children = Children.ConvertAll(c => c.Clone()),
        };
}

internal static class Hierarchy
{
    public static IEnumerable<(ClaimNode Claim, ClaimNode? Parent)> Walk(
        IEnumerable<ClaimNode> claims,
        ClaimNode? parent = null
    )
    {
        foreach (ClaimNode claim in claims)
        {
            yield return (claim, parent);
            foreach (var below in Walk(claim.Children, claim))
            {
                yield return below;
            }
        }
    }

    public static (ClaimNode? Claim, ClaimNode? Parent) Find(IEnumerable<ClaimNode> claims, string name) =>
        Walk(claims).FirstOrDefault(x => Same(x.Claim.Name, name));

    public static bool HasClaimTwice(IEnumerable<ClaimNode> claims) =>
        Walk(claims).GroupBy(x => x.Claim.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);

    public static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static List<ClaimNode> Parse(JsonNode claims) =>
        claims
            .AsArray()
            .Select(claim =>
            {
                ClaimNode node = new()
                {
                    Name = claim!["name"]!.GetValue<string>(),
                    Defaults = ActionsText(
                        claim["defaultAuthorization"]?["actions"],
                        "name",
                        "authorizationStrategies"
                    ),
                    Children = claim["claims"] is { } children ? Parse(children) : [],
                };
                foreach (JsonNode? grant in claim["claimSets"]?.AsArray() ?? [])
                {
                    node.Grants.TryAdd(
                        grant!["name"]!.GetValue<string>(),
                        ActionsText(grant["actions"], "name", "authorizationStrategyOverrides")
                    );
                }
                return node;
            })
            .ToList();

    /// <summary>For example "Read=None+Create=". Fragments use other property names than the hierarchy.</summary>
    public static string ActionsText(JsonNode? actions, string nameProperty, string strategiesProperty) =>
        string.Join(
            '+',
            (actions?.AsArray() ?? []).Select(action =>
                action![nameProperty]!.GetValue<string>()
                + "="
                + string.Join(
                    '&',
                    (action[strategiesProperty]?.AsArray() ?? []).Select(s => s!["name"]!.GetValue<string>())
                )
            )
        );

    /// <summary>
    /// The access of each claim set, from the resolver of the Configuration Service.
    /// Access is a claim, an action and its strategies.
    /// </summary>
    public static Dictionary<string, HashSet<(string Claim, string Access)>> Access(
        IEnumerable<string> claimSets,
        IEnumerable<ClaimNode> claims
    )
    {
        var metadata = AuthorizationMetadataResolver.Resolve(
            claimSets,
            ToJson(claims).Deserialize<List<Claim>>()!
        );
        return metadata.ClaimSets.ToDictionary(
            claimSet => claimSet.ClaimSetName,
            claimSet =>
            {
                var actionsById = claimSet.Authorizations.ToDictionary(a => a.Id, a => a.Actions);
                return claimSet
                    .Claims.SelectMany(claim =>
                        actionsById[claim.AuthorizationId]
                            .Select(action =>
                                (
                                    claim.Name.ToLowerInvariant(),
                                    action.Name
                                        + "="
                                        + string.Join('&', action.AuthorizationStrategies.Select(s => s.Name))
                                )
                            )
                    )
                    .ToHashSet();
            },
            StringComparer.OrdinalIgnoreCase
        );
    }

    private static JsonArray ToJson(IEnumerable<ClaimNode> claims) =>
        new(
            claims
                .Select(claim =>
                {
                    JsonObject json = new() { ["name"] = claim.Name };
                    if (claim.Defaults.Length > 0)
                    {
                        json["defaultAuthorization"] = new JsonObject
                        {
                            ["actions"] = Actions(claim.Defaults, "authorizationStrategies"),
                        };
                    }
                    json["claimSets"] = new JsonArray(
                        claim
                            .Grants.Select(grant =>
                                (JsonNode)
                                    new JsonObject
                                    {
                                        ["name"] = grant.Key,
                                        ["actions"] = Actions(grant.Value, "authorizationStrategyOverrides"),
                                    }
                            )
                            .ToArray()
                    );
                    json["claims"] = ToJson(claim.Children);
                    return (JsonNode)json;
                })
                .ToArray()
        );

    private static JsonArray Actions(string text, string strategiesProperty) =>
        new(
            text.Split('+')
                .Select(action =>
                {
                    string[] parts = action.Split('=');
                    return (JsonNode)
                        new JsonObject
                        {
                            ["name"] = parts[0],
                            [strategiesProperty] = new JsonArray(
                                parts[1]
                                    .Split('&', StringSplitOptions.RemoveEmptyEntries)
                                    .Select(s => (JsonNode)new JsonObject { ["name"] = s })
                                    .ToArray()
                            ),
                        };
                })
                .ToArray()
        );
}
