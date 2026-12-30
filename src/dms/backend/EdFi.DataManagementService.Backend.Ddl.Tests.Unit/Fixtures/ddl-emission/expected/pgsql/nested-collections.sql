CREATE SCHEMA IF NOT EXISTS "edfi";

CREATE TABLE IF NOT EXISTS "edfi"."School"
(
    "DocumentId" bigint NOT NULL,
    "SchoolId" integer NOT NULL,
    CONSTRAINT "PK_School" PRIMARY KEY ("DocumentId")
);

CREATE TABLE IF NOT EXISTS "edfi"."SchoolAddress"
(
    "DocumentId" bigint NOT NULL,
    "AddressOrdinal" integer NOT NULL,
    "Street" varchar(100) NOT NULL,
    CONSTRAINT "PK_SchoolAddress" PRIMARY KEY ("DocumentId", "AddressOrdinal")
);

CREATE TABLE IF NOT EXISTS "edfi"."SchoolAddressPhoneNumber"
(
    "DocumentId" bigint NOT NULL,
    "AddressOrdinal" integer NOT NULL,
    "PhoneNumberOrdinal" integer NOT NULL,
    "PhoneNumber" varchar(20) NOT NULL,
    CONSTRAINT "PK_SchoolAddressPhoneNumber" PRIMARY KEY ("DocumentId", "AddressOrdinal", "PhoneNumberOrdinal")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_SchoolAddress_School'
        AND conrelid = to_regclass('"edfi"."SchoolAddress"')
    )
    THEN
        ALTER TABLE "edfi"."SchoolAddress"
        ADD CONSTRAINT "FK_SchoolAddress_School"
        FOREIGN KEY ("DocumentId")
        REFERENCES "edfi"."School" ("DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_SchoolAddressPhoneNumber_SchoolAddress'
        AND conrelid = to_regclass('"edfi"."SchoolAddressPhoneNumber"')
    )
    THEN
        ALTER TABLE "edfi"."SchoolAddressPhoneNumber"
        ADD CONSTRAINT "FK_SchoolAddressPhoneNumber_SchoolAddress"
        FOREIGN KEY ("DocumentId", "AddressOrdinal")
        REFERENCES "edfi"."SchoolAddress" ("DocumentId", "AddressOrdinal")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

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

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_SchoolAddress_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."School" r
            SET "ContentVersion" = _stampedContentVersion, "ContentLastModifiedAt" = now()
            WHERE r."DocumentId" = _affectedDocumentIds[1];
        END IF;
        RETURN NULL;
    END IF;
    WITH stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM unnest(_affectedDocumentIds) AS a("DocumentId")
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."School" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_SchoolAddress_Stamp_upd"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."DocumentId" = n."DocumentId" AND o."AddressOrdinal" = n."AddressOrdinal"
        WHERE o."DocumentId" IS NULL OR n."DocumentId" IS DISTINCT FROM o."DocumentId" OR n."AddressOrdinal" IS DISTINCT FROM o."AddressOrdinal" OR n."Street" IS DISTINCT FROM o."Street"
        UNION
        SELECT o."DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."DocumentId" = o."DocumentId" AND n."AddressOrdinal" = o."AddressOrdinal"
        WHERE n."DocumentId" IS NULL OR n."DocumentId" IS DISTINCT FROM o."DocumentId" OR n."AddressOrdinal" IS DISTINCT FROM o."AddressOrdinal" OR n."Street" IS DISTINCT FROM o."Street"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."School" r
            SET "ContentVersion" = _stampedContentVersion, "ContentLastModifiedAt" = now()
            WHERE r."DocumentId" = _affectedDocumentIds[1];
        END IF;
        RETURN NULL;
    END IF;
    WITH stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM unnest(_affectedDocumentIds) AS a("DocumentId")
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."School" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_SchoolAddress_Stamp_del"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."School" r
            SET "ContentVersion" = _stampedContentVersion, "ContentLastModifiedAt" = now()
            WHERE r."DocumentId" = _affectedDocumentIds[1];
        END IF;
        RETURN NULL;
    END IF;
    WITH stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM unnest(_affectedDocumentIds) AS a("DocumentId")
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."School" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_SchoolAddress_Stamp" ON "edfi"."SchoolAddress";
DROP TRIGGER IF EXISTS "TR_SchoolAddress_Stamp_ins" ON "edfi"."SchoolAddress";
CREATE TRIGGER "TR_SchoolAddress_Stamp_ins"
AFTER INSERT ON "edfi"."SchoolAddress"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_SchoolAddress_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_SchoolAddress_Stamp_upd" ON "edfi"."SchoolAddress";
CREATE TRIGGER "TR_SchoolAddress_Stamp_upd"
AFTER UPDATE ON "edfi"."SchoolAddress"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_SchoolAddress_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_SchoolAddress_Stamp_del" ON "edfi"."SchoolAddress";
CREATE TRIGGER "TR_SchoolAddress_Stamp_del"
AFTER DELETE ON "edfi"."SchoolAddress"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_SchoolAddress_Stamp_del"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_SchoolAddressPhoneNumber_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."School" r
            SET "ContentVersion" = _stampedContentVersion, "ContentLastModifiedAt" = now()
            WHERE r."DocumentId" = _affectedDocumentIds[1];
        END IF;
        RETURN NULL;
    END IF;
    WITH stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM unnest(_affectedDocumentIds) AS a("DocumentId")
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."School" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_SchoolAddressPhoneNumber_Stamp_upd"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."DocumentId" = n."DocumentId" AND o."AddressOrdinal" = n."AddressOrdinal" AND o."PhoneNumberOrdinal" = n."PhoneNumberOrdinal"
        WHERE o."DocumentId" IS NULL OR n."DocumentId" IS DISTINCT FROM o."DocumentId" OR n."AddressOrdinal" IS DISTINCT FROM o."AddressOrdinal" OR n."PhoneNumberOrdinal" IS DISTINCT FROM o."PhoneNumberOrdinal" OR n."PhoneNumber" IS DISTINCT FROM o."PhoneNumber"
        UNION
        SELECT o."DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."DocumentId" = o."DocumentId" AND n."AddressOrdinal" = o."AddressOrdinal" AND n."PhoneNumberOrdinal" = o."PhoneNumberOrdinal"
        WHERE n."DocumentId" IS NULL OR n."DocumentId" IS DISTINCT FROM o."DocumentId" OR n."AddressOrdinal" IS DISTINCT FROM o."AddressOrdinal" OR n."PhoneNumberOrdinal" IS DISTINCT FROM o."PhoneNumberOrdinal" OR n."PhoneNumber" IS DISTINCT FROM o."PhoneNumber"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."School" r
            SET "ContentVersion" = _stampedContentVersion, "ContentLastModifiedAt" = now()
            WHERE r."DocumentId" = _affectedDocumentIds[1];
        END IF;
        RETURN NULL;
    END IF;
    WITH stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM unnest(_affectedDocumentIds) AS a("DocumentId")
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."School" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_SchoolAddressPhoneNumber_Stamp_del"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."School" r
            SET "ContentVersion" = _stampedContentVersion, "ContentLastModifiedAt" = now()
            WHERE r."DocumentId" = _affectedDocumentIds[1];
        END IF;
        RETURN NULL;
    END IF;
    WITH stamped AS (
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        FROM unnest(_affectedDocumentIds) AS a("DocumentId")
        WHERE d."DocumentId" = a."DocumentId"
        AND EXISTS (SELECT 1 FROM "edfi"."School" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."School" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_SchoolAddressPhoneNumber_Stamp" ON "edfi"."SchoolAddressPhoneNumber";
DROP TRIGGER IF EXISTS "TR_SchoolAddressPhoneNumber_Stamp_ins" ON "edfi"."SchoolAddressPhoneNumber";
CREATE TRIGGER "TR_SchoolAddressPhoneNumber_Stamp_ins"
AFTER INSERT ON "edfi"."SchoolAddressPhoneNumber"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_SchoolAddressPhoneNumber_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_SchoolAddressPhoneNumber_Stamp_upd" ON "edfi"."SchoolAddressPhoneNumber";
CREATE TRIGGER "TR_SchoolAddressPhoneNumber_Stamp_upd"
AFTER UPDATE ON "edfi"."SchoolAddressPhoneNumber"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_SchoolAddressPhoneNumber_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_SchoolAddressPhoneNumber_Stamp_del" ON "edfi"."SchoolAddressPhoneNumber";
CREATE TRIGGER "TR_SchoolAddressPhoneNumber_Stamp_del"
AFTER DELETE ON "edfi"."SchoolAddressPhoneNumber"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_SchoolAddressPhoneNumber_Stamp_del"();

