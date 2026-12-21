// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.AuthorizationMetadata;
using EdFi.DmsConfigurationService.Backend.Claims;
using EdFi.DmsConfigurationService.Backend.Claims.Models;
using EdFi.DmsConfigurationService.Backend.ClaimsDataLoader;
using EdFi.DmsConfigurationService.Claims;
using EdFi.DmsConfigurationService.Claims.AuthorizationMetadata;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static EdFi.DmsConfigurationService.Backend.Tests.Unit.Helpers.PublisherReaderSurveyPolicy;
using HierarchyClaim = EdFi.DmsConfigurationService.Backend.Models.ClaimsHierarchy.Claim;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit;

[TestFixture]
public class Given_Hybrid_survey_extension_claims
{
    private string _directory = null!;
    private ILogger<ClaimsProvider> _logger = null!;
    private const string DomainLookup = "domains/surveyDomain";
    private const string ExtensionLookup = "custom/surveyExtension";

    [SetUp]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"survey-fragments-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _logger = A.Fake<ILogger<ClaimsProvider>>();
    }

    [TearDown]
    public void Cleanup() => Directory.Delete(_directory, true);

    private ClaimsProvider Provider(
        string standard = "6.1",
        ClaimsSource source = ClaimsSource.Hybrid,
        IClaimsFragmentComposer? composer = null
    ) =>
        new(
            _logger,
            Options.Create(
                new ClaimsOptions
                {
                    ClaimsSource = source,
                    ClaimsDirectory = _directory,
                    DataStandardVersion = standard,
                }
            ),
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance),
            composer ?? new ClaimsFragmentComposer(NullLogger<ClaimsFragmentComposer>.Instance)
        );

    private void WriteFragments(params string[] actions)
    {
        File.WriteAllText(
            Path.Combine(_directory, "001-extension-claims.json"),
            new JsonObject
            {
                ["resourceClaims"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = DomainLookup,
                        ["isParent"] = true,
                        ["children"] = new JsonArray(new JsonObject { ["name"] = CustomDomainLeaf }),
                    }
                ),
            }.ToJsonString()
        );
        if (actions.Length > 0)
        {
            // A separate, later fragment grants the extension explicitly.
            File.WriteAllText(
                Path.Combine(_directory, "002-reader-claims.json"),
                new JsonObject
                {
                    ["name"] = Reader,
                    ["resourceClaims"] = new JsonArray(
                        new JsonObject
                        {
                            ["name"] = ExtensionLookup,
                            ["authorizationStrategyOverridesForCRUD"] = new JsonArray([
                                .. actions.Select(action =>
                                    (JsonNode)
                                        new JsonObject
                                        {
                                            ["actionName"] = action,
                                            ["authorizationStrategies"] = new JsonArray(
                                                new JsonObject { ["name"] = "NamespaceBased" }
                                            ),
                                        }
                                ),
                            ]),
                        }
                    ),
                }.ToJsonString()
            );
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_grants_survey_leaves_directly_on_initialization_and_reload(bool partialGrant)
    {
        WriteFragments(partialGrant ? ["Read"] : []);
        ClaimsProvider provider = Provider();

        ClaimsDocument initialized = provider.GetClaimsDocumentNodes();

        // The domain grant would reach the extension, so each shipped survey leaf is granted instead.
        JsonArray roots = initialized.ClaimsHierarchyNode.AsArray();
        ReaderOf(Domain(roots)).Should().BeNull();
        var metadata = AuthorizationMetadataResolver
            .Resolve([Reader], initialized.ClaimsHierarchyNode.Deserialize<List<HierarchyClaim>>()!)
            .ClaimSets.Single();
        foreach (string leaf in Leaves("6.1"))
        {
            ReaderOf(Claim(roots, leaf))!["actions"]!
                .AsArray()
                .Select(NameOf)
                .Should()
                .Equal("Read", "ReadChanges");
            Policy(metadata, leaf)
                .Should()
                .Equal(new[] { "Read=NamespaceBased", "ReadChanges=NamespaceBased" }, leaf);
        }
        if (partialGrant)
        {
            Policy(metadata, CustomDomainLeaf).Should().Equal("Read=NamespaceBased");
        }
        else
        {
            metadata.Claims.Should().NotContain(c => c.Name == CustomDomainLeaf);
        }

        IClaimsDataLoader loader = A.Fake<IClaimsDataLoader>();
        ClaimsDocument? reloaded = null;
        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._))
            .Invokes((ClaimsDocument document) => reloaded = document)
            .Returns(new ClaimsDataLoadResult.Success(0, true));
        ClaimsUploadService uploads = new(
            NullLogger<ClaimsUploadService>.Instance,
            provider,
            loader,
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance)
        );

        (await uploads.ReloadClaimsAsync()).Success.Should().BeTrue();

        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._)).MustHaveHappenedOnceExactly();
        // Reload stores the same survey-leaf composition that initialization produced.
        JsonNode
            .DeepEquals(reloaded!.ClaimsHierarchyNode, initialized.ClaimsHierarchyNode)
            .Should()
            .BeTrue();
    }

    private static IEnumerable<string> Policy(ClaimSetMetadata metadata, string resource)
    {
        int id = metadata.Claims.Single(c => c.Name == resource).AuthorizationId;
        return metadata
            .Authorizations.Single(a => a.Id == id)
            .Actions.Select(a =>
                $"{a.Name}={string.Join("+", a.AuthorizationStrategies.Select(s => s.Name))}"
            );
    }

    [Test]
    public async Task It_fails_closed_on_initialization_and_reload_when_the_composition_cannot_be_checked()
    {
        // The composer returns policy that the runtime resolver cannot classify.
        IClaimsFragmentComposer composer = A.Fake<IClaimsFragmentComposer>();
        A.CallTo(() => composer.ComposeClaimsFromFragments(A<ClaimsDocument>._, A<string>._))
            .ReturnsLazily(
                (ClaimsDocument document, string _) =>
                {
                    JsonArray roots = document.ClaimsHierarchyNode.DeepClone().AsArray();
                    JsonObject unreadable = Assignment("Custom", "Read");
                    unreadable["actions"]![0]!["authorizationStrategyOverrides"] = null;
                    ClaimSetsOf(AddCustomDomainLeaf(roots)).Add(unreadable);
                    return new ClaimsLoadResult(
                        new ClaimsDocument(document.ClaimSetsNode.DeepClone(), roots),
                        []
                    );
                }
            );
        ClaimsProvider provider = Provider(composer: composer);

        // The failure is returned as is; the provider must not fall back to base claims.
        ClaimsLoadResult result = provider.LoadClaimsFromSource();
        result.Nodes.Should().BeNull();
        result
            .Failures.Should()
            .ContainSingle()
            .Which.FailureType.Should()
            .Be("SurveyExtensionAccessExpansion");
        Action initialize = () => provider.GetClaimsDocumentNodes();
        initialize.Should().Throw<InvalidOperationException>();

        IClaimsDataLoader loader = A.Fake<IClaimsDataLoader>();
        ClaimsUploadService uploads = new(
            NullLogger<ClaimsUploadService>.Instance,
            provider,
            loader,
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance)
        );
        Guid reloadId = provider.ReloadId;
        (await uploads.ReloadClaimsAsync()).Success.Should().BeFalse();
        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._)).MustNotHaveHappened();
        provider.ReloadId.Should().Be(reloadId);
        Fake.GetCalls(_logger)
            .Where(call =>
                call.Method.Name == nameof(ILogger.Log) && call.GetArgument<LogLevel>(0) == LogLevel.Error
            )
            .Select(call => call.Arguments[2]!.ToString() ?? string.Empty)
            .Should()
            .Contain(message => message.Contains("SurveyExtensionAccessExpansion"));
    }

    [Test]
    public void It_accepts_explicit_extension_actions_from_a_later_fragment()
    {
        WriteFragments("Read", "ReadChanges");
        ClaimsLoadResult result = Provider().LoadClaimsFromSource();
        result.Failures.Should().BeEmpty();
        JsonObject extension = Claim(result.Nodes!.ClaimsHierarchyNode.AsArray(), CustomDomainLeaf);
        ReaderOf(extension)!["actions"]!.AsArray().Select(NameOf).Should().Equal("Read", "ReadChanges");
        AssertExtensionPolicy(result.Nodes, "6.1", "Read=NamespaceBased", "ReadChanges=NamespaceBased");
    }

    [Test]
    public async Task It_preserves_case_variant_namespace_access_during_initialization_and_reload()
    {
        WriteFragments("read", "readChanges");
        ClaimsProvider provider = Provider();
        ClaimsDocument initialized = provider.GetClaimsDocumentNodes();
        AssertExtensionPolicy(
            initialized,
            "6.1",
            "Read=NamespaceBased",
            "ReadChanges=NamespaceBased",
            "read=NamespaceBased",
            "readChanges=NamespaceBased"
        );
        ReaderOf(Claim(initialized.ClaimsHierarchyNode.AsArray(), CustomDomainLeaf))!["actions"]!
            .AsArray()
            .Select(NameOf)
            .Should()
            .Equal("read", "readChanges");

        IClaimsDataLoader loader = A.Fake<IClaimsDataLoader>();
        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._))
            .Returns(new ClaimsDataLoadResult.Success(0, true));
        ClaimsUploadService uploads = new(
            NullLogger<ClaimsUploadService>.Instance,
            provider,
            loader,
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance)
        );

        (await uploads.ReloadClaimsAsync()).Success.Should().BeTrue();

        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void It_keeps_ds52_extension_inheritance()
    {
        WriteFragments();
        ClaimsLoadResult result = Provider("5.2").LoadClaimsFromSource();
        result.Failures.Should().BeEmpty();
        AssertExtensionPolicy(result.Nodes!, "5.2", "Read=NamespaceBased", "ReadChanges=NamespaceBased");
    }

    [Test]
    public async Task It_accepts_an_equivalent_claim_with_existing_namespace_access_on_initialization_and_reload()
    {
        const string Assessment = "http://ed-fi.org/identity/claims/ed-fi/assessment";
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "001-assessment-alias-claims.json"),
            new JsonObject
            {
                ["resourceClaims"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = DomainLookup,
                        ["isParent"] = true,
                        ["children"] = new JsonArray(new JsonObject { ["name"] = Assessment }),
                    }
                ),
            }.ToJsonString()
        );
        ClaimsProvider provider = Provider();

        ClaimsDocument initialized = provider.GetClaimsDocumentNodes();

        ReaderOf(Domain(initialized.ClaimsHierarchyNode.AsArray())).Should().NotBeNull();
        var metadata = AuthorizationMetadataResolver
            .Resolve([Reader], initialized.ClaimsHierarchyNode.Deserialize<List<HierarchyClaim>>()!)
            .ClaimSets.Single();
        metadata.Claims.Where(c => c.Name == Assessment).Should().HaveCount(2);
        metadata
            .Claims.Where(c => c.Name == Assessment)
            .SelectMany(c => metadata.Authorizations.Single(a => a.Id == c.AuthorizationId).Actions)
            .SelectMany(a => a.AuthorizationStrategies)
            .Select(s => s.Name)
            .Distinct()
            .Should()
            .Equal("NamespaceBased");

        IClaimsDataLoader loader = A.Fake<IClaimsDataLoader>();
        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._))
            .Returns(new ClaimsDataLoadResult.Success(0, true));
        ClaimsUploadService uploads = new(
            NullLogger<ClaimsUploadService>.Instance,
            provider,
            loader,
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance)
        );

        (await uploads.ReloadClaimsAsync()).Success.Should().BeTrue();
        A.CallTo(() => loader.UpdateClaimsAsync(A<ClaimsDocument>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void It_keeps_filesystem_domain_inheritance_under_operator_control()
    {
        ClaimsDocument document = BundledClaimsProvider.Load("6.1").Nodes!;
        File.WriteAllText(
            Path.Combine(_directory, "Claims.json"),
            new JsonObject
            {
                ["claimSets"] = document.ClaimSetsNode.DeepClone(),
                ["claimsHierarchy"] = document.ClaimsHierarchyNode.DeepClone(),
            }.ToJsonString()
        );
        WriteFragments();
        ClaimsLoadResult result = Provider(source: ClaimsSource.Filesystem).LoadClaimsFromSource();
        result.Failures.Should().BeEmpty();
        AssertExtensionPolicy(result.Nodes!, "6.1", "Read=NamespaceBased", "ReadChanges=NamespaceBased");
    }

    private static void AssertExtensionPolicy(
        ClaimsDocument document,
        string standard,
        params string[] expected
    )
    {
        JsonArray roots = document.ClaimsHierarchyNode.AsArray();
        AllClaims(roots).Where(c => NameOf(c) == SurveyDomain).Should().ContainSingle();
        JsonObject domain = Domain(roots);
        domain["claims"]!.AsArray().Should().Contain(c => NameOf(c) == CustomDomainLeaf);
        if (standard == "6.1")
        {
            roots.Should().Contain(domain);
        }
        else
        {
            Claim(roots, RelationshipBasedData)["claims"]!.AsArray().Should().Contain(domain);
        }
        var metadata = AuthorizationMetadataResolver
            .Resolve([Reader], document.ClaimsHierarchyNode.Deserialize<List<HierarchyClaim>>()!)
            .ClaimSets.Single();
        var extension = metadata.Claims.Single(c => c.Name == CustomDomainLeaf);
        metadata
            .Authorizations.Single(a => a.Id == extension.AuthorizationId)
            .Actions.Select(a =>
                $"{a.Name}={string.Join("+", a.AuthorizationStrategies.Select(s => s.Name))}"
            )
            .Order(StringComparer.Ordinal)
            .Should()
            .Equal(expected.Order(StringComparer.Ordinal));
    }

    [TestCase("Read", "NamespaceBased")]
    [TestCase("Read", "NoFurtherAuthorizationRequired")]
    [TestCase("Create", "NoFurtherAuthorizationRequired")]
    public void It_preserves_an_existing_domain_fragment_and_its_extension_access(
        string action,
        string strategy
    )
    {
        WriteFragments();
        File.WriteAllText(
            Path.Combine(_directory, "000-domain-reader-claims.json"),
            new JsonObject
            {
                ["name"] = Reader,
                ["resourceClaims"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = DomainLookup,
                        ["authorizationStrategyOverridesForCRUD"] = new JsonArray(
                            new JsonObject
                            {
                                ["actionName"] = action,
                                ["authorizationStrategies"] = new JsonArray(
                                    new JsonObject { ["name"] = strategy }
                                ),
                            }
                        ),
                    }
                ),
            }.ToJsonString()
        );
        ClaimsDocument legacy = BundledClaimsProvider.Load("6.1").Nodes!;
        RemoveReader(Domain(legacy.ClaimsHierarchyNode.AsArray()));
        ClaimsLoadResult before = new ClaimsFragmentComposer(
            NullLogger<ClaimsFragmentComposer>.Instance
        ).ComposeClaimsFromFragments(legacy, _directory);
        before.Failures.Should().BeEmpty();

        ClaimsLoadResult after = Provider().LoadClaimsFromSource();

        after.Failures.Should().BeEmpty();
        JsonNode
            .DeepEquals(after.Nodes!.ClaimsHierarchyNode, before.Nodes!.ClaimsHierarchyNode)
            .Should()
            .BeTrue();
        JsonNode.DeepEquals(after.Nodes.ClaimSetsNode, before.Nodes.ClaimSetsNode).Should().BeTrue();
        AssertExtensionPolicy(after.Nodes, "6.1", $"{action}={strategy}");
    }
}
