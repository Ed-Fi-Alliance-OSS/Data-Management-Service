# Proposed implementation stories

[Design overview](README.md) · [DMS-1416](https://edfi.atlassian.net/browse/DMS-1416) · [Design spike](https://edfi.atlassian.net/browse/DMS-1417)

These are local story candidates for review. The OR numbers identify dependencies within
this document. Estimates are provisional relative story points
for development, tests, review and documentation. They assume the existing DMS host,
relational model and CMS job infrastructure. Re-estimate after the Classes milestone and
after measuring shared-person queries. No date or team capacity is assumed.

**First end-to-end deliverable — OR12.** With the host and CMS service enabled, a client
requests a real roster token and retrieves `/classes` and `/classes/{sourcedId}` from a
scheduled publication. A source edit appears after refresh. Loss of a required permission
removes access through the normal authorization path. Both engines return the same ordered
results. This milestone can be demonstrated before the rest of the API is exposed.

| Delivery group | Stories | Initial points |
| --- | --- | ---: |
| Hosting, mapping and security | OR01–OR07 | 36 |
| Classes through the first end-to-end demonstration | OR08–OR12 | 34 |
| Shared-person access | OR13–OR15 | 18 |
| Independent targets | OR16–OR17 | 13 |
| Remaining resource coverage | OR18–OR22 | 21 |
| Data Standard 6.2 and release validation | OR23–OR25 | 18 |
| **Total** | **25 stories** | **140** |

The first 70 points include both identity providers, both database engines and scheduled
publication. The largest uncertainties are provider configuration, reusable source
authorization and refresh cost. Review those estimates with the team before using the
total in release planning.

## 1. Establish hosting, mapping and security

Start OR01, OR02, OR03 and OR06 in parallel. Investigate Keycloak early because its provider
configuration may determine whether an extension is needed.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR01 | Register the [DMS operation catalog and public routes](protocol.md) | — | 3 | Off by default. Configured tenant and route prefixes match DMS. One catalog defines all 24 operations. Unknown and disabled routes return 404. No data route is usable without authorization. |
| OR02 | Add [CMS services and binding records](data-access.md#cms-configuration) | — | 5 | Both databases support versioned route settings, operation lists and store assignments. Reject duplicates and mismatched contexts. Restrict writes and DMS reads. Upgrade leaves current applications unaffected. |
| OR03 | Add [application grants and source policies](security.md#application-contract) | — | 5 | Administrators can grant Ed-Fi, roster or both. Resolve one source claim set and effective client restrictions in a coherent assignment. Moves change the revision. Empty client assignments never widen access. |
| OR04 | Issue scoped tokens through DMS and OpenIddict | OR03 | 5 | Form, Basic and supported JSON requests carry scope. Real tokens bind purpose and assignment. Partial grants report exactly the granted scopes. Omitted, mixed and unauthorized requests follow the [token contract](security.md#token-contract). |
| OR05 | Configure Keycloak for equivalent roster issuance | OR03 | 5 | Verify the same issuance cases against a real realm, including direct provider requests. Check the default scopes and audience. Document provider provisioning and verify ordinary clients. Re-estimate if a provider extension is needed. |
| OR06 | Load and bind the [DMS-owned mapping bundle](mappings.md) | — | 8 | Bind Section, CourseOffering, Course and Session on 5.2 and 6.1 with both providers and Sample. Reject invalid paths and ambiguous guards. Cache by model and revision. Mapping failures leave Ed-Fi available. |
| OR07 | Enforce application, tenant, store and token boundaries | OR01, OR03, OR04 | 5 | Both APIs reject wrong-purpose and mixed tokens before store selection. Cover Change Queries, narrow and empty assignments, moved clients, expired catalog entries and ambiguous routes. Repeat against OR05 by OR12. |

## 2. Deliver Classes

Keep the initial managed target in the authorized store. Implement only the source operations
needed for Classes and its required references. Each story is testable with controlled
inputs before the public endpoints are enabled.

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR08 | Prepare [managed Class facts](data-access.md#extraction-and-storage) | OR02, OR06 | 8 | Provision separate storage and roles on both databases. Capture complete Section keys, required targets, periods, descriptors, stamps and policy evidence. Repeated preparation is safe. Incomplete staging stays invisible. |
| OR09 | Schedule, activate and recover publications | OR08 | 8 | CMS schedules and manually retries a secured prepare call. Only the current worker can activate a ready generation. Exercise overlapping attempts, age expiry and failed refresh recovery. Verify cleanup leaves in-flight reads intact. |
| OR10 | Compile [authorized Class records](resources.md#classes) | OR06, OR07, OR08 | 8 | Enforce source Read, organization, namespace, ownership and profile rules before fallback. Reject unsupported strategies. Validate required references and translated terms. Sort distinct periods and reuse identity rules. Include a small ODS/API Class ID example. |
| OR11 | Implement [roster queries and errors](protocol.md#query-pipeline) | OR01, OR06 | 5 | Bind typed filters and field paths. Test nested fields, arrays, ties, missing values, selected fields, empty pages, totals and links on both engines. Translate shared failures to the OneRoster schema. |
| OR12 | Publish Classes with Discovery and OpenAPI | OR05, OR09, OR10, OR11 | 5 | Demonstrate the first deliverable on both providers and engines with 5.2 and 6.1. Verify localized discovery files, item and collection access, scheduled change visibility, role separation and unaffected ordinary Ed-Fi traffic. |

## 3. Prove shared-person access

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR13 | Bind [organization-specific person sources](resources.md#fields-and-precedence) | OR12 | 5 | Capture distinct person, school, association, identifier, email and demographic candidates on both standards. Remove suppressed addresses before ranking. Demonstrate an obsolete 5.2 source fails on 6.1. |
| OR14 | Authorize and assemble student and staff users | OR13 | 8 | Use one student or staff key per school and collapse duplicate associations. Verify roles, identifiers, profile exclusions and fallback with A, B, both and neither. B-only changes leave every A-only result, count and page unchanged. |
| OR15 | Implement [Demographics](resources.md#demographics) | OR14 | 5 | Require the dedicated scope and standard-specific source rights. Use the matching student key. Demonstrate conflicting schools, ancestor fallback, unmapped race and missing ethnicity. Verify the item and collection with both providers. |

## 4. Separate read destinations

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR16 | Add [independent managed reporting targets](data-access.md#placement) | OR12 | 8 | Provision a separate compatible destination. Switch one store's roster reads without moving Ed-Fi reads or writes. Verify source identity, resource keys and configuration revision. Reject wrong, replaced and unreachable targets with no fallback. |
| OR17 | Support operator-managed frozen copies | OR16 | 5 | Validate capture time, immutable version, provenance, model and reader permissions. Exercise replacement, old readers, stale data and access changes. The roster ignores the Ed-Fi snapshot header. |

## 5. Complete resource coverage

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR18 | Publish [Organizations and Schools](resources.md#organizations) | OR12 | 3 | Serve both route pairs. Project the three organization types. Verify visible parents and children, sibling isolation and subset item mismatch. |
| OR19 | Publish [AcademicSessions, GradingPeriods and Terms](resources.md#academic-sessions) | OR18 | 5 | Serve all six operations. Resolve district years from visible instructional dates. Test ties, term translations, date boundaries, year references and missing inputs. |
| OR20 | Publish [Courses](resources.md#courses) and finish Class links | OR19 | 3 | Disambiguate repeated codes across owners. Use the latest visible offering. Verify state-owned Courses and follow all required Class references on fixed data. |
| OR21 | Add contacts and complete [Users, Students and Teachers](resources.md#users) | OR14, OR18 | 5 | Validate primary-school selection, contact visibility, absent affiliations, email suppression and role subsets. Verify all six operations and required role filters. |
| OR22 | Publish [Enrollments](resources.md#enrollments) | OR20, OR21 | 5 | Support staff and student records and repeated enrollment. Resolve all three required links. Test primary designation, open-ended filtering, retained ended records, deleted associations and hidden targets. |

## 6. Validate the release

| ID | Story and scope | Depends on | Points | Acceptance criteria |
| --- | --- | --- | ---: | --- |
| OR23 | Qualify Data Standard 6.2 | OR15, OR22, [DMS-1693](https://edfi.atlassian.net/browse/DMS-1693) | 5 | Review all seven source maps and claims against the actual model. Bind explicitly and exercise both databases and supported extensions. Record and resolve differences before advertising support. |
| OR24 | Verify [compatibility and certification readiness](operations.md#verification-plan) | OR15, OR22, OR23 | 5 | Run all 24 operations, required provider scenarios and complete imports. Extend the single [ODS/API-only fixture](operations.md#identifier-compatibility) for the remaining identity formulas. Validate intentional differences independently. Report conformance gaps and ownership. |
| OR25 | Validate [operations, recovery and scale](operations.md) | OR17, OR24 | 8 | Measure representative imports, impact on writes, access propagation, stale restrictions and storage. Test disabled workers, deployment, replacement and rollback on both engines. Deliver operator and consumer guidance, dashboards or equivalent metrics and reviewed limits. |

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
