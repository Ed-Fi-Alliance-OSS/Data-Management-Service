// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EdFi.Demos.ManagedDataStores.Dashboard;

/// <summary>
/// One line of the activity feed: a request this dashboard really sent, or a note about what it did.
/// </summary>
internal sealed record ActivityEntry
{
    public long Id { get; init; }

    /// <summary>Raised whenever the entry changes, so the browser can ask for what is new.</summary>
    public long Revision { get; init; }

    public required string At { get; init; }

    /// <summary>For a repeated poll: when the same answer was last received.</summary>
    public string? LastAt { get; init; }

    /// <summary>request, note or error.</summary>
    public required string Kind { get; init; }

    /// <summary>main for the story; support for safeguards and housekeeping.</summary>
    public string Tone { get; init; } = "main";

    public string? Operation { get; init; }
    public string? Target { get; init; }
    public string? Method { get; init; }
    public string? Path { get; init; }
    public int? Status { get; init; }
    public long? DurationMs { get; init; }

    /// <summary>What the response reported, for example "job InProgress". An observation.</summary>
    public string? Observed { get; init; }

    public string? Text { get; init; }
    public string? RequestBody { get; init; }
    public string? ResponseBody { get; init; }
    public string? Location { get; init; }

    /// <summary>How many consecutive polls returned this same answer.</summary>
    public int Count { get; init; } = 1;

    [JsonIgnore]
    public string? CollapseKey { get; init; }
}

/// <summary>
/// The in-memory activity feed. Entries are added by operations and read by the browser, which asks
/// for everything changed after the last revision it saw.
/// </summary>
internal sealed class ActivityFeed(Sanitizer sanitizer)
{
    private const int Capacity = 600;
    private readonly Lock _gate = new();
    private readonly List<ActivityEntry> _entries = [];
    private long _revision;
    private long _nextId;

    public void Add(ActivityEntry entry)
    {
        // The one way into the feed, so free text is scrubbed here whatever wrote it. Bodies were
        // already sanitized, by name and by value, when they were formatted.
        entry = entry with
        {
            Text = entry.Text is null ? null : sanitizer.Text(entry.Text),
            Observed = entry.Observed is null ? null : sanitizer.Text(entry.Observed),
            Location = entry.Location is null ? null : sanitizer.Text(entry.Location),
        };

        lock (_gate)
        {
            // Consecutive polls with the same answer become one entry with a count.
            if (entry.CollapseKey is not null)
            {
                int index = _entries.FindLastIndex(candidate => candidate.CollapseKey == entry.CollapseKey);
                if (
                    index >= 0
                    && _entries[index].Status == entry.Status
                    && _entries[index].Observed == entry.Observed
                )
                {
                    _entries[index] = _entries[index] with
                    {
                        Revision = ++_revision,
                        Count = _entries[index].Count + 1,
                        LastAt = entry.At,
                        DurationMs = entry.DurationMs,
                        ResponseBody = entry.ResponseBody,
                    };
                    return;
                }
            }

            _entries.Add(entry with { Id = ++_nextId, Revision = ++_revision });
            if (_entries.Count > Capacity)
            {
                _entries.RemoveRange(0, _entries.Count - Capacity);
            }
        }
    }

    public (long Revision, IReadOnlyList<ActivityEntry> Entries) After(long revision)
    {
        lock (_gate)
        {
            return (_revision, [.. _entries.Where(entry => entry.Revision > revision)]);
        }
    }
}

/// <summary>
/// Keeps credentials out of everything the browser receives. Two layers: values are withheld by
/// member name, and every secret the backend has handled is also removed by value from any text
/// that is about to leave the process.
/// </summary>
internal sealed partial class Sanitizer
{
    private const string Redacted = "<redacted>";
    private const int MaximumBodyLength = 24_000;

    private static readonly JsonSerializerOptions _display = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ConcurrentDictionary<string, byte> _secrets = new();

    [GeneratedRegex("(cursor=)[^&]+", RegexOptions.IgnoreCase)]
    private static partial Regex CursorQuery();

    /// <summary>
    /// Registers a value that must never leave the backend: a secret, a client key, a token.
    /// </summary>
    public void Protect(string? secret)
    {
        if (secret is { Length: >= 6 })
        {
            _secrets.TryAdd(secret, 0);
            // The same value as it appears inside a JSON string, when escaping changes it.
            string escaped = JsonEncodedText
                .Encode(secret, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
                .Value;
            _secrets.TryAdd(escaped, 0);
        }
    }

    /// <summary>
    /// Registers every credential-named string value in a response body, so that it is also
    /// removed by value wherever else it might appear.
    /// </summary>
    public void ProtectCredentialsIn(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject json:
                foreach ((string name, JsonNode? value) in json)
                {
                    if (IsCredential(name) && value is JsonValue)
                    {
                        Protect(JsonText.Of(value));
                    }
                    else
                    {
                        ProtectCredentialsIn(value);
                    }
                }
                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    ProtectCredentialsIn(item);
                }
                break;
        }
    }

    /// <summary>Removes every registered secret from a text.</summary>
    public string Text(string text)
    {
        foreach (string secret in _secrets.Keys)
        {
            text = text.Replace(secret, Redacted, StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary>
    /// A JSON body for display: indented, with credentials and continuation cursors withheld.
    /// Numbers are written with the digits the service sent.
    /// </summary>
    public string? Json(JsonNode? body)
    {
        if (body is null)
        {
            return null;
        }

        JsonNode copy = body.DeepClone();
        Redact(copy);
        string text = Text(copy.ToJsonString(_display));
        return text.Length <= MaximumBodyLength
            ? text
            : string.Concat(
                text.AsSpan(0, MaximumBodyLength),
                $"\n... ({text.Length - MaximumBodyLength} more characters not shown)"
            );
    }

    /// <summary>
    /// A request path for display. Continuation cursors are opaque and are kept out of the feed,
    /// as DMS keeps them out of its logs.
    /// </summary>
    public static string DisplayPath(Uri uri) => CursorQuery().Replace(uri.PathAndQuery, "$1<opaque>");

    private static void Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject json:
                foreach ((string name, JsonNode? value) in json.ToList())
                {
                    if (value is null)
                    {
                        continue;
                    }
                    if (IsCredential(name))
                    {
                        json[name] = Redacted;
                    }
                    else if (name.Contains("cursor", StringComparison.OrdinalIgnoreCase))
                    {
                        json[name] = $"<opaque, {(JsonText.Of(value) ?? "").Length} characters>";
                    }
                    else
                    {
                        Redact(value);
                    }
                }
                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    Redact(item);
                }
                break;
        }
    }

    private static bool IsCredential(string name) =>
        name.Equals("key", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
        || name.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || name.Contains("connectionstring", StringComparison.OrdinalIgnoreCase);
}
