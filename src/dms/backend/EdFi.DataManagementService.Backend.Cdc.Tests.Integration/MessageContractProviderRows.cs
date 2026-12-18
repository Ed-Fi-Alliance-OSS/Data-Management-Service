// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.Cdc.Tests.Unit;
using FluentAssertions;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Integration;

internal static class MessageContractProviderRows
{
    private const string LargeTextPlaceholder = "LARGE_NON_ASCII_TEXT";

    // 5,500 characters mixing 1-, 2-, 3- and 4-byte UTF-8 (11,000 bytes). Longer than nvarchar(4000), and
    // far below the 65,536-byte default of SQL Server's 'max text repl size'.
    private static readonly string _largeNonAsciiText = string.Concat(
        Enumerable.Repeat("-\u00e9\u5b66\U0001F600", 1100)
    );

    public static (
        IReadOnlyList<MessageContractProviderRow> Rows,
        IReadOnlyList<MessageContractProviderRow> Updates
    ) Load(string provider, string sourceLastModifiedAt)
    {
        List<MessageContractProviderRow> rows = [];
        List<MessageContractProviderRow> updates = [];
        MessageContractFixture[] shared = MessageContractFixtureCatalog
            .LoadAll(AppContext.BaseDirectory)
            .Where(f =>
                f.SourceRecord.GetProperty("provider").GetString() == provider
                && f.SourceRecord.GetProperty("operation").GetString() == "c"
            )
            .DistinctBy(f => f.MaterializedCase)
            .ToArray();
        shared.Should().HaveCount(4);
        string root = MessageContractFixtureCatalog.ResolveFixtureRoot(AppContext.BaseDirectory);
        using JsonDocument vectors = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, "cdc/message-contract/partition-vectors.json"))
        );
        JsonElement[] keys = vectors.RootElement.GetProperty("vectors").EnumerateArray().ToArray();
        for (int index = 0; index < shared.Length; index++)
        {
            JsonNode cache = JsonNode.Parse(shared[index].CacheRow.GetRawText())!;
            JsonNode expected = JsonNode.Parse(shared[index].ExpectedEnvelope.GetRawText())!;
            string uuid = keys[index].GetProperty("uuid").GetString()!;
            int partition = keys[index]
                .GetProperty("partitions")
                .EnumerateArray()
                .Single(p => p.GetProperty("count").GetInt32() == 7)
                .GetProperty("expected")
                .GetInt32();
            cache["documentUuid"] = uuid;
            cache["documentJson"]!["id"] = uuid;
            expected["documentUuid"] = uuid;
            expected["document"]!["id"] = uuid;
            if (index == 0)
            {
                // The first row is the snapshot record and its update is live, so both paths carry the text.
                cache["documentJson"]!["largeText"] = LargeTextPlaceholder;
                expected["document"]!["largeText"] = LargeTextPlaceholder;
            }
            rows.Add(new(ToElement(cache), ToElement(expected), partition));
            long version = cache["contentVersion"]!.GetValue<long>() + 1000;
            cache["contentVersion"] = version;
            cache["streamEtag"] = $"opaque-live-{version}";
            cache["lastModifiedAt"] = sourceLastModifiedAt;
            cache["documentJson"]!["_lastModifiedDate"] = "2026-08-01T23:59:59Z";
            expected["contentVersion"] = version;
            expected["lastModifiedAt"] = "2026-08-01T23:59:59Z";
            expected["document"]!["_lastModifiedDate"] = "2026-08-01T23:59:59Z";
            expected["document"]!["_etag"] = $"opaque-live-{version}";
            updates.Add(new(ToElement(cache), ToElement(expected), partition));
        }
        return (rows, updates);
    }

    // The JSON writer would escape the text to ASCII, so insert it literally after serialization.
    private static JsonElement ToElement(JsonNode node) =>
        JsonSerializer.Deserialize<JsonElement>(
            node.ToJsonString().Replace(LargeTextPlaceholder, _largeNonAsciiText)
        );
}

internal sealed record MessageContractProviderRow(JsonElement CacheRow, JsonElement Expected, int Partition)
{
    public long DocumentId => CacheRow.GetProperty("documentId").GetInt64();
    public string Uuid => CacheRow.GetProperty("documentUuid").GetString()!;

    public override string ToString() => $"Provider fixture row in partition {Partition}";
}
