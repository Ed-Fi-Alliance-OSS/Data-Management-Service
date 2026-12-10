# Populated release rehearsal

Run this qualification on one disposable CMS and primary pair for each provider and approved schema set. Start with the stopped 8.1.0 services, populated databases and private evidence from the fixture. Keep the original application credentials, encryption keys, URLs and selected datastore registration for the target hosts. [Prepare the source pair](README.md) · [Final pilot results and package](../../../../../../docs/UPGRADE-8.1.1-PILOT.md)

## Preliminary results, 8 December 2026

The source pair used Ed-Fi API and CMS 8.1.0 (`59937bba5`). The target hosts came from EdFi.Api 8.1.1-alpha.0.47 (`e7a126599`) and EdFi.Api.ConfigurationService 8.1.1-alpha.0.43 (`5d6481323`). Both target packages, the target SchemaTools package and DLL, schema payloads and engine images matched the SHA-256 pins. The preliminary DMS inventory at commit `1889b8cfcfde91673550acaa8308f72e2574af15` lists the historical package and image digests, Data Standard and extension versions, and schema identities. [Preliminary DMS build and schema inventory](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/blob/1889b8cfcfde91673550acaa8308f72e2574af15/src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json) · [CMS build and provider inventory](../../../EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/inventory.json)

Upgrade811 was published from `1889b8cfcfde91673550acaa8308f72e2574af15` with SDK 10.0.102 and executed with .NET 10.0.2. Its DLL SHA-256 was `9914b38d499fa385bee68090de33068fb56939e6c329aaa6c30488055b983a68`. The published PostgreSQL and SQL Server provider DLL hashes were `b7af2fc410d5342a6be7b4d1c15d24bc2e9a2400c2c3b456b9e8a1a1974b54e2` and `c3550f75983a25d624ae9870a6332e191bbb4ecd097cb0ae702988092624b04b`, respectively.

| ApiSchema 1.0.335 combination | PostgreSQL 18.6 | SQL Server 17.0.5065.9 |
| --- | --- | --- |
| `ds-5.2` | Passed after CMS journal interruption | Passed after primary session interruption |
| `ds-5.2-tpdm` | Passed | Passed |
| `ds-5.2-sample` | Passed | Passed |
| `ds-5.2-tpdm-sample-homograph` | Passed | Passed |
| `ds-6.1` | Passed | Passed |
| `ds-6.1-sample-homograph` | Passed | Passed |

All twelve CMS databases gained the five pinned scripts, ending at 45 journal entries on PostgreSQL and 43 on SQL Server. The six PostgreSQL primaries retained jsonb with zero DMS upgrade writes. The six SQL Server primaries converted to native JSON with a trusted object check and the v2 marker. Each second apply reported only target databases. Every migrated pair matched its fresh release catalogs.

All 72 source cache rows retained their DocumentIds, UUIDs, versions, JSON values and exact ETag bytes in the offline comparison. The source observations also matched for resource references and timestamps, CMS registrations, applications, clients, datastore assignments, connection settings and school years, including the gap and custom current year. On every restarted pair the original client retrieved the same delete and key change in the saved window. It then created and read one new class period in a later window. Both test hosts were stopped after all checks on their pair.

On the PostgreSQL core 5.2 pair the first 0039 was durably journaled at entry 41. With the lock released, dry-run recognized the four remaining CMS scripts. On the SQL Server core 5.2 pair the CMS completed before the conversion session was interrupted. Dry-run identified the target CMS and pending v1 primary. Both interrupted pairs passed the source data comparison before retry and the same target checks as the other ten pairs.

## Run the published upgrade offline

From the repository root, set `PILOT_OUTPUT` to the directory extracted from the verified pilot archive, `CONFIG` to the private fixture JSON and `EVIDENCE` to the source observations. Create `SETTINGS` in the utility's format with the CMS and this one primary. Export their named connection variables in the private test shell. Keep CMS, DMS, projector and other writers stopped through the catalog and data comparisons. [Utility settings example](../../../EdFi.DmsConfigurationService.Upgrade811/settings.example.json)

```sh
test_project=src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration
fixture="$test_project/Fixtures/populated/fixture.py"
UPGRADE_DLL="$PILOT_OUTPUT/EdFi.DmsConfigurationService.Upgrade811.dll"

python "$fixture" verify-source "$CONFIG" "$EVIDENCE"
dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
python "$fixture" verify-source "$CONFIG" "$EVIDENCE"
dotnet "$UPGRADE_DLL" apply --settings "$SETTINGS"
python "$fixture" capture-upgraded "$CONFIG" "$EVIDENCE" --reference-config "$REF_CONFIG"
dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
dotnet "$UPGRADE_DLL" apply --settings "$SETTINGS"
python "$fixture" compare-upgraded "$CONFIG" "$EVIDENCE" --reference-config "$REF_CONFIG"
```

Require exit zero for each command. The dry-run reports pending CMS scripts, pending DMS-1722 indexes, the 12 missing Ed-Fi school years (2038–2040 and 2042–2050), and on SQL Server the pending v1-to-native cache conversion. The first apply verifies each pending database at target. `capture-upgraded` confirms that all original rows, IDs, UUIDs, versions, timestamps, descriptions, flags, CMS registrations and original cache rows (semantic JSON equality and byte-for-byte ETag equality) are preserved, that exactly the 12 missing school years and matching documents were added as non-current with descriptions matching the independently seeded DMS-1633 target, and that `dms.DocumentProjectionWork` holds exactly those 12 new documents. The second dry-run and second apply report only target classifications, and `compare-upgraded` confirms the relational rows, projection queue entries and cached JSON text/ETags are identical to the post-first-apply snapshot.

## Compare fresh target catalogs

Deploy the **target package's CMS deployer** on an empty disposable CMS for each provider. Provision a separate empty DMS database for each provider and set with the target SchemaTools DLL and pinned schema file digests. The same fresh CMS can serve all sets for its provider. Register each fresh reference primary on the fresh CMS and run the DMS-1633 `Invoke-SchoolYearTypeRestPrecondition` bootstrap over the target API to seed 1991–2050 school years on the reference primary while leaving its document cache disabled and empty. [CMS reference deployment](../../../EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/README.md) · [SchemaTools reference provisioning](../../../EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/README.md)

Set `UPGRADE811_FRESH_SETTINGS` to an upgrade settings file with this fresh pair and its own connection variable names. Set `UPGRADE811_MIGRATED_SETTINGS` to the populated pair's settings. Export the connection variables for both settings files. Run the explicit case once per matrix entry and require one passed test.

```sh
export UPGRADE811_MIGRATED_SETTINGS="$SETTINGS"
export UPGRADE811_FRESH_SETTINGS="$FRESH_SETTINGS"
dotnet test "$test_project" -c Release --filter \
  'FullyQualifiedName=EdFi.DmsConfigurationService.Upgrade811.Tests.Integration.Given_a_populated_rehearsal_and_its_fresh_target.It_matches_the_fresh_target_catalogs'
```

The check verifies that the fresh and migrated CMS and primary connections resolve to four distinct physical databases with distinct `dms.DataStoreIdentity` fingerprints, allowing the reference CMS registration required for API seeding. It verifies the journal and affected CMS objects against the pinned reference on both databases, including each SQL Server database's collation. The DMS comparison uses the target SchemaTools manifest, logical seed data, shipped index keys and includes, index and trigger state, and release-specific cache checks. [Catalog comparison](../../DmsTargetComparison.cs)

## Restart and replay

Start the pinned target CMS and Ed-Fi API on the same upgraded pair. Use each target package's defaults with the original database identities, public URLs, CMS authority, encryption keys, claims, schema workspace and cache target. The fixture uses CMS self-contained identity and Hybrid claims. It runs the target CMS with `AppSettings:DeployDatabaseOnStartup=false`, `AppSettings:EnableDataStoreManagement=false` and `JobSettings:WorkerEnabled=false` because these test hosts use neither managed provisioning nor the job worker. The Ed-Fi API hosts the projector.

```sh
python "$fixture" verify-target-api "$CONFIG" "$EVIDENCE"
```

This phase obtains a new token for the original application, waits for `/health/document-cache` to resolve the saved `physicalSourceFingerprint` and report `tracking`, `caughtUp` and an empty projection queue, and confirms that all canonical documents—including the 12 newly added school years—have projected into `dms.DocumentCache` at their canonical versions. It replays the saved bounded delete and key change and compares the full resource responses, references and timestamps. It reads the newly added `2050` `SchoolYearType` through the authenticated API, creates a `Session` referencing the fixture school, `TermDescriptor` and `schoolYearTypeReference.schoolYear = 2050` (HTTP 201), and reads the `Session` back by UUID to verify the reference. It then creates a distinct class period referencing the original school, reads it by the returned UUID and checks that it appears in a new bounded change-version window. Stop the two test hosts after verification. [Change Query scenarios](../../../../../dms/tests/EdFi.DataManagementService.Tests.E2E/Features/ChangeQueries/TrackedChangeEndpoints.feature)

## Rehearse interrupted apply

Use these checks on populated disposable pairs after the initial dry-run. Keep the services stopped until recovery, comparison and target-only apply have finished.

- **PostgreSQL, CMS script boundary.** In a separate transaction on the fixture CMS, run `LOCK TABLE dmscs."ResourceClaim" IN SHARE MODE`. Keep that transaction open while the published apply runs. The lock allows preflight reads and the first 0039 script, then blocks the projection-claim insert. Allow the deployer command to time out. Require a nonzero exit and the CMS stop diagnostic, then roll back the lock holder. Query `public."dmscs_SchemaVersions"` and verify that exactly the name-key 0039 has joined the source journal. Run `verify-rollback` to confirm the primary is untouched. The next whole-selection dry-run must list the four remaining CMS scripts and the primary's pending index and school-year work.
- **SQL Server, primary conversion.** On the fixture primary, open a transaction and run `SELECT COUNT_BIG(*) FROM dms.DocumentCache WITH (TABLOCK, HOLDLOCK)`. Keep this session open and record its `@@SPID`. Run the published apply. In the fixture's `sys.dm_exec_requests`, identify the conversion request in that database blocked by the recorded session ID, checking its SQL text for the `#OriginalCache` copy. From a separate admin session, end that single conversion session with `KILL <verified_session_id>`. Require a nonzero exit, completed CMS and a primary stop before commit. Roll back the lock holder. The next whole-selection dry-run must classify the CMS at target and the v1 primary pending.
- **Both engines, combined primary rollback after school-year inserts.** On a populated 6.1 fixture, use a database DDL trigger to reject creation of the penultimate index in the packaged `targetOnly` list (which executes inside the primary transaction after the 12 school-year inserts and, on SQL Server, after the cache conversion). Have the trigger confirm all 13 extension-range school years and 12 projection-work rows are present inside the transaction before raising the error. Run the published apply and require the stop diagnostic to name that index. Remove the test trigger. From a separate connection, run `verify-rollback` and verify that the 12 new documents, 12 new school-year rows and 12 projection-work entries rolled back completely alongside the source indexes and original cache rows (including the legacy SQL Server `nvarchar` column). Dry-run over both databases must find a target CMS and all the original primary work pending. [DDL interruption test](../../DmsPrimaryUpgradeTests.cs)

After verifying rollback, run the published apply, `capture-upgraded`, target-only dry-run and second apply, `compare-upgraded`, fresh catalog comparison, and `verify-target-api` as above. Record the observed boundary, retry and resulting data for the build being qualified.
