# DMS-1732 kit on `dms-pre-8.1.1-alpha.0.63`, PostgreSQL (provisional)

**Provisional.** This run uses the `alpha.0.63` pre-release, not the 8.1.1 release candidate. The replay
against the exact candidate is still pending.

The unmodified DMS-1732 kit ran against the published `alpha.0.63` images on one fresh PostgreSQL store
on 2026-12-15. Result: `Verified 26 HTTP exchanges.`, exit 0.

## Inputs

| Item | Value |
| --- | --- |
| Kit | Jira attachment 41529, `DMS-1732-release-examples.zip`, SHA-256 `666902724fc21f75046b8e667d03e490b2cfd5345772bd1fe2bd2257c53aa8b0`. Files and provenance: [`../kit/`](../kit/), [`../PROVENANCE.md`](../PROVENANCE.md). |
| `kit/replay.py` | `193aa0baeb2b3b9c185cceffcaf0986c61159924d523798ab78ccceaaecd3236`, unmodified |
| `kit/updated.jsonl` | `3b41c6c7c9909a7e9ccf58b7da35174d20aaa33d37eb1296bccf9054e2c6644f`, unmodified, 26 exchanges |
| Pre-release tags | `dms-pre-8.1.1-alpha.0.63` and `cs-pre-8.1.1-alpha.0.63`, both at `194ab081c907ecc234801f09fe0ac8b4acd9dc60` |
| Pre-release runs | API: [49439428317](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49439428317). Configuration Service: [49439403196](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49439403196). Both succeeded. |

## Images and store

| Item | Value |
| --- | --- |
| API image, from the registry | `edfialliance/ed-fi-api:8.1.1-alpha.0.63`, index `sha256:590f4a2958e1cee99d1154c2604c8c8448b10d0277cafd2c6d5f599d71e613cd`; linux/amd64 manifest `sha256:60c12beeee13f8c7d8b90048e53a81006ff9ac4ca27275a8b9bdf8fc9f8bc5f4`. Run 49439428317 pushed this index under `8.1.1-alpha.0.63` and `pre`. |
| Configuration Service image, from the registry | `edfialliance/ed-fi-api-configuration-service`, index `sha256:98a320f0798d05e1424f164fc364845bdda7cb0ab1f2937e897da1ca1b59b1d5`; linux/amd64 manifest `sha256:eda42e205f19fe0c8058f235d92d2451e21ec43034a482fe67e08f3fd7169e63`. Run 49439403196 classified the tag as `tagged-release=false`, so it pushed this index only under `pre`. That tag moves with later builds, so the image is identified by digest. |
| Image labels | `org.opencontainers.image.revision` is `194ab081c907ecc234801f09fe0ac8b4acd9dc60` on both. `org.opencontainers.image.version` is `dms-pre-8.1.1-alpha.0.63` on the API image and `cs-pre-8.1.1-alpha.0.63` on the Configuration Service image. |
| Running containers | `docker inspect` of `ed-fi-api` and `ed-fi-api-config-service` shows the two index digests above as both the configured image and the image ID |
| Reported versions | API Discovery `8.1.1`, `informationalVersion` `8.1.1-alpha.0.63`. Configuration Service `8.1.1`, `informationalVersion` `8.1.1-alpha.0.63`, build `8.1.1.63`. |
| PostgreSQL | `PostgreSQL 18.6 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit`, image `postgres:18.6-alpine@sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b` as pinned by the Compose file at the tag |
| ApiSchema packages | EdFi.DataStandard52, TPDM, Sample and Homograph ApiSchema, each `1.0.335`, the version the kit was recorded with. DMS confirmed after startup that the container's schema settings match the environment file. |
| Store | `edfi_datamanagementservice_e2e`, newly created by the tag's `provision-e2e-database.ps1`. Effective schema hash `fd0c20a48db4f695dcb40d9fa67bdfc6fb87a2ec8ac6cbaf3ded20fa038751f1`, 398 resource keys. That is the same hash as the [8.1.0 baseline](baseline-8.1.0.md). |
| Identity and credential | Self-contained identity. Data store 1, vendor 1 (namespace prefix `uri://ed-fi.org`), application 1 with claim set `E2E-NoFurtherAuthRequiredClaimSet`, which is the kit's setup. |
| Base URL | `DMS_DATA_URL=http://localhost:8080/api/data/ed-fi`, under the E2E environment's `PATH_BASE=api`, matching Discovery's `dataManagementApi` |

How the stack was started: the tag's E2E environment came from a detached worktree at `194ab081c`. On this
branch, everything outside `reference/` is identical to that commit. As in the baseline, a copy of the tag's
`setup-local-dms.ps1` ran with only its `-r` rebuild switch removed. `DMS_DOCKER_IMAGE` and
`CONFIGURATION_SERVICE_DOCKER_IMAGE` were set to the two index digests, and both images were pulled by digest
beforehand.

## Replay

Run from `client-compatibility/` at 2026-12-15T15:23:43Z, with the digests printed before the run:

```text
$ sha256sum kit/replay.py kit/updated.jsonl
193aa0baeb2b3b9c185cceffcaf0986c61159924d523798ab78ccceaaecd3236 *kit/replay.py
3b41c6c7c9909a7e9ccf58b7da35174d20aaa33d37eb1296bccf9054e2c6644f *kit/updated.jsonl
$ python -I kit/replay.py kit/updated.jsonl
seed | POST /api/data/ed-fi/gradeLevelDescriptors | 201
seed | POST /api/data/ed-fi/educationOrganizationCategoryDescriptors | 201
seed | POST /api/data/ed-fi/addressTypeDescriptors | 201
seed | POST /api/data/ed-fi/stateAbbreviationDescriptors | 201
required name | POST /api/data/ed-fi/schools | 201
required name | GET /api/data/ed-fi/schools/48df5abf-6934-3d89-6346-78dca762f37c | 200
optional name | POST /api/data/ed-fi/schools | 201
optional name | GET /api/data/ed-fi/schools/48df5abf-6959-51d3-963f-cd92b901ec85 | 200
nested extension | POST /api/data/ed-fi/contacts | 201
nested extension | GET /api/data/ed-fi/contacts/48df5abf-695d-f387-4700-a6a6a6cffc3e | 200
known duplicate | POST /api/data/ed-fi/schools | 400
unknown duplicate | POST /api/data/ed-fi/schools | 400
resource Id | POST /api/data/ed-fi/schools | 201
resource Id | POST /api/data/ed-fi/schools | 201
resource Id | PUT /api/data/ed-fi/schools/48df5abf-6966-4b83-6719-33117f97735f | 400
resource Id | GET /api/data/ed-fi/schools/48df5abf-6966-4b83-6719-33117f97735f | 200
resource Id | PUT /api/data/ed-fi/schools/48df5abf-6966-4b83-6719-33117f97735f | 204
resource Id | GET /api/data/ed-fi/schools/48df5abf-6966-4b83-6719-33117f97735f | 200
resource Id | GET /api/data/ed-fi/schools/48df5abf-6969-906d-ed30-d5d7b2612ede | 200
descriptor Id | POST /api/data/ed-fi/schoolTypeDescriptors | 201
descriptor Id | POST /api/data/ed-fi/schoolTypeDescriptors | 201
descriptor Id | PUT /api/data/ed-fi/schoolTypeDescriptors/48df5abf-6975-af95-fbec-7e75b902bb4e | 400
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5abf-6975-af95-fbec-7e75b902bb4e | 200
descriptor Id | PUT /api/data/ed-fi/schoolTypeDescriptors/48df5abf-6975-af95-fbec-7e75b902bb4e | 204
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5abf-6975-af95-fbec-7e75b902bb4e | 200
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5abf-6976-c9db-3375-ba97b611f32d | 200
Verified 26 HTTP exchanges.
```

`replay.py` stops at the first difference in status or response body. Before comparing, it removes `_etag`,
`_lastModifiedDate` and `correlationId`, and it maps each recorded GUID to the one this run created. Every
status and body above therefore equals the kit's recording on the DMS-1732 branch build `cff20982d`.

## The two valid-GUID PUTs

In each case the PUT goes to the target record's URL, and its body sets `Id` to the GUID of a different,
existing record. `replay.py` replaces the recorded GUID with the comparison record's GUID from this run.
The URL decides which record changes; the `Id` in the body does not.

### School, field `nameOfInstitution`

Target `48df5abf-6966-4b83-6719-33117f97735f` (`schoolId` 1732036). Comparison record
`48df5abf-6969-906d-ed30-d5d7b2612ede` (`schoolId` 1732037).

| Kit line | Request | Status | Verified body |
| --- | --- | --- | --- |
| 17 | PUT `schools/<target>` with `"nameOfInstitution":"Updated target"` and `"Id":"<comparison GUID>"` | 204 | (none) |
| 18 | GET `schools/<target>` | 200 | `"nameOfInstitution":"Updated target"`, `"schoolId":1732036`, `id` = target |
| 19 | GET `schools/<comparison>` | 200 | `"nameOfInstitution":"Untouched"`, `"schoolId":1732037`, `id` = comparison |

### School type descriptor, field `shortDescription`

Target `48df5abf-6975-af95-fbec-7e75b902bb4e` (`codeValue` `DMS1732Target`). Comparison record
`48df5abf-6976-c9db-3375-ba97b611f32d` (`codeValue` `DMS1732Other`).

| Kit line | Request | Status | Verified body |
| --- | --- | --- | --- |
| 24 | PUT `schoolTypeDescriptors/<target>` with `"shortDescription":"Updated target"` and `"Id":"<comparison GUID>"` | 204 | (none) |
| 25 | GET `schoolTypeDescriptors/<target>` | 200 | `"shortDescription":"Updated target"`, `"codeValue":"DMS1732Target"`, `id` = target |
| 26 | GET `schoolTypeDescriptors/<comparison>` | 200 | `"shortDescription":"Untouched"`, `"codeValue":"DMS1732Other"`, `id` = comparison |

Before these PUTs, lines 15 and 22 sent `"Id":"bad"` to the same targets. Both returned 400 at `$.id`, and
the GETs on lines 16 and 23 still showed `"Original target"`.

### The four records, read after the replay

A direct read of each record at 2026-12-15T15:23:52Z, after the replay and on the same store. Output
unchanged; the token is not shown:

```text
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schools/48df5abf-6966-4b83-6719-33117f97735f'
{"educationOrganizationCategories":[{"educationOrganizationCategoryDescriptor":"uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"}],"gradeLevels":[{"gradeLevelDescriptor":"uri://ed-fi.org/GradeLevelDescriptor#Ninth grade"}],"nameOfInstitution":"Updated target","schoolId":1732036,"id":"48df5abf-6966-4b83-6719-33117f97735f","_etag":"10-fd0c20a4.j._.l.i","_lastModifiedDate":"2026-12-15T15:23:46Z"}
HTTP 200
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schools/48df5abf-6969-906d-ed30-d5d7b2612ede'
{"educationOrganizationCategories":[{"educationOrganizationCategoryDescriptor":"uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"}],"gradeLevels":[{"gradeLevelDescriptor":"uri://ed-fi.org/GradeLevelDescriptor#Ninth grade"}],"nameOfInstitution":"Untouched","schoolId":1732037,"id":"48df5abf-6969-906d-ed30-d5d7b2612ede","_etag":"9-fd0c20a4.j._.l.i","_lastModifiedDate":"2026-12-15T15:23:46Z"}
HTTP 200
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schoolTypeDescriptors/48df5abf-6975-af95-fbec-7e75b902bb4e'
{"namespace":"uri://ed-fi.org/SchoolTypeDescriptor","codeValue":"DMS1732Target","shortDescription":"Updated target","id":"48df5abf-6975-af95-fbec-7e75b902bb4e","_etag":"13-fd0c20a4.j._.n.i","_lastModifiedDate":"2026-12-15T15:23:46Z"}
HTTP 200
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schoolTypeDescriptors/48df5abf-6976-c9db-3375-ba97b611f32d'
{"namespace":"uri://ed-fi.org/SchoolTypeDescriptor","codeValue":"DMS1732Other","shortDescription":"Untouched","id":"48df5abf-6976-c9db-3375-ba97b611f32d","_etag":"12-fd0c20a4.j._.n.i","_lastModifiedDate":"2026-12-15T15:23:46Z"}
HTTP 200
```

## Still pending

- The same replay against the exact 8.1.1 release candidate. Its record replaces this one as the
  step 1.4 evidence.
- The added cases (step 1.5) and SQL Server (step 1.6).
