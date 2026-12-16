# DMS-1732 kit and added cases on `dms-pre-8.1.1-alpha.0.63`, SQL Server (provisional)

**Provisional.** This run uses the `alpha.0.63` pre-release, not the 8.1.1 release candidate. Verification
against the exact candidate is still pending.

**Beyond the kit's recorded scope.** The DMS-1732 kit was recorded on PostgreSQL only. This record runs the
same unmodified kit, and the added cases, on SQL Server 2025 to cover "every deployment" and both database
engines.

Both ran against the published `alpha.0.63` images on one fresh SQL Server Data Standard 5.2 store on
2026-12-15:

| Run | Result |
| --- | --- |
| `kit/replay.py kit/updated.jsonl` | `Verified 26 HTTP exchanges.`, exit 0 |
| `additions/replay_additions.py additions/rc-additions.jsonl` | `Verified 21 HTTP exchanges.`, exit 0 |

No exchange differed from its expected status, body, item count or header, so there is no SQL
Server-specific mismatch to report.

## Inputs

| Item | Value |
| --- | --- |
| Kit | Jira attachment 41529, `DMS-1732-release-examples.zip`, SHA-256 `666902724fc21f75046b8e667d03e490b2cfd5345772bd1fe2bd2257c53aa8b0` ([provenance](../PROVENANCE.md)) |
| `kit/replay.py` | `193aa0baeb2b3b9c185cceffcaf0986c61159924d523798ab78ccceaaecd3236`, unmodified |
| `kit/updated.jsonl` | `3b41c6c7c9909a7e9ccf58b7da35174d20aaa33d37eb1296bccf9054e2c6644f`, unmodified, 26 exchanges |
| `additions/replay_additions.py` | `eb071e93016d79b18077325b263650d9a10d0e2cd9a75e26bfd6a73ed999b101`, the file at [`additions/replay_additions.py`](../additions/replay_additions.py) |
| `additions/rc-additions.jsonl` | `4cab545ad81c8b3d103690602b427e4ba61b80af294eb83de2fc7ee709c5bf71`, 21 exchanges |

## Images, engine and store

These are the same API and Configuration Service images as the provisional PostgreSQL records. The
[kit record](candidate-dms-pre-8.1.1-alpha.0.63-kit-pgsql.md) explains how each digest was identified.

| Item | Value |
| --- | --- |
| API image | `edfialliance/ed-fi-api:8.1.1-alpha.0.63`, index `sha256:590f4a2958e1cee99d1154c2604c8c8448b10d0277cafd2c6d5f599d71e613cd` |
| Configuration Service image | `edfialliance/ed-fi-api-configuration-service`, index `sha256:98a320f0798d05e1424f164fc364845bdda7cb0ab1f2937e897da1ca1b59b1d5`, from the `cs-pre-8.1.1-alpha.0.63` run, published only as `pre` |
| Source | Both images were built from `194ab081c907ecc234801f09fe0ac8b4acd9dc60` |
| SQL Server image | `mcr.microsoft.com/mssql/server@sha256:05644dad1266ca3d445d1e8f6d2ebb9a6a03df9a39376e0f7b48917356dca9d9`, set through `MSSQL_IMAGE`. It is the local `2025-latest` image and the SQL Server image pinned in the upgrade utility's `references.json`. In the registry, `2025-latest` now resolves to a different index (`sha256:8b39805405ae65bd6342cc9e848ee8fe33f7af819b85899654610c368ebfb901`), so the image was pinned by digest. |
| Running containers | `docker inspect` of `ed-fi-api`, `ed-fi-api-config-service` and `dms-mssql` shows the three digests above as both the configured image and the image ID |
| Engine build | `Microsoft SQL Server 2025 (RTM-CU11) (KB5129223) - 17.0.5065.9 (X64)`, Enterprise Developer Edition (64-bit) on Linux (Ubuntu 24.04.5 LTS) |
| Databases | `edfi_datamanagementservice` (Configuration Service), `edfi_datamanagementservice_e2e` (the store) and `edfi_datamanagementservice_e2e_snapshot`, each at compatibility level 170 with collation `SQL_Latin1_General_CP1_CI_AS` |
| Datastore settings | `DMS_DATASTORE=mssql` and `CONFIGURATION_SERVICE_DATASTORE=mssql`, from the tag's `.env.mssql` overlay on `.env.e2e` |
| Reported versions | API Discovery and Configuration Service both `8.1.1`, `informationalVersion` `8.1.1-alpha.0.63` (Configuration Service build `8.1.1.63`) |
| ApiSchema packages | EdFi.DataStandard52, TPDM, Sample and Homograph ApiSchema, each `1.0.335` |
| Store | `edfi_datamanagementservice_e2e`, newly created by the tag's `provision-e2e-database.ps1` with the `mssql` dialect. Effective schema hash `fd0c20a48db4f695dcb40d9fa67bdfc6fb87a2ec8ac6cbaf3ded20fa038751f1`, 398 resource keys. |
| Started | The tag's E2E setup with `-DatabaseEngine mssql`, from a detached worktree, with only the `-r` rebuild switch removed and the three images set by digest. No container or `dms-local` volume existed beforehand. |

## Credentials

The same setup as the PostgreSQL records:

- **Resource:** vendor 1 (namespace prefix `uri://ed-fi.org`), application 1, claim set `E2E-NoFurtherAuthRequiredClaimSet`, data store 1.
- **Projection:** claim set 21 `DMS1739-EdOrgProjectionReader`. Its export showed exactly one enabled grant, `Read` on `http://ed-fi.org/identity/claims/services/educationOrganizationProjection`. After a DMS claim-set reload, application 2 was created with no data stores and no education organizations.

Both tokens came from Discovery's `oauth` URL, `http://localhost:8080/api/oauth/token`.

## Kit replay

Run from `client-compatibility/` at 2026-12-15T16:15:22Z on the fresh store, with
`DMS_DATA_URL=http://localhost:8080/api/data/ed-fi`:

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
required name | GET /api/data/ed-fi/schools/48df5ac6-a089-bc81-2a07-1d8cd4930d87 | 200
optional name | POST /api/data/ed-fi/schools | 201
optional name | GET /api/data/ed-fi/schools/48df5ac6-a0fe-a63b-a77e-867f2cff334a | 200
nested extension | POST /api/data/ed-fi/contacts | 201
nested extension | GET /api/data/ed-fi/contacts/48df5ac6-a103-0526-a00a-361103e2e035 | 200
known duplicate | POST /api/data/ed-fi/schools | 400
unknown duplicate | POST /api/data/ed-fi/schools | 400
resource Id | POST /api/data/ed-fi/schools | 201
resource Id | POST /api/data/ed-fi/schools | 201
resource Id | PUT /api/data/ed-fi/schools/48df5ac6-a120-ef30-1a58-c59398692322 | 400
resource Id | GET /api/data/ed-fi/schools/48df5ac6-a120-ef30-1a58-c59398692322 | 200
resource Id | PUT /api/data/ed-fi/schools/48df5ac6-a120-ef30-1a58-c59398692322 | 204
resource Id | GET /api/data/ed-fi/schools/48df5ac6-a120-ef30-1a58-c59398692322 | 200
resource Id | GET /api/data/ed-fi/schools/48df5ac6-a123-995c-39ce-d58986804b9f | 200
descriptor Id | POST /api/data/ed-fi/schoolTypeDescriptors | 201
descriptor Id | POST /api/data/ed-fi/schoolTypeDescriptors | 201
descriptor Id | PUT /api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13b-491b-1aed-58b7b52a3e22 | 400
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13b-491b-1aed-58b7b52a3e22 | 200
descriptor Id | PUT /api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13b-491b-1aed-58b7b52a3e22 | 204
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13b-491b-1aed-58b7b52a3e22 | 200
descriptor Id | GET /api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13e-1ac8-292d-7cba9ee9551d | 200
Verified 26 HTTP exchanges.
```

`replay.py` stops at the first difference in status or response body. Before comparing, it removes `_etag`,
`_lastModifiedDate` and `correlationId`, and it maps recorded GUIDs to new ones. Every status and body above
equals the kit's PostgreSQL recording on the DMS-1732 branch build.

### The two valid-GUID PUTs

Each PUT goes to the target record's URL with `Id` set to the GUID of a different, existing record. The
URL decides which record changes.

**School, field `nameOfInstitution`.** Target `48df5ac6-a120-ef30-1a58-c59398692322` (`schoolId` 1732036); comparison record `48df5ac6-a123-995c-39ce-d58986804b9f`
(`schoolId` 1732037).

| Kit line | Request | Status | Verified body |
| --- | --- | --- | --- |
| 17 | PUT `schools/<target>` with `"nameOfInstitution":"Updated target"` and `"Id":"<comparison GUID>"` | 204 | (none) |
| 18 | GET `schools/<target>` | 200 | `"nameOfInstitution":"Updated target"`, `"schoolId":1732036`, `id` = target |
| 19 | GET `schools/<comparison>` | 200 | `"nameOfInstitution":"Untouched"`, `"schoolId":1732037`, `id` = comparison |

**School type descriptor, field `shortDescription`.** Target `48df5ac6-a13b-491b-1aed-58b7b52a3e22` (`codeValue` `DMS1732Target`);
comparison record `48df5ac6-a13e-1ac8-292d-7cba9ee9551d` (`codeValue` `DMS1732Other`).

| Kit line | Request | Status | Verified body |
| --- | --- | --- | --- |
| 24 | PUT `schoolTypeDescriptors/<target>` with `"shortDescription":"Updated target"` and `"Id":"<comparison GUID>"` | 204 | (none) |
| 25 | GET `schoolTypeDescriptors/<target>` | 200 | `"shortDescription":"Updated target"`, `"codeValue":"DMS1732Target"`, `id` = target |
| 26 | GET `schoolTypeDescriptors/<comparison>` | 200 | `"shortDescription":"Untouched"`, `"codeValue":"DMS1732Other"`, `id` = comparison |

Before these PUTs, lines 15 and 22 sent `"Id":"bad"` to the same targets and returned 400 at `$.id`, and
the GETs on lines 16 and 23 still showed `"Original target"`.

The four records, read directly at 2026-12-15T16:16:19Z, after both runs and on the same store. Output unchanged;
the token is not shown:

```text
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schools/48df5ac6-a120-ef30-1a58-c59398692322'
{"educationOrganizationCategories":[{"educationOrganizationCategoryDescriptor":"uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"}],"gradeLevels":[{"gradeLevelDescriptor":"uri://ed-fi.org/GradeLevelDescriptor#Ninth grade"}],"nameOfInstitution":"Updated target","schoolId":1732036,"id":"48df5ac6-a120-ef30-1a58-c59398692322","_etag":"10-fd0c20a4.j._.l.i","_lastModifiedDate":"2026-12-15T16:15:26Z"}
HTTP 200
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schools/48df5ac6-a123-995c-39ce-d58986804b9f'
{"educationOrganizationCategories":[{"educationOrganizationCategoryDescriptor":"uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"}],"gradeLevels":[{"gradeLevelDescriptor":"uri://ed-fi.org/GradeLevelDescriptor#Ninth grade"}],"nameOfInstitution":"Untouched","schoolId":1732037,"id":"48df5ac6-a123-995c-39ce-d58986804b9f","_etag":"9-fd0c20a4.j._.l.i","_lastModifiedDate":"2026-12-15T16:15:26Z"}
HTTP 200
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13b-491b-1aed-58b7b52a3e22'
{"namespace":"uri://ed-fi.org/SchoolTypeDescriptor","codeValue":"DMS1732Target","shortDescription":"Updated target","id":"48df5ac6-a13b-491b-1aed-58b7b52a3e22","_etag":"13-fd0c20a4.j._.n.i","_lastModifiedDate":"2026-12-15T16:15:26Z"}
HTTP 200
$ curl -sS -H "Authorization: Bearer $DMS_TOKEN" -w '\nHTTP %{http_code}\n' 'http://localhost:8080/api/data/ed-fi/schoolTypeDescriptors/48df5ac6-a13e-1ac8-292d-7cba9ee9551d'
{"namespace":"uri://ed-fi.org/SchoolTypeDescriptor","codeValue":"DMS1732Other","shortDescription":"Untouched","id":"48df5ac6-a13e-1ac8-292d-7cba9ee9551d","_etag":"12-fd0c20a4.j._.n.i","_lastModifiedDate":"2026-12-15T16:15:26Z"}
HTTP 200
```

## Added cases

Run from `client-compatibility/` at 2026-12-15T16:15:35Z on the same store, after the kit, with
`DMS_DATA_URL=http://localhost:8080/api/data/ed-fi`, `DMS_DISCOVERY_URL=http://localhost:8080/api/` and
`DMS_PROJECTION_DATA_STORE_ID=1`. The kit's records use other resources and natural keys, so they do not
overlap with these cases.

```text
$ python -I -B additions/replay_additions.py additions/rc-additions.jsonl
replay_additions.py sha256 eb071e93016d79b18077325b263650d9a10d0e2cd9a75e26bfd6a73ed999b101
rc-additions.jsonl sha256 4cab545ad81c8b3d103690602b427e4ba61b80af294eb83de2fc7ee709c5bf71
A1 | POST http://localhost:8080/api/data/ed-fi/schools | resource | 400
A2a | POST http://localhost:8080/api/data/ed-fi/schools | resource | 400
A2b | POST http://localhost:8080/api/data/ed-fi/contacts | resource | 400
A3 seed 1 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 2 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 3 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 4 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 seed 5 | POST http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors | resource | 201
A3 | GET http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors?limit=1&LIMIT=5 | resource | 200
A4 | GET http://localhost:8080/api/data/ed-fi/academicSubjectDescriptors?LIMIT=5&limit=1 | resource | 200
A5 | GET http://localhost:8080/api/data/ed-fi/academicWeeks?Foo=1&bar=2&FOO=3 | resource | 200
A6 | GET http://localhost:8080/api/data/ed-fi/academicWeeks?BEginDate=2024-05-15&BeginDate=2024-05-16&beginDATE=bad | resource | 400
D | GET http://localhost:8080/api/ | none | 200
A7 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=abc&limit=0&cursor=%21%21&LIMIT=1 | unknown | 401
A8 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=abc&limit=0&cursor=%21%21&LIMIT=1 | resource | 403
A9 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=abc&limit=0&cursor=%21%21&LIMIT=1 | projection | 400
A10 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=1&DATASTOREID=1 | projection | 400
A11 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=1&limit=1&LiMiT=1 | projection | 400
A12 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=1&cursor=x&CURSOR=x | projection | 400
A13 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=1&contractVersion=educationOrganizationProjection.v1&ContractVersion=educationOrganizationProjection.v1 | projection | 400
A14 | GET http://localhost:8080/api/management/education-organizations?dataStoreId=1&dms1739=1&DMS1739=2 | projection | 200
Verified 21 HTTP exchanges.
```

Every line met its expectation in the [case table](../additions/README.md#cases), with the same results as
on [PostgreSQL](candidate-dms-pre-8.1.1-alpha.0.63-additions-pgsql.md):

- A1–A2: each duplicate name returned 400 at the second spelling.
- A3 returned 5 items and A4 returned 1.
- A5 carried exactly one `X-EdFi-Warning: Ignored query parameters: Foo, bar`.
- A6 reported `The value 'bad' is not valid for beginDATE.` under `$.beginDate`.
- Case D accepted the projection URL on the `DMS_DISCOVERY_URL` origin.
- A7–A9 returned 401, 403 and 400 for one malformed query; A9's only error was
  `Limit must not be supplied more than once.`
- A10–A13 each returned a 400 naming only the repeated parameter. A14 returned 200 with no `X-EdFi-Warning`.

## Still pending

- The same runs against the exact 8.1.1 release candidate. Their record replaces this one as the step 1.6
  evidence.
