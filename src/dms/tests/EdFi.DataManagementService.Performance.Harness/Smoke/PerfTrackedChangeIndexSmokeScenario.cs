// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Smoke;

/// <summary>
/// Loads the smoke fixture into a database of its own and proves that all 268 statements return what the
/// fixture says they must, before and after the candidate indexes. It proves correctness only: the data
/// is below the workload floors, so nothing here may be read as performance evidence.
/// </summary>
internal static class PerfTrackedChangeIndexSmokeScenario
{
    /// <summary>
    /// One delete in each of the smoke fixture's 999 recreated cycles.
    /// </summary>
    private const long RecreatedDeletes = 999;

    private const string OrganizationMatch = """
        live."EducationOrganization_EducationOrganizationId" = c."OldEducationOrganization_EducationOrganizationId"
        """;

    /// <summary>
    /// How each resource's live row has the identity of a tracked one, written out here rather than taken
    /// from the statements under test.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> _liveMatches = new Dictionary<string, string>
    {
        ["StudentSchoolAssociation"] = """
            live."EntryDate" = c."OldEntryDate" AND live."SchoolId_Unified" = c."OldSchoolId_Unified"
            AND live."Student_StudentUniqueId" = c."OldStudent_StudentUniqueId"
            """,
        ["StudentContactAssociation"] = """
            live."Contact_ContactUniqueId" = c."OldContact_ContactUniqueId"
            AND live."Student_StudentUniqueId" = c."OldStudent_StudentUniqueId"
            """,
        ["StaffEducationOrganizationAssignmentAssociation"] = $"""
            live."BeginDate" = c."OldBeginDate" AND {OrganizationMatch}
            AND live."StaffUniqueId_Unified" = c."OldStaffUniqueId_Unified"
            AND {DescriptorMatch("StaffClassificationDescriptor")}
            """,
        ["StaffEducationOrganizationEmploymentAssociation"] = $"""
            live."HireDate" = c."OldHireDate" AND {OrganizationMatch}
            AND live."Staff_StaffUniqueId" = c."OldStaff_StaffUniqueId"
            AND {DescriptorMatch("EmploymentStatusDescriptor")}
            """,
        ["StudentEducationOrganizationResponsibilityAssociation"] = $"""
            live."BeginDate" = c."OldBeginDate" AND {OrganizationMatch}
            AND live."Student_StudentUniqueId" = c."OldStudent_StudentUniqueId"
            AND {DescriptorMatch("ResponsibilityDescriptor")}
            """,
        ["Contact"] = """live."ContactUniqueId" = c."OldContactUniqueId" """,
    };

    public static async Task RunAsync(PerfProvider provider, int? compatibilityLevel = null)
    {
        PerfTrackedChangeIndexSeedContract contract = PerfTrackedChangeIndexSeedContract.Smoke;
        await using PerfTrackedChangeIndexDatabase database =
            await PerfTrackedChangeIndexDatabase.CreateAsync(provider, compatibilityLevel);
        PerfTrackedChangeIndexFixture fixture = new(
            contract,
            PerfTrackedChangeIndexFixture.ResourceKeyIds(database.Schema)
        );
        PerfTrackedChangeIndexExpectations expectations = PerfTrackedChangeIndexExpectations.Evaluate(
            fixture,
            contract
        );
        expectations.AcceptanceFailures(contract).Should().NotBeEmpty("smoke data can never decide an index");
        IReadOnlyList<PerfTrackedChangeStatementInput> inputs = await new PerfTrackedChangeStatementCompiler(
            database.MappingSet,
            contract
        ).CompileAsync();
        IReadOnlyDictionary<string, long> expected = expectations.StatementResults(
            PerfTrackedChangeStatementCompiler.PageSize
        );
        expected.Should().HaveCount(268);

        await using DbConnection connection = await database.OpenConnectionAsync();
        await PerfTrackedChangeIndexLoader.LoadAndVerifyAsync(connection, provider, fixture);
        await AssertTrackedRowsAsync(connection, contract);
        await AssertDescriptorHistoryAsync(connection, contract);
        await AssertNextWriteIsNewerAsync(connection, fixture);

        Dictionary<string, PerfTrackedChangeReadEvidence> baseline = await CaptureAllAsync(
            connection,
            inputs,
            expected
        );
        AssertPlansAreInterpreted(provider, baseline);
        SeekUses(provider, baseline).SelectMany(uses => uses).Should().OnlyContain(use => use.Seeks == 0);

        await database.ApplyOverlayAsync(connection);
        Dictionary<string, PerfTrackedChangeReadEvidence> candidate = await CaptureAllAsync(
            connection,
            inputs,
            expected
        );
        AssertPlansAreInterpreted(provider, candidate);
        baseline.Should().HaveCount(expected.Count);
        Results(candidate).Should().BeEquivalentTo(Results(baseline), "an index changes no returned value");
        if (provider == PerfProvider.Postgresql)
        {
            await AssertForcedHazardIsRecognizedAsync(connection, inputs, expected);
        }

        int empty = expected.Count(pair => pair.Value == 0);
        await TestContext.Out.WriteLineAsync(
            $"{provider} {compatibilityLevel}: {baseline.Count} statements matched before and after the "
                + $"overlay, {empty} of them empty as expected."
        );
        foreach ((string variant, var evidence) in new[] { ("before", baseline), ("after", candidate) })
        {
            IEnumerable<string> forms = evidence
                .Values.SelectMany(sample =>
                    PerfTrackedChangePlan.Read(provider, sample.ActualPlan).AntiJoins
                )
                .CountBy(join => join.Form)
                .Select(pair => $"{pair.Value} {pair.Key}");
            await TestContext.Out.WriteLineAsync($"Anti joins {variant}: {string.Join(", ", forms)}");
        }

        foreach ((PerfDescriptorHistoryGroup group, long rows) in expectations.DescriptorHistory)
        {
            await TestContext.Out.WriteLineAsync(
                $"Descriptor history: {rows} {group.DescriptorType}, "
                    + $"claimed namespace {group.IsInClaimedNamespace}, live again {group.IsLiveAgain}"
            );
        }

        foreach (PerfDescriptorControlShape shape in PerfTrackedChangeIndexScenarios.DescriptorControlShapes)
        {
            await TestContext.Out.WriteLineAsync(
                $"{shape.Id}: {expected[shape.Id]}, read by {Reads(baseline)} before and {Reads(candidate)} after"
            );

            string Reads(Dictionary<string, PerfTrackedChangeReadEvidence> evidence) =>
                string.Join(
                    " + ",
                    PerfTrackedChangePlan
                        .Read(provider, evidence[shape.Id].ActualPlan)
                        .Accesses.Select(access =>
                            $"{access.Operator} {access.Index} [{string.Join(",", access.SeekColumns)}]"
                        )
                );
        }

        foreach (
            (PerfReadChangesViewCell cell, var uses) in PerfTrackedChangeIndexScenarios.ViewCells.Zip(
                SeekUses(provider, candidate)
            )
        )
        {
            foreach (PerfTrackedIndexSeekUse use in uses)
            {
                await TestContext.Out.WriteLineAsync(
                    $"{cell.Id} {use.Index.Table}: verified {use.IsVerified}, {use.Seeks} seeks for "
                        + $"{use.ReferencesInView} view references. {string.Join("; ", use.Violations)}"
                );
            }
        }
    }

    /// <summary>
    /// Captures full read evidence for every statement, which is refused unless it returned what the
    /// fixture expects.
    /// </summary>
    private static async Task<Dictionary<string, PerfTrackedChangeReadEvidence>> CaptureAllAsync(
        DbConnection connection,
        IReadOnlyList<PerfTrackedChangeStatementInput> inputs,
        IReadOnlyDictionary<string, long> expected
    )
    {
        Dictionary<string, PerfTrackedChangeReadEvidence> evidence = [];
        foreach (PerfTrackedChangeStatementInput input in inputs)
        {
            await PerfTrackedChangeReadEvidence.DiscardCachedPlansAsync(connection);
            evidence.Add(
                input.ShapeId,
                await PerfTrackedChangeReadEvidence.CaptureAsync(connection, input, expected[input.ShapeId])
            );
        }

        return evidence;
    }

    private static Dictionary<string, PerfTrackedChangeStatementResult> Results(
        Dictionary<string, PerfTrackedChangeReadEvidence> evidence
    ) => evidence.ToDictionary(pair => pair.Key, pair => pair.Value.Result);

    /// <summary>
    /// Holds what the reader finds to what every plan of a shape must contain, whichever plan the
    /// optimizer chose: an endpoint reads its own tracked table, and /deletes alone looks for a live row
    /// that replaced the deleted one.
    /// </summary>
    private static void AssertPlansAreInterpreted(
        PerfProvider provider,
        Dictionary<string, PerfTrackedChangeReadEvidence> evidence
    )
    {
        foreach (PerfTrackedChangeEndpointShape shape in PerfTrackedChangeIndexScenarios.EndpointShapes)
        {
            string resource = shape.Cell.Resource.ResourceName;
            AssertPlan(
                shape.Id,
                resource,
                shape.Cell.Endpoint == PerfTrackedChangeEndpoint.Deletes ? $"edfi.{resource}" : null
            );
        }

        foreach (PerfDescriptorControlShape shape in PerfTrackedChangeIndexScenarios.DescriptorControlShapes)
        {
            AssertPlan(shape.Id, "Descriptor", "dms.Descriptor");
        }

        void AssertPlan(string shapeId, string trackedTable, string? liveTable)
        {
            PerfTrackedChangePlan plan = PerfTrackedChangePlan.Read(provider, evidence[shapeId].ActualPlan);

            plan.Accesses.Should().Contain(access => access.Table == trackedTable, shapeId);
            if (provider == PerfProvider.Postgresql)
            {
                string[][] expected = liveTable is null
                    ? []
                    :
                    [
                        [liveTable],
                    ];
                plan.AntiJoins.Select(join => join.ProbedTables).Should().BeEquivalentTo(expected, shapeId);
            }
        }
    }

    private static IEnumerable<IReadOnlyList<PerfTrackedIndexSeekUse>> SeekUses(
        PerfProvider provider,
        Dictionary<string, PerfTrackedChangeReadEvidence> evidence
    ) =>
        PerfTrackedChangeIndexScenarios.ViewCells.Select(cell =>
            PerfTrackedIndexSeekUse.Evaluate(
                provider,
                cell,
                PerfTrackedChangePlan.Read(provider, evidence[cell.Id].ActualPlan)
            )
        );

    /// <summary>
    /// The smoke fixture is too small for the planner to choose the prohibited anti join, so this session
    /// leaves it no other way to run every /deletes statement of one window.
    /// </summary>
    private static async Task AssertForcedHazardIsRecognizedAsync(
        DbConnection connection,
        IReadOnlyList<PerfTrackedChangeStatementInput> inputs,
        IReadOnlyDictionary<string, long> expected
    )
    {
        string[] planTypes = ["hashjoin", "mergejoin", "indexscan", "indexonlyscan", "bitmapscan"];
        HashSet<string> shapeIds =
        [
            .. PerfTrackedChangeIndexScenarios
                .EndpointShapes.Where(shape =>
                    shape.Cell
                        is {
                            Endpoint: PerfTrackedChangeEndpoint.Deletes,
                            Window: PerfChangeVersionWindow.BothNarrow,
                            Cardinality: PerfSubjectCardinality.SingleSubject,
                        }
                )
                .Select(shape => shape.Id),
            .. PerfTrackedChangeIndexScenarios
                .DescriptorControlShapes.Where(shape =>
                    shape.Cell.Window == PerfChangeVersionWindow.BothNarrow
                )
                .Select(shape => shape.Id),
        ];

        await SetAsync("off");
        Dictionary<string, PerfTrackedChangeReadEvidence> forced = await CaptureAllAsync(
            connection,
            [.. inputs.Where(input => shapeIds.Contains(input.ShapeId))],
            expected
        );
        await SetAsync("on");

        forced.Should().HaveCount(16);
        forced
            .Values.SelectMany(evidence =>
                PerfTrackedChangePlan.Read(PerfProvider.Postgresql, evidence.ActualPlan).AntiJoins
            )
            .Select(join => join.Form)
            .Should()
            .Equal(Enumerable.Repeat(PerfAntiJoinForm.PerRowJoinFilter, 16));

        Task SetAsync(string value) =>
            PerfSeederDatabase.ExecuteNonQueryAsync(
                connection,
                string.Concat(planTypes.Select(planType => $"SET enable_{planType} = {value};"))
            );
    }

    /// <summary>
    /// Counts deletes, key changes, gaps and recreated identities in the database itself.
    /// </summary>
    private static async Task AssertTrackedRowsAsync(
        DbConnection connection,
        PerfTrackedChangeIndexSeedContract contract
    )
    {
        foreach ((string resource, string liveMatch) in _liveMatches)
        {
            string tracked = $"""FROM "tracked_changes_edfi"."{resource}" c""";
            string deletes =
                resource == "StudentSchoolAssociation" ? """c."NewEntryDate" IS NULL""" : "1 = 1";
            (await CountAsync($"SELECT COUNT(*) {tracked};")).Should().Be(contract.RowsPerTrackedTable);
            (await CountAsync($"""SELECT MIN(c."ChangeVersion") {tracked};""")).Should().Be(1);
            (await CountAsync($"""SELECT MAX(c."ChangeVersion") {tracked};"""))
                .Should()
                .Be(contract.RowsPerTrackedTable);
            (await CountAsync($"SELECT COUNT(*) {tracked} WHERE {deletes};"))
                .Should()
                .Be(resource == "StudentSchoolAssociation" ? 28_000 : 40_000, resource);
            (
                await CountAsync(
                    $"""
                    SELECT COUNT(*) {tracked}
                    WHERE {deletes} AND EXISTS (SELECT 1 FROM "edfi"."{resource}" live WHERE {liveMatch});
                    """
                )
            )
                .Should()
                .Be(RecreatedDeletes, resource);
        }

        Task<long> CountAsync(string sql) => PerfSeederDatabase.ExecuteScalarAsync(connection, sql);
    }

    /// <summary>
    /// Counts the shared descriptor history in the database itself.
    /// </summary>
    private static async Task AssertDescriptorHistoryAsync(
        DbConnection connection,
        PerfTrackedChangeIndexSeedContract contract
    )
    {
        const string history = """FROM "tracked_changes_edfi"."Descriptor" c""";
        (await CountAsync($"SELECT COUNT(*) {history};")).Should().Be(contract.RowsPerTrackedTable);
        (await CountAsync($"""SELECT MIN(c."ChangeVersion") {history};""")).Should().Be(1);
        (await CountAsync($"""SELECT MAX(c."ChangeVersion") {history};"""))
            .Should()
            .Be(contract.RowsPerTrackedTable);
        (await CountAsync($"""SELECT COUNT(DISTINCT c."ResourceKeyId") {history};""")).Should().Be(5);
        (
            await CountAsync(
                $"""
                SELECT COUNT(*) {history}
                WHERE c."NewNamespace" IS NOT NULL OR c."NewCodeValue" IS NOT NULL;
                """
            )
        )
            .Should()
            .Be(0, "a descriptor's identity never changes");
        (
            await CountAsync(
                $"""
                SELECT COUNT(*) {history} WHERE EXISTS (
                    SELECT 1 FROM "dms"."Descriptor" live
                    WHERE live."ResourceKeyId" = c."ResourceKeyId"
                    AND LOWER(CONCAT(live."Namespace", '#', live."CodeValue"))
                        = LOWER(CONCAT(c."OldNamespace", '#', c."OldCodeValue")));
                """
            )
        )
            .Should()
            .Be(8_000, "two deletes in each of the 4,000 cycles");

        Task<long> CountAsync(string sql) => PerfSeederDatabase.ExecuteScalarAsync(connection, sql);
    }

    /// <summary>
    /// Writes a descriptor as production would, without supplied ids, and rolls it back.
    /// </summary>
    private static async Task AssertNextWriteIsNewerAsync(
        DbConnection connection,
        PerfTrackedChangeIndexFixture fixture
    )
    {
        const string uuid = "8f7a3000-0000-4000-8000-000000000001";
        await using DbTransaction transaction = await connection.BeginTransactionAsync();
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId")
            SELECT '{uuid}', "ResourceKeyId" FROM "dms"."Descriptor" WHERE "DescriptorId" = 1;
            INSERT INTO "dms"."Descriptor" ("DocumentId", "ResourceKeyId", "Namespace", "CodeValue", "ShortDescription")
            SELECT "DocumentId", "ResourceKeyId", 'uri://smoke', 'Next', 'Next'
            FROM "dms"."Document" WHERE "DocumentUuid" = '{uuid}';
            SELECT document."DocumentId", descriptor."DescriptorId", document."ContentVersion"
            FROM "dms"."Document" document
            JOIN "dms"."Descriptor" descriptor ON descriptor."DocumentId" = document."DocumentId"
            WHERE document."DocumentUuid" = '{uuid}';
            """;
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt64(0).Should().Be(fixture.HighestDocumentId + 1);
        reader.GetInt32(1).Should().Be((int)PerfTrackedChangeIndexFixture.HighestDescriptorId + 1);
        reader.GetInt64(2).Should().BeGreaterThan(fixture.HighestTrackedChangeVersion);
    }

    private static string DescriptorMatch(string name) => $"""
        live."{name}_DescriptorId" = (
            SELECT d."DescriptorId" FROM "dms"."Descriptor" d
            WHERE d."Namespace" = c."Old{name}_Namespace" AND d."CodeValue" = c."Old{name}_CodeValue")
        """;
}
