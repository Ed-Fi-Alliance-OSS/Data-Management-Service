IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'edfi')
    EXEC('CREATE SCHEMA [edfi]');

IF OBJECT_ID(N'edfi.CourseRegistration', N'U') IS NULL
CREATE TABLE [edfi].[CourseRegistration]
(
    [DocumentId] bigint NOT NULL,
    [CourseOffering_DocumentId] bigint NOT NULL,
    [School_DocumentId] bigint NOT NULL,
    [CourseOffering_SchoolId] AS (CASE WHEN [CourseOffering_DocumentId] IS NULL THEN NULL ELSE [SchoolId_Unified] END) PERSISTED,
    [CourseOffering_LocalCourseCode] nvarchar(60) NOT NULL,
    [School_SchoolId] AS (CASE WHEN [School_DocumentId] IS NULL THEN NULL ELSE [SchoolId_Unified] END) PERSISTED,
    [RegistrationDate] date NOT NULL,
    [SchoolId_Unified] int NOT NULL,
    CONSTRAINT [PK_CourseRegistration] PRIMARY KEY ([DocumentId])
);

IF OBJECT_ID(N'edfi.School', N'U') IS NULL
CREATE TABLE [edfi].[School]
(
    [DocumentId] bigint NOT NULL,
    [SchoolId] int NOT NULL,
    CONSTRAINT [PK_School] PRIMARY KEY ([DocumentId])
);

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_CourseRegistration_CourseOffering' AND parent_object_id = OBJECT_ID(N'edfi.CourseRegistration')
)
ALTER TABLE [edfi].[CourseRegistration]
ADD CONSTRAINT [FK_CourseRegistration_CourseOffering]
FOREIGN KEY ([CourseOffering_DocumentId])
REFERENCES [edfi].[CourseOffering] ([DocumentId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_CourseRegistration_School' AND parent_object_id = OBJECT_ID(N'edfi.CourseRegistration')
)
ALTER TABLE [edfi].[CourseRegistration]
ADD CONSTRAINT [FK_CourseRegistration_School]
FOREIGN KEY ([School_DocumentId])
REFERENCES [edfi].[School] ([DocumentId])
ON DELETE NO ACTION
ON UPDATE NO ACTION;

GO
CREATE OR ALTER TRIGGER [edfi].[TR_CourseRegistration_Stamp]
ON [edfi].[CourseRegistration]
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
        INNER LOOP JOIN [edfi].[CourseRegistration] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
        IF NOT (UPDATE([DocumentId]) OR UPDATE([CourseOffering_DocumentId]) OR UPDATE([School_DocumentId]) OR UPDATE([CourseOffering_LocalCourseCode]) OR UPDATE([RegistrationDate]) OR UPDATE([SchoolId_Unified]))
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
            WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[CourseOffering_DocumentId] <> del.[CourseOffering_DocumentId] OR (i.[CourseOffering_DocumentId] IS NULL AND del.[CourseOffering_DocumentId] IS NOT NULL) OR (i.[CourseOffering_DocumentId] IS NOT NULL AND del.[CourseOffering_DocumentId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[CourseOffering_LocalCourseCode] AS varbinary(max)) <> CAST(del.[CourseOffering_LocalCourseCode] AS varbinary(max)) OR (i.[CourseOffering_LocalCourseCode] IS NULL AND del.[CourseOffering_LocalCourseCode] IS NOT NULL) OR (i.[CourseOffering_LocalCourseCode] IS NOT NULL AND del.[CourseOffering_LocalCourseCode] IS NULL)) OR (i.[RegistrationDate] <> del.[RegistrationDate] OR (i.[RegistrationDate] IS NULL AND del.[RegistrationDate] IS NOT NULL) OR (i.[RegistrationDate] IS NOT NULL AND del.[RegistrationDate] IS NULL)) OR (i.[SchoolId_Unified] <> del.[SchoolId_Unified] OR (i.[SchoolId_Unified] IS NULL AND del.[SchoolId_Unified] IS NOT NULL) OR (i.[SchoolId_Unified] IS NOT NULL AND del.[SchoolId_Unified] IS NULL))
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
                AND EXISTS (SELECT 1 FROM [edfi].[CourseRegistration] r WHERE r.[DocumentId] = @firstDocumentId);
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
                    FROM [edfi].[CourseRegistration] r WITH (FORCESEEK)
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
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[CourseOffering_DocumentId] <> del.[CourseOffering_DocumentId] OR (i.[CourseOffering_DocumentId] IS NULL AND del.[CourseOffering_DocumentId] IS NOT NULL) OR (i.[CourseOffering_DocumentId] IS NOT NULL AND del.[CourseOffering_DocumentId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[CourseOffering_LocalCourseCode] AS varbinary(max)) <> CAST(del.[CourseOffering_LocalCourseCode] AS varbinary(max)) OR (i.[CourseOffering_LocalCourseCode] IS NULL AND del.[CourseOffering_LocalCourseCode] IS NOT NULL) OR (i.[CourseOffering_LocalCourseCode] IS NOT NULL AND del.[CourseOffering_LocalCourseCode] IS NULL)) OR (i.[RegistrationDate] <> del.[RegistrationDate] OR (i.[RegistrationDate] IS NULL AND del.[RegistrationDate] IS NOT NULL) OR (i.[RegistrationDate] IS NOT NULL AND del.[RegistrationDate] IS NULL)) OR (i.[SchoolId_Unified] <> del.[SchoolId_Unified] OR (i.[SchoolId_Unified] IS NULL AND del.[SchoolId_Unified] IS NOT NULL) OR (i.[SchoolId_Unified] IS NOT NULL AND del.[SchoolId_Unified] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[CourseRegistration] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
                    WHERE del.[DocumentId] IS NULL OR (i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[CourseOffering_DocumentId] <> del.[CourseOffering_DocumentId] OR (i.[CourseOffering_DocumentId] IS NULL AND del.[CourseOffering_DocumentId] IS NOT NULL) OR (i.[CourseOffering_DocumentId] IS NOT NULL AND del.[CourseOffering_DocumentId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[CourseOffering_LocalCourseCode] AS varbinary(max)) <> CAST(del.[CourseOffering_LocalCourseCode] AS varbinary(max)) OR (i.[CourseOffering_LocalCourseCode] IS NULL AND del.[CourseOffering_LocalCourseCode] IS NOT NULL) OR (i.[CourseOffering_LocalCourseCode] IS NOT NULL AND del.[CourseOffering_LocalCourseCode] IS NULL)) OR (i.[RegistrationDate] <> del.[RegistrationDate] OR (i.[RegistrationDate] IS NULL AND del.[RegistrationDate] IS NOT NULL) OR (i.[RegistrationDate] IS NOT NULL AND del.[RegistrationDate] IS NULL)) OR (i.[SchoolId_Unified] <> del.[SchoolId_Unified] OR (i.[SchoolId_Unified] IS NULL AND del.[SchoolId_Unified] IS NOT NULL) OR (i.[SchoolId_Unified] IS NOT NULL AND del.[SchoolId_Unified] IS NULL))
                    UNION
                    SELECT del.[DocumentId]
                    FROM deleted del
                    LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]
                    WHERE i.[DocumentId] IS NULL OR i.[DocumentId] <> del.[DocumentId]
                ) a
                INNER LOOP JOIN [edfi].[CourseRegistration] r WITH (FORCESEEK) ON r.[DocumentId] = a.[DocumentId]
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
    END
    ELSE
    BEGIN
        IF NOT (UPDATE([DocumentId]) OR UPDATE([SchoolId]))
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
    END
    DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
    IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
    BEGIN
        RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
    END;
END;
GO

