// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.OpenApi;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.OpenApi;

public partial class ProfileOpenApiSpecificationFilterTests
{
    /// <summary>
    /// A specification with a core Contact and a Homograph extension project Contact, each on the
    /// paths of its own project. Only the Homograph Contact has the nameReference and
    /// schoolYearTypeReference reference objects.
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
                  "nickname": { "type": "string" },
                  "nameReference": { "$ref": "#/components/schemas/Homograph_Name_Reference" },
                  "schoolYearTypeReference": { "$ref": "#/components/schemas/EdFi_SchoolYearType_Reference" }
                }
              },
              "Homograph_Name_Reference": {
                "type": "object",
                "properties": { "firstName": { "type": "string" }, "lastSurname": { "type": "string" } }
              },
              "EdFi_SchoolYearType_Reference": {
                "type": "object",
                "properties": { "schoolYear": { "type": "integer" } }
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

    /// <summary>
    /// The core Contact is identified by contactUniqueId and the Homograph Contact by its
    /// nameReference, as the production collector reads them from an ApiSchema of both projects.
    /// The Homograph rule's Object elements list nameReference and the non-identity
    /// schoolYearTypeReference, so its schemas remove schoolYearTypeReference only when the filter
    /// has the Homograph Contact's identity, and keep nameReference only when that identity is not
    /// the core Contact's.
    /// </summary>
    [TestFixture]
    public class Given_A_Profile_With_Rules_For_Same_Named_Resources_Of_Two_Projects
        : ProfileOpenApiSpecificationFilterTests
    {
        private const string NameReference = "nameReference";
        private const string SchoolYearTypeReference = "schoolYearTypeReference";

        private IReadOnlyDictionary<
            (string ProjectEndpointName, string ResourceName),
            IReadOnlySet<string>
        > _identityMembers = null!;
        private JsonNode _result = null!;

        [SetUp]
        public void Setup()
        {
            _identityMembers = ProfileOpenApiSpecificationFilter.CollectResourceIdentityMembers(
                new ApiSchemaBuilder()
                    .WithStartProject("Ed-Fi", "5.2.0")
                    .WithStartResource("Contact")
                    .WithIdentityJsonPaths(["$.contactUniqueId"])
                    .WithEndResource()
                    .WithEndProject()
                    .WithStartProject("Homograph", "1.0.0")
                    .WithStartResource("Contact")
                    .WithIdentityJsonPaths(["$.nameReference.firstName", "$.nameReference.lastSurname"])
                    .WithEndResource()
                    .WithEndProject()
                    .AsApiSchemaNodes(),
                NullLogger.Instance
            );

            // The core Contact is read-only and shows only firstName; the Homograph Contact is
            // readable and writable, hides firstName, and lists both of its references.
            ContentTypeDefinition homographRules = new(
                MemberSelection.ExcludeOnly,
                [new PropertyRule("firstName")],
                [
                    new ObjectRule(NameReference, MemberSelection.IncludeAll, null, null, null, null, null),
                    new ObjectRule(
                        SchoolYearTypeReference,
                        MemberSelection.IncludeAll,
                        null,
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                [],
                []
            );
            var profile = new ProfileDefinition(
                "Contact-Names",
                [
                    new ResourceProfile(
                        "Contact",
                        null,
                        Rules(MemberSelection.IncludeOnly, "firstName"),
                        null
                    )
                    {
                        Project = _edFiProject,
                    },
                    new ResourceProfile("Contact", "Homograph", homographRules, homographRules)
                    {
                        Project = _homographProject,
                    },
                ]
            );

            _result = CreateFilter()
                .CreateProfileSpecificationByProjectResource(
                    JsonNode.Parse(_sameNamedContactsOpenApiSpec)!,
                    profile,
                    _identityMembers
                );
        }

        [Test]
        public void It_reads_the_identity_of_each_project_contact()
        {
            _identityMembers[("ed-fi", "contact")].Should().BeEquivalentTo("contactUniqueId");
            _identityMembers[("homograph", "contact")].Should().BeEquivalentTo(NameReference);
        }

        [Test]
        public void It_removes_the_extension_reference_outside_its_identity()
        {
            SchemaProperties(_result, "Homograph_Contact_readable")
                .Should()
                .NotContainKey(SchoolYearTypeReference);
            SchemaProperties(_result, "Homograph_Contact_writable")
                .Should()
                .NotContainKey(SchoolYearTypeReference);
        }

        [Test]
        public void It_keeps_the_extension_reference_in_its_identity()
        {
            SchemaProperties(_result, "Homograph_Contact_readable").Should().ContainKey(NameReference);
            SchemaProperties(_result, "Homograph_Contact_writable").Should().ContainKey(NameReference);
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

    /// <summary>
    /// A readable core Contact rule and a write-only Homograph Contact rule. The filter removes the
    /// Homograph GET operations, which it also reads each path's resource from, so the Homograph POST
    /// and PUT must still be rewritten to the profile's writable media type and schema.
    /// </summary>
    [TestFixture]
    public class Given_A_Readable_Core_Resource_And_A_Write_Only_Extension_Resource_Of_The_Same_Name
        : ProfileOpenApiSpecificationFilterTests
    {
        private const string WritableMediaType = "application/vnd.ed-fi.contact.contact-split.writable+json";

        private JsonNode _result = null!;

        [SetUp]
        public void Setup()
        {
            JsonNode specification = JsonNode.Parse(_sameNamedContactsOpenApiSpec)!;
            specification["paths"]!["/homograph/contacts/{id}"] = JsonNode.Parse(
                """
                {
                  "get": {
                    "tags": ["contacts"],
                    "responses": {
                      "200": {
                        "content": {
                          "application/json": { "schema": { "$ref": "#/components/schemas/Homograph_Contact" } }
                        }
                      }
                    }
                  },
                  "put": {
                    "tags": ["contacts"],
                    "requestBody": {
                      "content": {
                        "application/json": { "schema": { "$ref": "#/components/schemas/Homograph_Contact" } }
                      }
                    },
                    "responses": { "204": { "description": "Updated" } }
                  }
                }
                """
            );

            var profile = new ProfileDefinition(
                "Contact-Split",
                [
                    new ResourceProfile(
                        "Contact",
                        null,
                        Rules(MemberSelection.IncludeOnly, "firstName"),
                        null
                    )
                    {
                        Project = _edFiProject,
                    },
                    new ResourceProfile(
                        "Contact",
                        "Homograph",
                        null,
                        Rules(MemberSelection.IncludeOnly, "lastSurname")
                    )
                    {
                        Project = _homographProject,
                    },
                ]
            );

            _result = CreateFilter().CreateProfileSpecification(specification, profile);
        }

        [TestCase("/homograph/contacts", "post")]
        [TestCase("/homograph/contacts/{id}", "put")]
        public void It_advertises_the_writable_media_type_and_schema_on_each_write_route(
            string path,
            string method
        )
        {
            JsonObject operations = _result["paths"]![path]!.AsObject();
            JsonObject requestContent = operations[method]!["requestBody"]!["content"]!.AsObject();

            operations.Should().NotContainKey("get", "the Homograph rule has no read content type");
            requestContent.Should().NotContainKey("application/json");
            string? schemaReference = requestContent[WritableMediaType]
                ?["schema"]?["$ref"]?.GetValue<string>();
            schemaReference.Should().Be("#/components/schemas/Homograph_Contact_writable");
        }

        [Test]
        public void It_filters_the_writable_schema_by_the_extension_rule()
        {
            JsonObject writable = SchemaProperties(_result, "Homograph_Contact_writable");

            writable.Should().ContainKey("lastSurname");
            writable.Should().NotContainKeys("firstName", "nickname");
        }

        [Test]
        public void It_still_shows_the_core_contact_through_the_core_rule()
        {
            _result["paths"]!["/ed-fi/contacts"]!["get"]!["responses"]!["200"]!["content"]!
                .AsObject()
                .Should()
                .ContainKey("application/vnd.ed-fi.contact.contact-split.readable+json");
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
                        Rules(MemberSelection.IncludeAll)
                    )
                    {
                        Project = _homographProject,
                    },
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
