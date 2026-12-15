---
jira: DMS-1761
---

# Systematic testing of profiled writes

**Proposed strategy for [DMS-1761](https://edfi.atlassian.net/browse/DMS-1761).**
Start with a small experiment through the Ed-Fi API. Generate a schema, a write profile, an
existing document and an update together. Pair the API run with a narrow in-memory check for
cases the API rejects before merge. Replay frozen cases against revisions with known bugs
and their fixes. Use the results to decide how much of the [implementation backlog](candidate-implementation-stories.md)
to fund.

**Recommendation** — Fund the pilot, stories 1 and 2. A local experiment ran 5,902 generated
updates through the API. Its crossed factors produced 24 failures matching the conditions and
message of the open DMS-1752, and no case was selected by ticket. Defer the full test generator
and nightly job until replay shows which known bugs frozen cases find and what a run costs.
Historical replay, the in-memory probe and repeated throughput measurements are outstanding.
Everything after the next section is proposed work.

## What the local experiment established

A standalone C# experiment generated one corpus from a shape model and ran it through the
in-process API host at `ff4f4e68e`. It is local to the spike and not committed. Story 1 owns
the maintained version. These are preliminary results, not a completed experiment for the
ticket.

**Inputs.** One core and one extension project hold 48 resources, 468 write profiles in 13
families and 5,902 update cases. The corpus SHA-256 is
`41fa96e7468db11d378a1b8dc6891d8c4e5085a4812c336b67839e59a8b7cf71`. Five item keys are crossed
with the item filters each allows and four choices of nesting under an item. The keys are
scalar, descriptor, reference, reference plus descriptor, and reference plus scalar. The
filters are none, on the key's descriptor, or on a separate descriptor. The nesting choices are
none, a child collection, an item extension, or a collection inside that extension. Root
objects and root extensions rotate. Each case pairs a full or sparse stored document with one
of nine operations. They resend, change visible values, omit visible values, omit an item, add
an item, omit nested rows, omit the object, omit the root extension, or send changed hidden
values. Generation was repeatable, strict DDL built on both dialects and the parser accepted
every profile.

**Each case.** The runner POSTs the stored document without a profile and reads it back
unchanged. It then sends a PUT, or a POST that updates, through the write profile. After a
successful update it reads the document again without a profile and checks the generated
expectations by item key. Hidden values and items must be unchanged and visible values must be
as sent. An omitted visible item must be gone with its descendants, and a marker field must
change.

**Controls.** Each run first checks that an unprofiled write fails the hidden-value check, and
that the same write fails the hidden-item check when the only hidden data is a filtered item.
It also checks that an update leaving the marker unchanged is reported as not reaching storage.
All three fired on both engines.

| Engine | Cases run | Pass | HTTP 500 | Other failures | Rate |
| --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 5,902, all | 5,760 | 142 | 0 | 15.3 cases/s |
| SQL Server | 559, 1 in 10 by case-ID hash | 544 | 15 | 0 | 2.0 cases/s |

Each rate times sequential case execution on one warm host and database. A successful case
makes four HTTP calls and a failed update makes three. The rates exclude host startup, DDL
provisioning and seeding. Each comes from a single run on an Apple Silicon laptop, with SQL
Server under x86 emulation. The workloads differ, so neither rate is a CI estimate. SQL Server
returned the same status and outcome as PostgreSQL for all 559 cases it ran. The engines'
readback documents were not compared with each other. Each was checked against the same
expectations.

Every HTTP 500 came from omitting a visible item while the profile's filter hid a sibling.

| Key, and nested rows under the omitted item | Message begins | PostgreSQL | Example | Related |
| --- | --- | ---: | --- | --- |
| Descriptor, no visible nested collection rows | `descriptor URI not resolvable at merge boundary` | 95 | `Probe13.filter.full.omit-item` | [DMS-1754](https://edfi.atlassian.net/browse/DMS-1754) |
| Reference and descriptor, visible nested collection rows | `Cannot canonicalize descriptor-URI ancestor identity` | 24 | `Probe34.item-exclude.full.omit-item` | [DMS-1752](https://edfi.atlassian.net/browse/DMS-1752) |
| Descriptor, visible nested collection rows | `Cannot canonicalize descriptor-URI ancestor identity` | 23 | `Probe14.filter.full.omit-item` | Unconfirmed, investigate separately |

In the 5,760 successful writes, the readback check flagged no lost hidden data and no visible
mismatch, and no exception was logged behind a successful response. That covers only the
states the corpus reached. Coverage was counted per scope and state, not as parent and child
pairs. No case added an item to the collection inside the object. The corpus does not model key
unification (DMS-1744), an extension inside an inlined object (DMS-1750), required non-key
members or a partial hidden extension (DMS-1760).

**Recreating the DMS-1752 shape.** Key a collection `items` by a document reference and a
descriptor, `kindDescriptor`, and give each item a nested collection `subItems` keyed by a
scalar. Store three items that reference different documents, with descriptors A, B and X and
two nested rows each. Then write through this profile.

```xml
<WriteContentType memberSelection="IncludeAll">
  <Collection name="items" memberSelection="IncludeAll">
    <Filter propertyName="kindDescriptor" filterMode="IncludeOnly">
      <Value>uri://spike.ed-fi.org/KindDescriptor#A</Value>
      <Value>uri://spike.ed-fi.org/KindDescriptor#B</Value>
      <Value>uri://spike.ed-fi.org/KindDescriptor#C</Value>
    </Filter>
  </Collection>
</WriteContentType>
```

`Probe34.filter.full.omit-item` sends a PUT containing only item B and its nested rows. The
update should delete A and its rows and keep X. It returns 500 instead, reporting 2 visible
stored rows against 3 current rows. Two cases on the same resource shape succeed.
`Probe34.nested-hidden.full.omit-item` uses the same filter in a profile that hides `subItems`,
and its PUT of item B returns 204. `Probe34.all.full.omit-item` has no filter, and its POST of
items B and X returns 200. They differ from the failing case in method and submitted rows as
well as profile, so neither is a controlled change of one factor. The table's example,
`Probe34.item-exclude.full.omit-item`, failed on both engines through a POST with an
ExcludeOnly filter.

The first full PostgreSQL run exposed a boundary between the two runners. Before items got
distinct targets, 1,624 of its 4,590 cases failed setup. They were every case whose sibling
items repeated a reference target under a composite key. Both POST and PUT run
[reference array validation](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/ReferenceArrayUniquenessValidationMiddleware.cs),
which compares the referenced document identities within each extracted array. The local code
on the item does not participate. Keep the shared-target cases for the backend. Use distinct
targets for the API cases that must reach merge, and keep the HTTP rejection itself as evidence
of where execution stopped.

## What one case should tell us

Suppose a collection has a document reference and a local code as its key. Store three rows
with codes A, B and H. All three point to the same document. A write profile hides H by a
value filter. Resend B and A in reverse order, change a visible field and add C.

At the backend merge boundary the update should succeed. A and B should keep their own hidden
extension values, H should survive unchanged and C should be present. Comparing by array index
would report a false failure. Comparing by the reference alone would let one row hide the loss
of another.
Compare by the complete key within the same parent. A second case can vary just the target
documents to isolate the effect of sharing one reference.

This illustrates [DMS-1753](https://edfi.atlassian.net/browse/DMS-1753). The generator should
choose the key parts, shared targets, filtered rows and update independently. Keep this example
as a check on coverage. Running a transcription of the ticket earns no discovery credit.

## Generate valid inputs together

Use a small C# model of a resource tree. Each node declares its kind, name, required members
and children. A collection declares ordered key parts. References name a target resource and
map its identity. Describe shared key values explicitly. Keep profile rules and choices of
stored and submitted values separate so one schema serves many cases.

| Output | Derive from the model |
| --- | --- |
| Core and extension ApiSchema | Emit insert schemas and required lists, document paths, identity paths, array uniqueness constraints and equality constraints from the same paths and keys. Put extension members at the owning scope. The experiment's host refused to start until an extension inside a core collection item was also declared as a common extension override. It routed only resources listed in the endpoint name maps. |
| Profile XML | Vary IncludeAll, IncludeOnly, ExcludeOnly, explicit and implicit object rules, extension rules and collection value filters. Keep a writable marker on the root. |
| Seed data and request | Create descriptors and reference targets first. Vary stored presence, matching, omission, insertion, sibling order, shared references and a submitted change to a hidden value. Give each row a distinct sentinel value. |
| Replay record | Save the model version, seed, choices, concrete input files, operation, expected invariants and stable case ID. Record the DMS revision and dialect with the result. Substitute runtime IDs at execution. |

Compile each schema with strict production mapping on both dialects. Load profiles through
the normal parser and verify that DMS applies the intended profile. Require an unprofiled
seed and readback before testing the update. Report failures at these steps separately. Never
discard an unsupported shape silently or turn a rejected request into a preservation pass.

Direct emission keeps the inner loop in .NET and permits focused shapes like the
[aligned extension fixture](../../../src/dms/backend/EdFi.DataManagementService.Backend.IntegrationFixtures/profile-collection-aligned-extension/inputs).
It costs us maintenance when ApiSchema changes. Generating MetaEd source would let the
compiler own those relationships and give us more representative schemas, at the cost of
another toolchain and build step per batch. Start with direct emission. Check representative
shapes against MetaEd-built fixtures and use MetaEd for a family if the emitter would have to
reimplement its mapping rules. Random edits to independent JSON sections break the relationships
we need to test.

## Measure coverage at the merge

Use the [profile outcome tables](../../design/backend-redesign/design-docs/profiles.md#profile-write-state-machine)
to enumerate legal combinations. Count the resource root at depth zero. Through depth three,
target every reachable parent and child pair and every parent, child and sibling triple for
each construct. Include siblings in the same collection partition. Track the following facts
at their actual level.

| Level | Facts to record |
| --- | --- |
| Non-collection scope instance | Request and stored visibility (`VisiblePresent`, `VisibleAbsent`, `Hidden`), physical row presence where applicable, and creatability on an insert |
| Collection item within a parent | Visible matched, new, omitted visible or hidden stored row, key composition, shared target and presence of children |
| Binding on a retained row | `VisibleWritable`, `HiddenPreserved`, `ClearOnVisibleAbsent` or `StorageManaged` |

One scope can have several binding dispositions. An inlined object shares a row. A key-only
extension row can exist when GET omits the extension. Core reports visible collection items
separately from non-collection scope states. A Cartesian product of these labels would include
impossible cases and miss differences that matter to the merge.

For each target, generate a small concrete witness. Record the states observed in Core and
the backend alongside the requested states. Count a target only when the trace reaches it.
Publish reached and missing targets, unsupported shapes and exclusions with reasons. A missing
trace is a gap. Check the same input with and without the neighboring feature when isolating a
failure. Keep API-only results separate from coverage of unobserved internal decisions.

Once the bounded set is useful, sample deeper trees, larger sibling sets and unusual combinations
with seeded CsCheck generation. The [writable request tests](../../../src/dms/core/EdFi.DataManagementService.Core.Tests.Unit/Profile/WritableRequestShaperPropertyTests.cs)
already use CsCheck. Shrink the model, regenerate all inputs and retain a reduction only if setup
still succeeds and the same failure recurs. Save the original and reduced cases.

## Run the same case two ways

1. **Through HTTP first.** Use the [in-process integration harness](../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md).
   Pack multiple resources into one synthetic project with a companion extension project.
   Provision once per batch and dialect. Load the same schema files into the host and the DDL
   builder. Reuse the host across profiles with distinct document identities. Seed, GET without
   a profile, PUT or POST an update through the write profile, then GET without a profile again.
   Run both operations from fresh initial state. Compare PostgreSQL and SQL Server on identical
   inputs. This path exercises validation, reference resolution, persistence and readback.
2. **In memory for cases blocked by validation, then for breadth.** Start with a small adapter
   for the shared-target family. Preserve the distinct sibling keys in hydrated rows and use
   one document ID for the shared target. Compare a distinct-target control with HTTP.
   Cache compiled plans per schema and dialect. The existing
   [extension test](../../../src/dms/core/EdFi.DataManagementService.Core.Tests.Unit/Profile/ExtensionCollectionInsideUnnamedObjectTests.cs)
   compiles a schema, supplies hydrated rows, materializes the stored document, runs the profile
   pipeline, flattens the request and synthesizes merged rows. It hand-builds the stored rows
   and uses an empty reference set. Generalizing that setup is the main feasibility question.
   Build current rows from an unprofiled initial write and assign stable synthetic IDs to
   descriptors, references and rows. Resolve only submitted references for the update. Feeding
   every stored descriptor into the request cache would mask the omission in DMS-1752.
   Follow the [production merge orchestration](../../../src/dms/backend/EdFi.DataManagementService.Backend/RelationalWriteMergeOrchestrator.cs)
   through contract checks, flattening and merge. Keep rows for tables the merge skips. Compare
   reconstructed documents and outcomes with HTTP on overlapping cases before trusting this path.
   Leave shapes that cannot be represented faithfully in the database suite.

## Which results count as failures

Start with two checks. Derive expectations from the generated rule and input values independently
of the production classifier.

1. **No internal failure.** Capture HTTP 5xx responses and internal exceptions with the failing
   phase. Distinguish a backend exception from a confirmed HTTP error. Record unexpected 4xx
   responses separately from expected policy or validation rejections.
2. **Hidden data survives a successful write.** Verify the visible marker changed. Compare hidden
   fields, rows and extensions by parent and full semantic identity before and after. Check both
   presence and value. Deleting an omitted visible item deletes its descendants, even hidden ones.
   An omitted object kept by hidden data retains its required members and collections. Include
   controls that drop a hidden value, swap siblings' values and skip the write.

Then check unprofiled validity of stored data, an all-inclusive profile against an unprofiled
write, and a profiled GET followed by PUT where read and write surfaces match and the body is
valid for update. Compare normalized business data and status across dialects. Ignore generated
IDs and volatile metadata, retain business keys, and check ordering separately where it matters.
Two engines can agree on the same bug.

Defer a JSON merge model until we know which failures these checks miss. For a supported case,
merge the profile, stored JSON and request independently of DMS tables. Apply that result with
an unprofiled PUT to an equivalent fresh document and compare readbacks. Model a rejection
explicitly and check that it leaves storage unchanged. Triage disagreements about creatability,
item identity and required members against the profile contract before counting a DMS defect.
ODS/API profile-definition parity is out of scope. Profile OpenAPI compatibility can be evaluated
separately.

## Decide from replay and cost

Freeze one corpus and its checks before historical runs. Replay on each parent and its fix,
then on the current revision. Keep revision-specific harness adapters separate from case
selection. Attribute a discovery only when the failure matches the defect and disappears after
the fix. Report masked failures, misses, invalid setup and targeted reproductions separately.
Count distinct defects once across cases, operations and dialects.

| Defect | Before | Fix | What to look for |
| --- | --- | --- | --- |
| DMS-1743 | `043116aa7` | `420441f66` | Required value lost when a hidden collection keeps an omitted object |
| DMS-1744 | `043116aa7` | `420441f66` | Hidden reference supplies a non-nullable unified key |
| DMS-1741 | `bf6a34d93` | `cc179e722` | Unnamed visible object encloses a collection |
| DMS-1742 | `f7c8383fc` | `4bbc657a9` | Descriptor-keyed item owns a stored extension |
| DMS-1745 | `7cb794bd9` | `80335adf1` | Required members lost in retained custom shapes |
| DMS-1748 | `5d6481323` | `967e59eb7` | Explicit inlined object rule changes ownership of hidden paths |
| DMS-1750 | `dbaf5b536` | `e7a126599` | Collection under an extension inside an unnamed object |

The DMS-1702 merge fixed both DMS-1743 and DMS-1744. The later DMS-1744 change added tests.
At the design baseline `ff4f4e68e`, also target DMS-1752 (omitted mixed key with nested rows
and a hidden sibling) and DMS-1753 (shared reference with a hidden sibling). The local run
produced failures matching DMS-1752 at this revision. Story 2's frozen corpus should reach it
again.
DMS-1753 needs story 2's in-memory probe. Record the specific
exception or observed HTTP result. A partial hidden extension rejected with 400 (DMS-1760)
requires a rejection check. A no-5xx check alone cannot find it.

Keep descriptor-only failures with a hidden sibling separate from mixed reference and
descriptor failures. The former can expose the limitation tracked by
[DMS-1754](https://edfi.atlassian.net/browse/DMS-1754). An ancestor resolution error alone
does not establish a DMS-1752 hit. Verify the omitted item's actual key and nested rows.

Report setup time, attempted and completed cases, failures by phase and elapsed time for
identical batches in memory, PostgreSQL and SQL Server. Measure cold provisioning separately.
Repeat warm runs and report the median completed cases per second, hardware, concurrency,
schema count, case mix and revision. Size the nightly sample from the time left after setup,
bounded cases and failure reduction. A run that exhausts its budget reports remaining gaps.

Proceed beyond the pilot if frozen inputs rediscover known failures, the fixed revisions
distinguish them reliably and measured cost fits the proposed nightly budget. Investigate
misses of either open bug before expanding. If only hand-built cases work, keep focused
regressions and stop expansion. If the in-memory adapter disagrees with HTTP, retain API
coverage and defer that adapter. Promote confirmed failures to ordinary NUnit `Given_` / `It_`
regressions. Run generation in a time-boxed nightly job, outside the normal PR suite.
