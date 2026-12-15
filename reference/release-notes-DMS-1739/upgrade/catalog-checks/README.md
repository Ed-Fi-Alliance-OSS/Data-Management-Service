# Catalog checks: test on disposable databases (step 2.3)

This folder tests the [catalog checks](../../../../docs/UPGRADE-8.1.1.md#catalog-checks) in the
8.1.1 runbook. On each engine, the checks must find no difference between two freshly provisioned
databases, and must name the difference in each of four databases that received one change. The same
checks run again on the upgraded databases during final-package qualification (step 2.5), against a
reference provisioned by the final SchemaTools.

## Result

On 2026-12-15, every check passed on both engines: 20 checks each, no failures.

| Case | Change | PostgreSQL | SQL Server |
| --- | --- | --- | --- |
| Reference baseline | None | Every index usable, every trigger enabled, no obsolete index | Same |
| Matching database | None | Identical output, digest `349c6a08…`; all three commands print nothing | Identical output, digest `7ca4872a…`; all three commands print nothing |
| Stale stamp trigger | The 8.1.0 body of one stamp trigger | First command names function `edfi.TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins()` | First command names trigger `edfi.StudentEducationOrganizationAssociationAddress.TR_StudentEducationOrganizationAssociationAddress_Stamp` |
| Disabled trigger | `TR_StudentSchoolAssociation_Stamp` disabled | First command names it as `enabled`; second as `disabled` | Same |
| Old index left in place | The first parent-first index of the 5.2 inventory created again | Third command names `IX_CommunityOrganizationAddressPeriod_ParentCollecti_6aa8425e21` | Third command names `IX_CommunityOrganizationAddressPeriod_ParentCollectionItemId_CommunityOrganization_DocumentId` |
| Unrelated operator index | `IX_Operator_Student_LastSurname` added | First and third commands print nothing; the second lists the index | Same |

The PostgreSQL stale case confirms why the checks include functions. Between 8.1.0 and this branch,
DMS-1723 changed 1,403 PostgreSQL stamp functions and no PostgreSQL trigger definition, so a stale
stamp trigger differs only in its function. On SQL Server, 578 trigger bodies changed.

Each case's output is in `results/<dialect>/<case>/`: `first.txt`, `second.txt` and `third.txt` hold
the output of the three comparison commands. `results/<dialect>/catalogs.txt` gives the line count and
SHA-256 of each sorted catalog output. The reference outputs held 3,307 index, 1,450 trigger and 1,452
function lines on PostgreSQL, and 3,308 index and 623 trigger lines on SQL Server.

## How it ran

[`run-catalog-checks.sh`](run-catalog-checks.sh) extracts both queries from the runbook text, so it
tests the runbook as written. It provisions one database at a time, applies the case's change, runs
the query with the runbook's `psql` or `sqlcmd` options, and drops the database. It then runs the
runbook's comparison commands and checks the expected output for each case.

| Input | Value |
| --- | --- |
| SchemaTools | Built from this branch at `bdf13e7b4` (`api-schema-tools.dll` SHA-256 `68ccd52f…`). `src/dms` has not changed since. |
| Schema set | `ds-5.2-tpdm-sample-homograph`: ApiSchema packages `1.0.335`, with the `ApiSchema.json` digests pinned in [`references.json`](../../../../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json). Effective schema hash `fd0c20a4…51f1` on every database |
| PostgreSQL | 18.6, image `postgres@sha256:9ba53c7d…085b` |
| SQL Server | 2025 RTM-CU11 17.0.5065.9, image `mssql/server@sha256:05644dad…d9d9`, data on tmpfs |
| Obsolete index names | The pilot inventory in `ReleaseData/Dms/Indexes/` |
| Comparison tools | GNU coreutils `sort` and `comm`, `grep` and `jq` 1.8.2 in Git Bash on Windows |

The stale bodies in [`fixtures/`](fixtures/) come from `ddl emit` of SchemaTools built at `v8.1.0`
(`59937bba5`) for the same schema set: the `edfi` `TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins`
function from `pgsql.sql` (SHA-256 `2199148a…`) and the `TR_StudentEducationOrganizationAssociationAddress_Stamp`
trigger batch from `mssql.sql` (SHA-256 `dd65af30…`).

To repeat the run, start disposable containers and set the variables listed in the script's header.

```bash
bash run-catalog-checks.sh "$WORK_DIR"
```

## Findings that shaped the runbook text

- `jq` on Windows writes CRLF line endings. With a `\r` in the obsolete-name patterns, `grep -F -f`
  matches nothing. The runbook removes carriage returns from every file before comparing.
- `sqlcmd -W` truncates long values at 256 characters. With `-y 0`, `sqlcmd` prints whole lines
  without headers or padding.
- On SQL Server, `CONCAT_WS` over catalog columns has no single collation. `ORDER BY` then fails with
  error 451, so each line takes an explicit `COLLATE Latin1_General_100_BIN2`.
- `pg_get_triggerdef` omits the trigger function's schema when that schema is on the search path
  (checked on PostgreSQL 18.6: `EXECUTE FUNCTION f()` with `search_path = s`, `s.f()` with
  `search_path = pg_catalog`). The query sets `search_path = pg_catalog`, so both databases render
  qualified names whatever the login's default search path is.
