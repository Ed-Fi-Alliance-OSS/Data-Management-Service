// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace ClaimsMergeModel;

internal sealed record Violation(string Invariant, string Detail, IReadOnlyList<string> Steps);

/// <summary>One random sequence of changes. The rule numbers are those of the matrix in the design.</summary>
internal sealed class Scenario(int seed, RealComposer composer, MergeModel model)
{
    private const string TenantClaimSet = "Local";
    private static readonly string[] _paths =
    [
        "a-claims.json",
        "b-claims.json",
        "v2/a-claims.json",
        "z-claims.json",
    ];
    private static readonly string[] _extensionClaims = ["x1", "x2", "x3"];

    private readonly Random _random = new(seed);
    private readonly List<string> _steps = [];
    private readonly List<Violation> _violations = [];
    private readonly Files _disk = [];
    private ClaimsDatabase _database = new();

    public int Saved { get; private set; }
    public int Refused { get; private set; }

    public IReadOnlyList<Violation> Run()
    {
        ChooseStartingPoint();
        for (int step = _random.Next(3, 10); step > 0; step--)
        {
            Change();
        }
        return _violations;
    }

    private void ChooseStartingPoint()
    {
        int choice = _random.Next(4);
        if (choice == 0)
        {
            _steps.Add("(empty database)");
            return;
        }
        _database = model.Load(_database, []).Database;
        if (choice == 1)
        {
            _steps.Add("(stored claims and an empty journal, as after an upgrade)");
            _database.JournalHasBase = false;
        }
    }

    private void Change()
    {
        switch (_random.Next(15))
        {
            case 0 or 1 or 2:
                string path = One(_paths);
                string content = RandomFragment();
                _steps.Add($"{(_disk.ContainsKey(path) ? "edit" : "add")} {path}: {content}");
                _disk[path] = content;
                break;
            case 3 when _disk.Count > 0:
                string removed = One(_disk.Keys.ToArray());
                _steps.Add($"remove {removed}");
                _disk.Remove(removed);
                break;
            case 4 when !_database.IsEmpty:
                ChangeAsTenant();
                break;
            case 5 when !_database.IsEmpty:
                string claimSet = One("ExtensionSet", "OtherSet");
                _steps.Add($"delete the row of {claimSet} with SQL");
                _database.ClaimSets.Remove(claimSet);
                break;
            case 6:
                _steps.Add("start in Embedded");
                _database = model.StartEmbedded(_database).Database;
                break;
            case 7 when !_database.IsEmpty:
                StartResult reload = model.Load(_database, _disk);
                _steps.Add($"reload-claims: {reload.Outcome} {reload.Reason}");
                _database = reload.Database;
                break;
            case 8 when !_database.IsEmpty:
                Upload();
                break;
            case 9 or 10 when _disk.Count is > 0 and < 4:
                ReplaceWithNewVersion();
                break;
            default:
                StartInHybrid();
                break;
        }
    }

    /// <summary>The normal update of an extension: the same fragment under a new name, with less in it.</summary>
    private void ReplaceWithNewVersion()
    {
        string oldPath = One(_disk.Keys.ToArray());
        string newPath = One(_paths.Where(path => !_disk.ContainsKey(path)).ToArray());
        JsonNode fragment = JsonNode.Parse(_disk[oldPath])!;
        foreach (JsonNode? entry in fragment["resourceClaims"]!.AsArray())
        {
            string optional = One("claimSets", "_defaultAuthorizationStrategiesForCrud", "");
            entry!.AsObject().Remove(optional);
        }
        _disk.Remove(oldPath);
        _disk[newPath] = fragment.ToJsonString();
        _steps.Add($"replace {oldPath} with {newPath}: {_disk[newPath]}");
    }

    private void ChangeAsTenant()
    {
        if (_database.ClaimSets.TryAdd(TenantClaimSet, false))
        {
            _steps.Add($"a tenant creates {TenantClaimSet}");
            return;
        }
        ClaimNode claim = One(Hierarchy.Walk(_database.Claims).Select(x => x.Claim).ToArray());
        _steps.Add($"a tenant gives {TenantClaimSet} a grant on {claim.Name}");
        claim.Grants[TenantClaimSet] = "Read=";
    }

    /// <summary>upload-claims with the base claims: it replaces the claims and keeps the journal.</summary>
    private void Upload()
    {
        _steps.Add("upload-claims");
        ClaimsDatabase loaded = model.Load(_database, []).Database;
        _database = new()
        {
            ClaimSets = loaded.ClaimSets,
            Claims = loaded.Claims,
            Journal = _database.Journal,
            JournalHasBase = _database.JournalHasBase,
        };

        // Often followed by a grant on a claim of an applied file, which the upload removed
        string[] lost = _disk
            .Where(f => _database.Journal.ContainsKey(f.Key))
            .SelectMany(f => Fragment.Parse(f.Value).Children)
            .Select(c => c.Claim)
            .ToArray();
        string? path = _paths.FirstOrDefault(p => !_disk.ContainsKey(p) && !_database.Journal.ContainsKey(p));
        if (lost.Length > 0 && path is not null && _random.Next(2) == 0)
        {
            JsonObject grant = new()
            {
                ["name"] = One(lost).Replace("http://x/claims/", ""),
                ["authorizationStrategyOverridesForCRUD"] = RandomActions(),
            };
            _disk[path] = new JsonObject
            {
                ["name"] = "OtherSet",
                ["resourceClaims"] = new JsonArray(grant),
            }.ToJsonString();
            _steps.Add($"add {path}: {_disk[path]}");
            StartInHybrid();
        }
    }

    private void StartInHybrid()
    {
        ClaimsDatabase before = _database;
        string dumpBefore = before.Dump();
        StartResult result = model.Start(before, _disk, databaseRefusesWrite: _random.Next(10) == 0);
        _steps.Add($"start in Hybrid: {result.Outcome} {result.Reason}");
        _database = result.Database;

        if (result.Outcome == Outcome.Refused)
        {
            Refused++;
            Check(result.Database.Dump() == dumpBefore, "rule 5: a refused start wrote something");
        }
        if (result.Outcome == Outcome.Saved)
        {
            Saved++;
            CheckOnce();
            if (!before.IsEmpty)
            {
                CheckMerge(before, result);
            }
        }
        CheckWayOut();
    }

    private void CheckOnce()
    {
        Check(
            model.Start(_database, _disk).Outcome == Outcome.NothingToDo,
            "rule 2: a second start is not without effect"
        );
        Check(
            _disk.Keys.All(_database.Journal.ContainsKey) || _database.Journal.Count == 0,
            "rule 2: an applied file is not in the journal"
        );
        Check(!Hierarchy.HasClaimTwice(_database.Claims), "rule 2: a stored claim is twice");
    }

    private void CheckMerge(ClaimsDatabase before, StartResult result)
    {
        bool isFirstMerge = before.JournalIsEmpty;
        List<Fragment> newFragments = _disk
            .Where(f => !before.Journal.ContainsKey(f.Key))
            .Select(f => Fragment.Parse(f.Value))
            .ToList();
        Composition inFiles = composer.Compose(
            new(
                _disk.Select(f =>
                    KeyValuePair.Create(f.Key, before.Journal.GetValueOrDefault(f.Key, f.Value))
                )
            )
        );

        if (!isFirstMerge)
        {
            CheckComplete(newFragments, inFiles, result.Warnings);
        }
        CheckEditedFilesHaveNoEffect(before);
        CheckNothingElseChanged(before, isFirstMerge ? [] : newFragments);
        CheckAccess(before, inFiles);
    }

    private void CheckEditedFilesHaveNoEffect(ClaimsDatabase before)
    {
        Files notEdited = new(
            _disk.Select(f => KeyValuePair.Create(f.Key, before.Journal.GetValueOrDefault(f.Key, f.Value)))
        );
        Check(
            model.Start(before, notEdited).Database.Dump() == _database.Dump(),
            "rule 3: an edit in an applied file changed the result"
        );
    }

    private void CheckComplete(
        List<Fragment> newFragments,
        Composition inFiles,
        IReadOnlyList<string> warnings
    )
    {
        foreach (Fragment fragment in newFragments)
        {
            foreach (var (claim, parent) in fragment.Children)
            {
                Check(
                    Hierarchy.Same(Hierarchy.Find(_database.Claims, claim).Parent?.Name, parent),
                    "rule 2: a claim is not under its parent",
                    claim
                );
            }
            foreach (var (claim, defaults) in fragment.Parents.Where(p => p.Defaults.Length > 0))
            {
                Check(
                    Hierarchy.Find(_database.Claims, claim).Claim?.Defaults == defaults,
                    "rule 2: default strategies were not applied",
                    claim
                );
            }
            foreach (var (claim, claimSet, grant) in fragment.Grants)
            {
                Check(
                    Hierarchy.Find(_database.Claims, claim).Claim?.Grants.GetValueOrDefault(claimSet) == grant
                        || warnings.Contains($"skipped {claimSet} on {claim}"),
                    "rule 2: a grant was not applied, and no warning says so",
                    $"{claimSet} on {claim}"
                );
            }
        }

        // What the new files list must give the access of a new deployment, or a warning says why not
        HashSet<string> listed = newFragments
            .SelectMany(f => f.Children)
            .Select(c => c.Claim.ToLowerInvariant())
            .ToHashSet();
        var expected = Hierarchy.Access(inFiles.ClaimSets, inFiles.Claims);
        var actual = Hierarchy.Access(
            inFiles.ClaimSets.Where(_database.ClaimSets.ContainsKey),
            _database.Claims
        );
        bool hasMoreAccess = actual.Any(a =>
            a.Value.Any(x => listed.Contains(x.Claim) && !expected[a.Key].Contains(x))
        );
        Check(
            !hasMoreAccess || warnings.Count > 0,
            "rule 2: a listed claim keeps access that the files do not give, and no warning says so"
        );
    }

    private void CheckNothingElseChanged(ClaimsDatabase before, List<Fragment> newFragments)
    {
        foreach (var (claim, parent) in Hierarchy.Walk(before.Claims))
        {
            var (now, parentNow) = Hierarchy.Find(_database.Claims, claim.Name);
            if (now is null)
            {
                Check(false, "rule 3: a stored claim was lost", claim.Name);
                continue;
            }
            Check(
                Hierarchy.Same(parentNow?.Name, parent?.Name)
                    || newFragments.Exists(f =>
                        f.Children.Any(c => Hierarchy.Same(c.Claim, claim.Name))
                        || f.Parents.Any(p => Hierarchy.Same(p.Claim, claim.Name))
                    ),
                "rule 3: a claim moved that no new file lists",
                claim.Name
            );
            Check(
                now.Defaults == claim.Defaults
                    || newFragments.Exists(f => f.Parents.Any(p => Hierarchy.Same(p.Claim, claim.Name))),
                "rule 3: default strategies changed that no new file sets",
                claim.Name
            );
            foreach (var (claimSet, grant) in claim.Grants)
            {
                bool isSet = newFragments.Exists(f =>
                    f.Grants.Any(g =>
                        Hierarchy.Same(g.Claim, claim.Name) && Hierarchy.Same(g.ClaimSet, claimSet)
                    )
                );
                // A claim set without a row gets all its grants when it is registered again
                Check(
                    isSet
                        || !before.ClaimSets.ContainsKey(claimSet)
                        || now.Grants.GetValueOrDefault(claimSet) == grant,
                    "rule 3: a grant changed that no new file sets",
                    $"{claimSet} on {claim.Name}"
                );
            }
        }
    }

    private void CheckAccess(ClaimsDatabase before, Composition inFiles)
    {
        foreach (var (claim, _) in Hierarchy.Walk(_database.Claims))
        {
            foreach (
                string claimSet in claim.Grants.Keys.Where(c =>
                    before.ClaimSets.TryGetValue(c, out bool r) && !r
                )
            )
            {
                Check(
                    Hierarchy.Find(before.Claims, claim.Name).Claim?.Grants.ContainsKey(claimSet) == true,
                    "rule 4: a fragment gave a grant to a claim set of a tenant",
                    $"{claimSet} on {claim.Name}"
                );
            }
        }

        List<string> reserved = _database.ClaimSets.Where(c => c.Value).Select(c => c.Key).ToList();
        var old = Hierarchy.Access(reserved.Where(before.ClaimSets.ContainsKey), before.Claims);
        var given = Hierarchy.Access(reserved.Where(inFiles.ClaimSets.Contains), inFiles.Claims);
        HashSet<string> emptied = Hierarchy
            .Walk(before.Claims)
            .Where(x => x.Claim.Children.Count > 0)
            .Select(x => x.Claim.Name.ToLowerInvariant())
            .ToHashSet();
        foreach (var (claimSet, accessNow) in Hierarchy.Access(reserved, _database.Claims))
        {
            foreach (var access in accessNow.Where(a => !emptied.Contains(a.Claim)))
            {
                Check(
                    (old.TryGetValue(claimSet, out var had) && had.Contains(access))
                        || (given.TryGetValue(claimSet, out var gives) && gives.Contains(access)),
                    "rule 4: a claim set got access that it did not have and that the files do not give",
                    $"{claimSet}: {access}"
                );
            }
        }
    }

    /// <summary>
    /// A new fragment that touches nothing else is accepted, unless the applied files on disk contradict
    /// each other, as an old and a new version do. Without those files, it is always accepted.
    /// </summary>
    private void CheckWayOut()
    {
        if (_database.IsEmpty || _database.JournalIsEmpty)
        {
            return;
        }
        Files applied = new(
            _disk
                .Where(f => _database.Journal.ContainsKey(f.Key))
                .Select(f => KeyValuePair.Create(f.Key, _database.Journal[f.Key]))
        );
        Composition composed = composer.Compose(applied);
        Files files = composed.IsValid && !Hierarchy.HasClaimTwice(composed.Claims) ? applied : [];
        files["zz-claims.json"] = """
            { "name": "Harmless", "resourceClaims": [{
                "isParent": true, "name": "http://x/claims/domains/harmless",
                "_defaultAuthorizationStrategiesForCrud": [
                  { "actionName": "Read", "authorizationStrategies": [{ "name": "None" }] }],
                "children": [{ "name": "http://x/claims/harmless/h1" }],
                "claimSets": [{ "name": "Sandbox", "actions": [{ "name": "Read" }] }] }] }
            """;
        StartResult result = model.Start(_database, files);
        Check(
            result.Outcome == Outcome.Saved,
            "rule 6: applied files block a new fragment that touches nothing else",
            result.Reason
        );
    }

    private string RandomFragment()
    {
        JsonArray entries = [];
        HashSet<string> parents = [];
        HashSet<string> children = [];
        for (int count = _random.Next(1, 3); count > 0; count--)
        {
            if (_random.Next(3) == 0)
            {
                entries.Add(
                    new JsonObject
                    {
                        ["name"] = One("ext/x1", "ext/x2", "ed/a1", "domains/sys", "domains/e1"),
                        ["authorizationStrategyOverridesForCRUD"] = RandomActions(),
                    }
                );
                continue;
            }

            bool isExtensionDomain = _random.Next(3) > 0;
            string parent = isExtensionDomain
                ? "http://x/claims/domains/" + One("e1", "e2")
                : "domains/" + One("sys", "rel");
            if (!parents.Add(parent))
            {
                continue;
            }
            JsonObject entry = new()
            {
                ["isParent"] = true,
                ["name"] = parent,
                ["children"] = new JsonArray(
                    _extensionClaims
                        .Where(claim => _random.Next(3) == 0 && children.Add(claim))
                        .Select(claim =>
                            (JsonNode)new JsonObject { ["name"] = "http://x/claims/ext/" + claim }
                        )
                        .ToArray()
                ),
            };
            if (isExtensionDomain)
            {
                if (_random.Next(5) > 0)
                {
                    entry["_defaultAuthorizationStrategiesForCrud"] = RandomActions();
                }
                entry["claimSets"] = new JsonArray(
                    new[] { ("Sandbox", 2), ("Vendor", 5), ("ExtensionSet", 5), (TenantClaimSet, 12) }
                        .Where(claimSet => _random.Next(claimSet.Item2) == 0)
                        .Select(claimSet =>
                            (JsonNode)
                                new JsonObject
                                {
                                    ["name"] = claimSet.Item1,
                                    ["actions"] = new JsonArray(new JsonObject { ["name"] = "Read" }),
                                }
                        )
                        .ToArray()
                );
            }
            entries.Add(entry);
        }
        return new JsonObject
        {
            ["name"] = One("ExtensionSet", "ExtensionSet", "OtherSet", "Vendor"),
            ["resourceClaims"] = entries,
        }.ToJsonString();
    }

    private JsonArray RandomActions()
    {
        string[] actions = _random.Next(2) == 0 ? ["Read"] : ["Read", "Create"];
        return new(
            actions
                .Select(action =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["actionName"] = action,
                            ["authorizationStrategies"] = new JsonArray(
                                new JsonObject { ["name"] = One("None", "Namespace", "Relationship") }
                            ),
                        }
                )
                .ToArray()
        );
    }

    private T One<T>(params T[] choices) => choices[_random.Next(choices.Length)];

    private void Check(bool holds, string invariant, string detail = "")
    {
        if (!holds)
        {
            _violations.Add(new(invariant, detail, _steps.ToArray()));
        }
    }
}
