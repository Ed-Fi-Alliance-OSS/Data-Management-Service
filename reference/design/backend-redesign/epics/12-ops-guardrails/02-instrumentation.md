---
jira: DMS-1017
jira_url: https://edfi.atlassian.net/browse/DMS-1017
---

# Story: Instrumentation for Cascades, Stamps/Journals, and Retries

## Description

Add instrumentation for correctness-critical and performance-sensitive operations:

- deadlock/serialization retries and failures,
- write transaction latency (including identity updates),
- stamp/journal write rates (`dms.Document` updates, `dms.DocumentChangeEvent` inserts),
- and (where measurable) cascade fan-out signals during identity updates.
- deadlock/serialization retries and failures.

Align with the instrumentation suggestions in `reference/design/backend-redesign/design-docs/strengths-risks.md`.

## Acceptance Criteria

- Metrics/logs exist for:
  - deadlock/serialization retries + exhausted retries
  - write transaction duration (tagged by resource type and operation)
  - journal/stamp write counters (at minimum: `dms.DocumentChangeEvent` rows emitted)
- Instrumentation does not require schema changes beyond what the redesign already specifies.

## Tasks

1. Define metric names and dimensions (resource type, dialect, instance id where applicable).
2. Add timing and counter instrumentation to write transaction boundaries and journaling/stamping touch points.
3. Add minimal tests that assert metrics/log hooks fire for representative operations.

## Implementation reconciliation

The imported Jira wording above still names the earlier `dms.DocumentChangeEvent` journal.
The current redesign uses per-resource and shared-descriptor `tracked_changes_*` tables for
delete tombstones and key changes; see [update tracking](../../design-docs/update-tracking.md).
The implementation counts those history inserts and actual `dms.Document` stamp updates,
including synchronous cascade effects, after acknowledged canonical API commits.

[Canonical write telemetry](../../../../../docs/CANONICAL-WRITE-TELEMETRY.md) records metric
names, dimensions, existing aggregate retry logs, collection prerequisites, and rollout.
SQL Server observation changes existing trigger bodies without adding persistent database
objects; PostgreSQL observation leaves generated DDL unchanged. This reconciliation describes
the implementation and its compatibility requirements; it does not change the acceptance
criteria above.
