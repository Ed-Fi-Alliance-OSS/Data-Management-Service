// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Backend;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed class MssqlCanonicalWriteCapabilityCache(ILogger<MssqlCanonicalWriteCapabilityCache> logger)
{
    private readonly ConcurrentDictionary<CacheKey, Lazy<Task<CanonicalWriteCapability>>> _entries = new();
    private readonly ConcurrentDictionary<CacheKey, byte> _warned = new();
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
        string targetIdentity = $"{target.Kind}|{effectiveConnectionIdentity}";
        var key = new CacheKey(
            targetIdentity,
            context.MappingSet.Key,
            _inventoryFingerprints.GetValue(context.MappingSet.Model, CreateInventoryFingerprint),
            CanonicalWriteObservationProtocol.Version
        );

        // A configured target has one current mapping-set/inventory identity. Retire old identities
        // before admitting the new one so this cache cannot grow with schema reloads.
        RemoveSuperseded(targetIdentity, key);

        Lazy<Task<CanonicalWriteCapability>> candidate = new(
            validate,
            LazyThreadSafetyMode.ExecutionAndPublication
        );
        Lazy<Task<CanonicalWriteCapability>> entry = _entries.GetOrAdd(key, candidate);

        CanonicalWriteCapability capability;
        try
        {
            capability = await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            RemoveIfSame(key, entry);
            throw;
        }

        if (!capability.IsAvailable && _warned.TryAdd(key, 0))
        {
            try
            {
                logger.LogWarning(
                    "SQL Server canonical write observations are unavailable ({Reason}); canonical writes remain enabled.",
                    capability.Reason
                );
            }
            catch
            {
                // Capability diagnostics are best-effort and never alter write admission.
            }
        }

        RemoveSuperseded(targetIdentity, key);
        return capability;
    }

    private void RemoveSuperseded(string targetIdentity, CacheKey current)
    {
        foreach (KeyValuePair<CacheKey, Lazy<Task<CanonicalWriteCapability>>> entry in _entries)
        {
            if (entry.Key.TargetIdentity == targetIdentity && entry.Key != current)
            {
                RemoveIfSame(entry.Key, entry.Value);
                _warned.TryRemove(entry.Key, out _);
            }
        }
    }

    private void RemoveIfSame(CacheKey key, Lazy<Task<CanonicalWriteCapability>> value) =>
        ((ICollection<KeyValuePair<CacheKey, Lazy<Task<CanonicalWriteCapability>>>>)_entries).Remove(
            new KeyValuePair<CacheKey, Lazy<Task<CanonicalWriteCapability>>>(key, value)
        );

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
