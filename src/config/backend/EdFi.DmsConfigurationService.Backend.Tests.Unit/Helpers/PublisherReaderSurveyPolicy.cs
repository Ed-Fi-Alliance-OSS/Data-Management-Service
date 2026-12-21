// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.Deploy;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.Helpers;

/// <summary>Engine-independent policy fixtures for the Reader survey catalog upgrades.</summary>
public static class PublisherReaderSurveyPolicy
{
    public const string SurveyDomain = "http://ed-fi.org/identity/claims/domains/surveyDomain";
    public const string RelationshipBasedData =
        "http://ed-fi.org/identity/claims/domains/relationshipBasedData";
    public const string Reader = "EdFiAPIPublisherReader";
    public const string CustomDomainLeaf = "http://example.org/identity/claims/custom/surveyExtension";
    public static readonly string[] NamedClaimSets =
    [
        "EdFiSandbox",
        "EdFiAPIPublisherWriter",
        "EducationPreparationProgram",
        "SeedLoader",
    ];

    private static readonly string[] _edFiLeaves =
    [
        "survey",
        "surveyQuestion",
        "surveyQuestionResponse",
        "surveyResponse",
        "surveySection",
        "surveySectionResponse",
    ];

    public static string[] Leaves(string standard) =>
        standard == "6.1"
            ?
            [
                .. _edFiLeaves.Select(l => $"http://ed-fi.org/identity/claims/ed-fi/{l}"),
                "http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation",
                "http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation",
                "http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse",
            ]
            :
            [
                .. _edFiLeaves.Select(l => $"http://ed-fi.org/identity/claims/ed-fi/{l}"),
                "http://ed-fi.org/identity/claims/tpdm/surveyResponsePersonTargetAssociation",
                "http://ed-fi.org/identity/claims/tpdm/surveySectionResponsePersonTargetAssociation",
            ];

    public static string ErrorText(DatabaseDeployResult result) =>
        result.Should().BeOfType<DatabaseDeployResult.DatabaseDeployFailure>().Subject.Error?.ToString()
        ?? "";

    public static IEnumerable<JsonNode> AllClaims(JsonArray claims)
    {
        foreach (JsonNode? claim in claims)
        {
            if (claim is null)
            {
                continue;
            }

            yield return claim;

            if (claim["claims"] is JsonArray children)
            {
                foreach (JsonNode child in AllClaims(children))
                {
                    yield return child;
                }
            }
        }
    }

    public static string? NameOf(JsonNode? node) => node?["name"]?.GetValue<string>();

    public static JsonObject Domain(JsonArray roots) =>
        AllClaims(roots).Single(c => NameOf(c) == SurveyDomain).AsObject();

    public static JsonObject Claim(JsonArray roots, string name) =>
        AllClaims(roots).Single(c => NameOf(c) == name).AsObject();

    public static JsonArray ClaimSetsOf(JsonObject claim)
    {
        if (claim["claimSets"] is not JsonArray claimSets)
        {
            claimSets = [];
            claim["claimSets"] = claimSets;
        }

        return claimSets;
    }

    public static JsonNode? ReaderOf(JsonObject claim) =>
        ClaimSetsOf(claim).SingleOrDefault(c => NameOf(c) == Reader);

    public static void RemoveReader(JsonObject domain) => ClaimSetsOf(domain).Remove(ReaderOf(domain));

    public static JsonObject Assignment(string name, params string[] actions) =>
        new()
        {
            ["name"] = name,
            ["actions"] = new JsonArray([.. actions.Select(a => (JsonNode)new JsonObject { ["name"] = a })]),
        };

    public static JsonObject DefaultFor(string action, string strategy) =>
        new()
        {
            ["actions"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = action,
                    ["authorizationStrategies"] = new JsonArray(new JsonObject { ["name"] = strategy }),
                }
            ),
        };

    /// <summary>Hierarchy JSON with the Reader assignment of the DS 6.1 survey domain removed.</summary>
    public static JsonArray WithoutReader(JsonArray roots)
    {
        JsonArray copy = JsonNode.Parse(roots.ToJsonString())!.AsArray();
        RemoveReader(Domain(copy));
        return copy;
    }

    private static string Leaf(string name) => $"http://ed-fi.org/identity/claims/ed-fi/{name}";

    private static JsonObject Override(JsonObject assignment)
    {
        assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
            new JsonObject { ["name"] = "NoFurtherAuthorizationRequired" }
        );
        return assignment;
    }

    /// <summary>Add a custom, non-survey leaf under the survey domain and return it.</summary>
    public static JsonObject AddCustomDomainLeaf(JsonArray roots)
    {
        JsonObject leaf = new() { ["name"] = CustomDomainLeaf };
        Domain(roots)["claims"]!.AsArray().Add(leaf);
        return leaf;
    }

    /// <summary>Move a shipped resource under a custom root to exercise resolver lineage outside the domain.</summary>
    public static JsonObject ReparentSurveyResource(JsonArray roots, string leaf)
    {
        JsonObject resource = Claim(roots, leaf);
        resource.Parent!.AsArray().Remove(resource);
        JsonObject host = new()
        {
            ["name"] = "http://example.org/identity/claims/custom/surveys",
            ["defaultAuthorization"] = new JsonObject
            {
                ["actions"] = new JsonArray(
                    DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                    DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                ),
            },
            ["claims"] = new JsonArray(resource),
        };
        roots.Add(host);
        return host;
    }

    public static void AddSurveyResourceAlias(JsonArray roots, string suffix, string action, string strategy)
    {
        JsonObject alias = new() { ["name"] = $"http://ed-fi.org/identity/claims/ed-fi/{suffix}" };
        if (action.Length > 0)
        {
            JsonObject grant = Assignment(Reader, action);
            grant["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                strategy.Length == 0 ? [] : [new JsonObject { ["name"] = strategy }]
            );
            alias["claimSets"] = new JsonArray(grant);
        }
        roots.Add(alias);
    }

    public static void AddEquivalentExtensionGrant(
        JsonArray roots,
        bool equivalentResource,
        string actions,
        string strategy
    )
    {
        AddCustomDomainLeaf(roots);
        JsonObject grant = Assignment(Reader, actions.Split(','));
        foreach (JsonObject action in grant["actions"]!.AsArray().OfType<JsonObject>())
        {
            // "A+B" lists several strategies in that order.
            action["authorizationStrategyOverrides"] = new JsonArray(
                strategy.Length == 0
                    ? []
                    : [.. strategy.Split('+').Select(s => (JsonNode)new JsonObject { ["name"] = s })]
            );
        }
        roots.Add(
            new JsonObject
            {
                ["name"] = equivalentResource
                    ? CustomDomainLeaf.ToUpperInvariant()
                    : CustomDomainLeaf + "Other",
                ["claimSets"] = new JsonArray(grant),
            }
        );
    }

    /// <summary>
    /// Asserts the survey-leaf form of the DS 6.1 upgrade, used when the domain grant would change
    /// another leaf: the document gains only a Reader assignment of Read and ReadChanges on each
    /// shipped survey leaf under the domain, every survey leaf has namespace-based read access, and
    /// every other Reader policy is unchanged.
    /// </summary>
    public static void AssertSurveyLeafGrants(
        JsonArray before,
        JsonArray after,
        IDictionary<string, string> readerBefore,
        IDictionary<string, string> readerAfter
    )
    {
        string[] leaves = Leaves("6.1");
        JsonArray expected = JsonNode.Parse(before.ToJsonString())!.AsArray();
        foreach (
            JsonObject leaf in Domain(expected)["claims"]!
                .AsArray()
                .OfType<JsonObject>()
                .Where(c => leaves.Contains(NameOf(c) ?? ""))
        )
        {
            ClaimSetsOf(leaf).Add(Assignment(Reader, "Read", "ReadChanges"));
        }
        JsonNode.DeepEquals(after, expected).Should().BeTrue(after.ToJsonString());

        foreach (string leaf in leaves)
        {
            readerAfter[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
        }
        readerAfter
            .Where(p => !leaves.Contains(p.Key))
            .Should()
            .Equal(readerBefore.Where(p => !leaves.Contains(p.Key)));
    }

    public static IEnumerable<PolicyConflictCase> CommonConflicts() =>
        [
            new(
                "mixed_root_and_nested_domains",
                roots =>
                    Claim(roots, RelationshipBasedData)["claims"]!.AsArray().Add(Domain(roots).DeepClone()),
                "survey-domain-duplicate"
            ),
            new(
                "reparented_ancestor_write_grant",
                roots =>
                    ClaimSetsOf(ReparentSurveyResource(roots, Leaf("survey")))
                        .Add(Assignment(Reader, "Read", "ReadChanges", "Create")),
                "reader-effective-policy"
            ),
            new(
                "reparented_ancestor_default_defeats_namespace",
                roots =>
                {
                    JsonObject host = ReparentSurveyResource(roots, Leaf("survey"));
                    ClaimSetsOf(host).Add(Assignment(Reader, "Read", "ReadChanges"));
                    host["defaultAuthorization"] = DefaultFor("Read", "NoFurtherAuthorizationRequired");
                },
                "reader-effective-policy"
            ),
            new(
                "reparented_ancestor_malformed_grants",
                roots => ReparentSurveyResource(roots, Leaf("survey"))["claimSets"] = null,
                "malformed-policy"
            ),
            new(
                "ds61_domain_nested_without_a_parent_grant",
                roots =>
                {
                    JsonObject domain = Domain(roots);
                    roots.Remove(domain);
                    JsonObject parent = Claim(roots, RelationshipBasedData);
                    ClaimSetsOf(parent).Remove(ReaderOf(parent));
                    parent["claims"]!.AsArray().Add(domain);
                },
                "reader-leaf-not-granted"
            ),
            new(
                "numeric_default_action_name",
                roots =>
                    Domain(roots)["defaultAuthorization"] = new JsonObject
                    {
                        ["actions"] = new JsonArray(new JsonObject { ["name"] = 5 }),
                    },
                "malformed-policy"
            ),
            new(
                "numeric_default_strategy_name",
                roots =>
                    Domain(roots)["defaultAuthorization"] = new JsonObject
                    {
                        ["actions"] = new JsonArray(
                            new JsonObject
                            {
                                ["name"] = "Read",
                                ["authorizationStrategies"] = new JsonArray(new JsonObject { ["name"] = 5 }),
                            }
                        ),
                    },
                "malformed-policy"
            ),
            new(
                "numeric_claim_set_grant_name",
                roots =>
                    ClaimSetsOf(Claim(roots, Leaf("survey")))
                        .Add(new JsonObject { ["name"] = 5, ["actions"] = new JsonArray() }),
                "malformed-policy"
            ),
            new(
                "numeric_grant_action_name",
                roots =>
                    ClaimSetsOf(Claim(roots, Leaf("survey")))
                        .Add(
                            new JsonObject
                            {
                                ["name"] = "Other",
                                ["actions"] = new JsonArray(new JsonObject { ["name"] = 5 }),
                            }
                        ),
                "malformed-policy"
            ),
            new(
                "numeric_override_name",
                roots =>
                    ClaimSetsOf(Claim(roots, Leaf("survey")))
                        .Add(
                            new JsonObject
                            {
                                ["name"] = "Other",
                                ["actions"] = new JsonArray(
                                    new JsonObject
                                    {
                                        ["name"] = "Read",
                                        ["authorizationStrategyOverrides"] = new JsonArray(
                                            new JsonObject { ["name"] = 5 }
                                        ),
                                    }
                                ),
                            }
                        ),
                "malformed-policy"
            ),
            new(
                "survey_resource_not_a_leaf",
                roots =>
                    Claim(roots, Leaf("survey"))["claims"] = new JsonArray(
                        new JsonObject { ["name"] = "custom-child" }
                    ),
                "survey-resource-not-leaf"
            ),
            new(
                "root_override",
                roots => ClaimSetsOf(Domain(roots)).Add(Override(Assignment(Reader, "Read"))),
                "reader-override"
            ),
            new(
                "root_write",
                roots => ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "Read", "Create")),
                "reader-action-unsupported"
            ),
            new(
                "root_unknown_action",
                roots => ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "Frobnicate")),
                "reader-action-unsupported"
            ),
            new(
                "root_lower_case_action",
                roots => ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "read")),
                "reader-effective-policy"
            ),
            new(
                "root_duplicate_action",
                roots => ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "Read", "Read")),
                "reader-action-duplicate"
            ),
            new(
                "duplicate_reader_assignment",
                roots =>
                {
                    JsonArray sets = ClaimSetsOf(Domain(roots));
                    sets.Add(Assignment(Reader, "Read"));
                    sets.Add(Assignment("edfiapipublisherreader", "ReadChanges"));
                },
                "reader-assignment-duplicate"
            ),
            new(
                "duplicate_reader_assignment_with_effective_access",
                roots =>
                {
                    JsonArray sets = ClaimSetsOf(Domain(roots));
                    sets.Add(Assignment(Reader, "Read", "ReadChanges"));
                    sets.Add(Assignment("edfiapipublisherreader", "Read"));
                },
                "reader-assignment-duplicate"
            ),
            new(
                "descendant_default_defeats_namespace",
                roots =>
                    Claim(roots, Leaf("survey"))["defaultAuthorization"] = DefaultFor(
                        "Read",
                        "NoFurtherAuthorizationRequired"
                    ),
                "reader-effective-policy"
            ),
            new(
                "descendant_reader_write_grant",
                roots => ClaimSetsOf(Claim(roots, Leaf("surveySection"))).Add(Assignment(Reader, "Create")),
                "reader-effective-policy"
            ),
            new(
                "domain_default_not_namespace",
                roots =>
                    Domain(roots)["defaultAuthorization"] = DefaultFor(
                        "Read",
                        "RelationshipsWithEdOrgsAndPeople"
                    ),
                "domain-default-incompatible"
            ),
            new(
                "domain_duplicated",
                roots => roots.Add(JsonNode.Parse(Domain(roots).ToJsonString())),
                "survey-domain-duplicate"
            ),
            new(
                "domain_unexpected_placement",
                roots =>
                {
                    JsonObject domain = Domain(roots);
                    roots.Remove(domain);
                    // A custom parent that grants the Reader nothing; the shipped student claim
                    // would let the domain inherit the Reader's student grant.
                    roots.Add(
                        new JsonObject
                        {
                            ["name"] = "http://example.org/identity/claims/custom/container",
                            ["claims"] = new JsonArray(domain),
                        }
                    );
                },
                "reader-leaf-not-granted"
            ),
            new("claimSets_is_null", roots => Domain(roots)["claimSets"] = null, "malformed-policy"),
            new(
                "named_assignment_actions_is_a_string",
                roots => ClaimSetsOf(Domain(roots))[0]!["actions"] = "Read",
                "malformed-policy"
            ),
            new(
                "claims_is_a_scalar_elsewhere",
                roots => Claim(roots, Leaf("student"))["claims"] = 5,
                "claims-not-array"
            ),
        ];
}

public sealed record PolicyConflictCase(string Name, Action<JsonArray> Mutate, string Reason);
