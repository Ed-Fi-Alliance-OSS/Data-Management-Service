// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Serilog.Events;

namespace ProfileSpike.Runner;

/// <summary>
/// Mutually exclusive case outcomes, in precedence order after the update is sent.
/// </summary>
public enum Outcome
{
    /// <summary>Every expectation held.</summary>
    Pass,

    /// <summary>The stored document could not be created or did not read back as written.</summary>
    SetupError,

    /// <summary>The profiled update answered 4xx.</summary>
    Rejected,

    /// <summary>The profiled update, or the read after it, answered 5xx.</summary>
    ServerError,

    /// <summary>The host logged an exception or an error during the update, whatever the status.</summary>
    InternalException,

    /// <summary>Data the profile hides changed or disappeared.</summary>
    HiddenLost,

    /// <summary>The update answered 2xx, but its marker never reached storage.</summary>
    NotExercised,

    /// <summary>What the request said about visible data is not what was stored.</summary>
    VisibleMismatch,
}

public sealed record CapturedException(string Type, string Message, string? Source);

public sealed record CaseResult(
    string CaseId,
    Outcome Outcome,
    JsonObject Factors,
    int? UpdateStatus,
    string? Detail,
    IReadOnlyList<ExpectationFailure> Failures,
    IReadOnlyList<CapturedException> Exceptions,
    double ElapsedMilliseconds,
    bool StorageChecked = false
)
{
    /// <summary>
    /// What groups similar results: the first exception with numbers and quoted values stripped, the
    /// rejection message, or the shapes of the failing expectation addresses.
    /// </summary>
    public string Signature =>
        Outcome switch
        {
            Outcome.ServerError or Outcome.InternalException when Exceptions.Count > 0 =>
                $"{Exceptions[0].Type}: {Normalize(Exceptions[0].Message)}",
            Outcome.HiddenLost or Outcome.VisibleMismatch or Outcome.NotExercised => string.Join(
                "; ",
                Failures
                    .Select(failure => $"{failure.Origin} {failure.Kind} {failure.Shape}")
                    .Distinct()
                    .Order(StringComparer.Ordinal)
            ),
            _ => Normalize(Detail ?? string.Empty),
        };

    private static string Normalize(string text)
    {
        string normalized = Regex.Replace(text, "'[^']*'", "'…'");
        normalized = Regex.Replace(normalized, "\"[^\"]*\"", "\"…\"");
        normalized = Regex.Replace(normalized, @"\d+", "#");
        return normalized.Length > 220 ? normalized[..220] : normalized;
    }
}

/// <summary>
/// Runs one case: create the stored document without a profile, read it back, send the profiled
/// update, read it again without a profile, and judge the read against the expectations.
/// </summary>
public static class CaseRunner
{
    public const string PlainJson = "application/json";

    public static async Task<CaseResult> RunAsync(
        HttpClient http,
        ExceptionCapture capture,
        CorpusCase corpusCase,
        string? documentKey = null,
        string? contentType = null,
        string? marker = null
    )
    {
        var stopwatch = Stopwatch.StartNew();
        capture.Drain();

        JsonObject stored = corpusCase.Stored.DeepClone().AsObject();
        JsonObject request = corpusCase.Request.DeepClone().AsObject();
        if (documentKey is not null)
        {
            stored["documentKey"] = documentKey;
            request["documentKey"] = documentKey;
        }
        if (marker is not null)
        {
            request["marker"] = marker;
        }

        CaseResult Result(
            Outcome outcome,
            int? status,
            string? detail,
            IReadOnlyList<ExpectationFailure>? failures = null
        ) =>
            new(
                corpusCase.CaseId,
                outcome,
                corpusCase.Factors,
                status,
                detail,
                failures ?? [],
                Exceptions(capture.Drain()),
                stopwatch.Elapsed.TotalMilliseconds
            );

        (HttpStatusCode createStatus, string createBody, string? location) = await SendAsync(
            http,
            HttpMethod.Post,
            corpusCase.Path,
            stored,
            PlainJson
        );
        if (createStatus != HttpStatusCode.Created || location is null)
        {
            return Result(
                Outcome.SetupError,
                null,
                $"create answered {(int)createStatus}: {Truncate(createBody)}"
            );
        }

        (HttpStatusCode beforeStatus, JsonObject? before) = await GetAsync(http, location);
        if (before is null || !ExpectationChecker.SameDocument(before, stored))
        {
            return Result(
                Outcome.SetupError,
                null,
                $"read before the update answered {(int)beforeStatus} with a missing or different document: {Truncate(before?.ToJsonString() ?? string.Empty)}"
            );
        }

        HttpMethod method = corpusCase.Method == "PUT" ? HttpMethod.Put : HttpMethod.Post;
        if (method == HttpMethod.Put)
        {
            request["id"] = location.Split('/')[^1];
        }

        (HttpStatusCode updateStatus, string updateBody, _) = await SendAsync(
            http,
            method,
            method == HttpMethod.Put ? location : corpusCase.Path,
            request,
            contentType ?? corpusCase.ContentType
        );
        int status = (int)updateStatus;

        if (status >= 500)
        {
            return Result(Outcome.ServerError, status, Truncate(updateBody));
        }
        if (status >= 400)
        {
            IReadOnlyList<CapturedException> rejectedExceptions = Exceptions(capture.Drain());
            return new CaseResult(
                corpusCase.CaseId,
                rejectedExceptions.Count > 0 ? Outcome.InternalException : Outcome.Rejected,
                corpusCase.Factors,
                status,
                $"{status}: {Truncate(updateBody)}",
                [],
                rejectedExceptions,
                stopwatch.Elapsed.TotalMilliseconds
            );
        }

        (HttpStatusCode afterStatus, JsonObject? after) = await GetAsync(http, location);
        if (after is null)
        {
            return Result(
                (int)afterStatus >= 500 ? Outcome.ServerError : Outcome.SetupError,
                status,
                $"read after the update answered {(int)afterStatus}"
            );
        }

        IReadOnlyList<ExpectationFailure> failures = ExpectationChecker.Check(corpusCase.Expectations, after);
        IReadOnlyList<CapturedException> exceptions = Exceptions(capture.Drain());
        Outcome outcome =
            exceptions.Count > 0 ? Outcome.InternalException
            : failures.Any(failure => failure.Origin == "hidden") ? Outcome.HiddenLost
            : failures.Any(failure => failure.Origin == "marker") ? Outcome.NotExercised
            : failures.Count > 0 ? Outcome.VisibleMismatch
            : Outcome.Pass;

        return new CaseResult(
            corpusCase.CaseId,
            outcome,
            corpusCase.Factors,
            status,
            outcome == Outcome.Pass ? null : Truncate(after.ToJsonString(), 2000),
            failures,
            exceptions,
            stopwatch.Elapsed.TotalMilliseconds,
            StorageChecked: true
        );
    }

    public static async Task<(HttpStatusCode Status, string Body, string? Location)> SendAsync(
        HttpClient http,
        HttpMethod method,
        string path,
        JsonObject body,
        string contentType
    )
    {
        using var message = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, contentType),
        };
        using HttpResponseMessage response = await http.SendAsync(message);
        string? location = response.Headers.Location is { } uri
            ? (uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString)
            : null;
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), location);
    }

    private static async Task<(HttpStatusCode Status, JsonObject? Document)> GetAsync(
        HttpClient http,
        string location
    )
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, location);
        message.Headers.Accept.ParseAdd(PlainJson);
        using HttpResponseMessage response = await http.SendAsync(message);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null);
        }
        return (
            response.StatusCode,
            JsonNode.Parse(await response.Content.ReadAsStringAsync()) as JsonObject
        );
    }

    private static IReadOnlyList<CapturedException> Exceptions(IReadOnlyList<LogEvent> events) =>
        [
            .. events.Select(logEvent => new CapturedException(
                logEvent.Exception?.GetType().FullName ?? $"log:{logEvent.Level}",
                FirstLine(logEvent.Exception?.Message ?? logEvent.RenderMessage()),
                logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source)
                    ? source.ToString().Trim('"')
                    : null
            )),
        ];

    private static string FirstLine(string text)
    {
        int newline = text.IndexOf('\n', StringComparison.Ordinal);
        string line = newline < 0 ? text : text[..newline];
        return Truncate(line.TrimEnd('\r'), 600);
    }

    private static string Truncate(string text, int max = 600) =>
        text.Length <= max ? text : text[..max] + "…";
}
