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
/// Loads the smoke fixture into a database of its own and proves that all 248 statements return what the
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
        expected.Should().HaveCount(248);

        await using DbConnection connection = await database.OpenConnectionAsync();
        await PerfTrackedChangeIndexLoader.LoadAndVerifyAsync(connection, provider, fixture);
        await AssertTrackedRowsAsync(connection, contract);
        await AssertNextWriteIsNewerAsync(connection, fixture);

        Dictionary<string, PerfTrackedChangeStatementResult> baseline = await CaptureAllAsync(
            connection,
            inputs,
            expected
        );

        await database.ApplyOverlayAsync(connection);
        Dictionary<string, PerfTrackedChangeStatementResult> candidate = await CaptureAllAsync(
            connection,
            inputs,
            expected
        );
        baseline.Should().HaveCount(expected.Count);
        candidate.Should().BeEquivalentTo(baseline, "an index changes no returned value");

        int empty = expected.Count(pair => pair.Value == 0);
        await TestContext.Out.WriteLineAsync(
            $"{provider} {compatibilityLevel}: {baseline.Count} statements matched before and after the "
                + $"overlay, {empty} of them empty as expected."
        );
    }

    /// <summary>
    /// Captures full read evidence for every statement, which is refused unless it returned what the
    /// fixture expects.
    /// </summary>
    private static async Task<Dictionary<string, PerfTrackedChangeStatementResult>> CaptureAllAsync(
        DbConnection connection,
        IReadOnlyList<PerfTrackedChangeStatementInput> inputs,
        IReadOnlyDictionary<string, long> expected
    )
    {
        Dictionary<string, PerfTrackedChangeStatementResult> results = [];
        foreach (PerfTrackedChangeStatementInput input in inputs)
        {
            await PerfTrackedChangeReadEvidence.DiscardCachedPlansAsync(connection);
            PerfTrackedChangeReadEvidence evidence = await PerfTrackedChangeReadEvidence.CaptureAsync(
                connection,
                input,
                expected[input.ShapeId]
            );
            results.Add(evidence.ShapeId, evidence.Result);
        }

        return results;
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
