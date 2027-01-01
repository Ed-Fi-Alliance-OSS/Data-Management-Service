# Operations and validation

[Design overview](README.md) · [Publication flow](data-access.md) · [Candidate stories](backlog.md)

## Enabling a service

1. Install compatible DMS and CMS releases with OneRoster disabled. Apply the additive
   CMS migrations on the selected engine. Verify an existing client still receives its
   Ed-Fi token and ordinary Discovery is unchanged.
2. Select the tenant, route context, supported model, operations and logical stores. Validate
   the compiled mappings against each installed model. Review coverage diagnostics for
   required descriptors, district-owned courses, contact relationships and source grants.
   Check the [example source claim set](security.md#example-source-claim-sets) for that standard.
   Verify [district Course access](security.md#ancestor-owned-courses) and district years
   with a school-only client, especially on 5.2.
   Avoid granting the whole district to make a Course visible.
3. Provision the projection schema and distinct builder, scheduler and reader credentials.
   Restrict the prepare operation to the trusted worker. Keep the [education organization
   reader settings required at CMS worker startup](../../../docs/CONFIGURATION-SERVICE-BACKGROUND-JOBS.md#components)
   separate from OneRoster credentials. Enable CMS workers and verify that
   [each supports the job type and payload version](../../../docs/CONFIGURATION-SERVICE-BACKGROUND-JOBS.md#deployment)
   before enabling OneRoster scheduling or manual refresh.
   Test the assigned target with distinguishable synthetic data before admitting real traffic.
4. Agree on the permitted delay for membership and consent changes. Cap the maximum source
   age accordingly. Set the refresh schedule to allow for extraction, retries, the
   [catalog lifetime](data-access.md#catalog-lifetime) and the consumer's import duration.
   Share the schedule, time zone, observed activation time, recommended [import window](data-access.md#consumer-synchronization-window),
   maximum exposure to stale restrictions and recovery contact with consumers.
5. Prepare the first publication while the public operation set is disabled. Verify
   origin, capture time, mapped record counts, descriptor gaps and reference checks. Test
   a narrow client and one with deliberately missing grants in a staging context.
6. Enable the host module, then activate the prepared CMS service and client assignments.
   Verify the actual operation list, both discovery paths and a representative item,
   collection, filtered page, empty result and denied read. Check Ed-Fi writes still
   reach the expected primary.

Provision distinct reader permissions for the projection schema. The builder requires
no write permission on the Ed-Fi resource tables. Keep application credentials, connection
strings and raw roster fields out of logs, job payloads and metrics. Apply the host's
protection, backup and deletion practices for education records to staged and retired copies.

## Upgrade and recovery

Stage a new mapping or schema revision alongside the active one. Validate it on both
engines and prepare replacement data. Switch compatible readers and publication references
together, or temporarily disable the affected operations during rollout. Do not let an old
instance interpret a new generation with an old plan. Keep the previous compatible version
through catalog expiry and request drain as specified in [scheduled refresh](data-access.md#scheduled-refresh).

Before downgrading CMS, stop new OneRoster jobs by pausing schedules and manual retries.
Let compatible workers drain outstanding OneRoster jobs, including queued retries.
An older worker can permanently fail a job it does not recognize.

Roll back by restoring the matching release, assignment and still-valid data. If age or
origin validation fails, rebuild before resuming reads.

| Signal | Operator action | Consumer behavior |
| --- | --- | --- |
| No initial publication, mismatched model or unverified origin | Check binding, model revision, credentials and provisioning. Rebuild or replace the target. | Affected reads unavailable. No fallback to the Ed-Fi primary. |
| Missed or failed refresh | Inspect CMS job status and worker health. Correct the failure and enqueue a retry. | Serve the last good data while both catalog and source age checks pass. |
| Maximum age exceeded | Alert and restore a verified publication. A retry alone cannot extend its lifetime. | 503 until the reader sees a valid publication. |
| Access changed during import | Verify client assignment, provider grants and cache expiry. For [urgent revocation](../../../docs/IDENTITY-MANAGEMENT.md#application-reload-and-urgent-revocation), stop affected OneRoster traffic on every replica and drain requests. Correct the policy or republish affected data. Verify suppression on all affected collection and item routes before restoring traffic. | A CMS change can take time to reach readers. Previously downloaded data remains with the consumer. |
| Missing translations or competing identities | Inspect rule and reason counts. Correct source data or release a reviewed mapping fix. | Incomplete rows are withheld. Conflicting identities block publication of the affected projection. |
| CMS unreachable | Check connectivity and cache age. Never extend expiry or overwrite a valid binding with a partial catalog. | Return 503 when required OneRoster catalog metadata expires, even if the data is young enough. |

Expose job status through the existing CMS jobs API. For each store and projection, record
scheduled time, capture time, last successful activation, next due time, duration, observed
publication lag, retries, pending cleanup, stage size, input and withheld counts by reason,
and mapping and target revisions. Alert on a missed occurrence, approaching maximum age,
disabled workers with due work, failed activation and anomalous drops. Measure request
latency, errors, database cost and impact
on ordinary Ed-Fi traffic. Restrict detailed counts to operators. Use bounded metric labels
and sanitized correlation IDs. Avoid per-client IDs, names or filter values as dimensions.

## Compatibility decisions

Use [ODS/API][ods] as the consumer behavior baseline. The [DMS Node.js reference port][port]
informs model, routing and operational choices. Its implementation and fixtures are useful
research. Neither service is required to run in DMS CI.

| Area | Behavior to keep | Intentional difference and reason |
| --- | --- | --- |
| REST | 24 GET operations, wrapper names, offset and ID range paging, multi-field sorting, [bounded filters][query], timestamp filters and open-ended enrollment date searches | Return 400 for invalid sort paths that Node.js skips. Follow the binding's selection guidance for unknown fields. Field selection never widens data permissions. |
| Access | Three requested scopes and organization-limited reads | CMS owns grants and source policy. Keep separate API purposes and require permission before combining facts. This prevents hidden districts changing the output. |
| District years | School-only clients can read [authorized district years](security.md#district-school-years) and follow Session and Course links. | The [Node.js view][years] aggregates across a district. DMS uses only authorized schools, so dates and timestamps can differ for the same year without revealing changes at hidden schools. |
| Mapping | School-specific students and staff and Class title fallback | Withhold records missing required links and [unassigned people][report]. Keep Courses with [hidden owners](resources.md#known-compatibility-gaps). Limit the [teacher fallback][staff] to evidence at the same school. |
| Student grades | Use the latest entry grade. | [Node.js][grades] repeats the student's latest grade across schools. DMS uses the latest visible grade at each school so another school's enrollment cannot change it. |
| Demographics | Use the school-specific student ID and preserve explicit `"false"` values. | [Node.js][demographics] returns a row for every student and defaults missing race and ethnicity flags to `"false"`. DMS [prefers local evidence](resources.md#demographics) and omits unknown flags to distinguish them from reported negatives. It emits a row only when the caller can see at least one demographic or birth value. |
| Descriptors | [Six baseline translation sets](mappings.md#descriptor-handling) | DMS ignores local `DescriptorMapping` rows so translations are versioned and tested with each release. An unmapped custom term hides its Sessions, Classes and Enrollments until the source uses a mapped term or DMS ships the translation. |
| Refresh | Scheduled publication, practical import windows and independent collection refresh | [Captured relationships](security.md#when-changes-take-effect) can delay revocation compared with Node.js checks on current views. Stop serving expired data or metadata. Defer the port's optional refresh skipping until dependency coverage is proven. |
| Interoperability | Public IDs and resolvable references where inputs agree | Standardize formatting across engines. Document exceptions in [identity rules](resources.md#identity-and-references). |

### Identifier compatibility

**Use ODS/API as the only external source of expected `sourcedId` values.** Capture one
small synthetic example per distinct identity formula from the [pinned ODS/API service][ods].
Record the source keys, expected ID and ODS/API version together in one fixture. Reuse one
student for the User, Demographics and Enrollment reference assertions. Check those fixed
values with the shared identity implementation. A changed fixture requires an explanation.

This is a small automated example test. Do not compare identifiers against the DMS
Node.js port, require a live ODS in the build, maintain per-engine baselines or build a
migration comparison tool. Ordinary DMS tests still verify internal reference integrity,
uniqueness, deterministic ordering and consistent results on both engines.

## Verification plan

Run the following cases as implementation acceptance tests. The
[source access, refresh and query measurements](../../README.md#oneroster)
used experimental queries and simulated assignments. Their results alone cannot establish
these outcomes.

| Layer | Required evidence |
| --- | --- |
| Model binding | PostgreSQL and SQL Server × 5.2, 6.1 and validated 6.2 × core and Sample extension where available. Obsolete path, changed cardinality, missing guard, ambiguous reference, unsupported model and revision mismatch tests. Ed-Fi stays usable on failure. |
| Protocol | Each collection and item, subset mismatch, required values, query and error schema, no-store, public links through a proxy, both discovery filenames and exact enabled operation IDs. Validate the OpenAPI 3.0 document. |
| Identity providers | With real OpenIddict and Keycloak credentials, test explicit, empty, mixed, partial and ungranted scopes and cross-API use including Change Queries. After a move, verify rejection of previous OneRoster tokens and unchanged Ed-Fi token behavior when both applications allow Ed-Fi access. Test old and directly issued Ed-Fi tokens during [grant removal and recovery](security.md#changing-to-roster-only-access). Verify [OpenIddict introspection and revocation](security.md#introspection-and-revocation). |
| Source access | Two districts sharing people, clients authorized for A, B, both and neither. Edit email, codes, demographics and membership in B-only records. Assert identical A-only values, timestamps, filters, ordering, references, totals and pages. Verify the [5.2 Staff stamp](resources.md#fields-and-precedence) can advance without exposing an omitted address. Include ownership, profiles, namespace limits and equal IDs in different tenants. |
| Course access | With a school grant on 5.2 and 6.1, verify an allowed district Course, hidden owner link, visible Class and Enrollment, and no sibling access. Deny the ancestor relationship and verify all dependent rows disappear. Missing Course Read returns 403. |
| Publication | Scheduled run without manual trigger, mid-import refresh, overlapping workers, abandoned attempt, replay and compatible schema with wrong origin. With controlled clocks, miss a refresh, fail a retry, serve the previous generation until expiry, return 503 at expiry and recover on activation. |
| Access changes | Narrow a CMS grant without republishing. Let the assignment expire during a CMS outage with a fresh publication. Separately delete the last qualifying link and suppress an address in the source. Check each affected projection before and after refresh, including a failed refresh at the age limit. Test both placements. |
| Catalog | Stagger two readers across activation. Cover disabled automatic store refresh, a CMS outage at expiry, successful reload and cleanup while a request is in flight. After the propagation bound a new read must use current metadata or fail. |
| Data quality | A hidden Course removes its Class, a title-only change can miss a timestamp filter and an unmapped term never yields a dangling link. Compare [withdrawal and deletion](security.md#when-changes-take-effect) after refresh. Suppressed email cannot surface through username. |
| Full import | With fixed inputs compare offset and ID range reads, authorized counts, subsets and references. Delete an earlier row across a refresh and verify the range read continues without a skip. Test an insertion behind the last ID and a [late edit with and without overlap](data-access.md#paging-and-timestamp-filters). |
| Isolation | Run Ed-Fi create, read, update, delete, replica and snapshot controls with the feature off, enabled, misconfigured and unavailable. Verify management and roster credentials cannot be interchanged. |

Use [DMS API integration tests](../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md)
for real database reads, [CMS E2E](../../../src/config/tests/EdFi.DmsConfigurationService.Tests.E2E/)
for administration and [DMS E2E](../../../src/dms/tests/EdFi.DataManagementService.Tests.E2E/README.md)
for deployed behavior. Add independent expected business outcomes for all disputed mappings.

### Performance and release review

At the **Classes milestone**, measure preparation, item lookup, count and ordered page times
for a representative school and district on both engines. Once DMS can authorize and assemble
**student and staff records**, repeat count and page measurements on both engines for people
shared across schools. Test both narrow and multi-district grants. Inspect plans for excessive
scans or joins that multiply rows. After each milestone, use the results to revisit estimates
for the remaining work. Independent work can proceed in parallel as the
[implementation plan](backlog.md#sequencing-and-review) allows.

During **release validation**, run deployment-scale imports concurrent with writes against
local and separate managed targets on both engines, including SQL Server without snapshot
isolation. Report median and p95 page and count times, import time, preparation duration,
peak storage, write latency and time until a revoked grant or suppressed address stops
appearing. Agree on workload and acceptable thresholds with operators before rollout.

The [architecture decision](../../README.md#oneroster) also calls for comparing live reads
and snapshots. The initial tests compared live and projected queries on synthetic data and
checked copy freshness. Defer deployment-scale tests of live reads and operator snapshots
until a deployment needs either read path.

Exercise the [provider certification scenarios][cert], especially the required 22 operations,
role filters on Users, type filters on AcademicSessions and Orgs, and singleton field
selection. Record the [known gaps](resources.md#known-compatibility-gaps) even if the suite
passes. Confirm the applicable suite with 1EdTech. Keep submission, release date and
jurisdiction-specific timelines with product.

[ods]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/tree/83c898001fd556214364af5168f06b7283291db6
[port]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/tree/9339c9de29f5c86945b77703d89615d943e6ac55
[query]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/OneRosterQueryService.js#L500
[staff]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/users.sql#L290-L324
[years]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/academic_sessions.sql#L43-L87
[grades]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/users.sql#L122-L142
[demographics]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/demographics.sql#L55-L98
[report]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/docs/design/dms-parity-report.md
[cert]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/cert
