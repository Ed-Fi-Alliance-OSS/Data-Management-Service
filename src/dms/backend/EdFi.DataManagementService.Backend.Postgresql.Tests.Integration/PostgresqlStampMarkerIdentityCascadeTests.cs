// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// Proves the transaction-scoped stamp marker (DMS-1723) on PostgreSQL where one statement reaches several
/// documents: identity cascades, the key-change rows they write, and the statement that follows a cascade
/// in the same transaction. Also covers the root update that changes no identity column, which the focused
/// fixture has no column for. Provisions the authoritative <c>ds-5.2</c> fixture and seeds it with SQL
/// issued directly against the tables. Every case runs in a transaction that is rolled back, so the cases
/// share one seed.
/// </summary>
[TestFixture]
[Category("DatabaseIntegration")]
[Category("PostgresqlIntegration")]
public class Given_A_Provisioned_Postgresql_Database_With_Identity_Cascades_And_A_Stamp_Marker
{
    private const string FixtureRelativePath = "src/dms/backend/Fixtures/authoritative/ds-5.2";
    private const long SchoolId = 255901001;
    private const long UnreferencedSchoolId = 255901999;
    private const int SchoolYear = 2024;

    private static readonly string[] _roots =
    [
        "School",
        "ClassPeriod",
        "BellSchedule",
        "GraduationPlan",
        "StudentSchoolAssociation",
        "Session",
        "CourseOffering",
        "Section",
    ];

    private PostgresqlGeneratedDdlTestDatabase _database = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        var fixture = PostgresqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(
            FixtureRelativePath,
            strict: true
        );
        _database = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);
        await SeedAsync();
    }

    [OneTimeTearDown]
    public async Task TearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    // Versions allocated above the number of documents stamped means a document was stamped more than
    // once. That happens only where the cascade reaches several documents through two of their tables,
    // and main stamps the same number there.
    private static IEnumerable<TestCaseData> CascadeCases()
    {
        yield return new TestCaseData(
            RenameClassPeriods("CP2"),
            2,
            "BellSchedule=1, ClassPeriod=1",
            1
        ).SetName("It_stamps_once_the_bell_schedule_that_holds_a_renamed_class_period");
        yield return new TestCaseData(
            RenameClassPeriods("CP1"),
            4,
            "BellSchedule=3, ClassPeriod=1",
            1
        ).SetName("It_stamps_once_each_of_three_bell_schedules_that_hold_a_renamed_class_period");
        yield return new TestCaseData(
            RenameClassPeriods("CP1", "CP2"),
            5,
            "BellSchedule=3, ClassPeriod=2",
            2
        ).SetName("It_stamps_once_a_bell_schedule_that_holds_two_class_periods_renamed_by_one_statement");
        yield return new TestCaseData(
            RetypeGraduationPlans(("Standard", "Renamed1")),
            2,
            "GraduationPlan=1, StudentSchoolAssociation=1",
            1
        ).SetName("It_stamps_once_an_association_that_a_cascade_reaches_through_its_root_and_a_collection");
        yield return new TestCaseData(
            RetypeGraduationPlans(("Recommended", "Renamed2")),
            5,
            "GraduationPlan=1, StudentSchoolAssociation=2",
            1
        ).SetName("It_stamps_per_table_two_associations_that_a_cascade_reaches_through_root_and_collection");
        yield return new TestCaseData(
            RetypeGraduationPlans(("Standard", "Renamed1"), ("Recommended", "Renamed2")),
            8,
            "GraduationPlan=2, StudentSchoolAssociation=3",
            2
        ).SetName("It_stamps_per_table_the_associations_of_two_graduation_plans_changed_by_one_statement");
    }

    [TestCaseSource(nameof(CascadeCases))]
    public async Task It_stamps_the_documents_an_identity_cascade_reaches(
        string statement,
        int versionsAllocated,
        string documentsStamped,
        int keyChangeRows
    )
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var since = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(connection, statement);

        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(versionsAllocated);
        (await ReadDocumentsStampedAsync(connection, since)).Should().Be(documentsStamped);
        (await CountKeyChangeRowsAsync(connection, since)).Should().Be(keyChangeRows);
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    [TestCase(false, 6, TestName = "It_writes_one_key_change_row_for_each_document_of_a_two_level_cascade")]
    [TestCase(
        true,
        7,
        TestName = "It_writes_one_key_change_row_for_a_cascade_document_already_stamped_in_the_transaction"
    )]
    public async Task It_writes_the_key_change_rows_of_a_two_level_cascade(
        bool stampADependentFirst,
        int versionsAllocated
    )
    {
        // The rename reaches three course offerings and, through one of them, two sections. The key of
        // every one of those roots changes.
        (string Root, string SessionNameColumn, string[] KeyColumns, int Documents)[] reached =
        [
            ("Session", "SessionName", ["School_SchoolId", "SchoolYear_SchoolYear", "SessionName"], 1),
            (
                "CourseOffering",
                "Session_SessionName",
                ["LocalCourseCode", "SchoolId_Unified", "Session_SchoolYear", "Session_SessionName"],
                3
            ),
            (
                "Section",
                "CourseOffering_SessionName",
                [
                    "CourseOffering_LocalCourseCode",
                    "SchoolId_Unified",
                    "CourseOffering_SchoolYear",
                    "CourseOffering_SessionName",
                    "SectionIdentifier",
                ],
                2
            ),
        ];

        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Dictionary<string, Dictionary<long, IReadOnlyDictionary<string, object?>>> rowsBefore = [];
        foreach (var (root, sessionNameColumn, _, documents) in reached)
        {
            rowsBefore[root] = ByDocumentId(
                await QueryAsync(
                    connection,
                    $"""SELECT * FROM "edfi"."{root}" WHERE "{sessionNameColumn}" = 'Sess-KC';"""
                )
            );
            rowsBefore[root].Should().HaveCount(documents);
        }

        var since = await ReadAllocatedVersionAsync(connection);

        if (stampADependentFirst)
        {
            await ExecuteAsync(
                connection,
                """
                UPDATE "edfi"."CourseOffering" SET "LocalCourseTitle" = 'changed before the cascade'
                WHERE "LocalCourseCode" = 'Sess-KC-LCC0';
                """
            );
        }

        await ExecuteAsync(
            connection,
            """UPDATE "edfi"."Session" SET "SessionName" = "SessionName" || '-x' WHERE "SessionName" = 'Sess-KC';"""
        );

        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(versionsAllocated);

        foreach (var (root, _, keyColumns, documents) in reached)
        {
            var keyChanges = await QueryAsync(
                connection,
                $"""SELECT * FROM "tracked_changes_edfi"."{root}" WHERE "ChangeVersion" > @since;""",
                new NpgsqlParameter("since", since)
            );
            var rowsAfter = ByDocumentId(
                await QueryAsync(
                    connection,
                    $"""
                    SELECT r.*, d."ContentVersion" AS "DocumentVersion"
                    FROM "edfi"."{root}" r
                    INNER JOIN "dms"."Document" d ON d."DocumentId" = r."DocumentId"
                    WHERE r."DocumentId" = ANY (@documentIds);
                    """,
                    new NpgsqlParameter("documentIds", rowsBefore[root].Keys.ToArray())
                )
            );

            keyChanges.Select(DocumentIdOf).Should().BeEquivalentTo(rowsBefore[root].Keys, root);
            keyChanges.Should().HaveCount(documents);

            foreach (var keyChange in keyChanges)
            {
                var before = rowsBefore[root][DocumentIdOf(keyChange)];
                var after = rowsAfter[DocumentIdOf(keyChange)];

                foreach (var keyColumn in keyColumns)
                {
                    Text(keyChange[$"Old{keyColumn}"]).Should().Be(Text(before[keyColumn]), root);
                    Text(keyChange[$"New{keyColumn}"]).Should().Be(Text(after[keyColumn]), root);
                }

                Text(keyChange["ChangeVersion"]).Should().Be(Text(after["DocumentVersion"]), root);
                Text(after["ContentVersion"]).Should().Be(Text(after["DocumentVersion"]), root);
            }
        }
    }

    // The root trigger fires before the row is updated and records the marker of the renamed document.
    // A cascade firing that stamps one document then records that document's marker instead: every
    // referencing root, and a collection statement over one document. A collection statement over several
    // documents records none, so the renamed document keeps the marker.
    [TestCase(
        "Session",
        "SessionName",
        "Sess-0",
        "SessionAcademicWeek",
        1,
        0,
        TestName = "It_does_not_stamp_again_a_renamed_session_that_no_course_offering_references"
    )]
    [TestCase(
        "Session",
        "SessionName",
        "Sess-1",
        "SessionAcademicWeek",
        2,
        1,
        TestName = "It_stamps_again_a_renamed_session_that_one_course_offering_references"
    )]
    [TestCase(
        "Session",
        "SessionName",
        "Sess-3",
        "SessionAcademicWeek",
        4,
        1,
        TestName = "It_stamps_again_a_renamed_session_that_three_course_offerings_reference"
    )]
    [TestCase(
        "ClassPeriod",
        "ClassPeriodName",
        "CP3",
        "ClassPeriodMeetingTime",
        1,
        0,
        TestName = "It_does_not_stamp_again_a_renamed_class_period_that_no_bell_schedule_holds"
    )]
    [TestCase(
        "ClassPeriod",
        "ClassPeriodName",
        "CP2",
        "ClassPeriodMeetingTime",
        2,
        1,
        TestName = "It_stamps_again_a_renamed_class_period_that_one_bell_schedule_holds"
    )]
    [TestCase(
        "ClassPeriod",
        "ClassPeriodName",
        "CP1",
        "ClassPeriodMeetingTime",
        4,
        0,
        TestName = "It_does_not_stamp_again_a_renamed_class_period_that_three_bell_schedules_hold"
    )]
    public async Task It_stamps_a_renamed_document_again_when_the_cascade_recorded_another_marker(
        string root,
        string keyColumn,
        string keyValue,
        string collection,
        int versionsForTheKeyChange,
        int versionsForTheCollectionChange
    )
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var documentId = await ScalarAsync<long>(
            connection,
            $"""SELECT "DocumentId" FROM "edfi"."{root}" WHERE "{keyColumn}" = @keyValue;""",
            new NpgsqlParameter("keyValue", keyValue)
        );
        var since = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(
            connection,
            $"""UPDATE "edfi"."{root}" SET "{keyColumn}" = "{keyColumn}" || '-x' WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
        var afterTheKeyChange = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(
            connection,
            $"""UPDATE "edfi"."{collection}" SET "Ordinal" = "Ordinal" + 10 WHERE "{root}_DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );

        (afterTheKeyChange - since).Should().Be(versionsForTheKeyChange);
        (await ReadAllocatedVersionAsync(connection) - afterTheKeyChange)
            .Should()
            .Be(versionsForTheCollectionChange);
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    // School writes a tombstone on delete and no key-change row. No row needs a version of its own, so
    // its identity change is stamped like a change of any other column.
    [TestCase(
        false,
        TestName = "It_writes_no_key_change_row_for_an_identity_change_of_a_root_that_tracks_none"
    )]
    [TestCase(
        true,
        TestName = "It_does_not_stamp_again_for_an_identity_change_of_a_root_that_tracks_no_key_changes"
    )]
    public async Task It_stamps_an_identity_change_of_a_root_that_tracks_no_key_changes_like_any_other_change(
        bool changeAnotherColumnFirst
    )
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var since = await ReadAllocatedVersionAsync(connection);

        if (changeAnotherColumnFirst)
        {
            await ExecuteAsync(
                connection,
                $"""
                UPDATE "edfi"."School" SET "NameOfInstitution" = 'renamed before the identity change'
                WHERE "SchoolId" = {UnreferencedSchoolId};
                """
            );
        }

        await ExecuteAsync(
            connection,
            $"""UPDATE "edfi"."School" SET "SchoolId" = "SchoolId" - 1 WHERE "SchoolId" = {UnreferencedSchoolId};"""
        );

        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(1L);
        (await ReadDocumentsStampedAsync(connection, since)).Should().Be("School=1");
        (await CountKeyChangeRowsAsync(connection, since)).Should().Be(0L);
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    [TestCase(true, TestName = "It_allocates_one_version_for_a_root_change_followed_by_a_collection_change")]
    [TestCase(false, TestName = "It_allocates_one_version_for_a_collection_change_followed_by_a_root_change")]
    public async Task It_allocates_one_version_for_a_root_change_that_keeps_the_identity_and_a_collection_change(
        bool rootFirst
    )
    {
        const string RootChange = """
            UPDATE "edfi"."Session" SET "TotalInstructionalDays" = "TotalInstructionalDays" + 1
            WHERE "SessionName" = 'Sess-0';
            """;
        const string CollectionChange = """
            UPDATE "edfi"."SessionAcademicWeek" SET "Ordinal" = "Ordinal" + 10
            WHERE "Session_DocumentId" = (SELECT "DocumentId" FROM "edfi"."Session" WHERE "SessionName" = 'Sess-0');
            """;

        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var since = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(connection, rootFirst ? RootChange : CollectionChange);
        await ExecuteAsync(connection, rootFirst ? CollectionChange : RootChange);

        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(1L);
        (await ReadDocumentsStampedAsync(connection, since)).Should().Be("Session=1");
        (await CountKeyChangeRowsAsync(connection, since)).Should().Be(0L);
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    // The root trigger fires once per row, so each row of a statement over several roots is a firing for
    // one document. The row of the root that holds the marker is not stamped again when the statement
    // reaches it before the other root, and is when it comes after. The scan order decides, so the test
    // accepts both and requires what holds in either: the other root is stamped, and the statement
    // allocates one version for each root it stamped.
    [Test]
    public async Task It_stamps_the_marker_root_at_most_once_more_in_a_statement_over_several_roots()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await ExecuteAsync(connection, ChangeInstructionalDaysOfSessions("Sess-0"));
        var markerRootVersion = await ReadSessionDocumentVersionAsync(connection, "Sess-0");
        var otherRootVersion = await ReadSessionDocumentVersionAsync(connection, "Sess-1");
        var since = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(connection, ChangeInstructionalDaysOfSessions("Sess-0", "Sess-1"));

        var markerRootStampedAgain =
            await ReadSessionDocumentVersionAsync(connection, "Sess-0") != markerRootVersion;
        (await ReadSessionDocumentVersionAsync(connection, "Sess-1"))
            .Should()
            .BeGreaterThan(otherRootVersion);
        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(markerRootStampedAgain ? 2L : 1L);
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    // An upsert on an existing root fires the root's BEFORE INSERT trigger for a row that is never
    // inserted. That firing must leave no marker: the update of the same statement, or the statement
    // after it, would find the marker and go unstamped.
    [Test]
    public async Task It_stamps_the_update_of_an_upsert_on_an_existing_root()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var since = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(
            connection,
            """
            INSERT INTO "edfi"."Session" AS target
            SELECT * FROM "edfi"."Session" WHERE "SessionName" = 'Sess-0'
            ON CONFLICT ("DocumentId") DO UPDATE
            SET "TotalInstructionalDays" = target."TotalInstructionalDays" + 1;
            """
        );

        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(1L);
        (await ReadDocumentsStampedAsync(connection, since)).Should().Be("Session=1");
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    [Test]
    public async Task It_stamps_a_collection_change_after_an_upsert_that_inserted_no_root()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var since = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(
            connection,
            """
            INSERT INTO "edfi"."Session"
            SELECT * FROM "edfi"."Session" WHERE "SessionName" = 'Sess-0'
            ON CONFLICT ("DocumentId") DO NOTHING;
            """
        );
        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(0L);

        await ExecuteAsync(
            connection,
            """
            UPDATE "edfi"."SessionAcademicWeek" SET "Ordinal" = "Ordinal" + 10
            WHERE "Session_DocumentId" = (SELECT "DocumentId" FROM "edfi"."Session" WHERE "SessionName" = 'Sess-0');
            """
        );

        (await ReadAllocatedVersionAsync(connection) - since).Should().Be(1L);
        (await ReadDocumentsStampedAsync(connection, since)).Should().Be("Session=1");
        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    // A root update that keeps the identity reaches the marker check of the root trigger. The update's own
    // foreign-key check reads dms.Document too, because the transaction has already written the root row,
    // so the test drops that constraint in its transaction and counts the trigger's read alone.
    [Test]
    public async Task It_checks_the_marker_version_of_a_root_update_with_one_index_read_of_the_document_table()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(
            connection,
            """ALTER TABLE "edfi"."Session" DROP CONSTRAINT "FK_Session_Document";"""
        );
        await ExecuteAsync(connection, ChangeInstructionalDaysOfSessions("Sess-0"));

        var newlyProvisioned = await ReadDocumentScansOfASkippedRootUpdateAsync(connection);

        await ExecuteAsync(
            connection,
            """
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId")
            SELECT gen_random_uuid(), session."ResourceKeyId"
            FROM "dms"."Document" session
            CROSS JOIN generate_series(1, 20000)
            WHERE session."DocumentId" = (SELECT "DocumentId" FROM "edfi"."Session" WHERE "SessionName" = 'Sess-0');
            """
        );
        await ExecuteAsync(connection, """ANALYZE "dms"."Document";""");

        var loaded = await ReadDocumentScansOfASkippedRootUpdateAsync(connection);

        loaded.Should().Be((1L, 0L), "the skipped firing reads the document row through an index on its key");

        // On a table of one page the planner may read the page instead, so only the number of reads is
        // fixed there.
        (newlyProvisioned.IndexScans + newlyProvisioned.SequentialScans).Should().Be(1L);
    }

    /// <summary>
    /// Changes the stamped session's root once more, which finds the marker, and returns how often that
    /// firing read <c>dms.Document</c>: through an index, and by a sequential scan. The counters are the
    /// transaction's own.
    /// </summary>
    private static async Task<(
        long IndexScans,
        long SequentialScans
    )> ReadDocumentScansOfASkippedRootUpdateAsync(NpgsqlConnection connection)
    {
        const string IndexScans =
            """SELECT idx_scan FROM pg_stat_xact_user_tables WHERE schemaname = 'dms' AND relname = 'Document';""";
        const string SequentialScans =
            """SELECT seq_scan FROM pg_stat_xact_user_tables WHERE schemaname = 'dms' AND relname = 'Document';""";

        var allocatedBefore = await ReadAllocatedVersionAsync(connection);
        var indexScansBefore = await ScalarAsync<long>(connection, IndexScans);
        var sequentialScansBefore = await ScalarAsync<long>(connection, SequentialScans);

        await ExecuteAsync(connection, ChangeInstructionalDaysOfSessions("Sess-0"));

        var scans = (
            await ScalarAsync<long>(connection, IndexScans) - indexScansBefore,
            await ScalarAsync<long>(connection, SequentialScans) - sequentialScansBefore
        );
        (await ReadAllocatedVersionAsync(connection) - allocatedBefore)
            .Should()
            .Be(0L, "the update must find the marker");
        return scans;
    }

    private static string ChangeInstructionalDaysOfSessions(params string[] sessionNames) => $"""
        UPDATE "edfi"."Session" SET "TotalInstructionalDays" = "TotalInstructionalDays" + 1
        WHERE "SessionName" IN ({string.Join(", ", sessionNames.Select(name => $"'{name}'"))});
        """;

    private static Task<long> ReadSessionDocumentVersionAsync(
        NpgsqlConnection connection,
        string sessionName
    ) =>
        ScalarAsync<long>(
            connection,
            """
            SELECT d."ContentVersion"
            FROM "edfi"."Session" s
            INNER JOIN "dms"."Document" d ON d."DocumentId" = s."DocumentId"
            WHERE s."SessionName" = @sessionName;
            """,
            new NpgsqlParameter("sessionName", sessionName)
        );

    private static string RenameClassPeriods(params string[] names) => $"""
        UPDATE "edfi"."ClassPeriod" SET "ClassPeriodName" = "ClassPeriodName" || '-x'
        WHERE "ClassPeriodName" IN ({string.Join(", ", names.Select(name => $"'{name}'"))});
        """;

    private static string RetypeGraduationPlans(params (string From, string To)[] changes)
    {
        const string Column = "\"GraduationPlanTypeDescriptor_DescriptorId\"";

        static string Descriptor(string codeValue) =>
            $"""(SELECT "DescriptorId" FROM "dms"."Descriptor" WHERE "Namespace" = 'uri://ed-fi.org/GraduationPlanTypeDescriptor' AND "CodeValue" = '{codeValue}')""";

        var whens = string.Join(
            " ",
            changes.Select(change =>
                $"WHEN {Column} = {Descriptor(change.From)} THEN {Descriptor(change.To)}"
            )
        );
        var changed = string.Join(", ", changes.Select(change => Descriptor(change.From)));

        return $"""UPDATE "edfi"."GraduationPlan" SET {Column} = CASE {whens} END WHERE {Column} IN ({changed});""";
    }

    private async Task SeedAsync()
    {
        await using var connection = await OpenDedicatedConnectionAsync();

        var school = await CreateAsync(
            connection,
            "School",
            Values(("SchoolId", SchoolId), ("NameOfInstitution", "Cascade school"))
        );
        await CreateAsync(
            connection,
            "School",
            Values(
                ("SchoolId", UnreferencedSchoolId),
                ("NameOfInstitution", "School that nothing references")
            )
        );
        var schoolYear = await CreateAsync(
            connection,
            "SchoolYearType",
            Values(
                ("SchoolYear", SchoolYear),
                ("CurrentSchoolYear", false),
                ("SchoolYearDescription", "2024")
            )
        );
        var term = await CreateDescriptorAsync(connection, "TermDescriptor", "Fall Semester");
        var gradeLevel = await CreateDescriptorAsync(connection, "GradeLevelDescriptor", "Tenth grade");

        // Class periods CP1 to CP3 with one meeting time each. Bell schedule B1 holds CP1 and CP2, B2 and
        // B3 hold CP1, and none holds CP3.
        Dictionary<string, long> periods = [];
        foreach (var name in new[] { "CP1", "CP2", "CP3" })
        {
            periods[name] = await CreateAsync(
                connection,
                "ClassPeriod",
                Values(
                    ("School_DocumentId", school),
                    ("School_SchoolId", SchoolId),
                    ("ClassPeriodName", name)
                ),
                classPeriod =>
                    [
                        (
                            "ClassPeriodMeetingTime",
                            Values(
                                ("ClassPeriod_DocumentId", classPeriod),
                                ("Ordinal", 1),
                                ("StartTime", new TimeOnly(8, 0)),
                                ("EndTime", new TimeOnly(8, 50))
                            )
                        ),
                    ]
            );
        }

        foreach (
            var (name, held) in new (string, string[])[]
            {
                ("B1", ["CP1", "CP2"]),
                ("B2", ["CP1"]),
                ("B3", ["CP1"]),
            }
        )
        {
            await CreateAsync(
                connection,
                "BellSchedule",
                Values(
                    ("School_DocumentId", school),
                    ("School_SchoolId", SchoolId),
                    ("BellScheduleName", name)
                ),
                bellSchedule =>
                    held.Select(
                        (period, index) =>
                            (
                                "BellScheduleClassPeriod",
                                Values(
                                    ("BellSchedule_DocumentId", bellSchedule),
                                    ("Ordinal", index + 1),
                                    ("ClassPeriod_DocumentId", periods[period]),
                                    ("ClassPeriod_ClassPeriodName", period),
                                    ("ClassPeriod_SchoolId", SchoolId)
                                )
                            )
                    )
            );
        }

        // One association names the Standard plan as its graduation plan (root) and as an alternative
        // (collection). Two associations name the Recommended plan that way.
        Dictionary<string, int> planTypes = [];
        foreach (var codeValue in new[] { "Standard", "Recommended", "Renamed1", "Renamed2" })
        {
            planTypes[codeValue] = await CreateDescriptorAsync(
                connection,
                "GraduationPlanTypeDescriptor",
                codeValue
            );
        }

        Dictionary<string, long> plans = [];
        foreach (var planType in new[] { "Standard", "Recommended" })
        {
            plans[planType] = await CreateAsync(
                connection,
                "GraduationPlan",
                Values(
                    ("EducationOrganization_DocumentId", school),
                    ("EducationOrganization_EducationOrganizationId", SchoolId),
                    ("GraduationSchoolYear_DocumentId", schoolYear),
                    ("GraduationSchoolYear_GraduationSchoolYear", SchoolYear),
                    ("GraduationPlanTypeDescriptor_DescriptorId", planTypes[planType]),
                    ("TotalRequiredCredits", 24m)
                )
            );
        }

        foreach (
            var (studentUniqueId, planType) in new[]
            {
                ("casc-1", "Standard"),
                ("casc-2", "Recommended"),
                ("casc-3", "Recommended"),
            }
        )
        {
            var student = await CreateAsync(
                connection,
                "Student",
                Values(
                    ("StudentUniqueId", studentUniqueId),
                    ("FirstName", "Cascade"),
                    ("LastSurname", studentUniqueId),
                    ("BirthDate", new DateOnly(2010, 5, 17))
                )
            );
            await CreateAsync(
                connection,
                "StudentSchoolAssociation",
                Values(
                    ("SchoolId_Unified", SchoolId),
                    ("School_DocumentId", school),
                    ("Student_DocumentId", student),
                    ("Student_StudentUniqueId", studentUniqueId),
                    ("EntryDate", new DateOnly(2024, 8, 1)),
                    ("EntryGradeLevelDescriptor_DescriptorId", gradeLevel),
                    ("GraduationPlan_DocumentId", plans[planType]),
                    ("GraduationPlan_EducationOrganizationId", SchoolId),
                    ("GraduationPlan_GraduationPlanTypeDescriptor_DescriptorId", planTypes[planType]),
                    ("GraduationPlan_GraduationSchoolYear", SchoolYear)
                ),
                association =>
                    [
                        (
                            "StudentSchoolAssociationAlternativeGraduationPlan",
                            Values(
                                ("Ordinal", 1),
                                ("StudentSchoolAssociation_DocumentId", association),
                                ("AlternativeGraduationPlan_DocumentId", plans[planType]),
                                ("AlternativeGraduationPlan_EducationOrganizationId", SchoolId),
                                (
                                    "AlternativeGraduationPlan_GraduationPlanTypeDescript_0b71806181",
                                    planTypes[planType]
                                ),
                                ("AlternativeGraduationPlan_GraduationSchoolYear", SchoolYear)
                            )
                        ),
                    ]
            );
        }

        // Sessions with one academic week each. Sess-0, Sess-1 and Sess-3 have no, one and three course
        // offerings. Sess-KC has three, and the first of them has two sections.
        var course = await CreateAsync(
            connection,
            "Course",
            Values(
                ("EducationOrganization_DocumentId", school),
                ("EducationOrganization_EducationOrganizationId", SchoolId),
                ("CourseCode", "CASC-C1"),
                ("CourseTitle", "Cascade course"),
                ("NumberOfParts", 1)
            )
        );
        var academicWeek = await CreateAsync(
            connection,
            "AcademicWeek",
            Values(
                ("School_DocumentId", school),
                ("School_SchoolId", SchoolId),
                ("WeekIdentifier", "Week-01"),
                ("BeginDate", new DateOnly(2024, 8, 5)),
                ("EndDate", new DateOnly(2024, 8, 9)),
                ("TotalInstructionalDays", 5)
            )
        );

        foreach (
            var (sessionName, courseOfferings, sections) in new[]
            {
                ("Sess-0", 0, 0),
                ("Sess-1", 1, 0),
                ("Sess-3", 3, 0),
                ("Sess-KC", 3, 2),
            }
        )
        {
            var session = await CreateAsync(
                connection,
                "Session",
                Values(
                    ("SchoolYear_DocumentId", schoolYear),
                    ("SchoolYear_SchoolYear", SchoolYear),
                    ("School_DocumentId", school),
                    ("School_SchoolId", SchoolId),
                    ("TermDescriptor_DescriptorId", term),
                    ("BeginDate", new DateOnly(2024, 8, 1)),
                    ("EndDate", new DateOnly(2024, 12, 20)),
                    ("SessionName", sessionName),
                    ("TotalInstructionalDays", 90)
                ),
                created =>
                    [
                        (
                            "SessionAcademicWeek",
                            Values(
                                ("Ordinal", 1),
                                ("Session_DocumentId", created),
                                ("AcademicWeek_DocumentId", academicWeek),
                                ("AcademicWeek_SchoolId", SchoolId),
                                ("AcademicWeek_WeekIdentifier", "Week-01")
                            )
                        ),
                    ]
            );

            for (var offering = 0; offering < courseOfferings; offering++)
            {
                var localCourseCode = $"{sessionName}-LCC{offering}";
                var courseOffering = await CreateAsync(
                    connection,
                    "CourseOffering",
                    Values(
                        ("SchoolId_Unified", SchoolId),
                        ("Course_DocumentId", course),
                        ("Course_CourseCode", "CASC-C1"),
                        ("Course_EducationOrganizationId", SchoolId),
                        ("School_DocumentId", school),
                        ("Session_DocumentId", session),
                        ("Session_SchoolYear", SchoolYear),
                        ("Session_SessionName", sessionName),
                        ("LocalCourseCode", localCourseCode)
                    )
                );

                for (var section = 1; offering == 0 && section <= sections; section++)
                {
                    await CreateAsync(
                        connection,
                        "Section",
                        Values(
                            ("SchoolId_Unified", SchoolId),
                            ("CourseOffering_DocumentId", courseOffering),
                            ("CourseOffering_LocalCourseCode", localCourseCode),
                            ("CourseOffering_SchoolYear", SchoolYear),
                            ("CourseOffering_SessionName", sessionName),
                            ("SectionIdentifier", $"KC-SEC-{section}")
                        )
                    );
                }
            }
        }

        (await CountRootsWhoseVersionDiffersAsync(connection)).Should().Be(0L);
    }

    private static (string Column, object Value)[] Values(params (string Column, object Value)[] values) =>
        values;

    /// <summary>
    /// Inserts one document in one transaction, as the API does: the document row, the root row and the
    /// collection rows.
    /// </summary>
    private static async Task<long> CreateAsync(
        NpgsqlConnection connection,
        string resourceName,
        (string Column, object Value)[] root,
        Func<long, IEnumerable<(string Table, (string Column, object Value)[] Values)>>? collectionRows = null
    )
    {
        await using var transaction = await connection.BeginTransactionAsync();
        var documentId = await InsertDocumentAsync(connection, resourceName);
        await InsertAsync(connection, resourceName, [("DocumentId", documentId), .. root]);

        foreach (var (table, values) in collectionRows?.Invoke(documentId) ?? [])
        {
            await InsertAsync(connection, table, values);
        }

        await transaction.CommitAsync();
        return documentId;
    }

    private static async Task<int> CreateDescriptorAsync(
        NpgsqlConnection connection,
        string descriptorName,
        string codeValue
    )
    {
        await using var transaction = await connection.BeginTransactionAsync();
        var documentId = await InsertDocumentAsync(connection, descriptorName);
        var descriptorId = await ScalarAsync<int>(
            connection,
            """
            INSERT INTO "dms"."Descriptor" ("DocumentId", "ResourceKeyId", "Namespace", "CodeValue", "ShortDescription")
            SELECT d."DocumentId", d."ResourceKeyId", @namespace, @codeValue, @codeValue
            FROM "dms"."Document" d
            WHERE d."DocumentId" = @documentId
            RETURNING "DescriptorId";
            """,
            new NpgsqlParameter("namespace", $"uri://ed-fi.org/{descriptorName}"),
            new NpgsqlParameter("codeValue", codeValue),
            new NpgsqlParameter("documentId", documentId)
        );
        await transaction.CommitAsync();
        return descriptorId;
    }

    private static Task<long> InsertDocumentAsync(NpgsqlConnection connection, string resourceName) =>
        ScalarAsync<long>(
            connection,
            """
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId")
            SELECT @documentUuid, "ResourceKeyId"
            FROM "dms"."ResourceKey"
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = @resourceName
            RETURNING "DocumentId";
            """,
            new NpgsqlParameter("documentUuid", Guid.NewGuid()),
            new NpgsqlParameter("resourceName", resourceName)
        );

    private static Task InsertAsync(
        NpgsqlConnection connection,
        string table,
        (string Column, object Value)[] values
    ) =>
        ExecuteAsync(
            connection,
            $"""
            INSERT INTO "edfi"."{table}" ({string.Join(", ", values.Select(value => $"\"{value.Column}\""))})
            VALUES ({string.Join(", ", values.Select((_, index) => $"@p{index}"))});
            """,
            [.. values.Select((value, index) => new NpgsqlParameter($"p{index}", value.Value))]
        );

    /// <summary>
    /// A connection that is not pooled, so that no transaction-local setting or cached trigger plan of
    /// another test is on it.
    /// </summary>
    private async Task<NpgsqlConnection> OpenDedicatedConnectionAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>
    /// The last version the sequence handed out. Sequence state is not transactional, so the value is
    /// current inside an open transaction and survives its rollback.
    /// </summary>
    private static Task<long> ReadAllocatedVersionAsync(NpgsqlConnection connection) =>
        ScalarAsync<long>(
            connection,
            """SELECT CASE WHEN is_called THEN last_value ELSE last_value - 1 END FROM "dms"."ChangeVersionSequence";"""
        );

    /// <summary>
    /// The documents whose version is above <paramref name="since"/>, counted per resource.
    /// </summary>
    private static Task<string> ReadDocumentsStampedAsync(NpgsqlConnection connection, long since) =>
        ScalarAsync<string>(
            connection,
            """
            SELECT COALESCE(string_agg(stamped."ResourceName" || '=' || stamped."Documents", ', ' ORDER BY stamped."ResourceName"), '')
            FROM (
                SELECT rk."ResourceName", COUNT(*) AS "Documents"
                FROM "dms"."Document" d
                INNER JOIN "dms"."ResourceKey" rk ON rk."ResourceKeyId" = d."ResourceKeyId"
                WHERE d."ContentVersion" > @since
                GROUP BY rk."ResourceName"
            ) stamped;
            """,
            new NpgsqlParameter("since", since)
        );

    private static Task<long> CountKeyChangeRowsAsync(NpgsqlConnection connection, long since) =>
        ScalarAsync<long>(
            connection,
            "SELECT "
                + string.Join(
                    " + ",
                    _roots.Select(root =>
                        $"""(SELECT COUNT(*) FROM "tracked_changes_edfi"."{root}" WHERE "ChangeVersion" > @since)"""
                    )
                )
                + ";",
            new NpgsqlParameter("since", since)
        );

    private static Task<long> CountRootsWhoseVersionDiffersAsync(NpgsqlConnection connection) =>
        ScalarAsync<long>(
            connection,
            "SELECT "
                + string.Join(
                    " + ",
                    _roots.Select(root =>
                        $"""(SELECT COUNT(*) FROM "edfi"."{root}" r INNER JOIN "dms"."Document" d ON d."DocumentId" = r."DocumentId" WHERE r."ContentVersion" <> d."ContentVersion")"""
                    )
                )
                + ";"
        );

    private static Dictionary<long, IReadOnlyDictionary<string, object?>> ByDocumentId(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows
    ) => rows.ToDictionary(DocumentIdOf);

    private static long DocumentIdOf(IReadOnlyDictionary<string, object?> row) =>
        Convert.ToInt64(row["DocumentId"], CultureInfo.InvariantCulture);

    private static string? Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        var result = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();

        List<IReadOnlyDictionary<string, object?>> rows = [];
        while (await reader.ReadAsync())
        {
            Dictionary<string, object?> row = [];
            for (var column = 0; column < reader.FieldCount; column++)
            {
                row[reader.GetName(column)] = await reader.IsDBNullAsync(column)
                    ? null
                    : reader.GetValue(column);
            }

            rows.Add(row);
        }

        return rows;
    }
}
