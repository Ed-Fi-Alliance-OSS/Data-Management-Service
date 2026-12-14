// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.RelationalModel.Tests.Unit;

/// <summary>
/// Test fixture for scalar and descriptor column requiredness inside materialized extension rows whose
/// <c>_ext</c>, project object and enclosing core objects are optional. The schema is synthetic: it places
/// each <c>required</c> list inside the extension project object or an object within it, which is the
/// requiredness the mapper enforces. MetaEd emits that shape for extension rows aligned to common objects
/// and collection items, such as Sample's <c>onBusRoute</c>. For properties an extension adds directly to a
/// resource, MetaEd lists the required names at the root of the extension's <c>jsonSchemaForInsert</c>
/// instead (Sample's <c>isSportsFan</c>), so their columns stay nullable.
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

/// <summary>
/// Test fixture for the DDL of a required extension member key-unified with an optional member of the
/// same extension row, where the row's <c>_ext</c> and project object are optional. The required member's
/// alias has no synthetic presence flag; a database provisioned before 8.1.1 still has one.
/// </summary>
[TestFixture(SqlDialect.Pgsql)]
[TestFixture(SqlDialect.Mssql)]
public class Given_A_Required_Extension_Member_Unified_With_An_Optional_Member_Of_Its_Row(SqlDialect dialect)
{
    private DbTableModel _extension = default!;
    private string _sql = default!;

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
                        "localFiscalYear": { "type": "integer" },
                        "reportingFiscalYear": { "type": "integer" }
                      },
                      "required": ["localFiscalYear"]
                    }
                  }
                }
              }
            }
            """,
            equalityConstraint: ("$._ext.sample.localFiscalYear", "$._ext.sample.reportingFiscalYear")
        );

        var sqlDialect = SqlDialectFactory.Create(dialect);
        var modelSet = new DerivedRelationalModelSetBuilder(RelationalModelSetPasses.CreateDefault()).Build(
            InlinedObjectExtensionTestSchemas.BuildSchemaSet(extensionSchema),
            dialect,
            sqlDialect.Rules
        );
        _sql = new RelationalModelDdlEmitter(sqlDialect).Emit(modelSet);
        _extension = modelSet
            .ConcreteResourcesInNameOrder.Single(model =>
                model.ResourceKey.Resource.ProjectName == "Ed-Fi"
                && model.ResourceKey.Resource.ResourceName == "School"
            )
            .RelationalModel.TablesInDependencyOrder.Single(table =>
                table.Table.Schema.Value == "sample" && table.Table.Name == "SchoolExtension"
            );
    }

    [Test]
    public void It_should_make_the_shared_storage_column_not_null()
    {
        Column("LocalFiscalYear_Unified").IsNullable.Should().BeFalse();
    }

    [Test]
    public void It_should_emit_the_shared_storage_column_not_null()
    {
        TableDefinitionLines().Should().Contain(Expected.SharedColumn);
    }

    [Test]
    public void It_should_alias_the_required_member_to_the_shared_column_without_a_presence_flag()
    {
        var storage = Column("LocalFiscalYear")
            .Storage.Should()
            .BeOfType<ColumnStorage.UnifiedAlias>()
            .Subject;

        storage.CanonicalColumn.Should().Be(new DbColumnName("LocalFiscalYear_Unified"));
        storage.PresenceColumn.Should().BeNull();
        _extension
            .Columns.Should()
            .NotContain(column => column.ColumnName.Value == "LocalFiscalYear_Present");
    }

    [Test]
    public void It_should_emit_the_required_member_alias_without_a_presence_flag()
    {
        TableDefinitionLines().Should().Contain(Expected.RequiredAlias);
        TableDefinitionLines().Should().NotContain(line => line.Contains("LocalFiscalYear_Present"));
    }

    [Test]
    public void It_should_keep_the_optional_member_alias_gated_by_its_presence_flag()
    {
        var storage = Column("ReportingFiscalYear")
            .Storage.Should()
            .BeOfType<ColumnStorage.UnifiedAlias>()
            .Subject;

        storage.CanonicalColumn.Should().Be(new DbColumnName("LocalFiscalYear_Unified"));
        storage.PresenceColumn.Should().Be(new DbColumnName("ReportingFiscalYear_Present"));
    }

    [Test]
    public void It_should_emit_the_optional_member_alias_gated_by_its_presence_flag()
    {
        TableDefinitionLines().Should().Contain([Expected.OptionalPresenceFlag, Expected.OptionalAlias]);
    }

    private ExpectedColumnDefinitions Expected =>
        dialect switch
        {
            SqlDialect.Pgsql => new(
                SharedColumn: "\"LocalFiscalYear_Unified\" integer NOT NULL",
                RequiredAlias: "\"LocalFiscalYear\" integer GENERATED ALWAYS AS (\"LocalFiscalYear_Unified\") STORED",
                OptionalPresenceFlag: "\"ReportingFiscalYear_Present\" boolean NULL",
                OptionalAlias: "\"ReportingFiscalYear\" integer GENERATED ALWAYS AS (CASE WHEN \"ReportingFiscalYear_Present\" IS NULL THEN NULL ELSE \"LocalFiscalYear_Unified\" END) STORED"
            ),
            SqlDialect.Mssql => new(
                SharedColumn: "[LocalFiscalYear_Unified] int NOT NULL",
                RequiredAlias: "[LocalFiscalYear] AS ([LocalFiscalYear_Unified]) PERSISTED",
                OptionalPresenceFlag: "[ReportingFiscalYear_Present] bit NULL",
                OptionalAlias: "[ReportingFiscalYear] AS (CASE WHEN [ReportingFiscalYear_Present] IS NULL THEN NULL ELSE [LocalFiscalYear_Unified] END) PERSISTED"
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect"),
        };

    private DbColumnModel Column(string columnName) =>
        _extension.Columns.Single(column => column.ColumnName.Value == columnName);

    /// <summary>
    /// Returns the trimmed lines of the <c>sample.SchoolExtension</c> CREATE TABLE statement, without
    /// trailing commas.
    /// </summary>
    private string[] TableDefinitionLines()
    {
        var header =
            dialect == SqlDialect.Pgsql
                ? "CREATE TABLE IF NOT EXISTS \"sample\".\"SchoolExtension\""
                : "CREATE TABLE [sample].[SchoolExtension]";
        var start = _sql.IndexOf(header, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the DDL should create {0}", header);
        var end = _sql.IndexOf("\n);", start, StringComparison.Ordinal);

        return _sql[start..end].Split('\n').Select(line => line.Trim().TrimEnd(',')).ToArray();
    }

    private sealed record ExpectedColumnDefinitions(
        string SharedColumn,
        string RequiredAlias,
        string OptionalPresenceFlag,
        string OptionalAlias
    );
}
