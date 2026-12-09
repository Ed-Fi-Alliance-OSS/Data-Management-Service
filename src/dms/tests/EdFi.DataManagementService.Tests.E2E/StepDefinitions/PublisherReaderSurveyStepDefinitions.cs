// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Tests.E2E.Authorization;
using FluentAssertions;
using Reqnroll;

namespace EdFi.DataManagementService.Tests.E2E.StepDefinitions;

/// <summary>
/// One survey-domain row the fixture writer created: the route it lives on, the identity DMS assigned to it,
/// the payload that was stored, a valid payload for an identity that does not exist yet (the POST
/// candidate) and a payload that is a valid update of the stored row.
/// </summary>
internal sealed record PublisherSurveyFixture(
    string Endpoint,
    string Id,
    JsonObject StoredPayload,
    JsonObject CreateCandidatePayload,
    JsonObject UpdatePayload
);

/// <summary>
/// DMS-1677: the shipped <c>EdFiAPIPublisherReader</c> claim set reads the survey domain through real CMS
/// claims and a real DMS. Every fixture row is written through the API by the shipped writer claim sets;
/// nothing is inserted into a database and the Reader claim set is never imported or redefined.
/// </summary>
public partial class StepDefinitions
{
    private const string PublisherReaderClaimSet = "EdFiAPIPublisherReader";
    private const string PublisherAllowedNamespace = "uri://ed-fi.org/DMS1677/Allowed";
    private const string PublisherDeniedNamespace = "uri://ns2.org/DMS1677/Denied";
    private const string PublisherEducationOrganizationId = "167700001";
    private const string PublisherPersonId = "DMS1677Person";
    private const string PublisherCreatePersonId = "DMS1677CreatePerson";
    private const string PublisherEvaluationDate = "2024-05-14T12:00:00Z";

    private static readonly string[] _publisherDeleteOrder =
    [
        "surveySectionAggregateResponses",
        "surveySectionResponsePersonTargetAssociations",
        "surveyResponsePersonTargetAssociations",
        "surveyQuestionResponses",
        "surveySectionResponses",
        "surveyResponses",
        "surveyQuestions",
        "surveySections",
        "surveys",
    ];

    private readonly Dictionary<string, string> _publisherSurveyTokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<PublisherSurveyFixture>> _publisherSurveyFixtures = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, string> _publisherSurveyAuxiliaryIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _publisherDeletedIds = new(StringComparer.Ordinal);
    private JsonNode? _publisherReaderMetadata;
    private long _publisherChangeVersionFloor;
    private long _publisherChangeVersionCeiling;

    [Given("the DMS 1677 survey writers and the shipped Publisher Reader are provisioned")]
    public async Task GivenThePublisherSurveyClientsAreProvisioned()
    {
        // The shipped claim sets only: SeedLoader writes the school year, EdFiSandbox writes the rest of
        // the graph in both namespaces, and EdFiAPIPublisherReader is only ever used as shipped.
        _publisherSurveyTokens["seed"] = await ProvisionPublisherClientAsync(
            "uri://ed-fi.org,uri://ns2.org",
            PublisherEducationOrganizationId,
            "SeedLoader"
        );
        _publisherSurveyTokens["writer"] = await ProvisionPublisherClientAsync(
            "uri://ed-fi.org,uri://ns2.org",
            PublisherEducationOrganizationId,
            "EdFiSandbox"
        );
        _publisherSurveyTokens["reader"] = await ProvisionPublisherClientAsync(
            "uri://ed-fi.org",
            string.Empty,
            PublisherReaderClaimSet
        );
    }

    private async Task<string> ProvisionPublisherClientAsync(
        string namespacePrefixes,
        string educationOrganizationIds,
        string claimSetName
    )
    {
        await ProvisionAuthorizationContext(namespacePrefixes, educationOrganizationIds, claimSetName);
        return await AuthorizationDataProvider.GetToken();
    }

    [Given("the DMS 1677 survey change version floor is captured")]
    public async Task GivenThePublisherSurveyFloorIsCaptured()
    {
        // Captured before either graph is created; the window floor is the previous maximum plus one.
        _publisherChangeVersionFloor = await ReadNewestChangeVersionAsync() + 1;
    }

    [Given("the DMS 1677 survey graph for standard {string} exists in the allowed and denied namespaces")]
    public async Task GivenThePublisherSurveyGraphExists(string standardVersion)
    {
        await SeedPublisherSurveyPrerequisitesAsync(standardVersion);

        _publisherSurveyFixtures[PublisherAllowedNamespace] = await SeedPublisherSurveyGraphAsync(
            standardVersion,
            PublisherAllowedNamespace
        );
        _publisherSurveyFixtures[PublisherDeniedNamespace] = await SeedPublisherSurveyGraphAsync(
            standardVersion,
            PublisherDeniedNamespace
        );

        _publisherChangeVersionCeiling = await ReadNewestChangeVersionAsync();
    }

    [When("the shipped Publisher Reader claim set metadata is read and DMS reloads its claim sets")]
    public async Task WhenThePublisherMetadataIsReadAndClaimSetsReloaded()
    {
        string administratorToken = await SystemAdministrator.GetToken();
        var (status, body) = await AuthorizationDataProvider.SendToConfigurationService(
            HttpMethod.Get,
            $"v3/authorizationMetadata?claimSetName={PublisherReaderClaimSet}",
            string.Empty,
            administratorToken
        );
        status.Should().Be(HttpStatusCode.OK, body);
        _publisherReaderMetadata = JsonNode.Parse(body);

        await ReloadPublisherSurveyClaimsetsAsync(administratorToken);
    }

    private async Task ReloadPublisherSurveyClaimsetsAsync(string? administratorToken = null)
    {
        administratorToken ??= await SystemAdministrator.GetToken();
        using HttpRequestMessage reload = new(HttpMethod.Post, "management/reload-claimsets")
        {
            Content = new StringContent("{}"),
        };
        reload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", administratorToken);
        using HttpResponseMessage reloaded = await _projectionDmsClient.SendAsync(reload);
        string body = await reloaded.Content.ReadAsStringAsync();
        reloaded.StatusCode.Should().Be(HttpStatusCode.OK, $"DMS must reload its claim sets: {body}");
    }

    [Then("the metadata grants claim {string} only Read and ReadChanges, each NamespaceBased")]
    public void ThenTheMetadataGrantsOnlyReadAndReadChanges(string claimName)
    {
        _publisherReaderMetadata.Should().NotBeNull("the metadata is read first");
        JsonArray claimSets = _publisherReaderMetadata!.AsArray();
        claimSets.Should().ContainSingle();
        JsonObject claimSet = claimSets[0]!.AsObject();
        claimSet["claimSetName"]!.GetValue<string>().Should().Be(PublisherReaderClaimSet);

        JsonObject[] claims =
        [
            .. claimSet["claims"]!
                .AsArray()
                .Select(claim => claim!.AsObject())
                .Where(claim => claim["name"]!.GetValue<string>() == claimName),
        ];
        claims.Should().ContainSingle($"claim {claimName} is granted to the Reader exactly once");
        int authorizationId = claims[0]["authorizationId"]!.GetValue<int>();

        JsonObject authorization = claimSet["authorizations"]!
            .AsArray()
            .Select(node => node!.AsObject())
            .Single(node => node["id"]!.GetValue<int>() == authorizationId);
        JsonObject[] actions = [.. authorization["actions"]!.AsArray().Select(node => node!.AsObject())];

        actions
            .Select(action => action["name"]!.GetValue<string>())
            .Should()
            .BeEquivalentTo(["Read", "ReadChanges"], claimName);
        foreach (JsonObject action in actions)
        {
            action["authorizationStrategies"]!
                .AsArray()
                .Select(strategy => strategy!["name"]!.GetValue<string>())
                .Should()
                .Equal(["NamespaceBased"], $"{claimName} {action["name"]}");
        }
    }

    [Then("the Reader collection of {string} contains the allowed row and excludes the denied row")]
    public async Task ThenTheReaderCollectionFiltersByNamespace(string route)
    {
        PublisherSurveyFixture allowed = PublisherFixture(PublisherAllowedNamespace, route);
        PublisherSurveyFixture denied = PublisherFixture(PublisherDeniedNamespace, route);

        var (status, body, _) = await PublisherSendAsync(HttpMethod.Get, $"data/{route}?limit=500", "reader");
        status.Should().Be(HttpStatusCode.OK, body);
        string[] ids = [.. JsonNode.Parse(body)!.AsArray().Select(item => item!["id"]!.GetValue<string>())];

        ids.Should().Contain(allowed.Id, $"the Reader reads {route} in the authorized namespace");
        ids.Should().NotContain(denied.Id, $"the Reader does not read {route} in the excluded namespace");
    }

    [Then("the Reader reads the allowed row of {string} by id with 200")]
    public async Task ThenTheReaderReadsTheAllowedRowById(string route)
    {
        PublisherSurveyFixture allowed = PublisherFixture(PublisherAllowedNamespace, route);

        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Get,
            $"data/{route}/{allowed.Id}",
            "reader"
        );

        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.Parse(body)!["id"]!.GetValue<string>().Should().Be(allowed.Id);
    }

    [Then("the Reader reading the denied row of {string} by id gets 403")]
    public async Task ThenTheReaderIsDeniedTheExcludedRowById(string route)
    {
        PublisherSurveyFixture denied = PublisherFixture(PublisherDeniedNamespace, route);

        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Get,
            $"data/{route}/{denied.Id}",
            "reader"
        );

        status.Should().Be(HttpStatusCode.Forbidden, body);
    }

    [Then("the Reader change window of {string} contains the allowed row and excludes the denied row")]
    public async Task ThenTheReaderChangeWindowFiltersByNamespace(string route)
    {
        PublisherSurveyFixture allowed = PublisherFixture(PublisherAllowedNamespace, route);
        PublisherSurveyFixture denied = PublisherFixture(PublisherDeniedNamespace, route);

        _publisherChangeVersionCeiling.Should().BeGreaterThanOrEqualTo(_publisherChangeVersionFloor);
        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Get,
            $"data/{route}?minChangeVersion={_publisherChangeVersionFloor}&maxChangeVersion={_publisherChangeVersionCeiling}&limit=500",
            "reader"
        );

        status.Should().Be(HttpStatusCode.OK, body);
        string[] ids = [.. JsonNode.Parse(body)!.AsArray().Select(item => item!["id"]!.GetValue<string>())];
        ids.Should().Contain(allowed.Id);
        ids.Should().NotContain(denied.Id);
    }

    [Then("the Reader cannot POST a valid new {string} row and the writer sees no such row")]
    public async Task ThenTheReaderCannotPost(string route)
    {
        PublisherSurveyFixture allowed = PublisherFixture(PublisherAllowedNamespace, route);

        string[] before = await WriterCollectionAsync(route);
        before
            .Should()
            .NotContain(
                row => IsSubset(allowed.CreateCandidatePayload, JsonNode.Parse(row)!),
                "the candidate must be absent before the denied POST"
            );

        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Post,
            $"data/{route}",
            "reader",
            allowed.CreateCandidatePayload
        );

        status.Should().Be(HttpStatusCode.Forbidden, body);
        string[] after = await WriterCollectionAsync(route);
        after.Should().HaveCount(before.Length, "the denied POST creates nothing");
        after.Should().NotContain(row => IsSubset(allowed.CreateCandidatePayload, JsonNode.Parse(row)!));
    }

    [Then("the Reader cannot PUT a valid update of the {string} row and the writer state is unchanged")]
    public async Task ThenTheReaderCannotPut(string route)
    {
        PublisherSurveyFixture allowed = PublisherFixture(PublisherAllowedNamespace, route);
        string before = await WriterRowAsync(route, allowed.Id);

        JsonObject update = (JsonObject)allowed.UpdatePayload.DeepClone();
        update["id"] = allowed.Id;
        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Put,
            $"data/{route}/{allowed.Id}",
            "reader",
            update
        );

        status.Should().Be(HttpStatusCode.Forbidden, body);
        (await WriterRowAsync(route, allowed.Id)).Should().Be(before, "the denied PUT changes nothing");
    }

    [Then("the Reader cannot DELETE the {string} row and the writer can still read it")]
    public async Task ThenTheReaderCannotDelete(string route)
    {
        PublisherSurveyFixture allowed = PublisherFixture(PublisherAllowedNamespace, route);
        string before = await WriterRowAsync(route, allowed.Id);

        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Delete,
            $"data/{route}/{allowed.Id}",
            "reader"
        );

        status.Should().Be(HttpStatusCode.Forbidden, body);
        (await WriterRowAsync(route, allowed.Id)).Should().Be(before, "the denied DELETE removes nothing");
    }

    [When("the writer deletes every survey row of both namespaces in dependency order")]
    public async Task WhenTheWriterDeletesEverySurveyRow()
    {
        _publisherChangeVersionFloor = await ReadNewestChangeVersionAsync() + 1;
        _publisherDeletedIds.Clear();

        foreach (string suffix in _publisherDeleteOrder)
        {
            foreach (string ns in new[] { PublisherAllowedNamespace, PublisherDeniedNamespace })
            {
                PublisherSurveyFixture? principal = _publisherSurveyFixtures[ns]
                    .SingleOrDefault(fixture =>
                        fixture.Endpoint.EndsWith("/" + suffix, StringComparison.Ordinal)
                    );
                if (principal is null)
                {
                    continue;
                }

                List<string> ids = [principal.Id];
                ids.AddRange(
                    _publisherSurveyAuxiliaryIds
                        .Where(pair =>
                            pair.Key.StartsWith($"{ns}|{principal.Endpoint}|", StringComparison.Ordinal)
                        )
                        .Select(pair => pair.Value)
                );

                foreach (string id in ids)
                {
                    var (status, body, _) = await PublisherSendAsync(
                        HttpMethod.Delete,
                        $"data/{principal.Endpoint}/{id}",
                        "writer"
                    );
                    status.Should().Be(HttpStatusCode.NoContent, $"{principal.Endpoint}/{id}: {body}");

                    if (
                        !_publisherDeletedIds.TryGetValue(
                            $"{ns}|{principal.Endpoint}",
                            out HashSet<string>? set
                        )
                    )
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        _publisherDeletedIds[$"{ns}|{principal.Endpoint}"] = set;
                    }

                    set.Add(id);
                }
            }
        }

        _publisherChangeVersionCeiling = await ReadNewestChangeVersionAsync();
    }

    [Then("the Reader deletes window of {string} lists exactly the allowed deleted rows")]
    public async Task ThenTheReaderDeletesWindowListsTheAllowedRows(string route)
    {
        HashSet<string> expected = _publisherDeletedIds[$"{PublisherAllowedNamespace}|{route}"];
        HashSet<string> excluded = _publisherDeletedIds[$"{PublisherDeniedNamespace}|{route}"];

        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Get,
            $"data/{route}/deletes?minChangeVersion={_publisherChangeVersionFloor}&maxChangeVersion={_publisherChangeVersionCeiling}&limit=500",
            "reader"
        );

        status.Should().Be(HttpStatusCode.OK, body);
        JsonObject[] rows = [.. JsonNode.Parse(body)!.AsArray().Select(row => row!.AsObject())];
        rows.Select(row => row["id"]!.GetValue<string>())
            .Should()
            .BeEquivalentTo(expected, $"{route} deletes of the authorized namespace, and only those");
        rows.Select(row => row["id"]!.GetValue<string>()).Should().NotIntersectWith(excluded);
        rows.Select(row => row["changeVersion"]!.GetValue<long>())
            .Should()
            .OnlyContain(version =>
                version >= _publisherChangeVersionFloor && version <= _publisherChangeVersionCeiling
            );
    }

    [Then("the Reader keyChanges window of {string} responds 200 and is empty")]
    public async Task ThenTheReaderKeyChangesWindowIsEmpty(string route)
    {
        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Get,
            $"data/{route}/keyChanges?minChangeVersion={_publisherChangeVersionFloor}&maxChangeVersion={_publisherChangeVersionCeiling}&limit=500",
            "reader"
        );

        status.Should().Be(HttpStatusCode.OK, body);
        JsonNode.Parse(body)!.AsArray().Should().BeEmpty("the survey identities are immutable");
    }

    // --- helpers -----------------------------------------------------------------------------------------

    private PublisherSurveyFixture PublisherFixture(string namespaceValue, string route) =>
        _publisherSurveyFixtures[namespaceValue]
            .Single(fixture => fixture.Endpoint.Equals(route, StringComparison.Ordinal));

    private async Task<(HttpStatusCode Status, string Body, Uri? Location)> PublisherSendAsync(
        HttpMethod method,
        string path,
        string tokenName,
        JsonNode? body = null
    )
    {
        using HttpRequestMessage request = new(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            _publisherSurveyTokens[tokenName]
        );
        using HttpResponseMessage response = await _projectionDmsClient.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.Location);
    }

    private async Task<long> ReadNewestChangeVersionAsync()
    {
        var (status, body, _) = await PublisherSendAsync(
            HttpMethod.Get,
            "changeQueries/v1/availableChangeVersions",
            "writer"
        );
        status.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["newestChangeVersion"]!.GetValue<long>();
    }

    private async Task<string[]> WriterCollectionAsync(string route)
    {
        var (status, body, _) = await PublisherSendAsync(HttpMethod.Get, $"data/{route}?limit=500", "writer");
        status.Should().Be(HttpStatusCode.OK, body);
        return [.. JsonNode.Parse(body)!.AsArray().Select(row => row!.ToJsonString())];
    }

    private async Task<string> WriterRowAsync(string route, string id)
    {
        var (status, body, _) = await PublisherSendAsync(HttpMethod.Get, $"data/{route}/{id}", "writer");
        status.Should().Be(HttpStatusCode.OK, $"the writer reads {route}/{id}: {body}");
        return JsonNode.Parse(body)!.ToJsonString();
    }

    private static bool IsSubset(JsonNode candidate, JsonNode actual)
    {
        switch (candidate)
        {
            case JsonObject candidateObject when actual is JsonObject actualObject:
                return candidateObject.All(property =>
                    actualObject.TryGetPropertyValue(property.Key, out JsonNode? value)
                    && value is not null
                    && property.Value is not null
                    && IsSubset(property.Value, value)
                );
            case JsonArray candidateArray when actual is JsonArray actualArray:
                return candidateArray.All(item => actualArray.Any(other => IsSubset(item!, other!)));
            case JsonValue when actual is JsonValue:
                return candidate.ToJsonString() == actual.ToJsonString();
            default:
                return false;
        }
    }

    private async Task<string> PublisherCreateAsync(
        string route,
        JsonNode payload,
        string tokenName = "writer",
        bool allowExisting = false
    )
    {
        var (status, body, location) = await PublisherSendAsync(
            HttpMethod.Post,
            $"data/{route}",
            tokenName,
            payload
        );
        if (allowExisting)
        {
            status.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], $"{route}: {body}");
        }
        else
        {
            status.Should().Be(HttpStatusCode.Created, $"{route}: {body}");
        }

        return location?.Segments[^1].TrimEnd('/') ?? string.Empty;
    }

    private async Task SeedPublisherSurveyPrerequisitesAsync(string standardVersion)
    {
        // Shared, namespace-independent rows. Descriptor values are <namespace>#<code>.
        (string Endpoint, string Name, string Code)[] descriptors =
        [
            ("ed-fi/questionFormDescriptors", "QuestionFormDescriptor", "Fixture"),
            ("ed-fi/sourceSystemDescriptors", "SourceSystemDescriptor", "Fixture"),
            ("ed-fi/termDescriptors", "TermDescriptor", "Fixture"),
            ("ed-fi/evaluationPeriodDescriptors", "EvaluationPeriodDescriptor", "Fixture"),
            ("ed-fi/performanceEvaluationTypeDescriptors", "PerformanceEvaluationTypeDescriptor", "Fixture"),
            (
                "ed-fi/localEducationAgencyCategoryDescriptors",
                "LocalEducationAgencyCategoryDescriptor",
                "Fixture"
            ),
            (
                "ed-fi/educationOrganizationCategoryDescriptors",
                "EducationOrganizationCategoryDescriptor",
                "Local Education Agency"
            ),
        ];
        // The DS 6.1 evaluation chain (and its descriptors) does not exist in DS 5.2.
        string[] evaluationChainDescriptors =
        [
            "EvaluationPeriodDescriptor",
            "PerformanceEvaluationTypeDescriptor",
            "LocalEducationAgencyCategoryDescriptor",
            "EducationOrganizationCategoryDescriptor",
        ];
        foreach (var (endpoint, name, code) in descriptors)
        {
            if (standardVersion != "6.1" && evaluationChainDescriptors.Contains(name))
            {
                continue;
            }

            await PublisherCreateAsync(
                endpoint,
                new JsonObject
                {
                    ["namespace"] = $"uri://ed-fi.org/DMS1677/{name}",
                    ["codeValue"] = code,
                    ["shortDescription"] = code,
                    ["description"] = code,
                },
                allowExisting: true
            );
        }

        await PublisherCreateAsync(
            "ed-fi/schoolYearTypes",
            new JsonObject
            {
                ["schoolYear"] = 2024,
                ["currentSchoolYear"] = false,
                ["schoolYearDescription"] = "2024",
            },
            "seed",
            allowExisting: true
        );

        foreach (string personId in new[] { PublisherPersonId, PublisherCreatePersonId })
        {
            await PublisherCreateAsync(
                "ed-fi/people",
                new JsonObject
                {
                    ["personId"] = personId,
                    ["sourceSystemDescriptor"] = Descriptor("SourceSystemDescriptor"),
                },
                allowExisting: true
            );
        }

        if (standardVersion == "6.1")
        {
            await SeedPublisherEvaluationChainAsync();
        }
    }

    private static string Descriptor(string name) =>
        $"uri://ed-fi.org/DMS1677/{name}#{(name == "EducationOrganizationCategoryDescriptor" ? "Local Education Agency" : "Fixture")}";

    private static JsonObject PerformanceEvaluationKey() =>
        new()
        {
            ["educationOrganizationId"] = long.Parse(PublisherEducationOrganizationId),
            ["evaluationPeriodDescriptor"] = Descriptor("EvaluationPeriodDescriptor"),
            ["performanceEvaluationTitle"] = "DMS1677 Performance",
            ["performanceEvaluationTypeDescriptor"] = Descriptor("PerformanceEvaluationTypeDescriptor"),
            ["schoolYear"] = 2024,
            ["termDescriptor"] = Descriptor("TermDescriptor"),
        };

    private static JsonObject WithProperties(JsonObject source, params (string Name, JsonNode Value)[] extra)
    {
        JsonObject result = (JsonObject)source.DeepClone();
        foreach (var (name, value) in extra)
        {
            result[name] = value;
        }

        return result;
    }

    private static JsonObject PersonKey(JsonObject source) =>
        WithProperties(
            source,
            ("personId", PublisherPersonId),
            ("sourceSystemDescriptor", Descriptor("SourceSystemDescriptor"))
        );

    private static JsonObject EvaluationKey() =>
        WithProperties(PerformanceEvaluationKey(), ("evaluationTitle", "DMS1677 Evaluation"));

    private static JsonObject ObjectiveKey() =>
        WithProperties(EvaluationKey(), ("evaluationObjectiveTitle", "DMS1677 Objective"));

    private static JsonObject ElementKey() =>
        WithProperties(ObjectiveKey(), ("evaluationElementTitle", "DMS1677 Element"));

    private static JsonObject Dated(JsonObject source) =>
        WithProperties(PersonKey(source), ("evaluationDate", PublisherEvaluationDate));

    private async Task SeedPublisherEvaluationChainAsync()
    {
        await PublisherCreateAsync(
            "ed-fi/localEducationAgencies",
            new JsonObject
            {
                ["localEducationAgencyId"] = long.Parse(PublisherEducationOrganizationId),
                ["localEducationAgencyCategoryDescriptor"] = Descriptor(
                    "LocalEducationAgencyCategoryDescriptor"
                ),
                ["nameOfInstitution"] = "DMS1677 LEA",
                ["categories"] = new JsonArray(
                    new JsonObject
                    {
                        ["educationOrganizationCategoryDescriptor"] = Descriptor(
                            "EducationOrganizationCategoryDescriptor"
                        ),
                    }
                ),
            },
            allowExisting: true
        );

        await PublisherCreateAsync(
            "ed-fi/performanceEvaluations",
            new JsonObject
            {
                ["performanceEvaluationTitle"] = "DMS1677 Performance",
                ["termDescriptor"] = Descriptor("TermDescriptor"),
                ["performanceEvaluationTypeDescriptor"] = Descriptor("PerformanceEvaluationTypeDescriptor"),
                ["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2024 },
                ["evaluationPeriodDescriptor"] = Descriptor("EvaluationPeriodDescriptor"),
                ["educationOrganizationReference"] = new JsonObject
                {
                    ["educationOrganizationId"] = long.Parse(PublisherEducationOrganizationId),
                },
            },
            allowExisting: true
        );

        await PublisherCreateAsync(
            "ed-fi/performanceEvaluationRatings",
            new JsonObject
            {
                ["personReference"] = PersonKey(new JsonObject()),
                ["performanceEvaluationReference"] = PerformanceEvaluationKey(),
                ["actualDate"] = "2024-05-14",
            },
            allowExisting: true
        );
        await PublisherCreateAsync(
            "ed-fi/evaluations",
            new JsonObject
            {
                ["performanceEvaluationReference"] = PerformanceEvaluationKey(),
                ["evaluationTitle"] = "DMS1677 Evaluation",
            },
            allowExisting: true
        );
        await PublisherCreateAsync(
            "ed-fi/evaluationObjectives",
            new JsonObject
            {
                ["evaluationReference"] = EvaluationKey(),
                ["evaluationObjectiveTitle"] = "DMS1677 Objective",
            },
            allowExisting: true
        );
        await PublisherCreateAsync(
            "ed-fi/evaluationElements",
            new JsonObject
            {
                ["evaluationObjectiveReference"] = ObjectiveKey(),
                ["evaluationElementTitle"] = "DMS1677 Element",
            },
            allowExisting: true
        );
        await PublisherCreateAsync(
            "ed-fi/evaluationRatings",
            new JsonObject
            {
                ["performanceEvaluationRatingReference"] = PersonKey(PerformanceEvaluationKey()),
                ["evaluationReference"] = EvaluationKey(),
                ["evaluationDate"] = PublisherEvaluationDate,
            },
            allowExisting: true
        );
        await PublisherCreateAsync(
            "ed-fi/evaluationObjectiveRatings",
            new JsonObject
            {
                ["evaluationRatingReference"] = Dated(EvaluationKey()),
                ["evaluationObjectiveReference"] = ObjectiveKey(),
            },
            allowExisting: true
        );
        await PublisherCreateAsync(
            "ed-fi/evaluationElementRatings",
            new JsonObject
            {
                ["evaluationObjectiveRatingReference"] = Dated(ObjectiveKey()),
                ["evaluationElementReference"] = ElementKey(),
            },
            allowExisting: true
        );
    }

    /// <summary>
    /// Creates the survey graph of one namespace through the writer and returns the principal fixtures: nine
    /// for DS 6.1, eight for DS 5.2 (whose two person-target associations live on the <c>tpdm</c> route and
    /// which has no aggregate response). Q-create and Section-create are recorded in
    /// <see cref="_publisherSurveyAuxiliaryIds"/> under <c>namespace|endpoint|logicalIdentity</c>.
    /// </summary>
    private async Task<IReadOnlyList<PublisherSurveyFixture>> SeedPublisherSurveyGraphAsync(
        string standardVersion,
        string namespaceValue
    )
    {
        bool isDs61 = standardVersion == "6.1";
        string associationProject = isDs61 ? "ed-fi" : "tpdm";
        List<PublisherSurveyFixture> fixtures = [];

        JsonObject SurveyReference() =>
            new() { ["namespace"] = namespaceValue, ["surveyIdentifier"] = "DMS1677-Survey" };
        JsonObject QuestionReference(string code) =>
            new()
            {
                ["questionCode"] = code,
                ["namespace"] = namespaceValue,
                ["surveyIdentifier"] = "DMS1677-Survey",
            };
        JsonObject SectionReference(string title) =>
            new()
            {
                ["namespace"] = namespaceValue,
                ["surveyIdentifier"] = "DMS1677-Survey",
                ["surveySectionTitle"] = title,
            };
        JsonObject ResponseReference() =>
            new()
            {
                ["namespace"] = namespaceValue,
                ["surveyIdentifier"] = "DMS1677-Survey",
                ["surveyResponseIdentifier"] = "R1",
            };
        JsonObject SectionResponseReference(string title) =>
            new()
            {
                ["surveyResponseIdentifier"] = "R1",
                ["namespace"] = namespaceValue,
                ["surveyIdentifier"] = "DMS1677-Survey",
                ["surveySectionTitle"] = title,
            };
        JsonObject Person(string personId) =>
            new()
            {
                ["personId"] = personId,
                ["sourceSystemDescriptor"] = Descriptor("SourceSystemDescriptor"),
            };

        async Task<PublisherSurveyFixture> AddAsync(
            string route,
            JsonObject stored,
            JsonObject candidate,
            JsonObject update
        )
        {
            string id = await PublisherCreateAsync(route, stored);
            id.Should().NotBeNullOrEmpty($"{route} returns the identity of the row it created");
            var (status, body, _) = await PublisherSendAsync(HttpMethod.Get, $"data/{route}/{id}", "writer");
            status
                .Should()
                .Be(HttpStatusCode.OK, $"the writer reads the fixture before the Reader is tried: {body}");
            PublisherSurveyFixture fixture = new(route, id, stored, candidate, update);
            fixtures.Add(fixture);
            return fixture;
        }

        async Task AuxiliaryAsync(string route, string logicalIdentity, JsonObject payload) =>
            _publisherSurveyAuxiliaryIds[$"{namespaceValue}|{route}|{logicalIdentity}"] =
                await PublisherCreateAsync(route, payload);

        JsonObject Survey(string identifier, string title) =>
            new()
            {
                ["surveyIdentifier"] = identifier,
                ["namespace"] = namespaceValue,
                ["surveyTitle"] = title,
                ["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = 2024 },
            };
        JsonObject Section(string title) =>
            new() { ["surveyReference"] = SurveyReference(), ["surveySectionTitle"] = title };
        JsonObject Question(string code, string text) =>
            new()
            {
                ["questionCode"] = code,
                ["surveyReference"] = SurveyReference(),
                ["questionFormDescriptor"] = Descriptor("QuestionFormDescriptor"),
                ["questionText"] = text,
            };
        JsonObject Response(string identifier, string date) =>
            new()
            {
                ["surveyResponseIdentifier"] = identifier,
                ["surveyReference"] = SurveyReference(),
                ["responseDate"] = date,
            };
        JsonObject QuestionResponse(string code, string comment) =>
            new()
            {
                ["surveyQuestionReference"] = QuestionReference(code),
                ["surveyResponseReference"] = ResponseReference(),
                ["comment"] = comment,
            };
        JsonObject SectionResponse(string title, decimal rating) =>
            new()
            {
                ["surveySectionReference"] = SectionReference(title),
                ["surveyResponseReference"] = ResponseReference(),
                ["sectionRating"] = rating,
            };

        // Survey, then the parents the other rows reference.
        await AddAsync(
            "ed-fi/surveys",
            Survey("DMS1677-Survey", "DMS1677 fixture"),
            Survey("DMS1677-Survey-Create", "DMS1677 fixture"),
            Survey("DMS1677-Survey", "DMS1677 fixture updated")
        );
        await AddAsync(
            "ed-fi/surveySections",
            Section("Section1"),
            Section("Section-new"),
            Section("Section1")
        );
        await AuxiliaryAsync("ed-fi/surveySections", "Section-create", Section("Section-create"));
        await AddAsync(
            "ed-fi/surveyQuestions",
            Question("Q1", "DMS1677 fixture"),
            Question("Q-new", "DMS1677 fixture"),
            Question("Q1", "DMS1677 fixture updated")
        );
        await AuxiliaryAsync("ed-fi/surveyQuestions", "Q-create", Question("Q-create", "DMS1677 fixture"));
        await AddAsync(
            "ed-fi/surveyResponses",
            Response("R1", "2024-05-14"),
            Response("R-create", "2024-05-14"),
            Response("R1", "2024-05-15")
        );
        await AddAsync(
            "ed-fi/surveyQuestionResponses",
            QuestionResponse("Q1", "fixture"),
            QuestionResponse("Q-create", "fixture"),
            QuestionResponse("Q1", "updated")
        );
        await AddAsync(
            "ed-fi/surveySectionResponses",
            SectionResponse("Section1", 1),
            SectionResponse("Section-create", 1),
            SectionResponse("Section1", 2)
        );
        await AddAsync(
            $"{associationProject}/surveyResponsePersonTargetAssociations",
            new JsonObject
            {
                ["surveyResponseReference"] = ResponseReference(),
                ["personReference"] = Person(PublisherPersonId),
            },
            new JsonObject
            {
                ["surveyResponseReference"] = ResponseReference(),
                ["personReference"] = Person(PublisherCreatePersonId),
            },
            new JsonObject
            {
                ["surveyResponseReference"] = ResponseReference(),
                ["personReference"] = Person(PublisherPersonId),
            }
        );
        await AddAsync(
            $"{associationProject}/surveySectionResponsePersonTargetAssociations",
            new JsonObject
            {
                ["surveySectionResponseReference"] = SectionResponseReference("Section1"),
                ["personReference"] = Person(PublisherPersonId),
            },
            new JsonObject
            {
                ["surveySectionResponseReference"] = SectionResponseReference("Section1"),
                ["personReference"] = Person(PublisherCreatePersonId),
            },
            new JsonObject
            {
                ["surveySectionResponseReference"] = SectionResponseReference("Section1"),
                ["personReference"] = Person(PublisherPersonId),
            }
        );

        if (isDs61)
        {
            JsonObject Aggregate(string sectionTitle, decimal score) =>
                new()
                {
                    ["evaluationElementRatingReference"] = Dated(ElementKey()),
                    ["surveySectionReference"] = SectionReference(sectionTitle),
                    ["scoreValue"] = score,
                };

            await AddAsync(
                "ed-fi/surveySectionAggregateResponses",
                Aggregate("Section1", 1),
                Aggregate("Section-create", 1),
                Aggregate("Section1", 2)
            );
        }

        return fixtures;
    }
}
