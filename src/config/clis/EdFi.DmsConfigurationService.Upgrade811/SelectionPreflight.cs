// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DmsConfigurationService.Upgrade811;

internal enum UpgradeState
{
    Blocked,
    CommitOutcomeUnknown,
    Pending,
    Target,
}

// Detail and CdcGuidance are operator-facing messages supplied by the inspectors.
internal sealed record DatabaseInspection(UpgradeState State, string Detail, string? CdcGuidance = null);

internal sealed class SelectionPreflight(
    TextWriter output,
    Func<DatabaseSelection, DatabaseInspection> inspect,
    Func<IReadOnlyList<DatabaseSelection>, int> applyPending
)
{
    internal int Run(UpgradeMode mode, UpgradeSelection selection)
    {
        if (selection.Primaries.Count == 0)
        {
            output.WriteLine("CMS only. No DMS primaries were selected.");
        }

        var pending = new List<DatabaseSelection>();
        bool blocked = false;
        foreach (var database in selection.Primaries.Prepend(selection.Cms))
        {
            var result = inspect(database);
            output.WriteLine($"{database.Label} [{result.State}] {result.Detail}");
            if (result.CdcGuidance is not null)
            {
                output.WriteLine($"{database.Label} {result.CdcGuidance}");
            }

            if (result.State == UpgradeState.Pending)
            {
                pending.Add(database);
            }
            else if (result.State != UpgradeState.Target)
            {
                blocked = true;
            }
        }

        if (blocked)
        {
            return 1;
        }

        return mode == UpgradeMode.Apply && pending.Count > 0 ? applyPending(pending) : 0;
    }
}
