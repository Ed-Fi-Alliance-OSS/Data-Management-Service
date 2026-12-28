// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Performance.Harness.Configuration;

/// <summary>
/// The bound values of the tracked-change index matrix, and what seeded data must satisfy for each
/// value to mean what its cell says. The seed owes these statements; nothing here checks them.
/// </summary>
public static class PerfTrackedChangeIndexSeedContract
{
    /// <summary>
    /// Rows in each measured tracked-change table. They carry ChangeVersions 1 through this value with
    /// no gaps, so every window selects a known number of rows before endpoint and authorization filters.
    /// </summary>
    public const long RowsPerTrackedTable = 10_000_000;

    /// <summary>
    /// The width of <see cref="PerfChangeVersionWindow.BothNarrow"/>: the newest one percent.
    /// </summary>
    public const long NarrowWindowRows = RowsPerTrackedTable / 100;

    /// <summary>
    /// A school through which each of the four views resolves exactly one person.
    /// </summary>
    public const long SingleSubjectEducationOrganizationId = 255_901_001;

    /// <summary>
    /// A district whose schools resolve at least <see cref="MinimumDistrictSubjects"/> distinct people
    /// through each of the four views. The claim stays one id; the hierarchy supplies the scale.
    /// </summary>
    public const long DistrictEducationOrganizationId = 255_901;

    public const long MinimumDistrictSubjects = 50_000;

    public static long ClaimEducationOrganizationId(PerfSubjectCardinality cardinality) =>
        cardinality switch
        {
            PerfSubjectCardinality.SingleSubject => SingleSubjectEducationOrganizationId,
            PerfSubjectCardinality.District => DistrictEducationOrganizationId,
            _ => throw new ArgumentOutOfRangeException(nameof(cardinality), cardinality, null),
        };

    public static ChangeVersionRange ChangeVersionRange(PerfChangeVersionWindow window) =>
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
}
