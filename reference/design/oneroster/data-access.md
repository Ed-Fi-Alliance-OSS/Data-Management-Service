# Read targets, publication and synchronization

[Design overview](README.md) · [Source authorization](security.md) · [Operations](operations.md)

## Placement

The selection unit is the **authorized logical store**. A route resolves the store with the
same tenant, route qualifiers and effective client limits as other DMS traffic. Only then
does the OneRoster selector resolve the physical destination assigned to that store.
No request parameter or `Use-Snapshot` header can change that assignment. Leave the
[Ed-Fi selector](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/EffectiveTargetSelector.cs),
snapshot routing, replicas, writes and Change Queries unchanged.

Use **managed projections** for both placements. CMS schedules refreshes and DMS writes
immutable, indexed facts to a dedicated OneRoster schema. Start in the authorized store's
database. A separate compatible reporting database can isolate reads using the same
queries. Never serve roster requests from live Ed-Fi tables or a moving replica.

Defer [operator-managed snapshots](backlog.md#deferred-stories) until a deployment needs
them. A [frozen copy](../../../docs/SNAPSHOTS-AND-READ-REPLICAS.md) would avoid projection
writes but require full-copy storage, a second read path and operator-managed replacement.

## CMS configuration

Proposed management contracts use the existing CMS tenant context and authorization helpers.
Persist equivalent constraints and migrations on both engines. A missing configuration
means disabled. Example names below describe new resources.

| Contract | Contents and validation |
| --- | --- |
| `/v3/oneRosterServices/{id}` | Public route context, enabled operation IDs, enabled flag and revision. Reject duplicate contexts and unknown operation IDs. |
| `/v3/dataStores/{id}/oneRoster` | One binding per tenant and store to a service, named target, expected origin, capture schedule, maximum source age and revision. Verify the store belongs to the route context. |
| Target record | Engine, encrypted read connection or approved local reader reference, immutable target version and trusted parent source identity. A dedicated builder identity resolves write access separately. |
| Publication record | Binding revision, projection name, generation ID, model and bundle revisions, policy evidence version, source capture start, completion and activation times. One active reference per binding and projection. Store failures separately. |

Use one service entry per public context and validate that its participating stores agree on
the operation list. Service and binding changes use revision checks to prevent stale updates.
Disable a binding on store deletion or replacement until revalidated. Never reuse an active
reference after an origin, model or target change. DMS reads only the CMS catalog metadata
appropriate to its role. The public API never returns a connection, store ID or publication token.

Set one maximum source age per binding. Use the stricter of the agreed roster age and
[source revocation limit](security.md#when-changes-take-effect). For example, if Classes
can be 150 minutes old but access changes must take effect within 90 minutes, set 90 minutes.
An hourly schedule then leaves 30 minutes for extraction, activation and catalog propagation.
Shorten the interval if necessary. Each projection ages from the start of its own capture.

### Catalog lifetime

Use one **ten-minute upper bound** across all readers for OneRoster service settings,
logical store route contexts, bindings, targets and publication metadata.
This matches the [default store refresh interval](../../../src/dms/core/EdFi.DataManagementService.Core/Configuration/CacheSettings.cs#L21-L30).
Allow earlier reloads. Disabling automatic store refresh cannot extend this bound.
Leave ordinary Ed-Fi cache behavior unchanged.

Measure the lifetime from the start of the last successful CMS read. At expiry, reload
the metadata before serving another request. If CMS cannot confirm it, return 503 for the
affected roster read. A failed reload never renews the cache. A successful reload of the
same publication never resets the age of its source facts.

## Extraction and storage

The DMS team provisions a separate versioned schema for managed facts. The provisioner owns
DDL. The builder can read required sources and write staging data. Request connections can
only read published data through the selected generation. A dedicated reporting target must
match the parent's dialect, DMS model, resource keys and verified origin. Extract from the
authorized parent and stream bounded batches to that target under separate credentials.
Keep the same query contract for colocated and separate storage.

Store a generation header and typed relations keyed by generation and source identity. For
Classes these include Section, offering, Course, school, Session, term descriptor and a
child relation for periods. Each source retains its owner organization, reference keys,
required policy evidence and permitted stamp candidates. Include any hierarchy, relationship,
namespace, profile inputs and ownership evidence required to authorize the captured facts.
For Users keep addresses, IDs, roles and memberships as separate candidates. A refresh
applies source publication restrictions before retaining publishable candidates. No published
email, username or fallback may use a suppressed address.

Index each relation by generation plus subject or join key. Include generation and organization
for school-restricted scans. Validate plans for known-ID lookup, count and ordered subset
reads on both engines. Avoid storing an application-specific copy. Bind access predicates and
finish [record shaping](mappings.md#binding-and-execution) on each read.

Give each projection the dependency facts it needs for that generation. For example,
Enrollments validates its school, user and class references against its own captured sources.
It never consults whichever Users generation happens to be newest during paging. This can
duplicate facts and avoid coordinating a refresh across collections. Share storage later
only if measurement justifies additional retention rules.

## Scheduled refresh

Reuse [durable CMS jobs](../../../docs/CONFIGURATION-SERVICE-BACKGROUND-JOBS.md) and the
[education organization refresh pattern](../../../docs/CMS-EDUCATION-ORGANIZATION-REFRESH.md#scheduled-refresh). CMS has one
schedule per tenant and schedule type. Use one `OneRoster.RefreshDue` schedule per tenant
to find due managed bindings. Keep next due time per binding. Coalesce missed intervals,
advance from the configured UTC anchor and enqueue work once per due store and projection.
Use identifier-only job payloads. Manual recovery enqueues the same work.

Keep preparation separate from public enablement. An operator can prepare the configured
projection set for a disabled service using the worker-only operation. Ordinary client
credentials cannot invoke it, including when public roster reads are enabled. Run the
builder on designated DMS instances with write credentials. Public read instances need
only the reader role. Disable recurring work when retiring a binding.

```mermaid
sequenceDiagram
    participant J as CMS job
    participant B as DMS builder
    participant S as Source store
    participant T as Projection target
    participant C as CMS catalog
    J->>B: Prepare binding revision and generation
    B->>C: Resolve approved source and target
    B->>S: Read bound candidates and access evidence
    B->>T: Stage and validate new generation
    B-->>J: Ready with capture time and revisions
    J->>C: Check ownership and revision, activate
    Note over T,C: Readers see the new generation on catalog reload after activation
```

1. Claim one refresh per binding and projection. Allocate an attempt-specific generation.
   Use a versioned, internal prepare call between CMS and the DMS builder. Require a
   dedicated authenticated worker identity bound to the tenant and store. The call carries
   a job ID, attempt, binding ID and revision, projection and generation. Accept no connection
   details, SQL or arbitrary filters. Keep this management operation off the OneRoster API.
2. The builder re-resolves the assignment and verifies engine, effective schema, resource
   keys, origin and plan compatibility. Read the source facts and associated restrictions
   together. Use a repeatable snapshot on PostgreSQL and snapshot isolation where available
   on SQL Server. With snapshot isolation disabled, use a bounded serializable extraction
   per projection with timeouts and retries. Measure writer impact before rollout.
3. Stage under the new generation. Capture the source read start as the conservative age
   basis. Validate required bindings, relation integrity and identity uniqueness. Track
   missing translations or incomplete records separately from structural failures.
   Commit a ready marker only after all relations are complete. A repeated prepare for
   the same completed generation returns the same result.
4. Activate by updating the CMS publication reference through the [job ownership
   fence](../../../src/config/backend/EdFi.DmsConfigurationService.Backend/Jobs/JobExecutionContext.cs).
   Recheck target, configuration revision, active attempt and capture ordering in the
   transaction. External work stays outside the fence. A late worker cannot activate over a
   newer attempt. If the acknowledgment is lost, reconcile by generation before retrying.
5. After activation, keep the previous generation and its target available for the
   [catalog lifetime](#catalog-lifetime) plus the maximum request duration and a cleanup
   margin. Enforce those bounds. Remove abandoned staging data and unreferenced generations
   without deleting active data. A partially loaded generation is never a valid fallback.

If a refresh fails or misses its schedule, serve the last verified generation only while
catalog metadata, client access and source facts remain valid. Report the failure and retry
transient errors through CMS. A failed attempt never resets data age or the last successful
activation time. Independent collections may continue to refresh.

## Verification on every read

Resolve a single binding revision, target and publication for the entire request. Validate
the connected target against the trusted parent identity and [DMS fingerprint](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/ValidateDatabaseFingerprintMiddleware.cs).
A [source identity](../../../src/dms/backend/EdFi.DataManagementService.Backend/DocumentCachePhysicalSourceFingerprintReaderSupport.cs)
can survive copying. Verify capture time independently. Require matching target and generation
markers, current model and evidence format, and bounded source age. Fail with 503 on an
expired, future-dated, unreachable or unverifiable publication. Never fall back to another
store or live data.

## Consumer synchronization window

Ordinary source changes wait for publication. For up to one catalog lifetime after
activation, new requests can select different generations on different readers. Recommend
waiting **one catalog lifetime after the last required collection activates** to start a
full import. Allow enough time to finish before the next scheduled refresh of any of those
collections. With activation by 02:05 UTC and a ten-minute lifetime, plan to start at 02:15 UTC.

Manual replacement and deployment can shorten the window. An application's access can
change on any request. Publication age includes source membership and email restrictions,
even during an otherwise stable window.

### Paging and timestamp filters

A request sees one publication for count and page. The next request may see another.
With offsets, a deletion on page one can cause a skip on page two even if another insertion
keeps the total constant. [Paging by ID](protocol.md#range-paging) avoids that shift.
An insertion or newly visible record behind the last ID can still be missed. Collections
can disagree during refresh. Confirm unexpected absences before acting on removals.

Suppose a consumer starts an import at 10:15 UTC using the 10:00 capture. A direct edit
at 10:10 first appears in the 11:00 capture and retains its 10:10 `dateLastModified`.
Filtering from 10:15 misses it. Overlap from the previous import's start by at least the
maximum publication lag, including retries and catalog propagation. [Ed-Fi's guidance](https://docs.ed-fi.org/reference/oneroster/using-the-api/common-tasks/#incremental-sync)
uses two refresh intervals as an estimate. Deduplicate by `sourcedId` and use full reads
to reconcile longer gaps, related edits and removals. The [OneRoster architecture decision](../../README.md#oneroster)
compares stronger synchronization options and their costs.
