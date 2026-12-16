---
jira: DMS-1761
---

# Testing profiled writes

Keep [ProfileSpike](experiments/ProfileSpike/README.md) as an opt-in tool for exploring
profiled writes. It found HTTP 500 responses on both databases by combining collection keys,
profile filters and updates. The experiment runs outside normal CI. Add dedicated regression
tests to the API integration suite with each fix.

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
  objects and partially hidden extensions. Historical fixes have not been replayed.
