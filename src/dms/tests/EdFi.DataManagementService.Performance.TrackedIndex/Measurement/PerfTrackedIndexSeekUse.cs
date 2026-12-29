// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// How one authorization view probe used one candidate index.
/// </summary>
/// <param name="Index">The pinned candidate index.</param>
/// <param name="ReferencesInView">How often the view's arms join the index's table.</param>
/// <param name="Seeks">Executed reads of the index bounded by its key column.</param>
/// <param name="Accesses">Every read of the table in the plan, for review and comparison.</param>
/// <param name="Violations">Why the seeks do not count, when the plan contains a prohibited read.</param>
internal sealed record PerfTrackedIndexSeekUse(
    PerfTrackedIndexDefinition Index,
    int ReferencesInView,
    int Seeks,
    IReadOnlyList<PerfTrackedTableAccess> Accesses,
    IReadOnlyList<string> Violations
)
{
    /// <summary>
    /// The protocol's seek-use rule for this probe. The gate needs it from at least one probe per index.
    /// </summary>
    public bool IsVerified => Seeks > 0 && Violations.Count == 0;

    /// <summary>
    /// Evaluates a view probe only. An endpoint statement also reads its own tracked table, and an index
    /// used there says nothing about the view's arms.
    /// </summary>
    public static IReadOnlyList<PerfTrackedIndexSeekUse> Evaluate(
        PerfProvider provider,
        PerfReadChangesViewCell cell,
        PerfTrackedChangePlan plan
    )
    {
        ILookup<string, AuthViewJoin> trackedJoins = AuthObjectDefinitions
            .ReadChangesAuthorizationViewDefinitions.Single(view => view.Kind == cell.View)
            .ViewDefinition.Arms.SelectMany(arm => arm.Joins)
            .Where(join => join.Table.Schema.Value == "tracked_changes_edfi")
            .ToLookup(join => join.Table.Name);
        if (plan.Accesses.FirstOrDefault(access => !trackedJoins.Contains(access.Table)) is { } foreign)
        {
            throw new PerfObservationException(
                $"'{cell.Id}' reads {foreign.Table}, which its view does not."
            );
        }

        return
        [
            .. PerfTrackedIndexDefinition
                .FromOverlay(provider)
                .Where(index => trackedJoins.Contains(index.Table))
                .Select(index =>
                {
                    PerfTrackedTableAccess[] accesses =
                    [
                        .. plan.Accesses.Where(access => access.Table == index.Table),
                    ];
                    return new PerfTrackedIndexSeekUse(
                        index,
                        trackedJoins[index.Table].Count(),
                        accesses.Count(access => IsSeek(index, access)),
                        accesses,
                        provider == PerfProvider.Mssql ? [.. MssqlViolations(index, accesses)] : []
                    );
                }),
        ];
    }

    // Only a bounded index read has seek columns; a full, bitmap or heap read has none.
    private static bool IsSeek(PerfTrackedIndexDefinition index, PerfTrackedTableAccess access) =>
        access.Index == index.Name && access.Executions > 0 && access.SeekColumns.Contains(index.KeyColumns);

    private static IEnumerable<string> MssqlViolations(
        PerfTrackedIndexDefinition index,
        IEnumerable<PerfTrackedTableAccess> accesses
    )
    {
        foreach (PerfTrackedTableAccess access in accesses)
        {
            if (access.IsLookup)
            {
                yield return $"{access.Reference} looks up {access.Index}";
            }
            else if (access.Index == index.Name && access.Operator != "Index Seek")
            {
                yield return $"{access.Reference} reads the index by {access.Operator}";
            }
        }
    }
}
