// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.Claims;
using EdFi.DmsConfigurationService.Backend.Claims.Models;
using EdFi.DmsConfigurationService.Backend.ClaimsDataLoader;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Claims;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static EdFi.DmsConfigurationService.Backend.Tests.Unit.Helpers.PublisherReaderSurveyPolicy;
using InitialClaimsLoader = EdFi.DmsConfigurationService.Backend.ClaimsDataLoader.ClaimsDataLoader;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit;

[TestFixture]
public class Given_Hybrid_survey_extension_claims
{
    private string _directory = null!;

    [SetUp]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"survey-fragments-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void Cleanup() => Directory.Delete(_directory, true);

    private ClaimsProvider Provider(string standard = "6.1", ClaimsSource source = ClaimsSource.Hybrid) =>
        new(
            NullLogger<ClaimsProvider>.Instance,
            Options.Create(
                new ClaimsOptions
                {
                    ClaimsSource = source,
                    ClaimsDirectory = _directory,
                    DataStandardVersion = standard,
                }
            ),
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance),
            new ClaimsFragmentComposer(NullLogger<ClaimsFragmentComposer>.Instance)
        );

    private void WriteFragments(string name, params string[] actions)
    {
        File.WriteAllText(
            Path.Combine(_directory, "001-extension-claims.json"),
            new JsonObject
            {
                ["resourceClaims"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = SurveyDomain,
                        ["isParent"] = true,
                        ["children"] = new JsonArray(new JsonObject { ["name"] = name }),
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
                            ["name"] = name,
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
    public async Task It_rejects_implicit_extension_access_before_initialization_or_reload(bool partialGrant)
    {
        WriteFragments(CustomDomainLeaf, partialGrant ? ["Read"] : []);
        ClaimsProvider provider = Provider();
        ClaimsLoadResult result = provider.LoadClaimsFromSource();
        result.Nodes.Should().BeNull();
        result
            .Failures.Should()
            .ContainSingle()
            .Which.FailureType.Should()
            .Be("SurveyExtensionAccessExpansion");
        Action initialize = () => provider.GetClaimsDocumentNodes();
        initialize.Should().Throw<InvalidOperationException>();

        IClaimsTableValidator tables = A.Fake<IClaimsTableValidator>();
        A.CallTo(() => tables.AreClaimsTablesEmptyAsync()).Returns(true);
        IClaimSetRepository claimSets = A.Fake<IClaimSetRepository>();
        IClaimsHierarchyRepository hierarchy = A.Fake<IClaimsHierarchyRepository>();
        IClaimsDocumentRepository documents = A.Fake<IClaimsDocumentRepository>();
        IResourceClaimMetadataRepository resources = A.Fake<IResourceClaimMetadataRepository>();
        InitialClaimsLoader initialLoader = new(
            provider,
            claimSets,
            hierarchy,
            tables,
            documents,
            NullLogger<InitialClaimsLoader>.Instance,
            resources
        );
        (await initialLoader.LoadInitialClaimsAsync())
            .Should()
            .BeOfType<ClaimsDataLoadResult.ValidationFailure>();
        Fake.GetCalls(claimSets).Should().BeEmpty();
        Fake.GetCalls(hierarchy).Should().BeEmpty();
        Fake.GetCalls(documents).Should().BeEmpty();
        Fake.GetCalls(resources).Should().BeEmpty();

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
    }

    [Test]
    public void It_accepts_explicit_extension_actions_from_a_later_fragment()
    {
        WriteFragments(CustomDomainLeaf, "Read", "ReadChanges");
        ClaimsLoadResult result = Provider().LoadClaimsFromSource();
        result.Failures.Should().BeEmpty();
        JsonObject extension = Claim(result.Nodes!.ClaimsHierarchyNode.AsArray(), CustomDomainLeaf);
        ReaderOf(extension)!["actions"]!.AsArray().Select(NameOf).Should().Equal("Read", "ReadChanges");
    }

    [Test]
    public void It_keeps_ds52_extension_inheritance()
    {
        WriteFragments(CustomDomainLeaf);
        ClaimsLoadResult result = Provider("5.2").LoadClaimsFromSource();
        result.Failures.Should().BeEmpty();
        Claim(result.Nodes!.ClaimsHierarchyNode.AsArray(), CustomDomainLeaf).Should().NotBeNull();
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
        WriteFragments(CustomDomainLeaf);
        ClaimsLoadResult result = Provider(source: ClaimsSource.Filesystem).LoadClaimsFromSource();
        result.Failures.Should().BeEmpty();
        Claim(result.Nodes!.ClaimsHierarchyNode.AsArray(), CustomDomainLeaf).Should().NotBeNull();
    }
}
