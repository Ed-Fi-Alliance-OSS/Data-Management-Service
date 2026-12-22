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
on PostgreSQL and SQL Server. Start with live reads from the authorized data store's primary
database. Allow operators to direct OneRoster to a separate read target once DMS can verify its
origin and the freshness of the data used to authorize access.

**Only authorized facts may influence a caller's roster.** When a student attends two schools,
changes visible only to the second school must leave the first school's results unchanged,
including values, totals, sort order and page boundaries.

OneRoster permissions are independent of direct Ed-Fi API permissions. An application can
retrieve an authorized roster without receiving access to the underlying Ed-Fi API endpoints.

Guarantee consistency within each live response. Clients can page through a roster, but a live
scan cannot reliably identify removals during concurrent changes. Defer consistency across
requests, incremental synchronization and deletion tracking until consumer requirements
justify the added complexity.

## Context and decision drivers

[Ed-Fi API product requirements][prd] describe the need to give instructional applications roster
access using existing data and credentials. The [Ed-Fi OneRoster service for ODS/API][ods] runs
as a separate Node.js application. It resolves the ODS instance through EdFi_Admin and reads
periodically refreshed database objects. The [DMS reference port][port] adapts that approach
with SQL for each combination of Data Standard and database engine.

Both the [ODS/API application][ods-paging] and the [DMS port][port-paging] serve relatively
stable pages between projection refreshes. Neither guarantees a consistent roster across
multiple requests, complete incremental change detection or reliable deletion notifications.
Live reads improve freshness by removing the wait for a refresh. They also allow each
committed change to affect the next page a client retrieves.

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

Register a built-in module under the configured tenant and route prefixes. Use the same CMS
settings to enable operations and advertise them in DMS Discovery and the OneRoster OpenAPI
document. Publish that document at the discovery path in [section 2.5 of the REST binding][binding].
Reuse DMS authentication and the no-store policy for education records.
The [current plugin contracts][plugins] support validators and identity services. Adding an external
protocol registration contract would require a separate compatibility decision.

For each enabled operation, implement the [OneRoster 1.2 Rostering REST binding][binding].
Return the OneRoster item or collection envelope and translate failures, including those from
shared DMS middleware, to OneRoster `imsx_StatusInfo` errors. Build reference URLs and `Link`
headers from the public route, including tenant and route prefixes. Report the authorized,
filtered total in `X-Total-Count`, even for a page beyond the last match.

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

Recheck descriptor translations when the data changes. A [Class][binding] requires a course,
a school and at least one term. If an unmapped term descriptor leaves a class with no visible
term, withhold the class. If two translations compete for one value, apply a declared precedence
rule or reject the ambiguity. Never emit a dangling reference or duplicate a `sourcedId` within
a collection.

Key reusable plans by effective schema hash, SQL dialect, relational mapping version, definition
revision and the identity and revision of any policy compiled into the plan. Keep caller data
and store-specific translations out of shared plans. Scope cached translations and projections
to the tenant, store and target, and invalidate them when their inputs change. An edit confined
to a OneRoster definition leaves the [DMS relational mapping version][cadence] unchanged.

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
Ed-Fi behavior without granting OneRoster access. Reject requests that mix the two grants.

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
after sorting comes too late. In 5.2, Staff email has no organization key. Omit it unless
an explicit policy permits sharing it as a person-level value.

### Select the database after authorizing the logical store

Keep [Ed-Fi replica, snapshot and write routing][routing] unchanged. A regular replica affects
all eligible Ed-Fi reads. Give OneRoster its own policy keyed by tenant, authorized parent store
and API. The host identifies the API. Clients cannot choose a connection or override the parent.
The Ed-Fi `Use-Snapshot` header cannot change the OneRoster target.

Start with an explicit primary policy. For independent routing, extend the CMS catalog with named
read targets under the parent and bind the API to one target. Use read-only access. Before
serving a copy, verify engine, schema, resource keys, expected origin and access-data freshness.
For copies that preserve [`dms.DataStoreIdentity.SourceIdentity`][origin], compare it with an
independently trusted parent identity. Require separate evidence of which committed changes
reached the copy, such as a trusted publication record tied to the copied data. Checking a
membership against the same stale copy cannot detect a revocation.

Limit how long DMS may reuse a routing decision, including an explicit choice of primary.
Fail the roster request if an expired assignment cannot be refreshed or a required target is
missing, incompatible, unreachable or too old. Never silently switch databases. Bind origin
and freshness checks to the tenant, parent and actual copy being read. A replacement at
the same address must pass its own checks.

### Start with live reads and full roster retrieval

Support full roster retrieval through standard OneRoster collection endpoints. The initial
implementation provides the following guarantees.

| Capability | Initial guarantee |
| --- | --- |
| Data freshness | Read directly from the authorized primary database. |
| Response consistency | Return records, references and totals from a single point in time within each request. |
| Identifier stability | Produce stable `sourcedId` values according to each resource's identity rules. |
| Pagination | Order results deterministically with `sourcedId` as the final tie-breaker. |
| Authorization | Reauthorize every request. Limit token and cache lifetimes to meet the agreed revocation deadline. |
| Cross-request consistency | No guaranteed snapshot across pages or endpoints. |
| Incremental synchronization | Deferred. |
| Deletion notification | Deferred. |

Read authorization relationships, filtered totals, page rows and references from the same
target at one point in time. If several statements are needed, use a transaction that
preserves that view or fail the request. [PostgreSQL Read Committed][pg-isolation] and
[SQL Server Read Committed Snapshot][ms-isolation] give each statement its own view.
A membership change between statements could leave a count of one and an empty first page.

Concurrent changes can move records between pages. A client using `offset` and `limit` may
receive a record twice or skip it entirely. An enrollment can refer to a user added after the
client fetched the users collection. **Absence from a live scan does not establish removal.**
Use live scans for consumers that can tolerate this drift. If a consumer must reconcile
withdrawals from a full roster, require a consistent retrieval mechanism before rollout.

Treat a roster record as the result of all its visible dependencies. A Course change can affect
one class and leave another unchanged. A membership removal can remove a person from one caller's
roster while the person still exists. A mapping revision can change output without any source write.

The [OneRoster information model][model] requires a UTC `dateLastModified` even for full reads.
Before enabling a mapping, show how it determines when the caller's visible record last
changed. An edit to a hidden field can advance a [source timestamp][stamps] while leaving
the visible record unchanged. Deleting a visible email can change a user while leaving
only older source timestamps.
Retain change evidence when current rows are insufficient. Use the same timestamp precision
for serialization, filtering and sorting on both engines. Test hidden edits, removals and
mapping revisions. A timestamp filter alone cannot communicate removals or guarantee a
complete change history.

#### Future synchronization capabilities

If consumers require authoritative reconciliation across requests, evaluate a consistent
roster snapshot or a mechanism that detects changes during retrieval and requires the client
to restart. Both approaches must reauthorize each request and prevent continued access after
revocation. Independent read targets leave room for materialized projections or snapshots.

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
independent routing with distinguishable records. Real token issuance, CMS propagation,
operator-managed replication, extension-specific access and OneRoster conformance remain unverified.

## Consequences and implementation strategy

Operators can start with one deployment and no refresh job. Mapping authors can revise rules
without maintaining a SQL implementation per engine. DMS takes on another protocol, more complex
authorization and additional load on the primary. Measure the impact on ordinary Ed-Fi traffic
before rollout. Revisit separate hosting if workload isolation or independent releases become
requirements.

1. **Prove the complete class read.** Implement `GET /ims/oneroster/rostering/v1p2/classes`
   and its `/{sourcedId}` item route with real tokens, discovery, query handling and errors.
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
4. **Test concurrent writes.** Verify response consistency on both engines. Where the count
   and page use separate statements, attempt a membership change between them. Test SQL Server
   targets without snapshot isolation. Measure writer blocking and skipped or duplicated records.
   Compare live scans with periodically refreshed projections against consumer requirements.
5. **Prove independent routing.** Test an actual copy, a wrong source, stale access data,
   replacement at the same address and a CMS outage after caching the primary assignment.
   Verify ordinary Ed-Fi reads and writes retain their destinations.
6. **Expand and qualify.** Use the [reference service's 24 read operations][endpoints] as a
   compatibility baseline. Decide separately which nested routes to include. Measure full
   scans through the last page at realistic tenant sizes under concurrent writes. Consider
   materialization only if live reads miss an agreed performance or synchronization requirement
   and refresh can meet the access revocation deadline.

## Open decisions and scope boundaries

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
