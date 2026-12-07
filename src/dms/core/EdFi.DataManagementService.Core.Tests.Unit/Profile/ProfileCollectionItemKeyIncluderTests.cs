// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

[TestFixture]
public class ProfileCollectionItemKeyIncluderTests
{
    private static ProfileDefinition Parse(string resourceName, string contentTypes)
    {
        ProfileDefinitionParseResult result = ProfileDefinitionParser.Parse(
            $"""
            <Profile name="ItemKeys">
                <Resource name="{resourceName}">{contentTypes}</Resource>
            </Profile>
            """
        );
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        return result.Definition!;
    }

    /// <summary>The same rules as a read and as a write content type.</summary>
    private static string ReadAndWrite(string rootSelection, string rules) => $"""
        <ReadContentType memberSelection="{rootSelection}">{rules}</ReadContentType>
        <WriteContentType memberSelection="{rootSelection}">{rules}</WriteContentType>
        """;

    private static IEnumerable<ContentTypeDefinition> ContentTypes(ProfileDefinition definition) =>
        [definition.Resources[0].ReadContentType!, definition.Resources[0].WriteContentType!];

    private static IEnumerable<string> PropertyNames(IReadOnlyList<PropertyRule>? properties) =>
        properties?.Select(rule => rule.Name) ?? [];

    /// <summary>
    /// The keys the relational model compiles for <see cref="AlignedExtensionCollectionKeyFixture"/>:
    /// a BusRoute whose addresses items are keyed by streetNumberName, whose periods items inside
    /// each address have no uniqueness constraint and are keyed by their one schoolReference, and
    /// whose Sample extension addresses items are keyed by their own streetNumberName.
    /// </summary>
    [TestFixture]
    public class Given_The_Compiled_Keys_Of_A_BusRoute : ProfileCollectionItemKeyIncluderTests
    {
        private IEffectiveApiSchemaProvider _schema = null!;
        private ProfileCollectionItemKeys _keys = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            _schema = AlignedExtensionCollectionKeyFixture.CreateEffectiveApiSchemaProvider();
            var compiler = AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler();
            _keys = ProfileCollectionItemKeys.FromModel(
                (await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None)).Model
            );
        }

        private ProfileDefinition Include(ProfileDefinition definition) =>
            ProfileCollectionItemKeyIncluder.Include(definition, _schema, _keys);

        [Test]
        public void It_adds_the_scalar_key_an_IncludeOnly_rule_leaves_out_on_read_and_write()
        {
            ProfileDefinition parsed = Parse(
                "BusRoute",
                ReadAndWrite(
                    "IncludeOnly",
                    """
                    <Collection name="addresses" memberSelection="IncludeOnly">
                        <Property name="schoolReference"/>
                        <Filter propertyName="streetNumberName" filterMode="IncludeOnly">
                            <Value>1 Main</Value>
                        </Filter>
                    </Collection>
                    """
                )
            );

            ProfileDefinition included = Include(parsed);

            foreach (
                (ContentTypeDefinition before, ContentTypeDefinition after) in ContentTypes(parsed)
                    .Zip(ContentTypes(included))
            )
            {
                CollectionRule original = before.CollectionRulesByName["addresses"];
                CollectionRule addresses = after.CollectionRulesByName["addresses"];
                PropertyNames(addresses.Properties)
                    .Should()
                    .Equal(["schoolReference", "streetNumberName"], "the key follows the listed members");
                addresses.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
                addresses.ItemFilter.Should().BeSameAs(original.ItemFilter);
                addresses.SourceOrder.Should().Be(original.SourceOrder);
                after.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
                PropertyNames(after.Properties).Should().BeEmpty("the root rule is not a collection rule");
            }
        }

        [Test]
        public void It_adds_the_reference_that_keys_the_items_once()
        {
            ProfileDefinition included = Include(
                Parse(
                    "BusRoute",
                    ReadAndWrite(
                        "IncludeAll",
                        """
                        <Collection name="addresses" memberSelection="IncludeAll">
                            <Collection name="periods" memberSelection="IncludeOnly">
                                <Property name="note"/>
                            </Collection>
                        </Collection>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                CollectionRule addresses = contentType.CollectionRulesByName["addresses"];
                PropertyNames(addresses.Properties)
                    .Should()
                    .BeEmpty("an IncludeAll rule already shows the address key");
                PropertyNames(addresses.NestedCollectionRulesByName["periods"].Properties)
                    .Should()
                    .Equal(
                        ["note", "schoolReference"],
                        "both key members are in the one reference, which a Property rule shows in full"
                    );
            }
        }

        // The object rule governs the reference whether the item rule above it is IncludeOnly or
        // IncludeAll, and whether a Property rule also names the reference.
        [TestCase("IncludeOnly", false)]
        [TestCase("IncludeAll", false)]
        [TestCase("IncludeOnly", true)]
        public void It_adds_the_key_member_an_IncludeOnly_object_rule_leaves_out_of_the_reference(
            string periodsSelection,
            bool listsReferenceAsProperty
        )
        {
            string referenceProperty = listsReferenceAsProperty
                ? """<Property name="schoolReference"/>"""
                : "";
            string[] listedProperties = listsReferenceAsProperty ? ["note", "schoolReference"] : ["note"];
            ProfileDefinition included = Include(
                Parse(
                    "BusRoute",
                    ReadAndWrite(
                        "IncludeAll",
                        $"""
                        <Collection name="addresses" memberSelection="IncludeAll">
                            <Collection name="periods" memberSelection="{periodsSelection}">
                                <Property name="note"/>{referenceProperty}
                                <Object name="schoolReference" memberSelection="IncludeOnly">
                                    <Property name="schoolId"/>
                                </Object>
                            </Collection>
                        </Collection>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                CollectionRule periods = contentType
                    .CollectionRulesByName["addresses"]
                    .NestedCollectionRulesByName["periods"];
                PropertyNames(periods.Properties)
                    .Should()
                    .Equal(
                        listedProperties,
                        "the object rule, not a new Property rule, governs the reference"
                    );
                ObjectRule schoolReference = periods.NestedObjects.Should().ContainSingle().Subject;
                schoolReference.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
                PropertyNames(schoolReference.Properties)
                    .Should()
                    .Equal("schoolId", "educationOrganizationId");
            }
        }

        [TestCase("IncludeAll")]
        [TestCase("ExcludeOnly")]
        public void It_leaves_a_reference_an_object_rule_already_shows(string objectSelection)
        {
            ProfileDefinition parsed = Parse(
                "BusRoute",
                ReadAndWrite(
                    "IncludeAll",
                    $"""
                    <Collection name="addresses" memberSelection="IncludeAll">
                        <Collection name="periods" memberSelection="IncludeOnly">
                            <Object name="schoolReference" memberSelection="{objectSelection}">
                                <Property name="link"/>
                            </Object>
                        </Collection>
                    </Collection>
                    """
                )
            );

            Include(parsed).Should().BeSameAs(parsed);
        }

        [Test]
        public void It_adds_the_compiled_key_of_an_extension_collection_item_at_its_own_scope()
        {
            ProfileDefinition included = Include(
                Parse(
                    "BusRoute",
                    ReadAndWrite(
                        "IncludeAll",
                        """
                        <Extension name="sample" memberSelection="IncludeOnly">
                            <Collection name="addresses" memberSelection="IncludeOnly"/>
                        </Extension>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                contentType.Collections.Should().BeEmpty("no rule names the base addresses");
                ExtensionRule sample = contentType.ExtensionRulesByName["sample"];
                PropertyNames(sample.Properties).Should().BeEmpty();
                PropertyNames(sample.CollectionRulesByName["addresses"].Properties)
                    .Should()
                    .Equal(
                        ["streetNumberName"],
                        "the compiled model keys the extension addresses by their own constraint, "
                            + "not by their one schoolReference"
                    );
            }
        }

        [TestCase("IncludeAll", "")]
        [TestCase("ExcludeOnly", """<Property name="schoolReference"/>""")]
        [TestCase("IncludeOnly", """<Property name="streetNumberName"/>""")]
        public void It_returns_the_profile_unchanged_when_its_rules_show_every_key(
            string collectionSelection,
            string rules
        )
        {
            ProfileDefinition parsed = Parse(
                "BusRoute",
                ReadAndWrite(
                    "IncludeOnly",
                    $"""<Collection name="addresses" memberSelection="{collectionSelection}">{rules}</Collection>"""
                )
            );

            Include(parsed).Should().BeSameAs(parsed);
        }

        [Test]
        public void It_rebuilds_the_name_lookups_a_reader_has_already_computed()
        {
            ProfileDefinition parsed = Parse(
                "BusRoute",
                """
                <WriteContentType memberSelection="IncludeOnly">
                    <Collection name="addresses" memberSelection="IncludeOnly">
                        <Collection name="periods" memberSelection="IncludeOnly">
                            <Object name="schoolReference" memberSelection="IncludeOnly">
                                <Property name="schoolId"/>
                            </Object>
                        </Collection>
                    </Collection>
                </WriteContentType>
                """
            );

            // Validation reads these lookups on the rules the cached profile shares with it.
            ContentTypeDefinition before = parsed.Resources[0].WriteContentType!;
            CollectionRule addressesBefore = before.CollectionRulesByName["addresses"];
            CollectionRule periodsBefore = addressesBefore.NestedCollectionRulesByName["periods"];
            _ = addressesBefore.PropertyNameSet;
            _ = periodsBefore.NestedObjectRulesByName["schoolReference"].PropertyNameSet;

            ContentTypeDefinition after = Include(parsed).Resources[0].WriteContentType!;

            CollectionRule addresses = after.CollectionRulesByName["addresses"];
            addresses.PropertyNameSet.Should().BeEquivalentTo("streetNumberName");
            ProfileTreeNode periods = new ProfileTreeNavigator(after)
                .Navigate("$.addresses[*].periods[*]")!
                .Value;
            periods
                .ObjectsByName["schoolReference"]
                .PropertyNameSet.Should()
                .BeEquivalentTo("schoolId", "educationOrganizationId");
        }
    }

    /// <summary>
    /// The keys the relational model compiles for <see cref="ScalarDescriptorArrayKeyFixture"/>: a
    /// School whose gradeLevelDescriptors items are descriptor URIs keyed by their own value.
    /// </summary>
    [TestFixture]
    public class Given_A_Collection_Of_Scalar_Items : ProfileCollectionItemKeyIncluderTests
    {
        [Test]
        public async Task It_adds_nothing_for_an_item_that_is_its_own_key()
        {
            var compiler = ScalarDescriptorArrayKeyFixture.CreateRuntimeCompiler();
            ProfileCollectionItemKeys keys = ProfileCollectionItemKeys.FromModel(
                (await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None)).Model
            );
            ProfileDefinition parsed = Parse(
                "School",
                ReadAndWrite(
                    "IncludeOnly",
                    """<Collection name="gradeLevelDescriptors" memberSelection="IncludeOnly"/>"""
                )
            );

            ProfileCollectionItemKeyIncluder
                .Include(parsed, ScalarDescriptorArrayKeyFixture.CreateEffectiveApiSchemaProvider(), keys)
                .Should()
                .BeSameAs(parsed);
        }
    }

    /// <summary>
    /// The keys the relational model compiles for <see cref="InlinedObjectKeyFixture"/>: a Widget
    /// whose things items are keyed by the schoolReference and the code inside their details
    /// object, which is not a reference and also holds a note. The first key through the object
    /// meets the reference inside it.
    /// </summary>
    [TestFixture]
    public class Given_The_Compiled_Keys_Inside_An_Inlined_Object : ProfileCollectionItemKeyIncluderTests
    {
        private IEffectiveApiSchemaProvider _schema = null!;
        private ProfileCollectionItemKeys _keys = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            _schema = InlinedObjectKeyFixture.CreateEffectiveApiSchemaProvider();
            var compiler = InlinedObjectKeyFixture.CreateRuntimeCompiler();
            _keys = ProfileCollectionItemKeys.FromModel(
                (await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None)).Model
            );
        }

        private ProfileDefinition Include(ProfileDefinition definition) =>
            ProfileCollectionItemKeyIncluder.Include(definition, _schema, _keys);

        [Test]
        public void It_adds_an_object_rule_holding_only_the_key_members_an_IncludeOnly_rule_leaves_out()
        {
            ProfileDefinition included = Include(
                Parse(
                    "Widget",
                    ReadAndWrite(
                        "IncludeOnly",
                        """
                        <Collection name="things" memberSelection="IncludeOnly">
                            <Property name="thingName"/>
                        </Collection>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                CollectionRule things = contentType.CollectionRulesByName["things"];
                PropertyNames(things.Properties)
                    .Should()
                    .Equal(["thingName"], "a Property rule would show the whole details object");
                ObjectRule details = things.NestedObjects.Should().ContainSingle().Subject;
                details.Name.Should().Be("details");
                details.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
                PropertyNames(details.Properties)
                    .Should()
                    .Equal(
                        ["schoolReference", "code"],
                        "both key leaves merge into the one rule, and the reference is shown in full"
                    );
                details.NestedObjects.Should().BeNullOrEmpty();
                details.Collections.Should().BeNullOrEmpty();
                details.Extensions.Should().BeNullOrEmpty();
            }
        }

        [Test]
        public void It_adds_the_key_members_to_the_object_rule_that_names_the_object()
        {
            ProfileDefinition included = Include(
                Parse(
                    "Widget",
                    ReadAndWrite(
                        "IncludeOnly",
                        """
                        <Collection name="things" memberSelection="IncludeOnly">
                            <Object name="details" memberSelection="IncludeOnly">
                                <Property name="note"/>
                            </Object>
                        </Collection>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                CollectionRule things = contentType.CollectionRulesByName["things"];
                PropertyNames(things.Properties).Should().BeEmpty();
                ObjectRule details = things.NestedObjects.Should().ContainSingle().Subject;
                details.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
                PropertyNames(details.Properties).Should().Equal("note", "schoolReference", "code");
            }
        }
    }

    /// <summary>
    /// Item keys given directly, for collections beneath an object and beneath an extension of a
    /// collection item.
    /// </summary>
    [TestFixture]
    public class Given_Collections_Beneath_Objects_And_Extensions : ProfileCollectionItemKeyIncluderTests
    {
        private IEffectiveApiSchemaProvider _schema = null!;

        [SetUp]
        public void Setup()
        {
            _schema = A.Fake<IEffectiveApiSchemaProvider>();
            ApiSchemaDocuments documents = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("Contact")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();
            A.CallTo(() => _schema.Documents).Returns(documents);
        }

        private ProfileDefinition Include(ProfileDefinition definition) =>
            ProfileCollectionItemKeyIncluder.Include(
                definition,
                _schema,
                TestProfileCollectionItemKeys.For(
                    _schema,
                    ("Contact", "$.contentStandard.authors[].author"),
                    ("Contact", "$.addresses[].addressTypeDescriptor"),
                    ("Contact", "$.addresses[]._ext.sample.terms[].termDescriptor")
                )
            );

        [Test]
        public void It_adds_the_key_of_a_collection_inside_an_object()
        {
            ProfileDefinition included = Include(
                Parse(
                    "Contact",
                    ReadAndWrite(
                        "IncludeOnly",
                        """
                        <Object name="contentStandard" memberSelection="IncludeOnly">
                            <Property name="title"/>
                            <Collection name="authors" memberSelection="IncludeOnly"/>
                        </Object>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                ObjectRule contentStandard = contentType.ObjectRulesByName["contentStandard"];
                PropertyNames(contentStandard.Properties).Should().Equal("title");
                PropertyNames(contentStandard.CollectionRulesByName["authors"].Properties)
                    .Should()
                    .Equal("author");
            }
        }

        [Test]
        public void It_adds_the_key_of_a_collection_inside_the_extension_of_a_collection_item()
        {
            ProfileDefinition included = Include(
                Parse(
                    "Contact",
                    ReadAndWrite(
                        "IncludeAll",
                        """
                        <Collection name="addresses" memberSelection="IncludeOnly">
                            <Property name="city"/>
                            <Extension name="sample" memberSelection="IncludeOnly">
                                <Collection name="terms" memberSelection="IncludeOnly"/>
                            </Extension>
                        </Collection>
                        """
                    )
                )
            );

            foreach (ContentTypeDefinition contentType in ContentTypes(included))
            {
                CollectionRule addresses = contentType.CollectionRulesByName["addresses"];
                PropertyNames(addresses.Properties).Should().Equal("city", "addressTypeDescriptor");
                ExtensionRule sample = addresses.ExtensionRulesByName["sample"];
                PropertyNames(sample.Properties).Should().BeEmpty("the address key is in the base item");
                PropertyNames(sample.CollectionRulesByName["terms"].Properties)
                    .Should()
                    .Equal("termDescriptor");
            }
        }
    }
}
