// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Backend.Profile;

/// <summary>
/// Core's visible stored collection rows, indexed once per merge by raw address: collection
/// scope, raw parent address, and raw semantic identity, the form Core emits. Each row maps to
/// its position among the visible stored rows under the same parent, in input order, and to
/// that partition's row count. Ancestor canonicalization uses it to pair a raw ancestor with
/// the current row at the same position when the partition's visible stored and current row
/// counts agree.
/// </summary>
internal sealed class VisibleStoredRowPositions
{
    public static readonly VisibleStoredRowPositions Empty = new([]);

    private readonly Dictionary<
        (string JsonScope, ScopeInstanceAddress ParentAddress),
        Partition
    > _partitions = new(ProfileCollectionWalker.ChildScopeAndParentComparer.Instance);

    private readonly Dictionary<CollectionRowAddress, (Partition Partition, int Position)> _rows = new(
        CollectionRowAddressComparer.Instance
    );

    public VisibleStoredRowPositions(ImmutableArray<VisibleStoredCollectionRow> storedRows)
    {
        if (storedRows.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (var address in storedRows.Select(row => row.Address))
        {
            var partitionKey = (address.JsonScope, address.ParentAddress);
            if (!_partitions.TryGetValue(partitionKey, out var partition))
            {
                partition = new Partition();
                _partitions[partitionKey] = partition;
            }

            // A repeated raw identity keeps its first position, as a scan in input order would.
            _rows.TryAdd(address, (partition, partition.RowCount));
            partition.RowCount++;
        }
    }

    /// <summary>
    /// The number of visible stored rows of <paramref name="jsonScope"/> under
    /// <paramref name="rawParentAddress"/>.
    /// </summary>
    public int PartitionRowCount(string jsonScope, ScopeInstanceAddress rawParentAddress) =>
        _partitions.TryGetValue((jsonScope, rawParentAddress), out var partition) ? partition.RowCount : 0;

    /// <summary>
    /// Returns the position of the visible stored row of <paramref name="jsonScope"/> under
    /// <paramref name="rawParentAddress"/> whose raw identity is <paramref name="rawIdentity"/>,
    /// when that partition has exactly <paramref name="currentRowCount"/> visible stored rows, so
    /// no hidden row is interleaved among the partition's current rows.
    /// </summary>
    public bool TryGetPositionInCountEqualPartition(
        string jsonScope,
        ScopeInstanceAddress rawParentAddress,
        ImmutableArray<SemanticIdentityPart> rawIdentity,
        int currentRowCount,
        out int position
    )
    {
        if (
            _rows.TryGetValue(new CollectionRowAddress(jsonScope, rawParentAddress, rawIdentity), out var row)
            && row.Partition.RowCount == currentRowCount
        )
        {
            position = row.Position;
            return true;
        }

        position = -1;
        return false;
    }

    private sealed class Partition
    {
        public int RowCount { get; set; }
    }
}
