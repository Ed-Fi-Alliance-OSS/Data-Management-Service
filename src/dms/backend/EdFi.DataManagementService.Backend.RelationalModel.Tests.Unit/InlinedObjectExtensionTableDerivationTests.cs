// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.RelationalModel.Tests.Unit;

/// <summary>
/// Test fixture for extensions of objects inlined into the root row and an address, next to the resource's
/// and the address's own extensions, in the shape MetaEd emits (common-extension sites at the top level of
/// the extension schema).
/// </summary>
[TestFixture]
public class Given_An_Extension_Of_An_Inlined_Object_Next_To_The_Resource_Extension
{
    private RelationalResourceModel _schoolModel = default!;
    private DbTableModel _extension = default!;
    private DbTableModel _classRankingExtension = default!;
    private DbTableModel _classRankingItemExtension = default!;
    private DbTableModel _addressExtension = default!;
    private DbTableModel _addressPeriodExtension = default!;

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
                        "favoriteColor": { "type": "string", "maxLength": 20 }
                      }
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
                            "rankingDescriptor": { "type": "string", "maxLength": 306 },
                            "items": {
                              "type": "array",
                              "items": {
                                "type": "object",
                                "properties": {
                                  "itemCode": { "type": "string", "maxLength": 20 }
                                }
                              }
                            }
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
                              "addressNote": { "type": "string", "maxLength": 20 }
                            }
                          }
                        }
                      },
                      "period": {
                        "type": "object",
                        "properties": {
                          "_ext": {
                            "type": "object",
                            "properties": {
                              "sample": {
                                "type": "object",
                                "properties": {
                                  "periodNote": { "type": "string", "maxLength": 20 }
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
            """,
            descriptorPath: "$.classRanking._ext.sample.rankingDescriptor"
        );

        var result = InlinedObjectExtensionTestSchemas.BuildDefault(extensionSchema);

        _schoolModel = result
            .ConcreteResourcesInNameOrder.Single(model =>
                model.ResourceKey.Resource.ProjectName == "Ed-Fi"
                && model.ResourceKey.Resource.ResourceName == "School"
            )
            .RelationalModel;
        _extension = SampleTable("SchoolExtension");
        _classRankingExtension = SampleTable("SchoolExtensionClassRanking");
        _classRankingItemExtension = SampleTable("SchoolExtensionClassRankingItem");
        _addressExtension = SampleTable("SchoolExtensionAddress");
        _addressPeriodExtension = SampleTable("SchoolExtensionAddressPeriod");
    }

    [Test]
    public void It_should_derive_one_table_per_extension_site()
    {
        _schoolModel
            .TablesInDependencyOrder.Where(table => table.Table.Schema.Value == "sample")
            .Select(table => (table.Table.Name, table.JsonScope.Canonical))
            .Should()
            .BeEquivalentTo([
                ("SchoolExtension", "$._ext.sample"),
                ("SchoolExtensionClassRanking", "$.classRanking._ext.sample"),
                ("SchoolExtensionClassRankingItem", "$.classRanking._ext.sample.items[*]"),
                ("SchoolExtensionAddress", "$.addresses[*]._ext.sample"),
                ("SchoolExtensionAddressPeriod", "$.addresses[*].period._ext.sample"),
            ]);
    }

    [Test]
    public void It_should_key_the_inlined_site_to_the_document_like_the_resource_extension()
    {
        foreach (var table in new[] { _extension, _classRankingExtension })
        {
            table.Key.Columns.Select(column => column.ColumnName.Value).Should().Equal("DocumentId");
            table.IdentityMetadata.TableKind.Should().Be(DbTableKind.RootExtension);

            var rootFk = table
                .Constraints.OfType<TableConstraint.ForeignKey>()
                .Single(constraint => constraint.TargetTable.Name == "School");

            rootFk.TargetTable.Schema.Value.Should().Be("edfi");
            rootFk.Columns.Select(column => column.Value).Should().Equal("DocumentId");
            rootFk.TargetColumns.Select(column => column.Value).Should().Equal("DocumentId");
            rootFk.OnDelete.Should().Be(ReferentialAction.Cascade);
        }
    }

    [Test]
    public void It_should_keep_each_site_columns_in_its_own_table()
    {
        _extension
            .Columns.Select(column => column.ColumnName.Value)
            .Should()
            .Equal("DocumentId", "FavoriteColor");
        _classRankingExtension
            .Columns.Select(column => column.ColumnName.Value)
            .Should()
            .Equal("DocumentId", "RankingDescriptor_DescriptorId");
        _schoolModel
            .DescriptorEdgeSources.Should()
            .ContainSingle(edge =>
                edge.DescriptorValuePath.Canonical == "$.classRanking._ext.sample.rankingDescriptor"
                && edge.Table.Name == "SchoolExtensionClassRanking"
            );
    }

    [Test]
    public void It_should_carry_the_inlined_object_name_into_child_tables_under_the_site()
    {
        _classRankingItemExtension.IdentityMetadata.TableKind.Should().Be(DbTableKind.ExtensionCollection);
        _classRankingItemExtension
            .Columns.Select(column => column.ColumnName.Value)
            .Should()
            .Contain("CollectionItemId", "School_DocumentId", "Ordinal", "ItemCode")
            .And.NotContain(["BaseCollectionItemId", "ParentCollectionItemId"]);

        var parentFk = _classRankingItemExtension
            .Constraints.OfType<TableConstraint.ForeignKey>()
            .Single(constraint => constraint.TargetTable.Name == "SchoolExtensionClassRanking");

        parentFk.Columns.Select(column => column.Value).Should().Equal("School_DocumentId");
        parentFk.TargetColumns.Select(column => column.Value).Should().Equal("DocumentId");
        parentFk.OnDelete.Should().Be(ReferentialAction.Cascade);
    }

    [Test]
    public void It_should_align_an_inlined_site_in_a_collection_to_the_collection_item_like_its_extension()
    {
        foreach (var table in new[] { _addressExtension, _addressPeriodExtension })
        {
            table
                .Key.Columns.Select(column => column.ColumnName.Value)
                .Should()
                .Equal("BaseCollectionItemId");
            table.IdentityMetadata.TableKind.Should().Be(DbTableKind.CollectionExtensionScope);

            var addressFk = table
                .Constraints.OfType<TableConstraint.ForeignKey>()
                .Single(constraint => constraint.TargetTable.Name == "SchoolAddress");

            addressFk.TargetTable.Schema.Value.Should().Be("edfi");
            addressFk.OnDelete.Should().Be(ReferentialAction.Cascade);
        }

        _addressExtension
            .Columns.Select(column => column.ColumnName.Value)
            .Should()
            .Equal("BaseCollectionItemId", "School_DocumentId", "AddressNote");
        _addressPeriodExtension
            .Columns.Select(column => column.ColumnName.Value)
            .Should()
            .Equal("BaseCollectionItemId", "School_DocumentId", "PeriodNote");
    }

    private DbTableModel SampleTable(string name) =>
        _schoolModel.TablesInDependencyOrder.Single(table =>
            table.Table.Schema.Value == "sample" && table.Table.Name == name
        );
}

/// <summary>
/// Test fixture for an extension of an inlined object nested inside an otherwise empty resource extension.
/// </summary>
[TestFixture]
public class Given_An_Extension_Of_An_Inlined_Object_Inside_An_Otherwise_Empty_Resource_Extension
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
                                    "rankingNote": { "type": "string", "maxLength": 20 }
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
    public void It_should_name_the_inlined_site_table_after_the_object_and_keep_the_wrapper_table_key_only()
    {
        _schoolModel
            .TablesInDependencyOrder.Where(table => table.Table.Schema.Value == "sample")
            .Select(table =>
                (
                    table.Table.Name,
                    table.JsonScope.Canonical,
                    string.Join(",", table.Columns.Select(column => column.ColumnName.Value))
                )
            )
            .Should()
            .BeEquivalentTo([
                ("SchoolExtension", "$._ext.sample", "DocumentId"),
                (
                    "SchoolExtensionClassRanking",
                    "$._ext.sample.classRanking._ext.sample",
                    "DocumentId,RankingNote"
                ),
            ]);
    }
}

/// <summary>
/// Test fixture for lone extensions of objects inlined into the root row and an address, each the only
/// extension site of its table scope, which keep the table names that scope's extension had before
/// sites could share a scope.
/// </summary>
[TestFixture]
public class Given_Lone_Extensions_Of_Inlined_Objects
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
                "classRanking": {
                  "type": "object",
                  "properties": {
                    "_ext": {
                      "type": "object",
                      "properties": {
                        "sample": {
                          "type": "object",
                          "properties": {
                            "rankingDescriptor": { "type": "string", "maxLength": 306 },
                            "items": {
                              "type": "array",
                              "items": {
                                "type": "object",
                                "properties": {
                                  "itemCode": { "type": "string", "maxLength": 20 }
                                }
                              }
                            }
                          }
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
                      "period": {
                        "type": "object",
                        "properties": {
                          "_ext": {
                            "type": "object",
                            "properties": {
                              "sample": {
                                "type": "object",
                                "properties": {
                                  "periodNote": { "type": "string", "maxLength": 20 },
                                  "notes": {
                                    "type": "array",
                                    "items": {
                                      "type": "object",
                                      "properties": {
                                        "noteText": { "type": "string", "maxLength": 20 }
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
    public void It_should_keep_the_scope_names_for_each_site_and_its_child_table()
    {
        _schoolModel
            .TablesInDependencyOrder.Where(table => table.Table.Schema.Value == "sample")
            .Select(table =>
                (
                    table.Table.Name,
                    table.JsonScope.Canonical,
                    table.IdentityMetadata.TableKind,
                    string.Join(",", table.Columns.Select(column => column.ColumnName.Value))
                )
            )
            .Should()
            .BeEquivalentTo([
                (
                    "SchoolExtension",
                    "$.classRanking._ext.sample",
                    DbTableKind.RootExtension,
                    "DocumentId,RankingDescriptor_DescriptorId"
                ),
                (
                    "SchoolExtensionItem",
                    "$.classRanking._ext.sample.items[*]",
                    DbTableKind.ExtensionCollection,
                    "CollectionItemId,Ordinal,School_DocumentId,ItemCode"
                ),
                (
                    "SchoolExtensionAddress",
                    "$.addresses[*].period._ext.sample",
                    DbTableKind.CollectionExtensionScope,
                    "BaseCollectionItemId,School_DocumentId,PeriodNote"
                ),
                (
                    "SchoolExtensionAddressNote",
                    "$.addresses[*].period._ext.sample.notes[*]",
                    DbTableKind.ExtensionCollection,
                    "CollectionItemId,BaseCollectionItemId,Ordinal,School_DocumentId,NoteText"
                ),
            ]);
    }

    [Test]
    public void It_should_bind_the_descriptor_to_the_scope_named_table()
    {
        _schoolModel
            .DescriptorEdgeSources.Should()
            .ContainSingle(edge =>
                edge.DescriptorValuePath.Canonical == "$.classRanking._ext.sample.rankingDescriptor"
                && edge.Table.Name == "SchoolExtension"
            );
    }
}

/// <summary>
/// Test fixture for extensions of two objects inlined into the root row without a resource extension.
/// </summary>
[TestFixture]
public class Given_Extensions_Of_Two_Inlined_Objects_Without_A_Resource_Extension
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
                "accreditation": {
                  "type": "object",
                  "properties": {
                    "_ext": {
                      "type": "object",
                      "properties": {
                        "sample": {
                          "type": "object",
                          "properties": {
                            "accreditationNote": { "type": "string", "maxLength": 20 }
                          }
                        }
                      }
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
                            "rankingNote": { "type": "string", "maxLength": 20 }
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
    public void It_should_name_each_site_table_after_its_object()
    {
        _schoolModel
            .TablesInDependencyOrder.Where(table => table.Table.Schema.Value == "sample")
            .Select(table =>
                (
                    table.Table.Name,
                    table.JsonScope.Canonical,
                    table.IdentityMetadata.TableKind,
                    string.Join(",", table.Columns.Select(column => column.ColumnName.Value))
                )
            )
            .Should()
            .BeEquivalentTo([
                (
                    "SchoolExtensionAccreditation",
                    "$.accreditation._ext.sample",
                    DbTableKind.RootExtension,
                    "DocumentId,AccreditationNote"
                ),
                (
                    "SchoolExtensionClassRanking",
                    "$.classRanking._ext.sample",
                    DbTableKind.RootExtension,
                    "DocumentId,RankingNote"
                ),
            ]);
    }
}

/// <summary>
/// Test fixture for extension sites beside schema keywords that their declared type makes irrelevant: an
/// object with <c>items</c> and a string with <c>properties</c> holding an <c>_ext</c> that is never mapped.
/// </summary>
[TestFixture]
public class Given_Extension_Sites_Beside_Keywords_Their_Schema_Type_Ignores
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
                        "favoriteColor": { "type": "string", "maxLength": 20 }
                      }
                    }
                  }
                },
                "classRanking": {
                  "type": "object",
                  "items": {},
                  "properties": {
                    "_ext": {
                      "type": "object",
                      "properties": {
                        "sample": {
                          "type": "object",
                          "properties": {
                            "rankingNote": { "type": "string", "maxLength": 20 }
                          }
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
                      "addressNote": {
                        "type": "string",
                        "maxLength": 20,
                        "properties": {
                          "_ext": {
                            "type": "object",
                            "properties": {
                              "sample": {
                                "type": "object",
                                "properties": {
                                  "unmappedNote": { "type": "string", "maxLength": 20 }
                                }
                              }
                            }
                          }
                        }
                      },
                      "period": {
                        "type": "object",
                        "properties": {
                          "_ext": {
                            "type": "object",
                            "properties": {
                              "sample": {
                                "type": "object",
                                "properties": {
                                  "periodNote": { "type": "string", "maxLength": 20 }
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
    public void It_should_count_only_the_sites_the_schema_types_map()
    {
        _schoolModel
            .TablesInDependencyOrder.Where(table => table.Table.Schema.Value == "sample")
            .Select(table => (table.Table.Name, table.JsonScope.Canonical))
            .Should()
            .BeEquivalentTo([
                ("SchoolExtension", "$._ext.sample"),
                ("SchoolExtensionClassRanking", "$.classRanking._ext.sample"),
                ("SchoolExtensionAddress", "$.addresses[*].period._ext.sample"),
            ]);
    }
}

/// <summary>
/// Test fixture for two extension scopes of one resource whose derived physical table names still collide.
/// </summary>
[TestFixture]
public class Given_Extension_Scopes_That_Derive_The_Same_Table_Name
{
    private Exception? _exception;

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
                        "classRankings": {
                          "type": "array",
                          "items": {
                            "type": "object",
                            "properties": {
                              "rankingCode": { "type": "string", "maxLength": 20 }
                            }
                          }
                        }
                      }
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
                            "rankingNote": { "type": "string", "maxLength": 20 }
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

        try
        {
            InlinedObjectExtensionTestSchemas.BuildDefault(extensionSchema);
        }
        catch (Exception exception)
        {
            _exception = exception;
        }
    }

    [Test]
    public void It_should_name_the_resource_table_and_both_scopes()
    {
        _exception
            .Should()
            .BeOfType<InvalidOperationException>()
            .Which.Message.Should()
            .Be(
                "Resource extension 'Sample:School' derives duplicate extension table names: "
                    + "table 'sample.SchoolExtensionClassRanking' for scopes "
                    + "'$._ext.sample.classRankings[*]', '$.classRanking._ext.sample'."
            );
    }
}

/// <summary>
/// Builds Sample extension schemas of the core School used by the inlined-object extension fixtures.
/// </summary>
internal static class InlinedObjectExtensionTestSchemas
{
    /// <summary>
    /// Builds the Sample School resource extension for the supplied insert schema, with an optional
    /// SchoolTypeDescriptor reference at <paramref name="descriptorPath"/> and an optional
    /// <paramref name="equalityConstraint"/>.
    /// </summary>
    internal static JsonObject BuildSchoolExtensionSchema(
        string jsonSchemaForInsert,
        string? descriptorPath = null,
        (string SourceJsonPath, string TargetJsonPath)? equalityConstraint = null
    )
    {
        var documentPathsMapping = new JsonObject();

        if (descriptorPath is not null)
        {
            documentPathsMapping["RankingDescriptor"] = new JsonObject
            {
                ["isReference"] = true,
                ["isDescriptor"] = true,
                ["isRequired"] = false,
                ["projectName"] = "Ed-Fi",
                ["resourceName"] = "SchoolTypeDescriptor",
                ["path"] = descriptorPath,
            };
        }

        var schema = new JsonObject
        {
            ["resourceName"] = "School",
            ["isDescriptor"] = false,
            ["isResourceExtension"] = true,
            ["isSubclass"] = false,
            ["allowIdentityUpdates"] = false,
            ["documentPathsMapping"] = documentPathsMapping,
            ["arrayUniquenessConstraints"] = new JsonArray(),
            ["decimalPropertyValidationInfos"] = new JsonArray(),
            ["identityJsonPaths"] = new JsonArray(),
            ["jsonSchemaForInsert"] = JsonNode.Parse(jsonSchemaForInsert),
        };

        if (equalityConstraint is { } constraint)
        {
            schema["equalityConstraints"] = new JsonArray
            {
                new JsonObject
                {
                    ["sourceJsonPath"] = constraint.SourceJsonPath,
                    ["targetJsonPath"] = constraint.TargetJsonPath,
                },
            };
        }

        return schema;
    }

    /// <summary>
    /// Builds the core and Sample projects through the default pass list, which indexes each resource's
    /// tables by name after extension derivation.
    /// </summary>
    internal static DerivedRelationalModelSet BuildDefault(JsonObject schoolExtensionSchema) =>
        new DerivedRelationalModelSetBuilder(RelationalModelSetPasses.CreateDefault()).Build(
            BuildSchemaSet(schoolExtensionSchema),
            SqlDialect.Pgsql,
            new PgsqlDialectRules()
        );

    /// <summary>
    /// Builds the effective schema set of the core and Sample projects, with
    /// <paramref name="schoolExtensionSchema"/> as the Sample School resource extension.
    /// </summary>
    internal static EffectiveSchemaSet BuildSchemaSet(JsonObject schoolExtensionSchema)
    {
        var extensionProjectSchema = new JsonObject
        {
            ["projectName"] = "Sample",
            ["projectEndpointName"] = "sample",
            ["projectVersion"] = "1.0.0",
            ["resourceSchemas"] = new JsonObject { ["schools"] = schoolExtensionSchema },
        };
        var coreProjectSchema = ExtensionTableTestSchemaBuilder.BuildCoreProjectSchema();
        // The default pass list validates descriptors against the dms.Descriptor contract.
        coreProjectSchema["resourceSchemas"]!["schoolTypeDescriptors"] =
            CommonInventoryTestSchemaBuilder.BuildDescriptorSchemaNamed("SchoolTypeDescriptor");
        return EffectiveSchemaSetFixtureBuilder.CreateEffectiveSchemaSet([
            EffectiveSchemaSetFixtureBuilder.CreateEffectiveProjectSchema(
                coreProjectSchema,
                isExtensionProject: false
            ),
            EffectiveSchemaSetFixtureBuilder.CreateEffectiveProjectSchema(
                extensionProjectSchema,
                isExtensionProject: true
            ),
        ]);
    }
}
