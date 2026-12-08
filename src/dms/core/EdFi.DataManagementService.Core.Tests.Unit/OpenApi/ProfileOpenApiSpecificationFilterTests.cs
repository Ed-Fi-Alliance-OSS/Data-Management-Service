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

[TestFixture]
public partial class ProfileOpenApiSpecificationFilterTests
{
    private static readonly string _baseOpenApiSpec = """
        {
          "openapi": "3.0.0",
          "info": {
            "title": "Ed-Fi Resources API",
            "version": "1.0.0"
          },
          "servers": [],
          "tags": [
            { "name": "students", "description": "Student resources" },
            { "name": "schools", "description": "School resources" },
            { "name": "staff", "description": "Staff resources" }
          ],
          "paths": {
            "/ed-fi/students": {
              "get": {
                "tags": ["students"],
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": { "$ref": "#/components/schemas/EdFi_Student" }
                      }
                    }
                  }
                }
              },
              "post": {
                "tags": ["students"],
                "requestBody": {
                  "content": {
                    "application/json": {
                      "schema": { "$ref": "#/components/schemas/EdFi_Student" }
                    }
                  }
                },
                "responses": {
                  "201": { "description": "Created" }
                }
              }
            },
            "/ed-fi/students/{id}": {
              "get": {
                "tags": ["students"],
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": { "$ref": "#/components/schemas/EdFi_Student" }
                      }
                    }
                  }
                }
              },
              "put": {
                "tags": ["students"],
                "requestBody": {
                  "content": {
                    "application/json": {
                      "schema": { "$ref": "#/components/schemas/EdFi_Student" }
                    }
                  }
                },
                "responses": {
                  "204": { "description": "Updated" }
                }
              },
              "delete": {
                "tags": ["students"],
                "responses": {
                  "204": { "description": "Deleted" }
                }
              }
            },
            "/ed-fi/schools": {
              "get": {
                "tags": ["schools"],
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": { "$ref": "#/components/schemas/EdFi_School" }
                      }
                    }
                  }
                }
              },
              "post": {
                "tags": ["schools"],
                "requestBody": {
                  "content": {
                    "application/json": {
                      "schema": { "$ref": "#/components/schemas/EdFi_School" }
                    }
                  }
                },
                "responses": {
                  "201": { "description": "Created" }
                }
              }
            }
          },
          "components": {
            "schemas": {
              "EdFi_Student": {
                "type": "object",
                "required": ["studentUniqueId", "firstName", "lastName", "birthDate"],
                "properties": {
                  "id": { "type": "string" },
                  "studentUniqueId": { "type": "string" },
                  "firstName": { "type": "string" },
                  "lastName": { "type": "string" },
                  "birthDate": { "type": "string", "format": "date" },
                  "middleName": { "type": "string" },
                  "addresses": { "type": "array" },
                  "_etag": { "type": "string" },
                  "_lastModifiedDate": { "type": "string", "format": "date-time" },
                  "link": { "type": "object" }
                }
              },
              "EdFi_School": {
                "type": "object",
                "required": ["schoolId", "nameOfInstitution"],
                "properties": {
                  "id": { "type": "string" },
                  "schoolId": { "type": "integer" },
                  "nameOfInstitution": { "type": "string" },
                  "webSite": { "type": "string" },
                  "_etag": { "type": "string" },
                  "_lastModifiedDate": { "type": "string", "format": "date-time" }
                }
              }
            }
          }
        }
        """;

    private static ProfileOpenApiSpecificationFilter CreateFilter()
    {
        return new ProfileOpenApiSpecificationFilter(NullLogger.Instance);
    }

    private static JsonNode GetBaseSpec()
    {
        return JsonNode.Parse(_baseOpenApiSpec)!;
    }

    private static JsonNode GetBaseSpecWithChangeQueryPaths()
    {
        JsonNode specification = GetBaseSpec();
        JsonObject paths = specification["paths"]!.AsObject();
        JsonObject schemas = specification["components"]!["schemas"]!.AsObject();

        paths["/ed-fi/students"]!["get"]!.AsObject()["parameters"] = new JsonArray(
            QueryParameter("minChangeVersion"),
            QueryParameter("maxChangeVersion")
        );
        paths["/ed-fi/students/deletes"] = ChangeQueryPath("students", "EdFi_DeletedResource");
        paths["/ed-fi/students/keyChanges"] = ChangeQueryPath("students", "EdFi_StudentKeyChange");
        paths["/ed-fi/schools/keyChanges"] = ChangeQueryPath("schools", "EdFi_StudentKeyChange");
        paths["/availableChangeVersions"] = StandaloneChangeQueriesPath();

        schemas["EdFi_DeletedResource"] = SchemaWithProperties("id", "changeVersion", "notInProfile");
        schemas["EdFi_StudentKeyChange"] = StudentKeyChangeSchema();
        schemas["EdFi_AvailableChangeVersions"] = SchemaWithProperties("newestChangeVersion");

        return specification;
    }

    /// <summary>
    /// The base specification plus the cursor-paging metadata OpenAPI assembly publishes: cursor
    /// parameter components, cursor parameter references on each collection GET, a shared partitionTokens
    /// schema, and a generated partitions path per collection. Schools has no profile coverage in these
    /// fixtures, so its partitions path proves the unprofiled case.
    /// </summary>
    private static JsonNode GetBaseSpecWithPartitionPaths()
    {
        JsonNode specification = GetBaseSpec();
        JsonObject paths = specification["paths"]!.AsObject();
        JsonObject components = specification["components"]!.AsObject();

        components["parameters"] = new JsonObject
        {
            ["limit"] = ComponentParameter("limit", "integer"),
            ["numberOfPartitions"] = ComponentParameter("number", "integer"),
            ["pageSize"] = ComponentParameter("pageSize", "integer"),
            ["pageToken"] = ComponentParameter("pageToken", "string"),
        };

        components["schemas"]!.AsObject()["partitionTokens"] = SchemaWithProperties("partitionTokens");

        foreach (
            (string collectionPath, string tagName) in new[]
            {
                ("/ed-fi/students", "students"),
                ("/ed-fi/schools", "schools"),
            }
        )
        {
            paths[collectionPath]!["get"]!.AsObject()["parameters"] = new JsonArray(
                ParameterReference("limit"),
                ParameterReference("pageToken"),
                ParameterReference("pageSize")
            );
            paths[$"{collectionPath}/partitions"] = PartitionPath(tagName);
        }

        return specification;
    }

    private static JsonObject ComponentParameter(string parameterName, string type)
    {
        return new JsonObject
        {
            ["description"] = $"{parameterName} description",
            ["in"] = "query",
            ["name"] = parameterName,
            ["schema"] = new JsonObject { ["type"] = type },
        };
    }

    private static JsonObject ParameterReference(string componentName)
    {
        return new JsonObject { ["$ref"] = $"#/components/parameters/{componentName}" };
    }

    /// <summary>
    /// A generated partitions operation, shaped as the augmenter writes it: the partition count parameter,
    /// and a 200 response referencing the shared unsuffixed partitionTokens schema directly.
    /// </summary>
    private static JsonObject PartitionPath(string tagName)
    {
        return new JsonObject
        {
            ["get"] = new JsonObject
            {
                ["operationId"] = $"get{tagName}Partitions",
                ["parameters"] = new JsonArray(ParameterReference("numberOfPartitions")),
                ["responses"] = new JsonObject
                {
                    ["200"] = new JsonObject
                    {
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject
                                {
                                    ["$ref"] = "#/components/schemas/partitionTokens",
                                },
                            },
                        },
                        ["description"] = "The requested page tokens were successfully retrieved.",
                    },
                },
                ["tags"] = new JsonArray(tagName),
            },
        };
    }

    private static JsonObject QueryParameter(string parameterName)
    {
        return new JsonObject
        {
            ["name"] = parameterName,
            ["in"] = "query",
            ["schema"] = new JsonObject { ["type"] = "integer", ["format"] = "int64" },
        };
    }

    private static JsonObject ChangeQueryPath(string tagName, string responseSchemaName)
    {
        return new JsonObject
        {
            ["get"] = new JsonObject
            {
                ["tags"] = new JsonArray(tagName),
                ["parameters"] = new JsonArray(
                    QueryParameter("minChangeVersion"),
                    QueryParameter("maxChangeVersion"),
                    QueryParameter("offset"),
                    QueryParameter("limit"),
                    QueryParameter("totalCount")
                ),
                ["responses"] = new JsonObject
                {
                    ["200"] = new JsonObject
                    {
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject
                                {
                                    ["type"] = "array",
                                    ["items"] = new JsonObject
                                    {
                                        ["$ref"] = $"#/components/schemas/{responseSchemaName}",
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private static JsonObject StandaloneChangeQueriesPath()
    {
        return new JsonObject
        {
            ["get"] = new JsonObject
            {
                ["tags"] = new JsonArray("changeQueries"),
                ["responses"] = new JsonObject
                {
                    ["200"] = new JsonObject
                    {
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject
                                {
                                    ["$ref"] = "#/components/schemas/EdFi_AvailableChangeVersions",
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private static JsonObject SchemaWithProperties(params string[] propertyNames)
    {
        JsonObject properties = [];
        foreach (string propertyName in propertyNames)
        {
            properties[propertyName] = new JsonObject { ["type"] = "string" };
        }

        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    private static JsonObject StudentKeyChangeSchema()
    {
        JsonObject schema = SchemaWithProperties(
            "oldStudentUniqueId",
            "newStudentUniqueId",
            "changeVersion",
            "notInProfile"
        );
        schema["properties"]!.AsObject()["student"] = new JsonObject
        {
            ["$ref"] = "#/components/schemas/EdFi_Student",
        };

        return schema;
    }

    private static JsonObject Paths(JsonNode specification)
    {
        return specification["paths"]!.AsObject();
    }

    [TestFixture]
    public class Given_Profile_Covers_Single_Resource : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateStudentProfile()
        {
            return new ProfileDefinition(
                "StudentProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(
                            MemberSelection.IncludeOnly,
                            [new PropertyRule("firstName"), new PropertyRule("lastName")],
                            [],
                            [],
                            []
                        ),
                        new ContentTypeDefinition(
                            MemberSelection.IncludeOnly,
                            [new PropertyRule("firstName"), new PropertyRule("lastName")],
                            [],
                            [],
                            []
                        )
                    ),
                ]
            );
        }

        [Test]
        public void It_updates_info_title_with_profile_name()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            result["info"]!["title"]!.GetValue<string>().Should().Be("StudentProfile Resources");
        }

        [Test]
        public void It_removes_paths_for_resources_not_in_profile()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var paths = result["paths"] as JsonObject;
            paths.Should().NotBeNull();
            paths!.ContainsKey("/ed-fi/students").Should().BeTrue();
            paths.ContainsKey("/ed-fi/students/{id}").Should().BeTrue();
            paths.ContainsKey("/ed-fi/schools").Should().BeFalse();
        }

        [Test]
        public void It_removes_unused_tags()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var tags = result["tags"] as JsonArray;
            tags.Should().NotBeNull();

            var tagNames = tags!.Select(t => t!["name"]!.GetValue<string>()).ToList();
            tagNames.Should().Contain("students");
            tagNames.Should().NotContain("schools");
            tagNames.Should().NotContain("staff");
        }

        [Test]
        public void It_updates_GET_response_content_type_to_readable()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var getOperation = result["paths"]!["/ed-fi/students"]!["get"];
            var responseContent = getOperation!["responses"]!["200"]!["content"] as JsonObject;

            responseContent.Should().NotBeNull();
            responseContent!.ContainsKey("application/json").Should().BeFalse();
            responseContent
                .ContainsKey("application/vnd.ed-fi.student.studentprofile.readable+json")
                .Should()
                .BeTrue();
        }

        [Test]
        public void It_updates_POST_request_content_type_to_writable()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var postOperation = result["paths"]!["/ed-fi/students"]!["post"];
            var requestContent = postOperation!["requestBody"]!["content"] as JsonObject;

            requestContent.Should().NotBeNull();
            requestContent!.ContainsKey("application/json").Should().BeFalse();
            requestContent
                .ContainsKey("application/vnd.ed-fi.student.studentprofile.writable+json")
                .Should()
                .BeTrue();
        }

        [Test]
        public void It_updates_PUT_request_content_type_to_writable()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var putOperation = result["paths"]!["/ed-fi/students/{id}"]!["put"];
            var requestContent = putOperation!["requestBody"]!["content"] as JsonObject;

            requestContent.Should().NotBeNull();
            requestContent!.ContainsKey("application/json").Should().BeFalse();
            requestContent
                .ContainsKey("application/vnd.ed-fi.student.studentprofile.writable+json")
                .Should()
                .BeTrue();
        }

        [Test]
        public void It_preserves_DELETE_operations()
        {
            var filter = CreateFilter();
            var profile = CreateStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var deleteOperation = result["paths"]!["/ed-fi/students/{id}"]!["delete"];
            deleteOperation.Should().NotBeNull();
        }
    }

    [TestFixture]
    public class Given_Profile_With_ReadOnly_Resource : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateReadOnlyStudentProfile()
        {
            return new ProfileDefinition(
                "ReadOnlyStudentProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        null // No write content type
                    ),
                ]
            );
        }

        [Test]
        public void It_removes_POST_operation()
        {
            var filter = CreateFilter();
            var profile = CreateReadOnlyStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var studentsPath = result["paths"]!["/ed-fi/students"] as JsonObject;
            studentsPath.Should().NotBeNull();
            studentsPath!.ContainsKey("post").Should().BeFalse();
            studentsPath.ContainsKey("get").Should().BeTrue();
        }

        [Test]
        public void It_removes_PUT_operation()
        {
            var filter = CreateFilter();
            var profile = CreateReadOnlyStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var studentByIdPath = result["paths"]!["/ed-fi/students/{id}"] as JsonObject;
            studentByIdPath.Should().NotBeNull();
            studentByIdPath!.ContainsKey("put").Should().BeFalse();
            studentByIdPath.ContainsKey("get").Should().BeTrue();
        }

        [Test]
        public void It_removes_DELETE_operation()
        {
            var filter = CreateFilter();
            var profile = CreateReadOnlyStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var studentByIdPath = result["paths"]!["/ed-fi/students/{id}"] as JsonObject;
            studentByIdPath.Should().NotBeNull();
            studentByIdPath!.ContainsKey("delete").Should().BeFalse();
            studentByIdPath.ContainsKey("get").Should().BeTrue();
        }
    }

    [TestFixture]
    public class Given_Profile_With_WriteOnly_Resource : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateWriteOnlyStudentProfile()
        {
            return new ProfileDefinition(
                "WriteOnlyStudentProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        null, // No read content type
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], [])
                    ),
                ]
            );
        }

        [Test]
        public void It_removes_GET_operations()
        {
            var filter = CreateFilter();
            var profile = CreateWriteOnlyStudentProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var studentsPath = result["paths"]!["/ed-fi/students"] as JsonObject;
            studentsPath.Should().NotBeNull();
            studentsPath!.ContainsKey("get").Should().BeFalse();
            studentsPath.ContainsKey("post").Should().BeTrue();
        }

        [TestCase("/ed-fi/students", "post")]
        [TestCase("/ed-fi/students/{id}", "put")]
        public void It_advertises_the_writable_media_type_and_schema_on_each_write_route(
            string path,
            string method
        )
        {
            JsonNode result = CreateFilter()
                .CreateProfileSpecification(GetBaseSpec(), CreateWriteOnlyStudentProfile());
            JsonObject requestContent = result["paths"]![path]![method]!["requestBody"]![
                "content"
            ]!.AsObject();

            requestContent.Should().NotContainKey("application/json");
            string? schemaReference = requestContent[
                "application/vnd.ed-fi.student.writeonlystudentprofile.writable+json"
            ]
                ?["schema"]?["$ref"]?.GetValue<string>();
            schemaReference.Should().Be("#/components/schemas/EdFi_Student_writable");
            result["components"]!["schemas"]!.AsObject().Should().ContainKey("EdFi_Student_writable");
        }
    }

    [TestFixture]
    public class Given_Profile_With_Change_Query_Paths : ProfileOpenApiSpecificationFilterTests
    {
        private JsonNode result = null!;

        public static ProfileDefinition CreateReadableStudentProfile()
        {
            return new ProfileDefinition(
                "StudentChangeQueriesProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(
                            MemberSelection.IncludeOnly,
                            [new PropertyRule("firstName"), new PropertyRule("lastName")],
                            [],
                            [],
                            []
                        ),
                        null
                    ),
                ]
            );
        }

        private static JsonObject Schemas(JsonNode specification)
        {
            return specification["components"]!["schemas"]!.AsObject();
        }

        private static string[] ParameterNames(JsonNode specification, string path)
        {
            return specification["paths"]![path]!["get"]!["parameters"]!
                .AsArray()
                .Select(parameter => parameter!["name"]!.GetValue<string>())
                .ToArray();
        }

        private static JsonObject ResponseContent(JsonNode specification, string path)
        {
            return specification["paths"]![path]!["get"]!["responses"]!["200"]!["content"]!.AsObject();
        }

        private static string ResponseSchemaRef(JsonNode specification, string path)
        {
            return specification["paths"]![path]!["get"]!["responses"]!["200"]!["content"]![
                "application/json"
            ]!["schema"]!["items"]!["$ref"]!.GetValue<string>();
        }

        [SetUp]
        public void Setup()
        {
            var filter = CreateFilter();
            result = filter.CreateProfileSpecification(
                GetBaseSpecWithChangeQueryPaths(),
                CreateReadableStudentProfile()
            );
        }

        [Test]
        public void It_preserves_live_change_version_filters_for_readable_resources()
        {
            ParameterNames(result, "/ed-fi/students")
                .Should()
                .Contain(["minChangeVersion", "maxChangeVersion"]);
        }

        [Test]
        public void It_preserves_deletes_and_key_changes_for_readable_resources()
        {
            JsonObject paths = Paths(result);

            paths.Should().ContainKey("/ed-fi/students/deletes");
            paths.Should().ContainKey("/ed-fi/students/keyChanges");
        }

        [Test]
        public void It_keeps_change_query_responses_as_application_json()
        {
            JsonObject keyChangesContent = ResponseContent(result, "/ed-fi/students/keyChanges");

            keyChangesContent.Should().ContainKey("application/json");
            keyChangesContent
                .Should()
                .NotContainKey("application/vnd.ed-fi.student.studentchangequeriesprofile.readable+json");
            ResponseSchemaRef(result, "/ed-fi/students/keyChanges")
                .Should()
                .Be("#/components/schemas/EdFi_StudentKeyChange");
        }

        [Test]
        public void It_keeps_tracked_change_schemas_unprofiled()
        {
            JsonObject schemas = Schemas(result);

            schemas.Should().ContainKey("EdFi_StudentKeyChange");
            schemas.Should().NotContainKey("EdFi_StudentKeyChange_readable");
            schemas["EdFi_StudentKeyChange"]!["properties"]!.AsObject().Should().ContainKey("notInProfile");
        }

        [Test]
        public void It_preserves_component_schemas_reachable_from_tracked_change_responses()
        {
            JsonObject schemas = Schemas(result);

            schemas.Should().ContainKey("EdFi_Student");
            schemas["EdFi_StudentKeyChange"]!["properties"]!["student"]!["$ref"]!
                .GetValue<string>()
                .Should()
                .Be("#/components/schemas/EdFi_Student");
        }

        [Test]
        public void It_associates_change_query_paths_by_base_resource_path_not_response_schema()
        {
            JsonObject paths = Paths(result);

            paths.Should().ContainKey("/ed-fi/students/keyChanges");
            paths.Should().NotContainKey("/ed-fi/schools/keyChanges");
        }

        [Test]
        public void It_does_not_include_the_standalone_available_change_versions_path()
        {
            Paths(result).Should().NotContainKey("/availableChangeVersions");
        }
    }

    [TestFixture]
    public class Given_WriteOnly_Profile_With_Change_Query_Paths : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateWriteOnlyStudentProfile()
        {
            return new ProfileDefinition(
                "WriteOnlyStudentProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], [])
                    ),
                ]
            );
        }

        [Test]
        public void It_removes_change_query_paths_for_unreadable_resources()
        {
            var filter = CreateFilter();

            JsonNode result = filter.CreateProfileSpecification(
                GetBaseSpecWithChangeQueryPaths(),
                CreateWriteOnlyStudentProfile()
            );

            JsonObject paths = Paths(result);
            paths.Should().NotContainKey("/ed-fi/students/deletes");
            paths.Should().NotContainKey("/ed-fi/students/keyChanges");
        }
    }

    [TestFixture]
    public class Given_Change_Query_Path_Without_Base_Resource_Path : ProfileOpenApiSpecificationFilterTests
    {
        [Test]
        public void It_does_not_reintroduce_paths_removed_from_the_base_specification()
        {
            JsonNode baseSpec = GetBaseSpecWithChangeQueryPaths();
            baseSpec["paths"]!.AsObject().Remove("/ed-fi/students");
            var filter = CreateFilter();

            JsonNode result = filter.CreateProfileSpecification(
                baseSpec,
                Given_Profile_With_Change_Query_Paths.CreateReadableStudentProfile()
            );

            JsonObject paths = Paths(result);
            paths.Should().NotContainKey("/ed-fi/students/deletes");
            paths.Should().NotContainKey("/ed-fi/students/keyChanges");
        }
    }

    [TestFixture]
    public class Given_Profile_With_Resource_Path_Ending_In_Change_Query_Suffix
        : ProfileOpenApiSpecificationFilterTests
    {
        private const string DeleteReadableContentType =
            "application/vnd.ed-fi.delete.deleteprofile.readable+json";

        private static JsonNode GetBaseSpecWithDeleteResource()
        {
            JsonNode specification = GetBaseSpec();
            JsonObject paths = Paths(specification);
            JsonObject schemas = specification["components"]!["schemas"]!.AsObject();

            paths["/ed-fi/deletes"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["tags"] = new JsonArray("deletes"),
                    ["responses"] = new JsonObject
                    {
                        ["200"] = new JsonObject
                        {
                            ["content"] = new JsonObject
                            {
                                ["application/json"] = new JsonObject
                                {
                                    ["schema"] = new JsonObject
                                    {
                                        ["$ref"] = "#/components/schemas/EdFi_Delete",
                                    },
                                },
                            },
                        },
                    },
                },
            };
            schemas["EdFi_Delete"] = SchemaWithProperties(
                "id",
                "deleteName",
                "notInProfile",
                "_etag",
                "_lastModifiedDate"
            );

            return specification;
        }

        private static ProfileDefinition CreateReadableDeleteProfile()
        {
            return new ProfileDefinition(
                "DeleteProfile",
                [
                    new ResourceProfile(
                        "Delete",
                        null,
                        new ContentTypeDefinition(
                            MemberSelection.IncludeOnly,
                            [new PropertyRule("deleteName")],
                            [],
                            [],
                            []
                        ),
                        null
                    ),
                ]
            );
        }

        [Test]
        public void It_treats_the_suffix_path_as_a_normal_resource_when_no_base_resource_path_exists()
        {
            var filter = CreateFilter();

            JsonNode result = filter.CreateProfileSpecification(
                GetBaseSpecWithDeleteResource(),
                CreateReadableDeleteProfile()
            );

            JsonObject paths = Paths(result);
            paths.Should().ContainKey("/ed-fi/deletes");

            JsonObject responseContent = paths["/ed-fi/deletes"]!["get"]!["responses"]!["200"]![
                "content"
            ]!.AsObject();
            responseContent.Should().ContainKey(DeleteReadableContentType);
            responseContent.Should().NotContainKey("application/json");
            responseContent[DeleteReadableContentType]!["schema"]!["$ref"]!
                .GetValue<string>()
                .Should()
                .Be("#/components/schemas/EdFi_Delete_readable");
        }
    }

    [TestFixture]
    public class Given_Profile_With_IncludeOnly_Properties : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateIncludeOnlyProfile()
        {
            return new ProfileDefinition(
                "NameOnlyProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(
                            MemberSelection.IncludeOnly,
                            [new PropertyRule("firstName"), new PropertyRule("lastName")],
                            [],
                            [],
                            []
                        ),
                        null
                    ),
                ]
            );
        }

        [Test]
        public void It_removes_properties_not_in_include_list()
        {
            var filter = CreateFilter();
            var profile = CreateIncludeOnlyProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            // Check _readable schema (since profile only has ReadContentType)
            var studentSchema =
                result["components"]!["schemas"]!["EdFi_Student_readable"]!["properties"] as JsonObject;
            studentSchema.Should().NotBeNull();

            // firstName and lastName should be kept
            studentSchema!.ContainsKey("firstName").Should().BeTrue();
            studentSchema.ContainsKey("lastName").Should().BeTrue();

            // Identifying properties should be preserved
            studentSchema.ContainsKey("id").Should().BeTrue();
            studentSchema.ContainsKey("studentUniqueId").Should().BeTrue();

            // birthDate and middleName should be removed (not in include list)
            studentSchema.ContainsKey("birthDate").Should().BeFalse();
            studentSchema.ContainsKey("middleName").Should().BeFalse();
        }

        [Test]
        public void It_updates_required_array_to_remove_filtered_properties()
        {
            var filter = CreateFilter();
            var profile = CreateIncludeOnlyProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            // Check _readable schema (since profile only has ReadContentType)
            var studentSchema = result["components"]!["schemas"]!["EdFi_Student_readable"];
            var required = studentSchema!["required"] as JsonArray;
            required.Should().NotBeNull();

            var requiredProps = required!.Select(r => r!.GetValue<string>()).ToList();
            requiredProps.Should().Contain("firstName");
            requiredProps.Should().Contain("lastName");
            requiredProps.Should().Contain("studentUniqueId"); // Identifying - kept
            requiredProps.Should().NotContain("birthDate"); // Removed
        }
    }

    [TestFixture]
    public class Given_Profile_With_ExcludeOnly_Properties : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateExcludeOnlyProfile()
        {
            return new ProfileDefinition(
                "ExcludeBirthDateProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(
                            MemberSelection.ExcludeOnly,
                            [new PropertyRule("birthDate"), new PropertyRule("middleName")],
                            [],
                            [],
                            []
                        ),
                        null
                    ),
                ]
            );
        }

        [Test]
        public void It_removes_only_excluded_properties()
        {
            var filter = CreateFilter();
            var profile = CreateExcludeOnlyProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            // Check _readable schema (since profile only has ReadContentType)
            var studentSchema =
                result["components"]!["schemas"]!["EdFi_Student_readable"]!["properties"] as JsonObject;
            studentSchema.Should().NotBeNull();

            // Properties not in exclude list should be kept
            studentSchema!.ContainsKey("firstName").Should().BeTrue();
            studentSchema.ContainsKey("lastName").Should().BeTrue();
            studentSchema.ContainsKey("id").Should().BeTrue();
            studentSchema.ContainsKey("studentUniqueId").Should().BeTrue();

            // Excluded properties should be removed
            studentSchema.ContainsKey("birthDate").Should().BeFalse();
            studentSchema.ContainsKey("middleName").Should().BeFalse();
        }
    }

    [TestFixture]
    public class Given_Profile_Covers_Multiple_Resources : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateMultiResourceProfile()
        {
            return new ProfileDefinition(
                "StudentSchoolProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], [])
                    ),
                    new ResourceProfile(
                        "School",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        null // Read-only
                    ),
                ]
            );
        }

        [Test]
        public void It_includes_paths_for_all_covered_resources()
        {
            var filter = CreateFilter();
            var profile = CreateMultiResourceProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var paths = result["paths"] as JsonObject;
            paths.Should().NotBeNull();
            paths!.ContainsKey("/ed-fi/students").Should().BeTrue();
            paths.ContainsKey("/ed-fi/schools").Should().BeTrue();
        }

        [Test]
        public void It_applies_different_operations_per_resource()
        {
            var filter = CreateFilter();
            var profile = CreateMultiResourceProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            // Students should have both GET and POST
            var studentsPath = result["paths"]!["/ed-fi/students"] as JsonObject;
            studentsPath!.ContainsKey("get").Should().BeTrue();
            studentsPath.ContainsKey("post").Should().BeTrue();

            // Schools should only have GET (read-only in profile)
            var schoolsPath = result["paths"]!["/ed-fi/schools"] as JsonObject;
            schoolsPath!.ContainsKey("get").Should().BeTrue();
            schoolsPath.ContainsKey("post").Should().BeFalse();
        }
    }

    [TestFixture]
    public class Given_Base_Spec_Is_Modified : ProfileOpenApiSpecificationFilterTests
    {
        [Test]
        public void It_does_not_modify_original_base_specification()
        {
            var filter = CreateFilter();
            var baseSpec = GetBaseSpec();
            var originalJson = baseSpec.ToJsonString();

            var profile = new ProfileDefinition(
                "TestProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        null
                    ),
                ]
            );

            _ = filter.CreateProfileSpecification(baseSpec, profile);

            // Original should not be modified
            baseSpec.ToJsonString().Should().Be(originalJson);
        }
    }

    [TestFixture]
    public class Given_Profile_Creates_Readable_And_Writable_Schemas : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateReadWriteProfile()
        {
            return new ProfileDefinition(
                "StudentProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], [])
                    ),
                ]
            );
        }

        [Test]
        public void It_creates_readable_schema_suffix()
        {
            var filter = CreateFilter();
            var profile = CreateReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var schemas = result["components"]!["schemas"] as JsonObject;
            schemas.Should().NotBeNull();
            schemas!.ContainsKey("EdFi_Student_readable").Should().BeTrue();
        }

        [Test]
        public void It_creates_writable_schema_suffix()
        {
            var filter = CreateFilter();
            var profile = CreateReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var schemas = result["components"]!["schemas"] as JsonObject;
            schemas.Should().NotBeNull();
            schemas!.ContainsKey("EdFi_Student_writable").Should().BeTrue();
        }

        [Test]
        public void It_updates_GET_response_ref_to_readable_schema()
        {
            var filter = CreateFilter();
            var profile = CreateReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var getOperation = result["paths"]!["/ed-fi/students/{id}"]!["get"];
            var responseContent = getOperation!["responses"]!["200"]!["content"] as JsonObject;
            responseContent.Should().NotBeNull();

            // Find the profile content type
            string contentKey = responseContent!.Select(kvp => kvp.Key).First(k => k.Contains("readable"));

            var contentNode = responseContent![contentKey] as JsonObject;
            contentNode.Should().NotBeNull();
            var schema = contentNode!["schema"] as JsonObject;
            schema.Should().NotBeNull();
            var refValue = schema!["$ref"]?.GetValue<string>();
            refValue.Should().EndWith("_readable");
        }

        [Test]
        public void It_updates_POST_request_ref_to_writable_schema()
        {
            var filter = CreateFilter();
            var profile = CreateReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var postOperation = result["paths"]!["/ed-fi/students"]!["post"];
            var requestContent = postOperation!["requestBody"]!["content"] as JsonObject;
            requestContent.Should().NotBeNull();

            // Find the profile content type
            string contentKey = requestContent!.Select(kvp => kvp.Key).First(k => k.Contains("writable"));

            var contentNode = requestContent![contentKey] as JsonObject;
            contentNode.Should().NotBeNull();
            var schema = contentNode!["schema"] as JsonObject;
            schema.Should().NotBeNull();
            var refValue = schema!["$ref"]?.GetValue<string>();
            refValue.Should().EndWith("_writable");
        }

        [Test]
        public void It_updates_PUT_request_ref_to_writable_schema()
        {
            var filter = CreateFilter();
            var profile = CreateReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var putOperation = result["paths"]!["/ed-fi/students/{id}"]!["put"];
            var requestContent = putOperation!["requestBody"]!["content"] as JsonObject;
            requestContent.Should().NotBeNull();

            // Find the profile content type
            string contentKey = requestContent!.Select(kvp => kvp.Key).First(k => k.Contains("writable"));

            var contentNode = requestContent![contentKey] as JsonObject;
            contentNode.Should().NotBeNull();
            var schema = contentNode!["schema"] as JsonObject;
            schema.Should().NotBeNull();
            var refValue = schema!["$ref"]?.GetValue<string>();
            refValue.Should().EndWith("_writable");
        }
    }

    [TestFixture]
    public class Given_Transformation_Schema_Rules : ProfileOpenApiSpecificationFilterTests
    {
        private static ProfileDefinition CreateFullReadWriteProfile()
        {
            return new ProfileDefinition(
                "FullProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], [])
                    ),
                ]
            );
        }

        [Test]
        public void Writable_schema_must_exclude_server_generated_id()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var writableSchema =
                result["components"]!["schemas"]!["EdFi_Student_writable"]!["properties"] as JsonObject;
            writableSchema.Should().NotBeNull();
            writableSchema!
                .ContainsKey("id")
                .Should()
                .BeFalse("writable schemas MUST NOT include server-generated id");
        }

        [Test]
        public void Writable_schema_must_exclude_etag()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var writableSchema =
                result["components"]!["schemas"]!["EdFi_Student_writable"]!["properties"] as JsonObject;
            writableSchema.Should().NotBeNull();
            writableSchema!.ContainsKey("_etag").Should().BeFalse("writable schemas MUST exclude _etag");
        }

        [Test]
        public void Writable_schema_must_exclude_lastModifiedDate()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var writableSchema =
                result["components"]!["schemas"]!["EdFi_Student_writable"]!["properties"] as JsonObject;
            writableSchema.Should().NotBeNull();
            writableSchema!
                .ContainsKey("_lastModifiedDate")
                .Should()
                .BeFalse("writable schemas MUST exclude _lastModifiedDate");
        }

        [Test]
        public void Writable_schema_must_exclude_link()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var writableSchema =
                result["components"]!["schemas"]!["EdFi_Student_writable"]!["properties"] as JsonObject;
            writableSchema.Should().NotBeNull();
            writableSchema!.ContainsKey("link").Should().BeFalse("writable schemas MUST exclude link");
        }

        [Test]
        public void Writable_schema_must_include_natural_identity_fields()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var writableSchema =
                result["components"]!["schemas"]!["EdFi_Student_writable"]!["properties"] as JsonObject;
            writableSchema.Should().NotBeNull();
            writableSchema!
                .ContainsKey("studentUniqueId")
                .Should()
                .BeTrue("writable schemas MUST include natural identity (UniqueId) fields");
        }

        [Test]
        public void Readable_schema_must_include_server_generated_id()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var readableSchema =
                result["components"]!["schemas"]!["EdFi_Student_readable"]!["properties"] as JsonObject;
            readableSchema.Should().NotBeNull();
            readableSchema!
                .ContainsKey("id")
                .Should()
                .BeTrue("readable schemas MUST include server-generated id");
        }

        [Test]
        public void Readable_schema_must_include_etag()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var readableSchema =
                result["components"]!["schemas"]!["EdFi_Student_readable"]!["properties"] as JsonObject;
            readableSchema.Should().NotBeNull();
            readableSchema!.ContainsKey("_etag").Should().BeTrue("readable schemas MUST include _etag");
        }

        [Test]
        public void Readable_schema_must_include_lastModifiedDate()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var readableSchema =
                result["components"]!["schemas"]!["EdFi_Student_readable"]!["properties"] as JsonObject;
            readableSchema.Should().NotBeNull();
            readableSchema!
                .ContainsKey("_lastModifiedDate")
                .Should()
                .BeTrue("readable schemas MUST include _lastModifiedDate");
        }

        [Test]
        public void Readable_schema_must_include_link()
        {
            var filter = CreateFilter();
            var profile = CreateFullReadWriteProfile();

            var result = filter.CreateProfileSpecification(GetBaseSpec(), profile);

            var readableSchema =
                result["components"]!["schemas"]!["EdFi_Student_readable"]!["properties"] as JsonObject;
            readableSchema.Should().NotBeNull();
            readableSchema!.ContainsKey("link").Should().BeTrue("readable schemas MUST include link");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Shared_Server_Generated_Fields_Constant
    {
        [Test]
        public void It_contains_exactly_the_four_canonical_names()
        {
            EdFi.DataManagementService.Core.Utilities.ServerGeneratedFieldNames.Names.Should()
                .BeEquivalentTo("id", "link", "_etag", "_lastModifiedDate");
        }

        [Test]
        public void It_is_case_sensitive()
        {
            EdFi.DataManagementService.Core.Utilities.ServerGeneratedFieldNames.Contains("id")
                .Should()
                .BeTrue();
            EdFi.DataManagementService.Core.Utilities.ServerGeneratedFieldNames.Contains("Id")
                .Should()
                .BeFalse();
            EdFi.DataManagementService.Core.Utilities.ServerGeneratedFieldNames.Contains("ID")
                .Should()
                .BeFalse();
        }
    }

    [TestFixture]
    public class Given_Readable_Profile_With_Partition_Paths : ProfileOpenApiSpecificationFilterTests
    {
        private const string StudentReadableContentType =
            "application/vnd.ed-fi.student.studentpartitionsprofile.readable+json";

        private JsonNode result = null!;

        private static ProfileDefinition CreateReadableStudentProfile()
        {
            return new ProfileDefinition(
                "StudentPartitionsProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        new ContentTypeDefinition(
                            MemberSelection.IncludeOnly,
                            [new PropertyRule("firstName"), new PropertyRule("lastName")],
                            [],
                            [],
                            []
                        ),
                        null
                    ),
                ]
            );
        }

        private static JsonObject ComponentParameters(JsonNode specification)
        {
            return specification["components"]!["parameters"]!.AsObject();
        }

        [SetUp]
        public void Setup()
        {
            var filter = CreateFilter();
            result = filter.CreateProfileSpecification(
                GetBaseSpecWithPartitionPaths(),
                CreateReadableStudentProfile()
            );
        }

        [Test]
        public void It_retains_the_partition_path_for_a_readable_resource()
        {
            Paths(result).Should().ContainKey("/ed-fi/students/partitions");
        }

        [Test]
        public void It_keeps_the_partition_response_as_application_json()
        {
            JsonObject responseContent = result["paths"]!["/ed-fi/students/partitions"]!["get"]![
                "responses"
            ]!["200"]!["content"]!.AsObject();

            responseContent.Should().ContainKey("application/json");
            responseContent.Should().NotContainKey(StudentReadableContentType);
        }

        [Test]
        public void It_keeps_the_partition_response_referencing_the_unsuffixed_shared_schema()
        {
            result["paths"]!["/ed-fi/students/partitions"]!["get"]!["responses"]!["200"]!["content"]![
                "application/json"
            ]!["schema"]!["$ref"]!
                .GetValue<string>()
                .Should()
                .Be("#/components/schemas/partitionTokens");
        }

        [Test]
        public void It_does_not_create_a_profile_suffixed_partition_tokens_schema()
        {
            JsonObject schemas = result["components"]!["schemas"]!.AsObject();

            schemas.Should().ContainKey("partitionTokens");
            schemas.Should().NotContainKey("partitionTokens_readable");
            schemas.Should().NotContainKey("partitionTokens_writable");
        }

        [Test]
        public void It_retains_the_cursor_component_parameters()
        {
            ComponentParameters(result)
                .Should()
                .ContainKey("pageToken")
                .And.ContainKey("pageSize")
                .And.ContainKey("numberOfPartitions");
        }

        [Test]
        public void It_still_rewrites_the_base_collection_get_to_the_profile_media_type()
        {
            JsonObject responseContent = result["paths"]!["/ed-fi/students"]!["get"]!["responses"]!["200"]![
                "content"
            ]!.AsObject();

            responseContent.Should().ContainKey(StudentReadableContentType);
            responseContent.Should().NotContainKey("application/json");
            responseContent[StudentReadableContentType]!["schema"]!["$ref"]!
                .GetValue<string>()
                .Should()
                .Be("#/components/schemas/EdFi_Student_readable");
        }

        [Test]
        public void It_removes_the_partition_path_for_a_resource_absent_from_the_profile()
        {
            JsonObject paths = Paths(result);

            paths.Should().NotContainKey("/ed-fi/schools");
            paths.Should().NotContainKey("/ed-fi/schools/partitions");
        }
    }

    [TestFixture]
    public class Given_WriteOnly_Profile_With_Partition_Paths : ProfileOpenApiSpecificationFilterTests
    {
        private JsonNode result = null!;

        private static ProfileDefinition CreateWriteOnlyStudentProfile()
        {
            return new ProfileDefinition(
                "WriteOnlyStudentPartitionsProfile",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], [])
                    ),
                ]
            );
        }

        [SetUp]
        public void Setup()
        {
            var filter = CreateFilter();
            result = filter.CreateProfileSpecification(
                GetBaseSpecWithPartitionPaths(),
                CreateWriteOnlyStudentProfile()
            );
        }

        [Test]
        public void It_removes_the_partition_path_for_an_unreadable_resource()
        {
            JsonObject paths = Paths(result);

            paths.Should().ContainKey("/ed-fi/students");
            paths.Should().NotContainKey("/ed-fi/students/partitions");
        }

        [Test]
        public void It_prunes_the_partition_count_parameter_with_the_partition_path()
        {
            result["components"]!["parameters"]!.AsObject().Should().NotContainKey("numberOfPartitions");
        }
    }

    /// <summary>
    /// Partition paths and change-query paths are separate derived-path families sharing one base
    /// collection. Recognizing partitions must not disturb the narrower change-query concern that keeps
    /// tracked-change response schemas unprofiled.
    /// </summary>
    [TestFixture]
    public class Given_Readable_Profile_With_Partition_And_Change_Query_Paths
        : ProfileOpenApiSpecificationFilterTests
    {
        private JsonNode result = null!;

        [SetUp]
        public void Setup()
        {
            JsonNode baseSpec = GetBaseSpecWithChangeQueryPaths();
            JsonObject paths = baseSpec["paths"]!.AsObject();
            baseSpec["components"]!.AsObject()["parameters"] = new JsonObject
            {
                ["numberOfPartitions"] = ComponentParameter("number", "integer"),
            };
            baseSpec["components"]!["schemas"]!.AsObject()["partitionTokens"] = SchemaWithProperties(
                "partitionTokens"
            );
            paths["/ed-fi/students/partitions"] = PartitionPath("students");

            var filter = CreateFilter();
            result = filter.CreateProfileSpecification(
                baseSpec,
                Given_Profile_With_Change_Query_Paths.CreateReadableStudentProfile()
            );
        }

        [Test]
        public void It_retains_all_three_derived_paths_for_a_readable_resource()
        {
            JsonObject paths = Paths(result);

            paths.Should().ContainKey("/ed-fi/students/partitions");
            paths.Should().ContainKey("/ed-fi/students/deletes");
            paths.Should().ContainKey("/ed-fi/students/keyChanges");
        }

        [Test]
        public void It_leaves_the_tracked_change_schemas_unprofiled()
        {
            JsonObject schemas = result["components"]!["schemas"]!.AsObject();

            schemas.Should().ContainKey("EdFi_StudentKeyChange");
            schemas.Should().NotContainKey("EdFi_StudentKeyChange_readable");
            schemas["EdFi_StudentKeyChange"]!["properties"]!.AsObject().Should().ContainKey("notInProfile");
        }

        [Test]
        public void It_does_not_include_the_standalone_available_change_versions_path()
        {
            Paths(result).Should().NotContainKey("/availableChangeVersions");
        }
    }
}
