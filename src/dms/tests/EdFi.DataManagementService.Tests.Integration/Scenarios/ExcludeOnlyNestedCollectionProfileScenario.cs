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
/// A collection that an ExcludeOnly rule lists inside a visible collection item is kept only as long
/// as that item is. Runs against Data Standard 5.2 with the Sample extension through
/// <c>Fixtures/Profiles/AuthoritativeDs52Sample/student-favoritebooks-excludes-artmedia.xml</c>: the
/// Student's Sample extension and its favoriteBooks stay visible, and each favorite book's artMedia
/// is excluded.
/// </summary>
internal static class ExcludeOnlyNestedCollectionProfileScenario
{
    private const string StandardJsonContentType = "application/json";
    private const string StudentsEndpoint = "/data/ed-fi/students";

    private const string ExcludesArtMediaWritable =
        "application/vnd.ed-fi.student.student-favoritebooks-excludes-artmedia.writable+json";

    private const string FictionDescriptor = "uri://sample.ed-fi.org/FavoriteBookCategoryDescriptor#Fiction";
    private const string WatercolorDescriptor = "uri://sample.ed-fi.org/ArtMediumDescriptor#Watercolor";

    public static async Task It_keeps_the_excluded_art_media_of_a_matched_favorite_book(
        ApiIntegrationHarness harness
    )
    {
        string location = await CreateSeededStudentAsync(harness, "ENC-801");

        JsonObject update = UpdatedStudent("ENC-801", location);
        update["_ext"] = new JsonObject
        {
            ["sample"] = new JsonObject
            {
                ["favoriteBooks"] = new JsonArray(
                    new JsonObject
                    {
                        ["favoriteBookCategoryDescriptor"] = FictionDescriptor,
                        ["bookTitle"] = "Changed",
                    }
                ),
            },
        };

        JsonObject stored = await PutThroughProfileAndReadBackAsync(harness, location, update);

        JsonObject sample = stored["_ext"]!["sample"]!.AsObject();
        sample.ContainsKey("petPreference").Should().BeFalse("the update omits the visible petPreference");
        JsonArray favoriteBooks = sample["favoriteBooks"]!.AsArray();
        favoriteBooks.Should().HaveCount(1);
        JsonObject favoriteBook = favoriteBooks[0]!.AsObject();
        favoriteBook["favoriteBookCategoryDescriptor"]!.GetValue<string>().Should().Be(FictionDescriptor);
        favoriteBook["bookTitle"]!.GetValue<string>().Should().Be("Changed");
        AssertSeededArtMedia(favoriteBook);
    }

    public static async Task It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_omitted_extension(
        ApiIntegrationHarness harness
    )
    {
        string location = await CreateSeededStudentAsync(harness, "ENC-802");

        JsonObject stored = await PutThroughProfileAndReadBackAsync(
            harness,
            location,
            UpdatedStudent("ENC-802", location)
        );

        stored
            .ContainsKey("_ext")
            .Should()
            .BeFalse(
                "omitting the extension deletes its visible favorite books with their excluded art media, "
                    + "and nothing hidden remains to keep the extension: "
                    + stored
            );
    }

    public static async Task It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_empty_collection(
        ApiIntegrationHarness harness
    )
    {
        string location = await CreateSeededStudentAsync(harness, "ENC-803");

        JsonObject update = UpdatedStudent("ENC-803", location);
        update["_ext"] = new JsonObject
        {
            ["sample"] = new JsonObject
            {
                ["favoriteBooks"] = new JsonArray(),
                ["petPreference"] = new JsonObject { ["minimumWeight"] = 2, ["maximumWeight"] = 20 },
            },
        };

        JsonObject stored = await PutThroughProfileAndReadBackAsync(harness, location, update);

        JsonObject sample = stored["_ext"]!["sample"]!.AsObject();
        sample
            .ContainsKey("favoriteBooks")
            .Should()
            .BeFalse("the favorite book is deleted with its excluded art media: " + stored);
        sample["petPreference"]!["minimumWeight"]!.GetValue<int>().Should().Be(2);
        sample["petPreference"]!["maximumWeight"]!.GetValue<int>().Should().Be(20);
    }

    private static async Task<string> CreateSeededStudentAsync(
        ApiIntegrationHarness harness,
        string studentUniqueId
    )
    {
        await SeedDescriptorsAsync(harness);

        JsonObject student = Student(studentUniqueId, "Original");
        student["_ext"] = new JsonObject
        {
            ["sample"] = new JsonObject
            {
                ["favoriteBooks"] = new JsonArray(
                    new JsonObject
                    {
                        ["favoriteBookCategoryDescriptor"] = FictionDescriptor,
                        ["bookTitle"] = "Original",
                        ["artMedia"] = new JsonArray(
                            new JsonObject
                            {
                                ["artMediumDescriptor"] = WatercolorDescriptor,
                                ["artPieces"] = 3,
                            }
                        ),
                    }
                ),
                ["petPreference"] = new JsonObject { ["minimumWeight"] = 1, ["maximumWeight"] = 10 },
            },
        };

        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            StudentsEndpoint,
            student,
            StandardJsonContentType
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        string location = response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;

        JsonObject seeded = await GetAsync(harness, location);
        AssertSeededArtMedia(seeded["_ext"]!["sample"]!["favoriteBooks"]![0]!.AsObject());
        return location;
    }

    private static async Task<JsonObject> PutThroughProfileAndReadBackAsync(
        ApiIntegrationHarness harness,
        string location,
        JsonObject update
    )
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Put,
            location,
            update,
            ExcludesArtMediaWritable
        );
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());

        JsonObject stored = await GetAsync(harness, location);
        stored["firstName"]!.GetValue<string>().Should().Be("Changed", "the update changes firstName");
        return stored;
    }

    private static void AssertSeededArtMedia(JsonObject favoriteBook)
    {
        JsonArray artMedia = favoriteBook["artMedia"]!.AsArray();
        artMedia.Should().HaveCount(1, "the favorite book keeps its excluded art media: " + favoriteBook);
        artMedia[0]!["artMediumDescriptor"]!.GetValue<string>().Should().Be(WatercolorDescriptor);
        artMedia[0]!["artPieces"]!.GetValue<int>().Should().Be(3);
    }

    private static JsonObject UpdatedStudent(string studentUniqueId, string location)
    {
        JsonObject student = Student(studentUniqueId, "Changed");
        student["id"] = location.Split('/')[^1];
        return student;
    }

    private static JsonObject Student(string studentUniqueId, string firstName) =>
        new()
        {
            ["studentUniqueId"] = studentUniqueId,
            ["birthDate"] = "2010-01-01",
            ["firstName"] = firstName,
            ["lastSurname"] = "Reader",
        };

    private static async Task SeedDescriptorsAsync(ApiIntegrationHarness harness)
    {
        (string Type, string Code)[] descriptors =
        [
            ("FavoriteBookCategoryDescriptor", "Fiction"),
            ("ArtMediumDescriptor", "Watercolor"),
        ];

        foreach ((string type, string code) in descriptors)
        {
            using HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                $"/data/sample/{char.ToLowerInvariant(type[0])}{type[1..]}s",
                new JsonObject
                {
                    ["namespace"] = $"uri://sample.ed-fi.org/{type}",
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

    private static async Task<JsonObject> GetAsync(ApiIntegrationHarness harness, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Clear();
        request.Headers.TryAddWithoutValidation("Accept", StandardJsonContentType);
        using HttpResponseMessage response = await harness.HttpClient.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject();
    }
}
