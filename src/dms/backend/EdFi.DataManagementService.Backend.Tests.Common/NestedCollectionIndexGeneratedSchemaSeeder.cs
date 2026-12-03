// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Tests.Common;

/// <summary>
/// One set-based seed command. <see cref="Columns"/> and <see cref="ValueExpressions"/> are parallel and expose
/// exactly what is inserted so tests can assert behavior without parsing SQL text.
/// </summary>
public sealed record NestedCollectionIndexSeedCommand(
    string Label,
    DbTableName Table,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> ValueExpressions,
    int RowsPerDocument,
    string CommandText,
    IReadOnlyList<MaterializedDocumentFixtureSqlParameter> Parameters
);

/// <summary>
/// Bounded, test-only, model-driven seeder for generated schemas (DMS-1722). It derives the rows an owning
/// resource needs for <see cref="NestedCollectionIndexSeed"/> from the derived relational model: only declared
/// stored, required columns are inserted, parent/root identity is copied from the parent row's own value
/// expression, required document references point at minimal prerequisite roots (recursively), and every required
/// descriptor column points at one shared seeded descriptor. Constraints, defaults and triggers stay enabled.
/// This is intentionally not a general schema-to-data generator.
/// </summary>
public static class NestedCollectionIndexGeneratedSchemaSeeder
{
    public static IReadOnlyList<NestedCollectionIndexSeedCommand> BuildCommands(
        NestedCollectionIndexSeed seed,
        DerivedRelationalModelSet modelSet,
        SqlDialect dialect
    )
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(modelSet);

        return new SeedBuilder(seed, modelSet, dialect).Build();
    }

    public static async Task SeedAsync(
        DbConnection connection,
        NestedCollectionIndexSeed seed,
        DerivedRelationalModelSet modelSet,
        SqlDialect dialect,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);

        foreach (var spec in BuildCommands(seed, modelSet, dialect))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = spec.CommandText;
            command.CommandTimeout = 600;

            foreach (var parameterSpec in spec.Parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = parameterSpec.Name;
                parameter.Value = parameterSpec.Value ?? DBNull.Value;
                parameterSpec.ConfigureParameter?.Invoke(parameter);
                command.Parameters.Add(parameter);
            }

            try
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbException exception)
            {
                throw new InvalidOperationException(
                    $"Seeding '{spec.Label}' for fixture '{seed.FixtureName}' failed: {exception.Message}",
                    exception
                );
            }
        }
    }

    private enum Variation
    {
        None,
        PerDocument,
        PerOrdinal,
    }

    private enum ValueKind
    {
        DocumentId,
        CollectionItemId,
        Ordinal,
        ParentCopy,
        ReferenceCopy,
        Descriptor,
        ContentTimestamp,
        ContentVersion,
        Scalar,
    }

    private sealed record ColumnSource(
        ValueKind Kind,
        DbColumnModel Column,
        DbTableName? SourceTable = null,
        DbColumnName? SourceColumn = null,
        long? ReferencedDocumentId = null,
        string? LiteralSql = null,
        bool DocumentUnique = false,
        Variation Variation = Variation.None
    );

    private sealed record TablePlan(
        ConcreteResourceModel Resource,
        DbTableModel Table,
        DbTableName? ParentTable,
        IReadOnlyList<ColumnSource> Columns
    );

    private sealed record RowContext(string DocumentId, string Ordinal, string Instance = "0");

    private sealed class SeedBuilder
    {
        private const int RowsPerChildTable = NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable;
        private static readonly DbTableName _documentTable = new(new DbSchemaName("dms"), "Document");
        private static readonly DbTableName _descriptorTable = new(new DbSchemaName("dms"), "Descriptor");

        private readonly NestedCollectionIndexSeed _seed;
        private readonly DerivedRelationalModelSet _modelSet;
        private readonly SqlDialect _dialect;
        private readonly Dictionary<DbTableName, ConcreteResourceModel> _resourceByTable = [];
        private readonly Dictionary<DbTableName, TablePlan> _plans = [];
        private readonly Dictionary<QualifiedResourceName, long> _prerequisiteDocumentIds = [];
        private readonly HashSet<QualifiedResourceName> _inProgress = [];
        private readonly Dictionary<QualifiedResourceName, long> _perDocumentPrerequisiteBases = [];
        private const long PerDocumentPrerequisiteBase = 300_001;
        private const long PerOrdinalPrerequisiteBase = 250_001;
        private readonly Dictionary<QualifiedResourceName, long> _perOrdinalPrerequisiteBases = [];
        private readonly List<NestedCollectionIndexSeedCommand> _prerequisiteCommands = [];
        private bool _descriptorNeeded;

        public SeedBuilder(
            NestedCollectionIndexSeed seed,
            DerivedRelationalModelSet modelSet,
            SqlDialect dialect
        )
        {
            _seed = seed;
            _modelSet = modelSet;
            _dialect = dialect;

            if (modelSet.Dialect != dialect)
            {
                throw new InvalidOperationException(
                    $"Fixture '{seed.FixtureName}': model set dialect '{modelSet.Dialect}' does not match '{dialect}'."
                );
            }

            foreach (var resource in modelSet.ConcreteResourcesInNameOrder)
            {
                foreach (var table in resource.RelationalModel.TablesInDependencyOrder)
                {
                    _resourceByTable[table.Table] = resource;
                }
            }
        }

        public IReadOnlyList<NestedCollectionIndexSeedCommand> Build()
        {
            var owner = _modelSet.ConcreteResourcesInNameOrder.Single(resource =>
                resource.ResourceKey.Resource == _seed.Resource
            );

            var seededTables = ResolveSeededTables(owner);
            List<NestedCollectionIndexSeedCommand> ownerCommands = [];

            ownerCommands.Add(
                BuildDocumentCommand(
                    "target documents",
                    owner.ResourceKey.ResourceKeyId,
                    _seed.TargetDocumentId,
                    1
                )
            );
            ownerCommands.Add(
                BuildDocumentCommand(
                    "noise documents",
                    owner.ResourceKey.ResourceKeyId,
                    _seed.NoiseStartDocumentId,
                    _seed.NoiseDocumentCount
                )
            );

            foreach (var table in seededTables)
            {
                var plan = GetPlan(owner, table);
                var rows = table.IdentityMetadata.TableKind is DbTableKind.Root or DbTableKind.RootExtension
                    ? 1
                    : RowsPerChildTable;

                ownerCommands.Add(BuildTableCommand(plan, rows, "target", _seed.TargetDocumentId, 1));
                ownerCommands.Add(
                    BuildTableCommand(
                        plan,
                        rows,
                        "noise",
                        _seed.NoiseStartDocumentId,
                        _seed.NoiseDocumentCount,
                        "(d.i + 1)"
                    )
                );
            }

            List<NestedCollectionIndexSeedCommand> commands = [];

            if (_descriptorNeeded)
            {
                commands.AddRange(BuildDescriptorCommands());
            }

            commands.AddRange(_prerequisiteCommands);
            commands.AddRange(ownerCommands);
            return commands;
        }

        private List<DbTableModel> ResolveSeededTables(ConcreteResourceModel owner)
        {
            var byName = owner.RelationalModel.TablesInDependencyOrder.ToDictionary(table => table.Table);
            HashSet<DbTableName> needed = [owner.RelationalModel.Root.Table];

            foreach (var seedCase in _seed.Cases)
            {
                var current = seedCase.Table;

                while (true)
                {
                    needed.Add(current);

                    if (!byName.TryGetValue(current, out var table))
                    {
                        throw new InvalidOperationException(
                            $"Fixture '{_seed.FixtureName}': table '{current}' is not part of {_seed.Resource.ResourceName}."
                        );
                    }

                    var parent = GetPlan(owner, table).ParentTable;

                    if (parent is null)
                    {
                        break;
                    }

                    current = parent.Value;
                }
            }

            return
            [
                .. owner.RelationalModel.TablesInDependencyOrder.Where(table => needed.Contains(table.Table)),
            ];
        }

        private TablePlan GetPlan(ConcreteResourceModel resource, DbTableModel table)
        {
            if (_plans.TryGetValue(table.Table, out var existing))
            {
                return existing;
            }

            var resourceTables = resource
                .RelationalModel.TablesInDependencyOrder.Select(t => t.Table)
                .ToHashSet();
            var isRoot = table.IdentityMetadata.TableKind == DbTableKind.Root;
            TableConstraint.ForeignKey? parentFk = null;

            if (!isRoot)
            {
                var immediate = table.IdentityMetadata.ImmediateParentScopeLocatorColumns;
                parentFk = table
                    .Constraints.OfType<TableConstraint.ForeignKey>()
                    .Where(fk =>
                        fk.TargetTable != table.Table
                        && resourceTables.Contains(fk.TargetTable)
                        && immediate.All(fk.Columns.Contains)
                    )
                    .OrderByDescending(fk =>
                        fk.Columns.Count(table.IdentityMetadata.RootScopeLocatorColumns.Contains)
                    )
                    .ThenBy(fk => fk.Name, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (parentFk is null)
                {
                    throw Fail(
                        table,
                        null,
                        "no parent foreign key within the resource carries the immediate parent locator"
                    );
                }
            }

            Dictionary<DbColumnName, ColumnSource> assigned = [];

            if (parentFk is not null)
            {
                for (var index = 0; index < parentFk.Columns.Count; index++)
                {
                    var column = RequireColumn(table, parentFk.Columns[index]);
                    assigned[column.ColumnName] = new ColumnSource(
                        ValueKind.ParentCopy,
                        column,
                        parentFk.TargetTable,
                        parentFk.TargetColumns[index]
                    );
                }
            }

            var variations =
                resource.ResourceKey.Resource == _seed.Resource
                    ? ChooseVaryingReferences(table, resourceTables, isRoot, parentFk)
                    : [];

            foreach (var foreignKey in table.Constraints.OfType<TableConstraint.ForeignKey>())
            {
                if (
                    ReferenceEquals(foreignKey, parentFk)
                    || foreignKey.TargetTable == _documentTable
                    || resourceTables.Contains(foreignKey.TargetTable)
                )
                {
                    continue;
                }

                var columns = foreignKey.Columns.Select(name => RequireColumn(table, name)).ToArray();

                if (
                    Array.Exists(columns, column =>
                        column.IsNullable || column.Storage is not ColumnStorage.Stored
                    )
                )
                {
                    continue;
                }

                if (foreignKey.TargetTable == _descriptorTable)
                {
                    _descriptorNeeded = true;

                    foreach (var column in columns)
                    {
                        assigned.TryAdd(column.ColumnName, new ColumnSource(ValueKind.Descriptor, column));
                    }

                    continue;
                }

                for (var index = 0; index < columns.Length; index++)
                {
                    if (assigned.ContainsKey(columns[index].ColumnName))
                    {
                        continue;
                    }

                    assigned[columns[index].ColumnName] = ResolveReference(
                        table,
                        columns[index],
                        foreignKey,
                        foreignKey.TargetColumns[index],
                        variations.GetValueOrDefault(foreignKey)
                    );
                }
            }

            List<ColumnSource> ordered = [];

            foreach (var column in table.Columns)
            {
                if (column.Storage is not ColumnStorage.Stored)
                {
                    continue;
                }

                if (assigned.TryGetValue(column.ColumnName, out var source))
                {
                    ordered.Add(source);
                    continue;
                }

                var derived = DeriveColumnSource(table, column, isRoot);

                if (derived is not null)
                {
                    ordered.Add(derived);
                }
            }

            var plan = new TablePlan(resource, table, parentFk?.TargetTable, ordered);
            _plans[table.Table] = plan;
            return plan;
        }

        private ColumnSource? DeriveColumnSource(DbTableModel table, DbColumnModel column, bool isRoot)
        {
            switch (column.Kind)
            {
                case ColumnKind.AuthoritativeContentCreatedAt:
                case ColumnKind.AuthoritativeContentLastModifiedAt:
                    return new ColumnSource(ValueKind.ContentTimestamp, column);
                case ColumnKind.MirroredContentVersion:
                    return new ColumnSource(ValueKind.ContentVersion, column);
                case ColumnKind.CollectionKey:
                    return new ColumnSource(ValueKind.CollectionItemId, column);
                case ColumnKind.Ordinal:
                    return new ColumnSource(ValueKind.Ordinal, column);
                case ColumnKind.ParentKeyPart when isRoot:
                    return new ColumnSource(ValueKind.DocumentId, column);
            }

            if (column.IsNullable)
            {
                return null;
            }

            if (column.Kind is ColumnKind.Scalar)
            {
                if (column.ScalarType is null)
                {
                    throw Fail(table, column, "scalar column has no scalar type");
                }

                var documentUnique = IsDocumentUniqueScalar(column, isRoot);

                return new ColumnSource(ValueKind.Scalar, column, DocumentUnique: documentUnique);
            }

            throw Fail(table, column, $"required column of kind '{column.Kind}' has no value source");
        }

        private ColumnSource ResolveReference(
            DbTableModel table,
            DbColumnModel column,
            TableConstraint.ForeignKey foreignKey,
            DbColumnName targetColumn,
            Variation variation
        )
        {
            // Concrete root target.
            if (_resourceByTable.TryGetValue(foreignKey.TargetTable, out var concrete))
            {
                if (concrete.RelationalModel.Root.Table != foreignKey.TargetTable)
                {
                    throw Fail(table, column, $"references non-root table '{foreignKey.TargetTable}'");
                }

                var documentId = EnsureReferenceTarget(concrete, table, column, variation);
                return new ColumnSource(
                    ValueKind.ReferenceCopy,
                    column,
                    foreignKey.TargetTable,
                    targetColumn,
                    documentId,
                    Variation: variation
                );
            }

            // Abstract identity table target: seed the first concrete member and map via its union arm.
            var abstractTable = _modelSet.AbstractIdentityTablesInNameOrder.SingleOrDefault(info =>
                info.TableModel.Table == foreignKey.TargetTable
            );
            var view = abstractTable is null
                ? null
                : _modelSet.AbstractUnionViewsInNameOrder.SingleOrDefault(candidate =>
                    candidate.AbstractResourceKey.Resource == abstractTable.AbstractResourceKey.Resource
                );

            if (view is null || view.UnionArmsInOrder.Count == 0)
            {
                throw Fail(
                    table,
                    column,
                    $"required reference target '{foreignKey.TargetTable}' is neither a concrete root nor a mapped abstract identity table"
                );
            }

            var arm = view.UnionArmsInOrder[0];
            var member = _modelSet.ConcreteResourcesInNameOrder.SingleOrDefault(resource =>
                resource.ResourceKey.Resource == arm.ConcreteMemberResourceKey.Resource
            );

            if (member is null)
            {
                throw Fail(
                    table,
                    column,
                    $"abstract target '{foreignKey.TargetTable}' member '{arm.ConcreteMemberResourceKey.Resource.ResourceName}' is not a concrete resource"
                );
            }

            var memberDocumentId = EnsureReferenceTarget(member, table, column, variation);
            var outputIndex = view
                .OutputColumnsInSelectOrder.ToList()
                .FindIndex(output => output.ColumnName == targetColumn);

            if (outputIndex < 0)
            {
                throw Fail(
                    table,
                    column,
                    $"abstract target column '{targetColumn.Value}' is not a union view output"
                );
            }

            return arm.ProjectionExpressionsInSelectOrder[outputIndex] switch
            {
                AbstractUnionViewProjectionExpression.SourceColumn source => new ColumnSource(
                    ValueKind.ReferenceCopy,
                    column,
                    arm.FromTable,
                    source.ColumnName,
                    memberDocumentId,
                    Variation: variation
                ),
                AbstractUnionViewProjectionExpression.StringLiteral text => new ColumnSource(
                    ValueKind.ReferenceCopy,
                    column,
                    LiteralSql: $"'{text.Value.Replace("'", "''", StringComparison.Ordinal)}'"
                ),
                AbstractUnionViewProjectionExpression.Int16Literal number => new ColumnSource(
                    ValueKind.ReferenceCopy,
                    column,
                    LiteralSql: number.Value.ToString(CultureInfo.InvariantCulture)
                ),
                _ => throw Fail(table, column, "unsupported abstract union projection"),
            };
        }

        /// <summary>
        /// Chooses, per unique constraint that nothing else makes vary, one required reference to vary: per
        /// document on the resource root (natural keys must differ between documents) or per row ordinal on a
        /// child table (sibling rows must differ). Scalars, descriptors, ordinals and collection keys already vary.
        /// </summary>
        private Dictionary<TableConstraint.ForeignKey, Variation> ChooseVaryingReferences(
            DbTableModel table,
            HashSet<DbTableName> resourceTables,
            bool isRoot,
            TableConstraint.ForeignKey? parentFk
        )
        {
            Dictionary<TableConstraint.ForeignKey, Variation> chosen = [];
            var parentVarying = parentFk
                ?.Columns.Where(name => !table.IdentityMetadata.RootScopeLocatorColumns.Contains(name))
                .ToHashSet()
                ?? [];
            var variation = isRoot ? Variation.PerDocument : Variation.PerOrdinal;
            var candidates = table
                .Constraints.OfType<TableConstraint.ForeignKey>()
                .Where(fk =>
                    fk.TargetTable != _documentTable
                    && fk.TargetTable != _descriptorTable
                    && !resourceTables.Contains(fk.TargetTable)
                    && fk.Columns.All(name =>
                    {
                        var column = RequireColumn(table, name);
                        return !column.IsNullable && column.Storage is ColumnStorage.Stored;
                    })
                )
                .ToList();

            foreach (var unique in table.Constraints.OfType<TableConstraint.Unique>())
            {
                var varies = unique.Columns.Any(name =>
                    parentVarying.Contains(name)
                    || VariesWithoutChoice(RequireColumn(table, name), isRoot)
                    || chosen.Keys.Any(fk => fk.Columns.Contains(name))
                );

                if (varies)
                {
                    continue;
                }

                var fk = candidates.Find(candidate => candidate.Columns.Any(unique.Columns.Contains));

                if (fk is null)
                {
                    throw Fail(
                        table,
                        null,
                        $"unique constraint '{unique.Name}' has no column that can vary per {(isRoot ? "document" : "row")}"
                    );
                }

                chosen[fk] = variation;
            }

            return chosen;
        }

        private static bool VariesWithoutChoice(DbColumnModel column, bool isRoot)
        {
            if (column.Storage is not ColumnStorage.Stored)
            {
                return false;
            }

            if (isRoot)
            {
                return column.Kind == ColumnKind.ParentKeyPart || IsDocumentUniqueScalar(column, true);
            }

            return column.Kind is ColumnKind.CollectionKey or ColumnKind.Ordinal or ColumnKind.DescriptorFk
                || (
                    column.Kind == ColumnKind.Scalar && column.ScalarType is { Kind: not ScalarKind.Boolean }
                );
        }

        private static bool IsDocumentUniqueScalar(DbColumnModel column, bool isRoot)
        {
            if (!isRoot || column.IsNullable || column.Kind != ColumnKind.Scalar || column.ScalarType is null)
            {
                return false;
            }

            return column.ScalarType.Kind is ScalarKind.Int32 or ScalarKind.Int64
                || (
                    column.ScalarType.Kind is ScalarKind.String
                    && (column.ScalarType.MaxLength is null || column.ScalarType.MaxLength >= 12)
                );
        }

        private long EnsureReferenceTarget(
            ConcreteResourceModel prerequisite,
            DbTableModel requiringTable,
            DbColumnModel requiringColumn,
            Variation variation
        ) =>
            variation switch
            {
                Variation.PerDocument => EnsurePerDocumentPrerequisite(
                    prerequisite,
                    requiringTable,
                    requiringColumn
                ),
                Variation.PerOrdinal => EnsurePerOrdinalPrerequisite(
                    prerequisite,
                    requiringTable,
                    requiringColumn
                ),
                _ => EnsurePrerequisite(prerequisite, requiringTable, requiringColumn),
            };

        private long EnsurePerOrdinalPrerequisite(
            ConcreteResourceModel prerequisite,
            DbTableModel requiringTable,
            DbColumnModel requiringColumn
        )
        {
            var name = prerequisite.ResourceKey.Resource;

            if (name == _seed.Resource)
            {
                throw Fail(
                    requiringTable,
                    requiringColumn,
                    $"requires its own resource '{name.ResourceName}' as a prerequisite"
                );
            }

            if (_perOrdinalPrerequisiteBases.TryGetValue(name, out var existing))
            {
                return existing;
            }

            if (!_inProgress.Add(name))
            {
                throw Fail(
                    requiringTable,
                    requiringColumn,
                    $"required-reference cycle through '{name.ResourceName}'"
                );
            }

            var baseId =
                NestedCollectionIndexScenarioCatalog.ResourceBlock(_modelSet, name)
                + PerOrdinalPrerequisiteBase;
            var plan = GetPlan(prerequisite, prerequisite.RelationalModel.Root);

            _prerequisiteCommands.Add(
                BuildDocumentCommand(
                    $"prerequisite {name.ResourceName} per-ordinal documents",
                    prerequisite.ResourceKey.ResourceKeyId,
                    baseId,
                    RowsPerChildTable
                )
            );
            _prerequisiteCommands.Add(
                BuildTableCommand(
                    plan,
                    1,
                    $"prerequisite {name.ResourceName} per-ordinal",
                    baseId,
                    RowsPerChildTable
                )
            );

            _inProgress.Remove(name);
            _perOrdinalPrerequisiteBases[name] = baseId;
            return baseId;
        }

        private long EnsurePerDocumentPrerequisite(
            ConcreteResourceModel prerequisite,
            DbTableModel requiringTable,
            DbColumnModel requiringColumn
        )
        {
            var name = prerequisite.ResourceKey.Resource;

            if (name == _seed.Resource)
            {
                throw Fail(
                    requiringTable,
                    requiringColumn,
                    $"requires its own resource '{name.ResourceName}' as a prerequisite"
                );
            }

            if (_perDocumentPrerequisiteBases.TryGetValue(name, out var existing))
            {
                return existing;
            }

            if (!_inProgress.Add(name))
            {
                throw Fail(
                    requiringTable,
                    requiringColumn,
                    $"required-reference cycle through '{name.ResourceName}'"
                );
            }

            var baseId =
                NestedCollectionIndexScenarioCatalog.ResourceBlock(_modelSet, name)
                + PerDocumentPrerequisiteBase;
            var plan = GetPlan(prerequisite, prerequisite.RelationalModel.Root);

            _prerequisiteCommands.Add(
                BuildDocumentCommand(
                    $"prerequisite {name.ResourceName} per-document documents",
                    prerequisite.ResourceKey.ResourceKeyId,
                    baseId,
                    _seed.TotalDocumentCount
                )
            );
            _prerequisiteCommands.Add(
                BuildTableCommand(
                    plan,
                    1,
                    $"prerequisite {name.ResourceName} per-document",
                    baseId,
                    _seed.TotalDocumentCount
                )
            );

            _inProgress.Remove(name);
            _perDocumentPrerequisiteBases[name] = baseId;
            return baseId;
        }

        private long EnsurePrerequisite(
            ConcreteResourceModel prerequisite,
            DbTableModel requiringTable,
            DbColumnModel requiringColumn
        )
        {
            var name = prerequisite.ResourceKey.Resource;

            if (name == _seed.Resource)
            {
                throw Fail(
                    requiringTable,
                    requiringColumn,
                    $"requires its own resource '{name.ResourceName}' as a prerequisite"
                );
            }

            if (_prerequisiteDocumentIds.TryGetValue(name, out var existing))
            {
                return existing;
            }

            if (!_inProgress.Add(name))
            {
                throw Fail(
                    requiringTable,
                    requiringColumn,
                    $"required-reference cycle through '{name.ResourceName}'"
                );
            }

            var documentId = NestedCollectionIndexScenarioCatalog.ResourceBlock(_modelSet, name) + 1;
            var plan = GetPlan(prerequisite, prerequisite.RelationalModel.Root);

            _prerequisiteCommands.Add(
                BuildDocumentCommand(
                    $"prerequisite {name.ResourceName} document",
                    prerequisite.ResourceKey.ResourceKeyId,
                    documentId,
                    1
                )
            );
            _prerequisiteCommands.Add(
                BuildTableCommand(plan, 1, $"prerequisite {name.ResourceName}", documentId, 1)
            );

            _inProgress.Remove(name);
            _prerequisiteDocumentIds[name] = documentId;
            return documentId;
        }

        private const int DescriptorCount = RowsPerChildTable;

        private IEnumerable<NestedCollectionIndexSeedCommand> BuildDescriptorCommands()
        {
            var descriptor = _modelSet.ConcreteResourcesInNameOrder.FirstOrDefault(resource =>
                resource.StorageKind == ResourceStorageKind.SharedDescriptorTable
            );

            if (descriptor is null)
            {
                throw new InvalidOperationException(
                    $"Fixture '{_seed.FixtureName}': required descriptor columns exist but the model has no descriptor resource."
                );
            }

            var documentId =
                NestedCollectionIndexScenarioCatalog.ResourceBlock(_modelSet, descriptor.ResourceKey.Resource)
                + 1;

            yield return BuildDocumentCommand(
                "shared descriptor documents",
                descriptor.ResourceKey.ResourceKeyId,
                documentId,
                DescriptorCount
            );

            string[] columns =
            [
                "DescriptorId",
                "DocumentId",
                "ResourceKeyId",
                "Namespace",
                "CodeValue",
                "ShortDescription",
            ];
            var pg = _dialect == SqlDialect.Pgsql;
            string[] values =
            [
                "(o.n + 1)",
                "(@documentId + o.n)",
                "@resourceKeyId",
                pg ? "'uri://ed-fi.org/DMS-1722'" : "N'uri://ed-fi.org/DMS-1722'",
                pg ? "('seed' || o.n::text)" : "(N'seed' + CAST(o.n AS nvarchar(10)))",
                pg ? "'seed'" : "N'seed'",
            ];
            var ordinals = pg
                ? $"generate_series(0, {DescriptorCount - 1}) AS o(n)"
                : $"(VALUES {string.Join(", ", Enumerable.Range(0, DescriptorCount).Select(n => $"({n})"))}) AS o(n)";

            var insert =
                $"INSERT INTO {QuoteTable(_descriptorTable)} ({string.Join(", ", columns.Select(Quote))}) "
                + (pg ? "OVERRIDING SYSTEM VALUE " : string.Empty)
                + $"SELECT {string.Join(", ", values)} FROM {ordinals}";
            var text =
                _dialect == SqlDialect.Pgsql
                    ? insert
                    : $"SET IDENTITY_INSERT {QuoteTable(_descriptorTable)} ON; {insert}; SET IDENTITY_INSERT {QuoteTable(_descriptorTable)} OFF;";

            yield return new NestedCollectionIndexSeedCommand(
                "shared descriptors",
                _descriptorTable,
                columns,
                values,
                DescriptorCount,
                text,
                [
                    new MaterializedDocumentFixtureSqlParameter("documentId", documentId),
                    new MaterializedDocumentFixtureSqlParameter(
                        "resourceKeyId",
                        descriptor.ResourceKey.ResourceKeyId
                    ),
                ]
            );
        }

        private NestedCollectionIndexSeedCommand BuildDocumentCommand(
            string label,
            short resourceKeyId,
            long documentBase,
            int count
        )
        {
            var doc = "(@docBase + d.i)";
            string[] columns = ["DocumentId", "DocumentUuid", "ResourceKeyId"];
            var uuid =
                _dialect == SqlDialect.Pgsql
                    ? $"CAST('00000000-0000-0000-0000-' || lpad(to_hex({doc}), 12, '0') AS uuid)"
                    : $"CONVERT(uniqueidentifier, '00000000-0000-0000-0000-' + RIGHT('000000000000' + LOWER(CONVERT(varchar(16), CONVERT(varbinary(8), {doc}), 2)), 12))";
            string[] values = [doc, uuid, "@resourceKeyId"];
            var select = $"SELECT {string.Join(", ", values)} FROM {Series(1)}";
            var insert =
                $"INSERT INTO {QuoteTable(_documentTable)} ({string.Join(", ", columns.Select(Quote))}) "
                + (_dialect == SqlDialect.Pgsql ? "OVERRIDING SYSTEM VALUE " : string.Empty)
                + select;
            var text =
                _dialect == SqlDialect.Pgsql
                    ? insert
                    : $"SET IDENTITY_INSERT {QuoteTable(_documentTable)} ON; {insert}; SET IDENTITY_INSERT {QuoteTable(_documentTable)} OFF;";

            return new NestedCollectionIndexSeedCommand(
                label,
                _documentTable,
                columns,
                values,
                1,
                text,
                [
                    new MaterializedDocumentFixtureSqlParameter("docBase", documentBase),
                    new MaterializedDocumentFixtureSqlParameter("docCount", (long)count),
                    new MaterializedDocumentFixtureSqlParameter("resourceKeyId", resourceKeyId),
                ]
            );
        }

        private NestedCollectionIndexSeedCommand BuildTableCommand(
            TablePlan plan,
            int rowsPerDocument,
            string label,
            long documentBase,
            int documentCount,
            string instance = "0"
        )
        {
            var context = new RowContext("(@docBase + d.i)", "o.n", instance);
            var columns = plan.Columns.Select(source => source.Column.ColumnName.Value).ToArray();
            var values = plan.Columns.Select(source => Expression(plan, source, context)).ToArray();
            var insert =
                $"INSERT INTO {QuoteTable(plan.Table.Table)} ({string.Join(", ", columns.Select(Quote))}) "
                + $"SELECT {string.Join(", ", values)} FROM {Series(rowsPerDocument)}";

            return new NestedCollectionIndexSeedCommand(
                $"{label} {plan.Table.Table}",
                plan.Table.Table,
                columns,
                values,
                rowsPerDocument,
                insert,
                [
                    new MaterializedDocumentFixtureSqlParameter("docBase", documentBase),
                    new MaterializedDocumentFixtureSqlParameter("docCount", (long)documentCount),
                ]
            );
        }

        private string Expression(TablePlan plan, ColumnSource source, RowContext context)
        {
            switch (source.Kind)
            {
                case ValueKind.DocumentId:
                    return context.DocumentId;
                case ValueKind.CollectionItemId:
                    return $"(({context.DocumentId} * 8) + {context.Ordinal} + 1)";
                case ValueKind.Ordinal:
                    return context.Ordinal;
                case ValueKind.Descriptor:
                    return $"({context.Ordinal} + 1)";
                case ValueKind.ContentTimestamp:
                    return _dialect == SqlDialect.Pgsql ? "now()" : "SYSUTCDATETIME()";
                case ValueKind.ContentVersion:
                    return "0";
                case ValueKind.ParentCopy:
                    return ParentCopyExpression(source, context);
                case ValueKind.ReferenceCopy when source.LiteralSql is not null:
                    return source.LiteralSql;
                case ValueKind.ReferenceCopy:
                    return ReferenceCopyExpression(plan, source, context);
                default:
                    return ScalarExpression(plan, source, context);
            }
        }

        private string ParentCopyExpression(ColumnSource source, RowContext context)
        {
            var parent = _plans[source.SourceTable!.Value];
            var parentSource = parent.Columns.Single(candidate =>
                candidate.Column.ColumnName == source.SourceColumn!.Value
            );
            return Expression(parent, parentSource, context);
        }

        private string ReferenceCopyExpression(TablePlan plan, ColumnSource source, RowContext context)
        {
            var target = _plans[source.SourceTable!.Value];
            var targetSource = target.Columns.SingleOrDefault(candidate =>
                candidate.Column.ColumnName == source.SourceColumn!.Value
            );

            if (targetSource is null)
            {
                throw Fail(
                    plan.Table,
                    source.Column,
                    $"referenced column '{source.SourceColumn!.Value.Value}' on '{source.SourceTable}' is not seeded"
                );
            }

            return Expression(
                target,
                targetSource,
                new RowContext(ReferencedDocumentExpression(source, context), "0")
            );
        }

        private static string ReferencedDocumentExpression(ColumnSource source, RowContext context)
        {
            var baseId = source.ReferencedDocumentId!.Value.ToString(CultureInfo.InvariantCulture);

            return source.Variation switch
            {
                Variation.PerDocument => $"({baseId} + {context.Instance})",
                Variation.PerOrdinal => $"({baseId} + {context.Ordinal})",
                _ => baseId,
            };
        }

        private string ScalarExpression(TablePlan plan, ColumnSource source, RowContext context)
        {
            var scalar = source.Column.ScalarType!;
            var variant = source.DocumentUnique ? context.DocumentId : $"({context.Ordinal} + 1)";
            var pg = _dialect == SqlDialect.Pgsql;

            switch (scalar.Kind)
            {
                case ScalarKind.Int16:
                    return $"CAST(({context.Ordinal} + 1) AS smallint)";
                case ScalarKind.Int32:
                    return $"CAST({variant} AS int)";
                case ScalarKind.Int64:
                    return $"CAST({variant} AS bigint)";
                case ScalarKind.Decimal:
                    return DecimalExpression(scalar, context);
                case ScalarKind.Boolean:
                    return pg ? "true" : "CAST(1 AS bit)";
                case ScalarKind.String:
                    return StringExpression(scalar, variant);
                case ScalarKind.Date:
                    return pg
                        ? $"(DATE '2020-01-01' + CAST({context.Ordinal} AS int))"
                        : $"DATEADD(day, {context.Ordinal}, CAST('2020-01-01' AS date))";
                case ScalarKind.DateTime:
                    return pg
                        ? $"(TIMESTAMP '2020-01-01 00:00:00' + ({context.Ordinal} * INTERVAL '1 minute'))"
                        : $"DATEADD(minute, {context.Ordinal}, CAST('2020-01-01T00:00:00' AS datetime2(7)))";
                case ScalarKind.Time:
                    return pg
                        ? $"(TIME '00:00:00' + ({context.Ordinal} * INTERVAL '1 minute'))"
                        : $"DATEADD(minute, {context.Ordinal}, CAST('00:00:00' AS time(7)))";
                default:
                    throw Fail(plan.Table, source.Column, $"unsupported scalar kind '{scalar.Kind}'");
            }
        }

        private static string DecimalExpression(RelationalScalarType scalar, RowContext context)
        {
            var (precision, scale) = scalar.Decimal ?? (18, 4);
            return $"CAST(({context.Ordinal} + 1) AS decimal({precision}, {scale}))";
        }

        private string StringExpression(RelationalScalarType scalar, string variant)
        {
            if (_dialect == SqlDialect.Pgsql)
            {
                var pgType = scalar.MaxLength is int pgMax ? $"varchar({pgMax})" : "varchar";
                return $"CAST({variant} AS {pgType})";
            }

            var length = scalar.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "max";
            return $"CAST({variant} AS nvarchar({length}))";
        }

        private string Series(int rowsPerDocument)
        {
            if (_dialect == SqlDialect.Pgsql)
            {
                return $"generate_series(0, @docCount - 1) AS d(i) CROSS JOIN generate_series(0, {rowsPerDocument - 1}) AS o(n)";
            }

            var rows = string.Join(", ", Enumerable.Range(0, rowsPerDocument).Select(n => $"({n})"));
            return "(SELECT TOP (@docCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i "
                + "FROM sys.all_columns a CROSS JOIN sys.all_columns b) AS d "
                + $"CROSS JOIN (VALUES {rows}) AS o(n)";
        }

        private string Quote(string identifier) =>
            _dialect == SqlDialect.Pgsql
                ? $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
                : $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

        private string QuoteTable(DbTableName table) => $"{Quote(table.Schema.Value)}.{Quote(table.Name)}";

        private InvalidOperationException Fail(DbTableModel table, DbColumnModel? column, string reason) =>
            new(
                $"Fixture '{_seed.FixtureName}', resource {_seed.Resource.ResourceName}, table '{table.Table}'"
                    + (column is null ? string.Empty : $", column '{column.ColumnName.Value}'")
                    + $": {reason}."
            );

        private DbColumnModel RequireColumn(DbTableModel table, DbColumnName name) =>
            table.Columns.SingleOrDefault(column => column.ColumnName == name)
            ?? throw Fail(table, null, $"foreign key column '{name.Value}' is not a model column");
    }
}
