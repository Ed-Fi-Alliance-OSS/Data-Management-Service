// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Interface;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

internal static class BodyValidationScenario
{
    public static async Task It_returns_the_same_write_body_errors_through_core_and_http(
        ApiIntegrationHarness harness
    )
    {
        var api = harness.Services.GetRequiredService<IApiService>();
        foreach (
            string collection in new[] { "/ed-fi/profileRootOnlyMergeItems", "/ed-fi/schoolTypeDescriptors" }
        )
        {
            var post = CreateRequest(harness.HttpClient, collection);
            await VerifyAsync(
                harness.HttpClient,
                HttpMethod.Post,
                "/data" + post.Path,
                post,
                api.Upsert,
                "application/json"
            );

            var put = post with { Path = collection + "/7f28b44b-720a-46ca-a52a-88353b91af9d" };
            await VerifyAsync(
                harness.HttpClient,
                HttpMethod.Put,
                "/data" + put.Path,
                put,
                api.UpdateById,
                "application/json"
            );
        }
    }

    public static FrontendRequest CreateRequest(HttpClient client, string path) =>
        new(
            Path: path,
            Body: null,
            Form: null,
            Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = client.DefaultRequestHeaders.Authorization!.ToString(),
                ["Content-Type"] = "application/json",
            },
            QueryParameters: [],
            TraceId: new TraceId("body-validation"),
            RouteQualifiers: []
        );

    public static async Task VerifyAsync(
        HttpClient client,
        HttpMethod method,
        string httpPath,
        FrontendRequest request,
        Func<FrontendRequest, CancellationToken, Task<IFrontendResponse>> sendToCore,
        string expectedMediaType
    )
    {
        const string duplicate = """{"FirstName":"Ana","FirstName":"Lee"}""";
        using var endpoint = new AssertionScope($"{method} {httpPath}");
        var empty = await RejectAsync("null");
        empty["errors"]!
            .AsArray()
            .Select(e => e!.GetValue<string>())
            .Should()
            .Equal("A non-empty request body is required.");
        empty["validationErrors"]!.AsObject().Should().BeEmpty();

        var repeated = (await RejectAsync(duplicate))["validationErrors"]!.AsObject();
        repeated.Select(e => e.Key).Should().Equal("$.FirstName");
        repeated["$.FirstName"]!
            .AsArray()
            .Select(e => e!.GetValue<string>())
            .Should()
            .Equal("An item with the same key has already been added.");

        var malformed = (await RejectAsync(duplicate + "!"))["validationErrors"]!.AsObject();
        malformed.Select(e => e.Key).Should().Equal("$.");
        malformed["$."]!
            .AsArray()
            .Single()!
            .GetValue<string>()
            .Should()
            .StartWith("'!' is invalid after a single JSON value");

        async Task<JsonNode> RejectAsync(string json)
        {
            using var assertions = new AssertionScope(json);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using var stream = new MemoryStream(bytes, writable: false);
            var direct = await sendToCore(request with { BodyStream = stream }, CancellationToken.None);

            using var message = new HttpRequestMessage(method, httpPath)
            {
                Content = new ByteArrayContent(bytes),
            };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.SendAsync(message);
            string responseText = await response.Content.ReadAsStringAsync();

            direct.StatusCode.Should().Be(400);
            direct.ContentType.Should().Be(expectedMediaType);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, responseText);
            (response.Content.Headers.ContentType?.MediaType).Should().Be(expectedMediaType);

            JsonNode httpBody = JsonNode.Parse(responseText)!;
            foreach (string field in new[] { "errors", "validationErrors" })
            {
                JsonNode.DeepEquals(httpBody[field], direct.Body![field]).Should().BeTrue(responseText);
            }
            return httpBody;
        }
    }
}
