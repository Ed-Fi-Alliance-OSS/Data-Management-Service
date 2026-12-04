// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace EdFi.Demos.ManagedDataStores.Dashboard;

/// <summary>
/// A failure the presenter can act on. The message and hint are shown in the browser, so they never
/// carry a credential, token or connection string.
/// </summary>
internal sealed class DemoException(string message, string? hint = null, bool staleState = false)
    : Exception(message)
{
    public string? Hint { get; } = hint;

    /// <summary>
    /// The demo state does not describe the catalog being talked to. Nothing may act on it.
    /// </summary>
    public bool StaleState { get; } = staleState;
}

/// <summary>
/// The demo package's own configuration, <c>demo-config.json</c>, read the way
/// <c>Get-DemoConfig</c> in DemoHelpers.psm1 reads it. Deliberately a class, not a record: a record's
/// generated ToString would print the administrator secret.
/// </summary>
internal sealed class DemoConfig
{
    public required string DemoDirectory { get; init; }
    public required string CmsBaseUrl { get; init; }
    public required string DmsBaseUrl { get; init; }
    public required string TenantName { get; init; }
    public required string CmsAdminClientId { get; init; }
    public required string CmsAdminClientSecret { get; init; }
    public required string DataClaimSetName { get; init; }
    public required int ProjectionPageSize { get; init; }
    public required int JobTimeoutSeconds { get; init; }
    public required int ReadinessTimeoutSeconds { get; init; }

    public string StatePath => Path.Combine(DemoDirectory, ".work", "demo-state.json");

    public static DemoConfig Load(string demoDirectory)
    {
        string path = Path.Combine(demoDirectory, "demo-config.json");
        if (!File.Exists(path))
        {
            throw new DemoException(
                $"No demo configuration at '{path}'.",
                "Run ./Prepare-DemoEnvironment.ps1 in the demo folder, or copy demo-config.example.json to demo-config.json and fill it in."
            );
        }

        JsonObject json;
        try
        {
            json =
                JsonNode.Parse(
                    File.ReadAllText(path),
                    documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    }
                ) as JsonObject
                ?? throw new JsonException("The file is not a JSON object.");
        }
        catch (JsonException e)
        {
            throw new DemoException($"'{path}' is not valid JSON: {e.Message}");
        }

        string? secretFromEnvironment = Environment.GetEnvironmentVariable("DEMO_CMS_ADMIN_CLIENT_SECRET");

        string Required(string name)
        {
            string? value =
                name == "cmsAdminClientSecret" && !string.IsNullOrEmpty(secretFromEnvironment)
                    ? secretFromEnvironment
                    : JsonText.Of(json[name]);
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith('<'))
            {
                throw new DemoException(
                    $"Demo configuration value '{name}' is not set in '{path}'.",
                    "cmsAdminClientSecret may come from the DEMO_CMS_ADMIN_CLIENT_SECRET environment variable instead."
                );
            }
            return value;
        }

        int Number(string name, int fallback) =>
            JsonText.Long(json[name]) is long value and > 0 and <= int.MaxValue ? (int)value : fallback;

        return new DemoConfig
        {
            DemoDirectory = demoDirectory,
            CmsBaseUrl = Required("cmsBaseUrl").TrimEnd('/'),
            DmsBaseUrl = Required("dmsBaseUrl").TrimEnd('/'),
            TenantName = Required("tenantName"),
            CmsAdminClientId = Required("cmsAdminClientId"),
            CmsAdminClientSecret = Required("cmsAdminClientSecret"),
            DataClaimSetName = JsonText.Of(json["dataClaimSetName"]) ?? "BootstrapDescriptorsandEdOrgs",
            ProjectionPageSize = Number("projectionPageSize", 2),
            JobTimeoutSeconds = Number("jobTimeoutSeconds", 300),
            ReadinessTimeoutSeconds = Number("readinessTimeoutSeconds", 120),
        };
    }
}

/// <summary>
/// Reads JSON values without losing anything: an identifier is taken as the digits the service sent,
/// never through a floating-point number.
/// </summary>
internal static class JsonText
{
    /// <summary>
    /// A string value as it is, a number as its exact digits, null for JSON null or absence.
    /// </summary>
    public static string? Of(JsonNode? node) =>
        node switch
        {
            null => null,
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            _ => node.ToJsonString(),
        };

    public static long? Long(JsonNode? node) =>
        node is JsonValue value
        && value.GetValueKind() == JsonValueKind.Number
        && long.TryParse(
            value.ToJsonString(),
            System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture,
            out long result
        )
            ? result
            : null;

    public static JsonObject? Member(JsonNode? node, string name) =>
        (node as JsonObject)?[name] as JsonObject;

    public static IEnumerable<JsonObject> Objects(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : [];
}
