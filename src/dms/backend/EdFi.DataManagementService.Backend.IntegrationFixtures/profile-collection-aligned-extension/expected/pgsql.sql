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
        IF _stored_hash IS NOT NULL AND _stored_hash <> 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738' THEN
            RAISE EXCEPTION 'EffectiveSchemaHash mismatch: database has ''%'' but expected ''%''', _stored_hash, 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738';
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
        IF _stored_hash = 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738' THEN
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

CREATE SCHEMA IF NOT EXISTS "aligned";
CREATE SCHEMA IF NOT EXISTS "edfi";
CREATE SCHEMA IF NOT EXISTS "tracked_changes_edfi";

CREATE TABLE IF NOT EXISTS "edfi"."ParentResource"
(
    "DocumentId" bigint NOT NULL,
    "ContentCreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentLastModifiedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentVersion" bigint NOT NULL DEFAULT 0,
    "ParentResourceId" integer NOT NULL,
    CONSTRAINT "PK_ParentResource" PRIMARY KEY ("DocumentId"),
    CONSTRAINT "UX_ParentResource_NK" UNIQUE ("ParentResourceId")
);

CREATE TABLE IF NOT EXISTS "edfi"."ParentResourceParent"
(
    "CollectionItemId" bigint NOT NULL DEFAULT nextval('"dms"."CollectionItemIdSequence"'),
    "Ordinal" integer NOT NULL,
    "ParentResource_DocumentId" bigint NOT NULL,
    "ParentCode" varchar(30) NULL,
    "ParentName" varchar(100) NULL,
    CONSTRAINT "PK_ParentResourceParent" PRIMARY KEY ("CollectionItemId"),
    CONSTRAINT "UX_ParentResourceParent_CollectionItemId_ParentResou_aa2e84db9f" UNIQUE ("CollectionItemId", "ParentResource_DocumentId"),
    CONSTRAINT "UX_ParentResourceParent_Ordinal_ParentResource_DocumentId" UNIQUE ("ParentResource_DocumentId", "Ordinal"),
    CONSTRAINT "UX_ParentResourceParent_ParentCode_ParentResource_DocumentId" UNIQUE ("ParentResource_DocumentId", "ParentCode")
);

CREATE TABLE IF NOT EXISTS "aligned"."ParentResourceExtensionParent"
(
    "BaseCollectionItemId" bigint NOT NULL,
    "ParentResource_DocumentId" bigint NOT NULL,
    "AlignedHiddenScalar" varchar(100) NULL,
    "AlignedVisibleScalar" varchar(100) NULL,
    CONSTRAINT "PK_ParentResourceExtensionParent" PRIMARY KEY ("BaseCollectionItemId"),
    CONSTRAINT "UX_ParentResourceExtensionParent_BaseCollectionItemI_8cab8c84ed" UNIQUE ("BaseCollectionItemId", "ParentResource_DocumentId")
);

CREATE TABLE IF NOT EXISTS "aligned"."ParentResourceExtensionParentChildren"
(
    "CollectionItemId" bigint NOT NULL DEFAULT nextval('"dms"."CollectionItemIdSequence"'),
    "BaseCollectionItemId" bigint NOT NULL,
    "Ordinal" integer NOT NULL,
    "ParentResource_DocumentId" bigint NOT NULL,
    "ChildCode" varchar(30) NULL,
    "ChildValue" varchar(100) NULL,
    CONSTRAINT "PK_ParentResourceExtensionParentChildren" PRIMARY KEY ("CollectionItemId"),
    CONSTRAINT "UX_ParentResourceExtensionParentChildren_BaseCollect_1f410f72fe" UNIQUE ("BaseCollectionItemId", "Ordinal"),
    CONSTRAINT "UX_ParentResourceExtensionParentChildren_BaseCollect_57b37c41ae" UNIQUE ("BaseCollectionItemId", "ChildCode"),
    CONSTRAINT "UX_ParentResourceExtensionParentChildren_CollectionI_1c2d406775" UNIQUE ("CollectionItemId", "ParentResource_DocumentId")
);

CREATE TABLE IF NOT EXISTS "aligned"."ParentResourceExtensionParentChildrenExtensionChildren"
(
    "CollectionItemId" bigint NOT NULL DEFAULT nextval('"dms"."CollectionItemIdSequence"'),
    "Ordinal" integer NOT NULL,
    "ParentCollectionItemId" bigint NOT NULL,
    "ParentResource_DocumentId" bigint NOT NULL,
    "ExtensionChildCode" varchar(30) NULL,
    "ExtensionChildValue" varchar(100) NULL,
    CONSTRAINT "PK_ParentResourceExtensionParentChildrenExtensionChildren" PRIMARY KEY ("CollectionItemId"),
    CONSTRAINT "UX_ParentResourceExtensionParentChildrenExtensionChi_75cba104d8" UNIQUE ("ParentCollectionItemId", "Ordinal"),
    CONSTRAINT "UX_ParentResourceExtensionParentChildrenExtensionChi_8cefc64873" UNIQUE ("ParentCollectionItemId", "ExtensionChildCode")
);

CREATE TABLE IF NOT EXISTS "tracked_changes_edfi"."ParentResource"
(
    "OldParentResourceId" integer NOT NULL,
    "NewParentResourceId" integer NULL,
    "Id" uuid NOT NULL,
    "ChangeVersion" bigint NOT NULL,
    "DocumentId" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_tracked_changes_edfi_ParentResource" PRIMARY KEY ("ChangeVersion")
);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ParentResource_Document'
        AND conrelid = to_regclass('"edfi"."ParentResource"')
    )
    THEN
        ALTER TABLE "edfi"."ParentResource"
        ADD CONSTRAINT "FK_ParentResource_Document"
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
        WHERE conname = 'FK_ParentResourceParent_ParentResource'
        AND conrelid = to_regclass('"edfi"."ParentResourceParent"')
    )
    THEN
        ALTER TABLE "edfi"."ParentResourceParent"
        ADD CONSTRAINT "FK_ParentResourceParent_ParentResource"
        FOREIGN KEY ("ParentResource_DocumentId")
        REFERENCES "edfi"."ParentResource" ("DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ParentResourceExtensionParent_ParentResourceParent'
        AND conrelid = to_regclass('"aligned"."ParentResourceExtensionParent"')
    )
    THEN
        ALTER TABLE "aligned"."ParentResourceExtensionParent"
        ADD CONSTRAINT "FK_ParentResourceExtensionParent_ParentResourceParent"
        FOREIGN KEY ("BaseCollectionItemId", "ParentResource_DocumentId")
        REFERENCES "edfi"."ParentResourceParent" ("CollectionItemId", "ParentResource_DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ParentResourceExtensionParentChildren_ParentResou_bcaa263b83'
        AND conrelid = to_regclass('"aligned"."ParentResourceExtensionParentChildren"')
    )
    THEN
        ALTER TABLE "aligned"."ParentResourceExtensionParentChildren"
        ADD CONSTRAINT "FK_ParentResourceExtensionParentChildren_ParentResou_bcaa263b83"
        FOREIGN KEY ("BaseCollectionItemId", "ParentResource_DocumentId")
        REFERENCES "aligned"."ParentResourceExtensionParent" ("BaseCollectionItemId", "ParentResource_DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'FK_ParentResourceExtensionParentChildrenExtensionChi_af5562519b'
        AND conrelid = to_regclass('"aligned"."ParentResourceExtensionParentChildrenExtensionChildren"')
    )
    THEN
        ALTER TABLE "aligned"."ParentResourceExtensionParentChildrenExtensionChildren"
        ADD CONSTRAINT "FK_ParentResourceExtensionParentChildrenExtensionChi_af5562519b"
        FOREIGN KEY ("ParentCollectionItemId", "ParentResource_DocumentId")
        REFERENCES "aligned"."ParentResourceExtensionParentChildren" ("CollectionItemId", "ParentResource_DocumentId")
        ON DELETE CASCADE
        ON UPDATE NO ACTION;
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS "IX_ParentResourceExtensionParent_ParentResource_Docu_9df3710f99" ON "aligned"."ParentResourceExtensionParent" ("ParentResource_DocumentId", "BaseCollectionItemId");

CREATE INDEX IF NOT EXISTS "IX_ParentResourceExtensionParentChildren_ParentResou_9c1cdfed60" ON "aligned"."ParentResourceExtensionParentChildren" ("ParentResource_DocumentId", "BaseCollectionItemId");

CREATE INDEX IF NOT EXISTS "IX_ParentResourceExtensionParentChildrenExtensionChi_ff719cc4dd" ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren" ("ParentResource_DocumentId", "ParentCollectionItemId");

CREATE INDEX IF NOT EXISTS "IX_ParentResource_ContentVersion" ON "edfi"."ParentResource" ("ContentVersion");

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParent_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParent_Stamp_upd"()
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
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."BaseCollectionItemId" = n."BaseCollectionItemId"
        WHERE o."BaseCollectionItemId" IS NULL OR n."BaseCollectionItemId" IS DISTINCT FROM o."BaseCollectionItemId" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."AlignedHiddenScalar" IS DISTINCT FROM o."AlignedHiddenScalar" OR n."AlignedVisibleScalar" IS DISTINCT FROM o."AlignedVisibleScalar"
        UNION
        SELECT o."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."BaseCollectionItemId" = o."BaseCollectionItemId"
        WHERE n."BaseCollectionItemId" IS NULL OR n."BaseCollectionItemId" IS DISTINCT FROM o."BaseCollectionItemId" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."AlignedHiddenScalar" IS DISTINCT FROM o."AlignedHiddenScalar" OR n."AlignedVisibleScalar" IS DISTINCT FROM o."AlignedVisibleScalar"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParent_Stamp_del"()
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
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParent_Stamp" ON "aligned"."ParentResourceExtensionParent";
DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParent_Stamp_ins" ON "aligned"."ParentResourceExtensionParent";
CREATE TRIGGER "TR_ParentResourceExtensionParent_Stamp_ins"
AFTER INSERT ON "aligned"."ParentResourceExtensionParent"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParent_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParent_Stamp_upd" ON "aligned"."ParentResourceExtensionParent";
CREATE TRIGGER "TR_ParentResourceExtensionParent_Stamp_upd"
AFTER UPDATE ON "aligned"."ParentResourceExtensionParent"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParent_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParent_Stamp_del" ON "aligned"."ParentResourceExtensionParent";
CREATE TRIGGER "TR_ParentResourceExtensionParent_Stamp_del"
AFTER DELETE ON "aligned"."ParentResourceExtensionParent"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParent_Stamp_del"();

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildren_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildren_Stamp_upd"()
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
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."CollectionItemId" = n."CollectionItemId"
        WHERE o."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."BaseCollectionItemId" IS DISTINCT FROM o."BaseCollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."ChildCode" IS DISTINCT FROM o."ChildCode" OR n."ChildValue" IS DISTINCT FROM o."ChildValue"
        UNION
        SELECT o."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."CollectionItemId" = o."CollectionItemId"
        WHERE n."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."BaseCollectionItemId" IS DISTINCT FROM o."BaseCollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."ChildCode" IS DISTINCT FROM o."ChildCode" OR n."ChildValue" IS DISTINCT FROM o."ChildValue"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildren_Stamp_del"()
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
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildren_Stamp" ON "aligned"."ParentResourceExtensionParentChildren";
DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildren_Stamp_ins" ON "aligned"."ParentResourceExtensionParentChildren";
CREATE TRIGGER "TR_ParentResourceExtensionParentChildren_Stamp_ins"
AFTER INSERT ON "aligned"."ParentResourceExtensionParentChildren"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildren_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildren_Stamp_upd" ON "aligned"."ParentResourceExtensionParentChildren";
CREATE TRIGGER "TR_ParentResourceExtensionParentChildren_Stamp_upd"
AFTER UPDATE ON "aligned"."ParentResourceExtensionParentChildren"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildren_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildren_Stamp_del" ON "aligned"."ParentResourceExtensionParentChildren";
CREATE TRIGGER "TR_ParentResourceExtensionParentChildren_Stamp_del"
AFTER DELETE ON "aligned"."ParentResourceExtensionParentChildren"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildren_Stamp_del"();

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildrenExtension_efd1162d7f"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildrenExtension_ba570e05d2"()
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
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."CollectionItemId" = n."CollectionItemId"
        WHERE o."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentCollectionItemId" IS DISTINCT FROM o."ParentCollectionItemId" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."ExtensionChildCode" IS DISTINCT FROM o."ExtensionChildCode" OR n."ExtensionChildValue" IS DISTINCT FROM o."ExtensionChildValue"
        UNION
        SELECT o."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."CollectionItemId" = o."CollectionItemId"
        WHERE n."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentCollectionItemId" IS DISTINCT FROM o."ParentCollectionItemId" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."ExtensionChildCode" IS DISTINCT FROM o."ExtensionChildCode" OR n."ExtensionChildValue" IS DISTINCT FROM o."ExtensionChildValue"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildrenExtension_c613ce7962"()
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
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildrenExtensionChildren_Stamp" ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren";
DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildrenExtensionChi_f1b4a8a38e" ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren";
CREATE TRIGGER "TR_ParentResourceExtensionParentChildrenExtensionChi_f1b4a8a38e"
AFTER INSERT ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildrenExtension_efd1162d7f"();

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildrenExtensionChi_e99d2105f4" ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren";
CREATE TRIGGER "TR_ParentResourceExtensionParentChildrenExtensionChi_e99d2105f4"
AFTER UPDATE ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildrenExtension_ba570e05d2"();

DROP TRIGGER IF EXISTS "TR_ParentResourceExtensionParentChildrenExtensionChi_5bd14f321f" ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren";
CREATE TRIGGER "TR_ParentResourceExtensionParentChildrenExtensionChi_5bd14f321f"
AFTER DELETE ON "aligned"."ParentResourceExtensionParentChildrenExtensionChildren"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "aligned"."TF_TR_ParentResourceExtensionParentChildrenExtension_c613ce7962"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ParentResource_Stamp"()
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
        INSERT INTO "tracked_changes_edfi"."ParentResource" (
            "OldParentResourceId",
            "Id",
            "ChangeVersion",
            "DocumentId"
        )
        SELECT
            OLD."ParentResourceId",
            doc."DocumentUuid",
            doc."ContentVersion",
            OLD."DocumentId"
        FROM "dms"."Document" doc
        WHERE doc."DocumentId" = OLD."DocumentId";
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND NOT (OLD."DocumentId" IS DISTINCT FROM NEW."DocumentId" OR OLD."ParentResourceId" IS DISTINCT FROM NEW."ParentResourceId") THEN
        RETURN NEW;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
            _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
            _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
        END IF;
        IF _markerDocumentId = NEW."DocumentId"
            AND OLD."DocumentId" = NEW."DocumentId"
            AND NOT (OLD."ParentResourceId" IS DISTINCT FROM NEW."ParentResourceId")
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
        IF NOT EXISTS (SELECT 1 FROM "edfi"."ParentResource" existing WHERE existing."DocumentId" = NEW."DocumentId") THEN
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
    IF TG_OP = 'UPDATE' AND (OLD."ParentResourceId" IS DISTINCT FROM NEW."ParentResourceId") THEN
        INSERT INTO "tracked_changes_edfi"."ParentResource" (
            "OldParentResourceId",
            "NewParentResourceId",
            "Id",
            "ChangeVersion",
            "DocumentId"
        )
        SELECT
            OLD."ParentResourceId",
            NEW."ParentResourceId",
            doc."DocumentUuid",
            _stampedContentVersion,
            NEW."DocumentId"
        FROM "dms"."Document" doc
        WHERE doc."DocumentId" = NEW."DocumentId";
    END IF;
    RETURN NEW;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ParentResource_Stamp" ON "edfi"."ParentResource";
CREATE TRIGGER "TR_ParentResource_Stamp"
BEFORE INSERT OR UPDATE OR DELETE ON "edfi"."ParentResource"
FOR EACH ROW
EXECUTE FUNCTION "edfi"."TF_TR_ParentResource_Stamp"();

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ParentResourceParent_Stamp_ins"()
RETURNS TRIGGER AS $func$
DECLARE
    _markerDocumentId bigint;
    _markerContentVersion bigint;
    _affectedDocumentIds bigint[];
    _stampedContentVersion bigint;
BEGIN
    IF current_setting('dms.writer_transaction', true) = pg_current_xact_id_if_assigned()::text AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId"::text IS DISTINCT FROM current_setting('dms.writer_document', true)) THEN
        RETURN NULL;
    END IF;
    IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN
        _markerDocumentId := current_setting('dms.stamped_document', true)::bigint;
        _markerContentVersion := current_setting('dms.stamped_version', true)::bigint;
    END IF;
    IF _markerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT newtab."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ParentResourceParent_Stamp_upd"()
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
        AND NOT EXISTS (SELECT 1 FROM newtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT n."ParentResource_DocumentId" AS "DocumentId"
        FROM newtab n
        LEFT JOIN oldtab o ON o."CollectionItemId" = n."CollectionItemId"
        WHERE o."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."ParentCode" IS DISTINCT FROM o."ParentCode" OR n."ParentName" IS DISTINCT FROM o."ParentName"
        UNION
        SELECT o."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab o
        LEFT JOIN newtab n ON n."CollectionItemId" = o."CollectionItemId"
        WHERE n."CollectionItemId" IS NULL OR n."CollectionItemId" IS DISTINCT FROM o."CollectionItemId" OR n."Ordinal" IS DISTINCT FROM o."Ordinal" OR n."ParentResource_DocumentId" IS DISTINCT FROM o."ParentResource_DocumentId" OR n."ParentCode" IS DISTINCT FROM o."ParentCode" OR n."ParentName" IS DISTINCT FROM o."ParentName"
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION "edfi"."TF_TR_ParentResourceParent_Stamp_del"()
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
        AND NOT EXISTS (SELECT 1 FROM oldtab t WHERE t."ParentResource_DocumentId" IS DISTINCT FROM _markerDocumentId)
        AND EXISTS (SELECT 1 FROM "dms"."Document" md WHERE md."DocumentId" = _markerDocumentId AND md."ContentVersion" = _markerContentVersion) THEN
        RETURN NULL;
    END IF;
    SELECT array_agg(a."DocumentId") INTO _affectedDocumentIds
    FROM (
        SELECT DISTINCT oldtab."ParentResource_DocumentId" AS "DocumentId"
        FROM oldtab
    ) a;
    IF _affectedDocumentIds IS NULL THEN
        RETURN NULL;
    END IF;
    IF cardinality(_affectedDocumentIds) = 1 THEN
        UPDATE "dms"."Document" d
        SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
        WHERE d."DocumentId" = _affectedDocumentIds[1]
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = _affectedDocumentIds[1])
        RETURNING d."ContentVersion" INTO _stampedContentVersion;
        IF FOUND THEN
            PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);
            PERFORM set_config('dms.stamped_document', _affectedDocumentIds[1]::text, true);
            PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);
            UPDATE "edfi"."ParentResource" r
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
        AND EXISTS (SELECT 1 FROM "edfi"."ParentResource" r WHERE r."DocumentId" = a."DocumentId")
        RETURNING d."DocumentId", d."ContentVersion"
    )
    UPDATE "edfi"."ParentResource" r
    SET "ContentVersion" = stamped."ContentVersion", "ContentLastModifiedAt" = now()
    FROM stamped
    WHERE r."DocumentId" = stamped."DocumentId";
    RETURN NULL;
END;
$func$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS "TR_ParentResourceParent_Stamp" ON "edfi"."ParentResourceParent";
DROP TRIGGER IF EXISTS "TR_ParentResourceParent_Stamp_ins" ON "edfi"."ParentResourceParent";
CREATE TRIGGER "TR_ParentResourceParent_Stamp_ins"
AFTER INSERT ON "edfi"."ParentResourceParent"
REFERENCING NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ParentResourceParent_Stamp_ins"();

DROP TRIGGER IF EXISTS "TR_ParentResourceParent_Stamp_upd" ON "edfi"."ParentResourceParent";
CREATE TRIGGER "TR_ParentResourceParent_Stamp_upd"
AFTER UPDATE ON "edfi"."ParentResourceParent"
REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ParentResourceParent_Stamp_upd"();

DROP TRIGGER IF EXISTS "TR_ParentResourceParent_Stamp_del" ON "edfi"."ParentResourceParent";
CREATE TRIGGER "TR_ParentResourceParent_Stamp_del"
AFTER DELETE ON "edfi"."ParentResourceParent"
REFERENCING OLD TABLE AS oldtab
FOR EACH STATEMENT
EXECUTE FUNCTION "edfi"."TF_TR_ParentResourceParent_Stamp_del"();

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
VALUES (1, 'Ed-Fi', 'ParentResource', '1.0.0')
ON CONFLICT ("ResourceKeyId") DO NOTHING;

-- ResourceKey full-table validation (count + content)
DO $$
DECLARE
    _actual_count integer;
    _mismatched_count integer;
    _mismatched_ids text;
BEGIN
    SELECT COUNT(*) INTO _actual_count FROM "dms"."ResourceKey";
    IF _actual_count <> 1 THEN
        RAISE EXCEPTION 'dms.ResourceKey count mismatch: expected 1, found %', _actual_count;
    END IF;

    SELECT COUNT(*) INTO _mismatched_count
    FROM "dms"."ResourceKey" rk
    WHERE NOT EXISTS (
        SELECT 1 FROM (VALUES
            (1::smallint, 'Ed-Fi', 'ParentResource', '1.0.0')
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
                    (1::smallint, 'Ed-Fi', 'ParentResource', '1.0.0')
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
VALUES (1, '1.0.0', 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738', 1, '\xAA4516A2188A393B97F346BD6483E8A82E57AB430F5377D00B6409E307A812DC'::bytea)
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
        IF _stored_count <> 1 THEN
            RAISE EXCEPTION 'dms.EffectiveSchema ResourceKeyCount mismatch: expected 1, found %', _stored_count;
        END IF;
        IF _stored_hash <> '\xAA4516A2188A393B97F346BD6483E8A82E57AB430F5377D00B6409E307A812DC'::bytea THEN
            RAISE EXCEPTION 'dms.EffectiveSchema ResourceKeySeedHash mismatch: stored % but expected %', encode(_stored_hash, 'hex'), encode('\xAA4516A2188A393B97F346BD6483E8A82E57AB430F5377D00B6409E307A812DC'::bytea, 'hex');
        END IF;
    END IF;
END $$;

-- SchemaComponent seed inserts (insert-if-missing)
INSERT INTO "dms"."SchemaComponent" ("EffectiveSchemaHash", "ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject")
VALUES ('a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738', 'aligned', 'Aligned', '1.0.0', true)
ON CONFLICT ("EffectiveSchemaHash", "ProjectEndpointName") DO NOTHING;
INSERT INTO "dms"."SchemaComponent" ("EffectiveSchemaHash", "ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject")
VALUES ('a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738', 'ed-fi', 'Ed-Fi', '1.0.0', false)
ON CONFLICT ("EffectiveSchemaHash", "ProjectEndpointName") DO NOTHING;

-- SchemaComponent exact-match validation (count + content)
DO $$
DECLARE
    _actual_count integer;
    _mismatched_count integer;
    _mismatched_names text;
BEGIN
    SELECT COUNT(*) INTO _actual_count FROM "dms"."SchemaComponent" WHERE "EffectiveSchemaHash" = 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738';
    IF _actual_count <> 2 THEN
        RAISE EXCEPTION 'dms.SchemaComponent count mismatch: expected 2, found %', _actual_count;
    END IF;

    SELECT COUNT(*) INTO _mismatched_count
    FROM "dms"."SchemaComponent" sc
    WHERE sc."EffectiveSchemaHash" = 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738'
    AND NOT EXISTS (
        SELECT 1 FROM (VALUES
            ('aligned', 'Aligned', '1.0.0', true),
            ('ed-fi', 'Ed-Fi', '1.0.0', false)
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
            WHERE sc."EffectiveSchemaHash" = 'a0e7407dce4af725986ca2b15cc7768f4ca6b72d27cc7c3171c8cf76366eb738'
            AND NOT EXISTS (
                SELECT 1 FROM (VALUES
                    ('aligned', 'Aligned', '1.0.0', true),
                    ('ed-fi', 'Ed-Fi', '1.0.0', false)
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
