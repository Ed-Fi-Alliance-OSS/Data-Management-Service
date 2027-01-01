# OneRoster HTTP contract

[Design overview](README.md) · [Authorization](security.md) · [Resource rules](resources.md)

## Route and discovery

Use [FixedRoutePattern](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Infrastructure/FixedRoutePattern.cs)
to place the tenant, when enabled, and configured route qualifiers before
`/ims/oneroster/rostering/v1p2`. For example, a public service root could be
`https://api.example.edu/district-a/2027/ims/oneroster/rostering/v1p2`.
Use the trusted external scheme, authority and path base configured for DMS. Encode each
route value once. Generate references, pagination links, discovery and OpenAPI servers
from this same root. Never accept a client-supplied base URL.

Add a host switch `DataManagement:OneRoster:Enabled`, default false. When off, register
no public roster module and make no change to existing discovery. When on, load the
CMS operation set for the public route context. A route may resolve to different stores
for different clients. Require a single public operation set for that context, with a
valid target assignment for each participating store. Never enumerate stores in discovery.

Extend [DMS Discovery](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Modules/DiscoveryEndpointModule.cs)
on a configured context with `urls.oneRoster`, `urls.oneRosterOpenApi` and
`oneRoster.operations` (the enabled operation IDs below). Keep `urls.oauth` for token issuance.
Where Discovery returns templates, supply route placeholders only for a common operation
set. Otherwise advertise the roster service at concrete contexts only. Omit the additions
for an empty or unresolved configuration. Existing Discovery continues to work.

Serve localized OpenAPI 3.0 JSON anonymously under the service root. Serve identical bytes
at both paths because the published filenames differ.

- [REST binding §2.5][rest] specifies `/discovery/onerosterv1p2rostersservice_openapi3_v1p0.json`.
  Link this path from DMS Discovery and the existing OpenAPI metadata listing.
- The [provider certification guide][cert] specifies `/discovery/imsorv1p2_rostering_openapi3_v1p0.json`.

Use one immutable catalog revision per request for routing, schema generation and enablement.
Each operation declares its path, ID, projection, optional subset predicate, wrappers, allowed
scopes, query fields and response schemas. Generate only enabled paths, with localized OAuth
client credentials, scope alternatives and error responses. Cache by public route, external
base, protocol and configuration revision. Grant changes never alter this public document.
An unavailable publication leaves configured operations advertised and returns a service error
on reads. A disabled operation returns 404. Do not infer enablement from the client's token.

## Operation catalog

Each row has a collection GET and a GET with `/{sourcedId}` appended. The paths below are
relative to the service root. All rows except Demographics allow either Core or Full.
Demographics requires its own scope. See [the scope table](security.md#token-contract).

| Collection | Operation IDs, collection / item | JSON property, collection / item | Visible subset |
| --- | --- | --- | --- |
| `/academicSessions` | getAllAcademicSessions / getAcademicSession | academicSessions / academicSession | All session types |
| `/gradingPeriods` | getAllGradingPeriods / getGradingPeriod | academicSessions / academicSession | type = gradingPeriod |
| `/terms` | getAllTerms / getTerm | academicSessions / academicSession | type = term |
| `/classes` | getAllClasses / getClass | classes / class | All classes |
| `/courses` | getAllCourses / getCourse | courses / course | All courses |
| `/orgs` | getAllOrgs / getOrg | orgs / org | All organizations |
| `/schools` | getAllSchools / getSchool | orgs / org | type = school |
| `/users` | getAllUsers / getUser | users / user | All users |
| `/students` | getAllStudents / getStudent | users / user | Student record with student role |
| `/teachers` | getAllTeachers / getTeacher | users / user | Staff record with teacher role at the row's school |
| `/enrollments` | getAllEnrollments / getEnrollment | enrollments / enrollment | All enrollments |
| `/demographics` | getAllDemographics / getDemographics | demographics / demographics | Student demographics |

Filtered routes share their parent's publication and identities. Apply the same predicate
to item reads. A district requested through `/schools/{sourcedId}` is unknown. Reference
objects contain `href`, `sourcedId` and `type`, using canonical item paths such as
`/orgs/{sourcedId}`. Validate reference visibility using the current projection's
dependencies. A link grants no permission to invoke another operation. Enable the target
item routes with their referring routes for a complete deployment. The initial Classes
milestone can validate references against internal facts before public endpoints exist.

## Query pipeline

1. Authenticate and authorize the operation. Resolve its target and publication.
2. Decode the query once. Map parameters and field paths to typed catalog entries. Parse
   into a bounded expression tree. Bind values as database parameters and use compiler-owned
   identifiers. Reject unsupported parameters, duplicate single-valued parameters, invalid
   syntax and numeric overflow. Item GETs accept only `fields`.
3. Apply source permissions, required-reference rules and the endpoint subset. Derive a
   unique visible record per public ID. Apply the entire consumer filter as a grouped
   predicate within that result. An `OR` branch cannot bypass access or subset restrictions.
4. Count all matches and fetch the ordered page using the same immutable data and policy.
   Project requested fields last. Never issue an existence check outside the authorized set.
5. Serialize using OneRoster names and data types, including string enum values
   `"true"` and `"false"` where specified. Omit unavailable optional fields. Use UTF-8 JSON,
   TLS, the existing no-store policy and request cancellation throughout.

| Parameter | Behavior |
| --- | --- |
| `limit`, `offset` | Positive limit, default 100, capped at 500 to match the Node.js default ceiling. Nonnegative offset, default 0. Use the effective limit in links. |
| `sort`, `orderBy` | Accept one comma-separated list of declared fields or nested paths in priority order. Use one direction for all requested keys, `asc` by default or `desc`. Compare the first element of a deterministically ordered array. Missing values sort last in either direction. |
| `filter` | Single-quoted values. Support `=`, `!=`, `>`, `>=`, `<`, `<=` and `~` (contains) for compatible types. Accept up to 20 clauses separated by spaced `AND` or `OR`, with `AND` binding first. Treat SQL wildcard characters as literal text. |
| `fields` | Combine repeated comma-separated field lists, trim and deduplicate. Return exactly the selected public fields. The wrappers remain. A blank entry is invalid. Following [§3.4][rest], an unknown selection returns the full authorized public representation. Never expose an internal column. |

For example, [ODS/API][sort] accepts `sort=familyName,givenName&orderBy=asc`. Trim each
path and reject the request with 400 if any path is blank or unsupported. Keep the first
occurrence of each path so the operation's field catalog bounds the number of sort keys.
Append ascending `sourcedId` unless explicitly requested. With no sort, use `sourcedId`
ascending. Preserve the full list in paging links.

Declare scalar leaves for every supported core property, including nested paths such as
`course.sourcedId`, `roles.role` and `roles.org.sourcedId`. Compare timestamps as UTC instants
and dates as calendar dates. Reject invalid dates. For arrays, compare equality against the
whole ordered value list, with `!=` its inverse. Contains matches any requested member.
Missing values do not match comparisons except that `endDate>` and `endDate>=` include
open-ended Enrollments, as in the [ODS/API query service][query]. A nonexistent filter
field returns 400 with no data.

For `dateLastModified`, convert the authorized timestamp to UTC and truncate to milliseconds.
Use that same value for filters, sorting and [serialization][current-binding]
(`yyyy-MM-ddTHH:mm:ss.fffZ`). Edits within a millisecond can tie. On unchanged data,
an equality filter using the returned timestamp must match the record.

The [binding's query guidance][rest] recommends a single logical connector. Retain the
[ODS/API limit][query] for longer client filters. Cap each literal at 250 characters and
test the boundary with quoted spaces, mixed connectors and a caller restricted to one school.

Generate common case-insensitive text keys in the mapping runtime using a versioned
Unicode normalization and invariant case rule. Compare those keys under binary ordering
on each provider, with a length-aware tie check for trailing spaces. Use the same keys for
literals and visible values. Preserve original spelling for output. Validate accents,
combining characters and non-Latin scripts on both engines. This deterministic ordering
may differ from local database collation. Evaluate full Unicode collation in conformance tests.

### Range paging

For a [large collection](https://docs.ed-fi.org/reference/oneroster/using-the-api/pagination/#reading-large-collections),
request the first page in default order and include `sourcedId` in any field selection.
For each following request, keep `offset=0`, omit custom sorting and set
`filter=sourcedId>'<last sourcedId>'` using the last ID returned. Stop on an empty page.
Use the same comparison for the filter and ascending sort on both engines. Each page's
`X-Total-Count` counts the remaining matches for that filter. The [limits during refresh](data-access.md#paging-and-timestamp-filters)
still apply.

### Example page

```http
GET /district-a/2027/ims/oneroster/rostering/v1p2/classes?fields=title&sort=title&limit=1
Authorization: Bearer <roster-access-token>
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store
X-Total-Count: 2
Link: <https://api.example.edu/district-a/2027/ims/oneroster/rostering/v1p2/classes?fields=title&sort=title&limit=1&offset=1>; rel="next", <https://api.example.edu/district-a/2027/ims/oneroster/rostering/v1p2/classes?fields=title&sort=title&limit=1&offset=0>; rel="first", <https://api.example.edu/district-a/2027/ims/oneroster/rostering/v1p2/classes?fields=title&sort=title&limit=1&offset=1>; rel="last"

{"classes":[{"title":"Algebra"}]}
```

For a nonempty result include first and last links. Include next and prev only where
applicable. Preserve filters, ordering and selection. With two matches, offset 2 returns
`{"classes":[]}` and `X-Total-Count: 2`. A zero-match collection returns 200 and total 0.

## Failures

Install a roster response adapter outside the protected pipeline. Translate shared
authentication, authorization, throttling, routing and backend errors before any response
body is written. Preserve appropriate `WWW-Authenticate` and `Retry-After` headers.
The OAuth token endpoint retains its own OAuth error contract.

| HTTP | Minor code | Condition |
| --- | --- | --- |
| 400 | `invalid_filter_field` | Unknown filter field |
| 400 | `invalid_selection_field` | Blank entry in `fields` |
| 400 | Omit | Other query errors, including malformed filters and unsupported sorts |
| 401 | `unauthorisedrequest` | Missing, invalid, expired or wrong-purpose bearer token |
| 403 | `forbidden` | Missing grant or required source Read, or disallowed assignment |
| 404 | `unknownobject` | Unknown or disabled route regardless of method, missing or invisible item, or no authorized matching store |
| 405 | Omit | Unsupported method on an enabled collection or item path. Include [`Allow: GET`](https://www.rfc-editor.org/rfc/rfc9110.html#section-10.2.1). |
| 429 | `server_busy` | Request limit exceeded |
| 503 | `server_busy` | Unverifiable target, expired publication or unavailable required catalog or access data. Document as a DMS availability response. |
| 500 | `internal_server_error` | Unexpected implementation failure |

Use the [REST binding's `imsx_StatusInfo` body][current-binding] for roster errors, including
405. Omit the optional [`imsx_CodeMinor`][model] when no minor code applies. Otherwise use
the structured code even where Node.js returns a flat code.

For example, an invisible item and an absent item both produce the following body.

```json
{
  "imsx_codeMajor": "failure",
  "imsx_severity": "error",
  "imsx_description": "Unknown Object",
  "imsx_CodeMinor": {
    "imsx_codeMinorField": [
      { "imsx_codeMinorFieldName": "TargetEndSystem", "imsx_codeMinorFieldValue": "unknownobject" }
    ]
  }
}
```

Keep raw predicates, bearer tokens, connection strings and source data out of errors and logs.

[rest]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html
[current-binding]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/services/rostering/rest
[model]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/services/rostering/im
[cert]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/cert
[query]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/OneRosterQueryService.js
[sort]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/OneRosterQueryService.js#L196-L216
