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
/// Holds a plan to what every plan of its shape must show, whichever one the optimizer chose. A plan
/// without it was not read properly, so nothing missing from it may count as absent.
/// </summary>
internal static class PerfTrackedChangePlanCoverage
{
    /// <param name="TrackedTables">The tracked tables the statement reads for itself.</param>
    /// <param name="ReplacedLiveTable">
    /// The table a <c>/deletes</c> statement searches for a live row that replaced the deleted one, which
    /// is its only anti join.
    /// </param>
    private sealed record Requirement(IReadOnlyList<string> TrackedTables, string? ReplacedLiveTable);

    private static readonly IReadOnlyDictionary<string, Requirement> _requirements =
        PerfTrackedChangeIndexScenarios
            .ViewCells.Select(cell =>
                KeyValuePair.Create(cell.Id, new Requirement(TrackedTablesOf(cell.View), null))
            )
            .Concat(
                PerfTrackedChangeIndexScenarios.EndpointShapes.Select(shape =>
                {
                    string resource = shape.Cell.Resource.ResourceName;
                    return KeyValuePair.Create(
                        shape.Id,
                        new Requirement(
                            [resource],
                            shape.Cell.Endpoint == PerfTrackedChangeEndpoint.Deletes
                                ? $"edfi.{resource}"
                                : null
                        )
                    );
                })
            )
            .Concat(
                PerfTrackedChangeIndexScenarios.DescriptorControlShapes.Select(shape =>
                    KeyValuePair.Create(
                        shape.Id,
                        new Requirement([PerfTrackedIndexDefinition.SharedDescriptor.Table], "dms.Descriptor")
                    )
                )
            )
            .ToDictionary();

    public static void Require(PerfProvider provider, string shapeId, PerfTrackedChangePlan plan)
    {
        if (!_requirements.TryGetValue(shapeId, out Requirement? requirement))
        {
            throw new PerfObservationException($"'{shapeId}' is not in the matrix.");
        }

        string[] unread = [.. requirement.TrackedTables.Except(plan.Accesses.Select(access => access.Table))];
        if (unread.Length > 0)
        {
            throw new PerfObservationException(
                $"The plan of '{shapeId}' does not read {string.Join(", ", unread)}."
            );
        }

        // Anti joins are read on PostgreSQL only.
        if (provider == PerfProvider.Mssql)
        {
            return;
        }

        string expected = requirement.ReplacedLiveTable ?? "";
        string found = string.Join(
            " and ",
            plan.AntiJoins.Select(join => string.Join("+", join.ProbedTables))
        );
        if (found != expected)
        {
            throw new PerfObservationException(
                $"The plan of '{shapeId}' has anti joins against '{found}', not '{expected}'."
            );
        }
    }

    private static string[] TrackedTablesOf(ReadChangesAuthViewKind view) =>
        [
            .. AuthObjectDefinitions
                .ReadChangesAuthorizationViewDefinitions.Single(definition => definition.Kind == view)
                .ViewDefinition.Arms.SelectMany(arm => arm.Joins)
                .Where(join => join.Table.Schema.Value == "tracked_changes_edfi")
                .Select(join => join.Table.Name)
                .Distinct(),
        ];
}
