// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using SecurityDriven;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed record DmsSchoolYearInspection(
    DatabaseInspection Result,
    IReadOnlyList<int> MissingYears,
    short? ResourceKeyId = null,
    string? CacheLifecycleState = null
);

internal sealed record InsertedSchoolYear(
    int SchoolYear,
    long DocumentId,
    Guid DocumentUuid,
    long ContentVersion,
    string Description
);

internal static class DmsSchoolYears
{
    private const string EdFiProjectName = "Ed-Fi";
    private const string SchoolYearResourceName = "SchoolYearType";

    private static readonly HashSet<string> SupportedCacheLifecycleStates = new(StringComparer.Ordinal)
    {
        "Disabled",
        "Resetting",
        "Rebuilding",
        "Tracking",
    };

    private const string PostgresqlReadCheck = """
        SELECT EXISTS (
            SELECT 1
            FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid
            WHERE ns.nspname = 'edfi' AND t.relname = 'SchoolYearType'
              AND t.relkind = 'r' AND t.relpersistence = 'p' AND NOT t.relispartition
              AND pg_catalog.has_schema_privilege(ns.oid, 'USAGE')
              AND pg_catalog.has_table_privilege(t.oid, 'SELECT')
              AND a.attname = 'SchoolYear' AND NOT a.attisdropped
              AND a.atttypid = 'pg_catalog.int4'::pg_catalog.regtype
        )
        """;

    private const string MssqlReadCheck = """
        SELECT CASE WHEN EXISTS (
            SELECT 1
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = t.object_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'edfi' AND DATALENGTH(s.name) = DATALENGTH(N'edfi')
              AND t.name COLLATE Latin1_General_100_BIN2 = N'SchoolYearType' AND DATALENGTH(t.name) = DATALENGTH(N'SchoolYearType')
              AND t.is_memory_optimized = 0 AND t.temporal_type = 0
              AND HAS_PERMS_BY_NAME(N'edfi.SchoolYearType', 'OBJECT', 'SELECT') = 1
              AND c.name COLLATE Latin1_General_100_BIN2 = N'SchoolYear' AND DATALENGTH(c.name) = DATALENGTH(N'SchoolYear')
              AND c.user_type_id = TYPE_ID(N'int')
        ) THEN 1 ELSE 0 END
        """;

    private const string PostgresqlWritePrerequisites = """
        SELECT CASE
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            WHERE ns.nspname = 'dms' AND t.relname = 'Document'
              AND t.relkind = 'r' AND t.relpersistence = 'p' AND NOT t.relispartition
              AND pg_catalog.has_schema_privilege(ns.oid, 'USAGE')
              AND pg_catalog.has_table_privilege(t.oid, 'SELECT')
              AND pg_catalog.has_table_privilege(t.oid, 'INSERT')
              AND (SELECT count(*) FROM pg_catalog.pg_attribute a
                   WHERE a.attrelid = t.oid AND NOT a.attisdropped
                     AND a.attname IN ('DocumentId', 'DocumentUuid', 'ResourceKeyId', 'CreatedByOwnershipTokenId', 'ContentVersion')) = 5
        ) THEN 'dms.Document table or required insert privileges are missing.'
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            WHERE ns.nspname = 'edfi' AND t.relname = 'SchoolYearType'
              AND t.relkind = 'r' AND t.relpersistence = 'p' AND NOT t.relispartition
              AND pg_catalog.has_schema_privilege(ns.oid, 'USAGE')
              AND pg_catalog.has_table_privilege(t.oid, 'SELECT')
              AND pg_catalog.has_table_privilege(t.oid, 'INSERT')
              AND (SELECT count(*) FROM pg_catalog.pg_attribute a
                   WHERE a.attrelid = t.oid AND NOT a.attisdropped
                     AND a.attname IN ('DocumentId', 'CurrentSchoolYear', 'SchoolYear', 'SchoolYearDescription', 'ContentVersion', 'ContentCreatedAt', 'ContentLastModifiedAt')) = 7
        ) THEN 'edfi.SchoolYearType table or required insert privileges are missing.'
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class s
            JOIN pg_catalog.pg_namespace ns ON ns.oid = s.relnamespace
            WHERE ns.nspname = 'dms' AND s.relname = 'ChangeVersionSequence' AND s.relkind = 'S'
              AND pg_catalog.has_sequence_privilege(s.oid, 'USAGE, UPDATE')
        ) THEN 'School-year seeding requires dms.ChangeVersionSequence with USAGE or UPDATE.'
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            WHERE ns.nspname = 'dms' AND t.relname = 'DocumentCacheState'
              AND t.relkind = 'r' AND t.relpersistence = 'p' AND NOT t.relispartition
              AND pg_catalog.has_table_privilege(t.oid, 'SELECT')
              AND (SELECT count(*) FROM pg_catalog.pg_attribute a
                   WHERE a.attrelid = t.oid AND NOT a.attisdropped
                     AND a.attname IN ('StateId', 'ProjectionLifecycleState')) = 2
        ) THEN 'dms.DocumentCacheState table is missing or unreadable.'
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            WHERE ns.nspname = 'dms' AND t.relname = 'DocumentProjectionWork'
              AND t.relkind = 'r' AND t.relpersistence = 'p' AND NOT t.relispartition
              AND pg_catalog.has_table_privilege(t.oid, 'SELECT')
              AND (SELECT count(*) FROM pg_catalog.pg_attribute a
                   WHERE a.attrelid = t.oid AND NOT a.attisdropped
                     AND a.attname IN ('DocumentId', 'RequiredContentVersion', 'FirstEnqueuedAt', 'LastEnqueuedAt')) = 4
        ) THEN 'dms.DocumentProjectionWork table is missing or unreadable.'
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_trigger g
            JOIN pg_catalog.pg_class t ON t.oid = g.tgrelid
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            WHERE ns.nspname = 'edfi' AND t.relname = 'SchoolYearType'
              AND NOT g.tgisinternal AND g.tgname = 'TR_SchoolYearType_Stamp'
              AND (g.tgenabled = 'A' OR (g.tgenabled = 'O'
                   AND pg_catalog.current_setting('session_replication_role') IN ('origin', 'local')))
        ) THEN 'Required enabled trigger edfi.TR_SchoolYearType_Stamp is missing or disabled.'
        WHEN NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_trigger g
            JOIN pg_catalog.pg_class t ON t.oid = g.tgrelid
            JOIN pg_catalog.pg_namespace ns ON ns.oid = t.relnamespace
            WHERE ns.nspname = 'dms' AND t.relname = 'Document'
              AND NOT g.tgisinternal AND g.tgname = 'TR_Document_EnqueueProjectionInsert'
              AND (g.tgenabled = 'A' OR (g.tgenabled = 'O'
                   AND pg_catalog.current_setting('session_replication_role') IN ('origin', 'local')))
        ) THEN 'Required enabled trigger dms.TR_Document_EnqueueProjectionInsert is missing or disabled.'
        END
        """;

    private const string MssqlWritePrerequisites = """
        SELECT CASE
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'dms' AND DATALENGTH(s.name) = DATALENGTH(N'dms')
              AND t.name COLLATE Latin1_General_100_BIN2 = N'Document' AND DATALENGTH(t.name) = DATALENGTH(N'Document')
              AND t.is_memory_optimized = 0 AND t.temporal_type = 0
              AND HAS_PERMS_BY_NAME(N'dms.Document', 'OBJECT', 'SELECT') = 1
              AND HAS_PERMS_BY_NAME(N'dms.Document', 'OBJECT', 'INSERT') = 1
              AND (SELECT COUNT(*) FROM sys.columns c
                   WHERE c.object_id = t.object_id
                     AND c.name COLLATE Latin1_General_100_BIN2 IN (N'DocumentId', N'DocumentUuid', N'ResourceKeyId', N'CreatedByOwnershipTokenId', N'ContentVersion')) = 5
        ) THEN 'dms.Document table or required insert privileges are missing.'
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'edfi' AND DATALENGTH(s.name) = DATALENGTH(N'edfi')
              AND t.name COLLATE Latin1_General_100_BIN2 = N'SchoolYearType' AND DATALENGTH(t.name) = DATALENGTH(N'SchoolYearType')
              AND t.is_memory_optimized = 0 AND t.temporal_type = 0
              AND HAS_PERMS_BY_NAME(N'edfi.SchoolYearType', 'OBJECT', 'SELECT') = 1
              AND HAS_PERMS_BY_NAME(N'edfi.SchoolYearType', 'OBJECT', 'INSERT') = 1
              AND (SELECT COUNT(*) FROM sys.columns c
                   WHERE c.object_id = t.object_id
                     AND c.name COLLATE Latin1_General_100_BIN2 IN (N'DocumentId', N'CurrentSchoolYear', N'SchoolYear', N'SchoolYearDescription', N'ContentVersion', N'ContentCreatedAt', N'ContentLastModifiedAt')) = 7
        ) THEN 'edfi.SchoolYearType table or required insert privileges are missing.'
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.sequences sq
            JOIN sys.schemas s ON s.schema_id = sq.schema_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'dms' AND DATALENGTH(s.name) = DATALENGTH(N'dms')
              AND sq.name COLLATE Latin1_General_100_BIN2 = N'ChangeVersionSequence' AND DATALENGTH(sq.name) = DATALENGTH(N'ChangeVersionSequence')
              AND (HAS_PERMS_BY_NAME(N'dms.ChangeVersionSequence', 'OBJECT', 'UPDATE') = 1 OR EXISTS (
                  SELECT 1 FROM sys.default_constraints dc
                  WHERE dc.parent_object_id = OBJECT_ID(N'dms.Document', N'U')
                    AND dc.parent_column_id = COLUMNPROPERTY(dc.parent_object_id, N'ContentVersion', 'ColumnId')
                    AND dc.definition COLLATE Latin1_General_100_BIN2 = N'(NEXT VALUE FOR [dms].[ChangeVersionSequence])'
                    AND OBJECTPROPERTY(dc.object_id, 'OwnerId') = OBJECTPROPERTY(sq.object_id, 'OwnerId')
              ))
        ) THEN 'dms.ChangeVersionSequence is missing or requires UPDATE when the document default does not supply access.'
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'dms' AND DATALENGTH(s.name) = DATALENGTH(N'dms')
              AND t.name COLLATE Latin1_General_100_BIN2 = N'DocumentCacheState' AND DATALENGTH(t.name) = DATALENGTH(N'DocumentCacheState')
              AND t.is_memory_optimized = 0 AND t.temporal_type = 0
              AND HAS_PERMS_BY_NAME(N'dms.DocumentCacheState', 'OBJECT', 'SELECT') = 1
              AND (SELECT COUNT(*) FROM sys.columns c
                   WHERE c.object_id = t.object_id
                     AND c.name COLLATE Latin1_General_100_BIN2 IN (N'StateId', N'ProjectionLifecycleState')) = 2
        ) THEN 'dms.DocumentCacheState table is missing or unreadable.'
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'dms' AND DATALENGTH(s.name) = DATALENGTH(N'dms')
              AND t.name COLLATE Latin1_General_100_BIN2 = N'DocumentProjectionWork' AND DATALENGTH(t.name) = DATALENGTH(N'DocumentProjectionWork')
              AND t.is_memory_optimized = 0 AND t.temporal_type = 0
              AND HAS_PERMS_BY_NAME(N'dms.DocumentProjectionWork', 'OBJECT', 'SELECT') = 1
              AND (SELECT COUNT(*) FROM sys.columns c
                   WHERE c.object_id = t.object_id
                     AND c.name COLLATE Latin1_General_100_BIN2 IN (N'DocumentId', N'RequiredContentVersion', N'FirstEnqueuedAt', N'LastEnqueuedAt')) = 4
        ) THEN 'dms.DocumentProjectionWork table is missing or unreadable.'
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.triggers g
            WHERE g.parent_class = 1 AND g.parent_id = OBJECT_ID(N'edfi.SchoolYearType')
              AND g.name COLLATE Latin1_General_100_BIN2 = N'TR_SchoolYearType_Stamp'
              AND DATALENGTH(g.name) = DATALENGTH(N'TR_SchoolYearType_Stamp')
              AND g.is_disabled = 0
        ) THEN 'Required enabled trigger edfi.TR_SchoolYearType_Stamp is missing or disabled.'
        WHEN NOT EXISTS (
            SELECT 1 FROM sys.triggers g
            WHERE g.parent_class = 1 AND g.parent_id = OBJECT_ID(N'dms.Document')
              AND g.name COLLATE Latin1_General_100_BIN2 = N'TR_Document_EnqueueProjectionWork'
              AND DATALENGTH(g.name) = DATALENGTH(N'TR_Document_EnqueueProjectionWork')
              AND g.is_disabled = 0
        ) THEN 'Required enabled trigger dms.TR_Document_EnqueueProjectionWork is missing or disabled.'
        END
        """;

    private const string MssqlProjectionWorkWriteCheck = """
        SELECT CASE WHEN OBJECTPROPERTY(OBJECT_ID(N'dms.TR_Document_EnqueueProjectionWork', N'TR'), 'OwnerId')
                       = OBJECTPROPERTY(OBJECT_ID(N'dms.DocumentProjectionWork', N'U'), 'OwnerId')
                      OR (HAS_PERMS_BY_NAME(N'dms.DocumentProjectionWork', 'OBJECT', 'INSERT') = 1
                          AND HAS_PERMS_BY_NAME(N'dms.DocumentProjectionWork', 'OBJECT', 'UPDATE', N'RequiredContentVersion', 'COLUMN') = 1
                          AND HAS_PERMS_BY_NAME(N'dms.DocumentProjectionWork', 'OBJECT', 'UPDATE', N'LastEnqueuedAt', 'COLUMN') = 1)
                    THEN 1 ELSE 0 END
        """;

    internal static DmsSchoolYearInspection Inspect(
        DbConnection connection,
        DatabaseProvider provider,
        DmsSchoolYearRange range,
        short? resourceKeyId,
        DbTransaction? transaction = null
    )
    {
        if (range.Start > range.End)
        {
            return new(new(UpgradeState.Blocked, "The configured school-year range is invalid."), []);
        }

        bool postgres = provider == DatabaseProvider.Postgresql;
        if (
            !connection.ExecuteScalar<bool>(
                postgres ? PostgresqlReadCheck : MssqlReadCheck,
                transaction: transaction
            )
        )
        {
            return new(new(UpgradeState.Blocked, "edfi.SchoolYearType is missing or unreadable."), []);
        }

        var existing = connection
            .Query<int>(
                """
                SELECT DISTINCT "SchoolYear"
                FROM edfi."SchoolYearType"
                WHERE "SchoolYear" BETWEEN @Start AND @End
                """,
                new { range.Start, range.End },
                transaction: transaction
            )
            .ToHashSet();

        int[] missing = Enumerable
            .Range(range.Start, range.End - range.Start + 1)
            .Where(year => !existing.Contains(year))
            .ToArray();
        string summary = FormatSummary(range, missing);

        if (resourceKeyId is null)
        {
            return new(
                new(
                    UpgradeState.Blocked,
                    $"{summary} The release inventory is missing the Ed-Fi SchoolYearType ResourceKeyId."
                ),
                missing
            );
        }

        try
        {
            var keys = connection
                .Query<(short ResourceKeyId, string ProjectName, string ResourceName)>(
                    """
                    SELECT "ResourceKeyId", "ProjectName", "ResourceName"
                    FROM dms."ResourceKey"
                    WHERE "ProjectName" = @ProjectName AND "ResourceName" = @ResourceName
                    """,
                    new { ProjectName = EdFiProjectName, ResourceName = SchoolYearResourceName },
                    transaction: transaction
                )
                .Where(k =>
                    string.Equals(k.ProjectName, EdFiProjectName, StringComparison.Ordinal)
                    && string.Equals(k.ResourceName, SchoolYearResourceName, StringComparison.Ordinal)
                )
                .ToArray();
            if (keys is not [var match])
            {
                return new(
                    new(
                        UpgradeState.Blocked,
                        $"{summary} dms.ResourceKey must contain exactly one entry for Ed-Fi SchoolYearType."
                    ),
                    missing
                );
            }
            if (match.ResourceKeyId != resourceKeyId)
            {
                return new(
                    new(
                        UpgradeState.Blocked,
                        $"{summary} Ed-Fi SchoolYearType ResourceKeyId is {match.ResourceKeyId} in dms.ResourceKey, expected {resourceKeyId} for the approved schema set."
                    ),
                    missing
                );
            }
        }
        catch (DbException ex)
        {
            return new(
                new(
                    UpgradeState.Blocked,
                    ProviderError.AppendCode(
                        $"{summary} Unable to read dms.ResourceKey for Ed-Fi SchoolYearType.",
                        ex
                    )
                ),
                missing
            );
        }

        if (missing.Length == 0)
        {
            return new(new(UpgradeState.Target, summary), missing, resourceKeyId);
        }

        var prerequisiteFailure = connection.QuerySingleOrDefault<string?>(
            postgres ? PostgresqlWritePrerequisites : MssqlWritePrerequisites,
            transaction: transaction
        );
        if (prerequisiteFailure is not null)
        {
            return new(new(UpgradeState.Blocked, $"{summary} {prerequisiteFailure}"), missing, resourceKeyId);
        }

        var cacheStates = connection
            .Query<(short StateId, string? ProjectionLifecycleState)>(
                """
                SELECT "StateId", "ProjectionLifecycleState"
                FROM dms."DocumentCacheState"
                """,
                transaction: transaction
            )
            .AsList();
        if (cacheStates is not [var cacheState] || cacheState.StateId != 1)
        {
            return new(
                new(
                    UpgradeState.Blocked,
                    $"{summary} dms.DocumentCacheState singleton row (StateId = 1) is missing or unreadable."
                ),
                missing,
                resourceKeyId
            );
        }
        if (
            cacheState.ProjectionLifecycleState is null
            || !SupportedCacheLifecycleStates.Contains(cacheState.ProjectionLifecycleState)
        )
        {
            return new(
                new(
                    UpgradeState.Blocked,
                    $"{summary} dms.DocumentCacheState.ProjectionLifecycleState must be Disabled, Resetting, Rebuilding, or Tracking."
                ),
                missing,
                resourceKeyId
            );
        }
        if (
            !postgres
            && !string.Equals(cacheState.ProjectionLifecycleState, "Disabled", StringComparison.Ordinal)
            && !connection.ExecuteScalar<bool>(MssqlProjectionWorkWriteCheck, transaction: transaction)
        )
        {
            return new(
                new(
                    UpgradeState.Blocked,
                    $"{summary} The projection trigger requires INSERT on dms.DocumentProjectionWork and UPDATE on its RequiredContentVersion and LastEnqueuedAt columns when ownership does not supply access."
                ),
                missing,
                resourceKeyId
            );
        }

        return new(
            new(UpgradeState.Pending, summary),
            missing,
            resourceKeyId,
            cacheState.ProjectionLifecycleState
        );
    }

    internal static (IReadOnlyList<InsertedSchoolYear> Inserted, DatabaseInspection? Failure) Insert(
        DbConnection connection,
        DatabaseProvider provider,
        DbTransaction transaction,
        short resourceKeyId,
        IReadOnlyList<int> missingYears
    )
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        string insertDocumentSql = postgres
            ? """
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId", "CreatedByOwnershipTokenId")
                VALUES (@DocumentUuid, @ResourceKeyId, NULL)
                RETURNING "DocumentId", "ContentVersion"
                """
            : """
                DECLARE @Inserted TABLE ("DocumentId" bigint NOT NULL, "ContentVersion" bigint NOT NULL);
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId", "CreatedByOwnershipTokenId")
                OUTPUT inserted."DocumentId", inserted."ContentVersion" INTO @Inserted ("DocumentId", "ContentVersion")
                VALUES (@DocumentUuid, @ResourceKeyId, NULL);
                SELECT "DocumentId", "ContentVersion" FROM @Inserted;
                """;
        const string insertSchoolYearSql = """
            INSERT INTO edfi."SchoolYearType" ("DocumentId", "CurrentSchoolYear", "SchoolYear", "SchoolYearDescription")
            VALUES (@DocumentId, @CurrentSchoolYear, @SchoolYear, @SchoolYearDescription)
            """;

        var inserted = new List<InsertedSchoolYear>(missingYears.Count);
        foreach (int year in missingYears)
        {
            try
            {
                Guid documentUuid = FastGuid.NewPostgreSqlGuid();
                string description = FormatDescription(year);
                var (documentId, contentVersion) = connection.QuerySingle<(long, long)>(
                    insertDocumentSql,
                    new { DocumentUuid = documentUuid, ResourceKeyId = resourceKeyId },
                    transaction: transaction
                );
                connection.Execute(
                    insertSchoolYearSql,
                    new
                    {
                        DocumentId = documentId,
                        CurrentSchoolYear = false,
                        SchoolYear = year,
                        SchoolYearDescription = description,
                    },
                    transaction: transaction
                );
                inserted.Add(new(year, documentId, documentUuid, contentVersion, description));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return (
                    inserted,
                    new(
                        UpgradeState.Blocked,
                        ProviderError.AppendCode(
                            $"School-year migration failed before commit at school year {year}.",
                            ex
                        )
                    )
                );
            }
        }
        return (inserted, null);
    }

    private sealed record VerifiedSchoolYearRow(
        long DocumentId,
        Guid DocumentUuid,
        short ResourceKeyId,
        short? CreatedByOwnershipTokenId,
        long DocumentContentVersion,
        int SchoolYear,
        string SchoolYearDescription,
        bool CurrentSchoolYear,
        long RowContentVersion,
        DateTime ContentCreatedAt,
        DateTime ContentLastModifiedAt,
        long? ProjectionRequiredContentVersion
    );

    internal static DatabaseInspection? Verify(
        DbConnection connection,
        DatabaseProvider provider,
        DbTransaction transaction,
        short resourceKeyId,
        string expectedLifecycleState,
        IReadOnlyList<InsertedSchoolYear> inserted
    )
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        string sql = postgres
            ? """
                SELECT d."DocumentId", d."DocumentUuid", d."ResourceKeyId", d."CreatedByOwnershipTokenId",
                       d."ContentVersion" AS "DocumentContentVersion",
                       s."SchoolYear", s."SchoolYearDescription", s."CurrentSchoolYear",
                       s."ContentVersion" AS "RowContentVersion",
                       s."ContentCreatedAt", s."ContentLastModifiedAt",
                       w."RequiredContentVersion" AS "ProjectionRequiredContentVersion"
                FROM dms."Document" d
                JOIN edfi."SchoolYearType" s ON s."DocumentId" = d."DocumentId"
                LEFT JOIN dms."DocumentProjectionWork" w ON w."DocumentId" = d."DocumentId"
                WHERE d."DocumentId" = ANY(@DocumentIds)
                """
            : """
                SELECT d."DocumentId", d."DocumentUuid", d."ResourceKeyId", d."CreatedByOwnershipTokenId",
                       d."ContentVersion" AS "DocumentContentVersion",
                       s."SchoolYear", s."SchoolYearDescription", s."CurrentSchoolYear",
                       s."ContentVersion" AS "RowContentVersion",
                       s."ContentCreatedAt", s."ContentLastModifiedAt",
                       w."RequiredContentVersion" AS "ProjectionRequiredContentVersion"
                FROM dms."Document" d
                JOIN edfi."SchoolYearType" s ON s."DocumentId" = d."DocumentId"
                LEFT JOIN dms."DocumentProjectionWork" w ON w."DocumentId" = d."DocumentId"
                WHERE d."DocumentId" IN @DocumentIds
                """;

        long[] documentIds = inserted.Select(item => item.DocumentId).ToArray();
        var rows = connection
            .Query<VerifiedSchoolYearRow>(sql, new { DocumentIds = documentIds }, transaction: transaction)
            .ToDictionary(row => row.DocumentId);

        bool expectProjectionWork = !string.Equals(
            expectedLifecycleState,
            "Disabled",
            StringComparison.Ordinal
        );
        foreach (var expected in inserted)
        {
            if (!rows.TryGetValue(expected.DocumentId, out var actual))
            {
                return new(
                    UpgradeState.Blocked,
                    $"School year {expected.SchoolYear} verification failed: inserted document/resource pair is missing."
                );
            }
            if (
                actual.DocumentUuid != expected.DocumentUuid
                || actual.ResourceKeyId != resourceKeyId
                || actual.CreatedByOwnershipTokenId is not null
                || actual.DocumentContentVersion != expected.ContentVersion
                || actual.DocumentContentVersion <= 0
                || actual.SchoolYear != expected.SchoolYear
                || !string.Equals(
                    actual.SchoolYearDescription,
                    expected.Description,
                    StringComparison.Ordinal
                )
                || actual.CurrentSchoolYear
                || actual.RowContentVersion != expected.ContentVersion
                || actual.ContentCreatedAt != actual.ContentLastModifiedAt
            )
            {
                return new(
                    UpgradeState.Blocked,
                    $"School year {expected.SchoolYear} verification failed: stored document or school-year values differ from expected."
                );
            }
            bool projectionMatches = expectProjectionWork
                ? actual.ProjectionRequiredContentVersion == expected.ContentVersion
                : actual.ProjectionRequiredContentVersion is null;
            if (!projectionMatches)
            {
                return new(
                    UpgradeState.Blocked,
                    $"School year {expected.SchoolYear} verification failed: projection work state does not match cache lifecycle."
                );
            }
        }
        return null;
    }

    internal static string FormatDescription(int year) => $"{year - 1}-{year}";

    private static string FormatSummary(DmsSchoolYearRange range, int[] missing) =>
        missing.Length == 0
            ? $"Missing Ed-Fi school years ({range.Start}-{range.End}): none."
            : $"Missing Ed-Fi school years ({range.Start}-{range.End}): {string.Join(", ", missing)}.";
}
