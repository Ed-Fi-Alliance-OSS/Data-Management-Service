-- DMS-1357 candidate overlay: the five tracked PrimaryAssociation covering indexes.

CREATE INDEX IF NOT EXISTS "IX_StaffEducationOrganizationAssignmentAssociation_O_d26a820468" ON "tracked_changes_edfi"."StaffEducationOrganizationAssignmentAssociation" ("OldEducationOrganization_EducationOrganizationId") INCLUDE ("OldStaff_DocumentId");

CREATE INDEX IF NOT EXISTS "IX_StaffEducationOrganizationEmploymentAssociation_O_cfeda6342e" ON "tracked_changes_edfi"."StaffEducationOrganizationEmploymentAssociation" ("OldEducationOrganization_EducationOrganizationId") INCLUDE ("OldStaff_DocumentId");

CREATE INDEX IF NOT EXISTS "IX_StudentContactAssociation_OldStudent_DocumentId_Auth" ON "tracked_changes_edfi"."StudentContactAssociation" ("OldStudent_DocumentId") INCLUDE ("OldContact_DocumentId");

CREATE INDEX IF NOT EXISTS "IX_StudentEducationOrganizationResponsibilityAssocia_c00546cfc2" ON "tracked_changes_edfi"."StudentEducationOrganizationResponsibilityAssociation" ("OldEducationOrganization_EducationOrganizationId") INCLUDE ("OldStudent_DocumentId");

CREATE INDEX IF NOT EXISTS "IX_StudentSchoolAssociation_OldSchoolId_Unified_Auth" ON "tracked_changes_edfi"."StudentSchoolAssociation" ("OldSchoolId_Unified") INCLUDE ("OldStudent_DocumentId");
