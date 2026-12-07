// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.OpenApi;

public partial class ProfileOpenApiSpecificationFilterTests
{
    /// <summary>
    /// A specification with a core Contact and a Homograph extension project Contact, each on the
    /// paths of its own project.
    /// </summary>
    private static readonly string _sameNamedContactsOpenApiSpec = """
        {
          "openapi": "3.0.0",
          "info": { "title": "Ed-Fi Resources API", "version": "1.0.0" },
          "servers": [],
          "tags": [{ "name": "contacts", "description": "Contact resources" }],
          "paths": {
            "/ed-fi/contacts": {
              "get": {
                "tags": ["contacts"],
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": { "type": "array", "items": { "$ref": "#/components/schemas/EdFi_Contact" } }
                      }
                    }
                  }
                }
              },
              "post": {
                "tags": ["contacts"],
                "requestBody": {
                  "content": {
                    "application/json": { "schema": { "$ref": "#/components/schemas/EdFi_Contact" } }
                  }
                },
                "responses": { "201": { "description": "Created" } }
              }
            },
            "/homograph/contacts": {
              "get": {
                "tags": ["contacts"],
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": { "type": "array", "items": { "$ref": "#/components/schemas/Homograph_Contact" } }
                      }
                    }
                  }
                }
              },
              "post": {
                "tags": ["contacts"],
                "requestBody": {
                  "content": {
                    "application/json": { "schema": { "$ref": "#/components/schemas/Homograph_Contact" } }
                  }
                },
                "responses": { "201": { "description": "Created" } }
              }
            }
          },
          "components": {
            "schemas": {
              "EdFi_Contact": {
                "type": "object",
                "required": ["contactUniqueId", "firstName", "lastSurname"],
                "properties": {
                  "id": { "type": "string" },
                  "contactUniqueId": { "type": "string" },
                  "firstName": { "type": "string" },
                  "lastSurname": { "type": "string" }
                }
              },
              "Homograph_Contact": {
                "type": "object",
                "required": ["firstName", "lastSurname"],
                "properties": {
                  "id": { "type": "string" },
                  "firstName": { "type": "string" },
                  "lastSurname": { "type": "string" },
                  "nickname": { "type": "string" }
                }
              }
            }
          }
        }
        """;

    private static readonly ProfileResourceProject _edFiProject = new("Ed-Fi", "ed-fi");
    private static readonly ProfileResourceProject _homographProject = new("Homograph", "homograph");

    private static ContentTypeDefinition Rules(
        MemberSelection memberSelection,
        params string[] propertyNames
    ) => new(memberSelection, [.. propertyNames.Select(name => new PropertyRule(name))], [], [], []);

    private static JsonObject SchemaProperties(JsonNode specification, string schemaName) =>
        specification["components"]!["schemas"]![schemaName]!["properties"]!.AsObject();

    [TestFixture]
    public class Given_A_Profile_With_Rules_For_Same_Named_Resources_Of_Two_Projects
        : ProfileOpenApiSpecificationFilterTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void Setup()
        {
            // The core Contact is read-only and shows only firstName; the Homograph Contact is
            // readable and writable and hides firstName.
            var profile = new ProfileDefinition(
                "Contact-Names",
                [
                    new ResourceProfile(
                        "Contact",
                        null,
                        Rules(MemberSelection.IncludeOnly, "firstName"),
                        null,
                        _edFiProject
                    ),
                    new ResourceProfile(
                        "Contact",
                        "Homograph",
                        Rules(MemberSelection.ExcludeOnly, "firstName"),
                        Rules(MemberSelection.ExcludeOnly, "firstName"),
                        _homographProject
                    ),
                ]
            );

            _result = CreateFilter()
                .CreateProfileSpecification(JsonNode.Parse(_sameNamedContactsOpenApiSpec)!, profile);
        }

        [Test]
        public void It_keeps_the_paths_of_both_projects()
        {
            _result["paths"]!.AsObject().Should().ContainKeys("/ed-fi/contacts", "/homograph/contacts");
        }

        [Test]
        public void It_keeps_the_operations_each_project_rule_allows()
        {
            JsonObject edFiPath = _result["paths"]!["/ed-fi/contacts"]!.AsObject();
            JsonObject homographPath = _result["paths"]!["/homograph/contacts"]!.AsObject();

            edFiPath.Should().ContainKey("get");
            edFiPath.Should().NotContainKey("post", "the core rule has no write content type");
            homographPath.Should().ContainKeys("get", "post");
        }

        [Test]
        public void It_shows_the_core_contact_through_the_core_rule()
        {
            JsonObject properties = SchemaProperties(_result, "EdFi_Contact_readable");

            properties.Should().ContainKeys("id", "contactUniqueId", "firstName");
            properties.Should().NotContainKey("lastSurname");
        }

        [Test]
        public void It_shows_the_extension_contact_through_the_extension_rule()
        {
            JsonObject readable = SchemaProperties(_result, "Homograph_Contact_readable");
            JsonObject writable = SchemaProperties(_result, "Homograph_Contact_writable");

            readable.Should().ContainKeys("id", "lastSurname", "nickname");
            readable.Should().NotContainKey("firstName");
            writable.Should().ContainKeys("lastSurname", "nickname");
            writable.Should().NotContainKey("firstName");
        }
    }

    [TestFixture]
    public class Given_A_Profile_With_Rules_For_Only_The_Extension_Project_Resource
        : ProfileOpenApiSpecificationFilterTests
    {
        private JsonNode _result = null!;

        [SetUp]
        public void Setup()
        {
            var profile = new ProfileDefinition(
                "Homograph-Contact",
                [
                    new ResourceProfile(
                        "Contact",
                        "Homograph",
                        Rules(MemberSelection.IncludeAll),
                        Rules(MemberSelection.IncludeAll),
                        _homographProject
                    ),
                ]
            );

            _result = CreateFilter()
                .CreateProfileSpecification(JsonNode.Parse(_sameNamedContactsOpenApiSpec)!, profile);
        }

        [Test]
        public void It_keeps_only_the_paths_of_the_project_the_rule_is_bound_to()
        {
            JsonObject paths = _result["paths"]!.AsObject();

            paths.Should().ContainKey("/homograph/contacts");
            paths.Should().NotContainKey("/ed-fi/contacts");
        }

        [Test]
        public void It_leaves_out_the_schema_of_the_other_project_resource()
        {
            JsonObject schemas = _result["components"]!["schemas"]!.AsObject();

            schemas.Should().ContainKey("Homograph_Contact_readable");
            schemas
                .Select(schema => schema.Key)
                .Should()
                .NotContain(name => name.StartsWith("EdFi_Contact", StringComparison.Ordinal));
        }
    }
}
