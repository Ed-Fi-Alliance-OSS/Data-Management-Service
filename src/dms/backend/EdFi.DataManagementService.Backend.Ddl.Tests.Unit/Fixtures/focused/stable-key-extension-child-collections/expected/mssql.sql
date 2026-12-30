SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

-- ==========================================================
-- Phase 0: Bounded Provisioning Guards
-- ==========================================================

IF ISNULL(TRY_CONVERT(int, SERVERPROPERTY(N'ProductMajorVersion')), 0) < 17
    THROW 51128, 'Native dms.DocumentCache.DocumentJson requires SQL Server 2025 (major version 17) or later. Upgrade the SQL Server engine before provisioning.', 1;
GO

-- Preflight: verify the DocumentCache physical baseline
DECLARE @require_native_document_cache bit = 1;
-- SPDX-License-Identifier: Apache-2.0
-- The marker is selected dynamically so a fresh database or a wrong object type is safe.
-- Callers declare @require_native_document_cache. Restore callers read the independent facts.

DECLARE @document_cache_object_id int, @physical_marker_object_id int, @boundary_objects bigint;
DECLARE @physical_marker_read_error int;
SELECT
    @document_cache_object_id = MAX(CASE WHEN o.[name] = N'DocumentCache' THEN o.[object_id] END),
    @physical_marker_object_id = MAX(CASE WHEN o.[name] = N'MssqlPhysicalSchema' THEN o.[object_id] END),
    @boundary_objects = COUNT_BIG(*)
FROM sys.schemas s
INNER JOIN sys.objects o ON o.[schema_id] = s.[schema_id]
WHERE s.[name] = N'dms'
    AND o.[name] IN (N'DocumentCache', N'MssqlPhysicalSchema', N'EffectiveSchema', N'DocumentCacheState', N'DocumentProjectionWork');

-- Observe each carrier once, keeping the database's identifier collation for enumeration
-- and requiring exact names on a user table for the authoritative cache column.
DECLARE @document_json_columns TABLE (table_name sysname, column_type nvarchar(256), is_cache_column bit);
INSERT @document_json_columns (table_name, column_type, is_cache_column)
SELECT o.name,
    CASE WHEN t.is_user_defined = 1 OR c.user_type_id <> c.system_type_id THEN N'user-defined:' ELSE N'' END
    + t.name + CASE
        WHEN t.name IN (N'nvarchar', N'varchar', N'varbinary') AND c.max_length = -1 THEN '(max)'
        WHEN t.name IN (N'nvarchar', N'nchar') THEN '(' + CONVERT(nvarchar(11), c.max_length / 2) + ')'
        WHEN t.name IN (N'varchar', N'char', N'varbinary', N'binary') THEN '(' + CONVERT(nvarchar(11), c.max_length) + ')'
        ELSE '' END,
    CONVERT(bit, CASE WHEN o.type = 'U' AND s.name COLLATE Latin1_General_100_BIN2 = N'dms'
        AND o.name COLLATE Latin1_General_100_BIN2 = N'DocumentCache'
        AND c.name COLLATE Latin1_General_100_BIN2 = N'DocumentJson' THEN 1 ELSE 0 END)
FROM sys.columns c
JOIN sys.types t ON t.user_type_id = c.user_type_id
JOIN sys.objects o ON o.object_id = c.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE s.name = N'dms' AND c.name = N'DocumentJson';

DECLARE @document_json_type nvarchar(256);
SELECT @document_json_type = column_type FROM @document_json_columns WHERE is_cache_column = 1;

-- Match the generated predicate without letting formatting normalization change an identifier.
DECLARE @object_check_valid bit = CASE WHEN EXISTS (
    SELECT 1
    FROM sys.check_constraints ck
    INNER JOIN sys.columns c ON c.[object_id] = ck.[parent_object_id]
    WHERE ck.[parent_object_id] = @document_cache_object_id
        AND ck.[name] COLLATE Latin1_General_100_BIN2 = N'CK_DocumentCache_IsJsonObject'
        AND c.[name] COLLATE Latin1_General_100_BIN2 = N'DocumentJson'
        AND c.[is_nullable] = 0
        AND ck.[is_disabled] = 0 AND ck.[is_not_trusted] = 0 AND ck.[is_not_for_replication] = 0
        AND REPLACE(REPLACE(REPLACE(
            TRANSLATE(REPLACE(ck.[definition] COLLATE Latin1_General_100_BIN2, N'[DocumentJson]', N'DocumentJson')
                COLLATE Latin1_General_100_CI_AS, N'()' + NCHAR(9) + NCHAR(10) + NCHAR(13), N'     '),
            N'ISJSON', N'ISJSON'), N'OBJECT', N'OBJECT'), N' ', N'')
            COLLATE Latin1_General_100_BIN2 = N'ISJSONDocumentJson,OBJECT=1'
) THEN 1 ELSE 0 END;

DECLARE @physical_marker_valid bit = 0;
IF (@require_native_document_cache = 0 OR (@document_json_type = N'json' AND @object_check_valid = 1)) AND EXISTS (
    SELECT 1
    FROM sys.tables t
    INNER JOIN sys.schemas s ON s.[schema_id] = t.[schema_id]
    INNER JOIN sys.columns c ON c.[object_id] = t.[object_id]
    INNER JOIN sys.types ty ON ty.[user_type_id] = c.[user_type_id]
    WHERE t.[object_id] = @physical_marker_object_id
        AND s.[name] COLLATE Latin1_General_100_BIN2 = N'dms'
        AND t.[name] COLLATE Latin1_General_100_BIN2 = N'MssqlPhysicalSchema'
        AND c.[user_type_id] = c.[system_type_id] AND ty.[is_user_defined] = 0
        AND c.[is_nullable] = 0
        AND ((c.[name] COLLATE Latin1_General_100_BIN2 = N'SingletonId' AND ty.[name] = N'smallint')
            OR (c.[name] COLLATE Latin1_General_100_BIN2 = N'MssqlPhysicalSchemaVersion' AND ty.[name] = N'varchar' AND c.[max_length] = 2))
        AND EXISTS (
            SELECT 1
            FROM sys.check_constraints ck
            WHERE ck.[parent_object_id] = t.[object_id]
                AND ck.[name] COLLATE Latin1_General_100_BIN2 = N'CK_MssqlPhysicalSchema_Singleton'
                AND ck.[is_disabled] = 0 AND ck.[is_not_trusted] = 0 AND ck.[is_not_for_replication] = 0
                AND REPLACE(
                    TRANSLATE(REPLACE(ck.[definition] COLLATE Latin1_General_100_BIN2,
                        N'[SingletonId]', N'SingletonId'),
                        N'()' + NCHAR(9) + NCHAR(10) + NCHAR(13), N'     '), N' ', N'')
                    = N'SingletonId=1'
        )
        AND EXISTS (
            SELECT 1
            FROM sys.indexes pk
            INNER JOIN sys.index_columns ic ON ic.[object_id] = pk.[object_id] AND ic.[index_id] = pk.[index_id]
            INNER JOIN sys.columns id ON id.[object_id] = ic.[object_id] AND id.[column_id] = ic.[column_id]
            WHERE pk.[object_id] = t.[object_id] AND pk.[is_primary_key] = 1 AND pk.[is_disabled] = 0
                AND ic.[key_ordinal] > 0
            GROUP BY pk.[index_id]
            HAVING COUNT(*) = 1 AND MAX(CASE WHEN id.[name] COLLATE Latin1_General_100_BIN2
                = N'SingletonId' THEN 1 ELSE 0 END) = 1
        )
    GROUP BY t.[object_id]
    HAVING COUNT(*) = 2
)
BEGIN
    BEGIN TRY
        EXEC sys.sp_executesql N'
            SELECT @valid = CASE WHEN COUNT_BIG(*) = 1 AND MAX(CASE WHEN [SingletonId] = 1
                AND CONVERT(varbinary(2), [MssqlPhysicalSchemaVersion]) = CONVERT(varbinary(2), ''v2'')
                THEN 1 ELSE 0 END) = 1 THEN 1 ELSE 0 END
            FROM [dms].[MssqlPhysicalSchema] WITH (HOLDLOCK);',
            N'@valid bit OUTPUT', @valid = @physical_marker_valid OUTPUT;
    END TRY
    BEGIN CATCH
        SET @physical_marker_read_error = ERROR_NUMBER();
        -- Only missing/changed columns or objects and denied SELECT are failed schema proof.
        -- Preserve provider failures, including deadlocks and lock timeouts, for caller retry.
        IF @require_native_document_cache = 0 OR ERROR_NUMBER() NOT IN (207, 208, 229, 230) THROW;
    END CATCH;
END;

-- Object-level DENY can hide a boundary object even with broader VIEW DEFINITION.
-- Only the database owner can establish absence from the catalog for this guard.
DECLARE @can_prove_boundary_absence bit =
    CASE WHEN USER_ID() = DATABASE_PRINCIPAL_ID(N'dbo') THEN 1 ELSE 0 END;
DECLARE @document_cache_physical_version varchar(2) = CASE
    WHEN @physical_marker_valid = 1 THEN 'v2'
    WHEN @can_prove_boundary_absence = 1 AND @physical_marker_object_id IS NULL
        AND @document_json_type = N'nvarchar(max)' THEN 'v1'
    ELSE NULL END;

IF @document_cache_physical_version = 'v1'
    THROW 51129, 'The dms.DocumentCache.DocumentJson column uses the legacy v1 physical schema. Drop and recreate the database before provisioning the v2 DocumentCache schema.', 1;
IF @document_cache_physical_version IS NULL AND (@boundary_objects <> 0 OR @can_prove_boundary_absence = 0)
    THROW 51130, 'The SQL Server DocumentCache physical schema is incompatible or could not be verified. Use the database owner to verify an absent boundary and ensure the marker can be read. Drop and recreate an incompatible database before provisioning the v2 DocumentCache schema.', 1;
GO

-- Preflight: validate EffectiveSchema hash compatibility
DECLARE @preflight_stored_hash nvarchar(200);

IF OBJECT_ID(N'dms.EffectiveSchema', N'U') IS NOT NULL
BEGIN
    SELECT @preflight_stored_hash = [EffectiveSchemaHash] FROM [dms].[EffectiveSchema]
    WHERE [EffectiveSchemaSingletonId] = 1;
    IF @preflight_stored_hash IS NOT NULL AND @preflight_stored_hash <> N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412'
    BEGIN
        DECLARE @preflight_msg nvarchar(500) = CONCAT(N'EffectiveSchemaHash mismatch: database has ''', @preflight_stored_hash, N''' but expected ''', N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412', N'''');
        THROW 50000, @preflight_msg, 1;
    END
END

-- Preflight: protect completed DocumentCache mutable singleton state before mutation
DECLARE @preflight_completed_hash nvarchar(200);

IF OBJECT_ID(N'dms.EffectiveSchema', N'U') IS NOT NULL
BEGIN
    SELECT @preflight_completed_hash = [EffectiveSchemaHash] FROM [dms].[EffectiveSchema]
    WHERE [EffectiveSchemaSingletonId] = 1;
    IF @preflight_completed_hash = N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412'
    BEGIN
        IF OBJECT_ID(N'dms.DataStoreIdentity', N'U') IS NULL
        BEGIN
            THROW 50000, N'Completed dms.EffectiveSchema hash matches this DDL, but dms.DataStoreIdentity is missing. Drop and recreate the database before re-provisioning.', 1;
        END

        DECLARE @preflight_source_identity uniqueidentifier;
        EXEC sys.sp_executesql
            N'SELECT @source_identity = [SourceIdentity] FROM [dms].[DataStoreIdentity] WHERE [DataStoreIdentitySingletonId] = 1;',
            N'@source_identity uniqueidentifier OUTPUT',
            @source_identity = @preflight_source_identity OUTPUT;
        IF @preflight_source_identity IS NULL
        BEGIN
            THROW 50000, N'Completed dms.EffectiveSchema hash matches this DDL, but dms.DataStoreIdentity singleton row is missing. Drop and recreate the database before re-provisioning.', 1;
        END
        IF @preflight_source_identity = CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)
        BEGIN
            THROW 50000, N'dms.DataStoreIdentity.SourceIdentity must not be the zero UUID. Drop and recreate the database before re-provisioning.', 1;
        END

        IF OBJECT_ID(N'dms.DocumentCacheState', N'U') IS NULL
        BEGIN
            THROW 50000, N'Completed dms.EffectiveSchema hash matches this DDL, but dms.DocumentCacheState is missing. Drop and recreate the database before re-provisioning.', 1;
        END

        DECLARE @preflight_lifecycle_state varchar(16);
        DECLARE @preflight_cache_ahead_recovery_required bit;
        EXEC sys.sp_executesql
            N'SELECT @lifecycle_state = [ProjectionLifecycleState], @cache_ahead_recovery_required = [CacheAheadRecoveryRequired] FROM [dms].[DocumentCacheState] WHERE [StateId] = 1;',
            N'@lifecycle_state varchar(16) OUTPUT, @cache_ahead_recovery_required bit OUTPUT',
            @lifecycle_state = @preflight_lifecycle_state OUTPUT,
            @cache_ahead_recovery_required = @preflight_cache_ahead_recovery_required OUTPUT;
        IF @preflight_lifecycle_state IS NULL
        BEGIN
            THROW 50000, N'Completed dms.EffectiveSchema hash matches this DDL, but dms.DocumentCacheState singleton row is missing. Drop and recreate the database before re-provisioning.', 1;
        END
        IF NOT (
            (@preflight_lifecycle_state COLLATE Latin1_General_100_BIN2 = 'Disabled' AND DATALENGTH(@preflight_lifecycle_state) = 8)
            OR (@preflight_lifecycle_state COLLATE Latin1_General_100_BIN2 = 'Resetting' AND DATALENGTH(@preflight_lifecycle_state) = 9)
            OR (@preflight_lifecycle_state COLLATE Latin1_General_100_BIN2 = 'Rebuilding' AND DATALENGTH(@preflight_lifecycle_state) = 10)
            OR (@preflight_lifecycle_state COLLATE Latin1_General_100_BIN2 = 'Tracking' AND DATALENGTH(@preflight_lifecycle_state) = 8)
        )
        BEGIN
            THROW 50000, N'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value during provisioning preflight.', 1;
        END
        IF @preflight_cache_ahead_recovery_required IS NULL
        BEGIN
            THROW 50000, N'dms.DocumentCacheState.CacheAheadRecoveryRequired must not be null during provisioning preflight.', 1;
        END
    END
END

-- Preflight: reject known legacy DocumentCache artifacts before mutation
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dms.DocumentCache', N'U') AND name = N'Etag')
BEGIN
    THROW 50000, N'Known legacy artifact dms.DocumentCache.Etag was found. Drop and recreate the database before provisioning E18 DocumentCache schema.', 1;
END

IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'dms.DocumentCache', N'U') AND name = N'UX_DocumentCache_DocumentUuid')
OR EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dms.DocumentCache', N'U') AND name = N'UX_DocumentCache_DocumentUuid')
BEGIN
    THROW 50000, N'Known legacy artifact UX_DocumentCache_DocumentUuid was found. Drop and recreate the database before provisioning E18 DocumentCache schema.', 1;
END

IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dms.DocumentCache', N'U') AND name = N'IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt')
BEGIN
    THROW 50000, N'Known legacy artifact IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt was found. Drop and recreate the database before provisioning E18 DocumentCache schema.', 1;
END

-- ==========================================================
-- Phase 1: Schemas
-- ==========================================================

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'dms')
    EXEC('CREATE SCHEMA [dms]');

-- ==========================================================
-- Phase 3: Sequences
-- ==========================================================

IF NOT EXISTS (
    SELECT 1 FROM sys.sequences s
    JOIN sys.schemas sch ON s.schema_id = sch.schema_id
    WHERE sch.name = N'dms' AND s.name = N'ChangeVersionSequence'
)
CREATE SEQUENCE [dms].[ChangeVersionSequence] START WITH 1 CACHE 1000;

IF NOT EXISTS (
    SELECT 1 FROM sys.sequences s
    JOIN sys.schemas sch ON s.schema_id = sch.schema_id
    WHERE sch.name = N'dms' AND s.name = N'CollectionItemIdSequence'
)
CREATE SEQUENCE [dms].[CollectionItemIdSequence] START WITH 1 CACHE 1000;

-- ==========================================================
-- Phase 4: Functions and Types
-- ==========================================================

GO
CREATE OR ALTER FUNCTION [dms].[GetMaxChangeVersion]()
RETURNS bigint
AS
BEGIN
    DECLARE @Result bigint;
    SELECT @Result = CONVERT(bigint, seq.current_value) FROM sys.sequences seq
    INNER JOIN sys.schemas sch
    ON seq.schema_id = sch.schema_id
    WHERE seq.name = 'ChangeVersionSequence' AND sch.name = 'dms';
    RETURN @Result;
END;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.types t
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'dms'
      AND t.name = N'BigIntTable'
      AND t.is_table_type = 1
)
CREATE TYPE [dms].[BigIntTable] AS TABLE(
    [Id] bigint NOT NULL
);

IF NOT EXISTS (
    SELECT 1 FROM sys.types t
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'dms'
      AND t.name = N'UniqueIdentifierTable'
      AND t.is_table_type = 1
)
CREATE TYPE [dms].[UniqueIdentifierTable] AS TABLE(
    [Id] uniqueidentifier NOT NULL
);

-- ==========================================================
-- Phase 5: Tables (PK/UNIQUE/CHECK only, no cross-table FKs)
-- ==========================================================

IF OBJECT_ID(N'dms.DataStoreIdentity', N'U') IS NULL
CREATE TABLE [dms].[DataStoreIdentity]
(
    [DataStoreIdentitySingletonId] smallint NOT NULL,
    [SourceIdentity] uniqueidentifier NOT NULL,
    CONSTRAINT [PK_DataStoreIdentity] PRIMARY KEY CLUSTERED ([DataStoreIdentitySingletonId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_DataStoreIdentity_Singleton' AND parent_object_id = OBJECT_ID(N'dms.DataStoreIdentity')
)
ALTER TABLE [dms].[DataStoreIdentity]
ADD CONSTRAINT [CK_DataStoreIdentity_Singleton] CHECK ([DataStoreIdentitySingletonId] = 1);

IF OBJECT_ID(N'dms.Descriptor', N'U') IS NULL
CREATE TABLE [dms].[Descriptor]
(
    [DescriptorId] int IDENTITY(1,1) NOT NULL,
    [DocumentId] bigint NOT NULL,
    [ResourceKeyId] smallint NOT NULL,
    [Namespace] nvarchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [CodeValue] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [ShortDescription] nvarchar(75) NOT NULL,
    [Description] nvarchar(1024) NULL,
    [EffectiveBeginDate] date NULL,
    [EffectiveEndDate] date NULL,
    [Uri] AS ([Namespace] + N'#' + [CodeValue]),
    [UriLowered] AS LOWER(([Namespace] + N'#' + [CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS),
    [ContentVersion] bigint NOT NULL CONSTRAINT [DF_Descriptor_ContentVersion] DEFAULT 0,
    [ContentLastModifiedAt] datetime2(7) NOT NULL CONSTRAINT [DF_Descriptor_ContentLastModifiedAt] DEFAULT (sysutcdatetime()),
    [ContentCreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_Descriptor_ContentCreatedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_Descriptor] PRIMARY KEY CLUSTERED ([DescriptorId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UX_Descriptor_DocumentId' AND type = 'UQ' AND parent_object_id = OBJECT_ID(N'dms.Descriptor')
)
ALTER TABLE [dms].[Descriptor]
ADD CONSTRAINT [UX_Descriptor_DocumentId] UNIQUE ([DocumentId]);

IF OBJECT_ID(N'dms.Document', N'U') IS NULL
CREATE TABLE [dms].[Document]
(
    [DocumentId] bigint IDENTITY(1,1) NOT NULL,
    [DocumentUuid] uniqueidentifier NOT NULL,
    [ResourceKeyId] smallint NOT NULL,
    [CreatedByOwnershipTokenId] smallint NULL,
    [ContentVersion] bigint NOT NULL CONSTRAINT [DF_Document_ContentVersion] DEFAULT (NEXT VALUE FOR [dms].[ChangeVersionSequence]),
    CONSTRAINT [PK_Document] PRIMARY KEY CLUSTERED ([DocumentId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UX_Document_DocumentUuid' AND type = 'UQ' AND parent_object_id = OBJECT_ID(N'dms.Document')
)
ALTER TABLE [dms].[Document]
ADD CONSTRAINT [UX_Document_DocumentUuid] UNIQUE ([DocumentUuid]);

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UX_Document_DocumentId_ResourceKeyId' AND type = 'UQ' AND parent_object_id = OBJECT_ID(N'dms.Document')
)
ALTER TABLE [dms].[Document]
ADD CONSTRAINT [UX_Document_DocumentId_ResourceKeyId] UNIQUE ([DocumentId], [ResourceKeyId]);

IF OBJECT_ID(N'dms.DocumentCache', N'U') IS NULL
CREATE TABLE [dms].[DocumentCache]
(
    [DocumentId] bigint NOT NULL,
    [DocumentUuid] uniqueidentifier NOT NULL,
    [ProjectName] nvarchar(256) NOT NULL,
    [ResourceName] nvarchar(256) NOT NULL,
    [ResourceVersion] nvarchar(32) NOT NULL,
    [ContentVersion] bigint NOT NULL,
    [StreamEtag] varchar(64) NOT NULL,
    [LastModifiedAt] datetime2(7) NOT NULL,
    [ContentCreatedAt] datetime2(7) NOT NULL,
    [DocumentJson] json NOT NULL,
    [ComputedAt] datetime2(7) NOT NULL CONSTRAINT [DF_DocumentCache_ComputedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_DocumentCache] PRIMARY KEY CLUSTERED ([DocumentId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_DocumentCache_IsJsonObject' AND parent_object_id = OBJECT_ID(N'dms.DocumentCache')
)
ALTER TABLE [dms].[DocumentCache]
ADD CONSTRAINT [CK_DocumentCache_IsJsonObject] CHECK (ISJSON([DocumentJson], OBJECT) = 1);

IF OBJECT_ID(N'dms.DocumentCacheState', N'U') IS NULL
CREATE TABLE [dms].[DocumentCacheState]
(
    [StateId] smallint NOT NULL,
    [ProjectionLifecycleState] varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [CacheAheadRecoveryRequired] bit NOT NULL,
    CONSTRAINT [PK_DocumentCacheState] PRIMARY KEY CLUSTERED ([StateId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_DocumentCacheState_Singleton' AND parent_object_id = OBJECT_ID(N'dms.DocumentCacheState')
)
ALTER TABLE [dms].[DocumentCacheState]
ADD CONSTRAINT [CK_DocumentCacheState_Singleton] CHECK ([StateId] = 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_DocumentCacheState_Lifecycle' AND parent_object_id = OBJECT_ID(N'dms.DocumentCacheState')
)
ALTER TABLE [dms].[DocumentCacheState]
ADD CONSTRAINT [CK_DocumentCacheState_Lifecycle] CHECK (([ProjectionLifecycleState] = 'Disabled' AND DATALENGTH([ProjectionLifecycleState]) = 8) OR ([ProjectionLifecycleState] = 'Resetting' AND DATALENGTH([ProjectionLifecycleState]) = 9) OR ([ProjectionLifecycleState] = 'Rebuilding' AND DATALENGTH([ProjectionLifecycleState]) = 10) OR ([ProjectionLifecycleState] = 'Tracking' AND DATALENGTH([ProjectionLifecycleState]) = 8));

IF OBJECT_ID(N'dms.DocumentProjectionWork', N'U') IS NULL
CREATE TABLE [dms].[DocumentProjectionWork]
(
    [DocumentId] bigint NOT NULL,
    [RequiredContentVersion] bigint NOT NULL,
    [FirstEnqueuedAt] datetime2(7) NOT NULL,
    [LastEnqueuedAt] datetime2(7) NOT NULL,
    CONSTRAINT [PK_DocumentProjectionWork] PRIMARY KEY CLUSTERED ([DocumentId])
);

IF OBJECT_ID(N'dms.EffectiveSchema', N'U') IS NULL
CREATE TABLE [dms].[EffectiveSchema]
(
    [EffectiveSchemaSingletonId] smallint NOT NULL,
    [ApiSchemaFormatVersion] nvarchar(64) NOT NULL,
    [EffectiveSchemaHash] nvarchar(64) NOT NULL,
    [ResourceKeyCount] smallint NOT NULL,
    [ResourceKeySeedHash] binary(32) NOT NULL,
    [AppliedAt] datetime2(7) NOT NULL CONSTRAINT [DF_EffectiveSchema_AppliedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_EffectiveSchema] PRIMARY KEY CLUSTERED ([EffectiveSchemaSingletonId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_EffectiveSchema_Singleton' AND parent_object_id = OBJECT_ID(N'dms.EffectiveSchema')
)
ALTER TABLE [dms].[EffectiveSchema]
ADD CONSTRAINT [CK_EffectiveSchema_Singleton] CHECK ([EffectiveSchemaSingletonId] = 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_EffectiveSchema_ApiSchemaFormatVersion_NotBlank' AND parent_object_id = OBJECT_ID(N'dms.EffectiveSchema')
)
ALTER TABLE [dms].[EffectiveSchema]
ADD CONSTRAINT [CK_EffectiveSchema_ApiSchemaFormatVersion_NotBlank] CHECK (LEN(LTRIM(RTRIM([ApiSchemaFormatVersion]))) > 0);

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UX_EffectiveSchema_EffectiveSchemaHash' AND type = 'UQ' AND parent_object_id = OBJECT_ID(N'dms.EffectiveSchema')
)
ALTER TABLE [dms].[EffectiveSchema]
ADD CONSTRAINT [UX_EffectiveSchema_EffectiveSchemaHash] UNIQUE ([EffectiveSchemaHash]);

IF OBJECT_ID(N'[dms].[MssqlPhysicalSchema]', N'U') IS NULL
BEGIN
    CREATE TABLE [dms].[MssqlPhysicalSchema]
    (
        [SingletonId] smallint NOT NULL,
        [MssqlPhysicalSchemaVersion] varchar(2) NOT NULL,
        CONSTRAINT [PK_MssqlPhysicalSchema] PRIMARY KEY CLUSTERED ([SingletonId]),
        CONSTRAINT [CK_MssqlPhysicalSchema_Singleton] CHECK ([SingletonId] = 1)
    );

    INSERT INTO [dms].[MssqlPhysicalSchema] ([SingletonId], [MssqlPhysicalSchemaVersion])
    VALUES (1, N'v2');
END;

IF OBJECT_ID(N'dms.RepresentationRestampOperation', N'U') IS NULL
CREATE TABLE [dms].[RepresentationRestampOperation]
(
    [OperationId] uniqueidentifier NOT NULL,
    [ContractVersion] int NOT NULL,
    [TenantKey] nvarchar(256) NOT NULL,
    [DataStoreId] bigint NOT NULL,
    [PhysicalSourceFingerprint] nvarchar(71) NOT NULL,
    [ScopeJson] nvarchar(max) NOT NULL,
    [Reason] nvarchar(1024) NOT NULL,
    [Mode] nvarchar(8) NOT NULL,
    [PreRestampBoundary] bigint NOT NULL,
    [PreviewDocumentCount] bigint NOT NULL,
    [CommittedDocumentCount] bigint NOT NULL,
    [State] nvarchar(10) NOT NULL,
    [CreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_RepresentationRestampOperation_CreatedAt] DEFAULT (sysutcdatetime()),
    [UpdatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_RepresentationRestampOperation_UpdatedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_RepresentationRestampOperation] PRIMARY KEY CLUSTERED ([OperationId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_RepresentationRestampOperation_ContractVersion' AND parent_object_id = OBJECT_ID(N'dms.RepresentationRestampOperation')
)
ALTER TABLE [dms].[RepresentationRestampOperation]
ADD CONSTRAINT [CK_RepresentationRestampOperation_ContractVersion] CHECK ([ContractVersion] = 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_RepresentationRestampOperation_Mode' AND parent_object_id = OBJECT_ID(N'dms.RepresentationRestampOperation')
)
ALTER TABLE [dms].[RepresentationRestampOperation]
ADD CONSTRAINT [CK_RepresentationRestampOperation_Mode] CHECK (([Mode] COLLATE Latin1_General_100_BIN2 = 'Tracking' AND DATALENGTH([Mode]) = 16) OR ([Mode] COLLATE Latin1_General_100_BIN2 = 'Disabled' AND DATALENGTH([Mode]) = 16));

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_RepresentationRestampOperation_State' AND parent_object_id = OBJECT_ID(N'dms.RepresentationRestampOperation')
)
ALTER TABLE [dms].[RepresentationRestampOperation]
ADD CONSTRAINT [CK_RepresentationRestampOperation_State] CHECK (([State] COLLATE Latin1_General_100_BIN2 = 'Draft' AND DATALENGTH([State]) = 10) OR ([State] COLLATE Latin1_General_100_BIN2 = 'Incomplete' AND DATALENGTH([State]) = 20) OR ([State] COLLATE Latin1_General_100_BIN2 = 'Completed' AND DATALENGTH([State]) = 18));

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_RepresentationRestampOperation_NonNegativeCounts' AND parent_object_id = OBJECT_ID(N'dms.RepresentationRestampOperation')
)
ALTER TABLE [dms].[RepresentationRestampOperation]
ADD CONSTRAINT [CK_RepresentationRestampOperation_NonNegativeCounts] CHECK ([PreRestampBoundary] >= 0 AND [PreviewDocumentCount] >= 0 AND [CommittedDocumentCount] >= 0);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_RepresentationRestampOperation_CommittedCount' AND parent_object_id = OBJECT_ID(N'dms.RepresentationRestampOperation')
)
ALTER TABLE [dms].[RepresentationRestampOperation]
ADD CONSTRAINT [CK_RepresentationRestampOperation_CommittedCount] CHECK ([CommittedDocumentCount] <= [PreviewDocumentCount]);

IF OBJECT_ID(N'dms.ResourceKey', N'U') IS NULL
CREATE TABLE [dms].[ResourceKey]
(
    [ResourceKeyId] smallint NOT NULL,
    [ProjectName] nvarchar(256) NOT NULL,
    [ResourceName] nvarchar(256) NOT NULL,
    [ResourceVersion] nvarchar(32) NOT NULL,
    CONSTRAINT [PK_ResourceKey] PRIMARY KEY CLUSTERED ([ResourceKeyId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UX_ResourceKey_ProjectName_ResourceName' AND type = 'UQ' AND parent_object_id = OBJECT_ID(N'dms.ResourceKey')
)
ALTER TABLE [dms].[ResourceKey]
ADD CONSTRAINT [UX_ResourceKey_ProjectName_ResourceName] UNIQUE ([ProjectName], [ResourceName]);

IF OBJECT_ID(N'dms.SchemaComponent', N'U') IS NULL
CREATE TABLE [dms].[SchemaComponent]
(
    [EffectiveSchemaHash] nvarchar(64) NOT NULL,
    [ProjectEndpointName] nvarchar(128) NOT NULL,
    [ProjectName] nvarchar(256) NOT NULL,
    [ProjectVersion] nvarchar(32) NOT NULL,
    [IsExtensionProject] bit NOT NULL,
    CONSTRAINT [PK_SchemaComponent] PRIMARY KEY CLUSTERED ([EffectiveSchemaHash], [ProjectEndpointName])
);

-- ==========================================================
-- Phase 6: Foreign Keys
-- ==========================================================

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_Descriptor_DocumentResourceKey' AND parent_object_id = OBJECT_ID(N'dms.Descriptor')
)
ALTER TABLE [dms].[Descriptor]
ADD CONSTRAINT [FK_Descriptor_DocumentResourceKey]
FOREIGN KEY ([DocumentId], [ResourceKeyId])
REFERENCES [dms].[Document] ([DocumentId], [ResourceKeyId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_Document_ResourceKey' AND parent_object_id = OBJECT_ID(N'dms.Document')
)
ALTER TABLE [dms].[Document]
ADD CONSTRAINT [FK_Document_ResourceKey]
FOREIGN KEY ([ResourceKeyId])
REFERENCES [dms].[ResourceKey] ([ResourceKeyId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_DocumentCache_Document' AND parent_object_id = OBJECT_ID(N'dms.DocumentCache')
)
ALTER TABLE [dms].[DocumentCache]
ADD CONSTRAINT [FK_DocumentCache_Document]
FOREIGN KEY ([DocumentId])
REFERENCES [dms].[Document] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_DocumentProjectionWork_Document' AND parent_object_id = OBJECT_ID(N'dms.DocumentProjectionWork')
)
ALTER TABLE [dms].[DocumentProjectionWork]
ADD CONSTRAINT [FK_DocumentProjectionWork_Document]
FOREIGN KEY ([DocumentId])
REFERENCES [dms].[Document] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchemaComponent_EffectiveSchemaHash' AND parent_object_id = OBJECT_ID(N'dms.SchemaComponent')
)
ALTER TABLE [dms].[SchemaComponent]
ADD CONSTRAINT [FK_SchemaComponent_EffectiveSchemaHash]
FOREIGN KEY ([EffectiveSchemaHash])
REFERENCES [dms].[EffectiveSchema] ([EffectiveSchemaHash])
ON DELETE CASCADE
ON UPDATE NO ACTION;

-- ==========================================================
-- Phase 7: Indexes
-- ==========================================================

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'dms' AND t.name = N'Descriptor' AND i.name = N'IX_Descriptor_ResourceKeyId_DocumentId'
)
CREATE INDEX [IX_Descriptor_ResourceKeyId_DocumentId] ON [dms].[Descriptor] ([ResourceKeyId], [DocumentId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'dms' AND t.name = N'Descriptor' AND i.name = N'UX_Descriptor_UriLowered_ResourceKeyId'
)
CREATE UNIQUE INDEX [UX_Descriptor_UriLowered_ResourceKeyId] ON [dms].[Descriptor] ([UriLowered], [ResourceKeyId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'dms' AND t.name = N'Document' AND i.name = N'IX_Document_CreatedByOwnershipTokenId'
)
CREATE INDEX [IX_Document_CreatedByOwnershipTokenId] ON [dms].[Document] ([CreatedByOwnershipTokenId]) WHERE [CreatedByOwnershipTokenId] IS NOT NULL;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'dms' AND t.name = N'DocumentProjectionWork' AND i.name = N'IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId'
)
CREATE INDEX [IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId] ON [dms].[DocumentProjectionWork] ([FirstEnqueuedAt], [DocumentId]);

-- ==========================================================
-- Phase 8: Triggers
-- ==========================================================

GO
CREATE OR ALTER TRIGGER [dms].[TR_Descriptor_Stamp_Document]
ON [dms].[Descriptor]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @stamped TABLE (
        [DocumentId] bigint NOT NULL PRIMARY KEY,
        [ContentVersion] bigint NOT NULL
    );
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    INSERT INTO @stamped ([DocumentId], [ContentVersion])
    SELECT d.[DocumentId], d.[ContentVersion]
    FROM [dms].[Document] d
    INNER JOIN inserted i ON d.[DocumentId] = i.[DocumentId]
    LEFT JOIN deleted del ON del.[DescriptorId] = i.[DescriptorId]
    WHERE del.[DescriptorId] IS NULL;
    IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE([Namespace]) OR UPDATE([CodeValue]) OR UPDATE([ShortDescription]) OR UPDATE([Description]) OR UPDATE([EffectiveBeginDate]) OR UPDATE([EffectiveEndDate]))
    BEGIN
        ;WITH affectedDocs AS (
            SELECT i.[DocumentId]
            FROM inserted i
            LEFT JOIN deleted del ON del.[DescriptorId] = i.[DescriptorId]
            WHERE del.[DescriptorId] IS NOT NULL AND ((CAST(i.[Namespace] AS varbinary(max)) <> CAST(del.[Namespace] AS varbinary(max)) OR (i.[Namespace] IS NULL AND del.[Namespace] IS NOT NULL) OR (i.[Namespace] IS NOT NULL AND del.[Namespace] IS NULL)) OR (CAST(i.[CodeValue] AS varbinary(max)) <> CAST(del.[CodeValue] AS varbinary(max)) OR (i.[CodeValue] IS NULL AND del.[CodeValue] IS NOT NULL) OR (i.[CodeValue] IS NOT NULL AND del.[CodeValue] IS NULL)) OR (CAST(i.[ShortDescription] AS varbinary(max)) <> CAST(del.[ShortDescription] AS varbinary(max)) OR (i.[ShortDescription] IS NULL AND del.[ShortDescription] IS NOT NULL) OR (i.[ShortDescription] IS NOT NULL AND del.[ShortDescription] IS NULL)) OR (CAST(i.[Description] AS varbinary(max)) <> CAST(del.[Description] AS varbinary(max)) OR (i.[Description] IS NULL AND del.[Description] IS NOT NULL) OR (i.[Description] IS NOT NULL AND del.[Description] IS NULL)) OR (i.[EffectiveBeginDate] <> del.[EffectiveBeginDate] OR (i.[EffectiveBeginDate] IS NULL AND del.[EffectiveBeginDate] IS NOT NULL) OR (i.[EffectiveBeginDate] IS NOT NULL AND del.[EffectiveBeginDate] IS NULL)) OR (i.[EffectiveEndDate] <> del.[EffectiveEndDate] OR (i.[EffectiveEndDate] IS NULL AND del.[EffectiveEndDate] IS NOT NULL) OR (i.[EffectiveEndDate] IS NOT NULL AND del.[EffectiveEndDate] IS NULL)))
            UNION ALL
            SELECT del.[DocumentId]
            FROM deleted del
            LEFT JOIN inserted i ON i.[DescriptorId] = del.[DescriptorId]
            WHERE i.[DescriptorId] IS NULL
        )
        UPDATE d
        SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
        OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped
        FROM [dms].[Document] d
        INNER JOIN affectedDocs a ON d.[DocumentId] = a.[DocumentId];
        SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
    END
    IF EXISTS (SELECT 1 FROM @stamped)
    BEGIN
        DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
        DECLARE @stampedAt datetime2(7);
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF EXISTS (SELECT 1 FROM deleted)
        BEGIN
            UPDATE r
            SET r.[ContentVersion] = s.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM [dms].[Descriptor] r WITH (FORCESEEK)
            INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];
        END
        ELSE
        BEGIN
            UPDATE r
            SET r.[ContentVersion] = s.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt,
                r.[ContentCreatedAt] = @stampedAt
            FROM [dms].[Descriptor] r WITH (FORCESEEK)
            INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];
        END
    END
DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
BEGIN
    RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
END;
END;
GO

GO
CREATE OR ALTER TRIGGER [dms].[TR_Document_EnqueueProjectionWork]
ON [dms].[Document]
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @lifecycleState varchar(16);
    SELECT @lifecycleState = [ProjectionLifecycleState]
    FROM [dms].[DocumentCacheState]
    WHERE [StateId] = 1;

    IF @lifecycleState IS NULL
    BEGIN
        THROW 50000, N'dms.DocumentCacheState singleton row is missing or unreadable for projection enqueue.', 1;
    END

    IF NOT (
        (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Disabled' AND DATALENGTH(@lifecycleState) = 8)
        OR (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Resetting' AND DATALENGTH(@lifecycleState) = 9)
        OR (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Rebuilding' AND DATALENGTH(@lifecycleState) = 10)
        OR (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Tracking' AND DATALENGTH(@lifecycleState) = 8)
    )
    BEGIN
        THROW 50000, N'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value for projection enqueue.', 1;
    END

    IF @lifecycleState COLLATE Latin1_General_100_BIN2 = 'Disabled' AND DATALENGTH(@lifecycleState) = 8
    BEGIN
        RETURN;
    END

    DECLARE @required TABLE (
        [DocumentId] bigint NOT NULL PRIMARY KEY,
        [RequiredContentVersion] bigint NOT NULL
    );

    INSERT INTO @required ([DocumentId], [RequiredContentVersion])
    SELECT i.[DocumentId], MAX(i.[ContentVersion])
    FROM inserted i
    LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
    WHERE del.[DocumentId] IS NULL OR i.[ContentVersion] <> del.[ContentVersion]
    GROUP BY i.[DocumentId];

    DECLARE @enqueuedAt datetime2(7) = SYSUTCDATETIME();

    UPDATE work
    SET work.[RequiredContentVersion] = req.[RequiredContentVersion],
        work.[LastEnqueuedAt] = @enqueuedAt
    FROM @required req
    INNER LOOP JOIN [dms].[DocumentProjectionWork] work WITH (UPDLOCK, ROWLOCK) ON work.[DocumentId] = req.[DocumentId]
    WHERE work.[RequiredContentVersion] < req.[RequiredContentVersion]
    OPTION (FORCE ORDER);

    INSERT INTO [dms].[DocumentProjectionWork] ([DocumentId], [RequiredContentVersion], [FirstEnqueuedAt], [LastEnqueuedAt])
    SELECT req.[DocumentId], req.[RequiredContentVersion], @enqueuedAt, @enqueuedAt
    FROM @required req
    WHERE NOT EXISTS (
        SELECT 1
        FROM [dms].[DocumentProjectionWork] work WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
        WHERE work.[DocumentId] = req.[DocumentId]
    );
END;
GO

GO
CREATE OR ALTER TRIGGER [dms].[TR_DocumentCache_ValidateDocumentUuid]
ON [dms].[DocumentCache]
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (
        SELECT 1
        FROM inserted i
        INNER JOIN [dms].[Document] d ON d.[DocumentId] = i.[DocumentId]
        WHERE i.[DocumentUuid] <> d.[DocumentUuid]
    )
    BEGIN
        THROW 50000, N'dms.DocumentCache.DocumentUuid diverges from the owning dms.Document row.', 1;
    END
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'edfi')
    EXEC('CREATE SCHEMA [edfi]');
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'sample')
    EXEC('CREATE SCHEMA [sample]');
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'tracked_changes_edfi')
    EXEC('CREATE SCHEMA [tracked_changes_edfi]');

IF OBJECT_ID(N'edfi.Program', N'U') IS NULL
CREATE TABLE [edfi].[Program]
(
    [DocumentId] bigint NOT NULL,
    [ContentCreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_Program_ContentCreatedAt] DEFAULT (sysutcdatetime()),
    [ContentLastModifiedAt] datetime2(7) NOT NULL CONSTRAINT [DF_Program_ContentLastModifiedAt] DEFAULT (sysutcdatetime()),
    [ContentVersion] bigint NOT NULL CONSTRAINT [DF_Program_ContentVersion] DEFAULT 0,
    [ProgramName] nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    CONSTRAINT [PK_Program] PRIMARY KEY ([DocumentId]),
    CONSTRAINT [UX_Program_NK] UNIQUE ([ProgramName]),
    CONSTRAINT [UX_Program_RefKey] UNIQUE ([ProgramName], [DocumentId])
);

IF OBJECT_ID(N'edfi.School', N'U') IS NULL
CREATE TABLE [edfi].[School]
(
    [DocumentId] bigint NOT NULL,
    [ContentCreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_School_ContentCreatedAt] DEFAULT (sysutcdatetime()),
    [ContentLastModifiedAt] datetime2(7) NOT NULL CONSTRAINT [DF_School_ContentLastModifiedAt] DEFAULT (sysutcdatetime()),
    [ContentVersion] bigint NOT NULL CONSTRAINT [DF_School_ContentVersion] DEFAULT 0,
    [SchoolId] int NOT NULL,
    CONSTRAINT [PK_School] PRIMARY KEY ([DocumentId]),
    CONSTRAINT [UX_School_NK] UNIQUE ([SchoolId])
);

IF OBJECT_ID(N'sample.SchoolExtension', N'U') IS NULL
CREATE TABLE [sample].[SchoolExtension]
(
    [DocumentId] bigint NOT NULL,
    [CampusCode] nvarchar(20) NULL,
    CONSTRAINT [PK_SchoolExtension] PRIMARY KEY ([DocumentId])
);

IF OBJECT_ID(N'sample.SchoolExtensionAddress', N'U') IS NULL
CREATE TABLE [sample].[SchoolExtensionAddress]
(
    [BaseCollectionItemId] bigint NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [Zone] nvarchar(20) NULL,
    CONSTRAINT [PK_SchoolExtensionAddress] PRIMARY KEY ([BaseCollectionItemId]),
    CONSTRAINT [UX_SchoolExtensionAddress_BaseCollectionItemId_School_DocumentId] UNIQUE ([BaseCollectionItemId], [School_DocumentId])
);

IF OBJECT_ID(N'sample.SchoolExtensionIntervention', N'U') IS NULL
CREATE TABLE [sample].[SchoolExtensionIntervention]
(
    [CollectionItemId] bigint NOT NULL DEFAULT (NEXT VALUE FOR [dms].[CollectionItemIdSequence]),
    [Ordinal] int NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [InterventionCode] nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    CONSTRAINT [PK_SchoolExtensionIntervention] PRIMARY KEY NONCLUSTERED ([CollectionItemId]),
    CONSTRAINT [UX_SchoolExtensionIntervention_CollectionItemId_School_DocumentId] UNIQUE ([CollectionItemId], [School_DocumentId]),
    CONSTRAINT [UX_SchoolExtensionIntervention_InterventionCode_School_DocumentId] UNIQUE ([School_DocumentId], [InterventionCode]),
    CONSTRAINT [UX_SchoolExtensionIntervention_Ordinal_School_DocumentId] UNIQUE CLUSTERED ([School_DocumentId], [Ordinal])
);

IF OBJECT_ID(N'edfi.SchoolAddress', N'U') IS NULL
CREATE TABLE [edfi].[SchoolAddress]
(
    [CollectionItemId] bigint NOT NULL DEFAULT (NEXT VALUE FOR [dms].[CollectionItemIdSequence]),
    [Ordinal] int NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [City] nvarchar(30) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    CONSTRAINT [PK_SchoolAddress] PRIMARY KEY NONCLUSTERED ([CollectionItemId]),
    CONSTRAINT [UX_SchoolAddress_City_School_DocumentId] UNIQUE ([School_DocumentId], [City]),
    CONSTRAINT [UX_SchoolAddress_CollectionItemId_School_DocumentId] UNIQUE ([CollectionItemId], [School_DocumentId]),
    CONSTRAINT [UX_SchoolAddress_Ordinal_School_DocumentId] UNIQUE CLUSTERED ([School_DocumentId], [Ordinal])
);

IF OBJECT_ID(N'sample.SchoolExtensionAddressSponsorReference', N'U') IS NULL
CREATE TABLE [sample].[SchoolExtensionAddressSponsorReference]
(
    [CollectionItemId] bigint NOT NULL DEFAULT (NEXT VALUE FOR [dms].[CollectionItemIdSequence]),
    [BaseCollectionItemId] bigint NOT NULL,
    [Ordinal] int NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [Program_DocumentId] bigint NULL,
    [Program_ProgramName] nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    CONSTRAINT [PK_SchoolExtensionAddressSponsorReference] PRIMARY KEY NONCLUSTERED ([CollectionItemId]),
    CONSTRAINT [UX_SchoolExtensionAddressSponsorReference_BaseCollectionItemId_Ordinal] UNIQUE CLUSTERED ([School_DocumentId], [BaseCollectionItemId], [Ordinal]),
    CONSTRAINT [UX_SchoolExtensionAddressSponsorReference_BaseCollectionItemId_Program_DocumentId] UNIQUE ([BaseCollectionItemId], [Program_DocumentId]),
    CONSTRAINT [CK_SchoolExtensionAddressSponsorReference_Program_AllNone] CHECK (([Program_DocumentId] IS NULL AND [Program_ProgramName] IS NULL) OR ([Program_DocumentId] IS NOT NULL AND [Program_ProgramName] IS NOT NULL))
);

IF OBJECT_ID(N'sample.SchoolExtensionInterventionVisit', N'U') IS NULL
CREATE TABLE [sample].[SchoolExtensionInterventionVisit]
(
    [CollectionItemId] bigint NOT NULL DEFAULT (NEXT VALUE FOR [dms].[CollectionItemIdSequence]),
    [Ordinal] int NOT NULL,
    [ParentCollectionItemId] bigint NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [VisitCode] nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    CONSTRAINT [PK_SchoolExtensionInterventionVisit] PRIMARY KEY NONCLUSTERED ([CollectionItemId]),
    CONSTRAINT [UX_SchoolExtensionInterventionVisit_Ordinal_ParentCollectionItemId] UNIQUE CLUSTERED ([School_DocumentId], [ParentCollectionItemId], [Ordinal]),
    CONSTRAINT [UX_SchoolExtensionInterventionVisit_ParentCollectionItemId_VisitCode] UNIQUE ([ParentCollectionItemId], [VisitCode])
);

IF OBJECT_ID(N'edfi.SchoolAddressPeriod', N'U') IS NULL
CREATE TABLE [edfi].[SchoolAddressPeriod]
(
    [CollectionItemId] bigint NOT NULL DEFAULT (NEXT VALUE FOR [dms].[CollectionItemIdSequence]),
    [Ordinal] int NOT NULL,
    [ParentCollectionItemId] bigint NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [PeriodName] nvarchar(30) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    CONSTRAINT [PK_SchoolAddressPeriod] PRIMARY KEY NONCLUSTERED ([CollectionItemId]),
    CONSTRAINT [UX_SchoolAddressPeriod_Ordinal_ParentCollectionItemId] UNIQUE CLUSTERED ([School_DocumentId], [ParentCollectionItemId], [Ordinal]),
    CONSTRAINT [UX_SchoolAddressPeriod_ParentCollectionItemId_PeriodName] UNIQUE ([ParentCollectionItemId], [PeriodName])
);

IF OBJECT_ID(N'tracked_changes_edfi.Program', N'U') IS NULL
CREATE TABLE [tracked_changes_edfi].[Program]
(
    [OldProgramName] nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
    [NewProgramName] nvarchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
    [Id] uniqueidentifier NOT NULL,
    [ChangeVersion] bigint NOT NULL,
    [DocumentId] bigint NOT NULL,
    [CreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_tracked_changes_edfi_Program_CreatedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_tracked_changes_edfi_Program] PRIMARY KEY CLUSTERED ([ChangeVersion])
);

IF OBJECT_ID(N'tracked_changes_edfi.School', N'U') IS NULL
CREATE TABLE [tracked_changes_edfi].[School]
(
    [OldSchoolId] int NOT NULL,
    [NewSchoolId] int NULL,
    [Id] uniqueidentifier NOT NULL,
    [ChangeVersion] bigint NOT NULL,
    [DocumentId] bigint NOT NULL,
    [CreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_tracked_changes_edfi_School_CreatedAt] DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_tracked_changes_edfi_School] PRIMARY KEY CLUSTERED ([ChangeVersion])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_Program_Document' AND parent_object_id = OBJECT_ID(N'edfi.Program')
)
ALTER TABLE [edfi].[Program]
ADD CONSTRAINT [FK_Program_Document]
FOREIGN KEY ([DocumentId])
REFERENCES [dms].[Document] ([DocumentId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_School_Document' AND parent_object_id = OBJECT_ID(N'edfi.School')
)
ALTER TABLE [edfi].[School]
ADD CONSTRAINT [FK_School_Document]
FOREIGN KEY ([DocumentId])
REFERENCES [dms].[Document] ([DocumentId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolExtension_School' AND parent_object_id = OBJECT_ID(N'sample.SchoolExtension')
)
ALTER TABLE [sample].[SchoolExtension]
ADD CONSTRAINT [FK_SchoolExtension_School]
FOREIGN KEY ([DocumentId])
REFERENCES [edfi].[School] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolExtensionAddress_SchoolAddress' AND parent_object_id = OBJECT_ID(N'sample.SchoolExtensionAddress')
)
ALTER TABLE [sample].[SchoolExtensionAddress]
ADD CONSTRAINT [FK_SchoolExtensionAddress_SchoolAddress]
FOREIGN KEY ([BaseCollectionItemId], [School_DocumentId])
REFERENCES [edfi].[SchoolAddress] ([CollectionItemId], [School_DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolExtensionIntervention_SchoolExtension' AND parent_object_id = OBJECT_ID(N'sample.SchoolExtensionIntervention')
)
ALTER TABLE [sample].[SchoolExtensionIntervention]
ADD CONSTRAINT [FK_SchoolExtensionIntervention_SchoolExtension]
FOREIGN KEY ([School_DocumentId])
REFERENCES [sample].[SchoolExtension] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolAddress_School' AND parent_object_id = OBJECT_ID(N'edfi.SchoolAddress')
)
ALTER TABLE [edfi].[SchoolAddress]
ADD CONSTRAINT [FK_SchoolAddress_School]
FOREIGN KEY ([School_DocumentId])
REFERENCES [edfi].[School] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolExtensionAddressSponsorReference_Program_RefKey' AND parent_object_id = OBJECT_ID(N'sample.SchoolExtensionAddressSponsorReference')
)
ALTER TABLE [sample].[SchoolExtensionAddressSponsorReference]
ADD CONSTRAINT [FK_SchoolExtensionAddressSponsorReference_Program_RefKey]
FOREIGN KEY ([Program_ProgramName], [Program_DocumentId])
REFERENCES [edfi].[Program] ([ProgramName], [DocumentId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolExtensionAddressSponsorReference_SchoolExtensionAddress' AND parent_object_id = OBJECT_ID(N'sample.SchoolExtensionAddressSponsorReference')
)
ALTER TABLE [sample].[SchoolExtensionAddressSponsorReference]
ADD CONSTRAINT [FK_SchoolExtensionAddressSponsorReference_SchoolExtensionAddress]
FOREIGN KEY ([BaseCollectionItemId], [School_DocumentId])
REFERENCES [sample].[SchoolExtensionAddress] ([BaseCollectionItemId], [School_DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolExtensionInterventionVisit_SchoolExtensionIntervention' AND parent_object_id = OBJECT_ID(N'sample.SchoolExtensionInterventionVisit')
)
ALTER TABLE [sample].[SchoolExtensionInterventionVisit]
ADD CONSTRAINT [FK_SchoolExtensionInterventionVisit_SchoolExtensionIntervention]
FOREIGN KEY ([ParentCollectionItemId], [School_DocumentId])
REFERENCES [sample].[SchoolExtensionIntervention] ([CollectionItemId], [School_DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_SchoolAddressPeriod_SchoolAddress' AND parent_object_id = OBJECT_ID(N'edfi.SchoolAddressPeriod')
)
ALTER TABLE [edfi].[SchoolAddressPeriod]
ADD CONSTRAINT [FK_SchoolAddressPeriod_SchoolAddress]
FOREIGN KEY ([ParentCollectionItemId], [School_DocumentId])
REFERENCES [edfi].[SchoolAddress] ([CollectionItemId], [School_DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'edfi' AND t.name = N'Program' AND i.name = N'IX_Program_ContentVersion'
)
CREATE INDEX [IX_Program_ContentVersion] ON [edfi].[Program] ([ContentVersion]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'edfi' AND t.name = N'School' AND i.name = N'IX_School_ContentVersion'
)
CREATE INDEX [IX_School_ContentVersion] ON [edfi].[School] ([ContentVersion]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'sample' AND t.name = N'SchoolExtensionAddress' AND i.name = N'IX_SchoolExtensionAddress_School_DocumentId_BaseCollectionItemId'
)
CREATE INDEX [IX_SchoolExtensionAddress_School_DocumentId_BaseCollectionItemId] ON [sample].[SchoolExtensionAddress] ([School_DocumentId], [BaseCollectionItemId]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'sample' AND t.name = N'SchoolExtensionAddressSponsorReference' AND i.name = N'IX_SchoolExtensionAddressSponsorReference_Program_ProgramName_Program_DocumentId'
)
CREATE INDEX [IX_SchoolExtensionAddressSponsorReference_Program_ProgramName_Program_DocumentId] ON [sample].[SchoolExtensionAddressSponsorReference] ([Program_ProgramName], [Program_DocumentId]);

GO
CREATE OR ALTER TRIGGER [edfi].[TR_Program_Stamp]
ON [edfi].[Program]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [DocumentId] <> @writerDocumentId OR [DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
    IF NOT EXISTS (SELECT 1 FROM deleted)
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF (SELECT COUNT(*) FROM inserted) = 1
        BEGIN
            SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM [dms].[Document] WHERE [DocumentId] = (SELECT [DocumentId] FROM inserted);
            EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
        END
        UPDATE r
        SET r.[ContentVersion] = d.[ContentVersion],
            r.[ContentCreatedAt] = @stampedAt,
            r.[ContentLastModifiedAt] = @stampedAt
        FROM inserted a
        INNER LOOP JOIN [edfi].[Program] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
        INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
        OPTION (FORCE ORDER);
    END
    ELSE IF NOT EXISTS (SELECT 1 FROM inserted)
    BEGIN
        UPDATE d
        SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
        FROM deleted del
        INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = del.[DocumentId]
        OPTION (FORCE ORDER);
        SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
        INSERT INTO [tracked_changes_edfi].[Program] (
            [OldProgramName],
            [Id],
            [ChangeVersion],
            [DocumentId]
        )
        SELECT
            del.[ProgramName],
            doc.[DocumentUuid],
            doc.[ContentVersion],
            del.[DocumentId]
        FROM deleted del
        INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = del.[DocumentId];
        SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();
    END
    ELSE
    BEGIN
        IF NOT (UPDATE([DocumentId]) OR UPDATE([ProgramName]))
            RETURN;
        DECLARE @keyChanges int;
        SELECT @keyChanges = COUNT(*) FROM inserted i INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId] AND ((CAST(i.[ProgramName] AS varbinary(max)) <> CAST(del.[ProgramName] AS varbinary(max)) OR (i.[ProgramName] IS NULL AND del.[ProgramName] IS NOT NULL) OR (i.[ProgramName] IS NOT NULL AND del.[ProgramName] IS NULL)));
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
                AND @keyChanges = 0
                AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
                RETURN;
        END
        DECLARE @firstDocumentId bigint;
        DECLARE @lastDocumentId bigint;
        SELECT @firstDocumentId = MIN(a.[DocumentId]), @lastDocumentId = MAX(a.[DocumentId])
        FROM (
            SELECT i.[DocumentId]
            FROM inserted i
            LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
            WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (CAST(i.[ProgramName] AS varbinary(max)) <> CAST(del.[ProgramName] AS varbinary(max)) OR (i.[ProgramName] IS NULL AND del.[ProgramName] IS NOT NULL) OR (i.[ProgramName] IS NOT NULL AND del.[ProgramName] IS NULL))
            UNION ALL
            SELECT del.[DocumentId]
            FROM deleted del
            LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
            WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
        ) a;
        IF @firstDocumentId IS NOT NULL
        BEGIN
            SET @stampedAt = CASE
                WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
                THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
            END;
            IF @stampedAt IS NULL
            BEGIN
                SET @stampedAt = sysutcdatetime();
                EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
                EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
            END
            IF @firstDocumentId = @lastDocumentId
            BEGIN
                DECLARE @newContentVersion bigint;
                UPDATE d
                SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
                FROM [dms].[Document] d
                WHERE d.[DocumentId] = @firstDocumentId
                AND EXISTS (SELECT 1 FROM [edfi].[Program] r WHERE r.[DocumentId] = @firstDocumentId);
                SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
                IF @newContentVersion IS NOT NULL
                BEGIN
                    SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                    UPDATE r
                    SET r.[ContentVersion] = @newContentVersion,
                        r.[ContentLastModifiedAt] = @stampedAt
                    FROM [edfi].[Program] r WITH (FORCESEEK)
                    WHERE r.[DocumentId] = @firstDocumentId;
                END
            END
            ELSE
            BEGIN
                UPDATE d
                SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
                FROM (
                    SELECT i.[DocumentId]
                    FROM inserted i
                    LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (CAST(i.[ProgramName] AS varbinary(max)) <> CAST(del.[ProgramName] AS varbinary(max)) OR (i.[ProgramName] IS NULL AND del.[ProgramName] IS NOT NULL) OR (i.[ProgramName] IS NOT NULL AND del.[ProgramName] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[Program] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
                INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
                OPTION (FORCE ORDER);
                SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
                UPDATE r
                SET r.[ContentVersion] = d.[ContentVersion],
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM (
                    SELECT i.[DocumentId]
                    FROM inserted i
                    LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (CAST(i.[ProgramName] AS varbinary(max)) <> CAST(del.[ProgramName] AS varbinary(max)) OR (i.[ProgramName] IS NULL AND del.[ProgramName] IS NOT NULL) OR (i.[ProgramName] IS NOT NULL AND del.[ProgramName] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[Program] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
                INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
                OPTION (FORCE ORDER);
            END
        END
        IF @keyChanges > 0
        BEGIN
            INSERT INTO [tracked_changes_edfi].[Program] (
                [OldProgramName],
                [NewProgramName],
                [Id],
                [ChangeVersion],
                [DocumentId]
            )
            SELECT
                del.[ProgramName],
                i.[ProgramName],
                doc.[DocumentUuid],
                doc.[ContentVersion],
                i.[DocumentId]
            FROM inserted i
            INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId] AND ((CAST(i.[ProgramName] AS varbinary(max)) <> CAST(del.[ProgramName] AS varbinary(max)) OR (i.[ProgramName] IS NULL AND del.[ProgramName] IS NOT NULL) OR (i.[ProgramName] IS NOT NULL AND del.[ProgramName] IS NULL)))
            INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = i.[DocumentId];
            SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_School_Stamp]
ON [edfi].[School]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [DocumentId] <> @writerDocumentId OR [DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
    IF NOT EXISTS (SELECT 1 FROM deleted)
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF (SELECT COUNT(*) FROM inserted) = 1
        BEGIN
            SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM [dms].[Document] WHERE [DocumentId] = (SELECT [DocumentId] FROM inserted);
            EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
            EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
        END
        UPDATE r
        SET r.[ContentVersion] = d.[ContentVersion],
            r.[ContentCreatedAt] = @stampedAt,
            r.[ContentLastModifiedAt] = @stampedAt
        FROM inserted a
        INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
        INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
        OPTION (FORCE ORDER);
    END
    ELSE IF NOT EXISTS (SELECT 1 FROM inserted)
    BEGIN
        UPDATE d
        SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
        FROM deleted del
        INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = del.[DocumentId]
        OPTION (FORCE ORDER);
        SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
        INSERT INTO [tracked_changes_edfi].[School] (
            [OldSchoolId],
            [Id],
            [ChangeVersion],
            [DocumentId]
        )
        SELECT
            del.[SchoolId],
            doc.[DocumentUuid],
            doc.[ContentVersion],
            del.[DocumentId]
        FROM deleted del
        INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = del.[DocumentId];
        SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();
    END
    ELSE
    BEGIN
        IF NOT (UPDATE([DocumentId]) OR UPDATE([SchoolId]))
            RETURN;
        DECLARE @keyChanges int;
        SELECT @keyChanges = COUNT(*) FROM inserted i INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId] AND ((i.[SchoolId] <> del.[SchoolId] OR (i.[SchoolId] IS NULL AND del.[SchoolId] IS NOT NULL) OR (i.[SchoolId] IS NOT NULL AND del.[SchoolId] IS NULL)));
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
                AND @keyChanges = 0
                AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
                RETURN;
        END
        DECLARE @firstDocumentId bigint;
        DECLARE @lastDocumentId bigint;
        SELECT @firstDocumentId = MIN(a.[DocumentId]), @lastDocumentId = MAX(a.[DocumentId])
        FROM (
            SELECT i.[DocumentId]
            FROM inserted i
            LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
            WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[SchoolId] <> del.[SchoolId] OR (i.[SchoolId] IS NULL AND del.[SchoolId] IS NOT NULL) OR (i.[SchoolId] IS NOT NULL AND del.[SchoolId] IS NULL))
            UNION ALL
            SELECT del.[DocumentId]
            FROM deleted del
            LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
            WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
        ) a;
        IF @firstDocumentId IS NOT NULL
        BEGIN
            SET @stampedAt = CASE
                WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
                THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
            END;
            IF @stampedAt IS NULL
            BEGIN
                SET @stampedAt = sysutcdatetime();
                EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
                EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
            END
            IF @firstDocumentId = @lastDocumentId
            BEGIN
                DECLARE @newContentVersion bigint;
                UPDATE d
                SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
                FROM [dms].[Document] d
                WHERE d.[DocumentId] = @firstDocumentId
                AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
                SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
                IF @newContentVersion IS NOT NULL
                BEGIN
                    SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                    EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                    UPDATE r
                    SET r.[ContentVersion] = @newContentVersion,
                        r.[ContentLastModifiedAt] = @stampedAt
                    FROM [edfi].[School] r WITH (FORCESEEK)
                    WHERE r.[DocumentId] = @firstDocumentId;
                END
            END
            ELSE
            BEGIN
                UPDATE d
                SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
                FROM (
                    SELECT i.[DocumentId]
                    FROM inserted i
                    LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[SchoolId] <> del.[SchoolId] OR (i.[SchoolId] IS NULL AND del.[SchoolId] IS NOT NULL) OR (i.[SchoolId] IS NOT NULL AND del.[SchoolId] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
                INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
                OPTION (FORCE ORDER);
                SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
                UPDATE r
                SET r.[ContentVersion] = d.[ContentVersion],
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM (
                    SELECT i.[DocumentId]
                    FROM inserted i
                    LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[SchoolId] <> del.[SchoolId] OR (i.[SchoolId] IS NULL AND del.[SchoolId] IS NOT NULL) OR (i.[SchoolId] IS NOT NULL AND del.[SchoolId] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
                INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
                OPTION (FORCE ORDER);
            END
        END
        IF @keyChanges > 0
        BEGIN
            INSERT INTO [tracked_changes_edfi].[School] (
                [OldSchoolId],
                [NewSchoolId],
                [Id],
                [ChangeVersion],
                [DocumentId]
            )
            SELECT
                del.[SchoolId],
                i.[SchoolId],
                doc.[DocumentUuid],
                doc.[ContentVersion],
                i.[DocumentId]
            FROM inserted i
            INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId] AND ((i.[SchoolId] <> del.[SchoolId] OR (i.[SchoolId] IS NULL AND del.[SchoolId] IS NOT NULL) OR (i.[SchoolId] IS NOT NULL AND del.[SchoolId] IS NULL)))
            INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = i.[DocumentId];
            SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_SchoolAddress_Stamp]
ON [edfi].[SchoolAddress]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @writerDocumentId OR [School_DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
        IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[School_DocumentId]), @lastDocumentId = MAX(a.[School_DocumentId])
    FROM (
        SELECT i.[School_DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
        WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[City] AS varbinary(max)) <> CAST(del.[City] AS varbinary(max)) OR (i.[City] IS NULL AND del.[City] IS NOT NULL) OR (i.[City] IS NOT NULL AND del.[City] IS NULL))
        UNION ALL
        SELECT del.[School_DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
        WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[City] AS varbinary(max)) <> CAST(del.[City] AS varbinary(max)) OR (i.[City] IS NULL AND del.[City] IS NOT NULL) OR (i.[City] IS NOT NULL AND del.[City] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[City] AS varbinary(max)) <> CAST(del.[City] AS varbinary(max)) OR (i.[City] IS NULL AND del.[City] IS NOT NULL) OR (i.[City] IS NOT NULL AND del.[City] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_SchoolAddressPeriod_Stamp]
ON [edfi].[SchoolAddressPeriod]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @writerDocumentId OR [School_DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
        IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[School_DocumentId]), @lastDocumentId = MAX(a.[School_DocumentId])
    FROM (
        SELECT i.[School_DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
        WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[ParentCollectionItemId] <> del.[ParentCollectionItemId] OR (i.[ParentCollectionItemId] IS NULL AND del.[ParentCollectionItemId] IS NOT NULL) OR (i.[ParentCollectionItemId] IS NOT NULL AND del.[ParentCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[PeriodName] AS varbinary(max)) <> CAST(del.[PeriodName] AS varbinary(max)) OR (i.[PeriodName] IS NULL AND del.[PeriodName] IS NOT NULL) OR (i.[PeriodName] IS NOT NULL AND del.[PeriodName] IS NULL))
        UNION ALL
        SELECT del.[School_DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
        WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[ParentCollectionItemId] <> del.[ParentCollectionItemId] OR (i.[ParentCollectionItemId] IS NULL AND del.[ParentCollectionItemId] IS NOT NULL) OR (i.[ParentCollectionItemId] IS NOT NULL AND del.[ParentCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[PeriodName] AS varbinary(max)) <> CAST(del.[PeriodName] AS varbinary(max)) OR (i.[PeriodName] IS NULL AND del.[PeriodName] IS NOT NULL) OR (i.[PeriodName] IS NOT NULL AND del.[PeriodName] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[ParentCollectionItemId] <> del.[ParentCollectionItemId] OR (i.[ParentCollectionItemId] IS NULL AND del.[ParentCollectionItemId] IS NOT NULL) OR (i.[ParentCollectionItemId] IS NOT NULL AND del.[ParentCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[PeriodName] AS varbinary(max)) <> CAST(del.[PeriodName] AS varbinary(max)) OR (i.[PeriodName] IS NULL AND del.[PeriodName] IS NOT NULL) OR (i.[PeriodName] IS NOT NULL AND del.[PeriodName] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [sample].[TR_SchoolExtension_Stamp]
ON [sample].[SchoolExtension]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [DocumentId] <> @writerDocumentId OR [DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[DocumentId]), @lastDocumentId = MAX(a.[DocumentId])
    FROM (
        SELECT i.[DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
        WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (CAST(i.[CampusCode] AS varbinary(max)) <> CAST(del.[CampusCode] AS varbinary(max)) OR (i.[CampusCode] IS NULL AND del.[CampusCode] IS NOT NULL) OR (i.[CampusCode] IS NOT NULL AND del.[CampusCode] IS NULL))
        UNION ALL
        SELECT del.[DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
        WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (CAST(i.[CampusCode] AS varbinary(max)) <> CAST(del.[CampusCode] AS varbinary(max)) OR (i.[CampusCode] IS NULL AND del.[CampusCode] IS NOT NULL) OR (i.[CampusCode] IS NOT NULL AND del.[CampusCode] IS NULL))
                UNION
                SELECT del.[DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]
                WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (CAST(i.[CampusCode] AS varbinary(max)) <> CAST(del.[CampusCode] AS varbinary(max)) OR (i.[CampusCode] IS NULL AND del.[CampusCode] IS NOT NULL) OR (i.[CampusCode] IS NOT NULL AND del.[CampusCode] IS NULL))
                UNION
                SELECT del.[DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [sample].[TR_SchoolExtensionAddress_Stamp]
ON [sample].[SchoolExtensionAddress]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @writerDocumentId OR [School_DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
        IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[School_DocumentId]), @lastDocumentId = MAX(a.[School_DocumentId])
    FROM (
        SELECT i.[School_DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[BaseCollectionItemId] = i.[BaseCollectionItemId]
        WHERE del.[BaseCollectionItemId] IS NULL OR (i.[BaseCollectionItemId] <> del.[BaseCollectionItemId] OR (i.[BaseCollectionItemId] IS NULL AND del.[BaseCollectionItemId] IS NOT NULL) OR (i.[BaseCollectionItemId] IS NOT NULL AND del.[BaseCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[Zone] AS varbinary(max)) <> CAST(del.[Zone] AS varbinary(max)) OR (i.[Zone] IS NULL AND del.[Zone] IS NOT NULL) OR (i.[Zone] IS NOT NULL AND del.[Zone] IS NULL))
        UNION ALL
        SELECT del.[School_DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[BaseCollectionItemId] = del.[BaseCollectionItemId]
        WHERE i.[BaseCollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[BaseCollectionItemId] = i.[BaseCollectionItemId]
                WHERE del.[BaseCollectionItemId] IS NULL OR (i.[BaseCollectionItemId] <> del.[BaseCollectionItemId] OR (i.[BaseCollectionItemId] IS NULL AND del.[BaseCollectionItemId] IS NOT NULL) OR (i.[BaseCollectionItemId] IS NOT NULL AND del.[BaseCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[Zone] AS varbinary(max)) <> CAST(del.[Zone] AS varbinary(max)) OR (i.[Zone] IS NULL AND del.[Zone] IS NOT NULL) OR (i.[Zone] IS NOT NULL AND del.[Zone] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[BaseCollectionItemId] = del.[BaseCollectionItemId]
                WHERE i.[BaseCollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[BaseCollectionItemId] = i.[BaseCollectionItemId]
                WHERE del.[BaseCollectionItemId] IS NULL OR (i.[BaseCollectionItemId] <> del.[BaseCollectionItemId] OR (i.[BaseCollectionItemId] IS NULL AND del.[BaseCollectionItemId] IS NOT NULL) OR (i.[BaseCollectionItemId] IS NOT NULL AND del.[BaseCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[Zone] AS varbinary(max)) <> CAST(del.[Zone] AS varbinary(max)) OR (i.[Zone] IS NULL AND del.[Zone] IS NOT NULL) OR (i.[Zone] IS NOT NULL AND del.[Zone] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[BaseCollectionItemId] = del.[BaseCollectionItemId]
                WHERE i.[BaseCollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [sample].[TR_SchoolExtensionAddressSponsorReference_Stamp]
ON [sample].[SchoolExtensionAddressSponsorReference]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @writerDocumentId OR [School_DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
        IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[School_DocumentId]), @lastDocumentId = MAX(a.[School_DocumentId])
    FROM (
        SELECT i.[School_DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
        WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[BaseCollectionItemId] <> del.[BaseCollectionItemId] OR (i.[BaseCollectionItemId] IS NULL AND del.[BaseCollectionItemId] IS NOT NULL) OR (i.[BaseCollectionItemId] IS NOT NULL AND del.[BaseCollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (i.[Program_DocumentId] <> del.[Program_DocumentId] OR (i.[Program_DocumentId] IS NULL AND del.[Program_DocumentId] IS NOT NULL) OR (i.[Program_DocumentId] IS NOT NULL AND del.[Program_DocumentId] IS NULL)) OR (CAST(i.[Program_ProgramName] AS varbinary(max)) <> CAST(del.[Program_ProgramName] AS varbinary(max)) OR (i.[Program_ProgramName] IS NULL AND del.[Program_ProgramName] IS NOT NULL) OR (i.[Program_ProgramName] IS NOT NULL AND del.[Program_ProgramName] IS NULL))
        UNION ALL
        SELECT del.[School_DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
        WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[BaseCollectionItemId] <> del.[BaseCollectionItemId] OR (i.[BaseCollectionItemId] IS NULL AND del.[BaseCollectionItemId] IS NOT NULL) OR (i.[BaseCollectionItemId] IS NOT NULL AND del.[BaseCollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (i.[Program_DocumentId] <> del.[Program_DocumentId] OR (i.[Program_DocumentId] IS NULL AND del.[Program_DocumentId] IS NOT NULL) OR (i.[Program_DocumentId] IS NOT NULL AND del.[Program_DocumentId] IS NULL)) OR (CAST(i.[Program_ProgramName] AS varbinary(max)) <> CAST(del.[Program_ProgramName] AS varbinary(max)) OR (i.[Program_ProgramName] IS NULL AND del.[Program_ProgramName] IS NOT NULL) OR (i.[Program_ProgramName] IS NOT NULL AND del.[Program_ProgramName] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[BaseCollectionItemId] <> del.[BaseCollectionItemId] OR (i.[BaseCollectionItemId] IS NULL AND del.[BaseCollectionItemId] IS NOT NULL) OR (i.[BaseCollectionItemId] IS NOT NULL AND del.[BaseCollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (i.[Program_DocumentId] <> del.[Program_DocumentId] OR (i.[Program_DocumentId] IS NULL AND del.[Program_DocumentId] IS NOT NULL) OR (i.[Program_DocumentId] IS NOT NULL AND del.[Program_DocumentId] IS NULL)) OR (CAST(i.[Program_ProgramName] AS varbinary(max)) <> CAST(del.[Program_ProgramName] AS varbinary(max)) OR (i.[Program_ProgramName] IS NULL AND del.[Program_ProgramName] IS NOT NULL) OR (i.[Program_ProgramName] IS NOT NULL AND del.[Program_ProgramName] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [sample].[TR_SchoolExtensionIntervention_Stamp]
ON [sample].[SchoolExtensionIntervention]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @writerDocumentId OR [School_DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
        IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[School_DocumentId]), @lastDocumentId = MAX(a.[School_DocumentId])
    FROM (
        SELECT i.[School_DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
        WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[InterventionCode] AS varbinary(max)) <> CAST(del.[InterventionCode] AS varbinary(max)) OR (i.[InterventionCode] IS NULL AND del.[InterventionCode] IS NOT NULL) OR (i.[InterventionCode] IS NOT NULL AND del.[InterventionCode] IS NULL))
        UNION ALL
        SELECT del.[School_DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
        WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[InterventionCode] AS varbinary(max)) <> CAST(del.[InterventionCode] AS varbinary(max)) OR (i.[InterventionCode] IS NULL AND del.[InterventionCode] IS NOT NULL) OR (i.[InterventionCode] IS NOT NULL AND del.[InterventionCode] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[InterventionCode] AS varbinary(max)) <> CAST(del.[InterventionCode] AS varbinary(max)) OR (i.[InterventionCode] IS NULL AND del.[InterventionCode] IS NOT NULL) OR (i.[InterventionCode] IS NOT NULL AND del.[InterventionCode] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [sample].[TR_SchoolExtensionInterventionVisit_Stamp]
ON [sample].[SchoolExtensionInterventionVisit]
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @writerDocumentId bigint;
    IF CAST(SESSION_CONTEXT(N'dms.WriterTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()
        AND CAST(SESSION_CONTEXT(N'dms.WriterDatabaseId') AS int) = DB_ID()
        SET @writerDocumentId = CAST(SESSION_CONTEXT(N'dms.WriterDocumentId') AS bigint);
    IF @writerDocumentId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @writerDocumentId OR [School_DocumentId] IS NULL)
        AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;
    DECLARE @dmsCanonicalStampRows bigint = 0;
    DECLARE @dmsCanonicalHistoryRows bigint = 0;
    DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @stampedAt datetime2(7);
    DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID();
    DECLARE @newMarkerDatabaseId int = DB_ID();
    DECLARE @newMarkerDocumentId bigint;
    DECLARE @newMarkerContentVersion bigint;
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
        IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)
            AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)
            RETURN;
    END
    DECLARE @firstDocumentId bigint;
    DECLARE @lastDocumentId bigint;
    SELECT @firstDocumentId = MIN(a.[School_DocumentId]), @lastDocumentId = MAX(a.[School_DocumentId])
    FROM (
        SELECT i.[School_DocumentId]
        FROM inserted i
        LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
        WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[ParentCollectionItemId] <> del.[ParentCollectionItemId] OR (i.[ParentCollectionItemId] IS NULL AND del.[ParentCollectionItemId] IS NOT NULL) OR (i.[ParentCollectionItemId] IS NOT NULL AND del.[ParentCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[VisitCode] AS varbinary(max)) <> CAST(del.[VisitCode] AS varbinary(max)) OR (i.[VisitCode] IS NULL AND del.[VisitCode] IS NOT NULL) OR (i.[VisitCode] IS NOT NULL AND del.[VisitCode] IS NULL))
        UNION ALL
        SELECT del.[School_DocumentId]
        FROM deleted del
        LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
        WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
    ) a;
    IF @firstDocumentId IS NOT NULL
    BEGIN
        SET @stampedAt = CASE
            WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId
            THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7))
        END;
        IF @stampedAt IS NULL
        BEGIN
            SET @stampedAt = sysutcdatetime();
            EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt;
            EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId;
        END
        IF @firstDocumentId = @lastDocumentId
        BEGIN
            DECLARE @newContentVersion bigint;
            UPDATE d
            SET @newContentVersion = d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM [dms].[Document] d
            WHERE d.[DocumentId] = @firstDocumentId
            AND EXISTS (SELECT 1 FROM [edfi].[School] r WHERE r.[DocumentId] = @firstDocumentId);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            IF @newContentVersion IS NOT NULL
            BEGIN
                SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM (VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion]);
                EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;
                EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;
                UPDATE r
                SET r.[ContentVersion] = @newContentVersion,
                    r.[ContentLastModifiedAt] = @stampedAt
                FROM [edfi].[School] r WITH (FORCESEEK)
                WHERE r.[DocumentId] = @firstDocumentId;
            END
        END
        ELSE
        BEGIN
            UPDATE d
            SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[ParentCollectionItemId] <> del.[ParentCollectionItemId] OR (i.[ParentCollectionItemId] IS NULL AND del.[ParentCollectionItemId] IS NOT NULL) OR (i.[ParentCollectionItemId] IS NOT NULL AND del.[ParentCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[VisitCode] AS varbinary(max)) <> CAST(del.[VisitCode] AS varbinary(max)) OR (i.[VisitCode] IS NULL AND del.[VisitCode] IS NOT NULL) OR (i.[VisitCode] IS NOT NULL AND del.[VisitCode] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            UPDATE r
            SET r.[ContentVersion] = d.[ContentVersion],
                r.[ContentLastModifiedAt] = @stampedAt
            FROM (
                SELECT i.[School_DocumentId]
                FROM inserted i
                LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]
                WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[Ordinal] <> del.[Ordinal] OR (i.[Ordinal] IS NULL AND del.[Ordinal] IS NOT NULL) OR (i.[Ordinal] IS NOT NULL AND del.[Ordinal] IS NULL)) OR (i.[ParentCollectionItemId] <> del.[ParentCollectionItemId] OR (i.[ParentCollectionItemId] IS NULL AND del.[ParentCollectionItemId] IS NOT NULL) OR (i.[ParentCollectionItemId] IS NOT NULL AND del.[ParentCollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[VisitCode] AS varbinary(max)) <> CAST(del.[VisitCode] AS varbinary(max)) OR (i.[VisitCode] IS NULL AND del.[VisitCode] IS NOT NULL) OR (i.[VisitCode] IS NOT NULL AND del.[VisitCode] IS NULL))
                UNION
                SELECT del.[School_DocumentId]
                FROM deleted del
                LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]
                WHERE i.[CollectionItemId] IS NULL OR i.[School_DocumentId] <> del.[School_DocumentId]
            ) a
            INNER LOOP JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = a.[School_DocumentId]
            INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[School_DocumentId]
            OPTION (FORCE ORDER);
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

-- ==========================================================
-- Phase 10: Seed Data (insert-if-missing + validation)
-- ==========================================================

-- DataStoreIdentity singleton insert-if-missing
IF NOT EXISTS (SELECT 1 FROM [dms].[DataStoreIdentity] WHERE [DataStoreIdentitySingletonId] = 1)
    INSERT INTO [dms].[DataStoreIdentity] ([DataStoreIdentitySingletonId], [SourceIdentity])
    VALUES (1, NEWID());

-- DocumentCacheState singleton insert-if-missing
IF NOT EXISTS (SELECT 1 FROM [dms].[DocumentCacheState] WHERE [StateId] = 1)
    INSERT INTO [dms].[DocumentCacheState] ([StateId], [ProjectionLifecycleState], [CacheAheadRecoveryRequired])
    VALUES (1, N'Disabled', 0);

-- ResourceKey seed inserts (insert-if-missing)
IF NOT EXISTS (SELECT 1 FROM [dms].[ResourceKey] WHERE [ResourceKeyId] = 1)
    INSERT INTO [dms].[ResourceKey] ([ResourceKeyId], [ProjectName], [ResourceName], [ResourceVersion])
    VALUES (1, N'Ed-Fi', N'Program', N'1.0.0');
IF NOT EXISTS (SELECT 1 FROM [dms].[ResourceKey] WHERE [ResourceKeyId] = 2)
    INSERT INTO [dms].[ResourceKey] ([ResourceKeyId], [ProjectName], [ResourceName], [ResourceVersion])
    VALUES (2, N'Ed-Fi', N'School', N'1.0.0');

-- ResourceKey full-table validation (count + content)
DECLARE @actual_count integer;
DECLARE @mismatched_count integer;
DECLARE @rk_mismatched_ids nvarchar(max);

SELECT @actual_count = COUNT(*) FROM [dms].[ResourceKey];
IF @actual_count <> 2
BEGIN
    DECLARE @rk_count_msg nvarchar(200) = CONCAT(N'dms.ResourceKey count mismatch: expected 2, found ', CAST(@actual_count AS nvarchar(10)));
    THROW 50000, @rk_count_msg, 1;
END

SELECT @mismatched_count = COUNT(*)
FROM [dms].[ResourceKey] rk
WHERE NOT EXISTS (
    SELECT 1 FROM (VALUES
        (1, N'Ed-Fi', N'Program', N'1.0.0'),
        (2, N'Ed-Fi', N'School', N'1.0.0')
    ) AS expected([ResourceKeyId], [ProjectName], [ResourceName], [ResourceVersion])
    WHERE expected.[ResourceKeyId] = rk.[ResourceKeyId]
    AND expected.[ProjectName] = rk.[ProjectName]
    AND expected.[ResourceName] = rk.[ResourceName]
    AND expected.[ResourceVersion] = rk.[ResourceVersion]
);
IF @mismatched_count > 0
BEGIN
    SELECT @rk_mismatched_ids = STRING_AGG(sub.[ResourceKeyId], N', ') WITHIN GROUP (ORDER BY sub.[ResourceKeyIdNum])
    FROM (
        SELECT TOP 10 CAST(rk.[ResourceKeyId] AS nvarchar(10)) AS [ResourceKeyId], rk.[ResourceKeyId] AS [ResourceKeyIdNum]
        FROM [dms].[ResourceKey] rk
        WHERE NOT EXISTS (
            SELECT 1 FROM (VALUES
                (1, N'Ed-Fi', N'Program', N'1.0.0'),
                (2, N'Ed-Fi', N'School', N'1.0.0')
            ) AS expected([ResourceKeyId], [ProjectName], [ResourceName], [ResourceVersion])
            WHERE expected.[ResourceKeyId] = rk.[ResourceKeyId]
            AND expected.[ProjectName] = rk.[ProjectName]
            AND expected.[ResourceName] = rk.[ResourceName]
            AND expected.[ResourceVersion] = rk.[ResourceVersion]
        )
        ORDER BY rk.[ResourceKeyId]
    ) sub;
    DECLARE @rk_content_msg nvarchar(500) = CONCAT(N'dms.ResourceKey contents mismatch: ', CAST(@mismatched_count AS nvarchar(10)), N' unexpected or modified rows (ResourceKeyIds: ', @rk_mismatched_ids, N'). Run ddl provision for detailed row-level diff.');
    THROW 50000, @rk_content_msg, 1;
END

-- EffectiveSchema singleton insert-if-missing
IF NOT EXISTS (SELECT 1 FROM [dms].[EffectiveSchema] WHERE [EffectiveSchemaSingletonId] = 1)
    INSERT INTO [dms].[EffectiveSchema] ([EffectiveSchemaSingletonId], [ApiSchemaFormatVersion], [EffectiveSchemaHash], [ResourceKeyCount], [ResourceKeySeedHash])
    VALUES (1, N'1.0.0', N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412', 2, 0x3F4100845FD234C31689525E02A344E042EC3E11C81EF4405143942137997C00);

-- EffectiveSchema validation (ApiSchemaFormatVersion + ResourceKeyCount + ResourceKeySeedHash)
DECLARE @es_stored_api_schema_format_version nvarchar(255);
DECLARE @es_stored_count smallint;
DECLARE @es_stored_hash varbinary(32);

SELECT @es_stored_api_schema_format_version = [ApiSchemaFormatVersion], @es_stored_count = [ResourceKeyCount], @es_stored_hash = [ResourceKeySeedHash]
FROM [dms].[EffectiveSchema]
WHERE [EffectiveSchemaSingletonId] = 1;
IF @es_stored_count IS NOT NULL
BEGIN
    IF @es_stored_api_schema_format_version IS NULL OR LEN(LTRIM(RTRIM(@es_stored_api_schema_format_version))) = 0
    BEGIN
        THROW 50000, N'dms.EffectiveSchema.ApiSchemaFormatVersion must not be empty.', 1;
    END
    IF @es_stored_count <> 2
    BEGIN
        DECLARE @es_count_msg nvarchar(200) = CONCAT(N'dms.EffectiveSchema ResourceKeyCount mismatch: expected 2, found ', CAST(@es_stored_count AS nvarchar(10)));
        THROW 50000, @es_count_msg, 1;
    END
    IF @es_stored_hash <> 0x3F4100845FD234C31689525E02A344E042EC3E11C81EF4405143942137997C00
    BEGIN
        DECLARE @es_hash_msg nvarchar(200) = CONCAT(N'dms.EffectiveSchema ResourceKeySeedHash mismatch: stored ', CONVERT(nvarchar(66), @es_stored_hash, 1), N' but expected ', CONVERT(nvarchar(66), 0x3F4100845FD234C31689525E02A344E042EC3E11C81EF4405143942137997C00, 1));
        THROW 50000, @es_hash_msg, 1;
    END
END

-- SchemaComponent seed inserts (insert-if-missing)
IF NOT EXISTS (SELECT 1 FROM [dms].[SchemaComponent] WHERE [EffectiveSchemaHash] = N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412' AND [ProjectEndpointName] = N'ed-fi')
    INSERT INTO [dms].[SchemaComponent] ([EffectiveSchemaHash], [ProjectEndpointName], [ProjectName], [ProjectVersion], [IsExtensionProject])
    VALUES (N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412', N'ed-fi', N'Ed-Fi', N'1.0.0', 0);
IF NOT EXISTS (SELECT 1 FROM [dms].[SchemaComponent] WHERE [EffectiveSchemaHash] = N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412' AND [ProjectEndpointName] = N'sample')
    INSERT INTO [dms].[SchemaComponent] ([EffectiveSchemaHash], [ProjectEndpointName], [ProjectName], [ProjectVersion], [IsExtensionProject])
    VALUES (N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412', N'sample', N'Sample', N'1.0.0', 1);

-- SchemaComponent exact-match validation (count + content)
DECLARE @sc_actual_count integer;
DECLARE @sc_mismatched_count integer;
DECLARE @sc_mismatched_names nvarchar(max);

SELECT @sc_actual_count = COUNT(*) FROM [dms].[SchemaComponent] WHERE [EffectiveSchemaHash] = N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412';
IF @sc_actual_count <> 2
BEGIN
    DECLARE @sc_count_msg nvarchar(200) = CONCAT(N'dms.SchemaComponent count mismatch: expected 2, found ', CAST(@sc_actual_count AS nvarchar(10)));
    THROW 50000, @sc_count_msg, 1;
END

SELECT @sc_mismatched_count = COUNT(*)
FROM [dms].[SchemaComponent] sc
WHERE sc.[EffectiveSchemaHash] = N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412'
AND NOT EXISTS (
    SELECT 1 FROM (VALUES
        (N'ed-fi', N'Ed-Fi', N'1.0.0', 0),
        (N'sample', N'Sample', N'1.0.0', 1)
    ) AS expected([ProjectEndpointName], [ProjectName], [ProjectVersion], [IsExtensionProject])
    WHERE expected.[ProjectEndpointName] = sc.[ProjectEndpointName]
    AND expected.[ProjectName] = sc.[ProjectName]
    AND expected.[ProjectVersion] = sc.[ProjectVersion]
    AND expected.[IsExtensionProject] = sc.[IsExtensionProject]
);
IF @sc_mismatched_count > 0
BEGIN
    SELECT @sc_mismatched_names = STRING_AGG(sub.[ProjectEndpointName], N', ') WITHIN GROUP (ORDER BY sub.[ProjectEndpointName])
    FROM (
        SELECT TOP 10 sc.[ProjectEndpointName]
        FROM [dms].[SchemaComponent] sc
        WHERE sc.[EffectiveSchemaHash] = N'f4c04e65a03707a0dc76ff9f39c299bf696d4fd1cbd34a3a9d2f01f9bbfd8412'
        AND NOT EXISTS (
            SELECT 1 FROM (VALUES
                (N'ed-fi', N'Ed-Fi', N'1.0.0', 0),
                (N'sample', N'Sample', N'1.0.0', 1)
            ) AS expected([ProjectEndpointName], [ProjectName], [ProjectVersion], [IsExtensionProject])
            WHERE expected.[ProjectEndpointName] = sc.[ProjectEndpointName]
            AND expected.[ProjectName] = sc.[ProjectName]
            AND expected.[ProjectVersion] = sc.[ProjectVersion]
            AND expected.[IsExtensionProject] = sc.[IsExtensionProject]
        )
        ORDER BY sc.[ProjectEndpointName]
    ) sub;
    DECLARE @sc_content_msg nvarchar(500) = CONCAT(N'dms.SchemaComponent contents mismatch: ', CAST(@sc_mismatched_count AS nvarchar(10)), N' unexpected or modified rows (ProjectEndpointNames: ', @sc_mismatched_names, N'). Run ddl provision for detailed row-level diff.');
    THROW 50000, @sc_content_msg, 1;
END
