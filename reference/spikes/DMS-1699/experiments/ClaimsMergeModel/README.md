# ClaimsMergeModel

[Design: Claims Changes (D7)](../../../../design/extension-lifecycle-DMS-1699/design.md#claims-changes-d7) · [DMS-1699](https://edfi.atlassian.net/browse/DMS-1699)

This console project checks the rules of the claims merge that the design proposes for [DMS-1603](https://edfi.atlassian.net/browse/DMS-1603).
It is outside the solutions and CI.

**It is a model, not the implementation.** Do not copy `MergeModel.cs` to the Configuration Service.
It has no database, no locks, no metadata rows and no log.

## What It Does

It runs random sequences of changes: add, edit, remove, replace and bring back fragment files, change the claims mode, reload, upload, delete a claim set with SQL, change grants as a tenant, and refuse a write.
After every start in `Hybrid`, it checks rules 2 to 6 of the [matrix](../../../../design/extension-lifecycle-DMS-1699/design.md#claims-state-and-failure-matrix).

- The composer, the validator and the access resolver are the real ones of the Configuration Service. The base claims are small and made up.
- `Scenario.cs` checks the result against the JSON of the fragments, not against the model.
- The program also leaves out one rule at a time. The checks must then find an error. Otherwise the test proves nothing about that rule.

## Run It

From the root of the repository:

```sh
dotnet run -c Release --project reference/spikes/DMS-1699/experiments/ClaimsMergeModel -- 20000 1
```

The arguments are the number of sequences and the seed. The same numbers give the same sequences.
A run with the values above takes less than a minute. Each line must start with `OK`, and the exit code is then 0.
When a rule is broken, the program prints the shortest sequence that breaks it.

## What It Found

| Problem in an earlier version of the design | Rule that solves it |
| --- | --- |
| A new file with a grant that the old file also has was recorded and never applied | `GrantOfAnotherFragment` |
| A reload could store a claim twice, and later merges were refused | `ClaimTwice` |
| A grant or default strategy that a new file no longer has stayed without a warning | `LeftoverWarning` |
| After `upload-claims`, a grant on a claim that only the files have was lost without a warning | `GrantOnMissingClaim` |

## What It Does Not Cover

Locks, two instances, lost connections, transactions, metadata rows, restored backups, `Filesystem` mode, the survey reader policy, a base document that changes with a release, and content that a later release refuses.
DMS-1603 must test these with the real code.
