// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Backend;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed class MssqlCanonicalWriteCapabilityCache
{
    internal const int MaximumEntries = 256;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new();
    private readonly LinkedList<CacheEntry> _recency = new();
    private readonly ConditionalWeakTable<DerivedRelationalModelSet, string> _inventoryFingerprints = new();

    internal async Task<CanonicalWriteCapability> GetOrValidateAsync(
        CanonicalWriteContext context,
        EffectiveDataStoreTarget target,
        Func<Task<CanonicalWriteCapability>> validate
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(validate);

        string effectiveConnectionIdentity = MssqlConnectionAcquisition.RealizeEffectiveConnectionString(
            target
        );
        // Retain a fingerprint rather than credentials in this process-lifetime cache.
        string targetIdentity = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{target.Kind}|{effectiveConnectionIdentity}"))
        );
        var key = new CacheKey(
            targetIdentity,
            context.MappingSet.Key,
            _inventoryFingerprints.GetValue(context.MappingSet.Model, CreateInventoryFingerprint),
            CanonicalWriteObservationProtocol.Version
        );

        Lazy<Task<CanonicalWriteCapability>> entry = GetOrAdd(key, validate);
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            RemoveIfSame(key, entry);
            throw;
        }
    }

    private Lazy<Task<CanonicalWriteCapability>> GetOrAdd(
        CacheKey key,
        Func<Task<CanonicalWriteCapability>> validate
    )
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key.TargetIdentity, out LinkedListNode<CacheEntry>? node))
            {
                _recency.Remove(node);
                if (node.Value.Key == key)
                {
                    _recency.AddFirst(node);
                    return node.Value.Validation;
                }
                _entries.Remove(key.TargetIdentity);
            }

            // One current inventory per target, with O(1) replacement and lookup. Cold targets
            // (including removed targets and old credentials) are bounded by this small LRU.
            if (_entries.Count == MaximumEntries)
            {
                _entries.Remove(_recency.Last!.Value.Key.TargetIdentity);
                _recency.RemoveLast();
            }
            var validation = new Lazy<Task<CanonicalWriteCapability>>(
                validate,
                LazyThreadSafetyMode.ExecutionAndPublication
            );
            _entries.Add(key.TargetIdentity, _recency.AddFirst(new CacheEntry(key, validation)));
            return validation;
        }
    }

    private void RemoveIfSame(CacheKey key, Lazy<Task<CanonicalWriteCapability>> value)
    {
        lock (_gate)
        {
            if (
                _entries.TryGetValue(key.TargetIdentity, out LinkedListNode<CacheEntry>? node)
                && ReferenceEquals(node.Value.Validation, value)
            )
            {
                _entries.Remove(key.TargetIdentity);
                _recency.Remove(node);
            }
        }
    }

    private sealed record CacheEntry(CacheKey Key, Lazy<Task<CanonicalWriteCapability>> Validation);

    private static string CreateInventoryFingerprint(DerivedRelationalModelSet model)
    {
        var inventory = new StringBuilder();
        foreach (
            DbTriggerInfo trigger in model.TriggersInCreateOrder.Where(static trigger =>
                trigger.Parameters is TriggerKindParameters.DocumentStamping
            )
        )
        {
            var stamping = (TriggerKindParameters.DocumentStamping)trigger.Parameters;
            inventory
                .Append(trigger.Table.Schema.Value)
                .Append('.')
                .Append(trigger.Table.Name)
                .Append('.')
                .Append(trigger.Name.Value)
                .Append('|')
                .Append(stamping.ChangeTracking?.TrackedChangeTable.ToString() ?? string.Empty)
                .Append('|')
                .Append(trigger.IdentityProjectionColumns.Count)
                .Append('\n');
        }

        foreach (TrackedChangeTableInfo table in model.TrackedChangeTablesInNameOrder)
        {
            inventory
                .Append(table.Table.Schema.Value)
                .Append('.')
                .Append(table.Table.Name)
                .Append('|')
                .Append(table.Kind)
                .Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(inventory.ToString())));
    }

    private readonly record struct CacheKey(
        string TargetIdentity,
        MappingSetKey MappingSetKey,
        string InventoryFingerprint,
        int ProtocolVersion
    );
}
