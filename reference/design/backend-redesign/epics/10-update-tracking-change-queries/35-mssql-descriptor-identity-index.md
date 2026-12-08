---
jira: DMS-1359
jira_url: https://edfi.atlassian.net/browse/DMS-1359
---

# Story: Pin the SQL Server Descriptor /deletes Probes to the Lowered-URI Identity Index

## Description

DMS-1185 selected a SQL Server `(Discriminator, Namespace, CodeValue)` index because the descriptor identity probe then compared those columns one at a time, and the only index that could serve it led with `Discriminator`.
The storage-reduction epic (DMS-1404, DMS-1448, DMS-1455) removed `Discriminator` and moved every Change Query descriptor probe to `ResourceKeyId` plus the lowered whole URI, which is exactly the key of the existing unique index `UX_Descriptor_UriLowered_ResourceKeyId`.
The index this ticket originally named no longer exists in the design, and no new index is needed.
What remains is to pin the plan shape with a test and remove one key lookup at compatibility level 160.

## Evidence (2026-11-30)

SQL Server 2025, authoritative ds-5.2 DDL, spike-scale seed (100k live descriptors, 500k descriptor tombstones, 100k Grade tombstones), descriptor `/deletes` and Grade `/deletes` with `totalCount=true`, five `ChangeVersion` window shapes, compatibility levels 170 and 160.
Exploratory run on an emulated laptop, not the evidence protocol.

- Page statement: every `dms.Descriptor` access is an `Index Seek` on `UX_Descriptor_UriLowered_ResourceKeyId` with `UriLowered` and `ResourceKeyId` as seek keys and no residual predicate, in every window at both levels.
- At level 160 only, descriptor `/deletes` adds a key lookup on `PK_Descriptor` for recreated rows, because the anti-join tests `live.DocumentId`, which the index does not carry.
  Testing `DescriptorId` instead removes it (87 to 63 logical reads on the page, 2,265 to 1,602 on the count).
- Count statement: hash join over one scan of the index (about 1.6k to 3.4k logical reads), which is the right plan for 45k to 100k tombstones.
  A `(ResourceKeyId, UriLowered)` candidate cut those reads to 16 to 35, but regressed the full-window Grade count at level 170 from about 59 ms to about 230 ms (roughly 4x, above the 1.20 ceiling), so it is not adopted.
- The page-statement seek depends on the tombstone-to-live ratio (verified 2026-12-07): it holds when a type's tombstones outnumber its live descriptors, as in this seed.
  With few tombstones against many live descriptors, SQL Server estimates that nearly all of them were recreated and merge-joins a wide-window page over one scan of the same index at both levels; after the fix that plan still reads `dms.Descriptor` only through the index, with no key lookup.

## Acceptance Criteria

- No new `dms.Descriptor` index and no DDL, manifest, golden, or `RelationalMappingVersion` change.
  PostgreSQL behavior is unchanged.
- Add a SQL Server integration plan assertion for descriptor `/deletes` and Grade `/deletes` at compatibility levels 170 and 160.
  In the page statement, every `dms.Descriptor` access is an `Index Seek` on `UX_Descriptor_UriLowered_ResourceKeyId` with `UriLowered` and `ResourceKeyId` as seek keys, no residual predicate, and no key lookup.
  The `totalCount` statement reads `dms.Descriptor` only through that index.
- Make the descriptor `/deletes` anti-join test `DescriptorId` instead of `DocumentId`, so level 160 has no key lookup, with a regression test that fails without the change.
  The existing recreation regressions (case-only, component re-split, trailing space) keep passing on both providers.
- Update `35-mssql-descriptor-identity-index.md`, its `EPIC.md` entry, `22-spike-findings.md` (superseded note on the descriptor identity-lookup decision and its disposition row), and `change-queries.md` § "`*_RefKey` index ordering for `/deletes`" to record that the existing index serves both probes, that the count statement hash-joins over one scan, and why the type-leading candidate was not adopted.
