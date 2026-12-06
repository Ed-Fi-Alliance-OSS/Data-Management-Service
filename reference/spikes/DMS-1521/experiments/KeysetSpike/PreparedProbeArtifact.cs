// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Json.Nodes;

namespace KeysetSpike;

/// <summary>
/// The converter-fidelity probe's durable record: the replayed batch, every prepared entry with its
/// full raw text and SHA-256, and the coverage verdict, written as JSON before the probe asserts
/// anything, and read back to prove the file reproduces what the probe observed.
/// </summary>
/// <remarks>
/// Console and TRX renderings of the same data lose fidelity for multiline text, so this file, not
/// the test output, is the evidence. It is written byte-for-byte as serialized: no line-ending
/// rewrite, UTF-8 without a byte-order mark.
/// </remarks>
public static class PreparedProbeArtifact
{
    public const string Schema = "dms-1694.prepared-probe.v1";

    public static JsonObject Create(
        string kind,
        string batch,
        IReadOnlyCollection<int> replayBackendPids,
        int inspectingBackendPid,
        IReadOnlyList<PreparedEntry> entries,
        PreparedCoverageVerdict? verdict,
        string? evaluationError
    ) =>
        new()
        {
            ["schema"] = Schema,
            ["kind"] = kind,
            ["batchSha256"] = KeysetSpikeRunner.Sha256(batch),
            ["batch"] = batch,
            ["replayBackendPids"] = new JsonArray([.. replayBackendPids.Select(pid => (JsonNode)pid)]),
            ["inspectingBackendPid"] = inspectingBackendPid,
            ["preparedEntries"] = new JsonArray([
                .. entries.Select(entry =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["statement"] = entry.Statement,
                            ["sha256"] = KeysetSpikeRunner.Sha256(entry.Statement),
                            ["parameterTypes"] = new JsonArray([
                                .. entry.ParameterTypes.Select(type => (JsonNode)type),
                            ]),
                            ["genericPlans"] = entry.GenericPlans,
                            ["customPlans"] = entry.CustomPlans,
                            ["backendPid"] = entry.BackendPid,
                        }
                ),
            ]),
            ["verdict"] = verdict?.ToJson(),
            ["evaluationError"] = evaluationError,
        };

    /// <summary>Writes the artifact to <paramref name="path" />, creating its directory.</summary>
    public static void Write(string path, JsonObject artifact)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, SpikeJson.Write(artifact) + "\n", new UTF8Encoding(false));
    }

    /// <summary>
    /// Reads the file back and lists every way it fails to reproduce the batch and the entries: a
    /// parsed text that differs from the observed one, a recorded hash its own parsed text does not
    /// reproduce, or a differing type list, plan count, or backend. Empty when the file is faithful.
    /// </summary>
    public static IReadOnlyList<string> Verify(
        string path,
        string batch,
        IReadOnlyList<PreparedEntry> entries
    )
    {
        List<string> problems = [];
        JsonNode? parsed = JsonNode.Parse(File.ReadAllText(path, new UTF8Encoding(false)));
        if (parsed is not JsonObject artifact)
        {
            return ["The artifact is not a JSON object."];
        }

        if (artifact["schema"]?.GetValue<string>() != Schema)
        {
            problems.Add($"The artifact schema is not '{Schema}'.");
        }

        string? parsedBatch = artifact["batch"]?.GetValue<string>();
        if (!string.Equals(parsedBatch, batch, StringComparison.Ordinal))
        {
            problems.Add("The parsed batch text differs from the replayed batch.");
        }

        if (
            parsedBatch is null
            || artifact["batchSha256"]?.GetValue<string>() != KeysetSpikeRunner.Sha256(parsedBatch)
        )
        {
            problems.Add("The recorded batch hash does not match the parsed batch text.");
        }

        JsonArray parsedEntries = artifact["preparedEntries"]?.AsArray() ?? [];
        if (parsedEntries.Count != entries.Count)
        {
            problems.Add($"The artifact holds {parsedEntries.Count} prepared entries, not {entries.Count}.");
            return problems;
        }

        for (int index = 0; index < entries.Count; index++)
        {
            PreparedEntry entry = entries[index];
            JsonNode recorded = parsedEntries[index]!;
            string? text = recorded["statement"]?.GetValue<string>();
            string? hash = recorded["sha256"]?.GetValue<string>();

            if (!string.Equals(text, entry.Statement, StringComparison.Ordinal))
            {
                problems.Add($"Entry {index}: the parsed statement text differs from the observed text.");
            }

            if (text is null || hash != KeysetSpikeRunner.Sha256(text))
            {
                problems.Add($"Entry {index}: the recorded hash does not match the parsed statement text.");
            }

            string[] types =
            [
                .. (recorded["parameterTypes"]?.AsArray() ?? []).Select(type => type!.GetValue<string>()),
            ];
            if (
                !types.SequenceEqual(entry.ParameterTypes, StringComparer.Ordinal)
                || recorded["genericPlans"]?.GetValue<long>() != entry.GenericPlans
                || recorded["customPlans"]?.GetValue<long>() != entry.CustomPlans
                || recorded["backendPid"]?.GetValue<int>() != entry.BackendPid
            )
            {
                problems.Add(
                    $"Entry {index}: the parsed types, plan counts, or backend differ from the observed entry."
                );
            }
        }

        return problems;
    }
}
