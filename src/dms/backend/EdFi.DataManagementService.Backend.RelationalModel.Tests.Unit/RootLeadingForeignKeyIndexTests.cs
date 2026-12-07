// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.RelationalModel;
using EdFi.DataManagementService.Backend.RelationalModel.Build;
using EdFi.DataManagementService.Backend.RelationalModel.SetPasses;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.RelationalModel.Tests.Unit;

/// <summary>
/// One synthetic table scenario for root-leading FK support index derivation.
/// </summary>
public sealed record RootLeadingIndexScenario(
    string Id,
    string[] KeyColumns,
    string[] RootLocator,
    string[][] ForeignKeys,
    string[][] UniqueConstraints,
    string[][] ExpectedSupportIndexes,
    bool UseDocumentResourceKeyException = false
);

/// <summary>
/// Pins metadata-driven root-leading candidate keys for FK support indexes on both dialects.
/// </summary>
[TestFixture]
public class Given_Root_Leading_Foreign_Key_Indexes
{
    public static IEnumerable<TestCaseData> Cases()
    {
        RootLeadingIndexScenario[] scenarios =
        [
            new(
                "U1_nested",
                ["CollectionItemId"],
                ["R"],
                [
                    ["Parent", "R"],
                ],
                [],
                [
                    ["R", "Parent"],
                ]
            ),
            new(
                "U2_deeper_nested",
                ["CollectionItemId"],
                ["R"],
                [
                    ["ImmediateParent", "R"],
                ],
                [],
                [
                    ["R", "ImmediateParent"],
                ]
            ),
            new(
                "U3_uk_covered_extension",
                ["Base"],
                ["R"],
                [
                    ["Base", "R"],
                ],
                [
                    ["Base", "R"],
                ],
                [
                    ["R", "Base"],
                ]
            ),
            new(
                "U4a_already_leading",
                ["CollectionItemId"],
                ["R"],
                [
                    ["R", "Parent"],
                ],
                [],
                [
                    ["R", "Parent"],
                ]
            ),
            new(
                "U4b_root_level_suppressed",
                ["Ordinal"],
                ["R"],
                [
                    ["R"],
                ],
                [
                    ["R", "Ordinal"],
                ],
                []
            ),
            new(
                "U5a_partial_locator",
                ["CollectionItemId"],
                ["R1", "R2"],
                [
                    ["Parent", "R1"],
                ],
                [],
                [
                    ["Parent", "R1"],
                ]
            ),
            new(
                "U5b_no_locator",
                ["CollectionItemId"],
                [],
                [
                    ["Parent"],
                ],
                [],
                [
                    ["Parent"],
                ]
            ),
            new(
                "U6_metadata_order_and_remainder",
                ["CollectionItemId"],
                ["R1", "R2"],
                [
                    ["Other2", "R2", "Other1", "R1"],
                ],
                [],
                [
                    ["R1", "R2", "Other2", "Other1"],
                ]
            ),
            new(
                "U7_document_resource_key_exception",
                ["DocumentId"],
                ["DocumentId"],
                [
                    ["DocumentId", "ResourceKeyId"],
                ],
                [],
                [],
                UseDocumentResourceKeyException: true
            ),
            new(
                "U8_overlapping_fks",
                ["CollectionItemId"],
                ["R"],
                [
                    ["P", "R", "X"],
                    ["P", "R"],
                ],
                [],
                [
                    ["R", "P", "X"],
                ]
            ),
            new(
                "U9_non_parent_fk",
                ["CollectionItemId"],
                ["R"],
                [
                    ["Other", "R"],
                ],
                [],
                [
                    ["R", "Other"],
                ]
            ),
        ];

        foreach (var scenario in scenarios)
        {
            foreach (var dialect in new[] { SqlDialect.Pgsql, SqlDialect.Mssql })
            {
                yield return new TestCaseData(scenario, dialect).SetName(
                    $"It_derives_the_expected_support_keys({scenario.Id},{dialect})"
                );
            }
        }
    }

    [TestCaseSource(nameof(Cases))]
    public void It_derives_the_expected_support_keys(RootLeadingIndexScenario scenario, SqlDialect dialect)
    {
        ISqlDialectRules rules =
            dialect == SqlDialect.Pgsql ? new PgsqlDialectRules() : new MssqlDialectRules();
        var schemaSet = EffectiveSchemaSetFixtureBuilder.CreateHandAuthoredEffectiveSchemaSet();
        var fixturePass = new RootLeadingFixturePass(scenario);
        var builder = new DerivedRelationalModelSetBuilder([fixturePass, new DeriveIndexInventoryPass()]);

        var result = builder.Build(schemaSet, dialect, rules);

        var supportIndexes = result
            .IndexesInCreateOrder.Where(index =>
                index.Table.Name == RootLeadingFixturePass.TableName
                && index.Kind == DbIndexKind.ForeignKeySupport
            )
            .ToArray();

        supportIndexes
            .Select(index => index.KeyColumns.Select(column => column.Value).ToArray())
            .Should()
            .BeEquivalentTo(scenario.ExpectedSupportIndexes, options => options.WithStrictOrdering());
        supportIndexes.Should().NotContain(index => index.IsUnique);

        foreach (var index in supportIndexes)
        {
            index
                .Name.Value.Should()
                .Be(ConstraintNaming.BuildForeignKeySupportIndexName(index.Table, index.KeyColumns));
        }

        // Original FK/PK/UK contracts are not mutated by the candidate computation.
        var constraints = result.ConcreteResourcesInNameOrder.Single().RelationalModel.Root.Constraints;
        constraints
            .OfType<TableConstraint.ForeignKey>()
            .Select(fk => fk.Columns.Select(column => column.Value).ToArray())
            .Should()
            .BeEquivalentTo(scenario.ForeignKeys, options => options.WithStrictOrdering());
        constraints
            .OfType<TableConstraint.Unique>()
            .Select(unique => unique.Columns.Select(column => column.Value).ToArray())
            .Should()
            .BeEquivalentTo(scenario.UniqueConstraints, options => options.WithStrictOrdering());

        result
            .IndexesInCreateOrder.Single(index =>
                index.Table.Name == RootLeadingFixturePass.TableName && index.Kind == DbIndexKind.PrimaryKey
            )
            .KeyColumns.Select(column => column.Value)
            .Should()
            .Equal(scenario.KeyColumns);
    }
}

/// <summary>
/// Builds a synthetic table from a scenario for index derivation.
/// </summary>
file sealed class RootLeadingFixturePass(RootLeadingIndexScenario scenario) : IRelationalModelSetPass
{
    public const string TableName = "RootLeadingTable";

    public void Execute(RelationalModelSetBuilderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var resourceKey = context.EffectiveSchemaSet.EffectiveSchema.ResourceKeysInIdOrder[0];
        var schema = new DbSchemaName("edfi");
        var tableName = new DbTableName(schema, TableName);
        var targetTable = new DbTableName(schema, "Target");

        var names = scenario
            .KeyColumns.Concat(scenario.RootLocator)
            .Concat(scenario.ForeignKeys.SelectMany(fk => fk))
            .Concat(scenario.UniqueConstraints.SelectMany(unique => unique))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var columns = names
            .Select(name => new DbColumnModel(
                new DbColumnName(name),
                scenario.KeyColumns.Contains(name) ? ColumnKind.ParentKeyPart : ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            ))
            .ToArray();

        List<TableConstraint> constraints = [];
        var ordinal = 0;

        foreach (var unique in scenario.UniqueConstraints)
        {
            constraints.Add(
                new TableConstraint.Unique(
                    $"UK_{TableName}_{ordinal++}",
                    [.. unique.Select(name => new DbColumnName(name))]
                )
            );
        }

        foreach (var foreignKey in scenario.ForeignKeys)
        {
            DbColumnName[] fkColumns = [.. foreignKey.Select(name => new DbColumnName(name))];

            if (scenario.UseDocumentResourceKeyException)
            {
                constraints.Add(
                    new TableConstraint.ForeignKey(
                        $"FK_{TableName}_{ordinal++}",
                        fkColumns,
                        new DbTableName(new DbSchemaName("dms"), "Document"),
                        fkColumns,
                        OnDelete: ReferentialAction.Cascade
                    )
                );
            }
            else
            {
                constraints.Add(
                    new TableConstraint.ForeignKey(
                        $"FK_{TableName}_{ordinal++}",
                        fkColumns,
                        targetTable,
                        fkColumns,
                        OnDelete: ReferentialAction.Cascade
                    )
                );
            }
        }

        var table = new DbTableModel(
            tableName,
            JsonPathExpressionCompiler.Compile("$"),
            new TableKey(
                $"PK_{TableName}",
                [
                    .. scenario.KeyColumns.Select(name => new DbKeyColumn(
                        new DbColumnName(name),
                        ColumnKind.ParentKeyPart
                    )),
                ]
            ),
            columns,
            constraints
        )
        {
            IdentityMetadata = DbTableIdentityMetadata.Empty with
            {
                TableKind = DbTableKind.Collection,
                RootScopeLocatorColumns = [.. scenario.RootLocator.Select(name => new DbColumnName(name))],
            },
        };

        var relationalModel = new RelationalResourceModel(
            resourceKey.Resource,
            schema,
            ResourceStorageKind.RelationalTables,
            table,
            [table],
            [],
            []
        );

        context.ConcreteResourcesInNameOrder.Add(
            new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)
        );
    }
}
