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

**Only authorized records may influence a caller's roster.** When a student attends two schools,
changes visible only to the second school must leave the first school's results unchanged,
including values, totals, sort order and page boundaries.

OneRoster permissions are independent of direct Ed-Fi API permissions. An application can
retrieve an authorized roster without receiving access to the underlying Ed-Fi API endpoints.

Guarantee consistency within each live response and support full roster retrieval through
standard OneRoster pagination. Defer guaranteed consistency across requests, incremental
synchronization and deletion tracking until consumer requirements justify the added complexity.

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

Register a built-in module under the configured tenant and route prefixes. Enable it explicitly
and advertise only enabled operations through Discovery and a separate OpenAPI description.
Reuse DMS authentication, request handling and the no-store policy for education records.
The [current plugin contracts][plugins] support validators and identity services. Adding an external
protocol registration contract would require a separate compatibility decision.

The module implements the [OneRoster 1.2 Rostering REST binding][binding], including operation
scopes, item and collection envelopes, links, errors, field selection, filters, sorting and paging.
Validate query fields and operators, bind values as parameters and define consistent string and
null ordering with a stable identifier as the final tie-breaker. Existing [Ed-Fi query parameter
handling][parameters] can ignore a OneRoster filter and return the whole collection.

### Bind business rules to the installed model

Start with small, reviewed, versioned definitions. Authors specify what one result represents,
its stable `sourcedId` and references, required and optional inputs, organization ownership,
descriptor namespaces and translations, fallback and conflict rules, and change dependencies.
Use a limited set of typed operations. A new operation requires implementation and review.

| Result | Logical rule | What varies |
| --- | --- | --- |
| Class title | Produce one class per Section. Follow its CourseOffering and prefer a nonblank `localCourseTitle`. Otherwise use the related Course's `courseTitle`. | DMS resolves the physical joins. The mapping defines precedence and what counts as blank. |
| Student ethnicity | Retain the student and contributing education organization with each `hispanicLatinoEthnicity` value. | The source is StudentEducationOrganizationAssociation in 5.2 and StudentDemographic in 6.1. |

Validate resources, types, paths and cardinality against the installed ApiSchema, including its
extensions. Bind references, presence conditions and storage to the selected [MappingSet][mapping].
Reject missing or ambiguous bindings before serving the affected definition. A mapping error must
leave ordinary Ed-Fi endpoints available.

Key reusable plans by effective schema hash, SQL dialect, relational mapping version, definition
revision and applicable policy revision. Keep caller data out of those plans. Invalidate affected
plans and projections when rules or descriptor translations change. An edit confined to a
OneRoster definition leaves the [DMS relational mapping version][cadence] unchanged.

### Separate OneRoster permissions from source data authorization

CMS manages two independent aspects of OneRoster authorization for each application.

| Permission | Purpose |
| --- | --- |
| OneRoster OAuth scopes | Determine which OneRoster operations the application may invoke. |
| Source data authorization policy | Determine which Ed-Fi resources, records and properties may contribute to the application's roster. |

The source policy reuses DMS claim sets, authorization strategies, education organization
relationships and applicable profiles. CMS binds the policy to the authenticated application
and tenant independently of the OAuth scopes requested by the client.

An application can use OneRoster without direct Ed-Fi API access. Ed-Fi `/data` endpoints must
reject a token issued exclusively for OneRoster. Applications that use both APIs receive
separate grants and request separate tokens. Preserve existing behavior for ordinary Ed-Fi clients.

#### Token issuance

Extend the DMS token endpoint and supported identity provider integrations to preserve explicit
OneRoster scope requests through issuance. Grant only scopes the application requested and is
authorized to receive. Report the granted scopes in the token response as specified in
[section 4.2 of the REST binding][issuance].

The [6.1 CMS hierarchy][claims61] contains roster resource claims without the OAuth `.readonly`
suffix. The [5.2 hierarchy][claims52] lacks this branch. DMS currently [matches scope values to
claim-set names][resolver]. For OneRoster, resolve the source policy from trusted CMS application
configuration. Clients cannot select a claim set or expand their source permissions through the
OAuth `scope` parameter.

#### Request authorization

Each OneRoster request must pass four checks.

1. Authenticate the caller, verify the application and tenant binding, and check the granted OAuth
   scope for the operation. Under [section 4.3 of the REST binding][scopes], demographics require
   their own scope. The core and full roster scopes also cover different sets of operations.
2. Resolve the application's source policy to one applicable DMS claim set. Resolve the authorized
   logical data store using the normal route qualifiers. Require Read permission for each
   contributing resource according to an explicit operation-to-source permission matrix for
   each supported standard.
3. Apply relationship, profile, ownership and other applicable restrictions to each source in
   its organization context. Establish which facts are visible **before** using them in a join
   that affects output, a fallback, an aggregate, a filter, a sort, a count or a page.
4. Withhold results that require inaccessible inputs. Omit optional values only under a declared
   rule. Apply the same visibility rules to items, nested parents, references and collections.

Decline the operation if DMS cannot resolve the source policy or enforce an applicable
authorization strategy or profile.

For example, an application with the core roster scope and source permissions for one school
can retrieve that school's authorized roster. Its OneRoster token cannot retrieve Student or
Section documents directly through the Ed-Fi API.

If a staff member works in districts A and B and only B supplies an email address,
an A-only caller must see the same record, order and pages when B changes that address. Removing
the email from the final response comes too late if it already determined the sort order.

### Select the database after authorizing the logical store

Keep [Ed-Fi replica, snapshot and write routing][routing] unchanged. A regular replica affects
all eligible Ed-Fi reads. Give OneRoster its own policy keyed by tenant, authorized parent store
and API. The host identifies the API. Clients cannot choose a connection or override the parent.

Start with an explicit primary policy. For independent routing, extend the CMS catalog with named
read targets under the parent and bind the API to one target. Use read-only access. Before
serving a copy, verify engine, schema, resource keys, expected origin and access-data freshness.
For copies that preserve [`dms.DataStoreIdentity.SourceIdentity`][origin], compare it with an
independently trusted parent identity. Require separate evidence of when relevant changes reached
the copy. Checking a membership against the same stale copy cannot detect a revocation.

Read a request's data, references and totals from the same target at a consistent point in time.
Reauthorize each request. If a required target is missing, incompatible, unreachable or too old,
fail the roster request without silently switching databases. A configured target that fails to
load must remain distinguishable from an explicit choice of primary.

### Start with live reads and full roster retrieval

Support full roster retrieval through standard OneRoster collection endpoints. The initial
implementation provides the following guarantees.

| Capability | Initial guarantee |
| --- | --- |
| Data freshness | Read committed data directly from the authorized primary database. |
| Response consistency | Return records, references and totals from a single point in time within each request. |
| Identifier stability | Produce stable `sourcedId` values according to each resource's identity rules. |
| Pagination | Order results deterministically with `sourcedId` as the final tie-breaker. |
| Authorization | Reauthorize every request using the applicable access policy. |
| Cross-request consistency | No guaranteed snapshot across pages or endpoints. |
| Incremental synchronization | Deferred. |
| Deletion notification | Deferred. |

Concurrent changes can move records between pages. A client using `offset` and `limit` may
receive a record twice or skip it entirely. Clients must account for this when reconciling
local rosters. **Absence from a single live retrieval does not reliably establish removal.**

Treat a roster record as the result of all its visible dependencies. A Course change can affect
one class and leave another unchanged. A membership removal can remove a person from one caller's
roster while the person still exists. A mapping revision can change output without any source write.

Define `dateLastModified` for each derived resource according to its contributing dependencies
and the OneRoster specification. Support applicable timestamp filters and document their
limits. A timestamp filter alone cannot communicate removals or guarantee a complete change
history. Use complete authorized results keyed by stable ID from controlled, fixed datasets
as the baseline for testing changes and removals.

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
  30 trials per query.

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
   Exercise both engines, the two tested standards, extensions and invalid mappings.
2. **Prove authorization isolation.** Exercise real token issuance through OpenIddict and
   Keycloak. Request a subset of permitted OneRoster scopes and verify that only that subset
   is granted. Verify that OneRoster-only tokens cannot access Ed-Fi `/data` endpoints, even
   for applications with separate Ed-Fi grants. Vary source permissions while holding scopes
   fixed and verify the roster changes accordingly. Confirm existing Ed-Fi clients retain
   their current behavior.
3. **Prove multi-school access.** Add representative users and demographics. Test two tenants,
   callers with either district, both or neither, conflicting facts, grant changes and removed
   memberships. Require equivalent visible values, references, totals and pages on both engines.
4. **Evaluate synchronization under concurrent writes.** Verify response consistency and
   deterministic pagination on PostgreSQL and SQL Server. Measure skipped and duplicated
   records during representative roster updates. Compare live reads with periodically
   refreshed projections like those in the Node.js application. Evaluate the results against
   consumer requirements before committing to snapshots or materialization.
5. **Prove independent routing.** Test an actual copy, a wrong source, stale access data and
   outages. Verify ordinary Ed-Fi reads and writes retain their destinations. Use a school
   attendance summary as a second experiment before proposing a general API framework.
6. **Expand and qualify.** Compare the [reference service's 24 read operations][endpoints] with agreed
   product scope and conformance requirements. Test realistic tenant sizes and concurrent
   writes. Consider materialization only if live reads miss an agreed performance or
   synchronization requirement and refresh can meet the access revocation deadline.

## Open decisions and scope boundaries

Before enabling a resource, agree on identifier stability across roles, stores and migrations,
conflicting organization values, consent, descriptor overrides and behavior for hidden records.
Set an access revocation deadline and define how to measure it across tokens, catalogs and data
copies. Confirm the supported Data Standards, including whether 6.2 is required, and the intended
certification scope. This ADR makes no release commitment.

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
[issuance]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html#Main4p2
[scopes]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html#Main4p3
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
