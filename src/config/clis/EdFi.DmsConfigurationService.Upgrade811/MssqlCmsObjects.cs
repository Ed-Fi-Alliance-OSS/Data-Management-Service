// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class MssqlCmsObjects
{
    private const string Manage = "DataStoreManage";
    private const string Reserved = "DataStoreManage_0041_Expected";
    private const string Target = "EducationOrganizationSnapshotTarget";
    private const string Snapshot = "EducationOrganizationSnapshot";

    // Resolve names using the selected database's identifier collation, including a conflicting non-table.
    private const string Tables = """
        SELECT names.name, o.object_id, CAST(CASE WHEN o.type = 'U' AND t.temporal_type = 0
            AND t.is_memory_optimized = 0 AND t.is_filetable = 0 THEN 1 ELSE 0 END AS bit)
        FROM (VALUES (@Manage), (@Reserved), (@Target), (@Snapshot)) AS names(name)
        JOIN sys.objects o ON o.object_id = OBJECT_ID(N'dmscs.' + names.name)
        LEFT JOIN sys.tables t ON t.object_id = o.object_id
        """;

    // An object-level DENY can hide even a reserved name from a schema-level catalog reader.
    private const string CanVerifyAbsentNames = """
        SELECT CAST(CASE WHEN HAS_PERMS_BY_NAME(N'dmscs', 'SCHEMA', 'VIEW DEFINITION') = 1
            AND NOT EXISTS (
                SELECT 1 FROM sys.database_permissions p JOIN sys.user_token u ON u.principal_id = p.grantee_principal_id
                WHERE p.class = 1 AND p.state = 'D' AND p.permission_name IN ('VIEW DEFINITION', 'CONTROL')
                    AND OBJECT_NAME(p.major_id) IS NULL
            ) THEN 1 ELSE 0 END AS bit)
        """;

    // Produce the release catalog's column representation. Ignore consumed IDENTITY values
    // and the generated name of 0041's anonymous default constraint.
    private const string Columns = """
        SELECT c.column_id, (SELECT c.name AS name,
            ty.name + CASE WHEN ty.name = 'datetime2' THEN CONCAT('(', c.scale, ')')
                WHEN ty.name IN ('nvarchar', 'varchar', 'binary', 'varbinary') THEN
                   CASE WHEN c.max_length = -1 THEN '(max)' ELSE CONCAT('(',
                       c.max_length / CASE WHEN ty.name = 'nvarchar' THEN 2 ELSE 1 END, ')') END
                ELSE '' END AS type,
            c.is_nullable AS nullable, c.collation_name AS collation,
            cc.definition AS persistedExpression, dc.definition AS [default],
            CASE WHEN dc.is_system_named = 0 THEN dc.name END AS defaultConstraint,
            CONVERT(bigint, ic.seed_value) AS [identity.seed],
            CONVERT(bigint, ic.increment_value) AS [identity.increment],
            CASE WHEN c.user_type_id <> c.system_type_id OR c.is_rowguidcol = 1 OR c.is_hidden = 1
                OR c.is_sparse = 1 OR c.is_column_set = 1 OR c.generated_always_type <> 0
                OR c.is_ansi_padded <> CASE WHEN ty.name IN ('nvarchar','varchar','binary','varbinary') THEN 1 ELSE 0 END
                OR c.is_computed = 1 AND (cc.is_persisted = 0 OR cc.definition IS NULL)
                OR c.default_object_id <> 0 AND dc.definition IS NULL OR c.rule_object_id <> 0
                OR c.is_identity = 1 AND (ic.is_not_for_replication = 1 OR ic.seed_value IS NULL)
                THEN 1 END AS incompatible
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
        FROM sys.columns c LEFT JOIN sys.types ty ON ty.user_type_id = c.system_type_id
        LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
        LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
        WHERE c.object_id = @Id ORDER BY c.column_id
        """;

    private const string Checks = """
        SELECT ck.name, (SELECT COL_NAME(@Id, ck.parent_column_id) AS [column], ck.definition AS definition
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
        FROM sys.check_constraints ck WHERE ck.parent_object_id = @Id AND ck.name IN @Names AND ck.is_disabled = 0
            AND ck.is_not_trusted = 0 AND ck.is_not_for_replication = 0
        """;

    // All shipped FKs on these three tables have one column and reference the dmscs schema.
    private const string ForeignKeys = """
        SELECT f.name, (SELECT COL_NAME(@Id, k.parent_column_id) AS [column],
            CONCAT('dmscs.', OBJECT_NAME(f.referenced_object_id), '(',
                COL_NAME(f.referenced_object_id, k.referenced_column_id), ')') AS [references],
            f.delete_referential_action_desc AS onDelete, f.update_referential_action_desc AS onUpdate
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
        FROM sys.foreign_keys f
        JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id AND k.constraint_column_id = 1
        WHERE f.parent_object_id = @Id AND f.name IN @Names AND OBJECT_SCHEMA_NAME(f.referenced_object_id) = N'dmscs'
            AND NOT EXISTS (SELECT 1 FROM sys.foreign_key_columns more
                WHERE more.constraint_object_id = f.object_id AND more.constraint_column_id > 1)
            AND f.is_disabled = 0 AND f.is_not_trusted = 0 AND f.is_not_for_replication = 0
        """;

    private const string Indexes = """
        SELECT i.name, (SELECT i.type_desc AS type, JSON_QUERY(keys.names) AS keys,
            CASE WHEN i.is_unique = 1 THEN i.is_unique END AS [unique],
            CASE k.type WHEN 'PK' THEN 'PRIMARY KEY' WHEN 'UQ' THEN 'UNIQUE' END AS [constraint],
            i.filter_definition AS filter
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
        FROM sys.indexes i
        LEFT JOIN sys.key_constraints k ON k.parent_object_id = i.object_id AND k.unique_index_id = i.index_id
        CROSS APPLY (SELECT '[' + STRING_AGG(CONVERT(nvarchar(max),
                '"' + STRING_ESCAPE(c.name, 'json') + '"'), ',') WITHIN GROUP (ORDER BY kc.key_ordinal) + ']' AS names,
                MAX(CASE WHEN kc.key_ordinal = 0 OR kc.is_descending_key = 1 OR kc.is_included_column = 1
                    THEN 1 ELSE 0 END) AS incompatible
            FROM sys.index_columns kc JOIN sys.columns c ON c.object_id = kc.object_id AND c.column_id = kc.column_id
            WHERE kc.object_id = i.object_id AND kc.index_id = i.index_id) AS keys
        WHERE i.object_id = @Id AND i.name IN @Names AND i.is_disabled = 0 AND i.is_hypothetical = 0
            AND i.ignore_dup_key = 0 AND keys.incompatible = 0 AND (k.name IS NULL OR k.name = i.name)
            AND (i.has_filter = 0 OR i.filter_definition IS NOT NULL)
        """;

    private const string EligibleParentKey = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id AND c.name = N'Id'
            JOIN sys.indexes i ON i.object_id = t.object_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                AND ic.key_ordinal = 1 AND ic.is_included_column = 0 AND ic.column_id = c.column_id
            WHERE t.object_id = OBJECT_ID(@Table, N'U')
              AND t.temporal_type <> 1 AND t.is_memory_optimized = 0
              AND t.is_external = 0 AND t.is_filetable = 0
              AND c.system_type_id = TYPE_ID(@Type)
              AND i.is_unique = 1 AND i.type IN (1, 2)
              AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
              AND NOT EXISTS (
                  SELECT 1 FROM sys.index_columns more
                  WHERE more.object_id = i.object_id AND more.index_id = i.index_id AND more.key_ordinal > 1
              )
        ) THEN 1 ELSE 0 END AS bit),
        ISNULL(HAS_PERMS_BY_NAME(@Table, 'OBJECT', 'REFERENCES', N'Id', 'COLUMN'), 0)
        """;

    internal static string? Inspect(DbConnection connection, CmsJournal journal, JsonElement catalog)
    {
        var objects = connection
            .Query<(string Name, int Id, bool OrdinaryTable)>(
                Tables,
                new
                {
                    Manage,
                    Reserved,
                    Target,
                    Snapshot,
                }
            )
            .ToDictionary(row => row.Name);
        var boundary = journal.CheckObjectBoundary(
            objects.ContainsKey(Manage),
            objects.ContainsKey(Reserved),
            objects.ContainsKey(Target),
            objects.ContainsKey(Snapshot)
        );
        if (boundary is not null)
        {
            return boundary;
        }

        if (journal.IsPending(CmsJournal.Manage) || !objects.ContainsKey(Target))
        {
            if (!connection.ExecuteScalar<bool>(CanVerifyAbsentNames))
            {
                return "Cannot verify the names required by the pending CMS scripts without visibility of dmscs object definitions.";
            }
            foreach (var (table, type) in new[] { ("Tenant", "bigint"), ("DataStore", "int") })
            {
                var (eligible, canReference) = connection.QuerySingle<(bool, bool)>(
                    EligibleParentKey,
                    new { Table = $"dmscs.{table}", Type = type }
                );
                if (!eligible)
                {
                    return $"Pending CMS foreign keys require dmscs.{table}(Id) to resolve to an FK-compatible column backed by an eligible single-column unique key.";
                }
                if (!canReference)
                {
                    var script = journal.IsPending(CmsJournal.Manage)
                        ? CmsJournal.Manage
                        : CmsJournal.Snapshots;
                    return $"The pending CMS script {script} requires REFERENCES on dmscs.{table}(Id).";
                }
            }
            // 0041 creates a comparison table on replay. 0042 skips creation when its tables exist.
            var missingPrivilege = connection.ExecuteScalar<string?>(
                """
                SELECT CASE
                    WHEN ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'), 0) <> 1
                        THEN 'CREATE TABLE on the selected database'
                    WHEN ISNULL(HAS_PERMS_BY_NAME(N'dmscs', 'SCHEMA', 'ALTER'), 0) <> 1
                        THEN 'ALTER on schema dmscs'
                END
                """
            );
            if (missingPrivilege is not null)
            {
                var script = journal.IsPending(CmsJournal.Manage) ? "0041" : "0042";
                return $"The pending CMS script {script} requires {missingPrivilege}.";
            }
            // The snapshot FK references a table that 0042 itself creates, so check the schema grant.
            if (
                !objects.ContainsKey(Target)
                && connection.ExecuteScalar<int?>(
                    "SELECT HAS_PERMS_BY_NAME(N'dmscs', 'SCHEMA', 'REFERENCES')"
                ) != 1
            )
            {
                return $"The pending CMS script {CmsJournal.Snapshots} requires REFERENCES on schema dmscs for {Target}(DataStoreId).";
            }
        }

        var defaultCollation = connection.QuerySingle<string>(
            "SELECT CONVERT(sysname, DATABASEPROPERTYEX(DB_NAME(), 'Collation'))"
        );
        foreach (var name in new[] { Manage, Target, Snapshot })
        {
            var reference = JsonNode.Parse(
                catalog.GetProperty("targetTables").GetProperty(name).GetRawText()
            )!;
            var exists = objects.TryGetValue(name, out var obj);
            if (!exists || (name == Manage && journal.IsPending(CmsJournal.Manage)))
            {
                // The 0041 replay creates an empty sibling with renamed constraints.
                // SQL Server scopes constraint names to the schema, and index names to the table.
                var created = exists ? Reserved : name;
                var names = ConstraintNames(reference)
                    .Select(n => n.Replace(name, created, StringComparison.Ordinal))
                    .ToArray();
                if (
                    connection.ExecuteScalar<int>(
                        "SELECT COUNT(*) FROM sys.objects WHERE schema_id = SCHEMA_ID(N'dmscs') AND name IN @Names",
                        new { Names = names }
                    ) > 0
                )
                {
                    return $"A constraint name required to create dmscs.{created} is already in use.";
                }
            }
            if (!exists)
            {
                continue;
            }
            if (!obj.OrdinaryTable)
            {
                return $"{name} must be a non-temporal, disk-based user table with is_filetable disabled.";
            }
            // The replay's COUNT_BIG(*) WITH (TABLOCKX, HOLDLOCK) requires all columns to be readable.
            if (
                name == Manage
                && journal.IsPending(CmsJournal.Manage)
                && connection.ExecuteScalar<int>(
                    """
                    SELECT COUNT(*) FROM sys.columns
                    WHERE object_id = @Id
                      AND ISNULL(HAS_PERMS_BY_NAME(N'dmscs.DataStoreManage', 'OBJECT', 'SELECT', name, 'COLUMN'), 0) <> 1
                    """,
                    new { obj.Id }
                ) > 0
            )
            {
                return $"Replay of CMS script {CmsJournal.Manage} requires SELECT on dmscs.DataStoreManage.";
            }
            var blocker = InspectTable(connection, name, obj.Id, reference, defaultCollation);
            if (blocker is not null)
            {
                return blocker;
            }
        }
        return null;
    }

    private static IEnumerable<string> ConstraintNames(JsonNode table) =>
        table["checks"]!
            .AsObject()
            .Select(p => p.Key)
            .Concat(table["foreignKeys"]!.AsObject().Select(p => p.Key))
            .Concat(
                table["indexes"]!.AsObject().Where(p => p.Value!["constraint"] is not null).Select(p => p.Key)
            )
            .Concat(
                table["columns"]!.AsArray().Select(c => (string?)c!["defaultConstraint"]).OfType<string>()
            );

    private static string? InspectTable(
        DbConnection connection,
        string name,
        int id,
        JsonNode reference,
        string defaultCollation
    )
    {
        var parameters = new { Id = id };
        var columns = connection.Query<(int Ordinal, string Definition)>(Columns, parameters).AsList();
        var expected = reference["columns"]!.AsArray();
        if (columns.Count != expected.Count)
        {
            return $"The number of columns on {name} differs from the approved definition.";
        }
        for (var i = 0; i < columns.Count; i++)
        {
            var column = expected[i]!;
            if ((string?)column["collation"] == "database_default")
            {
                column["collation"] = defaultCollation;
            }
            var actual = JsonNode.Parse(columns[i].Definition)!.AsObject();
            if (column["defaultConstraint"] is null)
            {
                actual.Remove("defaultConstraint");
            }
            if (columns[i].Ordinal != i + 1 || !JsonNode.DeepEquals(column, actual))
            {
                return $"The {name} column {column["name"]} differs from its approved definition.";
            }
        }

        foreach (
            var (property, kind, sql) in new[]
            {
                ("checks", "check", Checks),
                ("foreignKeys", "foreign key", ForeignKeys),
                ("indexes", "index", Indexes),
            }
        )
        {
            var required = reference[property]!.AsObject();
            var actual = connection
                .Query<(string Name, string Definition)>(
                    sql,
                    new { Id = id, Names = required.Select(p => p.Key).ToArray() }
                )
                .ToDictionary(row => row.Name, row => row.Definition);
            foreach (var (objectName, expectedShape) in required)
            {
                if (
                    !actual.TryGetValue(objectName, out var definition)
                    || !JsonNode.DeepEquals(JsonNode.Parse(definition), expectedShape)
                )
                {
                    return $"The required {name} {kind} {objectName} is missing or incompatible.";
                }
            }
        }
        return null;
    }
}
