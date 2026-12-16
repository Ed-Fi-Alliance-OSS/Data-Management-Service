# Ed-Fi API 8.1.1 release-notes evidence (DMS-1739)

Evidence behind the Ed-Fi API 8.1.1 release notes. Each folder holds the inputs and results for one part of
the work.

| Folder | Contents |
| --- | --- |
| [client-compatibility/](client-compatibility/) | The DMS-1732 release-examples kit from Jira, unmodified, with its [provenance](client-compatibility/PROVENANCE.md) |
| [client-compatibility/additions/](client-compatibility/additions/) | A separate script and transcript for the cases the kit cannot express |
| [client-compatibility/results/](client-compatibility/results/) | Run records, starting with the [8.1.0 baseline](client-compatibility/results/baseline-8.1.0.md) |
| [upgrade/](upgrade/) | [Release dependencies](upgrade/release-dependencies.md) for the final upgrade package (DMS-1766) |
| [upgrade/qualification-order.md](upgrade/qualification-order.md) | Draft order for freezing the runbook, building and qualifying the package, and linking the tested procedure |
| [upgrade/alternate-paths-trace.md](upgrade/alternate-paths-trace.md) | The source of each statement in the runbook's "Deployments this package does not cover" subsection (step 2.7, draft) |
| [upgrade/catalog-checks/](upgrade/catalog-checks/) | A test of the runbook's catalog checks on disposable databases |
| [performance/postgresql-tuning-coverage.md](performance/postgresql-tuning-coverage.md) | PostgreSQL tuning that shipped by 8.1, the engines it affects, the settings that apply at `v8.1.0`, and what the 8.1 documents covered |
| [performance/postgresql-tuning-changelog-trace.md](performance/postgresql-tuning-changelog-trace.md) | The source of each statement in the 8.1.1 changelog's PostgreSQL section (step 3.2) |
| [performance/evidence-inventory.md](performance/evidence-inventory.md) | The performance evidence that exists, kept in separate groups (DMS-1575 spike, Northridge, Indiana, earlier runs), with each figure's workload and environment and the gaps (step 3.3) |
| [performance/applicability-trace.md](performance/applicability-trace.md) | The source of each statement in the 8.1.1 changelog's applicability section (step 3.4) |
| [performance/sqlserver-host-guidance-trace.md](performance/sqlserver-host-guidance-trace.md) | The source of each statement in the 8.1.1 changelog's SQL Server host section (draft) |
| [extensions/ac4-intake.md](extensions/ac4-intake.md) | AC 4 intake: the DMS-1774 gate, METAED-1699 and MetaEd 4.10 availability, related tickets and pending decisions (step 5.1) |
| [publication.md](publication.md) | Where the release notes are published, who approves each destination, and the release order (step 3.6) |

Files under `client-compatibility/kit/` are copies of a Jira attachment and must not be edited. Results are
added as separate files.
