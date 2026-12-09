# Populated 8.1.0 qualification fixture

Prepare one disposable, route-unqualified 8.1.0 CMS and primary pair for each provider and schema set. The preliminary matrix has twelve pairs. Both PostgreSQL 18 and SQL Server 2025 run each of the six sets below. Use the confirmed package combinations for the final pilot. [DMS schema sets and build digests](../../../EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/README.md) · [CMS baseline](../../../EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/README.md)

| Data Standard | `schemaSet` values |
| --- | --- |
| 5.2 | `ds-5.2`, `ds-5.2-tpdm`, `ds-5.2-sample`, `ds-5.2-tpdm-sample-homograph` |
| 6.1 | `ds-6.1`, `ds-6.1-sample-homograph` |

## Prepare a source pair

1. Use `EdFi.Api.ConfigurationService` 8.1.0 for a fresh CMS database. Provision a new primary with `EdFi.Api.SchemaTools` 8.1.0. Use the source hashes in the release inventory. Supply the selected core and extension `ApiSchema.json` files from package build 1.0.335 to `ddl provision --create-database`, with one `-s` per file, core first. Leave the primary empty for cache activation. The SQL Server projector needs RCSI enabled on the primary and nested triggers enabled on the instance. [SchemaTools provisioning](../../../../../dms/clis/EdFi.DataManagementService.SchemaTools/README.md)
2. Configure CMS self-contained identity and the `DmsConfigurationService` and `CMSReadOnlyAccess` clients. For the 8.1.0 `setup-openiddict.ps1` bootstrap, supply the disposable CMS database explicitly to every invocation. When using database parameters and an empty `-EnvironmentFile`, also pass `-ConnectionString ''` so PostgreSQL uses those parameters. Select the matching `ClaimsOptions:DataStandardVersion`. Initialize the signing key with `-InitDb`, start CMS with database deployment enabled, then run `-InsertData` for the full-access and read-only clients. Use Hybrid claims with the pinned E2E fragment `002-nofurtherauth-claims.json` in the claims directory. [Identity bootstrap](../../../../../../eng/docker-compose/setup-openiddict.ps1) · [Test claim set](../../../../tests/EdFi.DmsConfigurationService.Tests.E2E/TestData/Claims/Fragments/002-nofurtherauth-claims.json)
3. Register the primary with CMS, create the fixture vendor, then assign a new application to the datastore. Save the returned key and secret privately. Both the host and the cache admin must be able to reach the registered connection. The following PowerShell uses the 8.1.0 management module, a full-access CMS token, the disposable primary's ADO.NET connection string, and a provider value of `postgresql` or `mssql`. [CMS management helpers](../../../../../../eng/Dms-Management.psm1)

   ```powershell
   $store = Add-DataStore -CmsUrl $cmsUrl -AccessToken $token -Name 'Qualification primary' -DataStoreType Development -DatabaseEngine $provider -ConnectionString $primaryConnection
   $vendor = Add-Vendor -CmsUrl $cmsUrl -AccessToken $token -Company 'Qualification' -NamespacePrefixes 'uri://ed-fi.org'
   $client = Add-Application -CmsUrl $cmsUrl -AccessToken $token -VendorId $vendor -ApplicationName 'Upgrade qualification' -ClaimSetName 'E2E-NoFurtherAuthRequiredClaimSet' -EducationOrganizationIds @() -DataStoreIds @($store)
   ```

4. Start `EdFi.Api` 8.1.0 with the same schema packages used for provisioning, CMS read credentials and database encryption key. For an external workspace, run the source release’s `prepare-dms-schema.ps1 -EnvironmentFile <file> -SchemaToolPath <8.1.0-tool>` with the selected `SCHEMA_PACKAGES`. Set `AppSettings:ApiSchema:UseCustomPath` to true and point `AppSettings:ApiSchema:Path` at the directory containing `bootstrap-api-schema-manifest.json`. Use the same complete settings for `EdFi.Api.DocumentCacheAdmin` 8.1.0. The preliminary run used the published cache admin package with SHA-256 `b500a93f143106920edddc4dee856e5f94349a9532da85885f70661fe6a68612`. Set `DataManagement:DocumentCache:Targets` to the default-tenant registration and expose the hosted status endpoint to the authorized test client. Substitute the numeric ID returned by CMS in this settings fragment. [Cache activation and status](../../../../../../reference/document-cache-documentation/operations-runbook.md)

   ```json
   {
     "DataManagement": {
       "DocumentCache": {
         "Targets": [{ "TenantKey": "", "DataStoreId": 1 }],
         "Status": { "RequiredRole": "dms-client" }
       }
     }
   }
   ```

## Configure the fixture reader

Use Python 3 with `psycopg[binary]` for PostgreSQL and `pymssql` for SQL Server. The preliminary run used Python 3.12, psycopg 3.3.10, pymssql 2.4.7 and .NET 10. Keep the settings, credentials and evidence in an owner-only directory outside the checkout. Use a separate directory for each pair.

Create a private configuration file shaped like this example. The `api` value is the Ed-Fi API root. `settings` is the complete DMS settings file. The application key and secret come from step 3. The `cms` and `primary` entries are connection arguments for the selected Python driver. SQL readers need access to the release journal, identities, registration, document and cache tables.

```json
{
  "schemaSet": "ds-5.2-sample",
  "provider": "postgresql",
  "api": "http://127.0.0.1:8080",
  "storeId": 1,
  "key": "<application key>",
  "secret": "<application secret>",
  "cacheAdmin": "/private/tools/8.1.0/dms-document-cache.dll",
  "settings": "/private/pair/dms-settings.json",
  "cms": { "host": "localhost", "port": 5432, "dbname": "<cms>", "user": "<reader>", "password": "<password>" },
  "primary": { "host": "localhost", "port": 5432, "dbname": "<primary>", "user": "<reader>", "password": "<password>" }
}
```

For `"provider": "mssql"`, use `{"server":"localhost","port":"1433","database":"<name>","user":"<reader>","password":"<password>"}` for each connection. Keep the same public API base and original client for the later replay.

## Seed and capture

Run from this fixture directory. Set `CONFIG` to the private configuration file and `EVIDENCE` to a new directory path under the pair's private parent.

```sh
umask 077
python fixture.py seed "$CONFIG" "$EVIDENCE"
python fixture.py compare-api "$CONFIG" "$EVIDENCE"
```

`seed` verifies the 8.1.0 CMS journal and selected primary hash. It matches the hosted and CLI target fingerprints, activates the disabled empty cache with `activate-new-empty`, then writes through the API. It creates two descriptors, school years 2022 and 2041 with a gap and a custom current year, a school, and two related class periods. It saves the lower bound before renaming one period and deleting the other, and the upper bound after both writes. It requires exactly the known delete and key change in the same client's bounded window. [Change Query request semantics](../../../../../dms/tests/EdFi.DataManagementService.Tests.E2E/Features/ChangeQueries/TrackedChangeEndpoints.feature)

While the services are running, the fixture saves the resource responses, IDs, reference and change versions, timestamps, school years, CMS registrations, encrypted connection bytes, application/client identities and assignments. It waits for the selected projector to report tracking, an empty queue and caught-up status, then checks that the surviving period has its renamed value at the current version in the cache.

After both commands succeed, close writer admission, stop the DMS and CMS processes and other writers for this pair, and wait for their database work to finish. Keep the database engines running. Capture the stable cache and read it back **before running the upgrade**.

```sh
python fixture.py capture "$CONFIG" "$EVIDENCE"
python fixture.py verify-source "$CONFIG" "$EVIDENCE"
```

`cache.json` records the full DocumentId set, UUID, version, original JSON text and hex-encoded StreamEtag bytes. PostgreSQL supplies its stored jsonb value as text. SQL Server supplies its original nvarchar value. `verify-source` compares the exact stored text and bytes from a new connection. Each mismatch returns a nonzero exit. If seeding is interrupted, recreate the disposable source pair and use a fresh evidence directory.

During the later rehearsal, run `compare-db` while writers are still offline. It compares the same observations and ETag bytes and permits equivalent numeric and object representations in the converted JSON. After restarting the pinned target services on these databases, run `compare-api` with the original client before making new test writes. Retain the private source pair and evidence until that rehearsal is complete.
