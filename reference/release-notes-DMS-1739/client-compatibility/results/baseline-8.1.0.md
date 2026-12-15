# Ed-Fi API 8.1.0 baseline

What the published Ed-Fi API 8.1.0 images return for the DMS-1739 client-compatibility examples. The run
used one fresh PostgreSQL store on 2026-12-15. Each later result is compared with this record.

| Check | Expected | Observed |
| --- | --- | --- |
| The DMS-1732 kit, [`8.1.0.jsonl`](../kit/8.1.0.jsonl), unmodified | `Verified 27 HTTP exchanges.` | `Verified 27 HTTP exchanges.`, exit 0. No difference from the recorded transcript. |
| A3 `?limit=1&LIMIT=5` | 5 items | 5 items |
| A4 `?LIMIT=5&limit=1` | 1 item | 1 item. 8.1.0 already used the last value, not the largest. |
| A5 `academicWeeks?Foo=1&bar=2&FOO=3` | Record the warning | One header: `X-EdFi-Warning: Ignored query parameters: FOO, bar` |
| A6 `academicWeeks?BEginDate=2024-05-15&BeginDate=2024-05-16&beginDATE=bad` | Record the error | 400. `validationErrors["$.beginDate"]` is `["The value 'bad' is not valid for BeginDate."]` |
| Discovery | No projection URL | Version `8.1.0`. `urls` has no `educationOrganizationProjection`. |

A3 and A4 were asserted by [`replay_additions.py`](../additions/replay_additions.py) with the strict counts
from the release transcript. A5, A6 and Discovery were plain GETs, recorded below as observed.

## Store and builds

| Item | Value |
| --- | --- |
| API image | `edfialliance/ed-fi-api:8.1.0`, index `sha256:5c86dd32a96128bc5c02d07e535c820481d0dd1063c7900a3c342d9bfd9ca8fa` (the `apiImageIndex` pinned for 8.1.0 in `references.json`); linux/amd64 manifest `sha256:1b280ab1515cef749739d07d19075a4b1890fc4457436b05641d18c2372bf7ad` |
| Configuration Service image | `edfialliance/ed-fi-api-configuration-service:8.1.0`, index `sha256:8e3f8cdbb917346883afddc68abb0df60d8bf655bbac1939281e2fe2d471a230`; linux/amd64 manifest `sha256:79868e77a4223f8932269609c7727ea649a956dd2dea60654ad658b600ff8bca` |
| Running containers | `docker inspect` of `ed-fi-api` and `ed-fi-api-config-service` shows those two index digests as both the configured image and the image ID |
| Reported versions | API Discovery `8.1.0`; Configuration Service root `8.1.0`, build `8.1.0.0` |
| PostgreSQL | `PostgreSQL 18.6 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit`, image `postgres:18.6-alpine@sha256:77f585114c32fbca283dc835b0596f4e52b51b4c6662d7810b2f4084f60a1873` as pinned by the 8.1.0 Compose file |
| Environment | `v8.1.0` (`59937bba526a39526649b0071ceb3342ab359387`): its `eng/docker-compose/.env.e2e`, Compose files and E2E scripts, from a detached worktree |
| Schema packages | EdFi.DataStandard52, TPDM, Sample and Homograph ApiSchema, each `1.0.335` |
| Store | `edfi_datamanagementservice_e2e`, newly created from the `v8.1.0` SchemaTools by `provision-e2e-database.ps1`. Effective schema hash `fd0c20a48db4f695dcb40d9fa67bdfc6fb87a2ec8ac6cbaf3ded20fa038751f1`, 398 resource keys, the same hash DMS logged at startup. |
| Identity and credential | Self-contained identity. Data store 1, vendor 1 (namespace prefix `uri://ed-fi.org`), application 1 with claim set `E2E-NoFurtherAuthRequiredClaimSet`, which is the kit's setup. |
| Base URL | The 8.1.0 E2E environment sets `PATH_BASE=api`, so `DMS_DATA_URL` was `http://localhost:8080/api/data/ed-fi`. The kit's paths are relative to it. |

How the stack was started: the `v8.1.0` E2E wrapper `setup-local-dms.ps1` always rebuilds the images
from source on PostgreSQL. A copy of that script was run with only the `-r` rebuild switch removed from its
first phase. `DMS_DOCKER_IMAGE` and `CONFIGURATION_SERVICE_DOCKER_IMAGE` were set to the two index digests
above, and both images were pulled by digest beforehand. Every other phase ran as written: infrastructure
and Configuration Service, data store, provisioning of the primary and snapshot databases, DMS, and the
check that the container's schema settings match the environment file.

## The kit, unmodified

Run from `client-compatibility/` at 2026-12-15T15:08:04Z:

```text
$ sha256sum kit/replay.py kit/8.1.0.jsonl
193aa0baeb2b3b9c185cceffcaf0986c61159924d523798ab78ccceaaecd3236 *kit/replay.py
6e925fd5aaf6f7588b8c0a5c16127b41e85d622f58e184dbfea001a691fa8a2b *kit/8.1.0.jsonl
$ python -I kit/replay.py kit/8.1.0.jsonl
seed | POST /api/data/ed-fi/gradeLevelDescriptors | 201
seed | POST /api/data/ed-fi/educationOrganizationCategoryDescriptors | 201
seed | POST /api/data/ed-fi/addressTypeDescriptors | 201
seed | POST /api/data/ed-fi/stateAbbreviationDescriptors | 201
required name | POST /api/data/ed-fi/schools | 400
optional name | POST /api/data/ed-fi/schools | 201
optional name | GET /api/data/ed-fi/schools/48df5abd-3997-1fc3-6a73-8dd5ac841546 | 200
nested extension | POST /api/data/ed-fi/contacts | 201
nested extension | GET /api/data/ed-fi/contacts/48df5abd-39bc-f099-7e3d-1542fbf9d5fe | 200
known duplicate | POST /api/data/ed-fi/schools | 201
known duplicate | GET /api/data/ed-fi/schools/48df5abd-39c3-ac33-aa8c-9cc4e113111b | 200
unknown duplicate | POST /api/data/ed-fi/schools | 201
unknown duplicate | GET /api/data/ed-fi/schools/48df5abd-39c8-d109-8c33-d05145526a4e | 200
resource Id | POST /api/data/ed-fi/schools | 201
resource Id | POST /api/data/ed-fi/schools | 201
resource Id | PUT /api/data/ed-fi/schools/48df5abd-39cc-2f9c-2d8a-aa45059ec798 | 204
resource Id | GET /api/data/ed-fi/schools/48df5abd-39cc-2f9c-2d8a-aa45059ec798 | 200
resource Id | PUT /api/data/ed-fi/schools/48df5abd-39cc-2f9c-2d8a-aa45059ec798 | 204
resource Id | GET /api/data/ed-fi/schools/48df5abd-39cc-2f9c-2d8a-aa45059ec798 | 200
resource Id | GET /api/data/ed-fi/schools/48df5abd-39cd-d557-cba5-6ee741525739 | 200
descriptor Id | POST /api/data/ed-fi/schoolTypeDescriptors | 201
descriptor Id | POST /api/data/ed-fi/schoolTypeDescriptors | 201
descriptor Id | PUT /api/data/ed-fi/schoolTypeDescriptors/48df5abd-39d9-549b-42cf-acc6d4d394ec | 204
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5abd-39d9-549b-42cf-acc6d4d394ec | 200
descriptor Id | PUT /api/data/ed-fi/schoolTypeDescriptors/48df5abd-39d9-549b-42cf-acc6d4d394ec | 204
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5abd-39d9-549b-42cf-acc6d4d394ec | 200
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5abd-39da-5945-3b9c-ebc3cd34e550 | 200
Verified 27 HTTP exchanges.
```

`replay.py` compares each status and response body with the transcript. The kit was recorded on `v8.1.0`
built from source, and the published images return the same results for all 27 exchanges.

## A3 and A4: repeated `limit`

[`8.1.0-limit.jsonl`](../additions/8.1.0-limit.jsonl) holds lines 4–10 of `rc-additions.jsonl`, byte for
byte: five descriptor creates, then A3 and A4. Run from `client-compatibility/` at 2026-12-15T15:08:20Z,
after the kit, on the same store:

```text
$ python -I additions/replay_additions.py additions/8.1.0-limit.jsonl
replay_additions.py sha256 eb071e93016d79b18077325b263650d9a10d0e2cd9a75e26bfd6a73ed999b101
8.1.0-limit.jsonl sha256 ef40d0cc8648ad01bdb58ac15cc6c5bbe8c50209e44a68a111afae07c3133a8d
A3 seed 1 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 2 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 3 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 4 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 5 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 | GET http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors?limit=1&LIMIT=5 | resource | 200
A4 | GET http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors?LIMIT=5&limit=1 | resource | 200
Verified 7 HTTP exchanges.
```

A3 must return exactly 5 items and A4 exactly 1. The same assertions pass on 8.1.1 (step 1.2).

## A5, A6 and Discovery, as observed

Each GET ran with `curl -sS -i` at 2026-12-15T15:08:41Z on the same store. The resource credential's token
was sent as `Authorization: Bearer` and is not shown. The responses are copied unchanged, except that
header line endings are stored as LF.

### A5

```text
$ curl -sS -i -H "Authorization: Bearer $DMS_TOKEN" 'http://localhost:8080/api/data/ed-fi/academicWeeks?Foo=1&bar=2&FOO=3'
HTTP/1.1 200 OK
Content-Length: 2
Content-Type: application/json; charset=utf-8
Date: Tue, 15 Dec 2026 15:08:41 GMT
Server: Kestrel
Cache-Control: no-store
Vary: Use-Snapshot
Vary: Accept
X-EdFi-Warning: Ignored query parameters: FOO, bar
X-Content-Type-Options: nosniff
Referrer-Policy: no-referrer
X-Frame-Options: DENY
Content-Security-Policy: default-src 'none'; frame-ancestors 'none'

[]
```

8.1.0 lists `FOO`, the last spelling of the repeated name, first. 8.1.1 returns `Foo, bar` (step 1.2, A5).

### A6

```text
$ curl -sS -i -H "Authorization: Bearer $DMS_TOKEN" 'http://localhost:8080/api/data/ed-fi/academicWeeks?BEginDate=2024-05-15&BeginDate=2024-05-16&beginDATE=bad'
HTTP/1.1 400 Bad Request
Content-Length: 312
Content-Type: application/json; charset=utf-8
Date: Tue, 15 Dec 2026 15:08:41 GMT
Server: Kestrel
Cache-Control: no-store
Vary: Use-Snapshot
X-Content-Type-Options: nosniff
Referrer-Policy: no-referrer
X-Frame-Options: DENY
Content-Security-Policy: default-src 'none'; frame-ancestors 'none'

{"detail":"Data validation failed. See 'validationErrors' for details.","type":"urn:ed-fi:api:bad-request:data-validation-failed","title":"Data Validation Failed","status":400,"correlationId":"0HNQQNKEQ4UH5:00000001","validationErrors":{"$.beginDate":["The value 'bad' is not valid for BeginDate."]},"errors":[]}
```

The message names `BeginDate`, although the invalid value was sent as `beginDATE`. `BeginDate` is the
second spelling in this query. This run does not show whether 8.1.0 picked that spelling or formed the name
another way. 8.1.1 names `beginDATE` under the same path (step 1.2, A6).

### Discovery

```text
$ curl -sS -i 'http://localhost:8080/api/'
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8
Date: Tue, 15 Dec 2026 15:08:41 GMT
Server: Kestrel
Transfer-Encoding: chunked
X-Content-Type-Options: nosniff
Referrer-Policy: no-referrer
X-Frame-Options: DENY
Content-Security-Policy: default-src 'none'; frame-ancestors 'none'

{
  "version": "8.1.0",
  "applicationName": "Ed-Fi API",
  "informationalVersion": "8.1.0",
  "dataModels": [
    {
      "name": "Ed-Fi",
      "version": "5.2.0",
      "informationalVersion": "The Ed-Fi Data Standard v5.2.0"
    },
    {
      "name": "Homograph",
      "version": "1.0.0",
      "informationalVersion": ""
    },
    {
      "name": "Sample",
      "version": "1.0.0",
      "informationalVersion": ""
    },
    {
      "name": "TPDM",
      "version": "1.1.0",
      "informationalVersion": ""
    }
  ],
  "urls": {
    "dependencies": "http://localhost:8080/api/metadata/dependencies",
    "openApiMetadata": "http://localhost:8080/api/metadata/specifications",
    "oauth": "http://localhost:8080/api/oauth/token",
    "tokenInfo": "http://localhost:8080/api/oauth/token_info",
    "dataManagementApi": "http://localhost:8080/api/data",
    "changeQueries": "http://localhost:8080/api/changeQueries/v1/",
    "xsdMetadata": "http://localhost:8080/api/metadata/xsd"
  }
}
```

The education-organization projection is new in 8.1.1, so 8.1.0 has no projection URL and A7–A14 have no
8.1.0 counterpart.

## Not covered here

- SQL Server. The kit was recorded on PostgreSQL only.
- The 8.1.1 release candidate, which steps 1.4–1.6 cover.
