# Added cases on `dms-pre-8.1.1-alpha.0.63`, PostgreSQL (provisional)

**Provisional.** This run uses the `alpha.0.63` pre-release, not the 8.1.1 release candidate. The replay
against the exact candidate is still pending.

All 21 exchanges in [`rc-additions.jsonl`](../additions/rc-additions.jsonl) (A1–A14 and their setup
requests) ran with the current [`replay_additions.py`](../additions/replay_additions.py). They ran against
the published `alpha.0.63` images on one fresh PostgreSQL store on 2026-12-15. Result:
`Verified 21 HTTP exchanges.`, exit 0.

## Inputs

| Item | Value |
| --- | --- |
| `additions/replay_additions.py` | `eb071e93016d79b18077325b263650d9a10d0e2cd9a75e26bfd6a73ed999b101`, the file at [`additions/replay_additions.py`](../additions/replay_additions.py) |
| `additions/rc-additions.jsonl` | `4cab545ad81c8b3d103690602b427e4ba61b80af294eb83de2fc7ee709c5bf71`, 21 exchanges |
| Expected results | The case table in [`additions/README.md`](../additions/README.md#cases) |

## Images and store

These are the same images as the [provisional kit replay](candidate-dms-pre-8.1.1-alpha.0.63-kit-pgsql.md),
whose record explains how each digest was identified.

| Item | Value |
| --- | --- |
| API image | `edfialliance/ed-fi-api:8.1.1-alpha.0.63`, index `sha256:590f4a2958e1cee99d1154c2604c8c8448b10d0277cafd2c6d5f599d71e613cd` |
| Configuration Service image | `edfialliance/ed-fi-api-configuration-service`, index `sha256:98a320f0798d05e1424f164fc364845bdda7cb0ab1f2937e897da1ca1b59b1d5`, from the `cs-pre-8.1.1-alpha.0.63` run, published only as `pre` |
| Source | Both images were built from `194ab081c907ecc234801f09fe0ac8b4acd9dc60`, the commit of both pre-release tags |
| Running containers | `docker inspect` of `ed-fi-api` and `ed-fi-api-config-service` shows the two index digests above as both the configured image and the image ID |
| Reported versions | API Discovery and Configuration Service both `8.1.1`, `informationalVersion` `8.1.1-alpha.0.63` (Configuration Service build `8.1.1.63`) |
| PostgreSQL | `PostgreSQL 18.6 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit`, image `postgres:18.6-alpine@sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b` |
| ApiSchema packages | EdFi.DataStandard52, TPDM, Sample and Homograph ApiSchema, each `1.0.335` |
| Store | `edfi_datamanagementservice_e2e`, a new volume and database for this run, provisioned by the tag's `provision-e2e-database.ps1`. Effective schema hash `fd0c20a48db4f695dcb40d9fa67bdfc6fb87a2ec8ac6cbaf3ded20fa038751f1`, 398 resource keys. |
| Started | As in the provisional kit replay: the tag's E2E setup, run from a detached worktree with only the `-r` rebuild switch removed and the two images set by digest |

## Credentials

Both were created on this store as [`additions/README.md`](../additions/README.md#store-and-credentials)
describes.

| Credential | Setup |
| --- | --- |
| Resource (`DMS_TOKEN`) | Vendor 1 (namespace prefix `uri://ed-fi.org`), application 1, claim set `E2E-NoFurtherAuthRequiredClaimSet`, data store 1 |
| Projection (`DMS_PROJECTION_TOKEN`) | Claim set 21 `DMS1739-EdOrgProjectionReader`, imported with `Read` only. Its export showed exactly one enabled grant, `http://ed-fi.org/identity/claims/services/educationOrganizationProjection#Read`. DMS claim sets were reloaded, then application 2 was created with no data stores and no education organizations. |
| Unknown | The script's fixed token, which no provider issued |

Both tokens came from the `oauth` URL in Discovery, `http://localhost:8080/api/oauth/token`.

## Run

Run from `client-compatibility/` at 2026-12-15T16:03:07Z with `DMS_DATA_URL=http://localhost:8080/api/data/ed-fi`,
`DMS_DISCOVERY_URL=http://localhost:8080/api/` and `DMS_PROJECTION_DATA_STORE_ID=1`:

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

The script stops at the first status, body, item count or header that differs from the transcript. Every
line above therefore met its expectation in the [case table](../additions/README.md#cases), including:

- A3 returned 5 items and A4 returned 1. The last `limit` value wins, as in the [8.1.0 baseline](baseline-8.1.0.md).
- A5 carried exactly one `X-EdFi-Warning: Ignored query parameters: Foo, bar`, where 8.1.0 sent `FOO, bar`.
- A6 reported `The value 'bad' is not valid for beginDATE.` under `$.beginDate`, where 8.1.0 named `BeginDate`.
- Case D accepted `http://localhost:8080/api/management/education-organizations` from Discovery. It has the
  same scheme, host and port as `DMS_DISCOVERY_URL`, which the script requires before it sends a projection
  credential.
- A7, A8 and A9 sent the same malformed query and returned 401, 403 and 400. Authentication and
  authorization answered before parameter validation, and A9's only error was
  `Limit must not be supplied more than once.`
- A10–A13 each returned the parameter-validation 400 naming only the repeated parameter. A14 returned 200
  with contract version `educationOrganizationProjection.v1` and no `X-EdFi-Warning`.

## Still pending

- The same run against the exact 8.1.1 release candidate. Its record replaces this one as the step 1.5
  evidence.
- SQL Server (step 1.6).
