// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DmsConfigurationService.Backend.Deploy;
using MssqlDeploy = EdFi.DmsConfigurationService.Backend.Mssql.Deploy.DatabaseDeploy;
using PostgresqlDeploy = EdFi.DmsConfigurationService.Backend.Postgresql.Deploy.DatabaseDeploy;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class CmsUpgrade(
    Func<DatabaseSelection, DatabaseDeployResult> deploy,
    Func<DatabaseSelection, DatabaseInspection> inspect
)
{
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
        const string deploymentFailure =
            "The CMS database deployer failed. Keep services offline and rerun dry-run.";
        try
        {
            if (deploy(database) is not DatabaseDeployResult.DatabaseDeploySuccess)
            {
                return new(UpgradeState.Blocked, deploymentFailure);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(UpgradeState.Blocked, deploymentFailure);
        }

        var verification = inspect(database);
        return verification.State == UpgradeState.Target
            ? verification
            : new(UpgradeState.Blocked, $"CMS post-upgrade verification failed. {verification.Detail}");
    }
}
