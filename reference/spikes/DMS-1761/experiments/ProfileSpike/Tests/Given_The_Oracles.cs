// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ProfileSpike.Runner;
using Serilog.Events;
using Serilog.Parsing;

namespace ProfileSpike.Tests;

/// <summary>
/// Database-free controls for the classifier and the expectation checker. A scripted HTTP handler
/// stands in for DMS, so each outcome is produced on purpose and must be reported as that outcome.
/// </summary>
[TestFixture]
[Explicit("DMS-1761 spike")]
[Category("Dms1761Spike")]
public class Given_The_Oracles
{
    private const string Location = "/data/ed-fi/probe01s/00000000000000000000000000000001";

    private static readonly JsonObject _stored = JsonNode
        .Parse(
            """
            {
              "documentKey": "k1",
              "marker": "m0",
              "items": [
                { "itemCode": "A", "itemNote": "visible-a", "itemExtra": "hidden-a" },
                { "itemCode": "B", "itemNote": "visible-b", "itemExtra": "hidden-b" },
                { "itemCode": "H", "itemNote": "filtered-h" }
              ]
            }
            """
        )!
        .AsObject();

    private static readonly JsonArray _expectations = JsonNode
        .Parse(
            """
            [
              { "kind": "value", "origin": "marker", "address": [ { "name": "marker" } ], "value": "m1" },
              { "kind": "value", "origin": "hidden", "address": [ { "name": "items", "key": { "itemCode": "A" } }, { "name": "itemExtra" } ], "value": "hidden-a" },
              { "kind": "value", "origin": "visible", "address": [ { "name": "items", "key": { "itemCode": "A" } }, { "name": "itemNote" } ], "value": "visible-a" },
              { "kind": "absent", "origin": "visible", "address": [ { "name": "items", "key": { "itemCode": "B" } } ] },
              { "kind": "present", "origin": "hidden", "address": [ { "name": "items", "key": { "itemCode": "H" } } ] }
            ]
            """
        )!
        .AsArray();

    private static CorpusCase Case() =>
        new(
            "oracle-control",
            "/data/ed-fi/probe01s",
            "application/vnd.ed-fi.probe01.probe01-item-exclude.writable+json",
            "PUT",
            new JsonObject(),
            _stored.DeepClone().AsObject(),
            JsonNode
                .Parse(
                    """{ "documentKey": "k1", "marker": "m1", "items": [ { "itemCode": "A", "itemNote": "visible-a" } ] }"""
                )!
                .AsObject(),
            _expectations.DeepClone().AsArray()
        );

    private static JsonObject After(
        string marker,
        string? hiddenA,
        bool keepB,
        bool reverse = false,
        bool keepHidden = true
    )
    {
        var itemA = new JsonObject { ["itemCode"] = "A", ["itemNote"] = "visible-a" };
        if (hiddenA is not null)
        {
            itemA["itemExtra"] = hiddenA;
        }
        var items = new JsonArray();
        if (keepB)
        {
            items.Add(new JsonObject { ["itemCode"] = "B", ["itemNote"] = "visible-b" });
        }
        if (keepHidden)
        {
            items.Add(new JsonObject { ["itemCode"] = "H", ["itemNote"] = "filtered-h" });
        }
        items.Insert(reverse ? items.Count : 0, itemA);
        return new JsonObject
        {
            ["id"] = "00000000000000000000000000000001",
            ["documentKey"] = "k1",
            ["marker"] = marker,
            ["items"] = items,
            ["_etag"] = "1",
        };
    }

    private static async Task<CaseResult> RunAsync(
        HttpStatusCode updateStatus,
        JsonObject? after,
        bool logException = false
    )
    {
        var capture = new ExceptionCapture();
        var handler = new ScriptedHandler(updateStatus, after, logException ? capture : null);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        return await CaseRunner.RunAsync(http, capture, Case());
    }

    [Test]
    public async Task It_passes_when_every_expectation_holds_whatever_the_item_order()
    {
        CaseResult result = await RunAsync(
            HttpStatusCode.NoContent,
            After("m1", "hidden-a", keepB: false, reverse: true)
        );
        result.Outcome.Should().Be(Outcome.Pass, result.Detail);
        result.StorageChecked.Should().BeTrue();
    }

    [Test]
    public async Task It_does_not_count_a_mismatched_initial_read_as_an_update()
    {
        CorpusCase input = Case();
        input.Stored["marker"] = "different";
        using var http = new HttpClient(new ScriptedHandler(HttpStatusCode.NoContent, null, null))
        {
            BaseAddress = new Uri("http://localhost"),
        };

        CaseResult result = await CaseRunner.RunAsync(http, new ExceptionCapture(), input);

        result.Outcome.Should().Be(Outcome.SetupError);
        result.UpdateStatus.Should().BeNull();
        result.StorageChecked.Should().BeFalse();
    }

    [Test]
    public async Task It_keeps_the_update_status_when_the_final_read_fails()
    {
        CaseResult result = await RunAsync(HttpStatusCode.NoContent, after: null);
        result.Outcome.Should().Be(Outcome.SetupError);
        result.UpdateStatus.Should().Be(204);
        result.StorageChecked.Should().BeFalse();
    }

    [Test]
    public async Task It_reports_a_server_error_for_a_500()
    {
        CaseResult result = await RunAsync(HttpStatusCode.InternalServerError, null);
        result.Outcome.Should().Be(Outcome.ServerError);
    }

    [Test]
    public async Task It_reports_a_rejection_for_a_400()
    {
        CaseResult result = await RunAsync(HttpStatusCode.BadRequest, null);
        result.Outcome.Should().Be(Outcome.Rejected);
    }

    [Test]
    public async Task It_reports_an_internal_exception_even_when_the_update_succeeds()
    {
        CaseResult result = await RunAsync(
            HttpStatusCode.NoContent,
            After("m1", "hidden-a", keepB: false),
            logException: true
        );
        result.Outcome.Should().Be(Outcome.InternalException);
        result
            .Exceptions.Should()
            .ContainSingle()
            .Which.Type.Should()
            .Be(typeof(InvalidOperationException).FullName);
    }

    [Test]
    public async Task It_reports_hidden_data_loss()
    {
        CaseResult result = await RunAsync(
            HttpStatusCode.NoContent,
            After("m1", hiddenA: null, keepB: false)
        );
        result.Outcome.Should().Be(Outcome.HiddenLost);
        result.Failures.Should().ContainSingle().Which.Address.Should().Be("items[itemCode=A].itemExtra");
    }

    [Test]
    public async Task It_reports_a_hidden_item_that_disappeared()
    {
        CaseResult result = await RunAsync(
            HttpStatusCode.NoContent,
            After("m1", "hidden-a", keepB: false, keepHidden: false)
        );
        result.Outcome.Should().Be(Outcome.HiddenLost);
        ExpectationFailure failure = result.Failures.Should().ContainSingle().Subject;
        failure.Kind.Should().Be("present");
        failure.Address.Should().Be("items[itemCode=H]");
    }

    [Test]
    public async Task It_reports_a_changed_hidden_value_as_hidden_data_loss()
    {
        CaseResult result = await RunAsync(
            HttpStatusCode.NoContent,
            After("m1", "overwritten", keepB: false)
        );
        result.Outcome.Should().Be(Outcome.HiddenLost);
    }

    [Test]
    public async Task It_reports_an_update_whose_marker_never_arrived()
    {
        CaseResult result = await RunAsync(HttpStatusCode.NoContent, After("m0", "hidden-a", keepB: false));
        result.Outcome.Should().Be(Outcome.NotExercised);
    }

    [Test]
    public async Task It_reports_an_omitted_visible_item_that_was_kept()
    {
        CaseResult result = await RunAsync(HttpStatusCode.NoContent, After("m1", "hidden-a", keepB: true));
        result.Outcome.Should().Be(Outcome.VisibleMismatch);
        result.Failures.Should().ContainSingle().Which.Address.Should().Be("items[itemCode=B]");
    }

    [Test]
    public void It_reports_an_ambiguous_key_instead_of_choosing_an_item()
    {
        JsonObject document = After("m1", "hidden-a", keepB: false);
        document["items"]!
            .AsArray()
            .Add(
                new JsonObject
                {
                    ["itemCode"] = "A",
                    ["itemNote"] = "visible-a",
                    ["itemExtra"] = "hidden-a",
                }
            );

        IReadOnlyList<ExpectationFailure> failures = ExpectationChecker.Check(_expectations, document);

        failures.Should().Contain(failure => failure.Actual == "2 items match the key");
    }

    /// <summary>
    /// Answers create with 201 and a location, every read before the update with the stored
    /// document, the update with the scripted status, and reads after it with the scripted document.
    /// </summary>
    private sealed class ScriptedHandler(
        HttpStatusCode updateStatus,
        JsonObject? after,
        ExceptionCapture? logInto
    ) : HttpMessageHandler
    {
        private bool _updated;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (
                request.Method == HttpMethod.Post
                && !_updated
                && request.RequestUri!.AbsolutePath == "/data/ed-fi/probe01s"
                && request.Content!.Headers.ContentType!.MediaType == "application/json"
            )
            {
                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.Location = new Uri(Location, UriKind.Relative);
                return Task.FromResult(created);
            }

            if (request.Method == HttpMethod.Get)
            {
                JsonObject? body = _updated ? after : _stored;
                return Task.FromResult(
                    body is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                body.ToJsonString(),
                                Encoding.UTF8,
                                "application/json"
                            ),
                        }
                );
            }

            _updated = true;
            logInto?.Emit(
                new LogEvent(
                    DateTimeOffset.UtcNow,
                    LogEventLevel.Error,
                    new InvalidOperationException("Profile write contract mismatch"),
                    new MessageTemplateParser().Parse("Unhandled exception"),
                    []
                )
            );
            return Task.FromResult(
                new HttpResponseMessage(updateStatus) { Content = new StringContent("{}") }
            );
        }
    }
}
