// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.RelationalModel.Constraints;
using EdFi.DataManagementService.Backend.RelationalModel.Naming;

namespace EdFi.DataManagementService.Backend.RelationalModel.SetPasses;

/// <summary>
/// Derives the index inventory from primary key, unique, and foreign key constraints
/// across all schema-derived tables (concrete resources and abstract identity tables).
/// Descriptor resources using <see cref="ResourceStorageKind.SharedDescriptorTable"/> are skipped.
/// </summary>
public sealed class DeriveIndexInventoryPass : IRelationalModelSetPass
{
    private static readonly DbTableName _documentTableName = new(new DbSchemaName("dms"), "Document");
    private static readonly DbColumnName[] _documentIdKeyColumns =
    [
        RelationalNameConventions.DocumentIdColumnName,
    ];

    /// <summary>
    /// Populates <see cref="RelationalModelSetBuilderContext.IndexInventory"/> with PK-implied,
    /// UK-implied, and FK-support indexes for each derived table.
    /// </summary>
    public void Execute(RelationalModelSetBuilderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        foreach (var concreteResource in context.ConcreteResourcesInNameOrder)
        {
            if (concreteResource.StorageKind == ResourceStorageKind.SharedDescriptorTable)
            {
                continue;
            }

            foreach (var table in concreteResource.RelationalModel.TablesInDependencyOrder)
            {
                DeriveIndexesForTable(table, context.IndexInventory);
            }
        }

        foreach (var abstractTable in context.AbstractIdentityTablesInNameOrder)
        {
            DeriveIndexesForTable(abstractTable.TableModel, context.IndexInventory);
        }

        DeriveDescriptorContentVersionIndex(context);
    }

    /// <summary>
    /// Derives the shared <c>dms.Descriptor</c> composite change-version index once, when the
    /// content-version mirror feature is active and the schema contains any descriptor resource:
    /// <c>IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId</c> serves live change-version-windowed
    /// page selection (<c>ResourceKeyId</c> equality plus ordered <c>ContentVersion</c> range, with
    /// <c>DocumentId</c> included for index-only page/count reads). The columns themselves live on the
    /// core-owned <c>dms.Descriptor</c> table; this index is derived into the inventory and rendered
    /// by the relational DDL emitter against <c>dms.Descriptor</c>.
    /// </summary>
    private static void DeriveDescriptorContentVersionIndex(RelationalModelSetBuilderContext context)
    {
        if (!context.ContentVersionMirrorDerivationHasRun)
        {
            return;
        }

        var hasDescriptorResource = context.ConcreteResourcesInNameOrder.Exists(resource =>
            resource.StorageKind == ResourceStorageKind.SharedDescriptorTable
        );

        if (!hasDescriptorResource)
        {
            return;
        }

        var descriptorTable = new DbTableName(new DbSchemaName("dms"), "Descriptor");
        IReadOnlyList<DbColumnName> pageSelectionKeyColumns =
        [
            new DbColumnName("ResourceKeyId"),
            RelationalNameConventions.ContentVersionColumnName,
            RelationalNameConventions.DocumentIdColumnName,
        ];

        context.IndexInventory.Add(
            new DbIndexInfo(
                new DbIndexName(
                    ConstraintNaming.BuildExplicitIndexName(descriptorTable, pageSelectionKeyColumns)
                ),
                descriptorTable,
                pageSelectionKeyColumns,
                IsUnique: false,
                DbIndexKind.Explicit
            )
        );
    }

    /// <summary>
    /// Derives PK-implied, UK-implied, and FK-support indexes for a single table and appends
    /// them to the inventory.
    /// </summary>
    private static void DeriveIndexesForTable(DbTableModel table, List<DbIndexInfo> inventory)
    {
        List<DbIndexInfo> tableIndexes = [];

        // PK-implied index: one per table, reuses PK constraint name, unique.
        var pkIndexName = ConstraintNaming.ResolvePrimaryKeyConstraintName(table.Table, table.Key);

        tableIndexes.Add(
            new DbIndexInfo(
                new DbIndexName(pkIndexName),
                table.Table,
                [.. table.Key.Columns.Select(c => c.ColumnName)],
                IsUnique: true,
                DbIndexKind.PrimaryKey
            )
        );

        // UK-implied indexes: one per UNIQUE constraint, reuses constraint name, unique.
        foreach (var unique in table.Constraints.OfType<TableConstraint.Unique>())
        {
            tableIndexes.Add(
                new DbIndexInfo(
                    new DbIndexName(unique.Name),
                    table.Table,
                    unique.Columns,
                    IsUnique: true,
                    DbIndexKind.UniqueConstraint
                )
            );
        }

        // FK-support indexes: one per FK, non-unique, suppressed when the derived support-index
        // key is a leftmost prefix of any existing PK/UK/earlier-index key columns.
        // ValidateForeignKeyStorageInvariantPass runs earlier in the default pass order and
        // guarantees FK endpoints map to direct stored columns before index derivation.
        // Process longer FKs first so that shorter prefixes are suppressed by the longer
        // index rather than the other way around.
        var orderedFks = table
            .Constraints.OfType<TableConstraint.ForeignKey>()
            .OrderByDescending(fk => fk.Columns.Count)
            .ThenBy(fk => fk.Name, StringComparer.Ordinal);

        foreach (var foreignKey in orderedFks)
        {
            // Lead with the root-scope locator so single-document (root-bound) reads can seek the helper.
            // The FK constraint itself keeps its original column order; only the support key changes.
            var columns = GetForeignKeySupportIndexColumns(table, foreignKey.Columns);

            if (
                IsLeftmostPrefixCovered(columns, tableIndexes)
                || IsDocumentResourceKeyForeignKeyOnDocumentIdKeyedTable(foreignKey, table)
            )
            {
                continue;
            }

            var indexName = ConstraintNaming.BuildForeignKeySupportIndexName(table.Table, columns);
            tableIndexes.Add(
                new DbIndexInfo(
                    new DbIndexName(indexName),
                    table.Table,
                    columns,
                    IsUnique: false,
                    DbIndexKind.ForeignKeySupport
                )
            );
        }

        // Single-column change-version support index for the row-local ContentVersion mirror. Only resource
        // root tables carry the MirroredContentVersion column, so this naturally targets roots only.
        var mirrorContentVersionColumn = table.Columns.FirstOrDefault(column =>
            column.Kind == ColumnKind.MirroredContentVersion
        );

        if (mirrorContentVersionColumn is not null)
        {
            IReadOnlyList<DbColumnName> contentVersionColumns = [mirrorContentVersionColumn.ColumnName];
            tableIndexes.Add(
                new DbIndexInfo(
                    new DbIndexName(
                        ConstraintNaming.BuildExplicitIndexName(table.Table, contentVersionColumns)
                    ),
                    table.Table,
                    contentVersionColumns,
                    IsUnique: false,
                    DbIndexKind.Explicit
                )
            );
        }

        inventory.AddRange(tableIndexes);
    }

    /// <summary>
    /// Returns the support-index key for a foreign key: the table's root-scope locator columns in metadata order
    /// followed by the remaining FK columns in their original relative order. The original order is retained when
    /// the locator is empty, is not fully contained in the FK, or already leads the FK.
    /// </summary>
    private static IReadOnlyList<DbColumnName> GetForeignKeySupportIndexColumns(
        DbTableModel table,
        IReadOnlyList<DbColumnName> foreignKeyColumns
    )
    {
        var locator = table.IdentityMetadata.RootScopeLocatorColumns;

        if (
            locator.Count == 0
            || locator.Any(column => !foreignKeyColumns.Contains(column))
            || foreignKeyColumns.Take(locator.Count).SequenceEqual(locator)
        )
        {
            return foreignKeyColumns;
        }

        return [.. locator, .. foreignKeyColumns.Where(column => !locator.Contains(column))];
    }

    /// <summary>
    /// Returns true for the <c>(DocumentId, ResourceKeyId)</c> foreign key to <c>dms.Document</c> on a table whose
    /// primary key is exactly <c>(DocumentId)</c>. The PK already makes <c>DocumentId</c> unique, so a helper index
    /// would only duplicate it. Deliberately narrow: other FKs that merely start with the PK still get one.
    /// </summary>
    private static bool IsDocumentResourceKeyForeignKeyOnDocumentIdKeyedTable(
        TableConstraint.ForeignKey foreignKey,
        DbTableModel table
    )
    {
        return foreignKey.TargetTable.Equals(_documentTableName)
            && foreignKey.Columns.SequenceEqual(RelationalNameConventions.DocumentResourceKeyColumns)
            && table.Key.Columns.Select(column => column.ColumnName).SequenceEqual(_documentIdKeyColumns);
    }

    /// <summary>
    /// Returns true when the derived support-index columns form a leftmost prefix of any already-derived index's
    /// key columns on the same table.
    /// </summary>
    private static bool IsLeftmostPrefixCovered(
        IReadOnlyList<DbColumnName> fkColumns,
        IReadOnlyList<DbIndexInfo> existingIndexes
    )
    {
        foreach (var keyColumns in existingIndexes.Select(e => e.KeyColumns))
        {
            if (keyColumns.Count < fkColumns.Count)
            {
                continue;
            }

            var isPrefix = true;

            for (var i = 0; i < fkColumns.Count; i++)
            {
                if (!fkColumns[i].Equals(keyColumns[i]))
                {
                    isPrefix = false;
                    break;
                }
            }

            if (isPrefix)
            {
                return true;
            }
        }

        return false;
    }
}
