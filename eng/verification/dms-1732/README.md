# Ed-Fi API write property names — release examples

Resource and descriptor POST and PUT bodies accept schema property names in any letter case on the DMS-1732 build. GET returns the schema spelling, including inside collection items and extensions. This applies on every deployment. Property values keep their existing validation rules.

## Observed HTTP results

Each row uses the same input on both builds. The required-name and optional-name examples use separate school IDs and vary one property name apiece.

| Request | v8.1.0 | DMS-1732 build |
| --- | --- | --- |
| POST school 1732031 with required `GRADELEVELS` | 400 at `$.gradeLevels`, “gradeLevels is required.” | 201. GET returns `gradeLevels[0].gradeLevelDescriptor` = `uri://ed-fi.org/GradeLevelDescriptor#Ninth grade`. |
| POST school 1732032 with optional `"SHORTNAMEOFINSTITUTION":"North High"` and canonical `gradeLevels` | 201. GET returns the school name, categories and grade levels. The short name is absent. | 201. GET also returns `"shortNameOfInstitution":"North High"`. |
| POST a contact with `addresses[0]._EXT.SAMPLE.ONBUSROUTE` = `true` and a `SCHOOLDISTRICT` item | 201. GET returns the address at 12 Main St without the extension. | 201. GET returns `addresses[0]._ext.sample.onBusRoute` = `true` and `schoolDistricts[0].schoolDistrict` = `"North District"` inside the same extension. |
| POST a valid school with `"schoolId":1732034` followed by `"SchoolId":999` | 201. GET returns `"schoolId":1732034`. | 400 at `$.SchoolId`, the second spelling. |
| POST a valid school with unknown siblings `"extra":1,"EXTRA":2` | 201. GET omits both. | 400 at `$.EXTRA`. Both duplicate responses say “An item with the same key has already been added.” |
| PUT a school and a school type descriptor with `"Id":"bad"` | Both return 204. GET shows the submitted value `"Invalid ID write"` on each target. | Both return 400 at `$.id`, “id must be omitted, null, or a valid GUID string.” GET still shows `"Original target"` on each target. |
| PUT each target again, setting `Id` to a different existing record's GUID | Both return 204. GET shows `"Updated target"` on each URL target and `"Untouched"` on each comparison record. | Both return 204 with the same four GET results. The school field is `nameOfInstitution` and the descriptor field is `shortDescription`. |

## Tested builds and inputs

| Build from source | Git revision | Local API image ID | Recorded requests and responses |
| --- | --- | --- | --- |
| v8.1.0 release tag | `59937bba526a39526649b0071ceb3342ab359387` | `60cd3abf10da` | [8.1.0.jsonl](8.1.0.jsonl) |
| DMS-1732 branch | `cff20982dae1e34187417183acd3943bf9ca1f20` | `87cdd6b4b08c` | [updated.jsonl](updated.jsonl) |

Both runs used Release containers, self-contained identity, PostgreSQL 18.6, and the repository's DS 5.2 E2E environment. The Ed-Fi, Sample, TPDM and Homograph schema files matched byte for byte across builds (package version `1.0.335`). Each run issued the same 17 writes, starting with four descriptor POSTs for Ninth grade, School, Physical and TX. Every GET returned 200.

Each JSON line contains one HTTP exchange in execution order. Paths are relative to the Ed-Fi resource URL. This command prints the optional-name POST and the complete GET on each build.

```bash
jq 'select(.case == "optional name")' 8.1.0.jsonl updated.jsonl
```

## Replay against a release candidate

Use a fresh test data store with the schemas above and an application token with create, read and update access to the example resources and descriptors. The local run used the E2E claim set `E2E-NoFurtherAuthRequiredClaimSet` with namespace prefix `uri://ed-fi.org`. The replay creates synthetic records with fixed natural keys. Each create expects 201.

From this directory or the extracted Jira attachment, set `DMS_DATA_URL` to the Ed-Fi resource URL for that store and supply its data API access token. In Bash, run the following with Python 3.

```bash
export DMS_DATA_URL=http://localhost:8080/data/ed-fi
read -rs -p 'Data API access token: ' DMS_TOKEN && export DMS_TOKEN
echo
python3 replay.py updated.jsonl
```

For the v8.1.0 comparison, run `python3 replay.py 8.1.0.jsonl` against a separate fresh v8.1.0 store. The script prints each request and status, checks the response bodies, and exits on the first mismatch. It uses the new Location GUIDs for each run, including the comparison record's GUID in the PUT body. ETags, modification timestamps and correlation IDs vary between runs.
