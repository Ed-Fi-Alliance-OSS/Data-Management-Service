// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using static EdFi.DataManagementService.Tests.Integration.Scenarios.ProfiledWriteSupport;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Profiled updates of a StudentAcademicRecord whose inlined classRanking object carries the
/// SampleStudentTranscript common extension, stored in its own table and keyed by the document. The
/// profiles in <c>Fixtures/Profiles/InlinedCommonExtension/</c> hide that extension, the whole
/// classRanking, the required classRanking.totalNumberInClass, or only a member of the resource's own
/// extension. Every update runs as a PUT and as a POST that updates, each on its own record, and the
/// record read back without a profile must equal one expected document.
/// </summary>
internal static class ProfiledInlinedCommonExtensionScenario
{
    private const string Resource = "StudentAcademicRecord";
    private const string Endpoint = "/data/ed-fi/studentAcademicRecords";
    private const string ExtensionEndpointRoot = "sample-student-transcript";
    private const string ExtensionSchema = "samplestudenttranscript";
    private const string ClassRankingExtensionTable = "StudentAcademicRecordExtensionClassRanking";
    private const string InstitutionName = "Example University";
    private const string Namespace = "uri://sample.org";

    private const string ClassRankingExcludesExtension =
        "StudentAcademicRecord-ClassRanking-Excludes-Extension";
    private const string ClassRankingExcludesTotal =
        "StudentAcademicRecord-ClassRanking-Excludes-TotalNumberInClass";
    private const string ExcludesClassRanking = "StudentAcademicRecord-Excludes-ClassRanking";
    private const string ExtensionExcludesSubmission =
        "StudentAcademicRecord-Extension-Excludes-SubmissionCertification";

    private const string Graduated = $"{Namespace}/SpecialEducationGraduationStatusDescriptor#Graduated";
    private const string NotGraduated =
        $"{Namespace}/SpecialEducationGraduationStatusDescriptor#NotGraduated";
    private const string Certified = $"{Namespace}/SubmissionCertificationDescriptor#Certified";
    private const string Pending = $"{Namespace}/SubmissionCertificationDescriptor#Pending";

    /// <summary>
    /// A profile that names only the resource's extension leaves classRanking and its common extension
    /// fully visible, although no rule names them, so a POST through it creates a record with both
    /// (profiles.md, separate-table scope VisiblePresent with no stored scope: Insert when creatable).
    /// Skipped against DMS-1775, which fails these writes with HTTP 500.
    /// </summary>
    public static async Task It_creates_a_class_ranking_extension_through_a_profile_that_does_not_name_the_class_ranking(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);
        JsonObject record = Record("E3-CREATE", StoredRanking(Graduated), submissionCertification: null);

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            Endpoint,
            record,
            Writable(Resource, ExtensionExcludesSubmission)
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        string location = response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;

        await AssertStoredAsync(
            harness,
            location,
            record,
            "the record is stored with its class ranking extension"
        );
    }

    /// <summary>
    /// A profile whose classRanking rule lists the common extension hides it, so an update that changes
    /// the visible classRanking members, and cannot send the extension, keeps the stored extension
    /// (profiles.md, separate-table scope Hidden with a stored row: Preserve).
    /// </summary>
    public static async Task It_keeps_the_hidden_class_ranking_extension_when_an_update_changes_the_class_ranking(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"E1-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                Record(id, StoredRanking(Graduated), Certified)
            );
            await AssertProfileHidesAsync(harness, location, ClassRankingExcludesExtension, read =>
                read["classRanking"]!.AsObject().ContainsKey("_ext")
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, ChangedRanking(extensionStatus: null), Certified),
                Writable(Resource, ClassRankingExcludesExtension)
            );

            await AssertStoredAsync(
                harness,
                location,
                Record(id, ChangedRanking(Graduated), Certified),
                $"{method}: the classRanking members change and the hidden extension is kept"
            );
        }
    }

    /// <summary>
    /// When an update through the same profile omits classRanking, its hidden extension still has
    /// content, so the object stays on the root row and keeps what its schema requires: classRank and
    /// totalNumberInClass keep their stored values and the optional members are cleared (profiles.md,
    /// an omitted object on the root row kept by an extension stored in it).
    /// </summary>
    public static async Task It_keeps_the_required_class_ranking_members_when_an_update_omits_a_class_ranking_whose_extension_is_hidden(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"E2-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                Record(id, StoredRanking(Graduated), Certified)
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, classRanking: null, Certified),
                Writable(Resource, ClassRankingExcludesExtension)
            );

            var kept = new JsonObject
            {
                ["classRank"] = 3,
                ["totalNumberInClass"] = 120,
                ["_ext"] = new JsonObject { [ExtensionSchema] = RankingExtension(Graduated) },
            };
            await AssertStoredAsync(
                harness,
                location,
                Record(id, kept, Certified),
                $"{method}: the hidden extension keeps classRanking with its required members"
            );
        }
    }

    /// <summary>
    /// A profile that names only the resource's extension leaves classRanking and its common extension
    /// fully visible, although no rule names them: an update changes the common extension, and a later
    /// update that omits it deletes its row, while the hidden submissionCertificationDescriptor of the
    /// resource extension is kept throughout (profiles.md, separate-table scope VisiblePresent and
    /// VisibleAbsent with a visible stored scope).
    /// Skipped against DMS-1775, which fails these writes with HTTP 500.
    /// </summary>
    public static async Task It_changes_and_deletes_the_class_ranking_extension_through_a_profile_that_does_not_name_the_class_ranking(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"E3-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                Record(id, StoredRanking(Graduated), Certified)
            );
            await AssertProfileHidesAsync(harness, location, ExtensionExcludesSubmission, read =>
                read["_ext"]![ExtensionSchema]!.AsObject().ContainsKey("submissionCertificationDescriptor")
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, StoredRanking(NotGraduated), submissionCertification: null),
                Writable(Resource, ExtensionExcludesSubmission)
            );
            await AssertStoredAsync(
                harness,
                location,
                Record(id, StoredRanking(NotGraduated), Certified),
                $"{method}: the class ranking extension changes and the hidden certification is kept"
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, StoredRanking(extensionStatus: null), submissionCertification: null),
                Writable(Resource, ExtensionExcludesSubmission)
            );
            await AssertStoredAsync(
                harness,
                location,
                Record(id, StoredRanking(extensionStatus: null), Certified),
                $"{method}: the omitted class ranking extension is deleted"
            );
        }

        (await CountRowsAsync(harness, ClassRankingExtensionTable))
            .Should()
            .Be(0, "both omitted class ranking extensions are deleted, not kept as key-only rows");
    }

    /// <summary>
    /// A profile that lists classRanking in an ExcludeOnly rule hides the object and its common
    /// extension, so an update that changes the resource extension keeps both as stored (profiles.md,
    /// inlined and separate-table scopes Hidden with stored data: Preserve).
    /// </summary>
    public static async Task It_keeps_a_hidden_class_ranking_with_its_extension(ApiIntegrationHarness harness)
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"E4-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                Record(id, StoredRanking(Graduated), Certified)
            );
            await AssertProfileHidesAsync(harness, location, ExcludesClassRanking, read =>
                read.ContainsKey("classRanking")
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, classRanking: null, Pending),
                Writable(Resource, ExcludesClassRanking)
            );

            await AssertStoredAsync(
                harness,
                location,
                Record(id, StoredRanking(Graduated), Pending),
                $"{method}: the certification changes and the hidden class ranking is kept whole"
            );
        }
    }

    /// <summary>
    /// A profile that hides the required totalNumberInClass makes classRanking not creatable, so an
    /// update that adds one to a stored record without it is refused before any change, including the
    /// visible change to the resource extension it carries (profiles.md, creatability worked example 2).
    /// </summary>
    public static async Task It_refuses_a_class_ranking_an_update_adds_when_the_profile_hides_its_required_total(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R1A-{method.Method}";
            JsonObject original = Record(id, classRanking: null, Certified);
            string location = await CreateAsync(harness, Endpoint, original);

            await UpdateExpectingProblemAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, new JsonObject { ["classRank"] = 5 }, Pending),
                Writable(Resource, ClassRankingExcludesTotal),
                HttpStatusCode.BadRequest,
                DataPolicyEnforcedType
            );

            await AssertStoredAsync(
                harness,
                location,
                original,
                $"{method}: the refused update changes nothing"
            );
        }
    }

    /// <summary>
    /// Through the same profile, an update of a stored classRanking that leaves out the hidden
    /// totalNumberInClass changes the visible members and keeps the stored total (profiles.md, inlined
    /// scope VisiblePresent with a visible stored scope: hidden-member overlay).
    /// </summary>
    public static async Task It_keeps_the_hidden_required_total_when_an_update_changes_the_class_ranking(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R1B-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                Record(id, StoredRanking(Graduated), Certified)
            );
            await AssertProfileHidesAsync(harness, location, ClassRankingExcludesTotal, read =>
                read["classRanking"]!.AsObject().ContainsKey("totalNumberInClass")
            );

            JsonObject ranking = ChangedRanking(NotGraduated);
            ranking.Remove("totalNumberInClass");
            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, ranking, Certified),
                Writable(Resource, ClassRankingExcludesTotal)
            );

            JsonObject expected = ChangedRanking(NotGraduated);
            expected["totalNumberInClass"] = 120;
            await AssertStoredAsync(
                harness,
                location,
                Record(id, expected, Certified),
                $"{method}: the visible members change and the hidden total is kept"
            );
        }
    }

    /// <summary>
    /// When an update through the same profile omits classRanking, the hidden total keeps the object, so
    /// the required classRank keeps its stored value too, while the optional members are cleared. The
    /// common extension is visible and holds nothing hidden, so its row is deleted (profiles.md, inlined
    /// scope VisibleAbsent kept by hidden data, and separate-table scope VisibleAbsent).
    /// </summary>
    public static async Task It_keeps_the_required_rank_beside_the_hidden_total_and_deletes_the_visible_extension_when_an_update_omits_the_class_ranking(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R1C-{method.Method}";
            string location = await CreateAsync(
                harness,
                Endpoint,
                Record(id, StoredRanking(Graduated), Certified)
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Record(id, classRanking: null, Certified),
                Writable(Resource, ClassRankingExcludesTotal)
            );

            await AssertStoredAsync(
                harness,
                location,
                Record(id, new JsonObject { ["classRank"] = 3, ["totalNumberInClass"] = 120 }, Certified),
                $"{method}: the hidden total keeps classRanking with classRank, and the extension is deleted"
            );
        }

        (await CountRowsAsync(harness, ClassRankingExtensionTable))
            .Should()
            .Be(0, "the visible class ranking extensions of both records are deleted");
    }

    private static async Task AssertProfileHidesAsync(
        ApiIntegrationHarness harness,
        string location,
        string profile,
        Func<JsonObject, bool> showsHiddenMember
    )
    {
        JsonObject read = await GetThroughProfileAsync(harness, location, Readable(Resource, profile));
        showsHiddenMember(read).Should().BeFalse($"the {profile} profile hides the member: {read}");
    }

    private static JsonObject Record(
        string academicRecordIdentifier,
        JsonObject? classRanking,
        string? submissionCertification
    )
    {
        var resourceExtension = new JsonObject
        {
            ["postSecondaryOrganizationReference"] = new JsonObject
            {
                ["nameOfInstitution"] = InstitutionName,
            },
        };
        if (submissionCertification is not null)
        {
            resourceExtension["submissionCertificationDescriptor"] = submissionCertification;
        }

        var record = new JsonObject { ["academicRecordIdentifier"] = academicRecordIdentifier };
        if (classRanking is not null)
        {
            record["classRanking"] = classRanking;
        }
        record["_ext"] = new JsonObject { [ExtensionSchema] = resourceExtension };
        return record;
    }

    private static JsonObject StoredRanking(string? extensionStatus) =>
        Ranking(3, 120, 97, "2026-06-01", extensionStatus);

    private static JsonObject ChangedRanking(string? extensionStatus) =>
        Ranking(5, 121, 96, "2026-06-02", extensionStatus);

    private static JsonObject Ranking(
        int classRank,
        int totalNumberInClass,
        int percentageRanking,
        string classRankingDate,
        string? extensionStatus
    )
    {
        var ranking = new JsonObject
        {
            ["classRank"] = classRank,
            ["classRankingDate"] = classRankingDate,
            ["percentageRanking"] = percentageRanking,
            ["totalNumberInClass"] = totalNumberInClass,
        };
        if (extensionStatus is not null)
        {
            ranking["_ext"] = new JsonObject { [ExtensionSchema] = RankingExtension(extensionStatus) };
        }
        return ranking;
    }

    private static JsonObject RankingExtension(string status) =>
        new() { ["specialEducationGraduationStatusDescriptor"] = status };

    private static async Task<long> CountRowsAsync(ApiIntegrationHarness harness, string table)
    {
        bool postgresql = harness.DbConnection.GetType().Name == "NpgsqlConnection";
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = postgresql
            ? $"SELECT COUNT(*) FROM \"{ExtensionSchema}\".\"{table}\""
            : $"SELECT COUNT(*) FROM [{ExtensionSchema}].[{table}]";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task SeedAsync(ApiIntegrationHarness harness)
    {
        (string Descriptor, string Code)[] descriptors =
        [
            ("InstitutionLevelDescriptor", "FourYear"),
            ("InstitutionControlDescriptor", "Public"),
            ("SubmissionCertificationDescriptor", "Certified"),
            ("SubmissionCertificationDescriptor", "Pending"),
            ("SpecialEducationGraduationStatusDescriptor", "Graduated"),
            ("SpecialEducationGraduationStatusDescriptor", "NotGraduated"),
        ];
        foreach ((string descriptor, string code) in descriptors)
        {
            await EnsureDescriptorAsync(harness, ExtensionEndpointRoot, Namespace, descriptor, code);
        }

        await EnsureAsync(
            harness,
            $"/data/{ExtensionEndpointRoot}/postSecondaryOrganizations",
            new JsonObject
            {
                ["nameOfInstitution"] = InstitutionName,
                ["institutionLevelDescriptor"] = $"{Namespace}/InstitutionLevelDescriptor#FourYear",
                ["institutionControlDescriptor"] = $"{Namespace}/InstitutionControlDescriptor#Public",
                ["acceptanceIndicator"] = true,
            }
        );
    }
}
