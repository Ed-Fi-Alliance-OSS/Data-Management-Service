// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace ClaimsMergeModel;

/// <summary>What a fragment file asks for, read from its JSON and not from the composer.</summary>
internal sealed record Fragment(
    string Defines,
    IReadOnlyList<(string Claim, string Parent)> Children,
    IReadOnlyList<(string Claim, string Defaults)> Parents,
    IReadOnlyList<(string Claim, string ClaimSet, string Grant)> Grants
)
{
    private const string ClaimUri = "http://x/claims/";

    public static Fragment Parse(string content)
    {
        JsonNode json = JsonNode.Parse(content)!;
        string name = json["name"]!.GetValue<string>();
        string defines = "";
        List<(string, string)> children = [];
        List<(string, string)> parents = [];
        List<(string, string, string)> grants = [];

        foreach (JsonNode? entry in json["resourceClaims"]!.AsArray())
        {
            string claim = FullName(entry!["name"]!.GetValue<string>());
            if (entry["isParent"]?.GetValue<bool>() != true)
            {
                defines = name;
                grants.Add(
                    (
                        claim,
                        name,
                        Hierarchy.ActionsText(
                            entry["authorizationStrategyOverridesForCRUD"],
                            "actionName",
                            "authorizationStrategies"
                        )
                    )
                );
                continue;
            }

            string defaults = Hierarchy.ActionsText(
                entry["_defaultAuthorizationStrategiesForCrud"],
                "actionName",
                "authorizationStrategies"
            );
            parents.Add((claim, defaults));
            children.AddRange(
                entry["children"]!.AsArray().Select(c => (c!["name"]!.GetValue<string>(), claim))
            );
            grants.AddRange(
                (entry["claimSets"]?.AsArray() ?? []).Select(c =>
                    (
                        claim,
                        c!["name"]!.GetValue<string>(),
                        Hierarchy.ActionsText(c["actions"], "name", "authorizationStrategyOverrides")
                    )
                )
            );
        }
        return new(defines, children, parents, grants);
    }

    private static string FullName(string name) => name.StartsWith(ClaimUri) ? name : ClaimUri + name;
}
