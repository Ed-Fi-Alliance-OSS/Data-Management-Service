// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Compiles page-batched descriptor URI projection plans from
/// <see cref="RelationalResourceModel.DescriptorEdgeSources" />.
/// </summary>
internal sealed class DescriptorProjectionPlanCompiler(SqlDialect dialect)
{
    private static readonly DbTableName _descriptorTable = new(new DbSchemaName("dms"), "Descriptor");
    private static readonly DbColumnName _descriptorIdProjectionColumn = new("DescriptorId");

    private readonly ISqlDialect _sqlDialect = SqlDialectFactory.Create(dialect);
    private readonly IPlanSqlDialect _planSqlDialect = PlanSqlDialectFactory.Create(dialect);

    public IReadOnlyList<DescriptorProjectionPlan> Compile(
        RelationalResourceModel resourceModel,
        KeysetTableContract keysetTable,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName,
        IReadOnlyDictionary<DbTableName, IReadOnlyDictionary<DbColumnName, int>> columnOrdinalsByTable
    )
    {
        ArgumentNullException.ThrowIfNull(resourceModel);
        ArgumentNullException.ThrowIfNull(keysetTable);
        ArgumentNullException.ThrowIfNull(tablesByName);
        ArgumentNullException.ThrowIfNull(columnOrdinalsByTable);

        if (resourceModel.DescriptorEdgeSources.Count == 0)
        {
            return [];
        }

        var deduplicatedSqlSources = CompileDeduplicatedSqlSources(resourceModel, tablesByName);

        var compiledSources = resourceModel
            .DescriptorEdgeSources.Select(edgeSource =>
            {
                var columnOrdinals = ProjectionMetadataResolver.ResolveHydrationColumnOrdinalsOrThrow(
                    edgeSource.Table,
                    columnOrdinalsByTable,
                    missingTable => new InvalidOperationException(
                        $"Cannot compile descriptor projection plan for '{missingTable}': owning table is not present in TablesInDependencyOrder."
                    )
                );

                return new DescriptorProjectionSource(
                    DescriptorValuePath: edgeSource.DescriptorValuePath,
                    Table: edgeSource.Table,
                    DescriptorResource: edgeSource.DescriptorResource,
                    DescriptorIdColumnOrdinal: ProjectionMetadataResolver.ResolveHydrationColumnOrdinalOrThrow(
                        columnOrdinals,
                        edgeSource.FkColumn,
                        missingColumn => new InvalidOperationException(
                            $"Cannot compile descriptor projection plan for '{edgeSource.Table}': descriptor edge source '{edgeSource.DescriptorValuePath.Canonical}' FK column '{missingColumn.Value}' does not exist in hydration select-list columns."
                        )
                    )
                );
            })
            .ToArray();

        return
        [
            new DescriptorProjectionPlan(
                SelectByKeysetSql: EmitSelectByKeysetSql(deduplicatedSqlSources, keysetTable),
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: compiledSources,
                SelectBySingleDocumentSql: _planSqlDialect.SupportsSingleDocumentHydration
                    ? EmitSelectBySingleDocumentSql(deduplicatedSqlSources)
                    : null
            ),
        ];
    }

    private static IReadOnlyList<DescriptorProjectionSqlSource> CompileDeduplicatedSqlSources(
        RelationalResourceModel resourceModel,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName
    )
    {
        var tableDependencyOrder = resourceModel
            .TablesInDependencyOrder.Select((table, index) => (table.Table, index))
            .ToDictionary(entry => entry.Table, entry => entry.index);
        Dictionary<DescriptorProjectionSqlSourceKey, DescriptorProjectionSqlSource> sqlSourcesByKey = [];

        foreach (var edgeSource in resourceModel.DescriptorEdgeSources)
        {
            var tableModel = ProjectionMetadataResolver.ResolveTableModelOrThrow(
                edgeSource.Table,
                tablesByName,
                missingTable => new InvalidOperationException(
                    $"Cannot compile descriptor projection plan for '{missingTable}': owning table is not present in TablesInDependencyOrder."
                )
            );
            var storageColumn = ResolveStorageColumnOrThrow(tableModel, edgeSource);
            var sqlSource = new DescriptorProjectionSqlSource(
                TableModel: tableModel,
                StorageColumn: storageColumn,
                TableDependencyOrdinal: ResolveTableDependencyOrdinalOrThrow(
                    tableDependencyOrder,
                    edgeSource.Table
                ),
                StorageColumnOrdinal: ProjectionMetadataResolver.ResolveTableColumnOrdinalOrThrow(
                    tableModel,
                    storageColumn,
                    missingColumn => new InvalidOperationException(
                        $"Cannot compile descriptor projection plan for '{tableModel.Table}': descriptor edge source '{edgeSource.DescriptorValuePath.Canonical}' storage column '{missingColumn.Value}' does not exist in table columns."
                    )
                )
            );

            sqlSourcesByKey.TryAdd(
                new DescriptorProjectionSqlSourceKey(edgeSource.Table, storageColumn),
                sqlSource
            );
        }

        return sqlSourcesByKey
            .Values.OrderBy(source => source.TableDependencyOrdinal)
            .ThenBy(source => source.StorageColumnOrdinal)
            .ToArray();
    }

    private string EmitSelectByKeysetSql(
        IReadOnlyList<DescriptorProjectionSqlSource> sqlSources,
        KeysetTableContract keysetTable
    )
    {
        return EmitSelectSql(sqlSources, ProjectionSourceFilter.Keyset(keysetTable));
    }

    private string EmitSelectBySingleDocumentSql(IReadOnlyList<DescriptorProjectionSqlSource> sqlSources)
    {
        return EmitSelectSql(sqlSources, ProjectionSourceFilter.SingleDocument);
    }

    private string EmitSelectSql(
        IReadOnlyList<DescriptorProjectionSqlSource> sqlSources,
        ProjectionSourceFilter sourceFilter
    )
    {
        const string projectionAlias = "p";

        var descriptorAlias = PlanNamingConventions.GetFixedAlias(PlanSqlAliasRole.Descriptor);
        var tableAliasAllocator = PlanNamingConventions.CreateTableAliasAllocator();
        var sourceGroups = BuildSourceGroups(sqlSources);
        var writer = new SqlWriter(_sqlDialect);

        writer.AppendLine("SELECT");

        using (writer.Indent())
        {
            writer
                .Append($"{projectionAlias}.")
                .AppendQuoted(_descriptorIdProjectionColumn.Value)
                .AppendLine(",");
            var namespaceColumn = $"{descriptorAlias}.{_sqlDialect.QuoteIdentifier("Namespace")}";
            var codeValueColumn = $"{descriptorAlias}.{_sqlDialect.QuoteIdentifier("CodeValue")}";
            writer
                .Append(
                    dialect switch
                    {
                        SqlDialect.Pgsql => $"{namespaceColumn} || '#' || {codeValueColumn}",
                        SqlDialect.Mssql => $"{namespaceColumn} + N'#' + {codeValueColumn}",
                        _ => throw new NotSupportedException($"Unsupported SQL dialect '{dialect}'."),
                    }
                )
                .Append(" AS ")
                .AppendQuoted("Uri")
                .AppendLine();
        }

        writer.AppendLine("FROM");

        using (writer.Indent())
        {
            writer.AppendLine("(");

            using (writer.Indent())
            {
                for (var index = 0; index < sourceGroups.Count; index++)
                {
                    ProjectionSourceBranchSql.Append(
                        writer,
                        _planSqlDialect,
                        sourceGroups[index],
                        tableAliasAllocator.AllocateNextSourceAliases(),
                        _descriptorIdProjectionColumn,
                        sourceFilter,
                        emitDistinct: sourceGroups.Count == 1,
                        "descriptor projection plan"
                    );

                    if (index + 1 < sourceGroups.Count)
                    {
                        writer.AppendLine("UNION");
                    }
                }
            }

            writer.AppendLine($") {projectionAlias}");
        }

        writer.Append("INNER JOIN ").AppendTable(_descriptorTable).Append($" {descriptorAlias} ON ");
        AppendQualifiedColumn(writer, descriptorAlias, _descriptorIdProjectionColumn);
        writer.Append(" = ");
        writer.Append($"{projectionAlias}.").AppendQuoted(_descriptorIdProjectionColumn.Value).AppendLine();
        writer.AppendLine("ORDER BY");

        using (writer.Indent())
        {
            writer.Append($"{projectionAlias}.").AppendQuoted(_descriptorIdProjectionColumn.Value);
            writer.AppendLine(" ASC");
        }

        if (sourceFilter.KeysetTable is null)
        {
            writer.AppendLine(";");
        }
        else
        {
            PageJoinSql.AppendEnd(writer);
        }

        return writer.ToString();
    }

    /// <summary>
    /// Determines the SQL-emission source grouping for descriptor projection.
    /// </summary>
    /// <remarks>
    /// SQL Server groups by owning table, so a table contributing several descriptor columns is
    /// scanned once and its columns expanded inline. PostgreSQL deliberately keeps one branch per
    /// column: its planner cannot estimate distinctness through the row-set expansion, and the
    /// resulting estimate collapse switches the comparatively small <c>dms.Descriptor</c> join from a
    /// hash join to per-row nested loops. The expansion's offsetting saving is planning time, which
    /// the read path does not pay once statements are auto-prepared, leaving only the join
    /// regression. The document-reference lookup is unaffected because <c>dms.Document</c> is large
    /// enough that nested loops are already the appropriate join for it.
    /// </remarks>
    private IReadOnlyList<ProjectionSourceTableGroup> BuildSourceGroups(
        IReadOnlyList<DescriptorProjectionSqlSource> sqlSources
    )
    {
        if (_planSqlDialect.Dialect is SqlDialect.Mssql)
        {
            return ProjectionSourceBranchSql.GroupByTable(
                sqlSources,
                static source => source.TableModel,
                static source => source.StorageColumn
            );
        }

        return
        [
            .. sqlSources.Select(static source => new ProjectionSourceTableGroup(
                source.TableModel,
                [source.StorageColumn]
            )),
        ];
    }

    private static DbColumnName ResolveStorageColumnOrThrow(
        DbTableModel tableModel,
        DescriptorEdgeSource edgeSource
    )
    {
        var contextDescription =
            $"Cannot compile descriptor projection plan for '{tableModel.Table}': descriptor edge source "
            + $"'{edgeSource.DescriptorValuePath.Canonical}' FK column";
        var bindingColumn = ProjectionMetadataResolver.ResolveTableColumnOrThrow(
            tableModel,
            edgeSource.FkColumn,
            missingColumn => new InvalidOperationException(
                $"{contextDescription} '{missingColumn.Value}' does not exist in table columns."
            )
        );

        ValidateDescriptorFkColumnKindOrThrow(bindingColumn, contextDescription, edgeSource.FkColumn);

        return bindingColumn.Storage switch
        {
            ColumnStorage.Stored => bindingColumn.ColumnName,
            ColumnStorage.UnifiedAlias unifiedAlias => ValidateStoredStorageColumnOrThrow(
                ProjectionMetadataResolver.ResolveTableColumnOrThrow(
                    tableModel,
                    unifiedAlias.CanonicalColumn,
                    missingColumn => new InvalidOperationException(
                        $"{contextDescription} '{edgeSource.FkColumn.Value}' resolved to missing canonical storage column '{missingColumn.Value}' does not exist in table columns."
                    )
                ),
                $"{contextDescription} '{edgeSource.FkColumn.Value}' resolved to canonical storage column",
                unifiedAlias.CanonicalColumn
            ),
            _ => throw new InvalidOperationException(
                $"{contextDescription} '{edgeSource.FkColumn.Value}' uses unsupported storage metadata "
                    + $"'{bindingColumn.Storage.GetType().Name}'."
            ),
        };
    }

    private static void ValidateDescriptorFkColumnKindOrThrow(
        DbColumnModel columnModel,
        string contextDescription,
        DbColumnName resolvedColumnName
    )
    {
        if (columnModel.Kind is ColumnKind.DescriptorFk)
        {
            if (columnModel.ScalarType is not { Kind: ScalarKind.Int32 })
            {
                throw new InvalidOperationException(
                    $"{contextDescription} '{resolvedColumnName.Value}' must declare Int32 descriptor storage."
                );
            }

            return;
        }

        throw new InvalidOperationException(
            $"{contextDescription} '{resolvedColumnName.Value}' has kind '{columnModel.Kind}'. "
                + $"Expected '{ColumnKind.DescriptorFk}'."
        );
    }

    private static DbColumnName ValidateStoredStorageColumnOrThrow(
        DbColumnModel columnModel,
        string contextDescription,
        DbColumnName resolvedColumnName
    )
    {
        ValidateDescriptorFkColumnKindOrThrow(columnModel, contextDescription, resolvedColumnName);

        if (columnModel.Storage is not ColumnStorage.Stored)
        {
            throw new InvalidOperationException(
                $"{contextDescription} '{resolvedColumnName.Value}' is not stored."
            );
        }

        return columnModel.ColumnName;
    }

    private static int ResolveTableDependencyOrdinalOrThrow(
        IReadOnlyDictionary<DbTableName, int> tableDependencyOrder,
        DbTableName table
    )
    {
        if (tableDependencyOrder.TryGetValue(table, out var tableOrdinal))
        {
            return tableOrdinal;
        }

        throw new InvalidOperationException(
            $"Cannot compile descriptor projection plan for '{table}': owning table is not present in TablesInDependencyOrder."
        );
    }

    private static void AppendQualifiedColumn(SqlWriter writer, string tableAlias, DbColumnName columnName)
    {
        writer.Append($"{tableAlias}.").AppendQuoted(columnName.Value);
    }

    private readonly record struct DescriptorProjectionSqlSourceKey(
        DbTableName Table,
        DbColumnName StorageColumn
    );

    private sealed record DescriptorProjectionSqlSource(
        DbTableModel TableModel,
        DbColumnName StorageColumn,
        int TableDependencyOrdinal,
        int StorageColumnOrdinal
    );
}
