// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Deploy;
using Microsoft.Data.SqlClient;
using Npgsql;
using MssqlDeploy = EdFi.DmsConfigurationService.Backend.Mssql.Deploy.DatabaseDeploy;
using PostgresqlDeploy = EdFi.DmsConfigurationService.Backend.Postgresql.Deploy.DatabaseDeploy;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class CmsUpgrade(
    Func<DatabaseSelection, DatabaseDeployResult> deploy,
    Func<DatabaseSelection, DatabaseInspection> inspect
)
{
    internal DatabaseInspection Inspect(DatabaseSelection database)
    {
        var result = inspect(database);
        if (result.State != UpgradeState.Pending)
        {
            return result;
        }
        if (database.Provider == DatabaseProvider.Mssql)
        {
            return InspectMssqlDestination(database, result);
        }

        // DbUp's EnsureDatabase opens postgres and looks up the existing destination before deploying.
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString);
            var destination = settings.Database;
            settings.Database = "postgres";
            using var maintenance = new NpgsqlConnection(settings.ConnectionString);
            return maintenance.ExecuteScalar<bool>(
                "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @destination AND oid IS NOT NULL)",
                new { destination }
            )
                ? result
                : new(
                    UpgradeState.Blocked,
                    "The CMS destination must be visible in the deployer's pg_database lookup from the postgres maintenance database."
                );
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(
                UpgradeState.Blocked,
                "Verify that the CMS login can authenticate and CONNECT to the postgres maintenance database and read pg_database there."
            );
        }
    }

    private static DatabaseInspection InspectMssqlDestination(
        DatabaseSelection database,
        DatabaseInspection pending
    )
    {
        var catalog = "master";
        try
        {
            var settings = new SqlConnectionStringBuilder(database.ConnectionString);
            var destination = settings.InitialCatalog;
            if (destination.Contains('\''))
            {
                return new(
                    UpgradeState.Blocked,
                    "The pinned SQL Server CMS deployer cannot quote a database name containing an apostrophe. A deployer that supports this name is required."
                );
            }

            // DbUp 5.0.40 compares against a non-Unicode string literal. Require that lookup
            // to find the selected name, even if the catalog's code page cannot represent it.
            DatabaseInspection Lookup(SqlConnection connection) =>
                connection.ExecuteScalar<int>(
                    """
                    SELECT TOP (1) 1 FROM sys.sysdatabases
                    WHERE name = @destination AND name = CONVERT(varchar(max), @destination) AND dbid IS NOT NULL
                    """,
                    new { destination }
                ) == 1
                    ? pending
                    : new(
                        UpgradeState.Blocked,
                        $"The existing CMS destination must be visible in the deployer's sys.sysdatabases lookup from {catalog}."
                    );

            settings.InitialCatalog = "master";
            using var master = new SqlConnection(settings.ConnectionString);
            try
            {
                master.Open();
            }
            catch (SqlException)
            {
                // EnsureDatabase tries the destination directly only when opening master fails.
                catalog = "the selected CMS database";
                using var direct = new SqlConnection(database.ConnectionString);
                return Lookup(direct);
            }
            return Lookup(master);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(
                UpgradeState.Blocked,
                $"Verify that the CMS login can read sys.sysdatabases from {catalog} to discover the existing CMS destination."
            );
        }
    }

    internal static DatabaseDeployResult Deploy(DatabaseSelection database)
    {
        IDatabaseDeploy deployer =
            database.Provider == DatabaseProvider.Postgresql ? new PostgresqlDeploy() : new MssqlDeploy();

        // The pinned deployers send DbUp script output and provider errors directly to the console.
        // This synchronous CLI owns the console for the duration of the deployment.
        var stdout = Console.Out;
        var stderr = Console.Error;
        try
        {
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
            return deployer.DeployDatabase(database.ConnectionString);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    internal DatabaseInspection Apply(DatabaseSelection database)
    {
        try
        {
            var result = deploy(database);
            if (result is not DatabaseDeployResult.DatabaseDeploySuccess)
            {
                return DeploymentFailure(
                    database.Provider,
                    (result as DatabaseDeployResult.DatabaseDeployFailure)?.Error
                );
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return DeploymentFailure(database.Provider, ex);
        }

        var verification = inspect(database);
        return verification.State == UpgradeState.Target
            ? verification
            : new(UpgradeState.Blocked, $"CMS post-upgrade verification failed. {verification.Detail}");
    }

    private static DatabaseInspection DeploymentFailure(DatabaseProvider provider, Exception? error)
    {
        string? code = null;
        string? script = null;
        for (; error is not null; error = error.InnerException)
        {
            code ??= error switch
            {
                SqlException sql => $"SQL Server error {sql.Number}",
                PostgresException { SqlState: { Length: 5 } state }
                    when state.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) =>
                    $"PostgreSQL SQLSTATE {state}",
                _ => null,
            };
            // DbUp 5.0.87 uses this exact key, including its trailing space.
            if (
                script is null
                && error.Data["Error occurred in script: "] is string name
                && CmsJournal.DeployableResourceNames(provider).Contains(name, StringComparer.Ordinal)
            )
            {
                script = name;
            }
        }

        var detail = "The CMS database deployer failed.";
        if (code is not null)
        {
            detail += $" {code}.";
        }
        if (script is not null)
        {
            detail += $" Script: {script}.";
        }
        return new(UpgradeState.Blocked, detail);
    }
}
