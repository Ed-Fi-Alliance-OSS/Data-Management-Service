// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.Claims;
using EdFi.DmsConfigurationService.Backend.Claims.Models;
using EdFi.DmsConfigurationService.Claims.Composition;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaimsMergeModel;

/// <summary>Fragment files: the path relative to the claims directory, and the content.</summary>
internal sealed class Files : SortedDictionary<string, string>
{
    public Files()
        : base(StringComparer.Ordinal) { }

    public Files(IEnumerable<KeyValuePair<string, string>> files)
        : this()
    {
        foreach (var (path, content) in files)
        {
            this[path] = content;
        }
    }
}

/// <summary>What the base claims and the fragments give in a new deployment.</summary>
internal sealed record Composition(
    string Error,
    IReadOnlySet<string> ClaimSets,
    IReadOnlyList<ClaimNode> Claims,
    IReadOnlySet<string> IncompleteFiles
)
{
    public bool IsValid => Error.Length == 0;
}

/// <summary>Runs the composer and the validator of the Configuration Service on small base claims.</summary>
internal sealed class RealComposer : IDisposable
{
    private const int MaxCachedCompositions = 20_000;

    private const string BaseClaims = """
        {
          "claimSets": [
            { "claimSetName": "Sandbox", "isSystemReserved": true },
            { "claimSetName": "Vendor", "isSystemReserved": true }
          ],
          "claimsHierarchy": [
            {
              "name": "http://x/claims/domains/sys",
              "defaultAuthorization": { "actions": [
                { "name": "Read", "authorizationStrategies": [{ "name": "None" }] },
                { "name": "Create", "authorizationStrategies": [{ "name": "Namespace" }] }
              ] },
              "claimSets": [
                { "name": "Sandbox", "actions": [{ "name": "Read" }, { "name": "Create" }] },
                { "name": "Vendor", "actions": [{ "name": "Read" }] }
              ],
              "claims": [{ "name": "http://x/claims/ed/a1" }, { "name": "http://x/claims/ed/a2" }]
            },
            {
              "name": "http://x/claims/domains/rel",
              "defaultAuthorization": { "actions": [
                { "name": "Read", "authorizationStrategies": [{ "name": "Relationship" }] },
                { "name": "Create", "authorizationStrategies": [{ "name": "Relationship" }] }
              ] },
              "claimSets": [{ "name": "Sandbox", "actions": [{ "name": "Read" }, { "name": "Create" }] }],
              "claims": [
                { "name": "http://x/claims/ed/b1", "claimSets": [{ "name": "Vendor", "actions": [{ "name": "Read" }] }] }
              ]
            }
          ]
        }
        """;

    private readonly ClaimsFragmentComposer _composer = new(NullLogger.Instance);
    private readonly ClaimsValidator _validator = new(NullLogger<ClaimsValidator>.Instance);
    private readonly ConcurrentDictionary<string, Composition> _cache = new();
    private readonly string _root = Directory.CreateTempSubdirectory("claims-merge-model-").FullName;
    private int _nextDirectory;

    public Composition Base => Compose([]);

    public Composition Compose(Files files)
    {
        if (_cache.Count > MaxCachedCompositions)
        {
            _cache.Clear();
        }
        string key = string.Join('\n', files.Select(f => f.Key + "\n" + f.Value));
        return _cache.GetOrAdd(key, _ => ComposeOnDisk(files));
    }

    private Composition ComposeOnDisk(Files files)
    {
        string directory = Path.Combine(_root, Interlocked.Increment(ref _nextDirectory).ToString());
        Directory.CreateDirectory(directory);
        foreach (var (path, content) in files)
        {
            string file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        JsonNode baseClaims = JsonNode.Parse(BaseClaims)!;
        ClaimsCompositionResult result = _composer.ComposeClaimsFromFragments(
            new ClaimsDocument(baseClaims["claimSets"]!, baseClaims["claimsHierarchy"]!),
            directory
        );
        Directory.Delete(directory, recursive: true);

        if (result.LoadResult.Nodes is not { } document)
        {
            return Invalid(result.LoadResult.Failures[0].FailureType);
        }
        JsonObject complete = new()
        {
            ["claimSets"] = document.ClaimSetsNode.DeepClone(),
            ["claimsHierarchy"] = document.ClaimsHierarchyNode.DeepClone(),
        };
        if (_validator.Validate(complete).Count > 0)
        {
            return Invalid("ClaimsValidator");
        }
        return new(
            "",
            document
                .ClaimSetsNode.AsArray()
                .Select(c => c!["claimSetName"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            Hierarchy.Parse(document.ClaimsHierarchyNode),
            result
                .Diagnostics.Where(d => d.IsIncomplete)
                .Select(d => Path.GetRelativePath(directory, d.SourcePath).Replace('\\', '/'))
                .ToHashSet()
        );
    }

    private static Composition Invalid(string error) =>
        new(error, new HashSet<string>(), [], new HashSet<string>());

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
