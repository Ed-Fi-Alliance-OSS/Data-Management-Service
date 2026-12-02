// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

[TestFixture]
[Parallelizable]
public class ReadableProfileProjectorTests
{
    private static readonly IReadableProfileProjector _projector = new ReadableProfileProjector();

    private static ContentTypeDefinition CreateContentType(
        MemberSelection memberSelection,
        IReadOnlyList<PropertyRule>? properties = null,
        IReadOnlyList<ObjectRule>? objects = null,
        IReadOnlyList<CollectionRule>? collections = null,
        IReadOnlyList<ExtensionRule>? extensions = null
    )
    {
        return new ContentTypeDefinition(
            memberSelection,
            properties ?? [],
            objects ?? [],
            collections ?? [],
            extensions ?? []
        );
    }

    private static IReadOnlySet<string> IdentityNames(params string[] names) => new HashSet<string>(names);

    [TestFixture]
    public class Given_Nested_Projection_Contracts : ReadableProfileProjectorTests
    {
        [TestCase("object", true)]
        [TestCase("object", false)]
        [TestCase("collection", true)]
        [TestCase("collection", false)]
        [TestCase("extension", true)]
        [TestCase("extension", false)]
        public void It_filters_descendants_and_preserves_all_metadata_on_surviving_scopes(
            string container,
            bool descendantsSurvive
        )
        {
            var childRule = new ObjectRule(
                "child",
                MemberSelection.IncludeOnly,
                null,
                [new PropertyRule("visible")],
                null,
                null,
                null
            );
            var rowRule = new CollectionRule(
                "rows",
                MemberSelection.IncludeOnly,
                null,
                [new PropertyRule("visible")],
                null,
                null,
                null,
                null
            );
            var sourceBody = JsonNode.Parse(
                """
                {
                    "visible": "parent",
                    "_etag": "parent-tag",
                    "link": { "rel": "Resource", "href": "/resources/1" },
                    "child": { "visible": "child", "secret": "hidden" },
                    "rows": [
                        { "visible": "row", "secret": "hidden" },
                        { "secret": "hidden" }
                    ]
                }
                """
            )!;
            if (!descendantsSurvive)
            {
                sourceBody["child"]!.AsObject().Remove("visible");
                sourceBody["rows"]![0]!.AsObject().Remove("visible");
            }

            JsonNode expectedBody = JsonNode.Parse(
                descendantsSurvive
                    ? """
                    {
                        "visible": "parent", "_etag": "parent-tag",
                        "link": { "rel": "Resource", "href": "/resources/1" },
                        "child": { "visible": "child" }, "rows": [{ "visible": "row" }]
                    }
                    """
                    : """
                    {
                        "visible": "parent", "_etag": "parent-tag",
                        "link": { "rel": "Resource", "href": "/resources/1" }
                    }
                    """
            )!;
            var nestedExtensionRule = new ExtensionRule(
                "sample",
                MemberSelection.IncludeOnly,
                null,
                [new PropertyRule("visible")],
                null,
                null
            );
            if (container is "object" or "collection")
            {
                sourceBody["_ext"] = JsonNode.Parse(
                    """{ "sample": { "visible": "extension", "secret": "hidden" } }"""
                );
                expectedBody["_ext"] = JsonNode.Parse("""{ "sample": { "visible": "extension" } }""");
            }
            ContentTypeDefinition contentType;
            JsonNode source;
            JsonNode expected;
            switch (container)
            {
                case "object":
                    contentType = CreateContentType(
                        MemberSelection.IncludeAll,
                        objects:
                        [
                            new ObjectRule(
                                "parent",
                                MemberSelection.IncludeAll,
                                null,
                                null,
                                [childRule],
                                [rowRule],
                                [nestedExtensionRule]
                            ),
                        ]
                    );
                    source = new JsonObject { ["parent"] = sourceBody };
                    expected = new JsonObject { ["parent"] = expectedBody };
                    break;
                case "collection":
                    contentType = CreateContentType(
                        MemberSelection.IncludeAll,
                        collections:
                        [
                            new CollectionRule(
                                "parents",
                                MemberSelection.IncludeAll,
                                null,
                                null,
                                [childRule],
                                [rowRule],
                                [nestedExtensionRule],
                                null
                            ),
                        ]
                    );
                    source = new JsonObject { ["parents"] = new JsonArray(sourceBody) };
                    expected = new JsonObject { ["parents"] = new JsonArray(expectedBody) };
                    break;
                default:
                    contentType = CreateContentType(
                        MemberSelection.IncludeAll,
                        extensions:
                        [
                            new ExtensionRule(
                                "sample",
                                MemberSelection.IncludeAll,
                                null,
                                null,
                                [childRule],
                                [rowRule]
                            ),
                        ]
                    );
                    source = new JsonObject { ["_ext"] = new JsonObject { ["sample"] = sourceBody } };
                    expected = new JsonObject { ["_ext"] = new JsonObject { ["sample"] = expectedBody } };
                    break;
            }

            JsonNode original = source.DeepClone();
            JsonNode projected = _projector.Project(source, contentType, IdentityNames());

            JsonNode.DeepEquals(projected, expected).Should().BeTrue(projected.ToJsonString());
            JsonNode.DeepEquals(source, original).Should().BeTrue();
            sourceBody["link"]!["href"] = "/changed";
            JsonNode
                .DeepEquals(projected, expected)
                .Should()
                .BeTrue("projected subtrees must be independent");
        }

        [Test]
        public void It_preserves_an_identity_reference_even_when_an_object_rule_hides_the_identity()
        {
            JsonNode source = JsonNode.Parse(
                """{ "id": "document", "schoolReference": { "schoolId": 200, "name": "Campus" }, "hidden": "secret" }"""
            )!;
            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                objects:
                [
                    new ObjectRule(
                        "schoolReference",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("name")],
                        null,
                        null,
                        null
                    ),
                ]
            );

            JsonNode result = _projector.Project(source, contentType, IdentityNames("schoolReference"));

            JsonNode
                .DeepEquals(
                    result,
                    JsonNode.Parse(
                        """{ "id": "document", "schoolReference": { "schoolId": 200, "name": "Campus" } }"""
                    )
                )
                .Should()
                .BeTrue(result.ToJsonString());
        }

        [TestCase(FilterMode.IncludeOnly)]
        [TestCase(FilterMode.ExcludeOnly)]
        public void It_matches_any_allowed_value_and_preserves_items_without_a_filter_value(FilterMode mode)
        {
            JsonNode source = JsonNode.Parse(
                """
                { "addresses": [
                    { "type": "home", "city": "Austin" },
                    { "type": "Work", "city": "Dallas" },
                    { "type": "Other", "city": "Houston" },
                    { "city": "Absent" },
                    { "type": null, "city": "Null" },
                    { "type": "", "city": "Empty" }
                ] }
                """
            )!;
            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        "addresses",
                        MemberSelection.IncludeAll,
                        null,
                        null,
                        null,
                        null,
                        null,
                        new CollectionItemFilter("type", mode, ["Home", "Work"])
                    ),
                ]
            );
            JsonNode expected = JsonNode.Parse(
                mode == FilterMode.IncludeOnly
                    ? """
                    { "addresses": [
                        { "type": "home", "city": "Austin" }, { "type": "Work", "city": "Dallas" },
                        { "city": "Absent" }, { "type": null, "city": "Null" }, { "type": "", "city": "Empty" }
                    ] }
                    """
                    : """
                    { "addresses": [
                        { "type": "Other", "city": "Houston" }, { "city": "Absent" },
                        { "type": null, "city": "Null" }, { "type": "", "city": "Empty" }
                    ] }
                    """
            )!;

            JsonNode projected = _projector.Project(source, contentType, IdentityNames());

            JsonNode.DeepEquals(projected, expected).Should().BeTrue(projected.ToJsonString());
        }
    }

    // =======================================================================
    //  AC: Hidden scalar members are removed
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_IncludeOnly_Hides_Unlisted_Scalars : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
                ["shortNameOfInstitution"] = "TS",
                ["webSite"] = "https://example.com",
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_includes_specified_property()
        {
            _result["nameOfInstitution"]?.GetValue<string>().Should().Be("Test School");
        }

        [Test]
        public void It_removes_hidden_scalar_shortName()
        {
            _result["shortNameOfInstitution"].Should().BeNull();
        }

        [Test]
        public void It_removes_hidden_scalar_webSite()
        {
            _result["webSite"].Should().BeNull();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Metadata_Fields_Are_Not_Explicitly_In_Profile : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["_etag"] = "\"17\"",
                ["_lastModifiedDate"] = "2026-04-11T17:30:45Z",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
                ["webSite"] = "https://example.com",
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_id_etag_and_last_modified_date()
        {
            _result["id"]?.GetValue<string>().Should().Be("abc-123");
            _result["_etag"]?.GetValue<string>().Should().Be("\"17\"");
            _result["_lastModifiedDate"]?.GetValue<string>().Should().Be("2026-04-11T17:30:45Z");
        }

        [Test]
        public void It_still_filters_hidden_non_metadata_fields()
        {
            _result["webSite"].Should().BeNull();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_ExcludeOnly_Hides_Listed_Scalars : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
                ["shortNameOfInstitution"] = "TS",
                ["webSite"] = "https://example.com",
            };

            var contentType = CreateContentType(
                MemberSelection.ExcludeOnly,
                properties: [new PropertyRule("webSite"), new PropertyRule("shortNameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_excludes_listed_properties()
        {
            _result["shortNameOfInstitution"].Should().BeNull();
            _result["webSite"].Should().BeNull();
        }

        [Test]
        public void It_preserves_unlisted_properties()
        {
            _result["nameOfInstitution"]?.GetValue<string>().Should().Be("Test School");
        }
    }

    // =======================================================================
    //  AC: Hidden collection scopes are removed
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_Not_In_Profile : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject { ["streetAddress"] = "123 Main St", ["city"] = "Springfield" },
                },
                ["telephones"] = new JsonArray { new JsonObject { ["telephoneNumber"] = "555-1234" } },
            };

            // Only addresses have a collection rule — telephones are not mentioned
            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_includes_collection_with_rule()
        {
            var addresses = _result["addresses"] as JsonArray;
            addresses.Should().NotBeNull();
            addresses!.Count.Should().Be(1);
        }

        [Test]
        public void It_removes_collection_without_rule()
        {
            _result["telephones"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Hidden _ext data is removed
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_IncludeOnly_Hides_Unmentioned_Extensions : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_ext"] = new JsonObject
                {
                    ["sample"] = new JsonObject { ["sampleField1"] = "value1", ["sampleField2"] = "value2" },
                    ["tpdm"] = new JsonObject { ["tpdmField1"] = "tpdmValue1" },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("sampleField1")],
                        Objects: null,
                        Collections: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_includes_extension_matching_rule()
        {
            var ext = _result["_ext"] as JsonObject;
            ext.Should().NotBeNull();
            var sample = ext!["sample"] as JsonObject;
            sample.Should().NotBeNull();
            sample!["sampleField1"]?.GetValue<string>().Should().Be("value1");
        }

        [Test]
        public void It_filters_extension_scalars_per_rule()
        {
            var sample = (_result["_ext"] as JsonObject)!["sample"] as JsonObject;
            sample!["sampleField2"].Should().BeNull();
        }

        [Test]
        public void It_removes_extension_namespace_without_rule()
        {
            var ext = _result["_ext"] as JsonObject;
            ext!["tpdm"].Should().BeNull();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_ExcludeOnly_Includes_Unmentioned_Extensions : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_ext"] = new JsonObject
                {
                    ["sample"] = new JsonObject { ["sampleField1"] = "value1" },
                    ["tpdm"] = new JsonObject { ["tpdmField1"] = "tpdmValue1" },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.ExcludeOnly,
                extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        Objects: null,
                        Collections: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_excludes_the_extension_the_rule_lists()
        {
            (_result["_ext"] as JsonObject)!.ContainsKey("sample").Should().BeFalse();
        }

        [Test]
        public void It_includes_extension_without_rule_under_ExcludeOnly()
        {
            var tpdm = (_result["_ext"] as JsonObject)!["tpdm"] as JsonObject;
            tpdm.Should().NotBeNull();
            tpdm!["tpdmField1"]?.GetValue<string>().Should().Be("tpdmValue1");
        }
    }

    // =======================================================================
    //  AC: Present members are preserved intact
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_IncludeAll_Preserves_Everything : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
                ["shortNameOfInstitution"] = "TS",
            };

            var contentType = CreateContentType(MemberSelection.IncludeAll);

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_all_properties()
        {
            _result["id"]?.GetValue<string>().Should().Be("abc-123");
            _result["schoolId"]?.GetValue<int>().Should().Be(100);
            _result["nameOfInstitution"]?.GetValue<string>().Should().Be("Test School");
            _result["shortNameOfInstitution"]?.GetValue<string>().Should().Be("TS");
        }
    }

    // =======================================================================
    //  AC: Absent sections produce no output (not empty objects/arrays)
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_All_Ext_Namespaces_Hidden : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_ext"] = new JsonObject { ["sample"] = new JsonObject { ["sampleField1"] = "value1" } },
            };

            // IncludeOnly with no extension rules — all extensions hidden
            var contentType = CreateContentType(MemberSelection.IncludeOnly);

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_ext_entirely_instead_of_empty_object()
        {
            _result["_ext"].Should().BeNull();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_All_Items_Filtered_Out : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Mailing",
                        ["streetAddress"] = "123 Main St",
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: new CollectionItemFilter(
                            PropertyName: "addressTypeDescriptor",
                            FilterMode: FilterMode.IncludeOnly,
                            Values: ["uri://ed-fi.org/AddressTypeDescriptor#Home"]
                        )
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_collection_instead_of_empty_array()
        {
            _result["addresses"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Extension data follows base-data filtering rules
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Extension_With_Collection_And_Object_Rules : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_ext"] = new JsonObject
                {
                    ["sample"] = new JsonObject
                    {
                        ["scalarField"] = "keep",
                        ["hiddenField"] = "drop",
                        ["nestedObj"] = new JsonObject { ["innerKeep"] = "yes", ["innerDrop"] = "no" },
                        ["items"] = new JsonArray
                        {
                            new JsonObject { ["itemName"] = "A", ["itemDetail"] = "detail-A" },
                        },
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("scalarField")],
                        Objects:
                        [
                            new ObjectRule(
                                Name: "nestedObj",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("innerKeep")],
                                NestedObjects: null,
                                Collections: null,
                                Extensions: null
                            ),
                        ],
                        Collections:
                        [
                            new CollectionRule(
                                Name: "items",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("itemName")],
                                NestedObjects: null,
                                NestedCollections: null,
                                Extensions: null,
                                ItemFilter: null
                            ),
                        ]
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_filters_extension_scalar_members()
        {
            var sample = (_result["_ext"] as JsonObject)!["sample"] as JsonObject;
            sample!["scalarField"]?.GetValue<string>().Should().Be("keep");
            sample["hiddenField"].Should().BeNull();
        }

        [Test]
        public void It_filters_extension_nested_object()
        {
            var nested =
                ((_result["_ext"] as JsonObject)!["sample"] as JsonObject)!["nestedObj"] as JsonObject;
            nested!["innerKeep"]?.GetValue<string>().Should().Be("yes");
            nested["innerDrop"].Should().BeNull();
        }

        [Test]
        public void It_filters_extension_collection_items()
        {
            var items = ((_result["_ext"] as JsonObject)!["sample"] as JsonObject)!["items"] as JsonArray;
            items.Should().NotBeNull();
            items!.Count.Should().Be(1);
            var item = items[0] as JsonObject;
            item!["itemName"]?.GetValue<string>().Should().Be("A");
            item["itemDetail"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Collection item value filtering
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_ItemFilter_IncludeOnly : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Home",
                        ["city"] = "Springfield",
                    },
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Work",
                        ["city"] = "Chicago",
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: new CollectionItemFilter(
                            PropertyName: "addressTypeDescriptor",
                            FilterMode: FilterMode.IncludeOnly,
                            Values: ["uri://ed-fi.org/AddressTypeDescriptor#Home"]
                        )
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_includes_only_matching_items()
        {
            var addresses = _result["addresses"] as JsonArray;
            addresses!.Count.Should().Be(1);
            (addresses[0] as JsonObject)!["city"]?.GetValue<string>().Should().Be("Springfield");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_ItemFilter_ExcludeOnly : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Home",
                        ["city"] = "Springfield",
                    },
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Mailing",
                        ["city"] = "Chicago",
                    },
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Work",
                        ["city"] = "Peoria",
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: new CollectionItemFilter(
                            PropertyName: "addressTypeDescriptor",
                            FilterMode: FilterMode.ExcludeOnly,
                            Values: ["uri://ed-fi.org/AddressTypeDescriptor#Mailing"]
                        )
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_excludes_matching_items_and_keeps_rest()
        {
            var addresses = _result["addresses"] as JsonArray;
            addresses!.Count.Should().Be(2);

            var cities = addresses.Select(a => (a as JsonObject)!["city"]?.GetValue<string>()).ToList();
            cities.Should().Contain("Springfield");
            cities.Should().Contain("Peoria");
            cities.Should().NotContain("Chicago");
        }
    }

    // =======================================================================
    //  AC: Nested object filtering
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Object_With_IncludeOnly : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["studentUniqueId"] = "STU001",
                ["firstName"] = "John",
                ["birthData"] = new JsonObject
                {
                    ["birthCity"] = "New York",
                    ["birthStateAbbreviation"] = "NY",
                    ["birthDate"] = "2000-01-01",
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("firstName")],
                objects:
                [
                    new ObjectRule(
                        Name: "birthData",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("birthCity")],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("studentUniqueId"));
        }

        [Test]
        public void It_preserves_included_nested_property()
        {
            var birthData = _result["birthData"] as JsonObject;
            birthData!["birthCity"]?.GetValue<string>().Should().Be("New York");
        }

        [Test]
        public void It_removes_excluded_nested_properties()
        {
            var birthData = _result["birthData"] as JsonObject;
            birthData!["birthStateAbbreviation"].Should().BeNull();
            birthData["birthDate"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Nested collection filtering
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Collection_Within_Collection : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["streetAddress"] = "123 Main St",
                        ["city"] = "Springfield",
                        ["periods"] = new JsonArray
                        {
                            new JsonObject { ["beginDate"] = "2024-01-01", ["endDate"] = "2024-12-31" },
                        },
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("streetAddress")],
                        NestedObjects: null,
                        NestedCollections:
                        [
                            new CollectionRule(
                                Name: "periods",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("beginDate")],
                                NestedObjects: null,
                                NestedCollections: null,
                                Extensions: null,
                                ItemFilter: null
                            ),
                        ],
                        Extensions: null,
                        ItemFilter: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_filters_parent_collection_item_scalars()
        {
            var address = (_result["addresses"] as JsonArray)![0] as JsonObject;
            address!["streetAddress"]?.GetValue<string>().Should().Be("123 Main St");
            address["city"].Should().BeNull();
        }

        [Test]
        public void It_filters_nested_collection_item_scalars()
        {
            var period =
                (((_result["addresses"] as JsonArray)![0] as JsonObject)!["periods"] as JsonArray)![0]
                as JsonObject;
            period!["beginDate"]?.GetValue<string>().Should().Be("2024-01-01");
            period["endDate"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Identity properties always preserved
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Identity_Fields_Not_In_Profile : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
            };

            // IncludeOnly with only nameOfInstitution — schoolId is identity, not listed
            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_always_preserves_id_field()
        {
            _result["id"]?.GetValue<string>().Should().Be("abc-123");
        }

        [Test]
        public void It_always_preserves_identity_field()
        {
            _result["schoolId"]?.GetValue<int>().Should().Be(100);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Identity_Paths : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["calendarCode"] = "CAL001",
                ["schoolReference"] = new JsonObject { ["schoolId"] = 100 },
                ["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2030 },
                ["nonIdentityField"] = "should be stripped",
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("calendarCode")]
            );

            var identityNames = IReadableProfileProjector.ExtractIdentityPropertyNames([
                new JsonPath("$.calendarCode"),
                new JsonPath("$.schoolReference.schoolId"),
                new JsonPath("$.schoolYearTypeReference.schoolYear"),
            ]);

            _result = _projector.Project(source, contentType, identityNames);
        }

        [Test]
        public void It_preserves_reference_objects_containing_identity()
        {
            var schoolRef = _result["schoolReference"] as JsonObject;
            schoolRef.Should().NotBeNull();
            schoolRef!["schoolId"]?.GetValue<int>().Should().Be(100);

            var yearRef = _result["schoolYearTypeReference"] as JsonObject;
            yearRef.Should().NotBeNull();
            yearRef!["schoolYear"]?.GetValue<int>().Should().Be(2030);
        }

        [Test]
        public void It_strips_non_identity_fields()
        {
            _result["nonIdentityField"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Projector does not alter the input document
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Projection_Preserves_Input_Immutability : ReadableProfileProjectorTests
    {
        private JsonObject _source = null!;
        private string _sourceBeforeProjection = null!;

        [SetUp]
        public void SetUp()
        {
            _source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
                ["webSite"] = "https://example.com",
                ["addresses"] = new JsonArray
                {
                    new JsonObject { ["streetAddress"] = "123 Main St", ["city"] = "Springfield" },
                },
                ["_ext"] = new JsonObject { ["sample"] = new JsonObject { ["field1"] = "value1" } },
            };

            _sourceBeforeProjection = _source.ToJsonString();

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _ = _projector.Project(_source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_does_not_modify_the_source_document()
        {
            _source.ToJsonString().Should().Be(_sourceBeforeProjection);
        }
    }

    // =======================================================================
    //  AC: Full round-trip correctness
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Complex_Reconstituted_Document : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "doc-uuid-001",
                ["studentUniqueId"] = "STU-12345",
                ["firstName"] = "Jane",
                ["lastSurname"] = "Doe",
                ["birthDate"] = "2010-05-15",
                ["citizenshipStatusDescriptor"] = "uri://ed-fi.org/CitizenshipStatusDescriptor#US",
                ["schoolReference"] = new JsonObject { ["schoolId"] = 255901 },
                ["birthData"] = new JsonObject
                {
                    ["birthCity"] = "Austin",
                    ["birthStateAbbreviation"] = "TX",
                    ["birthCountryDescriptor"] = "uri://ed-fi.org/CountryDescriptor#US",
                },
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Home",
                        ["streetAddress"] = "100 Elm St",
                        ["city"] = "Austin",
                        ["stateAbbreviation"] = "TX",
                        ["postalCode"] = "78701",
                    },
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Mailing",
                        ["streetAddress"] = "PO Box 999",
                        ["city"] = "Austin",
                        ["stateAbbreviation"] = "TX",
                        ["postalCode"] = "78702",
                    },
                },
                ["telephones"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["telephoneNumber"] = "555-0100",
                        ["telephoneNumberTypeDescriptor"] =
                            "uri://ed-fi.org/TelephoneNumberTypeDescriptor#Home",
                    },
                },
                ["_ext"] = new JsonObject
                {
                    ["sample"] = new JsonObject { ["favoriteColor"] = "blue", ["nickname"] = "JD" },
                    ["tpdm"] = new JsonObject
                    {
                        ["genderIdentity"] = "Female",
                        ["economicDisadvantaged"] = false,
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("firstName"), new PropertyRule("lastSurname")],
                objects:
                [
                    new ObjectRule(
                        Name: "birthData",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("birthCity")],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties:
                        [
                            new PropertyRule("addressTypeDescriptor"),
                            new PropertyRule("streetAddress"),
                            new PropertyRule("city"),
                        ],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: new CollectionItemFilter(
                            PropertyName: "addressTypeDescriptor",
                            FilterMode: FilterMode.IncludeOnly,
                            Values: ["uri://ed-fi.org/AddressTypeDescriptor#Home"]
                        )
                    ),
                ],
                extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("favoriteColor")],
                        Objects: null,
                        Collections: null
                    ),
                ]
            );

            var identityNames = IReadableProfileProjector.ExtractIdentityPropertyNames([
                new JsonPath("$.studentUniqueId"),
                new JsonPath("$.schoolReference.schoolId"),
            ]);

            _result = _projector.Project(source, contentType, identityNames);
        }

        [Test]
        public void It_preserves_id_and_identity_fields()
        {
            _result["id"]?.GetValue<string>().Should().Be("doc-uuid-001");
            _result["studentUniqueId"]?.GetValue<string>().Should().Be("STU-12345");
            var schoolRef = _result["schoolReference"] as JsonObject;
            schoolRef!["schoolId"]?.GetValue<int>().Should().Be(255901);
        }

        [Test]
        public void It_includes_profiled_scalars()
        {
            _result["firstName"]?.GetValue<string>().Should().Be("Jane");
            _result["lastSurname"]?.GetValue<string>().Should().Be("Doe");
        }

        [Test]
        public void It_removes_hidden_scalars()
        {
            _result["birthDate"].Should().BeNull();
            _result["citizenshipStatusDescriptor"].Should().BeNull();
        }

        [Test]
        public void It_filters_nested_object()
        {
            var birthData = _result["birthData"] as JsonObject;
            birthData!["birthCity"]?.GetValue<string>().Should().Be("Austin");
            birthData["birthStateAbbreviation"].Should().BeNull();
            birthData["birthCountryDescriptor"].Should().BeNull();
        }

        [Test]
        public void It_filters_collection_by_item_filter_and_member_selection()
        {
            var addresses = _result["addresses"] as JsonArray;
            addresses!.Count.Should().Be(1);

            var home = addresses[0] as JsonObject;
            home!
                ["addressTypeDescriptor"]
                ?.GetValue<string>()
                .Should()
                .Be("uri://ed-fi.org/AddressTypeDescriptor#Home");
            home["streetAddress"]?.GetValue<string>().Should().Be("100 Elm St");
            home["city"]?.GetValue<string>().Should().Be("Austin");
            home["stateAbbreviation"].Should().BeNull();
            home["postalCode"].Should().BeNull();
        }

        [Test]
        public void It_removes_hidden_collection()
        {
            _result["telephones"].Should().BeNull();
        }

        [Test]
        public void It_filters_extension_per_rule()
        {
            var ext = _result["_ext"] as JsonObject;
            ext.Should().NotBeNull();

            var sample = ext!["sample"] as JsonObject;
            sample!["favoriteColor"]?.GetValue<string>().Should().Be("blue");
            sample["nickname"].Should().BeNull();
        }

        [Test]
        public void It_removes_hidden_extension_namespace()
        {
            var ext = _result["_ext"] as JsonObject;
            ext!["tpdm"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Extensions within collection items follow base-data filtering rules
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_Item_With_Extension_Data : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["streetAddress"] = "123 Main St",
                        ["city"] = "Springfield",
                        ["_ext"] = new JsonObject
                        {
                            ["sample"] = new JsonObject
                            {
                                ["sampleField1"] = "keep",
                                ["sampleField2"] = "drop",
                            },
                            ["tpdm"] = new JsonObject { ["tpdmField1"] = "unmentioned" },
                        },
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("streetAddress")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions:
                        [
                            new ExtensionRule(
                                Name: "sample",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("sampleField1")],
                                Objects: null,
                                Collections: null
                            ),
                        ],
                        ItemFilter: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_filters_extension_scalars_per_rule()
        {
            var ext = ((_result["addresses"] as JsonArray)![0] as JsonObject)!["_ext"] as JsonObject;
            ext.Should().NotBeNull();
            var sample = ext!["sample"] as JsonObject;
            sample!["sampleField1"]?.GetValue<string>().Should().Be("keep");
            sample["sampleField2"].Should().BeNull();
        }

        [Test]
        public void It_excludes_unmentioned_extension_under_IncludeOnly()
        {
            var ext = ((_result["addresses"] as JsonArray)![0] as JsonObject)!["_ext"] as JsonObject;
            ext!["tpdm"].Should().BeNull();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_Item_All_Extensions_Hidden : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["streetAddress"] = "123 Main St",
                        ["_ext"] = new JsonObject
                        {
                            ["sample"] = new JsonObject { ["sampleField1"] = "value1" },
                        },
                    },
                },
            };

            // IncludeOnly with no extension rules — all _ext hidden
            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("streetAddress")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_ext_from_collection_item_instead_of_empty_object()
        {
            var item = (_result["addresses"] as JsonArray)![0] as JsonObject;
            item!["_ext"].Should().BeNull();
        }
    }

    // =======================================================================
    //  AC: Extensions within nested objects follow base-data filtering rules
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Object_With_Extension_Data : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["studentUniqueId"] = "STU001",
                ["birthData"] = new JsonObject
                {
                    ["birthCity"] = "New York",
                    ["birthDate"] = "2000-01-01",
                    ["_ext"] = new JsonObject
                    {
                        ["sample"] = new JsonObject
                        {
                            ["birthHospital"] = "General Hospital",
                            ["birthWeight"] = 3.5,
                        },
                        ["tpdm"] = new JsonObject { ["tpdmField"] = "unmentioned" },
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                objects:
                [
                    new ObjectRule(
                        Name: "birthData",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("birthCity")],
                        NestedObjects: null,
                        Collections: null,
                        Extensions:
                        [
                            new ExtensionRule(
                                Name: "sample",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("birthHospital")],
                                Objects: null,
                                Collections: null
                            ),
                        ]
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("studentUniqueId"));
        }

        [Test]
        public void It_filters_extension_scalars_per_rule()
        {
            var ext = (_result["birthData"] as JsonObject)!["_ext"] as JsonObject;
            ext.Should().NotBeNull();
            var sample = ext!["sample"] as JsonObject;
            sample!["birthHospital"]?.GetValue<string>().Should().Be("General Hospital");
            sample["birthWeight"].Should().BeNull();
        }

        [Test]
        public void It_excludes_unmentioned_extension_under_IncludeOnly()
        {
            var ext = (_result["birthData"] as JsonObject)!["_ext"] as JsonObject;
            ext!["tpdm"].Should().BeNull();
        }
    }

    // =======================================================================
    //  ExtractIdentityPropertyNames helper
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_ExtractIdentityPropertyNames_With_Mixed_Paths : ReadableProfileProjectorTests
    {
        private IReadOnlySet<string> _result = null!;

        [SetUp]
        public void SetUp()
        {
            _result = IReadableProfileProjector.ExtractIdentityPropertyNames([
                new JsonPath("$.schoolId"),
                new JsonPath("$.courseOfferingReference.localCourseCode"),
                new JsonPath("$.sessionReference.sessionName"),
            ]);
        }

        [Test]
        public void It_extracts_simple_property_name()
        {
            _result.Should().Contain("schoolId");
        }

        [Test]
        public void It_extracts_root_segment_from_nested_paths()
        {
            _result.Should().Contain("courseOfferingReference");
            _result.Should().Contain("sessionReference");
        }

        [Test]
        public void It_returns_exactly_three_names()
        {
            _result.Count.Should().Be(3);
        }
    }

    // =======================================================================
    //  Fix 1: JsonArray root inputs are projected per-element
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_JsonArray_Root_Each_Element_Is_Filtered : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "abc-123",
                    ["schoolId"] = 100,
                    ["nameOfInstitution"] = "School A",
                    ["webSite"] = "https://a.example.com",
                },
                new JsonObject
                {
                    ["id"] = "def-456",
                    ["schoolId"] = 200,
                    ["nameOfInstitution"] = "School B",
                    ["webSite"] = "https://b.example.com",
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_returns_a_JsonArray()
        {
            _result.Should().BeOfType<JsonArray>();
        }

        [Test]
        public void It_preserves_element_count()
        {
            (_result as JsonArray)!.Count.Should().Be(2);
        }

        [Test]
        public void It_filters_hidden_members_from_each_element()
        {
            _result[0]!["webSite"].Should().BeNull();
            _result[1]!["webSite"].Should().BeNull();
        }

        [Test]
        public void It_preserves_included_members_in_each_element()
        {
            _result[0]!["nameOfInstitution"]?.GetValue<string>().Should().Be("School A");
            _result[1]!["nameOfInstitution"]?.GetValue<string>().Should().Be("School B");
        }

        [Test]
        public void It_preserves_identity_in_each_element()
        {
            _result[0]!["schoolId"]?.GetValue<int>().Should().Be(100);
            _result[1]!["schoolId"]?.GetValue<int>().Should().Be(200);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Empty_JsonArray_Root : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonArray();
            var contentType = CreateContentType(MemberSelection.IncludeAll);
            _result = _projector.Project(source, contentType, IdentityNames());
        }

        [Test]
        public void It_returns_empty_array()
        {
            var arr = _result as JsonArray;
            arr.Should().NotBeNull();
            arr!.Count.Should().Be(0);
        }
    }

    // =======================================================================
    //  Fix 2: Empty nested objects are omitted
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Object_All_Members_Excluded : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["period"] = new JsonObject { ["beginDate"] = "2024-01-01", ["endDate"] = "2024-06-30" },
            };

            // Object rule that excludes all properties of the nested object
            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                objects:
                [
                    new ObjectRule(
                        Name: "period",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_empty_nested_object()
        {
            _result["period"].Should().BeNull();
        }
    }

    // =======================================================================
    //  Fix 2: Empty collection items are omitted
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_Items_Become_Empty_After_Filtering : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject { ["streetAddress"] = "123 Main St", ["city"] = "Springfield" },
                },
            };

            // Collection rule with IncludeOnly but empty property set — all scalars excluded
            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_collection_when_all_items_are_empty()
        {
            _result["addresses"].Should().BeNull();
        }
    }

    // =======================================================================
    //  Fix 2: Empty nested objects within extensions are omitted
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Extension_Nested_Object_All_Members_Excluded : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_ext"] = new JsonObject
                {
                    ["sample"] = new JsonObject
                    {
                        ["nestedThing"] = new JsonObject { ["hiddenField"] = "secret" },
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [],
                        Objects:
                        [
                            new ObjectRule(
                                Name: "nestedThing",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [],
                                NestedObjects: null,
                                Collections: null,
                                Extensions: null
                            ),
                        ],
                        Collections: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_extension_when_nested_object_is_empty()
        {
            _result["_ext"].Should().BeNull();
        }
    }

    // =======================================================================
    //  ExcludeOnly on nested objects
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Object_With_ExcludeOnly : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["studentUniqueId"] = "STU001",
                ["birthData"] = new JsonObject
                {
                    ["birthCity"] = "New York",
                    ["birthStateAbbreviation"] = "NY",
                    ["birthDate"] = "2000-01-01",
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                objects:
                [
                    new ObjectRule(
                        Name: "birthData",
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("birthDate")],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("studentUniqueId"));
        }

        [Test]
        public void It_preserves_unlisted_nested_properties()
        {
            var birthData = _result["birthData"] as JsonObject;
            birthData!["birthCity"]?.GetValue<string>().Should().Be("New York");
            birthData["birthStateAbbreviation"]?.GetValue<string>().Should().Be("NY");
        }

        [Test]
        public void It_removes_listed_nested_property()
        {
            var birthData = _result["birthData"] as JsonObject;
            birthData!["birthDate"].Should().BeNull();
        }
    }

    // =======================================================================
    //  ExcludeOnly on collection member selection
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_With_ExcludeOnly_Member_Selection : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["streetAddress"] = "123 Main St",
                        ["city"] = "Springfield",
                        ["postalCode"] = "62701",
                    },
                },
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.ExcludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("postalCode")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_unlisted_collection_item_properties()
        {
            var address = (_result["addresses"] as JsonArray)![0] as JsonObject;
            address!["streetAddress"]?.GetValue<string>().Should().Be("123 Main St");
            address["city"]?.GetValue<string>().Should().Be("Springfield");
        }

        [Test]
        public void It_removes_listed_collection_item_property()
        {
            var address = (_result["addresses"] as JsonArray)![0] as JsonObject;
            address!["postalCode"].Should().BeNull();
        }
    }

    // =======================================================================
    //  Server-generated fields short-circuit per namespace contract
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Link_On_Reference_Under_IncludeOnly : ReadableProfileProjectorTests
    {
        private JsonObject _source = null!;
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            _source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["schoolReference"] = new JsonObject
                {
                    ["schoolId"] = 200,
                    ["link"] = new JsonObject { ["rel"] = "School", ["href"] = "/ed-fi/schools/200" },
                },
            };

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );

            var contentType = CreateContentType(MemberSelection.IncludeAll, objects: [schoolReferenceRule]);

            _result = _projector.Project(_source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_link_subtree_on_filtered_reference()
        {
            var reference = (_result["schoolReference"] as JsonObject)!;
            var link = reference["link"] as JsonObject;
            link.Should().NotBeNull();
            link!["rel"]!.GetValue<string>().Should().Be("School");
            link["href"]!.GetValue<string>().Should().Be("/ed-fi/schools/200");
        }

        [Test]
        public void It_preserves_link_via_deep_clone_not_alias()
        {
            var resultLink = (((_result["schoolReference"] as JsonObject)!)["link"] as JsonObject)!;
            var sourceLink = ((_source["schoolReference"] as JsonObject)!["link"] as JsonObject)!;

            resultLink["href"] = "/mutated";

            sourceLink["href"]!.GetValue<string>().Should().Be("/ed-fi/schools/200");
        }
    }

    // Root-scope `_etag` / `_lastModifiedDate` are preserved by the metadata block
    // at the top of ProjectRoot, not by TryPreserveServerGenerated. Kept as
    // regression coverage for the metadata-preservation contract.
    [TestFixture]
    [Parallelizable]
    public class Given_Root_Etag_And_LastModifiedDate_Under_IncludeOnly : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_etag"] = "\"42\"",
                ["_lastModifiedDate"] = "2026-05-11T00:00:00Z",
                ["nameOfInstitution"] = "Test School",
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_etag()
        {
            _result["_etag"]!.GetValue<string>().Should().Be("\"42\"");
        }

        [Test]
        public void It_preserves_last_modified_date()
        {
            _result["_lastModifiedDate"]!.GetValue<string>().Should().Be("2026-05-11T00:00:00Z");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Root_Link_Under_IncludeOnly : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["link"] = new JsonObject { ["rel"] = "Student", ["href"] = "/ed-fi/students/abc-123" },
                ["nameOfInstitution"] = "Test School",
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_root_link()
        {
            var link = _result["link"] as JsonObject;
            link.Should().NotBeNull();
            link!["rel"]!.GetValue<string>().Should().Be("Student");
            link["href"]!.GetValue<string>().Should().Be("/ed-fi/students/abc-123");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Illegal_ObjectRule_Named_Link : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        // Defensive: the validator would normally reject this profile. The projector
        // must still bypass rule dispatch for server-generated names and preserve
        // the link subtree intact.
        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["link"] = new JsonObject { ["rel"] = "Student", ["href"] = "/ed-fi/students/abc-123" },
            };

            var illegalLinkRule = new ObjectRule(
                Name: "link",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("rel")],
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );

            var contentType = CreateContentType(MemberSelection.IncludeAll, objects: [illegalLinkRule]);

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_link_rel_via_short_circuit_bypassing_rule_dispatch()
        {
            var link = _result["link"] as JsonObject;
            link.Should().NotBeNull();
            link!["rel"]!.GetValue<string>().Should().Be("Student");
        }

        [Test]
        public void It_preserves_link_href_despite_IncludeOnly_listing_only_rel()
        {
            var link = (_result["link"] as JsonObject)!;
            link["href"]!.GetValue<string>().Should().Be("/ed-fi/students/abc-123");
        }
    }

    // =======================================================================
    //  Enclosure-survival: server-generated fields do not, on their own,
    //  keep an enclosing nested object / collection item / extension object
    //  alive when every profile-addressable member has been filtered out.
    //  See design-docs/profiles.md §"Profile Namespace": server-generated
    //  fields pass through "whenever their enclosing object survives
    //  projection" — the projector does not decide whether to emit them.
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Nested_Object_With_Only_Link_After_Filtering : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Outer School",
                ["schoolReference"] = new JsonObject
                {
                    ["nameOfInstitution"] = "Filtered Out",
                    ["link"] = new JsonObject { ["rel"] = "School", ["href"] = "/ed-fi/schools/200" },
                },
            };

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.ExcludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("nameOfInstitution")],
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );

            var contentType = CreateContentType(MemberSelection.IncludeAll, objects: [schoolReferenceRule]);

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_enclosing_reference()
        {
            _result["schoolReference"].Should().BeNull();
        }

        [Test]
        public void It_still_emits_unrelated_root_content()
        {
            _result["nameOfInstitution"]?.GetValue<string>().Should().Be("Outer School");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Collection_Item_With_Only_Link_After_Filtering : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["addresses"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Home",
                        ["city"] = "Austin",
                        ["link"] = new JsonObject { ["rel"] = "Address", ["href"] = "/ed-fi/addresses/1" },
                    },
                    new JsonObject
                    {
                        ["addressTypeDescriptor"] = "uri://ed-fi.org/AddressTypeDescriptor#Mailing",
                        ["city"] = "Boston",
                        ["link"] = new JsonObject { ["rel"] = "Address", ["href"] = "/ed-fi/addresses/2" },
                    },
                },
            };

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.ExcludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("addressTypeDescriptor"), new PropertyRule("city")],
                NestedObjects: null,
                NestedCollections: null,
                Extensions: null,
                ItemFilter: null
            );

            var contentType = CreateContentType(MemberSelection.IncludeAll, collections: [addressesRule]);

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_collection_entirely()
        {
            _result["addresses"].Should().BeNull();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Extension_Object_With_Only_Link_After_Filtering : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["_ext"] = new JsonObject
                {
                    ["SampleExt"] = new JsonObject
                    {
                        ["customField"] = "filtered-out",
                        ["link"] = new JsonObject { ["rel"] = "SampleExt", ["href"] = "/ed-fi/sample-ext/1" },
                    },
                },
            };

            var sampleExtRule = new ExtensionRule(
                Name: "SampleExt",
                MemberSelection: MemberSelection.ExcludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("customField")],
                Objects: null,
                Collections: null
            );

            var contentType = CreateContentType(MemberSelection.IncludeAll, extensions: [sampleExtRule]);

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_link_only_extension_object()
        {
            var ext = _result["_ext"] as JsonObject;
            if (ext is not null)
            {
                ext["SampleExt"].Should().BeNull();
            }
        }
    }

    // =======================================================================
    //  Null property values in source documents
    // =======================================================================

    [TestFixture]
    [Parallelizable]
    public class Given_Null_Property_Values_In_Source : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = new JsonObject
            {
                ["id"] = "abc-123",
                ["schoolId"] = 100,
                ["nameOfInstitution"] = "Test School",
                ["webSite"] = null,
            };

            var contentType = CreateContentType(
                MemberSelection.IncludeOnly,
                properties: [new PropertyRule("nameOfInstitution"), new PropertyRule("webSite")]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_preserves_included_null_value()
        {
            var resultObj = _result as JsonObject;
            resultObj!.ContainsKey("webSite").Should().BeTrue();
            _result["webSite"].Should().BeNull();
        }

        [Test]
        public void It_preserves_included_non_null_value()
        {
            _result["nameOfInstitution"]?.GetValue<string>().Should().Be("Test School");
        }
    }

    // =======================================================================
    //  ExcludeOnly excludes the collections, objects and extensions it lists
    // =======================================================================

    private static CollectionRule Collection(
        string name,
        MemberSelection memberSelection,
        IReadOnlyList<PropertyRule>? properties = null,
        IReadOnlyList<ObjectRule>? nestedObjects = null,
        IReadOnlyList<CollectionRule>? nestedCollections = null,
        IReadOnlyList<ExtensionRule>? extensions = null
    ) =>
        new(
            Name: name,
            MemberSelection: memberSelection,
            LogicalSchema: null,
            Properties: properties,
            NestedObjects: nestedObjects,
            NestedCollections: nestedCollections,
            Extensions: extensions,
            ItemFilter: null
        );

    private static ObjectRule Object(
        string name,
        MemberSelection memberSelection,
        IReadOnlyList<PropertyRule>? properties = null,
        IReadOnlyList<ObjectRule>? nestedObjects = null,
        IReadOnlyList<CollectionRule>? collections = null
    ) =>
        new(
            Name: name,
            MemberSelection: memberSelection,
            LogicalSchema: null,
            Properties: properties,
            NestedObjects: nestedObjects,
            Collections: collections,
            Extensions: null
        );

    private static ExtensionRule Extension(
        string name,
        MemberSelection memberSelection,
        IReadOnlyList<PropertyRule>? properties = null,
        IReadOnlyList<ObjectRule>? objects = null,
        IReadOnlyList<CollectionRule>? collections = null
    ) =>
        new(
            Name: name,
            MemberSelection: memberSelection,
            LogicalSchema: null,
            Properties: properties,
            Objects: objects,
            Collections: collections
        );

    [TestFixture]
    [Parallelizable]
    public class Given_ExcludeOnly_Root_Listing_A_Collection_An_Object_And_An_Extension
        : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = JsonNode.Parse(
                """
                {
                  "id": "abc-123",
                  "schoolId": 100,
                  "nameOfInstitution": "Test School",
                  "webSite": "https://example.org",
                  "addresses": [ { "city": "Austin", "postalCode": "78701" } ],
                  "gradeLevels": [ { "gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#First" } ],
                  "contentStandard": { "title": "A", "version": "1" },
                  "otherObject": { "value": "kept" },
                  "_ext": {
                    "tpdm": { "postSecondaryInstitutionReference": { "postSecondaryInstitutionId": 1 } },
                    "sample": { "sampleField": "kept" }
                  }
                }
                """
            )!;

            // Each listed member's own rule includes it, and none of them should apply.
            var contentType = CreateContentType(
                MemberSelection.ExcludeOnly,
                properties: [new PropertyRule("webSite")],
                objects: [Object("contentStandard", MemberSelection.IncludeOnly, [new("title")])],
                collections: [Collection("addresses", MemberSelection.IncludeAll)],
                extensions: [Extension("tpdm", MemberSelection.IncludeAll)]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_leaves_out_the_listed_members_and_keeps_the_rest()
        {
            JsonNode expected = JsonNode.Parse(
                """
                {
                  "id": "abc-123",
                  "schoolId": 100,
                  "nameOfInstitution": "Test School",
                  "gradeLevels": [ { "gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#First" } ],
                  "otherObject": { "value": "kept" },
                  "_ext": { "sample": { "sampleField": "kept" } }
                }
                """
            )!;

            JsonNode.DeepEquals(_result, expected).Should().BeTrue($"got {_result.ToJsonString()}");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_ExcludeOnly_Root_Listing_The_Only_Extension : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = JsonNode.Parse(
                """
                { "id": "abc-123", "schoolId": 100, "_ext": { "tpdm": { "field": "value" } } }
                """
            )!;

            var contentType = CreateContentType(
                MemberSelection.ExcludeOnly,
                extensions: [Extension("tpdm", MemberSelection.ExcludeOnly, [new("other")])]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_omits_the_empty_ext_wrapper()
        {
            _result.AsObject().ContainsKey("_ext").Should().BeFalse();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_ExcludeOnly_Rules_Below_The_Root : ReadableProfileProjectorTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void SetUp()
        {
            var source = JsonNode.Parse(
                """
                {
                  "id": "abc-123",
                  "schoolId": 100,
                  "classPeriods": [
                    {
                      "name": "First",
                      "secret": "x",
                      "meetingTimes": [ { "startTime": "08:00" } ],
                      "period": { "value": "p" },
                      "_ext": { "sample": { "field": "x" } }
                    }
                  ],
                  "details": {
                    "value": "kept",
                    "inner": { "value": "x" },
                    "rows": [ { "value": "x" } ]
                  },
                  "_ext": {
                    "sample": {
                      "kept": "kept",
                      "things": [ { "value": "x" } ],
                      "thing": { "value": "x" }
                    }
                  }
                }
                """
            )!;

            // Visible parents under IncludeAll, each with an ExcludeOnly rule that lists children.
            var contentType = CreateContentType(
                MemberSelection.IncludeAll,
                objects:
                [
                    Object(
                        "details",
                        MemberSelection.ExcludeOnly,
                        nestedObjects: [Object("inner", MemberSelection.IncludeAll)],
                        collections: [Collection("rows", MemberSelection.IncludeAll)]
                    ),
                ],
                collections:
                [
                    Collection(
                        "classPeriods",
                        MemberSelection.ExcludeOnly,
                        properties: [new("secret")],
                        nestedObjects: [Object("period", MemberSelection.IncludeAll)],
                        nestedCollections: [Collection("meetingTimes", MemberSelection.IncludeAll)],
                        extensions: [Extension("sample", MemberSelection.IncludeAll)]
                    ),
                ],
                extensions:
                [
                    Extension(
                        "sample",
                        MemberSelection.ExcludeOnly,
                        objects: [Object("thing", MemberSelection.IncludeAll)],
                        collections: [Collection("things", MemberSelection.IncludeAll)]
                    ),
                ]
            );

            _result = _projector.Project(source, contentType, IdentityNames("schoolId"));
        }

        [Test]
        public void It_leaves_out_the_members_each_nested_rule_lists()
        {
            JsonNode expected = JsonNode.Parse(
                """
                {
                  "id": "abc-123",
                  "schoolId": 100,
                  "classPeriods": [ { "name": "First" } ],
                  "details": { "value": "kept" },
                  "_ext": { "sample": { "kept": "kept" } }
                }
                """
            )!;

            JsonNode.DeepEquals(_result, expected).Should().BeTrue($"got {_result.ToJsonString()}");
        }
    }
}
