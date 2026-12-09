// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace EdFi.DataManagementService.Core.Utilities;

/// <summary>
/// The default result represents an empty body. When a duplicate path is present, use it to
/// report the error before enumerating the tree. JsonObject cannot materialize repeated keys.
/// </summary>
internal readonly record struct JsonBodyReadResult(
    JsonNode? ParsedBody,
    string? DuplicatePropertyPath = null,
    string? ParseErrorMessage = null,
    bool HasMalformedString = false
);

internal static class JsonBodyReader
{
    /// <summary>Reads a UTF-8 request body from its current position, leaving the stream open.</summary>
    public static async ValueTask<JsonBodyReadResult> ReadAsync(
        Stream? stream,
        StringComparer nameComparer,
        CancellationToken cancellationToken,
        ArrayPool<byte>? bufferPool = null
    )
    {
        if (stream is null)
        {
            return default;
        }

        bufferPool ??= ArrayPool<byte>.Shared;
        byte[] buffer = bufferPool.Rent(4096);
        byte[]? probe = null;
        int length = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (length == buffer.Length)
                {
                    probe ??= new byte[1];
                    if (await stream.ReadAsync(probe, cancellationToken) == 0)
                    {
                        break;
                    }

                    byte[] larger = bufferPool.Rent(GetNextBufferSize(length));
                    buffer.CopyTo(larger.AsSpan());
                    buffer.AsSpan().Clear();
                    bufferPool.Return(buffer);
                    buffer = larger;
                    buffer[length++] = probe[0];
                    continue;
                }

                int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (read == 0)
                {
                    break;
                }
                length += read;
            }
            return Parse(buffer.AsSpan(0, length), nameComparer);
        }
        finally
        {
            // A failed or canceled read can write bytes without reporting how many.
            probe.AsSpan().Clear();
            buffer.AsSpan().Clear();
            bufferPool.Return(buffer);
        }
    }

    internal static int GetNextBufferSize(int currentSize)
    {
        if (currentSize == Array.MaxLength)
        {
            throw new OverflowException("The request body exceeds the maximum array length.");
        }
        return (int)Math.Min(2L * currentSize, Array.MaxLength);
    }

    private static JsonBodyReadResult Parse(ReadOnlySpan<byte> body, StringComparer nameComparer)
    {
        if (body.StartsWith(Encoding.UTF8.Preamble))
        {
            body = body[Encoding.UTF8.Preamble.Length..];
        }
        if (IsWhiteSpace(body))
        {
            return default;
        }

        try
        {
            // Parse the entire document before the scanner can stop at the first duplicate.
            JsonNode? parsedBody = JsonNode.Parse(body);
            if (parsedBody is null)
            {
                return default;
            }

            if (
                DuplicatePropertyPathScanner.TryFindFirstDuplicatePropertyPath(
                    body,
                    nameComparer,
                    out string path
                )
            )
            {
                // JsonNode defers string decoding. A write that skips materialization on a
                // duplicate must still reject malformed UTF-8 anywhere in the original body.
                if (nameComparer.Equals(StringComparer.OrdinalIgnoreCase) && !Utf8.IsValid(body))
                {
                    return new(null, ParseErrorMessage: "The request body contains invalid UTF-8.");
                }
                return new(parsedBody, DuplicatePropertyPath: path);
            }

            MaterializeStrings(parsedBody);
            return new(parsedBody);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new(
                null,
                ParseErrorMessage: ex.Message,
                HasMalformedString: ex is InvalidOperationException
            );
        }
    }

    private static bool IsWhiteSpace(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            if (
                Rune.DecodeFromUtf8(body, out Rune rune, out int consumed) != OperationStatus.Done
                || !Rune.IsWhiteSpace(rune)
            )
            {
                return false;
            }
            body = body[consumed..];
        }
        return true;
    }

    /// <summary>
    /// Reads every string value, so a malformed one throws here with its path. Property names were
    /// already read by the duplicate-property scan, which rejects a malformed one first.
    /// </summary>
    private static void MaterializeStrings(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                foreach (var property in jsonObject)
                {
                    MaterializeStrings(property.Value);
                }
                break;

            case JsonArray jsonArray:
                foreach (var item in jsonArray)
                {
                    MaterializeStrings(item);
                }
                break;

            case JsonValue jsonValue when jsonValue.GetValueKind() == JsonValueKind.String:
                try
                {
                    _ = jsonValue.GetValue<string>();
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{ex.Message} Path: {jsonValue.GetPath()}", ex);
                }
                break;
        }
    }
}
