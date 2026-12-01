# DMS-1722: Lead nested-collection support indexes with the root document id

## Summary

A nested collection table (a collection inside a collection) has one support index for its parent foreign
key, `(ParentCollectionItemId, <Root>_DocumentId)`. Hydration reads these tables with
`WHERE <Root>_DocumentId = @id`, which no index can seek, so every hydration scans each nested table. The
write path hydrates the current document before every PUT. Reorder that index so that the root document id
leads.

- **Engines:** PostgreSQL and SQL Server.
- **Kind of change:** generated DDL (index key order, and one added index on a few extension tables). No
  `RelationalMappingVersion` bump.
- **Evidence:** [DMS-1575 findings, defect B](stamp-trigger-findings.md#defect-b-nested-collection-index-order).
  At about 8,000 documents a write load went from 685 to 1,362 requests/s on SQL Server and from 1,500 to
  1,755 on PostgreSQL. At 200,000 documents the scans dominate everything: a GET by id takes 150-175 ms
  without the change and 1.2 ms with it, and a create or update 140-180 ms against about 3 ms, on both
  engines.

## Scope

**In scope**

- `DeriveIndexInventoryPass`: when a foreign key contains all of the table's root-scope locator columns and
  they are not already leading, its support index lists those columns first, then the key's other columns. The
  column set is unchanged.
- Every table that rule reaches: nested collection tables, and collection-aligned extension tables of the
  same shape. State the affected table count per fixture in the PR.
- Tables whose parent foreign key is covered by a unique constraint and so has no support index of its own.
  The rule adds one there, `(<Root>_DocumentId, BaseCollectionItemId)`, because hydration filters these
  tables by the root document id too. The authoritative fixtures have three such tables, all
  collection-aligned extension tables in the sample fixture: `sample.ContactExtensionAddress`,
  `sample.StudentEducationOrganizationAssociationExtensionAddress` and
  `sample.StudentEducationOrganizationAssociationExtensionStudentCharacteristic`.
- The index name, which follows the key order and therefore changes. Keep the naming convention.
- Regenerated golden DDL and relational-model manifests for every authoritative fixture set, both dialects.
- The design-document edits below.

**Out of scope**

- Any other index change, and the hydration SQL.

## Design documents to update

| Document | Section | Edit |
| --- | --- | --- |
| `ddl-generation.md` | FK index policy | Add the rule and its reason: hydration filters by the root document id alone. Say that the column set is unchanged |
| `data-model.md` | Child tables for collections | Show the nested-collection support index in its new key order |

## Acceptance criteria

1. For every table whose parent foreign key includes the root-scope locator columns after other columns, the
   derived support index key is the root-scope locator columns followed by the remaining key columns.
2. Every foreign key keeps an index over its full column set, and no index is dropped. Where the parent
   foreign key has a support index of its own, that index changes key order and name and the table keeps
   its number of indexes. Where a unique constraint covers the parent foreign key, the table gains one
   index. No other index is added.
3. On both engines, hydrating a document reads each affected table through an index seek on the root
   document id. The cost of that statement does not grow with the number of other documents in the table.
4. Deleting a parent collection row, directly or by cascade from its root, still uses an index on the child
   table and does not scan it.
5. Generated DDL and manifests for all authoritative fixtures are regenerated and match on both dialects.
6. Tables that are not affected produce byte-identical DDL.

## Test requirements

- **Unit** (`Backend.RelationalModel.Tests.Unit`): a nested collection, a second-level nested collection, a
  root-level collection (unchanged), a foreign key that does not contain the root-scope locator
  (unchanged), and a collection-aligned extension table whose parent foreign key is covered by a unique
  constraint (one index added).
- **Golden fixtures**: regenerated; the diff contains only reordered support indexes and the added indexes
  of criterion 2.
- **Integration** (`Backend.Postgresql.Tests.Integration`, `Backend.Mssql.Tests.Integration`): seed one
  document with nested rows and enough other documents to make a scan visible, hydrate the first, and assert
  the access path for each nested table: on PostgreSQL an index scan in `EXPLAIN`, on SQL Server a seek in the
  cached plan or logical reads that stay flat as the other documents grow. This test fails when the change
  is reverted. A second test deletes a parent collection row and asserts that the child table is not
  scanned. It passes with either key order, because the foreign key's probe uses both columns; it guards
  criterion 4.
- **API integration** (`Tests.Integration`, both engines): full suites pass.

## Implementation guidance (non-binding)

The spike's prototype added about 30 lines to `DeriveIndexInventoryPass`: a helper that moves
`table.IdentityMetadata.RootScopeLocatorColumns` to the front of the foreign key's columns when the key
contains all of them and they are not already leading. It ran no unit test.

Applied alone, with the fixtures regenerated, it changes index statements only: 35 tables in the DS 5.2
fixture and 38 with TPDM get a reordered index, and so do 41 in the sample fixture, where the three tables
named under Scope gain an index. The reordered columns are no longer a prefix of the unique constraint that
covered the foreign key, so the pass emits a new index for it.

## Release and deployment

- A database provisioned before this story stays correct. It keeps scanning until it is reprovisioned or its
  index is replaced, and startup validation does not detect it.
- Index creation in the generated DDL is guarded by index name, so re-running it against an existing database
  adds the renamed index and leaves the old one in place. Say so in the deployment notes, and give the
  statement that drops the old index.
- Rebuild the Minimal and Populated template packages on both engines and update consumer pins, as DMS-1401
  did. Share that rebuild and the fixture regeneration with DMS-1723 if both land in the same release.
- Add an entry to the changelog of the release this ships in.
