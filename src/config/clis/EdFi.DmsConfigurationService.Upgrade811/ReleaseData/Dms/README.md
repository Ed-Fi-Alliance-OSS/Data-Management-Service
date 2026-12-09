# DMS reference databases for the 8.1.1 rehearsal

The embedded inventory approves six package combinations for DMS 8.1.0 to 8.1.1-alpha.0.47. The two published SchemaTools packages report the commits of the source and target tags respectively. The reference record pins those packages and DLLs, the EdFi.Api packages and images, the database images and builds, and the seven ApiSchema 1.0.335 packages and payloads. Confirm the pilot extension combinations and repeat these checks on the final builds before delivery. [Approved identities](inventory.json) · [Builds and database observations](references.json)

| Settings schemaSet | Data Standard | Extension projects |
| --- | --- | --- |
| `ds-5.2` | 5.2.0 | Core only |
| `ds-5.2-tpdm` | 5.2.0 | TPDM 1.1.0 |
| `ds-5.2-sample` | 5.2.0 | Sample 1.0.0 |
| `ds-5.2-tpdm-sample-homograph` | 5.2.0 | TPDM 1.1.0, Sample 1.0.0, Homograph 1.0.0 |
| `ds-6.1` | 6.1.0 | Core only |
| `ds-6.1-sample-homograph` | 6.1.0 | Sample 1.0.0, Homograph 1.0.0 |

The bootstrap and full overlays at each pinned commit supply the standard combinations. The 5.2 core and core-plus-Sample cases also cover the combinations represented by the authoritative fixtures. The 6.1 package catalog folds TPDM into core. Each set has its own effective hash and complete list of components. On both providers the source and target share that set's logical identity, resource keys, and relational mapping version `v3`.

## Catalog and seed comparison

PostgreSQL 18.6 retains the required `jsonb NOT NULL` cache and validated object check. Every set produced matching source and target provisioned catalogs, indexes, triggers and seed values. PostgreSQL requires zero DMS upgrade writes for these sets.

On SQL Server 2025 CU11, all six source DDLs changed by the same SQL lines as the authoritative 5.2 reference. The target adds a version and catalog guard. The physical delta replaces the built-in `nvarchar(max) NOT NULL` cache column and its trusted legacy object check with built-in `json NOT NULL` and the trusted `ISJSON(DocumentJson, OBJECT) = 1` check. It adds the `dms.MssqlPhysicalSchema` table with its clustered primary key, singleton check and row `(1, 'v2')`. The observed column types, check definitions and marker shape are in `cacheCatalogs`. All remaining shipped indexes and triggers matched.

Both providers seeded the expected EffectiveSchema singleton, complete SchemaComponent and ResourceKey rows, a single nonempty DataStoreIdentity UUID at ID 1, and DocumentCacheState `(1, 'Disabled', false)`. Each fresh database generates its own source UUID and AppliedAt timestamp. The marker is the only release-owned seed addition. The freshly provisioned cache and SchoolYearType tables were empty on both builds.

The release inventory selects SQL Server target `v2` because the pinned build ships DMS-1328. The CDC worker manifest embedded in the target SchemaTools distribution identifies the pinned worker image and records `mssqlNativeDocumentCache: false`. The test project's legacy inventory exercises selection of `v1` for a release that excludes DMS-1328. Database observations establish the installed shape. The release inventory determines the required shape.

## Reproducing the references

1. Fetch `EdFi.Api.SchemaTools`, `EdFi.Api` and the listed ApiSchema packages from the EdFi NuGet feed. Verify the SHA-256 of the downloaded bytes. Extract each SchemaTools version to a separate directory. Under `tools/net10.0/any`, verify the digest of `api-schema-tools.dll` and run `dotnet api-schema-tools.dll --version`. For the schema packages, hash `contentFiles/any/any/ApiSchema/ApiSchema.json` and use those extracted files as inputs. [EdFi package feed](https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json)
2. For each build and schema set, run the following commands with a directory for new output and two empty disposable databases. Set `schemas` to a Bash array containing the core input followed by the extensions listed in the reference record. Both connections must point to fresh reference databases. The rehearsal used one database per build, set and dialect, for 24 databases.

   ```bash
   tool=(dotnet "$SCHEMA_TOOLS_DLL")
   inputs=()
   for schema in "${schemas[@]}"; do inputs+=(-s "$schema"); done
   "${tool[@]}" hash "${schemas[@]}"
   "${tool[@]}" ddl emit "${inputs[@]}" -d both --ddl-manifest -o "$DDL_OUTPUT"
   "${tool[@]}" ddl provision "${inputs[@]}" -d pgsql -c "$FRESH_POSTGRES" --create-database
   "${tool[@]}" ddl provision "${inputs[@]}" -d mssql -c "$FRESH_SQLSERVER" --create-database
   ```

3. Compare the hash output and `effective-schema.manifest.json` against the database's singleton, schema components and every resource key. Match each `ddl.manifest.json` entry's `normalized_sql_sha256` and `statement_count` to the corresponding build and dialect. Diff the source and target SQL text, ignoring trailing blank lines. Investigate every difference beyond the listed release delta before approving a set.
4. For the provisioned catalog digests, use the **target** SchemaTools package's `PgsqlSchemaIntrospector.Introspect` or `MssqlSchemaIntrospector.Introspect` for both builds. Discover schemas as in the SchemaTools integration tests' `ProvisionTestHelper.DiscoverProvisionedSchemas*` methods. Encode the string returned by `ProvisionedSchemaManifestEmitter.Emit` as UTF-8 without a BOM and hash those bytes with SHA-256. Compare the manifests by object and compare their seed rows with the emitted effective manifest. [Provisioned catalog capture](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/tree/e7a1265994862c1aeae0b79e9dc92dca42987791/src/dms/clis/EdFi.DataManagementService.SchemaTools/Introspection)
5. Supplement the manifests with PostgreSQL `pg_get_indexdef`, key and total column counts, valid/ready/live flags, constraint definitions and validation, and non-internal trigger definitions and enabled state. On SQL Server compare each index's keys, direction, included columns, uniqueness, filter and disabled state, and each trigger's definition and disabled state. Include constraint-backed indexes. Compare the cache's built-in type, nullability and check definition/trust, marker columns, keys, singleton check and row, and the DataStoreIdentity and DocumentCacheState singletons.
6. Independently emit from the pinned `src/dms/backend/Fixtures/authoritative/{ds-5.2,ds-5.2-tpdm,sample}` input lists. The two SQL files and four manifests for each fixture match its checked-in expectations at each release tag after trimming trailing SQL blank lines. These fixtures use different schema input bytes from the NuGet packages. For example, the 5.2 fixture's effective hash starts with `41f3673d`, whereas the shipped 1.0.335 core hash starts with `a0d39468`. Use the packaged identities for datastore inspection.

## Pilot index definitions for 8.1.1-alpha.0.52

The two pilot sets select index inventories for both engines. The 5.2 set replaces 44 indexes and adds three. The 6.1 set replaces 63 indexes and adds three. Each entry describes a nonunique, unfiltered index on two ascending, non-nullable `bigint` keys, with no included columns or expressions. PostgreSQL uses B-tree indexes and SQL Server uses nonclustered rowstore indexes. The files retain the schema, table, provider-specific index name and keys in order. [Pilot definitions](Indexes/) · [SchemaTools builds and schema package digests](references.json)

For example, both sets reverse the keys on `edfi.CommunityOrganizationAddressPeriod` so that `CommunityOrganization_DocumentId` leads `ParentCollectionItemId`. Both add an index on `sample.ContactExtensionAddress` with keys `Contact_DocumentId` and `BaseCollectionItemId`. The preliminary alpha.0.47 rehearsal above predates these changes.

To reproduce the four inventory files, use the source and pilot builds from the reference record and the 1.0.335 inputs for each pilot schema set. Follow the emit, fresh provision and catalog capture steps above, using the pilot SchemaTools introspector on all eight fresh databases. Under `$REFERENCE_ROOT/<schemaSet>/source` and `$REFERENCE_ROOT/<schemaSet>/target`, place the emit output in `emit/` and the provisioned manifests in `pgsql.catalog.json` and `mssql.catalog.json`. From the repository root, run the following commands. The generator checks the manifest hash, catalog keys, column types and the entire corresponding CREATE INDEX statement in the emitted SQL.

```bash
cli=src/config/clis/EdFi.DmsConfigurationService.Upgrade811
index_output=$(mktemp -d)
python3 "$cli.Tests.Integration/Fixtures/derive_index_changes.py" "$REFERENCE_ROOT" "$index_output"
diff -ru "$cli/ReleaseData/Dms/Indexes" "$index_output"
```

The inspector reads only catalogs. PostgreSQL checks schema-wide relation names and dependencies on the obsolete indexes. SQL Server checks table-scoped index and statistics names. Before classifying a SQL Server source as pending, the inspector verifies database-wide dependency visibility. A stored module that references an affected table and names its obsolete index, or whose definition cannot be read, prevents removal. [SQL Server dependency catalog permissions](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-sql-expression-dependencies-transact-sql#permissions)

The `DmsIndexChanges` integration tests provision both releases independently and exercise source, target and incompatible states on each provider. [Index inspector tests](../../../EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/DmsIndexChangesTests.cs)
