// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProfileSpike.Corpus;

namespace ProfileSpike.Runner;

public sealed record ExpectationFailure(
    string Origin,
    string Kind,
    string Address,
    string Shape,
    string? Expected,
    string? Actual
);

/// <summary>
/// Checks a case's expectations against an unprofiled read of the document. Collection items are
/// found by their key, never by position.
/// </summary>
public static class ExpectationChecker
{
    private static readonly HashSet<string> _serverFields = ["id", "_etag", "_lastModifiedDate", "link"];

    public static IReadOnlyList<ExpectationFailure> Check(JsonArray expectations, JsonObject document)
    {
        List<ExpectationFailure> failures = [];
        foreach (JsonObject expectation in expectations.Cast<JsonObject>())
        {
            string kind = expectation["kind"]!.GetValue<string>();
            string origin = expectation["origin"]!.GetValue<string>();
            JsonArray address = expectation["address"]!.AsArray();
            string? expected = expectation["value"]?.GetValue<string>();
            (JsonNode? node, string? problem) = Resolve(document, address);
            string? actual = problem ?? Describe(node);
            if (kind == "hidden-count" && problem is null && node is null or JsonArray)
            {
                ItemFilter? filter = expectation["filter"]?.Deserialize<ItemFilter>();
                int count = node?.AsArray()
                    .Count(item => filter is null || !Visibility.IsItemVisible(filter, item!.AsObject()))
                    ?? 0;
                actual = count.ToString(CultureInfo.InvariantCulture);
            }

            bool holds = kind switch
            {
                "value" => problem is null
                    && node is JsonValue
                    && ValuesMatch(expected!, node.GetValue<string>()),
                "hidden-count" => problem is null && actual == expected,
                "present" => problem is null && node is not null,
                "absent" => problem is null && node is null,
                _ => throw new InvalidOperationException($"Unknown expectation kind '{kind}'."),
            };

            if (!holds)
            {
                failures.Add(
                    new ExpectationFailure(
                        origin,
                        kind,
                        Display(address, withKeys: true),
                        Display(address, withKeys: false),
                        expected,
                        actual
                    )
                );
            }
        }
        return failures;
    }

    /// <summary>
    /// Whether two documents are the same, ignoring server-generated fields and collection order.
    /// Used to confirm that the stored document reads back as it was written before an update.
    /// </summary>
    public static bool SameDocument(JsonNode? left, JsonNode? right) => Canonical(left) == Canonical(right);

    public static string Canonical(JsonNode? node) =>
        node switch
        {
            null => "null",
            JsonObject obj => "{"
                + string.Join(
                    ",",
                    obj.Where(pair => !_serverFields.Contains(pair.Key))
                        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => $"\"{pair.Key}\":{Canonical(pair.Value)}")
                )
                + "}",
            JsonArray array => "["
                + string.Join(",", array.Select(Canonical).Order(StringComparer.Ordinal))
                + "]",
            _ => node.ToJsonString(),
        };

    private static bool ValuesMatch(string expected, string actual) =>
        expected.StartsWith("uri://", StringComparison.Ordinal)
            ? string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)
            : string.Equals(expected, actual, StringComparison.Ordinal);

    private static (JsonNode? Node, string? Problem) Resolve(JsonObject document, JsonArray address)
    {
        JsonNode? node = document;
        foreach (JsonObject step in address.Cast<JsonObject>())
        {
            string name = step["name"]!.GetValue<string>();
            node = (node as JsonObject)?[name];
            if (node is null)
            {
                return (null, null);
            }

            if (step["key"] is not JsonObject key)
            {
                continue;
            }

            if (node is not JsonArray items)
            {
                return (null, $"'{name}' is not an array");
            }

            List<JsonNode?> matches =
            [
                .. items.Where(item =>
                    key.All(part =>
                        ValueAt(item, part.Key) is { } value
                        && ValuesMatch(part.Value!.GetValue<string>(), value)
                    )
                ),
            ];
            if (matches.Count > 1)
            {
                return (null, $"{matches.Count} items match the key");
            }
            node = matches.FirstOrDefault();
            if (node is null)
            {
                return (null, null);
            }
        }
        return (node, null);
    }

    private static string? ValueAt(JsonNode? item, string dottedPath)
    {
        JsonNode? node = item;
        foreach (string step in dottedPath.Split('.'))
        {
            node = (node as JsonObject)?[step];
        }
        return node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }

    private static string? Describe(JsonNode? node) =>
        node switch
        {
            null => null,
            JsonValue value when value.TryGetValue(out string? text) => text,
            _ => node.ToJsonString().Length > 120 ? node.ToJsonString()[..120] + "…" : node.ToJsonString(),
        };

    /// <summary>The address with its item keys left out, such as <c>items[].subItems[].subNote</c>.</summary>
    public static string Shape(JsonArray address) => Display(address, withKeys: false);

    private static string Display(JsonArray address, bool withKeys)
    {
        var builder = new StringBuilder();
        foreach (JsonObject step in address.Cast<JsonObject>())
        {
            if (builder.Length > 0)
            {
                builder.Append('.');
            }
            builder.Append(step["name"]!.GetValue<string>());
            if (step["key"] is JsonObject key)
            {
                builder.Append('[');
                if (withKeys)
                {
                    builder.AppendJoin(
                        ",",
                        key.Select(part => $"{part.Key}={ShortValue(part.Value!.GetValue<string>())}")
                    );
                }
                builder.Append(']');
            }
        }
        return builder.ToString();
    }

    private static string ShortValue(string value) =>
        value.StartsWith("uri://", StringComparison.Ordinal) && value.Contains('#')
            ? value[(value.LastIndexOf('/') + 1)..]
            : value;
}
