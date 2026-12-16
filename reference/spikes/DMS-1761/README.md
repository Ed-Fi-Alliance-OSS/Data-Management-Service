---
jira: DMS-1761
---

# Testing profiled writes

**Recommendation: no-go on generated profile testing as a scheduled job.** The generator's
5,902 cases found only DMS-1752 and DMS-1754, which were already filed, and it cannot reach
DMS-1753. The [hand-written scenarios](#hand-written-coverage) found DMS-1775. Keep
[ProfileSpike](experiments/ProfileSpike/README.md) as an opt-in tool and add hand-written
regression scenarios with each profile fix. The historical replay was not run, because it would
measure a tool this recommendation does not schedule. The spike does not claim to have
exhausted profile defects.

ProfileSpike runs outside normal CI. It found HTTP 500 responses on both databases by combining
collection keys, profile filters and updates.

## What failed

Every HTTP 500 occurred when an update omitted a visible collection item while the write
profile hid a sibling. Store A, B and X, hide X and submit only B. The update should delete
A and its children, keep B as submitted and preserve X unchanged.

The PostgreSQL run produced three groups of failures. The counts represent cases. Several
cases can expose the same defect.

| Item key | Visible nested rows | HTTP 500 | Example | Tracking |
| --- | --- | ---: | --- | --- |
| Reference and descriptor | Yes | 24 | `Probe34.filter.full.omit-item` | [DMS-1752](https://edfi.atlassian.net/browse/DMS-1752?focusedCommentId=101090) |
| Descriptor | No | 95 | `Probe13.filter.full.omit-item` | [DMS-1754](https://edfi.atlassian.net/browse/DMS-1754?focusedCommentId=101091) |
| Descriptor | Yes | 23 | `Probe14.filter.full.omit-item` | [DMS-1754, nested variant](https://edfi.atlassian.net/browse/DMS-1754?focusedCommentId=101091) |

With visible child rows, the merge could not resolve the omitted parent's descriptor while
indexing its children. Without them, it failed to resolve the item's own descriptor. Check
both paths when fixing stored descriptor resolution. The nested descriptor-only case has no
reference to resolve, even though it produces the same exception as DMS-1752.

[Replay the focused cases](experiments/ProfileSpike/README.md#reproduce-the-omission-failures)
on both engines. In a focused rerun, each engine returned HTTP 500 for all six omissions
and passed all six resends. For the permanent tests, follow the
[shared API scenario convention](../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md#adding-a-new-scenario).
Verify the full stored document with an unprofiled GET. Match items by their complete key
within the parent and give siblings distinct values so a swap is observable.

## Original experiment

At `ff4f4e68e`, the generator produced 48 resources, 468 write profiles and 5,902 updates.
The corpus SHA-256 was `41fa96e7468db11d378a1b8dc6891d8c4e5085a4812c336b67839e59a8b7cf71`.

| Engine | Cases run | Passed | HTTP 500 | Cases per second |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 5,902 | 5,760 | 142 | 15.3 |
| SQL Server | 559 sampled by case ID | 544 | 15 | 2.0 |

These are single warm runs on Apple Silicon with SQL Server under x86 emulation. They exclude
startup, provisioning and seeding. Status and outcome matched for all 559 shared cases.
Each run checked stored data against its own expectations. No successful update showed
hidden data loss or a visible value mismatch.

## Limits

- [Reference array validation](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/ReferenceArrayUniquenessValidationMiddleware.cs)
  rejects the generated shared-reference siblings before merge. Use distinct targets for API
  coverage. [DMS-1753](https://edfi.atlassian.net/browse/DMS-1753) needs a backend regression.
- The corpus omits key unification, required non-key members, extensions inside inlined
  objects and partially hidden extensions. [Hand-written scenarios](#hand-written-coverage)
  cover them. Historical fixes have not been replayed.

## Hand-written coverage

The API integration suite covers the four areas the corpus omits with hand-written scenarios.
Each update runs as a PUT and as a POST that updates. Each test compares the whole stored
document, read without a profile, with one expected document that both engines share. A
refused update also carries a visible change, and the document must stay unchanged.

| Scenario | Fixture | Tests | Covers |
| --- | --- | ---: | --- |
| `ProfiledInlinedCommonExtensionScenario` | `InlinedCommonExtension` | 8 | The extension of `classRanking` when it is hidden, visible or keeps an omitted `classRanking`, and a hidden required `totalNumberInClass` |
| `PartiallyHiddenExtensionProfileScenario` | `AuthoritativeDs52Sample` | 11 | A hidden scalar or collection in a root or address extension, a filter on an extension collection, a hidden required `onBusRoute` and a reused key-only extension row |
| `KeyUnifiedHiddenMemberProfileScenario` | `ProfileRootOnlyMerge` | 5 | A hidden member that shares a key-unified column with a visible one on the root |
| `NestedHiddenRequiredMemberProfileScenario` | `AuthoritativeDs52Tpdm` | 3 | A hidden required member of a nested collection item |
| `ExcludeOnlyListedMembersProfileScenario` | `AuthoritativeDs52Tpdm` | 2 added | An omitted object kept by a hidden required member in a collection item, and a refused new item |

Both engines pass every test except two that are skipped against
[DMS-1775](https://edfi.atlassian.net/browse/DMS-1775). A profiled write fails with HTTP 500
when it sends the extension of an inlined object that no profile rule names, and leaving the
extension out keeps its row instead of deleting it. `ExcludeOnlyNestedCollectionProfileScenario`
now runs on SQL Server too.

These remain open, and no follow-up is planned:

- Key unification outside the root. No bundled schema has a unified pair that a profile can
  split there, so it needs a synthetic schema.
- A key-only extension row that the profile makes non-creatable when a request supplies it
  again. This also needs a synthetic schema.
- A hidden member that the request still sends. The profile design documents disagree, and
  the E2E scenarios are skipped under DMS-1229.
- The ODS/API response to a visible value that conflicts with a hidden key-unified one. DMS
  answers 400 data-validation-failed, as the design requires.

The Sample fixture predates MetaEd 4.10, which corrects where a resource extension's schema
lists its required members (METAED-1699, documented for 8.1.1 by
[DMS-1774](https://edfi.atlassian.net/browse/DMS-1774)). Until the fixture is regenerated, DMS
does not require `isSportsFan`, `favoriteBookTitles` or `teacherConference` on the Contact
extension. When it is regenerated, add them to the stored extension in
`It_keeps_only_the_hidden_lucky_number_when_an_update_omits_the_contact_extension`.
