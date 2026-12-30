-- ==========================================================
-- Phase 0: Bounded Provisioning Guards
-- ==========================================================

-- Preflight: validate EffectiveSchema hash compatibility
DO $$
DECLARE
    _stored_hash text;
BEGIN
    IF to_regclass('"dms"."EffectiveSchema"') IS NOT NULL THEN
        SELECT "EffectiveSchemaHash" INTO _stored_hash FROM "dms"."EffectiveSchema"
        WHERE "EffectiveSchemaSingletonId" = 1;
        IF _stored_hash IS NOT NULL AND _stored_hash <> '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9' THEN
            RAISE EXCEPTION 'EffectiveSchemaHash mismatch: database has ''%'' but expected ''%''', _stored_hash, '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9';
        END IF;
    END IF;
END $$;

-- Preflight: protect completed DocumentCache mutable singleton state before mutation
DO $$
DECLARE
    _stored_hash text;
    _source_identity uuid;
    _lifecycle_state text;
    _cache_ahead_recovery_required boolean;
BEGIN
    IF to_regclass('"dms"."EffectiveSchema"') IS NOT NULL THEN
        SELECT "EffectiveSchemaHash" INTO _stored_hash FROM "dms"."EffectiveSchema"
        WHERE "EffectiveSchemaSingletonId" = 1;
        IF _stored_hash = '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9' THEN
            IF to_regclass('"dms"."DataStoreIdentity"') IS NULL THEN
                RAISE EXCEPTION 'Completed dms.EffectiveSchema hash matches this DDL, but dms.DataStoreIdentity is missing. Drop and recreate the database before re-provisioning.';
            END IF;

            SELECT "SourceIdentity" INTO _source_identity FROM "dms"."DataStoreIdentity"
            WHERE "DataStoreIdentitySingletonId" = 1;
            IF _source_identity IS NULL THEN
                RAISE EXCEPTION 'Completed dms.EffectiveSchema hash matches this DDL, but dms.DataStoreIdentity singleton row is missing. Drop and recreate the database before re-provisioning.';
            END IF;
            IF _source_identity = '00000000-0000-0000-0000-000000000000'::uuid THEN
                RAISE EXCEPTION 'dms.DataStoreIdentity.SourceIdentity must not be the zero UUID. Drop and recreate the database before re-provisioning.';
            END IF;

            IF to_regclass('"dms"."DocumentCacheState"') IS NULL THEN
                RAISE EXCEPTION 'Completed dms.EffectiveSchema hash matches this DDL, but dms.DocumentCacheState is missing. Drop and recreate the database before re-provisioning.';
            END IF;

            SELECT "ProjectionLifecycleState", "CacheAheadRecoveryRequired" INTO _lifecycle_state, _cache_ahead_recovery_required
            FROM "dms"."DocumentCacheState"
            WHERE "StateId" = 1;
            IF _lifecycle_state IS NULL THEN
                RAISE EXCEPTION 'Completed dms.EffectiveSchema hash matches this DDL, but dms.DocumentCacheState singleton row is missing. Drop and recreate the database before re-provisioning.';
            END IF;
            IF _lifecycle_state NOT IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking') THEN
                RAISE EXCEPTION 'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value % during provisioning preflight.', _lifecycle_state;
            END IF;
            IF _cache_ahead_recovery_required IS NULL THEN
                RAISE EXCEPTION 'dms.DocumentCacheState.CacheAheadRecoveryRequired must not be null during provisioning preflight.';
            END IF;
        END IF;
    END IF;
END $$;

-- Preflight: reject known legacy DocumentCache artifacts before mutation
DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'dms'
        AND table_name = 'DocumentCache'
        AND column_name = 'Etag'
    ) THEN
        RAISE EXCEPTION 'Known legacy artifact dms.DocumentCache.Etag was found. Drop and recreate the database before provisioning E18 DocumentCache schema.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM pg_catalog.pg_constraint constraint_info
        WHERE constraint_info.conname = 'UX_DocumentCache_DocumentUuid'
        AND constraint_info.conrelid = to_regclass('"dms"."DocumentCache"')
    ) OR to_regclass('"dms"."UX_DocumentCache_DocumentUuid"') IS NOT NULL THEN
        RAISE EXCEPTION 'Known legacy artifact UX_DocumentCache_DocumentUuid was found. Drop and recreate the database before provisioning E18 DocumentCache schema.';
    END IF;

    IF to_regclass('"dms"."IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt"') IS NOT NULL THEN
        RAISE EXCEPTION 'Known legacy artifact IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt was found. Drop and recreate the database before provisioning E18 DocumentCache schema.';
    END IF;
END $$;

-- Preflight: validate PostgreSQL enqueue-owner prerequisites
DO $$
DECLARE
    _owner_role oid := pg_catalog.to_regrole('edfi_dms_enqueue_owner');
    _session_role oid;
    _session_is_superuser boolean;
    _session_can_create_role boolean;
    _has_required_direct_membership boolean;
BEGIN
    SELECT oid, rolsuper, rolcreaterole
    INTO _session_role, _session_is_superuser, _session_can_create_role
    FROM pg_catalog.pg_roles
    WHERE rolname = SESSION_USER;

    IF _owner_role IS NULL THEN
        IF NOT COALESCE(_session_is_superuser OR _session_can_create_role, false) THEN
            RAISE EXCEPTION 'PostgreSQL provisioning principal must be SUPERUSER or CREATEROLE to create edfi_dms_enqueue_owner before provisioning.';
        END IF;
        RETURN;
    END IF;

    IF EXISTS (
        SELECT 1
        FROM pg_catalog.pg_roles owner_role
        WHERE owner_role.oid = _owner_role
        AND (owner_role.rolcanlogin OR owner_role.rolinherit OR owner_role.rolsuper OR owner_role.rolcreatedb OR owner_role.rolcreaterole OR owner_role.rolreplication OR owner_role.rolbypassrls)
    ) THEN
        RAISE EXCEPTION 'PostgreSQL role edfi_dms_enqueue_owner exists but is not locked down as NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS. Drop or repair the role before provisioning.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.member = _owner_role
        AND (membership.admin_option OR membership.inherit_option OR membership.set_option)
    ) THEN
        RAISE EXCEPTION 'PostgreSQL role edfi_dms_enqueue_owner must not hold outgoing privilege-bearing memberships before provisioning.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.roleid = _owner_role
        AND membership.member = _session_role
        AND NOT (membership.admin_option AND NOT membership.inherit_option AND NOT membership.set_option AND COALESCE(_session_can_create_role, false))
        AND (membership.admin_option OR membership.inherit_option OR NOT membership.set_option)
    ) THEN
        RAISE EXCEPTION 'PostgreSQL provisioning principal has an unsafe direct membership in edfi_dms_enqueue_owner; required options are SET TRUE, INHERIT FALSE, ADMIN FALSE.';
    END IF;

    _has_required_direct_membership := EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.roleid = _owner_role
        AND membership.member = _session_role
        AND NOT membership.admin_option
        AND NOT membership.inherit_option
        AND membership.set_option
    );

    IF NOT COALESCE(_session_is_superuser, false)
    AND NOT _has_required_direct_membership THEN
        RAISE EXCEPTION 'PostgreSQL provisioning principal must have direct SET TRUE, INHERIT FALSE, ADMIN FALSE membership in existing edfi_dms_enqueue_owner before provisioning.';
    END IF;
END $$;

-- ==========================================================
-- Phase 1: Schemas
-- ==========================================================

CREATE SCHEMA IF NOT EXISTS "dms";

-- ==========================================================
-- Phase 3: Sequences
-- ==========================================================

CREATE SEQUENCE IF NOT EXISTS "dms"."ChangeVersionSequence" START WITH 1;

CREATE SEQUENCE IF NOT EXISTS "dms"."CollectionItemIdSequence" START WITH 1;

-- ==========================================================
-- Phase 4: Functions and Types
-- ==========================================================

CREATE OR REPLACE FUNCTION "dms"."GetMaxChangeVersion"() RETURNS bigint AS
$GetMaxChangeVersion$
DECLARE
    result bigint;
BEGIN
    SELECT last_value FROM "dms"."ChangeVersionSequence" INTO result;
    RETURN result;
END
$GetMaxChangeVersion$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "dms"."throw_error"(code text, msg text)
RETURNS integer
LANGUAGE plpgsql
AS $throw_error$
BEGIN
    RAISE EXCEPTION '%', msg USING ERRCODE = code;
END
$throw_error$;

-- ==========================================================
-- Phase 5: Tables (PK/UNIQUE/CHECK only, no cross-table FKs)
-- ==========================================================

CREATE TABLE IF NOT EXISTS "dms"."DataStoreIdentity"
(
    "DataStoreIdentitySingletonId" smallint NOT NULL,
    "SourceIdentity" uuid NOT NULL,
    CONSTRAINT "PK_DataStoreIdentity" PRIMARY KEY ("DataStoreIdentitySingletonId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_DataStoreIdentity_Singleton'
        AND conrelid = to_regclass('"dms"."DataStoreIdentity"')
    )
    THEN
        ALTER TABLE "dms"."DataStoreIdentity"
        ADD CONSTRAINT "CK_DataStoreIdentity_Singleton" CHECK ("DataStoreIdentitySingletonId" = 1);
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."Descriptor"
(
    "DescriptorId" int GENERATED ALWAYS AS IDENTITY NOT NULL,
    "DocumentId" bigint NOT NULL,
    "ResourceKeyId" smallint NOT NULL,
    "Namespace" varchar(255) NOT NULL,
    "CodeValue" varchar(50) NOT NULL,
    "ShortDescription" varchar(75) NOT NULL,
    "Description" varchar(1024) NULL,
    "EffectiveBeginDate" date NULL,
    "EffectiveEndDate" date NULL,
    "ContentVersion" bigint NOT NULL DEFAULT 0,
    "ContentLastModifiedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentCreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_Descriptor" PRIMARY KEY ("DescriptorId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'UX_Descriptor_DocumentId'
        AND conrelid = to_regclass('"dms"."Descriptor"')
    )
    THEN
        ALTER TABLE "dms"."Descriptor"
        ADD CONSTRAINT "UX_Descriptor_DocumentId" UNIQUE ("DocumentId");
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."Document"
(
    "DocumentId" bigint GENERATED ALWAYS AS IDENTITY NOT NULL,
    "DocumentUuid" uuid NOT NULL,
    "ResourceKeyId" smallint NOT NULL,
    "CreatedByOwnershipTokenId" smallint NULL,
    "ContentVersion" bigint NOT NULL DEFAULT nextval('"dms"."ChangeVersionSequence"'),
    CONSTRAINT "PK_Document" PRIMARY KEY ("DocumentId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'UX_Document_DocumentUuid'
        AND conrelid = to_regclass('"dms"."Document"')
    )
    THEN
        ALTER TABLE "dms"."Document"
        ADD CONSTRAINT "UX_Document_DocumentUuid" UNIQUE ("DocumentUuid");
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'UX_Document_DocumentId_ResourceKeyId'
        AND conrelid = to_regclass('"dms"."Document"')
    )
    THEN
        ALTER TABLE "dms"."Document"
        ADD CONSTRAINT "UX_Document_DocumentId_ResourceKeyId" UNIQUE ("DocumentId", "ResourceKeyId");
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."DocumentCache"
(
    "DocumentId" bigint NOT NULL,
    "DocumentUuid" uuid NOT NULL,
    "ProjectName" varchar(256) NOT NULL,
    "ResourceName" varchar(256) NOT NULL,
    "ResourceVersion" varchar(32) NOT NULL,
    "ContentVersion" bigint NOT NULL,
    "StreamEtag" varchar(64) NOT NULL,
    "LastModifiedAt" timestamp with time zone NOT NULL,
    "ContentCreatedAt" timestamp with time zone NOT NULL,
    "DocumentJson" jsonb NOT NULL,
    "ComputedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_DocumentCache" PRIMARY KEY ("DocumentId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_DocumentCache_JsonObject'
        AND conrelid = to_regclass('"dms"."DocumentCache"')
    )
    THEN
        ALTER TABLE "dms"."DocumentCache"
        ADD CONSTRAINT "CK_DocumentCache_JsonObject" CHECK (jsonb_typeof("DocumentJson") = 'object');
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."DocumentCacheState"
(
    "StateId" smallint NOT NULL,
    "ProjectionLifecycleState" varchar(16) NOT NULL,
    "CacheAheadRecoveryRequired" boolean NOT NULL,
    CONSTRAINT "PK_DocumentCacheState" PRIMARY KEY ("StateId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_DocumentCacheState_Singleton'
        AND conrelid = to_regclass('"dms"."DocumentCacheState"')
    )
    THEN
        ALTER TABLE "dms"."DocumentCacheState"
        ADD CONSTRAINT "CK_DocumentCacheState_Singleton" CHECK ("StateId" = 1);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_DocumentCacheState_Lifecycle'
        AND conrelid = to_regclass('"dms"."DocumentCacheState"')
    )
    THEN
        ALTER TABLE "dms"."DocumentCacheState"
        ADD CONSTRAINT "CK_DocumentCacheState_Lifecycle" CHECK ("ProjectionLifecycleState" IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking'));
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."DocumentProjectionWork"
(
    "DocumentId" bigint NOT NULL,
    "RequiredContentVersion" bigint NOT NULL,
    "FirstEnqueuedAt" timestamp with time zone NOT NULL,
    "LastEnqueuedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_DocumentProjectionWork" PRIMARY KEY ("DocumentId")
);

CREATE TABLE IF NOT EXISTS "dms"."EffectiveSchema"
(
    "EffectiveSchemaSingletonId" smallint NOT NULL,
    "ApiSchemaFormatVersion" varchar(64) NOT NULL,
    "EffectiveSchemaHash" varchar(64) NOT NULL,
    "ResourceKeyCount" smallint NOT NULL,
    "ResourceKeySeedHash" bytea NOT NULL,
    "AppliedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_EffectiveSchema" PRIMARY KEY ("EffectiveSchemaSingletonId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_EffectiveSchema_Singleton'
        AND conrelid = to_regclass('"dms"."EffectiveSchema"')
    )
    THEN
        ALTER TABLE "dms"."EffectiveSchema"
        ADD CONSTRAINT "CK_EffectiveSchema_Singleton" CHECK ("EffectiveSchemaSingletonId" = 1);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_EffectiveSchema_ApiSchemaFormatVersion_NotBlank'
        AND conrelid = to_regclass('"dms"."EffectiveSchema"')
    )
    THEN
        ALTER TABLE "dms"."EffectiveSchema"
        ADD CONSTRAINT "CK_EffectiveSchema_ApiSchemaFormatVersion_NotBlank" CHECK (btrim("ApiSchemaFormatVersion") <> '');
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_EffectiveSchema_ResourceKeySeedHash_Length'
        AND conrelid = to_regclass('"dms"."EffectiveSchema"')
    )
    THEN
        ALTER TABLE "dms"."EffectiveSchema"
        ADD CONSTRAINT "CK_EffectiveSchema_ResourceKeySeedHash_Length" CHECK (octet_length("ResourceKeySeedHash") = 32);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'UX_EffectiveSchema_EffectiveSchemaHash'
        AND conrelid = to_regclass('"dms"."EffectiveSchema"')
    )
    THEN
        ALTER TABLE "dms"."EffectiveSchema"
        ADD CONSTRAINT "UX_EffectiveSchema_EffectiveSchemaHash" UNIQUE ("EffectiveSchemaHash");
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."RepresentationRestampOperation"
(
    "OperationId" uuid NOT NULL,
    "ContractVersion" integer NOT NULL,
    "TenantKey" varchar(256) NOT NULL,
    "DataStoreId" bigint NOT NULL,
    "PhysicalSourceFingerprint" varchar(71) NOT NULL,
    "ScopeJson" jsonb NOT NULL,
    "Reason" varchar(1024) NOT NULL,
    "Mode" varchar(8) NOT NULL,
    "PreRestampBoundary" bigint NOT NULL,
    "PreviewDocumentCount" bigint NOT NULL,
    "CommittedDocumentCount" bigint NOT NULL,
    "State" varchar(10) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_RepresentationRestampOperation" PRIMARY KEY ("OperationId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_RepresentationRestampOperation_ContractVersion'
        AND conrelid = to_regclass('"dms"."RepresentationRestampOperation"')
    )
    THEN
        ALTER TABLE "dms"."RepresentationRestampOperation"
        ADD CONSTRAINT "CK_RepresentationRestampOperation_ContractVersion" CHECK ("ContractVersion" = 1);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_RepresentationRestampOperation_Mode'
        AND conrelid = to_regclass('"dms"."RepresentationRestampOperation"')
    )
    THEN
        ALTER TABLE "dms"."RepresentationRestampOperation"
        ADD CONSTRAINT "CK_RepresentationRestampOperation_Mode" CHECK ("Mode" IN ('Tracking', 'Disabled'));
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_RepresentationRestampOperation_State'
        AND conrelid = to_regclass('"dms"."RepresentationRestampOperation"')
    )
    THEN
        ALTER TABLE "dms"."RepresentationRestampOperation"
        ADD CONSTRAINT "CK_RepresentationRestampOperation_State" CHECK ("State" IN ('Draft', 'Incomplete', 'Completed'));
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_RepresentationRestampOperation_NonNegativeCounts'
        AND conrelid = to_regclass('"dms"."RepresentationRestampOperation"')
    )
    THEN
        ALTER TABLE "dms"."RepresentationRestampOperation"
        ADD CONSTRAINT "CK_RepresentationRestampOperation_NonNegativeCounts" CHECK ("PreRestampBoundary" >= 0 AND "PreviewDocumentCount" >= 0 AND "CommittedDocumentCount" >= 0);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'CK_RepresentationRestampOperation_CommittedCount'
        AND conrelid = to_regclass('"dms"."RepresentationRestampOperation"')
    )
    THEN
        ALTER TABLE "dms"."RepresentationRestampOperation"
        ADD CONSTRAINT "CK_RepresentationRestampOperation_CommittedCount" CHECK ("CommittedDocumentCount" <= "PreviewDocumentCount");
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."ResourceKey"
(
    "ResourceKeyId" smallint NOT NULL,
    "ProjectName" varchar(256) NOT NULL,
    "ResourceName" varchar(256) NOT NULL,
    "ResourceVersion" varchar(32) NOT NULL,
    CONSTRAINT "PK_ResourceKey" PRIMARY KEY ("ResourceKeyId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'UX_ResourceKey_ProjectName_ResourceName'
        AND conrelid = to_regclass('"dms"."ResourceKey"')
    )
    THEN
        ALTER TABLE "dms"."ResourceKey"
        ADD CONSTRAINT "UX_ResourceKey_ProjectName_ResourceName" UNIQUE ("ProjectName", "ResourceName");
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS "dms"."SchemaComponent"
(
    "EffectiveSchemaHash" varchar(64) NOT NULL,
    "ProjectEndpointName" varchar(128) NOT NULL,
    "ProjectName" varchar(256) NOT NULL,
    "ProjectVersion" varchar(32) NOT NULL,
    "IsExtensionProject" boolean NOT NULL,
    CONSTRAINT "PK_SchemaComponent" PRIMARY KEY ("EffectiveSchemaHash", "ProjectEndpointName")
);

-- ==========================================================
-- Phase 6: Foreign Keys
-- ==========================================================

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_Descriptor_DocumentResourceKey'
        AND conrelid = to_regclass('"dms"."Descriptor"')
    )
    THEN
        ALTER TABLE "dms"."Descriptor"
        ADD CONSTRAINT "FK_Descriptor_DocumentResourceKey"
        FOREIGN KEY ("DocumentId", "ResourceKeyId")
        REFERENCES "dms"."Document" ("DocumentId", "ResourceKeyId")
        ON DELETE RESTRICT
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_Document_ResourceKey'
        AND conrelid = to_regclass('"dms"."Document"')
    )
    THEN
        ALTER TABLE "dms"."Document"
        ADD CONSTRAINT "FK_Document_ResourceKey"
        FOREIGN KEY ("ResourceKeyId")
        REFERENCES "dms"."ResourceKey" ("ResourceKeyId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_DocumentCache_Document'
        AND conrelid = to_regclass('"dms"."DocumentCache"')
    )
    THEN
        ALTER TABLE "dms"."DocumentCache"
        ADD CONSTRAINT "FK_DocumentCache_Document"
        FOREIGN KEY ("DocumentId")
        REFERENCES "dms"."Document" ("DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_DocumentProjectionWork_Document'
        AND conrelid = to_regclass('"dms"."DocumentProjectionWork"')
    )
    THEN
        ALTER TABLE "dms"."DocumentProjectionWork"
        ADD CONSTRAINT "FK_DocumentProjectionWork_Document"
        FOREIGN KEY ("DocumentId")
        REFERENCES "dms"."Document" ("DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_SchemaComponent_EffectiveSchemaHash'
        AND conrelid = to_regclass('"dms"."SchemaComponent"')
    )
    THEN
        ALTER TABLE "dms"."SchemaComponent"
        ADD CONSTRAINT "FK_SchemaComponent_EffectiveSchemaHash"
        FOREIGN KEY ("EffectiveSchemaHash")
        REFERENCES "dms"."EffectiveSchema" ("EffectiveSchemaHash")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

-- ==========================================================
-- Phase 7: Indexes
-- ==========================================================

CREATE INDEX IF NOT EXISTS "IX_Descriptor_ResourceKeyId_DocumentId" ON "dms"."Descriptor" ("ResourceKeyId", "DocumentId");

CREATE UNIQUE INDEX IF NOT EXISTS "UX_Descriptor_UriLowered_ResourceKeyId" ON "dms"."Descriptor" (lower(("Namespace" || '#' || "CodeValue") COLLATE "pg_c_utf8"), "ResourceKeyId");

CREATE INDEX IF NOT EXISTS "IX_Document_CreatedByOwnershipTokenId" ON "dms"."Document" ("CreatedByOwnershipTokenId") WHERE "CreatedByOwnershipTokenId" IS NOT NULL;

CREATE INDEX IF NOT EXISTS "IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId" ON "dms"."DocumentProjectionWork" ("FirstEnqueuedAt", "DocumentId");

-- ==========================================================
-- Phase 8: Triggers
-- ==========================================================

CREATE OR REPLACE FUNCTION "dms"."TF_Descriptor_Stamp_Document"()
RETURNS TRIGGER AS $func$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NOT (OLD."Namespace" IS DISTINCT FROM NEW."Namespace" OR OLD."CodeValue" IS DISTINCT FROM NEW."CodeValue" OR OLD."ShortDescription" IS DISTINCT FROM NEW."ShortDescription" OR OLD."Description" IS DISTINCT FROM NEW."Description" OR OLD."EffectiveBeginDate" IS DISTINCT FROM NEW."EffectiveBeginDate" OR OLD."EffectiveEndDate" IS DISTINCT FROM NEW."EffectiveEndDate") THEN
            RETURN NEW;
        END IF;
    END IF;
    IF TG_OP = 'INSERT' THEN
        WITH stamped AS (
            SELECT "DocumentId", "ContentVersion"
            FROM "dms"."Document"
            WHERE "DocumentId" = NEW."DocumentId"
        )
        UPDATE "dms"."Descriptor" r
        SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now(), "ContentCreatedAt" = now()
        FROM stamped
        WHERE r."DocumentId" = stamped."DocumentId";
    ELSIF TG_OP = 'UPDATE' THEN
        WITH stamped AS (
            UPDATE "dms"."Document"
            SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
            WHERE "DocumentId" = NEW."DocumentId"
            RETURNING "DocumentId", "ContentVersion"
        )
        UPDATE "dms"."Descriptor" r
        SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
        FROM stamped
        WHERE r."DocumentId" = stamped."DocumentId";
    ELSIF TG_OP = 'DELETE' THEN
        UPDATE "dms"."Document"
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE "DocumentId" = OLD."DocumentId";
        INSERT INTO "tracked_changes_edfi"."Descriptor" (
            "ResourceKeyId",
            "OldNamespace",
            "OldCodeValue",
            "Id",
            "ChangeVersion",
            "DocumentId"
        )
        SELECT
            OLD."ResourceKeyId",
            OLD."Namespace",
            OLD."CodeValue",
            doc."DocumentUuid",
            doc."ContentVersion",
            OLD."DocumentId"
        FROM "dms"."Document" doc
        WHERE doc."DocumentId" = OLD."DocumentId";
        RETURN OLD;
    END IF;
    RETURN NEW;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_Descriptor_Stamp_Document" ON "dms"."Descriptor";
CREATE TRIGGER "TR_Descriptor_Stamp_Document"
    AFTER INSERT OR UPDATE OR DELETE ON "dms"."Descriptor"
    FOR EACH ROW
    EXECUTE FUNCTION "dms"."TF_Descriptor_Stamp_Document"();

DO $$
DECLARE
    _owner_role oid := pg_catalog.to_regrole('edfi_dms_enqueue_owner');
    _session_role oid;
BEGIN
    SELECT oid INTO _session_role
    FROM pg_catalog.pg_roles
    WHERE rolname = SESSION_USER;

    IF _owner_role IS NOT NULL AND EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.roleid = _owner_role
        AND membership.member = _session_role
        AND NOT membership.admin_option
        AND NOT membership.inherit_option
        AND membership.set_option
    ) THEN
        EXECUTE 'GRANT USAGE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner"';
        EXECUTE 'GRANT CREATE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner"';
        EXECUTE 'SET ROLE "edfi_dms_enqueue_owner"';
    END IF;
END $$;

CREATE OR REPLACE FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"()
RETURNS TRIGGER
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $func$
DECLARE
    _lifecycle_state text;
    _enqueued_at timestamp with time zone;
BEGIN
    SELECT "ProjectionLifecycleState" INTO _lifecycle_state
    FROM "dms"."DocumentCacheState"
    WHERE "StateId" = 1;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'dms.DocumentCacheState singleton row is missing or unreadable for projection enqueue.';
    END IF;

    IF _lifecycle_state NOT IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking') THEN
        RAISE EXCEPTION 'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value % for projection enqueue.', _lifecycle_state;
    END IF;

    IF _lifecycle_state = 'Disabled' THEN
        RETURN NULL;
    END IF;

    _enqueued_at := statement_timestamp();

    INSERT INTO "dms"."DocumentProjectionWork" AS work (
        "DocumentId",
        "RequiredContentVersion",
        "FirstEnqueuedAt",
        "LastEnqueuedAt"
    )
    SELECT "DocumentId", "ContentVersion", _enqueued_at, _enqueued_at
    FROM new_rows
    ON CONFLICT ("DocumentId") DO UPDATE
    SET "RequiredContentVersion" = EXCLUDED."RequiredContentVersion",
        "LastEnqueuedAt" = EXCLUDED."LastEnqueuedAt"
    WHERE work."RequiredContentVersion" < EXCLUDED."RequiredContentVersion";

    RETURN NULL;
END;
$func$;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM PUBLIC;

CREATE OR REPLACE FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"()
RETURNS TRIGGER
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $func$
DECLARE
    _lifecycle_state text;
    _enqueued_at timestamp with time zone;
BEGIN
    SELECT "ProjectionLifecycleState" INTO _lifecycle_state
    FROM "dms"."DocumentCacheState"
    WHERE "StateId" = 1;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'dms.DocumentCacheState singleton row is missing or unreadable for projection enqueue.';
    END IF;

    IF _lifecycle_state NOT IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking') THEN
        RAISE EXCEPTION 'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value % for projection enqueue.', _lifecycle_state;
    END IF;

    IF _lifecycle_state = 'Disabled' THEN
        RETURN NULL;
    END IF;

    _enqueued_at := statement_timestamp();

    INSERT INTO "dms"."DocumentProjectionWork" AS work (
        "DocumentId",
        "RequiredContentVersion",
        "FirstEnqueuedAt",
        "LastEnqueuedAt"
    )
    SELECT n."DocumentId", n."ContentVersion", _enqueued_at, _enqueued_at
    FROM new_rows n
    INNER JOIN old_rows o ON o."DocumentId" = n."DocumentId"
    WHERE n."ContentVersion" <> o."ContentVersion"
    ON CONFLICT ("DocumentId") DO UPDATE
    SET "RequiredContentVersion" = EXCLUDED."RequiredContentVersion",
        "LastEnqueuedAt" = EXCLUDED."LastEnqueuedAt"
    WHERE work."RequiredContentVersion" < EXCLUDED."RequiredContentVersion";

    RETURN NULL;
END;
$func$;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM PUBLIC;

GRANT EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() TO SESSION_USER;
GRANT EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() TO SESSION_USER;
RESET ROLE;

DO $$
BEGIN
    IF pg_catalog.to_regrole('edfi_dms_enqueue_owner') IS NOT NULL THEN
        EXECUTE 'REVOKE CREATE ON SCHEMA "dms" FROM "edfi_dms_enqueue_owner"';
    END IF;
END $$;

DROP TRIGGER IF EXISTS "TR_Document_EnqueueProjectionInsert" ON "dms"."Document";
CREATE TRIGGER "TR_Document_EnqueueProjectionInsert"
    AFTER INSERT ON "dms"."Document"
    REFERENCING NEW TABLE AS new_rows
    FOR EACH STATEMENT
    EXECUTE FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"();

DROP TRIGGER IF EXISTS "TR_Document_EnqueueProjectionUpdate" ON "dms"."Document";
CREATE TRIGGER "TR_Document_EnqueueProjectionUpdate"
    AFTER UPDATE ON "dms"."Document"
    REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
    FOR EACH STATEMENT
    EXECUTE FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"();

CREATE OR REPLACE FUNCTION "dms"."TF_DocumentCache_ValidateDocumentUuid"()
RETURNS TRIGGER AS $func$
DECLARE
    _canonical_document_uuid uuid;
BEGIN
    SELECT "DocumentUuid" INTO _canonical_document_uuid
    FROM "dms"."Document"
    WHERE "DocumentId" = NEW."DocumentId";

    IF _canonical_document_uuid IS NOT NULL AND NEW."DocumentUuid" <> _canonical_document_uuid THEN
        RAISE EXCEPTION 'dms.DocumentCache.DocumentUuid diverges from the owning dms.Document row for DocumentId %', NEW."DocumentId";
    END IF;

    RETURN NEW;
END;
$func$ LANGUAGE plpgsql SECURITY INVOKER;

DROP TRIGGER IF EXISTS "TR_DocumentCache_ValidateDocumentUuid" ON "dms"."DocumentCache";
CREATE TRIGGER "TR_DocumentCache_ValidateDocumentUuid"
    BEFORE INSERT OR UPDATE ON "dms"."DocumentCache"
    FOR EACH ROW
    EXECUTE FUNCTION "dms"."TF_DocumentCache_ValidateDocumentUuid"();

-- ==========================================================
-- Phase 9: Security and Grants
-- ==========================================================

DO $$
DECLARE
    _owner_role oid := pg_catalog.to_regrole('edfi_dms_enqueue_owner');
    _session_role oid;
    _session_is_superuser boolean;
    _session_can_create_role boolean;
    _created_owner_role boolean := false;
BEGIN
    SELECT oid, rolsuper, rolcreaterole
    INTO _session_role, _session_is_superuser, _session_can_create_role
    FROM pg_catalog.pg_roles
    WHERE rolname = SESSION_USER;

    IF _owner_role IS NULL THEN
        IF NOT COALESCE(_session_is_superuser OR _session_can_create_role, false) THEN
            RAISE EXCEPTION 'PostgreSQL provisioning principal must be SUPERUSER or CREATEROLE to create edfi_dms_enqueue_owner before provisioning.';
        END IF;
        BEGIN
            CREATE ROLE "edfi_dms_enqueue_owner" WITH NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            _owner_role := pg_catalog.to_regrole('edfi_dms_enqueue_owner');
            _created_owner_role := true;
        EXCEPTION
            WHEN duplicate_object OR unique_violation THEN
                _owner_role := pg_catalog.to_regrole('edfi_dms_enqueue_owner');
                _created_owner_role := true;
        END;
    END IF;

    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles owner_role WHERE owner_role.oid = _owner_role
    AND (owner_role.rolcanlogin OR owner_role.rolinherit OR owner_role.rolsuper OR owner_role.rolcreatedb OR owner_role.rolcreaterole OR owner_role.rolreplication OR owner_role.rolbypassrls)) THEN
        RAISE EXCEPTION 'PostgreSQL role edfi_dms_enqueue_owner exists but is not locked down as NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS. Drop or repair the role before provisioning.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.member = _owner_role
        AND (membership.admin_option OR membership.inherit_option OR membership.set_option)
    ) THEN
        RAISE EXCEPTION 'PostgreSQL role edfi_dms_enqueue_owner must not hold outgoing privilege-bearing memberships.';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.roleid = _owner_role
        AND membership.member = _session_role
        AND NOT (membership.admin_option AND NOT membership.inherit_option AND NOT membership.set_option AND COALESCE(_session_can_create_role, false))
        AND (membership.admin_option OR membership.inherit_option OR NOT membership.set_option)
    ) THEN
        RAISE EXCEPTION 'PostgreSQL provisioning principal has an unsafe direct membership in edfi_dms_enqueue_owner; required options are SET TRUE, INHERIT FALSE, ADMIN FALSE.';
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM pg_catalog.pg_auth_members membership
        WHERE membership.roleid = _owner_role
        AND membership.member = _session_role
        AND NOT membership.admin_option
        AND NOT membership.inherit_option
        AND membership.set_option
    ) THEN
        IF NOT COALESCE(_session_is_superuser OR (_created_owner_role AND _session_can_create_role), false) THEN
            RAISE EXCEPTION 'PostgreSQL provisioning principal must have direct SET TRUE, INHERIT FALSE, ADMIN FALSE membership in existing edfi_dms_enqueue_owner before provisioning.';
        END IF;
        GRANT "edfi_dms_enqueue_owner" TO SESSION_USER WITH SET TRUE, INHERIT FALSE, ADMIN FALSE;
    END IF;
END $$;

DO $$
DECLARE
    _owner_role oid := pg_catalog.to_regrole('edfi_dms_enqueue_owner');
BEGIN
    IF _owner_role IS NOT NULL AND EXISTS (
        SELECT 1
        FROM pg_catalog.pg_proc p
        INNER JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname = 'dms'
        AND p.proname IN ('TF_Document_EnqueueProjectionInsert', 'TF_Document_EnqueueProjectionUpdate')
        AND p.proowner <> _owner_role
    ) THEN
        EXECUTE 'GRANT CREATE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner"';
        BEGIN
            EXECUTE 'ALTER FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() OWNER TO "edfi_dms_enqueue_owner"';
            EXECUTE 'ALTER FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() OWNER TO "edfi_dms_enqueue_owner"';
        EXCEPTION WHEN OTHERS THEN
            EXECUTE 'REVOKE CREATE ON SCHEMA "dms" FROM "edfi_dms_enqueue_owner"';
            RAISE;
        END;
        EXECUTE 'REVOKE CREATE ON SCHEMA "dms" FROM "edfi_dms_enqueue_owner"';
    END IF;
END $$;

GRANT USAGE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner";
SET ROLE "edfi_dms_enqueue_owner";
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM SESSION_USER;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM SESSION_USER;
RESET ROLE;
REVOKE INSERT, UPDATE, DELETE ON TABLE "dms"."DocumentProjectionWork" FROM PUBLIC;

GRANT SELECT ON TABLE "dms"."DocumentCacheState" TO "edfi_dms_enqueue_owner";
GRANT SELECT, INSERT, UPDATE ON TABLE "dms"."DocumentProjectionWork" TO "edfi_dms_enqueue_owner";

CREATE SCHEMA IF NOT EXISTS "edfi";
CREATE SCHEMA IF NOT EXISTS "sample";
CREATE SCHEMA IF NOT EXISTS "tracked_changes_edfi";

CREATE TABLE IF NOT EXISTS "edfi"."ProfileRootOnlyMergeItem"
(
    "DocumentId" bigint NOT NULL,
    "ContentCreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentLastModifiedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentVersion" bigint NOT NULL DEFAULT 0,
    "PrimarySchoolTypeDescriptor_DescriptorId_Present" boolean NULL,
    "PrimarySchoolTypeDescriptor_Unified_DescriptorId" integer NULL,
    "SecondarySchoolTypeDescriptor_DescriptorId_Present" boolean NULL,
    "StudentReference_DocumentId" bigint NULL,
    "StudentReference_StudentUniqueId" varchar(32) NULL,
    "StudentReference_SchoolTypeDescriptor_DescriptorId" integer NULL,
    "PrimarySchoolTypeDescriptor_DescriptorId" integer GENERATED ALWAYS AS (CASE WHEN "PrimarySchoolTypeDescriptor_DescriptorId_Present" IS NULL THEN NULL ELSE "PrimarySchoolTypeDescriptor_Unified_DescriptorId" END) STORED,
    "SecondarySchoolTypeDescriptor_DescriptorId" integer GENERATED ALWAYS AS (CASE WHEN "SecondarySchoolTypeDescriptor_DescriptorId_Present" IS NULL THEN NULL ELSE "PrimarySchoolTypeDescriptor_Unified_DescriptorId" END) STORED,
    "DisplayName" varchar(100) NULL,
    "ProfileRootOnlyMergeItemId" integer NOT NULL,
    "ProfileScopeClearableText" varchar(100) NULL,
    "ProfileScopePreservedText" varchar(100) NULL,
    CONSTRAINT "PK_ProfileRootOnlyMergeItem" PRIMARY KEY ("DocumentId"),
    CONSTRAINT "UX_ProfileRootOnlyMergeItem_NK" UNIQUE ("ProfileRootOnlyMergeItemId"),
    CONSTRAINT "CK_ProfileRootOnlyMergeItem_StudentReference_AllNone" CHECK (("StudentReference_DocumentId" IS NULL AND "StudentReference_StudentUniqueId" IS NULL AND "StudentReference_SchoolTypeDescriptor_DescriptorId" IS NULL) OR ("StudentReference_DocumentId" IS NOT NULL AND "StudentReference_StudentUniqueId" IS NOT NULL AND "StudentReference_SchoolTypeDescriptor_DescriptorId" IS NOT NULL)),
    CONSTRAINT "CK_ProfileRootOnlyMergeItem_PrimarySchoolTypeDescrip_61d9cbded7" CHECK ("PrimarySchoolTypeDescriptor_DescriptorId_Present" IS NULL OR "PrimarySchoolTypeDescriptor_DescriptorId_Present" = true),
    CONSTRAINT "CK_ProfileRootOnlyMergeItem_SecondarySchoolTypeDescr_f2dede0083" CHECK ("SecondarySchoolTypeDescriptor_DescriptorId_Present" IS NULL OR "SecondarySchoolTypeDescriptor_DescriptorId_Present" = true)
);

CREATE TABLE IF NOT EXISTS "sample"."ProfileRootOnlyMergeItemExtension"
(
    "DocumentId" bigint NOT NULL,
    "SchoolTypeDescriptor_DescriptorId" integer NULL,
    CONSTRAINT "PK_ProfileRootOnlyMergeItemExtension" PRIMARY KEY ("DocumentId")
);

CREATE TABLE IF NOT EXISTS "edfi"."ProfileRootOnlyMergeItemItem"
(
    "CollectionItemId" bigint NOT NULL DEFAULT nextval('"dms"."CollectionItemIdSequence"'),
    "Ordinal" integer NOT NULL,
    "ProfileRootOnlyMergeItem_DocumentId" bigint NOT NULL,
    "SchoolTypeDescriptor_DescriptorId" integer NULL,
    CONSTRAINT "PK_ProfileRootOnlyMergeItemItem" PRIMARY KEY ("CollectionItemId"),
    CONSTRAINT "UX_ProfileRootOnlyMergeItemItem_CollectionItemId_Pro_ed8e42eafe" UNIQUE ("CollectionItemId", "ProfileRootOnlyMergeItem_DocumentId"),
    CONSTRAINT "UX_ProfileRootOnlyMergeItemItem_Ordinal_ProfileRootO_f688fc1da5" UNIQUE ("ProfileRootOnlyMergeItem_DocumentId", "Ordinal")
);

CREATE TABLE IF NOT EXISTS "edfi"."ProfileRootOnlyMergeItemItemNested"
(
    "CollectionItemId" bigint NOT NULL DEFAULT nextval('"dms"."CollectionItemIdSequence"'),
    "Ordinal" integer NOT NULL,
    "ParentCollectionItemId" bigint NOT NULL,
    "ProfileRootOnlyMergeItem_DocumentId" bigint NOT NULL,
    "SchoolTypeDescriptor_DescriptorId" integer NULL,
    CONSTRAINT "PK_ProfileRootOnlyMergeItemItemNested" PRIMARY KEY ("CollectionItemId"),
    CONSTRAINT "UX_ProfileRootOnlyMergeItemItemNested_Ordinal_Parent_7098075e30" UNIQUE ("ParentCollectionItemId", "Ordinal")
);

CREATE TABLE IF NOT EXISTS "edfi"."Student"
(
    "DocumentId" bigint NOT NULL,
    "ContentCreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentLastModifiedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentVersion" bigint NOT NULL DEFAULT 0,
    "SchoolTypeDescriptor_DescriptorId" integer NOT NULL,
    "FirstName" varchar(75) NOT NULL,
    "StudentUniqueId" varchar(32) NOT NULL,
    CONSTRAINT "PK_Student" PRIMARY KEY ("DocumentId"),
    CONSTRAINT "UX_Student_NK" UNIQUE ("StudentUniqueId", "SchoolTypeDescriptor_DescriptorId"),
    CONSTRAINT "UX_Student_RefKey" UNIQUE ("StudentUniqueId", "SchoolTypeDescriptor_DescriptorId", "DocumentId")
);

CREATE TABLE IF NOT EXISTS "tracked_changes_edfi"."Descriptor"
(
    "OldNamespace" varchar(255) NOT NULL,
    "NewNamespace" varchar(255) NULL,
    "OldCodeValue" varchar(50) NOT NULL,
    "NewCodeValue" varchar(50) NULL,
    "ResourceKeyId" smallint NOT NULL,
    "Id" uuid NOT NULL,
    "ChangeVersion" bigint NOT NULL,
    "DocumentId" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_tracked_changes_edfi_Descriptor" PRIMARY KEY ("ChangeVersion")
);

CREATE TABLE IF NOT EXISTS "tracked_changes_edfi"."ProfileRootOnlyMergeItem"
(
    "OldProfileRootOnlyMergeItemId" integer NOT NULL,
    "NewProfileRootOnlyMergeItemId" integer NULL,
    "Id" uuid NOT NULL,
    "ChangeVersion" bigint NOT NULL,
    "DocumentId" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_tracked_changes_edfi_ProfileRootOnlyMergeItem" PRIMARY KEY ("ChangeVersion")
);

CREATE TABLE IF NOT EXISTS "tracked_changes_edfi"."Student"
(
    "OldStudentUniqueId" varchar(32) NOT NULL,
    "NewStudentUniqueId" varchar(32) NULL,
    "OldSchoolTypeDescriptor_Namespace" varchar(255) NOT NULL,
    "NewSchoolTypeDescriptor_Namespace" varchar(255) NULL,
    "OldSchoolTypeDescriptor_CodeValue" varchar(50) NOT NULL,
    "NewSchoolTypeDescriptor_CodeValue" varchar(50) NULL,
    "Id" uuid NOT NULL,
    "ChangeVersion" bigint NOT NULL,
    "DocumentId" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_tracked_changes_edfi_Student" PRIMARY KEY ("ChangeVersion")
);

CREATE TABLE IF NOT EXISTS "edfi"."DescriptorSubjectIdentity"
(
    "DocumentId" bigint NOT NULL,
    "SchoolTypeDescriptor_DescriptorId" integer NOT NULL,
    "ResourceKeyId" smallint NOT NULL,
    "Discriminator" varchar(256) NOT NULL,
    CONSTRAINT "PK_DescriptorSubjectIdentity" PRIMARY KEY ("DocumentId"),
    CONSTRAINT "UX_DescriptorSubjectIdentity_NK" UNIQUE ("SchoolTypeDescriptor_DescriptorId"),
    CONSTRAINT "UX_DescriptorSubjectIdentity_RefKey" UNIQUE ("SchoolTypeDescriptor_DescriptorId", "DocumentId")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItem_Document'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItem"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItem"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItem_Document"
        FOREIGN KEY ("DocumentId")
        REFERENCES "dms"."Document" ("DocumentId")
        ON DELETE RESTRICT
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItem_PrimarySchoolTypeDescriptor_Unified'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItem"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItem"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItem_PrimarySchoolTypeDescriptor_Unified"
        FOREIGN KEY ("PrimarySchoolTypeDescriptor_Unified_DescriptorId")
        REFERENCES "dms"."Descriptor" ("DescriptorId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItem_StudentReference_RefKey'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItem"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItem"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItem_StudentReference_RefKey"
        FOREIGN KEY ("StudentReference_StudentUniqueId", "StudentReference_SchoolTypeDescriptor_DescriptorId", "StudentReference_DocumentId")
        REFERENCES "edfi"."Student" ("StudentUniqueId", "SchoolTypeDescriptor_DescriptorId", "DocumentId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItem_StudentReference_SchoolT_fd546cd0dc'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItem"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItem"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItem_StudentReference_SchoolT_fd546cd0dc"
        FOREIGN KEY ("StudentReference_SchoolTypeDescriptor_DescriptorId")
        REFERENCES "dms"."Descriptor" ("DescriptorId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItemExtension_ProfileRootOnlyMergeItem'
        AND conrelid = to_regclass('"sample"."ProfileRootOnlyMergeItemExtension"')
    )
    THEN
        ALTER TABLE "sample"."ProfileRootOnlyMergeItemExtension"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItemExtension_ProfileRootOnlyMergeItem"
        FOREIGN KEY ("DocumentId")
        REFERENCES "edfi"."ProfileRootOnlyMergeItem" ("DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItemExtension_SchoolTypeDescriptor'
        AND conrelid = to_regclass('"sample"."ProfileRootOnlyMergeItemExtension"')
    )
    THEN
        ALTER TABLE "sample"."ProfileRootOnlyMergeItemExtension"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItemExtension_SchoolTypeDescriptor"
        FOREIGN KEY ("SchoolTypeDescriptor_DescriptorId")
        REFERENCES "dms"."Descriptor" ("DescriptorId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItemItem_ProfileRootOnlyMergeItem'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItemItem"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItemItem"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItemItem_ProfileRootOnlyMergeItem"
        FOREIGN KEY ("ProfileRootOnlyMergeItem_DocumentId")
        REFERENCES "edfi"."ProfileRootOnlyMergeItem" ("DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItemItem_SchoolTypeDescriptor'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItemItem"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItemItem"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItemItem_SchoolTypeDescriptor"
        FOREIGN KEY ("SchoolTypeDescriptor_DescriptorId")
        REFERENCES "dms"."Descriptor" ("DescriptorId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItemItemNested_ProfileRootOnl_42ad3d9b6d'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItemItemNested"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItemItemNested"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItemItemNested_ProfileRootOnl_42ad3d9b6d"
        FOREIGN KEY ("ParentCollectionItemId", "ProfileRootOnlyMergeItem_DocumentId")
        REFERENCES "edfi"."ProfileRootOnlyMergeItemItem" ("CollectionItemId", "ProfileRootOnlyMergeItem_DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ProfileRootOnlyMergeItemItemNested_SchoolTypeDescriptor'
        AND conrelid = to_regclass('"edfi"."ProfileRootOnlyMergeItemItemNested"')
    )
    THEN
        ALTER TABLE "edfi"."ProfileRootOnlyMergeItemItemNested"
        ADD CONSTRAINT "FK_ProfileRootOnlyMergeItemItemNested_SchoolTypeDescriptor"
        FOREIGN KEY ("SchoolTypeDescriptor_DescriptorId")
        REFERENCES "dms"."Descriptor" ("DescriptorId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_Student_Document'
        AND conrelid = to_regclass('"edfi"."Student"')
    )
    THEN
        ALTER TABLE "edfi"."Student"
        ADD CONSTRAINT "FK_Student_Document"
        FOREIGN KEY ("DocumentId")
        REFERENCES "dms"."Document" ("DocumentId")
        ON DELETE RESTRICT
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_Student_SchoolTypeDescriptor'
        AND conrelid = to_regclass('"edfi"."Student"')
    )
    THEN
        ALTER TABLE "edfi"."Student"
        ADD CONSTRAINT "FK_Student_SchoolTypeDescriptor"
        FOREIGN KEY ("SchoolTypeDescriptor_DescriptorId")
        REFERENCES "dms"."Descriptor" ("DescriptorId")
        ON DELETE NO ACTION
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_DescriptorSubjectIdentity_DocumentResourceKey'
        AND conrelid = to_regclass('"edfi"."DescriptorSubjectIdentity"')
    )
    THEN
        ALTER TABLE "edfi"."DescriptorSubjectIdentity"
        ADD CONSTRAINT "FK_DescriptorSubjectIdentity_DocumentResourceKey"
        FOREIGN KEY ("DocumentId", "ResourceKeyId")
        REFERENCES "dms"."Document" ("DocumentId", "ResourceKeyId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS "IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId" ON "dms"."Descriptor" ("ResourceKeyId", "ContentVersion", "DocumentId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItem_ContentVersion" ON "edfi"."ProfileRootOnlyMergeItem" ("ContentVersion");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItem_PrimarySchoolTypeDescrip_5313ae7036" ON "edfi"."ProfileRootOnlyMergeItem" ("PrimarySchoolTypeDescriptor_Unified_DescriptorId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItem_StudentReference_SchoolT_9701859e0c" ON "edfi"."ProfileRootOnlyMergeItem" ("StudentReference_SchoolTypeDescriptor_DescriptorId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItem_StudentReference_Student_0fbea7a431" ON "edfi"."ProfileRootOnlyMergeItem" ("StudentReference_StudentUniqueId", "StudentReference_SchoolTypeDescriptor_DescriptorId", "StudentReference_DocumentId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItemItem_SchoolTypeDescriptor_d3e7083bde" ON "edfi"."ProfileRootOnlyMergeItemItem" ("SchoolTypeDescriptor_DescriptorId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItemItemNested_ProfileRootOnl_7672574a55" ON "edfi"."ProfileRootOnlyMergeItemItemNested" ("ProfileRootOnlyMergeItem_DocumentId", "ParentCollectionItemId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItemItemNested_SchoolTypeDesc_7050297615" ON "edfi"."ProfileRootOnlyMergeItemItemNested" ("SchoolTypeDescriptor_DescriptorId");

CREATE INDEX IF NOT EXISTS "IX_Student_ContentVersion" ON "edfi"."Student" ("ContentVersion");

CREATE INDEX IF NOT EXISTS "IX_Student_SchoolTypeDescriptor_DescriptorId" ON "edfi"."Student" ("SchoolTypeDescriptor_DescriptorId");

CREATE INDEX IF NOT EXISTS "IX_ProfileRootOnlyMergeItemExtension_SchoolTypeDescr_2ca519f395" ON "sample"."ProfileRootOnlyMergeItemExtension" ("SchoolTypeDescriptor_DescriptorId");

CREATE INDEX IF NOT EXISTS "IX_Descriptor_ResourceKeyId_ChangeVersion" ON "tracked_changes_edfi"."Descriptor" ("ResourceKeyId", "ChangeVersion");

CREATE OR REPLACE VIEW "edfi"."DescriptorSubject_View" AS
SELECT "DocumentId" AS "DocumentId", "SchoolTypeDescriptor_DescriptorId" AS "SchoolTypeDescriptor_DescriptorId", 4::smallint AS "ResourceKeyId", 'Ed-Fi:Student'::varchar(256) AS "Discriminator"
FROM "edfi"."Student"
;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItem_Stamp"()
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
        INSERT INTO "tracked_changes_edfi"."ProfileRootOnlyMergeItem" (
            "OldProfileRootOnlyMergeItemId",
            "Id",
            "ChangeVersion",
            "DocumentId"
        )
        SELECT
            OLD."ProfileRootOnlyMergeItemId",
            doc."DocumentUuid",
            doc."ContentVersion",
            OLD."DocumentId"
        FROM "dms"."Document" doc
        WHERE doc."DocumentId" = OLD."DocumentId";
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND NOT (OLD."DocumentId" IS DISTINCT FROM NEW."DocumentId" OR OLD."PrimarySchoolTypeDescriptor_DescriptorId_Present" IS DISTINCT FROM NEW."PrimarySchoolTypeDescriptor_DescriptorId_Present" OR OLD."PrimarySchoolTypeDescriptor_Unified_DescriptorId" IS DISTINCT FROM NEW."PrimarySchoolTypeDescriptor_Unified_DescriptorId" OR OLD."SecondarySchoolTypeDescriptor_DescriptorId_Present" IS DISTINCT FROM NEW."SecondarySchoolTypeDescriptor_DescriptorId_Present" OR OLD."StudentReference_DocumentId" IS DISTINCT FROM NEW."StudentReference_DocumentId" OR OLD."StudentReference_StudentUniqueId" IS DISTINCT FROM NEW."StudentReference_StudentUniqueId" OR OLD."StudentReference_SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM NEW."StudentReference_SchoolTypeDescriptor_DescriptorId" OR OLD."DisplayName" IS DISTINCT FROM NEW."DisplayName" OR OLD."ProfileRootOnlyMergeItemId" IS DISTINCT FROM NEW."ProfileRootOnlyMergeItemId" OR OLD."ProfileScopeClearableText" IS DISTINCT FROM NEW."ProfileScopeClearableText" OR OLD."ProfileScopePreservedText" IS DISTINCT FROM NEW."ProfileScopePreservedText") THEN
        RETURN NEW;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
            _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
            _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
        END IF;
        IF _markerDocumentId = NEW."DocumentId"
            AND OLD."DocumentId" = NEW."DocumentId"
            AND NOT (OLD."ProfileRootOnlyMergeItemId" IS DISTINCT FROM NEW."ProfileRootOnlyMergeItemId")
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
        IF NOT EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" existing WHERE existing."DocumentId" = NEW."DocumentId") THEN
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
    IF TG_OP = 'UPDATE' AND (OLD."ProfileRootOnlyMergeItemId" IS DISTINCT FROM NEW."ProfileRootOnlyMergeItemId") THEN
        INSERT INTO "tracked_changes_edfi"."ProfileRootOnlyMergeItem" (
            "OldProfileRootOnlyMergeItemId",
            "NewProfileRootOnlyMergeItemId",
            "Id",
            "ChangeVersion",
            "DocumentId"
        )
        SELECT
            OLD."ProfileRootOnlyMergeItemId",
            NEW."ProfileRootOnlyMergeItemId",
            doc."DocumentUuid",
            _stampedContentVersion,
            NEW."DocumentId"
        FROM "dms"."Document" doc
        WHERE doc."DocumentId" = NEW."DocumentId";
    END IF;
    RETURN NEW;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItem_Stamp" ON "edfi"."ProfileRootOnlyMergeItem";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItem_Stamp"
BEFORE INSERT OR UPDATE OR DELETE ON "edfi"."ProfileRootOnlyMergeItem"
FOR EACH ROW
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItem_Stamp"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItem_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItem_Stamp_upd"()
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
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."CollectionItemId" = n."CollectionItemId"
        WHERE o."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM o."ProfileRootOnlyMergeItem_DocumentId" OR n."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM o."SchoolTypeDescriptor_DescriptorId"
        UNION
        SELECT o."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."CollectionItemId" = o."CollectionItemId"
        WHERE n."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM o."ProfileRootOnlyMergeItem_DocumentId" OR n."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM o."SchoolTypeDescriptor_DescriptorId"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItem_Stamp_del"()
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
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItem_Stamp" ON "edfi"."ProfileRootOnlyMergeItemItem";
DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItem_Stamp_ins" ON "edfi"."ProfileRootOnlyMergeItemItem";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemItem_Stamp_ins"
AFTER INSERT ON "edfi"."ProfileRootOnlyMergeItemItem"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItem_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItem_Stamp_upd" ON "edfi"."ProfileRootOnlyMergeItemItem";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemItem_Stamp_upd"
AFTER UPDATE ON "edfi"."ProfileRootOnlyMergeItemItem"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItem_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItem_Stamp_del" ON "edfi"."ProfileRootOnlyMergeItemItem";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemItem_Stamp_del"
AFTER DELETE ON "edfi"."ProfileRootOnlyMergeItemItem"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItem_Stamp_del"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItemNested_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItemNested_Stamp_upd"()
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
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."CollectionItemId" = n."CollectionItemId"
        WHERE o."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentCollectionItemId" IS DISTINCT FROM o."ParentCollectionItemId" OR n."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM o."ProfileRootOnlyMergeItem_DocumentId" OR n."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM o."SchoolTypeDescriptor_DescriptorId"
        UNION
        SELECT o."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."CollectionItemId" = o."CollectionItemId"
        WHERE n."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentCollectionItemId" IS DISTINCT FROM o."ParentCollectionItemId" OR n."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM o."ProfileRootOnlyMergeItem_DocumentId" OR n."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM o."SchoolTypeDescriptor_DescriptorId"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItemNested_Stamp_del"()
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
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ProfileRootOnlyMergeItem_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."ProfileRootOnlyMergeItem_DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItemNested_Stamp" ON "edfi"."ProfileRootOnlyMergeItemItemNested";
DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItemNested_Stamp_ins" ON "edfi"."ProfileRootOnlyMergeItemItemNested";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemItemNested_Stamp_ins"
AFTER INSERT ON "edfi"."ProfileRootOnlyMergeItemItemNested"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItemNested_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItemNested_Stamp_upd" ON "edfi"."ProfileRootOnlyMergeItemItemNested";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemItemNested_Stamp_upd"
AFTER UPDATE ON "edfi"."ProfileRootOnlyMergeItemItemNested"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItemNested_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemItemNested_Stamp_del" ON "edfi"."ProfileRootOnlyMergeItemItemNested";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemItemNested_Stamp_del"
AFTER DELETE ON "edfi"."ProfileRootOnlyMergeItemItemNested"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ProfileRootOnlyMergeItemItemNested_Stamp_del"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_Student_AbstractIdentity"()
RETURNS TRIGGER AS $func$
BEGIN
    IF TG_OP = 'INSERT' OR (OLD."StudentUniqueId" IS DISTINCT FROM NEW."StudentUniqueId" OR OLD."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM NEW."SchoolTypeDescriptor_DescriptorId") THEN
        INSERT INTO "edfi"."DescriptorSubjectIdentity" ("DocumentId", "SchoolTypeDescriptor_DescriptorId", "ResourceKeyId", "Discriminator")
        VALUES (NEW."DocumentId", NEW."SchoolTypeDescriptor_DescriptorId", 4, 'Ed-Fi:Student')
        ON CONFLICT ("DocumentId")
        DO UPDATE SET "SchoolTypeDescriptor_DescriptorId" = EXCLUDED."SchoolTypeDescriptor_DescriptorId";
    END IF;
    RETURN NEW;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_Student_AbstractIdentity" ON "edfi"."Student";
CREATE TRIGGER "TR_Student_AbstractIdentity"
BEFORE INSERT OR UPDATE ON "edfi"."Student"
FOR EACH ROW
EXECUTE FUNCTION "edfi"."TF_TR_Student_AbstractIdentity"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_Student_Stamp"()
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
        INSERT INTO "tracked_changes_edfi"."Student" (
            "OldStudentUniqueId",
            "OldSchoolTypeDescriptor_Namespace",
            "OldSchoolTypeDescriptor_CodeValue",
            "Id",
            "ChangeVersion",
            "DocumentId"
        )
        SELECT
            OLD."StudentUniqueId",
            oldDj0."Namespace",
            oldDj0."CodeValue",
            doc."DocumentUuid",
            doc."ContentVersion",
            OLD."DocumentId"
        FROM "dms"."Document" doc
        INNER JOIN "dms"."Descriptor" oldDj0 ON oldDj0."DescriptorId" = OLD."SchoolTypeDescriptor_DescriptorId"
        WHERE doc."DocumentId" = OLD."DocumentId";
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND NOT (OLD."DocumentId" IS DISTINCT FROM NEW."DocumentId" OR OLD."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM NEW."SchoolTypeDescriptor_DescriptorId" OR OLD."FirstName" IS DISTINCT FROM NEW."FirstName" OR OLD."StudentUniqueId" IS DISTINCT FROM NEW."StudentUniqueId") THEN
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
        IF NOT EXISTS (SELECT 1 FROM "edfi"."Student" existing WHERE existing."DocumentId" = NEW."DocumentId") THEN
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

DROP TRIGGER IF EXISTS "TR_Student_Stamp" ON "edfi"."Student";
CREATE TRIGGER "TR_Student_Stamp"
BEFORE INSERT OR UPDATE OR DELETE ON "edfi"."Student"
FOR EACH ROW
EXECUTE FUNCTION "edfi"."TF_TR_Student_Stamp"();

CREATE OR REPLACE FUNCTION "sample"."TF_TR_ProfileRootOnlyMergeItemExtension_Stamp_ins"()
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "sample"."TF_TR_ProfileRootOnlyMergeItemExtension_Stamp_upd"()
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
        LEFT JOIN oldtab o ON o."DocumentId" = n."DocumentId"
        WHERE o."DocumentId" IS NULL OR n."DocumentId" IS DISTINCT FROM o."DocumentId" OR n."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM o."SchoolTypeDescriptor_DescriptorId"
        UNION
        SELECT o."DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."DocumentId" = o."DocumentId"
        WHERE n."DocumentId" IS NULL OR n."DocumentId" IS DISTINCT FROM o."DocumentId" OR n."SchoolTypeDescriptor_DescriptorId" IS DISTINCT FROM o."SchoolTypeDescriptor_DescriptorId"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "sample"."TF_TR_ProfileRootOnlyMergeItemExtension_Stamp_del"()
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ProfileRootOnlyMergeItem" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ProfileRootOnlyMergeItem" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ProfileRootOnlyMergeItem" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemExtension_Stamp" ON "sample"."ProfileRootOnlyMergeItemExtension";
DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemExtension_Stamp_ins" ON "sample"."ProfileRootOnlyMergeItemExtension";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemExtension_Stamp_ins"
AFTER INSERT ON "sample"."ProfileRootOnlyMergeItemExtension"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "sample"."TF_TR_ProfileRootOnlyMergeItemExtension_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemExtension_Stamp_upd" ON "sample"."ProfileRootOnlyMergeItemExtension";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemExtension_Stamp_upd"
AFTER UPDATE ON "sample"."ProfileRootOnlyMergeItemExtension"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "sample"."TF_TR_ProfileRootOnlyMergeItemExtension_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_ProfileRootOnlyMergeItemExtension_Stamp_del" ON "sample"."ProfileRootOnlyMergeItemExtension";
CREATE TRIGGER "TR_ProfileRootOnlyMergeItemExtension_Stamp_del"
AFTER DELETE ON "sample"."ProfileRootOnlyMergeItemExtension"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "sample"."TF_TR_ProfileRootOnlyMergeItemExtension_Stamp_del"();

-- ==========================================================
-- Phase 10: Seed Data (insert-if-missing + validation)
-- ==========================================================

-- DataStoreIdentity singleton insert-if-missing
INSERT INTO "dms"."DataStoreIdentity" ("DataStoreIdentitySingletonId", "SourceIdentity")
VALUES (1, gen_random_uuid())
ON CONFLICT ("DataStoreIdentitySingletonId") DO NOTHING;

-- DocumentCacheState singleton insert-if-missing
INSERT INTO "dms"."DocumentCacheState" ("StateId", "ProjectionLifecycleState", "CacheAheadRecoveryRequired")
VALUES (1, 'Disabled', false)
ON CONFLICT ("StateId") DO NOTHING;

-- ResourceKey seed inserts (insert-if-missing)
INSERT INTO "dms"."ResourceKey" ("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
VALUES (1, 'Ed-Fi', 'DescriptorSubject', '5.0.0')
ON CONFLICT ("ResourceKeyId") DO NOTHING;
INSERT INTO "dms"."ResourceKey" ("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
VALUES (2, 'Ed-Fi', 'ProfileRootOnlyMergeItem', '5.0.0')
ON CONFLICT ("ResourceKeyId") DO NOTHING;
INSERT INTO "dms"."ResourceKey" ("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
VALUES (3, 'Ed-Fi', 'SchoolTypeDescriptor', '5.0.0')
ON CONFLICT ("ResourceKeyId") DO NOTHING;
INSERT INTO "dms"."ResourceKey" ("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
VALUES (4, 'Ed-Fi', 'Student', '5.0.0')
ON CONFLICT ("ResourceKeyId") DO NOTHING;
INSERT INTO "dms"."ResourceKey" ("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
VALUES (5, 'Sample', 'SchoolTypeDescriptor', '1.0.0')
ON CONFLICT ("ResourceKeyId") DO NOTHING;

-- ResourceKey full-table validation (count + content)
DO $$
DECLARE
    _actual_count integer;
    _mismatched_count integer;
    _mismatched_ids text;
BEGIN
    SELECT COUNT(*) INTO _actual_count FROM "dms"."ResourceKey";
    IF _actual_count <> 5 THEN
        RAISE EXCEPTION 'dms.ResourceKey count mismatch: expected 5, found %', _actual_count;
    END IF;

    SELECT COUNT(*) INTO _mismatched_count
    FROM "dms"."ResourceKey" rk
    WHERE NOT EXISTS (
        SELECT 1 FROM (VALUES
            (1::smallint, 'Ed-Fi', 'DescriptorSubject', '5.0.0'),
            (2::smallint, 'Ed-Fi', 'ProfileRootOnlyMergeItem', '5.0.0'),
            (3::smallint, 'Ed-Fi', 'SchoolTypeDescriptor', '5.0.0'),
            (4::smallint, 'Ed-Fi', 'Student', '5.0.0'),
            (5::smallint, 'Sample', 'SchoolTypeDescriptor', '1.0.0')
        ) AS expected("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
        WHERE expected."ResourceKeyId" = rk."ResourceKeyId"
        AND expected."ProjectName" = rk."ProjectName"
        AND expected."ResourceName" = rk."ResourceName"
        AND expected."ResourceVersion" = rk."ResourceVersion"
    );
    IF _mismatched_count > 0 THEN
        SELECT string_agg(sub.id, ', ' ORDER BY sub.id_num) INTO _mismatched_ids
        FROM (
            SELECT rk."ResourceKeyId"::text AS id, rk."ResourceKeyId" AS id_num
            FROM "dms"."ResourceKey" rk
            WHERE NOT EXISTS (
                SELECT 1 FROM (VALUES
                    (1::smallint, 'Ed-Fi', 'DescriptorSubject', '5.0.0'),
                    (2::smallint, 'Ed-Fi', 'ProfileRootOnlyMergeItem', '5.0.0'),
                    (3::smallint, 'Ed-Fi', 'SchoolTypeDescriptor', '5.0.0'),
                    (4::smallint, 'Ed-Fi', 'Student', '5.0.0'),
                    (5::smallint, 'Sample', 'SchoolTypeDescriptor', '1.0.0')
                ) AS expected("ResourceKeyId", "ProjectName", "ResourceName", "ResourceVersion")
                WHERE expected."ResourceKeyId" = rk."ResourceKeyId"
                AND expected."ProjectName" = rk."ProjectName"
                AND expected."ResourceName" = rk."ResourceName"
                AND expected."ResourceVersion" = rk."ResourceVersion"
            )
            ORDER BY rk."ResourceKeyId"
            LIMIT 10
        ) sub;
        RAISE EXCEPTION 'dms.ResourceKey contents mismatch: % unexpected or modified rows (ResourceKeyIds: %). Run ddl provision for detailed row-level diff.', _mismatched_count, _mismatched_ids;
    END IF;
END $$;

-- EffectiveSchema singleton insert-if-missing
INSERT INTO "dms"."EffectiveSchema" ("EffectiveSchemaSingletonId", "ApiSchemaFormatVersion", "EffectiveSchemaHash", "ResourceKeyCount", "ResourceKeySeedHash")
VALUES (1, '1.0.0', '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9', 5, '\xEB007019C3A0E214E3020662B53983AD5170081D9D67449D0711309BA4D3A83C'::bytea)
ON CONFLICT ("EffectiveSchemaSingletonId") DO NOTHING;

-- EffectiveSchema validation (ApiSchemaFormatVersion + ResourceKeyCount + ResourceKeySeedHash)
DO $$
DECLARE
    _stored_api_schema_format_version text;
    _stored_count smallint;
    _stored_hash bytea;
BEGIN
    SELECT "ApiSchemaFormatVersion", "ResourceKeyCount", "ResourceKeySeedHash" INTO _stored_api_schema_format_version, _stored_count, _stored_hash
    FROM "dms"."EffectiveSchema"
    WHERE "EffectiveSchemaSingletonId" = 1;
    IF _stored_count IS NOT NULL THEN
        IF _stored_api_schema_format_version IS NULL OR btrim(_stored_api_schema_format_version) = '' THEN
            RAISE EXCEPTION 'dms.EffectiveSchema.ApiSchemaFormatVersion must not be empty.';
        END IF;
        IF _stored_count <> 5 THEN
            RAISE EXCEPTION 'dms.EffectiveSchema ResourceKeyCount mismatch: expected 5, found %', _stored_count;
        END IF;
        IF _stored_hash <> '\xEB007019C3A0E214E3020662B53983AD5170081D9D67449D0711309BA4D3A83C'::bytea THEN
            RAISE EXCEPTION 'dms.EffectiveSchema ResourceKeySeedHash mismatch: stored % but expected %', encode(_stored_hash, 'hex'), encode('\xEB007019C3A0E214E3020662B53983AD5170081D9D67449D0711309BA4D3A83C'::bytea, 'hex');
        END IF;
    END IF;
END $$;

-- SchemaComponent seed inserts (insert-if-missing)
INSERT INTO "dms"."SchemaComponent" ("EffectiveSchemaHash", "ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject")
VALUES ('374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9', 'ed-fi', 'Ed-Fi', '5.0.0', false)
ON CONFLICT ("EffectiveSchemaHash", "ProjectEndpointName") DO NOTHING;
INSERT INTO "dms"."SchemaComponent" ("EffectiveSchemaHash", "ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject")
VALUES ('374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9', 'sample', 'Sample', '1.0.0', true)
ON CONFLICT ("EffectiveSchemaHash", "ProjectEndpointName") DO NOTHING;

-- SchemaComponent exact-match validation (count + content)
DO $$
DECLARE
    _actual_count integer;
    _mismatched_count integer;
    _mismatched_names text;
BEGIN
    SELECT COUNT(*) INTO _actual_count FROM "dms"."SchemaComponent" WHERE "EffectiveSchemaHash" = '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9';
    IF _actual_count <> 2 THEN
        RAISE EXCEPTION 'dms.SchemaComponent count mismatch: expected 2, found %', _actual_count;
    END IF;

    SELECT COUNT(*) INTO _mismatched_count
    FROM "dms"."SchemaComponent" sc
    WHERE sc."EffectiveSchemaHash" = '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9'
    AND NOT EXISTS (
        SELECT 1 FROM (VALUES
            ('ed-fi', 'Ed-Fi', '5.0.0', false),
            ('sample', 'Sample', '1.0.0', true)
        ) AS expected("ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject")
        WHERE expected."ProjectEndpointName" = sc."ProjectEndpointName"
        AND expected."ProjectName" = sc."ProjectName"
        AND expected."ProjectVersion" = sc."ProjectVersion"
        AND expected."IsExtensionProject" = sc."IsExtensionProject"
    );
    IF _mismatched_count > 0 THEN
        SELECT string_agg(sub.name, ', ' ORDER BY sub.name) INTO _mismatched_names
        FROM (
            SELECT sc."ProjectEndpointName" AS name
            FROM "dms"."SchemaComponent" sc
            WHERE sc."EffectiveSchemaHash" = '374a57f60a086b94618b03e3a0c1b9c87046bf14bb51fc83d1ebfba893cf71e9'
            AND NOT EXISTS (
                SELECT 1 FROM (VALUES
                    ('ed-fi', 'Ed-Fi', '5.0.0', false),
                    ('sample', 'Sample', '1.0.0', true)
                ) AS expected("ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject")
                WHERE expected."ProjectEndpointName" = sc."ProjectEndpointName"
                AND expected."ProjectName" = sc."ProjectName"
                AND expected."ProjectVersion" = sc."ProjectVersion"
                AND expected."IsExtensionProject" = sc."IsExtensionProject"
            )
            ORDER BY sc."ProjectEndpointName"
            LIMIT 10
        ) sub;
        RAISE EXCEPTION 'dms.SchemaComponent contents mismatch: % unexpected or modified rows (ProjectEndpointNames: %). Run ddl provision for detailed row-level diff.', _mismatched_count, _mismatched_names;
    END IF;
END $$;
