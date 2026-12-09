// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.RelationalModel.Tests.Unit;

internal static class NestedCollectionIndexModelSets
{
    private static readonly ConcurrentDictionary<(string, SqlDialect), DerivedRelationalModelSet> _cache =
        new();

    public static string StartDirectory => TestContext.CurrentContext.TestDirectory;

    public static IEnumerable<TestCaseData> Legs()
    {
        foreach (var fixture in new[] { "ds-5.2", "ds-5.2-tpdm", "sample" })
        {
            foreach (var dialect in new[] { SqlDialect.Pgsql, SqlDialect.Mssql })
            {
                yield return new TestCaseData(fixture, dialect).SetName($"{{m}}({fixture},{dialect})");
            }
        }
    }

    public static DerivedRelationalModelSet Get(string fixture, SqlDialect dialect) =>
        _cache.GetOrAdd((fixture, dialect), key =>
        {
            var root = BackendFixturePaths.GetAuthoritativeFixtureRoot(StartDirectory);
            var schemaSet = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
                Path.Combine(root, key.Item1)
            );

            return DdlPipelineHelpers.BuildDdlEmissionForDialect(schemaSet, key.Item2).ModelSet;
        });

    public static IEnumerable<IGrouping<QualifiedResourceName, NestedCollectionIndexCase>> ByResource(
        string fixture,
        SqlDialect dialect
    ) =>
        NestedCollectionIndexScenarioCatalog
            .LoadCases(StartDirectory, fixture, dialect, Get(fixture, dialect))
            .GroupBy(candidate => candidate.Resource);
}

/// <summary>
/// Pins the exhaustive affected-table case contract and the model-driven seed command contract for DMS-1722.
/// </summary>
[TestFixture]
public class Given_A_NestedCollectionIndexScenarioCatalog
{
    private static readonly Dictionary<string, int> _expectedCounts = new()
    {
        ["ds-5.2"] = 35,
        ["ds-5.2-tpdm"] = 38,
        ["sample"] = 44,
    };

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_covers_every_affected_table_without_duplicates(string fixture, SqlDialect dialect)
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);
        var cases = NestedCollectionIndexScenarioCatalog.LoadCases(
            NestedCollectionIndexModelSets.StartDirectory,
            fixture,
            dialect,
            modelSet
        );

        cases.Should().HaveCount(_expectedCounts[fixture]);
        cases.Select(candidate => candidate.Table).Should().OnlyHaveUniqueItems();
        cases.Select(candidate => (candidate.Resource, candidate.JsonScope)).Should().OnlyHaveUniqueItems();
        cases.Count(candidate => candidate.IsUkCoveredAddition).Should().Be(fixture == "sample" ? 3 : 0);

        // Independent metadata enumeration (not by name) must agree with the recorded cases exactly.
        NestedCollectionIndexScenarioCatalog
            .EnumerateQualifyingTables(modelSet)
            .Select(entry => (entry.Resource, entry.JsonScope, entry.Table))
            .Should()
            .BeEquivalentTo(
                cases.Select(candidate => (candidate.Resource, candidate.JsonScope, candidate.Table))
            );
    }

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_keeps_target_rows_fixed_as_unrelated_documents_grow(string fixture, SqlDialect dialect)
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);

        foreach (var group in NestedCollectionIndexModelSets.ByResource(fixture, dialect))
        {
            var low = NestedCollectionIndexScenarioCatalog.BuildSeed(
                NestedCollectionIndexModelSets.StartDirectory,
                fixture,
                group.Key,
                modelSet,
                NestedCollectionIndexScenarioCatalog.LowDocumentCount
            );
            var high = NestedCollectionIndexScenarioCatalog.BuildSeed(
                NestedCollectionIndexModelSets.StartDirectory,
                fixture,
                group.Key,
                modelSet,
                NestedCollectionIndexScenarioCatalog.HighDocumentCount
            );

            high.TargetDocumentId.Should().Be(low.TargetDocumentId);
            low.NoiseDocumentCount.Should().Be(NestedCollectionIndexScenarioCatalog.LowDocumentCount - 1);
            high.NoiseDocumentCount.Should().Be(NestedCollectionIndexScenarioCatalog.HighDocumentCount - 1);
            (high.NoiseStartDocumentId - high.TargetDocumentId)
                .Should()
                .BeGreaterThan(0)
                .And.BeLessThan(NestedCollectionIndexScenarioCatalog.ResourceBlockSize);
            (high.NoiseStartDocumentId + high.NoiseDocumentCount)
                .Should()
                .BeLessThan(
                    NestedCollectionIndexScenarioCatalog.ResourceBlock(modelSet, group.Key)
                        + NestedCollectionIndexScenarioCatalog.ResourceBlockSize
                );

            foreach (var seed in new[] { low, high })
            {
                var commands = NestedCollectionIndexGeneratedSchemaSeeder.BuildCommands(
                    seed,
                    modelSet,
                    dialect
                );

                foreach (var seedCase in group)
                {
                    var target = commands.Single(command =>
                        command.Table == seedCase.Table
                        && command.Label.StartsWith("target ", StringComparison.Ordinal)
                    );

                    target
                        .RowsPerDocument.Should()
                        .Be(NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable);
                    target
                        .Parameters.Single(p => p.Name == "docBase")
                        .Value.Should()
                        .Be(seed.TargetDocumentId);
                    target.Parameters.Single(p => p.Name == "docCount").Value.Should().Be(1L);
                }
            }
        }
    }

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_assigns_distinct_resource_target_and_noise_ids(string fixture, SqlDialect dialect)
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);
        var seeds = NestedCollectionIndexModelSets
            .ByResource(fixture, dialect)
            .Select(group =>
                NestedCollectionIndexScenarioCatalog.BuildSeed(
                    NestedCollectionIndexModelSets.StartDirectory,
                    fixture,
                    group.Key,
                    modelSet,
                    NestedCollectionIndexScenarioCatalog.HighDocumentCount
                )
            )
            .ToArray();

        seeds.Select(seed => seed.TargetDocumentId).Should().OnlyHaveUniqueItems();
        seeds.Select(seed => seed.NoiseStartDocumentId).Should().OnlyHaveUniqueItems();
        seeds
            .Should()
            .OnlyContain(seed =>
                seed.TargetDocumentId
                    == NestedCollectionIndexScenarioCatalog.ResourceBlock(modelSet, seed.Resource)
                        + NestedCollectionIndexScenarioCatalog.TargetDocumentBase
                && seed.NoiseStartDocumentId
                    == NestedCollectionIndexScenarioCatalog.ResourceBlock(modelSet, seed.Resource)
                        + NestedCollectionIndexScenarioCatalog.NoiseDocumentBase
            );

        // Resource blocks never collide with another resource's target/noise ranges.
        var ranges = seeds
            .Select(seed => (seed.TargetDocumentId, End: seed.NoiseStartDocumentId + seed.NoiseDocumentCount))
            .OrderBy(range => range.TargetDocumentId)
            .ToArray();

        for (var index = 1; index < ranges.Length; index++)
        {
            ranges[index].TargetDocumentId.Should().BeGreaterThan(ranges[index - 1].End);
        }
    }

    [Test]
    public void It_resolves_postgresql_shortened_names_by_resource_and_scope()
    {
        var resource = new QualifiedResourceName("Ed-Fi", "StudentEducationOrganizationAssociation");
        const string scope = "$.studentCharacteristics[*]._ext.sample";

        var pgsql = NestedCollectionIndexScenarioCatalog
            .LoadCases(
                NestedCollectionIndexModelSets.StartDirectory,
                "sample",
                SqlDialect.Pgsql,
                NestedCollectionIndexModelSets.Get("sample", SqlDialect.Pgsql)
            )
            .Single(candidate => candidate.Resource == resource && candidate.JsonScope == scope);
        var mssql = NestedCollectionIndexScenarioCatalog
            .LoadCases(
                NestedCollectionIndexModelSets.StartDirectory,
                "sample",
                SqlDialect.Mssql,
                NestedCollectionIndexModelSets.Get("sample", SqlDialect.Mssql)
            )
            .Single(candidate => candidate.Resource == resource && candidate.JsonScope == scope);

        pgsql.Table.Name.Should().Be("StudentEducationOrganizationAssociationExtensionStud_bc907717e8");
        pgsql.Table.Name.Length.Should().BeLessThanOrEqualTo(63);
        mssql.Table.Name.Should().Be("StudentEducationOrganizationAssociationExtensionStudentCharacteristic");
        pgsql.IsUkCoveredAddition.Should().BeTrue();
        pgsql.JsonScope.Should().Be(mssql.JsonScope);
    }

    [Test]
    public void It_rejects_a_case_leg_recorded_for_the_other_dialect()
    {
        var act = () =>
            NestedCollectionIndexScenarioCatalog.LoadCases(
                NestedCollectionIndexModelSets.StartDirectory,
                "sample",
                SqlDialect.Mssql,
                NestedCollectionIndexModelSets.Get("sample", SqlDialect.Pgsql)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*dialect*");
    }

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_rejects_unmapped_required_reference_values(string fixture, SqlDialect dialect)
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);
        var resourcesWithPrerequisites = NestedCollectionIndexModelSets
            .ByResource(fixture, dialect)
            .Select(group =>
                (
                    Seed: NestedCollectionIndexScenarioCatalog.BuildSeed(
                        NestedCollectionIndexModelSets.StartDirectory,
                        fixture,
                        group.Key,
                        modelSet,
                        NestedCollectionIndexScenarioCatalog.LowDocumentCount
                    ),
                    Prerequisites: NestedCollectionIndexGeneratedSchemaSeeder
                        .BuildCommands(
                            NestedCollectionIndexScenarioCatalog.BuildSeed(
                                NestedCollectionIndexModelSets.StartDirectory,
                                fixture,
                                group.Key,
                                modelSet,
                                NestedCollectionIndexScenarioCatalog.LowDocumentCount
                            ),
                            modelSet,
                            dialect
                        )
                        .Where(command => command.Label.StartsWith("prerequisite ", StringComparison.Ordinal))
                        .Select(command => command.Table)
                        .Where(table => table.Schema.Value != "dms")
                        .ToArray()
                )
            )
            .Where(entry => entry.Prerequisites.Length > 0)
            .ToArray();

        resourcesWithPrerequisites.Should().NotBeEmpty("at least one owning resource requires a reference");

        var (seed, prerequisiteTables) = resourcesWithPrerequisites[0];
        var removedTable = prerequisiteTables[0];
        var reduced = modelSet with
        {
            ConcreteResourcesInNameOrder =
            [
                .. modelSet.ConcreteResourcesInNameOrder.Where(resource =>
                    resource.RelationalModel.Root.Table != removedTable
                ),
            ],
        };

        var act = () => NestedCollectionIndexGeneratedSchemaSeeder.BuildCommands(seed, reduced, dialect);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{fixture}*{seed.Resource.ResourceName}*column*");
    }

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_preserves_parent_root_identity_when_replicating_rows(string fixture, SqlDialect dialect)
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);

        foreach (var group in NestedCollectionIndexModelSets.ByResource(fixture, dialect))
        {
            var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                NestedCollectionIndexModelSets.StartDirectory,
                fixture,
                group.Key,
                modelSet,
                NestedCollectionIndexScenarioCatalog.LowDocumentCount
            );
            var commands = NestedCollectionIndexGeneratedSchemaSeeder
                .BuildCommands(seed, modelSet, dialect)
                .Where(command => command.Label.StartsWith("target ", StringComparison.Ordinal))
                .ToDictionary(command => command.Table);
            var resourceModel = modelSet.ConcreteResourcesInNameOrder.Single(resource =>
                resource.ResourceKey.Resource == group.Key
            );
            var rootCommand = commands[resourceModel.RelationalModel.Root.Table];

            foreach (var seedCase in group)
            {
                var child = commands[seedCase.Table];
                var table = resourceModel.RelationalModel.TablesInDependencyOrder.Single(t =>
                    t.Table == seedCase.Table
                );
                var foreignKey = table
                    .Constraints.OfType<TableConstraint.ForeignKey>()
                    .Single(fk =>
                        fk.Columns.SequenceEqual(seedCase.OriginalForeignKeyColumns)
                        && fk.TargetTable == seedCase.ParentTable
                    );
                var parent = commands[seedCase.ParentTable];

                for (var index = 0; index < foreignKey.Columns.Count; index++)
                {
                    var childExpression = Expression(child, foreignKey.Columns[index].Value);
                    var parentExpression = Expression(parent, foreignKey.TargetColumns[index].Value);

                    childExpression
                        .Should()
                        .Be(
                            parentExpression,
                            $"{seedCase.Table} must copy '{foreignKey.TargetColumns[index].Value}' from {seedCase.ParentTable}"
                        );
                }

                foreach (var locator in seedCase.RootLocatorColumns)
                {
                    Expression(child, locator.Value)
                        .Should()
                        .Be(Expression(rootCommand, "DocumentId"), $"{seedCase.Table}.{locator.Value}");
                }
            }
        }
    }

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_inserts_only_declared_stored_columns_in_dependency_order(
        string fixture,
        SqlDialect dialect
    )
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);
        var tables = modelSet
            .ConcreteResourcesInNameOrder.SelectMany(resource =>
                resource.RelationalModel.TablesInDependencyOrder
            )
            .DistinctBy(table => table.Table)
            .ToDictionary(table => table.Table);

        foreach (var group in NestedCollectionIndexModelSets.ByResource(fixture, dialect))
        {
            var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                NestedCollectionIndexModelSets.StartDirectory,
                fixture,
                group.Key,
                modelSet,
                NestedCollectionIndexScenarioCatalog.LowDocumentCount
            );
            var commands = NestedCollectionIndexGeneratedSchemaSeeder.BuildCommands(seed, modelSet, dialect);

            foreach (var command in commands.Where(command => command.Table.Schema.Value != "dms"))
            {
                var table = tables[command.Table];

                command.Columns.Should().OnlyHaveUniqueItems($"{command.Label} columns");
                command.Columns.Should().HaveSameCount(command.ValueExpressions);

                foreach (var name in command.Columns)
                {
                    var column = table.Columns.Single(candidate => candidate.ColumnName.Value == name);

                    column.Storage.Should().BeOfType<ColumnStorage.Stored>($"{command.Label}.{name}");
                    (column.IsNullable && column.Kind == ColumnKind.Scalar)
                        .Should()
                        .BeFalse($"{command.Label}.{name} is a nullable value that must not be inserted");
                }
            }

            // Documents precede rows; parents and prerequisite roots precede their children and referrers.
            var firstTableIndex = commands.ToList().FindIndex(command => command.Table.Schema.Value != "dms");
            commands
                .Take(firstTableIndex)
                .Should()
                .OnlyContain(command => command.Table.Schema.Value == "dms");

            var positions = new Dictionary<DbTableName, int>();

            for (var index = 0; index < commands.Count; index++)
            {
                positions.TryAdd(commands[index].Table, index);
            }

            foreach (var command in commands.Where(command => command.Table.Schema.Value != "dms"))
            {
                var table = tables[command.Table];

                foreach (var foreignKey in table.Constraints.OfType<TableConstraint.ForeignKey>())
                {
                    if (
                        foreignKey.TargetTable != table.Table
                        && positions.TryGetValue(foreignKey.TargetTable, out var targetPosition)
                        && foreignKey.Columns.All(column => command.Columns.Contains(column.Value))
                    )
                    {
                        targetPosition
                            .Should()
                            .BeLessThan(
                                commands.ToList().IndexOf(command),
                                $"{command.Label} references {foreignKey.TargetTable}"
                            );
                    }
                }
            }
        }
    }

    [TestCaseSource(typeof(NestedCollectionIndexModelSets), nameof(NestedCollectionIndexModelSets.Legs))]
    public void It_does_not_treat_collection_sequences_as_identity_columns(string fixture, SqlDialect dialect)
    {
        var modelSet = NestedCollectionIndexModelSets.Get(fixture, dialect);

        foreach (var group in NestedCollectionIndexModelSets.ByResource(fixture, dialect))
        {
            var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                NestedCollectionIndexModelSets.StartDirectory,
                fixture,
                group.Key,
                modelSet,
                NestedCollectionIndexScenarioCatalog.LowDocumentCount
            );
            var commands = NestedCollectionIndexGeneratedSchemaSeeder.BuildCommands(seed, modelSet, dialect);

            foreach (var command in commands)
            {
                var identityInsert =
                    command.CommandText.Contains("OVERRIDING SYSTEM VALUE", StringComparison.Ordinal)
                    || command.CommandText.Contains("IDENTITY_INSERT", StringComparison.Ordinal);

                // Only dms.Document and dms.Descriptor have real identity columns.
                identityInsert.Should().Be(command.Table.Schema.Value == "dms", command.Label);
            }

            foreach (
                var seedCase in group.Where(candidate =>
                    candidate.JsonScope.EndsWith("[*]", StringComparison.Ordinal)
                )
            )
            {
                var command = commands.First(candidate =>
                    candidate.Table == seedCase.Table
                    && candidate.Label.StartsWith("target ", StringComparison.Ordinal)
                );

                if (command.Columns.Contains("CollectionItemId"))
                {
                    // Explicit deterministic collection ids (sequence-backed default is simply not used).
                    Expression(command, "CollectionItemId").Should().Contain("* 8");
                }
            }
        }
    }

    private static string Expression(NestedCollectionIndexSeedCommand command, string column)
    {
        var index = command.Columns.ToList().IndexOf(column);
        index.Should().BeGreaterThanOrEqualTo(0, $"{command.Label} must insert '{column}'");
        return command.ValueExpressions[index];
    }
}
