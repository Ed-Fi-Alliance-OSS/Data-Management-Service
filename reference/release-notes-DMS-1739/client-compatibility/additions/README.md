# Ed-Fi API 8.1.1 release examples: added cases

These cases cover examples in the DMS-1739 Jira comments that the DMS-1732 kit's `replay.py` cannot
express. [`../kit/`](../kit/) stays unmodified; this folder holds a separate script and transcript.

`replay_additions.py` sends each request body or query string exactly as written, so a case can repeat a
JSON name or a query parameter. It checks the status, the body, and named response headers. It calls the
education-organization projection at the URL that Discovery advertises; the URL is never composed. That URL
must have the same scheme, host and effective port as `DMS_DISCOVERY_URL`, so a credential is never sent to
another origin.

## Cases

| Case | Request | Expected |
| --- | --- | --- |
| A1 | POST `schools`, body exactly `{"schoolId":1,"SchoolId":2}` | 400; `validationErrors` holds only `$.SchoolId` |
| A2a | POST `schools`; `gradeLevels[1]` carries `"extra":1,"EXTRA":2` | 400 at `$.gradeLevels[1].EXTRA` |
| A2b | POST `contacts`; `addresses[0]._ext.sample` carries `"extra":1,"EXTRA":2` | 400 at `$.addresses[0]._ext.sample.EXTRA` |
| A3 seed 1–5 | POST five `academicSubjectDescriptors` | 201 each, with a new `Location` |
| A3 | GET `academicSubjectDescriptors?limit=1&LIMIT=5` | 200, exactly 5 items |
| A4 | GET `academicSubjectDescriptors?LIMIT=5&limit=1` | 200, exactly 1 item: the last value wins, not the largest |
| A5 | GET `academicWeeks?Foo=1&bar=2&FOO=3` | 200, exactly one `X-EdFi-Warning: Ignored query parameters: Foo, bar` |
| A6 | GET `academicWeeks?BEginDate=2024-05-15&BeginDate=2024-05-16&beginDATE=bad` | 400; `validationErrors["$.beginDate"]` is `["The value 'bad' is not valid for beginDATE."]` |
| D | GET Discovery | 200 with an absolute `urls.educationOrganizationProjection` on the `DMS_DISCOVERY_URL` origin, with no placeholder |
| A7 | Projection `?dataStoreId=abc&limit=0&cursor=%21%21&LIMIT=1`, unknown bearer token | 401 `urn:ed-fi:api:security:authentication` |
| A8 | The same query, the resource credential | 403 `urn:ed-fi:api:security:authorization:` |
| A9 | The same query, the projection credential | 400 `parameter-validation-failed`; `errors` is only `Limit must not be supplied more than once.` |
| A10–A13 | Projection, projection credential, a valid `dataStoreId`, one name repeated in another case: `DATASTOREID`, `LiMiT`, `CURSOR`, `ContractVersion` | 400 `parameter-validation-failed`; `errors` names only that parameter |
| A14 | Projection, projection credential, a valid `dataStoreId`, `dms1739=1&DMS1739=2` | 200, `contractVersion` `educationOrganizationProjection.v1`, no `X-EdFi-Warning` |

A7–A9 send one malformed query with three credentials. The 401 and 403 show that authentication and
authorization answer before any parameter is parsed. A9 shows what the parser then reports.

Expected bodies are compared after removing `correlationId`, `_etag` and `_lastModifiedDate`. Where a case
lists body members, only those members are compared.

[`8.1.0-limit.jsonl`](8.1.0-limit.jsonl) holds lines 4–10 of `rc-additions.jsonl` unchanged: the five
seed creates, A3 and A4. It runs the same `limit` assertions on an 8.1.0 store, which has no projection,
and needs only `DMS_DATA_URL` and `DMS_TOKEN`. It ends with `Verified 7 HTTP exchanges.` The
[8.1.0 baseline](../results/baseline-8.1.0.md) records that run.

## Store and credentials

Use a fresh store prepared like the kit's: DS 5.2 with the Ed-Fi, Sample, TPDM and Homograph schema
packages, the repository's DS 5.2 E2E environment, and the self-contained identity provider. The cases
create records with fixed natural keys, and each seed POST expects 201, so a second run needs a fresh store.

The resource credential is the kit's: an application whose claim set grants create, read and update on the
example resources and descriptors. The local run uses the E2E claim set `E2E-NoFurtherAuthRequiredClaimSet`,
the vendor namespace prefix `uri://ed-fi.org`, and the E2E data store.

Create the projection credential as described in
[Provisioning the Configuration Service credential](../../../../docs/EDUCATION-ORGANIZATION-PROJECTION.md#provisioning-the-configuration-service-credential):

1. `POST /v3/claimSets/import` on the Configuration Service with a claim set that grants only `Read` on
   `http://ed-fi.org/identity/claims/services/educationOrganizationProjection`.
2. Check `GET /v3/claimSets/{id}/export`: it must show `Read`, and nothing else, on that claim.
3. `POST /v3/applications` with that claim set, `"dataStoreIds": []` and `"educationOrganizationIds": []`.
4. `POST /management/reload-claimsets` on DMS, or wait for the claim-set cache to expire.

Get each token from `POST {DMS}/oauth/token` with HTTP Basic `key:secret` and the form body
`grant_type=client_credentials`.

## Running

In Bash, with Python 3:

```bash
export DMS_DATA_URL=http://localhost:8080/data/ed-fi
export DMS_DISCOVERY_URL=http://localhost:8080/
read -r -p 'Configuration Service id of the data store: ' DMS_PROJECTION_DATA_STORE_ID && export DMS_PROJECTION_DATA_STORE_ID
read -rs -p 'Resource credential token: ' DMS_TOKEN && export DMS_TOKEN && echo
read -rs -p 'Projection credential token: ' DMS_PROJECTION_TOKEN && export DMS_PROJECTION_TOKEN && echo
python3 -I replay_additions.py rc-additions.jsonl
```

The script first prints its own SHA-256 and the transcript's, then one line per exchange. It ends with
`Verified 21 HTTP exchanges.` It stops at the first failure, prints `FAILED <case>: <reason>`, and exits
with status 1. It never retries. These conditions fail:

- an empty transcript or a line that is not JSON;
- a missing environment variable, or a URL variable that is not an absolute HTTP(S) URL, which is reported
  before any request is sent;
- a request that cannot be sent;
- a status, body member, item count, or header that differs from the expected value;
- a header that must be absent but is present;
- a create that does not return 201 with a new `Location` under the request URL;
- a Discovery document without a usable projection URL, or with one on another origin; the script stops
  before sending any projection request.

Tokens are never printed.

## Transcript format

Each line of `rc-additions.jsonl` is one exchange:

| Member | Meaning |
| --- | --- |
| `case`, `title` | Label printed with each request and failure |
| `method` | HTTP method |
| `target` | `data` (`DMS_DATA_URL` plus `path`), `discovery` (`DMS_DISCOVERY_URL`), or `projection` (the URL read by case D, on the `DMS_DISCOVERY_URL` origin) |
| `query` | Query string sent as written; `${DMS_PROJECTION_DATA_STORE_ID}` is the only substitution |
| `credential` | `resource` (`DMS_TOKEN`), `projection` (`DMS_PROJECTION_TOKEN`), `unknown` (a fixed token no provider issued), or `none` |
| `rawBody` / `body` | Request body: sent byte for byte, or serialized from JSON |
| `expect` | `status`, and any of `body`, `bodyIncludes`, `itemCount`, `headers` (exactly one value each), `headersAbsent`, `created`, `captureProjectionUrl` |
