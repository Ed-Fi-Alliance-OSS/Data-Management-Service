// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed record DmsPrimaryInspection(
    DatabaseInspection Result,
    bool ConvertCache = false,
    DmsIndexChanges? PendingIndexes = null
);

internal sealed class DmsSchemaIdentity(DmsReleaseInventory inventory)
{
    // Connected-target query and release floor from PgsqlDatabaseProvisioner.
    private const string PostgresqlPlatform = """
        SELECT pg_catalog.current_setting('server_version_num')::integer, pg_catalog.pg_encoding_to_char(encoding)
        FROM pg_catalog.pg_database
        WHERE datname = pg_catalog.current_database()
        """;

    // The qualified PostgreSQL source and target have the same column and validated object check.
    private const string PostgresqlCacheMatches = """
        SELECT EXISTS (
            SELECT 1 FROM pg_catalog.pg_class t
            JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid
            JOIN pg_catalog.pg_constraint c ON c.conrelid = t.oid
            JOIN pg_catalog.pg_constraint nn ON nn.conrelid = t.oid AND nn.conkey = ARRAY[a.attnum]
            WHERE t.oid = pg_catalog.to_regclass('dms."DocumentCache"')
              AND t.relkind = 'r' AND t.relpersistence = 'p'
              AND a.attname = 'DocumentJson' AND NOT a.attisdropped
              AND a.atttypid = 'pg_catalog.jsonb'::pg_catalog.regtype AND a.attnotnull
              AND nn.contype = 'n' AND nn.convalidated AND nn.conenforced
              AND c.conname = 'CK_DocumentCache_JsonObject' AND c.contype = 'c'
              AND c.convalidated AND c.conenforced
              AND pg_catalog.pg_get_constraintdef(c.oid) = 'CHECK ((jsonb_typeof("DocumentJson") = ''object''::text))'
        )
        """;

    internal DatabaseInspection Inspect(DbConnection connection, DatabaseSelection database)
    {
        var guidance =
            database.Provider == DatabaseProvider.Mssql
            && inventory.MssqlCacheTarget == MssqlCacheTarget.NativeJson
                ? MssqlCdc.Describe(connection, inventory.CdcWorker)
                : null;
        try
        {
            return InspectPrimary(connection, database).Result with { CdcGuidance = guidance };
        }
        catch (DbException) when (guidance is not null)
        {
            return new(UpgradeState.Blocked, "Unable to read the required DMS schema information.", guidance);
        }
    }

    internal DmsPrimaryInspection InspectPrimary(
        DbConnection connection,
        DatabaseSelection database,
        DbTransaction? transaction = null
    )
    {
        if (database.SchemaSet is null || !inventory.SchemaSets.TryGetValue(database.SchemaSet, out var set))
        {
            return new(
                new(
                    UpgradeState.Blocked,
                    "The configured DMS schema set is absent from the release inventory."
                )
            );
        }

        var cache = InspectSchemaAndCache(connection, database.Provider, set, transaction);
        if (cache.State == UpgradeState.Blocked)
        {
            return new(cache);
        }
        bool convertCache = cache.State == UpgradeState.Pending;
        var changes = set.LoadIndexChanges(database.Provider);
        if (changes is null)
        {
            return new(cache, convertCache);
        }

        var indexes = changes.Inspect(connection, database.Provider, transaction);
        if (indexes.State == UpgradeState.Blocked)
        {
            return new(indexes);
        }
        bool migrateIndexes = indexes.State == UpgradeState.Pending;
        return new(
            new(
                convertCache || migrateIndexes ? UpgradeState.Pending : UpgradeState.Target,
                $"{cache.Detail} {indexes.Detail}"
            ),
            convertCache,
            migrateIndexes ? changes : null
        );
    }

    private DatabaseInspection InspectSchemaAndCache(
        DbConnection connection,
        DatabaseProvider provider,
        DmsSchemaSet set,
        DbTransaction? transaction
    )
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        if (postgres)
        {
            var (version, encoding) = connection.QuerySingle<(int, string)>(
                PostgresqlPlatform,
                transaction: transaction
            );
            if (version < 180000)
            {
                return new(UpgradeState.Blocked, "A DMS primary requires PostgreSQL 18 or later.");
            }
            if (encoding != "UTF8")
            {
                return new(UpgradeState.Blocked, "A PostgreSQL DMS primary requires UTF8 database encoding.");
            }
        }

        var stamps = connection
            .Query<(short Id, string Format, string Hash, short KeyCount, byte[] SeedHash)>(
                """
                SELECT "EffectiveSchemaSingletonId", "ApiSchemaFormatVersion", "EffectiveSchemaHash",
                       "ResourceKeyCount", "ResourceKeySeedHash"
                FROM dms."EffectiveSchema"
                """,
                transaction: transaction
            )
            .AsList();
        if (stamps is not [var stamp] || stamp.Id != 1)
        {
            return new(
                UpgradeState.Blocked,
                "dms.EffectiveSchema must contain exactly the singleton with ID 1."
            );
        }
        if (
            (stamp.Hash != set.SourceEffectiveSchemaHash && stamp.Hash != set.TargetEffectiveSchemaHash)
            || stamp.Format != set.ApiSchemaFormatVersion
            || stamp.KeyCount != set.ResourceKeyCount
            || stamp.SeedHash is null
            || Convert.ToHexStringLower(stamp.SeedHash) != set.ResourceKeySeedHash
        )
        {
            return new(
                UpgradeState.Blocked,
                "The dms.EffectiveSchema fingerprint differs from the approved schema set."
            );
        }

        // Read all rows, including any tied to another hash. Match strings ordinally on both engines.
        var components = connection
            .Query<(string Hash, string Endpoint, string Name, string Version, bool? IsExtension)>(
                """
                SELECT "EffectiveSchemaHash", "ProjectEndpointName", "ProjectName", "ProjectVersion", "IsExtensionProject"
                FROM dms."SchemaComponent"
                """,
                transaction: transaction
            )
            .AsList();
        if (
            components.Count != set.SchemaComponents.Count
            || !set.SchemaComponents.All(c =>
                components.Contains(
                    (stamp.Hash, c.ProjectEndpointName, c.ProjectName, c.ProjectVersion, c.IsExtensionProject)
                )
            )
        )
        {
            return new(
                UpgradeState.Blocked,
                "The dms.SchemaComponent rows differ from the approved schema set."
            );
        }

        if (stamp.Hash != set.TargetEffectiveSchemaHash)
        {
            return new(UpgradeState.Blocked, "No migration is qualified for this source schema hash.");
        }
        if (!postgres)
        {
            return MssqlCacheSchema.Inspect(connection, inventory.MssqlCacheTarget, transaction);
        }
        if (!connection.ExecuteScalar<bool>(PostgresqlCacheMatches, transaction: transaction))
        {
            return new(
                UpgradeState.Blocked,
                "The PostgreSQL cache requires a built-in jsonb NOT NULL DocumentJson column and the validated object check."
            );
        }
        return new(
            UpgradeState.Target,
            "The DMS schema identity and PostgreSQL jsonb cache match the target."
        );
    }
}
