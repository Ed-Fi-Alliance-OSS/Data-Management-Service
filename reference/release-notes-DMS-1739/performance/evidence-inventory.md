# Performance evidence inventory (step 3.3)

This record lists the performance evidence that exists for Ed-Fi API 8.1.1 as of 2026-12-15. It keeps
three groups apart, as the spec requires:

1. the DMS-1575 spike;
2. the Northridge benchmark (DMS-1735, DMS-1746, DMS-1738, with DMS-1737);
3. the Indiana bulk-load rehearsal (DMS-1736, DMS-1749).

A fourth section lists earlier measurements found while building the inventory. They belong to none of the
three groups.

Rules for using this record:

- A figure belongs to the row that produced it. Do not quote a figure without its row's workload, builds,
  engine, hardware, data volume, concurrency, request mix and authorization strategy.
- No figure moves between groups or rows. A spike figure is not a Northridge result, and neither is an
  Indiana result.
- A row with no result says "No result recorded in the sources reviewed as of 2026-12-15". The sources
  reviewed are the ones listed under "Sources read".
- Decision D5 (spec) says the release notes quote only the published DMS-1738 report. This record is
  internal evidence and does not change that.

## Sources read

| Source | What was read | Revision |
| --- | --- | --- |
| Jira DMS-1575 | Description, both comments (2026-10-06, 2026-12-01), attachment list | Read 2026-12-15 |
| `reference/spikes/DMS-1575/stamp-trigger-findings.md` | Summary, Method, Stage 1, Alternatives, DMS against the ODS/API, Defect C, Reads, Not verified, Prototypes | `194ab081c` |
| Jira DMS-1735, DMS-1746, DMS-1738, DMS-1737 | Description, comments, links, status, fix version, sprint | Read 2026-12-15 |
| Jira DMS-1739, DMS-1736, DMS-1749 | Description, comments, attachment list, status, fix version | Read 2026-12-15 |
| Jira DMS-1352 | Description and its one comment, which links the report below | Read 2026-12-15 |
| Confluence "MSSQL ODS v7.3.2 and DMS v8.0.0 Performance Comparison" (page 2864971783) | Opening summary, sections 1, 2 and the start of 6. Sections 3–5 and 7–9 and the appendices were not read | Version 3, 2026-11-06 |
| `eng/performance/dms-1565/README.md` | "Results" up to the PUT latency table | `194ab081c` |
| Jira EDFI-2909 | Checked for resources and volumes only. It names none | Read 2026-12-15 |

Not opened: `DMS-1575-perf-tools.zip` and `DMS-1575-raw-results.zip` (DMS-1575), `IDOE.Customizations.zip`
(DMS-1736), the DMS-1236 PostgreSQL report, and the Confluence backlog page that DMS-1736 cites.

## Inventory

Row IDs are used by the figures sections below. "Findings" means
`reference/spikes/DMS-1575/stamp-trigger-findings.md`.

| Row | Source | Workload | Builds | Engine and version | Hardware and topology | Data volume | Concurrency | Request mix | Authorization strategy | What it does not show |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| **Group 1** | **DMS-1575 spike** | | | | | | | | | |
| S1 | Findings:78–111 (Method), tables at :44–60, :246–252, :361–369, :371–401. DMS-1575 comment of 2026-12-01 | `StudentEducationOrganizationAssociation` with 24 collection rows, four collections nested. Seven scenarios one request at a time, then a closed-loop phase (Findings:84–87) | DMS `df7e23425` (`main`, 2026-11-20; not in `v8.1.0`) plus prototype patches for stage 1, B and A. ODS/API from its `main` branch, not v7.3.2 (Findings:82–83) | SQL Server 2025 and PostgreSQL 18, installed natively on Windows. Patch level not recorded (Findings:80–81) | One developer machine, 8 cores and 16 threads, running load driver, API and database together (Findings:80) | A database that starts empty for each block (Findings:85, :100–101) | 8 closed-loop workers for about 30 seconds per block; 5 alternating blocks per build and engine (Findings:86–89) | Alternating create and update in the loaded phase (Findings:86–87) | `NoFurtherAuthorizationRequired` on both systems (Findings:93) | Northridge or Indiana data; a release or 8.1.1 build; separate tiers (Findings:106–107); PostgreSQL on Linux for the campaign tables (Findings:102–105); the DMS-1019 harness or Volume test (DMS-1575 comment, item 1); p99, deadlock retries, dead tuples (same) |
| S2 | Findings:90–92; Defect C (:464–480) and its SQL Server table (:548–554); Defect E (:576–) and its PostgreSQL table (:592–598) | One root-only resource per block (the three attendance events, `Grade`, `StudentSectionAssociation`): load a million documents, then creates, updates, POSTs of existing documents and deletes | Two comparisons on DMS `df7e23425` with prototype patches. **SQL Server:** DMS with A, B and stage 1, against the same with prototype C added (Findings:548). **PostgreSQL:** DMS with A, B, C and stage 1, against the same with prototype E added (Findings:592). Both tables also have an ODS/API column, built from its `main` branch | SQL Server 2025 for the C comparison, PostgreSQL 18 for the E comparison, both native on Windows as in S1. A repeat of E on PostgreSQL for Linux used a container, asynchronous commit and 200,000 rows (Findings:609–613); its figures are not S2 figures | As S1 | A million documents of the resource under test | 8 workers; one block per cell (Findings:90–92, :808–809) | As in the workload column | As S1 | Indiana's method or volumes. The data is synthetic, with an event for every student every day (Findings:814) |
| S3 | Findings:627–660 (Reads) | Reads on loaded tables: GET by id, pages of 25 and 500, deep page, filters | DMS with A, B, C, E and stage 1 as prototypes; `dms.DocumentCache` off (Findings:629–631) | As S1 | As S1 | `StudentSchoolAttendanceEvent` at a million rows; `StudentEducationOrganizationAssociation` at 200,000 documents (Findings:629–630) | One request at a time, and 8 workers | Reads only | As S1 | Authorization, DocumentCache on, change queries, total counts (Findings:660). One block per cell (Findings:822) |
| S4 | Findings:254–262, :340–351 | The S1 workload | `main`, stage 1, stage 2, stamp triggers disabled | SQL Server and PostgreSQL **in Docker**, where a slow log flush holds throughput down (Findings:340–341) | As S1, with the databases in containers | As S1 | 8 workers; 5 blocks per build | As S1 | As S1 | As S1. Its figures are not comparable with S1's native figures |
| **Group 2** | **Northridge benchmark** | | | | | | | | | |
| N1 | DMS-1735 (Open, fix version 8.1.1, sprint "API Platform Sprint 75") | Environment and data only | v8.1.0, v8.1.1 and ODS/API v7.3.2 are to be compared | SQL Server. Version to be recorded (AC 1) | Fixed-performance VMs. Sizes to be recorded (AC 1) | "Approximately one million synthetic students" (executive summary) | Not applicable | Not applicable | Not stated | **No result recorded in the sources reviewed as of 2026-12-15.** No VM size, SQL Server version, setup link or count comparison is recorded |
| N2 | DMS-1746 (Open, fix version 8.1.1) | Suite-3 volume suite, 30 minutes per step | v8.1.1 release candidate and v8.1.0 at 10, 25 and 50 clients; ODS/API v7.3.2 at 10 clients only | SQL Server, version from N1 | The N1 environment; a larger load generator before the 25- and 50-client steps | The N1 data; one restore per application | 10, 25 and 50 clients, each with one request in flight | POST, PUT and DELETE with no wait. Attendance events at about 4 per second combined, each deleted | Not stated | **No result recorded in the sources reviewed as of 2026-12-15.** Not Indiana's attendance method; no reads (ticket "Out of scope") |
| N3 | DMS-1738 (Open, fix version 8.1.1; report due for the 2027-01-22 release-candidate review) | Suite-3 volume suite for 480 minutes; then the v8.1.1 performance report | v8.1.1 release candidate only. v8.1.0 and ODS/API are compared through N2's 30-minute cells | SQL Server, version from N1 | The N1 environment | A fresh restore of the N1 data; the suite deletes what it creates, so the data does not grow | 10 clients | As N2 | Not stated | **No result recorded in the sources reviewed as of 2026-12-15.** Data growth; Indiana's attendance method and its 10-million-event target; reads under write load (ticket "Out of scope") |
| N4 | DMS-1737 (Open, fix version 8.1.1, in refinement) | Paged reads and change queries on four resources, alone and during attendance writes | v8.1.1 candidate, v8.1.0, ODS/API v7.3.2 | SQL Server, version from N1 | The N1 environment | The N1 data | To be recorded (AC 3) | Reads and change queries; attendance writes by the DMS-1736 method, or a named stand-in | Not stated | **No result recorded in the sources reviewed as of 2026-12-15.** The comment of 2026-12-01 says how much of it is needed for 8.1.1 is still to be decided. Indiana's highest-priority read endpoint is unconfirmed (description) |
| **Group 3** | **Indiana bulk-load rehearsal** | | | | | | | | | |
| I1 | DMS-1739 description | Indiana's pilot is the reference workload: attendance for each student in each class period, in one statewide database | Not applicable | Not stated | Not stated | Not stated | Not stated | Not stated | Not stated | No measurement; it defines the reference workload only |
| I2 | DMS-1736 (Open, fix version **8.2**, label `needs-description`); attachment `IDOE.Customizations.zip` (2026-12-02); comment of 2026-12-02 | Indiana's confirmed submission method, which is a prerequisite and is not confirmed. Today Indiana loads attendance through a custom bulk endpoint | v8.1.1 | SQL Server | The N1 environment | The N1 data. Proposed target: 10 million attendance events per run, split to be confirmed with Indiana (AC 3) | 10, 25 and 50 clients (AC 3) | `studentSchoolAttendanceEvents` and `studentSectionAttendanceEvents`, mix to be confirmed (AC 1) | Not stated | **No result recorded in the sources reviewed as of 2026-12-15.** The method is unconfirmed. The attachment is the source of Indiana's ODS/API customization; the comment says Indiana's plans for re-implementing it on Ed-Fi API v8 are still to be learned. The attachment was not opened |
| I3 | DMS-1749 (Open, Critical, fix version 8.1.1, no sprint) | Simulated high-volume load, by hand or with Suite-3 | Ed-Fi API v8 | Not stated | Not stated | Not stated | Not stated | Not stated | Not stated | **No result recorded in the sources reviewed as of 2026-12-15.** Blocked until EDFI-2909 gives the resources and volumes; EDFI-2909 names neither |
| **Other** | **Earlier measurements outside the three groups** | | | | | | | | | |
| X1 | DMS-1352 (Done); its comment links Confluence page 2864971783, version 3 (2026-11-06), sections 1, 2.1–2.4, 6 | Suite-3 Volume test (also DeepPaging and FilteredRead, not listed here) | ODS/API v7.3.2; DMS `main` at `c51602d56` with ApiSchema 1.0.335, run with the 139 root-to-`dms.Document` foreign keys dropped; one "stamps off" experiment cell. Not an 8.1.0 or 8.1.1 build | SQL Server 2025 CU8 (17.0.4075.5) Developer on Linux, near defaults with RCSI on and simple recovery | Three Azure VMs: Windows Locust load generator; web host Standard_D8ds_v4 (IIS and application tiers); database host Standard_E8ads_v6 with Premium SSD v2 at 3,000 IOPS | Northridge: DMS restored from the Northridge v80 archive and migrated, `dms.Document` 10,577,213 rows, 12.57 GiB data file; ODS Northridge v73, 21.67 GiB | 10 users for 30 minutes (Volume) | The Volume suite's write mix | Not stated in the sections read | Captured 2026-09-25 to 2026-09-27, before the 8.1 and 8.1.1 fixes. The keys-dropped configuration is not what DMS ships. Not the DMS-1735 environment. PostgreSQL cells come from August 2026 on a host the report says changed |
| X2 | `eng/performance/dms-1565/README.md`, "Results" | PUT latency: 50 warm-up and 300 measured PUTs per resource per block, each changing one non-key root column | Baseline `0fd5300f0` against the DMS-1565 change before review | SQL Server 2025 17.0.5005.3 amd64 under emulation in Docker | One Apple Silicon developer host; 5 GB container cap, 3.5 GB buffer pool | The published Northridge v81 SQL Server dataset | Concurrency 1; 12 blocks | PUT only | Not stated | Only the relative change between two builds; the README says absolute milliseconds are not comparable and nothing validates production throughput |

## Figures by row

Each figure is quoted with its row and the line that holds it. Quote none of them outside this row's
context.

### S1 (native collection workload, 8 workers)

- Requests per second, ODS/API / DMS `main` / DMS with stage 1 and B: SQL Server 2,489 / 611 / 1,362;
  PostgreSQL 2,649 / 1,251 / 1,755 (Findings:57–60). Payload strings had near-constant lengths; with varied
  lengths `main` did 171 requests/s on SQL Server (Findings:62–63).
- Per change, on top of the earlier ones: A 146 → about 1,350 when string lengths vary; B 685 → 1,362 on
  SQL Server and 1,500 → 1,755 on PostgreSQL; stage 1 611 → 685 and 1,251 → 1,500 (Findings:44–46, :50–51).
- Database CPU per request, ODS/API / `main` / stage 1 / stage 1 + B: SQL Server 1.03 / 8.82 / 7.66 /
  2.70 ms; PostgreSQL 1.19 / 3.71 / 2.65 / 1.97 ms (Findings:366–369).
- One request at a time, median / p95 per scenario: Findings:371–390. Under load, median / p95 for
  create and update: Findings:393–401.
- The machine's speed moved by 7–10% between sessions, and differences under about 5% are not resolvable
  (Findings:110–111).

### S2 (million-row root-only blocks)

- Defect C, SQL Server, DMS with A, B and stage 1 → with prototype C added: 2,083–2,226 → 2,936–3,117
  requests/s loading a million attendance events (Findings:47; per resource, with the ODS/API column,
  Findings:548–554). The natural-key lookup cost 0.5–0.7 ms per POST with A, B and stage 1, up to 20 ms on
  `main`; the ODS/API's check 0.016 ms (Findings:473–476).
- Defect E, PostgreSQL, DMS with A, B, C and stage 1 → with prototype E added: 2,614–3,315 →
  3,246–3,690 requests/s loading a million rows of root-only resources (Findings:48; per resource, with the
  ODS/API column, Findings:592–598).

### S3 (reads on loaded tables)

- Median milliseconds and 8-worker requests per second, ODS/API then DMS, by read and table:
  Findings:633–647. Example: GET by id on the attendance table, SQL Server, 0.47 / 0.80 ms (Findings:635).

### S4 (Docker campaign)

- Requests per second, `main` / stage 1 / stage 2 / triggers disabled: PostgreSQL 499 / 540 / 528 / 578;
  SQL Server 258 / 318 / 323 / 342 (Findings:343–346).

### N1–N4, I1–I3

- None. The sources reviewed record no result for these rows as of 2026-12-15.
- DMS-1746 states two utilization figures from an earlier environment: "The current 4-vCPU machine averages
  45% CPU at 10 clients, the same headroom as the database host (42%)". The ticket does not say which run
  produced them. They are planning context for N2, not N2 results.

### X1 (DMS-1352, SQL Server Volume, 10 users, 30 minutes)

- Successful requests per second at client mean latency: ODS/API 1,217.5 at 7.35 ms; DMS `main` with the
  document keys dropped 1,037.2 at 8.71 ms; the same with its stamp triggers disabled 1,213.7 at 7.34 ms
  (report opening summary and section 6).
- Database CPU per 1,000 successful Volume requests: ODS/API 1.65 core-seconds; DMS 3.21; DMS with stamps
  disabled 2.42 (report opening summary).
- The DMS-1575 description quotes the X1 figures (1,037.2, 1,213.7, 8.71 ms, 7.34 ms, 3.21 and 2.42
  core-seconds) and attributes them to a "DMS-1236 SQL Server comparison report". The values and capture
  dates (2026-09-25/26) match the DMS-1352 page. They are X1 figures, not S1 figures.

### X2 (DMS-1565, PUT latency)

- Median ms, baseline → changed: sessions 11.63 → 5.29; courseOfferings 9.10 → 5.45; sections 9.37 →
  5.35 (README "PUT latency" table). Relative comparison only.

## Evidence gaps

1. **The sources reviewed record no 8.1.1 result as of 2026-12-15.** The spike measured `df7e23425` with
   prototype patches, not the merged DMS-1721 to DMS-1724 stories. X1 and X2 predate 8.1.1. The tickets
   behind N1–N4 and I1–I3 record no result.
2. **The Northridge environment is undefined.** DMS-1735 records no VM size, SQL Server version, database
   settings or setup link yet, so N2–N4 have no hardware or engine version to cite.
3. **No authorization strategy is stated for any Northridge or Indiana row.** The spike used
   `NoFurtherAuthorizationRequired`. X1's sections read do not state one. This dimension is therefore
   missing for the applicability guidance in step 3.4.
4. **Indiana's method is unconfirmed.** DMS-1736 is in fix version 8.2, labelled `needs-description`, and
   makes confirmation a prerequisite. DMS-1749 is blocked on EDFI-2909, which gives no resources or
   volumes. The attachment with Indiana's ODS/API customization was not opened.
5. **The Northridge plan specifies SQL Server only.** DMS-1735, DMS-1746, DMS-1738 and DMS-1737 name SQL
   Server, and so does DMS-1736. DMS-1749 does not state an engine. In the sources reviewed, the only
   PostgreSQL figures are the spike's (on Windows, S1–S4, plus the Linux repeat of E) and X1's August 2026
   cells, which this inventory does not list.
6. **Engine patch levels are missing for the spike.** The findings say SQL Server 2025 and PostgreSQL 18
   without a cumulative update or minor version.
7. **Partly read sources.** Of the DMS-1352 page, only the summary and sections 1, 2 and the start of 6 were
   read. The DMS-1236 PostgreSQL report, the Confluence backlog page and the raw-results archives were not
   opened.

## Corrections to the spec

- **F4** says the only measured figures are from the DMS-1575 spike. Two earlier sources also hold
  measured figures: X1 (DMS-1352, Northridge data on SQL Server, 2026-09) and X2 (DMS-1565, Northridge v81
  on one host, relative only). Neither is an 8.1.1 result. F4's description of the spike is otherwise
  confirmed by Findings:80–87.
- **F4** places DMS-1749 in the Indiana group. Its fix version is 8.1.1, while DMS-1736's is 8.2.
