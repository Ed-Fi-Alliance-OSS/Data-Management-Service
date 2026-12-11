# Change Queries

## Purpose

The Change Queries feature allows client systems to retrieve data that has changed since a specified version number. This keeps client systems in sync with the DMS without requiring them to pull the complete dataset.

Unlike Change Data Capture (CDC), this feature does **not** store the old and new values for every write. Instead, it stores only the current representation and its version number, similar to [SQL Server Change Tracking](https://learn.microsoft.com/en-us/sql/relational-databases/track-changes/track-data-changes-sql-server). This means downstream systems need special handling to maintain consistency, as described throughout this document.

Refer to the official documentation in the following links:
- [Using the Changed Record Queries](https://docs.ed-fi.org/reference/ods-api/client-developers-guide/using-the-changed-record-queries)
- [Changed Record Queries](https://docs.ed-fi.org/reference/ods-api/platform-dev-guide/features/changed-record-queries)

## How Change Queries Currently Work in ODS

The feature introduces a global version counter using a sequence object:

```sql
CREATE SEQUENCE [changes].[ChangeVersionSequence] AS [bigint]
```

Each top-level resource table gets a `ChangeVersion` column:

```sql
CREATE TABLE [edfi].[Grade](
    -- Some columns omitted for brevity ...
    [ChangeVersion] [bigint] NOT NULL
);

ALTER TABLE [edfi].[Grade] ADD  CONSTRAINT [Grade_DF_ChangeVersion]  DEFAULT (NEXT VALUE FOR [changes].[ChangeVersionSequence]) FOR [ChangeVersion]
```

Each top-level resource table gets an accompanying `tracked_changes_<schema>.<resource>` table, where key changes and deletes get logged:

```sql
CREATE TABLE [tracked_changes_edfi].[Grade] (
  OldBeginDate [DATE] NOT NULL, 
  OldGradeTypeDescriptorId [INT] NOT NULL, 
  OldGradeTypeDescriptorNamespace [NVARCHAR](255) NOT NULL, 
  OldGradeTypeDescriptorCodeValue [NVARCHAR](50) NOT NULL, 
  OldGradingPeriodDescriptorId [INT] NOT NULL, 
  OldGradingPeriodDescriptorNamespace [NVARCHAR](255) NOT NULL, 
  OldGradingPeriodDescriptorCodeValue [NVARCHAR](50) NOT NULL, 
  OldGradingPeriodName [NVARCHAR](60) NOT NULL, 
  OldGradingPeriodSchoolYear [SMALLINT] NOT NULL, 
  OldLocalCourseCode [NVARCHAR](60) NOT NULL, 
  OldSchoolId [BIGINT] NOT NULL, 
  OldSchoolYear [SMALLINT] NOT NULL, 
  OldSectionIdentifier [NVARCHAR](255) NOT NULL, 
  OldSessionName [NVARCHAR](60) NOT NULL, 
  OldStudentUSI [INT] NOT NULL, 
  OldStudentUniqueId [NVARCHAR](32) NOT NULL, 
  
  NewBeginDate [DATE] NULL, 
  NewGradeTypeDescriptorId [INT] NULL, 
  NewGradeTypeDescriptorNamespace [NVARCHAR](255) NULL, 
  NewGradeTypeDescriptorCodeValue [NVARCHAR](50) NULL, 
  NewGradingPeriodDescriptorId [INT] NULL, 
  NewGradingPeriodDescriptorNamespace [NVARCHAR](255) NULL, 
  NewGradingPeriodDescriptorCodeValue [NVARCHAR](50) NULL, 
  NewGradingPeriodName [NVARCHAR](60) NULL, 
  NewGradingPeriodSchoolYear [SMALLINT] NULL, 
  NewLocalCourseCode [NVARCHAR](60) NULL, 
  NewSchoolId [BIGINT] NULL, 
  NewSchoolYear [SMALLINT] NULL, 
  NewSectionIdentifier [NVARCHAR](255) NULL, 
  NewSessionName [NVARCHAR](60) NULL, 
  NewStudentUSI [INT] NULL, 
  NewStudentUniqueId [NVARCHAR](32) NULL, 

  Id uniqueidentifier NOT NULL, 
  ChangeVersion bigint NOT NULL, 
  Discriminator [NVARCHAR](128) NULL, 
  CreateDate DateTime2 NOT NULL DEFAULT (getutcdate()), 
  CONSTRAINT PK_Grade PRIMARY KEY CLUSTERED (ChangeVersion)
)
```

### Change tracking

Whenever resources change through the API or through cascading identity changes, triggers update the `ChangeVersion` column with the latest sequence value. If the update modifies the identifying values, the triggers log it in the `tracked_changes` table:

```sql
CREATE TRIGGER [edfi].[edfi_Grade_TR_UpdateChangeVersion] ON [edfi].[Grade] AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    UPDATE u
    SET 
        ChangeVersion = NEXT VALUE FOR [changes].[ChangeVersionSequence],
        LastModifiedDate = 
            CASE 
                WHEN i.LastModifiedDate = d.LastModifiedDate THEN GETUTCDATE()
                ELSE i.LastModifiedDate
            END
    FROM [edfi].[Grade] u
    INNER JOIN inserted i ON i.Id = u.Id
    INNER JOIN deleted d ON d.Id = u.Id;

    -- Handle key changes
    INSERT INTO tracked_changes_edfi.Grade(
        OldBeginDate, OldGradeTypeDescriptorId, OldGradeTypeDescriptorNamespace, OldGradeTypeDescriptorCodeValue, OldGradingPeriodDescriptorId, 
        OldGradingPeriodDescriptorNamespace, OldGradingPeriodDescriptorCodeValue, OldGradingPeriodName, OldGradingPeriodSchoolYear, OldLocalCourseCode, 
        OldSchoolId, OldSchoolYear, OldSectionIdentifier, OldSessionName, OldStudentUSI, OldStudentUniqueId, 

        NewBeginDate, NewGradeTypeDescriptorId, NewGradeTypeDescriptorNamespace, NewGradeTypeDescriptorCodeValue, NewGradingPeriodDescriptorId, 
        NewGradingPeriodDescriptorNamespace, NewGradingPeriodDescriptorCodeValue, NewGradingPeriodName, NewGradingPeriodSchoolYear, NewLocalCourseCode, 
        NewSchoolId, NewSchoolYear, NewSectionIdentifier, NewSessionName, NewStudentUSI, NewStudentUniqueId, 

        Id, 
        ChangeVersion)
    SELECT
        d.BeginDate, d.GradeTypeDescriptorId, dj0.Namespace, dj0.CodeValue, d.GradingPeriodDescriptorId, 
        dj1.Namespace, dj1.CodeValue, d.GradingPeriodName, d.GradingPeriodSchoolYear, d.LocalCourseCode, 
        d.SchoolId, d.SchoolYear, d.SectionIdentifier, d.SessionName, d.StudentUSI, 
        dj2.StudentUniqueId, 
        
        i.BeginDate, i.GradeTypeDescriptorId, ij0.Namespace, ij0.CodeValue, 
        i.GradingPeriodDescriptorId, ij1.Namespace, ij1.CodeValue, i.GradingPeriodName, i.GradingPeriodSchoolYear, 
        i.LocalCourseCode, i.SchoolId, i.SchoolYear, i.SectionIdentifier, i.SessionName, 
        i.StudentUSI, ij2.StudentUniqueId, 
        
        d.Id, 
        (NEXT VALUE FOR [changes].[ChangeVersionSequence])
    FROM deleted d INNER JOIN inserted i ON d.Id = i.Id
        INNER JOIN edfi.Descriptor dj0 ON d.GradeTypeDescriptorId = dj0.DescriptorId
        INNER JOIN edfi.Descriptor dj1 ON d.GradingPeriodDescriptorId = dj1.DescriptorId
        INNER JOIN edfi.Student dj2 ON d.StudentUSI = dj2.StudentUSI
        INNER JOIN edfi.Descriptor ij0 ON i.GradeTypeDescriptorId = ij0.DescriptorId
        INNER JOIN edfi.Descriptor ij1 ON i.GradingPeriodDescriptorId = ij1.DescriptorId
        INNER JOIN edfi.Student ij2 ON i.StudentUSI = ij2.StudentUSI
    WHERE
        d.BeginDate <> i.BeginDate OR d.GradeTypeDescriptorId <> i.GradeTypeDescriptorId OR d.GradingPeriodDescriptorId <> i.GradingPeriodDescriptorId OR d.GradingPeriodName <> i.GradingPeriodName OR d.GradingPeriodSchoolYear <> i.GradingPeriodSchoolYear OR d.LocalCourseCode <> i.LocalCourseCode OR d.SchoolId <> i.SchoolId OR d.SchoolYear <> i.SchoolYear OR d.SectionIdentifier <> i.SectionIdentifier OR d.SessionName <> i.SessionName OR d.StudentUSI <> i.StudentUSI;
END
```

Child tables that reference resources whose identity allows updates must also update the parent's `ChangeVersion` when a cascading identity change happens. This is handled in [0230-CreateIndirectUpdateCascadeTriggers.sql](https://github.com/Ed-Fi-Alliance-OSS/MetaEd-js/blob/main/packages/metaed-plugin-edfi-ods-changequery-sqlserver/src/generator/templates/indirectUpdateCascadeTrigger.hbs). These *indirect* triggers are only emitted for child tables that directly or indirectly reference a resource whose identity can change.

The feature introduces a `/keyChanges` endpoint for each resource and descriptor. The endpoint returns entries whose identifying values changed in the given window, backed by the corresponding `tracked_changes` table. The endpoint also supports the `minChangeVersion`, `maxChangeVersion`, `limit`, `offset`, and `totalCount` parameters:

```http
GET /data/v3/ed-fi/grades/keyChanges
```

Example response:

```json
[
  {
    "id": "62b8d4170fd64c79a59af2c7af4eaa1f",
    "changeVersion": 543,
    "oldKeyValues": {
      "gradeTypeDescriptor": "uri://ed-fi.org/GradeTypeDescriptor#Grading Period",
      "gradingPeriodDescriptor": "uri://ed-fi.org/GradingPeriodDescriptor#Fourth Six Weeks",
      "gradingPeriodName": "2021-2022 Spring Semester Exam 1",
      "schoolId": 255901001,
      "gradingPeriodSchoolYear": 2022,
      "beginDate": "2022-01-04",
      "localCourseCode": "ALG-1",
      "schoolYear": 2022,
      "sectionIdentifier": "25590100102Trad220ALG122011",
      "sessionName": "2021-2022 Spring Semester",
      "studentUniqueId": "604863"
    },
    "newKeyValues": {
      "gradeTypeDescriptor": "uri://ed-fi.org/GradeTypeDescriptor#Exam",
      "gradingPeriodDescriptor": "uri://ed-fi.org/GradingPeriodDescriptor#Fourth Six Weeks",
      "gradingPeriodName": "2021-2022 Spring Semester Exam 1",
      "schoolId": 255901001,
      "gradingPeriodSchoolYear": 2022,
      "beginDate": "2022-01-04",
      "localCourseCode": "ALG-1",
      "schoolYear": 2022,
      "sectionIdentifier": "25590100102Trad220ALG122011",
      "sessionName": "2021-2022 Spring Semester",
      "studentUniqueId": "604863"
    }
  }
]
```

The generated SQL used to fulfill the request is:

```sql
WITH ChangeWindow AS (
    SELECT DISTINCT 
      c.Id, 
      MIN(c.ChangeVersion) AS InitialChangeVersion, 
      MAX(c.ChangeVersion) AS FinalChangeVersion 
    FROM 
      tracked_changes_edfi.Grade AS c 
      INNER JOIN auth.EducationOrganizationIdToEducationOrganizationId AS rba0 ON c.OldSchoolId = rba0.TargetEducationOrganizationId 
      INNER JOIN auth.EducationOrganizationIdToStudentUSIIncludingDeletes AS rba1 ON c.OldStudentUSI = rba1.StudentUSI 
    WHERE 
      c.NewBeginDate IS NOT NULL -- Exclude tombstones
      AND (
          rba0.SourceEducationOrganizationId IN (SELECT Id FROM @p0) -- Auth check: Relationship with EdOrg
          AND rba1.SourceEducationOrganizationId IN (SELECT Id FROM @p1) -- Auth check: Relationship with People
      ) 
    GROUP BY 
      c.Id
  ) 
SELECT   
  c_old.OldBeginDate,                            c_new.NewBeginDate,
  c_old.OldGradeTypeDescriptorCodeValue,         c_new.NewGradeTypeDescriptorCodeValue,
  c_old.OldGradeTypeDescriptorNamespace,         c_new.NewGradeTypeDescriptorNamespace,
  c_old.OldGradingPeriodDescriptorCodeValue,     c_new.NewGradingPeriodDescriptorCodeValue,
  c_old.OldGradingPeriodDescriptorNamespace,     c_new.NewGradingPeriodDescriptorNamespace,
  c_old.OldGradingPeriodName,                    c_new.NewGradingPeriodName,
  c_old.OldGradingPeriodSchoolYear,              c_new.NewGradingPeriodSchoolYear,
  c_old.OldLocalCourseCode,                      c_new.NewLocalCourseCode,
  c_old.OldSchoolId,                             c_new.NewSchoolId,
  c_old.OldSchoolYear,                           c_new.NewSchoolYear,
  c_old.OldSectionIdentifier,                    c_new.NewSectionIdentifier,
  c_old.OldSessionName,                          c_new.NewSessionName,
  c_old.OldStudentUniqueId,                      c_new.NewStudentUniqueId,

  cw.Id, 
  cw.FinalChangeVersion AS ChangeVersion
FROM 
  ChangeWindow AS cw 
  INNER JOIN tracked_changes_edfi.Grade AS c_old ON cw.Id = c_old.Id AND cw.InitialChangeVersion = c_old.ChangeVersion 
  INNER JOIN tracked_changes_edfi.Grade AS c_new ON cw.Id = c_new.Id AND cw.FinalChangeVersion = c_new.ChangeVersion 
ORDER BY 
  cw.FinalChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

When a resource changes its identifying values multiple times in a given change window, such as `A -> B` and then `B -> C`, the `/keyChanges` endpoint simplifies it to `A -> C` to avoid unnecessary downstream changes. This is handled by grouping by the resource's ID in the `ChangeWindow` CTE above.

Descriptors and concrete abstract resources also get corresponding `/keyChanges` endpoints. Since their identity never changes, those endpoints always return an empty array.

### Delete tracking

Whenever resources or descriptors are deleted, triggers create a tombstone in the corresponding `tracked_changes` table. The `New*` columns are not specified, so they get `NULL` values:

```sql
CREATE TRIGGER [edfi].[edfi_Grade_TR_DeleteTracking] ON [edfi].[Grade] AFTER DELETE AS
BEGIN
    IF @@rowcount = 0 
        RETURN

    SET NOCOUNT ON

    INSERT INTO [tracked_changes_edfi].[Grade](
        OldBeginDate, OldGradeTypeDescriptorId, OldGradeTypeDescriptorNamespace, OldGradeTypeDescriptorCodeValue, OldGradingPeriodDescriptorId, 
        OldGradingPeriodDescriptorNamespace, OldGradingPeriodDescriptorCodeValue, OldGradingPeriodName, OldGradingPeriodSchoolYear, OldLocalCourseCode, 
        OldSchoolId, OldSchoolYear, OldSectionIdentifier, OldSessionName, OldStudentUSI, 
        OldStudentUniqueId, 
        
        Id, 
        Discriminator, 
        ChangeVersion)
    SELECT 
        d.BeginDate, d.GradeTypeDescriptorId, j0.Namespace, j0.CodeValue, d.GradingPeriodDescriptorId, 
        j1.Namespace, j1.CodeValue, d.GradingPeriodName, d.GradingPeriodSchoolYear, d.LocalCourseCode, 
        d.SchoolId, d.SchoolYear, d.SectionIdentifier, d.SessionName, d.StudentUSI, 
        j2.StudentUniqueId, 
        
        d.Id, 
        d.Discriminator, 
        (NEXT VALUE FOR [changes].[ChangeVersionSequence])
    FROM deleted d
        INNER JOIN edfi.Descriptor j0 ON d.GradeTypeDescriptorId = j0.DescriptorId
        INNER JOIN edfi.Descriptor j1 ON d.GradingPeriodDescriptorId = j1.DescriptorId
        INNER JOIN edfi.Student j2 ON d.StudentUSI = j2.StudentUSI
END
```

The feature introduces a `/deletes` endpoint for each resource and descriptor. The endpoint returns the identifying values of deleted entries in the given window, backed by the corresponding `tracked_changes` table. It also supports the `minChangeVersion`, `maxChangeVersion`, `limit`, `offset`, and `totalCount` parameters:

```http
GET /data/v3/ed-fi/grades/deletes
```

Example response:

```json
[
  {
    "id": "62b8d4170fd64c79a59af2c7af4eaa1f",
    "changeVersion": 543,
    "keyValues": {
      "gradeTypeDescriptor": "uri://ed-fi.org/GradeTypeDescriptor#Exam",
      "gradingPeriodDescriptor": "uri://ed-fi.org/GradingPeriodDescriptor#Fourth Six Weeks",
      "gradingPeriodName": "2021-2022 Spring Semester Exam 1",
      "schoolId": 255901001,
      "gradingPeriodSchoolYear": 2022,
      "beginDate": "2022-01-04",
      "localCourseCode": "ALG-1",
      "schoolYear": 2022,
      "sectionIdentifier": "25590100102Trad220ALG122011",
      "sessionName": "2021-2022 Spring Semester",
      "studentUniqueId": "604863"
    }
  }
]
```

The generated SQL used to fulfill the request is:

```sql
WITH TranslatedTrackedChanges AS (
    SELECT 
      c.*, 
      curr0.StudentUSI AS CurrentStudentUSI 
    FROM 
      tracked_changes_edfi.Grade AS c 
      LEFT JOIN edfi.Student AS curr0 ON c.OldStudentUniqueId = curr0.StudentUniqueId
  ) 
SELECT DISTINCT 
  c.Id, 
  c.ChangeVersion, 
  c.OldGradeTypeDescriptorNamespace, 
  c.OldGradeTypeDescriptorCodeValue, 
  c.OldGradingPeriodDescriptorNamespace, 
  c.OldGradingPeriodDescriptorCodeValue, 
  c.OldGradingPeriodName, 
  c.OldSchoolId, 
  c.OldGradingPeriodSchoolYear, 
  c.OldBeginDate, 
  c.OldLocalCourseCode, 
  c.OldSchoolYear, 
  c.OldSectionIdentifier, 
  c.OldSessionName, 
  c.OldStudentUniqueId 
FROM 
  TranslatedTrackedChanges AS c 
  INNER JOIN auth.EducationOrganizationIdToEducationOrganizationId AS rba0 ON c.OldSchoolId = rba0.TargetEducationOrganizationId 
  INNER JOIN auth.EducationOrganizationIdToStudentUSIIncludingDeletes AS rba1 ON c.OldStudentUSI = rba1.StudentUSI 
  LEFT JOIN edfi.Grade AS src ON c.OldGradeTypeDescriptorId = src.GradeTypeDescriptorId 
  AND c.OldGradingPeriodDescriptorId = src.GradingPeriodDescriptorId 
  AND c.OldGradingPeriodName = src.GradingPeriodName 
  AND c.OldSchoolId = src.SchoolId 
  AND c.OldGradingPeriodSchoolYear = src.GradingPeriodSchoolYear 
  AND c.OldBeginDate = src.BeginDate 
  AND c.OldLocalCourseCode = src.LocalCourseCode 
  AND c.OldSchoolYear = src.SchoolYear 
  AND c.OldSectionIdentifier = src.SectionIdentifier 
  AND c.OldSessionName = src.SessionName 
  AND c.CurrentStudentUSI = src.StudentUSI 
WHERE 
  src.GradeTypeDescriptorId IS NULL -- Exclude entries that were recreated
  AND c.NewBeginDate IS NULL -- Exclude key changes
  AND (
      rba0.SourceEducationOrganizationId IN (SELECT Id FROM @p0)    -- Auth check: Relationship with EdOrg
      AND rba1.SourceEducationOrganizationId IN (SELECT Id FROM @p1)-- Auth check: Relationship with People
  ) 
ORDER BY 
  c.ChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

Recreated entries are hidden from the `/deletes` response. See the `Why we need to hide recreated resources from the /deletes endpoint` section below for the reason. The `TranslatedTrackedChanges` CTE gets the latest Student USI from a given UniqueId because USIs change when people resources are recreated.

Failing to make the USI translation results in the issue described in [ODS-6480](https://edfi.atlassian.net/browse/ODS-6480). However, deleting and recreating a descriptor with the same Namespace and CodeValue still results in the same issue because no translation is done for DescriptorIds.

### Descriptors

All descriptor types store their tombstones in the same table, `tracked_changes_edfi.Descriptor`.

```sql
CREATE TABLE [tracked_changes_edfi].[Descriptor]
(
    OldDescriptorId [INT] NOT NULL,
    OldNamespace [NVARCHAR](255) NOT NULL,
    OldCodeValue [NVARCHAR](50) NOT NULL,

    NewDescriptorId [INT] NULL,
    NewNamespace [NVARCHAR](255) NULL,
    NewCodeValue [NVARCHAR](50) NULL,

    Id uniqueidentifier NOT NULL,
    ChangeVersion bigint NOT NULL,
    Discriminator [NVARCHAR](128) NULL,
    CreateDate DateTime2 NOT NULL DEFAULT (getutcdate()),
    CONSTRAINT PK_Descriptor PRIMARY KEY CLUSTERED (ChangeVersion)
)
```

We use the `Discriminator` column to filter for specific descriptor types. An example `Discriminator` value would be `edfi.AbsenceEventCategoryDescriptor`.

The trigger that tracks identity changes is not emitted for descriptors because they do not allow identity changes. The trigger that tracks deletes resides on each descriptor table [here, for example](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/e489317ea77f245aff99d57374165c238848f9a0/Application/EdFi.Ods.Standard/Standard/6.1.0/Artifacts/MsSql/Structure/Ods/Changes/0220-CreateTriggersForDeleteTracking.sql#L2270). These delete triggers could be merged into a single trigger in the `edfi.Descriptor` table now that it has the `Discriminator` column.

Deletes endpoint example:

```http
GET /data/v3/ed-fi/crisisTypeDescriptors/deletes
```

Example response:

```json
[
  {
    "id": "83030053c0a44151a822ab6146a6443a",
    "changeVersion": 543,
    "keyValues": {
      "namespace": "uri://ed-fi.org/CrisisTypeDescriptor",
      "codeValue": "Earthquake"
    }
  }
]
```

The generated SQL used to fulfill the request is:

```sql
SELECT DISTINCT 
  c.Id, 
  c.ChangeVersion, 
  c.OldNamespace, 
  c.OldCodeValue 
FROM 
  tracked_changes_edfi.Descriptor AS c 
  LEFT JOIN edfi.CrisisTypeDescriptor AS src ON c.OldDescriptorId = src.CrisisTypeDescriptorId 
WHERE 
  c.Discriminator = @p0 
  AND src.CrisisTypeDescriptorId IS NULL -- Exclude entries that were recreated (bug)
  AND c.NewDescriptorId IS NULL          -- Exclude key changes
  AND (
    -- Namespace-based auth check
    c.OldNamespace LIKE @p1 
    OR c.OldNamespace LIKE @p2 
    OR c.OldNamespace LIKE @p3
  ) 
ORDER BY 
  c.ChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

Most descriptor `/deletes` endpoints use `NoFurtherAuthorizationRequired`, except for `CrisisTypeDescriptor` and `NonMedicalImmunizationExemptionDescriptors`, which use namespace-based authorization as shown in the example SQL above.

When a resource references a descriptor as part of its identity, we store these three fields in the resource's `tracked_changes_<schema>` table:

- `<Descriptor>Namespace`
- `<Descriptor>CodeValue`
- `<Descriptor>Id`

The `<Descriptor>Namespace` and `<Descriptor>CodeValue` are needed to construct and return the descriptor in the `<namespace>#<codeValue>` format in both the `/deletes` and `/keyChanges` response bodies. The `DescriptorId` is needed by the `/deletes` endpoint to join back to the live source table and filter out entries that were recreated. This logic has a bug because recreating a descriptor generates a new DescriptorId, so ODS does not actually hide recreated descriptors.

### Abstract resources

Tombstones are stored in the corresponding abstract `tracked_changes_edfi` table, which as of this writing are:

- `tracked_changes_edfi.EducationOrganization`
- `tracked_changes_edfi.GeneralStudentProgramAssociation`

For example, all EducationOrganization subtypes, such as School and LocalEducationAgency, store their tombstones in `tracked_changes_edfi.EducationOrganization`.

The trigger that tracks identity changes and the one that tracks deletes reside on the abstract `tracked_changes_edfi` tables.

For example, the `tracked_changes_edfi.EducationOrganization` table definition is:

```sql
CREATE TABLE [tracked_changes_edfi].[EducationOrganization]
(
  OldEducationOrganizationId [BIGINT] NOT NULL,
  NewEducationOrganizationId [BIGINT] NULL,

  Id uniqueidentifier NOT NULL,
  ChangeVersion bigint NOT NULL,
  Discriminator [NVARCHAR](128) NULL,
  CreateDate DateTime2 NOT NULL DEFAULT (getutcdate()),
  CONSTRAINT PK_EducationOrganization PRIMARY KEY CLUSTERED (ChangeVersion)
)
```

We use the `Discriminator` column to filter for specific concrete types. An example `Discriminator` value would be `edfi.School`.

Deletes endpoint example:

```http
GET /data/v3/ed-fi/schools/deletes
```

Example response:

```json
[
  {
    "id": "31667e45cff0460694a8fbdd7f283d56",
    "changeVersion": 543,
    "keyValues": {
      "schoolId": 255901001
    }
  }
]
```

The generated SQL used to fulfill the request is:

```sql
SELECT DISTINCT 
  c.Id, 
  c.ChangeVersion, 
  c.OldEducationOrganizationId 
FROM 
  tracked_changes_edfi.EducationOrganization AS c 
  LEFT JOIN edfi.School AS src ON c.OldEducationOrganizationId = src.SchoolId 
WHERE 
  c.Discriminator = @p0 
  AND src.SchoolId IS NULL                  -- Exclude entries that were recreated
  AND c.NewEducationOrganizationId IS NULL  -- Exclude key changes
ORDER BY 
  c.ChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

#### Caveat with custom securable-elements

Consider that the securable element of `OrganizationDepartment` has been overridden in the [RelationshipsAuthorizationContextDataProviderOverridesModule](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/2c6dba9e6ce6b53d037874d4b053131652972a31/Application/EdFi.Ods.Standard/Container/Modules/RelationshipsAuthorizationContextDataProviderOverridesModule.cs#L17) to `ParentEducationOrganizationId` instead of `OrganizationDepartmentId`. Since tombstones for concrete abstract resources are stored in the corresponding abstract `tracked_changes_edfi.*` table (`tracked_changes_edfi.EducationOrganization` in this case), we cannot authorize `OrganizationDepartment` from the `/deletes` endpoint because `tracked_changes_edfi.EducationOrganization` only stores the identifying values of the abstract definition.

This is not an issue in ODS because OrganizationDepartment's `ReadChanges` action is `NoFurtherAuthorizationRequired`; however, this limitation is worth noting.

### SchoolYearTypes

ODS treats `SchoolYearType` as a special OpenAPI exception for the tracked-change routes. Its live resource endpoint supports `minChangeVersion` and `maxChangeVersion`, but ODS does not advertise `/ed-fi/schoolYearTypes/deletes` or `/ed-fi/schoolYearTypes/keyChanges`.

DMS intentionally differs from this ODS OpenAPI exception. The DMS-specific `SchoolYearType` decision is described in the later authorization section.

### Filtering live resources by ChangeVersion

Live resource endpoints are the ordinary resource and descriptor endpoints that return current resource representations, such as `GET /data/v3/ed-fi/students`. These endpoints allow filtering by `minChangeVersion` and `maxChangeVersion`, which internally filter the resource's `ChangeVersion` column, which is indexed. They allow users to retrieve the current representation of resources updated within a given change window.

```http
GET /data/v3/ed-fi/grades?minChangeVersion=123&maxChangeVersion=987
```

The generated SQL used to fulfill the request is:

```sql
WITH authView7f24a2 AS (
    SELECT DISTINCT 
      av.TargetEducationOrganizationId 
    FROM 
      auth.EducationOrganizationIdToEducationOrganizationId AS av 
    WHERE 
      av.SourceEducationOrganizationId IN (SELECT Id FROM @ClaimEducationOrganizationIds)
  ), 
  authViewbde5ba AS (
    SELECT DISTINCT 
      av.StudentUSI 
    FROM 
      auth.EducationOrganizationIdToStudentUSI AS av 
    WHERE 
      av.SourceEducationOrganizationId IN (SELECT Id FROM @ClaimEducationOrganizationIds)
  ) 
SELECT 
  r.AggregateId, 
  r.AggregateData, 
  r.LastModifiedDate 
FROM 
  edfi.Grade AS r 
  INNER JOIN authView7f24a2 ON r.SchoolId = authView7f24a2.TargetEducationOrganizationId  -- Auth check: Relationship with EdOrg
  INNER JOIN authViewbde5ba ON r.StudentUSI = authViewbde5ba.StudentUSI                   -- Auth check: Relationship with People
WHERE 
  ChangeVersion >= @p0 
  AND ChangeVersion <= @p1 
ORDER BY 
  r.AggregateId OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

### Querying the newest change version

The feature introduces the `/availableChangeVersions` endpoint that returns the global newest change version.

```http
GET /changeQueries/v1/availableChangeVersions
```

Example response:

```json
{
  "oldestChangeVersion": 0,
  "newestChangeVersion": 120454
}
```

`newestChangeVersion` is read from the change-version sequence, not from
`MAX(ChangeVersion)` over stored rows. With one sequence allocation per document
write, a newly written document can have `ChangeVersion == newestChangeVersion`,
but gaps remain possible when transactions reserve sequence values without
committing visible rows. Because `minChangeVersion` and `maxChangeVersion`
filters are inclusive, using `minChangeVersion = watermark` intentionally
includes records stamped at that exact boundary. Extractors must still account
for in-flight transactions as described below, with or without a snapshot;
blindly advancing to `watermark + 1` can skip rows whose sequence values were
visible before their transactions committed.

The generated SQL used to fulfill the request is:

```sql
SELECT changes.GetMaxChangeVersion() as NewestChangeVersion
```

The `changes.GetMaxChangeVersion()` custom function definition is below.

[For MSSQL](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/c1c478dcd939f90705fb1b0c16a91dd6e5066565/Application/EdFi.Ods.Standard/Standard/6.1.0/Artifacts/MsSql/Structure/Ods/Changes/1010-CreateGetMaxChangeVersionFunction.sql#L6):
```sql
CREATE OR ALTER FUNCTION [changes].GetMaxChangeVersion()
RETURNS bigint
AS
BEGIN
    DECLARE @Result bigint;
    SELECT @Result = CONVERT(bigint, seq.current_value) FROM sys.sequences seq
    INNER JOIN sys.schemas sch
    ON seq.schema_id = sch.schema_id
    WHERE seq.name = 'ChangeVersionSequence' AND sch.name = 'changes';
    RETURN @Result;
END
```

[For PGSQL](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/main/Application/EdFi.Ods.Standard/Standard/6.1.0/Artifacts/PgSql/Structure/Ods/Changes/1010-CreateGetMaxChangeVersionFunction.sql):
```sql
CREATE OR REPLACE FUNCTION changes.GetMaxChangeVersion() RETURNS bigint AS
$$
DECLARE
	result bigint;
BEGIN
    SELECT last_value FROM changes.ChangeVersionSequence INTO result;
    RETURN result;
END
$$ language plpgsql;
```

Note that the response's `oldestChangeVersion` is hardcoded to `0`.

### Authorization

The `/keyChanges` and `/deletes` endpoints return resource identifying values, which are sensitive data, so these endpoints must apply authorization similar to live resource endpoints.

The feature introduces the `ReadChanges` action that must be granted to the resource's claims to access the `/keyChanges` and `/deletes` endpoints.
The feature also introduces the authorization strategies below, which are meant to be used with the `ReadChanges` action:

- RelationshipsWithEdOrgsAndPeopleIncludingDeletes
- RelationshipsWithStudentsOnlyIncludingDeletes
- RelationshipsWithStudentsOnlyThroughResponsibilityIncludingDeletes

These authorization strategies are the same as their non-prefixed equivalents. The only difference is that they use different authorization views behind the scenes by setting a `pathModifier`. The feature introduces these views:


#### EducationOrganizationIdToContactUSIIncludingDeletes
<details>
  <summary>Definition</summary>

  ```sql
  CREATE VIEW auth.EducationOrganizationIdToContactUSIIncludingDeletes(SourceEducationOrganizationId, ContactUSI) AS
      -- Intact StudentSchoolAssociation and intact StudentContactAssociation
      SELECT	SourceEducationOrganizationId, ContactUSI
      FROM	auth.EducationOrganizationIdToContactUSI

      UNION

      -- Intact StudentSchoolAssociation and deleted StudentContactAssociation
      SELECT edOrgs.SourceEducationOrganizationId, spa_tc.OldContactUSI as ContactUSI
      FROM    auth.EducationOrganizationIdToEducationOrganizationId edOrgs
          JOIN edfi.StudentSchoolAssociation ssa ON edOrgs.TargetEducationOrganizationId = ssa.SchoolId
          JOIN tracked_changes_edfi.StudentContactAssociation spa_tc ON ssa.StudentUSI = spa_tc.OldStudentUSI

      UNION

      -- Deleted StudentSchoolAssociation and intact StudentContactAssociation
      SELECT	edOrgs.SourceEducationOrganizationId, spa.ContactUSI
      FROM    auth.EducationOrganizationIdToEducationOrganizationId edOrgs
          JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId
          JOIN edfi.StudentContactAssociation spa ON ssa_tc.OldStudentUSI = spa.StudentUSI

      UNION

      -- Deleted StudentSchoolAssociation and StudentContactAssociation
      SELECT	edOrgs.SourceEducationOrganizationId, spa_tc.OldContactUSI as ContactUSI
      FROM    auth.EducationOrganizationIdToEducationOrganizationId edOrgs
          JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId
          JOIN tracked_changes_edfi.StudentContactAssociation spa_tc ON ssa_tc.OldStudentUSI = spa_tc.OldStudentUSI;
  ```
</details>

#### EducationOrganizationIdToStaffUSIIncludingDeletes
<details>
  <summary>Definition</summary>

  ```sql
  CREATE VIEW auth.EducationOrganizationIdToStaffUSIIncludingDeletes(SourceEducationOrganizationId, StaffUSI) AS
      SELECT	SourceEducationOrganizationId, StaffUSI
      FROM	auth.EducationOrganizationIdToStaffUSI edOrgToStaff
      
      UNION

      -- Deleted employment
      SELECT	edOrgs.SourceEducationOrganizationId, emp_tc.OldStaffUSI as StaffUSI
      FROM	auth.EducationOrganizationIdToEducationOrganizationId edOrgs
              JOIN tracked_changes_edfi.StaffEducationOrganizationEmploymentAssociation emp_tc
                  ON edOrgs.TargetEducationOrganizationId = emp_tc.OldEducationOrganizationId

      UNION

      -- Deleted assignments
      SELECT	edOrgs.SourceEducationOrganizationId, assgn_tc.OldStaffUSI as StaffUSI
      FROM	auth.EducationOrganizationIdToEducationOrganizationId edOrgs
              JOIN tracked_changes_edfi.StaffEducationOrganizationAssignmentAssociation assgn_tc
                  ON edOrgs.TargetEducationOrganizationId = assgn_tc.OldEducationOrganizationId;
  ```
</details>

#### EducationOrganizationIdToStudentUSIIncludingDeletes
<details>
  <summary>Definition</summary>

  ```sql
  CREATE VIEW auth.EducationOrganizationIdToStudentUSIIncludingDeletes(SourceEducationOrganizationId, StudentUSI) AS
      SELECT SourceEducationOrganizationId, StudentUSI
      FROM auth.EducationOrganizationIdToStudentUSI

      UNION

      SELECT edOrgs.SourceEducationOrganizationId, ssa_tc.OldStudentUSI as StudentUSI
      FROM auth.EducationOrganizationIdToEducationOrganizationId edOrgs
          JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId;
  ```
</details>

#### EducationOrganizationIdToStudentUSIThroughDeletedResponsibility
<details>
  <summary>Definition</summary>

  ```sql
  CREATE OR REPLACE VIEW auth.EducationOrganizationIdToStudentUSIThroughDeletedResponsibility AS
      SELECT  edOrgs.SourceEducationOrganizationId, seora.StudentUSI
      FROM    auth.EducationOrganizationIdToEducationOrganizationId edOrgs
              INNER JOIN edfi.StudentEducationOrganizationResponsibilityAssociation seora
                  ON edOrgs.TargetEducationOrganizationId = seora.EducationOrganizationId

      UNION

      SELECT	edOrgs.SourceEducationOrganizationId, OldStudentUSI as StudentUSI
      FROM	auth.EducationOrganizationIdToEducationOrganizationId edOrgs
              INNER JOIN tracked_changes_edfi.StudentEducationOrganizationResponsibilityAssociation seora_tc
                  ON edOrgs.TargetEducationOrganizationId = seora_tc.OldEducationOrganizationId;
  ```
</details>

These strategies are built on top of the authorization logic described in [auth.md](auth.md), meaning they support the same combination mechanics, although they are not combined with other strategies as of today.

The `ReadChanges` action has to be configured with the equivalent authorization strategy, or strategies, as the `Read` action. The strategy equivalents are listed below:

| Read action                                        | ReadChanges action                                                   |
| -------------------------------------------------- | -------------------------------------------------------------------- |
| NoFurtherAuthorizationRequired                     | NoFurtherAuthorizationRequired                                       |
| NamespaceBased                                     | NamespaceBased                                                       |
| OwnershipBased                                     | Not supported                                                        |
| RelationshipsWithEdOrgsAndPeople                   | RelationshipsWithEdOrgsAndPeopleIncludingDeletes                     |
| RelationshipsWithEdOrgsOnly                        | RelationshipsWithEdOrgsOnly                                          |
| RelationshipsWithPeopleOnly                        | Not supported                                                        |
| RelationshipsWithStudentsOnly                      | RelationshipsWithStudentsOnlyIncludingDeletes                        |
| RelationshipsWithStudentsOnlyThroughResponsibility | RelationshipsWithStudentsOnlyThroughResponsibilityIncludingDeletes   |
| RelationshipsWithEdOrgsOnlyInverted                | RelationshipsWithEdOrgsOnlyInverted                                  |
| RelationshipsWithEdOrgsAndPeopleInverted           | Not supported                                                        |
| Custom view-based strategies                       | Custom view-based strategies (see `Custom view-based strategies` below) |

The OwnershipBased strategy is explicitly unsupported as documented in [OwnershipBasedAuthorizationFilterDefinitionsFactory](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/10e54ef6a417b036d27a9d23391500069ba52794/Application/EdFi.Ods.Api/Security/AuthorizationStrategies/OwnershipBased/OwnershipBasedAuthorizationFilterDefinitionsFactory.cs#L76).

Consider the `EducationOrganizationIdToContactUSIIncludingDeletes` view:

```sql
CREATE VIEW [auth].[EducationOrganizationIdToContactUSIIncludingDeletes] AS 
-- Current EdOrgHierarchy + Current StudentSchoolAssociation + Current StudentContactAssociation
SELECT 
  SourceEducationOrganizationId, 
  ContactUSI 
FROM 
  auth.EducationOrganizationIdToContactUSI 
UNION 
-- Current EdOrgHierarchy + Current StudentSchoolAssociation + Deleted/Key-changed StudentContactAssociation
SELECT 
  edOrgs.SourceEducationOrganizationId, 
  spa_tc.OldContactUSI as ContactUSI 
FROM 
  auth.EducationOrganizationIdToEducationOrganizationId edOrgs 
  JOIN edfi.StudentSchoolAssociation ssa ON edOrgs.TargetEducationOrganizationId = ssa.SchoolId 
  JOIN tracked_changes_edfi.StudentContactAssociation spa_tc ON ssa.StudentUSI = spa_tc.OldStudentUSI 
UNION 
-- Current EdOrgHierarchy + Deleted/Key-changed StudentSchoolAssociation + Current StudentContactAssociation
SELECT 
  edOrgs.SourceEducationOrganizationId, 
  spa.ContactUSI 
FROM 
  auth.EducationOrganizationIdToEducationOrganizationId edOrgs 
  JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId 
  JOIN edfi.StudentContactAssociation spa ON ssa_tc.OldStudentUSI = spa.StudentUSI 
UNION 
-- Current EdOrgHierarchy + Deleted/Key-changed StudentSchoolAssociation + Deleted/Key-changed StudentContactAssociation
SELECT 
  edOrgs.SourceEducationOrganizationId, 
  spa_tc.OldContactUSI as ContactUSI 
FROM 
  auth.EducationOrganizationIdToEducationOrganizationId edOrgs 
  JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId 
  JOIN tracked_changes_edfi.StudentContactAssociation spa_tc ON ssa_tc.OldStudentUSI = spa_tc.OldStudentUSI;
```

These `*IncludingDeletes` views consider current, deleted, and key-changed PrimaryAssociations against the **current** EdOrgHierarchy. Generally speaking, if a token had access to the resource item when it was deleted or updated, then the `/deletes` and `/keyChanges` endpoints grant authorization and return the item.

#### Authorization peculiarities

##### KeyChanges are always authorized based on the old values
Let's take a closer look at the authorization SQL used by the `/grades/keyChanges` endpoint:

```sql
SELECT DISTINCT 
  c.Id, 
  MIN(c.ChangeVersion) AS InitialChangeVersion, 
  MAX(c.ChangeVersion) AS FinalChangeVersion 
FROM 
  tracked_changes_edfi.Grade AS c 
  INNER JOIN auth.EducationOrganizationIdToEducationOrganizationId AS rba0 ON c.OldSchoolId = rba0.TargetEducationOrganizationId 
  INNER JOIN auth.EducationOrganizationIdToStudentUSIIncludingDeletes AS rba1 ON c.OldStudentUSI = rba1.StudentUSI 
WHERE 
  c.NewBeginDate IS NOT NULL -- Exclude tombstones
  AND (
      rba0.SourceEducationOrganizationId IN (SELECT Id FROM @p0) -- Auth check: Relationship with EdOrg
      AND rba1.SourceEducationOrganizationId IN (SELECT Id FROM @p1) -- Auth check: Relationship with People
  ) 
```

Notice that, for keyChanges, the authorization checks are done only against the old values. This means that a token that has access to the old school/student but doesn't have access to the new ones will still be able to read the keyChange record.

##### Once an EdOrgId has access to a person-securable resource, it will forever have access to its deletes and key changes

The `EducationOrganizationIdToContactUSIIncludingDeletes` authorization view above sources PrimaryAssociations from the current table, such as `edfi.StudentSchoolAssociation`, and the deleted or key-changed table, such as `tracked_changes_edfi.StudentSchoolAssociation`. This is needed to grant access to resource items whose PrimaryAssociation was deleted or key-changed. However, the `tracked_changes_edfi.StudentSchoolAssociation` table is not filtered by its ChangeVersion, meaning that an EdOrgId that is no longer associated with a Person will continue to have access to the key changes and deletes of the affected person-securable resource items.

##### Education Organization Ids are authorized against the current hierarchy

The inverse happens when authorizing an EdOrgId. It is always authorized against the current hierarchy. For example, if a LocalEducationAgency changes its parent, the affected EdOrgIds will stop seeing *all* deletes and key changes for the affected resource items, so downstream APIs will not be able to retrieve changes up to the point when they had access.

Arguably, a more correct design would store whether an EducationOrganizationId had access to a resource item when it was deleted or key-changed, but downstream APIs likely already account for and rely on these peculiarities.

### Snapshots

Database snapshots provide a mechanism for downstream APIs to make requests that are served from a static copy of the ODS database isolated from ongoing changes.

Snapshots address the following two issues described in the `Scenarios that could lead to synchronization failures` section below:

- Using limit/offset without using snapshots
- Unresolved references when not using snapshots

#### The `Use-Snapshot` header

The feature introduces a `Use-Snapshot` request header that, when set to `true`, redirects the request to the configured snapshot connection string instead of the primary ODS database. The header is honored by live resource and descriptor endpoints, `/deletes`, `/keyChanges`, and `/availableChangeVersions`.

```http
GET /data/v3/ed-fi/grades
Use-Snapshot: true
```

A few constraints are enforced when the header is supplied:

- Snapshots are read-only. Any non-`GET` request returns `405 Method Not Allowed` with an `Allow: GET` response header (see [SnapshotsAreReadOnlyResult](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/main/Application/EdFi.Ods.Features/ChangeQueries/ActionResults/SnapshotsAreReadOnlyResult.cs)).
- If no snapshot connection string is configured for the ODS instance, the request fails with `404 Not Found`.
- If a snapshot connection string is configured but the underlying database cannot be reached, the [SnapshotNotFoundExceptionTranslator](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/main/Application/EdFi.Ods.Features/ChangeQueries/ExceptionHandling/SnapshotNotFoundExceptionTranslator.cs) returns the same `404 Not Found` response.
- If both `Snapshot` and `ReadReplica` are configured, and the request comes with the `Use-Snapshot: true` header, the `Snapshot` derivative takes precedence over the `ReadReplica`.

The API does not create or drop the snapshot itself. It only routes requests against a snapshot database that is expected to have been created beforehand, such as SQL Server's `CREATE DATABASE ... AS SNAPSHOT OF ...` or a PostgreSQL backup/restore clone.

#### Table structure

The Admin database stores the connection string of each derivative ODS (snapshot or read-replica) per ODS instance in the `dbo.OdsInstanceDerivative` table:

```sql
CREATE TABLE [dbo].[OdsInstanceDerivative](
    [OdsInstanceDerivativeId] INT IDENTITY(1,1) PRIMARY KEY NOT NULL,
    [OdsInstanceId]           INT NOT NULL,
    [DerivativeType]          NVARCHAR(50) NOT NULL,   -- 'Snapshot' or 'ReadReplica'
    [ConnectionString]        NVARCHAR(500) NULL,
    CONSTRAINT [UC_OdsInstanceDerivative_OdsInstanceId_DerivativeType] UNIQUE(OdsInstanceId, DerivativeType)
);
```

Only the `Snapshot` derivative is consulted by the `Use-Snapshot` header path; `ReadReplica` is used independently for offloading regular reads. The unique constraint enforces that only one `Snapshot` or `ReadReplica` is configured per ODS instance.

At startup, the API reads and caches the derivatives for the time configured in `apiSettings.Caching.OdsInstances.AbsoluteExpirationSeconds` (default 300 seconds).

### Dependency Order Endpoint

The ODS API provides the `/metadata/data/v3/dependencies` endpoint that returns the order in which resources should be created/updated/deleted taking into account their reference chain and authorization.

An example response is:

```json
{
  ...
  {
    "resource": "/ed-fi/contacts",
    "order": 3,
    "operations": [
      "Create"
    ]
  },
  {
    "resource": "/ed-fi/students",
    "order": 3,
    "operations": [
      "Create"
    ]
  },
  ...
  {
    "resource": "/ed-fi/studentSchoolAssociations",
    "order": 13,
    "operations": [
      "Create",
      "Update"
    ]
  },
  ...
  {
    "resource": "/ed-fi/students",
    "order": 14,
    "operations": [
      "Update"
    ]
  },
  ...
}
```

The response contains ordered groups of live resource endpoints that can be loaded at the same time. "Delete" operations are to be performed at the reverse order of Create operations.

This endpoint is already implemented in DMS.

### Client extraction logic

The recommended implementation of a data synchronization tool follows this process:

Repeating (on a schedule):

1. Obtain the saved ChangeVersion from the previous synchronization (`0` if this is the first execution) and add 1, this becomes the `MinChangeVersion`.
2. Obtain the source system's newest ChangeVersion using the `/availableChangeVersions` endpoint, this becomes the `MaxChangeVersion`.
3. Iterate through all resources in dependency order; on each resource:
   1. Execute the `/keyChanges` endpoint, specifying the `MinChangeVersion` and `MaxChangeVersion` on the source API, and PUT the new identifying values to the downstream API.
   2. Extract the latest representation of the resource items, using the live resource GET-many endpoint such as `/students`, specifying the `MinChangeVersion` and `MaxChangeVersion` on the source API, and POST the new representations to the downstream API.
4. Iterate through all resources in reverse dependency order; on each resource:
   1. Execute the `/deletes` endpoint, specifying the `MinChangeVersion` and `MaxChangeVersion` on the source API, and DELETE the items on the downstream API.
5. If successful, save the new ChangeVersion value for future change processing.

Ed-Fi provides the [API Publisher](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-API-Publisher), which follows this process out of the box.

As written, the process skips a change whose transaction was still open when step 2 read the newest ChangeVersion. That change commits with a version at or below the value saved in step 5, and step 1 of every later run starts above it. See [Disregarding uncommitted transactions](#disregarding-uncommitted-transactions) for how a tool avoids that.

#### Order of operations

The execution order above (KeyChanges -> Upserts -> Deletes) is important because:

##### Deletes must come after key changes

Tombstones are stored with the latest identifying values the resource had at the time of deletion.

If a resource changed its identifying values and was then deleted, the key change has to be synchronized first so that the delete operation can find the resource to delete.

##### Deletes must come after Upserts

If a resource reference is updated to point from `A` to `B`, the update must be executed before the delete. Otherwise, deleting `A` will fail because the downstream API still has entries referencing `A`. Running upserts first gives the synchronization tool a chance to remove old references.

##### Key changes must be before Upserts

If a resource changed its identifying values and key changes were synchronized after upserts, the synchronization tool would create a new resource, then attempt to apply the key change and fail because there is already a resource with the same identifying values.

This execution order is not perfect, but it is the least likely to fail. See `Deleting a resource and updating another resource's identity to be the same as the one deleted` below for more information.

### Scenarios that could lead to synchronization failures

The list below contains known issues that could cause resource entries to fail synchronization, such as entries that cannot be posted to the downstream system because of missing references. It also contains more dangerous scenarios that could lead to silent, permanent resource desynchronization.

Note that some of these issues apply even when using snapshots.

#### Missed resource entries due to authorization

Assume a student is associated with School `255901001`, and a downstream API only has access to `255901002`, meaning the downstream API does not see the student-related data.

After some time, the student also gets associated with `255901002`. The downstream API will extract the new StudentSchoolAssociation on the next synchronization; however, it will fail because it references a student that was never extracted. The student's ChangeVersion remains the same after the StudentSchoolAssociation creation.

Synchronization logic must handle this scenario. For example, API Publisher handles it out of the box in [PostResourceProcessingBlocksFactory](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-API-Publisher/blob/99a1712db47c4b1284080fa8c0d2bc7a9a2b2fa5/src/EdFi.Tools.ApiPublisher.Connections.Api/Processing/Target/Blocks/PostResourceProcessingBlocksFactory.cs#L487) by parsing StudentSchoolAssociation's `Bad Request` response, extracting the related student on the fly, and retrying the StudentSchoolAssociation creation.

However, there is another related issue: resources authorized based on the existence of a StudentSchoolAssociation, such as StudentTransportation, will not get extracted once the downstream API gains access because their ChangeVersion is behind the downstream API's current change window.

The same issue can happen for any scenario where the downstream API gains access to old data, for example when adding an EdOrgId to the downstream API's token, updating the EdOrg hierarchy in a way that adds accessible EdOrgIds, or creating PrimaryAssociations.

There are no known mitigations other than triggering a full synchronization or granting full access to downstream APIs, which might not be recommended.

#### Using limit/offset without using snapshots

Assume you are extracting `/students` with a ChangeVersion window from 0 to 5,000. Since your page size is 500, you have to request 10 pages. If someone updates a student in the middle of the extraction, such as changing `personalIdentificationDocuments`, the student's ChangeVersion gets updated to 5,001. That value is outside your extraction window, so the student is no longer returned. This shifts the remaining students and can silently skip a student by moving it into an already-paged offset.

Mitigations:

- Sourcing from a snapshot
- Using reverse paging (see below)
- Not specifying a MaxChangeVersion filter (not recommended, see below)

#### Not specifying a MaxChangeVersion filter and not using snapshots

You might attempt to work around the previous issue by not specifying the MaxChangeVersion filter during synchronization. However, this opens the door to another issue. Suppose you are synchronizing `/studentSchoolAssociations`, have already applied its key changes, and are now applying upserts. Then someone changes the identifying values of a StudentSchoolAssociation. When you reach it, you will see it as a new StudentSchoolAssociation, triggering an insert instead of an update. On the next synchronization run, you will attempt to execute the key change, but it will fail because there is already a StudentSchoolAssociation with the same identifying values, leaving the system with two entries instead of one.

Mitigations:

- Always specify a MaxChangeVersion filter when not using snapshots

#### Unresolved references when not using snapshots

Assume you are synchronizing changes without using snapshots and the next scenario happens:

- A Student gets created on ChangeVersion = 10, then updated on ChangeVersion = 30
- A StudentTransportation gets created on ChangeVersion = 15

You're extracting the change window from 10 to 20, since the student got updated outside your extraction window it will not get extracted, and attempting to create the StudentTransportation will fail because it references the student.

Mitigations:

- Take note of the failed entries and retry them on the next synchronization run (requires local storage)

#### Disregarding uncommitted transactions

The `/availableChangeVersions` endpoint calculates the NewestChangeVersion by retrieving the latest value from the `changes.ChangeVersionSequence`. The sequence's maximum value includes changes from uncommitted transactions. If someone creates a snapshot in the middle of a long-running transaction, such as a cascading identity change, the snapshot will not include the uncommitted transaction's changes. However, the `/availableChangeVersions` endpoint will return a NewestChangeVersion that includes the uncommitted changes.

The same happens without a snapshot. A transaction that is still open when the tool reads the NewestChangeVersion can commit after the tool has extracted the resource it changed. Its changes then appear with versions at or below that NewestChangeVersion. On SQL Server this is the behavior with `READ_COMMITTED_SNAPSHOT ON`, which DMS provisioning enables. With that option off, a read whose window includes the open transaction's version waits for that transaction instead, and fails if its command timeout expires first.

A document that several consecutive statements of one transaction change keeps the version that the first of them allocated. Its version is therefore allocated, but not visible, from that first statement until the commit.

Synchronization tools store and use the NewestChangeVersion as the MinChangeVersion for the upcoming synchronization run, which skips the changes from the uncommitted transactions and leads to silent desynchronization.

Mitigations:

- Subtract a predefined number from the MinChangeVersion filter so that uncommitted transaction changes from the previous run get caught. The number has to cover the versions that all writers allocate while one transaction is open. Naturally, some changes will get applied twice.
- Subtract a predefined number from the MaxChangeVersion filter (not recommended when using snapshots, see below).

#### Subtracting an amount from the MaxChangeVersion while using snapshots

You might attempt to work around the previous issue by subtracting a fixed amount from the MaxChangeVersion. While effective at excluding uncommitted transactions, this can cause the next issue when you are using snapshots.

Assume you are extracting the next resources:

- A Student gets created on ChangeVersion = 10, then updated on ChangeVersion = 30
- A StudentTransportation gets created on ChangeVersion = 15

The snapshot's NewestChangeVersion is 30, but you subtract 10 to account for uncommitted transactions, so your extraction window is from 0 to 20. The synchronization will fail because you will attempt to create a StudentTransportation that references a Student that has not been extracted.

Mitigations:

- Instead of subtracting a predefined number from the MaxChangeVersion, subtract it from the MinChangeVersion.

#### Deleting a resource and updating another resource's identity to be the same as the one deleted

Assume the next operations happen:

- GradebookEntry `A` gets deleted
- GradebookEntry `B` gets updated so that its identifying values are the same as the one that got deleted

Since the synchronization tool executes key changes before deletes, it will first attempt to update GradebookEntry `B` but will fail because GradebookEntry `A` has not been deleted yet, causing a duplicate constraint error.

To mitigate this, the synchronization tool would have to interleave key changes, upserts, and deletes, ordering them by their ChangeVersion. This would ensure operations execute in the same order as they were executed in the source system. API Publisher does not currently support this.

#### Why we need to hide recreated resources from the /deletes endpoint

The `/deletes` endpoints hide recreated resources as explained above. To see why, assume they do *not* hide them, and the next operations happen:

- A student gets created on ChangeVersion = 10
- The student gets deleted on ChangeVersion = 20
- The student gets recreated (with the same uniqueId) on ChangeVersion = 30

The synchronization tool executes upserts before deletes, so it would create the recreated student and then delete it, leaving the downstream API without the student.

One might be tempted to execute deletes before upserts, but that brings other issues described in the `Client extraction logic` section above.

#### Dependencies endpoint might return a wrong ordering when some optional references are initialized

The Data Standard model has references that result in cycles. The dependencies endpoint removes the cycles by ignoring some optional references in [ResourceLoadGraphFactory](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/e489317ea77f245aff99d57374165c238848f9a0/Application/EdFi.Ods.Common/Models/Graphs/ResourceLoadGraphFactory.cs#L74). That makes a usable acyclic order, but if your actual resource data includes an optional reference that was removed to break a cycle, posting it can still hit a reference-not-found failure.

To mitigate this issue, synchronization tools would have to implement the same retry logic described in the `Unresolved references when not using snapshots` issue above.

### Reverse Paging (alternative to snapshots)

Reverse paging is an extraction method first described by EA; [see its details here](https://github.com/edanalytics/edfi_api_client?tab=readme-ov-file#reverse-paging). It fixes the `Using limit/offset without using snapshots` issue described above and aims to be an alternative to snapshots. However, it has limitations and requires special handling in the synchronization tool.

In short, it reverses the paging order in which a resource is extracted. It starts with the highest offset and ends with the smallest offset. If an entry gets updated halfway through the extraction, meaning its ChangeVersion moves out of the extraction window, the shifted entries are seen again instead of being skipped.

However, this extraction method is susceptible to entries suddenly appearing in the ChangeVersion extraction window. This can happen when uncommitted transactions get committed, consider the next scenario:

| ResourceId | CommittedChangeVersion | Uncommitted ChangeVersion |
| ---------- | ---------------------- | ------------------------- |
| 1          | 10                     | 140                       |
| 2          | 101                    | N/A                       |
| 3          | 102                    | N/A                       |

Syncing ChangeVersion window 100 to 150

Total-count is 2 (at the start of the sync)

Page 1 extraction

Offset: 1

Limit: 1

Extracted IDs: [3]

Resource `1` uncommitted transaction gets committed.

Page 2 extraction

Offset: 0

Limit: 1

Extracted IDs: [1]

Resource ID `2` does not get extracted, silently desynchronizing.

The resource types that get synced first are the most susceptible to this issue because uncommitted transactions become committed as time passes during synchronization. One can mitigate this by subtracting an amount from the MaxChangeVersion filter to exclude potentially uncommitted transactions.

Additionally, this extraction method is susceptible to the `Unresolved references when not using snapshots` issue described above, meaning it requires retry logic in the synchronization tool.

API publisher already supports reverse paging, but it doesn't support the retry logic needed to solve the `Unresolved references when not using snapshots` issue.

### How to disable the feature

The feature is enabled by default, and the DB backups used by the Minimal and Populated templates include Change Queries objects.

To disable the feature, set `ApiSettings:Features:ChangeQueries` to `false` in the `appsettings.json` file of the EdFi.Ods.WebApi project.

Users must also remove the related DB objects by following the [disabling Change Queries instructions](https://docs.ed-fi.org/reference/ods-api/platform-dev-guide/features/changed-record-queries/#disabling-change-queries). In summary, they have to execute scripts that:

- Drop tracking triggers
- Drop tracking tables
- Drop auth views
- Drop ChangeVersion column on resource tables
- Drop GetMaxChangeVersion function
- Drop ChangeVersionSequence sequence
- Drop schemas

## What needs to be done in DMS

Many downstream applications in the field connect to the API through the Change Queries feature. To avoid imposing additional work on implementers when migrating from ODS to DMS, the Change Queries feature should avoid introducing breaking changes.

DMS will implement the same Change Queries design as ODS unless specified in the remainder of this document.

We will use the rewrite to make these improvements over ODS:

- Descriptor `/deletes` endpoints will correctly hide recreated descriptors.
- Resource `/deletes` endpoints will correctly hide recreated resources that reference recreated descriptors.
- Concrete abstract resources, such as School, will now get their own `tracked_changes*` table to support SecurableElement overrides.

### Out of scope
The next features are deferred:
- Allow disabling the ChangeQueries feature

### Database Model

#### Derived tracked-change inventory

Change Query database semantics are compiled into the shared `DerivedRelationalModelSet` defined in [compiled-mapping-set.md](compiled-mapping-set.md), not inferred inside dialect DDL string generation.

The derived model must include SQL-free inventory for:

- `TrackedChangeTableInfo` entries for per-resource tracked-change tables and the shared descriptor tracked-change table, including the standard `Id`, `ChangeVersion`, `DocumentId`, `CreatedAt`, and routing-only descriptor `ResourceKeyId` system columns.
- `TrackedChangeColumnInfo` entries for each tracked old/new value in `ValueColumnsInTableOrder`, including the source JsonPath, canonical storage column when key unification applies, separate old/new nullability, scalar type, and column role.
- `TrackedChangeDescriptorJoinInfo` entries for descriptor reference paths that must be materialized as `Namespace` and `CodeValue`.
- `TrackedChangePersonJoinInfo` entries for Student, Contact, and Staff `SecurableElements` paths that must materialize the person resource `DocumentId`.
- `DocumentStamping.ChangeTracking` on the affected `TriggerKindParameters.DocumentStamping` trigger inventory entries.

The `*IncludingDeletes` authorization views used by `ReadChanges` are the exception: their `ReadChangesAuthorizationViewInfo` entries are a static structural inventory owned by `AuthObjectDefinitions.ReadChangesAuthorizationViewDefinitions` in `Backend.External`, not part of `DerivedRelationalModelSet`, because their shape never varies with the effective schema (see [compiled-mapping-set.md](compiled-mapping-set.md)). Their emission is gated per model set by people-auth availability plus the presence of the five required `tracked_changes_edfi` association tables.

The model derivation pass owns the semantic decisions: which resources get tracked-change tables, which columns are included, how duplicate canonical columns are de-duplicated, and which descriptor/person joins are needed. PostgreSQL and SQL Server emitters render this inventory mechanically into tables, triggers, indexes, views, manifests, and fixture outputs. Runtime Change Query SQL planning must consume the same inventory so endpoint selection, authorization, generated DDL, and manifests cannot drift.

#### `tracked_changes*` tables

Similar to ODS, each resource will get an accompanying `TrackedChangeTableInfo` with the `tracked_changes_<ProjectName>.<ResourceName>` naming convention. The usual DMS identifier-shortening logic applies to avoid exceeding the PostgreSQL length limit.

These tables are similar to the corresponding live tables.

Tracked-change system columns are fixed by role, not by ApiSchema value metadata:

- `Id` stores `dms.Document.DocumentUuid` as PostgreSQL `uuid` / SQL Server `uniqueidentifier`.
- `ChangeVersion` stores the bumped `dms.Document.ContentVersion` as `bigint`.
- `DocumentId` stores the tracked document's `dms.Document.DocumentId` as `bigint NOT NULL`, read from the row being deleted or changed (the `OLD` row in PostgreSQL, the `deleted` row in SQL Server). It has no `Old`/`New` pairing because a document's DocumentId never changes, so it carries no prefix. It is present on every tracked-change table, including the shared descriptor table. Custom view-based `ReadChanges` authorization reads it for a self-basis and for tombstone-aware views; see "Custom view-based strategies" below.
- `CreatedAt` stores the tracked row insert timestamp as PostgreSQL `timestamp with time zone DEFAULT now()` / SQL Server `datetime2(7) DEFAULT sysutcdatetime()`.
- `ResourceKeyId smallint NOT NULL` is present on the shared descriptor tracked-change table.
  It captures the deleted/changed row's qualified type and routes historical rows to the requested
  endpoint through `MappingSet.ResourceKeyIdByResource`. It remains usable after both live descriptor
  and document are deleted, without a live-owner FK. The history index leads with
  `(ResourceKeyId, ChangeVersion)`. No descriptor Discriminator is stored. Abstract identity
  discriminators and the preceding historical ODS examples are unchanged.

The `TrackedChangeColumnInfo` value-column list should include the corresponding columns that result from combining the `IdentityJsonPaths` and `SecurableElements` paths from the resource's ApiSchema.json. They should be included twice, with `Old` and `New` prefixes applied directly to the source column name, for example `OldSchoolId_Unified` and `NewStudent_DocumentId`.

On SQL Server, every string `TrackedChangeColumnInfo` whose origin includes identity is a copied
identity value and must be emitted with the DMS identity collation,
`COLLATE SQL_Latin1_General_CP1_CI_AS`. This includes descriptor `Namespace`/`CodeValue`
projections and the shared descriptor table's `Old*`/`New*` `Namespace`/`CodeValue`. Change Query
`/deletes` anti-joins compare these historical `Old*` values to live identity columns to detect
recreated rows; letting them inherit a case-sensitive database default would make those probes
default-dependent or collation-conflicted. Routing-only values such as the shared descriptor
`ResourceKeyId` are not identity text. Descriptor recreation probes and history custom-view seeks
compare the lowered whole URI rebuilt from the retained `Namespace` and `CodeValue`, folded inside
`LOWER` under the identity collation (see "/deletes endpoints" below), so the column collation also
pins what the fold reads. This identity-collation contract is owned by Epic 21 (DMS-1443, SQL Server
identity collation contract; DMS-1455 for the Change Query descriptor probes).

Each `TrackedChangeColumnInfo` carries `IsOldColumnNullable` and `IsNewColumnNullable` separately because tombstones populate only old values. `IsOldColumnNullable` follows the tracked source value's nullability. `IsNewColumnNullable` is normally `true` because delete tombstones leave `New*` columns null; key-change rows populate the new values when present.

If a path is a descriptor reference, the inventory includes the descriptor's `Namespace` and
`CodeValue`. `TrackedChangeDescriptorJoinInfo` joins the old/new `int ..._DescriptorId` storage
value to `dms.Descriptor.DescriptorId`, including copied document-reference identity parts and
unified canonical storage, and identifies the qualified descriptor resource. The two value-column
entries reference that join by `DescriptorJoinName`. Runtime seeks use that type's compile-time
`ResourceKeyId` from `MappingSet.ResourceKeyIdByResource`, preserving same-named types across
projects. Responses reconstruct original-case `<namespace>#<codeValue>` from retained snapshots;
they do not require the live descriptor or document row to survive.

If a path is backed by a column that participates in key unification, include the canonical storage column instead of the generated alias column. This is both a de-duplication rule and an ODS compatibility rule: tracked-change rows record the shared stored identity value, not each presence-gated binding-site value.

If the same canonical column has been included multiple times (because of key unification) only include it once.

For people `SecurableElements` paths, we will also store the Student, Contact, or Staff `DocumentId`. The corresponding `TrackedChangePersonJoinInfo` still records the resource-table chain from the subject to the person resource, which names the column (`OldStudentSectionAssociation_Student_DocumentId`) and lets the `ReadChanges` planner match a securable path to its column, but the trigger does not walk that chain. Every root-level reference stores binding columns for all of the referenced resource's flattened identity parts (see [flattening-reconstitution.md](flattening-reconstitution.md)), so the person's unique id is always on the subject row, and the join info also carries a **natural-key seek**: the person table's identity column paired with the subject binding column the securable path resolves to. The trigger emits one join per person column, `edfi.Student p ON p.StudentUniqueId = del.StudentSectionAssociation_StudentUniqueId`, against the old row for `Old*` values and the new row for `New*` values, for deletes and key changes alike. It seeks the person's `UX_<Person>_RefKey` index. The `TrackedChangeColumnInfo` entry references the join by `PersonJoinName`; it does not duplicate the join definition. Seeking with the row's own values rather than hopping live intermediates is what keeps the old person correct under cascading key changes; see "KeyChanges are always authorized based on the old values" below.

Some `SecurableElements` paths might result in nullable `Old*` and `New*` value columns because of overrides, such as the `StudentAssessment` override.

Apart from people `SecurableElements` and the row's own `DocumentId` system column, we do not need to store surrogate keys, such as DocumentIds or DescriptorIds.

The inventory will also contain a `TrackedChangeTableInfo` for each concrete abstract resource to support SecurableElement overrides, such as `OrganizationDepartment`.

MSSQL table definition example for the Grade resource:

```sql
CREATE TABLE [tracked_changes_edfi].[Grade]
(
    [OldGradeTypeDescriptor_Namespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewGradeTypeDescriptor_Namespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldGradeTypeDescriptor_CodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewGradeTypeDescriptor_CodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldGradingPeriodGradingPeriod_GradingPeriodName] nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewGradingPeriodGradingPeriod_GradingPeriodName] nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldSchoolId_Unified] bigint NOT NULL,
    [NewSchoolId_Unified] bigint NULL,
    [OldSchoolYear_Unified] int NOT NULL,
    [NewSchoolYear_Unified] int NULL,
    [OldStudentSectionAssociation_BeginDate] date NOT NULL,
    [NewStudentSectionAssociation_BeginDate] date NULL,
    [OldStudentSectionAssociation_LocalCourseCode] nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewStudentSectionAssociation_LocalCourseCode] nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldStudentSectionAssociation_SectionIdentifier] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewStudentSectionAssociation_SectionIdentifier] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldStudentSectionAssociation_SessionName] nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewStudentSectionAssociation_SessionName] nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldStudentSectionAssociation_StudentUniqueId] nvarchar(32) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewStudentSectionAssociation_StudentUniqueId] nvarchar(32) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldStudentSectionAssociation_Student_DocumentId] bigint NOT NULL,
    [NewStudentSectionAssociation_Student_DocumentId] bigint NULL,
    [Id] uniqueidentifier NOT NULL,
    [ChangeVersion] bigint NOT NULL,
    [DocumentId] bigint NOT NULL,
    [CreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_tracked_changes_edfi_Grade_CreatedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_tracked_changes_edfi_Grade] PRIMARY KEY CLUSTERED ([ChangeVersion])
);
```

All descriptor types will be stored in the same `TrackedChangeTableInfo` of kind `SharedDescriptor`, rendered as `tracked_changes_edfi.Descriptor`, even descriptors that belong to extensions. This follows ODS's convention. The shared descriptor tracked-change table covers every `ConcreteResourceModel` whose `StorageKind = SharedDescriptorTable` in the same `DerivedRelationalModelSet`; manifests and runtime query planning derive descriptor coverage from that existing resource inventory rather than duplicating a coverage list on the tracked-change table.

MSSQL table definition example for the shared `tracked_changes_edfi.Descriptor`:

```sql
CREATE TABLE [tracked_changes_edfi].[Descriptor]
(
    [OldNamespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewNamespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [OldCodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewCodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [ResourceKeyId] smallint NOT NULL,
    [Id] uniqueidentifier NOT NULL,
    [ChangeVersion] bigint NOT NULL,
    [DocumentId] bigint NOT NULL,
    [CreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_tracked_changes_edfi_Descriptor_CreatedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_tracked_changes_edfi_Descriptor] PRIMARY KEY CLUSTERED ([ChangeVersion])
);
```

The shared descriptor history has no FK to a live owner. Its `DocumentId` remains `bigint` for
self-basis/tombstone-aware custom views; it is not the descriptor's compact primary key.

##### Operational considerations: tracked-change table volume

The per-resource `tracked_changes_*` tables and the shared `tracked_changes_edfi.Descriptor` are append-only stores of deletes (tombstones) and key-changes. Over very long-running deployments, or in workloads with a high volume of deletes or identity changes, they can take up a disproportionate share of database storage.

DMS does not automate truncation of these tables in v1. The same operational guidance ODS surfaces applies: implementers can truncate the affected `tracked_changes_*` tables periodically when retention is no longer required. The only consequence is loss of visibility into deletes and key-changes that occurred before the truncation — clients whose last-seen `ChangeVersion` predates the truncation point will not see those events on subsequent `/deletes` and `/keyChanges` reads and must perform a full resync.

Because typical ODS deployments rotate per school year, ODS does not automate this either, and DMS adopts the same default.

<a id="concrete-resource-contentversion--contentlastmodifiedat-mirror"></a>

#### Concrete-resource version mirror and authoritative timestamp

Each `ConcreteResourceModel` with `StorageKind = RelationalTables` has a `ContentVersion` mirror, an authoritative `ContentLastModifiedAt` and a creation-time `ContentCreatedAt` on its root table. The shared `dms.Descriptor` table has the same three columns. The `*_Stamp` triggers copy the document version and generate the owner timestamp in the same transaction, and an owner insert sets `ContentCreatedAt` and the initial `ContentLastModifiedAt` from one timestamp; `dms.Document` has neither timestamp. `ContentCreatedAt` is not a representation stamp; [update-tracking.md](update-tracking.md) §"Creation time (normative)" defines its lifetime rules.

These owner stamps let SQL-side integrators (and the existing ODS-shaped community tooling, including the API Publisher and dashboard datastores) read change-version and last-modified per row without joining `dms.Document`, and let live resource and descriptor endpoints serve `?minChangeVersion=X&maxChangeVersion=Y` as a single-table range seek.

**Scope** — receive the columns and a supporting `ContentVersion` index (`ContentCreatedAt` is not indexed):

- Every `ConcreteResourceModel` whose `StorageKind = RelationalTables`, regardless of project schema. This includes core resource roots (`edfi.Student`, `edfi.School`, …) and extension-project resource roots (`tpdm.Candidate`, …); they are all roots of root resources.
- The shared descriptor table `dms.Descriptor`.

Do not receive the columns:

- Child / collection tables (`edfi.SchoolAddress`, …). No independent endpoint and no window-filter consumer.
- `*Extension` resource-extension tables (`tpdm.ContactExtension`, …). Not new resources; the `DocumentId` is shared with the base document, so the base root carries their version mirror, authoritative timestamp and creation time.
- Abstract-resource union views. The columns surface through the underlying concrete root tables.

**Invariants:**

1. `dms.Document.ContentVersion` remains the lock/concurrency and enqueue authority; the root/descriptor owns its timestamp. Stamps are server-maintained by defaults, `*_Stamp` triggers and the explicit representation-restamp utility; the relational write path MUST NOT include `ContentVersion`, `ContentLastModifiedAt` or `ContentCreatedAt` in client-writable column projections.
2. For every committed transaction, `<root>.ContentVersion = dms.Document.ContentVersion` for the same `DocumentId`; the authoritative owner timestamp and representation must belong to that version. This also applies to `dms.Descriptor`, joined by its unique `DocumentId`, not its compact `DescriptorId`.
3. For representation-changing updates and deletes, a trigger fire allocates at most one `dms.ChangeVersionSequence` value per affected document and writes it to both `dms.Document` and the mirror, captured via `OUTPUT` (SQL Server) / `RETURNING` (PostgreSQL). A fire that touches only a document the current transaction has already stamped allocates nothing (see "Stamp marker" below), so the consecutive statements of a transaction on one document allocate one value. Root-resource and descriptor inserts are the exception: `dms.Document` defaults allocate the initial content stamp before the root/descriptor row is inserted, and the root/descriptor insert trigger copies that existing version and initializes its own UTC timestamp and creation time without allocating another content version. Owner timestamps are generated directly on the surviving root/descriptor, never captured from `dms.Document`. `NEXT VALUE FOR` MUST NOT be invoked a second time for the same document in the same fire.
4. There is no separate document-level identity counter; identity-projection changes are handled by the key-change workset and do not add extra mirrored document columns.
5. The `affectedDocs` CTE inside each `*_Stamp` trigger MUST exclude rows whose `inserted` / `deleted` images differ **only** in the owner metadata columns (`ContentVersion`, `ContentLastModifiedAt`, `ContentCreatedAt`): the generated value diff omits all three. This tightens the existing "no-op updates are not representation changes" rule from [update-tracking.md](update-tracking.md) §"Stamping rules" and is the mechanism that keeps nested-trigger fire safe when a child / `_ext` trigger writes the root stamps.
6. On SQL Server, the root-resource and descriptor content stamps MUST be **skipped outright** — not merely evaluated to an empty workset — when the firing cannot change anything. Invariant 5 makes the workset empty; it does not stop the optimizer from resolving the join against `dms.Document` to discover that, and that resolution takes update locks on rows the statement will never modify. The guard is `IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE(<stored column>) OR …)`, which closes two cases in one predicate: a pure `INSERT`, where both `affectedDocs` branches require a matching `deleted` row; and a stamp-only re-firing, where `deleted` is non-empty but no stored column appears in the `SET` clause. `UPDATE(column)` is a **performance pre-filter only** — it reports SET-clause membership, not value change — so it MUST range over exactly the stored columns the invariant-5 value diff uses (never the three owner metadata columns), and that diff remains authoritative. The child / `_ext` shape is deliberately unguarded: its inserted-side branch legitimately matches pure inserts, because a new collection row must stamp its root document.
7. On SQL Server, the owner stamp `UPDATE` MUST retain `WITH (FORCESEEK)`. It joins the owner table to a table variable; without the hint, the fixed cardinality estimate can permit a scan and take update locks across untouched owners. The target needs an index whose leading key is the joined `DocumentId`. Ordinary roots provide that primary key; the compact descriptor provides a unique document-association index even though its primary key is `DescriptorId`. Preserve that access path and the existing projection-work locking strategy. A missing usable index makes the hint fail with error 8622; changing the primary key alone is no reason to remove this protection.

**MSSQL column additions** — illustrated on `edfi.Student`:

```sql
ALTER TABLE [edfi].[Student]
    ADD [ContentVersion] bigint NOT NULL
        CONSTRAINT DF_Student_ContentVersion DEFAULT 0,
    [ContentCreatedAt] datetime2(7) NOT NULL
        CONSTRAINT DF_Student_ContentCreatedAt DEFAULT (sysutcdatetime()),
    [ContentLastModifiedAt] datetime2(7) NOT NULL
        CONSTRAINT DF_Student_ContentLastModifiedAt DEFAULT (sysutcdatetime());

CREATE INDEX [IX_Student_ContentVersion] ON [edfi].[Student] ([ContentVersion]);
```

PostgreSQL is the same shape with `DEFAULT 0` and `now()` defaults and `timestamp with time zone` column types.

The `ContentCreatedAt` default only satisfies `NOT NULL` before the stamping trigger runs. On SQL Server the default reads `sysutcdatetime()` separately from the `AFTER` trigger, so the root and descriptor insert firings overwrite both timestamps from one value (see the trigger excerpt below). PostgreSQL's `now()` is the transaction start time, so its root `BEFORE` trigger and descriptor `AFTER` trigger assign both columns the same value.

Every SQL Server `*_Stamp` trigger owner stamp takes its timestamp from a transaction-stable clock, matching PostgreSQL's `now()`: the first trigger stamp in a transaction reads `sysutcdatetime()` and stores it in the session context keyed by `CURRENT_TRANSACTION_ID()`, and later trigger stamps in that transaction reuse it. A stamp can still follow an earlier one in a transaction, for example a firing that writes a tracked-change row, or a document stamped again after another. Without the shared value, such a stamp in a creating transaction would leave the root's `ContentLastModifiedAt` later than its `ContentCreatedAt`.

The mirror `ContentVersion` default is a non-null sentinel, not a real change-version allocation. The production write path always goes through the `*_Stamp` trigger. Root-resource and descriptor inserts copy the existing document version initialized by its default and initialize the owner timestamp. Updates, deletes, child writes, and `_ext` writes allocate a fresh `dms.Document.ContentVersion` and mirror that captured value to surviving owners while generating their timestamps, unless the firing touches only a document the transaction has already stamped (see "Stamp marker" below). A deleted root/descriptor has no owner timestamp to update; its allocated version still feeds history.

**Stamp marker (one stamp per document per transaction).** The first stamp of a document in a transaction records a marker: the transaction, the document and the version it was given. A later firing in the same transaction returns before any other work when every row it sees belongs to the marker document and a seek by `DocumentId` shows that `dms.Document` still holds the marker version. One API write that changes several tables of a document therefore allocates one version and fires the projection-enqueue trigger once. The version is allocated at the first of those statements; see [Disregarding uncommitted transactions](#disregarding-uncommitted-transactions) for what that means for extraction tools.

- **PostgreSQL** keeps the marker in the transaction-local settings `dms.stamped_transaction`, `dms.stamped_document` and `dms.stamped_version`. A session can set the same names itself, and such a value outlives its transaction. A firing therefore reads the document and the version only when `dms.stamped_transaction` equals `pg_current_xact_id_if_assigned()`. That comparison is text against text, and the two casts are statements of their own behind it, so a value that does not carry the current transaction's id can neither match nor fail a cast.
- **SQL Server** keeps it in the session-context keys `dms.MarkerTransactionId`, `dms.MarkerDatabaseId`, `dms.MarkerDocumentId` and `dms.MarkerContentVersion`, separate from the stamp clock's keys. A hit requires `CURRENT_TRANSACTION_ID()` and `DB_ID()` to match: session context belongs to the connection, and one transaction can change two DMS databases.
- **The version check is required.** On SQL Server, session context survives a rollback to a savepoint, so the marker can name a version that was rolled back. PostgreSQL rolls the settings back with the savepoint; the check is kept there so that the marker is never trusted without the row agreeing.
- **A firing that writes a tracked-change row always allocates a fresh version**, because those rows are keyed by `ChangeVersion` alone. That is every root delete, and an identity change of a root that tracks key changes. The key change records its version as the marker; a root delete records nothing. An identity change of a root that tracks no key changes is stamped like a change of any other column.
- **The marker holds one document.** A firing that stamps several documents takes the set-based path and records no marker. A document is therefore stamped again after the transaction stamped another document in between, and by a statement that changes rows of several documents. A statement over several roots differs by engine. On SQL Server it is one firing and stamps every root; a `MERGE` is one firing per action. On PostgreSQL the root trigger fires once per row, so each row is a firing for one document: the root that holds the marker is not stamped again when the statement reaches it before any other root, and the statement leaves the marker of the root it reached last.
- **A root insert** copies the document row's version and records it as the marker. PostgreSQL's root trigger fires before the insert, also for an upsert (`INSERT ... ON CONFLICT`) whose row conflicts and is never inserted, so it records the marker only when the root row does not exist yet. [update-tracking.md](update-tracking.md) §"Initialization on insert (normative)" covers a root inserted in a later transaction than its document row.

Two API requests still allocate more than one version for a document. DMS-1723 accepted both:

- A PUT that changes the identity and also removes collection or extension rows allocates two. The removals are sent before the root update, and the key change then takes a version of its own.
- On PostgreSQL, a PUT whose identity change cascades to other documents and that also adds or changes its own collection rows allocates one version more than the documents it changes. The root trigger there fires before the row is updated, so the cascade's stamps replace the marker. On SQL Server the root trigger fires after the cascade and the marker stays.

The alternatives that the DMS-1575 spike measured and rejected are in its findings: [the ticket's proposal](../../../spikes/DMS-1575/stamp-trigger-findings.md#the-tickets-proposal) and [those measured](../../../spikes/DMS-1575/stamp-trigger-findings.md#alternatives-measured).

**`dms.Descriptor` has two ResourceKeyId-leading paging indexes.** Descriptor GET-many page
selection roots on `dms.Descriptor` and uses `ResourceKeyId` as the authoritative,
project-qualified resource-type predicate. Requests that resolve the `DocumentId` anchor—unfiltered
requests, min-only requests against a mutable source, and every request using the legacy-ordering
switch—can ride the core-owned
`IX_Descriptor_ResourceKeyId_DocumentId (ResourceKeyId, DocumentId)` index. Any `ContentVersion`
bounds on that path are residual predicates because `ContentVersion` is not an index key.

Requests that resolve the `ContentVersion` anchor—a max-bearing window on any source, and any
windowed request served from a frozen snapshot, in both cases with legacy ordering disabled—use
`ContentVersion` page ordering and can use the derived
`IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId (ResourceKeyId, ContentVersion, DocumentId)`
index for the `ResourceKeyId` equality, `ContentVersion` range, and page ordering. The trailing
`DocumentId` covers the page key returned by selection. Windowed cursor pages and windowed partition
boundary calculation anchor on the same column and ride the same index; a cursor bound is one more
range predicate on the `ContentVersion` key, not a different access path. A min-only window served
from a snapshot rides it for the same reason a max-bearing window does: the distribution the seek
exploits is a property of the data, which the copy preserves.

Both live and historical descriptor type predicates use the qualified `ResourceKeyId`. The live
primary key is independently allocated `int DescriptorId`; `bigint DocumentId` is its unique,
non-null document association and remains the paging key when that anchor is selected. Descriptor
uniqueness and identity are the lowered whole URI under `UX_Descriptor_UriLowered_ResourceKeyId`,
the only descriptor URI index, and every Change Query probe of a
live descriptor (recreation and custom-view seeks) is a seek on that index: PostgreSQL's expression
index on `lower(("Namespace" || '#' || "CodeValue") COLLATE "pg_c_utf8")` and SQL Server's
non-persisted `UriLowered` computed column.

**Compiled-mapping-set additions** (defined in [compiled-mapping-set.md](compiled-mapping-set.md)):

- The per-resource derivation pass that builds `ConcreteResourceModel.RelationalModel` adds three synthesized columns to the root `DbTableModel` whenever `StorageKind = RelationalTables`. Their `ColumnKind` is `MirroredContentVersion`, `AuthoritativeContentLastModifiedAt` and `AuthoritativeContentCreatedAt` respectively (defined in [flattening-reconstitution.md](flattening-reconstitution.md)). `SourceJsonPath` and `TargetResource` are null. The write-path `TableWritePlan.ColumnBindings` exclusion rule (also defined in [flattening-reconstitution.md](flattening-reconstitution.md)) keeps them out of client-writable column lists, and read hydration omits them from reconstituted JSON; dialect emitters render the correct DDL defaults for each kind (`0` for `MirroredContentVersion`, current-UTC for `AuthoritativeContentLastModifiedAt` and `AuthoritativeContentCreatedAt`).
- For `StorageKind = SharedDescriptorTable`, the columns are added by the core DDL pass that owns `dms.Descriptor`, not by the per-resource pass, because `dms.Descriptor` is a core table.
- `DeriveIndexInventoryPass` adds one `IX_<Table>_ContentVersion` per in-scope root table and
  `IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId` for live descriptor
  change-version-windowed page selection into `IndexesInCreateOrder`. The core DDL pass continues to
  own `IX_Descriptor_ResourceKeyId_DocumentId` and
  `UX_Descriptor_UriLowered_ResourceKeyId`. No live-descriptor index has `Discriminator` as a key.
- `DbTriggerInfo` for entries with `Kind = DocumentStamping` gains a required `StampTargetTable: DbTableName` field. The derivation pass assigns the target by rule: same table for root-table triggers, resource's root for child / `_ext` triggers, `dms.Descriptor` for the descriptor trigger. Dialect emitters render the owner stamp UPDATE against `StampTargetTable` and MUST NOT re-derive the target from the trigger's source table.

#### Triggers that populate the `tracked_changes*` tables

The existing `*_Stamp` trigger inventory entries will be updated to store tombstones and key changes by attaching `DocumentStamping.ChangeTracking` to the affected `TriggerKindParameters.DocumentStamping` entries. The parameter points to the `TrackedChangeTableInfo` for the source table.

`DocumentStamping.ChangeTracking` extends the existing `TriggerKindParameters.DocumentStamping` trigger render path. It does not introduce a second trigger with an independent key-change predicate.

The dialect trigger emitters must use the tracked-change inventory directly. They must not re-derive old/new columns, descriptor joins, person joins, or key-change predicates from SQL text or from ad hoc DDL-only metadata.

For updates, the key-change workset is the owning trigger's `IdentityProjectionColumns` null-safe old/new value-diff workset. That key-change workset uses only identity storage columns; the content-stamp workset can be broader and also includes reference `DocumentId` changes and deleted-side propagation branches that alter serialized content without changing identity values. Under key unification, Change Query key-change detection uses the canonical storage columns, not the presence-gated alias expressions from [key-unification.md](key-unification.md). This intentionally follows legacy ODS behavior: ODS also stores equality-constrained identity parts once and reuses the same physical value across unified paths, but its tracked key-change triggers compare the stored key columns rather than a per-reference or per-path presence-gated value.

A presence-only change, such as attaching or detaching an optional reference while the shared canonical key value remains unchanged, is a representation change and receives a new content `ChangeVersion`, but it is not a Change Queries key-change event. A key-change row is inserted only when the effective resource identity storage values change.

This is a Change Queries-specific exception to the generic trigger guidance in [key-unification.md](key-unification.md). This `DocumentStamping` / `ChangeTracking` trigger path intentionally uses ODS-compatible canonical storage semantics for its shared key-change workset. Other identity-maintenance trigger paths that need API binding-path semantics remain governed by the presence-gated alias guidance in [key-unification.md](key-unification.md).

Descriptor paths use the table-level `TrackedChangeDescriptorJoinInfo` entries to join with `dms.Descriptor` and store the descriptor's `Namespace` and `CodeValue`. Value columns identify the needed descriptor join by `DescriptorJoinName`.

People `SecurableElements` paths use table-level `TrackedChangePersonJoinInfo` entries to seek the people resource by the unique id already present on the row and store the person `DocumentId`. Value columns identify the needed person join by `PersonJoinName`. The derivation pass uses the same chain resolution as `ResolveSecurableElementColumnPath` to name the column; see [auth.md](auth.md) for more information.

<details>
  <summary>MSSQL trigger definition excerpt for the Grade resource: (Click to expand)</summary>

```sql
CREATE OR ALTER TRIGGER [edfi].[TR_Grade_Stamp]
ON [edfi].[Grade]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Stamp marker. An UPDATE firing returns here when the current transaction, in this
    -- database, has already stamped the one document it touches, no identity column changed
    -- and dms.Document still holds the marker version. Root INSERT and DELETE firings never
    -- take this exit. Child / _ext triggers run the same check for all three firing kinds,
    -- without the identity term.
    IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
    BEGIN
        DECLARE @markerDocumentId bigint;
        DECLARE @markerContentVersion bigint;
        IF CAST(SESSION_CONTEXT(N'dms.MarkerTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
            AND CAST(SESSION_CONTEXT(N'dms.MarkerDatabaseId') AS int) = DB_ID()
        BEGIN
            SET @markerDocumentId = CAST(SESSION_CONTEXT(N'dms.MarkerDocumentId') AS bigint);
            SET @markerContentVersion = CAST(SESSION_CONTEXT(N'dms.MarkerContentVersion') AS bigint);
        END
        IF @markerDocumentId IS NOT NULL
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM inserted WHERE [DocumentId] <> @markerDocumentId OR [DocumentId] IS NULL)
                AND NOT EXISTS (SELECT 1 FROM deleted WHERE [DocumentId] <> @markerDocumentId OR [DocumentId] IS NULL)
                AND NOT EXISTS (
                    SELECT 1 FROM inserted i INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                    WHERE (i.[GradeTypeDescriptor_DescriptorId] <> del.[GradeTypeDescriptor_DescriptorId]
                            OR (i.[GradeTypeDescriptor_DescriptorId] IS NULL AND del.[GradeTypeDescriptor_DescriptorId] IS NOT NULL)
                            OR (i.[GradeTypeDescriptor_DescriptorId] IS NOT NULL AND del.[GradeTypeDescriptor_DescriptorId] IS NULL))
                        -- OR the same comparison for each of the other identity projection columns
                    )
                AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
                RETURN;
        END
    END

    DECLARE @stamped TABLE (
        [DocumentId] bigint NOT NULL PRIMARY KEY,
        [ContentVersion] bigint NOT NULL
    );

    -- Root-resource INSERT rows copy the dms.Document defaults that were allocated when
    -- the document row was created. Child / _ext INSERT rows flow through affectedDocs
    -- below because they change an existing root document, unless that document holds the
    -- stamp marker: they then return at the marker check and stamp nothing.
    INSERT INTO @stamped ([DocumentId], [ContentVersion])
    SELECT d.[DocumentId], d.[ContentVersion]
    FROM [dms].[Document] d
    INNER JOIN inserted i ON d.[DocumentId] = i.[DocumentId]
    LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
    WHERE del.[DocumentId] IS NULL;

    -- Invariant 6. Skips the workset outright when the firing cannot change anything: a pure
    -- INSERT (both branches below require a matching deleted row) and a stamp-only re-firing
    -- (deleted is non-empty, but no stored column appears in the SET clause). UPDATE(column) is
    -- a performance pre-filter over exactly the stored columns the diff below uses; that diff
    -- stays authoritative. Generated for the root and descriptor shapes only - the child / _ext
    -- shape's inserted-side branch legitimately matches pure inserts.
    IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE([DocumentId]) OR UPDATE([SchoolId_Unified]))
    BEGIN
        ;WITH affectedDocs AS (
            -- Avoids mirror-stamp self-fires; see "Concrete-resource version mirror and authoritative timestamp" above).
            SELECT i.[DocumentId]
            FROM inserted i
            LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
            WHERE del.[DocumentId] IS NOT NULL AND (
                -- Generated null-safe representation-diff predicate across all non-stamp columns.
                (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL))
                OR (i.[SchoolId_Unified] <> del.[SchoolId_Unified] OR (i.[SchoolId_Unified] IS NULL AND del.[SchoolId_Unified] IS NOT NULL) OR (i.[SchoolId_Unified] IS NOT NULL AND del.[SchoolId_Unified] IS NULL))
                -- Other generated non-stamp column predicates omitted.
            )
            -- Root branches are disjoint (inserted-side takes changed updates, deleted-side pure
            -- deletes), so the root shape uses UNION ALL. The child shape keeps UNION's dedup
            -- because child rows map many-to-one onto the root document.
            UNION ALL
            SELECT del.[DocumentId]
            FROM deleted del
            LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
            WHERE i.[DocumentId] IS NULL
        )
        UPDATE d
        SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
        OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped
        FROM [dms].[Document] d
        INNER JOIN affectedDocs a ON d.[DocumentId] = a.[DocumentId];
    END

    -- Copy the version and generate the timestamp on StampTargetTable from this trigger's DbTriggerInfo.
    -- For TR_Grade_Stamp the target is [edfi].[Grade] itself; for child / _ext stamping triggers
    -- the target is the resource's root table (e.g. TR_SchoolAddress_Stamp targets [edfi].[School]).
    --
    -- The @stamped guard bounds direct recursion: statement triggers fire on zero affected rows,
    -- so without it this self-UPDATE re-fires the trigger on an empty workset and recurses to the
    -- nesting limit where RECURSIVE_TRIGGERS is ON. Invariant 7: FORCESEEK forbids a scan of the
    -- mirror table, which a table-variable cardinality estimate would otherwise permit.
    --
    -- @stampedAt is one value per transaction (the transaction-stable clock described above).
    -- Root and descriptor triggers split the owner stamp by firing kind. Update and delete
    -- firings never assign ContentCreatedAt. An insert firing (empty deleted) assigns both
    -- timestamps, because the column defaults read the clock separately.
    -- Child / _ext triggers keep only the first UPDATE: their insert firings stamp an existing
    -- root and must never touch its creation time.
    IF EXISTS (SELECT 1 FROM @stamped)
    BEGIN
        DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
        DECLARE @stampedAt datetime2(7) = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        -- A stamp of one document records the marker before the owner UPDATE below, so the
        -- root-trigger firing that UPDATE causes returns at the marker check. A root DELETE
        -- firing records nothing; child / _ext triggers omit the inserted test.
        IF (SELECT COUNT(*) FROM @stamped) = 1 AND EXISTS (SELECT 1 FROM inserted)
        BEGIN
            DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
            DECLARE @newMarkerDatabaseId int = DB_ID();
            DECLARE @newMarkerDocumentId bigint;
            DECLARE @newMarkerContentVersion bigint;
            SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM @stamped;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
        END
        IF EXISTS (SELECT 1 FROM deleted)
        BEGIN
            UPDATE r
            SET r.[ContentVersion] = s.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM [edfi].[Grade] r WITH (FORCESEEK)
            INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];
        END
        ELSE
        BEGIN
            UPDATE r
            SET r.[ContentVersion] = s.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt,
                r.[ContentCreatedAt] = @stampedAt
            FROM [edfi].[Grade] r WITH (FORCESEEK)
            INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];
        END
    END

    IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)
    BEGIN
        -- Store tombstone
        INSERT INTO [tracked_changes_edfi].[Grade] (
            [OldGradeTypeDescriptor_Namespace],
            [OldGradeTypeDescriptor_CodeValue],
            [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace],
            [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue],
            [OldGradingPeriodGradingPeriod_GradingPeriodName],
            [OldSchoolId_Unified],
            [OldSchoolYear_Unified],
            [OldStudentSectionAssociation_BeginDate],
            [OldStudentSectionAssociation_LocalCourseCode],
            [OldStudentSectionAssociation_SectionIdentifier],
            [OldStudentSectionAssociation_SessionName],
            [OldStudentSectionAssociation_StudentUniqueId],
            [OldStudentSectionAssociation_Student_DocumentId],
            [Id],
            [ChangeVersion],
            [DocumentId]
        )
        SELECT
            oldDj0.[Namespace],
            oldDj0.[CodeValue],
            oldDj1.[Namespace],
            oldDj1.[CodeValue],
            del.[GradingPeriodGradingPeriod_GradingPeriodName],
            del.[SchoolId_Unified],
            del.[SchoolYear_Unified],
            del.[StudentSectionAssociation_BeginDate],
            del.[StudentSectionAssociation_LocalCourseCode],
            del.[StudentSectionAssociation_SectionIdentifier],
            del.[StudentSectionAssociation_SessionName],
            del.[StudentSectionAssociation_StudentUniqueId],
            oldPj0.[DocumentId],
            doc.[DocumentUuid],
            doc.[ContentVersion],
            del.[DocumentId]
        FROM deleted del
        INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = del.[DocumentId]
        INNER JOIN [dms].[Descriptor] oldDj0 ON oldDj0.[DescriptorId] = del.[GradeTypeDescriptor_DescriptorId]
        INNER JOIN [dms].[Descriptor] oldDj1 ON oldDj1.[DescriptorId] = del.[GradingPeriodGradingPeriod_GradingPeriodDescriptor_DescriptorId]
        INNER JOIN [edfi].[Student] oldPj0 ON oldPj0.[StudentUniqueId] = del.[StudentSectionAssociation_StudentUniqueId];
    END
    IF EXISTS (SELECT 1 FROM deleted) AND EXISTS (SELECT 1 FROM inserted)
    BEGIN
        DECLARE @changedDocs TABLE ([DocumentId] bigint NOT NULL PRIMARY KEY);
        INSERT INTO @changedDocs ([DocumentId])
        SELECT i.[DocumentId]
        FROM inserted i INNER JOIN deleted d ON d.[DocumentId] = i.[DocumentId]
        -- Generated null-safe value-diff predicates continue for every identity projection column.
        WHERE (i.[GradeTypeDescriptor_DescriptorId] <> d.[GradeTypeDescriptor_DescriptorId] OR (i.[GradeTypeDescriptor_DescriptorId] IS NULL AND d.[GradeTypeDescriptor_DescriptorId] IS NOT NULL) OR (i.[GradeTypeDescriptor_DescriptorId] IS NOT NULL AND d.[GradeTypeDescriptor_DescriptorId] IS NULL));
        IF EXISTS (SELECT 1 FROM @changedDocs)
        BEGIN
            -- Store key change
            INSERT INTO [tracked_changes_edfi].[Grade] (
                [OldGradeTypeDescriptor_Namespace],
                [OldGradeTypeDescriptor_CodeValue],
                [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace],
                [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue],
                [OldGradingPeriodGradingPeriod_GradingPeriodName],
                [OldSchoolId_Unified],
                [OldSchoolYear_Unified],
                [OldStudentSectionAssociation_BeginDate],
                [OldStudentSectionAssociation_LocalCourseCode],
                [OldStudentSectionAssociation_SectionIdentifier],
                [OldStudentSectionAssociation_SessionName],
                [OldStudentSectionAssociation_StudentUniqueId],
                [OldStudentSectionAssociation_Student_DocumentId],
                [NewGradeTypeDescriptor_Namespace],
                [NewGradeTypeDescriptor_CodeValue],
                [NewGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace],
                [NewGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue],
                [NewGradingPeriodGradingPeriod_GradingPeriodName],
                [NewSchoolId_Unified],
                [NewSchoolYear_Unified],
                [NewStudentSectionAssociation_BeginDate],
                [NewStudentSectionAssociation_LocalCourseCode],
                [NewStudentSectionAssociation_SectionIdentifier],
                [NewStudentSectionAssociation_SessionName],
                [NewStudentSectionAssociation_StudentUniqueId],
                [NewStudentSectionAssociation_Student_DocumentId],
                [Id],
                [ChangeVersion],
                [DocumentId]
            )
            SELECT
                oldDj0.[Namespace],
                oldDj0.[CodeValue],
                oldDj1.[Namespace],
                oldDj1.[CodeValue],
                del.[GradingPeriodGradingPeriod_GradingPeriodName],
                del.[SchoolId_Unified],
                del.[SchoolYear_Unified],
                del.[StudentSectionAssociation_BeginDate],
                del.[StudentSectionAssociation_LocalCourseCode],
                del.[StudentSectionAssociation_SectionIdentifier],
                del.[StudentSectionAssociation_SessionName],
                del.[StudentSectionAssociation_StudentUniqueId],
                oldPj0.[DocumentId],
                newDj0.[Namespace],
                newDj0.[CodeValue],
                newDj1.[Namespace],
                newDj1.[CodeValue],
                i.[GradingPeriodGradingPeriod_GradingPeriodName],
                i.[SchoolId_Unified],
                i.[SchoolYear_Unified],
                i.[StudentSectionAssociation_BeginDate],
                i.[StudentSectionAssociation_LocalCourseCode],
                i.[StudentSectionAssociation_SectionIdentifier],
                i.[StudentSectionAssociation_SessionName],
                i.[StudentSectionAssociation_StudentUniqueId],
                newPj0.[DocumentId],
                doc.[DocumentUuid],
                doc.[ContentVersion],
                i.[DocumentId]
            FROM @changedDocs cd
            INNER JOIN inserted i ON i.[DocumentId] = cd.[DocumentId]
            INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
            INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = i.[DocumentId]
            INNER JOIN [dms].[Descriptor] oldDj0 ON oldDj0.[DescriptorId] = del.[GradeTypeDescriptor_DescriptorId]
            INNER JOIN [dms].[Descriptor] oldDj1 ON oldDj1.[DescriptorId] = del.[GradingPeriodGradingPeriod_GradingPeriodDescriptor_DescriptorId]
            INNER JOIN [edfi].[Student] oldPj0 ON oldPj0.[StudentUniqueId] = del.[StudentSectionAssociation_StudentUniqueId]
            INNER JOIN [dms].[Descriptor] newDj0 ON newDj0.[DescriptorId] = i.[GradeTypeDescriptor_DescriptorId]
            INNER JOIN [dms].[Descriptor] newDj1 ON newDj1.[DescriptorId] = i.[GradingPeriodGradingPeriod_GradingPeriodDescriptor_DescriptorId]
            INNER JOIN [edfi].[Student] newPj0 ON newPj0.[StudentUniqueId] = i.[StudentSectionAssociation_StudentUniqueId];
        END
    END
END;
```
</details>

##### Cascade-ordering requirement for deletes

Because the `_Stamp` trigger's DELETE branch joins `dms.Document` to read `DocumentUuid` and `ContentVersion`, DMS MUST delete the concrete resource row (or the `dms.Descriptor` row for descriptor resources) before deleting the corresponding `dms.Document` row, within the same transaction. The FK from the resource row to `dms.Document(DocumentId)` is `ON DELETE RESTRICT` (`NO ACTION` on SQL Server; DMS-1268), so deleting `dms.Document` first is rejected while the resource row exists. Before DMS-1268 that FK cascaded: deleting `dms.Document` first removed the resource row inside the same statement, and the resource's `AFTER DELETE` trigger fired after the parent row was already gone, causing the `INNER JOIN [dms].[Document]` (and the trigger's leading `UPDATE [dms].[Document] SET [ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]`) to match no rows and silently drop the tombstone.

DMS therefore issues two `DELETE` statements per document deletion, in order, within the same transaction:

1. `DELETE FROM "<projectSchema>"."<ResourceTable>" WHERE "DocumentId" = @documentId` (or `DELETE FROM "dms"."Descriptor" WHERE "DocumentId" = @documentId` for descriptor resources). This fires the resource's `_Stamp` trigger while `dms.Document` is still present, so the trigger's `UPDATE` allocates a fresh `ChangeVersion` on the parent and the tombstone `INSERT` reads `DocumentUuid` and the freshly bumped `ContentVersion` via the existing join.
2. `DELETE FROM "dms"."Document" WHERE "DocumentId" = @documentId`. This finalizes the lifecycle and cascades to `dms.DocumentCache` as defined in [data-model.md](data-model.md).

The leading trigger `UPDATE` of `dms.Document.ContentVersion` therefore runs against a row that the second statement removes. This is intentional: it gives the tombstone the standard read-after-bump `ChangeVersion`, at the cost of one sequence value and one transient row write per delete.

The owner stamp UPDATE (the second UPDATE in the trigger body, against `StampTargetTable`) is naturally a zero-row no-op for deleted documents because the resource row is already gone before the trigger fires. The `dms.Document` UPDATE still bumps `ContentVersion` via the first half of the trigger, which is what the tombstone `INSERT` reads from — so the owner's absence here does not affect the tracked-change row.

Root deletes have one additional trigger-ordering contract: a supported resource or descriptor delete produces exactly one visible tombstone for the deleted root. The tombstone's `ChangeVersion` is the version allocated by the root resource or descriptor delete trigger before the corresponding `dms.Document` row is removed.

Child, nested-child, and `_ext` table deletes caused by database cascades from that root delete MUST NOT create another visible root tombstone, and MUST NOT leave a later visible root stamp that can move a Change Query extraction watermark past the root tombstone. This contract applies to PostgreSQL and SQL Server despite their different trigger and cascade execution behavior.

The FK from the resource row to `dms.Document` (see [data-model.md](data-model.md)) is a referential-integrity safety net with `ON DELETE RESTRICT` (`NO ACTION` on SQL Server; DMS-1268). A direct `DELETE FROM dms.Document` issued outside the DMS write path fails while the resource row exists, so it cannot silently remove a document without producing a tombstone; the supported deletion path is exclusively through DMS.

The emitted `dms.Descriptor_Stamp` trigger follows the same document-owned convention. It pairs
descriptor updates by the stable compact `DescriptorId`, captures/stamps the owning `DocumentId`,
and copies `ContentVersion` while generating authoritative `ContentLastModifiedAt` on the descriptor through that document association.
Its insert path also sets `ContentCreatedAt` from the same timestamp; its update path never assigns it.
Descriptor component updates stamp content but do not emit delete/key-change history rows; unchanged
bodies preserve stamps and history. These are the combined DMS-1401 timestamp-ownership rules.

### Authorization

This section covers authorization concerns specific to the `/deletes` and `/keyChanges` endpoints. The base authorization design lives in [auth.md](auth.md).

#### The `ReadChanges` action

DMS retains the distinct `ReadChanges` action introduced by ODS. Requests to `/deletes` or `/keyChanges` for a resource whose claim set does not grant `ReadChanges` return `403 Forbidden` with the `urn:ed-fi:api:security:authorization:access-denied:action` ProblemDetails described in [auth.md](auth.md).

#### Strategies

DMS supports the same authorization strategies as ODS.

Meaning that the next strategies have to be implemented for the `/deletes` and `/keyChanges` endpoints:
`NoFurtherAuthorizationRequired`                                      
`NamespaceBased`                                                      
`RelationshipsWithEdOrgsOnly`                                         
`RelationshipsWithEdOrgsOnlyInverted`                            
`RelationshipsWithEdOrgsAndPeopleIncludingDeletes`               
`RelationshipsWithStudentsOnlyIncludingDeletes`                       
`RelationshipsWithStudentsOnlyThroughResponsibilityIncludingDeletes`  

The combinator semantics — AND/OR mixing across strategy categories and execution order — defined in [auth.md](auth.md) apply unchanged for `ReadChanges`.

##### Differences when compared to live resource endpoint auth logic

Strategies that share a name across `Read` and `ReadChanges` (`NoFurtherAuthorizationRequired`, `NamespaceBased`, `RelationshipsWithEdOrgsOnly`, `RelationshipsWithEdOrgsOnlyInverted`) reuse the original authorization views. Strategies whose name carries the `*IncludingDeletes` suffix swap their backing view to the corresponding `*IncludingDeletes` view.

Contrary to the live resources logic which computes the people auth subjects joining intermediate resources (to reach the person's DocumentId), the tracked-change tables denomalize people DocumentIds (initialized in in the `*_Stamp` triggers), meaning no entermediate joins are needed for people auth subjects.

Additionally, the tracked-changes table value-column names include `Old` and `New` prefixes without an underscore separator.

#### Authorization views

Following the existing DMS authorization approach, the `*IncludingDeletes` authorization views return `DocumentId` columns rather than USIs and are renamed accordingly.

Each `*IncludingDeletes` authorization view is represented by `ReadChangesAuthorizationViewInfo` in the static `AuthObjectDefinitions.ReadChangesAuthorizationViewDefinitions` inventory in `Backend.External` — like the people auth views they extend, their shape never varies with the effective schema, so they are not part of `DerivedRelationalModelSet` (see [compiled-mapping-set.md](compiled-mapping-set.md)). The inventory records the view name, output columns, and ordered union arms over current tables and tracked-change tables. Dialect emitters render the views from that inventory, and runtime authorization/query planning consume the same view metadata when composing `/deletes` and `/keyChanges` authorization predicates.

The full inventory of `*IncludingDeletes` views DMS emits:
- `auth.EducationOrganizationIdToStudentDocumentIdIncludingDeletes`              
- `auth.EducationOrganizationIdToContactDocumentIdIncludingDeletes`              
- `auth.EducationOrganizationIdToStaffDocumentIdIncludingDeletes`                
- `auth.EducationOrganizationIdToStudentDocumentIdDeletedResponsibility`

The fourth view drops the ODS-era "Through" from its name (`...DocumentIdDeletedResponsibility`, exactly 63 characters): the direct DMS rename (`...DocumentIdThroughDeletedResponsibility`) is 70 characters, which exceeds PostgreSQL's 63-character identifier limit and would be silently truncated on `CREATE VIEW`. The same name is used on both PostgreSQL and SQL Server.

Each view is materialized as a union over current and tracked-change PrimaryAssociation arms, joined against the **current** `auth.EducationOrganizationIdToEducationOrganizationId` hierarchy (see `Preserved authorization peculiarities` below for why the hierarchy is not joined against historical state).

For example, the `auth.EducationOrganizationIdToContactDocumentIdIncludingDeletes` view definition has four union arms — current/current, current/tracked, tracked/current, and tracked/tracked:

```sql
CREATE VIEW [auth].[EducationOrganizationIdToContactDocumentIdIncludingDeletes] AS 
-- Current EdOrgHierarchy + Current StudentSchoolAssociation + Current StudentContactAssociation
SELECT 
  SourceEducationOrganizationId, 
  Contact_DocumentId
FROM 
  auth.EducationOrganizationIdToContactDocumentId 
UNION 
-- Current EdOrgHierarchy + Current StudentSchoolAssociation + Deleted/Key-changed StudentContactAssociation
SELECT 
  edOrgs.SourceEducationOrganizationId, 
  sca_tc.OldContact_DocumentId as Contact_DocumentId
FROM 
  auth.EducationOrganizationIdToEducationOrganizationId edOrgs 
  JOIN edfi.StudentSchoolAssociation ssa ON edOrgs.TargetEducationOrganizationId = ssa.SchoolId_Unified
  JOIN tracked_changes_edfi.StudentContactAssociation sca_tc ON ssa.Student_DocumentId = sca_tc.OldStudent_DocumentId
UNION 
-- Current EdOrgHierarchy + Deleted/Key-changed StudentSchoolAssociation + Current StudentContactAssociation
SELECT 
  edOrgs.SourceEducationOrganizationId, 
  sca.Contact_DocumentId 
FROM 
  auth.EducationOrganizationIdToEducationOrganizationId edOrgs 
  JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId_Unified
  JOIN edfi.StudentContactAssociation sca ON ssa_tc.OldStudent_DocumentId = sca.Student_DocumentId
UNION 
-- Current EdOrgHierarchy + Deleted/Key-changed StudentSchoolAssociation + Deleted/Key-changed StudentContactAssociation
SELECT 
  edOrgs.SourceEducationOrganizationId, 
  sca_tc.OldContact_DocumentId as Contact_DocumentId
FROM 
  auth.EducationOrganizationIdToEducationOrganizationId edOrgs 
  JOIN tracked_changes_edfi.StudentSchoolAssociation ssa_tc ON edOrgs.TargetEducationOrganizationId = ssa_tc.OldSchoolId_Unified
  JOIN tracked_changes_edfi.StudentContactAssociation sca_tc ON ssa_tc.OldStudent_DocumentId = sca_tc.OldStudent_DocumentId;
```

The views are only emitted when all five PrimaryAssociation resources exist in the derived relational model — following the same guard described in [auth.md](auth.md) for the non-`IncludingDeletes` views — and their five `tracked_changes_edfi` association tables are present in the tracked-change inventory.

#### Preserved authorization peculiarities

DMS deliberately preserves the three ODS authorization peculiarities described in the ODS section of this document.

##### KeyChanges are always authorized based on the old values
This peculiarity is honored in DMS. One design detail exists specifically to keep it true under cascading key changes that reach a person through an intermediate resource.

`Grade` references `StudentSectionAssociation` **as part of its identity**, and `StudentSectionAssociation` allows identity updates. So when someone changes a `StudentSectionAssociation` student from A to B, the cascading key change reaches every `Grade` of that association. If the `Grade` trigger obtained the Student's DocumentId by hopping the live `StudentSectionAssociation` row through `StudentSectionAssociation_DocumentId`, it would find the already-updated association and store the **new** Student's DocumentId in `OldStudentSectionAssociation_Student_DocumentId`. The key-change row would report the correct old and new unique ids, because those are denormalized onto the `Grade` row and read from the old row, but the authorization check would run against the wrong person, and a token with access to student A but not B would never see the key change. ODS avoids the issue by authorizing against `OldStudentUSI`, which comes straight from the deleted row.

DMS avoids the issue the same way. The person `DocumentId` columns are populated by seeking the person table with the unique id stored on the row itself (`OldStudentSectionAssociation_StudentUniqueId` for Grade), never by hopping intermediates. `Grade` is the only resource in Data Standard 5.2 and 6.1 that reaches a person through an identity reference to a resource that allows identity updates, but `StudentSchoolAssociation` also allows identity updates, so an extension that references it or `StudentSectionAssociation` as part of its identity gets the same protection.

#### Descriptor authorization

The default `ReadChanges` authorization strategy for descriptors is `NoFurtherAuthorizationRequired`. The two ODS exceptions are preserved unchanged:

- `CrisisTypeDescriptor` uses `NamespaceBased`
- `NonMedicalImmunizationExemptionDescriptor` uses `NamespaceBased`

#### SchoolYearType

`SchoolYearType` is treated as a regular resource for DMS Change Queries. MetaEd emits `SchoolYearType` `/deletes` and `/keyChanges` paths with the rest of the resource Change Query OpenAPI surface, and runtime route resolution serves those endpoints through the same DMS effective resource model path used for other resources.

`ReadChanges` authorization for `SchoolYearType` is resolved through the same authorization metadata as other resources. Because its identity is immutable, `/keyChanges` is expected to return an empty result unless a future model allows identity updates; that follows the normal key-change tracking semantics and does not require a `SchoolYearType`-specific routing or authorization exception.

#### Concrete abstract resources

Each concrete abstract resource (e.g. `School`, `LocalEducationAgency`, `OrganizationDepartment`) gets its own `TrackedChangeTableInfo` and `tracked_changes_*` table, as described in the `tracked_changes*` tables section above.

This carries a direct authorization payoff: the ODS-era `OrganizationDepartment` limitation no longer applies. In ODS, `OrganizationDepartment.ReadChanges` could not honor its `ParentEducationOrganizationId` securable-element override because tombstones lived in the abstract `tracked_changes_edfi.EducationOrganization` table, which only stored `EducationOrganizationId`. In DMS, `OrganizationDepartment`'s own tracked-change table stores both the abstract identity and any override-specified columns, so any relationship-based `ReadChanges` strategy works without falling back to `NoFurtherAuthorizationRequired`.

Other concrete abstract resources with SecurableElement overrides — including any introduced via extensions — get the same benefit automatically.

#### Custom view-based strategies

Custom view-based strategies (`SchoolWithAlternativeType`, `StudentWithCTECourseEnrollments`, ...) apply to `/deletes` and `/keyChanges` as they do to the live read paths. Two terms are used throughout. The **subject** is the resource whose endpoint is being authorized, for example `StudentSchoolAssociation` when serving `/studentSchoolAssociations/deletes`. The **basis** is the resource the view is about, taken from the `{BasisResource}With{SomeDescription}` strategy name: `SchoolWithAlternativeType` has `School` as its basis, and `auth.SchoolWithAlternativeType` returns the `DocumentId` of every School that satisfies the rule. Authorizing a tombstone means finding the basis row it referenced and checking whether that row is in the view. See "Custom view-based authorization strategy" in [auth.md](auth.md) for the rules shared with the live paths.

##### The problem

Custom views in DMS return the **DocumentId** of the basis resource. On live resource endpoints this is easy to use because the live row stores a `..._DocumentId` FK for every reference, so DMS can follow the FK chain to the basis and check `basis.DocumentId IN (SELECT DocumentId FROM auth.SchoolWithAlternativeType)`.

A tracked-change row does not have those FKs. Before this design it stored:

- the **identifying values** of the deleted or key-changed row (`OldSchoolId_Unified`, `OldStudentUniqueId_Unified`, ...), copied from the deleted or key-changed row;
- the **Namespace and CodeValue** of descriptor-valued identity parts;
- the **DocumentId of Student, Contact, and Staff** for the person securable elements (`OldStudent_DocumentId`, `OldStudentSectionAssociation_Student_DocumentId`, ...), which the trigger obtains by joining the person resource at delete/key-change time;
- `Id` (the `DocumentUuid`) and `ChangeVersion`.

It did **not** store the DocumentId of any other referenced resource, nor the DocumentId of the row itself. So for a `StudentSchoolAssociation` tombstone authorized with `SchoolWithAlternativeType`, DMS had `OldSchoolId_Unified = 255901001` on one side and a list of School DocumentIds on the other, and nothing to compare.

ODS does not have this problem because its custom views return the same values the tombstone keeps. ODS joins `tracked_changes_edfi.X c` to `auth.{View} rba` on every primary-key property of the basis (`c.OldSchoolId = rba.SchoolId`, `c.OldStudentUSI = rba.StudentUSI`, `c.OldGradeTypeDescriptorId = rba.GradeTypeDescriptorId`), and rejects the configuration with a security-configuration 500 when any of those properties is not identifying on the subject. Because those values are always present in the tombstone, ODS also allows an author to write a view that unions tombstone tables, in the same style as the built-in `*IncludingDeletes` views, so that a tombstone stays authorized even after the basis resource it named has been deleted.

##### Design

The design rests on two facts about tombstones. First, the subject's identity flattens every identifying value of every resource it reaches through identity references, so the tombstone's `Old*` columns already hold the natural key of any basis reachable that way: a Grade tombstone carries the local course code, school, school year, and session name that identify its CourseOffering. Second, a tombstone must be authorizable from its own contents plus the basis row, never through intermediate rows, because intermediates go on living, and being deleted or re-keyed, after the tombstone was written. So DMS seeks the live basis row by natural key at query time, and the only schema change is a `DocumentId` column on every tracked-change table.

**The `DocumentId` system column.** Every tracked-change table (the per-resource tables and the shared `tracked_changes_edfi.Descriptor`) gets `DocumentId bigint NOT NULL`, holding the tracked document's own `dms.Document.DocumentId`, read from the deleted or changed row with no join. It is named without an `Old` prefix and modeled as a system column beside `Id` and `ChangeVersion`, fixed by role rather than derived from an ApiSchema path: the prefix marks a value a key change can pair with a `New` counterpart, and a document's DocumentId never changes. The column serves the self basis (`SchoolWithAlternativeType` on `/schools/keyChanges` or `/schools/deletes` checks `c.DocumentId IN (SELECT DocumentId FROM auth.SchoolWithAlternativeType)`) and is what the tombstone probe below returns. A stored-DocumentId check authorizes by the document's **current** view membership: the DocumentId is stable across key changes, so a Section renamed into the view's key set reports its key change, old key included, and one renamed out of it is denied whatever its old key was. This is the rule ODS applies to its surrogate-keyed bases, whose join is `c.OldStudentUSI = rba.StudentUSI` or `c.OldDescriptorId = rba.DescriptorId` and whose surrogate survives a unique-id or code-value change; DMS applies it to every basis whose DocumentId the tombstone stores. For a natural-key self basis ODS joins on the old natural key, which a live-table view no longer contains after a rename or a delete, so on ODS such a view never authorizes a self key change or delete at all, and a migrated view can only gain rows on DMS (see "Migration from ODS" below). It also replaced the person self column (`OldStudent_DocumentId` on the Student tombstone), which stored the same value under a person-specific name. It is the one part of the design that cannot be retrofitted: a delete tombstone written without it has lost its DocumentId for good, since the document row is gone and nothing else recorded the value. No index is emitted for it.

**Live seek by natural key.** For every basis other than the subject itself or a person, the `/deletes` and `/keyChanges` queries seek the live basis root table by the tombstone's old identifying values and check the found row's `DocumentId` against the view:

```sql
-- /studentSchoolAssociations/deletes with SchoolWithAlternativeType
AND EXISTS (
  SELECT 1
  FROM edfi.School b
  WHERE b.SchoolId = c.OldSchoolId_Unified   -- seeks UX_School_RefKey (identity columns lead, DocumentId trails)
    AND b.DocumentId IN (SELECT DocumentId FROM auth.SchoolWithAlternativeType)
)
```

Transitive bases work the same way: `CourseOfferingWithX` on `/grades/deletes` seeks `edfi.CourseOffering` by `OldStudentSectionAssociation_LocalCourseCode`, `OldSchoolId_Unified`, `OldSchoolYear_Unified`, and `OldStudentSectionAssociation_SessionName`. Descriptor-valued identity parts of the basis key are matched through `dms.Descriptor` by the lowered whole URI rebuilt from the tombstone's old `Namespace` and `CodeValue` under the descriptor's compiled `ResourceKeyId`, and a basis that is itself a descriptor is sought in `dms.Descriptor` the same way (see "Descriptor comparisons" below); an abstract basis such as `EducationOrganization` is sought through its union view. Person bases read the person `DocumentId` columns the tombstone already stores, and the self basis reads the system column; a person reference that is not a securable element of the subject has no such column and is treated like any other basis, so it is sought live by the unique id when the reference is identifying and otherwise fails under the first-hop rule (ODS applies its identifying-only rule to `StaffUSI` alike). Because every seek key is a value stored on the row, seek bases have exact old-value semantics: a deleted basis is denied, since the seek finds nothing whatever the view returns, and a re-keyed basis is denied too, as in ODS for a natural-key basis. Stored-DocumentId bases (self and person) follow the current-membership rule described above instead, as in ODS for a surrogate-keyed basis. No new index is needed: the seek lands on the basis table's `*_RefKey` index, which already exists for every referenced resource and leads with the identity columns (see "`*_RefKey` index ordering for `/deletes`" below).

The planning cost lives in metadata, not in SQL. To pair each basis key column with the tombstone column holding its value, the planner walks the reference identity bindings from the subject to the basis (Grade's binding to StudentSectionAssociation, the association's to Section, Section's to CourseOffering) rather than relying on column names, which are not reliable under key unification and role names. This happens once per resource and strategy; see "Plan shape and SQL" below.

**Tombstone probe, opt-in per view.** With the live seek alone, tombstone-aware custom views in the `*IncludingDeletes` style, which ODS allows, would be impossible for any basis other than a person or the subject itself. So a strategy whose name ends with `IncludingDeletes` (for example `SchoolWithAlternativeTypeIncludingDeletes`) resolves the basis DocumentId as "live basis by natural key, or else basis tombstone by old natural key": the live seek is unioned with a probe of the basis tracked-change table on the same old values, returning that table's `DocumentId` column. An author then unions a tombstone arm (`SELECT DocumentId FROM tracked_changes_edfi.School WHERE ...`) with the view's live rows, and a tombstone stays authorized after the basis it named was deleted. The probe matches key-change rows as well as delete tombstones, so a suffixed view also resolves a basis that was re-keyed after the tombstone was written, and authorizes it by the document's current membership: a Section renamed from an excluded identifier to an accepted one authorizes the Grade tombstones that still name the excluded key, where the live seek without the suffix denies them. The view returns DocumentIds, so membership is per document, never per historical key; an author opting into the suffix accepts that a document's live row and every tracked-change row of it authorize together. The SQL is shown under "Plan shape and SQL" below. The suffix sits inside the `{Description}` part of the naming convention, so basis parsing is unchanged, and it reads the same way as the built-in `*IncludingDeletes` strategies. It is a DMS-only convention: in ODS a custom view's name carries no meaning beyond its basis, and a tombstone arm simply works because ODS joins on natural keys the tombstone always has. Here it is an explicit opt-in to extra work.

DMS emits no index for the probe. Tracked-change tables stay indexed on `ChangeVersion` only, so the probe hash-joins over the basis tombstone table unless the implementer adds a natural-key index on the tombstone tables of the basis resources their suffixed views use (for example on `tracked_changes_edfi.School (OldSchoolId)`), typically one or two small tables rather than every tracked-change table in the deployment. Descriptor-valued parts are compared through the lowered `namespace#codeValue` (see "Descriptor comparisons" below), so a plain index on their `Old*_Namespace` and `Old*_CodeValue` columns cannot be sought: index the non-descriptor `Old*` columns, or index the same fold expression, as an expression index on PostgreSQL or an indexed computed column shaped like `dms.Descriptor.UriLowered` on SQL Server. This includes a descriptor basis, whose arm over `tracked_changes_edfi.Descriptor` has `ResourceKeyId` as its only plain-column predicate. Deployments that never configure a suffixed view pay nothing for the probe at read time and nothing on write.

**Person columns.** Independently of the custom-view work, the person `DocumentId` columns (`OldStudentSectionAssociation_Student_DocumentId`, ...) are populated by seeking the person table with the unique id stored on the row rather than by hopping live intermediates, which recorded the wrong person under a cascading key change (see "Triggers that populate the `tracked_changes*` tables" above). Person-basis custom views read those columns, so they depend on the fix.

##### Alternatives considered

**Storing the DocumentId of every identity reference on the tombstone.** The tracked-change table would get an `Old<Chain>_DocumentId` / `New<Chain>_DocumentId` pair for every resource reachable from the subject root through identity references, direct or transitive (`OldStudentSectionAssociation_Section_DocumentId`, ...), and an `Old<Path>_DescriptorId` beside each descriptor's `Namespace`/`CodeValue`, generalizing what the person columns do. The check would be a plain `c.OldSchool_DocumentId IN (SELECT DocumentId FROM auth.SchoolWithAlternativeType)` with no live seek, and tombstone-aware views would work without a suffix. It was not selected because of the significant additional storage it incurs on the database: Grade's identity closure has about ten resources, which means roughly twenty new `bigint` columns on every Grade tombstone and a similar order for every other deep-identity resource, plus the extra seeks in every delete and key-change trigger to fill them. It would also have put every basis under the current-membership rule, where ODS applies it to surrogate-keyed bases only; the live seek keeps ODS's natural-key semantics for the bases whose DocumentId the tombstone does not store.

**Hopping through intermediates by DocumentId at query time.** Store only the DocumentId of each direct identity reference and reach a transitive basis by hopping from it to the live intermediate row and following its `_DocumentId` FKs, as the live GET-many check does. This fails because the hop reads the intermediate's **current** state, while the tombstone recorded which intermediate the row pointed at when it was written. Deleted intermediates are the common case: Ed-Fi never cascades deletes, so removing a student from a section deletes the Grades first and the StudentSectionAssociation second, after which `/grades/deletes` under `SectionWithX` hops into a row that no longer exists and denies a Section that is alive and in the view. Re-pointed intermediates are the other case: once the association moves from Section X to Section Y, the hop authorizes the old Grade tombstone against Y where old-value semantics require X. Falling back to the intermediate's tombstone does not rescue the idea, because the fallback is then needed for every view (a `UNION` per hop, an index on every tracked-change table's `DocumentId`, and a temporal rule for choosing among several key-change rows of the same intermediate), which is more machinery than the binding walk it was meant to avoid. The lesson carried into the design is the second fact above: a tombstone must be authorizable from its own contents plus the basis row, never through intermediates.

##### Migration from ODS

ODS custom views return the basis resource's natural-key columns and are joined to the tombstone's `Old*` columns. DMS custom views return the basis resource's `DocumentId` and are probed with a membership predicate, on the live read paths and on `ReadChanges` alike. For an author moving a view over:

- A view over live tables needs no change beyond returning `DocumentId` (see "Custom view-based authorization strategy" in [auth.md](auth.md)). On `/deletes` and `/keyChanges` DMS seeks the live basis row by the tombstone's old natural-key values and checks its `DocumentId` against the view, so a basis row that has since been deleted is denied, as it is in ODS.
- A view whose basis is the subject itself or a person authorizes by the document's current membership, the rule ODS applies to its `StudentUSI` and `DescriptorId` bases. An ODS natural-key self basis over live tables (`SectionWithX` on `/sections/keyChanges`) returns nothing on ODS, because the old key is gone from the live table, so the migrated view can only gain rows: a document renamed into the view now reports its key change, old key included, exactly as ODS reports a renamed Student's old unique id under a `StudentWithX` view.
- An ODS custom view that unions tombstone tables in the `*IncludingDeletes` style keeps its deleted-basis behavior on DMS only if it is renamed with the `IncludingDeletes` suffix (for example `auth.SchoolWithAlternativeTypeIncludingDeletes`) and its tombstone arm returns `DocumentId` from the `tracked_changes_*` table (for example `UNION SELECT DocumentId FROM tracked_changes_edfi.School WHERE ...`). The suffix is what makes DMS probe the basis tombstone table; without it the view silently degrades to live-only behavior and the deleted basis is denied. The suffixed view can be configured on `ReadChanges` alone, the way the built-in `*IncludingDeletes` strategies pair with their live counterparts; on the live Read paths the suffix carries no meaning.
- Tombstones store only identifying and securable values, so the tombstone arm can filter on those only (the School tombstone has no descriptor column, for instance). Whether a rule can be evaluated for a deleted basis row depends on the data the author has; the tombstone arm may deliberately be wider than the live arm.
- No index is emitted for the probe; authors who opt in are expected to index the tombstone tables of their basis resources themselves, as described under "Design" above.

##### Strategy recognition

`ReadChangesAuthorizationPlanner` splits the configured strategies into `NamespaceBased`, `NoFurtherAuthorizationRequired`, and relationship strategies. A name outside the table is first handed to the shared custom-view resolution in `RelationshipAuthorizationStrategyClassifier`, which yields one of three outcomes, each reusing what the live read paths already produce:

- Not in the `{Basis}With{Description}` convention: the existing unavailable-strategy 500, unchanged.
- In the convention but no resource is named by the prefix: a security-configuration 500 with the existing `UnknownCustomViewBasisResource` failure kind and the same diagnostic shape as the live paths, including the target resource name.
- Resolved: a `SupportedCustomViewAuthorizationStrategy` (configured strategy, CMS local order, basis resource), the record the live page and single-record planners consume.

Basis precedence is unchanged: the longest matching resource name wins, then the standard project, then extension projects in endpoint order.

The `IncludingDeletes` suffix is detected with an ordinal `EndsWith` on the full strategy name and carried as a boolean on the `ReadChanges` custom-view check. The view name stays the full strategy name (`auth.SchoolWithAlternativeTypeIncludingDeletes`), and basis parsing is untouched because the suffix lives inside the description part. On the live Read paths the suffix has no meaning. On `ReadChanges` it is a no-op for person and self bases, whose checks read a stored DocumentId and never seek, so it only changes behavior for other bases, and for those it changes rename semantics as well as delete semantics (see the tombstone probe under "Design").

`RelationalChangeQueryRepository.QueryTrackedChanges` validates the resolved views per request with the existing `CustomViewAuthorizationValidator` before emitting SQL, under the same rule as the live paths: when planning fails, only the views configured ahead of the earliest failure are validated, so an earlier missing view reports itself rather than being masked. The validated view is the full, possibly suffixed, name. Names the `ReadChanges` planner cannot serve (outside the convention, or a live relationship strategy without a `ReadChanges` counterpart) are reported through the existing unavailable-strategy failure, which the handler renders with the canonical unknown-strategy message listing only those names; a resolved custom view is never listed there.

##### Plan shape and SQL

Both endpoints already build `FROM tracked_changes_x.Y c WHERE ...` and splice `TrackedChangeAuthorizationSql.Predicates` into that WHERE, the deletes query as a filtered subquery and the keyChanges query inside its `FilteredChanges` CTE. Each custom view becomes one more predicate in that list, correlated on `c`. Every predicate reads `Old*` columns and the `DocumentId` system column only, on both endpoints, matching ODS's old-value rule.

The plan carries a `ReadChangesCustomViewCheckSpec` carrying the configured strategy, its CMS local order, the view name, the probe flag, and a basis resolution with three shapes:

- **Stored DocumentId.** A self basis reads the `DocumentId` system column. A person basis reads the existing person `Old*_DocumentId` column, chosen by matching the resolved path against the person join chains as the relationship planner does today; when the resolved path is not a securable person path, no such column exists and the basis falls through to the live seek below. The predicate is `c.X IN (SELECT DocumentId FROM auth.View)`, so the basis is authorized by its current membership.
- **Live seek.** For every other basis. The planner resolves the path with `SecurableElementColumnPathResolver` under the same preferred-path rule as the live page planner, then walks each hop's `DocumentReferenceBinding.IdentityBindings` from the basis back to the subject root to pair each basis identity column with the canonical tombstone column holding its old value. Descriptor identity parts pair the basis FK column with a `dms.Descriptor` row found by the lowered whole URI of the tombstone's old `Namespace` and `CodeValue` under the descriptor's `ResourceKeyId`, the same probe `BuildDescriptorIdentityJoin` emits for recreation. An abstract basis seeks the abstract union view by its identity column. A first hop whose values are not on the tombstone fails planning; see the error section below.
- **Live seek plus tombstone probe.** When the strategy name carries the suffix, the live seek is unioned with one arm per basis tracked-change table. Each arm seeks that table's `Old*` identity columns with the same paired values and returns its `DocumentId`. Descriptor parts have no descriptor join: the basis tombstone's and the subject tombstone's old `<namespace>#<codeValue>` are both lowered under the per-engine fold and compared. An abstract basis gets one arm per concrete member table, derived from the union view's arms.
- **Descriptor basis.** The check seeks `dms.Descriptor` by the lowered whole URI of the old
  `Namespace` and `CodeValue`, restricted by the qualified descriptor's compiled `smallint
  ResourceKeyId`, and tests its owning `bigint DocumentId` against the view. With the suffix, the
  union adds an arm over shared `tracked_changes_edfi.Descriptor`, routed by that same
  `ResourceKeyId` and matched by the two-sided lowered-URI fold, returning the retained `DocumentId`
  even after the live rows are gone. A descriptor self-basis uses the subject history's stored
  `DocumentId` directly.

```sql
-- /studentSchoolAssociations/deletes with SchoolWithAlternativeTypeIncludingDeletes
AND EXISTS (
  SELECT 1 FROM (
    SELECT b.DocumentId FROM edfi.School b                 WHERE b.SchoolId    = c.OldSchoolId_Unified
    UNION
    SELECT t.DocumentId FROM tracked_changes_edfi.School t WHERE t.OldSchoolId = c.OldSchoolId_Unified
  ) basis
  WHERE basis.DocumentId IN (SELECT DocumentId FROM auth.SchoolWithAlternativeTypeIncludingDeletes)
)
```

**Descriptor comparisons.** All four descriptor comparisons above (the live-seek descriptor join, the
descriptor-basis live match, and both tombstone arms) follow the descriptor identity contract of
[natural-key-resolution.md](natural-key-resolution.md): the lowered whole URI plus `ResourceKeyId`,
never the components one by one. Live comparisons seek `UX_Descriptor_UriLowered_ResourceKeyId`;
tombstone arms compare two tracked rows, so they lower both sides:

```sql
-- live seek / descriptor-basis live match (SQL Server, then PostgreSQL)
d.[ResourceKeyId] = 23
  AND d.[UriLowered] = LOWER((c.[OldGradeTypeDescriptor_Namespace] + N'#' + c.[OldGradeTypeDescriptor_CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS)
d."ResourceKeyId" = 23
  AND lower((d."Namespace" || '#' || d."CodeValue") COLLATE "pg_c_utf8")
    = lower((c."OldGradeTypeDescriptor_Namespace" || '#' || c."OldGradeTypeDescriptor_CodeValue") COLLATE "pg_c_utf8")

-- tombstone arm (SQL Server)
LOWER((t.[OldNamespace] + N'#' + t.[OldCodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS)
  = LOWER((c.[OldGradeTypeDescriptor_Namespace] + N'#' + c.[OldGradeTypeDescriptor_CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS)
```

The fold is applied to the rebuilt URI, not to each component, and on SQL Server the identity
collation sits inside `LOWER`, so the database default never decides the casing table. A descriptor
match only makes the basis row eligible; the view membership and every other identity part still
apply. Compared with component equality this changes custom-view verdicts in four ways: case-only
variants match on both engines (PostgreSQL newly), dotted `İ` matches `i` on both engines (newly on
both), component re-splits of the same URI (`ns/components` + `Campus#Code` against `ns/components#Campus` + `Code`)
match on both engines, and on SQL Server a namespace that differs only by a trailing space no longer
matches, so those rows are denied where `=`'s trailing-pad rule used to authorize them.

`TrackedChangeAuthorizationSqlEmitter` appends custom-view predicates as separate AND terms after
the namespace predicate and relationship OR-group, in CMS order as defined in [auth.md](auth.md).
The predicate list is `[namespace, relationship OR-group, custom views...]`. Custom views bind no
parameters at all: a descriptor seek renders its compiled `smallint ResourceKeyId` as an integer
literal. The value comes from the compiled `MappingSet`, never from the request. A null old value on
a nullable securable first hop makes the rebuilt URI null, so it never matches and the row is denied
as before.

The first hop of the path may be an identity reference or any securable element the tombstone stores; later hops are identity-only. This is what the shared resolver already returns, and it is wider than the ODS rule, which admits identifying properties only. The difference is deliberate: DMS tombstones store securable values that ODS tombstones lack (ODS stores model-declared authorization columns such as `DisciplineAction.OldResponsibilitySchoolId`, but not C#-level overrides such as StudentAssessment's reported school), and the built-in relationship strategies already authorize those tombstones from those columns, so restricting custom views to identity references would protect nothing. In Data Standard 5.2 and 6.1 the non-identity securable elements are the EdOrg paths on `disciplineActions` (responsibility school), `organizationDepartments` (parent EdOrg), and `studentAssessments` (reported school, nullable), plus the Namespace paths on namespace-secured resources; none are person paths.

##### Write side

The `DocumentId` system column is `TrackedChangeSystemColumnRole.DocumentId`, `bigint NOT NULL`, emitted on every tracked-change table after `Id` and `ChangeVersion`. The trigger fills it from the deleted or changed row's DocumentId, which it already has as the key it joins `dms.Document` on. No index is emitted. The relational-model manifests and the DDL fixture outputs changed shape and were regenerated. Because the physical schema and the trigger bodies changed, `RelationalMappingVersion` (`SchemaHashConstants`) is bumped manually before the release that ships this work.

The zero-hop self person path, which used to materialize `OldStudent_DocumentId` on the Student tombstone with canonical column `DocumentId` and a dedicated scalar branch in the trigger, was removed. The `ReadChanges` planner resolves the self person path to the system column instead, so `/students/deletes` under a people strategy checks `c.DocumentId IN (view)`. The built-in `*IncludingDeletes` views are untouched because they read the association tombstones' person columns, not the person's own tombstone.

The person `DocumentId` columns are populated by the natural-key seek described in the tracked-change inventory section instead of by hopping live intermediates, which fixed the Grade cascading key-change defect (see "Person columns" under "Design" above). The seek applies to deletes as well as key changes: hopping is correct on a delete because nothing cascades, but the seek gives the same answer with one join instead of one per intermediate, and keeping both would mean two join shapes for one column.

##### Error behavior

- A strategy name outside the convention, or a known relationship strategy the `ReadChanges` table does not support: the existing unavailable-strategy security-configuration 500.
- Unknown basis: `UnknownCustomViewBasisResource`, 500, same diagnostic as the live paths.
- No root-table path from subject to basis, including a basis reachable only through a collection or extension table: `NoCustomViewJoinPath`, 500, existing hint.
- The first hop resolves but its values are not on the tombstone: the failure kind `CustomViewBasisNotIdentifyingOrSecurable`, 500. This is the ODS "Non-identifying properties" `SecurityConfigurationException` carried over and narrowed by the securable allowance. It is reachable in Data Standard 5.2 and 6.1 through any optional non-identity, non-securable root reference: `LocationWithX` on `/sections/deletes` (Section's location reference), `CourseWithX` on `/courseOfferings/deletes`, `CalendarWithX` on `/studentSchoolAssociations/deletes`, and, for a person basis, `StaffWithX` on `/sectionAttendanceTakenEvents/deletes` or `/courseTranscripts/deletes` (the staff and responsible-teacher references are neither identifying nor securable). The same view keeps working on the live read paths, as in ODS. The hint mirrors the ODS text:

  > The reference 'locationReference' on 'Ed-Fi.Section' leads to custom view basis 'Ed-Fi.Location' but is neither an identifying property nor a securable element of the subject. This is not supported by Change Queries, which only track deleted/changed values of identifying and securable properties. Should a different authorization strategy be used?

  The same failure kind covers a descriptor basis reached through identity references whose descriptor property is not identifying on the resource that carries it, for example `SchoolTypeDescriptorWithX` on `/studentSchoolAssociations/deletes` or `/academicWeeks/deletes` (`schoolTypeDescriptor` is not part of School's identity, so the subject's tombstone never stores it). The shared path resolver admits that path because the live reads follow the FK on School; the `ReadChanges` planner reports it rather than planning a seek nothing can satisfy. The hint names the intermediate resource and property:

  > The descriptor property 'schoolTypeDescriptor' on 'Ed-Fi.School', reached from 'Ed-Fi.StudentSchoolAssociation' through 'schoolReference', leads to custom view basis 'Ed-Fi.SchoolTypeDescriptor' but is not an identifying property of 'Ed-Fi.School', so the subject's tombstone does not store its value. This is not supported by Change Queries, which only track deleted/changed values of identifying and securable properties. Should a different authorization strategy be used?

- A view that is missing or lacks a `DocumentId` column: the existing per-request validator's `urn:ed-fi:api:system` 500, with the ahead-of-earliest-failure ordering. Tombstone probe arms are DMS-owned tables and need no validation.
- Ordering corner cases, recorded rather than aligned. The `ReadChanges` planner resolves its terminals in a fixed order (unavailable strategies, custom-view planning failures, relationship subject resolution, then namespace), not in CMS-configured order, so three diagnostics differ from the live paths when a request is misconfigured in two ways at once:
  - `NamespaceBased` configured for a client with no namespace prefixes returns its 403 (`NamespaceNoPrefixesConfigured`) before any custom view is validated, whatever the configured order. The live paths validate a custom view configured ahead of `NamespaceBased` first, so there a missing view surfaces as its 500.
  - Conversely, a custom-view planning failure (`NoCustomViewJoinPath`, an unknown basis, or `CustomViewBasisNotIdentifyingOrSecurable`) returns its 500 before namespace planning runs, so it preempts `NamespaceNoPrefixesConfigured` even when `NamespaceBased` is configured ahead of the view. The live paths return the 403 first, after validating only the views configured ahead of it.
  - The `SecurityConfiguration` terminals for unavailable strategy names and for relationship subject-resolution failures carry no planned checks, so a custom view configured ahead of them is not validated before the terminal; the live `NoUsableRootColumn` terminal does validate such views first. Both outcomes are `urn:ed-fi:api:system` 500s, so only the diagnostic text differs.
  Each difference is observable only for a client that has no prefixes, an unavailable strategy, or an unresolvable subject and a broken or unplannable view at the same time.
- Null old values are never an error; the row is excluded.
- Custom views bind no claim parameters, so the zero-claim fail-closed rule stays with the relationship OR-group.

### Change Query route source of truth

OpenAPI advertises and documents the Change Query surface, but it is not the runtime source of truth for Change Query route generation.

The `/changeQueries/v1/availableChangeVersions` endpoint is a fixed DMS runtime route. It does not come from `ApiSchema.json` resource metadata.

Resource and descriptor `/deletes` and `/keyChanges` routes are resolved by classifying the trailing path segment, then resolving `{schema}/{resource}` through DMS effective resource metadata: the effective `ApiSchema.json` endpoint mappings and the compiled RelationalBackend `MappingSet.Model` / `ConcreteResourceModel` inventory. The OpenAPI surface should match the supported runtime surface for discoverability, but DMS must not use OpenAPI paths as the authority for whether a resource or descriptor Change Query route exists.

### /deletes endpoints

Each resource and descriptor known to the DMS effective resource model can route to an accompanying `/deletes` endpoint, and the response body remains the same as ODS. The emitted OpenAPI surface advertises the supported discoverable endpoints.

An example generated SQL query used to fulfill the `GET grades/deletes` request is:

```sql
SELECT 
  c.Id, 
  c.ChangeVersion, 

  c.OldStudentSectionAssociation_BeginDate,
  c.OldGradeTypeDescriptor_CodeValue,
  c.OldGradeTypeDescriptor_Namespace,
  c.OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue,
  c.OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace,
  c.OldGradingPeriodGradingPeriod_GradingPeriodName,
  c.OldSchoolYear_Unified,
  c.OldStudentSectionAssociation_LocalCourseCode,
  c.OldSchoolId_Unified,
  c.OldStudentSectionAssociation_SectionIdentifier,
  c.OldStudentSectionAssociation_SessionName,
  c.OldStudentSectionAssociation_StudentUniqueId
FROM 
  tracked_changes_edfi.Grade AS c
  LEFT JOIN dms.Descriptor AS OldGradeTypeDescriptor 
    ON OldGradeTypeDescriptor.ResourceKeyId = @GradeTypeDescriptorResourceKeyId
    AND OldGradeTypeDescriptor.UriLowered = LOWER(
      (c.OldGradeTypeDescriptor_Namespace + N'#' + c.OldGradeTypeDescriptor_CodeValue)
      COLLATE SQL_Latin1_General_CP1_CI_AS)

  LEFT JOIN dms.Descriptor AS OldGradingPeriodDescriptor
    ON OldGradingPeriodDescriptor.ResourceKeyId = @GradingPeriodDescriptorResourceKeyId
    AND OldGradingPeriodDescriptor.UriLowered = LOWER(
      (c.OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace + N'#'
        + c.OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue)
      COLLATE SQL_Latin1_General_CP1_CI_AS)

  LEFT JOIN edfi.Grade AS src 
    ON OldGradeTypeDescriptor.DescriptorId                    = src.GradeTypeDescriptor_DescriptorId
    AND OldGradingPeriodDescriptor.DescriptorId               = src.GradingPeriodGradingPeriod_GradingPeriodDescriptor_DescriptorId
    AND c.OldGradingPeriodGradingPeriod_GradingPeriodName  = src.GradingPeriodGradingPeriod_GradingPeriodName
    AND c.OldSchoolId_Unified                              = src.SchoolId_Unified
    AND c.OldSchoolYear_Unified                            = src.SchoolYear_Unified
    AND c.OldStudentSectionAssociation_BeginDate           = src.StudentSectionAssociation_BeginDate
    AND c.OldStudentSectionAssociation_LocalCourseCode     = src.StudentSectionAssociation_LocalCourseCode
    AND c.OldStudentSectionAssociation_SectionIdentifier   = src.StudentSectionAssociation_SectionIdentifier
    AND c.OldStudentSectionAssociation_SessionName         = src.StudentSectionAssociation_SessionName
    AND c.OldStudentSectionAssociation_StudentUniqueId     = src.StudentSectionAssociation_StudentUniqueId
WHERE 
  src.StudentSectionAssociation_BeginDate IS NULL -- Exclude entries that were recreated, use any identity column
  AND c.NewStudentSectionAssociation_BeginDate IS NULL -- Exclude key changes, use any New* identity column
  AND (
      c.ChangeVersion >= @MinChangeVersion 
      AND c.ChangeVersion <= @MaxChangeVersion
  )
  AND (
      -- Auth check: Relationship with EdOrg:
      c.OldSchoolId_Unified IN (SELECT TargetEducationOrganizationId FROM auth.EducationOrganizationIdToEducationOrganizationId WHERE SourceEducationOrganizationId IN (SELECT Id FROM @TokenEducationOrganizationIds))
      -- Auth check: Relationship with People:
      AND c.OldStudentSectionAssociation_Student_DocumentId IN (SELECT Student_DocumentId FROM auth.EducationOrganizationIdToStudentDocumentIdIncludingDeletes WHERE SourceEducationOrganizationId IN (SELECT Id FROM @TokenEducationOrganizationIds))
  )
ORDER BY 
  c.ChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

The example (SQL Server) seeks a recreated descriptor by the lowered whole URI rebuilt from the
retained namespace/code components and the qualified `ResourceKeyId`, then joins its new compact
`DescriptorId` to the recreated resource's stored FK. The PostgreSQL renderer emits
`lower((d."Namespace" || '#' || d."CodeValue") COLLATE "pg_c_utf8") = lower((c."Old…_Namespace" || '#' ||
c."Old…_CodeValue") COLLATE "pg_c_utf8")`, which matches its expression index. Both are the predicate
the descriptor write probe uses, so a descriptor recreation the engine considers the same identity
suppresses the old tombstone, and the probe seeks `UX_Descriptor_UriLowered_ResourceKeyId`.
`ResourceKeyId` parameters come from `MappingSet.ResourceKeyIdByResource` through each
`TrackedChangeDescriptorJoinInfo.DescriptorResource`. A null old component makes the rebuilt URI
null, so the join cannot match.

#### `*_RefKey` index ordering for `/deletes`

The live-table join used by `/deletes` intentionally does not specify the live row's `DocumentId`. It probes the current resource table by the resource's identifying storage values so it can detect whether a deleted resource was recreated under a new `DocumentId` and suppress the tombstone from the response.

This makes the physical order of the `UX_<Table>_RefKey` key columns important. If the reference-key uniqueness remains ordered as `(DocumentId, <identity storage columns...>)`, the recreated-resource probe cannot use the index efficiently because the leading `DocumentId` value is not part of the predicate. The index is still valid for uniqueness and FK enforcement, but it is poorly shaped for queries whose predicate starts with the identity values.

For DMS, emit `*_RefKey` with `DocumentId` last: `(<identity storage columns...>, DocumentId)`. The composite reference FKs that target `*_RefKey` must use the same target-column ordering. This preserves the uniqueness contract while giving `/deletes` a useful seek path for the anti-join against the live table.

`*_RefKey` is emitted only for resources that some other resource references (`EnsureTargetUnique`). Never-referenced resources have no RefKey; their recreated-row anti-join keeps the plan available from `UX_<Table>_NK` (a partial seek on leading scalar identity parts plus a residual filter). That is the pre-existing behavior and is not changed by the natural-key design. If measurement shows it is too slow on high-volume never-referenced tables, the agreed remedy is to re-shape the anti-join onto the resource's own natural key using the compiled `OwnNaturalKeyProbe` in the future natural-key workstream (reference-sourced parts resolved by scalar subselects over the referenced targets' `RefKey`s, bound from the tombstone `Old*` scalars; descriptor parts via the lowered-URI + `ResourceKeyId` subselect), so the outer join seeks `UX_<Table>_NK`. See `natural-key-resolution.md` § "`/deletes` recreated-row detection on never-referenced resources".

Descriptor `/deletes` anti-joins the live descriptor by `ResourceKeyId` and the lowered whole URI
rebuilt from the old `Namespace` and `CodeValue`, the same probe as resource `/deletes` above. On SQL
Server the rebuilt URI is collated under the DMS identity collation (`SQL_Latin1_General_CP1_CI_AS`)
inside `LOWER`, independent of the database default; PostgreSQL lowers both sides under
`pg_c_utf8`. A recreation suppresses the old tombstone exactly when the engine would treat the two URIs
as one descriptor on the write path; a different qualified descriptor type does not. The required
regressions, on both providers: case-only recreation is suppressed; a component re-split of the same
URI (`ns/components` + `Campus#Code` against `ns/components#Campus` + `Code`) is suppressed; a
namespace that differs only by a trailing space is retained, because the space is part of the URI
(SQL Server's `=` used to pad it away). A trailing code-value space keeps the engine's padding rule:
suppressed on SQL Server, retained on PostgreSQL. Responses still reconstruct the whole
original-case URI from old components.

Both descriptor identity probes, descriptor `/deletes` and the descriptor-valued identity parts of resource `/deletes`, compare exactly the key of `UX_Descriptor_UriLowered_ResourceKeyId`, so no dedicated descriptor identity index is emitted.
On SQL Server, when a descriptor type's tombstones outnumber its live descriptors, the page statement seeks that index on both `UriLowered` and `ResourceKeyId` with no residual predicate, at compatibility level 170 and at 160.
With few tombstones against many live descriptors, the optimizer estimates that nearly all of them were recreated and merge-joins a wide-window page over one scan of the same index instead; either way `dms.Descriptor` is read only through that index.
The descriptor `/deletes` anti-join tests the live row's `DescriptorId`, the clustered key every nonclustered index carries, rather than its `DocumentId`, which the index does not carry; testing `DocumentId` cost a key lookup per recreated descriptor at level 160.
Over a wide window the `totalCount` statement joins each probe over one scan of the same index, by hash or merge, the right plan when the window holds tens of thousands of tombstones; a narrow window seeks it.
A type-leading `(ResourceKeyId, UriLowered)` index was measured and not adopted: it cut the count's logical reads, but regressed the full-window Grade count at level 170 roughly fourfold, above the `1.20` regression ceiling.
`MssqlTrackedChangeDeletesDescriptorProbePlanTests` seeds more tombstones than live descriptors and enforces two of these shapes at both levels: the page statement's two-key seek with no residual predicate and no key lookup, and a `totalCount` statement that reads `dms.Descriptor` only through that index.
The count's join strategies, and the lookup-free scan a page takes when tombstones are sparse, are observed plans the test does not pin.

The shared `tracked_changes_edfi.Descriptor.ResourceKeyId` routes retained history to the requested
endpoint using the fully qualified mapping-set resource. Neither live nor historical descriptors
store Discriminator. The old namespace/code, owning `DocumentId`, and UUID remain available after
deletion; no join back to a live owner is needed to select or authorize a retained history row.

An example SQL Server query used to fulfill the `GET crisisTypeDescriptors/deletes` request is:

```sql
SELECT DISTINCT 
  c.Id, 
  c.ChangeVersion, 
  c.OldCodeValue,
  c.OldNamespace
FROM 
  tracked_changes_edfi.Descriptor AS c 
  LEFT JOIN dms.Descriptor AS src 
    ON src.ResourceKeyId = @CrisisTypeDescriptorResourceKeyId
    AND src.UriLowered = LOWER((c.OldNamespace + N'#' + c.OldCodeValue) COLLATE SQL_Latin1_General_CP1_CI_AS)
WHERE 
  c.ResourceKeyId = @CrisisTypeDescriptorResourceKeyId -- Route this qualified type's history
  AND src.DescriptorId IS NULL           -- Exclude entries that were recreated
  AND c.NewCodeValue IS NULL            -- Exclude key changes, use any New* identity column
  AND (
    -- Namespace-based auth check
    c.OldNamespace LIKE @p1
    OR c.OldNamespace LIKE @p2
    OR c.OldNamespace LIKE @p3
  ) 
ORDER BY 
  c.ChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

PostgreSQL emits `lower((src."Namespace" || '#' || src."CodeValue") COLLATE "pg_c_utf8") =
lower((c."OldNamespace" || '#' || c."OldCodeValue") COLLATE "pg_c_utf8")` with the same compiled
`smallint ResourceKeyId` predicate. Both forms come from the helper that also emits the descriptor
write probe, so Change Queries cannot drift from the write path's descriptor identity. No component
trimming is introduced.

### /keyChanges endpoints

Each resource and descriptor known to the DMS effective resource model can route to an accompanying `/keyChanges` endpoint, and the response body remains the same as ODS. The emitted OpenAPI surface advertises the supported discoverable endpoints.

An example generated SQL query used to fulfill the `GET grades/keyChanges` request is:

```sql
WITH ChangeWindow AS (
    SELECT
      c.Id, 
      MIN(c.ChangeVersion) AS InitialChangeVersion, 
      MAX(c.ChangeVersion) AS FinalChangeVersion 
    FROM 
      tracked_changes_edfi.Grade AS c 
    WHERE 
      c.NewStudentSectionAssociation_BeginDate IS NOT NULL -- Exclude tombstones, use any New* identity column
      AND (
          c.ChangeVersion >= @MinChangeVersion 
          AND c.ChangeVersion <= @MaxChangeVersion
      )
      AND (
         -- Auth check: Relationship with EdOrg:
         c.OldSchoolId_Unified IN (SELECT TargetEducationOrganizationId FROM auth.EducationOrganizationIdToEducationOrganizationId WHERE SourceEducationOrganizationId IN (SELECT Id FROM @TokenEducationOrganizationIds))
         -- Auth check: Relationship with People:
         AND c.OldStudentSectionAssociation_Student_DocumentId IN (SELECT Student_DocumentId FROM auth.EducationOrganizationIdToStudentDocumentIdIncludingDeletes WHERE SourceEducationOrganizationId IN (SELECT Id FROM @TokenEducationOrganizationIds))
      )
    GROUP BY 
      c.Id
  ) 
SELECT 
  cw.Id, 
  cw.FinalChangeVersion AS ChangeVersion, 
  
  c_old.OldStudentSectionAssociation_BeginDate,
  c_old.OldGradeTypeDescriptor_CodeValue,
  c_old.OldGradeTypeDescriptor_Namespace,
  c_old.OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue,
  c_old.OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace,
  c_old.OldGradingPeriodGradingPeriod_GradingPeriodName,
  c_old.OldSchoolYear_Unified,
  c_old.OldStudentSectionAssociation_LocalCourseCode,
  c_old.OldSchoolId_Unified,
  c_old.OldStudentSectionAssociation_SectionIdentifier,
  c_old.OldStudentSectionAssociation_SessionName,
  c_old.OldStudentSectionAssociation_StudentUniqueId,

  c_new.NewStudentSectionAssociation_BeginDate,
  c_new.NewGradeTypeDescriptor_CodeValue,
  c_new.NewGradeTypeDescriptor_Namespace,
  c_new.NewGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue,
  c_new.NewGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace,
  c_new.NewGradingPeriodGradingPeriod_GradingPeriodName,
  c_new.NewSchoolYear_Unified,
  c_new.NewStudentSectionAssociation_LocalCourseCode,
  c_new.NewSchoolId_Unified,
  c_new.NewStudentSectionAssociation_SectionIdentifier,
  c_new.NewStudentSectionAssociation_SessionName,
  c_new.NewStudentSectionAssociation_StudentUniqueId
FROM 
  ChangeWindow AS cw 
  INNER JOIN tracked_changes_edfi.Grade AS c_old ON cw.Id = c_old.Id AND cw.InitialChangeVersion = c_old.ChangeVersion 
  INNER JOIN tracked_changes_edfi.Grade AS c_new ON cw.Id = c_new.Id AND cw.FinalChangeVersion = c_new.ChangeVersion 
ORDER BY 
  cw.FinalChangeVersion OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
```

#### Response field mapping

To avoid introducing breaking changes, the `/deletes` and `/keyChanges` endpoints must return identifying field names exactly as they appear in the resource's `queryFieldMapping` in `ApiSchema.json`. Physical tracked-change column names such as `OldSchoolId_Unified`, `OldStudentUniqueId_Unified`, and shortened PostgreSQL names are storage details and must not become response field names.

Runtime response shaping maps the tracked-change value columns back to public fields from metadata, using the `ConcreteResourceModel`, `TrackedChangeTableInfo`, and the resource's query-field mappings:

1. Select only tracked-change value columns whose `Origin` includes `Identity`.
2. Ignore `PersonDocumentId` value columns when shaping `keyValues`, `oldKeyValues`, and `newKeyValues`. They exist for `ReadChanges` authorization, not for the response contract.
3. Treat `Scalar` columns as one response field.
4. Treat paired `DescriptorNamespace` and `DescriptorCodeValue` columns with the same `SourceJsonPath` and `DescriptorJoinName` as one descriptor response field, composing the value as `<namespace>#<codeValue>`.
5. Use tracked-change system columns for the top-level `id` and `changeVersion` values.

For each logical identity value, resolve the public response field name in this order:

1. Exact path: `TrackedChangeColumnInfo.SourceJsonPath` equals one path in `queryFieldMapping`.
2. Equality/unification path: `SourceJsonPath` is equivalent to another path through `RelationalResourceModel.KeyUnificationEqualityConstraints`, and that equivalent path appears in `queryFieldMapping`.
3. Reference alias path: the `queryFieldMapping` path is a generated reference alias that the compiled relational query capability resolves back to the same identity binding or canonical storage column as the tracked value.

The exact-path rule must run before the equality/unification rule. Some resources expose both an exact public field and an equality-related public field for the same stored value; the exact public field wins.

The mapper must not fall back to physical column names or to matching only the final JSONPath segment. If no deterministic `queryFieldMapping` field can be resolved, the resource's Change Query endpoint is unsupported until the metadata is corrected. A diagnostic can mention potential final-segment matches, but those matches are not authoritative enough to shape the response.

Reference aliases are not a separate metadata table or registry. They are `queryFieldMapping` paths generated into `ApiSchema.json` and normalized into `ConcreteResourceModel.QueryFieldMappingsByQueryField`. Relational GET-many already interprets these paths through `ReferenceIdentityQueryTargetResolver.ResolveAliasPath` while compiling `MappingSet.QueryCapabilitiesByResource`. Change Query response mapping must consume that compiled query-capability output so live query filtering and tracked-change response shaping agree.

The Change Query mapper should not reimplement `ResolveAliasPath` or instantiate a second alias resolver. For the alias case, it should read the selected resource's `RelationalQueryCapability` from `MappingSet.QueryCapabilitiesByResource` and inspect `SupportedFieldsByQueryField`. Each `SupportedRelationalQueryField` carries the public `QueryFieldName`, the original `queryFieldMapping` path, and the resolved relational target. When the supported field targets a root column whose `SourceJsonPath` or unified canonical storage column matches the tracked-change logical value, the mapper uses `SupportedRelationalQueryField.QueryFieldName` as the response field name.

Do not use `GetQueryCapabilityOrThrow()` for this mapper lookup. That helper is appropriate for live GET-many execution, but it throws when a resource's overall GET-many capability is intentionally omitted because of an unrelated unsupported query field. Change Query response shaping only needs the supported identity fields that were compiled, so it should read the `RelationalQueryCapability` entry directly and fail only when the needed identity response field cannot be resolved deterministically.

`ResolveAliasPath` only considers schema-mangled query paths with exactly two property segments whose leaf ends with `UniqueId`, for example `$.studentReference.studentEducationOrganizationAssociationUniqueId`. It validates the alias against `DocumentReferenceBinding` metadata and returns a tri-state result:

- `NoMatch`: the path is not a recognized alias shape; the mapper continues to report an unmapped response field.
- `Match`: exactly one reference identity candidate group matches; the candidate resolves to the representative root-table binding column, and under key unification to its canonical storage column.
- `Ambiguous`: more than one candidate group matches; the resource is unsupported because there is no deterministic response-field mapping.

The alias bridge recognizes two shapes:

1. **Through-reference aliases**: the resource identity reaches a person unique id through an intermediate reference. The alias leaf is `lowerCamel(TargetResourceName) + "UniqueId"`, and the alias parent is either the identity-source parent or the public person reference parent after role adjustment. The public person parent is deliberately limited to `studentUniqueId -> studentReference`, `staffUniqueId -> staffReference`, and `contactUniqueId -> contactReference`; the mapper must not invent arbitrary `fooUniqueId -> fooReference` relationships.
2. **Direct-site superclass aliases**: the resource has a direct person reference, but the generated alias leaf names the concrete resource's superclass. The alias leaf is `lowerCamel(SuperclassResource.ResourceName) + "UniqueId"`, the alias parent must be the matched reference object path, and the `ConcreteResourceModel` must carry superclass metadata. Without superclass metadata, this shape does not match.

Both shapes require the candidate to be a local propagated identity binding: the candidate's `ReferenceJsonPath` must be the reference object path plus the identity leaf, and the public `queryFieldMapping` field name must match the role-adjusted identity leaf. These checks intentionally keep the bridge metadata-driven and prevent broad string-convention matching.

For example, `studentAssessmentRegistrations` stores the tracked student unique id in `tracked_changes_edfi.StudentAssessmentRegistration.OldStudentUniqueId_Unified` / `NewStudentUniqueId_Unified` with `SourceJsonPath = $.studentEducationOrganizationAssociationReference.studentUniqueId`. The public query field is not a direct path match:

```json
"studentUniqueId": [
  {
    "path": "$.studentReference.studentEducationOrganizationAssociationUniqueId",
    "type": "string"
  }
]
```

The reference-alias rule resolves that generated query path back to the `StudentEducationOrganizationAssociation_StudentUniqueId` identity binding, whose canonical storage column is `StudentUniqueId_Unified`. The response field is therefore `studentUniqueId`, even though the tracked-change storage column is `OldStudentUniqueId_Unified` / `NewStudentUniqueId_Unified`.

### /availableChangeVersions endpoint

DMS will introduce the hardcoded `/changeQueries/v1/availableChangeVersions` endpoint with the same request/response bodies and query strings as ODS. This endpoint is not derived from `ApiSchema.json` or OpenAPI metadata.
The `oldestChangeVersion` remains hardcoded to `0`.

One distinction is that the function resides in the `dms` schema instead of `changes` to be consistent with existing DMS schemas. PostgreSQL emits and calls `"dms"."GetMaxChangeVersion"()`, while SQL Server uses `[dms].[GetMaxChangeVersion]`.

### Filtering live resources and descriptors by ChangeVersion
Live resource and descriptor GET-many endpoints support `?minChangeVersion=X&maxChangeVersion=Y`. 

For live resource endpoints, with the mirror on the concrete tables, the runtime query planner emits a direct range filter on the concrete table — no join to `dms.Document` is required for the change-version predicate.

The generated SQL used to fulfill a `GET /data/v3/ed-fi/grades?minChangeVersion=123&maxChangeVersion=987` request is:

```sql
-- PostgreSQL selects the page keyset without DDL. This one statement runs page selection, stores the
-- selected ids in the transaction-local carrier dms.page_keyset, and returns the keys as the batch's
-- first result set.
-- "ContentVersion" is conditional: it appears under a ContentVersion anchor, which this max-bearing
-- window resolves. The page_ids selection names it, the anchors aggregate collects it in the same
-- "DocumentId" order as the ids, and the result returns it beside "DocumentId". The carrier holds the
-- ids only. Under a DocumentId anchor all three drop back to "DocumentId" alone.
-- See "Page-selection ordering" below.
WITH page_ids AS (
    SELECT r."DocumentId", r."ContentVersion" -- Conditional: the anchor column, see below
    FROM "edfi"."Grade" r
    WHERE r.ContentVersion >= @MinChangeVersion AND r.ContentVersion <= @MaxChangeVersion -- Range filter on ContentVersion
    ORDER BY r."ContentVersion" ASC -- Conditional: see "Page-selection ordering" below
    LIMIT @limit OFFSET @offset
)
SELECT u."DocumentId", u."ContentVersion"
FROM (SELECT set_config('dms.page_keyset', COALESCE(string_agg(CAST(p."DocumentId" AS text), ',' ORDER BY p."DocumentId"), ''), true) AS keyset, array_agg(p."ContentVersion" ORDER BY p."DocumentId") AS anchors FROM page_ids p) c
CROSS JOIN LATERAL unnest(CAST(string_to_array(c.keyset, ',') AS bigint[]), c.anchors) AS u("DocumentId", "ContentVersion");

-- Later statements join the page keyset relation. For this query keyset, @page_document_ids is bound
-- as NULL, so the relation reads the carrier and its "Ordinal" is NULL; the metadata select then
-- orders by "DocumentId". The rest of the reconstitution queries are omitted for brevity.
```

Descriptor GET-many page selection starts from `dms.Descriptor`. For a request that resolves the
`ContentVersion` anchor—see § "Page-selection ordering"—the page-keyset SQL filters by the
authoritative `ResourceKeyId` and reads the mirrored `ContentVersion` from the same table:

```sql
SELECT r."DocumentId", r."ContentVersion"
FROM "dms"."Descriptor" r
WHERE r."ResourceKeyId" = @resourceKeyId
  AND r."ContentVersion" >= @minChangeVersion
  AND r."ContentVersion" <= @maxChangeVersion
ORDER BY r."ContentVersion" ASC
LIMIT @limit OFFSET @offset;
```

Requests that resolve the `DocumentId` anchor — unfiltered requests, min-only requests against a
mutable source, and every request under the legacy-ordering switch — use
`ORDER BY r."DocumentId" ASC`; on that path the core `(ResourceKeyId, DocumentId)` index supplies
the ordering and `ContentVersion` is residual. Neither
ordering path adds a `Discriminator` predicate, and the change-version window adds no
`dms.Document` join to page selection (only an `?id=` query filter joins `dms.Document` there).
Hydration may still read response metadata from `dms.Document`.

The planner uses this path for every resource with a `MirroredContentVersion` column in its `DbTableModel` — which is every `StorageKind = RelationalTables` resource. There is no fallback path; the mirror is universal for in-scope tables.

`/deletes`, `/keyChanges`, and `/availableChangeVersions` are unchanged. The mirror affects only the live resource read path.

Response `ChangeVersion` remains sourced from `dms.Document`; `_lastModifiedDate` comes from the authoritative resource root or descriptor. Resource-aware metadata SELECTs join the owner by `DocumentId` within the existing hydration batch, including single-document, page and candidate paths. There is one owner timestamp projection for the batch, with no per-document timestamp query. Descriptor responses project their timestamp from `dms.Descriptor` alongside the body; stored descriptor-reference expansion continues to join by `DescriptorId`.


#### Page-selection ordering

For resource and descriptor GET-many queries, the change-version filter and the data store serving
the request together determine the page-selection order, and with it the cursor and partition
anchor:

| Request shape | Mutable source (parent database or read replica) | Frozen snapshot |
| --- | --- | --- |
| `maxChangeVersion` present, with or without `minChangeVersion` | `ContentVersion` | `ContentVersion` |
| `minChangeVersion` only | `DocumentId` | `ContentVersion` |
| No change-version filters | `DocumentId` | `DocumentId` |

One resolver answers this question for every collection read, and the resolved value travels on the
request rather than being derived again downstream. Ordering and anchoring cannot disagree because
they are the same choice.

A window with `maxChangeVersion` is a monotonic-escape window: when a row changes, its
`ContentVersion` advances beyond the maximum and the row leaves the window. Ordering by
`ContentVersion` therefore adds no paging hazard that `DocumentId` ordering did not already
have. It also lets the database seek the change-version index instead of scanning in
`DocumentId` order and rejecting most rows. Measurements showed about a 1,000x improvement for
selective upper-tail windows. An empty window with a stale maximum also becomes an immediate
empty-page result instead of a full-table walk.

The escape property holds for a maximum at or below the current change version, which is what the
recommended workflow supplies. A maximum above it is an open-ended window wearing a ceiling: the
change-version sequence has not reached that value yet, so an update lands *inside* the window
rather than beyond it, and the row moves later in `ContentVersion` order while remaining eligible —
the same movement described for min-only windows below, with the same consequences. Ordering is
resolved from the presence of a maximum rather than its magnitude, because comparing it against the
sequence would cost a read on every request to answer a question about a client that is already
departing from `/availableChangeVersions`. Clients take the maximum from that endpoint, which is
what keeps the ceiling at a value the sequence has already passed.

A min-only window remains open as data changes. Updating a row moves it later in
`ContentVersion` order without removing it from the window. With offset paging, that movement
can return the row twice and shift another row past an offset boundary; with a `ContentVersion`
cursor anchor it moves the row past an anchor the walk has yet to reach, which returns it twice.
Against a mutable source, min-only requests therefore retain `DocumentId` ordering and `DocumentId`
anchors.

That hazard is a property of the data moving, not of the window. Nothing moves in a frozen
snapshot, so a min-only window served from one cannot return a row twice or skip one, and it takes
the `ContentVersion` anchor along with every other windowed shape. The planner pathology the anchor
exists to fix does survive the copy, because it is a property of the data distribution rather than of
mutability, and min-only is the natural request shape against a snapshot, whose newest version is the
implicit maximum. Snapshot-based synchronization therefore receives the same seek for every windowed
filter shape.

Being frozen for the duration of the client's paging session is what qualifies a source. A read
replica does not qualify: it continues to apply changes, so a row can still move later within an open
window there, and requests served from a replica keep the mutable-source rule. Nothing weaker than
frozen may take the snapshot rule. Which physical database serves a request, and the guarantee that a
snapshot is frozen, are the snapshot-routing contract's to state; this section consumes that decision
and does not restate it.

An unfiltered read served from a snapshot keeps `DocumentId`. With no window predicate there is no
planner pathology to fix and nothing to gain, and routing a request to a snapshot must not by itself
change the order in which a collection is walked.

The optimized path matches the recommended synchronization workflow: always supply a maximum.

Client-visible behavior:

- With `ContentVersion` page selection, pages progress by ChangeVersion. Hydration still orders
  items within each page by `DocumentId`.
- Clients using `limit`/`offset` must follow the documented offset workflow. They must not use the
  last response item's ChangeVersion as a cursor. A client that wants a value-anchored walk uses
  `pageToken`, whose token carries a server-issued anchor rather than one read off a response body.
- Total-Count behavior does not change.
- Page progression depends on the request shape and on the data store serving the request. Response
  order was not previously a documented contract; this section makes the variation explicit.
- A walk of a min-only window belongs to the source that issued its first page. Because the two
  sources anchor that window differently, a continuation token issued by one is not replayable
  against the other, and a client that changes data source mid-walk is answered with the
  invalid-page-token response exactly as a client whose window change flips the anchor would be. A
  client must therefore keep asking for the same data source for the whole walk.
- `AppSettings:UseLegacyDocumentIdOrderingForChangeQueries` defaults to `false`. Setting it to
  `true` restores `DocumentId` ordering and `DocumentId` anchoring for all clients in the
  deployment. This setting is an operator escape hatch, not a per-client option.

**Scope.** This rule governs page selection for resource and descriptor GET-many collection reads in
all three of their paging shapes: traditional `limit`/`offset` pages, `pageToken` cursor pages, and
`/partitions` boundary calculation. The three resolve one anchor per request, never one anchor per
paging shape: a page hands out a token marked with the anchor it was cut on, and a request that
resolved a different anchor rejects that token, so a split would break walks the rule itself created.
A request that resolves the `ContentVersion` anchor orders and anchors all three by that column, and
the tokens it issues carry `ContentVersion` bounds and are marked as such. A client replaying one
under a window that resolves a *different anchor* — or, for a min-only window, against a different
data source — is rejected rather than served rows read against the wrong column. A change that leaves
the anchor where it was is served instead: a move to a different `maxChangeVersion` value, and on a
snapshot a move between any two windows that each keep a bound. See
[partitioned-cursor-paging.md](partitioned-cursor-paging.md) for the token contract, the anchored
cursor and partition SQL, and the consistency consequences.

The kill switch overrides every branch of this rule, the snapshot branch included: a deployment
running with legacy ordering walks and partitions every window shape by `DocumentId` whichever
database served the request. Because the kill switch governs anchoring as well as ordering, tokens
issued while it is set stay replayable while it stays set: a deployment running with legacy ordering issues and accepts
`DocumentId`-marked windowed tokens throughout, instead of breaking walks in progress. Flipping the
switch mid-walk invalidates the `ContentVersion`-marked tokens already handed out, which is the
expected cost of an operator escape hatch and
the reason it is deployment-wide rather than per-request. The flip is not safe in the other
direction either, and for the mirror-image reason: the `DocumentId`-marked windowed tokens a legacy
deployment issues resolve `ContentVersion` once the switch is cleared, so they are invalidated in
turn. What survives a flip in either direction is the set of tokens whose anchor the rule never
varies — every unfiltered walk, and every min-only walk against current data — because those resolve
`DocumentId` whether the switch is set or not.

The rule does not affect `/deletes`, `/keyChanges`, `/availableChangeVersions`, unfiltered GET-many,
GET-by-id, or writes. The change-query endpoints page traditionally over the tracked-change tables
and do not accept cursor parameters at all.


### Model and DDL verification

Tests should assert the shared inventory before asserting rendered SQL. At minimum, fixture coverage should validate:

- `TrackedChangeTableInfo` creation for regular resources, concrete abstract resources, and the shared descriptor table.
- `TrackedChangeColumnInfo` old/new column pairs and separate old/new nullability for identity paths, securable element paths, canonical key-unification storage columns, descriptor `Namespace`/`CodeValue` projections, and person `DocumentId` projections.
- SQL Server tracked-change `Old*`/`New*` string columns whose origin includes identity carry
  `COLLATE SQL_Latin1_General_CP1_CI_AS`; PostgreSQL history strings keep the database collation.
  Routing uses `smallint ResourceKeyId`; it does not use the lowered-URI probes.
- `TrackedChangeDescriptorJoinInfo` and `TrackedChangePersonJoinInfo` paths used by trigger emitters, with value columns referencing them by join name rather than duplicating join definitions.
- `DocumentStamping.ChangeTracking` attachment to the correct `TriggerKindParameters.DocumentStamping` trigger entries.
- ChangeTracking key-change rows using the owning `DbTriggerInfo.IdentityProjectionColumns` workset, including key-unification cases where canonical storage columns change without direct alias-column updates, and presence-only alias changes do not emit key-change rows when the canonical identity storage values are unchanged.
- `ReadChangesAuthorizationViewInfo` union arms for current/current, current/tracked, tracked/current, and tracked/tracked association combinations.
- Manifest output for tracked-change tables, triggers, and ReadChanges authorization views so SQL generation tests are checking renderer behavior, not hidden semantic compilation in the DDL emitter.
- Version mirror, authoritative timestamp and creation-time columns (`ContentVersion`, `ContentLastModifiedAt`, `ContentCreatedAt`) tagged with `ColumnKind.MirroredContentVersion`, `ColumnKind.AuthoritativeContentLastModifiedAt` and `ColumnKind.AuthoritativeContentCreatedAt` on every `ConcreteResourceModel` with `StorageKind = RelationalTables`, including extension-project resources; absent on `StorageKind = SharedDescriptorTable` resources (the columns live on `dms.Descriptor` instead, added by the core DDL pass).
- `IX_<Table>_ContentVersion` per in-scope root in `IndexesInCreateOrder` (single-column), plus
  `IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId` with key columns in the order
  `[ResourceKeyId, ContentVersion, DocumentId]` for live descriptor change-version-windowed page
  selection; no live-descriptor index has `Discriminator` as a key.
- Emitted-SQL snapshots use qualified `ResourceKeyId` for live descriptor seeks and shared history
  routing, and compact `DescriptorId` for resource-FK joins. No descriptor Discriminator is emitted.
- PostgreSQL and SQL Server regressions cover exact recreation, case-only recreation (suppressed on
  both), component re-splits of the same URI (suppressed on both), a trailing namespace space
  (retained on both), copied resource identity parts, same-named cross-project descriptor types, and
  custom-view live/tombstone document membership on all four descriptor comparison paths, including
  dotted `İ`/`i`. Reusing URI/components for another type does not suppress the
  original type's tombstone.
- Descriptor probe SQL guard: every SQL Server `LOWER(` in emitted Change Query SQL collates its
  input under the identity collation, and every PostgreSQL `lower(` carries `COLLATE "pg_c_utf8"`.
- DB-behavior under a `Turkish_100_CS_AS` SQL Server database default: every descriptor probe surface
  (write probe and POST, reference resolution, descriptor-valued identity, query filter, `/deletes`,
  custom-view descriptor seek) resolves an existing `I`-bearing descriptor from an uppercase-`I`
  case variant, where an unqualified `LOWER(N'I')` would yield dotless `ı`.
- The cross-engine descriptor verdict matrix pins, per engine, the collation verdict and the
  `OrdinalIgnoreCase` verdict for each listed Unicode pair, and requires the write probe, reference
  resolution, stored-wins POST and `/deletes` to reach the collation verdict.
- DB-behavior on SQL Server under a `Latin1_General_100_CS_AS_SC_UTF8` database default:
  deleting and recreating a regular resource with only string identity casing differences suppresses
  the old tombstone, proving tracked-change identity copies use the DMS CI identity collation rather
  than the database default.
- Every `DbTriggerInfo` with `Kind = DocumentStamping` has a non-null `StampTargetTable` matching the per-trigger rule (same table for root, resource's root for child / `_ext`, `dms.Descriptor` for the descriptor trigger).
- DB-behavior: version mirror equals source (`<root>.ContentVersion = dms.Document.ContentVersion`) and the authoritative owner timestamp matches the persisted representation after every write path — insert, update, no-op update, identity change, child-collection write, `_ext` write, FK-cascade update, descriptor write. Run on at least a root-only resource (`edfi.Student`), a child-bearing resource (`edfi.School` with `SchoolAddress` writes), an `_ext`-bearing resource, an extension-project resource (e.g. `tpdm.Candidate`), and a descriptor.
- DB-behavior: stamp-only updates (`UPDATE <root> SET ContentVersion = ContentVersion + 1 …`) do not allocate a new sequence value, do not fire additional mirror UPDATEs, and do not insert `tracked_changes_*` rows; multi-row UPDATEs that stamp N documents allocate N distinct `ContentVersion` values, and each document's mirror equals its `dms.Document` stamp.
- DB-behavior: root deletes with cascaded child, nested-child, or `_ext` rows produce exactly one visible root tombstone in the relevant `tracked_changes_*` table. The tombstone's `ChangeVersion` is the final delete ChangeVersion exposed to Change Queries, and no later visible root stamp or tracked-change row can advance an extraction watermark past that tombstone. Run this on PostgreSQL and SQL Server for at least one child-bearing resource and one extension-bearing resource.
- DB-behavior: there is no separate document-level identity counter on any in-scope root table or `dms.Descriptor`; identity-projection changes are reflected through `ContentVersion` and `ContentLastModifiedAt`.
- Emitted-SQL snapshot: `?minChangeVersion=X&maxChangeVersion=Y` produces a single-table range
  filter on the concrete table for `/ed-fi/students`, on `dms.Descriptor` with the authoritative
  `ResourceKeyId` predicate for descriptors, and on at least one extension-project resource. The
  descriptor page-selection snapshot contains neither a `Discriminator` predicate nor a
  `dms.Document` join.

### ProblemDetails

Authorization-related ProblemDetails for Change Queries are owned by [auth.md](auth.md) and are not repeated here. 


#### 1. Parameter Validation Failures (400 Bad Request)

These errors indicate invalid query string values on `/deletes`, `/keyChanges`, or live resource and descriptor GET-many requests using `minChangeVersion` / `maxChangeVersion`, and invalid `limit`, `offset`, or `totalCount` values on `/deletes` and `/keyChanges`. Pagination failures on live resource and descriptor GET-many are governed by [partitioned-cursor-paging.md](partitioned-cursor-paging.md), which uses this same shell.

**Type**: `urn:ed-fi:api:bad-request:parameter-validation-failed`

**Title**: `Parameter Validation Failed`

**Status**: `400`

**Detail**: `Parameters supplied to the request were invalid.`

| Scenario | Error |
|---|---|
| `minChangeVersion` cannot be parsed as an integer | `MinChangeVersion must be a numeric value greater than or equal to 0.` |
| `maxChangeVersion` cannot be parsed as an integer | `MaxChangeVersion must be a numeric value greater than or equal to 0.` |
| `minChangeVersion` is greater than `maxChangeVersion` | `MinChangeVersion must be less than or equal to MaxChangeVersion.` |
| `offset` cannot be parsed as an integer, or is negative | `Offset must be a numeric value greater than or equal to 0.` |
| `limit` cannot be parsed as an integer, or falls outside `0`–`{MaximumPageSize}` | `Limit must be omitted or set to a numeric value between 0 and {MaximumPageSize}.` |
| `totalCount` cannot be parsed as a boolean | `TotalCount must be a boolean value.` |

Within each family the rules are evaluated together rather than exclusively: a request with several invalid change-version parameters, or several invalid pagination parameters, reports every one of them — change-version in the order `minChangeVersion`, `maxChangeVersion`, then the inverted-range check, which is reached only when both bounds parse; pagination in the order `offset`, `limit`, `totalCount`.

The two families do not combine. Pagination is validated ahead of the change-version parameters and a fault there is answered immediately, so a request carrying faults in both reports only its pagination errors and its change-version values are never examined. Because both families answer with this same shell, the response does not distinguish change-version values that were accepted from ones that were never reached, and a client that corrects only the pagination values may receive a second 400.


#### 2. Resource or Endpoint Not Found (404 Not Found)

These errors indicate that the requested Change Queries route or resource cannot be resolved.

**Type**: `urn:ed-fi:api:not-found`

**Title**: `Not Found`

**Status**: `404`

**Default Detail**: `The specified data could not be found.`

| Scenario | Error |
|---|---|
| `/deletes` or `/keyChanges` is requested for an unknown `{schema}/{resource}` pair | *(empty)* |
| `/changeQueries/v1/availableChangeVersions` is not routed because Change Queries support is not available in the runtime | `Path '{path}' does not exist. Check the resource name and try again.` |

#### 3. Feature Disabled (404 Not Found)

If DMS keeps a runtime feature flag for Change Queries, requests to Change Queries endpoints while the feature is disabled should follow the ODS feature-disabled response shape.

**Type**: `urn:ed-fi:api:system:configuration:feature-disabled`

**Title**: `Feature Disabled`

**Status**: `404`

**Detail**: `The 'ChangeQueries' feature is disabled.`

**Error**: *(empty)*

> Note: This ProblemDetail does not apply yet as the support to disable the feature will be deferred.
