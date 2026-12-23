---
jira: DMS-1417
---

# ADR: Support OneRoster through metadata-driven, read-only APIs hosted within DMS

**Status:** Proposed for architectural review \
**Date:** 2026-12-21 \
**Related work:** [DMS-1417] · [DMS-1781] · [DMS-1416]

## Executive summary

Host OneRoster 1.2 Rostering as an optional, read-only module in the Data Management Service
(DMS). Define roster rules once in versioned mappings and bind them to the installed Ed-Fi
model on PostgreSQL and SQL Server. Operators can select a OneRoster read target independently
of ordinary Ed-Fi traffic.

Authorize every roster read. An application can receive OneRoster access without direct Ed-Fi
API access. **Only authorized facts may influence a caller's roster**, including values,
modification times, counts, sort order and page boundaries.

Refresh roster data on a configurable schedule by default so consumers can plan full imports
between refreshes. Support deterministic paging and filtering by modification time. Refreshes
and access changes can affect an import, so consumers should confirm unexpected absences
before removing records from a local roster.

## Context and decision drivers

The [Ed-Fi API product requirements][prd] describe the need to give instructional applications
roster access using existing data and credentials. The [Ed-Fi OneRoster service for ODS/API][ods]
runs as a separate Node.js application. It resolves the ODS instance through EdFi_Admin and reads
periodically refreshed database objects. The [DMS reference port][port] adapts that approach
with SQL for each combination of Data Standard and database engine.

DMS already resolves tenants and data stores, enforces access policies and compiles a relational
model for each installed schema. A built-in OneRoster module can reuse those capabilities.
Versioned mappings let authors adapt roster rules to Data Standard and extension changes
without maintaining separate versions of the same rule for each database engine.

Preserve ordinary Ed-Fi behavior, isolate data across tenants and organizations, and return
equivalent results on both engines. Use the reference port for compatibility comparisons.
Where its behavior conflicts with an agreed business rule, document the difference and test
the rule independently.

## Alternatives considered

| Option | Benefit | Principal cost or limitation |
| --- | --- | --- |
| Adopt the Node.js reference port | Reuses a working protocol implementation and allows independent releases. | Adds a service, duplicates store and authorization integration, and retains engine-specific SQL and refresh jobs. |
| Build a separate .NET service | Allows independent scaling and shares .NET libraries. | Requires a second host and a supported way to keep its policy, catalog and model in sync with DMS. |
| Embed OneRoster and write mappings directly in SQL | Offers a short path to the first endpoints. | Each engine and standard can accumulate its own copy of mapping and access rules. |
| Build a general framework for derived APIs first | Could support other protocols and external authors. | Commits to a language and extension contracts before a second API has demonstrated common requirements. |
| **Embed OneRoster and bind logical mappings in DMS** | Reuses the running model and request context. Mappings and routing can change independently of protocol code. | Requires new query and authorization work. OneRoster shares the DMS release cycle and runtime resources. |

## Decision

DMS hosts the protocol, binds the mappings and enforces access on each read. The DMS
Configuration Service (CMS) manages enabled operations, permissions and read target assignments.
Limit the initial mapping capabilities to those needed by the first OneRoster resources.

### Expose OneRoster through its own REST endpoints

Give each OneRoster service a distinct public base URL identifying its tenant and route context.
Use the API root and discovery path in [sections 2.2 and 2.5 of the REST binding][binding].
DMS Discovery and the service's OpenAPI document must list exactly the operations CMS enables.
Reuse DMS authentication and the no-store policy for education records.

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

Each reviewed, versioned mapping defines what one record represents, its `sourcedId`, references
and modification time. It specifies required and optional inputs, organization ownership,
descriptor namespaces and translations, and how to resolve missing or conflicting values.
Authors use a limited set of typed operations. Adding one requires implementation and review.

| Mapping example | Logical rule | What varies |
| --- | --- | --- |
| Class title | Produce one class per Section. Follow its CourseOffering and prefer a nonblank `localCourseTitle`. Otherwise use the related Course's `courseTitle`. | DMS resolves the physical joins. The mapping defines precedence and what counts as blank. |
| Student ethnicity | Keep each `hispanicLatinoEthnicity` value with its student and education organization. Resolve conflicts among visible values when producing the user's Demographics record. | The source is StudentEducationOrganizationAssociation in 5.2 and StudentDemographic in 6.1. |

Validate resources, types, paths and cardinality against the installed ApiSchema, including its
extensions. Bind references, presence conditions and storage to the selected [MappingSet][mapping].
Reject missing or ambiguous bindings before serving the affected mapping. A mapping error must
leave ordinary Ed-Fi endpoints available.

Validate descriptor translations against the data used for the request. A [Class][model]
requires a course, a school and at least one term. If an unmapped term descriptor leaves a
class with no visible term, withhold the class. Resolve competing translations by declared
precedence or reject the ambiguity. Ensure references are valid in the data used to produce
the record and each `sourcedId` is unique within its collection.

Reuse a query plan only for the same effective schema hash, SQL dialect, relational mapping
version, OneRoster mapping revision and compiled policy identities and revisions. Keep caller
data and store-specific translations out of shared plans. Isolate cached translations and
projections by tenant, store and read target, and caller-specific results by effective permissions.
Editing a OneRoster mapping alone leaves the [DMS relational mapping version][cadence] unchanged.

### Separate OneRoster permissions from source data authorization

CMS manages two independent aspects of OneRoster authorization for each application.

| Permission | Purpose |
| --- | --- |
| OneRoster OAuth scopes | Determine which OneRoster operations the application may invoke. |
| Source data authorization policy | Determine which Ed-Fi resources, records and properties may contribute to the application's roster. |

The Ed-Fi API currently [matches scope values to claim-set names][resolver]. For OneRoster,
extend the CMS application contract to supply the source policy directly to DMS. The policy
uses DMS claim sets, authorization strategies and applicable profiles. Clients cannot select
a claim set or expand source permissions through the OneRoster `scope` parameter.

The [6.1 CMS hierarchy][claims61] includes roster resource claims without the OAuth `.readonly`
suffix. The [5.2 hierarchy][claims52] lacks this branch. Neither hierarchy determines OneRoster
OAuth grants. For example, the stock 6.1 `RosterVendor` claim set includes a roster demographics
claim but lacks an explicit Read grant for StudentDemographic.

#### Token issuance

Applications using both APIs receive separate grants and request separate tokens.
The [DMS token endpoint][token] currently omits `scope` when forwarding credentials. Preserve
explicit OneRoster scope requests through issuance. Grant only requested, authorized OneRoster
scopes and report them in the token response per [section 4.2 of the REST binding][issuance].
Keep OneRoster scopes out of provider defaults. Omitted or empty scope must preserve existing
behavior for clients granted Ed-Fi API access. OneRoster-only credentials must not yield an
Ed-Fi access token. Reject requests that mix the two grants.

Give OneRoster tokens a distinct audience or equivalent signed indication of purpose. Before
selecting a store, each API must reject tokens intended for the other API or for both.
This check must cover every protected route, including Ed-Fi `/data` and
[`/changeQueries/v1/availableChangeVersions`][change-versions]. The latter returns the store's
change counter without resolving a resource claim set.

#### Request authorization

Enforce the [API client's effective limits][client-scope] on education organizations and data
stores, even when a list is empty. Never substitute the application's broader grants.

1. Authenticate the client, verify its application and tenant, and check the granted OAuth
   scope for the operation. Under [section 4.3 of the REST binding][scopes], demographics require
   their own scope. The core and full roster scopes also cover different sets of operations.
2. Use the route qualifiers to select the client's authorized logical data store. Resolve the
   source policy to one claim set. For each operation and Data Standard, distinguish required
   and optional source resources. Deny the operation if the client lacks Read permission on
   a required resource. Use an optional resource only with Read permission and define how to
   handle its absence.
3. Resolve applicable profiles per source from trusted assignments. A OneRoster `Accept` header
   cannot select Ed-Fi profiles. Apply profile, relationship, ownership and namespace restrictions
   **before** using facts in joins, fallbacks, aggregates, filters, sorts, counts or pages.
4. Withhold records that lack a visible required value or reference, such as a district-owned
   Course referenced by a school's Section. Omit optional values only under a declared rule.
   Apply these checks to items, nested parents, references and collections. Restrict organizations
   to the authorized roster hierarchy even where Ed-Fi allows broader reads.

Use one consistent client assignment for the token grants, store, organization limits and
source policy. [Issued tokens can outlive a client move][client-move]. Reject a token from
the previous application. Decline the operation if DMS cannot verify the assignment, resolve
the policy and profiles unambiguously, or enforce an applicable restriction.

Suppose a staff member works in districts A and B. In 6.1, changing B's
StaffDirectory email must leave the record, order and pages unchanged for an A-only caller.
Removing the email after sorting comes too late. In 5.2, `Staff.electronicMails` has no
organization key. Omit those values unless an explicit policy permits person-level sharing.
Apply organization restrictions to addresses from `StaffEducationOrganizationContactAssociation`.

### Choose a read target for the authorized data store

After authorizing the logical data store, DMS selects the physical OneRoster read target
assigned in CMS for that tenant and store. Selecting a target cannot expand the client's
permissions. Clients cannot choose a connection or override the target through the Ed-Fi
`Use-Snapshot` header. Keep [Ed-Fi replica, snapshot and write routing][routing] unchanged.

Use read-only access. Verify the target's engine, schema, resource keys and origin against the
authorized store, including after replacement. A copy can retain the store's
[`SourceIdentity`][origin] long after its data falls behind. Reject the request if DMS cannot
verify the assignment, reach the approved target or enforce the caller's restrictions.

Serve periodically refreshed roster data by default, as in the Node.js implementations.
Operators configure the refresh schedule, share it with consumers, monitor refresh failures
and document expected data age.

Materialized roster projections and database snapshots are candidates for scheduled refreshes.
Both require storage and refresh work. If DMS offers live reads, operators can opt in when
freshness outweighs stability during imports and the added load on the source. Evaluate access
separately. A stale membership or consent decision can expose a record even when its age is
acceptable for rostering.

### Support full roster reads and timestamp filters

The [OneRoster implementation guide][guide] describes bulk REST retrieval as a sequence of
paged requests. The [REST binding][binding] and [provider certification requirements][certification]
leave consistency across requests to the provider. Support full reads using `limit` and
`offset`, as in the [ODS/API application][ods-paging] and [DMS port][port-paging].

Consumers can use the interval between scheduled refreshes as a **synchronization window**.
During that interval, ordinary source edits should leave published roster data unchanged.
Collections may refresh independently, and an import that overlaps a refresh can see changes
between pages. With live reads, source edits can affect any page.

**DMS authorizes each read independently.** Access changes can affect results even within a
synchronization window. A full read across collections can span multiple points in time.
Defer guaranteed incremental synchronization and deletion notifications.

- **Identity and paging.** Keep each object's `sourcedId` stable within its logical data store,
  regardless of the read target. Never reassign it to another object. Use it as the final sort
  key. For the same query, data, mappings and permissions, both engines must return the same
  pages and authorized total.
- **Changes between requests.** A data or access change can [shift page boundaries][paging],
  causing skipped or repeated records. An enrollment may reference a user missing from an
  earlier read of users.
- **Modification times.** Each mapping defines how it derives the required UTC
  [`dateLastModified`][model] from authorized data. Support filtering on that value and
  document which changes it captures. A Course change can alter a class title without
  advancing the Section's [timestamp][stamps]. As in the [reference service][timestamps],
  timestamp filters can miss derived changes and cannot report which records disappeared.

#### Interpreting missing records

Suppose a client reads the first page of enrollments. A refresh removes one of those records,
moving the first enrollment on page two onto page one. The client skips it and may unenroll
a student by mistake. If the same refresh adds a record at the end, the total stays unchanged.

Consumers can [compare successive full reads][sync] by `sourcedId` for the same authorized
scope. An absence may reflect a paging gap, a loss of visibility or a deletion. Conversely,
an ended enrollment may still appear with an `endDate`. Consumers should confirm unexpected
absences before removing local records.

## Evidence and limits

[DMS-1781] tested DMS revision `80335adf1b0d9336bbb2d9aa61f7f39dd8c11097` with synthetic data
on PostgreSQL 18.6 and SQL Server 2025 CU11. **The hosts ran the Ed-Fi API. No OneRoster
endpoint was deployed.** Experimental queries and routing simulations exercised proposed
behavior separately.

All 105 existing controls and 18 temporary cases passed. The controls covered [routing][route-tests],
[authorization of the logical store][parent-tests], [snapshot availability][snapshot-tests]
and [people relationships][people-tests]. The temporary cases recorded 2,010 HTTP exchanges,
including expected failures.

- **Mappings.** The class title and ethnicity examples ran on both engines for Data Standards
  5.2 and 6.1, with and without the Sample extension. The experimental binder rejected the
  obsolete ethnicity path on 6.1. These results cover only the tested paths.
- **Access.** Combining records for shared staff before applying organization restrictions
  let district B's changes move staff onto district A's first page and change A's filtered
  count from one to zero. Restricting contributors first kept A's results identical. A narrower
  grant took effect once supplied to the request. An older copy still returned a student whose
  membership had been removed on the primary.
- **Routing.** An independently seeded database passed the schema check and served different
  records when configured as a replica. In a separate test, a PostgreSQL clone and a SQL Server
  snapshot retained the original store's identity after their contents fell behind. Schema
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

## Consequences

Mapping authors maintain one rule across engines. OneRoster shares the Ed-Fi API's runtime
resources and release cycle. Revisit separate hosting if workload isolation or independent
releases become requirements. Clients can start imports at any time but must account for
changes during retrieval when deciding whether to act on missing records.

### Validation priorities

1. **Class reads.** Exercise discovery, item and collection reads, queries and errors with real
   tokens on both engines and tested standards. Include extensions, missing or conflicting
   term translations, required references and class period ordering.
2. **API isolation.** With OpenIddict and Keycloak, test omitted, mixed and partially granted
   scopes, narrow and empty client assignments, and tokens issued before a client moves.
   Verify token separation across APIs, including Change Queries, and preserve Ed-Fi behavior.
3. **Multi-school access.** Test shared users and demographics across tenants, districts, source
   permissions and profiles. Verify that hidden facts cannot affect visible values, timestamps,
   references, totals or pages.
4. **Full reads.** With fixed data, mappings and permissions, verify each ID appears once per
   collection, totals match and references resolve. With scheduled refreshes, verify that
   ordinary source edits leave published data unchanged between refreshes and test paging
   across a refresh. Distinguish ended enrollments from deleted ones and check timestamp
   filters against each mapping's rules.
5. **Routing and revocation.** Test wrong or replaced targets, stale access data, refresh failures
   and CMS outages. Measure the delay after changes to grants, membership or consent between
   requests. Verify that ordinary Ed-Fi routing remains unchanged.
6. **Compatibility and cost.** Use the [reference service's 24 read operations][endpoints] as a
   compatibility baseline. Measure import time, freshness, storage and impact on writes for
   live reads, projections and snapshots at realistic tenant sizes on both engines, including
   SQL Server without snapshot isolation.

## Open decisions and scope boundaries

### Decisions before rollout

- **Resource mappings.** Before enabling a resource, agree on identity across roles, stores
  and migrations, conflicting organization values, consent, descriptor overrides and the
  treatment of hidden records.
- **Interoperability.** Agree on how OpenIddict and Keycloak should respond when only some
  requested OneRoster scopes are authorized. Confirm which Data Standards to support, whether
  to include 6.2, which nested routes to offer and the intended certification scope.
- **Read targets.** Choose how to provide scheduled refreshes, agree on acceptable staleness
  and assign responsibility for operating the refresh. Use consumer needs and workload
  measurements to decide whether to offer live reads.
- **Revocation.** Agree on how quickly access changes must take effect. Measure the delay across
  tokens, catalogs, caches and data copies. Decide whether meeting that target requires
  coordinated invalidation across DMS instances.

### Options if consumers need stronger synchronization

Determine how consumers handle missing records and whether automated reconciliation requires
a point-in-time roster. The following options remain open.

| Option | Benefit | Trade-off |
| --- | --- | --- |
| Publish related collections together from one source state | References agree at publication. | Adds coordination, storage and recovery work. An import can still span publications. |
| Guarantee a consistent roster across all collections throughout a synchronization window | Consumers can reliably reconcile complete imports while access remains unchanged. | Requires coordinated publication, recovery from failed refreshes and rules for interrupted imports. |
| Bind each import to a retained snapshot | Clients can start at any time and continue across refreshes. | Requires snapshot retention, expiry rules and possibly a protocol extension. |
| Track changes to derived records | Detects changes caused by related records and mapping revisions. | Requires dependency tracking, history and additional processing. |
| Notify clients of removals | Reduces reliance on full comparisons. | Must distinguish deletion from loss of visibility without disclosing restricted data. |

Any stronger consistency guarantee must preserve per-request authorization. A change in access
may require interrupting an import.

### Scope boundaries

The mapping file format remains open. A future MetaEd plugin could validate and generate
mappings at build time. DMS would still validate them against the installed model.

The [current plugin contracts][plugins] support validators and identity services. A public
protocol registration contract requires a separate compatibility decision. Before proposing
a general framework, test whether a second read API, such as a school attendance summary,
can reuse the mapping, authorization and routing decisions.

Assessment registration, write operations and other OneRoster services require separate
product decisions. This ADR makes no release commitment.

[DMS-1417]: https://edfi.atlassian.net/browse/DMS-1417
[DMS-1781]: https://edfi.atlassian.net/browse/DMS-1781
[DMS-1416]: https://edfi.atlassian.net/browse/DMS-1416
[prd]: ../docs/PRD-Ed-Fi-API-v8.1.md
[ods]: https://docs.ed-fi.org/reference/oneroster/
[guide]: https://standards.1edtech.org/oneroster/guides/standards/v1p2/impl#real-time-bulk-exchange-of-one-roster-information
[certification]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/cert#service-provider-certification
[paging]: https://docs.ed-fi.org/reference/oneroster/using-the-api/pagination/#data-that-changes-while-you-page
[sync]: https://docs.ed-fi.org/reference/oneroster/using-the-api/common-tasks/#keeping-data-in-sync
[timestamps]: https://docs.ed-fi.org/reference/oneroster/using-the-api/data-behaviors/#datelastmodified
[endpoints]: https://docs.ed-fi.org/reference/oneroster/data-model/endpoint-source-mapping/
[port]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/tree/9339c9de29f5c86945b77703d89615d943e6ac55
[ods-paging]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/OneRosterQueryService.js#L196-L222
[port-paging]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/src/services/database/OneRosterQueryService.js#L190-L216
[binding]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html
[model]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html
[stamps]: ../docs/RELATIONAL-BACKEND.md#stored-stamps-and-tracked-change-tables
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
