---
jira: DMS-1417
---

# ADR: Support OneRoster through metadata-driven, read-only APIs hosted within DMS

**Status:** Proposed for architectural review \
**Date:** 2026-12-21 \
**Related work:** [DMS-1417] · [DMS-1781] · [DMS-1416]

## Executive summary

Host OneRoster 1.2 Rostering as an optional, read-only module in the Data Management Service (DMS).
Keep the OneRoster protocol, the rules that turn Ed-Fi data into a roster, and the choice of
database independent of one another.

Use versioned mappings that name Ed-Fi resources and properties. Bind them to the installed model
on PostgreSQL and SQL Server. Publish a complete roster snapshot on a configurable schedule.
During each synchronization window, serve every page and related endpoint from the same snapshot
while ordinary Ed-Fi writes continue on the primary database.

**Only authorized facts may influence a caller's roster.** When a student attends two schools,
changes visible only to the second school must leave the first school's results unchanged,
including values, totals, sort order and page boundaries.

OneRoster permissions are independent of direct Ed-Fi API permissions. An application can
retrieve an authorized roster without receiving access to the underlying Ed-Fi API endpoints.

Clients can reconcile removals after retrieving their complete authorized roster within one
window. Reauthorize every request. Stop the affected retrieval if a change in access makes
the snapshot unsafe to serve. Defer incremental synchronization and deletion notifications.

## Context and decision drivers

[Ed-Fi API product requirements][prd] describe the need to give instructional applications roster
access using existing data and credentials. The [Ed-Fi OneRoster service for ODS/API][ods] runs
as a separate Node.js application. It resolves the ODS instance through EdFi_Admin and reads
periodically refreshed database objects. The [DMS reference port][port] adapts that approach
with SQL for each combination of Data Standard and database engine.

Both the [ODS/API application][ods-paging] and the [DMS port][port-paging] serve relatively
stable pages between projection refreshes. Neither guarantees a consistent roster across
multiple requests, complete incremental change detection or reliable deletion notifications.

An instructional application may remove students missing from a full roster import. With live
reads, a withdrawal on the first page can shift a student from the second page into the first.
A client advancing by `offset` skips that student and may unenroll them by mistake. A new
enrollment can also reference a user added after the client finished reading users. A consistent
response to each request still allows both errors.

This decision assumes clients that remove missing records can schedule a complete import within
an agreed window. A shared snapshot trades some freshness for a consistent roster across requests
without requiring each client to manage a snapshot identifier.

DMS already resolves tenants and data stores, enforces resource and relationship permissions,
and compiles a relational model for each installed schema. Reusing those capabilities lets an
operator choose a database for roster traffic without deploying another application. It also
gives mapping authors a way to express a business rule once across database engines.

The design must preserve ordinary Ed-Fi behavior, keep data isolated across organizations and
tenants, accommodate Data Standard and extension changes, and return predictable results on both
engines. Compatibility with the reference service matters to migrating clients. Where its behavior
conflicts with an agreed business rule, document the difference and test the rule independently.

## Alternatives considered

| Option | Benefit | Principal cost or limitation |
| --- | --- | --- |
| Adopt the Node.js reference port | Reuses a working protocol implementation and allows independent releases. | Adds a service, duplicates store and authorization integration, and retains engine-specific SQL and refresh jobs. |
| Build a separate .NET service | Allows independent scaling and shares .NET libraries. | Requires a second host and a supported way to keep its policy, catalog and model in sync with DMS. |
| Embed OneRoster with dedicated SQL projections | Offers a short path to the first endpoints. | Each engine and standard can accumulate its own copy of mapping, access and refresh rules. |
| Build a general framework for derived APIs first | Could support other protocols and external authors. | Commits to a language and extension contracts before a second API has demonstrated common requirements. |
| **Embed OneRoster and bind logical mappings in DMS** | Reuses the running model and request context. Mappings and routing can change independently of protocol code. | Requires new query and authorization work. OneRoster shares the DMS release cycle and runtime resources. |

## Decision

Embed OneRoster in DMS. Use the reference port for examples, fixtures and compatibility comparisons.
Build only the operations needed by the first OneRoster resources. DMS owns execution and the
Configuration Service (CMS) owns centrally managed permissions, enablement and target assignments.

### Host the protocol explicitly

Give each OneRoster service a distinct public base URL identifying its tenant and route context.
Use the API root and discovery path in [sections 2.2 and 2.5 of the REST binding][binding].
DMS Discovery and the service's OpenAPI document must list exactly the operations CMS enables.
Reuse DMS authentication and the no-store policy for education records.
The [current plugin contracts][plugins] support validators and identity services. Adding an external
protocol registration contract would require a separate compatibility decision.

For each enabled operation, implement the [OneRoster 1.2 Rostering REST binding][binding].
Return the OneRoster item or collection envelope and translate failures, including those from
shared DMS middleware, to OneRoster `imsx_StatusInfo` errors. Use the service's public base URL
for references and `Link` headers. Report the authorized, filtered total in `X-Total-Count`,
even for a page beyond the last match.

Handle field selection, filtering, sorting and paging in the module. Existing [Ed-Fi query
parameter handling][parameters] can ignore a OneRoster filter and return the whole collection.
Validate fields and operators, bind values as parameters and define consistent string and
null ordering across engines. For sortable arrays such as class periods, order the visible
values deterministically and sort on the first value in that order.

### Bind business rules to the installed model

Start with small, reviewed, versioned definitions. Authors specify what one result represents,
its stable `sourcedId` and references, required and optional inputs, organization ownership,
descriptor namespaces and translations, fallback and conflict rules, and change dependencies.
Use a limited set of typed operations. A new operation requires implementation and review.

| Mapping example | Logical rule | What varies |
| --- | --- | --- |
| Class title | Produce one class per Section. Follow its CourseOffering and prefer a nonblank `localCourseTitle`. Otherwise use the related Course's `courseTitle`. | DMS resolves the physical joins. The mapping defines precedence and what counts as blank. |
| Student ethnicity | Keep each `hispanicLatinoEthnicity` value with its student and education organization. Resolve conflicts among visible values when producing the user's Demographics record. | The source is StudentEducationOrganizationAssociation in 5.2 and StudentDemographic in 6.1. |

Validate resources, types, paths and cardinality against the installed ApiSchema, including its
extensions. Bind references, presence conditions and storage to the selected [MappingSet][mapping].
Reject missing or ambiguous bindings before serving the affected definition. A mapping error must
leave ordinary Ed-Fi endpoints available.

Recheck descriptor translations for each snapshot. A [Class][binding] requires a course,
a school and at least one term. If an unmapped term descriptor leaves a class with no visible
term, withhold the class. If two translations compete for one value, apply a declared precedence
rule or reject the ambiguity. Never emit a dangling reference or duplicate a `sourcedId` within
a collection.

Key reusable plans by effective schema hash, SQL dialect, relational mapping version, definition
revision and the identity and revision of any policy compiled into the plan. Keep caller data
and store-specific translations out of shared plans. Scope cached translations and projections
to the tenant, store, target and snapshot. Isolate caller-specific results by effective permissions.
An edit confined to a OneRoster definition leaves the [DMS relational mapping version][cadence]
unchanged.

### Separate OneRoster permissions from source data authorization

CMS manages two independent aspects of OneRoster authorization for each application.

| Permission | Purpose |
| --- | --- |
| OneRoster OAuth scopes | Determine which OneRoster operations the application may invoke. |
| Source data authorization policy | Determine which Ed-Fi resources, records and properties may contribute to the application's roster. |

The source policy reuses DMS claim sets, authorization strategies and applicable profiles.
Within one application, [each API client][client-scope] can have narrower education organization
and data store assignments. Use the client's effective limits even when a list is empty.
Never substitute the application's broader grants.

An application can use OneRoster without direct Ed-Fi API access. Applications that use both
APIs receive separate grants and request separate tokens.

#### Token issuance

The [DMS token endpoint][token] currently omits `scope` when forwarding credentials. Preserve
explicit OneRoster scope requests through issuance. Grant only requested, authorized scopes
and report them in the token response per [section 4.2 of the REST binding][issuance].
Keep OneRoster scopes out of provider defaults. Omitted or empty scope must preserve existing
behavior for clients granted Ed-Fi API access. OneRoster-only credentials must not yield an
Ed-Fi access token. Reject requests that mix the two grants.

Give OneRoster tokens a distinct audience or equivalent signed indication of purpose. Before
selecting a store, each API must reject tokens intended for the other API or for both.
This check must cover every protected route, including Ed-Fi `/data` and
[`/changeQueries/v1/availableChangeVersions`][change-versions]. The latter returns the store's
change counter without resolving a resource claim set.

The [6.1 CMS hierarchy][claims61] contains roster resource claims without the OAuth `.readonly`
suffix. The [5.2 hierarchy][claims52] lacks this branch. Neither hierarchy determines OneRoster
OAuth grants. DMS currently [matches scope values to claim-set names][resolver]. For OneRoster,
extend the CMS application contract to supply the source policy directly to DMS. Clients cannot
select a claim set or expand their source permissions through the OAuth `scope` parameter.

#### Request authorization

Each OneRoster request must pass four checks.

1. Authenticate the client, verify its application and tenant, and check the granted OAuth
   scope for the operation. Under [section 4.3 of the REST binding][scopes], demographics require
   their own scope. The core and full roster scopes also cover different sets of operations.
2. Resolve the source policy to one claim set. Use the normal route qualifiers to select the
   client's authorized logical store. For each standard, list the required and optional sources
   for each operation. Deny the operation if the client lacks Read permission on a required
   source. Use an optional source only with Read permission and define how to handle its absence.
3. Resolve applicable profiles per source from trusted assignments. A OneRoster `Accept` header
   cannot select Ed-Fi profiles. Apply profile, relationship, ownership and namespace restrictions
   **before** using facts in joins, fallbacks, aggregates, filters, sorts, counts or pages.
4. Withhold rows that lack a visible required value or reference. Omit optional values only under
   a declared rule. Apply these checks to items, nested parents, references and collections.
   Restrict organizations to the authorized roster hierarchy even where Ed-Fi allows broader reads.

Use one consistent client assignment for the token grants, store, organization limits and
source policy. [Issued tokens can outlive a client move][client-move]. Reject a token from
the previous application. Decline the operation if DMS cannot verify the assignment, resolve
the policy and profiles unambiguously, or enforce an applicable restriction.

For example, the stock 6.1 `RosterVendor` claim set includes the roster demographics claim
but lacks an explicit Read grant for StudentDemographic. Verify source permissions separately
for each standard, including access to district-owned Courses referenced by a school's Sections.

Suppose a staff member works in districts A and B. In 6.1, changing B's StaffDirectory email
must leave the record, order and pages unchanged for an A-only caller. Removing the email
after sorting comes too late. In 5.2, `Staff.electronicMails` has no organization key. Omit
those values unless an explicit policy permits person-level sharing. Apply organization
restrictions to email addresses from `StaffEducationOrganizationContactAssociation`.

### Select the roster snapshot after authorizing the logical store

Keep [Ed-Fi replica, snapshot and write routing][routing] unchanged. A regular replica affects
all eligible Ed-Fi reads. Give OneRoster its own policy keyed by tenant, authorized parent store
and API. The host identifies the API. Clients cannot choose a connection or override the parent.
The Ed-Fi `Use-Snapshot` header cannot change the OneRoster target.

The snapshot is the fixed set of roster data for one publication. It can reside in a read-only
database copy or in materialized roster tables. If it uses a separate database, extend the CMS
catalog with named read targets under the parent and bind OneRoster to the approved target.
Use read-only access when serving requests.

Verify the engine, schema, resource keys and origin of the actual data being read. For copies
that preserve [`dms.DataStoreIdentity.SourceIdentity`][origin], compare it with an independently
trusted parent identity. Bind the snapshot to a trusted publication record identifying the
tenant, parent, committed source data included in the snapshot and mapping revision.
A replacement at the same address must pass its own checks.

Expire cached routing decisions when the assignment expires or the synchronization window ends,
whichever comes first. Fail the request if DMS cannot refresh an expired assignment or the
required snapshot is missing, incompatible, unreachable or too old. Never fall back to live
data or another snapshot during a window.

### Publish scheduled snapshots for full roster reconciliation

Use the standard OneRoster item and collection endpoints. Agree with consumers on the refresh
schedule, the start and end of each synchronization window and the maximum age of the source data.

| Capability | Initial guarantee |
| --- | --- |
| Data freshness | Measure age from capture. Include ordinary roster changes in the next successful refresh. |
| Consistency | Serve records and references across endpoints from one snapshot. Keep totals and page boundaries stable for a given scope, filter and sort order. |
| Identifier stability | Keep `sourcedId` stable across snapshots and never reassign it to another object within the same reconciliation scope. |
| Pagination | Order results deterministically with `sourcedId` as the final tie-breaker. |
| Authorization | Reauthorize every request. Limit token and cache lifetimes to meet the agreed revocation deadline. |
| Reconciliation | Compare complete authorized rosters by stable ID to identify removals from the client's roster. |
| Incremental synchronization | Deferred. |
| Deletion notification | Deferred. |

#### Build and publish the snapshot

1. Capture all enabled resources, relationships and descriptor translations from one committed
   point in time in the authorized store. Use one mapping revision. If the build runs several
   queries against a changing source, preserve the same view across them or abort the build.
   [PostgreSQL Read Committed][pg-isolation] and [SQL Server Read Committed Snapshot][ms-isolation]
   give each statement its own view.
2. Build the next snapshot separately. Validate completeness, identifiers, required references
   and origin before publication. Preserve the information needed to enforce each caller's
   restrictions before combining facts. Do not publish a snapshot for reconciliation when
   unresolved mapping failures could cause unintended roster removals.
3. Publish all resources atomically between windows. Never replace a snapshot with one captured
   earlier. All DMS instances must serve the same snapshot for a given store and window.
   If a build fails, retain the last complete snapshot. Reuse it only if it meets freshness
   and access requirements throughout the next window. Otherwise fail roster reads.

#### Keep authorization current

Ordinary roster changes take effect at the next refresh. Changes that revoke authorization
take precedence over snapshot consistency.

Check current grants, profiles, memberships and consent on every request within the agreed
revocation deadline. Use trusted access data independent of the frozen roster. Reject
reconciliation reads when access changes since capture could make the authorized roster
incomplete, including when reusing a snapshot.

For each client, tenant and route context, all DMS instances must agree on one parent store,
snapshot and authorized view of the roster throughout the window. If DMS cannot confirm
that all three remain unchanged, it must reject the affected client's roster requests for
the rest of the window, even after token renewal.

#### Reconcile only complete imports

The client must stage all required collections and verify that DMS served every page for
the same authorized scope within one window. If verification fails or the import is interrupted,
discard the staged data and restart from the first page in a valid window.

**Only a complete import within one window can justify removals.** The client may remove
missing `sourcedId` values from its local roster for the scope it retrieved. The underlying
Ed-Fi records may still exist.

#### Preserve visible modification times

Treat a roster record as the result of all its visible dependencies. A Course change can affect
one class and leave another unchanged. A membership removal can remove a person from one caller's
roster while the person still exists. A mapping revision can change output without any source write.

The [OneRoster information model][model] requires a UTC `dateLastModified` even for full reads.
Republishing an unchanged record must preserve its timestamp.
Before enabling a mapping, show how it determines when the caller's visible record last
changed. An edit to a hidden field can advance a [source timestamp][stamps] while leaving
the visible record unchanged. Deleting a visible email can change a user while leaving
only older source timestamps.
Retain change evidence when current rows are insufficient. Use the same timestamp precision
for serialization, filtering and sorting on both engines. Test hidden edits, removals and
mapping revisions. A timestamp filter alone cannot communicate removals or guarantee a
complete change history.

#### Future synchronization capabilities

If consumers need to start imports at arbitrary times or run across refreshes, evaluate
retaining multiple snapshots and binding each import to one version. Continue to reauthorize
each request and invalidate affected imports when access changes.

Defer incremental synchronization until there is a contract for committed change boundaries,
old and new dependencies, deletions, loss of visibility and client resynchronization. Never
disclose newly hidden data through a change response.

## Evidence and limits

[DMS-1781] used DMS revision `80335adf1b0d9336bbb2d9aa61f7f39dd8c11097`, isolated PostgreSQL 18.6
and SQL Server 2025 CU11 databases, and synthetic data. All 105 existing controls and 18 temporary
cases passed. The controls covered [routing][route-tests], [parent authorization][parent-tests],
[snapshot availability][snapshot-tests] and [people relationships][people-tests].
The temporary cases recorded 2,010 HTTP exchanges, including expected failures.
The hosts ran the Ed-Fi API. Experimental queries and routing simulations exercised proposed
behavior separately. No OneRoster endpoint was deployed.

- **Mappings.** Both examples ran on both engines with Data Standards 5.2 and 6.1, each with
  and without the Sample extension. The experimental binder rejected the obsolete ethnicity
  path on 6.1. This establishes feasibility for those paths only.
- **Access.** Grouping shared people before restricting school contributions let B's changes
  move staff onto A's first page and change A's filtered count from one to zero. Restricting
  contributors first kept A's results identical. A narrower grant took effect once supplied
  to the request. An older copy still returned a student whose membership the primary had lost.
- **Routing.** An independently seeded database passed the schema check and served different
  records when configured as a replica. In a separate test, a PostgreSQL clone and a SQL Server
  snapshot retained the parent's source identity after their contents fell behind. Schema
  compatibility, origin and freshness therefore need distinct checks.
- **Changes.** Updating only the Course changed the fallback class title from Algebra to Algebra I.
  The class with a local title stayed the same. Both Sections retained their change versions and
  timestamps. Taking the latest timestamp across all three resources flagged both classes.
- **Cost.** A database-only comparison used 10,000 people, 2,000 shared across two schools.
  The table shows median time to count matches and fetch a 50-row page for one district over
  30 trials per query. The count and page ran as separate statements without concurrent writes.

  | Engine | Live query | Ordinary view | Refreshed table | Table with current membership check |
  | --- | ---: | ---: | ---: | ---: |
  | PostgreSQL | 7.00 ms | 7.07 ms | 4.40 ms | 6.81 ms |
  | SQL Server with read committed snapshot | 15.53 ms | 15.79 ms | 8.75 ms | 14.66 ms |

  The unchecked table retained a departed person. Rechecking membership consumed much of the
  saving and still left attribute and consent freshness unresolved. These figures describe
  a simplified model with one client. Production throughput remains unmeasured.

Identity, application context and catalog inputs used test doubles. The study simulated
independent routing with distinguishable records. It did not test scheduled publication or
complete imports across refreshes. Real token issuance, CMS propagation, operator-managed
replication, extension-specific access and OneRoster conformance remain unverified.

## Consequences and implementation strategy

Operators must schedule and monitor refreshes, provide storage for the published snapshot and
the next build, and communicate synchronization windows to clients. The [existing DMS snapshot
routing][routing] leaves creation and refresh to operators. Mapping authors can revise rules
without maintaining a SQL implementation per engine. DMS takes on another protocol and must
enforce current access against older roster data. Revisit separate hosting if workload isolation
or independent releases become requirements.

1. **Prove the complete class read.** Implement `GET /ims/oneroster/rostering/v1p2/classes`
   and its `/{sourcedId}` item route against a published snapshot with real tokens, discovery,
   query handling and errors.
   Exercise both engines, the two tested standards, extensions, missing and conflicting term
   translations, required references and reversed insertion order for class periods.
2. **Prove authorization isolation.** With OpenIddict and Keycloak, test omitted, mixed,
   partially authorized and subset scope requests. Verify the grants in the token and response.
   Check rejection across APIs in both directions, including Change Queries, and preserve
   existing Ed-Fi clients' behavior. Test two clients with different limits under one application,
   empty assignments and an unexpired token after a client moves to another application.
3. **Prove multi-school access.** Add representative users and demographics. Test two tenants,
   callers with either district, both or neither, conflicting facts and ambiguous profiles.
   Vary source permissions while holding OAuth scopes fixed. Compare complete authorized
   results by stable ID on fixed datasets, including timestamps, references, totals and pages.
4. **Prove reconciliation on both engines.** Insert, withdraw and reorder records during capture
   and between pages of users, classes and enrollments. For unchanged permissions, verify that
   each expected ID appears exactly once, totals match and references resolve across endpoints.
   Confirm that a withdrawal after capture appears as a removal after the next successful refresh.
   An interrupted import or one spanning two windows must cause no local removals.
5. **Test publication and revocation.** Exercise incomplete builds, late refreshes, expired
   snapshots and requests served by different DMS instances across a window boundary. Revoke
   a grant, membership or consent between pages. Verify that affected reads stop within the
   deadline and a client cannot continue the import by renewing its token.
6. **Prove independent routing.** Test an actual copy, a wrong source, stale access data,
   replacement at the same address and a CMS outage after caching the target assignment.
   Verify ordinary Ed-Fi reads and writes retain their destinations.
7. **Expand and qualify.** Use the [reference service's 24 read operations][endpoints] as a
   compatibility baseline. Decide separately which nested routes to include. Compare database
   copies and materialized roster tables on both engines at realistic tenant sizes. Measure build
   time, storage, writer blocking, impact on Ed-Fi traffic and time to complete a full import.
   Include SQL Server installations without snapshot isolation.

## Open decisions and scope boundaries

Before rollout, confirm that intended consumers can complete and restart full imports within
scheduled windows. Agree on window length, refresh frequency, maximum snapshot age and who
operates the refresh job. Choose the physical snapshot implementation after measuring both
options against these requirements and the access revocation deadline.

Before enabling a resource, agree on identifier stability across roles, stores and migrations,
conflicting organization values, consent, descriptor overrides and behavior for hidden records.
Agree on a common response from both providers when a client holds only some of the
requested OneRoster scopes. Set a revocation deadline and measure it across tokens, catalogs
and data copies.
Confirm the supported Data Standards, including whether 6.2 is required, and the intended
certification scope. This ADR makes no release commitment.

Before proposing a general framework, test whether a second read API, such as a school
attendance summary, can reuse the mapping, authorization and routing decisions.
The mapping file format, public plugin contracts and incremental delivery mechanisms remain open.
A future MetaEd plugin could validate and generate the same definitions at build time. DMS would
still validate them against the installed model. Assessment registration, write operations and
other OneRoster services require separate product decisions.

[DMS-1417]: https://edfi.atlassian.net/browse/DMS-1417
[DMS-1781]: https://edfi.atlassian.net/browse/DMS-1781
[DMS-1416]: https://edfi.atlassian.net/browse/DMS-1416
[prd]: ../docs/PRD-Ed-Fi-API-v8.1.md
[ods]: https://docs.ed-fi.org/reference/oneroster/
[endpoints]: https://docs.ed-fi.org/reference/oneroster/data-model/endpoint-source-mapping/
[port]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/tree/9339c9de29f5c86945b77703d89615d943e6ac55
[ods-paging]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/OneRosterQueryService.js#L196-L222
[port-paging]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/src/services/database/OneRosterQueryService.js#L190-L216
[binding]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html
[model]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html
[stamps]: ../docs/RELATIONAL-BACKEND.md#stored-stamps-and-tracked-change-tables
[pg-isolation]: https://www.postgresql.org/docs/current/transaction-iso.html
[ms-isolation]: https://learn.microsoft.com/en-us/sql/t-sql/statements/set-transaction-isolation-level-transact-sql?view=sql-server-ver17
[issuance]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html#Main4p2
[scopes]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html#Main4p3
[client-scope]: ../docs/API-CLIENT-AND-INSTANCE-CONFIGURATION.md#api-client-education-organization-scope
[client-move]: ../docs/API-CLIENT-AND-INSTANCE-CONFIGURATION.md#moving-a-client-to-another-application
[token]: ../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Modules/TokenEndpointModule.cs#L97
[change-versions]: ../src/dms/core/EdFi.DataManagementService.Core/ApiService.cs#L621
[plugins]: ../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Infrastructure/DmsPluginContracts.cs
[parameters]: adr-unknown-query-parameters-DMS-1589.md
[mapping]: ../src/dms/backend/EdFi.DataManagementService.Backend.External/MappingSetContracts.cs
[cadence]: ../docs/RELATIONAL-BACKEND.md#relationalmappingversion-release-cadence
[claims61]: ../src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/Standards/ds61/Claims.json#L5910
[claims52]: ../src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/Standards/ds52/Claims.json
[resolver]: ../src/dms/core/EdFi.DataManagementService.Core/Security/ClaimSetResolver.cs
[routing]: ../docs/SNAPSHOTS-AND-READ-REPLICAS.md
[origin]: ../src/dms/backend/EdFi.DataManagementService.Backend/DocumentCachePhysicalSourceFingerprintReaderSupport.cs
[route-tests]: ../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/DerivativeRoutingScenario.cs
[parent-tests]: ../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/DerivativeParentAuthorizationScenario.cs
[snapshot-tests]: ../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/SnapshotUnavailableScenario.cs
[people-tests]: ../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/PeopleRelationshipGetManyStudentScenario.cs
