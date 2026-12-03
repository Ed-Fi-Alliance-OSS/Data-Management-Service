// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// A profile the catalog rejects at load time is refused with 406 invalid-profile-usage, as in the
/// ODS/API (DMS-1703): when a request names it, and on every resource request from a client assigned
/// it. Runs the Jira reproduction through <c>Fixtures/Profiles/AuthoritativeDs52Tpdm</c>.
/// </summary>
internal static class RejectedProfileScenario
{
    public const string RejectedProfileName = "Rejected-ExcludeOnly-Unknown-Collection";

    private const string StandardJsonContentType = "application/json";
    private const string InvalidProfileUsageType = "urn:ed-fi:api:profile:invalid-profile-usage";
    private const string SchoolsEndpoint = "/data/ed-fi/schools";

    private const string RejectedReadable =
        "application/vnd.ed-fi.school.rejected-excludeonly-unknown-collection.readable+json";
    private const string RejectedWritable =
        "application/vnd.ed-fi.school.rejected-excludeonly-unknown-collection.writable+json";
    private const string UnknownReadable = "application/vnd.ed-fi.school.no-such-profile.readable+json";
    private const string LoadedWriteOnlyReadable =
        "application/vnd.ed-fi.school.excludeonly-mismatched-kinds.readable+json";
    private const string LoadedWriteOnlyWritable =
        "application/vnd.ed-fi.school.excludeonly-mismatched-kinds.writable+json";

    private static readonly string[] ChangeQueryPaths =
    [
        $"{SchoolsEndpoint}/deletes",
        $"{SchoolsEndpoint}/keyChanges",
    ];
    private const string UnknownWritable = "application/vnd.ed-fi.school.no-such-profile.writable+json";

    private const string AcceptInvalid =
        "The profile specified by the content type in the 'Accept' header is configured but invalid.";
    private const string ContentTypeInvalid =
        "The profile specified by the content type in the 'Content-Type' header is configured but invalid.";
    private const string AssignedInvalid = "A profile assigned to the API client is configured but invalid.";

    /// <summary>
    /// GET, PUT and POST naming the rejected write-only profile answer 406, where a loaded profile
    /// answered 405 to GET and 500 to PUT and POST, and neither write changes anything.
    /// </summary>
    public static async Task It_refuses_requests_naming_the_rejected_profile_and_changes_nothing(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);
        string location = await CreateSchoolAsync(harness, School(170301, "Original Name"));

        using (HttpResponseMessage get = await GetAsync(harness, location, RejectedReadable))
        {
            await AssertRefusedAsync(get, HttpStatusCode.NotAcceptable, AcceptInvalid);
        }

        JsonObject put = School(170301, "Changed Name");
        put["id"] = location.Split('/')[^1];
        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Put,
                location,
                put,
                RejectedWritable
            )
        )
        {
            await AssertRefusedAsync(response, HttpStatusCode.NotAcceptable, ContentTypeInvalid);
        }

        using (
            HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                School(170302, "Not Created"),
                RejectedWritable
            )
        )
        {
            await AssertRefusedAsync(response, HttpStatusCode.NotAcceptable, ContentTypeInvalid);
        }

        using (HttpResponseMessage stored = await GetAsync(harness, location, StandardJsonContentType))
        {
            string body = await stored.Content.ReadAsStringAsync();
            stored.StatusCode.Should().Be(HttpStatusCode.OK, body);
            JsonNode.Parse(body)!["nameOfInstitution"]!.GetValue<string>().Should().Be("Original Name");
        }

        using (
            HttpResponseMessage query = await GetAsync(
                harness,
                $"{SchoolsEndpoint}?schoolId=170302",
                StandardJsonContentType
            )
        )
        {
            string body = await query.Content.ReadAsStringAsync();
            query.StatusCode.Should().Be(HttpStatusCode.OK, body);
            JsonNode.Parse(body)!.AsArray().Should().BeEmpty("a refused POST must not store the school");
        }
    }

    /// <summary>
    /// A profile name the catalog does not list still answers 406 for GET and 415 for PUT and POST.
    /// </summary>
    public static async Task It_still_answers_an_unknown_profile_as_not_supported(
        ApiIntegrationHarness harness
    )
    {
        using (HttpResponseMessage get = await GetAsync(harness, SchoolsEndpoint, UnknownReadable))
        {
            await AssertRefusedAsync(get, HttpStatusCode.NotAcceptable, "is not supported by this host");
        }

        using HttpResponseMessage post = await SendAsync(
            harness,
            HttpMethod.Post,
            SchoolsEndpoint,
            School(170303, "Not Created"),
            UnknownWritable
        );
        await AssertRefusedAsync(post, HttpStatusCode.UnsupportedMediaType, "is not supported by this host");
    }

    /// <summary>
    /// A Change Query applies no profile, but its Accept header is checked as on other GETs: a
    /// rejected name answers 406 configured but invalid and an unknown name 406 not supported by
    /// this host, for a client with no profile assigned. A writable header naming a loaded profile
    /// answers 400, as on other GETs. Standard JSON, or a readable header naming a loaded profile,
    /// gets the usual Change Query response. The loaded profile is write-only for School,
    /// so a GET bound to it would answer 405.
    /// </summary>
    public static async Task It_checks_the_profile_named_by_a_change_query_without_applying_it(
        ApiIntegrationHarness harness
    )
    {
        foreach (string path in ChangeQueryPaths)
        {
            using (HttpResponseMessage rejected = await GetAsync(harness, path, RejectedReadable))
            {
                await AssertRefusedAsync(rejected, HttpStatusCode.NotAcceptable, AcceptInvalid);
            }

            using (HttpResponseMessage unknown = await GetAsync(harness, path, UnknownReadable))
            {
                await AssertRefusedAsync(
                    unknown,
                    HttpStatusCode.NotAcceptable,
                    "is not supported by this host"
                );
            }

            using (HttpResponseMessage writable = await GetAsync(harness, path, LoadedWriteOnlyWritable))
            {
                await AssertRefusedAsync(
                    writable,
                    HttpStatusCode.BadRequest,
                    "A profile-based content type that is writable cannot be used with GET requests."
                );
            }

            foreach (string accept in new[] { StandardJsonContentType, LoadedWriteOnlyReadable })
            {
                using HttpResponseMessage served = await GetAsync(harness, path, accept);
                string body = await served.Content.ReadAsStringAsync();
                served.StatusCode.Should().Be(HttpStatusCode.OK, $"{path} with {accept}: {body}");
                JsonNode.Parse(body).Should().BeOfType<JsonArray>(body);
            }
        }
    }

    /// <summary>
    /// DMS checks the first profile a GET's Accept header lists, searching repeated Accept fields
    /// and the comma-separated entries within each in order. This verifies that standard JSON
    /// listed first does not bypass a rejected profile listed after it, whether the two share one
    /// comma-separated Accept field or arrive as repeated Accept values: ordinary GETs and Change
    /// Queries answer 406 configured but invalid.
    /// </summary>
    public static async Task It_checks_a_profile_listed_after_standard_json_in_accept(
        ApiIntegrationHarness harness
    )
    {
        foreach (string path in (string[])[SchoolsEndpoint, .. ChangeQueryPaths])
        {
            using (
                HttpResponseMessage commaSeparated = await GetAsync(
                    harness,
                    path,
                    $"{StandardJsonContentType}, {RejectedReadable}"
                )
            )
            {
                await AssertRefusedAsync(commaSeparated, HttpStatusCode.NotAcceptable, AcceptInvalid);
            }

            using HttpResponseMessage repeated = await GetAsync(
                harness,
                path,
                StandardJsonContentType,
                RejectedReadable
            );
            await AssertRefusedAsync(repeated, HttpStatusCode.NotAcceptable, AcceptInvalid);
        }
    }

    /// <summary>
    /// A profile with quality zero is not acceptable (RFC 9110 §12.4.2), so DMS does not check it:
    /// a GET whose Accept header gives the rejected profile quality zero, after standard JSON, as
    /// a repeated Accept value, or alone, gets the usual response from ordinary GETs and Change
    /// Queries, for a client with no profile assigned.
    /// </summary>
    public static async Task It_ignores_a_rejected_profile_with_quality_zero_in_accept(
        ApiIntegrationHarness harness
    )
    {
        string zeroWeight = $"{RejectedReadable};q=0";
        string[][] accepts =
        [
            [$"{StandardJsonContentType}, {zeroWeight}"],
            [StandardJsonContentType, zeroWeight],
            [zeroWeight],
        ];

        foreach (string path in (string[])[SchoolsEndpoint, .. ChangeQueryPaths])
        {
            foreach (string[] accept in accepts)
            {
                using HttpResponseMessage served = await GetAsync(harness, path, accept);
                string body = await served.Content.ReadAsStringAsync();
                served
                    .StatusCode.Should()
                    .Be(HttpStatusCode.OK, $"{path} with {string.Join(" | ", accept)}: {body}");
                JsonNode.Parse(body).Should().BeOfType<JsonArray>(body);
            }
        }
    }

    /// <summary>
    /// Every resource request from a client assigned the rejected profile answers 406, whatever the
    /// resource or method, including DELETE and Change Queries, which apply no profile. The guard
    /// answers before the resource is looked up, so a DELETE of an id that does not exist is 406, not 404.
    /// An Accept header that gives the rejected profile quality zero does not bypass the guard.
    /// </summary>
    public static async Task It_refuses_every_request_from_a_client_assigned_the_rejected_profile(
        ApiIntegrationHarness harness
    )
    {
        string[] readPaths =
        [
            SchoolsEndpoint,
            "/data/ed-fi/students",
            $"{SchoolsEndpoint}/{Guid.NewGuid()}",
            $"{SchoolsEndpoint}/deletes",
        ];
        foreach (string path in readPaths)
        {
            using (HttpResponseMessage get = await GetAsync(harness, path, StandardJsonContentType))
            {
                await AssertRefusedAsync(get, HttpStatusCode.NotAcceptable, AssignedInvalid);
            }

            using HttpResponseMessage zeroWeight = await GetAsync(
                harness,
                path,
                $"{StandardJsonContentType}, {RejectedReadable};q=0"
            );
            await AssertRefusedAsync(zeroWeight, HttpStatusCode.NotAcceptable, AssignedInvalid);
        }

        using (
            HttpResponseMessage post = await SendAsync(
                harness,
                HttpMethod.Post,
                SchoolsEndpoint,
                School(170304, "Not Created"),
                StandardJsonContentType
            )
        )
        {
            await AssertRefusedAsync(post, HttpStatusCode.NotAcceptable, AssignedInvalid);
        }

        using HttpResponseMessage delete = await harness.HttpClient.DeleteAsync(
            $"{SchoolsEndpoint}/{Guid.NewGuid()}"
        );
        await AssertRefusedAsync(delete, HttpStatusCode.NotAcceptable, AssignedInvalid);
    }

    private static async Task AssertRefusedAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string expectedMessage
    )
    {
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expectedStatus, body);
        JsonObject problem = JsonNode.Parse(body)!.AsObject();
        problem["type"]!.GetValue<string>().Should().Be(InvalidProfileUsageType, body);
        problem["errors"]!
            .AsArray()
            .Select(error => error!.GetValue<string>())
            .Should()
            .ContainSingle(error => error.Contains(expectedMessage), body);
    }

    private static JsonObject School(long schoolId, string name) =>
        new()
        {
            ["schoolId"] = schoolId,
            ["nameOfInstitution"] = name,
            ["educationOrganizationCategories"] = new JsonArray
            {
                new JsonObject
                {
                    ["educationOrganizationCategoryDescriptor"] =
                        "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School",
                },
            },
            ["gradeLevels"] = new JsonArray
            {
                new JsonObject
                {
                    ["gradeLevelDescriptor"] = "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade",
                },
            },
        };

    private static async Task SeedDescriptorsAsync(ApiIntegrationHarness harness)
    {
        (string Type, string Code)[] descriptors =
        [
            ("EducationOrganizationCategoryDescriptor", "School"),
            ("GradeLevelDescriptor", "Ninth grade"),
        ];

        foreach ((string type, string code) in descriptors)
        {
            using HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                $"/data/ed-fi/{char.ToLowerInvariant(type[0])}{type[1..]}s",
                new JsonObject
                {
                    ["namespace"] = $"uri://ed-fi.org/{type}",
                    ["codeValue"] = code,
                    ["shortDescription"] = code,
                },
                StandardJsonContentType
            );
            response
                .StatusCode.Should()
                .BeOneOf(
                    [HttpStatusCode.Created, HttpStatusCode.OK],
                    await response.Content.ReadAsStringAsync()
                );
        }
    }

    private static async Task<string> CreateSchoolAsync(ApiIntegrationHarness harness, JsonObject school)
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            SchoolsEndpoint,
            school,
            StandardJsonContentType
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string path,
        JsonObject payload,
        string contentType
    )
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, contentType),
        };
        return await harness.HttpClient.SendAsync(request);
    }

    /// <summary>Sends a GET with one Accept value for each of <paramref name="accepts"/>.</summary>
    private static async Task<HttpResponseMessage> GetAsync(
        ApiIntegrationHarness harness,
        string path,
        params string[] accepts
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Clear();
        request.Headers.TryAddWithoutValidation("Accept", accepts);
        return await harness.HttpClient.SendAsync(request);
    }
}
