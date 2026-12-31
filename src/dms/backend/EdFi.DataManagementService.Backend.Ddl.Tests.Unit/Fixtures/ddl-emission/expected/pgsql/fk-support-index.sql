CREATE SCHEMA IF NOT EXISTS "edfi";

CREATE TABLE IF NOT EXISTS "edfi"."Enrollment"
(
    "DocumentId" bigint NOT NULL,
    "EnrollmentId" integer NOT NULL,
    "SchoolId" integer NOT NULL,
    CONSTRAINT "PK_Enrollment" PRIMARY KEY ("DocumentId")
);

CREATE TABLE IF NOT EXISTS "edfi"."School"
(
    "DocumentId" bigint NOT NULL,
    "SchoolId" integer NOT NULL,
    CONSTRAINT "PK_School" PRIMARY KEY ("DocumentId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_Enrollment_School'
        AND conrelid = to_regclass('"edfi"."Enrollment"')
    )
    THEN
        ALTER TABLE "edfi"."Enrollment"
        ADD CONSTRAINT "FK_Enrollment_School"
        FOREIGN KEY ("SchoolId")
        REFERENCES "edfi"."School" ("SchoolId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS "IX_Enrollment_SchoolId" ON "edfi"."Enrollment" ("SchoolId");

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_Enrollment_Stamp"()
RETURNS TRIGGER AS $func$
DECLARE
    _stampedContentVersion bigint;
    _markerDocumentId bigint;
    _markerContentVersion bigint;
BEGIN
    IF TG_OP = 'INSERT' AND current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND current_setting('dms.writer_document', true) = NEW."DocumentId"::text THEN
        RETURN NEW;
    END IF;
    IF TG_OP = 'DELETE' THEN
        UPDATE "dms"."Document"
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE "DocumentId" = OLD."DocumentId";
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND NOT (OLD."DocumentId" IS DISTINCT FROM NEW."DocumentId" OR OLD."EnrollmentId" IS DISTINCT FROM NEW."EnrollmentId" OR OLD."SchoolId" IS DISTINCT FROM NEW."SchoolId") THEN
        RETURN NEW;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
            _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
            _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
        END IF;
        IF _markerDocumentId = NEW."DocumentId"
            AND OLD."DocumentId" = NEW."DocumentId"
            AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
            RETURN NEW;
        END IF;
    END IF;
    IF TG_OP = 'INSERT' THEN
        SELECT "ContentVersion"
        INTO STRICT _stampedContentVersion
        FROM "dms"."Document"
        WHERE "DocumentId" = NEW."DocumentId";
        NEW."ContentVersion" := _stampedContentVersion;
        NEW."ContentLastModifiedAt" := now();
        NEW."ContentCreatedAt" := NEW."ContentLastModifiedAt";
        IF NOT EXISTS (SELECT 1 FROM "edfi"."Enrollment" existing WHERE existing."DocumentId" = NEW."DocumentId") THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', NEW."DocumentId"::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
        END IF;
    ELSIF TG_OP = 'UPDATE' THEN
        UPDATE "dms"."Document"
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE "DocumentId" = NEW."DocumentId"
        RETURNING "ContentVersion" INTO STRICT _stampedContentVersion;
        NEW."ContentVersion" := _stampedContentVersion;
        NEW."ContentLastModifiedAt" := now();
        PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
        PERFORM set_config('dms.stamped_document', NEW."DocumentId"::text, true);
        PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
    END IF;
    RETURN NEW;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_Enrollment_Stamp" ON "edfi"."Enrollment";
CREATE TRIGGER "TR_Enrollment_Stamp"
BEFORE INSERT OR UPDATE OR DELETE ON "edfi"."Enrollment"
FOR EACH ROW
EXECUTE FUNCTION "edfi"."TF_TR_Enrollment_Stamp"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_School_Stamp"()
RETURNS TRIGGER AS $func$
DECLARE
    _stampedContentVersion bigint;
    _markerDocumentId bigint;
    _markerContentVersion bigint;
BEGIN
    IF TG_OP = 'INSERT' AND current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND current_setting('dms.writer_document', true) = NEW."DocumentId"::text THEN
        RETURN NEW;
    END IF;
    IF TG_OP = 'DELETE' THEN
        UPDATE "dms"."Document"
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE "DocumentId" = OLD."DocumentId";
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND NOT (OLD."DocumentId" IS DISTINCT FROM NEW."DocumentId" OR OLD."SchoolId" IS DISTINCT FROM NEW."SchoolId") THEN
        RETURN NEW;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
            _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
            _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
        END IF;
        IF _markerDocumentId = NEW."DocumentId"
            AND OLD."DocumentId" = NEW."DocumentId"
            AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
            RETURN NEW;
        END IF;
    END IF;
    IF TG_OP = 'INSERT' THEN
        SELECT "ContentVersion"
        INTO STRICT _stampedContentVersion
        FROM "dms"."Document"
        WHERE "DocumentId" = NEW."DocumentId";
        NEW."ContentVersion" := _stampedContentVersion;
        NEW."ContentLastModifiedAt" := now();
        NEW."ContentCreatedAt" := NEW."ContentLastModifiedAt";
        IF NOT EXISTS (SELECT 1 FROM "edfi"."School" existing WHERE existing."DocumentId" = NEW."DocumentId") THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', NEW."DocumentId"::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
        END IF;
    ELSIF TG_OP = 'UPDATE' THEN
        UPDATE "dms"."Document"
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE "DocumentId" = NEW."DocumentId"
        RETURNING "ContentVersion" INTO STRICT _stampedContentVersion;
        NEW."ContentVersion" := _stampedContentVersion;
        NEW."ContentLastModifiedAt" := now();
        PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
        PERFORM set_config('dms.stamped_document', NEW."DocumentId"::text, true);
        PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
    END IF;
    RETURN NEW;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_School_Stamp" ON "edfi"."School";
CREATE TRIGGER "TR_School_Stamp"
BEFORE INSERT OR UPDATE OR DELETE ON "edfi"."School"
FOR EACH ROW
EXECUTE FUNCTION "edfi"."TF_TR_School_Stamp"();

