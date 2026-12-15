// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

// Every release delta is an ordinary nonunique index on two ascending bigint columns.
internal sealed record DmsReleaseIndex(
    string Schema,
    string Table,
    string Name,
    string FirstKey,
    string SecondKey
)
{
    internal string QualifiedName => $"{Schema}.{Table}.{Name}";
}

internal sealed record DmsIndexChanges(DmsReleaseIndex[] SourceOnly, DmsReleaseIndex[] TargetOnly)
{
    // PostgreSQL relation names share a schema-wide namespace, including objects other than indexes.
    // pg_get_indexdef covers the access method, key order, opclasses, direction, includes and predicates.
    private const string Postgresql = """
        SELECT e.pos, named.oid IS NOT NULL AS present,
               pg_catalog.pg_has_role(t.relowner, 'USAGE') AND pg_catalog.has_schema_privilege(ns.oid, 'CREATE') AS canchange,
               CASE
               WHEN t.oid IS NULL OR t.relkind <> 'r' OR t.relpersistence <> 'p' OR t.relispartition
                    OR NOT pg_catalog.has_schema_privilege(ns.oid, 'USAGE') THEN 'Missing or inaccessible release table'
               WHEN a.attnum IS NULL OR b.attnum IS NULL THEN 'Missing or incompatible index key column'
               WHEN named.oid IS NULL THEN NULL
               WHEN x.indrelid IS DISTINCT FROM t.oid OR named.relkind <> 'i' THEN 'Index name belongs to another object'
               WHEN NOT (x.indisvalid AND x.indisready AND x.indislive) OR
                    pg_catalog.pg_get_indexdef(named.oid) IS DISTINCT FROM pg_catalog.format(
                        'CREATE INDEX %I ON %I.%I USING %I (%I, %I)', e.ix, e.ns, e.tbl, 'btree', e.k1, e.k2)
                    THEN 'Index definition or usability differs from the release'
               WHEN e.pos < @SourceCount AND (
                    named.relowner <> t.relowner OR x.indisreplident OR x.indisclustered
                    OR EXISTS (SELECT FROM pg_catalog.pg_constraint c WHERE c.conindid = named.oid)
                    OR EXISTS (SELECT FROM pg_catalog.pg_depend d WHERE d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass
                               AND d.refobjid = named.oid)
                    OR EXISTS (SELECT FROM pg_catalog.pg_depend d WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass
                               AND d.objid = named.oid AND d.deptype IN ('i', 'e', 'x', 'P', 'S')))
                    THEN 'Source index is owned or used by another database object'
               END AS problem
        FROM expected e
        LEFT JOIN pg_catalog.pg_namespace ns ON ns.nspname = e.ns
        LEFT JOIN pg_catalog.pg_class t ON t.relnamespace = ns.oid AND t.relname = e.tbl
        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attname = e.k1
            AND NOT a.attisdropped AND a.attnotnull AND a.attgenerated = '' AND a.atttypid = 'pg_catalog.int8'::regtype
        LEFT JOIN pg_catalog.pg_attribute b ON b.attrelid = t.oid AND b.attname = e.k2
            AND NOT b.attisdropped AND b.attnotnull AND b.attgenerated = '' AND b.atttypid = 'pg_catalog.int8'::regtype
        LEFT JOIN pg_catalog.pg_class named ON named.relnamespace = ns.oid AND named.relname = e.ix
        LEFT JOIN pg_catalog.pg_index x ON x.indexrelid = named.oid
        ORDER BY e.pos
        """;

    // SQL Server scopes index/statistics names to a table. Look up names under the catalog collation
    // so a conflicting case or accent variant cannot masquerade as an available name.
    private const string Mssql = """
        SELECT e.pos, CAST(CASE WHEN i.index_id IS NULL THEN 0 ELSE 1 END AS bit) AS present,
               CAST(HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(t.name), 'OBJECT', 'ALTER') AS bit) AS canchange,
               CASE
               WHEN t.object_id IS NULL OR t.is_memory_optimized = 1 OR t.temporal_type <> 0
                    OR ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(t.name), 'OBJECT', 'VIEW DEFINITION'), 0) <> 1
                    THEN 'Missing or inaccessible release table metadata'
               WHEN a.column_id IS NULL OR b.column_id IS NULL THEN 'Missing or incompatible index key column'
               WHEN i.index_id IS NULL AND st.stats_id IS NOT NULL THEN 'Index name belongs to a statistic'
               WHEN i.index_id IS NULL THEN NULL
               WHEN i.name COLLATE Latin1_General_100_BIN2 <> e.ix OR DATALENGTH(i.name) <> DATALENGTH(e.ix)
                    OR i.type <> 2 OR i.is_unique = 1
                    OR i.has_filter = 1 OR i.is_disabled = 1 OR i.is_hypothetical = 1
                    OR i.is_primary_key = 1 OR i.is_unique_constraint = 1 OR ds.type <> 'FG'
                    OR (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id = i.object_id AND k.index_id = i.index_id) <> 2
                    OR k1.column_id IS NULL OR k2.column_id IS NULL THEN 'Index definition or usability differs from the release'
               END AS problem
        FROM expected e
        LEFT JOIN sys.schemas s ON s.name = e.ns
        LEFT JOIN sys.tables t ON t.schema_id = s.schema_id AND t.name = e.tbl
        LEFT JOIN sys.columns a ON a.object_id = t.object_id AND a.name = e.k1
            AND a.user_type_id = TYPE_ID(N'bigint') AND a.is_nullable = 0 AND a.is_computed = 0
        LEFT JOIN sys.columns b ON b.object_id = t.object_id AND b.name = e.k2
            AND b.user_type_id = TYPE_ID(N'bigint') AND b.is_nullable = 0 AND b.is_computed = 0
        LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.name = e.ix
        LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
        LEFT JOIN sys.stats st ON st.object_id = t.object_id AND st.name = e.ix
        LEFT JOIN sys.index_columns k1 ON k1.object_id = i.object_id AND k1.index_id = i.index_id
            AND k1.key_ordinal = 1 AND k1.column_id = a.column_id AND k1.is_descending_key = 0 AND k1.is_included_column = 0
        LEFT JOIN sys.index_columns k2 ON k2.object_id = i.object_id AND k2.index_id = i.index_id
            AND k2.key_ordinal = 2 AND k2.column_id = b.column_id AND k2.is_descending_key = 0 AND k2.is_included_column = 0
        ORDER BY e.pos
        """;

    // Database-wide dependency visibility is needed only when obsolete indexes will be dropped.
    private const string MssqlDependencyVisibility = """
        SELECT CASE WHEN HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') = 1
            AND HAS_PERMS_BY_NAME(N'sys.sql_expression_dependencies', 'OBJECT', 'SELECT') = 1 THEN 1 ELSE 0 END
        """;

    // Narrower permissions on this principal or one of its roles can filter the dependency catalogs.
    private const string MssqlHasRestrictedMetadata = """
        SELECT CASE WHEN EXISTS (
            SELECT 1 FROM sys.database_permissions p
            JOIN sys.user_token u ON u.principal_id = p.grantee_principal_id
            WHERE p.state = 'D' AND p.permission_name IN ('VIEW DEFINITION', 'CONTROL')
              AND ((p.class = 1 AND ISNULL(HAS_PERMS_BY_NAME(
                       QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + '.' + QUOTENAME(OBJECT_NAME(p.major_id)),
                       'OBJECT', 'VIEW DEFINITION'), 0) <> 1)
                   OR (p.class = 3 AND ISNULL(HAS_PERMS_BY_NAME(
                       QUOTENAME(SCHEMA_NAME(p.major_id)), 'SCHEMA', 'VIEW DEFINITION'), 0) <> 1))
        ) THEN 1 ELSE 0 END
        """;

    private const string MssqlIndexDependencies = """
        , affected AS (
            SELECT e.pos, i.object_id, i.index_id, s.name AS schema_name, t.name AS table_name FROM expected e
            JOIN sys.schemas s ON s.name = e.ns
            JOIN sys.tables t ON t.schema_id = s.schema_id AND t.name = e.tbl
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.name = e.ix
            WHERE e.pos < @SourceCount
        ), used AS (
            SELECT referenced_object_id AS object_id, key_index_id AS index_id FROM sys.foreign_keys
            UNION ALL SELECT object_id, unique_index_id FROM sys.fulltext_indexes
            UNION ALL SELECT object_id, index_id FROM sys.index_resumable_operations
            UNION ALL SELECT referenced_id, referenced_minor_id FROM sys.sql_expression_dependencies WHERE referenced_class = 7
        ), dependencyTargets AS (
            -- A view records a dependency on the name it uses, which may be a synonym for the release table.
            SELECT pos, index_id, object_id AS owner_id, object_id FROM affected
            UNION ALL
            SELECT a.pos, a.index_id, a.object_id, syn.object_id FROM affected a
            JOIN sys.synonyms syn ON PARSENAME(syn.base_object_name, 1) = a.table_name
                -- Without a base schema, the default schema can resolve to the affected table.
                AND ISNULL(PARSENAME(syn.base_object_name, 2), a.schema_name) = a.schema_name
            WHERE DB_ID(ISNULL(PARSENAME(syn.base_object_name, 3), DB_NAME())) = DB_ID()
              AND (PARSENAME(syn.base_object_name, 4) IS NULL OR PARSENAME(syn.base_object_name, 4) = @@SERVERNAME)
        ), referencingModules AS (
            SELECT DISTINCT a.pos, a.index_id, a.owner_id, a.object_id, d.referencing_id FROM dependencyTargets a
            JOIN sys.sql_expression_dependencies d ON d.referenced_id = a.object_id AND d.referenced_class = 1
            -- Both schema-scoped objects (1) and database DDL triggers (12) can contain index hints.
            WHERE d.referencing_class IN (1, 12) AND d.referencing_minor_id = 0
        )
        SELECT a.pos, a.index_id AS IndexId, a.object_id AS OwnerId, a.object_id AS ReferencedId, 0 AS ModuleId,
               CAST(0 AS bit) AS QuotedIdentifier, CAST(NULL AS nvarchar(max)) AS Definition
        FROM affected a JOIN used u ON u.object_id = a.object_id AND u.index_id = a.index_id
        UNION ALL
        SELECT r.pos, r.index_id, r.owner_id, r.object_id, r.referencing_id, ISNULL(m.uses_quoted_identifier, 0), m.definition
        FROM referencingModules r
        LEFT JOIN sys.objects o ON o.object_id = r.referencing_id
        LEFT JOIN sys.sql_modules m ON m.object_id = r.referencing_id
        -- A dependency can remain visible after VIEW DEFINITION on its module is denied.
        WHERE o.object_id IS NULL
           OR o.type IN ('P', 'RF', 'V', 'TR', 'FN', 'IF', 'TF', 'R')
           OR (o.type = 'D' AND o.parent_object_id = 0)
        ORDER BY pos
        """;

    internal DatabaseInspection? Apply(
        DbConnection connection,
        DatabaseProvider provider,
        DbTransaction transaction
    )
    {
        // Identifiers come exclusively from the embedded release definitions. Use ordinary transactional DDL.
        bool postgres = provider == DatabaseProvider.Postgresql;
        using DbCommandBuilder builder = postgres
            ? new Npgsql.NpgsqlCommandBuilder()
            : new Microsoft.Data.SqlClient.SqlCommandBuilder();
        string Quote(string identifier) => builder.QuoteIdentifier(identifier);
        foreach (var index in SourceOnly)
        {
            string sql = postgres
                ? $"DROP INDEX {Quote(index.Schema)}.{Quote(index.Name)}"
                : $"DROP INDEX {Quote(index.Name)} ON {Quote(index.Schema)}.{Quote(index.Table)}";
            if (Execute("DROP INDEX", sql, index) is { } failure)
            {
                return failure;
            }
        }
        foreach (var index in TargetOnly)
        {
            string sql =
                $"CREATE INDEX {Quote(index.Name)} ON {Quote(index.Schema)}.{Quote(index.Table)} ({Quote(index.FirstKey)}, {Quote(index.SecondKey)})";
            if (Execute("CREATE INDEX", sql, index) is { } failure)
            {
                return failure;
            }
        }
        return null;

        DatabaseInspection? Execute(string operation, string sql, DmsReleaseIndex index)
        {
            try
            {
                connection.Execute(sql, transaction: transaction, commandTimeout: 0);
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(
                    UpgradeState.Blocked,
                    ProviderError.AppendCode(
                        $"{operation} failed before commit at {index.QualifiedName}.",
                        ex
                    )
                );
            }
        }
    }

    private sealed record Observation(int Pos, bool Present, bool? CanChange, string? Problem);

    internal DatabaseInspection Inspect(
        DbConnection connection,
        DatabaseProvider provider,
        DbTransaction? transaction = null
    )
    {
        DmsReleaseIndex[] expected = [.. SourceOnly, .. TargetOnly];
        var parameters = new DynamicParameters(new { SourceCount = SourceOnly.Length });
        var values = new string[expected.Length];
        for (int i = 0; i < expected.Length; i++)
        {
            var index = expected[i];
            values[i] = $"({i}, @s{i}, @t{i}, @n{i}, @a{i}, @b{i})";
            parameters.Add($"s{i}", index.Schema);
            parameters.Add($"t{i}", index.Table);
            parameters.Add($"n{i}", index.Name);
            parameters.Add($"a{i}", index.FirstKey);
            parameters.Add($"b{i}", index.SecondKey);
        }
        string expectedCte =
            $"WITH expected AS (SELECT * FROM (VALUES {string.Join(',', values)}) v(pos, ns, tbl, ix, k1, k2))\n";
        string query = expectedCte + (provider == DatabaseProvider.Postgresql ? Postgresql : Mssql);
        var rows = connection.Query<Observation>(query, parameters, transaction).AsList();
        if (rows.Count != expected.Length)
        {
            return new(UpgradeState.Blocked, "Cannot verify all release index names.");
        }
        var conflict = rows.Find(row => row.Problem is not null);
        if (conflict is not null)
        {
            return new(UpgradeState.Blocked, $"{conflict.Problem}: {expected[conflict.Pos].QualifiedName}.");
        }

        var sourceMismatch = rows.Find(row => row.Present != (row.Pos < SourceOnly.Length));
        var targetMismatch = rows.Find(row => row.Present != (row.Pos >= SourceOnly.Length));
        if (targetMismatch is null)
        {
            return new(
                UpgradeState.Target,
                "All target indexes are present and obsolete indexes are absent."
            );
        }
        if (sourceMismatch is not null)
        {
            return new(
                UpgradeState.Blocked,
                $"Partial release index set. Source differs at {expected[sourceMismatch.Pos].QualifiedName}, target differs at {expected[targetMismatch.Pos].QualifiedName}."
            );
        }
        var inaccessible = rows.Find(row => row.CanChange is not true);
        if (inaccessible is not null)
        {
            return new(
                UpgradeState.Blocked,
                $"Cannot change release indexes on {expected[inaccessible.Pos].Schema}.{expected[inaccessible.Pos].Table}."
            );
        }
        if (provider == DatabaseProvider.Mssql)
        {
            if (!connection.ExecuteScalar<bool>(MssqlDependencyVisibility, transaction: transaction))
            {
                return new(
                    UpgradeState.Blocked,
                    "Cannot verify source index dependencies through sys.sql_expression_dependencies."
                );
            }
            var dependencies = connection.Query<MssqlIndexHint.Dependency>(
                expectedCte + MssqlIndexDependencies,
                parameters,
                transaction
            );
            var used = MssqlIndexHint.FindDependentIndex(connection, transaction, dependencies);
            if (used is not null)
            {
                return new(
                    UpgradeState.Blocked,
                    $"Cannot rule out an object dependency on source index {expected[used.Value].QualifiedName}."
                );
            }
            if (connection.ExecuteScalar<bool>(MssqlHasRestrictedMetadata, transaction: transaction))
            {
                return new(
                    UpgradeState.Blocked,
                    "Cannot verify all source index dependencies with the current catalog permissions."
                );
            }
        }
        return new(UpgradeState.Pending, "The complete source index set requires migration.");
    }
}
