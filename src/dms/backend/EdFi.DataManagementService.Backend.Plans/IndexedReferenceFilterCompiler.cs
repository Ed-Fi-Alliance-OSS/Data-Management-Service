// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Frozen;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Finds the query fields whose filter is answered in a referenced resource.
/// </summary>
/// <remarks>
/// A resource repeats the identity of the resources it references, and its indexes on those columns follow
/// the order of the referenced key. A filter on any column but the first, such as the student of a grade's
/// section association, would scan. When the referenced resource has an index led by that column and the
/// reference itself is indexed, the filter seeks both instead. The rule reads only the derived model, so it
/// holds for extension resources too.
/// </remarks>
internal sealed class IndexedReferenceFilterCompiler
{
    private readonly HashSet<(DbTableName Table, DbColumnName Column)> _leadingIndexColumns;
    private readonly Dictionary<QualifiedResourceName, ConcreteResourceModel> _resources;

    public IndexedReferenceFilterCompiler(DerivedRelationalModelSet modelSet)
    {
        ArgumentNullException.ThrowIfNull(modelSet);

        _leadingIndexColumns =
        [
            .. modelSet
                .IndexesInCreateOrder.Where(static index => index.KeyColumns.Count > 0)
                .Select(static index => (index.Table, index.KeyColumns[0])),
        ];
        _resources = modelSet
            .ConcreteResourcesInNameOrder.GroupBy(static resource => resource.RelationalModel.Resource)
            .ToDictionary(static group => group.Key, static group => group.First());
    }

    public RelationalQueryCapability Compile(
        ConcreteResourceModel resource,
        RelationalQueryCapability capability
    )
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(capability);

        return capability with
        {
            SupportedFieldsByQueryField = capability.SupportedFieldsByQueryField.ToFrozenDictionary(
                static field => field.Key,
                field => ResolveField(resource.RelationalModel, field.Value),
                StringComparer.OrdinalIgnoreCase
            ),
        };
    }

    private SupportedRelationalQueryField ResolveField(
        RelationalResourceModel resource,
        SupportedRelationalQueryField field
    ) =>
        field.Target is RelationalQueryFieldTarget.RootColumn target
        && !_leadingIndexColumns.Contains((resource.Root.Table, StorageColumn(resource.Root, target.Column)))
        && resource
            .DocumentReferenceBindings.Where(binding => binding.Table == resource.Root.Table)
            .Select(binding => ResolveReference(resource.Root, binding, target.Column))
            .FirstOrDefault(static reference => reference is not null)
            is { } indexedReference
            ? field with
            {
                Target = target with { IndexedReference = indexedReference },
            }
            : field;

    private IndexedReferenceColumn? ResolveReference(
        DbTableModel root,
        DocumentReferenceBinding binding,
        DbColumnName column
    )
    {
        var referenceColumn = StorageColumn(root, binding.FkColumn);
        var identity = binding.IdentityBindings.FirstOrDefault(identity => identity.Column == column);

        if (
            identity is null
            || !_leadingIndexColumns.Contains((root.Table, referenceColumn))
            || !_resources.TryGetValue(binding.TargetResource, out var target)
            || target.StorageKind is not ResourceStorageKind.RelationalTables
        )
        {
            return null;
        }

        var targetRoot = target.RelationalModel.Root;
        var targetColumn = targetRoot.Columns.FirstOrDefault(candidate =>
            candidate.Kind is ColumnKind.Scalar
            && candidate.SourceJsonPath?.Canonical == identity.IdentityJsonPath.Canonical
        );

        if (targetColumn is null)
        {
            return null;
        }

        var targetStorageColumn = StorageColumn(targetRoot, targetColumn.ColumnName);

        return _leadingIndexColumns.Contains((targetRoot.Table, targetStorageColumn))
            ? new IndexedReferenceColumn(referenceColumn, targetRoot.Table, targetStorageColumn)
            : null;
    }

    private static DbColumnName StorageColumn(DbTableModel table, DbColumnName column) =>
        table.Columns.FirstOrDefault(candidate => candidate.ColumnName == column)?.Storage
            is ColumnStorage.UnifiedAlias alias
            ? alias.CanonicalColumn
            : column;
}
