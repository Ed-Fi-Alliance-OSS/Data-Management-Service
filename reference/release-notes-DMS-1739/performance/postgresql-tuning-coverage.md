# PostgreSQL tuning: what shipped by 8.1 and what the 8.1 documents covered (step 3.1)

This record checks the PostgreSQL tuning work listed in the spec's finding F13, as of 2026-12-15.
For each ticket it gives:

- the merge commit, and whether that commit is in `v8.1.0` (`59937bba5`);
- which database engines the change affects;
- what changed for an operator;
- where, if anywhere, the 8.1 documents described it.

A second table lists the PostgreSQL connection and server settings that apply at `v8.1.0`. For
each it gives the file that sets the value and whether an operator can change it.

## Sources and method

| Source | Revision read |
| --- | --- |
| Repository documents | `docs/` and `README.md` at the `v8.1.0` tag. `v8.0.0` (`d911abb4c`) has no `docs/changelog/` folder. |
| GitHub Releases | `v8.0.0` (published 2026-07-14) and `v8.1.0` (published 2026-11-05) bodies |
| Public release notes | `odsApi_versioned_docs/version-8/whats-new/release-notes.md` in `Ed-Fi-Alliance-OSS/ed-fi-alliance-oss.github.io` at `2ff18e8b8` (2026-11-06) |
| Public API Publisher pages | `docs/reference/6-api-publisher/Considerations-for-API-Hosts.md` and `cookbook/4-publish-ods-api-to-ed-fi-api-v8.md` at `cd4932d7d` (2026-10-26, before the 8.1 release) |
| Jira | Summary, status, fix version and parent of each ticket |

- **Commits.** Found with `git log --grep "DMS-<n>" main`. Each was checked with
  `git merge-base --is-ancestor <commit> v8.1.0`, and with the same command against `v8.0.0`.
- **Engines.** Decided from three sources:
  - the dialect fixtures the commit changed (`expected/pgsql` and `expected/mssql`);
  - the engine test projects it changed;
  - the commit message.
- **Documented.** A cell says a change is documented only when the linked text names the change.
  A "not documented" cell records the search that found nothing. Each search ran with
  `git grep -i -E` over `docs/` and `README.md` at `v8.1.0`.

## Tickets

All nine tickets are Done in Jira. DMS-1265 has fix version Ed-Fi API v8.0. The other eight have
fix version Ed-Fi API v8.1, under epic DMS-848 "Performance Testing and Tuning". The public 8.1
release notes list that epic as "DMS-848 - Performance testing and tuning", next to
"DMS-1350 - SQL Server performance testing and tuning". That epic line is the only public mention
of the five tickets marked "Not documented" below.

| Ticket | Merge commit | In `v8.1.0` | Engines | Change for an operator | 8.1 documents |
| --- | --- | --- | --- | --- | --- |
| DMS-1265 PostgreSQL hot-path tuning (8.0) | `443aea86d` "PostgreSQL 4x Performance Improvement (#1093)", 2026-07-07. **Attributed by inference:** the commit names no ticket. It merged on the day the ticket was resolved, and its contents match each item in the ticket description. | Yes, also in `v8.0.0` | **Mixed.** The in-process caches in Core and the frontend apply to both engines: token validation, claim sets, JSON serialization and request bodies. At `v8.0.0` the single-document hydration fast path ran on PostgreSQL only (`MssqlPlanDialect.SupportsSingleDocumentHydration => false`). SQL Server got it in 8.1 through DMS-1399 (`277239ee1`). | Two new settings: `JwtAuthentication:ValidatedTokenCacheMaxEntries`, default `1024`, and `JwtAuthentication:ValidatedTokenCacheEntryMaxLifetimeSeconds`, default `300` (`JwtAuthenticationOptions.cs:63,68`). An operator can change both. | **Partly.** The lifetime setting is in `docs/CONFIGURATION.md:1576` and `docs/IDENTITY-MANAGEMENT.md:118`, as a token setting rather than as tuning (added by DMS-1517, `368b6cd7b`). `ValidatedTokenCacheMaxEntries` is not documented: a search for `ValidatedTokenCache` in `docs/` finds only the lifetime setting. The `v8.0.0` release body says only "Introduced PostgreSQL and SQL Server relational backends". The public 8.0 notes list the epic "DMS-1027 - Runtime plan compilation and caching", not this change. |
| DMS-1269 GET-many hydration cost | `2f2ac320a`, 2026-08-07 | Yes | **Both.** It scans each reference source table once, using `CROSS JOIN LATERAL (VALUES …)` on PostgreSQL and `CROSS APPLY (VALUES …)` on SQL Server. | None. It changes the generated read SQL and adds no setting. | **Not documented.** A search for `hydrat` matched only creation-time text (`RELATIONAL-BACKEND.md:665`). A search for `LATERAL\|CROSS APPLY\|reference lookup\|reference-UUID` matched only unrelated text. |
| DMS-1298 change-query page ordering | `b67432fd4`, 2026-08-07 | Yes | **Both.** The DDL fixtures for both dialects changed, adding a descriptor change-version page-selection index. | A rollback switch, `AppSettings:UseLegacyDocumentIdOrderingForChangeQueries`, default `false` (frontend `appsettings.json:25`; Compose `USE_LEGACY_DOCUMENT_ID_ORDERING_FOR_CHANGE_QUERIES`). An operator can change it. The new index exists only in databases provisioned with the new DDL. | **Documented:** the switch is in `docs/CONFIGURATION.md:209`, `docs/DOCKER.md:40` and `docs/CURSOR-PAGING.md:16`. The public notes carry the bug line "DMS-1298 - Change query paging was slow on large resources when the change version window was wide". It is not in the 8.1.0 changelog: a search for `ordering\|UseLegacy` found nothing. |
| DMS-1329 `DISTINCT` removed from authorization views | `6075d0f29`, 2026-08-12 | Yes | **Both.** The golden tests for both dialects were updated, with integration tests on both engines. | None. It changes the generated authorization views and adds no setting. | **Not documented.** A search for `DISTINCT` matched only the unrelated word "distinct". A search of the changelog for `authorization view` matched only the descriptor join note at line 582. |
| DMS-1331 relationship-authorization paging anchored on root-row columns | `e2cfd30af`, 2026-08-19 | Yes | **Both.** It has row-set equivalence tests on PostgreSQL and SQL Server. | None. It changes the generated SQL and adds no setting. | **Not documented.** A search for `self-join\|self join` found nothing. |
| DMS-1332 write-path statements batched into one round trip | `b4a3f47d7`, 2026-08-05 | Yes | **Both.** It changed 11 PostgreSQL and 13 SQL Server test files. | None. Each write takes fewer database round trips, and no setting was added. | **Not documented.** A search for `round trip\|round-trip\|batched? (write\|statement)`, and for `write path\|single round\|batch`, matched only unrelated text. |
| DMS-1251 `dms.Document` and `dms.ReferentialIdentity` storage | `94898981e`, 2026-07-24 | Yes | **Both.** It changed 19 DDL fixtures for each dialect. | It drops `IX_Document_ResourceKeyId_DocumentId`, `IX_ReferentialIdentity_DocumentId` and `IX_Descriptor_Uri_Discriminator`, and adds `IX_Descriptor_ResourceKeyId_DocumentId`. Only newly provisioned databases have the change. | **Not documented by name.** A search for the four index names found nothing. The `v8.1.0` release highlight "Reduced database storage" is general. The storage entries in the 8.1.0 changelog (lines 573–646) come from DMS-1403 (`fc428a7c4`), DMS-1404 (`1bf968f3c`) and DMS-1643 (`4d0e65ef1`), according to `git blame` at `v8.1.0`, not from DMS-1251. |
| DMS-1268 delete-time foreign-key fan-out | `d38f56828`, 2026-10-07 | Yes | **Both.** The foreign keys use `ON DELETE RESTRICT` on PostgreSQL and `ON DELETE NO ACTION` on SQL Server. | The foreign keys from root tables and `dms.Descriptor` to `dms.Document` no longer cascade. A direct `DELETE FROM dms.Document` now fails while the root row exists. Only newly provisioned databases have the new keys. | **Documented** as a breaking change in `docs/changelog/8.1.0.md:613–622`. It is not described as performance work, and the entry names no ticket. |
| DMS-1299 default rate limit and bulk loads | `71065b4d8`, 2026-08-03 | Yes | **Engine-independent.** It is the HTTP rate limiter. | The default became `RateLimit:PermitLimit` `20000`, `Window` `10`, `QueueLimit` `0` (frontend `appsettings.json:122–124`; `eng/docker-compose/.env.example:198–200`). An operator can change it. | **Documented** in `docs/CONFIGURATION.md:1183` and `docs/OPERATIONS.md`. The public notes carry the bug line "DMS-1299 - Default rate limit caused `429` errors during bulk and seed loads" and a "Rate Limiting" section that gives the default and the setting to raise. It is not in the 8.1.0 changelog: a search for `rate limit\|PermitLimit` matched only token-endpoint text. |

## PostgreSQL connection and server settings at `v8.1.0`

**Fixed by the application** means code sets the value and an operator cannot change it.
**Application default** means the application supplies a value that an operator can override.
**Server setting** means it belongs to the PostgreSQL server, which the operator runs.

| Setting | Value at `v8.1.0` | Set in | Kind | 8.1 documents |
| --- | --- | --- | --- | --- |
| `NoResetOnClose` on every DMS data source | `true` | `src/dms/backend/EdFi.DataManagementService.Backend.Postgresql/NpgsqlDataSourceLifetime.cs:48` | **Fixed by the application.** DMS overwrites any value in the connection string. | `docs/CACHING-STRATEGY.md:285`. That document names the earlier location, `NpgsqlDataSourceCache.cs`, where the code lived at `v8.0.0`; DMS-1367 (`0bd0392cb`) moved it. |
| `AutoPrepareMinUsages`, `MaxAutoPrepare` on every DMS data source | `3`, `256` | `NpgsqlDataSourceLifetime.cs:57–58` | **Fixed by the application** | `docs/CACHING-STRATEGY.md:287–288`, with the same stale location |
| `ApplicationName` on DMS data sources | `EdFi.DMS` when the connection string sets none | `NpgsqlDataSourceLifetime.cs:51–54` | **Application default** | `docs/CACHING-STRATEGY.md:286` |
| DMS connection pool size | The Npgsql default. DMS does not set it, and keeps one pool per connection string (data store) in each instance. | The operator's connection string | **Operator setting** | The public API Publisher page "Considerations for API Hosts" says that Ed-Fi API v8 keeps a pool per data store and can exhaust `max_connections`. It advises raising `max_connections` or reducing the API's pool size. |
| Configuration Service connection pool size | The Npgsql default, `Max Pool Size` 100 | The operator's connection string | **Operator setting** | `docs/CONFIGURATION.md:1558–1563` (connection capacity note) |
| Configuration Service application-lock pool | `MaxPoolSize` 20, a separate pool | `src/config/backend/EdFi.DmsConfigurationService.Backend/IApplicationLockManager.cs:58`, used at `PostgresqlApplicationLockManager.cs:78` | **Fixed by the application** | Not documented: a search for `MaxPoolSize\|Max Pool Size` in `docs/` matched only the connection capacity note. |
| `max_connections` | PostgreSQL's default, 100. The shipped `postgresql.compose.yml` does not set it. The investigation overlay `local-postgresql-headroom.yml` sets 200 and is not a default. | The PostgreSQL server | **Server setting** | `docs/CONFIGURATION.md:1558–1563`. The public API Publisher pages advise raising it and report that 300 was enough for two data stores in testing (`Considerations-for-API-Hosts.md`; cookbook step 2). |
| `max_locks_per_transaction` | `256` in the shipped Compose PostgreSQL service, against a server default of 64 | `eng/docker-compose/postgresql.compose.yml:13`, present since `b29c3a903` (2026-06-04) and in `v8.0.0` as `eng/docker-compose/postgresql.yml` | **Server setting.** The Compose comment says schema provisioning runs as one large transaction that can exhaust the default, failing with error 53200. | **Not documented for operators.** A search of `docs/` for `max_locks_per_transaction\|53200` found nothing. The only other mentions are `eng/performance/dms-1556/README.md:55` and a design epic. |
| Server memory and maintenance settings (`shared_buffers`, `work_mem`, `effective_cache_size`, autovacuum) | Not set by the shipped Compose files | The PostgreSQL server | **Server setting** | Not documented. A search of `docs/` for all four found nothing. A GitHub code search of the public site's `version-8` folder found no file with `shared_buffers`, `autovacuum`, `Max Pool Size`, `max_locks_per_transaction` or `AutoPrepareMinUsages`. `max_connections` appears only in the API Publisher pages, outside that folder. |

## Corrections to the spec's findings

- **F13.** DMS-1265 has no ticket-keyed commit. This record attributes `443aea86d` to it by
  inference. All eight 8.1 tickets are in `v8.1.0` and not in `v8.0.0`. Seven of them affect both
  engines, and DMS-1299 is engine-independent. The DMS-1265 fast path was PostgreSQL-only until
  DMS-1399 extended it to SQL Server in 8.1.
- **F14, Npgsql settings.** F14 says no document mentions them. In fact `docs/CACHING-STRATEGY.md`
  lists all three values at `v8.1.0`, under a stale file location.
- **F14, the 8.1.0 changelog.** F14 says it mentions none of the F13 tickets. It does describe
  DMS-1268's foreign-key change, without the ticket number. DMS-1298 and DMS-1299 are documented
  in `CONFIGURATION.md`, `DOCKER.md` and `OPERATIONS.md`, though not in the changelog.
- **F14, public documents.** The `version-8` folder has no tuning page, which is confirmed. But the
  API Publisher pages outside it have given `max_connections` guidance for Ed-Fi API v8 hosts since
  2026-10-26.

## What remains undocumented

This list is the input to step 3.2:

- **Generated SQL changes:**
  - DMS-1269: GET-many hydration;
  - DMS-1329: `DISTINCT` removed from authorization views;
  - DMS-1331: anchored authorization paging;
  - DMS-1332: write round trips;
  - DMS-1251: the dropped and added indexes;
  - DMS-1265: hot-path caching and the fast path.
- **Settings:**
  - `JwtAuthentication:ValidatedTokenCacheMaxEntries`;
  - `max_locks_per_transaction`, which the shipped Compose file raises for provisioning;
  - the Configuration Service's fixed application-lock pool.
- **Partly covered:** the Npgsql settings DMS fixes, which appear only in a caching document with
  a stale location; and connection capacity, which is covered for the Configuration Service and,
  publicly, for API Publisher hosts.
