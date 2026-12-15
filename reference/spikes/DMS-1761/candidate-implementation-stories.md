# DMS-1761 candidate Jira stories

These are drafts for the [profile testing strategy](README.md). Start with stories 1 and 2.
Use their results to decide which later stories to schedule. A story number is local to this
document. Each story relates to [DMS-1761](https://edfi.atlassian.net/browse/DMS-1761).

| Order | Story | Depends on | Estimated engineer-days |
| --- | --- | --- | ---: |
| 1 | Generate and run a small batch of profiled API writes | — | 5–8 |
| 2 | Probe backend-only cases, replay defects and measure both engines | 1 | 5–8 |
| 3 | Generalize the in-memory runner | 2 | 3–6 |
| 4 | Measure reachable pairs and triples of profile decisions | 3 | 4–7 |
| 5 | Generate and shrink deeper cases | 1, coverage gaps from 4 | 3–5 |
| 6 | Check validity, round trips and equivalent writes | 1 | 2–4 |
| 7 | Run a bounded nightly suite and promote regressions | 2 and the selected runners | 2–4 |
| 8 | Compare profiled writes with an independent JSON merge model | 6, only for demonstrated gaps | 6–12 |

Plan on **10–16 engineer-days for the pilot**, **24–42 for stories 1–7 including the pilot**
and **30–54 with the reference model**. These are planning ranges for one engineer familiar
with DMS. They assume reuse of the API integration host, existing database provisioning and
CsCheck. They also assume implementers start from this design and the integration harness,
without access to the local prototype. They include tests and review, exclude fixing
discovered product bugs and assume the historical revisions need only small harness
adaptations. Re-estimate after story 2.
The largest uncertainties are realistic hydrated rows, mixed-key resolution and agreement on
rejection semantics. For maintenance, allow 1–2 days per material schema or profile-contract
change to update generators and replay controls, plus 1–3 days if the independent model also
changes. Track triage time separately during the pilot.

## 1. Generate and run a small batch of profiled API writes

Recent bugs combine individually supported features. Generate those features independently
and exercise a complete update before building a large search space. The
[local experiment](README.md#what-the-local-experiment-established) shows the approach working
at `ff4f4e68e`. This story produces the reviewed, maintained runner.

**Acceptance criteria**

1. A deterministic case description produces valid core and extension ApiSchema files, profile
   XML, prerequisites, an initial document and a PUT or update-by-POST request. Save concrete
   inputs and an ID so an individual case can run again without regenerating the whole set.
2. Generate inlined objects, collections, descriptor keys and extensions. Include collection
   keys with a document reference and another part. Vary hidden siblings, omitted visible
   items, nested rows and named or implicit object rules independently. Generate siblings that
   share a reference target as input for story 2. Through the API they stop at
   duplicate-reference validation.
3. Load a batch of resources through strict mapping and the in-process host on PostgreSQL and
   SQL Server. Reuse provisioning across multiple cases. Changing execution order leaves each
   case's initial state and outcome unchanged.
4. Detect internal exceptions and 5xx responses. Verify a visible change and compare hidden
   values using unprofiled GETs and complete item identities. Prove the check catches a lost
   value, a value moved to another item and an update that never reached storage. A deleted
   visible parent may take its hidden descendants with it.
5. Report invalid setup, ignored or rejected profiles, expected and unexpected rejections,
   failed checks and successful updates separately. A skipped database cannot produce a pass.
   Keep the experiment opt-in.

## 2. Probe backend-only cases, replay defects and measure both engines

Decide whether generated cases earn further investment. Use the
[revision matrix](README.md#decide-from-replay-and-cost) and leave production fixes to their own tickets.
The local experiment's first run explains the narrow probe. In 1,624 of its 4,590 cases,
sibling items shared a reference target, and the API rejected the stored document before any
merge ran. For these generated schemas, DMS-1753 can be tested only below that validation.

**Acceptance criteria**

1. Route generated shared-reference siblings to a narrow in-memory merge fixture. Use a common
   document ID, distinct item keys and a hidden sibling. Compare a distinct-target control
   through HTTP and in memory. Report the API's duplicate-reference rejection separately.
   Measure warm throughput for the probe with its supported case mix identified.
2. Record the frozen corpus hash, generator version, checks and commands. Use identical inputs
   on each parent and fix and on the current branch. Document any build adaptations separately.
3. For every listed defect report an unaided hit, miss, masked result or unsupported case with
   evidence. Include DMS-1752 and DMS-1753, separate HTTP failures from merge exceptions and
   deduplicate by root cause. Report manual or post-replay additions separately. Investigate
   the local experiment's descriptor-only ancestor failures (`Probe14.filter.full.omit-item`)
   apart from DMS-1752 and DMS-1754.
4. Record the observations needed to reproduce each result, including case ID, phase, revision,
   dialect, status or exception and relevant document differences. Verify a fixed control
   for each historical hit. Show how the result changes when one triggering feature is removed.
5. Measure cold setup and repeated warm batches on each engine. Publish attempted and completed
   counts, cases per second, failure counts and triage effort. State the assumptions behind
   the proposed nightly time budget and how many cases fit on each engine.
6. Recommend expansion, a smaller API-only suite or stopping. Explain misses and revise the
   remaining estimates. Record each newly confirmed bug with a minimized reproduction.

## 3. Generalize the in-memory runner

Use the existing compiled-schema and profile pipeline tests to build a faster way to evaluate
cases. Establish its fidelity before using it to claim coverage.

**Acceptance criteria**

1. Accept the case files from story 1. Compile plans once per schema and dialect. Produce
   hydrated current rows, reference resolutions and descriptor IDs without a database
   connection. A stored reference absent from the request does not enter the request cache.
2. Exercise production shaping, stored-state classification, contract checks, flattening and
   merge. Reconstruct the result, including unchanged tables absent from the merge output.
   Test a matched item, omitted visible item, hidden sibling and key-only extension row.
3. Compare accepted and rejected outcomes and normalized readback with the API on the shared
   subset. Show a mismatch is detected. Report unsupported cases and keep them on the API path.
4. Report compilation cost and repeated warm cases per second using story 2's workload.
   State which phases each runner includes. Decide whether the speedup justifies maintenance.

## 4. Measure reachable pairs and triples of profile decisions

Give the bounded suite a finite target and make missed combinations visible.

**Acceptance criteria**

1. Define the legal targets through depth three by construct, using scope visibility, stored
   presence, per-binding disposition and collection item outcomes. Include parent-child pairs
   and parent-child-sibling triples. Document each exclusion against the profile contract.
2. Generate witnesses independently of the observed results. Record actual scope, row and
   binding decisions. Distinguish missing, unreachable, unsupported and reached targets.
   Show that removing the only witness for a target reduces coverage.
3. Include required members of omitted objects, shared key-unification values and extensions
   inside unnamed objects. Track each target's smallest known case. Validate a sample of the
   resulting decisions through API readback on both dialects.
4. Report covered and total reachable targets by family. Claim exhaustive coverage only for
   families with no missing targets. An early rejection earns no downstream merge coverage.

## 5. Generate and shrink deeper cases

Explore deeper nesting and sibling interactions beyond the bounded suite.

**Acceptance criteria**

1. Use CsCheck with a recorded seed and explicit size and time limits. Bias generation toward
   uncovered combinations while retaining a reproducible sample of other cases.
2. Shrink nodes, rules, siblings and values together with prerequisites. Preserve schema validity,
   profile activation and the original failure signature. Reject a smaller case that instead
   fails during setup.
3. Verify repeatability with an injected failing check. Save both cases and replay commands.
   If shrinking times out, retain the smallest confirmed reproduction so far.

## 6. Check validity, round trips and equivalent writes

Detect successful writes that corrupt visible data and valid updates rejected before merge.

**Acceptance criteria**

1. Validate unprofiled readback after successful writes. Compare an all-inclusive profile with
   an unprofiled update on equivalent initial documents. Exercise GET followed by PUT when the
   read and write profiles expose the same updateable surface.
2. Compare outcomes and business data on both engines. Document normalization and prove it
   preserves differences in business keys, missing required members and misplaced values.
3. Include positive and negative controls for each check. Classify unexpected 4xx responses
   separately and verify that rejected updates leave the document unchanged. Identify checks
   that require a semantic decision before they can establish a product defect.

## 7. Run a bounded nightly suite and promote regressions

Run the selected cases within a measured budget. Keep normal pull requests deterministic.

**Acceptance criteria**

1. Use story 2's timings and any approved in-memory results to allocate a nightly budget across
   setup, bounded coverage, exploration and reduction. Report timeouts, unvisited targets and
   skipped engines explicitly. The generator does not run on every PR.
2. Retain replay inputs, engine and revision, coverage, timing and failure evidence without
   credentials. Demonstrate local replay from the saved artifact and deduplicate repeated failures.
3. Demonstrate promotion of a confirmed case to a focused `Given_` / `It_` NUnit regression
   that fails before the fix and passes after it without the generator.

## 8. Compare profiled writes with an independent JSON merge model

Schedule only if story 6 leaves a concrete wrong-result class undetected. Start with that class.

**Acceptance criteria**

1. Define matching, preservation, deletion, required members, creatability and rejection for
   the supported subset from the profile contract. Do not call DMS visibility, binding or merge
   logic to obtain expected outcomes. Explicitly skip unsupported semantics.
2. Compare each successful profiled write with an unprofiled PUT of independently merged JSON
   on equivalent initial state. For expected rejections, compare the error category and verify
   the original state remains intact.
3. Show a wrong result that escapes the cheaper checks and is caught by the model. Classify
   each disagreement as a DMS defect, model defect or unresolved contract question. Report
   incremental coverage, runtime and maintenance cost before expanding the subset.
