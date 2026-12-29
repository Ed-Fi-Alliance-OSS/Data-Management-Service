// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers.Binary;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// One table's seed rows. Rows are produced as they are read, in <see cref="Columns"/> order; columns
/// left out are nullable, defaulted, generated or stamped by a trigger.
/// </summary>
public sealed record PerfSeedTable(
    DbTableName Table,
    IReadOnlyList<string> Columns,
    IEnumerable<object?[]> Rows
);

/// <summary>
/// Deterministic synthetic data for the tracked PrimaryAssociation index matrix. Both database engines
/// receive these same rows.
/// <para>
/// The data repeats a cycle of ten rows per tracked table. A cycle is one school's group of five
/// students, five staff members and ten contacts. Each document's own history follows the DS 5.2 API's
/// rules: only StudentSchoolAssociation allows identity changes, and a document is deleted at most once
/// and after its key changes. A deleted contact also has no surviving association. The dataset as a
/// whole is not one the API could produce, because each tracked table numbers its ChangeVersions
/// independently. Cycle 0 is the group of the single-subject school.
/// </para>
/// <para>
/// The shared descriptor history serves only the regression controls. It is a table of its own, and
/// nothing in it changes another row.
/// </para>
/// </summary>
public sealed partial class PerfTrackedChangeIndexFixture
{
    /// <summary>
    /// Raise when any generated value changes, so evidence names the data it measured.
    /// </summary>
    public const int GeneratorVersion = 1;

    public const int Seed = 1357;

    public const int Districts = 80;
    public const int SchoolsPerDistrict = 50;

    private const int Schools = Districts * SchoolsPerDistrict;
    private const int RowsPerCycle = 10;
    private const int PeoplePerCycle = 5;
    private const int DescriptorValues = 8;

    /// <summary>
    /// The person of each kind, beyond the tracked ones, who only ever had live associations.
    /// </summary>
    private const int UnchangedPerson = PeoplePerCycle;
    private const int UnchangedContact = RowsPerCycle;

    /// <summary>
    /// The single student's contact. Its row position falls in the newest one percent.
    /// </summary>
    private const int SingleSubjectContact = RowsPerCycle - 1;

    // StudentSchoolAssociation puts ten rows on eight documents: positions 0-5 are lone deletes, 6-7 a
    // key change then a delete, 8-9 two key changes on a document that stays live.
    private const int ElsewhereDocument = 5;
    private const int ChangedThenDeletedDocument = 6;
    private const int ChangedLiveDocument = 7;

    // DocumentIds: education organizations and descriptors first, then one block for each cycle.
    private const long SchoolDocumentBase = 1_000;
    private const long DescriptorDocumentBase = 6_000;
    private const long CycleDocumentBase = 10_000;
    private const long CycleDocumentStride = 100;
    private const int StudentOffset = 0;
    private const int StaffOffset = 6;
    private const int ContactOffset = 12;
    private const int RecreatedContactOffset = 23;
    private const int EnrollmentOffset = 24;
    private const int StudentContactOffset = 32;
    private const int AssignmentOffset = 42;
    private const int EmploymentOffset = 52;
    private const int ResponsibilityOffset = 62;
    private const int LiveOffset = 72;

    private static readonly string[] _descriptorTypes =
    [
        "LocalEducationAgencyCategoryDescriptor",
        "GradeLevelDescriptor",
        "StaffClassificationDescriptor",
        "EmploymentStatusDescriptor",
        "ResponsibilityDescriptor",
    ];

    /// <summary>
    /// The descriptor type each cycle deletes, repeated every ten cycles: one tenth of the history is of
    /// the measured type and the other types have between one and three tenths.
    /// </summary>
    private static readonly string[] _deletedDescriptorTypes =
    [
        PerfTrackedChangeIndexScenarios.DescriptorControlResourceName,
        "LocalEducationAgencyCategoryDescriptor",
        "StaffClassificationDescriptor",
        "StaffClassificationDescriptor",
        "EmploymentStatusDescriptor",
        "EmploymentStatusDescriptor",
        "EmploymentStatusDescriptor",
        "ResponsibilityDescriptor",
        "ResponsibilityDescriptor",
        "ResponsibilityDescriptor",
    ];

    private readonly PerfTrackedChangeIndexSeedContract _contract;
    private readonly IReadOnlyDictionary<string, short> _resourceKeyIds;
    private readonly long _cycles;

    /// <param name="contract">The scale to generate.</param>
    /// <param name="resourceKeyIds">The target database's ResourceKeyId of each Ed-Fi resource.</param>
    public PerfTrackedChangeIndexFixture(
        PerfTrackedChangeIndexSeedContract contract,
        IReadOnlyDictionary<string, short> resourceKeyIds
    )
    {
        _contract = contract;
        _resourceKeyIds = resourceKeyIds;
        _cycles = contract.RowsPerTrackedTable / RowsPerCycle;

        LiveTables =
        [
            Live(
                "LocalEducationAgency",
                LocalEducationAgencies(),
                "LocalEducationAgencyCategoryDescriptor_DescriptorId",
                "LocalEducationAgencyId",
                "NameOfInstitution"
            ),
            Live(
                "School",
                SchoolRows(),
                "LocalEducationAgency_DocumentId",
                "LocalEducationAgency_LocalEducationAgencyId",
                "NameOfInstitution",
                "SchoolId"
            ),
            Live("Student", Students(), "BirthDate", "FirstName", "LastSurname", "StudentUniqueId"),
            Live("Staff", StaffMembers(), "FirstName", "LastSurname", "StaffUniqueId"),
            Live("Contact", Contacts(), "FirstName", "LastSurname", "ContactUniqueId"),
            Live(
                "StudentSchoolAssociation",
                LiveEnrollments(),
                "EntryDate",
                "SchoolId_Unified",
                "School_DocumentId",
                "Student_StudentUniqueId",
                "Student_DocumentId",
                "EntryGradeLevelDescriptor_DescriptorId"
            ),
            Live(
                "StudentContactAssociation",
                LiveStudentContacts(),
                "Contact_ContactUniqueId",
                "Contact_DocumentId",
                "Student_StudentUniqueId",
                "Student_DocumentId"
            ),
            Live(
                "StaffEducationOrganizationAssignmentAssociation",
                LiveAssociations(AssignmentKey, 4, Staff),
                "BeginDate",
                "EducationOrganization_EducationOrganizationId",
                "EducationOrganization_DocumentId",
                "StaffClassificationDescriptor_DescriptorId",
                "StaffUniqueId_Unified",
                "Staff_DocumentId"
            ),
            Live(
                "StaffEducationOrganizationEmploymentAssociation",
                LiveAssociations(EmploymentKey, 6, Staff),
                "HireDate",
                "EducationOrganization_EducationOrganizationId",
                "EducationOrganization_DocumentId",
                "EmploymentStatusDescriptor_DescriptorId",
                "Staff_StaffUniqueId",
                "Staff_DocumentId"
            ),
            Live(
                "StudentEducationOrganizationResponsibilityAssociation",
                LiveAssociations(ResponsibilityKey, 8, Student),
                "BeginDate",
                "EducationOrganization_EducationOrganizationId",
                "EducationOrganization_DocumentId",
                "ResponsibilityDescriptor_DescriptorId",
                "Student_StudentUniqueId",
                "Student_DocumentId"
            ),
        ];

        TrackedTables =
        [
            Tracked(
                "StudentSchoolAssociation",
                EnrollmentHistory,
                "OldEntryDate",
                "OldSchoolId_Unified",
                "OldStudent_StudentUniqueId",
                "OldStudent_DocumentId",
                "NewEntryDate",
                "NewSchoolId_Unified",
                "NewStudent_StudentUniqueId",
                "NewStudent_DocumentId"
            ),
            Tracked(
                "StudentContactAssociation",
                StudentContactDelete,
                "OldContact_ContactUniqueId",
                "OldContact_DocumentId",
                "OldStudent_StudentUniqueId",
                "OldStudent_DocumentId"
            ),
            Tracked(
                "StaffEducationOrganizationAssignmentAssociation",
                AssociationDelete(AssignmentKey, AssignmentOffset, Staff),
                "OldBeginDate",
                "OldEducationOrganization_EducationOrganizationId",
                "OldStaffClassificationDescriptor_Namespace",
                "OldStaffClassificationDescriptor_CodeValue",
                "OldStaffUniqueId_Unified",
                "OldStaff_DocumentId"
            ),
            Tracked(
                "StaffEducationOrganizationEmploymentAssociation",
                AssociationDelete(EmploymentKey, EmploymentOffset, Staff),
                "OldHireDate",
                "OldEducationOrganization_EducationOrganizationId",
                "OldEmploymentStatusDescriptor_Namespace",
                "OldEmploymentStatusDescriptor_CodeValue",
                "OldStaff_StaffUniqueId",
                "OldStaff_DocumentId"
            ),
            Tracked(
                "StudentEducationOrganizationResponsibilityAssociation",
                AssociationDelete(ResponsibilityKey, ResponsibilityOffset, Student),
                "OldBeginDate",
                "OldEducationOrganization_EducationOrganizationId",
                "OldResponsibilityDescriptor_Namespace",
                "OldResponsibilityDescriptor_CodeValue",
                "OldStudent_StudentUniqueId",
                "OldStudent_DocumentId"
            ),
            Tracked("Contact", ContactDelete, "OldContactUniqueId"),
        ];

        DescriptorHistory = Tracked(
            "Descriptor",
            DescriptorDelete,
            "ResourceKeyId",
            "OldNamespace",
            "OldCodeValue"
        );
    }

    public static IReadOnlyDictionary<string, short> ResourceKeyIds(EffectiveSchemaSet schema) =>
        schema
            .EffectiveSchema.ResourceKeysInIdOrder.Where(entry => entry.Resource.ProjectName == "Ed-Fi")
            .ToDictionary(entry => entry.Resource.ResourceName, entry => entry.ResourceKeyId);

    /// <summary>
    /// No supplied DocumentId is higher, whether its document is live or only remembered in tracked rows.
    /// </summary>
    public long HighestDocumentId => DeletedDescriptorDocument(_cycles, 0) - 1;

    public static long HighestDescriptorId => _descriptorTypes.Length * DescriptorValues;

    public long HighestTrackedChangeVersion => _contract.RowsPerTrackedTable;

    /// <summary>
    /// The live Ed-Fi tables, in an order their foreign keys accept. <see cref="Documents"/> and
    /// <see cref="Descriptors"/> must be loaded before them.
    /// </summary>
    public IReadOnlyList<PerfSeedTable> LiveTables { get; }

    /// <summary>
    /// The six measured resource tables, each in ChangeVersion order.
    /// </summary>
    public IReadOnlyList<PerfSeedTable> TrackedTables { get; }

    /// <summary>
    /// The shared table of deleted descriptors, in ChangeVersion order. A descriptor's identity never
    /// changes, so every row is a delete.
    /// </summary>
    public PerfSeedTable DescriptorHistory { get; }

    public static IReadOnlyList<string> DescriptorTypes => _descriptorTypes;

    public short ResourceKeyIdOf(string resourceName) => _resourceKeyIds[resourceName];

    /// <summary>
    /// One document for each descriptor and each row of <see cref="LiveTables"/>. Deleted documents are
    /// gone, as in production.
    /// </summary>
    public PerfSeedTable Documents =>
        new(
            new DbTableName(new DbSchemaName("dms"), "Document"),
            ["DocumentId", "DocumentUuid", "ResourceKeyId"],
            DescriptorValuesInOrder()
                .Select(value => DocumentRow(value.DocumentId, value.Type))
                .Concat(
                    LiveTables.SelectMany(table =>
                        table.Rows.Select(row => DocumentRow((long)row[0]!, table.Table.Name))
                    )
                )
        );

    public PerfSeedTable Descriptors =>
        new(
            new DbTableName(new DbSchemaName("dms"), "Descriptor"),
            ["DescriptorId", "DocumentId", "ResourceKeyId", "Namespace", "CodeValue", "ShortDescription"],
            DescriptorValuesInOrder()
                .Select(value =>
                    new object?[]
                    {
                        value.DescriptorId,
                        value.DocumentId,
                        _resourceKeyIds[value.Type],
                        value.Namespace,
                        value.CodeValue,
                        value.CodeValue,
                    }
                )
        );

    private readonly record struct Organization(long Id, long DocumentId);

    private readonly record struct Person(string UniqueId, long DocumentId);

    private readonly record struct DescriptorValue(string Type, int DescriptorId)
    {
        public long DocumentId => DescriptorDocumentBase + DescriptorId;

        public string Namespace => $"uri://ed-fi.org/{Type}";

        public string CodeValue => $"{Type[..^"Descriptor".Length]} {DescriptorId}";
    }

    /// <summary>
    /// The identity shared by the enrollment, staff and responsibility associations.
    /// </summary>
    private readonly record struct AssociationKey(
        DateOnly Date,
        Organization HeldBy,
        DescriptorValue Value,
        int PersonIndex
    );

    private static PerfSeedTable Live(
        string resourceName,
        IEnumerable<object?[]> rows,
        params string[] columns
    ) => new(new DbTableName(new DbSchemaName("edfi"), resourceName), ["DocumentId", .. columns], rows);

    /// <summary>
    /// Builds one tracked table from the row at each cycle position. A step says how many earlier rows
    /// the position's document already has.
    /// </summary>
    private PerfSeedTable Tracked(
        string resourceName,
        Func<long, int, int, (long DocumentId, object?[] Values)> rowAt,
        params string[] columns
    )
    {
        VersionOrder order = new(_contract, resourceName);
        bool hasMultipleRowDocuments = resourceName == "StudentSchoolAssociation";
        return new PerfSeedTable(
            new DbTableName(new DbSchemaName("tracked_changes_edfi"), resourceName),
            ["ChangeVersion", "DocumentId", "Id", .. columns],
            Rows()
        );

        IEnumerable<object?[]> Rows()
        {
            for (long version = 1; version <= _contract.RowsPerTrackedTable; version++)
            {
                long slot = order.SlotAt(version);
                int position = (int)(slot % RowsPerCycle);
                // The two rows of a multiple-row document sit side by side, so the low bit switches rows.
                bool isSecondRow =
                    hasMultipleRowDocuments
                    && position >= ChangedThenDeletedDocument
                    && order.VersionOf(slot ^ 1) < version;
                (long documentId, object?[] values) = rowAt(
                    slot / RowsPerCycle,
                    position,
                    isSecondRow ? 1 : 0
                );
                yield return [version, documentId, DocumentUuid(documentId), .. values];
            }
        }
    }

    private static (long, object?[]) EnrollmentHistory(long cycle, int position, int step)
    {
        int document = position switch
        {
            < ChangedThenDeletedDocument => position,
            < 8 => ChangedThenDeletedDocument,
            _ => ChangedLiveDocument,
        };
        bool isKeyChange =
            document == ChangedLiveDocument || (document == ChangedThenDeletedDocument && step == 0);
        AssociationKey old = EnrollmentKey(cycle, document, step);
        Person student = Student(cycle, old.PersonIndex);
        object?[] values = [old.Date, old.HeldBy.Id, student.UniqueId, student.DocumentId];
        if (!isKeyChange)
        {
            return (CycleDocument(cycle, EnrollmentOffset + document), [.. values, null, null, null, null]);
        }

        AssociationKey changed = EnrollmentKey(cycle, document, step + 1);
        return (
            CycleDocument(cycle, EnrollmentOffset + document),
            [.. values, changed.Date, changed.HeldBy.Id, student.UniqueId, student.DocumentId]
        );
    }

    private static (long, object?[]) StudentContactDelete(long cycle, int position, int step)
    {
        // The single student has one contact, so its deletes are one association deleted and created
        // again, each time as a new document.
        Person contact = Contact(cycle, cycle == 0 ? SingleSubjectContact : position);
        Person student = Student(cycle, PersonAt(cycle, position));
        return (
            CycleDocument(cycle, StudentContactOffset + position),
            [contact.UniqueId, contact.DocumentId, student.UniqueId, student.DocumentId]
        );
    }

    private static Func<long, int, int, (long, object?[])> AssociationDelete(
        Func<long, int, AssociationKey> keyOf,
        int documentOffset,
        Func<long, int, Person> personOf
    ) =>
        (cycle, position, _) =>
        {
            AssociationKey key = keyOf(cycle, position);
            Person person = personOf(cycle, key.PersonIndex);
            return (
                CycleDocument(cycle, documentOffset + position),
                [
                    key.Date,
                    key.HeldBy.Id,
                    key.Value.Namespace,
                    key.Value.CodeValue,
                    person.UniqueId,
                    person.DocumentId,
                ]
            );
        };

    // In cycle 0 the contacts other than the single student's never had an association.
    private static (long, object?[]) ContactDelete(long cycle, int position, int step)
    {
        Person contact = Contact(cycle, position);
        return (contact.DocumentId, [contact.UniqueId]);
    }

    /// <summary>
    /// Of each cycle's ten deletes, two are of a value that is live again, one of them in another case,
    /// and two are of retired values in the same namespace. The other six are of values that belonged to
    /// a district. Each retired or district value was deleted twice, ten cycles apart.
    /// </summary>
    private (long, object?[]) DescriptorDelete(long cycle, int position, int step)
    {
        string type = _deletedDescriptorTypes[cycle % _deletedDescriptorTypes.Length];
        DescriptorValue live = Descriptor(type, cycle, 100);
        long firstDeletedIn =
            cycle - (cycle / _deletedDescriptorTypes.Length % 2 * _deletedDescriptorTypes.Length);
        long district = District((int)(Vary(firstDeletedIn, 300 + position) % Districts)).Id;
        (string valueNamespace, string codeValue) = position switch
        {
            0 => (live.Namespace, live.CodeValue),
            1 => (live.Namespace, live.CodeValue.ToUpperInvariant()),
            2 or 3 => (live.Namespace, $"Retired {firstDeletedIn}-{position}"),
            _ => ($"uri://district-{district}.example.org/{type}", $"Local {firstDeletedIn}-{position}"),
        };
        return (
            DeletedDescriptorDocument(cycle, position),
            [_resourceKeyIds[type], valueNamespace, codeValue]
        );
    }

    // After every cycle's block, one document for each deleted descriptor.
    private long DeletedDescriptorDocument(long cycle, int position) =>
        CycleDocument(_cycles, 0) + (cycle * RowsPerCycle) + position;

    private static AssociationKey EnrollmentKey(long cycle, int document, int step)
    {
        int student = document switch
        {
            _ when cycle == 0 => 0,
            ElsewhereDocument => 0,
            ChangedThenDeletedDocument => 1,
            ChangedLiveDocument => 2,
            _ => document,
        };
        Organization school = document switch
        {
            ElsewhereDocument => ElsewhereSchool(cycle),
            ChangedLiveDocument when step == 2 => NeighborSchool(cycle),
            _ => HomeSchool(cycle),
        };
        return new AssociationKey(
            DateFor(cycle, document).AddDays(45 * step),
            school,
            Descriptor("GradeLevelDescriptor", cycle, document),
            student
        );
    }

    private static AssociationKey AssignmentKey(long cycle, int position) =>
        new(
            DateFor(cycle, position),
            position == RowsPerCycle - 1 ? ElsewhereSchool(cycle) : HomeSchool(cycle),
            Descriptor("StaffClassificationDescriptor", cycle, position),
            PersonAt(cycle, position)
        );

    private static AssociationKey EmploymentKey(long cycle, int position) =>
        new(
            DateFor(cycle, position),
            position == RowsPerCycle - 1 ? ElsewhereDistrict(cycle) : HomeDistrict(cycle),
            Descriptor("EmploymentStatusDescriptor", cycle, position),
            PersonAt(cycle, position)
        );

    // A student's first responsibility is held by the district and the second by the school.
    private static AssociationKey ResponsibilityKey(long cycle, int position) =>
        new(
            DateFor(cycle, position),
            position switch
            {
                RowsPerCycle - 1 => ElsewhereSchool(cycle),
                < PeoplePerCycle => HomeDistrict(cycle),
                _ => HomeSchool(cycle),
            },
            Descriptor("ResponsibilityDescriptor", cycle, position),
            PersonAt(cycle, position)
        );

    private static IEnumerable<object?[]> LocalEducationAgencies()
    {
        for (int district = 0; district < Districts; district++)
        {
            Organization agency = District(district);
            DescriptorValue category = Descriptor("LocalEducationAgencyCategoryDescriptor", district, 0);
            yield return [agency.DocumentId, category.DescriptorId, agency.Id, $"District {agency.Id}"];
        }
    }

    private static IEnumerable<object?[]> SchoolRows()
    {
        yield return Row(SingleSubjectSchool, District(0));
        for (int school = 0; school < Schools; school++)
        {
            yield return Row(School(school), District(school / SchoolsPerDistrict));
        }

        static object?[] Row(Organization school, Organization district) =>
            [school.DocumentId, district.DocumentId, district.Id, $"School {school.Id}", school.Id];
    }

    /// <summary>
    /// Only students and staff with a live association exist as rows; no measured statement reads
    /// edfi.Student or edfi.Staff.
    /// </summary>
    private IEnumerable<object?[]> Students()
    {
        for (long cycle = 0; cycle < _cycles; cycle++)
        {
            yield return Row(cycle, EnrollmentKey(cycle, ChangedLiveDocument, 2).PersonIndex);
            if (HasRecreatedKeys(cycle))
            {
                yield return Row(cycle, 0);
            }

            if (HasUnchangedPeople(cycle))
            {
                yield return Row(cycle, UnchangedPerson);
            }
        }

        static object?[] Row(long cycle, int index)
        {
            Person student = Student(cycle, index);
            return
            [
                student.DocumentId,
                new DateOnly(2005, 1, 1).AddDays((int)(Vary(cycle, index) % 3_650)),
                "Synthetic",
                "Student",
                student.UniqueId,
            ];
        }
    }

    private IEnumerable<object?[]> StaffMembers() =>
        LivePeople(UnchangedPerson)
            .Select(live => Staff(live.Cycle, live.Index))
            .Select(staff => new object?[] { staff.DocumentId, "Synthetic", "Staff", staff.UniqueId });

    // A contact deleted and created again keeps its unique id on a new document.
    private IEnumerable<object?[]> Contacts() =>
        LivePeople(UnchangedContact)
            .Select(live => LiveContact(live.Cycle, live.IsRecreated))
            .Select(contact =>
                new object?[] { contact.DocumentId, "Synthetic", "Contact", contact.UniqueId }
            );

    private IEnumerable<object?[]> LiveEnrollments()
    {
        for (long cycle = 0; cycle < _cycles; cycle++)
        {
            yield return Row(
                cycle,
                CycleDocument(cycle, EnrollmentOffset + ChangedLiveDocument),
                EnrollmentKey(cycle, ChangedLiveDocument, 2)
            );
            if (HasRecreatedKeys(cycle))
            {
                yield return Row(cycle, CycleDocument(cycle, LiveOffset), EnrollmentKey(cycle, 0, 0));
            }

            if (HasUnchangedPeople(cycle))
            {
                yield return Row(
                    cycle,
                    CycleDocument(cycle, LiveOffset + 1),
                    EnrollmentKey(cycle, 0, 0) with
                    {
                        PersonIndex = UnchangedPerson,
                    }
                );
            }
        }

        static object?[] Row(long cycle, long documentId, AssociationKey key)
        {
            Person student = Student(cycle, key.PersonIndex);
            return
            [
                documentId,
                key.Date,
                key.HeldBy.Id,
                key.HeldBy.DocumentId,
                student.UniqueId,
                student.DocumentId,
                key.Value.DescriptorId,
            ];
        }
    }

    private IEnumerable<object?[]> LiveStudentContacts() =>
        LivePeople(UnchangedPerson)
            .Select(person =>
            {
                Person contact = LiveContact(person.Cycle, person.IsRecreated);
                Person student = Student(person.Cycle, person.Index);
                return new object?[]
                {
                    CycleDocument(person.Cycle, LiveOffset + 2 + (person.IsRecreated ? 0 : 1)),
                    contact.UniqueId,
                    contact.DocumentId,
                    student.UniqueId,
                    student.DocumentId,
                };
            });

    private IEnumerable<object?[]> LiveAssociations(
        Func<long, int, AssociationKey> keyOf,
        int liveOffset,
        Func<long, int, Person> personOf
    ) =>
        LivePeople(UnchangedPerson)
            .Select(live =>
            {
                AssociationKey key = keyOf(live.Cycle, 0);
                Person person = personOf(live.Cycle, live.Index);
                return new object?[]
                {
                    CycleDocument(live.Cycle, LiveOffset + liveOffset + (live.IsRecreated ? 0 : 1)),
                    key.Date,
                    key.HeldBy.Id,
                    key.HeldBy.DocumentId,
                    key.Value.DescriptorId,
                    person.UniqueId,
                    person.DocumentId,
                };
            });

    /// <summary>
    /// One quarter of cycles recreate the identity deleted at position 0, and another quarter have a
    /// person whose associations never changed.
    /// </summary>
    private IEnumerable<(long Cycle, int Index, bool IsRecreated)> LivePeople(int unchangedIndex)
    {
        for (long cycle = 0; cycle < _cycles; cycle++)
        {
            if (HasRecreatedKeys(cycle))
            {
                yield return (cycle, 0, true);
            }

            if (HasUnchangedPeople(cycle))
            {
                yield return (cycle, unchangedIndex, false);
            }
        }
    }

    private static bool HasRecreatedKeys(long cycle) => cycle != 0 && LiveClass(cycle) == 0;

    private static bool HasUnchangedPeople(long cycle) => cycle != 0 && LiveClass(cycle) == 1;

    // Adding the pass number keeps each school from having the same class in every pass over the schools.
    private static long LiveClass(long cycle) => (cycle + (cycle / Schools)) % 4;

    private static Person LiveContact(long cycle, bool isRecreated) =>
        isRecreated
            ? Contact(cycle, 0) with
            {
                DocumentId = CycleDocument(cycle, RecreatedContactOffset),
            }
            : Contact(cycle, UnchangedContact);

    private static int PersonAt(long cycle, int position) => cycle == 0 ? 0 : position % PeoplePerCycle;

    private static Person Student(long cycle, int index) =>
        new(UniqueIdFor("S", cycle, index), CycleDocument(cycle, StudentOffset + index));

    private static Person Staff(long cycle, int index) =>
        new(UniqueIdFor("T", cycle, index), CycleDocument(cycle, StaffOffset + index));

    private static Person Contact(long cycle, int index) =>
        new(UniqueIdFor("C", cycle, index), CycleDocument(cycle, ContactOffset + index));

    private static string UniqueIdFor(string prefix, long cycle, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{prefix}{(cycle * CycleDocumentStride) + index:D10}");

    private static long CycleDocument(long cycle, int offset) =>
        CycleDocumentBase + (cycle * CycleDocumentStride) + offset;

    private static Organization District(int district) =>
        new(PerfTrackedChangeIndexSeedContract.DistrictEducationOrganizationId + district, 1 + district);

    private static Organization School(int school) =>
        new(
            (District(school / SchoolsPerDistrict).Id * 1_000) + 2 + (school % SchoolsPerDistrict),
            SchoolDocumentBase + 1 + school
        );

    private static Organization SingleSubjectSchool =>
        new(PerfTrackedChangeIndexSeedContract.SingleSubjectEducationOrganizationId, SchoolDocumentBase);

    private static int SchoolIndex(long cycle) => (int)(cycle % Schools);

    // Everything in cycle 0 stays at the single-subject school, which is all its claim reaches.
    private static Organization HomeSchool(long cycle) =>
        cycle == 0 ? SingleSubjectSchool : School(SchoolIndex(cycle));

    private static Organization HomeDistrict(long cycle) =>
        cycle == 0 ? SingleSubjectSchool : District(SchoolIndex(cycle) / SchoolsPerDistrict);

    private static Organization NeighborSchool(long cycle)
    {
        int school = SchoolIndex(cycle);
        return cycle == 0
            ? SingleSubjectSchool
            : School(school - (school % SchoolsPerDistrict) + ((school + 1) % SchoolsPerDistrict));
    }

    private static Organization ElsewhereSchool(long cycle) =>
        cycle == 0 ? SingleSubjectSchool : School((SchoolIndex(cycle) + SchoolsPerDistrict) % Schools);

    private static Organization ElsewhereDistrict(long cycle) =>
        cycle == 0
            ? SingleSubjectSchool
            : District(((SchoolIndex(cycle) / SchoolsPerDistrict) + 1) % Districts);

    // A year apart for each document of a cycle, so one person's associations never share a key.
    private static DateOnly DateFor(long cycle, int document) =>
        new DateOnly(2012, 8, 1).AddDays((365 * document) + (int)(Vary(cycle, document) % 40));

    private static DescriptorValue Descriptor(string type, long cycle, int document) =>
        DescriptorAt(type, (int)(Vary(cycle, 100 + document) % DescriptorValues));

    private static DescriptorValue DescriptorAt(string type, int value) =>
        new(type, (Array.IndexOf(_descriptorTypes, type) * DescriptorValues) + value + 1);

    private static IEnumerable<DescriptorValue> DescriptorValuesInOrder() =>
        _descriptorTypes.SelectMany(type =>
            Enumerable.Range(0, DescriptorValues).Select(value => DescriptorAt(type, value))
        );

    private object?[] DocumentRow(long documentId, string resourceName) =>
        [documentId, DocumentUuid(documentId), _resourceKeyIds[resourceName]];

    private static ulong Vary(long value, int salt) =>
        PerfSeededPermutation.Mix(
            PerfSeededPermutation.Mix((ulong)value ^ ((ulong)Seed << 40)) ^ (ulong)salt
        );

    private static Guid DocumentUuid(long documentId)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, Vary(documentId, 1_000));
        BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], Vary(documentId, 1_001));
        // Mark it as a random (version 4) identifier, as production assigns.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// Which cycle position holds each ChangeVersion of one table. Cycle 0 has fixed versions, five in
    /// the older half and five in the newest one percent; every other position is shuffled.
    /// </summary>
    private sealed class VersionOrder
    {
        private static readonly int[] _olderPositions = [0, 1, 2, 6, 8];
        private static readonly int[] _newestPositions = [3, 4, 5, 7, 9];

        private readonly PerfSeededPermutation _shuffle;
        private readonly long[] _fixedVersions = new long[RowsPerCycle];
        private readonly long[] _fixedVersionsAscending;

        public VersionOrder(PerfTrackedChangeIndexSeedContract contract, string tableName)
        {
            long rows = contract.RowsPerTrackedTable;
            _shuffle = new PerfSeededPermutation(
                checked((int)(rows - RowsPerCycle)),
                tableName.Aggregate((ulong)Seed, (seed, character) =>
                    PerfSeededPermutation.Mix(seed ^ character)
                )
            );
            for (int index = 0; index < _olderPositions.Length; index++)
            {
                _fixedVersions[_olderPositions[index]] = rows * (index + 1) / 12;
                _fixedVersions[_newestPositions[index]] =
                    rows - contract.NarrowWindowRows + (contract.NarrowWindowRows * (index + 1) / 6);
            }

            _fixedVersionsAscending = [.. _fixedVersions.Order()];
        }

        public long SlotAt(long version)
        {
            int earlierFixedVersions = 0;
            foreach (long fixedVersion in _fixedVersionsAscending)
            {
                if (fixedVersion == version)
                {
                    return Array.IndexOf(_fixedVersions, version);
                }

                if (fixedVersion < version)
                {
                    earlierFixedVersions++;
                }
            }

            return _shuffle.Apply(version - 1 - earlierFixedVersions) + RowsPerCycle;
        }

        public long VersionOf(long slot)
        {
            if (slot < RowsPerCycle)
            {
                return _fixedVersions[slot];
            }

            long version = _shuffle.Invert(slot - RowsPerCycle) + 1;
            foreach (long fixedVersion in _fixedVersionsAscending)
            {
                if (version >= fixedVersion)
                {
                    version++;
                }
            }

            return version;
        }
    }
}
