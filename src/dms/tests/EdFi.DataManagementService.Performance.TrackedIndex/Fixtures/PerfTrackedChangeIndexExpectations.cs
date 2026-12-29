// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.External.Security;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// Rows of the shared descriptor history that the descriptor predicates treat alike.
/// </summary>
public sealed record PerfDescriptorHistoryGroup(
    string DescriptorType,
    bool IsInClaimedNamespace,
    bool IsLiveAgain
);

/// <summary>
/// The deletes of one resource that a claim may see, and how many of them name an identity that is live
/// again. <c>/deletes</c> must leave those out.
/// </summary>
public sealed record PerfDeleteOverlap(
    string ResourceName,
    PerfSubjectCardinality Cardinality,
    long AuthorizedDeletes,
    long LiveAgain
);

/// <summary>
/// What the matrix must return over a fixture: the people each view cell resolves and the total count of
/// each endpoint and descriptor control cell, keyed by cell id. They come from reading the fixture's rows and applying the
/// view, authorization, window and recreated-resource rules, never from how the rows were generated, so
/// a database that disagrees has the wrong rows or the wrong rules.
/// <para>
/// Memory grows with the measured district, not with the tables.
/// </para>
/// </summary>
public sealed record PerfTrackedChangeIndexExpectations(
    IReadOnlyDictionary<string, long> ResolvedSubjects,
    IReadOnlyDictionary<string, long> TotalCounts,
    IReadOnlyDictionary<PerfDescriptorHistoryGroup, long> DescriptorHistory,
    IReadOnlyList<PerfDeleteOverlap> DeleteOverlap
)
{
    /// <summary>
    /// How one resource's rows are authorized and how a delete finds its recreated live row.
    /// </summary>
    private sealed record ResourceRules(
        ReadChangesAuthViewKind View,
        string PersonColumn,
        string? EducationOrganizationColumn,
        IReadOnlyList<(string Old, string Live)> Key,
        string? Descriptor = null
    );

    private static readonly IReadOnlyDictionary<string, ResourceRules> _rules = new Dictionary<
        string,
        ResourceRules
    >
    {
        ["StudentSchoolAssociation"] = new(
            ReadChangesAuthViewKind.Student,
            "OldStudent_DocumentId",
            "OldSchoolId_Unified",
            [
                ("OldEntryDate", "EntryDate"),
                ("OldSchoolId_Unified", "SchoolId_Unified"),
                ("OldStudent_StudentUniqueId", "Student_StudentUniqueId"),
            ]
        ),
        ["StudentContactAssociation"] = new(
            ReadChangesAuthViewKind.Student,
            "OldStudent_DocumentId",
            null,
            [
                ("OldContact_ContactUniqueId", "Contact_ContactUniqueId"),
                ("OldStudent_StudentUniqueId", "Student_StudentUniqueId"),
            ]
        ),
        ["StaffEducationOrganizationAssignmentAssociation"] = new(
            ReadChangesAuthViewKind.Staff,
            "OldStaff_DocumentId",
            "OldEducationOrganization_EducationOrganizationId",
            [
                ("OldBeginDate", "BeginDate"),
                (
                    "OldEducationOrganization_EducationOrganizationId",
                    "EducationOrganization_EducationOrganizationId"
                ),
                ("OldStaffUniqueId_Unified", "StaffUniqueId_Unified"),
            ],
            "StaffClassificationDescriptor"
        ),
        ["StaffEducationOrganizationEmploymentAssociation"] = new(
            ReadChangesAuthViewKind.Staff,
            "OldStaff_DocumentId",
            "OldEducationOrganization_EducationOrganizationId",
            [
                ("OldHireDate", "HireDate"),
                (
                    "OldEducationOrganization_EducationOrganizationId",
                    "EducationOrganization_EducationOrganizationId"
                ),
                ("OldStaff_StaffUniqueId", "Staff_StaffUniqueId"),
            ],
            "EmploymentStatusDescriptor"
        ),
        ["StudentEducationOrganizationResponsibilityAssociation"] = new(
            ReadChangesAuthViewKind.StudentDeletedResponsibility,
            "OldStudent_DocumentId",
            null,
            [
                ("OldBeginDate", "BeginDate"),
                (
                    "OldEducationOrganization_EducationOrganizationId",
                    "EducationOrganization_EducationOrganizationId"
                ),
                ("OldStudent_StudentUniqueId", "Student_StudentUniqueId"),
            ],
            "ResponsibilityDescriptor"
        ),
        ["Contact"] = new(
            ReadChangesAuthViewKind.Contact,
            "DocumentId",
            null,
            [("OldContactUniqueId", "ContactUniqueId")]
        ),
    };

    public static PerfTrackedChangeIndexExpectations Evaluate(
        PerfTrackedChangeIndexFixture fixture,
        PerfTrackedChangeIndexSeedContract contract
    )
    {
        Dictionary<string, long> resolvedSubjects = [];
        Dictionary<PerfSubjectCardinality, Claim> claims = [];
        foreach (PerfSubjectCardinality cardinality in Enum.GetValues<PerfSubjectCardinality>())
        {
            Claim claim = Resolve(
                fixture,
                PerfTrackedChangeIndexSeedContract.ClaimEducationOrganizationId(cardinality)
            );
            claims.Add(cardinality, claim);
            foreach (
                PerfReadChangesViewCell cell in PerfTrackedChangeIndexScenarios.ViewCells.Where(cell =>
                    cell.Cardinality == cardinality
                )
            )
            {
                resolvedSubjects.Add(cell.Id, claim.Subjects[cell.View].Count);
            }
        }

        Dictionary<string, long> totalCounts = [];
        List<PerfDeleteOverlap> overlap = [];
        foreach (
            var cells in PerfTrackedChangeIndexScenarios.EndpointCells.GroupBy(cell =>
                (cell.Resource.ResourceName, cell.Cardinality)
            )
        )
        {
            List<Match> matches = AuthorizedMatches(
                fixture,
                cells.Key.ResourceName,
                claims[cells.Key.Cardinality]
            );
            long authorizedDeletes = matches.LongCount(match => match.IsDelete);
            long liveAgain = matches.RemoveAll(match => match.IsLiveAgain);
            overlap.Add(new(cells.Key.ResourceName, cells.Key.Cardinality, authorizedDeletes, liveAgain));
            foreach (PerfTrackedChangeEndpointCell cell in cells)
            {
                ChangeVersionRange window = contract.ChangeVersionRange(cell.Window);
                IEnumerable<Match> inWindow = matches.Where(match =>
                    match.IsDelete == (cell.Endpoint is PerfTrackedChangeEndpoint.Deletes)
                    && match.ChangeVersion >= (window.MinChangeVersion ?? long.MinValue)
                    && match.ChangeVersion <= (window.MaxChangeVersion ?? long.MaxValue)
                );
                // Key changes are collapsed to one item for each document.
                totalCounts.Add(cell.Id, inWindow.DistinctBy(match => match.DocumentId).LongCount());
            }
        }

        return new PerfTrackedChangeIndexExpectations(
            resolvedSubjects,
            totalCounts,
            CountDescriptorHistory(fixture, contract, totalCounts),
            overlap
        );
    }

    /// <summary>
    /// Adds the total count of every descriptor control and returns how the whole history is distributed.
    /// </summary>
    private static Dictionary<PerfDescriptorHistoryGroup, long> CountDescriptorHistory(
        PerfTrackedChangeIndexFixture fixture,
        PerfTrackedChangeIndexSeedContract contract,
        Dictionary<string, long> totalCounts
    )
    {
        PerfSeedTable live = fixture.Descriptors;
        int liveType = IndexOf(live, "ResourceKeyId");
        int[] liveUri = [IndexOf(live, "Namespace"), IndexOf(live, "CodeValue")];
        HashSet<(short, string)> liveUris =
        [
            .. live.Rows.Select(row => ((short)row[liveType]!, FoldedUri(liveUri, row))),
        ];

        PerfSeedTable history = fixture.DescriptorHistory;
        int version = IndexOf(history, "ChangeVersion");
        int type = IndexOf(history, "ResourceKeyId");
        int[] uri = [IndexOf(history, "OldNamespace"), IndexOf(history, "OldCodeValue")];
        Dictionary<short, string> typeNames = PerfTrackedChangeIndexFixture.DescriptorTypes.ToDictionary(
            fixture.ResourceKeyIdOf
        );
        (PerfDescriptorControlCell Cell, ChangeVersionRange Window)[] controls =
        [
            .. PerfTrackedChangeIndexScenarios.DescriptorControlCells.Select(cell =>
                (cell, contract.ChangeVersionRange(cell.Window))
            ),
        ];
        foreach (PerfDescriptorControlCell cell in PerfTrackedChangeIndexScenarios.DescriptorControlCells)
        {
            totalCounts.Add(cell.Id, 0);
        }

        Dictionary<PerfDescriptorHistoryGroup, long> groups = [];
        foreach (object?[] row in history.Rows)
        {
            PerfDescriptorHistoryGroup group = new(
                typeNames[(short)row[type]!],
                ((string)row[uri[0]]!).StartsWith(
                    PerfTrackedChangeIndexSeedContract.ClaimNamespacePrefix,
                    StringComparison.Ordinal
                ),
                liveUris.Contains(((short)row[type]!, FoldedUri(uri, row)))
            );
            groups[group] = groups.GetValueOrDefault(group) + 1;
            if (
                group.IsLiveAgain
                || group.DescriptorType != PerfTrackedChangeIndexScenarios.DescriptorControlResourceName
            )
            {
                continue;
            }

            long changeVersion = (long)row[version]!;
            foreach ((PerfDescriptorControlCell cell, ChangeVersionRange window) in controls)
            {
                if (
                    changeVersion >= (window.MinChangeVersion ?? long.MinValue)
                    && changeVersion <= (window.MaxChangeVersion ?? long.MaxValue)
                    && (
                        group.IsInClaimedNamespace
                        || cell.AuthorizationStrategyName != AuthorizationStrategyNameConstants.NamespaceBased
                    )
                )
                {
                    totalCounts[cell.Id]++;
                }
            }
        }

        return groups;

        // A descriptor's identity is its whole URI without regard to case.
        static string FoldedUri(int[] columns, object?[] row) =>
            $"{row[columns[0]]}#{row[columns[1]]}".ToLowerInvariant();
    }

    /// <summary>
    /// The number each compiled statement must report, keyed by shape id: rows for a page, and the value
    /// itself for a count or view probe.
    /// </summary>
    public IReadOnlyDictionary<string, long> StatementResults(int pageSize) =>
        ResolvedSubjects
            .Concat(
                PerfTrackedChangeIndexScenarios
                    .EndpointShapes.Select(shape => (shape.Id, CellId: shape.Cell.Id, shape.Statement))
                    .Concat(
                        PerfTrackedChangeIndexScenarios.DescriptorControlShapes.Select(shape =>
                            (shape.Id, CellId: shape.Cell.Id, shape.Statement)
                        )
                    )
                    .Select(shape =>
                    {
                        long total = TotalCounts[shape.CellId];
                        return KeyValuePair.Create(
                            shape.Id,
                            shape.Statement is PerfTrackedChangeStatement.Page
                                ? Math.Min(total, pageSize)
                                : total
                        );
                    })
            )
            .ToDictionary();

    /// <summary>
    /// Why results over this data may not decide an index. Empty only for data that meets the evidence
    /// protocol's workload floors and has rows wherever valid data can.
    /// </summary>
    public IReadOnlyList<string> AcceptanceFailures(PerfTrackedChangeIndexSeedContract contract)
    {
        List<string> failures = [];
        if (contract.RowsPerTrackedTable < PerfTrackedChangeIndexSeedContract.MinimumRowsPerTrackedTable)
        {
            failures.Add($"Each tracked table holds only {contract.RowsPerTrackedTable} rows.");
        }

        failures.AddRange(
            PerfTrackedChangeIndexScenarios
                .ViewCells.Where(cell =>
                    cell.Cardinality is PerfSubjectCardinality.SingleSubject
                        ? ResolvedSubjects[cell.Id] != 1
                        : ResolvedSubjects[cell.Id]
                            < PerfTrackedChangeIndexSeedContract.MinimumDistrictSubjects
                )
                .Select(cell => $"{cell.Id} resolves {ResolvedSubjects[cell.Id]} subjects.")
        );
        failures.AddRange(
            PerfTrackedChangeIndexScenarios
                .EndpointCells.Where(cell =>
                    (TotalCounts[cell.Id] == 0)
                    != (PerfTrackedChangeIndexSeedContract.ExpectedEmptyReason(cell) is not null)
                )
                .Select(cell => $"{cell.Id} returns {TotalCounts[cell.Id]} rows.")
        );
        failures.AddRange(
            PerfTrackedChangeIndexScenarios
                .DescriptorControlCells.Where(cell => TotalCounts[cell.Id] == 0)
                .Select(cell => $"{cell.Id} returns 0 rows.")
        );
        return failures;
    }

    private sealed record Claim(
        HashSet<long> EducationOrganizations,
        IReadOnlyDictionary<ReadChangesAuthViewKind, HashSet<long>> Subjects
    );

    private sealed record Match(
        long ChangeVersion,
        long DocumentId,
        bool IsDelete,
        string? Key,
        bool IsLiveAgain = false
    );

    private static Claim Resolve(PerfTrackedChangeIndexFixture fixture, long claimedId)
    {
        HashSet<long> organizations = [claimedId];
        organizations.UnionWith(
            People(
                Live(fixture, "School"),
                "LocalEducationAgency_LocalEducationAgencyId",
                [claimedId],
                "SchoolId"
            )
        );

        const string organization = "EducationOrganization_EducationOrganizationId";
        HashSet<long> students = Reached(
            "StudentSchoolAssociation",
            "SchoolId_Unified",
            organizations,
            "Student_DocumentId"
        );
        HashSet<long> staff = Reached(
            "StaffEducationOrganizationAssignmentAssociation",
            organization,
            organizations,
            "Staff_DocumentId"
        );
        staff.UnionWith(
            Reached(
                "StaffEducationOrganizationEmploymentAssociation",
                organization,
                organizations,
                "Staff_DocumentId"
            )
        );

        return new Claim(
            organizations,
            new Dictionary<ReadChangesAuthViewKind, HashSet<long>>
            {
                [ReadChangesAuthViewKind.Student] = students,
                [ReadChangesAuthViewKind.Contact] = Reached(
                    "StudentContactAssociation",
                    "Student_DocumentId",
                    students,
                    "Contact_DocumentId"
                ),
                [ReadChangesAuthViewKind.Staff] = staff,
                [ReadChangesAuthViewKind.StudentDeletedResponsibility] = Reached(
                    "StudentEducationOrganizationResponsibilityAssociation",
                    organization,
                    organizations,
                    "Student_DocumentId"
                ),
            }
        );

        // Every view reads an association's live rows and the old values of its tracked rows.
        HashSet<long> Reached(string resourceName, string from, HashSet<long> allowed, string to) =>
            [
                .. People(Live(fixture, resourceName), from, allowed, to),
                .. People(Tracked(fixture, resourceName), $"Old{from}", allowed, $"Old{to}"),
            ];
    }

    private static IEnumerable<long> People(
        PerfSeedTable table,
        string from,
        HashSet<long> allowed,
        string to
    )
    {
        int fromIndex = IndexOf(table, from);
        int toIndex = IndexOf(table, to);
        return table
            .Rows.Where(row => allowed.Contains((long)row[fromIndex]!))
            .Select(row => (long)row[toIndex]!);
    }

    /// <summary>
    /// The resource's authorized tracked rows, with the deletes whose identity is live again marked.
    /// </summary>
    private static List<Match> AuthorizedMatches(
        PerfTrackedChangeIndexFixture fixture,
        string resourceName,
        Claim claim
    )
    {
        ResourceRules rules = _rules[resourceName];
        PerfSeedTable tracked = Tracked(fixture, resourceName);
        int version = IndexOf(tracked, "ChangeVersion");
        int document = IndexOf(tracked, "DocumentId");
        int person = IndexOf(tracked, rules.PersonColumn);
        int? organization = rules.EducationOrganizationColumn is { } column ? IndexOf(tracked, column) : null;
        // Any new identity value marks a key change; a delete has none.
        int[] newValues =
        [
            .. Enumerable
                .Range(0, tracked.Columns.Count)
                .Where(index => tracked.Columns[index].StartsWith("New", StringComparison.Ordinal)),
        ];
        int[] key = [.. rules.Key.Select(pair => IndexOf(tracked, pair.Old))];
        int[] descriptor = rules.Descriptor is null
            ? []
            :
            [
                IndexOf(tracked, $"Old{rules.Descriptor}_Namespace"),
                IndexOf(tracked, $"Old{rules.Descriptor}_CodeValue"),
            ];

        HashSet<long> people = claim.Subjects[rules.View];
        List<Match> matches =
        [
            .. tracked
                .Rows.Where(row =>
                    people.Contains((long)row[person]!)
                    && (
                        organization is not { } index
                        || claim.EducationOrganizations.Contains((long)row[index]!)
                    )
                )
                .Select(row =>
                {
                    bool isDelete = Array.TrueForAll(newValues, index => row[index] is null);
                    return new Match(
                        (long)row[version]!,
                        (long)row[document]!,
                        isDelete,
                        isDelete ? KeyText([.. key, .. descriptor], row) : null
                    );
                }),
        ];

        HashSet<string> deletedKeys = [.. matches.Where(match => match.IsDelete).Select(match => match.Key!)];
        deletedKeys.IntersectWith(LiveKeys(fixture, resourceName, rules));
        return
        [
            .. matches.Select(match =>
                match.IsDelete && deletedKeys.Contains(match.Key!) ? match with { IsLiveAgain = true } : match
            ),
        ];
    }

    private static IEnumerable<string> LiveKeys(
        PerfTrackedChangeIndexFixture fixture,
        string resourceName,
        ResourceRules rules
    )
    {
        PerfSeedTable live = Live(fixture, resourceName);
        int[] key = [.. rules.Key.Select(pair => IndexOf(live, pair.Live))];
        if (rules.Descriptor is null)
        {
            return live.Rows.Select(row => KeyText(key, row));
        }

        PerfSeedTable descriptors = fixture.Descriptors;
        int[] uri = [IndexOf(descriptors, "Namespace"), IndexOf(descriptors, "CodeValue")];
        int id = IndexOf(descriptors, "DescriptorId");
        Dictionary<int, string> uriById = descriptors.Rows.ToDictionary(
            row => (int)row[id]!,
            row => KeyText(uri, row)
        );
        int descriptor = IndexOf(live, $"{rules.Descriptor}_DescriptorId");
        return live.Rows.Select(row => $"{KeyText(key, row)}|{uriById[(int)row[descriptor]!]}");
    }

    private static string KeyText(int[] columns, object?[] row) =>
        string.Join('|', columns.Select(index => Convert.ToString(row[index], CultureInfo.InvariantCulture)));

    private static PerfSeedTable Live(PerfTrackedChangeIndexFixture fixture, string resourceName) =>
        fixture.LiveTables.Single(table => table.Table.Name == resourceName);

    private static PerfSeedTable Tracked(PerfTrackedChangeIndexFixture fixture, string resourceName) =>
        fixture.TrackedTables.Single(table => table.Table.Name == resourceName);

    private static int IndexOf(PerfSeedTable table, string column)
    {
        for (int index = 0; index < table.Columns.Count; index++)
        {
            if (table.Columns[index] == column)
            {
                return index;
            }
        }

        throw new ArgumentException($"{table.Table} seeds no column '{column}'.", nameof(column));
    }
}
