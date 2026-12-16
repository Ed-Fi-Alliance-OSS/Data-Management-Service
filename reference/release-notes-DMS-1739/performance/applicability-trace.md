# Applicability section of the 8.1.1 changelog: statement trace (step 3.4)

This record traces each statement in "Judging whether published performance results apply to your
deployment" in `docs/changelog/8.1.1.md` to its source.

- Statements about Indiana's workload are quoted from Jira, as read on 2026-12-15. Jira uses curly
  apostrophes (’); the changelog uses straight ones.
- Statements about 8.1.1 changes come from the changelog's own entries and from the DS 5.2 DDL fixture
  at `194ab081c` (`src/dms/backend/Fixtures/authoritative/ds-5.2/expected/pgsql.sql`).
- The section contains no performance figure (decision D5). Its numbers are versions and Data Standard
  names only.

## Status statements

| Statement | Source |
| --- | --- |
| The v8.1.1 performance report is pending (DMS-1738) | DMS-1738: status Open, no attachment, no report link (read 2026-12-15); evidence inventory row N3 |
| How Indiana will submit attendance to 8.1.1 is not confirmed | DMS-1736 AC 1: "Document Indiana’s confirmed submission method … This confirmation is a prerequisite for building the test." Status Open, label `needs-description` |
| DMS-1736 is planned for Ed-Fi API v8.2 | DMS-1736 fix version "Ed-Fi API v8.2" |
| The planned 8.1.1 benchmark has not established parity with Indiana's workflow | DMS-1738 Out of scope, second item: its report "states that parity with Indiana's bulk workflow is unverified"; DMS-1746 Out of scope, first item |
| A cell marked "Rehearsal plan" describes the load test DMS-1736 proposes, not Indiana's deployment | DMS-1736 description and AC 1–3 describe a test to build ("Build a repeatable load test that follows the confirmed method") on "the fixed-performance SQL Server environment" of DMS-1735. Status Open (re-read 2026-12-15, updated 13:58 CST) |

## Quotations

| Changelog text | Ticket | Field |
| --- | --- | --- |
| "Indiana's pilot is the reference workload. It collects attendance for each student in each class period in one statewide database." | DMS-1739 | Description, first paragraph |
| "Indiana DOE loads millions of attendance records through a custom bulk endpoint today" | DMS-1736 | Description, first paragraph |
| "A test through the standard Ed-Fi API endpoints represents Indiana's workload only if Indiana confirms it will use them." | DMS-1736 | Description, first paragraph |
| "is a prerequisite for building the test" | DMS-1736 | AC 1 |
| "That does not represent a bulk attendance load." | DMS-1746 | Out of scope, first item |
| "states that parity with Indiana's bulk workflow is unverified." | DMS-1738 | Out of scope, second item |
| "The suite deletes every record it creates, so the database stays at its starting size." | DMS-1738 | Out of scope, first item |
| "How much do paged reads and change queries slow down while Indiana's class-period attendance records are being written to that same database?" | DMS-1737 | Description, first paragraph |

## Comparison table, reference-workload column

The column is headed "What the tickets say about the reference workload". The first two cells are
labelled "Rehearsal plan" because DMS-1736 names them for the proposed test, not as properties of
Indiana's deployment. The section makes no claim about the engine Indiana's deployment uses.

| Cell | Source |
| --- | --- |
| Resources (rehearsal plan): `studentSchoolAttendanceEvents` and `studentSectionAttendanceEvents`, mix not yet confirmed by Indiana | DMS-1736 AC 1: the confirmed method is to include the "expected mix of `studentSchoolAttendanceEvents` and `studentSectionAttendanceEvents`"; AC 3: "Confirm the split with Indiana" |
| Engine (rehearsal plan): the test loads attendance into SQL Server | DMS-1736 description: "confirm how it plans to submit attendance on that version, then measure how quickly and reliably that approach loads attendance into SQL Server"; AC 2: "the fixed-performance SQL Server environment" |
| Hardware and tier layout: not stated | DMS-1739, DMS-1736, DMS-1737 and DMS-1749 name no Indiana hardware |
| Data volume: one statewide database | DMS-1739 description |
| Concurrency: not stated | The clients in DMS-1736 AC 3 are a test plan, not Indiana's own concurrency |
| Request mix: a custom bulk endpoint today | DMS-1736 description |
| Authorization strategy: not stated | No ticket states one (evidence inventory, gap 3) |

The "What to find in a published result" column lists the dimensions that step 3.4 of the spec names.
It makes no claim about any run.

## 8.1.1 changes that apply to an attendance write

| Statement | Source |
| --- | --- |
| SQL Server write parameters are declared from their columns, for every POST, PUT and DELETE (DMS-1721) | Changelog entry "On SQL Server, a repeated write reuses one cached query plan" (line 416): "Every parameter of a POST, PUT or DELETE is now declared from the type and size of its column" |
| The SQL Server POST existing-document check applies when a natural key holds a reference or a descriptor (DMS-1724) | Changelog entry at line 482: "When a resource's natural key holds a reference or a descriptor" |
| Both attendance resources' keys hold both | DDL fixture: `UX_StudentSchoolAttendanceEvent_NK` (line 8025) holds `AttendanceEventCategoryDescriptor_DescriptorId` and `School_DocumentId`, `Session_DocumentId`, `Student_DocumentId`. `UX_StudentSectionAttendanceEvent_NK` (line 8201) holds the descriptor and `Section_DocumentId`, `Student_DocumentId` |
| One `ContentVersion` per document per transaction, normally, when a write changes a collection table (DMS-1723) | Changelog entry at line 490: "used to allocate one for every statement that changed a collection or extension table" |
| The DMS-1723 change applies only where the updated stamping triggers are installed; an existing database keeps its old triggers until it is reprovisioned or the generated trigger DDL is run again | Changelog entry at line 490, sentence at line 498: "An existing database keeps its old triggers until it is reprovisioned or the generated trigger DDL is run again." Release dependencies (`upgrade/release-dependencies.md`, line 65): DMS-1723 (`0717e6c45`) changed the stamping DDL on both engines |
| `studentSectionAttendanceEvent` has a class-period collection table; `studentSchoolAttendanceEvent` has none in DS 5.2 without extensions | DDL fixture: `edfi.StudentSectionAttendanceEventClassPeriod` (line 8206). No `edfi.StudentSchoolAttendanceEvent*` child table follows `edfi.StudentSchoolAttendanceEvent` (line 8001) |
| Property names in any letter case, for every resource POST and PUT (DMS-1732) | Changelog entry at line 344: "Resource and descriptor POST and PUT accept schema property names in any letter case." |
| A result measured on 8.1.0 measures different code for these writes | The four changes are 8.1.1 changes: each entry is in `docs/changelog/8.1.1.md`, and none is in `8.1.0.md` |

## Not in the section

- No figure from the DMS-1575 spike or from the historical sources X1 and X2 (D5).
- No statement about Indiana's concurrency, hardware or authorization, because the tickets state none.
- Changes whose entries describe reads (DMS-1694, DMS-1722), and changes that apply only through a
  profile (DMS-1747).
