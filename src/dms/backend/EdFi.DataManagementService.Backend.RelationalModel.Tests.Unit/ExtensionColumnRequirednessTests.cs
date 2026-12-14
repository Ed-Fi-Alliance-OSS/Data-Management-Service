// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.RelationalModel.Tests.Unit;

/// <summary>
/// Test fixture for scalar and descriptor column requiredness inside materialized extension rows whose
/// <c>_ext</c>, project object and enclosing core objects are optional, as MetaEd emits them.
/// </summary>
[TestFixture]
public class Given_Required_Members_Of_Extension_Rows_With_Optional_Ancestors
{
    private RelationalResourceModel _schoolModel = default!;

    [SetUp]
    public void Setup()
    {
        var extensionSchema = InlinedObjectExtensionTestSchemas.BuildSchoolExtensionSchema(
            """
            {
              "type": "object",
              "properties": {
                "_ext": {
                  "type": "object",
                  "properties": {
                    "sample": {
                      "type": "object",
                      "properties": {
                        "isTenured": { "type": "boolean" },
                        "optionalNote": { "type": "string", "maxLength": 20 },
                        "nullableNote": { "type": "string", "maxLength": 20, "x-nullable": true },
                        "tenure": {
                          "type": "object",
                          "properties": {
                            "tenureYears": { "type": "integer" }
                          },
                          "required": ["tenureYears"]
                        },
                        "activities": {
                          "type": "array",
                          "items": {
                            "type": "object",
                            "properties": {
                              "activityCode": { "type": "string", "maxLength": 20 },
                              "activityNote": { "type": "string", "maxLength": 20 }
                            },
                            "required": ["activityCode"]
                          }
                        }
                      },
                      "required": ["isTenured", "nullableNote"]
                    }
                  }
                },
                "classRanking": {
                  "type": "object",
                  "properties": {
                    "_ext": {
                      "type": "object",
                      "properties": {
                        "sample": {
                          "type": "object",
                          "properties": {
                            "rankingDescriptor": { "type": "string", "maxLength": 306 }
                          },
                          "required": ["rankingDescriptor"]
                        }
                      }
                    }
                  }
                },
                "addresses": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "_ext": {
                        "type": "object",
                        "properties": {
                          "sample": {
                            "type": "object",
                            "properties": {
                              "onBusRoute": { "type": "boolean" },
                              "busNote": { "type": "string", "maxLength": 20 }
                            },
                            "required": ["onBusRoute"]
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
            """,
            descriptorPath: "$.classRanking._ext.sample.rankingDescriptor"
        );

        _schoolModel = InlinedObjectExtensionTestSchemas
            .BuildDefault(extensionSchema)
            .ConcreteResourcesInNameOrder.Single(model =>
                model.ResourceKey.Resource.ProjectName == "Ed-Fi"
                && model.ResourceKey.Resource.ResourceName == "School"
            )
            .RelationalModel;
    }

    [Test]
    public void It_should_make_a_required_member_of_the_resource_extension_row_not_null()
    {
        Column("SchoolExtension", "$._ext.sample.isTenured").IsNullable.Should().BeFalse();
    }

    [Test]
    public void It_should_make_a_required_descriptor_of_an_inlined_object_extension_row_not_null()
    {
        Column("SchoolExtensionClassRanking", "$.classRanking._ext.sample.rankingDescriptor")
            .IsNullable.Should()
            .BeFalse();
        _schoolModel
            .DescriptorEdgeSources.Single(edge =>
                edge.DescriptorValuePath.Canonical == "$.classRanking._ext.sample.rankingDescriptor"
            )
            .IsRequired.Should()
            .BeTrue();
    }

    [Test]
    public void It_should_make_a_required_member_of_a_collection_aligned_extension_row_not_null()
    {
        Column("SchoolExtensionAddress", "$.addresses[*]._ext.sample.onBusRoute")
            .IsNullable.Should()
            .BeFalse();
    }

    [Test]
    public void It_should_keep_a_required_member_of_an_extension_child_row_not_null()
    {
        Column("SchoolExtensionActivity", "$._ext.sample.activities[*].activityCode")
            .IsNullable.Should()
            .BeFalse();
    }

    [Test]
    public void It_should_keep_optional_members_nullable_in_each_row()
    {
        Column("SchoolExtension", "$._ext.sample.optionalNote").IsNullable.Should().BeTrue();
        Column("SchoolExtensionAddress", "$.addresses[*]._ext.sample.busNote").IsNullable.Should().BeTrue();
        Column("SchoolExtensionActivity", "$._ext.sample.activities[*].activityNote")
            .IsNullable.Should()
            .BeTrue();
    }

    [Test]
    public void It_should_keep_an_x_nullable_required_member_nullable()
    {
        Column("SchoolExtension", "$._ext.sample.nullableNote").IsNullable.Should().BeTrue();
    }

    [Test]
    public void It_should_keep_a_required_member_of_an_optional_object_inside_the_row_nullable()
    {
        Column("SchoolExtension", "$._ext.sample.tenure.tenureYears").IsNullable.Should().BeTrue();
    }

    private DbColumnModel Column(string tableName, string sourcePath) =>
        _schoolModel
            .TablesInDependencyOrder.Single(table =>
                table.Table.Schema.Value == "sample" && table.Table.Name == tableName
            )
            .Columns.Single(column => column.SourceJsonPath?.Canonical == sourcePath);
}

/// <summary>
/// Test fixture for required members of extension rows inside a wrapped resource extension, where an
/// inlined object's extension sits under an optional object of the resource extension row.
/// </summary>
[TestFixture]
public class Given_Required_Members_Of_An_Inlined_Object_Extension_Inside_The_Resource_Extension
{
    private RelationalResourceModel _schoolModel = default!;

    [SetUp]
    public void Setup()
    {
        var extensionSchema = InlinedObjectExtensionTestSchemas.BuildSchoolExtensionSchema(
            """
            {
              "type": "object",
              "properties": {
                "_ext": {
                  "type": "object",
                  "properties": {
                    "sample": {
                      "type": "object",
                      "properties": {
                        "classRanking": {
                          "type": "object",
                          "properties": {
                            "_ext": {
                              "type": "object",
                              "properties": {
                                "sample": {
                                  "type": "object",
                                  "properties": {
                                    "isRanked": { "type": "boolean" }
                                  },
                                  "required": ["isRanked"]
                                }
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
            """
        );

        _schoolModel = InlinedObjectExtensionTestSchemas
            .BuildDefault(extensionSchema)
            .ConcreteResourcesInNameOrder.Single(model =>
                model.ResourceKey.Resource.ProjectName == "Ed-Fi"
                && model.ResourceKey.Resource.ResourceName == "School"
            )
            .RelationalModel;
    }

    [Test]
    public void It_should_make_the_required_member_of_the_nested_row_not_null()
    {
        _schoolModel
            .TablesInDependencyOrder.Single(table =>
                table.Table.Schema.Value == "sample" && table.Table.Name == "SchoolExtensionClassRanking"
            )
            .Columns.Single(column =>
                column.SourceJsonPath?.Canonical == "$._ext.sample.classRanking._ext.sample.isRanked"
            )
            .IsNullable.Should()
            .BeFalse();
    }
}
