// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.Claims.Models;
using EdFi.DmsConfigurationService.Claims;
using EdFi.DmsConfigurationService.Claims.Composition;
using FluentAssertions;
using static EdFi.DmsConfigurationService.Backend.Tests.Unit.Helpers.PublisherReaderSurveyPolicy;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit;

[TestFixture]
public class Given_SurveyReaderPolicy
{
    [TestCase("EdFiAPIPublisherReader", true)]
    [TestCase("EdFiAPI\u00adPublisherReader", true)]
    [TestCase("EdFiAPIPublisherReader ", false)]
    [TestCase("EdFiAPIPublisherReadér", false)]
    public void It_matches_catalog_ambiguity_as_DMS_does(string name, bool matches) =>
        SurveyReaderPolicy.IsDmsReaderName(name).Should().Be(matches);

    [TestCase("Read", false, true)]
    [TestCase("read", true, true)]
    [TestCase("read", false, false)]
    [TestCase("Create", true, false)]
    public void It_checks_resolved_strategies_and_matches_actions_as_DMS_does(
        string readAction,
        bool explicitOverride,
        bool expected
    )
    {
        JsonObject assignment = Assignment(Reader, readAction, "ReadChanges");
        if (explicitOverride)
        {
            assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                new JsonObject { ["name"] = "NamespaceBased" }
            );
        }
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = Leaves("6.1")[0],
                ["defaultAuthorization"] = new JsonObject
                {
                    ["actions"] = new JsonArray(
                        DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                        DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                    ),
                },
                ["claimSets"] = new JsonArray(assignment),
            }
        );

        SurveyReaderPolicy.HasRequiredAccess(hierarchy).Should().Be(expected);
    }

    [TestCase("read", "", true)]
    [TestCase("readChanges", "", true)]
    [TestCase("re\u00adad", "", true)]
    [TestCase("read", "NamespaceBased", true)]
    [TestCase("read", "NamespaceBased+NamespaceBased", true)]
    [TestCase("read", "NamespaceBased+NoFurtherAuthorizationRequired", false)]
    [TestCase("read", "NoFurtherAuthorizationRequired", false)]
    [TestCase("read", "NamespaceBased ", false)]
    [TestCase("read", "namespacebased", false)]
    [TestCase("Create", "", false)]
    public void It_combines_resolved_strategies_for_DMS_equivalent_actions(
        string alias,
        string strategy,
        bool expected
    )
    {
        JsonObject assignment = Assignment(Reader, alias);
        if (strategy.Length > 0)
        {
            assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                strategy.Split('+').Select(s => (JsonNode)new JsonObject { ["name"] = s }).ToArray()
            );
        }
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = SurveyDomain,
                ["defaultAuthorization"] = new JsonObject
                {
                    ["actions"] = new JsonArray(
                        DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                        DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                    ),
                },
                ["claimSets"] = new JsonArray(Assignment(Reader, "Read", "ReadChanges")),
                ["claims"] = new JsonArray(
                    new JsonObject { ["name"] = Leaves("6.1")[0], ["claimSets"] = new JsonArray(assignment) }
                ),
            }
        );
        string original = hierarchy.ToJsonString();

        SurveyReaderPolicy.HasRequiredAccess(hierarchy).Should().Be(expected);
        hierarchy.ToJsonString().Should().Be(original);
    }

    [TestCase("ReadChanges", "NamespaceBased", true)]
    [TestCase("ReadChanges", "NoFurtherAuthorizationRequired", false)]
    [TestCase("Create", "NamespaceBased", false)]
    [TestCase("Read", "NamespaceBased", false)]
    public void It_combines_actions_from_DMS_equivalent_resource_claims(
        string aliasAction,
        string aliasStrategy,
        bool expected
    )
    {
        string resource = Leaves("6.1")[0];
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = resource,
                ["defaultAuthorization"] = DefaultFor("Read", "NamespaceBased"),
                ["claimSets"] = new JsonArray(Assignment(Reader, "Read")),
            },
            new JsonObject
            {
                ["name"] = resource.ToUpperInvariant(),
                ["defaultAuthorization"] = DefaultFor(aliasAction, aliasStrategy),
                ["claimSets"] = new JsonArray(Assignment(Reader, aliasAction)),
            }
        );
        string original = hierarchy.ToJsonString();

        SurveyReaderPolicy.HasRequiredAccess(hierarchy).Should().Be(expected);
        hierarchy.ToJsonString().Should().Be(original);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_requires_access_for_each_distinct_DMS_resource(bool equivalentResource)
    {
        string resource = Leaves("6.1")[0];
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = resource,
                ["defaultAuthorization"] = new JsonObject
                {
                    ["actions"] = new JsonArray(
                        DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                        DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                    ),
                },
                ["claimSets"] = new JsonArray(Assignment(Reader, "Read", "ReadChanges")),
            },
            new JsonObject { ["name"] = equivalentResource ? resource.ToUpperInvariant() : Leaves("6.1")[1] }
        );

        SurveyReaderPolicy.HasRequiredAccess(hierarchy).Should().Be(equivalentResource);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void It_compares_resolved_extension_strategies_without_mutating_the_document(
        bool changesStrategy,
        bool partialGrant
    )
    {
        JsonObject grant = partialGrant
            ? Assignment(Reader, "read")
            : Assignment(Reader, "read", "readChanges");
        foreach (JsonObject action in grant["actions"]!.AsArray().OfType<JsonObject>())
        {
            action["authorizationStrategyOverrides"] = new JsonArray(
                new JsonObject { ["name"] = "NamespaceBased" }
            );
        }
        JsonObject leaf = new() { ["name"] = CustomDomainLeaf, ["claimSets"] = new JsonArray(grant) };
        if (changesStrategy)
        {
            leaf["defaultAuthorization"] = DefaultFor("Read", "NoFurtherAuthorizationRequired");
        }
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = SurveyDomain,
                ["claims"] = new JsonArray(leaf),
                ["defaultAuthorization"] = new JsonObject
                {
                    ["actions"] = new JsonArray(
                        DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                        DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                    ),
                },
            }
        );
        string original = hierarchy.ToJsonString();

        var changes = SurveyReaderPolicy.ExtensionPolicyChanges(hierarchy);

        changes.Should().NotBeNull();
        changes!.Count.Should().Be(changesStrategy || partialGrant ? 1 : 0);
        hierarchy.ToJsonString().Should().Be(original);
    }

    [Test]
    public void It_treats_a_childless_survey_domain_as_the_extension_leaf_that_gains_access()
    {
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = SurveyDomain,
                ["defaultAuthorization"] = new JsonObject
                {
                    ["actions"] = new JsonArray(
                        DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                        DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                    ),
                },
            }
        );

        var changes = SurveyReaderPolicy.ExtensionPolicyChanges(hierarchy);

        changes.Should().NotBeNull();
        changes!.Should().ContainSingle().Which.Should().Equal("0");
    }

    [TestCase(true, "Read,ReadChanges", "NamespaceBased", false)]
    [TestCase(true, "Read", "NamespaceBased", true)]
    [TestCase(true, "Read,ReadChanges", "NoFurtherAuthorizationRequired", true)]
    [TestCase(true, "Read,ReadChanges", "", true)]
    [TestCase(false, "Read,ReadChanges", "NamespaceBased", true)]
    // Same strategy set, but the inherited NamespaceBased check would move ahead of the custom one.
    [TestCase(true, "Read,ReadChanges", "CustomViewCheck+NamespaceBased", true)]
    public void It_compares_extension_access_across_equivalent_resource_claims(
        bool equivalentResource,
        string actions,
        string strategy,
        bool changesPolicy
    )
    {
        JsonArray hierarchy = WithoutReader(
            BundledClaimsProvider.Load("6.1").Nodes!.ClaimsHierarchyNode.AsArray()
        );
        AddEquivalentExtensionGrant(hierarchy, equivalentResource, actions, strategy);
        string original = hierarchy.ToJsonString();

        // Resolved claims are ordered by name with the current culture, which places the
        // extension leaf ahead of its upper-case equivalent; pin it so the order case is stable.
        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        IReadOnlyList<string[]>? changes;
        try
        {
            changes = SurveyReaderPolicy.ExtensionPolicyChanges(hierarchy);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        changes.Should().NotBeNull();
        changes!.Count.Should().Be(changesPolicy ? 1 : 0);
        hierarchy.ToJsonString().Should().Be(original);
    }

    // "customi" and "customI" are DMS-equivalent but sort in opposite orders under these cultures.
    // Under tr-TR the combined order happens to stay the same, under the invariant culture the
    // inherited NamespaceBased check moves ahead of the custom one. The installer and the serving
    // CMS can run under different cultures, so both must choose the survey-leaf grants.
    [TestCase("")]
    [TestCase("tr-TR")]
    public void It_treats_a_culture_dependent_extension_strategy_order_as_a_change(string cultureName)
    {
        const string Extension = "http://example.org/identity/claims/custom/customi";
        JsonArray hierarchy = WithoutReader(
            BundledClaimsProvider.Load("6.1").Nodes!.ClaimsHierarchyNode.AsArray()
        );
        Domain(hierarchy)["claims"]!.AsArray().Add(new JsonObject { ["name"] = Extension });
        JsonObject grant = Assignment(Reader, "Read", "ReadChanges");
        foreach (JsonObject action in grant["actions"]!.AsArray().OfType<JsonObject>())
        {
            action["authorizationStrategyOverrides"] = new JsonArray(
                new JsonObject { ["name"] = "CustomViewCheck" },
                new JsonObject { ["name"] = "NamespaceBased" }
            );
        }
        hierarchy.Add(
            new JsonObject
            {
                ["name"] = "http://example.org/identity/claims/custom/customI",
                ["claimSets"] = new JsonArray(grant),
            }
        );

        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        IReadOnlyList<string[]>? changes;
        try
        {
            changes = SurveyReaderPolicy.ExtensionPolicyChanges(hierarchy);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        changes.Should().NotBeNull();
        changes!.Should().ContainSingle();
    }

    [Test]
    public void It_keeps_the_domain_grant_for_a_case_variant_extension_that_gains_nothing()
    {
        // The extension under the domain already holds both exact actions, so the domain grant
        // changes no occurrence and the strategy order cannot move, whatever the culture.
        const string Extension = "http://example.org/identity/claims/custom/customi";
        JsonArray hierarchy = WithoutReader(
            BundledClaimsProvider.Load("6.1").Nodes!.ClaimsHierarchyNode.AsArray()
        );
        JsonObject own = Assignment(Reader, "Read", "ReadChanges");
        foreach (JsonObject action in own["actions"]!.AsArray().OfType<JsonObject>())
        {
            action["authorizationStrategyOverrides"] = new JsonArray(
                new JsonObject { ["name"] = "NamespaceBased" }
            );
        }
        Domain(hierarchy)["claims"]!
            .AsArray()
            .Add(new JsonObject { ["name"] = Extension, ["claimSets"] = new JsonArray(own) });
        JsonObject grant = Assignment(Reader, "Read", "ReadChanges");
        foreach (JsonObject action in grant["actions"]!.AsArray().OfType<JsonObject>())
        {
            action["authorizationStrategyOverrides"] = new JsonArray(
                new JsonObject { ["name"] = "CustomViewCheck" },
                new JsonObject { ["name"] = "NamespaceBased" }
            );
        }
        hierarchy.Add(
            new JsonObject
            {
                ["name"] = "http://example.org/identity/claims/custom/customI",
                ["claimSets"] = new JsonArray(grant),
            }
        );

        SurveyReaderPolicy.ExtensionPolicyChanges(hierarchy).Should().NotBeNull().And.BeEmpty();
    }

    [Test]
    public void It_grants_survey_leaves_directly_when_the_domain_grant_would_change_an_extension()
    {
        ClaimsDocument bundled = BundledClaimsProvider.Load("6.1").Nodes!;

        ClaimsCompositionResult result = SurveyReaderPolicy.ComposeBundledClaims(
            bundled,
            "unused",
            (document, _) =>
            {
                JsonArray roots = document.ClaimsHierarchyNode.DeepClone().AsArray();
                AddCustomDomainLeaf(roots);
                // A case variant does not hide the exact action name the domain grant would add.
                ClaimSetsOf(Claim(roots, Leaves("6.1")[0])).Add(Assignment(Reader, "read", "ReadChanges"));
                return new(new ClaimsLoadResult(new(document.ClaimSetsNode.DeepClone(), roots), []), []);
            }
        );

        result.LoadResult.Failures.Should().BeEmpty();
        JsonArray composed = result.LoadResult.Nodes!.ClaimsHierarchyNode.AsArray();
        ReaderOf(Domain(composed)).Should().BeNull();
        ReaderOf(Claim(composed, Leaves("6.1")[0]))!["actions"]!
            .AsArray()
            .Select(NameOf)
            .Should()
            .Equal("read", "ReadChanges", "Read");
        foreach (string leaf in Leaves("6.1").Skip(1))
        {
            ReaderOf(Claim(composed, leaf))!["actions"]!
                .AsArray()
                .Select(NameOf)
                .Should()
                .Equal("Read", "ReadChanges");
        }
        ClaimSetsOf(Claim(composed, CustomDomainLeaf)).Should().BeEmpty();
        SurveyReaderPolicy.HasRequiredAccess(composed).Should().BeTrue();
    }

    [Test]
    public void It_fails_closed_when_the_composed_hierarchy_cannot_be_read()
    {
        ClaimsDocument bundled = new(
            new JsonArray(),
            new JsonArray(
                new JsonObject
                {
                    ["name"] = SurveyDomain,
                    ["claimSets"] = new JsonArray(Assignment(Reader, "Read", "ReadChanges")),
                }
            )
        );
        // A null authorizationStrategyOverrides cannot be classified by the runtime resolver.
        JsonObject unreadableAssignment = Assignment("Custom", "Read");
        unreadableAssignment["actions"]![0]!["authorizationStrategyOverrides"] = null;
        JsonArray unreadable = new(
            new JsonObject
            {
                ["name"] = SurveyDomain,
                ["claims"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = CustomDomainLeaf,
                        ["claimSets"] = new JsonArray(unreadableAssignment),
                    }
                ),
            }
        );

        ClaimsCompositionResult result = SurveyReaderPolicy.ComposeBundledClaims(
            bundled,
            "unused",
            (document, _) => new(new ClaimsLoadResult(new(document.ClaimSetsNode, unreadable), []), [])
        );

        result.LoadResult.Nodes.Should().BeNull();
        result
            .LoadResult.Failures.Should()
            .ContainSingle()
            .Which.FailureType.Should()
            .Be(SurveyReaderPolicy.ExtensionAccessExpansion);
    }
}
