# Proposed implementation stories

[Design overview](README.md) · [Architecture decision and supporting evidence](../../README.md#oneroster)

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

Start OR01, OR02, OR03 and OR06 in parallel. Use the Keycloak result from OR03 to choose
one partial grant policy before OR04 implements it. OR04 and OR05 can proceed in parallel.
Verify scope forwarding through DMS to both providers by OR12.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR01 | Register the [DMS operation catalog and public routes](protocol.md) | — | 1 | Off by default. Configured tenant and route prefixes match DMS. One catalog defines all 24 operations. Unknown and disabled routes return 404. No data route is usable without authorization. |
| OR02 | Add [CMS services and binding records](data-access.md#cms-configuration) | — | 2 | Both databases support versioned route settings, operation lists and store assignments. Reject duplicates and mismatched contexts. Restrict writes and DMS reads. Upgrade leaves current applications unaffected. |
| OR03 | Add [application grants and source policies](security.md#application-contract) | — | 2 | Grant either API or both. Document and test the [example source claim sets](security.md#example-source-claim-sets) against the source access matrix for 5.2 and 6.1. Test [token isolation and partial grants](security.md#provider-validation) directly in a real Keycloak realm with standard configuration and one client granted both APIs. Test upgrade, omitted PUT fields and explicit revocation. Preserve the source policy across rename and name reuse. Reject deletion while referenced. Read each client's approval, effective limits, roster rules and assigned profiles together. Empty assignments never widen access. Advance the assignment revision on moves and grant changes. Test default credential creation, rollback after a failed move and [partial synchronization and retry](security.md#changing-to-roster-only-access) per client. |
| OR04 | Issue scoped tokens through DMS and OpenIddict | OR03 | 2 | Form, Basic and supported JSON requests carry scope. Real OneRoster tokens bind purpose, application and assignment revision. Verify [scope handling](security.md#token-contract) for omitted, mixed, partially authorized and unauthorized requests. Test direct issuance while pending and after retry. Verify [introspection and revocation](security.md#introspection-and-revocation) for both audiences, client ownership, shared limit, slot release and Management API isolation. |
| OR05 | Configure Keycloak for equivalent roster issuance | OR03 | 2 | Verify isolated audiences and scopes, Ed-Fi defaults and the shared partial grant policy with the OR03 client configuration. Test direct issuance during partial synchronization and after retry. Document provisioning. Review and re-estimate before adding any extension. |
| OR06 | Load and bind the [DMS-owned mapping bundle](mappings.md) | — | 3 | Bind Section, CourseOffering, Course, School, Session, TermDescriptor and their [authorization inputs](security.md#source-access-matrix) on both engines. Prepare reusable 5.2 and 6.1 test models from the [pinned schemas](../../../src/Directory.Packages.props), with and without Sample. Load the [six translation sets](mappings.md#descriptor-handling) without Node.js seed scripts. Reject conflicting translations, invalid paths and ambiguous guards. Cache by model and revision. Mapping failures leave Ed-Fi available. |
| OR07 | Enforce application, tenant, store and token boundaries | OR01, OR02, OR03, OR04 | 2 | Both APIs reject wrong-purpose and mixed tokens before store selection. Test narrow and empty assignments. Reject OneRoster tokens for previous or uncommitted assignments and verify access after synchronization. Preserve Ed-Fi token behavior on moves between Ed-Fi applications. Once DMS observes [Ed-Fi grant removal](security.md#changing-to-roster-only-access), reject old and directly issued Ed-Fi tokens even during partial sync. Cover cache expiry, Change Queries and routes without a store. With automatic store refresh disabled, add a second authorized store matching the same route. Reject the ambiguous route at [catalog expiry](data-access.md#catalog-lifetime). Return 503 on failed reload at expiry. Repeat against OR05 by OR12. |

## 2. Deliver Classes

Keep the initial managed target in the authorized store. Implement only the sources needed
for Classes and their required references. Validate links against captured facts. OR18–OR20
expose the referenced resources.

**Early integration check.** Once OR07, OR08, OR10 and OR11B are ready, exercise
`GET /classes/{sourcedId}` in the [in-process API tests](../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md#what-this-is)
on one engine. Use prepared facts and test doubles for JWT validation and client assignments.
Expect the Course title when the local title is blank or hidden, 404 when the Course row
is hidden and 403 when Course Read is missing. OR09 and OR11A can proceed in parallel.
Reuse these cases in OR12 with real tokens.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR08 | Prepare [managed Class facts](data-access.md#extraction-and-storage) | OR02, OR06 | 3 | Provision separate storage and roles on both databases. Capture complete Section keys, required targets, periods, descriptors, stamps and policy evidence. Block publication if distinct Section keys produce the same [public Class ID](resources.md#identity-and-references). Repeated preparation is safe. Incomplete staging stays invisible. Supply synthetic Class data that scales to OR12's school and district measurements. |
| OR09 | Schedule, activate and recover publications | OR08 | 2 | Support scheduled preparation and manual retries through CMS. Verify the worker can prepare the first publication with public reads disabled. Deny ordinary clients access to preparation at all times. Only the current worker can activate a ready generation. Reject [activation](data-access.md#scheduled-refresh) if the binding revision or target has changed since preparation began. Record capture and last success per projection. Test overlap, missed and failed refreshes, independent source and catalog expiry, 503 and recovery. Retain old generations through catalog expiry, request drain and cleanup margin. |
| OR10 | Compile [authorized Class records](resources.md#classes) | OR06, OR07, OR08 | 3 | Enforce Read, organization, namespace, ownership and profile rules before fallback, including on term descriptors. Cache a permissive assignment, then load one that hides the local title. Expect the Course title instead, or 503 if the assigned profile cannot be resolved. Reject unsupported strategies. Withhold Classes lacking an authorized Section timestamp. Test [district Courses](security.md#ancestor-owned-courses) with and without inverse access on 5.2 and 6.1. Validate required links for Quarter, Semester, Trimester and Year Round. Withhold Classes with hidden or unmapped Sessions. Sort distinct periods and reuse OR08's Class ID rule. Include a small ODS/API Class ID example. |
| OR11A | Compile [roster queries](protocol.md#query-pipeline) | OR01, OR06 | 3 | Bind filters, selection and ordered pages over authorized records. Test nested paths, arrays, missing values, invalid sort paths, multi-field sorts in either direction, explicit and implicit `sourcedId` tie-breaking, totals and empty pages on both engines. Filter and sort timestamps at millisecond precision, including ties. Verify [ID range filters](protocol.md#range-paging) match sort order. |
| OR11B | Render [HTTP responses and failures](protocol.md#example-page) | OR01 | 1 | Use controlled results to verify item and collection wrappers, field selection, no-store, totals and public paging links preserving all sort keys. Emit `dateLastModified` in UTC with three fractional digits. Translate shared failures to [OneRoster errors](protocol.md#failures) with the required headers. Check 400 responses with and without field-specific minor codes. Verify POST returns 405 with `imsx_StatusInfo` and `Allow: GET` on enabled paths and 404 on disabled or unknown paths. |
| OR12 | Publish Classes with Discovery and OpenAPI | OR05, OR09, OR10, OR11A, OR11B | 2 | Demonstrate the first deliverable on both providers and engines using OR03's 5.2 and 6.1 example claim sets. Verify localized discovery, role separation and ordinary Ed-Fi traffic. Verify the assigned target and generation [on every read](data-access.md#verification-on-every-read). Test that a fresh publication from the wrong source returns 503 without fallback. Test two readers across activation and catalog expiry. Verify a Class with a submillisecond source time matches a filter on its returned timestamp. Demonstrate [a late edit](data-access.md#paging-and-timestamp-filters) with and without timestamp overlap. [Measure](operations.md#performance-and-release-review) preparation, lookup, count and paging at school and district sizes. |

## 3. Prove shared-person access

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR13 | Bind [organization-specific person sources](resources.md#fields-and-precedence) | OR12 | 2 | Capture distinct person, school, association, identifier, email and demographic candidates on both standards. Include StaffSectionAssociation evidence by staff and school with its access inputs. Remove suppressed addresses before ranking. Capture 5.2 staff addresses without assuming an email type. Demonstrate an obsolete 5.2 source fails on 6.1. |
| OR14 | Authorize and assemble student and staff users | OR13 | 3 | Verify school-specific keys, deduplication, one primary school, identifiers and profiles. Test [teacher fallback](resources.md#record-selection) with a visible section at the school, missing Read, hidden or absent links and teaching elsewhere. Mapped roles win. Compare withdrawal, last-link deletion and suppression before and after refresh. Measure counts and pages on both engines for shared people. Verify B-only changes leave A-only results unchanged. Verify the [5.2 staff email tie-breaker](resources.md#fields-and-precedence) with two addresses at one school and different contact titles. Exclude unscoped 5.2 Staff codes and emails. Verify editing an excluded email advances the timestamp without exposing the address. |
| OR15 | Implement [Demographics](resources.md#demographics) | OR14 | 2 | Require the dedicated scope and standard-specific source rights. Use the matching student key. Demonstrate conflicting schools, ancestor fallback, unmapped race and missing ethnicity. Verify the item and collection with both providers. |

## 4. Separate read destinations

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR16 | Add [independent managed reporting targets](data-access.md#placement) | OR12 | 2 | Provision a separate compatible destination. Switch one store's roster reads without moving Ed-Fi reads or writes. Verify source identity, resource keys and configuration revision. Reject wrong, replaced and unreachable targets with no fallback. Ignore the Ed-Fi snapshot header. |

## 5. Complete resource coverage

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR18 | Publish [Organizations and Schools](resources.md#organizations) | OR12 | 2 | Serve both route pairs. Project the three organization types. Verify visible parents and children, sibling isolation and subset item mismatch. |
| OR19 | Publish [AcademicSessions, GradingPeriods and Terms](resources.md#academic-sessions) | OR18 | 2 | Serve all six operations. Preserve Session dates and use the selected last instructional day as the district year end. Test ties, term translations, one-day sessions and years, and missing inputs. With separate calendars that yield a reversed date pair, omit the district year and parent link but keep the Session. Verify a school-only client sees the [district year](security.md#district-school-years) and Session parent link even when the district Org is hidden. Denying LEA Read removes both but preserves the Session. A hidden sibling cannot change dates or timestamps. |
| OR20 | Publish [Courses](resources.md#courses) and finish Class links | OR19 | 2 | Disambiguate repeated codes across owners. Use the latest visible offering. Verify state and district Courses, sibling isolation and agreement with Class references. With a school-only client, keep an authorized district Course and its visible `schoolYear` link when the owner Org is hidden. Omit `org`. For an invalid district year, keep the Course without `schoolYear`. |
| OR21 | Add contacts and complete [Users, Students and Teachers](resources.md#users) | OR14, OR18 | 2 | Test a non-parent contact, one contact key across schools, a primary parent role at each visible school and omitted `agents` in both directions. Verify hidden links, absent affiliations, all six operations and role filters. Test [Contact email](resources.md#fields-and-precedence) and username with Contact Read, an authorized link and a publishable primary address. Verify profile and suppression restrictions on both fields. |
| OR22 | Publish [Enrollments](resources.md#enrollments) | OR20, OR21 | 2 | Support staff and student records and repeated enrollment. Resolve all three required links. Verify Enrollments follow Class visibility when a district Course is hidden or a Session is unmapped. Test primary designation, unchanged dates even outside the session, open-ended filtering, retained ended records, deleted associations and hidden targets. |

## 6. Validate the release

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR23 | Qualify Data Standard 6.2 | OR15, OR22, DMS support for the 6.2 model, OR24 for final qualification only | 2 | Review all seven source maps and claims against the actual model. Bind explicitly and exercise both databases and supported extensions. Complete qualification using OR24's shared compatibility and certification scenarios and expected ODS/API identifiers. Resolve model differences before advertising support. |
| OR24 | Verify [compatibility and certification readiness](operations.md#verification-plan) for 5.2 and 6.1 | OR15, OR22 | 2 | Run all 24 operations, required provider scenarios and complete imports. Compare offset and ID range paging across an earlier deletion and an insertion behind the last ID. Extend the single [ODS/API-only fixture](operations.md#identifier-compatibility) for the remaining identity formulas. Test [intentional differences](operations.md#compatibility-decisions) independently, including grades at two schools, unknown versus explicit `"false"` flags and omitted Demographics rows. Check missing `Course.org` against the current binding and report all [known gaps](resources.md#known-compatibility-gaps) for OR26. |
| OR25 | Validate [operations, recovery and scale](operations.md) | OR16, OR24 | 2 | Run [deployment-scale imports](operations.md#performance-and-release-review) on both managed placements. Measure write impact and storage. Verify grant changes independent of refresh and [revocation limits](security.md#when-changes-take-effect) through a failed refresh. Test disabled workers, [compatible worker rollout](operations.md#enabling-a-service), replacement and rollback on both engines. Verify [OneRoster jobs drain before downgrade](operations.md#upgrade-and-recovery). Deliver operator and consumer guidance, dashboards or equivalent metrics and reviewed limits. |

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
Start inspecting the 6.2 model once DMS supports it. Only final qualification needs
OR24's shared scenarios and identifier fixture. A delay in 6.2 need not block 5.2 and 6.1
validation. Track the 6.2 gap explicitly in release planning.

Every implementation story includes relevant negative tests, upgrade behavior where
applicable, and an update to its linked contract. Reserve the final validation stories for
cross-component evidence. Split large stories at provider or contract boundaries during
team refinement if necessary. Keep live reads, guaranteed incremental delivery, customer
mapping authoring and a second API out of these estimates.

Before filing the stories, review the technical choices with DMS, CMS and product owners,
confirm the OneRoster release and school-year constraints, and revise estimates with the
implementing team. Certification submission is a separate product decision.
