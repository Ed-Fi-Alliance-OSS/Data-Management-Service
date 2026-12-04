// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EdFi.Demos.ManagedDataStores.Dashboard;

/// <summary>The marker vendor that binds the state file to one Configuration Service catalog.</summary>
internal sealed record EnvironmentMarker(string Id, long VendorId, string Company);

/// <summary>An application or API client the demo created: its id and the name that proves it.</summary>
internal sealed record TrackedResource(long Id, string Name);

/// <summary>A managed data store the demo created, as the state file records it.</summary>
internal sealed record TrackedStore(
    long ManageId,
    string Name,
    string Template,
    string Tracking,
    long? DataStoreId,
    string? DatabaseName,
    long? DataApplicationId,
    string? CreatedBy
)
{
    public bool IsLive => Tracking == "live";
}

/// <summary>
/// A typed view over the state document. The document itself stays a <see cref="JsonObject"/> so
/// members written by the PowerShell scripts that this dashboard does not know are kept as they are.
/// </summary>
internal sealed class DemoState(JsonObject root)
{
    public JsonObject Root => root;

    public EnvironmentMarker? Environment =>
        root["environment"] is JsonObject marker
        && JsonText.Long(marker["vendorId"]) is long vendorId
        && JsonText.Of(marker["company"]) is string company
            ? new EnvironmentMarker(JsonText.Of(marker["id"]) ?? "", vendorId, company)
            : null;

    public TrackedResource? ReaderApplication => ToResource(root["readerApplication"]);

    public IReadOnlyList<TrackedResource> Applications => Resources("applications");

    public IReadOnlyList<TrackedResource> ApiClients => Resources("apiClients");

    public IReadOnlyList<TrackedStore> Stores =>
        [
            .. JsonText
                .Objects(root["managedStores"])
                .Select(ToStore)
                .Where(store => store is not null)
                .Select(store => store!),
        ];

    public TrackedStore? Store(long manageId) => Stores.LastOrDefault(store => store.ManageId == manageId);

    public JsonObject? StoreNode(long manageId) =>
        JsonText
            .Objects(root["managedStores"])
            .LastOrDefault(node => JsonText.Long(node["manageId"]) == manageId);

    public void AddStore(long manageId, string name, string template, string createJobId) =>
        List("managedStores")
            .Add(
                new JsonObject
                {
                    ["manageId"] = manageId,
                    ["name"] = name,
                    ["databaseTemplate"] = template,
                    ["createJobId"] = createJobId,
                    ["dataStoreId"] = null,
                    ["tracking"] = "live",
                    ["createdBy"] = "dashboard",
                }
            );

    public void Track(string list, TrackedResource resource) =>
        List(list).Add(new JsonObject { ["id"] = resource.Id, ["name"] = resource.Name });

    public void Untrack(string list, long id)
    {
        JsonArray array = List(list);
        foreach (
            JsonObject node in JsonText.Objects(array).Where(node => JsonText.Long(node["id"]) == id).ToList()
        )
        {
            array.Remove(node);
        }
    }

    private JsonArray List(string name)
    {
        if (root[name] is not JsonArray array)
        {
            array = [];
            root[name] = array;
        }
        return array;
    }

    private IReadOnlyList<TrackedResource> Resources(string name) =>
        [
            .. JsonText
                .Objects(root[name])
                .Select(ToResource)
                .Where(resource => resource is not null)
                .Select(resource => resource!),
        ];

    private static TrackedResource? ToResource(JsonNode? node) =>
        node is JsonObject && JsonText.Long(node["id"]) is long id && JsonText.Of(node["name"]) is string name
            ? new TrackedResource(id, name)
            : null;

    private static TrackedStore? ToStore(JsonObject node) =>
        JsonText.Long(node["manageId"]) is long manageId && JsonText.Of(node["name"]) is string name
            ? new TrackedStore(
                manageId,
                name,
                JsonText.Of(node["databaseTemplate"]) ?? "",
                // A record without a tracking value predates the tracking contract; it is never acted on.
                JsonText.Of(node["tracking"]) ?? "unknown",
                JsonText.Long(node["dataStoreId"]),
                JsonText.Of(node["databaseName"]),
                JsonText.Long(node["dataApplicationId"]),
                JsonText.Of(node["createdBy"])
            )
            : null;
}

/// <summary>
/// <c>.work/demo-state.json</c>, the non-secret state the PowerShell demos share. The dashboard reads
/// it from disk before every use and rewrites it in one step, so the scripts and the dashboard see
/// each other's records. It holds identifiers and names only.
/// </summary>
internal sealed class DemoStateFile(string path)
{
    private static readonly JsonSerializerOptions _indented = new() { WriteIndented = true };
    private readonly Lock _gate = new();

    public string Path => path;

    public bool Exists => File.Exists(path);

    public DemoState Read()
    {
        lock (_gate)
        {
            return ReadCore();
        }
    }

    /// <summary>
    /// Applies one change to the state as it is on disk now, and writes it back.
    /// </summary>
    public void Update(Action<DemoState> change)
    {
        lock (_gate)
        {
            DemoState state = ReadCore();
            change(state);

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            string temporary = path + ".dashboard.tmp";
            File.WriteAllText(temporary, state.Root.ToJsonString(_indented), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
    }

    private DemoState ReadCore()
    {
        if (!File.Exists(path))
        {
            return new DemoState([]);
        }

        try
        {
            return new DemoState(
                JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                    ?? throw new JsonException("The file is not a JSON object.")
            );
        }
        catch (JsonException e)
        {
            throw new DemoException(
                $"The demo state file '{path}' is not valid JSON: {e.Message}",
                "Nothing was changed. Restore the file, or set it aside and run ./Prepare-DemoEnvironment.ps1."
            );
        }
    }
}
