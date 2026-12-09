// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

public abstract class ContentTypeScopeDiscoveryTests
{
    private static readonly JsonNode _schema = JsonNode.Parse(
        """
        {
          "type": "object",
          "properties": {
            "webSite": { "type": "string" },
            "nameOfInstitution": { "type": "string" },
            "gradeLevels": {
              "type": "array",
              "items": { "type": "object", "properties": { "gradeLevelDescriptor": { "type": "string" } } }
            },
            "contentStandard": {
              "type": "object",
              "properties": {
                "title": { "type": "string" },
                "authors": {
                  "type": "array",
                  "items": { "type": "object", "properties": { "author": { "type": "string" } } }
                }
              }
            },
            "_ext": {
              "type": "object",
              "properties": {
                "sample": { "type": "object", "properties": { "isExemplary": { "type": "boolean" } } }
              }
            }
          }
        }
        """
    )!;

    private static ObjectRule Object(string name, IReadOnlyList<CollectionRule>? collections = null) =>
        new(name, MemberSelection.IncludeAll, null, null, null, collections, null);

    private static CollectionRule Collection(string name, IReadOnlyList<ObjectRule>? objects = null) =>
        new(name, MemberSelection.IncludeAll, null, null, objects, null, null, null);

    private static ExtensionRule Extension(string name) =>
        new(name, MemberSelection.IncludeAll, null, null, null, null);

    [TestFixture]
    public class Given_Rules_That_Name_Members_Of_Their_Own_Kind : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [Object("contentStandard", [Collection("authors")])],
                [Collection("gradeLevels")],
                [Extension("sample")]
            );

            _discovered = ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                contentType,
                new HashSet<string> { "$", "$.gradeLevels[*]" },
                _schema
            );
        }

        [Test]
        public void It_discovers_each_scope_the_schema_declares_except_the_known_ones()
        {
            _discovered
                .Should()
                .BeEquivalentTo([
                    ("$.contentStandard", ScopeKind.NonCollection),
                    ("$.contentStandard.authors[*]", ScopeKind.Collection),
                    ("$._ext.sample", ScopeKind.NonCollection),
                ]);
        }
    }

    [TestFixture]
    public class Given_Rules_That_Name_Members_Of_Another_Kind : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            // The Object elements name the webSite scalar and the gradeLevels array, and the
            // Collection elements name the nameOfInstitution scalar and the contentStandard object.
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [Object("webSite"), Object("gradeLevels", [Collection("nested")])],
                [Collection("nameOfInstitution"), Collection("contentStandard", [Object("inner")])],
                []
            );

            _discovered = ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                contentType,
                new HashSet<string> { "$", "$.gradeLevels[*]" },
                _schema
            );
        }

        [Test]
        public void It_discovers_no_scope_for_them_or_the_rules_below_them()
        {
            _discovered.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_Rules_That_Name_Members_The_Schema_Does_Not_Declare : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [Object("missingObject", [Collection("nested")])],
                [Collection("missingCollection")],
                [Extension("missing")]
            );

            _discovered = ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                contentType,
                new HashSet<string> { "$", "$.gradeLevels[*]" },
                _schema
            );
        }

        [Test]
        public void It_discovers_their_scopes_and_the_scopes_below_them()
        {
            _discovered
                .Should()
                .BeEquivalentTo([
                    ("$.missingObject", ScopeKind.NonCollection),
                    ("$.missingObject.nested[*]", ScopeKind.Collection),
                    ("$.missingCollection[*]", ScopeKind.Collection),
                    ("$._ext.missing", ScopeKind.NonCollection),
                ]);
        }
    }

    [TestFixture]
    public class Given_A_Schema_That_Omits_The_Type_Of_Its_Objects_And_Arrays : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            JsonNode untypedSchema = JsonNode.Parse(
                """
                {
                  "type": "object",
                  "properties": {
                    "requiredAssessments": {
                      "items": {
                        "properties": {
                          "performanceLevel": { "properties": { "minimumScore": { "type": "string" } } }
                        }
                      }
                    }
                  }
                }
                """
            )!;
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [Collection("requiredAssessments", [Object("performanceLevel")])],
                []
            );

            _discovered = ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                contentType,
                new HashSet<string> { "$", "$.requiredAssessments[*]" },
                untypedSchema
            );
        }

        [Test]
        public void It_classifies_them_by_their_items_and_properties()
        {
            _discovered
                .Should()
                .BeEquivalentTo([("$.requiredAssessments[*].performanceLevel", ScopeKind.NonCollection)]);
        }
    }

    /// <summary>
    /// The table-backed scopes of a resource whose collections sit inside objects that have no
    /// table: contentStandard, the nested outer.inner, detail inside a parents item, and
    /// extObject inside the sample extension. The mirrored extension collection sits inside a
    /// table-backed aligned extension scope, whose parents collection has no table, and so does
    /// a second extObject inside that aligned scope.
    /// </summary>
    private static readonly HashSet<string> _tableScopesWithCollectionsInsideObjects =
    [
        "$",
        "$.contentStandard.authors[*]",
        "$.outer.inner.items[*]",
        "$.parents[*]",
        "$.parents[*].detail.children[*]",
        "$._ext.sample",
        "$._ext.sample.extObject.things[*]",
        "$._ext.sample.parents[*]._ext.sample",
        "$._ext.sample.parents[*]._ext.sample.extItems[*]",
        "$._ext.sample.parents[*]._ext.sample.extObject.extItems[*]",
    ];

    private static IReadOnlyList<(string JsonScope, ScopeKind Kind)> DiscoverAroundCollections(
        ContentTypeDefinition contentType,
        IReadOnlyList<string>? resourceIdentityJsonPaths = null
    ) =>
        ContentTypeScopeDiscovery.DiscoverInlinedScopes(
            contentType,
            _tableScopesWithCollectionsInsideObjects,
            _schema,
            resourceIdentityJsonPaths
        );

    [TestFixture(MemberSelection.ExcludeOnly)]
    [TestFixture(MemberSelection.IncludeAll)]
    public class Given_Collections_Inside_Objects_That_No_Rule_Names(MemberSelection rootMemberSelection)
        : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundCollections(
                new ContentTypeDefinition(rootMemberSelection, [], [], [], [])
            );
        }

        [Test]
        public void It_discovers_each_object_that_holds_a_collection_outermost_first()
        {
            _discovered
                .Should()
                .Equal(
                    ("$._ext.sample.extObject", ScopeKind.NonCollection),
                    ("$._ext.sample.parents[*]._ext.sample.extObject", ScopeKind.NonCollection),
                    ("$.contentStandard", ScopeKind.NonCollection),
                    ("$.outer", ScopeKind.NonCollection),
                    ("$.outer.inner", ScopeKind.NonCollection),
                    ("$.parents[*].detail", ScopeKind.NonCollection)
                );
        }
    }

    [TestFixture]
    public class Given_An_IncludeOnly_Rule_That_Names_None_Of_The_Objects : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundCollections(
                new ContentTypeDefinition(
                    MemberSelection.IncludeOnly,
                    [new PropertyRule("webSite")],
                    [],
                    [],
                    []
                )
            );
        }

        [Test]
        public void It_discovers_none_of_the_hidden_objects()
        {
            _discovered.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_An_ExcludeOnly_Rule_That_Lists_A_Property_Named_Like_An_Object
        : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundCollections(
                new ContentTypeDefinition(
                    MemberSelection.ExcludeOnly,
                    [new PropertyRule("contentStandard"), new PropertyRule("outer")],
                    [],
                    [],
                    []
                )
            );
        }

        [Test]
        public void It_leaves_out_the_excluded_objects_and_the_objects_inside_them()
        {
            _discovered
                .Should()
                .Equal(
                    ("$._ext.sample.extObject", ScopeKind.NonCollection),
                    ("$._ext.sample.parents[*]._ext.sample.extObject", ScopeKind.NonCollection),
                    ("$.parents[*].detail", ScopeKind.NonCollection)
                );
        }
    }

    [TestFixture]
    public class Given_A_Named_Object_Whose_IncludeOnly_Rule_Hides_The_Object_Inside_It
        : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundCollections(
                new ContentTypeDefinition(
                    MemberSelection.IncludeAll,
                    [],
                    [new ObjectRule("outer", MemberSelection.IncludeOnly, null, [], null, null, null)],
                    [],
                    []
                )
            );
        }

        [Test]
        public void It_discovers_the_named_object_but_not_the_hidden_one_inside_it()
        {
            _discovered.Should().Contain(("$.outer", ScopeKind.NonCollection));
            _discovered.Should().NotContain(scope => scope.JsonScope == "$.outer.inner");
        }
    }

    [TestFixture(true)]
    [TestFixture(false)]
    public class Given_An_ExcludeOnly_Rule_That_Lists_An_Object_Around_An_Unnamed_Object(
        bool listedObjectCarriesIdentity
    ) : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundCollections(
                new ContentTypeDefinition(
                    MemberSelection.ExcludeOnly,
                    [],
                    [new ObjectRule("outer", MemberSelection.IncludeAll, null, null, null, null, null)],
                    [],
                    []
                ),
                listedObjectCarriesIdentity ? ["$.outer.identityCode"] : null
            );
        }

        [Test]
        public void It_discovers_the_unnamed_object_only_when_the_listed_object_carries_identity()
        {
            _discovered.Should().Contain(("$.outer", ScopeKind.NonCollection));
            _discovered
                .Any(scope => scope.JsonScope == "$.outer.inner")
                .Should()
                .Be(listedObjectCarriesIdentity);
        }
    }

    /// <summary>
    /// The table-backed scopes of collections inside extensions of box, an object that has no
    /// table, on the root and inside a parents item. Each extension holds detail, an object that
    /// has no table, which holds the rows.
    /// </summary>
    private static readonly HashSet<string> _tableScopesWithExtensionsInsideObjects =
    [
        "$",
        "$.box._ext.sample",
        "$.box._ext.sample.detail.rows[*]",
        "$.parents[*]",
        "$.parents[*].box._ext.sample",
        "$.parents[*].box._ext.sample.detail.rows[*]",
    ];

    private static IReadOnlyList<(string JsonScope, ScopeKind Kind)> DiscoverAroundExtensions(
        ContentTypeDefinition contentType
    ) =>
        ContentTypeScopeDiscovery.DiscoverInlinedScopes(
            contentType,
            _tableScopesWithExtensionsInsideObjects,
            _schema
        );

    [TestFixture(MemberSelection.ExcludeOnly)]
    [TestFixture(MemberSelection.IncludeAll)]
    public class Given_Collections_Inside_Extensions_Of_Objects_That_No_Rule_Names(
        MemberSelection rootMemberSelection
    ) : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundExtensions(
                new ContentTypeDefinition(rootMemberSelection, [], [], [], [])
            );
        }

        [Test]
        public void It_discovers_the_objects_around_each_extension_outermost_first()
        {
            _discovered
                .Should()
                .Equal(
                    ("$.box", ScopeKind.NonCollection),
                    ("$.box._ext.sample.detail", ScopeKind.NonCollection),
                    ("$.parents[*].box", ScopeKind.NonCollection),
                    ("$.parents[*].box._ext.sample.detail", ScopeKind.NonCollection)
                );
        }
    }

    [TestFixture]
    public class Given_An_ExcludeOnly_Rule_That_Lists_A_Property_Named_Like_The_Object_Around_An_Extension
        : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundExtensions(
                new ContentTypeDefinition(MemberSelection.ExcludeOnly, [new PropertyRule("box")], [], [], [])
            );
        }

        [Test]
        public void It_leaves_out_the_excluded_object_and_the_object_inside_its_extension()
        {
            _discovered
                .Should()
                .Equal(
                    ("$.parents[*].box", ScopeKind.NonCollection),
                    ("$.parents[*].box._ext.sample.detail", ScopeKind.NonCollection)
                );
        }
    }

    [TestFixture]
    public class Given_An_IncludeOnly_Rule_That_Names_None_Of_The_Objects_Around_Extensions
        : ContentTypeScopeDiscoveryTests
    {
        private IReadOnlyList<(string JsonScope, ScopeKind Kind)> _discovered = null!;

        [SetUp]
        public void Setup()
        {
            _discovered = DiscoverAroundExtensions(
                new ContentTypeDefinition(
                    MemberSelection.IncludeOnly,
                    [new PropertyRule("webSite")],
                    [],
                    [],
                    []
                )
            );
        }

        [Test]
        public void It_discovers_none_of_the_hidden_objects()
        {
            _discovered.Should().BeEmpty();
        }
    }
}
