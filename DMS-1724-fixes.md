# Fix Plan: DMS-1724 — Review Feedback

**Source:** Peer review by Adam (Adam's round 2, at 332962485)
**Date:** 2026-12-09
**Valid findings:** 2

---

## Fix 1: Name both POST capture forms where the design docs still say "inline" only
**Finding:** [R1-F1] Three design-doc passages still describe the POST capture as the inline predicate only: rung 1 of the contingency ladder, the ordered-segments paragraph, and the flattening guide. On SQL Server, both write paths now emit the forced-order lookup source when the key holds a reference or a descriptor. `RelationalWriteFirstPhase.cs:939` serves both the composite path (`:318`) and the ordered-segments path (`:579`).
**Files:**
- `reference/design/backend-redesign/design-docs/natural-key-resolution.md:564-565` (rung 1)
- `reference/design/backend-redesign/design-docs/natural-key-resolution.md:531-532` and `:524` (ordered segments)
- `reference/design/backend-redesign/design-docs/flattening-reconstitution.md:242-243`

**What to change:**
1. Rung 1: replace "the inline-subselect capture predicate above" with the capture above in either form: the inline-subselect predicate, or the SQL Server form when the key holds a reference or a descriptor. Keep "zero schema change". Replace "uniform for all resources" with "no per-resource decision". The old phrase now reads as one SQL shape for every resource; the new one keeps the contrast with rung 2.
2. Ordered segments: replace "**the same inline-subselect capture predicate**, on SQL Server in the form above," with "**the same capture statement**,". Then delete the bullet "The ordered-segments path uses the same form." (`:524`): the paragraph now says that once.
3. Flattening: drop "inline" and link to the section, the way `transactions-and-concurrency.md:366-368` already does: "...with the own-natural-key capture predicate over the root natural-key columns (served by `UX_<R>_NK`), described in [natural-key-resolution.md](natural-key-resolution.md#post-upsert-detection), not through RI." Don't restate the contract there.

Leave the SQL Server form's description where it is, in § POST upsert detection, as the ticket's design-docs table (row 1) asks. `:526-529` needs no change once rung 1 names both forms. The sweep found no other design doc that names the inline form; the rest say "own-natural-key capture".
**Why:** The branch changed the SQL Server capture, so these passages are now wrong for SQL Server. Rung 1 also contradicts `:526-528`, which places the SQL Server form in rung 1.
**PR body (publish separately):** In the Docs bullet, add that rung 1 of the contingency ladder now names both forms, and that `flattening-reconstitution.md` no longer calls the capture inline and links to § POST upsert detection.

## Fix 2: Reword test comments that only make sense next to the ticket
**Finding:** [R2-F1] Four comments added by the branch cite "Criterion 7", "AC5", "the spike" and "main".
**What to change:**
- `src/dms/backend/EdFi.DataManagementService.Backend.Tests.Unit/NaturalKeyCapturePredicateBuilderTests.cs:566`: drop "Criterion 7: ". The rest of the summary already says what the test guards (one statement, one RCSI snapshot).
- `src/dms/backend/EdFi.DataManagementService.Backend.Mssql.Tests.Integration/MssqlNaturalKeyLookupDatabaseTests.cs:166`: replace "AC5 at database level:" with plain words: on a populated table the capture still finds the stored document, and the miss finds nothing.
- `src/dms/backend/EdFi.DataManagementService.Backend.Mssql.Tests.Integration/MssqlPostNaturalKeyCaptureConcurrencyTests.cs:71-72`: replace "criterion 7 is defined with it on, and the spike measured the capture with it on" with a reason that will last. DMS provisioning turns RCSI on for the SQL Server databases it creates (`docs/RELATIONAL-BACKEND.md:186-187`). The design doc states the capture's one-snapshot read under RCSI (`natural-key-resolution.md:520-523`).
- `MssqlPostNaturalKeyCaptureConcurrencyTests.cs:577`: replace "Observed on main and pinned." with the earlier statement's name, for example "The inline predicate selected A1 as well; the test pins the outcome." (Verified: this test was pinned in a34028048, when the capture still used the inline predicate.) Avoid "before this change": like "main", it loses its meaning once merged.
- Not flagged, same kind: `MssqlNaturalKeyLookupDatabaseTests.cs:767`, "both reads the old plan can choose", becomes "both reads SQL Server can choose for the inline predicate".

Leave the `DMS-1724 …` test-data values (`MssqlNaturalKeyLookupDatabaseTests.cs:38-41`, `:625`, `:900`). They are unique prefixes for seed data and cleanup, not comments.
**Why:** Comments must make sense without the Jira ticket open, and after "main" has moved on.
