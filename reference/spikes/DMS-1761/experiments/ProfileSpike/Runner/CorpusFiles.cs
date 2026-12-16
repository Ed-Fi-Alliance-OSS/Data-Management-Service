// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace ProfileSpike.Runner;

/// <summary>A case as the runner reads it from <c>cases.jsonl</c>.</summary>
public sealed record CorpusCase(
    string CaseId,
    string Path,
    string ContentType,
    string Method,
    JsonObject Factors,
    JsonObject Stored,
    JsonObject Request,
    JsonArray Expectations
)
{
    public static CorpusCase Parse(string line)
    {
        JsonObject json = JsonNode.Parse(line)!.AsObject();
        return new CorpusCase(
            json["caseId"]!.GetValue<string>(),
            json["path"]!.GetValue<string>(),
            json["contentType"]!.GetValue<string>(),
            json["method"]!.GetValue<string>(),
            json["factors"]!.AsObject(),
            json["stored"]!.AsObject(),
            json["request"]!.AsObject(),
            json["expectations"]!.AsArray()
        );
    }
}

/// <summary>
/// A corpus directory, read without the generator, so a corpus generated once can be replayed at
/// any revision whose harness compiles this runner.
/// </summary>
public sealed class CorpusFiles
{
    private CorpusFiles(string directory, string sha256, JsonObject seed, IReadOnlyList<CorpusCase> cases)
    {
        Directory = directory;
        Sha256 = sha256;
        Seed = seed;
        Cases = cases;
    }

    public string Directory { get; }

    public string Sha256 { get; }

    public JsonObject Seed { get; }

    public IReadOnlyList<CorpusCase> Cases { get; }

    public IReadOnlyList<string> CoreResources =>
        [.. Seed["coreResources"]!.AsArray().Select(node => node!.GetValue<string>())];

    /// <summary>
    /// Loads a corpus and checks every file against the hashes in <c>corpus.json</c>, so a run always
    /// names the exact inputs it used.
    /// </summary>
    public static CorpusFiles Load(string directory)
    {
        JsonObject manifest = JsonNode
            .Parse(File.ReadAllText(System.IO.Path.Combine(directory, "corpus.json")))!
            .AsObject();
        var combined = new StringBuilder();
        foreach ((string relative, JsonNode? expected) in manifest["files"]!.AsObject())
        {
            string actual = Convert
                .ToHexString(SHA256.HashData(File.ReadAllBytes(System.IO.Path.Combine(directory, relative))))
                .ToLowerInvariant();
            if (actual != expected!.GetValue<string>())
            {
                throw new InvalidOperationException($"Corpus file '{relative}' does not match corpus.json.");
            }
            combined.Append(relative).Append(' ').Append(actual).Append('\n');
        }

        string sha256 = Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(combined.ToString())))
            .ToLowerInvariant();
        if (sha256 != manifest["sha256"]!.GetValue<string>())
        {
            throw new InvalidOperationException("The corpus hash does not match corpus.json.");
        }

        List<CorpusCase> cases =
        [
            .. File.ReadLines(System.IO.Path.Combine(directory, "cases.jsonl"))
                .Where(line => line.Length > 0)
                .Select(CorpusCase.Parse),
        ];
        JsonObject seed = JsonNode
            .Parse(File.ReadAllText(System.IO.Path.Combine(directory, "seed.json")))!
            .AsObject();
        return new CorpusFiles(directory, sha256, seed, cases);
    }

    /// <summary>
    /// The profiles as (name, XML) pairs in file order. The name is read from the XML attribute only;
    /// the XML is served as written, so a revision that rejects one profile fails only its cases.
    /// </summary>
    public IReadOnlyList<(string Name, string Xml)> Profiles()
    {
        string[] files = System.IO.Directory.GetFiles(System.IO.Path.Combine(Directory, "profiles"), "*.xml");
        Array.Sort(files, StringComparer.Ordinal);
        return
        [
            .. files.Select(file =>
            {
                string xml = File.ReadAllText(file);
                string name = XDocument.Parse(xml).Root!.Attribute("name")!.Value;
                return (name, xml);
            }),
        ];
    }
}
