# Resource mappings and identity

[Design overview](README.md) · [Compiler](mappings.md) · [Source access matrix](security.md#source-access-matrix)

The seven projections supply all [12 collections](protocol.md#operation-catalog). These rules
apply to authorized facts before consumer filtering. The [OneRoster information model][model]
defines required fields and cardinalities. The [ODS/API mappings][ods] establish the Ed-Fi
baseline. The examples below define proposed DMS behavior when those mappings leave a choice.

## Identity and references

Use one named rule for each public identity. Reuse that rule for items, links, references
and subsets. Internal document IDs are useful join keys but cannot appear in the public ID.
Use the ODS/API convention of a lowercase hexadecimal MD5 digest of the UTF-8 rendering of
the following components joined by a literal hyphen. This is an opaque compatibility identifier
and conveys no authority. Preserve text exactly except where `lower` is shown, using invariant
lowercasing. Use unpadded decimal integers and ISO `yyyy-MM-dd` dates.

| Identity | Components in order |
| --- | --- |
| Organization | Education organization ID |
| District year | LEA ID, school year |
| Session | School ID, school year, session name |
| Course | Owning education organization ID, course code |
| Section | lower(local course code), school ID, school year, lower(section identifier), lower(session name) |
| Student user and Demographics | `STU`, student unique ID, school ID |
| Staff user | `STA`, staff unique ID, school ID |
| Contact user | `PAR`, contact unique ID, selected school ID |
| Student enrollment | lower(student unique ID), all five Section components, begin date |
| Staff enrollment | `STA`, lower(staff unique ID), all five Section components, begin date |

A student enrolled at schools 10 and 20 has two records. Re-enrollment at 10 retains the
same student-at-10 key. Each Demographics row and each Enrollment's user reference use
the matching school key. Separate section associations with different begin dates have
different Enrollment keys. Use the components themselves when embedding a Section key in
an Enrollment input.

Access changes alone can alter a contact's selected school and `sourcedId`. A change to
the mapped Section key changes the Class ID and its Enrollment IDs. Compare full reads
to find new and missing IDs. A missing ID alone does not establish deletion.

Use typed source keys to distinguish identities before rendering. Collapse duplicate inputs
only for the same logical object. Detect competing objects that produce one public ID, reject
the ambiguous publication and report the affected rule. Never choose by insertion order.
Require stable, unrecycled source identifiers. If a deployment reuses source keys for different
objects, escalation and remediation are necessary before migration. A pure formula cannot
detect historical reuse after deletion. This includes distinct keys that format identically,
such as Section and Session pairs `(A-B, C)` and `(A, B-C)` with all other inputs equal.
Do not introduce an ID registry in the initial design.

Use deterministic formatting on both engines. Historical ODS/API SQL Server truncation of
long 5.2 course codes, differing encodings and session-dependent date formatting may produce
migration differences. Document these exceptions. Follow the [small ODS/API-only check](operations.md#identifier-compatibility).
There is no legacy crosswalk or second reference target for ID compatibility.

## Shared record rules

- Emit `status = active` for published rows. Source deletion or lost visibility can remove
  a record. Never infer a deletion solely from a missing page or an ended enrollment.
- Derive [`dateLastModified`](protocol.md#query-pipeline) from the designated record's
  [root stamp](../../../docs/RELATIONAL-BACKEND.md#stored-stamps-and-tracked-change-tables).
  Never substitute refresh time. A reference or descriptor change can alter the result
  without advancing that stamp.
- As with [Ed-Fi profiles](../../../src/dms/core/EdFi.DataManagementService.Core/Profile/ReadableProfileProjector.cs#L94-L102),
  reading a record includes its stamp unless explicitly restricted. Editing an omitted
  property can advance the stamp. Only authorized stamps contribute to a maximum.
  Withhold a row with no authorized timestamp.
- Check required values, IDs and references before field selection. Omit missing optional
  values, empty optional collections and references to hidden targets. Validate visibility
  against the source facts captured for this request. A later read of another collection
  may use newer data.
- Where the Node.js mapping exposes `metadata.edfi`, allow only the corresponding resource
  name, readable natural key fields and visible organization ID. Omit metadata that would
  reveal a restricted key. Keep credentials, document keys and operational state private.
- Pass through Session and section association dates unchanged, as ODS/API does. Keep an
  absent Enrollment end date absent. Document the source's end-date convention for consumers.
  See [known compatibility gaps](#known-compatibility-gaps).

## Organizations

Project one **Org** per School, LocalEducationAgency or StateEducationAgency. Use
`nameOfInstitution`, the numeric ID as a string for `identifier`, and respectively
`school`, `district` or `state` for `type`. Use the organization's own modification stamp.
Follow School → LEA → SEA references where present. Emit visible direct parents and children
only, ordered by public ID. Never infer sibling access from a shared parent. An authorized
school can remain visible without a parent link. Schools selects only school rows.

## Academic sessions

Project one **AcademicSession** per school Session. Use the term descriptor's code as
`title`, its translation as `type`, the Session dates, ending school year and Session stamp.
Require a mapped type and an end date on or after the start date. Terms selects `term` and
GradingPeriods selects `gradingPeriod`. A semester remains available in AcademicSessions.

Also derive one [district `schoolYear`](security.md#district-school-years) per LEA and
ending year. Within each authorized school and year take the first and last instructional
CalendarDate across calendars using the translated calendar events. Use the most frequent
first and last days across those schools, breaking ties toward the earlier date on both
engines. Use the selected last instructional day as `endDate` without adding a day. Title
year 2027 as `2026-2027`. Use the maximum authorized Session stamp from those schools for
that year. Set a Session's `parent` only when the district year is visible.

Check the selected dates together because they can come from different calendars. If the
end precedes the start, or if dates, district or stamp are unavailable, omit the district
year and its links (`Session.parent` and `Course.schoolYear`). Keep otherwise eligible
Sessions and Courses. Equal start and end dates are valid.

## Courses

Project one **Course** per owning organization and course code. Require `courseTitle` and
`courseCode`. Use the Course stamp. Apply the [Course Read policy](security.md#ancestor-owned-courses)
even when the owner is outside the caller's roster. Include `org` only if the owner is
independently visible. See the [compatibility gap](#known-compatibility-gaps).
Find the latest year among visible offerings of that exact Course.
For an LEA or school owner, set `schoolYear` to the corresponding visible district year
even if the district Org is hidden. Omit the link for a state-owned Course or an unavailable
year. Repeated codes in two districts must never share offerings.

## Classes

A **Class** starts at one Section. Resolve the full CourseOffering reference, then its Course,
School and Session. Joining by section identifier alone can mix two schools or years.

| OneRoster field | Rule |
| --- | --- |
| `sourcedId`, `dateLastModified` | Section key and Section stamp. A Course-only change can leave the timestamp unchanged. |
| `title` | Trim the visible local course title. For missing, hidden or whitespace-only text, use the visible Course title. Withhold a Class with no usable title. |
| `classCode`, `classType` | Local course code and `scheduled`. |
| `course`, `school` | Required references to the mapped Course and School. The Course must be visible even when the local title wins. |
| `terms` | Link to the offering's school Session in `/academicSessions`. Never substitute a synthetic district year. If the Session is missing, hidden or unmapped, withhold the Class and its Enrollments. |
| `location`, `periods` | Read the visible classroom identification code and distinct class period names from the Section references. Sort period names deterministically before sorting classes by the first period. |

Keep the [Ed-Fi translations][term-mappings] for Class references. Quarter maps to `term`,
Semester to `semester`, Trimester to `gradingPeriod` and Year Round to `schoolYear`.
All four remain eligible for `Class.terms`. Only `term` appears in `/terms`.

For example, a Section with a blank local title and Course title Algebra publishes Algebra.
A Course rename appears once the reader sees the next Class publication. A Section with
a visible local title keeps it. Both disappear for a caller that loses access to the
required Course.

## Users

### Record selection

| Branch | Row and role rule |
| --- | --- |
| Student | One row per distinct Student and School joined through StudentSchoolAssociation. Role `student`. Rank primary-school flag first, then latest entry date, then lowest school ID. |
| Staff | One row per Staff and School through StaffSchoolAssociation. Prefer a mapped assignment at the school, then at its LEA. Break ties in stable vocabulary order. Rank schools by most recently created visible school association, then lowest school ID. |
| Contact | Join Contact through visible StudentContactAssociation and student school links, regardless of relationship type. Emit one user per contact. Select the school for its key by latest visible student entry date, then lowest school ID. |

Use `teacher` as a fallback only when classification inputs are readable, no visible school
or LEA classification maps and the caller can read a StaffSectionAssociation for **this
staff member at this school**. Teaching at B cannot establish a role at A. Omit unresolved
staff-school rows and their roles before ranking. A mapped role needs no section evidence.

Each school-specific student or staff row carries the person's roles across all eligible
visible schools in that branch. Mark the top-ranked school's role `primary` and the others
`secondary`. Omit `primaryOrg`. For contacts, mark the `parent` role `primary` at every
linked visible school. Omit `agents` on both students and contacts. Deduplicate roles by
school and role, then order by school ID and role.

Recompute the [contact key][behavior] using only visible links. Suppress people with
no eligible school or required role. This excludes unassigned people who can appear
in an unrestricted Node.js roster.

### Fields and precedence

- Map `givenName` from first name and `familyName` from last surname. Use the visible middle
  and preferred names where present. Require a visible role with organization, both names
  and `enabledUser` (the string `true`). Use the person root stamp. Set `identifier` to
  the source unique ID and include its typed entry in `userIds` when allowed.
- Take additional identifiers only from eligible sources. Keep identifying system and value
  together. Deduplicate and order by system and code. For students select the latest visible
  school entry grade at that school, with descriptor code as the tie-breaker.
- For email, discard inaccessible facts and suppressed addresses **before ranking**.
  Prefer the row's school, then an eligible ancestor. Within a level prefer Home/Personal
  for students and Work for staff, then type and address. The 5.2 staff association has
  no email type. At equal organization priority, use the first address in ascending order
  regardless of contact type or title. For contacts require a primary address explicitly
  marked publishable. Student and staff candidates allow an unset
  suppression flag where the source permits it. Never fall back to a different district.
- Use the selected address for `email` and `username`. With no publishable address omit
  email and keep the ODS/API empty username convention. Do not populate passwords.
  Apply restrictions to filter, sort and metadata paths too.

| Source | 5.2 | 6.1 |
| --- | --- | --- |
| Student email | StudentEducationOrganizationAssociation | StudentDirectory |
| Student local IDs | StudentEducationOrganizationAssociation | StudentIdentificationCode with its organization |
| Staff email | StaffEducationOrganizationContactAssociation for scoped addresses. Exclude unscoped Staff email. | StaffDirectory with its organization |
| Staff identification codes | Exclude unscoped Staff codes | StaffIdentificationCode with its organization |
| Contact email | Require Contact Read, an authorized relationship and a publishable primary address permitted by applicable profiles. | Same rule |

In 5.2, editing an omitted `Staff.electronicMails` entry can advance a readable Staff
record's timestamp and affect timestamp queries. The address stays hidden. In 6.1,
changing a separate StaffDirectory record at B leaves an A-only caller's values, timestamps,
order, filters and totals unchanged, even if B has the only Work address.

## Demographics

Emit at most one record per visible student-school user identity. Require the separate
Demographics scope. Do not require a simultaneous Users OAuth grant. Require source access
to establish the student and school and to read the applicable demographic resource.

1. In 5.2 select race and ethnicity from StudentEducationOrganizationAssociation. In 6.1
   use StudentDemographic. Keep student and source education organization together.
2. Prefer that school's visible facts, then the nearest eligible ancestor for a missing
   property. Never borrow a sibling school's value. At equal priority, omit a conflicting
   scalar and count the conflict. A visible `false` value is present.
3. Within the selected level, union distinct mapped race categories. Emit the five race
   flags and derive `demographicRaceTwoOrMoreRaces` from the distinct categories. Omit the
   race flags when no usable evidence exists. Preserve unknown ethnicity by omission.
4. Map permitted birth date, birth sex translation, country, state abbreviation and city
   from Student. Restrict descriptor inputs too. Omit unsupported optional values.
5. Use the maximum of the visible Student and selected demographic source stamps. A student
   with no permitted demographic or birth information contributes no demographics row.

For a student at A and B with ethnicity recorded as false at A and true at B, A's row
remains false and B's true. This differs from the reference's person-wide aggregation.
The difference prevents a hidden organization changing another school's result.

## Enrollments

Union StudentSectionAssociation and StaffSectionAssociation. Resolve each **Enrollment**
to the visible Class, its School and the corresponding school-specific User. All three
references are required. Use the association's own timestamp and begin date. Preserve
an absent end date and retain ended associations with their end date while they exist.

Use `student` and `teacher` for the two roles. Set student `primary` to the string `false`
for compatibility. For teachers translate ClassroomPositionDescriptor, defaulting to
`false` when no mapping exists. Flag overlapping primary designations for data review.
Suppress an association missing a required identity input or visible target. Joining a
student to a Section at B never grants access to B through a separate enrollment at A.

## Known compatibility gaps

Test these initial choices explicitly and report the gaps during certification review.
Review the impact on existing imports with consumers before applying the
[deferred mapping corrections](backlog.md#deferred-stories).

| Initial behavior | Effect on consumers | Possible correction |
| --- | --- | --- |
| Omit `Course.org` when the owner is hidden. [ODS/API][courses] and the [DMS port][port-courses] supply the link. | The [original model][original-owner] allowed omission. The [current model][current-model] and [REST binding][current-binding] require it. Some consumers may reject the Course. | If needed, consider narrowly authorizing the owner Org. Withholding the Course would also remove dependent Classes and Enrollments. |
| [Students][students] and [staff][staff] have one primary role across schools. | [OneRoster requires one primary role per organization][role]. A consumer looking for the primary role at a second school finds none. | Mark one role primary at each school and use the optional [`primaryOrg`][primary-org] for the ranked school. |
| [All linked contacts][contacts] appear as parents without student links. | A guardian or emergency contact can be mislabeled. A consumer cannot identify the child from the roster. The [User model][user] requires reciprocal `agents` links for parent and student. | Map supported relationships explicitly and emit both links only for visible users and authorized relationships. Review contacts that would disappear or change keys. |
| [Classes][classes] retain Trimester and Year Round sessions. | [OneRoster describes terms or semesters][class-terms]. Stricter consumers may reject these links. | Review the translations before tightening eligibility. Dropping these Classes would also remove their Enrollments. |
| [Sessions and district years][sessions] and [Enrollments][enrollments] keep the source end day. | OneRoster treats [AcademicSession][session-end] and [Enrollment][enrollment-end] ends as exclusive. A consumer can drop the last day when the source includes it, even losing a one-day interval. | Advance inclusive ends by one day, including the last instructional day. Preserve already exclusive and absent ends. Check consumers that use `endDate >= today`. |
| Pass through Enrollment dates even outside the Class session. | OneRoster requires supplied [begin][enrollment-begin] and [end][enrollment-end] dates to fall within the session. | Use certification results and consumer feedback to decide how to handle dates outside the session. |

[model]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html
[original-owner]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_Course_org
[current-model]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/services/rostering/im
[current-binding]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/services/rostering/rest
[courses]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/courses.sql#L49-L53
[port-courses]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/standard/6.1.0/artifacts/dms-pgsql/core/courses.sql#L61-L65
[role]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_Role_roleType
[primary-org]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_User_primaryOrg
[user]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#Data_User
[class-terms]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_Class_terms
[session-end]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_AcademicSession_endDate
[enrollment-begin]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_Enrollment_beginDate
[enrollment-end]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-informationmodel/OneRosterv1p2RosteringService_InfoModelv1p0.html#DataAttribute_Enrollment_endDate
[students]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/users.sql#L79-L119
[staff]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/users.sql#L376-L416
[contacts]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/users.sql#L568-L659
[classes]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/classes.sql#L72-L84
[term-mappings]: https://docs.ed-fi.org/reference/oneroster/data-model/descriptor-mappings/
[sessions]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/academic_sessions.sql#L60-L100
[enrollments]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/standard/6.1.0/artifacts/pgsql/core/enrollments.sql#L67-L142
[ods]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/docs/design/oneroster-view-mappings.md
[behavior]: https://docs.ed-fi.org/reference/oneroster/using-the-api/data-behaviors/#identifiers
