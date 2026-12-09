// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Tests.Common;

/// <summary>
/// One table whose FK support index is root-leading after DMS-1722. Names are resolved against the actual
/// dialect-specific derived model (including PostgreSQL identifier shortening).
/// </summary>
public sealed record NestedCollectionIndexCase(
    string FixtureName,
    QualifiedResourceName Resource,
    string JsonScope,
    DbTableName Table,
    IReadOnlyList<DbColumnName> RootLocatorColumns,
    IReadOnlyList<DbColumnName> OriginalForeignKeyColumns,
    DbTableName ParentTable,
    bool IsUkCoveredAddition,
    long TargetDocumentId
);

/// <summary>
/// Deterministic seed description for one owning resource: one target document plus unrelated noise documents.
/// The seed is realized by <see cref="NestedCollectionIndexGeneratedSchemaSeeder"/>.
/// </summary>
public sealed record NestedCollectionIndexSeed(
    string FixtureName,
    QualifiedResourceName Resource,
    long TargetDocumentId,
    long NoiseStartDocumentId,
    int NoiseDocumentCount,
    int TotalDocumentCount,
    IReadOnlyList<NestedCollectionIndexCase> Cases
);

/// <summary>
/// Loads the exhaustive affected-table case list for the DMS-1722 root-leading support-index plan tests and
/// derives deterministic per-resource seed identities.
/// </summary>
public static class NestedCollectionIndexScenarioCatalog
{
    public const int LowDocumentCount = 2_000;
    public const int HighDocumentCount = 20_000;
    public const long TargetDocumentBase = 100_001;
    public const long NoiseDocumentBase = 200_001;
    public const int TargetRowsPerAffectedTable = 4;
    public const long ResourceBlockSize = 1_000_000;

    private const string CasesRelativePath = "src/dms/backend/Fixtures/nested-collection-indexes/cases.json";

    /// <summary>
    /// First ID of the resource's block: resource ordinal (1-based, project/name ordinal order) times one million.
    /// The target uses block+100001 and noise starts at block+200001. Shared prerequisites use block+1;
    /// per-ordinal prerequisites start at block+250001, and per-document prerequisites at block+300001
    /// (through block+320000 at HighDocumentCount). These allocations are disjoint.
    /// </summary>
    public static long ResourceBlock(DerivedRelationalModelSet modelSet, QualifiedResourceName resource)
    {
        ArgumentNullException.ThrowIfNull(modelSet);

        var ordered = modelSet
            .ConcreteResourcesInNameOrder.Select(model => model.ResourceKey.Resource)
            .OrderBy(name => name.ProjectName, StringComparer.Ordinal)
            .ThenBy(name => name.ResourceName, StringComparer.Ordinal)
            .ToList();

        var index = ordered.IndexOf(resource);

        if (index < 0)
        {
            throw new InvalidOperationException(
                $"Resource '{resource.ProjectName}.{resource.ResourceName}' is not a concrete resource of the model set."
            );
        }

        return (index + 1) * ResourceBlockSize;
    }

    public static long TargetDocumentId(DerivedRelationalModelSet modelSet, QualifiedResourceName resource) =>
        ResourceBlock(modelSet, resource) + TargetDocumentBase;

    /// <summary>
    /// Loads and validates the recorded cases for the fixture and the dialect of <paramref name="modelSet"/>.
    /// </summary>
    public static IReadOnlyList<NestedCollectionIndexCase> LoadCases(
        string startDirectory,
        string fixtureName,
        SqlDialect dialect,
        DerivedRelationalModelSet modelSet
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixtureName);
        ArgumentNullException.ThrowIfNull(modelSet);

        if (modelSet.Dialect != dialect)
        {
            throw new InvalidOperationException(
                $"Fixture '{fixtureName}': model set dialect '{modelSet.Dialect}' does not match requested dialect '{dialect}'."
            );
        }

        var dialectKey = dialect == SqlDialect.Pgsql ? "pgsql" : "mssql";
        var path = FixturePathResolver.ResolveRepositoryRelativePath(startDirectory, CasesRelativePath);
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var leg = document
            .RootElement.GetProperty("legs")
            .EnumerateArray()
            .SingleOrDefault(candidate =>
                candidate.GetProperty("fixture").GetString() == fixtureName
                && candidate.GetProperty("dialect").GetString() == dialectKey
            );

        if (leg.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                $"Fixture '{fixtureName}' has no recorded '{dialectKey}' leg in '{path}'."
            );
        }

        List<NestedCollectionIndexCase> cases = [];
        HashSet<(QualifiedResourceName, string)> seen = [];

        foreach (var entry in leg.GetProperty("cases").EnumerateArray())
        {
            var resource = new QualifiedResourceName(
                entry.GetProperty("project").GetString()!,
                entry.GetProperty("resource").GetString()!
            );
            var scope = entry.GetProperty("scope").GetString()!;
            var context =
                $"Fixture '{fixtureName}' ({dialectKey}) {resource.ProjectName}.{resource.ResourceName} {scope}";

            if (!seen.Add((resource, scope)))
            {
                throw new InvalidOperationException($"{context}: duplicate case.");
            }

            var resourceModel = modelSet.ConcreteResourcesInNameOrder.SingleOrDefault(model =>
                model.ResourceKey.Resource == resource
            );

            if (resourceModel is null)
            {
                throw new InvalidOperationException($"{context}: resource is missing from the model set.");
            }

            var matches = resourceModel
                .RelationalModel.TablesInDependencyOrder.Where(table =>
                    string.Equals(table.JsonScope.Canonical, scope, StringComparison.Ordinal)
                )
                .ToArray();

            if (matches.Length != 1)
            {
                throw new InvalidOperationException(
                    $"{context}: expected exactly one table for the scope but found {matches.Length}."
                );
            }

            var table = matches[0];
            var recordedTable = new DbTableName(
                new DbSchemaName(entry.GetProperty("schema").GetString()!),
                entry.GetProperty("table").GetString()!
            );

            if (table.Table != recordedTable)
            {
                throw new InvalidOperationException(
                    $"{context}: model table '{table.Table}' differs from recorded '{recordedTable}'; wrong dialect or model."
                );
            }

            var locators = ReadColumns(entry.GetProperty("rootLocators"));
            var fkColumns = ReadColumns(entry.GetProperty("foreignKeyColumns"));
            var parentTable = new DbTableName(
                new DbSchemaName(entry.GetProperty("parentSchema").GetString()!),
                entry.GetProperty("parentTable").GetString()!
            );

            if (!table.IdentityMetadata.RootScopeLocatorColumns.SequenceEqual(locators))
            {
                throw new InvalidOperationException(
                    $"{context}: root locator columns differ from the model."
                );
            }

            var foreignKey = table
                .Constraints.OfType<TableConstraint.ForeignKey>()
                .SingleOrDefault(candidate =>
                    candidate.Columns.SequenceEqual(fkColumns) && candidate.TargetTable == parentTable
                );

            if (foreignKey is null)
            {
                throw new InvalidOperationException(
                    $"{context}: original foreign key [{string.Join(", ", fkColumns.Select(c => c.Value))}] to '{parentTable}' is absent from the model."
                );
            }

            var missing = locators
                .Concat(fkColumns)
                .Where(column => table.Columns.All(c => c.ColumnName != column));

            if (missing.Any())
            {
                throw new InvalidOperationException(
                    $"{context}: absent mapped column '{missing.First().Value}'."
                );
            }

            cases.Add(
                new NestedCollectionIndexCase(
                    fixtureName,
                    resource,
                    scope,
                    table.Table,
                    locators,
                    fkColumns,
                    parentTable,
                    entry.GetProperty("ukCoveredAddition").GetBoolean(),
                    TargetDocumentId(modelSet, resource)
                )
            );
        }

        return cases;
    }

    /// <summary>
    /// Independently enumerates every non-root table with an FK that contains the complete root locator but is not
    /// already locator-leading. This is the metadata rule the production derivation applies, evaluated here without
    /// shortened-name matching so the recorded cases can be checked for exhaustiveness.
    /// </summary>
    public static IReadOnlyList<(
        QualifiedResourceName Resource,
        string JsonScope,
        DbTableName Table
    )> EnumerateQualifyingTables(DerivedRelationalModelSet modelSet)
    {
        ArgumentNullException.ThrowIfNull(modelSet);

        List<(QualifiedResourceName, string, DbTableName)> result = [];

        foreach (var resource in modelSet.ConcreteResourcesInNameOrder)
        {
            foreach (var table in resource.RelationalModel.TablesInDependencyOrder)
            {
                var locator = table.IdentityMetadata.RootScopeLocatorColumns;

                if (table.IdentityMetadata.TableKind == DbTableKind.Root || locator.Count == 0)
                {
                    continue;
                }

                var qualifies = table
                    .Constraints.OfType<TableConstraint.ForeignKey>()
                    .Any(fk =>
                        locator.All(fk.Columns.Contains)
                        && !fk.Columns.Take(locator.Count).SequenceEqual(locator)
                    );

                if (qualifies)
                {
                    result.Add((resource.ResourceKey.Resource, table.JsonScope.Canonical, table.Table));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the deterministic seed for one owning resource. <paramref name="totalDocumentCount"/> includes the
    /// target document; the remaining documents are unrelated noise documents.
    /// </summary>
    public static NestedCollectionIndexSeed BuildSeed(
        string startDirectory,
        string fixtureName,
        QualifiedResourceName resource,
        DerivedRelationalModelSet modelSet,
        int totalDocumentCount
    )
    {
        if (totalDocumentCount < 2)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalDocumentCount),
                totalDocumentCount,
                "At least the target and one noise document are required."
            );
        }

        var cases = LoadCases(startDirectory, fixtureName, modelSet.Dialect, modelSet)
            .Where(candidate => candidate.Resource == resource)
            .ToArray();

        if (cases.Length == 0)
        {
            throw new InvalidOperationException(
                $"Fixture '{fixtureName}' has no recorded cases for {resource.ProjectName}.{resource.ResourceName}."
            );
        }

        var block = ResourceBlock(modelSet, resource);

        return new NestedCollectionIndexSeed(
            fixtureName,
            resource,
            block + TargetDocumentBase,
            block + NoiseDocumentBase,
            totalDocumentCount - 1,
            totalDocumentCount,
            cases
        );
    }

    private static DbColumnName[] ReadColumns(JsonElement array) =>
        [.. array.EnumerateArray().Select(element => new DbColumnName(element.GetString()!))];
}
