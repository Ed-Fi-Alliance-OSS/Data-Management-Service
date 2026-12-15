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
| [upgrade/catalog-checks/](upgrade/catalog-checks/) | A test of the runbook's catalog checks on disposable databases |

Files under `client-compatibility/kit/` are copies of a Jira attachment and must not be edited. Results are
added as separate files.
