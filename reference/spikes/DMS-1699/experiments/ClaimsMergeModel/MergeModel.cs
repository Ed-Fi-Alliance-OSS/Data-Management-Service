// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace ClaimsMergeModel;

/// <summary>Parts of the design that can be left out, to prove that the invariants find the error.</summary>
internal enum Rule
{
    None,

    /// <summary>"No Wider Access"</summary>
    AccessCheck,

    /// <summary>"A new fragment can name only system-reserved claim sets"</summary>
    ReservedClaimSets,

    /// <summary>For an applied file that changed, compose the content from the journal</summary>
    JournalContent,

    /// <summary>A different grant for the same claim set and claim in another fragment is a conflict</summary>
    GrantOfAnotherFragment,

    /// <summary>A document that has the same claim twice is invalid, also for a reload</summary>
    ClaimTwice,

    /// <summary>A grant on a claim that the files have and the database does not is a conflict</summary>
    GrantOnMissingClaim,

    /// <summary>A stored grant or default strategy that the new file no longer has is logged</summary>
    LeftoverWarning,
}

/// <summary>The claims tables of the Configuration Service.</summary>
internal sealed class ClaimsDatabase
{
    /// <summary>The name, and whether it is system-reserved</summary>
    public Dictionary<string, bool> ClaimSets { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ClaimNode> Claims { get; init; } = [];
    public Files Journal { get; init; } = [];
    public bool JournalHasBase { get; set; }

    public bool JournalIsEmpty => !JournalHasBase && Journal.Count == 0;
    public bool IsEmpty => Claims.Count == 0;

    public ClaimsDatabase Clone() =>
        new()
        {
            ClaimSets = new(ClaimSets, StringComparer.OrdinalIgnoreCase),
            Claims = Claims.ConvertAll(c => c.Clone()),
            Journal = new(Journal),
            JournalHasBase = JournalHasBase,
        };

    public string Dump() =>
        string.Join('\n', ClaimSets.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"))
        + "\n--\n"
        + string.Join(
            '\n',
            Hierarchy
                .Walk(Claims)
                .Select(x =>
                    $"{x.Claim.Name} below {x.Parent?.Name} [{x.Claim.Defaults}] "
                    + string.Join(';', x.Claim.Grants.Select(g => $"{g.Key}:{g.Value}"))
                )
                .Order()
        )
        + $"\n--\n{JournalHasBase}\n"
        + string.Join('\n', Journal.Select(j => j.Key + j.Value));
}

internal enum Outcome
{
    NothingToDo,
    Saved,
    Refused,
}

internal sealed record StartResult(
    Outcome Outcome,
    ClaimsDatabase Database,
    string Reason,
    IReadOnlyList<string> Warnings
);

/// <summary>
/// The rules of "Claims Changes (D7)" in the design. This is a model for tests, not the implementation:
/// it has no database, no locks and no metadata rows.
/// </summary>
internal sealed class MergeModel(RealComposer composer, Rule without)
{
    public StartResult StartEmbedded(ClaimsDatabase stored)
    {
        if (stored.IsEmpty)
        {
            return Load(stored, [], recordFiles: false);
        }
        if (!stored.JournalIsEmpty)
        {
            return Nothing(stored);
        }
        ClaimsDatabase result = stored.Clone();
        result.JournalHasBase = true;
        return new(Outcome.Saved, result, "", []);
    }

    /// <summary>The initial load and reload-claims. Both keep the rows of system-reserved claim sets.</summary>
    public StartResult Load(ClaimsDatabase stored, Files disk, bool recordFiles = true)
    {
        Composition composed = composer.Compose(disk);
        if (composed.IsValid && without != Rule.ClaimTwice && Hierarchy.HasClaimTwice(composed.Claims))
        {
            return Refused(stored, "a claim is twice");
        }
        // As today, a fragment that cannot be composed leaves only the base claims
        Composition source = composed.IsValid ? composed : composer.Base;
        ClaimsDatabase result = new()
        {
            ClaimSets = new(stored.ClaimSets.Where(c => c.Value), StringComparer.OrdinalIgnoreCase),
            Claims = source.Claims.Select(c => c.Clone()).ToList(),
            Journal = composed.IsValid && recordFiles ? new(disk) : [],
            JournalHasBase = true,
        };
        foreach (string claimSet in source.ClaimSets)
        {
            result.ClaimSets.TryAdd(claimSet, true);
        }
        return new(Outcome.Saved, result, "", []);
    }

    /// <summary>A start in Hybrid mode.</summary>
    public StartResult Start(ClaimsDatabase stored, Files disk, bool databaseRefusesWrite = false)
    {
        if (stored.IsEmpty)
        {
            return databaseRefusesWrite ? Refused(stored, "database") : Load(stored, disk);
        }

        List<string> newFiles = disk.Keys.Where(path => !stored.Journal.ContainsKey(path)).ToList();
        bool isFirstMerge = stored.JournalIsEmpty;
        if (newFiles.Count == 0 && !isFirstMerge)
        {
            return Nothing(stored);
        }

        Composition composed = composer.Compose(FilesToCompose(stored, disk));
        if (!composed.IsValid)
        {
            return Refused(stored, "invalid");
        }
        if (without != Rule.ClaimTwice && Hierarchy.HasClaimTwice(composed.Claims))
        {
            return Refused(stored, "a claim is twice");
        }
        if (!isFirstMerge && newFiles.Exists(composed.IncompleteFiles.Contains))
        {
            return Refused(stored, "incomplete");
        }

        ClaimsDatabase merged = stored.Clone();
        List<string> warnings = [];
        string conflict = Merge(stored, merged, composed, newFiles, disk, isFirstMerge, warnings);
        if (conflict.Length == 0 && without != Rule.AccessCheck && GivesWiderAccess(stored, merged, composed))
        {
            conflict = "wider access";
        }
        if (conflict.Length > 0 || databaseRefusesWrite)
        {
            return Refused(stored, conflict.Length > 0 ? conflict : "database");
        }

        foreach (string path in newFiles)
        {
            merged.Journal[path] = disk[path];
        }
        merged.JournalHasBase = true;
        return new(Outcome.Saved, merged, "", warnings);
    }

    /// <summary>An applied file counts with the content that was applied.</summary>
    private Files FilesToCompose(ClaimsDatabase stored, Files disk) =>
        without == Rule.JournalContent
            ? disk
            : new(
                disk.Select(f => KeyValuePair.Create(f.Key, stored.Journal.GetValueOrDefault(f.Key, f.Value)))
            );

    private string Merge(
        ClaimsDatabase stored,
        ClaimsDatabase merged,
        Composition composed,
        List<string> newFiles,
        Files disk,
        bool isFirstMerge,
        List<string> warnings
    )
    {
        List<Fragment> fragments = newFiles.ConvertAll(path => Fragment.Parse(disk[path]));
        HashSet<string> added = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> registered = new(StringComparer.OrdinalIgnoreCase);

        foreach (string claimSet in fragments.Select(f => f.Defines).Where(name => name.Length > 0))
        {
            if (merged.ClaimSets.TryAdd(claimSet, true))
            {
                registered.Add(claimSet);
            }
        }

        // New domains go to the root, and before the claims below them
        IEnumerable<(string Claim, string Parent)> placed = fragments
            .SelectMany(f => f.Parents)
            .Where(p => Hierarchy.Find(composer.Base.Claims, p.Claim).Claim is null)
            .Select(p => (p.Claim, Parent: ""))
            .Concat(fragments.SelectMany(f => f.Children))
            .ToList();
        foreach (var (claim, parent) in placed)
        {
            string conflict = Place(merged, claim, parent, isFirstMerge, added);
            if (conflict.Length > 0)
            {
                return conflict;
            }
        }

        foreach (
            var (claim, defaults) in fragments.SelectMany(f => f.Parents).Where(p => p.Defaults.Length > 0)
        )
        {
            if (!isFirstMerge || added.Contains(claim))
            {
                Hierarchy.Find(merged.Claims, claim).Claim!.Defaults = Hierarchy
                    .Find(composed.Claims, claim)
                    .Claim!.Defaults;
            }
        }

        HashSet<string> named = new(registered, StringComparer.OrdinalIgnoreCase);
        foreach (var (claim, claimSet, grant) in fragments.SelectMany(f => f.Grants))
        {
            if (
                Hierarchy.Find(composed.Claims, claim).Claim is not { } composedClaim
                || !composedClaim.Grants.TryGetValue(claimSet, out string? composedGrant)
            )
            {
                continue; // Only the first merge gets here. It logs an incomplete fragment.
            }
            if (Hierarchy.Find(merged.Claims, claim).Claim is not { } mergedClaim)
            {
                // For example after upload-claims, which keeps the journal
                if (isFirstMerge || without == Rule.GrantOnMissingClaim)
                {
                    continue;
                }
                return "a grant on a claim that is not in the database";
            }
            if (isFirstMerge && !added.Contains(claim) && !registered.Contains(claimSet))
            {
                continue;
            }
            named.Add(claimSet);
            if (composedGrant == grant)
            {
                mergedClaim.Grants[claimSet] = grant;
            }
            else if (Hierarchy.Find(composer.Base.Claims, claim).Claim?.Grants.ContainsKey(claimSet) == true)
            {
                warnings.Add($"skipped {claimSet} on {claim}");
            }
            else if (!isFirstMerge && without != Rule.GrantOfAnotherFragment)
            {
                return "another grant for the same claim set and claim";
            }
            else
            {
                mergedClaim.Grants[claimSet] = composedGrant;
            }
        }
        if (!isFirstMerge)
        {
            named.UnionWith(fragments.Select(f => f.Defines).Where(name => name.Length > 0));
        }

        if (
            without != Rule.ReservedClaimSets
            && named.Any(name => !merged.ClaimSets.TryGetValue(name, out bool reserved) || !reserved)
        )
        {
            return "a claim set that is not system-reserved";
        }

        if (without != Rule.LeftoverWarning)
        {
            warnings.AddRange(Leftovers(merged, composed, placed.Select(p => p.Claim)));
        }
        return "";
    }

    private static string Place(
        ClaimsDatabase merged,
        string claim,
        string parentName,
        bool isFirstMerge,
        HashSet<string> added
    )
    {
        ClaimNode? parent = Hierarchy.Find(merged.Claims, parentName).Claim;
        if (parentName.Length > 0 && parent is null)
        {
            return "missing parent";
        }
        List<ClaimNode> target = parent?.Children ?? merged.Claims;
        var (existing, oldParent) = Hierarchy.Find(merged.Claims, claim);
        if (existing is null)
        {
            target.Add(new ClaimNode { Name = claim });
            added.Add(claim);
        }
        else if (oldParent != parent && !isFirstMerge)
        {
            if (Hierarchy.Walk([existing]).Any(x => x.Claim == parent))
            {
                return "impossible parent";
            }
            (oldParent?.Children ?? merged.Claims).Remove(existing);
            target.Add(existing);
        }
        return "";
    }

    private static IEnumerable<string> Leftovers(
        ClaimsDatabase merged,
        Composition composed,
        IEnumerable<string> claims
    )
    {
        foreach (string name in claims)
        {
            ClaimNode stored = Hierarchy.Find(merged.Claims, name).Claim!;
            ClaimNode inFiles = Hierarchy.Find(composed.Claims, name).Claim!;
            if (stored.Defaults.Length > 0 && inFiles.Defaults.Length == 0)
            {
                yield return $"default strategies stay on {name}";
            }
            foreach (string claimSet in stored.Grants.Keys.Where(c => !inFiles.Grants.ContainsKey(c)))
            {
                if (merged.ClaimSets.GetValueOrDefault(claimSet))
                {
                    yield return $"{claimSet} stays on {name}";
                }
            }
        }
    }

    private static bool GivesWiderAccess(ClaimsDatabase stored, ClaimsDatabase merged, Composition composed)
    {
        List<string> claimSets = merged.ClaimSets.Where(c => c.Value).Select(c => c.Key).ToList();
        var before = Hierarchy.Access(stored.ClaimSets.Keys, stored.Claims);
        var inFiles = Hierarchy.Access(composed.ClaimSets, composed.Claims);
        HashSet<string> hadChildren = Hierarchy
            .Walk(stored.Claims)
            .Where(x => x.Claim.Children.Count > 0)
            .Select(x => x.Claim.Name.ToLowerInvariant())
            .ToHashSet();
        return Hierarchy
            .Access(claimSets, merged.Claims)
            .Any(after =>
                after.Value.Any(access =>
                    !hadChildren.Contains(access.Claim)
                    && !(before.TryGetValue(after.Key, out var old) && old.Contains(access))
                    && !(inFiles.TryGetValue(after.Key, out var given) && given.Contains(access))
                )
            );
    }

    private static StartResult Nothing(ClaimsDatabase stored) => new(Outcome.NothingToDo, stored, "", []);

    private static StartResult Refused(ClaimsDatabase stored, string reason) =>
        new(Outcome.Refused, stored, reason, []);
}
