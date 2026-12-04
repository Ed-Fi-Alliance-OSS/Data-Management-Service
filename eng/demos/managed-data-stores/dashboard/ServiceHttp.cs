// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EdFi.Demos.ManagedDataStores.Dashboard;

/// <summary>A response, never an exception: a demo step decides what a 4xx means.</summary>
internal sealed record ServiceResponse(int Status, JsonNode? Body, string? Location, string? CacheControl)
{
    public string? Text(string name) => JsonText.Of((Body as JsonObject)?[name]);
}

/// <summary>How one request appears in the activity feed.</summary>
internal sealed record RequestOptions
{
    public static readonly RequestOptions Main = new();
    public static readonly RequestOptions Support = new() { Tone = "support" };

    public string Tone { get; init; } = "main";

    /// <summary>Polls sharing a key collapse into one entry while the answer stays the same.</summary>
    public string? CollapseKey { get; init; }

    /// <summary>What the response reported, shown as an observation beside the request.</summary>
    public Func<ServiceResponse, string?>? Observe { get; init; }

    /// <summary>For credential exchanges: record that the request happened, without either body.</summary>
    public bool WithholdBodies { get; init; }
}

/// <summary>
/// Sends the dashboard's requests to the Configuration Service and the Ed-Fi API, and records each
/// one in the activity feed as it was really sent and answered. Tokens stay in this class.
/// </summary>
internal sealed class ServiceHttp(HttpClient http, DemoConfig config, ActivityFeed feed, Sanitizer sanitizer)
{
    public const string Cms = "CMS";
    public const string Dms = "DMS";

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _cmsToken;
    private DateTimeOffset _cmsTokenExpiresAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Sends one request. A null <paramref name="operation"/> sends it without a feed entry, for the
    /// page's own status checks.
    /// </summary>
    public async Task<ServiceResponse> SendAsync(
        OperationContext? operation,
        string target,
        HttpMethod method,
        string url,
        string? bearer,
        JsonNode? body,
        RequestOptions? options,
        CancellationToken cancellationToken
    )
    {
        using HttpRequestMessage request = new(method, url);
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        return await SendCoreAsync(
            operation,
            target,
            request,
            body,
            options ?? RequestOptions.Main,
            cancellationToken
        );
    }

    /// <summary>
    /// A Configuration Service request with the administrator token. <paramref name="pathOrUrl"/> is
    /// a path under the service's base URL, or an absolute URL taken from a Location header.
    /// </summary>
    public async Task<ServiceResponse> CmsAsync(
        OperationContext? operation,
        HttpMethod method,
        string pathOrUrl,
        JsonNode? body,
        RequestOptions? options,
        CancellationToken cancellationToken
    )
    {
        string token = await GetCmsTokenAsync(operation, cancellationToken);
        string url = pathOrUrl.StartsWith('/') ? config.CmsBaseUrl + pathOrUrl : pathOrUrl;
        return await SendAsync(operation, Cms, method, url, token, body, options, cancellationToken);
    }

    /// <summary>
    /// A Configuration Service administrator token (client credentials, edfi_admin_api/full_access),
    /// cached until shortly before it expires.
    /// </summary>
    public async Task<string> GetCmsTokenAsync(
        OperationContext? operation,
        CancellationToken cancellationToken
    )
    {
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (_cmsToken is not null && DateTimeOffset.UtcNow < _cmsTokenExpiresAt)
            {
                return _cmsToken;
            }

            using HttpRequestMessage request = new(HttpMethod.Post, $"{config.CmsBaseUrl}/connect/token");
            request.Content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["client_id"] = config.CmsAdminClientId,
                    ["client_secret"] = config.CmsAdminClientSecret,
                    ["grant_type"] = "client_credentials",
                    ["scope"] = "edfi_admin_api/full_access",
                }
            );
            ServiceResponse response = await SendCoreAsync(
                operation,
                Cms,
                request,
                null,
                new RequestOptions
                {
                    Tone = "support",
                    WithholdBodies = true,
                    Observe = r => r.Status == 200 ? "administrator token issued (not shown)" : null,
                },
                cancellationToken
            );
            if (response.Status != 200 || response.Text("access_token") is not string token)
            {
                throw new DemoException(
                    $"The Configuration Service refused the administrator client '{config.CmsAdminClientId}' (HTTP {response.Status}).",
                    "Check cmsAdminClientId and the secret in demo-config.json."
                );
            }

            sanitizer.Protect(token);
            _cmsToken = token;
            long lifetime = JsonText.Long((response.Body as JsonObject)?["expires_in"]) ?? 300;
            _cmsTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(lifetime - 60, 30));
            return token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>
    /// An Ed-Fi API token for a client key and secret, from the token URL Discovery advertises
    /// (HTTP Basic, grant_type=client_credentials). Retries briefly, because a client created a
    /// moment ago is not always usable on the first request.
    /// </summary>
    public async Task<string> GetDmsTokenAsync(
        OperationContext operation,
        string tokenUrl,
        string clientKey,
        string clientSecret,
        string description,
        CancellationToken cancellationToken
    )
    {
        // RFC 6749 section 2.3.1: each value is form-encoded before it is joined and base64-encoded.
        string basic = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientKey)}:{Uri.EscapeDataString(clientSecret)}")
        );
        sanitizer.Protect(basic);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);

        while (true)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, tokenUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Content = new FormUrlEncodedContent(
                new Dictionary<string, string> { ["grant_type"] = "client_credentials" }
            );
            ServiceResponse response = await SendCoreAsync(
                operation,
                Dms,
                request,
                null,
                new RequestOptions
                {
                    Tone = "support",
                    WithholdBodies = true,
                    CollapseKey = $"token:{description}:{operation.Kind}",
                    Observe = r => r.Status == 200 ? $"token issued for {description} (not shown)" : null,
                },
                cancellationToken
            );
            if (response.Status == 200 && response.Text("access_token") is string token)
            {
                sanitizer.Protect(token);
                return token;
            }
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new DemoException(
                    $"The Ed-Fi API token endpoint kept answering HTTP {response.Status} for the new client ({description}) after 30 s.",
                    "The Ed-Fi API reads clients from the Configuration Service; check 'docker logs ed-fi-api'."
                );
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    /// <summary>
    /// The title, detail and validation messages of a problem response, for display.
    /// </summary>
    public static string ProblemText(ServiceResponse response)
    {
        if (response.Body is not JsonObject body)
        {
            return "";
        }

        List<string> parts = [];
        foreach (string name in (string[])["title", "detail"])
        {
            if (JsonText.Of(body[name]) is { Length: > 0 } text)
            {
                parts.Add(text);
            }
        }
        if (body["validationErrors"] is JsonObject errors)
        {
            foreach ((string field, JsonNode? messages) in errors)
            {
                IEnumerable<string?> texts = messages is JsonArray array
                    ? array.Select(JsonText.Of)
                    : [JsonText.Of(messages)];
                parts.Add($"{field}: {string.Join(' ', texts)}");
            }
        }
        return parts.Count == 0 ? "" : $" ({string.Join(" | ", parts)})";
    }

    private async Task<ServiceResponse> SendCoreAsync(
        OperationContext? operation,
        string target,
        HttpRequestMessage request,
        JsonNode? requestBody,
        RequestOptions options,
        CancellationToken cancellationToken
    )
    {
        Uri uri = request.RequestUri!;
        string startedAt = Clock.Now();
        Stopwatch stopwatch = Stopwatch.StartNew();

        HttpResponseMessage message;
        string text;
        try
        {
            message = await http.SendAsync(request, cancellationToken);
            text = await message.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception e)
            when (e is HttpRequestException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested
            )
        {
            string service = target == Cms ? "the Configuration Service" : "the Ed-Fi API";
            string reason = e is TaskCanceledException ? "no answer before the timeout" : e.GetType().Name;
            operation?.Note(
                $"{request.Method} {Sanitizer.DisplayPath(uri)} did not reach {service} ({reason}).",
                "main",
                "error"
            );
            throw new DemoException(
                $"Could not reach {service} at {uri.GetLeftPart(UriPartial.Authority)} ({reason}).",
                "Is the local stack running? 'docker ps' should list ed-fi-api and ed-fi-api-config-service; ./Prepare-DemoEnvironment.ps1 starts and configures them."
            );
        }

        using (message)
        {
            JsonNode? parsed = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    parsed = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    parsed = null;
                }
            }

            // Any credential a response carries is registered before anything is formatted for display.
            sanitizer.ProtectCredentialsIn(parsed);

            ServiceResponse response = new(
                (int)message.StatusCode,
                parsed,
                message.Headers.Location?.OriginalString,
                message.Headers.CacheControl?.ToString()
            );

            if (operation is not null)
            {
                feed.Add(
                    new ActivityEntry
                    {
                        At = startedAt,
                        Kind = "request",
                        Tone = options.Tone,
                        Operation = operation.Kind,
                        Target = target,
                        Method = request.Method.Method,
                        Path = Sanitizer.DisplayPath(uri),
                        Status = response.Status,
                        DurationMs = stopwatch.ElapsedMilliseconds,
                        Observed = options.Observe?.Invoke(response),
                        RequestBody = options.WithholdBodies
                            ? "(credentials: not shown)"
                            : sanitizer.Json(requestBody),
                        ResponseBody =
                            options.WithholdBodies ? "(token response: not shown)"
                            : parsed is null && text.Length > 0
                                ? $"({text.Length} characters, not JSON: not shown)"
                            : sanitizer.Json(parsed),
                        Location = response.Location,
                        CollapseKey = options.CollapseKey,
                    }
                );
            }

            return response;
        }
    }
}
