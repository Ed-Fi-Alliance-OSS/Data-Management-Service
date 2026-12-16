CREATE OR REPLACE FUNCTION "edfi"."TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins"()
RETURNS TRIGGER AS $func$
BEGIN
    WITH affected AS (
        SELECT DISTINCT newtab."StudentEducationOrganizationAssociation_DocumentId" AS "DocumentId"
        FROM newtab
    ),
    stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM affected a
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."StudentEducationOrganizationAssociation" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."StudentEducationOrganizationAssociation" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;
