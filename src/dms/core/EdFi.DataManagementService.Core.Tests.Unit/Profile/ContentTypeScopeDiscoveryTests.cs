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
}
