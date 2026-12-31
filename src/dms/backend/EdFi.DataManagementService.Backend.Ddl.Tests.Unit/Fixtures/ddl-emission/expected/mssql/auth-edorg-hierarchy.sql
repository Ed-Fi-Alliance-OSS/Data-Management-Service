IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'edfi')
    EXEC('CREATE SCHEMA [edfi]');
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'auth')
    EXEC('CREATE SCHEMA [auth]');

IF OBJECT_ID(N'edfi.LocalEducationAgency', N'U') IS NULL
CREATE TABLE [edfi].[LocalEducationAgency]
(
    [DocumentId] bigint NOT NULL,
    [EducationOrganizationId] int NOT NULL,
    [StateEducationAgency_EducationOrganizationId] int NULL,
    CONSTRAINT [PK_LocalEducationAgency] PRIMARY KEY ([DocumentId])
);

IF OBJECT_ID(N'edfi.StateEducationAgency', N'U') IS NULL
CREATE TABLE [edfi].[StateEducationAgency]
(
    [DocumentId] bigint NOT NULL,
    [EducationOrganizationId] int NOT NULL,
    CONSTRAINT [PK_StateEducationAgency] PRIMARY KEY ([DocumentId])
);

IF OBJECT_ID(N'auth.EducationOrganizationIdToEducationOrganizationId', N'U') IS NULL
CREATE TABLE [auth].[EducationOrganizationIdToEducationOrganizationId]
(
    [SourceEducationOrganizationId] bigint NOT NULL,
    [TargetEducationOrganizationId] bigint NOT NULL,
    CONSTRAINT [PK_EducationOrganizationIdToEducationOrganizationId] PRIMARY KEY CLUSTERED ([SourceEducationOrganizationId], [TargetEducationOrganizationId])
);

IF OBJECT_ID(N'edfi.EducationOrganizationIdentity', N'U') IS NULL
CREATE TABLE [edfi].[EducationOrganizationIdentity]
(
    [DocumentId] bigint NOT NULL,
    [EducationOrganizationId] int NOT NULL,
    [ResourceKeyId] smallint NOT NULL,
    [Discriminator] nvarchar(50) NOT NULL,
    CONSTRAINT [PK_EducationOrganizationIdentity] PRIMARY KEY ([DocumentId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_LocalEducationAgency_EducationOrganizationIdentity' AND parent_object_id = OBJECT_ID(N'edfi.LocalEducationAgency')
)
ALTER TABLE [edfi].[LocalEducationAgency]
ADD CONSTRAINT [FK_LocalEducationAgency_EducationOrganizationIdentity]
FOREIGN KEY ([DocumentId])
REFERENCES [edfi].[EducationOrganizationIdentity] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_StateEducationAgency_EducationOrganizationIdentity' AND parent_object_id = OBJECT_ID(N'edfi.StateEducationAgency')
)
ALTER TABLE [edfi].[StateEducationAgency]
ADD CONSTRAINT [FK_StateEducationAgency_EducationOrganizationIdentity]
FOREIGN KEY ([DocumentId])
REFERENCES [edfi].[EducationOrganizationIdentity] ([DocumentId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_EducationOrganizationIdentity_DocumentResourceKey' AND parent_object_id = OBJECT_ID(N'edfi.EducationOrganizationIdentity')
)
ALTER TABLE [edfi].[EducationOrganizationIdentity]
ADD CONSTRAINT [FK_EducationOrganizationIdentity_DocumentResourceKey]
FOREIGN KEY ([DocumentId], [ResourceKeyId])
REFERENCES [dms].[Document] ([DocumentId], [ResourceKeyId])
ON DELETE CASCADE
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.tables t ON i.object_id = t.object_id
    JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = N'auth' AND t.name = N'EducationOrganizationIdToEducationOrganizationId' AND i.name = N'IX_EducationOrganizationIdToEducationOrganizationId_Target'
)
CREATE INDEX [IX_EducationOrganizationIdToEducationOrganizationId_Target] ON [auth].[EducationOrganizationIdToEducationOrganizationId] ([TargetEducationOrganizationId]) INCLUDE ([SourceEducationOrganizationId]);

GO
CREATE OR ALTER VIEW [edfi].[EducationOrganization_View] AS
SELECT [DocumentId] AS [DocumentId], [EducationOrganizationId] AS [EducationOrganizationId], CAST(2 AS smallint) AS [ResourceKeyId], CAST(N'Ed-Fi:LocalEducationAgency' AS nvarchar(50)) AS [Discriminator]
FROM [edfi].[LocalEducationAgency]
UNION ALL
SELECT [DocumentId] AS [DocumentId], [EducationOrganizationId] AS [EducationOrganizationId], CAST(3 AS smallint) AS [ResourceKeyId], CAST(N'Ed-Fi:StateEducationAgency' AS nvarchar(50)) AS [Discriminator]
FROM [edfi].[StateEducationAgency]
;

GO
CREATE OR ALTER TRIGGER [edfi].[TR_LocalEducationAgency_AbstractIdentity]
ON [edfi].[LocalEducationAgency]
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM deleted)
    BEGIN
        IF EXISTS (SELECT 1 FROM [edfi].[EducationOrganizationIdentity] t INNER JOIN inserted i ON t.[DocumentId] = i.[DocumentId])
        BEGIN
            UPDATE t
            SET t.[EducationOrganizationId] = s.[EducationOrganizationId]
            FROM [edfi].[EducationOrganizationIdentity] t
            INNER JOIN inserted s ON t.[DocumentId] = s.[DocumentId]
            OPTION (KEEPFIXED PLAN);
        END
        INSERT INTO [edfi].[EducationOrganizationIdentity] ([DocumentId], [EducationOrganizationId], [ResourceKeyId], [Discriminator])
        SELECT s.[DocumentId], s.[EducationOrganizationId], 2, N'Ed-Fi:LocalEducationAgency'
        FROM inserted s
        LEFT JOIN [edfi].[EducationOrganizationIdentity] existing ON existing.[DocumentId] = s.[DocumentId]
        WHERE existing.[DocumentId] IS NULL;
    END
    ELSE IF (UPDATE([EducationOrganizationId]))
    BEGIN
        DECLARE @changedDocs TABLE ([DocumentId] bigint NOT NULL PRIMARY KEY);
        INSERT INTO @changedDocs ([DocumentId])
        SELECT i.[DocumentId]
        FROM inserted i INNER JOIN deleted d ON d.[DocumentId] = i.[DocumentId]
        WHERE (i.[EducationOrganizationId] <> d.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND d.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND d.[EducationOrganizationId] IS NULL));
        IF EXISTS (SELECT 1 FROM @changedDocs)
        BEGIN
            UPDATE t
            SET t.[EducationOrganizationId] = s.[EducationOrganizationId]
            FROM [edfi].[EducationOrganizationIdentity] t
            INNER JOIN (SELECT i.* FROM inserted i INNER JOIN @changedDocs cd ON cd.[DocumentId] = i.[DocumentId]) AS s ON t.[DocumentId] = s.[DocumentId]
            OPTION (KEEPFIXED PLAN);
            INSERT INTO [edfi].[EducationOrganizationIdentity] ([DocumentId], [EducationOrganizationId], [ResourceKeyId], [Discriminator])
            SELECT s.[DocumentId], s.[EducationOrganizationId], 2, N'Ed-Fi:LocalEducationAgency'
            FROM (SELECT i.* FROM inserted i INNER JOIN @changedDocs cd ON cd.[DocumentId] = i.[DocumentId]) AS s
            LEFT JOIN [edfi].[EducationOrganizationIdentity] existing ON existing.[DocumentId] = s.[DocumentId]
            WHERE existing.[DocumentId] IS NULL;
        END
    END
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_LocalEducationAgency_AuthHierarchy_Delete]
ON [edfi].[LocalEducationAgency]
AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DELETE tbd
    FROM [auth].[EducationOrganizationIdToEducationOrganizationId] AS tbd
        INNER JOIN (
            SELECT d1.[SourceEducationOrganizationId], d2.[TargetEducationOrganizationId]
            FROM (
                SELECT tuples.[SourceEducationOrganizationId], old.[EducationOrganizationId]
                FROM deleted old
                    INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                        ON old.[StateEducationAgency_EducationOrganizationId] = tuples.[TargetEducationOrganizationId]
                WHERE old.[StateEducationAgency_EducationOrganizationId] IS NOT NULL
            ) AS d1
            CROSS JOIN
            (
                SELECT old.[EducationOrganizationId], tuples.[TargetEducationOrganizationId]
                FROM deleted old
                    INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                        ON old.[EducationOrganizationId] = tuples.[SourceEducationOrganizationId]
            ) AS d2
            WHERE d1.[EducationOrganizationId] = d2.[EducationOrganizationId]
        ) AS cj
            ON tbd.[SourceEducationOrganizationId] = cj.[SourceEducationOrganizationId]
            AND tbd.[TargetEducationOrganizationId] = cj.[TargetEducationOrganizationId];

    DELETE tuples
    FROM [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
        INNER JOIN deleted old
            ON tuples.[SourceEducationOrganizationId] = old.[EducationOrganizationId]
            AND tuples.[TargetEducationOrganizationId] = old.[EducationOrganizationId];
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_LocalEducationAgency_AuthHierarchy_Insert]
ON [edfi].[LocalEducationAgency]
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO [auth].[EducationOrganizationIdToEducationOrganizationId] ([SourceEducationOrganizationId], [TargetEducationOrganizationId])
    SELECT new.[EducationOrganizationId], new.[EducationOrganizationId]
    FROM inserted new;

    INSERT INTO [auth].[EducationOrganizationIdToEducationOrganizationId] ([SourceEducationOrganizationId], [TargetEducationOrganizationId])
    SELECT sources.[SourceEducationOrganizationId], targets.[TargetEducationOrganizationId]
    FROM (
        SELECT tuples.[SourceEducationOrganizationId], new.[EducationOrganizationId]
        FROM inserted new
            INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                ON new.[StateEducationAgency_EducationOrganizationId] = tuples.[TargetEducationOrganizationId]
        WHERE new.[StateEducationAgency_EducationOrganizationId] IS NOT NULL
    ) AS sources
    CROSS JOIN
    (
        SELECT new.[EducationOrganizationId], tuples.[TargetEducationOrganizationId]
        FROM inserted new
            INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                ON new.[EducationOrganizationId] = tuples.[SourceEducationOrganizationId]
    ) AS targets
    WHERE sources.[EducationOrganizationId] = targets.[EducationOrganizationId];
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_LocalEducationAgency_AuthHierarchy_Update]
ON [edfi].[LocalEducationAgency]
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF UPDATE([StateEducationAgency_EducationOrganizationId])
    BEGIN
        DELETE tbd
        FROM [auth].[EducationOrganizationIdToEducationOrganizationId] AS tbd
            INNER JOIN (
                SELECT d1.[SourceEducationOrganizationId], d2.[TargetEducationOrganizationId]
                FROM (
                    SELECT tuples.[SourceEducationOrganizationId], new.[EducationOrganizationId]
                    FROM inserted new
                        INNER JOIN deleted old
                            ON old.[EducationOrganizationId] = new.[EducationOrganizationId]
                        INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                            ON old.[StateEducationAgency_EducationOrganizationId] = tuples.[TargetEducationOrganizationId]
                    WHERE old.[StateEducationAgency_EducationOrganizationId] IS NOT NULL
                        AND (new.[StateEducationAgency_EducationOrganizationId] IS NULL OR old.[StateEducationAgency_EducationOrganizationId] <> new.[StateEducationAgency_EducationOrganizationId])

                    EXCEPT

                    SELECT tuples.[SourceEducationOrganizationId], new.[EducationOrganizationId]
                    FROM inserted new
                        INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                            ON new.[StateEducationAgency_EducationOrganizationId] = tuples.[TargetEducationOrganizationId]
                ) AS d1
                CROSS JOIN
                (
                    SELECT new.[EducationOrganizationId], tuples.[TargetEducationOrganizationId]
                    FROM inserted new
                        INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                            ON new.[EducationOrganizationId] = tuples.[SourceEducationOrganizationId]
                ) AS d2
                WHERE d1.[EducationOrganizationId] = d2.[EducationOrganizationId]
            ) AS cj
                ON tbd.[SourceEducationOrganizationId] = cj.[SourceEducationOrganizationId]
                AND tbd.[TargetEducationOrganizationId] = cj.[TargetEducationOrganizationId];

        MERGE INTO [auth].[EducationOrganizationIdToEducationOrganizationId] target
        USING (
            SELECT sources.[SourceEducationOrganizationId], targets.[TargetEducationOrganizationId]
            FROM (
                SELECT tuples.[SourceEducationOrganizationId], new.[EducationOrganizationId]
                FROM inserted new
                    INNER JOIN deleted old
                        ON new.[EducationOrganizationId] = old.[EducationOrganizationId]
                    INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                        ON new.[StateEducationAgency_EducationOrganizationId] = tuples.[TargetEducationOrganizationId]
                WHERE (old.[StateEducationAgency_EducationOrganizationId] IS NULL AND new.[StateEducationAgency_EducationOrganizationId] IS NOT NULL)
                    OR old.[StateEducationAgency_EducationOrganizationId] <> new.[StateEducationAgency_EducationOrganizationId]
            ) AS sources
            CROSS JOIN
            (
                SELECT new.[EducationOrganizationId], tuples.[TargetEducationOrganizationId]
                FROM inserted new
                    INNER JOIN [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
                        ON new.[EducationOrganizationId] = tuples.[SourceEducationOrganizationId]
            ) AS targets
            WHERE sources.[EducationOrganizationId] = targets.[EducationOrganizationId]
        ) AS source
            ON target.[SourceEducationOrganizationId] = source.[SourceEducationOrganizationId]
            AND target.[TargetEducationOrganizationId] = source.[TargetEducationOrganizationId]
        WHEN NOT MATCHED BY TARGET THEN
            INSERT ([SourceEducationOrganizationId], [TargetEducationOrganizationId])
            VALUES (source.[SourceEducationOrganizationId], source.[TargetEducationOrganizationId]);
    END
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_LocalEducationAgency_Stamp]
ON [edfi].[LocalEducationAgency]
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
        INNER LOOP JOIN [edfi].[LocalEducationAgency] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
    END
    ELSE
    BEGIN
        IF NOT (UPDATE([DocumentId]) OR UPDATE([EducationOrganizationId]) OR UPDATE([StateEducationAgency_EducationOrganizationId]))
            RETURN;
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
            WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[EducationOrganizationId] <> del.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND del.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND del.[EducationOrganizationId] IS NULL)) OR (i.[StateEducationAgency_EducationOrganizationId] <> del.[StateEducationAgency_EducationOrganizationId] OR (i.[StateEducationAgency_EducationOrganizationId] IS NULL AND del.[StateEducationAgency_EducationOrganizationId] IS NOT NULL) OR (i.[StateEducationAgency_EducationOrganizationId] IS NOT NULL AND del.[StateEducationAgency_EducationOrganizationId] IS NULL))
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
                AND EXISTS (SELECT 1 FROM [edfi].[LocalEducationAgency] r WHERE r.[DocumentId] = @firstDocumentId);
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
                    FROM [edfi].[LocalEducationAgency] r WITH (FORCESEEK)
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
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[EducationOrganizationId] <> del.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND del.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND del.[EducationOrganizationId] IS NULL)) OR (i.[StateEducationAgency_EducationOrganizationId] <> del.[StateEducationAgency_EducationOrganizationId] OR (i.[StateEducationAgency_EducationOrganizationId] IS NULL AND del.[StateEducationAgency_EducationOrganizationId] IS NOT NULL) OR (i.[StateEducationAgency_EducationOrganizationId] IS NOT NULL AND del.[StateEducationAgency_EducationOrganizationId] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[LocalEducationAgency] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[EducationOrganizationId] <> del.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND del.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND del.[EducationOrganizationId] IS NULL)) OR (i.[StateEducationAgency_EducationOrganizationId] <> del.[StateEducationAgency_EducationOrganizationId] OR (i.[StateEducationAgency_EducationOrganizationId] IS NULL AND del.[StateEducationAgency_EducationOrganizationId] IS NOT NULL) OR (i.[StateEducationAgency_EducationOrganizationId] IS NOT NULL AND del.[StateEducationAgency_EducationOrganizationId] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[LocalEducationAgency] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
                INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
                OPTION (FORCE ORDER);
            END
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_StateEducationAgency_AbstractIdentity]
ON [edfi].[StateEducationAgency]
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM deleted)
    BEGIN
        IF EXISTS (SELECT 1 FROM [edfi].[EducationOrganizationIdentity] t INNER JOIN inserted i ON t.[DocumentId] = i.[DocumentId])
        BEGIN
            UPDATE t
            SET t.[EducationOrganizationId] = s.[EducationOrganizationId]
            FROM [edfi].[EducationOrganizationIdentity] t
            INNER JOIN inserted s ON t.[DocumentId] = s.[DocumentId]
            OPTION (KEEPFIXED PLAN);
        END
        INSERT INTO [edfi].[EducationOrganizationIdentity] ([DocumentId], [EducationOrganizationId], [ResourceKeyId], [Discriminator])
        SELECT s.[DocumentId], s.[EducationOrganizationId], 3, N'Ed-Fi:StateEducationAgency'
        FROM inserted s
        LEFT JOIN [edfi].[EducationOrganizationIdentity] existing ON existing.[DocumentId] = s.[DocumentId]
        WHERE existing.[DocumentId] IS NULL;
    END
    ELSE IF (UPDATE([EducationOrganizationId]))
    BEGIN
        DECLARE @changedDocs TABLE ([DocumentId] bigint NOT NULL PRIMARY KEY);
        INSERT INTO @changedDocs ([DocumentId])
        SELECT i.[DocumentId]
        FROM inserted i INNER JOIN deleted d ON d.[DocumentId] = i.[DocumentId]
        WHERE (i.[EducationOrganizationId] <> d.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND d.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND d.[EducationOrganizationId] IS NULL));
        IF EXISTS (SELECT 1 FROM @changedDocs)
        BEGIN
            UPDATE t
            SET t.[EducationOrganizationId] = s.[EducationOrganizationId]
            FROM [edfi].[EducationOrganizationIdentity] t
            INNER JOIN (SELECT i.* FROM inserted i INNER JOIN @changedDocs cd ON cd.[DocumentId] = i.[DocumentId]) AS s ON t.[DocumentId] = s.[DocumentId]
            OPTION (KEEPFIXED PLAN);
            INSERT INTO [edfi].[EducationOrganizationIdentity] ([DocumentId], [EducationOrganizationId], [ResourceKeyId], [Discriminator])
            SELECT s.[DocumentId], s.[EducationOrganizationId], 3, N'Ed-Fi:StateEducationAgency'
            FROM (SELECT i.* FROM inserted i INNER JOIN @changedDocs cd ON cd.[DocumentId] = i.[DocumentId]) AS s
            LEFT JOIN [edfi].[EducationOrganizationIdentity] existing ON existing.[DocumentId] = s.[DocumentId]
            WHERE existing.[DocumentId] IS NULL;
        END
    END
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_StateEducationAgency_AuthHierarchy_Delete]
ON [edfi].[StateEducationAgency]
AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    DELETE tuples
    FROM [auth].[EducationOrganizationIdToEducationOrganizationId] AS tuples
        INNER JOIN deleted old
            ON tuples.[SourceEducationOrganizationId] = old.[EducationOrganizationId]
            AND tuples.[TargetEducationOrganizationId] = old.[EducationOrganizationId];
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_StateEducationAgency_AuthHierarchy_Insert]
ON [edfi].[StateEducationAgency]
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO [auth].[EducationOrganizationIdToEducationOrganizationId] ([SourceEducationOrganizationId], [TargetEducationOrganizationId])
    SELECT new.[EducationOrganizationId], new.[EducationOrganizationId]
    FROM inserted new;
END;
GO

CREATE OR ALTER TRIGGER [edfi].[TR_StateEducationAgency_Stamp]
ON [edfi].[StateEducationAgency]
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
        INNER LOOP JOIN [edfi].[StateEducationAgency] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
    END
    ELSE
    BEGIN
        IF NOT (UPDATE([DocumentId]) OR UPDATE([EducationOrganizationId]))
            RETURN;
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
            WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[EducationOrganizationId] <> del.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND del.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND del.[EducationOrganizationId] IS NULL))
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
                AND EXISTS (SELECT 1 FROM [edfi].[StateEducationAgency] r WHERE r.[DocumentId] = @firstDocumentId);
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
                    FROM [edfi].[StateEducationAgency] r WITH (FORCESEEK)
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
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[EducationOrganizationId] <> del.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND del.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND del.[EducationOrganizationId] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[StateEducationAgency] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[EducationOrganizationId] <> del.[EducationOrganizationId] OR (i.[EducationOrganizationId] IS NULL AND del.[EducationOrganizationId] IS NOT NULL) OR (i.[EducationOrganizationId] IS NOT NULL AND del.[EducationOrganizationId] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[StateEducationAgency] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
                INNER LOOP JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = a.[DocumentId]
                OPTION (FORCE ORDER);
            END
        END
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

