// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// A StudentAcademicRecord extended as in the Ed-Fi Student Transcript guide: the resource's own
/// <c>_ext.samplestudenttranscript</c> (a PostSecondaryOrganization reference and a descriptor) and a
/// common extension of the single ClassRanking object, <c>classRanking._ext.samplestudenttranscript</c>,
/// with a required descriptor. Both sites are keyed by the document and stored in separate extension
/// tables, so each must be written, read and removed without the other.
/// </summary>
internal static class InlinedCommonExtensionScenario
{
    private const string JsonContentType = "application/json";
    private const string StudentAcademicRecordsEndpoint = "/data/ed-fi/studentAcademicRecords";
    private const string ExtensionEndpointRoot = "/data/sample-student-transcript";
    private const string ExtensionSchema = "samplestudenttranscript";
    private const string ResourceExtensionTable = "StudentAcademicRecordExtension";
    private const string ClassRankingExtensionTable = "StudentAcademicRecordExtensionClassRanking";
    private const string GraduationStatusColumn = "SpecialEducationGraduationStatusDescriptor_DescriptorId";
    private const string InstitutionName = "Example University";

    private const string GraduatedStatus =
        "uri://sample.org/SpecialEducationGraduationStatusDescriptor#Graduated";

    private const string CertifiedSubmission = "uri://sample.org/SubmissionCertificationDescriptor#Certified";

    public static async Task It_round_trips_the_resource_and_class_ranking_extensions(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        string location = await CreateAsync(
            harness,
            Record("ROUND-TRIP", ClassRanking(ClassRankingExtension()), ResourceExtension())
        );

        JsonObject stored = await GetAsync(harness, location);
        AssertResourceExtension(stored);
        AssertClassRanking(stored, expectExtension: true);
        await AssertRowCountsAsync(harness, resourceExtensionRows: 1, classRankingExtensionRows: 1);
    }

    public static async Task It_keeps_the_class_ranking_extension_when_an_update_removes_the_resource_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);
        string location = await CreateAsync(
            harness,
            Record("DROP-RESOURCE-EXT", ClassRanking(ClassRankingExtension()), ResourceExtension())
        );

        await PutAsync(
            harness,
            location,
            Record("DROP-RESOURCE-EXT", ClassRanking(ClassRankingExtension()), resourceExtension: null)
        );

        JsonObject stored = await GetAsync(harness, location);
        stored.ContainsKey("_ext").Should().BeFalse(stored.ToJsonString());
        AssertClassRanking(stored, expectExtension: true);
        await AssertRowCountsAsync(harness, resourceExtensionRows: 0, classRankingExtensionRows: 1);
    }

    public static async Task It_keeps_the_resource_extension_when_an_update_removes_the_class_ranking_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);
        string location = await CreateAsync(
            harness,
            Record("DROP-RANKING-EXT", ClassRanking(ClassRankingExtension()), ResourceExtension())
        );

        await PutAsync(
            harness,
            location,
            Record("DROP-RANKING-EXT", ClassRanking(extension: null), ResourceExtension())
        );

        JsonObject stored = await GetAsync(harness, location);
        AssertResourceExtension(stored);
        AssertClassRanking(stored, expectExtension: false);
        await AssertRowCountsAsync(harness, resourceExtensionRows: 1, classRankingExtensionRows: 0);
    }

    public static async Task It_removes_the_class_ranking_extension_with_the_class_ranking(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);
        string location = await CreateAsync(
            harness,
            Record("DROP-RANKING", ClassRanking(ClassRankingExtension()), ResourceExtension())
        );

        await PutAsync(harness, location, Record("DROP-RANKING", classRanking: null, ResourceExtension()));

        JsonObject stored = await GetAsync(harness, location);
        AssertResourceExtension(stored);
        stored.ContainsKey("classRanking").Should().BeFalse(stored.ToJsonString());
        await AssertRowCountsAsync(harness, resourceExtensionRows: 1, classRankingExtensionRows: 0);
    }

    public static async Task It_rejects_a_class_ranking_extension_without_its_required_descriptor(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            StudentAcademicRecordsEndpoint,
            Record("MISSING-STATUS", ClassRanking(new JsonObject()), ResourceExtension())
        );

        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("specialEducationGraduationStatusDescriptor");
        await AssertRowCountsAsync(harness, resourceExtensionRows: 0, classRankingExtensionRows: 0);
    }

    public static async Task It_stores_the_required_class_ranking_extension_descriptor_in_a_not_null_column(
        ApiIntegrationHarness harness
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = $"""
            SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = '{ExtensionSchema}'
                AND TABLE_NAME = '{ClassRankingExtensionTable}'
                AND COLUMN_NAME = '{GraduationStatusColumn}'
            """;

        (await command.ExecuteScalarAsync()).Should().Be("NO");
    }

    private static JsonObject Record(
        string academicRecordIdentifier,
        JsonObject? classRanking,
        JsonObject? resourceExtension
    )
    {
        var record = new JsonObject { ["academicRecordIdentifier"] = academicRecordIdentifier };
        if (classRanking is not null)
        {
            record["classRanking"] = classRanking;
        }
        if (resourceExtension is not null)
        {
            record["_ext"] = new JsonObject { [ExtensionSchema] = resourceExtension };
        }
        return record;
    }

    private static JsonObject ClassRanking(JsonObject? extension)
    {
        var classRanking = new JsonObject
        {
            ["classRank"] = 3,
            ["totalNumberInClass"] = 120,
            ["percentageRanking"] = 97,
            ["classRankingDate"] = "2026-06-01",
        };
        if (extension is not null)
        {
            classRanking["_ext"] = new JsonObject { [ExtensionSchema] = extension };
        }
        return classRanking;
    }

    private static JsonObject ClassRankingExtension() =>
        new() { ["specialEducationGraduationStatusDescriptor"] = GraduatedStatus };

    private static JsonObject ResourceExtension() =>
        new()
        {
            ["postSecondaryOrganizationReference"] = new JsonObject
            {
                ["nameOfInstitution"] = InstitutionName,
            },
            ["submissionCertificationDescriptor"] = CertifiedSubmission,
        };

    private static void AssertResourceExtension(JsonObject stored)
    {
        JsonNode? extension = stored["_ext"]?[ExtensionSchema];
        extension.Should().NotBeNull(stored.ToJsonString());
        extension!["postSecondaryOrganizationReference"]!["nameOfInstitution"]!
            .GetValue<string>()
            .Should()
            .Be(InstitutionName, stored.ToJsonString());
        extension["submissionCertificationDescriptor"]!
            .GetValue<string>()
            .Should()
            .Be(CertifiedSubmission, stored.ToJsonString());
    }

    private static void AssertClassRanking(JsonObject stored, bool expectExtension)
    {
        JsonObject classRanking = stored["classRanking"]!.AsObject();
        classRanking["classRank"]!.GetValue<int>().Should().Be(3, stored.ToJsonString());
        classRanking["totalNumberInClass"]!.GetValue<int>().Should().Be(120, stored.ToJsonString());
        classRanking["percentageRanking"]!.GetValue<int>().Should().Be(97, stored.ToJsonString());
        classRanking["classRankingDate"]!.GetValue<string>().Should().Be("2026-06-01", stored.ToJsonString());

        if (!expectExtension)
        {
            classRanking.ContainsKey("_ext").Should().BeFalse(stored.ToJsonString());
            return;
        }

        JsonNode? extension = classRanking["_ext"]?[ExtensionSchema];
        extension.Should().NotBeNull(stored.ToJsonString());
        extension!["specialEducationGraduationStatusDescriptor"]!
            .GetValue<string>()
            .Should()
            .Be(GraduatedStatus, stored.ToJsonString());
    }

    private static async Task AssertRowCountsAsync(
        ApiIntegrationHarness harness,
        long resourceExtensionRows,
        long classRankingExtensionRows
    )
    {
        (await CountRowsAsync(harness, ResourceExtensionTable)).Should().Be(resourceExtensionRows);
        (await CountRowsAsync(harness, ClassRankingExtensionTable)).Should().Be(classRankingExtensionRows);
    }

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
        (string Resource, string Code)[] descriptors =
        [
            ("InstitutionLevelDescriptor", "FourYear"),
            ("InstitutionControlDescriptor", "Public"),
            ("SubmissionCertificationDescriptor", "Certified"),
            ("SpecialEducationGraduationStatusDescriptor", "Graduated"),
        ];

        foreach ((string resource, string code) in descriptors)
        {
            await PostCreatedAsync(
                harness,
                $"{ExtensionEndpointRoot}/{char.ToLowerInvariant(resource[0])}{resource[1..]}s",
                new JsonObject
                {
                    ["namespace"] = $"uri://sample.org/{resource}",
                    ["codeValue"] = code,
                    ["shortDescription"] = code,
                }
            );
        }

        await PostCreatedAsync(
            harness,
            $"{ExtensionEndpointRoot}/postSecondaryOrganizations",
            new JsonObject
            {
                ["nameOfInstitution"] = InstitutionName,
                ["institutionLevelDescriptor"] = "uri://sample.org/InstitutionLevelDescriptor#FourYear",
                ["institutionControlDescriptor"] = "uri://sample.org/InstitutionControlDescriptor#Public",
                ["acceptanceIndicator"] = true,
            }
        );
    }

    private static Task<string> CreateAsync(ApiIntegrationHarness harness, JsonObject record) =>
        PostCreatedAsync(harness, StudentAcademicRecordsEndpoint, record);

    private static async Task<string> PostCreatedAsync(
        ApiIntegrationHarness harness,
        string path,
        JsonObject payload
    )
    {
        using HttpResponseMessage response = await SendAsync(harness, HttpMethod.Post, path, payload);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;
    }

    private static async Task PutAsync(ApiIntegrationHarness harness, string location, JsonObject record)
    {
        record["id"] = location.Split('/')[^1];
        using HttpResponseMessage response = await SendAsync(harness, HttpMethod.Put, location, record);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> SendAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string path,
        JsonObject payload
    )
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, JsonContentType),
        };
        return await harness.HttpClient.SendAsync(request);
    }

    private static async Task<JsonObject> GetAsync(ApiIntegrationHarness harness, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Accept", JsonContentType);
        using HttpResponseMessage response = await harness.HttpClient.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject();
    }
}
