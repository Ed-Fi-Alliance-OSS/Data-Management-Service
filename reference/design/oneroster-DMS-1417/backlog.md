# Proposed implementation stories

[Design overview](README.md) · [DMS-1416](https://edfi.atlassian.net/browse/DMS-1416) · [Design spike](https://edfi.atlassian.net/browse/DMS-1417)

These are local story candidates for review. The OR numbers identify dependencies within
this document. Estimates use the DMS team's usual scale of 2 points for a typical story,
1 for simpler work and 3 for more complex work. They include development, tests, review
and documentation and assume the existing DMS host, relational model and CMS job infrastructure.
Revisit these provisional estimates after the Classes milestone and after measuring
shared-person queries. No date or team capacity is assumed.

**First end-to-end deliverable — OR12.** With the host and CMS service enabled, a client
requests a real roster token and retrieves `/classes` and `/classes/{sourcedId}` from a
scheduled publication. A source edit appears after refresh and catalog reload. Loss of a required permission
removes access through the normal authorization path. Both engines return the same ordered
results. This milestone can be demonstrated before the rest of the API is exposed.

| Delivery group | Stories | Initial points |
| --- | --- | ---: |
| Hosting, mapping and security | OR01–OR07 | 14 |
| Classes through the first end-to-end demonstration | OR08–OR10, OR11A, OR11B, OR12 | 14 |
| Shared-person access | OR13–OR15 | 7 |
| Independent managed target | OR16 | 2 |
| Remaining resource coverage | OR18–OR22 | 10 |
| Data Standard 6.2 and release validation | OR23–OR25 | 6 |
| **Initial scope** | **25 stories** | **53** |

The first 28 points include both identity providers, both database engines and scheduled
publication. The initial total includes 6.2 qualification but excludes the two [deferred
stories](#deferred-stories). The largest uncertainties are provider configuration, reusable
source authorization and refresh cost. Review those estimates before release planning.

## 1. Establish hosting, mapping and security

Start OR01, OR02, OR03 and OR06 in parallel. Test a Keycloak client granted both APIs early to
[confirm token isolation and decide partial grant behavior](security.md#provider-validation) for both providers.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR01 | Register the [DMS operation catalog and public routes](protocol.md) | — | 1 | Off by default. Configured tenant and route prefixes match DMS. One catalog defines all 24 operations. Unknown and disabled routes return 404. No data route is usable without authorization. |
| OR02 | Add [CMS services and binding records](data-access.md#cms-configuration) | — | 2 | Both databases support versioned route settings, operation lists and store assignments. Reject duplicates and mismatched contexts. Restrict writes and DMS reads. Upgrade leaves current applications unaffected. |
| OR03 | Add [application grants and source policies](security.md#application-contract) | — | 2 | Grant either API or both. Test upgrade, omitted PUT fields and explicit revocation. Preserve the source policy across rename and name reuse. Reject deletion while referenced. Read each client's approval, effective limits, roster rules and assigned profiles together. Empty assignments never widen access. Advance its revision on moves and grant changes. Test [partial synchronization and retry](security.md#changing-to-roster-only-access) per client. |
| OR04 | Issue scoped tokens through DMS and OpenIddict | OR03 | 2 | Form, Basic and supported JSON requests carry scope. Real tokens bind purpose and assignment. Verify [scope handling](security.md#token-contract) for omitted, mixed, partially authorized and unauthorized requests. Test direct issuance while pending and after retry. Verify [introspection and revocation](security.md#introspection-and-revocation) for both audiences, client ownership, shared limit, slot release and Management API isolation. |
| OR05 | Configure Keycloak for equivalent roster issuance | OR03 | 2 | Test one client granted both APIs in a real realm using standard configuration. Verify isolated audiences and scopes, Ed-Fi defaults and the same partial grant policy as OpenIddict. Test direct issuance during partial synchronization and after retry. Document provisioning. Review and re-estimate before adding any extension. |
| OR06 | Load and bind the [DMS-owned mapping bundle](mappings.md) | — | 3 | Bind Section, CourseOffering, Course and Session for 5.2 and 6.1 on both engines with Sample. Load the [six translation sets](mappings.md#descriptor-handling) without Node.js seed scripts. Reject conflicting translations, invalid paths and ambiguous guards. Cache by model and revision. Mapping failures leave Ed-Fi available. |
| OR07 | Enforce application, tenant, store and token boundaries | OR01, OR02, OR03, OR04 | 2 | Both APIs reject wrong-purpose and mixed tokens before store selection. Verify Ed-Fi grant removal for old and directly issued tokens across cache expiry during partial sync. Cover Change Queries, routes without a store, narrow and empty assignments and client moves. With automatic store refresh disabled, add a second authorized store matching the same route. Reject the ambiguous route at [catalog expiry](data-access.md#catalog-lifetime). Return 503 on failed reload at expiry. Repeat against OR05 by OR12. |

## 2. Deliver Classes

Keep the initial managed target in the authorized store. Implement only the source operations
needed for Classes and its required references. Each story is testable with controlled
inputs before the public endpoints are enabled.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR08 | Prepare [managed Class facts](data-access.md#extraction-and-storage) | OR02, OR06 | 3 | Provision separate storage and roles on both databases. Capture complete Section keys, required targets, periods, descriptors, stamps and policy evidence. Repeated preparation is safe. Incomplete staging stays invisible. |
| OR09 | Schedule, activate and recover publications | OR08 | 2 | CMS schedules and manually retries a secured prepare call. Only the current worker can activate a ready generation. Reject [activation](data-access.md#scheduled-refresh) if the binding revision or target has changed since preparation began. Record capture and last success per projection. Test overlap, missed and failed refreshes, independent source and catalog expiry, 503 and recovery. Retain old generations through catalog expiry, request drain and cleanup margin. |
| OR10 | Compile [authorized Class records](resources.md#classes) | OR06, OR07, OR08 | 3 | Enforce Read, organization, namespace, ownership and profile rules before fallback, including on term descriptors. Cache a permissive assignment, then load one that hides the local title. Expect the Course title instead, or 503 if the assigned profile cannot be resolved. Reject unsupported strategies. Withhold Classes lacking an authorized Section timestamp. Test [district Courses](security.md#ancestor-owned-courses) with and without inverse access on 5.2 and 6.1. Validate required links for Quarter, Semester, Trimester and Year Round. Withhold Classes with hidden or unmapped Sessions. Sort distinct periods and reuse identity rules. Include a small ODS/API Class ID example. |
| OR11A | Compile [roster queries](protocol.md#query-pipeline) | OR01, OR06 | 3 | Bind filters, selection and ordered pages over authorized records. Test nested paths, arrays, missing values, invalid sort paths, multi-field sorts in either direction, explicit and implicit `sourcedId` tie-breaking, totals and empty pages on both engines. Filter and sort timestamps at millisecond precision, including ties. Verify [ID range filters](protocol.md#range-paging) match sort order. |
| OR11B | Render [HTTP responses and failures](protocol.md#example-page) | OR01 | 1 | Use controlled results to verify item and collection wrappers, field selection, no-store, totals and public paging links preserving all sort keys. Emit `dateLastModified` in UTC with three fractional digits. Translate shared failures to OneRoster errors with the required headers. |
| OR12 | Publish Classes with Discovery and OpenAPI | OR05, OR09, OR10, OR11A, OR11B | 2 | Demonstrate the first deliverable on both providers and engines with 5.2 and 6.1. Verify localized discovery, role separation and ordinary Ed-Fi traffic. Verify the assigned target and generation [on every read](data-access.md#verification-on-every-read). Test that a fresh publication from the wrong source returns 503 without fallback. Test two readers across activation and catalog expiry. Verify a Class with a submillisecond source time matches a filter on its returned timestamp. Demonstrate [a late edit](data-access.md#paging-and-timestamp-filters) with and without timestamp overlap. [Measure](operations.md#performance-and-release-review) preparation, lookup, count and paging at school and district sizes. |

## 3. Prove shared-person access

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR13 | Bind [organization-specific person sources](resources.md#fields-and-precedence) | OR12 | 2 | Capture distinct person, school, association, identifier, email and demographic candidates on both standards. Include StaffSectionAssociation evidence by staff and school with its access inputs. Remove suppressed addresses before ranking. Demonstrate an obsolete 5.2 source fails on 6.1. |
| OR14 | Authorize and assemble student and staff users | OR13 | 3 | Verify school-specific keys, deduplication, one primary school, identifiers and profiles. Test [teacher fallback](resources.md#record-selection) with a visible section at the school, missing Read, hidden or absent links and teaching elsewhere. Mapped roles win. Compare withdrawal, last-link deletion and suppression before and after refresh. Measure counts and pages on both engines for shared people. Verify B-only changes leave A-only results unchanged. Test [an omitted 5.2 Staff email](resources.md#fields-and-precedence) advancing the timestamp without exposing the address. |
| OR15 | Implement [Demographics](resources.md#demographics) | OR14 | 2 | Require the dedicated scope and standard-specific source rights. Use the matching student key. Demonstrate conflicting schools, ancestor fallback, unmapped race and missing ethnicity. Verify the item and collection with both providers. |

## 4. Separate read destinations

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR16 | Add [independent managed reporting targets](data-access.md#placement) | OR12 | 2 | Provision a separate compatible destination. Switch one store's roster reads without moving Ed-Fi reads or writes. Verify source identity, resource keys and configuration revision. Reject wrong, replaced and unreachable targets with no fallback. Ignore the Ed-Fi snapshot header. |

## 5. Complete resource coverage

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR18 | Publish [Organizations and Schools](resources.md#organizations) | OR12 | 2 | Serve both route pairs. Project the three organization types. Verify visible parents and children, sibling isolation and subset item mismatch. |
| OR19 | Publish [AcademicSessions, GradingPeriods and Terms](resources.md#academic-sessions) | OR18 | 2 | Serve all six operations. Preserve Session dates and use the selected last instructional day as the district year end. Test ties, term translations, one-day sessions, year references and missing inputs. |
| OR20 | Publish [Courses](resources.md#courses) and finish Class links | OR19 | 2 | Disambiguate repeated codes across owners. Use the latest visible offering. Verify state and district Courses, sibling isolation and agreement with Class references. Keep a visible Course when its owner is hidden and omit `org`. |
| OR21 | Add contacts and complete [Users, Students and Teachers](resources.md#users) | OR14, OR18 | 2 | Test a non-parent contact, one contact key across schools, a primary parent role at each visible school and omitted `agents` in both directions. Verify hidden links, absent affiliations, email suppression, all six operations and role filters. |
| OR22 | Publish [Enrollments](resources.md#enrollments) | OR20, OR21 | 2 | Support staff and student records and repeated enrollment. Resolve all three required links. Verify Enrollments follow Class visibility when a district Course is hidden or a Session is unmapped. Test primary designation, unchanged dates even outside the session, open-ended filtering, retained ended records, deleted associations and hidden targets. |

## 6. Validate the release

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR23 | Qualify Data Standard 6.2 | OR15, OR22, [DMS-1693](https://edfi.atlassian.net/browse/DMS-1693) | 2 | Review all seven source maps and claims against the actual model. Bind explicitly, exercise both databases and supported extensions and run the same compatibility and certification scenarios as OR24. Resolve model differences before advertising support. |
| OR24 | Verify [compatibility and certification readiness](operations.md#verification-plan) for 5.2 and 6.1 | OR15, OR22 | 2 | Run all 24 operations, required provider scenarios and complete imports. Compare offset and ID range paging across an earlier deletion and an insertion behind the last ID. Extend the single [ODS/API-only fixture](operations.md#identifier-compatibility) for the remaining identity formulas. Validate intentional differences independently. Check missing `Course.org` against the current binding and report all [known gaps](resources.md#known-compatibility-gaps) for OR26. |
| OR25 | Validate [operations, recovery and scale](operations.md) | OR16, OR24 | 2 | Run [deployment-scale imports](operations.md#performance-and-release-review) on both managed placements. Measure write impact and storage. Verify grant changes independent of refresh and [revocation limits](security.md#when-changes-take-effect) through a failed refresh. Test disabled workers, deployment, replacement and rollback on both engines. Deliver operator and consumer guidance, dashboards or equivalent metrics and reviewed limits. |

## Deferred stories

Estimate these stories only when they enter scope. Neither blocks release validation.
Revisit OR17 if a deployment needs a frozen copy and OR26 with the results of
certification and consumer review.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR17 | Support operator-managed frozen copies | OR16 | — | Verify immutable version, capture time, origin, model and reader permissions. Apply the same authorization and age checks. Exercise replacement, in-flight reads, expiry and access changes. Compare storage and query cost with managed projections. |
| OR26 | Address [known mapping gaps](resources.md#known-compatibility-gaps) | OR24 | — | Provide one primary role per organization and identify the ranked school with `primaryOrg`. Map supported contact relationships and link visible students and contacts reciprocally through `agents`. Convert inclusive ends exactly once and preserve exclusive and open ends. Review hidden Course owners, Class term types and out-of-session Enrollment dates against certification results. Test multiple schools, hidden relationships and date boundaries on both engines. Document migration effects on contact IDs, role filters and active-date queries. |

## Sequencing and review

The headings describe the preferred sequence. After OR12, independent target work and
resource expansion can overlap shared-person work where the dependency column permits.
Start 6.2 model inspection once DMS-1693 is available. A delay there need not block 5.2
and 6.1 validation. Track the 6.2 gap explicitly in release planning.

Every implementation story includes relevant negative tests, upgrade behavior where
applicable, and an update to its linked contract. Reserve the final validation stories for
cross-component evidence. Split large stories at provider or contract boundaries during
team refinement if necessary. Keep live reads, guaranteed incremental delivery, customer
mapping authoring and a second API out of these estimates.

Before filing the stories, review the technical choices with DMS, CMS and product owners,
confirm the release and school-year constraints on DMS-1416, and revise estimates with the
implementing team. Certification submission is a separate product decision.
