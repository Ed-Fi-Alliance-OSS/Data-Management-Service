// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Fixtures;

internal static class TrackedChangeIndexFixtures
{
    public static readonly string BaselineDirectory = FixturePathResolver.ResolveRepositoryRelativePath(
        AppContext.BaseDirectory,
        PerfTrackedChangeIndexInputs.BaselineFixtureDirectory
    );

    public static PerfTrackedChangeIndexFixture Create(PerfTrackedChangeIndexSeedContract contract) =>
        new(
            contract,
            PerfTrackedChangeIndexFixture.ResourceKeyIds(
                EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(BaselineDirectory)
            )
        );
}

/// <summary>
/// One seed table held in memory, read by column name.
/// </summary>
internal sealed class LoadedTable(PerfSeedTable table)
{
    private readonly Dictionary<string, int> _indexes = table
        .Columns.Select((column, index) => (column, index))
        .ToDictionary(pair => pair.column, pair => pair.index);

    public PerfSeedTable Definition => table;

    public IReadOnlyList<object?[]> Rows { get; } = [.. table.Rows];

    public T Get<T>(object?[] row, string column) => (T)row[_indexes[column]]!;

    public string Text(object?[] row, params string[] columns) =>
        string.Join(
            '|',
            columns.Select(column => Convert.ToString(row[_indexes[column]], CultureInfo.InvariantCulture))
        );
}

[TestFixture]
public class Given_A_Perf_Seeded_Permutation
{
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(5)]
    [TestCase(1_000)]
    [TestCase(39_990)]
    public void It_shuffles_every_value_once_and_inverts(int size)
    {
        PerfSeededPermutation permutation = new(size, seed: 7);
        long[] shuffled = [.. Enumerable.Range(0, size).Select(value => permutation.Apply(value))];

        shuffled.Order().Should().Equal(Enumerable.Range(0, size).Select(value => (long)value));
        shuffled.Select(permutation.Invert).Should().Equal(Enumerable.Range(0, size).Select(v => (long)v));
    }

    [Test]
    public void It_inverts_at_the_largest_size()
    {
        PerfSeededPermutation permutation = new(int.MaxValue, seed: 7);

        foreach (long value in new long[] { 0, 1, int.MaxValue / 2, int.MaxValue - 1 })
        {
            long shuffled = permutation.Apply(value);
            shuffled.Should().BeInRange(0, int.MaxValue - 1);
            permutation.Invert(shuffled).Should().Be(value);
        }
    }

    [Test]
    public void It_depends_on_the_seed()
    {
        PerfSeededPermutation first = new(1_000, seed: 7);
        PerfSeededPermutation second = new(1_000, seed: 8);

        Enumerable
            .Range(0, 1_000)
            .Count(value => first.Apply(value) == second.Apply(value))
            .Should()
            .BeLessThan(20);
    }
}

[TestFixture]
public partial class Given_The_Tracked_Change_Index_Smoke_Fixture
{
    private const string Enrollment = "StudentSchoolAssociation";
    private const string StudentContact = "StudentContactAssociation";
    private const string Assignment = "StaffEducationOrganizationAssignmentAssociation";
    private const string Employment = "StaffEducationOrganizationEmploymentAssociation";
    private const string Responsibility = "StudentEducationOrganizationResponsibilityAssociation";
    private const string Contact = "Contact";
    private const string OrganizationId = "EducationOrganization_EducationOrganizationId";

    private PerfTrackedChangeIndexFixture _fixture = null!;
    private Dictionary<string, LoadedTable> _live = null!;
    private Dictionary<string, LoadedTable> _tracked = null!;
    private LoadedTable _documents = null!;
    private LoadedTable _descriptors = null!;
    private LoadedTable _descriptorHistory = null!;
    private PerfTrackedChangeIndexExpectations _expectations = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _fixture = TrackedChangeIndexFixtures.Create(PerfTrackedChangeIndexSeedContract.Smoke);
        _live = _fixture.LiveTables.ToDictionary(table => table.Table.Name, table => new LoadedTable(table));
        _tracked = _fixture.TrackedTables.ToDictionary(
            table => table.Table.Name,
            table => new LoadedTable(table)
        );
        _documents = new LoadedTable(_fixture.Documents);
        _descriptors = new LoadedTable(_fixture.Descriptors);
        _descriptorHistory = new LoadedTable(_fixture.DescriptorHistory);
        _expectations = PerfTrackedChangeIndexExpectations.Evaluate(
            _fixture,
            PerfTrackedChangeIndexSeedContract.Smoke
        );
    }

    [Test]
    public void It_generates_the_pinned_rows()
    {
        // A change here means new data: raise GeneratorVersion with it.
        PerfTrackedChangeIndexFixture.GeneratorVersion.Should().Be(1);
        PerfTrackedChangeIndexFixture.Seed.Should().Be(1357);
        ContentSha256(PrimaryAssociationTables())
            .Should()
            .Be("ab708e800b8aa471b40a9f25d4a9c0746ef20e6543c517c86fb1baaac7b54011");
        ContentSha256([_descriptorHistory])
            .Should()
            .Be("82d1ea046cde479448bbe134fb23e35418e7ae7dd3ae3f98e3737fe3fc05fe23");
        ContentSha256(_fixture.WriteInputs.Select(input => new LoadedTable(input.Table)))
            .Should()
            .Be("1f4b9363ef059348b9e02b294a1ce7107d3582ee8eff4844572b950ec579bb8b");
    }

    private static string ContentSha256(IEnumerable<LoadedTable> tables)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (LoadedTable table in tables)
        {
            hash.AppendData(
                Encoding.UTF8.GetBytes(
                    $"{table.Definition.Table}:{string.Join(',', table.Definition.Columns)}\n"
                )
            );
            foreach (object?[] row in table.Rows)
            {
                hash.AppendData(
                    Encoding.UTF8.GetBytes(table.Text(row, [.. table.Definition.Columns]) + "\n")
                );
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    [Test]
    public void It_supplies_every_column_the_schema_requires_and_none_it_computes()
    {
        EffectiveSchemaSet schema = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
            TrackedChangeIndexFixtures.BaselineDirectory
        );
        string ddl = DdlPipelineHelpers.BuildDdlForDialect(schema, SqlDialect.Pgsql).CombinedSql;

        foreach (LoadedTable table in AllTables())
        {
            string name = SqlIdentifierQuoter.QuoteTableName(SqlDialect.Pgsql, table.Definition.Table);
            Match create = Regex.Match(
                ddl,
                $@"CREATE TABLE IF NOT EXISTS {Regex.Escape(name)}\s*\((.*?)\n\);",
                RegexOptions.Singleline
            );
            create.Success.Should().BeTrue(name);
            Match[] columns = [.. ColumnDefinition().Matches(create.Groups[1].Value).Cast<Match>()];
            IEnumerable<string> writable = columns
                .Where(column => !column.Value.Contains(" STORED"))
                .Select(column => column.Groups[1].Value);
            IEnumerable<string> required = columns
                .Where(column =>
                    column.Value.Contains("NOT NULL")
                    && !column.Value.Contains("DEFAULT")
                    && !column.Value.Contains(" STORED")
                )
                .Select(column => column.Groups[1].Value);

            table.Definition.Columns.Should().OnlyHaveUniqueItems().And.BeSubsetOf(writable, name);
            required.Should().BeSubsetOf(table.Definition.Columns, name);
            foreach (object?[] row in table.Rows)
            {
                row.Length.Should().Be(table.Definition.Columns.Count, name);
            }
        }
    }

    [Test]
    public void It_numbers_each_tracked_table_without_gaps()
    {
        _tracked.Keys.Should().Equal(PerfTrackedChangeIndexScenarios.Resources.Select(r => r.ResourceName));
        foreach (LoadedTable table in _tracked.Values.Append(_descriptorHistory))
        {
            table
                .Rows.Select(row => table.Get<long>(row, "ChangeVersion"))
                .Should()
                .Equal(Enumerable.Range(1, 40_000).Select(version => (long)version));
        }
    }

    [Test]
    public void It_records_key_changes_only_where_the_api_allows_them()
    {
        using JsonDocument apiSchema = JsonDocument.Parse(
            File.ReadAllText(
                Path.Combine(
                    TrackedChangeIndexFixtures.BaselineDirectory,
                    "inputs",
                    "ds-5.2-api-schema-authoritative.json"
                )
            )
        );
        HashSet<string> updatable =
        [
            .. apiSchema
                .RootElement.GetProperty("projectSchema")
                .GetProperty("resourceSchemas")
                .EnumerateObject()
                .Where(resource => resource.Value.GetProperty("allowIdentityUpdates").GetBoolean())
                .Select(resource => resource.Value.GetProperty("resourceName").GetString()!),
        ];

        updatable.Should().NotContain(["Student", "Staff", Contact, "School", "LocalEducationAgency"]);
        foreach ((string resource, LoadedTable table) in _tracked)
        {
            int keyChanges = table.Rows.Count(row => !IsDelete(table, row));
            keyChanges.Should().Be(updatable.Contains(resource) ? 12_000 : 0, resource);
        }
    }

    [Test]
    public void It_gives_each_document_one_valid_history()
    {
        // Collected and asserted once, because there are over 200,000 histories.
        List<string> violations = [];
        foreach ((string resource, LoadedTable table) in _tracked)
        {
            LoadedTable live = _live[resource];
            Dictionary<long, object?[]> liveRows = live.Rows.ToDictionary(row =>
                live.Get<long>(row, "DocumentId")
            );
            foreach (var history in table.Rows.GroupBy(row => table.Get<long>(row, "DocumentId")))
            {
                object?[][] rows = [.. history];
                object?[] last = rows[^1];
                bool endsDeleted = IsDelete(table, last);
                Check(rows.Select(row => table.Get<Guid>(row, "Id")).Distinct().Count() == 1, "one Id");
                Check(!Array.Exists(rows[..^1], row => IsDelete(table, row)), "a delete comes last");
                Check(liveRows.ContainsKey(history.Key) != endsDeleted, "live unless deleted");
                for (int index = 1; index < rows.Length; index++)
                {
                    Check(
                        EnrollmentKey(table, rows[index], "Old")
                            == EnrollmentKey(table, rows[index - 1], "New"),
                        "each step starts from the identity the previous one left"
                    );
                }

                if (!endsDeleted && liveRows.TryGetValue(history.Key, out object?[]? liveRow))
                {
                    Check(
                        EnrollmentKey(live, liveRow, "") == EnrollmentKey(table, last, "New"),
                        "the live row has the last identity"
                    );
                }

                void Check(bool holds, string rule)
                {
                    if (!holds)
                    {
                        violations.Add($"{resource} {history.Key}: {rule}");
                    }
                }
            }
        }

        violations.Should().BeEmpty();
    }

    [Test]
    public void It_keeps_live_rows_consistent()
    {
        _documents.Rows.Select(row => row[0]).Should().OnlyHaveUniqueItems();
        _documents.Rows.Select(row => row[1]).Should().OnlyHaveUniqueItems();
        _documents.Rows.Should().HaveCount(_descriptors.Rows.Count + _live.Values.Sum(t => t.Rows.Count));

        AssertReferences(Enrollment, "Student", "Student_StudentUniqueId", "StudentUniqueId");
        AssertReferences(StudentContact, "Student", "Student_StudentUniqueId", "StudentUniqueId");
        AssertReferences(StudentContact, Contact, "Contact_ContactUniqueId", "ContactUniqueId");
        AssertReferences(Assignment, "Staff", "StaffUniqueId_Unified", "StaffUniqueId", "Staff_DocumentId");
        AssertReferences(Employment, "Staff", "Staff_StaffUniqueId", "StaffUniqueId");
        AssertReferences(Responsibility, "Student", "Student_StudentUniqueId", "StudentUniqueId");
        AssertReferences(Enrollment, "School", "SchoolId_Unified", "SchoolId", "School_DocumentId");
        AssertReferences(
            "School",
            "LocalEducationAgency",
            "LocalEducationAgency_LocalEducationAgencyId",
            "LocalEducationAgencyId"
        );

        foreach ((string resource, string[] key) in LiveKeys)
        {
            _live[resource].Rows.Select(row => _live[resource].Text(row, key)).Should().OnlyHaveUniqueItems();
        }
    }

    [Test]
    public void It_deletes_every_association_of_a_deleted_contact()
    {
        LoadedTable contacts = _tracked[Contact];
        LoadedTable associations = _live[StudentContact];

        associations
            .Rows.Select(row => associations.Get<long>(row, "Contact_DocumentId"))
            .Should()
            .NotIntersectWith(contacts.Rows.Select(row => contacts.Get<long>(row, "DocumentId")));
    }

    [Test]
    public void It_recreates_some_deleted_identities_and_not_others()
    {
        // 999 recreated cycles among 4,000: one delete in each has its identity live again.
        foreach ((string resource, string[] key) in LiveKeys)
        {
            LoadedTable live = _live[resource];
            LoadedTable tracked = _tracked[resource];
            HashSet<string> liveKeys = [.. live.Rows.Select(row => live.Text(row, key))];
            tracked
                .Rows.Count(row =>
                    IsDelete(tracked, row)
                    && liveKeys.Contains(tracked.Text(row, [.. key.Select(k => $"Old{k}")]))
                )
                .Should()
                .Be(999, resource);
        }
    }

    [Test]
    public void It_bounds_the_enrollment_to_contact_fanout()
    {
        Dictionary<long, int> enrollments = RowsPerStudent(Enrollment);
        Dictionary<long, int> contacts = RowsPerStudent(StudentContact);
        long singleStudent = _tracked[StudentContact]
            .Rows.Select(row => _tracked[StudentContact].Get<long>(row, "OldStudent_DocumentId"))
            .Min();

        contacts
            .Where(pair => pair.Key != singleStudent)
            .Max(pair => pair.Value * enrollments[pair.Key])
            .Should()
            .Be(6);
        (contacts[singleStudent] * enrollments[singleStudent]).Should().Be(100);
    }

    [Test]
    public void It_deletes_each_descriptor_document_once_and_keeps_no_deleted_document()
    {
        _descriptorHistory
            .Rows.Select(row => _descriptorHistory.Get<long>(row, "DocumentId"))
            .Should()
            .OnlyHaveUniqueItems()
            .And.NotIntersectWith(_documents.Rows.Select(row => _documents.Get<long>(row, "DocumentId")))
            .And.NotIntersectWith(
                _tracked.Values.SelectMany(table =>
                    table.Rows.Select(row => table.Get<long>(row, "DocumentId"))
                )
            );
        _descriptorHistory
            .Rows.Select(row => _descriptorHistory.Get<Guid>(row, "Id"))
            .Should()
            .OnlyHaveUniqueItems();
    }

    [Test]
    public void It_varies_the_deleted_descriptor_values()
    {
        // Counted as the database would, by type and folded URI.
        int[] deletesPerValue =
        [
            .. _descriptorHistory
                .Rows.GroupBy(row =>
                    _descriptorHistory
                        .Text(row, "ResourceKeyId", "OldNamespace", "OldCodeValue")
                        .ToLowerInvariant()
                )
                .Select(value => value.Count()),
        ];

        // Eight values for each of five types are live and deleted again and again; every other value was
        // deleted exactly twice.
        deletesPerValue.Where(count => count > 2).Should().HaveCount(40);
        deletesPerValue.Where(count => count > 2).Sum().Should().Be(8_000);
        deletesPerValue.Where(count => count <= 2).Should().HaveCount(16_000).And.OnlyContain(c => c == 2);
        _descriptorHistory
            .Rows.Select(row => _descriptorHistory.Get<string>(row, "OldNamespace"))
            .Distinct()
            .Count()
            .Should()
            .BeGreaterThan(300, "five shared namespaces and those of the districts");
    }

    [Test]
    public void It_distributes_the_descriptor_history_as_pinned()
    {
        (string Type, long Cycles)[] types =
        [
            ("GradeLevelDescriptor", 400),
            ("LocalEducationAgencyCategoryDescriptor", 400),
            ("StaffClassificationDescriptor", 800),
            ("EmploymentStatusDescriptor", 1_200),
            ("ResponsibilityDescriptor", 1_200),
        ];

        // Of each cycle's ten: two live again and two retired in the claimed namespace, six outside it.
        _expectations
            .DescriptorHistory.Should()
            .BeEquivalentTo(
                types
                    .SelectMany(type => new Dictionary<PerfDescriptorHistoryGroup, long>
                    {
                        [new(type.Type, IsInClaimedNamespace: true, IsLiveAgain: true)] = type.Cycles * 2,
                        [new(type.Type, IsInClaimedNamespace: true, IsLiveAgain: false)] = type.Cycles * 2,
                        [new(type.Type, IsInClaimedNamespace: false, IsLiveAgain: false)] = type.Cycles * 6,
                    })
                    .ToDictionary()
            );
    }

    [Test]
    public void It_counts_the_pinned_descriptor_controls()
    {
        // The type's 4,000 deletes less the 800 that are live again, then the 800 left in the claimed
        // namespace. The windows follow the shuffled versions.
        DescriptorControlCounts(_expectations)
            .Should()
            .Equal(
                new Dictionary<string, long>
                {
                    ["NoFurtherAuthorizationRequired-NoBounds"] = 3_200,
                    ["NoFurtherAuthorizationRequired-MinOnly"] = 1_584,
                    ["NoFurtherAuthorizationRequired-MaxOnly"] = 1_616,
                    ["NoFurtherAuthorizationRequired-BothFull"] = 3_200,
                    ["NoFurtherAuthorizationRequired-BothNarrow"] = 38,
                    ["NamespaceBased-NoBounds"] = 800,
                    ["NamespaceBased-MinOnly"] = 389,
                    ["NamespaceBased-MaxOnly"] = 411,
                    ["NamespaceBased-BothFull"] = 800,
                    ["NamespaceBased-BothNarrow"] = 13,
                }
            );
    }

    [Test]
    public void It_resolves_the_pinned_subjects()
    {
        _expectations
            .ResolvedSubjects.Should()
            .Equal(
                new Dictionary<string, long>
                {
                    ["view-Student-SingleSubject"] = 1,
                    ["view-Contact-SingleSubject"] = 1,
                    ["view-Staff-SingleSubject"] = 1,
                    ["view-StudentDeletedResponsibility-SingleSubject"] = 1,
                    // 49 district cycles of five, the single student, 50 people from the previous
                    // district's cycles and 13 who only have live associations. Contacts: ten a cycle, two
                    // for each of the 50 students from outside, and 24 recreated on a second document.
                    ["view-Student-District"] = 309,
                    ["view-Contact-District"] = 628,
                    ["view-Staff-District"] = 309,
                    ["view-StudentDeletedResponsibility-District"] = 309,
                }
            );
    }

    [Test]
    public void It_counts_authorized_rows_without_recreated_identities()
    {
        // Contacts: 49 district cycles of ten, two for each of 50 students enrolled from outside and the
        // single student's, less the 24 recreated.
        _expectations.TotalCounts["Deletes-Contact-NoBounds-District"].Should().Be(567);
        // Enrollments: six at a district school in each of 49 cycles, 50 from outside and the single
        // student's seven, less the 12 recreated.
        _expectations.TotalCounts["Deletes-StudentSchoolAssociation-NoBounds-District"].Should().Be(339);
        // Two documents in each of 49 cycles and the single student's two, once each.
        _expectations.TotalCounts["KeyChanges-StudentSchoolAssociation-NoBounds-District"].Should().Be(100);
    }

    [Test]
    public void It_counts_the_deletes_whose_identity_is_live_again()
    {
        // The totals above, before the recreated ones are left out.
        _expectations.DeleteOverlap.Should().HaveCount(12);
        _expectations
            .DeleteOverlap.Should()
            .Contain(new PerfDeleteOverlap("Contact", PerfSubjectCardinality.District, 567 + 24, 24))
            .And.Contain(
                new PerfDeleteOverlap(
                    "StudentSchoolAssociation",
                    PerfSubjectCardinality.District,
                    339 + 12,
                    12
                )
            );
    }

    [Test]
    public void It_leaves_exactly_the_explained_cells_empty()
    {
        string[] empty =
        [
            .. _expectations.TotalCounts.Where(pair => pair.Value == 0).Select(pair => pair.Key),
        ];

        empty.Should().HaveCount(51, "no descriptor control is empty");
        empty
            .Should()
            .BeEquivalentTo(
                PerfTrackedChangeIndexScenarios
                    .EndpointCells.Where(cell =>
                        PerfTrackedChangeIndexSeedContract.ExpectedEmptyReason(cell) is not null
                    )
                    .Select(cell => cell.Id)
            );
    }

    [Test]
    public void It_expects_a_result_for_every_compiled_statement()
    {
        IReadOnlyDictionary<string, long> results = _expectations.StatementResults(pageSize: 500);

        results.Keys.Should().BeEquivalentTo(PerfTrackedChangeIndexScenarios.ShapeIds);
        results["view-Contact-District"].Should().Be(628);
        results["Deletes-Contact-NoBounds-District-Count"].Should().Be(567);
        results["Deletes-Contact-NoBounds-District-Page"].Should().Be(500);
        results["Deletes-Contact-NoBounds-SingleSubject-Page"].Should().Be(1);
        results["Deletes-GradeLevelDescriptor-NamespaceBased-NoBounds-Count"].Should().Be(800);
        results["Deletes-GradeLevelDescriptor-NamespaceBased-NoBounds-Page"].Should().Be(500);
    }

    [Test]
    public void It_supplies_no_id_above_the_highest_it_reports()
    {
        long highestDocument = AllTables()
            .SelectMany(table =>
                table
                    .Definition.Columns.Where(column =>
                        column.EndsWith("DocumentId", StringComparison.Ordinal)
                    )
                    .SelectMany(column => table.Rows.Select(row => table.Get<long?>(row, column) ?? 0))
            )
            .Max();

        highestDocument.Should().BeLessThanOrEqualTo(_fixture.HighestDocumentId);
        _descriptors
            .Rows.Max(row => _descriptors.Get<int>(row, "DescriptorId"))
            .Should()
            .Be((int)PerfTrackedChangeIndexFixture.HighestDescriptorId);
        _fixture.HighestTrackedChangeVersion.Should().Be(40_000);
    }

    [Test]
    public void It_filters_most_rows_by_authorization()
    {
        foreach (
            PerfTrackedChangeEndpointCell cell in PerfTrackedChangeIndexScenarios.EndpointCells.Where(cell =>
                cell.Cardinality is PerfSubjectCardinality.District
            )
        )
        {
            _expectations.TotalCounts[cell.Id].Should().BeLessThan(40_000 / 20, cell.Id);
        }
    }

    [Test]
    public void It_can_never_decide_an_index()
    {
        _expectations
            .AcceptanceFailures(PerfTrackedChangeIndexSeedContract.Smoke)
            .Should()
            .HaveCount(5)
            .And.Contain("Each tracked table holds only 40000 rows.");
    }

    private static Dictionary<string, string[]> LiveKeys =>
        new()
        {
            [Enrollment] = ["EntryDate", "SchoolId_Unified", "Student_StudentUniqueId"],
            [StudentContact] = ["Contact_ContactUniqueId", "Student_StudentUniqueId"],
            [Assignment] = ["BeginDate", OrganizationId, "StaffUniqueId_Unified"],
            [Employment] = ["HireDate", OrganizationId, "Staff_StaffUniqueId"],
            [Responsibility] = ["BeginDate", OrganizationId, "Student_StudentUniqueId"],
            [Contact] = ["ContactUniqueId"],
        };

    /// <summary>
    /// Everything but the shared descriptor history, which must leave these rows as they were without it.
    /// </summary>
    private IEnumerable<LoadedTable> PrimaryAssociationTables() =>
        [_documents, _descriptors, .. _live.Values, .. _tracked.Values];

    private IEnumerable<LoadedTable> AllTables() => [.. PrimaryAssociationTables(), _descriptorHistory];

    internal static Dictionary<string, long> DescriptorControlCounts(
        PerfTrackedChangeIndexExpectations expectations
    ) =>
        PerfTrackedChangeIndexScenarios.DescriptorControlCells.ToDictionary(
            cell => $"{cell.AuthorizationStrategyName}-{cell.Window}",
            cell => expectations.TotalCounts[cell.Id]
        );

    private static bool IsDelete(LoadedTable table, object?[] row) =>
        !table.Definition.Columns.Contains("NewEntryDate")
        || table.Get<DateOnly?>(row, "NewEntryDate") is null;

    private static string EnrollmentKey(LoadedTable table, object?[] row, string prefix) =>
        table.Text(
            row,
            $"{prefix}EntryDate",
            $"{prefix}SchoolId_Unified",
            $"{prefix}Student_StudentUniqueId",
            $"{prefix}Student_DocumentId"
        );

    private Dictionary<long, int> RowsPerStudent(string resource) =>
        _tracked[resource]
            .Rows.GroupBy(row => _tracked[resource].Get<long>(row, "OldStudent_DocumentId"))
            .ToDictionary(group => group.Key, group => group.Count());

    private void AssertReferences(
        string from,
        string to,
        string fromKey,
        string toKey,
        string? fromDocument = null
    )
    {
        HashSet<string> targets = [.. _live[to].Rows.Select(row => _live[to].Text(row, toKey, "DocumentId"))];
        _live[from]
            .Rows.Select(row => _live[from].Text(row, fromKey, fromDocument ?? $"{to}_DocumentId"))
            .Should()
            .BeSubsetOf(targets, $"{from} references {to}");
    }

    [GeneratedRegex("""^    "([^"]+)" [^\n]*""", RegexOptions.Multiline)]
    private static partial Regex ColumnDefinition();
}

[TestFixture]
[Explicit("Generates the 70 million tracked rows of the full fixture several times")]
public class Given_The_Tracked_Change_Index_Full_Fixture
{
    [Test]
    public void It_meets_every_acceptance_floor()
    {
        PerfTrackedChangeIndexSeedContract contract = PerfTrackedChangeIndexSeedContract.Full;
        PerfTrackedChangeIndexExpectations expectations = PerfTrackedChangeIndexExpectations.Evaluate(
            TrackedChangeIndexFixtures.Create(contract),
            contract
        );

        string totalCounts = string.Join(
            '\n',
            expectations
                .TotalCounts.ExceptBy(
                    PerfTrackedChangeIndexScenarios.DescriptorControlCells.Select(cell => cell.Id),
                    pair => pair.Key
                )
                .Select(pair => $"{pair.Key} {pair.Value}")
        );
        TestContext.Out.WriteLine(totalCounts);
        Dictionary<string, long> controls =
            Given_The_Tracked_Change_Index_Smoke_Fixture.DescriptorControlCounts(expectations);
        TestContext.Out.WriteLine(string.Join('\n', controls.Select(pair => $"{pair.Key} {pair.Value}")));
        TestContext.Out.WriteLine(string.Join('\n', expectations.DescriptorHistory));

        expectations.AcceptanceFailures(contract).Should().BeEmpty();
        expectations
            .ResolvedSubjects.Should()
            .Equal(
                new Dictionary<string, long>
                {
                    ["view-Student-SingleSubject"] = 1,
                    ["view-Contact-SingleSubject"] = 1,
                    ["view-Staff-SingleSubject"] = 1,
                    ["view-StudentDeletedResponsibility-SingleSubject"] = 1,
                    ["view-Student-District"] = 78_122,
                    ["view-Contact-District"] = 159_366,
                    ["view-Staff-District"] = 78_122,
                    ["view-StudentDeletedResponsibility-District"] = 78_122,
                }
            );
        Convert
            .ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(totalCounts)))
            .Should()
            .Be("ede082b7d5a51e69dfd3e5b1fb64d8fb194fe897c17f810a2ceef15ad5a6c4c5");
        controls
            .Should()
            .Equal(
                new Dictionary<string, long>
                {
                    ["NoFurtherAuthorizationRequired-NoBounds"] = 800_000,
                    ["NoFurtherAuthorizationRequired-MinOnly"] = 400_497,
                    ["NoFurtherAuthorizationRequired-MaxOnly"] = 399_503,
                    ["NoFurtherAuthorizationRequired-BothFull"] = 800_000,
                    ["NoFurtherAuthorizationRequired-BothNarrow"] = 7_977,
                    ["NamespaceBased-NoBounds"] = 200_000,
                    ["NamespaceBased-MinOnly"] = 100_172,
                    ["NamespaceBased-MaxOnly"] = 99_828,
                    ["NamespaceBased-BothFull"] = 200_000,
                    ["NamespaceBased-BothNarrow"] = 1_983,
                }
            );
        expectations.DescriptorHistory.Values.Sum().Should().Be(10_000_000);
    }
}
