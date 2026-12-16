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
/// HTTP helpers for profiled-write scenarios that compare the whole stored document, read back without
/// a profile, with one expected document. Each scenario builds that document once, so the PostgreSQL
/// and SQL Server wrappers of a scenario check the same stored state.
/// </summary>
internal static class ProfiledWriteSupport
{
    public const string StandardJsonContentType = "application/json";
    public const string DataPolicyEnforcedType = "urn:ed-fi:api:data-policy-enforced";
    public const string DataValidationFailedType = "urn:ed-fi:api:bad-request:data-validation-failed";

    /// <summary>
    /// The two ways a client updates a stored document: a PUT to its location, and a POST of its
    /// identity to the collection.
    /// </summary>
    public static readonly HttpMethod[] UpdateMethods = [HttpMethod.Put, HttpMethod.Post];

    private static readonly string[] _serverMembers = ["id", "_etag", "_lastModifiedDate"];

    public static string Writable(string resource, string profile) =>
        $"application/vnd.ed-fi.{resource.ToLowerInvariant()}.{profile.ToLowerInvariant()}.writable+json";

    public static string Readable(string resource, string profile) =>
        $"application/vnd.ed-fi.{resource.ToLowerInvariant()}.{profile.ToLowerInvariant()}.readable+json";

    public static async Task<string> CreateAsync(
        ApiIntegrationHarness harness,
        string endpoint,
        JsonObject payload
    )
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            endpoint,
            payload,
            StandardJsonContentType
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;
    }

    /// <summary>
    /// Posts a payload whose resource may already hold it, as seed data shared by several documents.
    /// </summary>
    public static async Task EnsureAsync(ApiIntegrationHarness harness, string endpoint, JsonObject payload)
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            endpoint,
            payload,
            StandardJsonContentType
        );
        response
            .StatusCode.Should()
            .BeOneOf([HttpStatusCode.Created, HttpStatusCode.OK], await response.Content.ReadAsStringAsync());
    }

    public static Task EnsureDescriptorAsync(
        ApiIntegrationHarness harness,
        string projectEndpoint,
        string descriptorNamespace,
        string descriptor,
        string codeValue
    ) =>
        EnsureAsync(
            harness,
            $"/data/{projectEndpoint}/{char.ToLowerInvariant(descriptor[0])}{descriptor[1..]}s",
            new JsonObject
            {
                ["namespace"] = $"{descriptorNamespace}/{descriptor}",
                ["codeValue"] = codeValue,
                ["shortDescription"] = codeValue,
            }
        );

    /// <summary>
    /// Sends an update through the content type given: a PUT to the stored document's location, with
    /// its id, or a POST of the same body to the collection.
    /// </summary>
    public static async Task<(HttpStatusCode Status, string Body)> UpdateAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string endpoint,
        string location,
        JsonObject update,
        string contentType
    )
    {
        JsonObject body = update.DeepClone().AsObject();
        string path = endpoint;
        if (method == HttpMethod.Put)
        {
            body["id"] = location.Split('/')[^1];
            path = location;
        }

        using HttpResponseMessage response = await SendAsync(harness, method, path, body, contentType);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Sends an update that must succeed: 204 for a PUT and 200 for a POST that updates.
    /// </summary>
    public static async Task UpdateExpectingSuccessAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string endpoint,
        string location,
        JsonObject update,
        string contentType
    )
    {
        (HttpStatusCode status, string body) = await UpdateAsync(
            harness,
            method,
            endpoint,
            location,
            update,
            contentType
        );
        status
            .Should()
            .Be(method == HttpMethod.Put ? HttpStatusCode.NoContent : HttpStatusCode.OK, $"{method}: {body}");
    }

    /// <summary>
    /// Sends an update that must be refused with the problem type given.
    /// </summary>
    public static async Task UpdateExpectingProblemAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string endpoint,
        string location,
        JsonObject update,
        string contentType,
        HttpStatusCode expectedStatus,
        string expectedType
    )
    {
        (HttpStatusCode status, string body) = await UpdateAsync(
            harness,
            method,
            endpoint,
            location,
            update,
            contentType
        );
        status.Should().Be(expectedStatus, $"{method}: {body}");
        JsonNode.Parse(body)!["type"]!.GetValue<string>().Should().Be(expectedType, $"{method}: {body}");
    }

    public static async Task<HttpResponseMessage> SendAsync(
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

    public static async Task<JsonObject> GetAsync(
        ApiIntegrationHarness harness,
        string path,
        string accept = StandardJsonContentType
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Clear();
        request.Headers.TryAddWithoutValidation("Accept", accept);
        using HttpResponseMessage response = await harness.HttpClient.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {path} as {accept}: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }

    /// <summary>
    /// Reads the document without a profile and requires it to equal <paramref name="expected"/>, apart
    /// from its id, etag, last-modified date and reference links. With <paramref name="sortArrays"/>,
    /// the items of every array are compared in sorted order, for a collection whose hidden stored rows
    /// and new rows have no order the contract fixes.
    /// </summary>
    public static async Task AssertStoredAsync(
        ApiIntegrationHarness harness,
        string location,
        JsonObject expected,
        string because,
        bool sortArrays = false
    )
    {
        JsonObject stored = Normalized(await GetAsync(harness, location), sortArrays);
        JsonObject wanted = Normalized(expected, sortArrays);
        JsonNode
            .DeepEquals(stored, wanted)
            .Should()
            .BeTrue(
                "{0}.{1}expected: {2}{1}stored:   {3}",
                because,
                Environment.NewLine,
                wanted.ToJsonString(),
                stored.ToJsonString()
            );
    }

    /// <summary>
    /// Reads the document through the profile's readable content type, which proves the profile loads,
    /// and returns it.
    /// </summary>
    public static Task<JsonObject> GetThroughProfileAsync(
        ApiIntegrationHarness harness,
        string location,
        string readableContentType
    ) => GetAsync(harness, location, readableContentType);

    private static JsonObject Normalized(JsonObject document, bool sortArrays)
    {
        JsonObject copy = document.DeepClone().AsObject();
        foreach (string member in _serverMembers)
        {
            copy.Remove(member);
        }
        RemoveLinks(copy);
        return sortArrays ? (JsonObject)SortArrays(copy) : copy;
    }

    private static JsonNode SortArrays(JsonNode node) =>
        node switch
        {
            JsonObject obj => new JsonObject(
                obj.Select(member =>
                    KeyValuePair.Create(
                        member.Key,
                        member.Value is null ? null : SortArrays(member.Value.DeepClone())
                    )
                )
            ),
            JsonArray array => new JsonArray([
                .. array
                    .Select(item => item is null ? null : SortArrays(item.DeepClone()))
                    .OrderBy(item => item?.ToJsonString(), StringComparer.Ordinal),
            ]),
            _ => node.DeepClone(),
        };

    private static void RemoveLinks(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["link"] is JsonObject)
                {
                    obj.Remove("link");
                }
                foreach (KeyValuePair<string, JsonNode?> member in obj)
                {
                    RemoveLinks(member.Value);
                }
                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    RemoveLinks(item);
                }
                break;
        }
    }
}
