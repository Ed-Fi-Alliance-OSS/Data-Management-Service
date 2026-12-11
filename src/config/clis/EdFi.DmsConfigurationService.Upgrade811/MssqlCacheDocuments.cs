// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class MssqlCacheDocuments
{
    private const int BatchSize = 128;
    private static readonly JsonDocumentOptions _options = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 128, // SQL Server's native json nesting limit.
    };

    internal static DatabaseInspection Inspect(DbConnection connection, DbTransaction? transaction = null)
    {
        long firstId = long.MinValue;
        while (true)
        {
            var ids = connection
                .Query<long>(
                    """
                    SELECT TOP (@BatchSize) DocumentId FROM dms.DocumentCache
                    WHERE DocumentId >= @firstId ORDER BY DocumentId
                    """,
                    new { BatchSize, firstId },
                    transaction,
                    commandTimeout: 0
                )
                .AsList();
            if (ids.Count > 0 && InspectBatch(connection, ids, transaction) is { } blocker)
            {
                return blocker;
            }
            if (ids.Count < BatchSize || ids[^1] == long.MaxValue)
            {
                return new(
                    UpgradeState.Pending,
                    "The SQL Server v1 cache requires native DocumentJson conversion."
                );
            }
            firstId = ids[^1] + 1;
        }
    }

    private static DatabaseInspection? InspectBatch(
        DbConnection connection,
        IReadOnlyList<long> ids,
        DbTransaction? transaction
    )
    {
        try
        {
            // Buffer only the keys. A single document can exceed the size of the rest of its batch.
            var rows = connection.Query<(long Id, string Original, string Converted)>(
                """
                SELECT DocumentId, DocumentJson, CONVERT(nvarchar(max), CONVERT(json, DocumentJson))
                FROM dms.DocumentCache WHERE DocumentId IN @ids ORDER BY DocumentId
                """,
                new { ids },
                transaction,
                buffered: false,
                commandTimeout: 0
            );
            int index = 0;
            foreach (var row in rows)
            {
                if (row.Id != ids[index])
                {
                    return Blocked(ids[index], "The cache row disappeared during preflight.");
                }
                if (Compare(row.Original, row.Converted) is { } reason)
                {
                    return Blocked(row.Id, reason);
                }
                index++;
            }
            return index == ids.Count
                ? null
                : Blocked(ids[index], "The cache row disappeared during preflight.");
        }
        // Only isolate rows for numeric overflow, invalid JSON text, or native JSON size and nesting limits.
        catch (SqlException ex) when (ex.Number is 1007 or 13606 or 13609 or 13641 or (>= 13644 and <= 13649))
        {
            if (ids.Count == 1)
            {
                return Blocked(ids[0], "SQL Server could not round-trip DocumentJson through native json.");
            }
            foreach (long id in ids)
            {
                if (InspectBatch(connection, [id], transaction) is { } blocker)
                {
                    return blocker;
                }
            }
            return new(
                UpgradeState.Blocked,
                "SQL Server could not verify the cache batch's native json round trip."
            );
        }
    }

    private static DatabaseInspection Blocked(long id, string reason) =>
        new(UpgradeState.Blocked, $"DocumentId {id}: {reason}");

    internal static string? Compare(string original, string converted)
    {
        try
        {
            using var source = JsonDocument.Parse(original, _options);
            if (source.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "DocumentJson requires an object root.";
            }
            using var target = JsonDocument.Parse(converted, _options);
            return JsonElement.DeepEquals(source.RootElement, target.RootElement)
                ? null
                : "The native json round trip changed the semantic value of DocumentJson.";
        }
        catch (JsonException)
        {
            // JsonException may contain the duplicate key, which is private document data.
            return "DocumentJson must be valid JSON with unique property names within each object.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Parse rejects invalid UTF-16 input; DeepEquals decodes escaped surrogates lazily.
            return "DocumentJson contains a string that could not be decoded as Unicode.";
        }
    }
}
