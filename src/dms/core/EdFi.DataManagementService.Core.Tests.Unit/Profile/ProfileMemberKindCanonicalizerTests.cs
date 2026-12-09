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
/// members by name whatever element names them, as the ODS/API does. When two elements name the
/// same member, the first in the XML applies.
/// </summary>
[TestFixture]
public class Given_Profile_Rules_That_Name_Members_By_Kind
{
    // gradeLevels and addresses are collections, gradeLevelDescriptors an array of descriptor URIs,
    // contentStandard and localEducationAgencyReference objects, and webSite and nameOfInstitution
    // scalars. addresses items hold a periods collection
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
            "gradeLevelDescriptors": { "type": "array", "items": { "type": "string" } },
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

    /// <summary>Parses a School profile whose write content type holds <paramref name="rules"/>.</summary>
    private static ProfileDefinition ParseWriteRules(string memberSelection, string rules) =>
        ProfileDefinitionParser
            .Parse(
                $"""
                <Profile name="Repro">
                    <Resource name="School">
                        <WriteContentType memberSelection="{memberSelection}">
                            {rules}
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            )
            .Definition!;

    private ContentTypeDefinition CanonicalizeXml(
        string memberSelection,
        string rules,
        bool keepDisplacedRules = false
    ) =>
        ProfileMemberKindCanonicalizer
            .Canonicalize(
                ParseWriteRules(memberSelection, rules),
                _effectiveApiSchemaProvider,
                keepDisplacedRules
            )
            .Resources[0]
            .WriteContentType!;

    private ProfileValidationResult ValidateXml(string memberSelection, string rules) =>
        new ProfileDataValidator(A.Fake<ILogger<ProfileDataValidator>>()).Validate(
            ProfileMemberKindCanonicalizer.Canonicalize(
                ParseWriteRules(memberSelection, rules),
                _effectiveApiSchemaProvider,
                keepDisplacedRules: true
            ),
            _effectiveApiSchemaProvider,
            TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
        );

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
    public void It_applies_an_object_element_that_comes_before_a_collection_element_of_the_same_member()
    {
        var result = CanonicalizeXml(
            "IncludeAll",
            """
            <Object name="gradeLevels" memberSelection="IncludeOnly"/>
            <Collection name="gradeLevels" memberSelection="ExcludeOnly"/>
            """
        );

        result.Objects.Should().BeEmpty();
        result
            .Collections.Should()
            .ContainSingle()
            .Which.MemberSelection.Should()
            .Be(MemberSelection.IncludeOnly, "the Object element comes first in the XML");
    }

    [Test]
    public void It_applies_a_collection_element_that_comes_before_an_object_element_of_the_same_member()
    {
        var result = CanonicalizeXml(
            "IncludeAll",
            """
            <Collection name="gradeLevels" memberSelection="ExcludeOnly"/>
            <Object name="gradeLevels" memberSelection="IncludeOnly"/>
            """
        );

        result.Objects.Should().BeEmpty();
        result
            .Collections.Should()
            .ContainSingle()
            .Which.MemberSelection.Should()
            .Be(MemberSelection.ExcludeOnly, "the Collection element comes first in the XML");
    }

    [Test]
    public void It_applies_the_first_element_of_a_member_inside_a_collection_rule()
    {
        var result = CanonicalizeXml(
            "IncludeAll",
            """
            <Collection name="addresses" memberSelection="IncludeAll">
                <Object name="periods" memberSelection="IncludeOnly"/>
                <Collection name="periods" memberSelection="ExcludeOnly"/>
            </Collection>
            """
        );

        result
            .Collections.Should()
            .ContainSingle()
            .Which.NestedCollections.Should()
            .ContainSingle()
            .Which.MemberSelection.Should()
            .Be(MemberSelection.IncludeOnly);
    }

    [Test]
    public void It_applies_the_first_element_of_a_member_inside_an_extension_rule()
    {
        var result = CanonicalizeXml(
            "IncludeAll",
            """
            <Extension name="Sample" memberSelection="IncludeAll">
                <Object name="pets" memberSelection="IncludeOnly"/>
                <Collection name="pets" memberSelection="ExcludeOnly"/>
            </Extension>
            """
        );

        ExtensionRule sample = result.Extensions.Should().ContainSingle().Subject;
        sample.Objects.Should().BeEmpty();
        sample
            .Collections.Should()
            .ContainSingle()
            .Which.MemberSelection.Should()
            .Be(MemberSelection.IncludeOnly);
    }

    [Test]
    public void It_applies_only_the_first_of_two_collection_elements_of_a_member_inside_an_extension_rule()
    {
        const string Rules = """
            <Extension name="Sample" memberSelection="IncludeAll">
                <Collection name="pets" memberSelection="ExcludeOnly"/>
                <Collection name="pets" memberSelection="IncludeOnly"/>
            </Extension>
            """;

        var result = CanonicalizeXml("IncludeAll", Rules);

        ExtensionRule sample = result.Extensions.Should().ContainSingle().Subject;
        sample
            .Collections.Should()
            .ContainSingle()
            .Which.MemberSelection.Should()
            .Be(MemberSelection.ExcludeOnly, "the first Collection element comes first in the XML");

        CanonicalizeXml("IncludeAll", Rules, keepDisplacedRules: true)
            .Extensions.Should()
            .ContainSingle()
            .Which.Collections!.Select(rule => rule.MemberSelection)
            .Should()
            .Equal(MemberSelection.ExcludeOnly, MemberSelection.IncludeOnly);
    }

    [Test]
    public void It_applies_only_the_first_element_when_two_object_elements_precede_a_collection_element()
    {
        const string Rules = """
            <Object name="contentStandard" memberSelection="IncludeOnly"/>
            <Object name="contentStandard" memberSelection="ExcludeOnly"/>
            <Collection name="contentStandard" memberSelection="IncludeAll"/>
            """;

        var result = CanonicalizeXml("IncludeAll", Rules);

        result.Collections.Should().BeEmpty();
        result
            .ObjectRulesByName.Should()
            .ContainSingle()
            .Which.Value.MemberSelection.Should()
            .Be(MemberSelection.IncludeOnly, "the first Object element comes first in the XML");

        CanonicalizeXml("IncludeAll", Rules, keepDisplacedRules: true)
            .Objects.Select(rule => rule.MemberSelection)
            .Should()
            .Equal(MemberSelection.IncludeOnly, MemberSelection.ExcludeOnly, MemberSelection.IncludeAll);
    }

    [Test]
    public void It_applies_only_the_first_of_duplicate_child_elements_inside_an_object_element_moved_to_a_collection()
    {
        const string Rules = """
            <Object name="addresses" memberSelection="IncludeOnly">
                <Collection name="periods" memberSelection="IncludeOnly"/>
                <Collection name="periods" memberSelection="ExcludeOnly">
                    <Property name="NoSuchProperty"/>
                </Collection>
            </Object>
            """;

        var result = CanonicalizeXml("IncludeOnly", Rules);

        result
            .CollectionRulesByName["addresses"]
            .NestedCollectionRulesByName.Should()
            .ContainSingle()
            .Which.Value.MemberSelection.Should()
            .Be(MemberSelection.IncludeOnly, "the first Collection element comes first in the XML");

        CanonicalizeXml("IncludeOnly", Rules, keepDisplacedRules: true)
            .Collections.Should()
            .ContainSingle()
            .Which.NestedCollections!.Select(rule => rule.MemberSelection)
            .Should()
            .Equal(MemberSelection.IncludeOnly, MemberSelection.ExcludeOnly);
        ValidateXml("IncludeOnly", Rules)
            .Failures.Should()
            .ContainSingle(failure => failure.Message.Contains("NoSuchProperty"));
    }

    [Test]
    public void It_applies_only_the_first_of_duplicate_child_elements_inside_a_collection_element_moved_to_an_object()
    {
        var result = CanonicalizeXml(
            "IncludeOnly",
            """
            <Collection name="contentStandard" memberSelection="IncludeOnly">
                <Collection name="authors" memberSelection="ExcludeOnly"/>
                <Collection name="authors" memberSelection="IncludeOnly"/>
            </Collection>
            """
        );

        result
            .ObjectRulesByName["contentStandard"]
            .CollectionRulesByName.Should()
            .ContainSingle()
            .Which.Value.MemberSelection.Should()
            .Be(MemberSelection.ExcludeOnly, "the first Collection element comes first in the XML");
    }

    [Test]
    public void It_applies_only_the_first_of_duplicate_child_elements_inside_an_element_of_the_member_kind()
    {
        const string Rules = """
            <Collection name="addresses" memberSelection="IncludeOnly">
                <Collection name="periods" memberSelection="ExcludeOnly"/>
                <Collection name="periods" memberSelection="IncludeOnly"/>
            </Collection>
            """;

        var result = CanonicalizeXml("IncludeOnly", Rules);

        result
            .CollectionRulesByName["addresses"]
            .NestedCollectionRulesByName.Should()
            .ContainSingle()
            .Which.Value.MemberSelection.Should()
            .Be(MemberSelection.ExcludeOnly, "the first Collection element comes first in the XML");

        CanonicalizeXml("IncludeOnly", Rules, keepDisplacedRules: true)
            .Collections.Should()
            .ContainSingle()
            .Which.NestedCollections!.Select(rule => rule.MemberSelection)
            .Should()
            .Equal(MemberSelection.ExcludeOnly, MemberSelection.IncludeOnly);
    }

    // As in the ODS/API, which takes the first element that names a member, the first of two
    // elements of one kind applies at the root, whichever member selection comes first.
    [TestCase(MemberSelection.IncludeAll, MemberSelection.IncludeOnly)]
    [TestCase(MemberSelection.IncludeOnly, MemberSelection.IncludeAll)]
    public void It_applies_only_the_first_of_two_object_elements_of_a_member(
        MemberSelection first,
        MemberSelection second
    )
    {
        string rules = $"""
            <Object name="contentStandard" memberSelection="{first}"/>
            <Object name="contentStandard" memberSelection="{second}"/>
            """;

        var result = CanonicalizeXml("IncludeAll", rules);

        result.Collections.Should().BeEmpty();
        result
            .ObjectRulesByName.Should()
            .ContainSingle()
            .Which.Value.MemberSelection.Should()
            .Be(first, "the first Object element comes first in the XML");

        CanonicalizeXml("IncludeAll", rules, keepDisplacedRules: true)
            .Objects.Select(rule => rule.MemberSelection)
            .Should()
            .Equal(first, second);
    }

    [TestCase(MemberSelection.IncludeAll, MemberSelection.ExcludeOnly)]
    [TestCase(MemberSelection.ExcludeOnly, MemberSelection.IncludeAll)]
    public void It_applies_only_the_first_of_two_collection_elements_of_a_member(
        MemberSelection first,
        MemberSelection second
    )
    {
        string rules = $"""
            <Collection name="addresses" memberSelection="{first}"/>
            <Collection name="addresses" memberSelection="{second}"/>
            """;

        var result = CanonicalizeXml("IncludeAll", rules);

        result.Objects.Should().BeEmpty();
        result
            .CollectionRulesByName.Should()
            .ContainSingle()
            .Which.Value.MemberSelection.Should()
            .Be(first, "the first Collection element comes first in the XML");

        CanonicalizeXml("IncludeAll", rules, keepDisplacedRules: true)
            .Collections.Select(rule => rule.MemberSelection)
            .Should()
            .Equal(first, second);
    }

    [Test]
    public void It_keeps_the_listed_rule_when_rules_have_no_xml_position()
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
    public void It_keeps_a_displaced_rule_after_the_winner_when_asked_to_for_validation()
    {
        var result = CanonicalizeXml(
            "IncludeAll",
            """
            <Property name="webSite"/>
            <Object name="gradeLevels" memberSelection="ExcludeOnly">
                <Property name="gradeLevelDescriptor"/>
            </Object>
            <Object name="webSite"/>
            <Collection name="gradeLevels" memberSelection="IncludeOnly">
                <Property name="NoSuchProperty"/>
            </Collection>
            """,
            keepDisplacedRules: true
        );

        result.Collections.Should().HaveCount(2);
        result.Collections[0].MemberSelection.Should().Be(MemberSelection.ExcludeOnly, "it comes first");
        result.Collections[0].Properties!.Select(p => p.Name).Should().Equal("gradeLevelDescriptor");
        result.Collections[1].MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        result.Collections[1].Properties!.Select(p => p.Name).Should().Equal("NoSuchProperty");
        result.Objects.Should().BeEmpty();
        result.Properties.Select(p => p.Name).Should().Equal("webSite");
    }

    [Test]
    public void It_lets_validation_reject_an_unknown_member_in_a_displaced_rule_of_the_member_kind()
    {
        ProfileValidationResult result = ValidateXml(
            "IncludeAll",
            """
            <Object name="gradeLevels" memberSelection="IncludeAll"/>
            <Collection name="gradeLevels" memberSelection="ExcludeOnly">
                <Property name="NoSuchProperty"/>
            </Collection>
            """
        );

        result
            .Failures.Should()
            .ContainSingle(f => f.Severity == ValidationSeverity.Error)
            .Which.Message.Should()
            .Contain("NoSuchProperty");
    }

    [Test]
    public void It_lets_validation_reject_an_identity_exclusion_in_a_displaced_rule_of_the_member_kind()
    {
        ProfileValidationResult result = ValidateXml(
            "IncludeAll",
            """
            <Collection name="localEducationAgencyReference" memberSelection="IncludeAll"/>
            <Object name="localEducationAgencyReference" memberSelection="ExcludeOnly">
                <Property name="localEducationAgencyId"/>
            </Object>
            """
        );

        result
            .Failures.Should()
            .Contain(f => f.Severity == ValidationSeverity.Error && f.Message.Contains("identity member"));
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
        ).Validate(
            definition,
            _effectiveApiSchemaProvider,
            TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
        );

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
        ).Validate(
            definition,
            _effectiveApiSchemaProvider,
            TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
        );

        result.Failures.Should().BeEmpty();
    }

    [Test]
    public void It_drops_an_object_element_naming_a_scalar_array_under_a_write_IncludeOnly_rule()
    {
        var result = CanonicalizeXml(
            "IncludeOnly",
            """
            <Object name="gradeLevelDescriptors" memberSelection="IncludeAll"/>
            <Object name="gradeLevels" memberSelection="IncludeAll"/>
            """
        );

        result.Objects.Should().BeEmpty();
        result
            .Collections.Select(rule => rule.Name)
            .Should()
            .Equal(["gradeLevels"], "an array of object items is still moved");
    }

    [Test]
    public void It_validates_an_object_element_naming_a_scalar_array_as_a_collection_rule()
    {
        CanonicalizeXml(
            "IncludeOnly",
            """<Object name="gradeLevelDescriptors" memberSelection="IncludeAll"/>""",
            keepDisplacedRules: true
        )
            .Collections.Should()
            .ContainSingle(rule => rule.Name == "gradeLevelDescriptors");
    }

    [TestCase("ExcludeOnly")]
    [TestCase("IncludeAll")]
    public void It_moves_an_object_element_naming_a_scalar_array_under_other_write_rules(
        string memberSelection
    )
    {
        CanonicalizeXml(
            memberSelection,
            """<Object name="gradeLevelDescriptors" memberSelection="IncludeAll"/>"""
        )
            .Collections.Should()
            .ContainSingle(rule => rule.Name == "gradeLevelDescriptors");
    }

    [Test]
    public void It_keeps_a_collection_element_naming_a_scalar_array_under_a_write_IncludeOnly_rule()
    {
        CanonicalizeXml(
            "IncludeOnly",
            """<Collection name="gradeLevelDescriptors" memberSelection="IncludeAll"/>"""
        )
            .Collections.Should()
            .ContainSingle(rule => rule.Name == "gradeLevelDescriptors");
    }

    [Test]
    public void It_moves_an_object_element_naming_a_scalar_array_under_a_read_IncludeOnly_rule()
    {
        CanonicalizeRead(Content(MemberSelection.IncludeOnly, objects: [Object("gradeLevelDescriptors")]))
            .Collections.Should()
            .ContainSingle(rule => rule.Name == "gradeLevelDescriptors");
    }

    private ContentTypeDefinition CanonicalizeRead(
        ContentTypeDefinition read,
        bool keepDisplacedRules = false
    ) =>
        ProfileMemberKindCanonicalizer
            .Canonicalize(
                new ProfileDefinition("Repro", [new ResourceProfile("School", null, read, null)]),
                _effectiveApiSchemaProvider,
                keepDisplacedRules
            )
            .Resources[0]
            .ReadContentType!;

    private static ContentTypeDefinition WithAbsentRules(MemberSelection memberSelection) =>
        Content(
            memberSelection,
            objects:
            [
                Object("NoSuchObject", MemberSelection.ExcludeOnly, [new PropertyRule("NoSuchProperty")]),
                Object("NoSuchObject"),
                Object("contentStandard", collections: [Collection("NoSuchCollection")]),
            ],
            collections:
            [
                Collection("NoSuchCollection"),
                Collection("NoSuchCollection"),
                Collection(
                    "addresses",
                    objects: [Object("NoSuchObject"), Object("NoSuchObject")],
                    collections: [Collection("periods"), Collection("NoSuchCollection")]
                ),
            ],
            extensions:
            [
                new ExtensionRule(
                    "Sample",
                    MemberSelection.IncludeAll,
                    null,
                    null,
                    [Object("NoSuchObject")],
                    [Collection("pets"), Collection("NoSuchCollection")]
                ),
            ]
        );

    [TestCase(false)]
    [TestCase(true)]
    public void It_drops_rules_naming_absent_members_under_read_IncludeAll_rules(bool keepDisplacedRules)
    {
        var result = CanonicalizeRead(WithAbsentRules(MemberSelection.IncludeAll), keepDisplacedRules);

        ObjectRule contentStandard = result.Objects.Should().ContainSingle().Subject;
        contentStandard.Name.Should().Be("contentStandard");
        contentStandard.Collections.Should().BeEmpty();
        CollectionRule addresses = result.Collections.Should().ContainSingle().Subject;
        addresses.Name.Should().Be("addresses");
        addresses.NestedObjects.Should().BeEmpty();
        addresses.NestedCollections!.Select(c => c.Name).Should().Equal("periods");
        ExtensionRule sample = result.Extensions.Should().ContainSingle().Subject;
        sample.Objects.Should().BeEmpty();
        sample.Collections!.Select(c => c.Name).Should().Equal("pets");
    }

    [Test]
    public void It_keeps_rules_naming_absent_members_in_a_write_IncludeAll_rule()
    {
        ContentTypeDefinition forValidation = ProfileMemberKindCanonicalizer
            .Canonicalize(
                Profile(WithAbsentRules(MemberSelection.IncludeAll)),
                _effectiveApiSchemaProvider,
                keepDisplacedRules: true
            )
            .Resources[0]
            .WriteContentType!;

        forValidation
            .Objects.Select(o => o.Name)
            .Should()
            .Equal("NoSuchObject", "contentStandard", "NoSuchObject");
        forValidation
            .Collections.Select(c => c.Name)
            .Should()
            .Equal("NoSuchCollection", "addresses", "NoSuchCollection");
        forValidation.Collections[1].NestedObjects!.Should().HaveCount(2);

        // As for any member, only the first rule for an absent member is loaded.
        var result = Canonicalize(WithAbsentRules(MemberSelection.IncludeAll));

        result.Objects.Select(o => o.Name).Should().Equal("NoSuchObject", "contentStandard");
        result.Objects[0].MemberSelection.Should().Be(MemberSelection.ExcludeOnly);
        result.Collections.Select(c => c.Name).Should().Equal("NoSuchCollection", "addresses");
        result.Collections[1].NestedObjects!.Should().ContainSingle();
    }

    [TestCase(MemberSelection.ExcludeOnly)]
    [TestCase(MemberSelection.IncludeOnly)]
    public void It_keeps_rules_naming_absent_members_of_a_read_rule_that_selects_members(
        MemberSelection memberSelection
    )
    {
        var result = CanonicalizeRead(
            Content(
                MemberSelection.IncludeAll,
                collections:
                [
                    Collection(
                        "addresses",
                        memberSelection,
                        objects: [Object("NoSuchObject")],
                        collections: [Collection("NoSuchCollection")]
                    ),
                ]
            )
        );
        var root = CanonicalizeRead(
            Content(
                memberSelection,
                objects: [Object("NoSuchObject")],
                collections: [Collection("NoSuchCollection")]
            )
        );

        CollectionRule addresses = result.Collections.Should().ContainSingle().Subject;
        addresses.NestedObjects!.Should().ContainSingle(o => o.Name == "NoSuchObject");
        addresses.NestedCollections!.Should().ContainSingle(c => c.Name == "NoSuchCollection");
        root.Objects.Should().ContainSingle(o => o.Name == "NoSuchObject");
        root.Collections.Should().ContainSingle(c => c.Name == "NoSuchCollection");
    }

    [Test]
    public void It_still_moves_rules_naming_members_of_another_kind_under_a_read_IncludeAll_rule()
    {
        var result = CanonicalizeRead(
            Content(
                MemberSelection.IncludeAll,
                objects: [Object("gradeLevels")],
                collections: [Collection("webSite")]
            )
        );

        result.Objects.Should().BeEmpty();
        result.Collections.Should().ContainSingle(c => c.Name == "gradeLevels");
        result.Properties.Should().ContainSingle(p => p.Name == "webSite");
    }
}

/// <summary>
/// As in the ODS/API, a Property rule that names a collection, or an object that is not a reference
/// object, excludes the whole member under ExcludeOnly and makes the profile invalid under
/// IncludeOnly. A Property rule that names a reference object stays a property rule. Reference
/// objects are found by their full JSON path in the resource's document references, not by name.
/// </summary>
[TestFixture]
public class Given_Property_Rules_That_Name_Collections_Or_Objects
{
    // gradeLevels, addresses, contentStandard.authors, addresses[*].periods,
    // addresses[*].addressDetail.lines and _ext.sample.pets are collections, and gradeLevelDescriptors an array of descriptor URIs. contentStandard, fakeReference, contentStandard.sessionReference,
    // addresses[*].addressDetail and _ext.sample.petDetail are embedded objects. sessionReference,
    // contentStandard.mandatingEducationOrganizationReference, addresses[*].programReference and
    // _ext.sample.petReference are reference objects. fakeReference is named like a reference, and
    // contentStandard.sessionReference like the root reference.
    private const string SchoolSchema = """
        { "type": "object", "properties": {
            "schoolId": { "type": "integer" },
            "webSite": { "type": "string" },
            "gradeLevelDescriptors": { "type": "array", "items": { "type": "string" } },
            "sessionReference": { "type": "object", "properties": {
                "sessionName": { "type": "string" } } },
            "fakeReference": { "type": "object", "properties": {
                "note": { "type": "string" } } },
            "contentStandard": { "type": "object", "properties": {
                "title": { "type": "string" },
                "sessionReference": { "type": "object", "properties": {
                    "note": { "type": "string" } } },
                "mandatingEducationOrganizationReference": { "type": "object", "properties": {
                    "educationOrganizationId": { "type": "integer" } } },
                "authors": { "type": "array", "items": { "type": "object", "properties": {
                    "author": { "type": "string" } } } } } },
            "gradeLevels": { "type": "array", "items": { "type": "object", "properties": {
                "gradeLevelDescriptor": { "type": "string" } } } },
            "addresses": { "type": "array", "items": { "type": "object", "properties": {
                "city": { "type": "string" },
                "addressDetail": { "type": "object", "properties": {
                    "note": { "type": "string" },
                    "lines": { "type": "array", "items": { "type": "object", "properties": {
                        "line": { "type": "string" } } } } } },
                "programReference": { "type": "object", "properties": {
                    "programName": { "type": "string" } } },
                "periods": { "type": "array", "items": { "type": "object", "properties": {
                    "beginDate": { "type": "string" } } } } } } },
            "_ext": { "type": "object", "properties": {
                "sample": { "type": "object", "properties": {
                    "nickname": { "type": "string" },
                    "petDetail": { "type": "object", "properties": {
                        "note": { "type": "string" } } },
                    "petReference": { "type": "object", "properties": {
                        "petName": { "type": "string" } } },
                    "pets": { "type": "array", "items": { "type": "object", "properties": {
                        "petName": { "type": "string" } } } } } } } }
        } }
        """;

    private IEffectiveApiSchemaProvider _effectiveApiSchemaProvider = null!;
    private JsonNode _resourceNode = null!;

    [SetUp]
    public void Setup()
    {
        var apiSchemaDocuments = new ApiSchemaBuilder()
            .WithStartProject()
            .WithStartResource("School")
            .WithStartDocumentPathsMapping()
            .WithDocumentPathReference("Session", [new("$.sessionName", "$.sessionReference.sessionName")])
            .WithDocumentPathReference(
                "MandatingEducationOrganization",
                [
                    new(
                        "$.educationOrganizationId",
                        "$.contentStandard.mandatingEducationOrganizationReference.educationOrganizationId"
                    ),
                ]
            )
            .WithDocumentPathReference(
                "Program",
                [new("$.programName", "$.addresses[*].programReference.programName")]
            )
            .WithDocumentPathReference(
                "SamplePet",
                [new("$.petName", "$._ext.sample.petReference.petName")],
                "Sample"
            )
            .WithDocumentPathDescriptor("GradeLevelDescriptor", "$.gradeLevels[*].gradeLevelDescriptor")
            .WithDocumentPathScalar("WebSite", "$.webSite")
            .WithEndDocumentPathsMapping()
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();
        var resourceNode = (JsonObject)
            apiSchemaDocuments.GetCoreProjectSchema().FindResourceSchemaNodeByResourceName(new("School"))!;
        resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(SchoolSchema);
        resourceNode["identityJsonPaths"] = new JsonArray("$.schoolId");
        _resourceNode = resourceNode;

        _effectiveApiSchemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
        A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(apiSchemaDocuments);
    }

    /// <summary>
    /// Parses a School profile whose read and write content types both hold <paramref name="rules"/>
    /// under <paramref name="memberSelection"/>.
    /// </summary>
    private static ProfileDefinition Parse(string memberSelection, string rules) =>
        ProfileDefinitionParser
            .Parse(
                $"""
                <Profile name="Repro">
                    <Resource name="School">
                        <ReadContentType memberSelection="{memberSelection}">
                            {rules}
                        </ReadContentType>
                        <WriteContentType memberSelection="{memberSelection}">
                            {rules}
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            )
            .Definition!;

    /// <summary>The read and write content types of the profile the runtime loads.</summary>
    private ContentTypeDefinition[] Canonicalize(
        string memberSelection,
        string rules,
        bool keepDisplacedRules = false
    )
    {
        ResourceProfile resource = ProfileMemberKindCanonicalizer
            .Canonicalize(Parse(memberSelection, rules), _effectiveApiSchemaProvider, keepDisplacedRules)
            .Resources[0];

        return [resource.ReadContentType!, resource.WriteContentType!];
    }

    private ProfileValidationResult Validate(
        string memberSelection,
        string rules,
        params (string ResourceName, string KeyPath)[] collectionItemKeys
    ) =>
        new ProfileDataValidator(A.Fake<ILogger<ProfileDataValidator>>()).Validate(
            ProfileMemberKindCanonicalizer.Canonicalize(
                Parse(memberSelection, rules),
                _effectiveApiSchemaProvider,
                keepDisplacedRules: true
            ),
            _effectiveApiSchemaProvider,
            TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider, collectionItemKeys)
        );

    private static void ShouldBeWholeMemberRule(MemberSelection memberSelection, params object?[] children)
    {
        memberSelection.Should().Be(MemberSelection.IncludeAll);
        children.Should().OnlyContain(child => child == null);
    }

    [Test]
    public void It_finds_the_reference_objects_of_a_resource_by_their_document_references()
    {
        ProfileStructuralMembers
            .ReferenceObjectPaths(_resourceNode)
            .Should()
            .BeEquivalentTo(
                "$.sessionReference",
                "$.contentStandard.mandatingEducationOrganizationReference",
                "$.addresses[*].programReference",
                "$._ext.sample.petReference"
            );
        ProfileStructuralMembers.ReferenceObjectPaths(new JsonObject()).Should().BeEmpty();
    }

    [Test]
    public void It_turns_an_ExcludeOnly_property_naming_a_collection_or_an_object_into_a_rule_for_the_whole_member()
    {
        foreach (
            ContentTypeDefinition contentType in Canonicalize(
                "ExcludeOnly",
                """
                <Property name="gradeLevels"/>
                <Property name="gradeLevelDescriptors"/>
                <Property name="contentStandard"/>
                <Property name="fakeReference"/>
                <Property name="sessionReference"/>
                <Property name="webSite"/>
                """
            )
        )
        {
            contentType.Properties.Select(p => p.Name).Should().Equal("sessionReference", "webSite");
            contentType
                .Collections.Select(c => c.Name)
                .Should()
                .Equal("gradeLevels", "gradeLevelDescriptors");
            foreach (CollectionRule collectionRule in contentType.Collections)
            {
                ShouldBeWholeMemberRule(
                    collectionRule.MemberSelection,
                    collectionRule.Properties,
                    collectionRule.NestedObjects,
                    collectionRule.NestedCollections,
                    collectionRule.Extensions,
                    collectionRule.ItemFilter
                );
            }
            contentType.Objects.Select(o => o.Name).Should().Equal("contentStandard", "fakeReference");
            foreach (ObjectRule objectRule in contentType.Objects)
            {
                ShouldBeWholeMemberRule(
                    objectRule.MemberSelection,
                    objectRule.Properties,
                    objectRule.NestedObjects,
                    objectRule.Collections,
                    objectRule.Extensions
                );
            }
        }
    }

    [Test]
    public void It_tells_reference_objects_apart_by_their_full_path_in_objects_items_and_extensions()
    {
        foreach (
            ContentTypeDefinition contentType in Canonicalize(
                "IncludeOnly",
                """
                <Property name="sessionReference"/>
                <Object name="contentStandard" memberSelection="ExcludeOnly">
                    <Property name="sessionReference"/>
                    <Property name="mandatingEducationOrganizationReference"/>
                    <Property name="authors"/>
                </Object>
                <Collection name="addresses" memberSelection="ExcludeOnly">
                    <Property name="addressDetail"/>
                    <Property name="programReference"/>
                    <Property name="periods"/>
                </Collection>
                <Extension name="Sample" memberSelection="ExcludeOnly">
                    <Property name="petDetail"/>
                    <Property name="petReference"/>
                    <Property name="pets"/>
                </Extension>
                """
            )
        )
        {
            contentType.Properties.Should().ContainSingle(p => p.Name == "sessionReference");

            ObjectRule contentStandard = contentType.Objects.Should().ContainSingle().Subject;
            contentStandard
                .Properties!.Select(p => p.Name)
                .Should()
                .Equal("mandatingEducationOrganizationReference");
            contentStandard.NestedObjects!.Select(o => o.Name).Should().Equal("sessionReference");
            contentStandard.Collections!.Select(c => c.Name).Should().Equal("authors");

            CollectionRule addresses = contentType.Collections.Should().ContainSingle().Subject;
            addresses.Properties!.Select(p => p.Name).Should().Equal("programReference");
            addresses.NestedObjects!.Select(o => o.Name).Should().Equal("addressDetail");
            addresses.NestedCollections!.Select(c => c.Name).Should().Equal("periods");

            ExtensionRule sample = contentType.Extensions.Should().ContainSingle().Subject;
            sample.Properties!.Select(p => p.Name).Should().Equal("petReference");
            sample.Objects!.Select(o => o.Name).Should().Equal("petDetail");
            sample.Collections!.Select(c => c.Name).Should().Equal("pets");
        }
    }

    [Test]
    public void It_keeps_the_rule_an_object_or_collection_element_gives_a_member_a_property_also_names()
    {
        foreach (
            ContentTypeDefinition contentType in Canonicalize(
                "ExcludeOnly",
                """
                <Property name="gradeLevels"/>
                <Object name="gradeLevels" memberSelection="IncludeOnly">
                    <Property name="gradeLevelDescriptor"/>
                </Object>
                <Property name="contentStandard"/>
                <Object name="contentStandard" memberSelection="ExcludeOnly">
                    <Property name="title"/>
                </Object>
                """
            )
        )
        {
            contentType.Properties.Should().BeEmpty();
            CollectionRule gradeLevels = contentType.Collections.Should().ContainSingle().Subject;
            gradeLevels.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
            gradeLevels.PropertyNameSet.Should().Equal("gradeLevelDescriptor");
            ObjectRule contentStandard = contentType.Objects.Should().ContainSingle().Subject;
            contentStandard.MemberSelection.Should().Be(MemberSelection.ExcludeOnly);
            contentStandard.PropertyNameSet.Should().Equal("title");
        }
    }

    [TestCase("IncludeOnly")]
    [TestCase("IncludeAll")]
    public void It_leaves_the_property_rules_of_other_member_selections_as_written(string memberSelection)
    {
        foreach (
            ContentTypeDefinition contentType in Canonicalize(
                memberSelection,
                """
                <Property name="gradeLevels"/>
                <Property name="contentStandard"/>
                """
            )
        )
        {
            contentType.Properties.Select(p => p.Name).Should().Equal("gradeLevels", "contentStandard");
            contentType.Objects.Should().BeEmpty();
            contentType.Collections.Should().BeEmpty();
        }
    }

    [Test]
    public void It_leaves_an_ExcludeOnly_property_as_written_for_validation()
    {
        foreach (
            ContentTypeDefinition contentType in Canonicalize(
                "ExcludeOnly",
                """<Property name="gradeLevels"/><Property name="contentStandard"/>""",
                keepDisplacedRules: true
            )
        )
        {
            contentType.Properties.Select(p => p.Name).Should().Equal("gradeLevels", "contentStandard");
            contentType.Objects.Should().BeEmpty();
            contentType.Collections.Should().BeEmpty();
        }
    }

    [TestCase("""<Property name="gradeLevels"/>""", "gradeLevels", "a collection")]
    [TestCase("""<Property name="gradeLevelDescriptors"/>""", "gradeLevelDescriptors", "a collection")]
    [TestCase("""<Property name="contentStandard"/>""", "contentStandard", "an object")]
    [TestCase("""<Property name="fakeReference"/>""", "fakeReference", "an object")]
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeOnly"><Property name="sessionReference"/></Object>""",
        "contentStandard.sessionReference",
        "an object"
    )]
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Object>""",
        "contentStandard.authors",
        "a collection"
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeOnly"><Property name="addressDetail"/></Collection>""",
        "addresses[].addressDetail",
        "an object"
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeOnly"><Property name="periods"/></Collection>""",
        "addresses[].periods",
        "a collection"
    )]
    [TestCase(
        """<Extension name="Sample" memberSelection="IncludeOnly"><Property name="petDetail"/></Extension>""",
        "_ext.sample.petDetail",
        "an object"
    )]
    [TestCase(
        """<Extension name="Sample" memberSelection="IncludeOnly"><Property name="pets"/></Extension>""",
        "_ext.sample.pets",
        "a collection"
    )]
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Object>""",
        "contentStandard.authors",
        "a collection",
        "IncludeAll"
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"><Object name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Object></Collection>""",
        "addresses[].addressDetail.lines",
        "a collection",
        "IncludeAll"
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeOnly"><Property name="addressDetail"/></Collection>""",
        "addresses[].addressDetail",
        "an object",
        "IncludeAll"
    )]
    // The IncludeOnly element comes first, so it applies, and the element after it is displaced.
    [TestCase(
        """<Collection name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Collection><Object name="contentStandard" memberSelection="IncludeAll"/>""",
        "contentStandard.authors",
        "a collection",
        "IncludeAll"
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"><Collection name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Collection><Object name="addressDetail" memberSelection="IncludeAll"/></Collection>""",
        "addresses[].addressDetail.lines",
        "a collection",
        "IncludeAll"
    )]
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Object><Object name="contentStandard" memberSelection="IncludeAll"/>""",
        "contentStandard.authors",
        "a collection",
        "IncludeAll"
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"><Object name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Object><Object name="addressDetail" memberSelection="IncludeAll"/></Collection>""",
        "addresses[].addressDetail.lines",
        "a collection",
        "IncludeAll"
    )]
    public void It_rejects_an_IncludeOnly_property_naming_a_collection_or_an_object(
        string rules,
        string memberName,
        string kind,
        string rootMemberSelection = "IncludeOnly"
    )
    {
        ProfileValidationResult result = Validate(rootMemberSelection, rules);

        result.HasErrors.Should().BeTrue();
        result
            .Failures.Where(f => f.MemberName == memberName)
            .Should()
            .HaveCount(2, "the read and the write content types both name it")
            .And.OnlyContain(f =>
                f.Severity == ValidationSeverity.Error
                && f.Message.Contains($"IncludeOnly names {kind}", StringComparison.Ordinal)
            );
    }

    // As in the ODS/API, which excludes a member an ExcludeOnly rule lists before it reads the
    // rules under it, a rule inside that member does not make the profile invalid. The same rules
    // under a visible member are rejected above.
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Object>"""
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeOnly"><Property name="addressDetail"/><Property name="periods"/></Collection>"""
    )]
    [TestCase(
        """<Extension name="Sample" memberSelection="IncludeOnly"><Property name="petDetail"/><Property name="pets"/></Extension>"""
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"><Object name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Object></Collection>"""
    )]
    public void It_accepts_an_IncludeOnly_property_naming_a_collection_or_an_object_inside_a_member_an_ExcludeOnly_rule_lists(
        string rules
    )
    {
        Validate("ExcludeOnly", rules).Failures.Should().BeEmpty();
    }

    // As in the ODS/API, which applies only the first element that names a member, a rule inside
    // an element that an earlier element for the same member displaces does not make the profile
    // invalid, at any depth under it. The same rules in the element that applies are rejected above.
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeAll"/><Collection name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Collection>"""
    )]
    [TestCase(
        """<Collection name="contentStandard" memberSelection="IncludeAll"/><Object name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Object>"""
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"><Object name="addressDetail" memberSelection="IncludeAll"/><Collection name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Collection></Collection>"""
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"/><Object name="addresses" memberSelection="IncludeAll"><Object name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Object></Object>"""
    )]
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeAll"/><Object name="contentStandard" memberSelection="IncludeOnly"><Property name="authors"/></Object>"""
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeAll"><Object name="addressDetail" memberSelection="IncludeAll"/><Object name="addressDetail" memberSelection="IncludeOnly"><Property name="lines"/></Object></Collection>"""
    )]
    public void It_accepts_an_IncludeOnly_property_naming_a_collection_or_an_object_inside_a_displaced_rule(
        string rules
    )
    {
        Validate("IncludeAll", rules).Failures.Should().BeEmpty();
    }

    // A displaced rule is still checked for unknown members and for excluded identity members.
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeAll"/><Collection name="contentStandard" memberSelection="IncludeOnly"><Property name="noSuchMember"/></Collection>""",
        "contentStandard.noSuchMember",
        "does not exist"
    )]
    [TestCase(
        """<Object name="gradeLevels" memberSelection="IncludeAll"/><Collection name="gradeLevels" memberSelection="ExcludeOnly"><Property name="gradeLevelDescriptor"/></Collection>""",
        "gradeLevels[].gradeLevelDescriptor",
        "is an identity member and cannot be excluded"
    )]
    public void It_still_rejects_an_unknown_or_an_excluded_identity_member_in_a_displaced_rule(
        string rules,
        string memberName,
        string message
    )
    {
        ProfileValidationResult result = Validate(
            "IncludeAll",
            rules,
            ("School", "$.gradeLevels[].gradeLevelDescriptor")
        );

        result
            .Failures.Should()
            .HaveCount(2, "the read and the write content types both hold the displaced rule")
            .And.OnlyContain(f =>
                f.Severity == ValidationSeverity.Error
                && f.MemberName == memberName
                && f.Message.Contains(message, StringComparison.Ordinal)
            );
    }

    [TestCase("""<Property name="sessionReference"/><Property name="webSite"/>""")]
    [TestCase(
        """<Object name="contentStandard" memberSelection="IncludeOnly"><Property name="mandatingEducationOrganizationReference"/><Property name="title"/></Object>"""
    )]
    [TestCase(
        """<Collection name="addresses" memberSelection="IncludeOnly"><Property name="programReference"/><Property name="city"/></Collection>"""
    )]
    [TestCase(
        """<Extension name="Sample" memberSelection="IncludeOnly"><Property name="petReference"/><Property name="nickname"/></Extension>"""
    )]
    public void It_accepts_an_IncludeOnly_property_naming_a_reference_object_or_a_scalar(string rules)
    {
        Validate("IncludeOnly", rules).Failures.Should().BeEmpty();
    }

    [TestCase("ExcludeOnly")]
    [TestCase("IncludeOnly")]
    public void It_reports_only_the_wrapper_error_for_a_property_naming_the_extension_wrapper(
        string memberSelection
    )
    {
        ProfileValidationResult result = Validate(memberSelection, """<Property name="_ext"/>""");

        result.HasErrors.Should().BeTrue();
        result
            .Failures.Should()
            .NotContain(f => f.Message.Contains("names a", StringComparison.Ordinal))
            .And.OnlyContain(f => f.Message.Contains("_ext", StringComparison.Ordinal));
        foreach (
            ContentTypeDefinition contentType in Canonicalize(memberSelection, """<Property name="_ext"/>""")
        )
        {
            contentType.Properties.Should().ContainSingle(p => p.Name == "_ext");
            contentType.Objects.Should().BeEmpty();
        }
    }

    [TestCase("ExcludeOnly")]
    [TestCase("IncludeAll")]
    public void It_accepts_a_property_naming_a_collection_or_an_object_under_other_member_selections(
        string memberSelection
    )
    {
        Validate(
            memberSelection,
            """
            <Property name="gradeLevels"/>
            <Property name="contentStandard"/>
            <Property name="fakeReference"/>
            <Object name="contentStandard" memberSelection="ExcludeOnly">
                <Property name="sessionReference"/>
                <Property name="authors"/>
            </Object>
            <Collection name="addresses" memberSelection="ExcludeOnly">
                <Property name="addressDetail"/>
                <Property name="periods"/>
            </Collection>
            <Extension name="Sample" memberSelection="ExcludeOnly">
                <Property name="petDetail"/>
                <Property name="pets"/>
            </Extension>
            """
        )
            .Failures.Should()
            .BeEmpty();
    }
}
