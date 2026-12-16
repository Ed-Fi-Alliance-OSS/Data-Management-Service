# PostgreSQL section of the 8.1.1 changelog: statement trace (step 3.2)

This record traces each statement in "PostgreSQL performance work in 8.0 and 8.1" in
`docs/changelog/8.1.1.md` to its source. A source is one of:

- a row of [postgresql-tuning-coverage.md](postgresql-tuning-coverage.md), the step 3.1 record;
- a file and line at the candidate base `194ab081c`, the commit this branch starts from. The DMS-1739
  changes touch no file under `src/` or `eng/`, and the merge of `main` that brought in DMS-1726
  changed only one cited file, `docs/RELATIONAL-BACKEND.md` (see the provisioning lock row);
- an external reference, named in the row.

Setting values were read at `194ab081c` with `git grep`. They must be read again at the release
candidate commit before the "verified" pass.

## Changes to the SQL that DMS runs

| Statement | Source |
| --- | --- |
| DMS-1265: caches token validation and claim sets in process, caches encoded JSON property names, and reuses a request's parsed body within that request, on both engines | 3.1, DMS-1265 row, Engines. **The ticket attribution is inferred:** `443aea86d` names no ticket and 3.1 attributes it by date and contents. In `443aea86d`, `CanonicalJsonSerializer.cs` adds the `EncodedPropertyNameCache` of `JsonEncodedText`, and `ParseBodyMiddleware.cs` takes the frontend's parsed body instead of parsing again. At `194ab081c` the cache is at `CanonicalJsonSerializer.cs:33`; `ParseBodyMiddleware.cs:94` stores the body parsed once in `requestInfo.ParsedBody` for the rest of the request (DMS-1732 replaced the frontend hand-off with `BodyStream`) |
| Single-document fast path on PostgreSQL since 8.0 and on SQL Server since 8.1 (DMS-1399) | 3.1, DMS-1265 row. At `194ab081c` both `PgsqlPlanDialect.cs:26` and `MssqlPlanDialect.cs:26` return `SupportsSingleDocumentHydration => true` |
| `ValidatedTokenCacheMaxEntries` default `1024`, "most successful validations each DMS process caches", `0` disables | `JwtAuthenticationOptions.cs:60-63` at `194ab081c`. The XML comment reads "Maximum number of successful JWT validations to cache in process. Set to 0 to disable caching." |
| `ValidatedTokenCacheEntryMaxLifetimeSeconds` default `300`, documented in the JwtAuthentication parameters | `JwtAuthenticationOptions.cs:68`; `docs/CONFIGURATION.md:1940` at `194ab081c` |
| DMS-1269: the generated SQL groups reference lookups by source table, `CROSS JOIN LATERAL` / `CROSS APPLY`; the planner decides the scan count; no setting | 3.1, DMS-1269 row. The grouping is a property of the generated SQL; the physical scan count is the query planner's, so the changelog does not claim one scan per table |
| DMS-1329: authorization views without `DISTINCT`, both engines; no setting | 3.1, DMS-1329 row |
| DMS-1331: relationship-authorization paging anchored on root-row columns, both engines; no setting | 3.1, DMS-1331 row |
| DMS-1332: fewer write-path round trips, both engines; `COMMIT` still separate on both; no setting | 3.1, DMS-1332 row, which states that `COMMIT` still takes a separate round trip on both providers |
| DMS-1251: descriptor paging index present; two indexes absent; only newly provisioned databases | 3.1, DMS-1251 row. At `194ab081c`, `IX_Descriptor_ResourceKeyId_DocumentId` appears in 36 DDL fixture files, the two dropped names in none |
| `dms.ReferentialIdentity` removal is in the 8.1.0 breaking changes | 3.1, DMS-1251 row (`docs/changelog/8.1.0.md:624-627`) |
| DMS-1298: `ContentVersion` ordering for bounded and max-only windows; switch default `false` | 3.1, DMS-1298 row; `appsettings.json:25` and `docs/CONFIGURATION.md:212` at `194ab081c` |
| DMS-1299: `PermitLimit` `20000`, `Window` `10`, `QueueLimit` `0` | 3.1, DMS-1299 row. At `194ab081c` the values are at `appsettings.json:129-131`; the lines moved since `v8.1.0`, the values did not |
| DMS-1268: foreign keys no longer cascade; documented in the 8.1.0 breaking changes | 3.1, DMS-1268 row |

## PostgreSQL settings

| Statement | Source |
| --- | --- |
| `NoResetOnClose` `true`, set in code, overwrites the connection string | 3.1, settings table; `NpgsqlDataSourceLifetime.cs:48` at `194ab081c` |
| `AutoPrepareMinUsages` `3`, `MaxAutoPrepare` `256`, set in code | 3.1, settings table; `NpgsqlDataSourceLifetime.cs:57-58` at `194ab081c` |
| `ApplicationName` `EdFi.DMS` when the connection string sets none | 3.1, settings table; `NpgsqlDataSourceLifetime.cs:51-54` at `194ab081c` |
| DMS pool size is the Npgsql default, `100`; DMS does not set it | 3.1, DMS connection pools row. Npgsql `8.0.4` (`src/Directory.Packages.props:75`), whose `Maximum Pool Size` default is 100 ([Npgsql connection string parameters](https://www.npgsql.org/doc/connection-string-parameters.html)) |
| Configuration Service main pool, Npgsql default `100`, operator's connection string | 3.1, Configuration Service connection pool row |
| Application-lock pool of up to `20` connections, separate, fixed in code | 3.1, application-lock row. At `194ab081c`: `IApplicationLockManager.cs:58` (`MaxPoolSize = 20`); `PostgresqlApplicationLockManager.cs:72-78` builds a connection string with its own `ApplicationName` and `MaxPoolSize`, so Npgsql keeps it as a separate pool |
| `max_connections` typically `100`; Compose does not set it; set at server start | 3.1, `max_connections` row |
| `max_locks_per_transaction` `256` in Compose, default `64`, set at server start | 3.1, `max_locks_per_transaction` row; `eng/docker-compose/postgresql.compose.yml:13` at `194ab081c`. Server start only: [PostgreSQL 18: lock management](https://www.postgresql.org/docs/18/runtime-config-locks.html) |
| Memory and autovacuum settings not set by Compose; no recommended values | 3.1, server memory row |
| The values DMS sets are listed in CACHING-STRATEGY | 3.1, settings table. At `194ab081c` they are at `docs/CACHING-STRATEGY.md:344-347`, still under the earlier file location (line 328) |
| Connection capacity: one pool per distinct connection string per DMS process; a derivative adds a pool when its string is distinct from those in use by that API process | 3.1, DMS connection pools row, which states that a snapshot or read replica adds a pool when its connection string is distinct from the strings already in use by that API process |
| Raise `max_connections` or lower `Max Pool Size` | 3.1, `max_connections` and DMS connection pools rows (Considerations for API Hosts) |
| `ddl provision` runs in one transaction; error `53200` with the default lock budget; Compose raises it for this reason | 3.1, `max_locks_per_transaction` row; `docs/RELATIONAL-BACKEND.md:804` and the Compose comment at `postgresql.compose.yml:10-12`, at `194ab081c`. After the merge of `main`, the DMS-1726 section above it moves that text to line 862 |

## PostgreSQL changes in 8.1.1

These are not 3.1 rows. 3.1 covers what shipped by 8.1.

| Statement | Source |
| --- | --- |
| DMS-1722: root-leading nested collection indexes, already in Improvements | `583a09b9c`, ancestor of `194ab081c`; the existing Improvements entry |
| DMS-1723: a write normally allocates one `ContentVersion` per document per transaction; the main entry lists the exceptions | `0717e6c45`, ancestor of `194ab081c`; the existing Improvements entry, which says "normally" and lists the cases that allocate more than one |
| DMS-1694: PostgreSQL GET-many hydration carries page ids without a temporary table, bound as one array parameter or carried in a transaction-local setting; no setting | `dd6b325c7`, ancestor of `194ab081c`, commit message part "Carry the PostgreSQL page keyset without a temp table". `v8.1.0` `PgsqlPlanDialect.cs:120` emits `CREATE TEMP TABLE`; `194ab081c` `PgsqlPlanDialect.cs` does not. `HydrationBatchBuilder.cs:45-48` at `194ab081c` describes both engines |
| DMS-1694: SQL Server still uses a temporary table for the page ids | `HydrationBatchBuilder.cs:45` ("SQL Server materializes the keyset into a temp table") and `MssqlPlanDialect.cs:129` (`#page` DDL) at `194ab081c`. The commit also changes SQL Server code (`MssqlPlanDialect.cs`, 43 lines, and the `MssqlJsonPageKeyset` relation), so the changelog does not call SQL Server unchanged |
| DMS-1694: a regression test serves a resource GET-many with `totalCount=true` from a read-only PostgreSQL replica | `Given_Postgresql_DerivativeRouting_With_A_ReadOnly_Replica.It_serves_get_many_with_a_total_count_from_the_read_only_replica` (`src/dms/tests/EdFi.DataManagementService.Tests.Integration/Tests/Postgresql/Given_Postgresql_DerivativeRouting_With_A_ReadOnly_Replica.cs:140`), added by `dd6b325c7`. Its request is `GET /data/ed-fi/students?totalCount=true`. Whether `v8.1.0` failed this request was not run; the commit records the failure on `4bbc657a9`, which is not in `v8.1.0`, so the changelog states only the 8.1.1 behavior |

## Not in the section

- Throughput figures. They wait for the performance report step.
- The API Publisher cookbook's tested `max_connections` value. The section links the page without
  quoting it.
- The stale file location in `CACHING-STRATEGY.md`. Fixing that document is outside step 3.2.
