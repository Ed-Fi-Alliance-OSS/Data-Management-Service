-- DMS-1357 candidate overlay: the five tracked PrimaryAssociation covering indexes.

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'tracked_changes_edfi' AND t.name = N'StaffEducationOrganizationAssignmentAssociation' AND i.name = N'IX_StaffEducationOrganizationAssignmentAssociation_OldEducationOrganization_EducationOrganizationId_Auth'
)
CREATE INDEX [IX_StaffEducationOrganizationAssignmentAssociation_OldEducationOrganization_EducationOrganizationId_Auth] ON [tracked_changes_edfi].[StaffEducationOrganizationAssignmentAssociation] ([OldEducationOrganization_EducationOrganizationId]) INCLUDE ([OldStaff_DocumentId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'tracked_changes_edfi' AND t.name = N'StaffEducationOrganizationEmploymentAssociation' AND i.name = N'IX_StaffEducationOrganizationEmploymentAssociation_OldEducationOrganization_EducationOrganizationId_Auth'
)
CREATE INDEX [IX_StaffEducationOrganizationEmploymentAssociation_OldEducationOrganization_EducationOrganizationId_Auth] ON [tracked_changes_edfi].[StaffEducationOrganizationEmploymentAssociation] ([OldEducationOrganization_EducationOrganizationId]) INCLUDE ([OldStaff_DocumentId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'tracked_changes_edfi' AND t.name = N'StudentContactAssociation' AND i.name = N'IX_StudentContactAssociation_OldStudent_DocumentId_Auth'
)
CREATE INDEX [IX_StudentContactAssociation_OldStudent_DocumentId_Auth] ON [tracked_changes_edfi].[StudentContactAssociation] ([OldStudent_DocumentId]) INCLUDE ([OldContact_DocumentId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'tracked_changes_edfi' AND t.name = N'StudentEducationOrganizationResponsibilityAssociation' AND i.name = N'IX_StudentEducationOrganizationResponsibilityAssociation_OldEducationOrganization_EducationOrganizationId_Auth'
)
CREATE INDEX [IX_StudentEducationOrganizationResponsibilityAssociation_OldEducationOrganization_EducationOrganizationId_Auth] ON [tracked_changes_edfi].[StudentEducationOrganizationResponsibilityAssociation] ([OldEducationOrganization_EducationOrganizationId]) INCLUDE ([OldStudent_DocumentId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'tracked_changes_edfi' AND t.name = N'StudentSchoolAssociation' AND i.name = N'IX_StudentSchoolAssociation_OldSchoolId_Unified_Auth'
)
CREATE INDEX [IX_StudentSchoolAssociation_OldSchoolId_Unified_Auth] ON [tracked_changes_edfi].[StudentSchoolAssociation] ([OldSchoolId_Unified]) INCLUDE ([OldStudent_DocumentId]);
