// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

/// <summary>
/// The bound values of the tracked-change index matrix at one data scale, and what seeded data must
/// satisfy for each value to mean what its cell says.
/// </summary>
public sealed record PerfTrackedChangeIndexSeedContract
{
    public const long MinimumRowsPerTrackedTable = 10_000_000;

    public const long MinimumDistrictSubjects = 50_000;

    /// <summary>
    /// A school through which each of the four views resolves exactly one person.
    /// </summary>
    public const long SingleSubjectEducationOrganizationId = 255_901_001;

    /// <summary>
    /// A district whose schools resolve at least <see cref="MinimumDistrictSubjects"/> distinct people
    /// through each of the four views at full scale. The claim stays one id; the hierarchy supplies
    /// the scale.
    /// </summary>
    public const long DistrictEducationOrganizationId = 255_901;

    /// <summary>
    /// The one namespace prefix the descriptor controls claim. Its case matches the seeded namespaces, so
    /// both engines' LIKE agree on it.
    /// </summary>
    public const string ClaimNamespacePrefix = "uri://ed-fi.org";

    private PerfTrackedChangeIndexSeedContract(string name, long rowsPerTrackedTable)
    {
        Name = name;
        RowsPerTrackedTable = rowsPerTrackedTable;
    }

    /// <summary>
    /// The only scale whose results may decide an index.
    /// </summary>
    public static PerfTrackedChangeIndexSeedContract Full { get; } = new("full", MinimumRowsPerTrackedTable);

    /// <summary>
    /// Proves the generator and loader. It is below both workload floors, so it can never decide an index.
    /// </summary>
    public static PerfTrackedChangeIndexSeedContract Smoke { get; } = new("smoke", 40_000);

    public string Name { get; }

    /// <summary>
    /// Rows in each measured tracked-change table. They carry ChangeVersions 1 through this value with
    /// no gaps, so every window selects a known number of rows before endpoint and authorization filters.
    /// Each table numbers its own rows. Production draws versions from one sequence, so two tables never
    /// share one, but no measured statement compares versions between tables.
    /// </summary>
    public long RowsPerTrackedTable { get; }

    /// <summary>
    /// The width of <see cref="PerfChangeVersionWindow.BothNarrow"/>: the newest one percent.
    /// </summary>
    public long NarrowWindowRows => RowsPerTrackedTable / 100;

    /// <summary>
    /// The rows one bulk insert adds: one percent of its table, so 100,000 at full scale.
    /// </summary>
    public long WriteBatchRows => RowsPerTrackedTable / 100;

    public static long ClaimEducationOrganizationId(PerfSubjectCardinality cardinality) =>
        cardinality switch
        {
            PerfSubjectCardinality.SingleSubject => SingleSubjectEducationOrganizationId,
            PerfSubjectCardinality.District => DistrictEducationOrganizationId,
            _ => throw new ArgumentOutOfRangeException(nameof(cardinality), cardinality, null),
        };

    public ChangeVersionRange ChangeVersionRange(PerfChangeVersionWindow window) =>
        window switch
        {
            PerfChangeVersionWindow.NoBounds => new(null, null),
            PerfChangeVersionWindow.MinOnly => new((RowsPerTrackedTable / 2) + 1, null),
            PerfChangeVersionWindow.MaxOnly => new(null, RowsPerTrackedTable / 2),
            PerfChangeVersionWindow.BothFull => new(1, RowsPerTrackedTable),
            PerfChangeVersionWindow.BothNarrow => new(
                RowsPerTrackedTable - NarrowWindowRows + 1,
                RowsPerTrackedTable
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(window), window, null),
        };

    /// <summary>
    /// Why valid data leaves a cell without rows, or null when the cell must return some. Expected-empty
    /// cells are measured for regressions but show no benefit.
    /// </summary>
    public static string? ExpectedEmptyReason(PerfTrackedChangeEndpointCell cell) =>
        cell switch
        {
            {
                Endpoint: PerfTrackedChangeEndpoint.KeyChanges,
                Resource.ResourceName: not "StudentSchoolAssociation"
            } => "The API rejects identity changes for this resource and for everything its key references.",
            {
                Endpoint: PerfTrackedChangeEndpoint.Deletes,
                Resource.ResourceName: "Contact",
                Window: PerfChangeVersionWindow.MaxOnly,
                Cardinality: PerfSubjectCardinality.SingleSubject
            } => "One contact is deleted once, and that delete is placed in the newest one percent.",
            _ => null,
        };
}
