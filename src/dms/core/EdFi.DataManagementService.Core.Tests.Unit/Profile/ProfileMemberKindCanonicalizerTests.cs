// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// Object and Collection rules are moved to the kind of the member they name, so a profile matches
/// members by name whatever element names them, as the ODS/API does.
/// </summary>
[TestFixture]
public class ProfileMemberKindCanonicalizerTests
{
    // gradeLevels and addresses are collections, contentStandard and localEducationAgencyReference
    // objects, and webSite and nameOfInstitution scalars. addresses items hold a periods collection
    // and a city scalar; the sample extension holds a pets collection and a nickname scalar.
    private const string SchoolSchema = """
        { "type": "object", "properties": {
            "schoolId": { "type": "integer" },
            "nameOfInstitution": { "type": "string" },
            "webSite": { "type": "string" },
            "localEducationAgencyReference": { "type": "object", "properties": {
                "localEducationAgencyId": { "type": "integer" } } },
            "contentStandard": { "type": "object", "properties": {
                "title": { "type": "string" },
                "authors": { "type": "array", "items": { "type": "object", "properties": {
                    "author": { "type": "string" } } } } } },
            "gradeLevels": { "type": "array", "items": { "type": "object", "properties": {
                "gradeLevelDescriptor": { "type": "string" } } } },
            "addresses": { "type": "array", "items": { "type": "object", "properties": {
                "city": { "type": "string" },
                "periods": { "type": "array", "items": { "type": "object", "properties": {
                    "beginDate": { "type": "string" } } } } } } },
            "_ext": { "type": "object", "properties": {
                "sample": { "type": "object", "properties": {
                    "nickname": { "type": "string" },
                    "pets": { "type": "array", "items": { "type": "object", "properties": {
                        "petName": { "type": "string" } } } } } } } }
        } }
        """;

    private IEffectiveApiSchemaProvider _effectiveApiSchemaProvider = null!;

    [SetUp]
    public void Setup()
    {
        var apiSchemaDocuments = new ApiSchemaBuilder()
            .WithStartProject()
            .WithStartResource("School")
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();
        var resourceNode = (JsonObject)
            apiSchemaDocuments.GetCoreProjectSchema().FindResourceSchemaNodeByResourceName(new("School"))!;
        resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(SchoolSchema);
        resourceNode["identityJsonPaths"] = new JsonArray(
            "$.schoolId",
            "$.localEducationAgencyReference.localEducationAgencyId"
        );

        _effectiveApiSchemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
        A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(apiSchemaDocuments);
    }

    private static ProfileDefinition Profile(ContentTypeDefinition write) =>
        new("Repro", [new ResourceProfile("School", null, null, write)]);

    private static ContentTypeDefinition Content(
        MemberSelection memberSelection,
        ObjectRule[]? objects = null,
        CollectionRule[]? collections = null,
        PropertyRule[]? properties = null,
        ExtensionRule[]? extensions = null
    ) => new(memberSelection, properties ?? [], objects ?? [], collections ?? [], extensions ?? []);

    private static ObjectRule Object(
        string name,
        MemberSelection memberSelection = MemberSelection.IncludeAll,
        PropertyRule[]? properties = null,
        ObjectRule[]? objects = null,
        CollectionRule[]? collections = null
    ) => new(name, memberSelection, null, properties, objects, collections, null);

    private static CollectionRule Collection(
        string name,
        MemberSelection memberSelection = MemberSelection.IncludeAll,
        PropertyRule[]? properties = null,
        ObjectRule[]? objects = null,
        CollectionRule[]? collections = null,
        CollectionItemFilter? itemFilter = null
    ) => new(name, memberSelection, null, properties, objects, collections, null, itemFilter);

    private ContentTypeDefinition Canonicalize(ContentTypeDefinition write) =>
        ProfileMemberKindCanonicalizer
            .Canonicalize(Profile(write), _effectiveApiSchemaProvider)
            .Resources[0]
            .WriteContentType!;

    [Test]
    public void It_moves_an_object_rule_naming_a_collection_and_keeps_its_rule()
    {
        var result = Canonicalize(
            Content(
                MemberSelection.IncludeOnly,
                objects:
                [
                    Object(
                        "addresses",
                        MemberSelection.ExcludeOnly,
                        properties: [new PropertyRule("city")],
                        objects: [Object("periods", MemberSelection.IncludeOnly)]
                    ),
                ]
            )
        );

        result.Objects.Should().BeEmpty();
        CollectionRule addresses = result.Collections.Should().ContainSingle().Subject;
        addresses.Name.Should().Be("addresses");
        addresses.MemberSelection.Should().Be(MemberSelection.ExcludeOnly);
        addresses.PropertyNameSet.Should().Equal("city");
        addresses.NestedObjects.Should().BeEmpty("periods is a collection of each address");
        addresses
            .NestedCollections!.Should()
            .ContainSingle(c => c.Name == "periods")
            .Which.MemberSelection.Should()
            .Be(MemberSelection.IncludeOnly);
    }

    [Test]
    public void It_moves_a_collection_rule_naming_an_object_and_drops_its_item_filter()
    {
        var result = Canonicalize(
            Content(
                MemberSelection.ExcludeOnly,
                collections:
                [
                    Collection(
                        "contentStandard",
                        MemberSelection.IncludeOnly,
                        objects: [Object("authors")],
                        itemFilter: new CollectionItemFilter("title", FilterMode.IncludeOnly, ["A"])
                    ),
                ]
            )
        );

        result.Collections.Should().BeEmpty();
        ObjectRule contentStandard = result.Objects.Should().ContainSingle().Subject;
        contentStandard.Name.Should().Be("contentStandard");
        contentStandard.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        contentStandard.NestedObjects.Should().BeEmpty("authors is a collection of the content standard");
        contentStandard.Collections!.Should().ContainSingle(c => c.Name == "authors");
    }

    [Test]
    public void It_moves_object_and_collection_rules_naming_scalars_to_property_rules()
    {
        var result = Canonicalize(
            Content(
                MemberSelection.ExcludeOnly,
                objects: [Object("webSite", objects: [Object("ignored")])],
                collections: [Collection("nameOfInstitution")]
            )
        );

        result.Objects.Should().BeEmpty();
        result.Collections.Should().BeEmpty();
        result.Properties.Select(p => p.Name).Should().Equal("webSite", "nameOfInstitution");
    }

    [Test]
    public void It_keeps_the_rule_of_the_right_kind_when_another_element_names_the_same_member()
    {
        CollectionRule gradeLevels = Collection("gradeLevels", MemberSelection.ExcludeOnly);

        var result = Canonicalize(
            Content(
                MemberSelection.IncludeOnly,
                objects: [Object("gradeLevels", MemberSelection.IncludeOnly), Object("webSite")],
                collections: [gradeLevels],
                properties: [new PropertyRule("webSite")]
            )
        );

        result.Collections.Should().ContainSingle().Which.Should().BeSameAs(gradeLevels);
        result.Objects.Should().BeEmpty();
        result.Properties.Select(p => p.Name).Should().Equal("webSite");
        result.CollectionRulesByName.Should().ContainKey("gradeLevels");
    }

    [Test]
    public void It_keeps_a_displaced_rule_beside_the_winner_when_asked_to_for_validation()
    {
        CollectionRule gradeLevels = Collection("gradeLevels");

        var result = ProfileMemberKindCanonicalizer
            .Canonicalize(
                Profile(
                    Content(
                        MemberSelection.IncludeAll,
                        objects:
                        [
                            Object(
                                "gradeLevels",
                                MemberSelection.ExcludeOnly,
                                properties: [new PropertyRule("NoSuchProperty")]
                            ),
                            Object("webSite"),
                        ],
                        collections: [gradeLevels],
                        properties: [new PropertyRule("webSite")]
                    )
                ),
                _effectiveApiSchemaProvider,
                keepDisplacedRules: true
            )
            .Resources[0]
            .WriteContentType!;

        result.Collections.Should().HaveCount(2);
        result.Collections[0].Should().BeSameAs(gradeLevels);
        result.Collections[1].MemberSelection.Should().Be(MemberSelection.ExcludeOnly);
        result.Collections[1].Properties!.Select(p => p.Name).Should().Equal("NoSuchProperty");
        result.Objects.Should().BeEmpty();
        result.Properties.Select(p => p.Name).Should().Equal("webSite");
    }

    [Test]
    public void It_moves_rules_inside_an_extension_whose_name_differs_in_case()
    {
        var result = Canonicalize(
            Content(
                MemberSelection.IncludeAll,
                extensions:
                [
                    new ExtensionRule(
                        "Sample",
                        MemberSelection.ExcludeOnly,
                        null,
                        null,
                        [Object("pets"), Object("nickname")],
                        null
                    ),
                ]
            )
        );

        ExtensionRule sample = result.Extensions.Should().ContainSingle().Subject;
        sample.Name.Should().Be("Sample", "extension names are canonicalized after validation");
        sample.Objects.Should().BeEmpty();
        sample.Collections!.Should().ContainSingle(c => c.Name == "pets");
        sample.Properties!.Select(p => p.Name).Should().Equal("nickname");
    }

    [Test]
    public void It_leaves_a_rule_naming_an_unknown_member_for_validation()
    {
        var result = Canonicalize(
            Content(MemberSelection.ExcludeOnly, collections: [Collection("NoSuchCollection")])
        );

        result.Collections.Should().ContainSingle(c => c.Name == "NoSuchCollection");
    }

    [Test]
    public void It_returns_the_same_definition_when_every_rule_already_matches()
    {
        ProfileDefinition definition = Profile(
            Content(
                MemberSelection.ExcludeOnly,
                objects: [Object("contentStandard", collections: [Collection("authors")])],
                collections: [Collection("addresses", collections: [Collection("periods")])]
            )
        );

        ProfileMemberKindCanonicalizer
            .Canonicalize(definition, _effectiveApiSchemaProvider)
            .Should()
            .BeSameAs(definition);
    }

    [Test]
    public void It_lets_validation_reject_an_excluded_identity_reference_named_as_a_collection()
    {
        ProfileDefinition definition = ProfileMemberKindCanonicalizer.Canonicalize(
            Profile(
                Content(
                    MemberSelection.ExcludeOnly,
                    collections: [Collection("localEducationAgencyReference")]
                )
            ),
            _effectiveApiSchemaProvider
        );

        ProfileValidationResult result = new ProfileDataValidator(
            A.Fake<ILogger<ProfileDataValidator>>()
        ).Validate(definition, _effectiveApiSchemaProvider);

        result.HasErrors.Should().BeTrue();
        result
            .Failures.Should()
            .ContainSingle(f => f.Severity == ValidationSeverity.Error)
            .Which.Message.Should()
            .Contain("identity member");
    }

    [Test]
    public void It_lets_a_profile_with_mismatched_elements_pass_validation()
    {
        ProfileDefinition definition = ProfileMemberKindCanonicalizer.Canonicalize(
            Profile(
                Content(
                    MemberSelection.ExcludeOnly,
                    objects: [Object("gradeLevels"), Object("webSite")],
                    collections: [Collection("nameOfInstitution"), Collection("contentStandard")]
                )
            ),
            _effectiveApiSchemaProvider
        );

        ProfileValidationResult result = new ProfileDataValidator(
            A.Fake<ILogger<ProfileDataValidator>>()
        ).Validate(definition, _effectiveApiSchemaProvider);

        result.Failures.Should().BeEmpty();
    }
}
