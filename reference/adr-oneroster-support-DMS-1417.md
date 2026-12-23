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
on PostgreSQL and SQL Server. Let operators select a read target for OneRoster independently
of ordinary Ed-Fi traffic.

**Only authorized facts may influence a caller's roster.** When a student attends two schools,
changes visible only to the second school must leave the first school's results unchanged,
including values, totals, sort order and page boundaries.

OneRoster permissions are independent of direct Ed-Fi API permissions. An application can
retrieve an authorized roster without receiving access to the underlying Ed-Fi API endpoints.

Authorize each request. Support full roster reads with deterministic paging and filtering by
modification time. Data and access can change between requests. Consumers should confirm
unexpected absences before removing records from a local roster.

## Context and decision drivers

[Ed-Fi API product requirements][prd] describe the need to give instructional applications roster
access using existing data and credentials. The [Ed-Fi OneRoster service for ODS/API][ods] runs
as a separate Node.js application. It resolves the ODS instance through EdFi_Admin and reads
periodically refreshed database objects. The [DMS reference port][port] adapts that approach
with SQL for each combination of Data Standard and database engine.

The [OneRoster implementation guide][guide] describes bulk REST retrieval as a sequence of
paged requests. The [REST binding][binding] and [provider certification requirements][certification]
leave consistency across requests to the provider. Both the [ODS/API application][ods-paging]
and the [DMS port][port-paging] page through periodically refreshed data using `offset`.
The [Ed-Fi paging guidance][paging] acknowledges that data can change mid-read.

Suppose a client reads the first page of enrollments. A refresh removes one of those records,
moving the first enrollment on page two onto page one. The client skips it and may unenroll
a student by mistake. If the same refresh adds a record at the end, the total stays unchanged.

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
descriptor namespaces and translations, fallback and conflict rules, and the modification time rule.
Use a limited set of typed operations. A new operation requires implementation and review.

| Mapping example | Logical rule | What varies |
| --- | --- | --- |
| Class title | Produce one class per Section. Follow its CourseOffering and prefer a nonblank `localCourseTitle`. Otherwise use the related Course's `courseTitle`. | DMS resolves the physical joins. The mapping defines precedence and what counts as blank. |
| Student ethnicity | Keep each `hispanicLatinoEthnicity` value with its student and education organization. Resolve conflicts among visible values when producing the user's Demographics record. | The source is StudentEducationOrganizationAssociation in 5.2 and StudentDemographic in 6.1. |

Validate resources, types, paths and cardinality against the installed ApiSchema, including its
extensions. Bind references, presence conditions and storage to the selected [MappingSet][mapping].
Reject missing or ambiguous bindings before serving the affected definition. A mapping error must
leave ordinary Ed-Fi endpoints available.

Validate descriptor translations against the data used for the request. A [Class][model]
requires a course, a school and at least one term. If an unmapped term descriptor leaves a
class with no visible term, withhold the class. Resolve competing translations by declared
precedence or reject the ambiguity. Ensure references are valid in the data used to produce
the record and each `sourcedId` is unique within its collection.

Key reusable plans by effective schema hash, SQL dialect, relational mapping version, definition
revision and the identity and revision of any policy compiled into the plan. Keep caller data
and store-specific translations out of shared plans. Scope cached translations and projections
to the tenant, store and read target. Isolate caller-specific results by effective permissions.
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

### Select the OneRoster read target after authorizing the logical store

Keep [Ed-Fi replica, snapshot and write routing][routing] unchanged. CMS assigns the OneRoster
read target by tenant and authorized parent store. Clients cannot select a connection, change
the parent or override the target through the Ed-Fi `Use-Snapshot` header.

Use read-only access. Verify the target's engine, schema, resource keys and origin against the
authorized parent, including after replacement. A copy can retain the parent's
[`SourceIdentity`][origin] long after its data falls behind. Reject the request if DMS cannot
verify the assignment, reach the approved target or enforce the caller's restrictions.

Live reads, materialized roster projections and database snapshots remain options. Live reads
add load to the source. Projections and snapshots require storage and refresh work. For
periodically refreshed data, make the schedule configurable, monitor refresh failures and
document expected data age. Evaluate access separately. A stale membership or consent decision
can expose a record even when its age is acceptable for rostering.

### Support full roster reads and timestamp filters

Consumers can read the full roster through the standard collection endpoints. DMS authorizes
each request independently. A change in access can narrow the next page or prevent the caller
from reading it. **A full read carries no guarantee that every page and collection reflects
the same point in time.**

- **Identity and paging.** Keep each object's `sourcedId` stable within the same source and
  never reassign it to another object. Use it as the final sort key. With the same data,
  mappings and permissions, a query must return the same pages and authorized total on both engines.
- **Changes between requests.** A refresh or change in access can cause skipped or repeated
  records. Independently refreshed collections can temporarily disagree. An enrollment may
  reference a user missing from an earlier read of users.
- **Removals.** Consumers can [compare successive full reads][sync] by ID for the same
  authorized scope. An absence may reflect a paging gap, a loss of visibility or a deletion.
  Confirm unexpected absences before removing local records. An enrollment can remain visible
  with an `endDate` after it ends.
- **Modification times.** Each mapping defines how it derives the required UTC
  [`dateLastModified`][model] from authorized data. Support filtering on that value and
  document which changes it captures. A Course change can alter a class title without
  advancing the Section's [timestamp][stamps]. As in the [reference service][timestamps],
  filtered reads can supplement full reads but may miss changes to derived records.

Defer guaranteed incremental synchronization and deletion notifications. Timestamp filters
alone cannot tell a client which records disappeared.

#### Options if consumers need stronger synchronization

| Option | Benefit | Trade-off |
| --- | --- | --- |
| Publish related collections together from one source state | References agree at publication. | Adds coordination, storage and recovery work. An import can still span publications. |
| Hold a roster fixed during scheduled windows | Clients can read a stable roster while access stays unchanged. | Delays updates and constrains when clients can run or retry. |
| Bind each import to a retained snapshot | Clients can start at any time and continue across refreshes. | Requires snapshot retention, expiry rules and possibly a protocol extension. |
| Track changes to derived records | Detects changes caused by related records and mapping revisions. | Requires dependency tracking, history and additional processing. |
| Notify clients of removals | Reduces reliance on full comparisons. | Must distinguish deletion from loss of visibility without disclosing restricted data. |

Any stronger consistency guarantee must preserve per-request authorization. A change in access
may require interrupting an import.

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

Mapping authors can revise rules without maintaining a SQL implementation per engine.
DMS takes on another protocol and shares runtime resources with the Ed-Fi API. Revisit separate
hosting if workload isolation or independent releases become requirements. Consumers can use
existing OneRoster clients without coordinating import windows with operators.

1. **Prove the class read.** Exercise the Classes collection and item routes with real tokens,
   discovery, queries and errors on both engines, both tested standards and extensions.
   Include missing or conflicting term translations, required references and class period ordering.
2. **Prove authorization isolation.** With OpenIddict and Keycloak, test omitted, mixed and
   partially granted scopes. Check rejection across APIs, including Change Queries. Preserve
   existing Ed-Fi clients' behavior. Test narrower and empty assignments for clients of one
   application and tokens issued before a client moves.
3. **Prove multi-school access.** Test shared users and demographics across tenants, districts,
   source permissions and profiles. Confirm that hidden changes cannot affect visible values,
   timestamps, references, totals or pages.
4. **Verify full reads and filtering.** On fixed data with unchanged permissions, verify that
   each expected ID appears once, authorized totals match and references resolve across users,
   classes and enrollments. Exercise changes between pages, distinguish ended enrollments from
   deleted ones and check timestamp filters against each mapping's documented behavior.
5. **Verify routing and revocation.** Test wrong or replaced targets, stale access data,
   refresh failures and CMS outages. Change grants, membership or consent between requests and
   measure when restrictions take effect. Verify that ordinary Ed-Fi routing remains unchanged.
6. **Expand and measure.** Use the [reference service's 24 read operations][endpoints] as a
   compatibility baseline. Compare live reads, projections and snapshots at realistic tenant
   sizes on both engines, including SQL Server without snapshot isolation. Measure full
   import time, freshness, storage and impact on writes.

## Open decisions and scope boundaries

Ask intended consumers how they handle missing records and whether automated reconciliation
requires a point-in-time roster. Use their needs and workload measurements to choose how to
serve reads. Where data is refreshed, agree on acceptable staleness and ownership of refreshes.

Before production use, agree on acceptable access revocation latency and measure it across
tokens, catalogs, caches and data copies. Decide whether meeting that target requires
coordinated invalidation across DMS instances.

Before enabling a resource, agree on identifier stability across roles, stores and migrations,
conflicting organization values, consent, descriptor overrides and behavior for hidden records.
Agree on a common response from both providers when a client holds only some of the
requested OneRoster scopes. Confirm the supported Data Standards, including whether 6.2 is
required, which nested routes to include and the intended certification scope.
This ADR makes no release commitment.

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
