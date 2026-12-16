---
jira: DMS-1761
---

# Testing profiled writes

**Keep [ProfileSpike](experiments/ProfileSpike/README.md) opt-in. Do not schedule it yet.**
The frozen corpus rediscovered three of the six selected defects, plus DMS-1702. It also
reproduced DMS-1752 and the limitation in DMS-1754. The original run at `ff4f4e68e`
already included the historical fixes.

Use the corpus when changing profile scope discovery or merge behavior. Keep a focused
API regression with each fix. DMS-1702 shows why the unprofiled readback matters. It
caught 470 successful updates that lost hidden data, the only such losses in the six
replays. The generator repeats the same cases on every run, including 142 known failures
on PostgreSQL. A nightly job would need a maintained baseline to distinguish new failures
from those already tracked, and new shapes as the schema evolves. Revisit scheduling when
the omission defects are fixed and a broader catalog can show what a nightly run adds to
the permanent suite.

## Historical replay

The [original corpus](#original-experiment) ran on PostgreSQL at the parent of each fix.
All six runs completed all 5,902 cases with no setup errors. The only runner change for
replay was to raise the spike host's circuit breaker threshold. Otherwise a burst of
contract mismatches could cause unrelated creates to return 503 before reaching storage.

Count a defect once when the frozen cases expose its symptom without changes to the
shapes, requests or checks and the symptom disappears at the fix. The catalog reflects
known problem areas. The rate of three out of six applies to the selected defects only.
The DMS-1744 replay also exposed DMS-1702.

| Defect | Parent | Fix | Found unaided | Evidence at the parent |
| --- | --- | --- | --- | --- |
| DMS-1702 | `043116aa7` | `420441f66` | Yes | 470 updates returned HTTP 200 or 204 but lost data hidden by ExcludeOnly, and 38 valid updates returned HTTP 400 |
| DMS-1741 | `bf6a34d93` | `cc179e722` | Yes | 715 HTTP 500s for unmatched request candidates under `detail.lines` and 67 omissions that retained lines |
| DMS-1742 | `f7c8383fc` | `4bbc657a9` | Yes | 1,562 HTTP 500s resolving extension scopes under collection items |
| DMS-1744 | `043116aa7` | `420441f66` | No | No hidden reference supplying a non-nullable unified key |
| DMS-1745 | `7cb794bd9` | `80335adf1` | No | No required non-key member of a retained object |
| DMS-1748 | `5d6481323` | `967e59eb7` | Yes | 440 HTTP 500s resolving hidden paths when a profile names an inlined object |
| DMS-1750 | `dbaf5b536` | `e7a126599` | No | No collection under an extension inside an unnamed object |

At `043116aa7`, `Probe01.object-unnamed.full.resend` returned HTTP 200 and deleted both
items even though the profile excluded the collection. Across the 470 losses, 446 affected
whole excluded members and 24 lost hidden scalars in omitted extensions. All 38 rejections
applied an item filter to a collection the profile excluded entirely.

Replaying those 508 cases at `420441f66` cleared both symptoms. Of those cases, 478 passed
and 30 exposed DMS-1741 under `detail.lines` (nine HTTP 500s and 21 omissions that retained
lines). All 508 passed at `f7c8383fc`. The DMS-1702 commit also fixed DMS-1744, but the
corpus lacks the unified key needed to exercise that defect. The later DMS-1744 commit
added tests.

At `bf6a34d93`, 1,243 cases already exposed DMS-1742. After DMS-1741 was fixed, 319
more reached that failure. The attribution check used the first 20 case IDs in ordinal
order from each of the four groups at `bf6a34d93` (two for DMS-1741). The same
80 cases ran at each of the three fixes. The passing count rose from 0 to 40, then 60,
then 80. Each group first passed at its own fix and continued to pass at the later fixes.
See the [replay instructions](experiments/ProfileSpike/README.md#read-and-replay-results).

## Omission failures at the original revision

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

Version 2 of the [generator](experiments/ProfileSpike/README.md#read-and-replay-results) added
checks for extra hidden rows, previously absent hidden values and the presence of matched
items. Its corpus SHA-256 is
`66a1b93203efabeb26dbeef463834efe45142e8e80081841d823eeb683f74a21`. Only the expectations
changed. All 5,902 PostgreSQL cases retained their original status and outcome, and the
17 focused SQL Server cases matched PostgreSQL.

## What the prototype covers

### Schema generation

The C# shape model emits the ApiSchema, profile XML, stored document
and request together. This keeps keys, paths and uniqueness constraints in sync and makes
small synthetic shapes cheap to vary. It also makes us responsible for tracking changes to
ApiSchema. Generating MetaEd source would put those relationships in the compiler and add
a toolchain and build step per batch. Keep direct emission for the current shapes. Use
MetaEd-built fixtures to check representative cases before adding more mapping rules.

### Database-free merge

[ExtensionCollectionInsideUnnamedObjectTests](../../../src/dms/core/EdFi.DataManagementService.Core.Tests.Unit/Profile/ExtensionCollectionInsideUnnamedObjectTests.cs)
compiles a schema, materializes stored rows, shapes the request, projects stored state,
flattens the request and synthesizes the merged rows without a database. It supplies the
rows by hand and uses no references. A general runner would need stable row, descriptor
and reference IDs. Resolving every stored descriptor into the request cache would hide
the omission failure above.

A local Release build at `87af2fd82` measured **20,372 updates/s** with IncludeAll and
**21,574 updates/s** with an empty ExcludeOnly rule. For each profile, run the fixture's
setup once, then repeat `Shape(RequestBody)` and `It_updates_the_matched_row_with_the_submitted_note()`
on one thread. These are medians of five batches of 20,000 iterations after 20,000 warmups.
The measurement covers one matched row under an inlined object's extension, including
the assertion. It excludes plan compilation, HTTP and persistence. Throughput for a full
in-memory corpus remains unmeasured.

### Case selection

The generator crosses item key, filter and nesting and rotates root
objects and extensions. This leaves gaps in the combinations of parent, child and sibling
states. Before trying bounded enumeration, measure the states actually reached at merge.
Seeded generation with shrinking could explore deeper trees once shrinking can preserve
valid schemas, keys and references. Neither approach was implemented in this spike.

### Submitted hidden data

All 600 PostgreSQL `send-hidden` cases passed in the original
run. They change hidden scalars, including those in hidden scopes. The [DMS-1229 compatibility
design](../../design/backend-redesign/epics/07-relational-write-path/01e-ods-profile-write-compatibility.md)
takes precedence for ordinary hidden members. DMS ignores them and preserves stored values.
A submitted item that fails a visible collection's value filter is rejected. A filter
inside a wholly excluded collection does not apply. The quarantined E2E scenarios remain
separate from this coverage.

Version 3 keeps all 5,902 version 2 cases and adds 564 updates. In 336 `add-item-hidden`
cases the request sends a complete new item, including members the profile hides. In 228
`send-absent` cases the request supplies hidden scalars in an absent root object, root
extension or item extension. In 540 cases the unprofiled GET checks that 804 submitted
hidden values stayed absent. The other 24 check that an excluded child collection gained
no rows. These cases are separate from the historical replay. The SHA-256 for all 6,466
cases is `907da3f4d82fed2eea4b51ee9ceb353d29fe71b9345c2b6e69ed2cf05c1483a3`.

All 564 new cases passed on both PostgreSQL and SQL Server with matching HTTP statuses.
The 508 DMS-1702 cases also passed on PostgreSQL with the version 3 checks.

## Targeted experiments

These experiments at `87af2fd82` changed the setup or schema after the original run.
They do not count toward the historical discovery rate.

### [DMS-1753](https://edfi.atlassian.net/browse/DMS-1753) and shared references

[Reference array validation](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/ReferenceArrayUniquenessValidationMiddleware.cs)
rejects duplicate targets in one request. The frozen corpus uses distinct targets. To
reproduce the failure through the API, use `Probe33.filter.full.resend` without an item
extension or `Probe35.filter.full.resend` with one. Give each run a fresh document key.

1. Create the document without a profile with only item X referencing T01.
2. Through the filter, send only A referencing T01. The filter hides X. An unprofiled
   GET now shows both items.
3. Resend A through the same filter with a changed marker. The merge cannot resolve the
   stored reference when it sees two current rows and only one visible row.

On both PostgreSQL and SQL Server, the first update succeeded and the resend returned
HTTP 500 for PUT and update-by-POST, with and without extension data. A backend probe
with two visible siblings and one hidden sibling sharing a target also reproduced the
reference resolution exception.

### [DMS-1775](https://edfi.atlassian.net/browse/DMS-1775) and extensions of inlined objects

The hand-written scenarios exposed this defect first. A separate PostgreSQL experiment
added a two-scalar extension to the scalar-only `detail` object and emitted its common extension
override. The marker and hidden-value controls used the unchanged `Probe02`. The run selected
the full stored variant of the six affected resources without item filters
(`01`, `04`, `10`, `22`, `31`, `43`).

Of 486 updates, 264 returned HTTP 500 with a separate-table contract mismatch for
`detail._ext.spike`, 40 omitted `detail` but retained the extension, and 182 passed.
All 47 `object-named` cases passed. This shows that a small catalog change reaches
the defect. The frozen corpus has no extension in that position.

## Hand-written coverage

The API suite adds key unification, required non-key members and extensions inside inlined
objects. The generator already hides some members of root and item extensions through
`rootext-exclude` and `nested-partial`. The API scenarios also cover required members,
filters on extension collections and reuse of a key-only extension row.
Each update runs as a PUT and as a POST that updates. Each test compares the whole stored
document, read without a profile, with one expected document that both engines share. A
refused update also carries a visible change, and the document must stay unchanged.

| Scenario | Fixture | Tests | Covers |
| --- | --- | ---: | --- |
| `ProfiledInlinedCommonExtensionScenario` | `InlinedCommonExtension` | 10 | The extension of `classRanking` when it is hidden, visible or keeps an omitted `classRanking`, and a hidden required `totalNumberInClass` |
| `PartiallyHiddenExtensionProfileScenario` | `AuthoritativeDs52Sample` | 11 | A hidden scalar or collection in a root or address extension, a filter on an extension collection, a hidden required `onBusRoute` and a reused key-only extension row |
| `KeyUnifiedHiddenMemberProfileScenario` | `ProfileRootOnlyMerge` | 5 | A hidden member that shares a key-unified column with a visible one on the root |
| `NestedHiddenRequiredMemberProfileScenario` | `AuthoritativeDs52Tpdm` | 4 | A nested item with a hidden required member and a new parent without nested items |
| `ExcludeOnlyListedMembersProfileScenario` | `AuthoritativeDs52Tpdm` | 2 added | An omitted object kept by a hidden required member in a collection item, and a refused new item |

Both engines exercise creation, change and deletion of the class ranking extension through
a profile that names `classRanking`. The two variants without that rule are skipped against
[DMS-1775](https://edfi.atlassian.net/browse/DMS-1775). A profiled write fails with HTTP 500
when it sends the extension of an inlined object that no profile rule names, and leaving the
extension out keeps its row instead of deleting it. `ExcludeOnlyNestedCollectionProfileScenario`
now runs on SQL Server too.

The following questions remain outside this experiment.

- Key unification outside the root. No bundled schema has a unified pair that a profile can
  split there, so it needs a synthetic schema.
- A key-only extension row that the profile makes non-creatable when a request supplies it
  again. This also needs a synthetic schema.
- The ODS/API response to a visible value that conflicts with a hidden key-unified one. DMS
  answers 400 data-validation-failed, as the design requires.

The Sample fixture predates MetaEd 4.10, which corrects where a resource extension's schema
lists its required members (METAED-1699, documented for 8.1.1 by
[DMS-1774](https://edfi.atlassian.net/browse/DMS-1774)). Until the fixture is regenerated, DMS
does not require `isSportsFan`, `favoriteBookTitles` or `teacherConference` on the Contact
extension. When regenerating the fixture, update
`It_keeps_only_the_hidden_lucky_number_when_an_update_omits_the_contact_extension`.
Use `StoredContactExtension()` for the initial extension. Build the expected extension from
a fresh copy and remove only `gpa` and `authors`. The hidden `luckyNumber` keeps the row,
so the [required members and collection](../../design/backend-redesign/design-docs/profiles.md#exhaustive-non-collection-scope-outcome-table)
survive too. Rename the test and update its parity entry to describe that expectation.
