// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Performance.Harness.Fixtures;

/// <summary>
/// A database of its own for one run of the tracked-change index matrix, dropped when disposed. It holds
/// the current strict DS 5.2 DDL and has the settings production provisioning gives a database.
/// </summary>
internal sealed class PerfTrackedChangeIndexDatabase : IAsyncDisposable
{
    private const int ProvisioningTimeoutSeconds = 600;

    private readonly IAsyncDisposable _database;
    private readonly string _connectionString;
    private readonly int? _compatibilityLevel;

    private PerfTrackedChangeIndexDatabase(
        IAsyncDisposable database,
        string connectionString,
        PerfProvider provider,
        int? compatibilityLevel,
        EffectiveSchemaSet schema,
        MappingSet mappingSet
    )
    {
        _database = database;
        _connectionString = connectionString;
        _compatibilityLevel = compatibilityLevel;
        Provider = provider;
        Schema = schema;
        MappingSet = mappingSet;
    }

    public PerfProvider Provider { get; }

    public EffectiveSchemaSet Schema { get; }

    public MappingSet MappingSet { get; }

    /// <param name="provider">The database engine.</param>
    /// <param name="compatibilityLevel">
    /// The SQL Server compatibility level to run at: required there, meaningless on PostgreSQL.
    /// </param>
    public static async Task<PerfTrackedChangeIndexDatabase> CreateAsync(
        PerfProvider provider,
        int? compatibilityLevel = null
    )
    {
        if (provider == PerfProvider.Mssql != compatibilityLevel is not null)
        {
            throw new ArgumentException(
                "SQL Server needs a compatibility level and PostgreSQL has none.",
                nameof(compatibilityLevel)
            );
        }

        EffectiveSchemaSet schema = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
            FixturePathResolver.ResolveRepositoryRelativePath(
                AppContext.BaseDirectory,
                PerfTrackedChangeIndexInputs.BaselineFixtureDirectory
            )
        );
        (DerivedRelationalModelSet modelSet, string ddl) = DdlPipelineHelpers.BuildDdlForDialect(
            schema,
            provider == PerfProvider.Postgresql ? SqlDialect.Pgsql : SqlDialect.Mssql,
            strict: true
        );
        string baselineSha256 = PerfTrackedChangeIndexInputs.ComputeSha256(
            PerfTrackedChangeIndexInputs.SelectBaselineObjects(ddl)
        );
        if (baselineSha256 != PerfTrackedChangeIndexInputs.BaselineObjectsSha256(provider))
        {
            throw new InvalidOperationException("The generated DDL is not the pinned baseline.");
        }

        MappingSet mappingSet = new MappingSetCompiler().Compile(modelSet);
        if (provider == PerfProvider.Postgresql)
        {
            PostgresqlGeneratedDdlTestDatabase postgresql =
                await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
                    ddl,
                    ProvisioningTimeoutSeconds
                );
            return new(postgresql, postgresql.ConnectionString, provider, null, schema, mappingSet);
        }

        MssqlGeneratedDdlTestDatabase mssql = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(
            ddl,
            ProvisioningTimeoutSeconds
        );
        try
        {
            string name = MssqlTestDatabaseHelper.QuoteIdentifier(mssql.DatabaseName);
            string level = compatibilityLevel!.Value.ToString(CultureInfo.InvariantCulture);
            await MssqlTestDatabaseHelper.ExecuteAdminNonQueryAsync(
                $"""
                ALTER DATABASE {name} SET COMPATIBILITY_LEVEL = {level};
                ALTER DATABASE {name} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
                ALTER DATABASE {name} SET ALLOW_SNAPSHOT_ISOLATION ON;
                """
            );
            return new(mssql, mssql.ConnectionString, provider, compatibilityLevel, schema, mappingSet);
        }
        catch
        {
            await mssql.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Opens a connection that plans every PostgreSQL execution for its own values, or that refuses a SQL
    /// Server that is not 2025 at the requested compatibility level.
    /// </summary>
    public async Task<DbConnection> OpenConnectionAsync()
    {
        DbConnection connection =
            Provider == PerfProvider.Postgresql
                ? new NpgsqlConnection(WithoutAutoPreparation(_connectionString))
                : new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync();
            if (Provider == PerfProvider.Postgresql)
            {
                await PerfSeederDatabase.ExecuteNonQueryAsync(
                    connection,
                    "SET plan_cache_mode = force_custom_plan;"
                );
            }

            if (_compatibilityLevel is { } expected)
            {
                long actual = await PerfSeederDatabase.ExecuteScalarAsync(
                    connection,
                    """
                    SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int) * 1000 + compatibility_level
                    FROM sys.databases WHERE name = DB_NAME();
                    """
                );
                if (actual != 17_000 + expected)
                {
                    throw new InvalidOperationException(
                        $"Expected SQL Server 17 at compatibility level {expected}, found version "
                            + $"{actual / 1000} at level {actual % 1000}."
                    );
                }
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Production has Npgsql prepare a statement on its third use, after which PostgreSQL may keep one
    /// generic plan for all parameter values. Shapes that share their SQL text would then be timed on a
    /// plan their EXPLAIN does not show, so the benchmark overrides whatever the configuration says.
    /// </summary>
    internal static string WithoutAutoPreparation(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { MaxAutoPrepare = 0 }.ConnectionString;

    /// <summary>
    /// Turns the baseline into the candidate, holding the deployed indexes to their pins before and after.
    /// The shipped shared-descriptor index is in both.
    /// </summary>
    public async Task ApplyOverlayAsync(DbConnection connection)
    {
        await RequireIndexesAsync(connection, [PerfTrackedIndexDefinition.SharedDescriptor]);
        foreach (string statement in PerfTrackedChangeIndexInputs.ReadPrimaryAssociationOverlay(Provider))
        {
            await PerfSeederDatabase.ExecuteNonQueryAsync(connection, statement);
        }

        await RequireIndexesAsync(
            connection,
            [PerfTrackedIndexDefinition.SharedDescriptor, .. PerfTrackedIndexDefinition.FromOverlay(Provider)]
        );
    }

    private async Task RequireIndexesAsync(
        DbConnection connection,
        IReadOnlyList<PerfTrackedIndexDefinition> expected
    )
    {
        IReadOnlyList<PerfTrackedIndexDefinition> deployed =
            await PerfTrackedIndexDefinition.ReadDeployedAsync(connection, Provider);
        if (!deployed.ToHashSet().SetEquals(expected))
        {
            throw new InvalidOperationException(
                $"Expected tracked-change indexes [{string.Join("; ", expected)}], "
                    + $"found [{string.Join("; ", deployed)}]."
            );
        }
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();
}
