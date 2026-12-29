# DMS-1781 · Evidence for the OneRoster ADR

[Investigation](https://edfi.atlassian.net/browse/DMS-1781) · [DMS-1417 decision](../../adr-oneroster-support-DMS-1417.md#evidence-and-limits) · [DMS revision 80335adf1](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/tree/80335adf1b0d9336bbb2d9aa61f7f39dd8c11097)

On 21 December 2026 the spike tested three questions. Can DMS bind the same logical rule
to different installed models? Can a hidden district affect a visible roster? What does
checking current membership cost when reading stored data?

**The hosts served the Ed-Fi API.** The study used synthetic records, test identities and
simulated application and catalog inputs. It ran experimental roster queries separately.
The spike favored live reads for freshness. The ADR subsequently chose scheduled refreshes
to preserve import windows, subject to limits on the age of access data.

## What ran

PostgreSQL 18.6 and SQL Server 2025 CU11 ran on Linux with .NET SDK 10.0.102. The
[105 existing tests](controls.csv) passed, 51 on PostgreSQL and 54 on SQL Server. They cover
[routing][routing], [parent authorization][parent], [snapshot availability][snapshot] and
[people relationships][people]. Three large organization-list tests apply only to SQL
Server. To repeat those controls, use the pinned revision and
[isolated integration test setup][setup] with both engines.

```bash
dotnet test src/dms/tests/EdFi.DataManagementService.Tests.Integration \
  --filter 'FullyQualifiedName~DerivativeRouting|FullyQualifiedName~DerivativeParentAuthorization|FullyQualifiedName~SnapshotUnavailable|FullyQualifiedName~PeopleRelationshipGetMany'
```

An additional 18 temporary NUnit cases passed. [HTTP counts by case and status](http.csv)
cover 2,010 exchanges including expected errors. For instance, supplying a OneRoster
scope URI alone to the Ed-Fi claim-set resolver produced a security configuration error
(500). That experiment used a simulated principal. It did not test token issuance.

| Case group | Per engine | Data Standards | Evidence |
| --- | ---: | --- | --- |
| Mapping and changes | 4 | 5.2 and 6.1, core and Sample | [Titles and timestamps](changes.csv) |
| Shared people | 2 | 5.2 and 6.1 core | [Restricted results before and after an edit](access.csv) |
| Grants and membership | 2 | 5.2 and 6.1 core | [HTTP totals and SQL visibility](grants.csv) |
| Routing | 1 | 6.1 core | [Store markers and copy checks](#routing-and-origin) |

The temporary host fixtures and timing driver were discarded after the run. The CSV files
contain selected observations from that run. The [database scripts](#replaying-the-database-comparison)
reproduce the comparison queries independently. They do not recreate the temporary hosts.

## Mapping and changes

Use ApiSchema packages 1.0.335 and relational mapping version v3. The test binder followed
Section → CourseOffering → Course through the installed MappingSet. The emitted query below
uses shorter aliases and the test school's literal ID.

```sql
SELECT s."SectionIdentifier",
       COALESCE(NULLIF(TRIM(o."LocalCourseTitle"), ''), NULLIF(TRIM(c."CourseTitle"), ''))
FROM edfi."Section" s
JOIN edfi."CourseOffering" o ON s."CourseOffering_DocumentId" = o."DocumentId"
JOIN edfi."Course" c ON o."Course_DocumentId" = c."DocumentId"
WHERE CASE WHEN s."CourseOffering_DocumentId" IS NOT NULL THEN s."SchoolId_Unified" END = 111
ORDER BY s."SectionIdentifier";
```

School 111 offered Course MA twice in fall 2026. Section S1 lacked a local title and S2
had `Local`. Renaming the Course from Algebra to Algebra I changed S1's output only. Both
Section timestamps stayed fixed. The latest timestamp over Section, offering and Course
advanced for both. The test used a school-owned Course. District-owned Course authorization
still needs validation.

The same logical ethnicity rule returned false at school 111 and true at 222 for one
student. The source was StudentEducationOrganizationAssociation in 5.2 and StudentDemographic
in 6.1. The binder rejected the old path on 6.1. These cases exercised scalar fields and
required root references only.

## Who can change the result?

District A (910) owned school 111 and B (920) owned 222. Students `a1` and `a2` attended A,
`b1` attended B, and `shared` attended both. Staff member `staff1` worked at both. The query
kept a row per person and organization, matching student facts to school associations and
staff facts to assignments. In 6.1 it joined staff directory and code by staff **and**
organization. The 5.2 test omitted unscoped staff email and code.

The following 6.1 query shows how the test restricted the first page to district A.
It uses the DMS fixture schema. The standalone timing scripts below use a smaller model.

```sql
SELECT *
FROM (
    SELECT person, MAX(flag) AS flag, MAX(email) AS email, MAX(ident) AS ident,
           COALESCE(MAX(email), person) AS label
    FROM (
        SELECT *
        FROM (
            SELECT a."Student_StudentUniqueId" AS person, a."EducationOrganization_EducationOrganizationId" AS org,
                   CAST(a."HispanicLatinoEthnicity" AS int) AS flag,
                   CAST(NULL AS varchar(150)) AS email, CAST(NULL AS varchar(120)) AS ident
            FROM edfi."StudentDemographic" a JOIN edfi."StudentSchoolAssociation" b
              ON a."Student_DocumentId" = b."Student_DocumentId"
             AND a."EducationOrganization_EducationOrganizationId" = b."SchoolId_Unified"
            UNION ALL
            SELECT s."Staff_StaffUniqueId", s."EducationOrganization_EducationOrganizationId",
                   NULL, e."ElectronicMailAddress", i."IdentificationCode"
            FROM edfi."StaffEducationOrganizationAssignmentAssociation" s
            LEFT JOIN edfi."StaffDirectory" d ON d."Staff_DocumentId" = s."Staff_DocumentId"
             AND d."EducationOrganization_DocumentId" = s."EducationOrganization_DocumentId"
            LEFT JOIN edfi."StaffDirectoryElectronicMail" e ON e."StaffDirectory_DocumentId" = d."DocumentId"
            LEFT JOIN edfi."StaffIdentificationCode" i ON i."Staff_DocumentId" = s."Staff_DocumentId"
             AND i."EducationOrganization_DocumentId" = s."EducationOrganization_DocumentId"
        ) f
        WHERE org IN (SELECT "TargetEducationOrganizationId"
                      FROM auth."EducationOrganizationIdToEducationOrganizationId"
                      WHERE "SourceEducationOrganizationId" IN (910))
    ) v
    GROUP BY person
) g
ORDER BY label, person OFFSET 0 ROWS FETCH NEXT 2 ROWS ONLY;
```

For an A-only reader, restrict those rows to A's schools before grouping by person. The
test used the maximum numeric ethnicity flag and email and code values, sorted by email
or person ID, then ID. These reducers exposed interference between districts. They do
not define production mappings.

Change only B's ethnicity for `shared` from true to false and its 6.1 staff email and code
from `z@example.org` and `Z9` to `0@example.org` and `A1`. The test counted true flags
and separately read unfiltered pages of two people.

| Order of operations for A | True count before → after | First page before → after on 6.1 |
| --- | --- | --- |
| Restrict facts, then group | 0 → 0 | a1, a2 → a1, a2 |
| Group all facts, then select visible people | 1 → 0 | a1, a2 → staff1, a1 |

The second control also leaked B's email and code. Only its outcomes were retained.
The count changed on 5.2 as well. Applying permissions after grouping lost the organization
needed to exclude the hidden contributions.

### Changing a grant versus deleting a relationship

Narrowing the same simulated client's grant from both districts to A reduced the HTTP
student count from four to three on both databases as soon as the request received that
assignment. Restore both grants and delete only the school association for `b1` on the
primary. The primary returned three students and the older copy returned four. The unrefreshed table
on the primary also retained `b1`. Checking stored person and organization keys against
the current relationship on the primary excluded `b1`. Checking the old copy alone
could not detect the removal. This test did not measure CMS propagation or consent changes.

## Routing and origin

Three independently seeded databases had the same effective schema hash. Ordinary Ed-Fi
reads returned `Primary1` on the primary, `Report1` and `Report2` with the reporting database
configured as replica, and `FixtureC` when the unrelated database was configured instead.
A write with the replica configured reached only the primary. A separate simulation rejected
the unrelated database by checking its assigned parent before reading markers.

A physical copy test used just the generated DMS identity table and a revision marker.
A PostgreSQL template clone and a SQL Server database snapshot kept their source's
`SourceIdentity` when only the primary advanced from revision 1 to 2. Schema compatibility,
origin and freshness therefore answer different questions.

## Replaying the database comparison

Use a new, empty scratch database on each engine. Run [postgresql.sql](postgresql.sql)
with `psql -X -d <scratch> -f postgresql.sql` or [sql-server.sql](sql-server.sql) with
`sqlcmd -b -d <scratch> -i sql-server.sql` using the appropriate connection options.
SQL Server needs compatibility level 170 to match the study. The scripts wrap the recorded
setup and count/page queries in a transaction, run a membership check and roll back.
They show results for a single pass. Use the [recorded samples](timings.csv) for timings.

- The synthetic model has 10,000 people. School 111 has IDs 1–6,000 and 222 has 4,001–10,000.
  The refreshed table stores 12,000 person and school pairs. Each query restricts by district
  before grouping. The recheck matches both person and school against current membership.
- Each query for A should return 6,000 people and the same 50 IDs at offset 100, starting
  at 3784 and ending at 2532 in label order. Change `district IN (910)` to
  `district IN (910,920)` throughout to read both districts and expect 10,000.
- The final check removes B's memberships for shared 4001 and B-only 6001. Across both
  districts the stored table still returns 10,000 people. Rechecking returns 9,999.
  That check alone cannot detect a newly suppressed field on a continuing membership.

### Recorded count and page times

One client ran the four variants in rotation, advancing the starting variant each round.
After five warmups it measured 30 rounds per configuration and grant on a persistent
connection. Each sample spans the count and page statements through fetching results,
without concurrent writes. The table shows median milliseconds for A. RCSI means SQL
Server read committed snapshot. The CSV also includes both districts together.

| Configuration | Live joins | Ordinary view | Refreshed table | Table with membership recheck |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 7.00 | 7.07 | 4.40 | 6.81 |
| SQL Server, RCSI on | 15.53 | 15.79 | 8.75 | 14.66 |
| SQL Server, RCSI off | 18.65 | 18.53 | 10.26 | 17.35 |

The run used a Core Ultra 9 275HX, 62 GiB of RAM, local containers, psycopg 3.3.10 and
pymssql 2.4.8. The queries used explicit binary ordering because the default SQL Server
collation changed page membership for B. Only ASCII inputs were tested. The measurements
exclude HTTP, authentication, serialization, scheduled publication and concurrent imports.
They cannot predict production throughput or the cost of checking a remote source.

[routing]: ../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/DerivativeRoutingScenario.cs
[parent]: ../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/DerivativeParentAuthorizationScenario.cs
[snapshot]: ../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/SnapshotUnavailableScenario.cs
[people]: ../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/Scenarios/PeopleRelationshipGetManyStudentScenario.cs
[setup]: ../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md
