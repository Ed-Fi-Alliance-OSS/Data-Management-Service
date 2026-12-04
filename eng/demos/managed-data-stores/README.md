# Managed data stores demo (DMS-1437 to DMS-1441)

A 10 to 15 minute technical walkthrough, in PowerShell, of five tickets that build on each other:

| Ticket | What it added | Where |
| --- | --- | --- |
| DMS-1437 | Durable background jobs and schedules, with retries, leases, recovery, and `GET /v3/jobs/{jobId}` | Configuration Service |
| DMS-1438 | A runtime provisioner that restores trusted database templates and safely deletes databases it owns | Configuration Service |
| DMS-1439 | Management API endpoints that turn those two into an asynchronous managed data store lifecycle, publishing and removing ordinary routing registrations | Configuration Service |
| DMS-1440 | An authenticated education organization projection, which the Configuration Service finds through Discovery and reads over HTTP | Ed-Fi API (DMS), with a reader in the Configuration Service |
| DMS-1441 | Refresh jobs that read that projection and publish snapshots, and a tenant aggregate that serves them | Configuration Service |

The line that runs through all five: **the Configuration Service owns management and orchestration; the
Ed-Fi API owns reading domain data.** The Configuration Service's education organization reader never
queries a data store's tables. It asks the Ed-Fi API, as any client would.

The live demo runs one configuration: PostgreSQL, the self-contained identity provider, single-tenant,
all in Docker. SQL Server (as catalog and as provisioning target), Keycloak and multi-tenancy are
implemented and tested elsewhere, and are not shown here.

## Files

| File | Purpose |
| --- | --- |
| `Prepare-DemoEnvironment.ps1` | Environment preparation. Run before presenting; not part of the presentation. |
| `01-DMS-1437-Durable-Jobs.ps1` | Enqueue a real job, read it immediately, poll it to its end. |
| `02-DMS-1438-Template-Provisioning.ps1` | Create a disposable store from the `Minimal` template; show what was provisioned. |
| `03-DMS-1439-Managed-Lifecycle.ps1` | Managed reads, lifecycle state, duplicate rejection, the ordinary-delete guard. |
| `04-DMS-1440-EdOrg-Projection.ps1` | Discovery, a dedicated credential, cursor paging, two refusals. |
| `05-DMS-1441-EdOrg-Refresh.ps1` | Snapshot before and after a change, refresh-one, refresh-all, the tenant aggregate. |
| `99-Cleanup.ps1` | Managed deletion (the end of the DMS-1439 story) of what the demo created. |
| `DemoHelpers.psm1` | Shared helpers: configuration, state, HTTP, tokens, bounded polling, PASS/FAIL checks. |
| `demo-config.example.json` | Configuration template with placeholders and no credentials. |
| `config-service.demo.compose.yml` | Compose overlay for the Configuration Service: one read-only mount and one setting. No values. |
| `dashboard/` | A local web page that presents the same work as one story, against the same environment. See [its README](dashboard/README.md). |

Two files are generated and git-ignored: `demo-config.json`, and everything under `.work/` (the stack's
environment files, the downloaded packages, the demo signing key, and `demo-state.json`). Scripts never
print a credential, token, `Authorization` header or connection string, and `.work/operational.env` is
the only file a generated credential is written to.

The state file holds identifiers and names only, so each demo can find what an earlier one created. It
is bound to one Configuration Service catalog: preparation creates a marker vendor with a random name and
records it, and every script checks that marker before it uses any recorded identifier. Numeric IDs
repeat when a catalog is recreated, so state from another catalog is refused, with the command to
recover (see [stale state](#stale-state)).

## Prerequisites

- Docker Desktop running Linux containers, with roughly 8 GB of free memory for the first image build.
- PowerShell 7.4 or later.
- The .NET 10 SDK on `PATH`, needed only when the script has to start the stack (the bootstrap publishes
  the schema tool with it). The script checks `dotnet --list-sdks` first and stops, naming what it found,
  when no 10.x SDK is offered. If another SDK comes first on your `PATH`, put a .NET 10 installation ahead
  of it for this run and point `DOTNET_ROOT` at it.
- Internet access for the first run: container images, ApiSchema packages, and the two template packages.
- Free host ports 8080 (Ed-Fi API), 8081 (Configuration Service) and 5435 (PostgreSQL), and no other
  stack holding the container names `ed-fi-api`, `ed-fi-api-config-service` and `dms-postgresql`.

## Prepare the environment

```powershell
cd eng/demos/managed-data-stores
./Prepare-DemoEnvironment.ps1
```

Allow 10 to 15 minutes the first time, almost all of it building the two images. Later runs take under
a minute, and every step is skipped when its result already exists. The script ends with
`The environment is ready.` after an education organization refresh has completed end to end.

What it does, using the repository's own tooling:

1. **Starts the stack** with `eng/docker-compose/bootstrap-local-dms.ps1 -IdentityProvider self-contained`,
   from a copy of `.env.example` in `.work/demo.env`. Your own `eng/docker-compose/.env` is not read or
   changed. A fresh stack is in *bootstrap* mode: job workers off, managed data stores off. It then binds
   the state file to this catalog, or refuses state that belongs to another one.
2. **Resolves trusted template packages**: the released `EdFi.Api.Minimal.Template.PostgreSql.5.2.0` and
   `EdFi.Api.Populated.Template.PostgreSql.5.2.0`, version 8.1.0, pinned by the same SHA-256 values the
   provisioning CI lane uses. Each package is handled on its own: downloaded if it is missing (under a
   temporary name until its hash matches), and checked against its pin on **every** run, cached or not,
   before anything is signed. A cached file whose bytes are not the released package stops the script.
   It then confirms both declare the effective schema hash this checkout's Ed-Fi API serves, and attests
   their exact bytes with a signing key generated for this demo (`new-template-dev-trust.ps1`); an
   existing attestation is kept only while it still verifies for those bytes. The tracked trust policy
   lists no CI producer yet, so signing the packages you deploy with your own key is the documented
   operator path ([Template package trust](../../../docs/OPERATIONS.md#template-package-trust)). There
   is no unsigned mode.
3. **Creates a runtime role**, `dms_demo_runtime`: a separate, non-superuser PostgreSQL login. The
   Configuration Service publishes each managed store with this credential and never with the
   administrative one. The script grants it `pg_read_all_data` and `pg_write_all_data`, a local shortcut,
   not a least-privilege recipe.
4. **Creates the reader credential** through the Management API: a claim set granting only `Read` on the
   `educationOrganizationProjection` service claim, and an application on it with no data stores.
5. **Recreates only the Configuration Service container** as an operational instance, with the settings
   below.
6. **Restarts the Ed-Fi API container**, so it loads the new claim set now instead of after its
   600-second claim set cache.
7. **Creates a populated store** from the `Sample` template through the managed endpoint, and an Ed-Fi
   API application assigned to it. Creating a store assigns no client, so the DMS-1441 demo needs this to
   write one school.
8. **Refreshes that store once** and requires the job to complete. That proves the worker, the reader
   credential, Ed-Fi API routing to the new database, and the runtime role's access before you present.

### Settings an operational instance needs

Written to `.work/operational.env` and applied through the shipped Compose variables
(`CONFIGURATION_SERVICE_...`); the corresponding application settings are:

| Setting | Demo value | Why |
| --- | --- | --- |
| `JobSettings:WorkerEnabled` | `true` | Jobs run only on instances with workers on. |
| `DmsEducationOrganizationProjectionSettings:DmsBaseUrl` | `http://ed-fi-api:8080/api` | An instance with workers on refuses to start without the reader settings. The URL is the Ed-Fi API as the Configuration Service reaches it. |
| `DmsEducationOrganizationProjectionSettings:Credentials:ClientId` / `ClientSecret` | the reader application's key and secret | The credential refresh jobs read the projection with. |
| `AppSettings:EnableDataStoreManagement` | `true` | Enables `/v3/dataStores/manage` and the managed job types. |
| `DataStoreManagement:RuntimeConnectionString` | host, port, `dms_demo_runtime` and its password | The separate runtime credential; same server as the administrative connection. |
| `DmsDataStoreProvisioning:Enabled` | `true` | Required when management is enabled. |
| `DmsDataStoreProvisioning:Provider` | `postgresql` | The target engine. |
| `DmsDataStoreProvisioning:AdminConnectionString` | superuser connection to database `postgres` | PostgreSQL provisioning needs a superuser. |
| `DmsDataStoreProvisioning:TrustPolicyPath` | `/var/lib/dms-demo-provisioning/trust/template-trust-policy.json` | Producers whose attestations are accepted (public key only). |
| `DmsDataStoreProvisioning:ArtifactDirectory` | `/var/lib/dms-demo-provisioning/artifacts` | The packages and their attestations, mounted read-only. |
| `DmsDataStoreProvisioning:Templates:Minimal` / `Sample` (`PackageId`, `PackageVersion`) | the two packages above | The allowlist. `Sample` must be the populated package. |
| `DmsDataStoreProvisioning:Compatibility:DataStandardVersion` | `5.2.0` | Both packages must declare it. |
| `DmsDataStoreProvisioning:Compatibility:EffectiveSchemaHash` | the deployment's hash | Both packages must declare it. |
| `DmsDataStoreProvisioning:Compatibility:Projects` | `edfi`, `tpdm` | The exact set of schemas the deployment serves. |

`psql` 18 is required in the Configuration Service's runtime; the image includes it. Reference:
[CONFIGURATION.md](../../../docs/CONFIGURATION.md#bootstrap-and-operational-modes) and
[CMS managed data stores](../../../docs/CMS-MANAGED-DATA-STORES.md#configure-before-enabling).

### Supplying your own packages

If this checkout's schema hash has moved on from the 8.1.0 packages, the script stops and says so before
changing anything. Build matching packages as described in
[Building a dev-signed package locally](../../docker-compose/README.md#building-a-dev-signed-package-locally),
empty `.work/provisioning/artifacts`, and pass `-PackageDirectory <folder>` on **every** run of the
script.

This is a separate path with a different guarantee. No release pin applies to supplied packages: you
vouch for those bytes, and the script signs what you give it. It still requires exactly one Minimal and
one Populated PostgreSQL package that declare the deployment's schema hash, and on every run it requires
the copy in the artifact directory to equal the supplied file. The two paths do not mix: either one
stops when the artifact directory holds a package that is not part of its own pair. This path was not
exercised while validating the demo.

## Present

Run the demos in order, each in a few seconds. Add `-Pause` to any of them to step through with Enter.

```powershell
./01-DMS-1437-Durable-Jobs.ps1
./02-DMS-1438-Template-Provisioning.ps1 -VerifyDatabase
./03-DMS-1439-Managed-Lifecycle.ps1
./04-DMS-1440-EdOrg-Projection.ps1
./05-DMS-1441-EdOrg-Refresh.ps1
./99-Cleanup.ps1
```

Each script prints its steps, the requests it sends as `METHOD path -> status`, selected response fields,
a `PASS` line per check, and ends with `RESULT: PASS (n checks)`. A failed check prints `FAIL` with what
was received and what to look at, and stops the script with a non-zero exit code. Grey lines starting
with `-` are talking points.

### 01: DMS-1437, durable jobs and polling

> "The Configuration Service now has a job queue that is just rows in its own database: no broker, no
> extra service. DMS-1437 shipped only the infrastructure, so there is no endpoint to enqueue a job. I am
> borrowing the refresh request from DMS-1441 to create a real one, and then everything you see is the
> DMS-1437 polling contract."

Expected: `202` with a job ID and a `Location` of `/v3/jobs/{jobId}`; an immediate `200` with exactly five
fields (`jobId`, `status`, `createdAt`, `finishedAt`, `errorMessage`); `Completed`; `404` for an unknown
job ID. The job often completes before the first read, so `Pending` and `InProgress` may not appear; the
script does not require them. Retries, lease recovery and schedules are explained, not triggered.

### 02: DMS-1438, trusted template provisioning

> "DMS-1438 is the engine underneath: restore a signed template package into a new database, and drop a
> database only when it can prove it owns it. It has no endpoint of its own, so I am driving it through
> the managed-create endpoint from DMS-1439. `Minimal` is descriptors and schema; `Sample` selects the
> populated package."

Expected: `202` with `{ jobId, message }` and a `Location` for the **managed record**; the record first
shows no linked fields; the job completes; the record is `Created` with a derived `EdFi_Ods_...` database
name and a `dataStoreId`; the ordinary registration exists. `-VerifyDatabase` adds four read-only facts
from the new database through `docker exec`. The script then shows the `Sample` store made during
preparation.

Say this plainly: the result demonstrates the integrated provisioning path. It does not by itself prove
each internal safety check (artifact validation, protected targets, ownership); the script explains
those and the provisioner's own suites test them. The ownership marker is never displayed.

### 03: DMS-1439, managed lifecycle

> "DMS-1439 is where it becomes a product feature: one POST, and the Configuration Service accepts the
> request, queues the job, provisions the database, and publishes an ordinary data store registration
> that the Ed-Fi API routes by. The management record, the ordinary registration and the job are three
> different things with three different IDs."

Expected: the collection lists both stores; the record has exactly nine fields and status `Created`; the
same name in upper case is refused with `400` and nothing is queued; an ordinary
`DELETE /v3/dataStores/{id}` of the managed registration is refused with `409` and a pointer to the
managed record. The managed delete is saved for the end.

### 04: DMS-1440, authenticated education organization projection

> "To know which education organizations a data store holds, the Configuration Service does not open
> that database. The Ed-Fi API serves a service-only projection, advertises it in Discovery, and the
> Configuration Service reads it with a credential that can do nothing else."

Expected: Discovery lists `urls.educationOrganizationProjection` and contract version
`educationOrganizationProjection.v1`; `401` without a token; a token for a short-lived client of the
reader application; three pages of two items, following an opaque `nextCursor` to `null`; five
organizations (one Education Service Center, one Local Education Agency, three Schools) with their direct
parents; `403` for an ordinary Ed-Fi API client, even one assigned to that data store. The four projected
types are State Education Agency, Education Service Center, Local Education Agency and School; the sample
data has no State Education Agency. Rehearsing 04 after 05 shows a sixth organization, the school 05 added.

### 05: DMS-1441, refresh and tenant aggregate

> "DMS-1441 closes the loop. A refresh job reads the projection and publishes it as that data store's
> snapshot; the tenant aggregate serves the snapshots. So the aggregate is as fresh as the last
> successful refresh, not live, and I will show you exactly that gap."

Expected: the aggregate for tenant `default` lists every data store with its management record and
snapshot; a school created through the Ed-Fi API is **not** in the aggregate; after
`POST /v3/dataStores/{id}/edOrgs/refresh` completes, it **is**, with the district as its parent;
`POST /v3/dataStores/edOrgs/refresh` completes for the whole tenant; `GET /v3/dataStores/edOrgs` is `404`.
`-SkipDataChange` leaves the school out.

Points to make: each tenant also has a schedule (every `AppSettings:EdOrgsRefreshIntervalInMins`, 60 by
default); a store whose refresh fails keeps its previous complete snapshot; and tenant selection is
routing, **not** an authorization boundary. Any caller with the scope can read any tenant.

### 99: cleanup, and the end of DMS-1439

> "Deletion mirrors creation. 202, a job, and when the job completes the database and the routing
> registration are gone, but the management record stays as a tombstone, and its database name is never
> handed out again."

Expected, per store: `202` with `{ jobId, message }` and no `Location`; the job completes; the managed
record is `Deleted` and keeps its identifiers; the ordinary registration is `404`; recreating the same
name and template is refused with `400` (reserved target).

## Present from the dashboard instead

A visual alternative to running the scripts one by one. It uses the environment prepared above, the same
configuration and the same state file, and tells one story: create a store, explore its organizations,
add a school, refresh the snapshot, delete the store.

```powershell
dotnet run --project eng/demos/managed-data-stores/dashboard
```

Open <http://localhost:5280>. Launching it starts, restarts and stops nothing in the stack. The
[dashboard README](dashboard/README.md) has the presentation guide. Stores it creates are recorded in the
state file like any other, so `99-Cleanup.ps1` removes whatever a dashboard session left behind. Do not
run a script and a dashboard step at the same moment.

## Clean up, rehearse, tear down

`99-Cleanup.ps1` deletes only what `.work/demo-state.json` records as created by this demo, and only
after proving each record still means the same resource:

- The state's environment marker must be in this catalog, or nothing is attempted.
- A managed store is deleted, through the managed lifecycle endpoint, only when the record with that ID
  still has the recorded name and is `Created`. A store in a failed state is reported and left alone.
- The application preparation created for the Sample store, and any short-lived API client a failed demo
  left behind, are deleted only when the resource with that ID still has the recorded name.

A record leaves the state only when its deletion or absence is confirmed. Any unexpected response (a
`500`, a refused delete, a job that ends in `Error`) stops the script with `FAIL` and leaves the record in
place, so running it again retries. It never drops a database by name and never touches a data store it
did not create. The environment marker vendor, the reader application and the runtime role are kept.

| To | Run |
| --- | --- |
| Rehearse again, keeping the populated store | `./99-Cleanup.ps1 -KeepSampleStore`, then `01` to `05` |
| Rehearse again after a full cleanup | `./Prepare-DemoEnvironment.ps1` (creates a new Sample store), then `01` to `05` |
| Remove the stack and its volumes | `../../docker-compose/bootstrap-local-dms.ps1 -d -v -EnvironmentFile ./.work/demo.env -IdentityProvider self-contained` |
| Remove the demo's local files as well | `Remove-Item -Recurse -Force ./.work, ./demo-config.json` |

Every run generates new store names. A deleted store's physical database name stays reserved, so a name
cannot be reused with the same template.

If the stack is restarted with the stock scripts, the Configuration Service comes back without the
demo's settings. Run `Prepare-DemoEnvironment.ps1` again: it reapplies `.work/operational.env` unchanged,
so stores that are already published keep working. It reuses that file only when this stack still has
the runtime role and still accepts the reader credential in it; otherwise it writes a new one.

### Stale state

Removing the stack's volumes while keeping `.work/` leaves a state file that describes a catalog that no
longer exists. Its numeric IDs can name unrelated vendors, applications and data stores in the new
catalog, so every script, cleanup and preparation included, stops before using it:

```text
The environment marker (vendor 6) is not in this catalog. The demo state in '...\.work\demo-state.json'
does not describe this Configuration Service catalog ... Nothing was changed or deleted. To recover, set
the state aside and prepare again: Move-Item -Force '...\demo-state.json' '...\demo-state.json.stale';
./Prepare-DemoEnvironment.ps1
```

Run the printed command. Preparation then records the new catalog and builds a fresh environment in it.
The same message appears if a recorded ID turns out to carry a different name; nothing is deleted in
that case either.

## Another environment

The six demo scripts need only `demo-config.json` and the state file. To point them at an environment
you prepared yourself, copy `demo-config.example.json` to `demo-config.json`, fill in the URLs and an
administrator client (`edfi_admin_api/full_access`; the secret may come from
`DEMO_CMS_ADMIN_CLIENT_SECRET` instead of the file), and make sure `.work/demo-state.json` records what
`Prepare-DemoEnvironment.ps1` records: the environment marker vendor, the reader application, a populated
managed store and an application assigned to it. The scripts send no `Tenant` header, so they suit
single-tenant mode, where the tenant name is `default`. This path was not exercised while validating
the demo.

## Troubleshooting

| Symptom | Cause and fix |
| --- | --- |
| `Could not reach http://localhost:8081` | The stack is not running. Run `Prepare-DemoEnvironment.ps1`. |
| Managed create answers `400 ... disabled` | The Configuration Service was recreated without the demo settings. Run `Prepare-DemoEnvironment.ps1`. |
| Managed create answers `503 ... unavailable`, or preparation reports `DMSPROV-<Code>` | A provisioning readiness probe failed at startup. `docker logs ed-fi-api-config-service` names the probe ([Readiness](../../../docs/OPERATIONS.md#readiness)). Fix it and restart the container; readiness is decided once per process. |
| A job stays `Pending` until the timeout | Workers are off, or the job is waiting to retry. Look for `JobClaimed` and `JobRetryScheduled` in the Configuration Service log. Raise `jobTimeoutSeconds` on a slow machine. |
| A refresh job ends in `Error` | `errorMessage` is a fixed text naming the category; `EducationOrganizationTargetRefreshFailed` in the log has the detail. `403` from DMS usually means the Ed-Fi API has not loaded the reader claim set: `docker restart ed-fi-api`. |
| The school `POST` waits, then times out | The Ed-Fi API routes from its cached catalog, refreshed on the first request after `CacheSettings:DataStoreCacheExpirationSeconds` (600 s). `docker restart ed-fi-api` reloads it. In this configuration a new store was routable on the first request. |
| `The demo state records no live 'Sample' managed data store` | Run `Prepare-DemoEnvironment.ps1`; after a full cleanup it creates a new one. |
| `... does not describe this Configuration Service catalog` | The state file is from another catalog. Run the `Move-Item` command the message prints, then prepare again ([stale state](#stale-state)). |
| `Starting the stack needs the .NET 10 SDK` | The `dotnet` on `PATH` offers no 10.x SDK. Put a .NET 10 installation first on `PATH`, set `DOTNET_ROOT` to it, and run preparation again. |
| `... has SHA-256 ...; the pinned release is ...` | A cached package's bytes are not the released package. Delete that `.nupkg` and its `.attestation.json` from `.work/provisioning/artifacts`; preparation downloads it again. |
| `99-Cleanup.ps1` ends with `FAIL` | Nothing unconfirmed was dropped from the state. Fix what the message names and run the cleanup again. |
