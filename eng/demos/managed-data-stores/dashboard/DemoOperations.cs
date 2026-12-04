// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.Json.Nodes;

namespace EdFi.Demos.ManagedDataStores.Dashboard;

/// <summary>
/// The demo's operations, one per button. Each follows the PowerShell demo that shows the same
/// ticket (02, 04, 05 and 99-Cleanup), with the same contracts and the same safeguards:
/// the state must belong to this catalog, a recorded id is used only while it still carries the
/// recorded name, and a record leaves the state only when its deletion or absence is confirmed.
/// </summary>
internal sealed class DemoOperations(
    DemoConfig config,
    DemoStateFile stateFile,
    ServiceHttp http,
    StoryBoard board
)
{
    private const string ContractVersion = "educationOrganizationProjection.v1";

    /// <summary>
    /// The most pages one projection read will request. A safety bound, not a page of results: a
    /// read that reaches it with a cursor still remaining has failed, and is never shown as complete.
    /// </summary>
    private const int MaximumProjectionPages = 100;
    private const string LocalEducationAgency = "edfi.LocalEducationAgency";
    private static readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(1);

    // -----------------------------------------------------------------------------------------
    // Status, for the environment summary. Sent without feed entries.
    // -----------------------------------------------------------------------------------------

    public async Task<EnvironmentView> CheckEnvironmentAsync(CancellationToken cancellationToken)
    {
        ServiceHealth cms;
        StateHealth state = new(
            false,
            "Not verified: the Configuration Service did not answer.",
            null,
            null,
            stateFile.Path
        );
        Dictionary<long, JsonObject> records = [];

        try
        {
            await http.GetCmsTokenAsync(null, cancellationToken);
            try
            {
                EnvironmentMarker marker = await AssertEnvironmentAsync(null, cancellationToken);
                state = new StateHealth(true, null, null, marker.Id, stateFile.Path);
            }
            catch (DemoException e)
            {
                state = new StateHealth(false, e.Message, e.Hint, null, stateFile.Path);
            }

            ServiceResponse collection = await http.CmsAsync(
                null,
                HttpMethod.Get,
                "/v3/dataStores/manage",
                null,
                null,
                cancellationToken
            );
            if (collection.Status == 200)
            {
                foreach (JsonObject record in JsonText.Objects(collection.Body))
                {
                    if (JsonText.Long(record["id"]) is long id)
                    {
                        records[id] = record;
                    }
                }
                cms = new ServiceHealth(
                    config.CmsBaseUrl,
                    true,
                    "Reachable. Administrator token accepted. Managed data stores are enabled."
                );
            }
            else
            {
                cms = new ServiceHealth(
                    config.CmsBaseUrl,
                    false,
                    $"Reachable, but GET /v3/dataStores/manage answered HTTP {collection.Status}{ServiceHttp.ProblemText(collection)}. "
                        + "The instance is not operational with managed data stores; run ./Prepare-DemoEnvironment.ps1."
                );
            }
        }
        catch (DemoException e)
        {
            cms = new ServiceHealth(config.CmsBaseUrl, false, $"{e.Message} {e.Hint}".Trim());
        }

        ServiceHealth dms;
        try
        {
            ServiceResponse discovery = await http.SendAsync(
                null,
                ServiceHttp.Dms,
                HttpMethod.Get,
                $"{config.DmsBaseUrl}/",
                null,
                null,
                null,
                cancellationToken
            );
            bool advertised = ContractVersions(discovery).Contains(ContractVersion);
            dms =
                discovery.Status == 200 && advertised
                    ? new ServiceHealth(
                        config.DmsBaseUrl,
                        true,
                        $"Reachable. Discovery advertises {ContractVersion}."
                    )
                    : new ServiceHealth(
                        config.DmsBaseUrl,
                        false,
                        discovery.Status == 200
                            ? $"Reachable, but Discovery does not advertise {ContractVersion}."
                            : $"Discovery answered HTTP {discovery.Status}."
                    );
        }
        catch (DemoException e)
        {
            dms = new ServiceHealth(config.DmsBaseUrl, false, $"{e.Message} {e.Hint}".Trim());
        }

        // Recorded identifiers are shown only when the state was proven to describe this catalog.
        List<EnvironmentStore> stores = [];
        if (state.Ok)
        {
            IReadOnlyList<TrackedStore> tracked = stateFile.Read().Stores;
            if (board.Selected is null || tracked.All(store => store.ManageId != board.Selected))
            {
                TrackedStore? preferred = tracked.LastOrDefault(store =>
                    store.IsLive && store.CreatedBy == "dashboard"
                ) ?? tracked.LastOrDefault(store => store.IsLive && store.Template == "Sample");
                board.Select(preferred?.ManageId);
            }

            foreach (
                TrackedStore store in tracked.Where(store => store.IsLive || store.ManageId == board.Selected)
            )
            {
                JsonObject? record = records.GetValueOrDefault(store.ManageId);
                bool nameMatches = record is null || JsonText.Of(record["name"]) == store.Name;
                stores.Add(
                    new EnvironmentStore(
                        store.ManageId.ToString(CultureInfo.InvariantCulture),
                        store.Name,
                        store.Template,
                        store.Tracking,
                        nameMatches ? JsonText.Of(record?["status"]) : null,
                        (JsonText.Long(record?["dataStoreId"]) ?? store.DataStoreId)?.ToString(
                            CultureInfo.InvariantCulture
                        ),
                        JsonText.Of(record?["databaseName"]) ?? store.DatabaseName,
                        Origin(store),
                        nameMatches
                    )
                );
            }
        }

        return new EnvironmentView(
            Clock.Now(),
            config.TenantName,
            cms,
            dms,
            state,
            stores,
            state.Ok ? board.Selected?.ToString(CultureInfo.InvariantCulture) : null,
            config.ProjectionPageSize
        );
    }

    // -----------------------------------------------------------------------------------------
    // Use a store this demo already created (for example the one preparation made)
    // -----------------------------------------------------------------------------------------

    public async Task UseStoreAsync(OperationContext op, long manageId, CancellationToken cancellationToken)
    {
        await AssertEnvironmentAsync(op, cancellationToken);
        VerifiedStore store = await VerifyStoreAsync(op, manageId, requireCreated: false, cancellationToken);
        OrdinaryRegistration? ordinary =
            store.Status == "Created" && store.DataStoreId is long dataStoreId
                ? await ReadOrdinaryAsync(op, dataStoreId, cancellationToken)
                : null;

        board.Select(manageId);
        board.Update(manageId, story =>
            story with
            {
                Store = Merge(story.Store, store.Tracked, store.Record) with
                {
                    Ordinary = ordinary ?? story.Store?.Ordinary,
                },
            }
        );
        if (store.Status == "Created")
        {
            Mark(manageId, "create");
        }
    }

    // -----------------------------------------------------------------------------------------
    // Create data store: DMS-1437, DMS-1438, DMS-1439
    // -----------------------------------------------------------------------------------------

    public async Task CreateStoreAsync(
        OperationContext op,
        string template,
        CancellationToken cancellationToken
    )
    {
        EnvironmentMarker marker = await AssertEnvironmentAsync(op, cancellationToken);

        // Deleted names stay reserved, so every run needs a fresh name: letters, digits, spaces, underscores.
        string name = $"Demo {template} {DateTime.Now:yyyyMMdd HHmmss}";

        op.Phase("Requesting the data store");
        ServiceResponse accepted = await http.CmsAsync(
            op,
            HttpMethod.Post,
            "/v3/dataStores/manage",
            new JsonObject { ["name"] = name, ["databaseTemplate"] = template },
            new RequestOptions { Observe = r => r.Status == 202 ? "accepted; job queued" : null },
            cancellationToken
        );
        if (accepted.Status != 202)
        {
            throw Unexpected(
                accepted,
                "The managed create",
                202,
                "400 \"disabled\" or 503 \"unavailable\" means provisioning is not configured or not Ready. Run ./Prepare-DemoEnvironment.ps1."
            );
        }

        string jobId = accepted.Text("jobId")
            ?? throw new DemoException("The 202 response carried no jobId.");
        long manageId = ManageIdFrom(accepted.Location)
            ?? throw new DemoException(
                $"The 202 response's Location does not identify a managed record, so the new store '{name}' could not be recorded.",
                "Find it with GET /v3/dataStores/manage and delete it through DELETE /v3/dataStores/manage/{id}."
            );

        // Recorded before anything else can fail, so cleanup always knows about this store.
        stateFile.Update(state => state.AddStore(manageId, name, template, jobId));
        op.Note(
            $"Recorded managed store {manageId} ('{name}') in the demo state as created by this demo.",
            "support"
        );
        TrackedStore tracked = stateFile.Read().Store(manageId)!;
        Accepted acceptedView = new(202, jobId, accepted.Location, accepted.Text("message"), Clock.Now());
        board.Select(manageId);
        board.Update(manageId, _ => new Story(Text(manageId))
        {
            Store = Merge(null, tracked, null) with { Accepted = acceptedView },
        });

        op.Phase("Reading the managed record right after acceptance");
        string recordPath = $"/v3/dataStores/manage/{manageId}";
        ServiceResponse first = await http.CmsAsync(
            op,
            HttpMethod.Get,
            // The Location itself, to show that it is the managed record and not the job.
            SameOriginOrFallback(accepted.Location, recordPath),
            null,
            RecordOptions(null),
            cancellationToken
        );
        ShowRecord(manageId, tracked, first);

        op.Phase("Polling the provisioning job");
        JobOutcome job = await WaitForJobAsync(
            op,
            $"/v3/jobs/{jobId}",
            jobId,
            manageId,
            progress => ShowProgress(manageId, progress),
            cancellationToken
        );

        ServiceResponse record = await http.CmsAsync(
            op,
            HttpMethod.Get,
            recordPath,
            null,
            RecordOptions(null),
            cancellationToken
        );
        ShowRecord(manageId, tracked, record);
        if (job.Status != "Completed")
        {
            throw new DemoException(
                $"The create job ended in {job.Status}: {job.ErrorMessage}",
                "The managed record's status says whether it will retry (CreateFailed) or not (CreateError). The store stays recorded in the demo state."
            );
        }
        if (
            record.Status != 200
            || record.Text("status") != "Created"
            || JsonText.Long((record.Body as JsonObject)?["dataStoreId"]) is not long dataStoreId
        )
        {
            throw new DemoException(
                $"The create job completed, but managed record {manageId} reads HTTP {record.Status}, status '{record.Text("status")}'.",
                "The store stays recorded in the demo state."
            );
        }

        stateFile.Update(state =>
        {
            if (state.StoreNode(manageId) is JsonObject node)
            {
                node["dataStoreId"] = dataStoreId;
                node["databaseName"] = record.Text("databaseName");
            }
        });

        op.Phase("Reading the linked ordinary registration");
        OrdinaryRegistration ordinary = await ReadOrdinaryAsync(op, dataStoreId, cancellationToken);
        board.Update(manageId, story => story with { Store = story.Store! with { Ordinary = ordinary } });

        // Creating a store assigns no client to it. The later steps write and read through the
        // Ed-Fi API as a client of this application, exactly as preparation sets up for its store.
        op.Phase("Creating an Ed-Fi API application for the new store");
        VerifiedStore verified = new(stateFile.Read().Store(manageId)!, (JsonObject)record.Body!);
        Mark(manageId, "create");
        await EnsureDataApplicationAsync(op, verified, marker, cancellationToken);
    }

    // -----------------------------------------------------------------------------------------
    // Explore organizations: DMS-1440
    // -----------------------------------------------------------------------------------------

    public async Task ExploreAsync(OperationContext op, long manageId, CancellationToken cancellationToken)
    {
        await AssertEnvironmentAsync(op, cancellationToken);
        VerifiedStore store = await VerifyStoreAsync(op, manageId, requireCreated: true, cancellationToken);
        long dataStoreId = store.DataStoreId!.Value;

        op.Phase("Reading Discovery");
        Discovery discovery = await DiscoverAsync(op, dataStoreId, cancellationToken);

        op.Phase("Reading the projection page by page");
        OrganizationsView view = await ReadProjectionAsync(
            op,
            discovery,
            dataStoreId,
            config.ProjectionPageSize,
            cancellationToken
        );
        board.Update(manageId, story =>
            story with
            {
                Store = Merge(story.Store, store.Tracked, store.Record),
                Organizations = view,
                Comparison = story.Comparison is null
                    ? null
                    : story.Comparison with
                    {
                        Live = new Snapshot(view.ReadAt, view.Items),
                    },
            }
        );
        Mark(manageId, "explore");
    }

    /// <summary>
    /// The two requests the projection refuses: one without a token, and one from an ordinary
    /// Ed-Fi API client, even one assigned to the data store it asks about.
    /// </summary>
    public async Task ShowRefusalsAsync(
        OperationContext op,
        long manageId,
        CancellationToken cancellationToken
    )
    {
        EnvironmentMarker marker = await AssertEnvironmentAsync(op, cancellationToken);
        VerifiedStore store = await VerifyStoreAsync(op, manageId, requireCreated: true, cancellationToken);
        long dataStoreId = store.DataStoreId!.Value;
        Discovery discovery = await DiscoverAsync(op, dataStoreId, cancellationToken);
        string url = $"{discovery.ProjectionUrl}?dataStoreId={dataStoreId}";

        op.Phase("Asking without a token");
        ServiceResponse anonymous = await http.SendAsync(
            op,
            ServiceHttp.Dms,
            HttpMethod.Get,
            url,
            null,
            null,
            new RequestOptions
            {
                Observe = r => r.Status == 401 ? "refused: no token" : "not refused as expected",
            },
            cancellationToken
        );

        op.Phase("Asking as an ordinary Ed-Fi API client");
        long applicationId = await EnsureDataApplicationAsync(op, store, marker, cancellationToken);
        TemporaryClient client = await CreateClientAsync(
            op,
            applicationId,
            "Demo ordinary client",
            [dataStoreId],
            cancellationToken
        );
        ServiceResponse forbidden;
        try
        {
            string token = await http.GetDmsTokenAsync(
                op,
                discovery.TokenUrl,
                client.Key,
                client.Secret,
                "an ordinary client assigned to this data store",
                cancellationToken
            );
            forbidden = await http.SendAsync(
                op,
                ServiceHttp.Dms,
                HttpMethod.Get,
                url,
                token,
                null,
                new RequestOptions
                {
                    Observe = r =>
                        r.Status == 403 ? "refused: no projection claim" : "not refused as expected",
                },
                cancellationToken
            );
        }
        finally
        {
            await RemoveClientAsync(op, client);
        }

        board.Update(manageId, story =>
            story with
            {
                Refusals =
                [
                    new Check(
                        "No token is refused with 401",
                        anonymous.Status == 401,
                        $"HTTP {anonymous.Status}"
                    ),
                    new Check(
                        "An ordinary Ed-Fi API client, assigned to this very data store, is refused with 403",
                        forbidden.Status == 403,
                        $"HTTP {forbidden.Status}"
                    ),
                ],
            }
        );
    }

    // -----------------------------------------------------------------------------------------
    // Add demo school: DMS-1441
    // -----------------------------------------------------------------------------------------

    public async Task AddSchoolAsync(OperationContext op, long manageId, CancellationToken cancellationToken)
    {
        EnvironmentMarker marker = await AssertEnvironmentAsync(op, cancellationToken);
        VerifiedStore store = await VerifyStoreAsync(op, manageId, requireCreated: true, cancellationToken);
        if (store.Tracked.Template != "Sample")
        {
            throw new DemoException(
                "The demo school is added to a Sample store only.",
                "A Minimal store has no local education agency to attach a school to. Create or select a Sample store."
            );
        }
        long dataStoreId = store.DataStoreId!.Value;

        op.Phase("Reading the published snapshot");
        IReadOnlyList<Organization> published = SnapshotOf(
            await ReadAggregateAsync(op, cancellationToken),
            manageId
        );
        Discovery discovery = await DiscoverAsync(op, dataStoreId, cancellationToken);

        // The district comes from the published snapshot, as in the PowerShell demo. A store that no
        // refresh has published yet has none, so the live projection is asked instead.
        IReadOnlyList<Organization> known = published;
        if (!known.Any(organization => organization.Type == LocalEducationAgency))
        {
            known = board.Get(manageId)?.Organizations?.Items ?? [];
        }
        if (!known.Any(organization => organization.Type == LocalEducationAgency))
        {
            op.Phase("Reading the live projection to find a district");
            known = (await ReadProjectionAsync(op, discovery, dataStoreId, null, cancellationToken)).Items;
        }
        Organization district = known.FirstOrDefault(organization =>
            organization.Type == LocalEducationAgency
        )
            ?? throw new DemoException(
                "The store has no local education agency to attach a school to.",
                "Use a store created from the Sample template."
            );
        if (
            !long.TryParse(district.Id, NumberStyles.None, CultureInfo.InvariantCulture, out long districtId)
            || districtId > long.MaxValue / 1000 - 1
        )
        {
            throw new DemoException(
                $"District {district.Id} leaves no room for a school identifier under it."
            );
        }

        // A new identifier under the district's own range, and a name that shows when it was made.
        HashSet<string> taken = [.. known.Select(o => o.Id), .. published.Select(o => o.Id)];
        long schoolId;
        do
        {
            schoolId = districtId * 1000 + Random.Shared.Next(200, 999);
        } while (taken.Contains(Text(schoolId)));
        string schoolName = $"Demo Day School {DateTime.Now:HHmmss}";
        JsonObject school = new()
        {
            ["schoolId"] = schoolId,
            ["nameOfInstitution"] = schoolName,
            ["localEducationAgencyReference"] = new JsonObject { ["localEducationAgencyId"] = districtId },
            ["educationOrganizationCategories"] = new JsonArray(
                new JsonObject
                {
                    ["educationOrganizationCategoryDescriptor"] =
                        "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School",
                }
            ),
            ["gradeLevels"] = new JsonArray(
                new JsonObject
                {
                    ["gradeLevelDescriptor"] = "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade",
                }
            ),
        };

        long applicationId = await EnsureDataApplicationAsync(op, store, marker, cancellationToken);
        TemporaryClient client = await CreateClientAsync(
            op,
            applicationId,
            "Demo data writer",
            [dataStoreId],
            cancellationToken
        );
        ServiceResponse created;
        try
        {
            string token = await http.GetDmsTokenAsync(
                op,
                discovery.TokenUrl,
                client.Key,
                client.Secret,
                "a short-lived client assigned to this data store",
                cancellationToken
            );

            // The Ed-Fi API routes from its own cached copy of the data store catalog, so a
            // registration the Configuration Service just published can be briefly unknown to it.
            op.Phase("Creating the school through the Ed-Fi API");
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(config.ReadinessTimeoutSeconds);
            while (true)
            {
                created = await http.SendAsync(
                    op,
                    ServiceHttp.Dms,
                    HttpMethod.Post,
                    $"{discovery.DataApiUrl}/ed-fi/schools",
                    token,
                    school,
                    new RequestOptions
                    {
                        CollapseKey = $"school:{schoolId}",
                        Observe = r =>
                            r.Status == 201 ? "school created in DMS"
                            : r.Status is 404 or 503 ? "the Ed-Fi API is not routing to this store yet"
                            : null,
                    },
                    cancellationToken
                );
                if (created.Status is not (404 or 503))
                {
                    break;
                }
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new DemoException(
                        $"The Ed-Fi API still answered HTTP {created.Status} after {config.ReadinessTimeoutSeconds} s.",
                        "The Ed-Fi API reloads its data store catalog on the first request after CacheSettings:DataStoreCacheExpirationSeconds (600 s by default); 'docker restart ed-fi-api' reloads it now."
                    );
                }
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        finally
        {
            await RemoveClientAsync(op, client);
        }
        if (created.Status != 201)
        {
            throw Unexpected(
                created,
                $"POST /data/ed-fi/schools ({schoolId})",
                201,
                "The runtime role needs write access to the store, and the application must be assigned to it."
            );
        }

        op.Phase("Comparing the published snapshot with live data");
        IReadOnlyList<Organization> unchanged = SnapshotOf(
            await ReadAggregateAsync(op, cancellationToken),
            manageId
        );
        string snapshotAt = Clock.Now();
        bool alreadyPublished = unchanged.Any(organization => organization.Id == Text(schoolId));
        if (alreadyPublished)
        {
            op.Note("A scheduled refresh ran between the two requests and already published the school.");
        }

        // The school exists from here on, whatever the live read below does. It is recorded first,
        // so a failed read cannot lose it; the live column then says it was not read.
        board.Update(manageId, story =>
            story with
            {
                School = new SchoolView(
                    Text(schoolId),
                    schoolName,
                    district.Id,
                    district.Name,
                    Clock.Now(),
                    alreadyPublished
                ),
                Comparison = new ComparisonView(
                    new Snapshot(snapshotAt, unchanged),
                    null,
                    null,
                    null,
                    [],
                    null
                ),
            }
        );
        Mark(manageId, "school");

        OrganizationsView live = await ReadProjectionAsync(
            op,
            discovery,
            dataStoreId,
            null,
            cancellationToken
        );
        if (live.Items.All(organization => organization.Id != Text(schoolId)))
        {
            op.Warn($"The live projection read does not list the new school {schoolId}.");
        }

        board.Update(manageId, story =>
            story with
            {
                Organizations = live,
                Comparison = story.Comparison! with { Live = new Snapshot(live.ReadAt, live.Items) },
            }
        );
    }

    // -----------------------------------------------------------------------------------------
    // Refresh snapshot: DMS-1437, DMS-1441
    // -----------------------------------------------------------------------------------------

    public async Task RefreshStoreAsync(
        OperationContext op,
        long manageId,
        CancellationToken cancellationToken
    )
    {
        await AssertEnvironmentAsync(op, cancellationToken);
        VerifiedStore store = await VerifyStoreAsync(op, manageId, requireCreated: true, cancellationToken);
        long dataStoreId = store.DataStoreId!.Value;

        op.Phase("Reading the published snapshot before the refresh");
        Snapshot before = new(
            Clock.Now(),
            SnapshotOf(await ReadAggregateAsync(op, cancellationToken), manageId)
        );
        Snapshot? live = board.Get(manageId)?.Comparison?.Live;

        op.Phase("Requesting the refresh");
        ServiceResponse accepted = await http.CmsAsync(
            op,
            HttpMethod.Post,
            $"/v3/dataStores/{dataStoreId}/edOrgs/refresh",
            null,
            new RequestOptions { Observe = r => r.Status == 202 ? "accepted; job queued" : null },
            cancellationToken
        );
        if (accepted.Status != 202)
        {
            throw Unexpected(accepted, "The refresh request", 202);
        }
        string jobId = accepted.Text("jobId")
            ?? throw new DemoException("The 202 response carried no jobId.");
        Accepted acceptedView = new(202, jobId, accepted.Location, accepted.Text("message"), Clock.Now());
        board.Update(manageId, story =>
            story with
            {
                Comparison = new ComparisonView(before, live, null, acceptedView, [], null),
            }
        );

        op.Phase("Polling the refresh job");
        JobOutcome job = await WaitForJobAsync(
            op,
            // For a refresh, Location is the job status route.
            SameOriginOrFallback(accepted.Location, $"/v3/jobs/{jobId}"),
            jobId,
            null,
            progress =>
                board.Update(manageId, story =>
                    story with
                    {
                        Comparison = story.Comparison! with { JobStatuses = progress.JobStatuses },
                    }
                ),
            cancellationToken
        );

        op.Phase("Reading the published snapshot after the refresh");
        IReadOnlyList<Organization> after = SnapshotOf(
            await ReadAggregateAsync(op, cancellationToken),
            manageId
        );
        if (job.Status != "Completed")
        {
            board.Update(manageId, story =>
                story with
                {
                    Comparison = story.Comparison! with
                    {
                        Note =
                            $"The refresh job ended in {job.Status}. The aggregate still serves {after.Count} organizations for this store.",
                    },
                }
            );
            throw new DemoException(
                $"The refresh job ended in {job.Status}: {job.ErrorMessage}",
                "errorMessage is a fixed text naming the category; EducationOrganizationTargetRefreshFailed in 'docker logs ed-fi-api-config-service' has the detail. A 403 from DMS usually means the Ed-Fi API has not loaded the reader claim set: 'docker restart ed-fi-api'."
            );
        }

        board.Update(manageId, story =>
            story with
            {
                Comparison = story.Comparison! with { After = new Snapshot(Clock.Now(), after) },
            }
        );
        Mark(manageId, "refresh");
    }

    public async Task RefreshAllAsync(OperationContext op, CancellationToken cancellationToken)
    {
        await AssertEnvironmentAsync(op, cancellationToken);

        op.Phase("Reading the tenant aggregate before the refresh");
        JsonObject before = await ReadAggregateAsync(op, cancellationToken);
        string beforeAt = Clock.Now();

        op.Phase("Requesting a refresh of every data store");
        ServiceResponse accepted = await http.CmsAsync(
            op,
            HttpMethod.Post,
            "/v3/dataStores/edOrgs/refresh",
            null,
            new RequestOptions { Observe = r => r.Status == 202 ? "accepted; one job for the tenant" : null },
            cancellationToken
        );
        if (accepted.Status != 202)
        {
            throw Unexpected(accepted, "The refresh-all request", 202);
        }
        string jobId = accepted.Text("jobId")
            ?? throw new DemoException("The 202 response carried no jobId.");
        Accepted acceptedView = new(202, jobId, accepted.Location, accepted.Text("message"), Clock.Now());

        op.Phase("Polling the refresh job");
        JobOutcome job = await WaitForJobAsync(
            op,
            SameOriginOrFallback(accepted.Location, $"/v3/jobs/{jobId}"),
            jobId,
            null,
            null,
            cancellationToken
        );

        op.Phase("Reading the tenant aggregate after the refresh");
        JsonObject after = await ReadAggregateAsync(op, cancellationToken);
        Dictionary<string, int> countsBefore = JsonText
            .Objects(before["dataStores"])
            .ToDictionary(RowKey, entry => JsonText.Objects(entry["educationOrganizations"]).Count());
        board.Tenant = new TenantView(
            Clock.Now(),
            JsonText.Of(after["name"]) ?? config.TenantName,
            acceptedView,
            job.JobStatuses,
            [
                .. JsonText
                    .Objects(after["dataStores"])
                    .Select(entry => new TenantStoreRow(
                        JsonText.Of(entry["id"]),
                        JsonText.Of(entry["dataStoreManageId"]),
                        JsonText.Of(entry["name"]),
                        JsonText.Of(entry["status"]),
                        JsonText.Of(entry["databaseTemplate"]),
                        countsBefore.TryGetValue(RowKey(entry), out int count) ? count : null,
                        JsonText.Objects(entry["educationOrganizations"]).Count()
                    )),
            ]
        );

        // The selected store was refreshed too, so its comparison is brought up to date.
        if (board.Selected is long selected && stateFile.Read().Store(selected) is { IsLive: true })
        {
            board.Update(selected, story =>
                story with
                {
                    Comparison = new ComparisonView(
                        new Snapshot(beforeAt, SnapshotOf(before, selected)),
                        story.Comparison?.Live,
                        job.Status == "Completed"
                            ? new Snapshot(Clock.Now(), SnapshotOf(after, selected))
                            : null,
                        acceptedView,
                        job.JobStatuses,
                        null
                    ),
                }
            );
            if (job.Status == "Completed")
            {
                Mark(selected, "refresh");
            }
        }

        if (job.Status != "Completed")
        {
            throw new DemoException(
                $"The refresh-all job ended in {job.Status}: {job.ErrorMessage}",
                "Error here means 'not confirmed complete': stores that were read are published, and the others keep their previous snapshot."
            );
        }
    }

    // -----------------------------------------------------------------------------------------
    // Delete data store: DMS-1438, DMS-1439
    // -----------------------------------------------------------------------------------------

    public async Task DeleteStoreAsync(
        OperationContext op,
        long manageId,
        string confirmedName,
        CancellationToken cancellationToken
    )
    {
        await AssertEnvironmentAsync(op, cancellationToken);

        DemoState state = stateFile.Read();
        TrackedStore tracked = state.Store(manageId) is { IsLive: true } live
            ? live
            : throw NotRecorded(manageId);
        if (!string.Equals(tracked.Name, confirmedName, StringComparison.Ordinal))
        {
            throw new DemoException(
                "The confirmation does not name the store the demo state records under that ID.",
                "Nothing was deleted. Reload the page and select the store again."
            );
        }
        TrackedResource? application = tracked.DataApplicationId is long applicationId
            ? state.Applications.FirstOrDefault(candidate => candidate.Id == applicationId)
            : null;

        // A new attempt starts from a clean slate: what an earlier attempt observed is not carried over.
        board.Update(manageId, story => story with { Deletion = null });

        op.Phase("Verifying the store is the one this demo created");
        string recordPath = $"/v3/dataStores/manage/{manageId}";
        ServiceResponse record = await http.CmsAsync(
            op,
            HttpMethod.Get,
            recordPath,
            null,
            RecordOptions(tracked.Name),
            cancellationToken
        );
        if (record.Status == 404)
        {
            // Confirmed absence. A managed record is never purged, so this is recorded as absent, not deleted.
            SetTracking(manageId, "absent");
            op.Note($"This catalog has no managed record {manageId}; recorded as absent, not as deleted.");
            board.Update(manageId, story =>
                story with
                {
                    Deletion = new DeletionView(null, [], [], null, null, null, null, "absent"),
                }
            );
            return;
        }
        if (record.Status != 200 || record.Body is not JsonObject body)
        {
            throw Unexpected(
                record,
                $"Reading managed record {manageId} before deleting it",
                200,
                "The store stays recorded; run the step again once the Configuration Service answers."
            );
        }
        if (!string.Equals(JsonText.Of(body["name"]), tracked.Name, StringComparison.Ordinal))
        {
            throw Stale(
                $"Managed record {manageId} is '{JsonText.Of(body["name"])}', not the recorded '{tracked.Name}'."
            );
        }
        ShowRecord(manageId, tracked, record);
        string? status = JsonText.Of(body["status"]);
        if (status == "Deleted")
        {
            SetTracking(manageId, "deleted");
            op.Note($"Managed record {manageId} is already Deleted; recorded as deleted.");
            board.Update(manageId, story =>
                story with
                {
                    Deletion = new DeletionView(null, [], [], "Deleted", null, null, null, "already-deleted"),
                }
            );
            return;
        }
        if (status != "Created")
        {
            throw new DemoException(
                $"'{tracked.Name}' is {status}; only a Created store can be deleted.",
                "It stays recorded, for an operator to look at. CreateFailed and DeleteFailed retry on their own; CreateError and DeleteError need investigation."
            );
        }
        long? dataStoreId = JsonText.Long(body["dataStoreId"]);

        op.Phase("Requesting the managed delete");
        ServiceResponse accepted = await http.CmsAsync(
            op,
            HttpMethod.Delete,
            recordPath,
            null,
            new RequestOptions
            {
                Observe = r =>
                    r.Status != 202 ? null
                    : r.Location is null ? "accepted; job ID in the body, no Location"
                    : "accepted; unexpected Location header",
            },
            cancellationToken
        );
        if (accepted.Status != 202)
        {
            throw Unexpected(
                accepted,
                "The managed delete",
                202,
                "The store stays recorded; run the step again to retry."
            );
        }
        string jobId = accepted.Text("jobId")
            ?? throw new DemoException("The 202 response carried no jobId.", "The store stays recorded.");
        Accepted acceptedView = new(202, jobId, accepted.Location, accepted.Text("message"), Clock.Now());
        board.Update(manageId, story =>
            story with
            {
                Deletion = new DeletionView(acceptedView, [], [], null, null, null, null, "in-progress"),
            }
        );

        op.Phase("Polling the delete job");
        JobOutcome job = await WaitForJobAsync(
            op,
            $"/v3/jobs/{jobId}",
            jobId,
            manageId,
            progress =>
            {
                ShowProgress(manageId, progress);
                board.Update(manageId, story =>
                    story with
                    {
                        Deletion = story.Deletion! with
                        {
                            JobStatuses = progress.JobStatuses,
                            RecordStatuses = progress.RecordStatuses,
                        },
                    }
                );
            },
            cancellationToken
        );
        if (job.Status != "Completed")
        {
            throw new DemoException(
                $"The delete job ended in {job.Status}: {job.ErrorMessage}",
                "The store stays recorded; its status says whether it will retry (DeleteFailed) or not (DeleteError)."
            );
        }

        op.Phase("Reading what remains after the delete");
        ServiceResponse tombstone = await http.CmsAsync(
            op,
            HttpMethod.Get,
            recordPath,
            null,
            RecordOptions(null),
            cancellationToken
        );
        ShowRecord(manageId, tracked, tombstone);
        if (tombstone.Status != 200 || tombstone.Text("status") != "Deleted")
        {
            throw new DemoException(
                $"The delete job completed, but managed record {manageId} reads HTTP {tombstone.Status}, status '{tombstone.Text("status")}'.",
                "The store stays recorded as live; run the step again."
            );
        }

        // Only now, with the deletion confirmed, does the store stop being tracked as live.
        SetTracking(manageId, "deleted");
        op.Note(
            $"Deletion confirmed; managed store {manageId} is now recorded as deleted in the demo state.",
            "support"
        );
        board.Update(manageId, story =>
            story with
            {
                Deletion = story.Deletion! with { TombstoneStatus = "Deleted", Outcome = "deleted" },
            }
        );
        Mark(manageId, "delete");

        if (dataStoreId is long ordinaryId)
        {
            ServiceResponse ordinary = await http.CmsAsync(
                op,
                HttpMethod.Get,
                $"/v3/dataStores/{ordinaryId}",
                null,
                new RequestOptions
                {
                    Observe = r =>
                        r.Status == 404
                            ? "the ordinary registration is gone"
                            : "the ordinary registration still answers",
                },
                cancellationToken
            );
            board.Update(manageId, story =>
                story with
                {
                    Deletion = story.Deletion! with { OrdinaryStatus = ordinary.Status },
                }
            );
            if (ordinary.Status != 404)
            {
                op.Warn(
                    $"The ordinary registration {ordinaryId} answered HTTP {ordinary.Status} after the delete; 404 was expected."
                );
            }
        }

        // The physical database name stays reserved: the same name and template are refused.
        op.Phase("Asking for the same name again");
        ServiceResponse again = await http.CmsAsync(
            op,
            HttpMethod.Post,
            "/v3/dataStores/manage",
            new JsonObject { ["name"] = tracked.Name, ["databaseTemplate"] = tracked.Template },
            new RequestOptions
            {
                Observe = r => r.Status == 400 ? "refused: the database name stays reserved" : null,
            },
            cancellationToken
        );
        if (again.Status == 202 && ManageIdFrom(again.Location) is long unexpected)
        {
            // Not what the contract says. Whatever was created is recorded, so cleanup can delete it.
            stateFile.Update(s =>
                s.AddStore(unexpected, tracked.Name, tracked.Template, again.Text("jobId") ?? "")
            );
            op.Warn(
                $"Reusing the name was accepted, which the contract does not allow. The new store {unexpected} is recorded in the demo state so it can be deleted."
            );
        }
        Check nameReuse = new(
            "Creating the same name and template again is refused with 400",
            again.Status == 400,
            $"HTTP {again.Status}{ServiceHttp.ProblemText(again)}"
        );
        board.Update(manageId, story =>
            story with
            {
                Deletion = story.Deletion! with { NameReuse = nameReuse },
            }
        );

        if (application is not null)
        {
            op.Phase("Removing the Ed-Fi API application created for the store");
            string outcome = await RemoveTrackedAsync(op, "applications", application, cancellationToken);
            board.Update(manageId, story =>
                story with
                {
                    Deletion = story.Deletion! with { ApplicationOutcome = outcome },
                }
            );
            if (outcome is not ("Deleted" or "Absent"))
            {
                op.Warn(
                    $"Application {application.Id} ('{application.Name}') was not removed ({outcome}). It stays recorded; ./99-Cleanup.ps1 retries."
                );
            }
        }
    }

    // -----------------------------------------------------------------------------------------
    // Safeguards
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Confirms the state file belongs to the catalog behind cmsBaseUrl before anything acts on the
    /// identifiers in it: the marker vendor preparation recorded must still be there, by name.
    /// </summary>
    private async Task<EnvironmentMarker> AssertEnvironmentAsync(
        OperationContext? op,
        CancellationToken cancellationToken
    )
    {
        if (stateFile.Read().Environment is not EnvironmentMarker marker)
        {
            throw stateFile.Exists
                ? Stale("The state file records no environment.")
                : new DemoException(
                    "There is no demo state yet.",
                    "Run ./Prepare-DemoEnvironment.ps1 first."
                );
        }

        bool IsMarker(ServiceResponse r) =>
            r.Status == 200 && string.Equals(r.Text("company"), marker.Company, StringComparison.Ordinal);

        ServiceResponse response = await http.CmsAsync(
            op,
            HttpMethod.Get,
            $"/v3/vendors/{marker.VendorId}",
            null,
            new RequestOptions
            {
                Tone = "support",
                Observe = r =>
                    IsMarker(r) ? "environment marker verified" : "environment marker NOT verified",
            },
            cancellationToken
        );
        if (IsMarker(response))
        {
            return marker;
        }
        if (response.Status is 200 or 404)
        {
            throw Stale($"The environment marker (vendor {marker.VendorId}) is not in this catalog.");
        }
        throw new DemoException(
            $"Could not verify the demo environment: GET /v3/vendors/{marker.VendorId} answered HTTP {response.Status}{ServiceHttp.ProblemText(response)}.",
            "Nothing was changed."
        );
    }

    /// <summary>
    /// A store is acted on only when the state records it as live and the managed record with that
    /// id still carries the recorded name.
    /// </summary>
    private async Task<VerifiedStore> VerifyStoreAsync(
        OperationContext op,
        long manageId,
        bool requireCreated,
        CancellationToken cancellationToken
    )
    {
        TrackedStore tracked = stateFile.Read().Store(manageId) is { IsLive: true } live
            ? live
            : throw NotRecorded(manageId);

        ServiceResponse response = await http.CmsAsync(
            op,
            HttpMethod.Get,
            $"/v3/dataStores/manage/{manageId}",
            null,
            RecordOptions(tracked.Name),
            cancellationToken
        );
        if (response.Status == 404)
        {
            throw new DemoException(
                $"This catalog has no managed record {manageId}.",
                "Nothing was changed. 'Delete data store' (or ./99-Cleanup.ps1) records it as absent."
            );
        }
        if (response.Status != 200 || response.Body is not JsonObject record)
        {
            throw Unexpected(response, $"Reading managed record {manageId}", 200, "Nothing was changed.");
        }
        if (!string.Equals(JsonText.Of(record["name"]), tracked.Name, StringComparison.Ordinal))
        {
            throw Stale(
                $"Managed record {manageId} is '{JsonText.Of(record["name"])}', not the recorded '{tracked.Name}'."
            );
        }

        VerifiedStore verified = new(tracked, record);
        if (requireCreated && (verified.Status != "Created" || verified.DataStoreId is null))
        {
            throw new DemoException(
                $"'{tracked.Name}' is {verified.Status}, not Created.",
                "This step needs a provisioned store. Create one, or select another."
            );
        }

        // What an interrupted create could not record is filled in from the verified record.
        if (tracked.DataStoreId is null && verified.DataStoreId is long dataStoreId)
        {
            stateFile.Update(state =>
            {
                if (state.StoreNode(manageId) is JsonObject node)
                {
                    node["dataStoreId"] = dataStoreId;
                    node["databaseName"] = JsonText.Of(record["databaseName"]);
                }
            });
            verified = new VerifiedStore(stateFile.Read().Store(manageId)!, record);
        }
        return verified;
    }

    private async Task VerifyApplicationAsync(
        OperationContext op,
        TrackedResource application,
        CancellationToken cancellationToken
    )
    {
        ServiceResponse response = await http.CmsAsync(
            op,
            HttpMethod.Get,
            $"/v3/applications/{application.Id}",
            null,
            new RequestOptions
            {
                Tone = "support",
                Observe = r =>
                    r.Text("applicationName") == application.Name
                        ? "application name matches the demo state"
                        : null,
            },
            cancellationToken
        );
        if (response.Status == 404)
        {
            throw new DemoException(
                $"Application {application.Id} ('{application.Name}') no longer exists.",
                "Run ./Prepare-DemoEnvironment.ps1."
            );
        }
        if (response.Status != 200)
        {
            throw Unexpected(response, $"Reading application {application.Id}", 200, "Nothing was changed.");
        }
        if (!string.Equals(response.Text("applicationName"), application.Name, StringComparison.Ordinal))
        {
            throw Stale(
                $"/v3/applications/{application.Id} is not the application this demo recorded ('{application.Name}')."
            );
        }
    }

    /// <summary>
    /// Deletes one API client or application the state records, and returns what happened:
    /// Deleted, Absent (already gone), or "Failed: reason". The record is dropped from the state
    /// only for Deleted and Absent, so a failure can be retried. Before deleting, the resource is
    /// read back and must still carry the recorded name.
    /// </summary>
    private async Task<string> RemoveTrackedAsync(
        OperationContext op,
        string kind,
        TrackedResource resource,
        CancellationToken cancellationToken
    )
    {
        string path = $"/v3/{kind}/{resource.Id}";
        string nameMember = kind == "applications" ? "applicationName" : "name";

        ServiceResponse current = await http.CmsAsync(
            op,
            HttpMethod.Get,
            path,
            null,
            RequestOptions.Support,
            cancellationToken
        );
        if (
            current.Status == 200
            && (
                JsonText.Long((current.Body as JsonObject)?["id"]) != resource.Id
                || !string.Equals(current.Text(nameMember), resource.Name, StringComparison.Ordinal)
            )
        )
        {
            throw Stale($"{path} is not the resource this demo recorded ('{resource.Name}').");
        }

        string outcome;
        switch (current.Status)
        {
            case 404:
                outcome = "Absent";
                break;
            case 200:
                ServiceResponse deleted = await http.CmsAsync(
                    op,
                    HttpMethod.Delete,
                    path,
                    null,
                    RequestOptions.Support,
                    cancellationToken
                );
                outcome = deleted.Status switch
                {
                    204 => "Deleted",
                    404 => "Absent",
                    _ => $"Failed: DELETE answered HTTP {deleted.Status}{ServiceHttp.ProblemText(deleted)}",
                };
                break;
            default:
                outcome = $"Failed: GET answered HTTP {current.Status}{ServiceHttp.ProblemText(current)}";
                break;
        }

        if (outcome is "Deleted" or "Absent")
        {
            stateFile.Update(state => state.Untrack(kind, resource.Id));
        }
        return outcome;
    }

    // -----------------------------------------------------------------------------------------
    // Applications and short-lived clients
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// The Ed-Fi API application assigned to a store, created under the environment's marker vendor
    /// and recorded with its name, as preparation does for its own store.
    /// </summary>
    private async Task<long> EnsureDataApplicationAsync(
        OperationContext op,
        VerifiedStore store,
        EnvironmentMarker marker,
        CancellationToken cancellationToken
    )
    {
        DemoState state = stateFile.Read();
        if (
            state.Store(store.ManageId)?.DataApplicationId is long existing
            && state.Applications.FirstOrDefault(candidate => candidate.Id == existing)
                is TrackedResource recorded
        )
        {
            await VerifyApplicationAsync(op, recorded, cancellationToken);
            return existing;
        }

        string name = $"DMS Demo Data Client {marker.Id}-{store.ManageId}";
        ServiceResponse created = await http.CmsAsync(
            op,
            HttpMethod.Post,
            "/v3/applications",
            new JsonObject
            {
                ["vendorId"] = marker.VendorId,
                ["applicationName"] = name,
                ["claimSetName"] = config.DataClaimSetName,
                ["educationOrganizationIds"] = new JsonArray(),
                ["dataStoreIds"] = new JsonArray(store.DataStoreId!.Value),
            },
            new RequestOptions
            {
                Tone = "support",
                Observe = r => r.Status == 201 ? "application created (key and secret not kept)" : null,
            },
            cancellationToken
        );
        if (created.Status != 201 || JsonText.Long((created.Body as JsonObject)?["id"]) is not long id)
        {
            throw Unexpected(
                created,
                $"Creating the Ed-Fi API application '{name}' for the store",
                201,
                "The store itself is fine. 'Add demo school' tries this again."
            );
        }

        stateFile.Update(s =>
        {
            if (s.StoreNode(store.ManageId) is JsonObject node)
            {
                node["dataApplicationId"] = id;
            }
            s.Track("applications", new TrackedResource(id, name));
        });
        return id;
    }

    /// <summary>
    /// Creates a short-lived API client under an existing application. Its key and secret stay in
    /// memory; its id and unique name are recorded so a later run can prove the id still means it.
    /// </summary>
    private async Task<TemporaryClient> CreateClientAsync(
        OperationContext op,
        long applicationId,
        string purpose,
        long[] dataStoreIds,
        CancellationToken cancellationToken
    )
    {
        string name = $"{purpose} {Guid.NewGuid().ToString("N")[..8]}";
        ServiceResponse created = await http.CmsAsync(
            op,
            HttpMethod.Post,
            "/v3/apiClients",
            new JsonObject
            {
                ["applicationId"] = applicationId,
                ["name"] = name,
                ["isApproved"] = true,
                ["dataStoreIds"] = new JsonArray([.. dataStoreIds.Select(id => (JsonNode)id)]),
            },
            new RequestOptions
            {
                Tone = "support",
                Observe = r =>
                    r.Status == 201 ? "short-lived client created (key and secret not shown)" : null,
            },
            cancellationToken
        );
        if (
            created.Status != 201
            || JsonText.Long((created.Body as JsonObject)?["id"]) is not long id
            || created.Text("key") is not string key
            || created.Text("secret") is not string secret
        )
        {
            throw Unexpected(
                created,
                $"Creating an API client under application {applicationId}",
                201,
                "Run ./Prepare-DemoEnvironment.ps1 if the application no longer exists."
            );
        }

        stateFile.Update(state => state.Track("apiClients", new TrackedResource(id, name)));
        return new TemporaryClient(id, name, key, secret);
    }

    /// <summary>
    /// Deletes a short-lived client. If the delete is not confirmed, the client stays recorded and a
    /// warning says so; 99-Cleanup.ps1 retries it. Never throws: it runs while another outcome,
    /// possibly a failure, is on its way to the presenter.
    /// </summary>
    private async Task RemoveClientAsync(OperationContext op, TemporaryClient client)
    {
        using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(30));
        string outcome;
        try
        {
            outcome = await RemoveTrackedAsync(
                op,
                "apiClients",
                new TrackedResource(client.Id, client.Name),
                cleanup.Token
            );
        }
        catch (Exception e) when (e is DemoException or OperationCanceledException)
        {
            outcome = $"Failed: {e.Message}";
        }
        if (outcome is not ("Deleted" or "Absent"))
        {
            op.Warn(
                $"Temporary API client {client.Id} was not removed ({outcome}). It stays recorded; ./99-Cleanup.ps1 retries."
            );
        }
    }

    // -----------------------------------------------------------------------------------------
    // Discovery, the projection and the aggregate
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Reads Discovery and resolves the advertised URLs for one data store. Discovery leaves a
    /// {name} placeholder for each route qualifier the request did not supply; a reader fills each
    /// one from the data store's context of that name. No path is built here.
    /// </summary>
    private async Task<Discovery> DiscoverAsync(
        OperationContext op,
        long dataStoreId,
        CancellationToken cancellationToken
    )
    {
        ServiceResponse discovery = await http.SendAsync(
            op,
            ServiceHttp.Dms,
            HttpMethod.Get,
            $"{config.DmsBaseUrl}/",
            null,
            null,
            new RequestOptions
            {
                Observe = r =>
                    ContractVersions(r) is { Count: > 0 } versions
                        ? $"Discovery advertises {string.Join(", ", versions)}"
                        : null,
            },
            cancellationToken
        );
        if (discovery.Status != 200)
        {
            throw Unexpected(discovery, "Ed-Fi API Discovery", 200);
        }

        JsonObject? urls = JsonText.Member(discovery.Body, "urls");
        string? projection = JsonText.Of(urls?["educationOrganizationProjection"]);
        string? token = JsonText.Of(urls?["oauth"]);
        string? data = JsonText.Of(urls?["dataManagementApi"]);
        if (
            projection is null
            || token is null
            || data is null
            || !ContractVersions(discovery).Contains(ContractVersion)
        )
        {
            throw new DemoException(
                $"Discovery does not advertise {ContractVersion} with its endpoint and token URL.",
                "This Ed-Fi API build does not serve the DMS-1440 projection."
            );
        }

        ServiceResponse ordinary = await http.CmsAsync(
            op,
            HttpMethod.Get,
            $"/v3/dataStores/{dataStoreId}",
            null,
            RequestOptions.Support,
            cancellationToken
        );
        foreach (JsonObject context in JsonText.Objects((ordinary.Body as JsonObject)?["dataStoreContexts"]))
        {
            string placeholder = $"{{{JsonText.Of(context["contextKey"])}}}";
            string value = JsonText.Of(context["contextValue"]) ?? "";
            projection = projection.Replace(placeholder, value, StringComparison.Ordinal);
            token = token.Replace(placeholder, value, StringComparison.Ordinal);
            data = data.Replace(placeholder, value, StringComparison.Ordinal);
        }
        if ($"{projection}{token}{data}".Contains('{'))
        {
            throw new DemoException(
                $"The advertised endpoint for data store {dataStoreId} has an unresolved route qualifier: {projection}",
                "The data store needs a context for each placeholder."
            );
        }
        return new Discovery(projection, token, data.TrimEnd('/'));
    }

    /// <summary>
    /// Reads one data store's projection the way the Configuration Service's reader does: a
    /// dedicated credential, then pages following the opaque nextCursor until it is null.
    /// </summary>
    private async Task<OrganizationsView> ReadProjectionAsync(
        OperationContext op,
        Discovery discovery,
        long dataStoreId,
        int? pageSize,
        CancellationToken cancellationToken
    )
    {
        TrackedResource reader = stateFile.Read().ReaderApplication
            ?? throw new DemoException(
                "The demo state records no reader application.",
                "Run ./Prepare-DemoEnvironment.ps1."
            );
        await VerifyApplicationAsync(op, reader, cancellationToken);

        TemporaryClient client = await CreateClientAsync(
            op,
            reader.Id,
            "Demo projection reader",
            [],
            cancellationToken
        );
        try
        {
            string token = await http.GetDmsTokenAsync(
                op,
                discovery.TokenUrl,
                client.Key,
                client.Secret,
                "the dedicated reader credential",
                cancellationToken
            );

            List<Organization> items = [];
            string? cursor = null;
            string? contractVersion = null;
            int requests = 0;
            bool echoes = true;
            bool noStore = true;
            bool fullPages = true;
            do
            {
                requests++;
                int number = requests;
                string url =
                    $"{discovery.ProjectionUrl}?dataStoreId={dataStoreId}"
                    + (pageSize is int limit ? $"&limit={limit}" : "")
                    + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
                ServiceResponse page = await http.SendAsync(
                    op,
                    ServiceHttp.Dms,
                    HttpMethod.Get,
                    url,
                    token,
                    null,
                    new RequestOptions
                    {
                        Observe = r =>
                            r.Status != 200
                                ? null
                                : $"page {number}: {JsonText.Objects((r.Body as JsonObject)?["items"]).Count()} items, nextCursor {(r.Text("nextCursor") is null ? "null (end of the set)" : "opaque")}",
                    },
                    cancellationToken
                );
                if (page.Status != 200)
                {
                    throw Unexpected(
                        page,
                        $"Projection page {requests}",
                        200,
                        "403 usually means the Ed-Fi API has not loaded the reader claim set: 'docker restart ed-fi-api'."
                    );
                }

                List<Organization> pageItems =
                [
                    .. JsonText.Objects((page.Body as JsonObject)?["items"]).Select(ToOrganization),
                ];
                items.AddRange(pageItems);
                cursor = page.Text("nextCursor");
                contractVersion = page.Text("contractVersion");
                echoes &= contractVersion == ContractVersion && page.Text("dataStoreId") == Text(dataStoreId);
                noStore &= page.CacheControl == "no-store";
                if (cursor is not null && pageSize is int expected)
                {
                    fullPages &= pageItems.Count == expected;
                }
            } while (cursor is not null && requests < MaximumProjectionPages);

            // The bound was reached with more to read. An incomplete set is never returned as a
            // result, so whatever the page showed before, a complete read, stays as it was.
            if (cursor is not null)
            {
                string pageSizeSource = pageSize is int configured
                    ? $"projectionPageSize in demo-config.json (now {configured})"
                    : "the Ed-Fi API's default page size";
                throw new DemoException(
                    $"The projection read for data store {dataStoreId} stopped after {MaximumProjectionPages} pages "
                        + $"({items.Count} organizations) with a nextCursor still remaining. The set is incomplete, so it is not shown.",
                    $"The dashboard reads at most {MaximumProjectionPages} pages per read. This store holds more than that at {pageSizeSource}. "
                        + "Raise projectionPageSize in demo-config.json, restart the dashboard, and run the step again. Results from an earlier complete read are unchanged."
                );
            }

            // Identifiers are compared as 64-bit integers and carried as their exact digits.
            List<long?> ids =
            [
                .. items.Select(item =>
                    long.TryParse(
                        item.Id,
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out long id
                    )
                        ? id
                        : (long?)null
                ),
            ];
            HashSet<string> known = [.. items.Select(item => item.Id)];
            List<Check> checks =
            [
                new("Each page echoes the contract version and the data store ID", echoes),
                new("Responses carry Cache-Control: no-store", noStore),
                new(
                    "Every identifier is a 64-bit integer, carried digit for digit",
                    ids.All(id => id is not null)
                ),
                new(
                    "Items are strictly ascending by educationOrganizationId across pages",
                    ids.Zip(ids.Skip(1), (previous, next) => previous < next).All(ascending => ascending)
                ),
                new(
                    "Every parentId names another organization in the same set",
                    items.All(item => item.ParentId is null || known.Contains(item.ParentId))
                ),
            ];
            if (pageSize is int size && requests > 1)
            {
                checks.Insert(2, new Check($"A page with a nextCursor is full ({size} items)", fullPages));
            }

            return new OrganizationsView(
                Clock.Now(),
                discovery.ProjectionUrl,
                contractVersion,
                requests,
                pageSize,
                items,
                checks
            );
        }
        finally
        {
            await RemoveClientAsync(op, client);
        }
    }

    private async Task<JsonObject> ReadAggregateAsync(
        OperationContext op,
        CancellationToken cancellationToken
    )
    {
        ServiceResponse response = await http.CmsAsync(
            op,
            HttpMethod.Get,
            $"/v3/tenants/{Uri.EscapeDataString(config.TenantName)}/dataStores/edOrgs",
            null,
            new RequestOptions
            {
                Observe = r =>
                    r.Status == 200 ? "published snapshots, as of the last successful refresh" : null,
            },
            cancellationToken
        );
        return response.Status == 200 && response.Body is JsonObject body
            ? body
            : throw Unexpected(response, "The tenant aggregate", 200);
    }

    private static IReadOnlyList<Organization> SnapshotOf(JsonObject aggregate, long manageId) =>
        [
            .. JsonText
                .Objects(
                    JsonText
                        .Objects(aggregate["dataStores"])
                        .FirstOrDefault(entry => JsonText.Long(entry["dataStoreManageId"]) == manageId)
                        ?["educationOrganizations"]
                )
                .Select(ToOrganization),
        ];

    private async Task<OrdinaryRegistration> ReadOrdinaryAsync(
        OperationContext op,
        long dataStoreId,
        CancellationToken cancellationToken
    )
    {
        ServiceResponse response = await http.CmsAsync(
            op,
            HttpMethod.Get,
            $"/v3/dataStores/{dataStoreId}",
            null,
            new RequestOptions
            {
                Observe = r => r.Status == 200 ? "the ordinary registration the Ed-Fi API routes by" : null,
            },
            cancellationToken
        );
        if (response.Status != 200)
        {
            throw Unexpected(response, $"The ordinary data store {dataStoreId}", 200);
        }
        // Only these members are passed on; the registration's connection string never leaves the backend.
        return new OrdinaryRegistration(
            Text(dataStoreId),
            response.Text("name"),
            response.Text("dataStoreType"),
            response.Text("provider")
        );
    }

    // -----------------------------------------------------------------------------------------
    // Bounded polling
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Polls the job until it is Completed or Error, and returns the statuses observed. With a
    /// managed record id, the record's lifecycle status is read beside each poll. A fast job can
    /// skip intermediate statuses; nothing here requires seeing them.
    /// </summary>
    private async Task<JobOutcome> WaitForJobAsync(
        OperationContext op,
        string jobPathOrUrl,
        string jobId,
        long? manageId,
        Action<JobOutcome>? progress,
        CancellationToken cancellationToken
    )
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(config.JobTimeoutSeconds);
        List<string> jobStatuses = [];
        List<string> recordStatuses = [];

        while (true)
        {
            ServiceResponse job = await http.CmsAsync(
                op,
                HttpMethod.Get,
                jobPathOrUrl,
                null,
                new RequestOptions
                {
                    CollapseKey = $"job:{jobId}",
                    Observe = r => r.Status == 200 ? $"job {r.Text("status")}" : null,
                },
                cancellationToken
            );
            if (job.Status != 200)
            {
                throw Unexpected(job, $"GET /v3/jobs/{jobId} while polling", 200);
            }
            string status = job.Text("status") ?? "(none)";
            if (jobStatuses.LastOrDefault() != status)
            {
                jobStatuses.Add(status);
            }

            if (manageId is long id)
            {
                ServiceResponse record = await http.CmsAsync(
                    op,
                    HttpMethod.Get,
                    $"/v3/dataStores/manage/{id}",
                    null,
                    RecordOptions(null) with
                    {
                        CollapseKey = $"record:{id}:{jobId}",
                    },
                    cancellationToken
                );
                if (
                    record.Status == 200
                    && record.Text("status") is string recordStatus
                    && recordStatuses.LastOrDefault() != recordStatus
                )
                {
                    recordStatuses.Add(recordStatus);
                }
            }

            JobOutcome outcome = new(status, job.Text("errorMessage"), [.. jobStatuses], [.. recordStatuses]);
            progress?.Invoke(outcome);
            if (status is "Completed" or "Error")
            {
                return outcome;
            }
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new DemoException(
                    $"Job {jobId} was still '{status}' after {config.JobTimeoutSeconds} s.",
                    "Workers must be on (JobSettings:WorkerEnabled=true); look for JobClaimed / JobRetryScheduled in 'docker logs ed-fi-api-config-service'. Raise jobTimeoutSeconds in demo-config.json for a slow machine."
                );
            }
            await Task.Delay(_pollInterval, cancellationToken);
        }
    }

    // -----------------------------------------------------------------------------------------
    // Small helpers
    // -----------------------------------------------------------------------------------------

    private void ShowRecord(long manageId, TrackedStore tracked, ServiceResponse record)
    {
        if (record.Status == 200 && record.Body is JsonObject body)
        {
            board.Update(manageId, story => story with { Store = Merge(story.Store, tracked, body) });
        }
    }

    private void ShowProgress(long manageId, JobOutcome progress) =>
        board.Update(manageId, story =>
            story.Store is null
                ? story
                : story with
                {
                    Store = story.Store with
                    {
                        // During a delete these are the delete job's statuses, shown under Deletion instead.
                        JobStatuses = story.Deletion is null ? progress.JobStatuses : story.Store.JobStatuses,
                        RecordStatuses = story.Deletion is null
                            ? progress.RecordStatuses
                            : story.Store.RecordStatuses,
                        Status = progress.RecordStatuses.LastOrDefault() ?? story.Store.Status,
                    },
                }
        );

    private void Mark(long manageId, string step) =>
        board.Update(manageId, story =>
            story.Done.Contains(step) ? story : story with { Done = [.. story.Done, step] }
        );

    private void SetTracking(long manageId, string tracking) =>
        stateFile.Update(state =>
        {
            if (state.StoreNode(manageId) is JsonObject node)
            {
                node["tracking"] = tracking;
            }
        });

    private static StoreView Merge(StoreView? previous, TrackedStore tracked, JsonObject? record) =>
        new(
            Text(tracked.ManageId),
            tracked.Name,
            tracked.Template,
            JsonText.Of(record?["status"]) ?? previous?.Status,
            JsonText.Of(record?["databaseName"]) ?? previous?.DatabaseName ?? tracked.DatabaseName,
            JsonText.Of(record?["dataStoreId"])
                ?? previous?.DataStoreId
                ?? tracked.DataStoreId?.ToString(CultureInfo.InvariantCulture),
            JsonText.Of(record?["dataStoreName"]) ?? previous?.DataStoreName,
            Origin(tracked),
            previous?.Accepted,
            previous?.JobStatuses ?? [],
            previous?.RecordStatuses ?? [],
            previous?.Ordinary,
            Clock.Now()
        );

    private static string Origin(TrackedStore store) =>
        store.CreatedBy == "dashboard" ? "dashboard" : "scripts";

    private static RequestOptions RecordOptions(string? expectedName) =>
        new()
        {
            Tone = expectedName is null ? "main" : "support",
            Observe = r =>
                r.Status != 200 ? null
                : expectedName is null ? $"record {r.Text("status")}"
                : r.Text("name") == expectedName ? $"record {r.Text("status")}; name matches the demo state"
                : "name does NOT match the demo state",
        };

    private static Organization ToOrganization(JsonObject item) =>
        new(
            JsonText.Of(item["educationOrganizationId"]) ?? "?",
            JsonText.Of(item["nameOfInstitution"]),
            JsonText.Of(item["shortNameOfInstitution"]),
            JsonText.Of(item["discriminator"]) ?? "",
            JsonText.Of(item["parentId"])
        );

    private static IReadOnlyList<string> ContractVersions(ServiceResponse discovery) =>
        JsonText.Member(discovery.Body, "educationOrganizationProjection")?["contractVersions"]
            is JsonArray versions
            ?
            [
                .. versions
                    .Select(JsonText.Of)
                    .Where(version => version is not null)
                    .Select(version => version!),
            ]
            : [];

    private static string RowKey(JsonObject entry) =>
        JsonText.Of(entry["dataStoreManageId"]) is string manageId
            ? $"m{manageId}"
            : $"d{JsonText.Of(entry["id"])}";

    private static long? ManageIdFrom(string? location) =>
        location is not null
        && location.TrimEnd('/').Split('/') is [.., "manage", string last]
        && long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out long id)
            ? id
            : null;

    /// <summary>
    /// A Location header as a URL to follow, when it points at the configured Configuration Service.
    /// The administrator token is never sent to any other origin; the known path is used instead.
    /// </summary>
    private string SameOriginOrFallback(string? location, string fallbackPath)
    {
        if (location is null)
        {
            return fallbackPath;
        }
        Uri baseUri = new(config.CmsBaseUrl + "/");
        return
            Uri.TryCreate(baseUri, location, out Uri? resolved)
            && Uri.Compare(
                resolved,
                baseUri,
                UriComponents.SchemeAndServer,
                UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase
            ) == 0
            ? resolved.AbsoluteUri
            : fallbackPath;
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private DemoException Stale(string finding) =>
        new(
            $"{finding} The demo state in '{stateFile.Path}' does not describe this Configuration Service catalog "
                + "(typically the stack and its volumes were recreated while .work was kept). Nothing was changed or deleted.",
            $"To recover, set the state aside and prepare again: Move-Item -Force '{stateFile.Path}' '{stateFile.Path}.stale'; ./Prepare-DemoEnvironment.ps1",
            staleState: true
        );

    private static DemoException NotRecorded(long manageId) =>
        new(
            $"The demo state does not record managed store {manageId} as a live store this demo created.",
            "Only stores recorded in .work/demo-state.json are acted on. Create one here, or run ./Prepare-DemoEnvironment.ps1."
        );

    private static DemoException Unexpected(
        ServiceResponse response,
        string what,
        int expected,
        string? hint = null
    ) =>
        new(
            $"{what} answered HTTP {response.Status}{ServiceHttp.ProblemText(response)}; HTTP {expected} was expected.",
            hint
        );

    private sealed record VerifiedStore(TrackedStore Tracked, JsonObject Record)
    {
        public long ManageId => Tracked.ManageId;
        public string Status => JsonText.Of(Record["status"]) ?? "";
        public long? DataStoreId => JsonText.Long(Record["dataStoreId"]);
    }

    private sealed record Discovery(string ProjectionUrl, string TokenUrl, string DataApiUrl);

    private sealed record JobOutcome(
        string Status,
        string? ErrorMessage,
        IReadOnlyList<string> JobStatuses,
        IReadOnlyList<string> RecordStatuses
    );

    /// <summary>A class, not a record, so nothing can print its key and secret by accident.</summary>
    private sealed class TemporaryClient(long id, string name, string key, string secret)
    {
        public long Id => id;
        public string Name => name;
        public string Key => key;
        public string Secret => secret;
    }
}
