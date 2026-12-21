// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using DbUp;
using DbUp.Builder;
using DbUp.Engine.Output;
using EdFi.DmsConfigurationService.Backend.Deploy;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Backend.Mssql.Deploy;

/// <summary>
/// Deploys the CMS administrative database.
/// </summary>
/// <remarks>
/// <see cref="ScriptOutputLog"/> exists so integration tests can observe the script output that
/// <c>LogScriptOutput</c> captures, which is the only channel an upgrade script has for diagnostics
/// too large to fit in the thrown error. <see cref="ScriptFilter"/> exists so upgrade tests can build
/// a database journaled up to an earlier script, which is the state a real deployment upgrades from.
/// Both are internal and unset in production, where every embedded deploy script runs and logging stays on
/// the autodetected log.
/// </remarks>
public class DatabaseDeploy : IDatabaseDeploy
{
    /// <summary>
    /// When set, script output is additionally written here. Tests use it to read the complete
    /// upgrade diagnostics; production leaves it null.
    /// </summary>
    internal IUpgradeLog? ScriptOutputLog { get; init; }

    /// <summary>
    /// When set, only embedded scripts whose resource name satisfies the filter are deployed. Tests
    /// use it to stop at an earlier schema version; production leaves it null.
    /// </summary>
    internal Func<string, bool>? ScriptFilter { get; init; }

    /// <summary>
    /// Only the numbered upgrade scripts are deployable. The assembly also embeds non-deploy SQL
    /// (the shared DocumentCache catalog query, whose caller must declare its variables), which
    /// must never run as a migration.
    /// </summary>
    internal static bool IsDeployScript(string resourceName) =>
        resourceName.Contains(".Deploy.Scripts.", StringComparison.Ordinal)
        && resourceName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    public DatabaseDeployResult DeployDatabase(string connectionString)
    {
        string upgradeConnectionString;
        try
        {
            EnsureDatabase.For.SqlDatabase(connectionString);

            // A script may hold one transaction across several commands (0043 does). On a MARS
            // connection, SQL Server rolls back a transaction still open when its batch ends, so
            // the upgrade connection never uses MARS.
            upgradeConnectionString = new SqlConnectionStringBuilder(connectionString)
            {
                MultipleActiveResultSets = false,
            }.ConnectionString;
        }
        catch (Exception e)
        {
            return new DatabaseDeployResult.DatabaseDeployFailure(e);
        }

        UpgradeEngineBuilder builder = DeployChanges
            .To.SqlDatabase(upgradeConnectionString)
            .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), name =>
                IsDeployScript(name)
                && !name.EndsWith(SurveyReaderMigrationPreparation.ScriptFileName, StringComparison.Ordinal)
                && (ScriptFilter?.Invoke(name) ?? true)
            )
            .JournalToSqlTable("dbo", "dmscs_SchemaVersions")
            .WithVariablesDisabled()
            .LogScriptOutput()
            .LogToAutodetectedLog();

        string surveyScriptName =
            $"{typeof(SurveyReaderMigration).Namespace}.Scripts.{SurveyReaderMigrationPreparation.ScriptFileName}";
        if (ScriptFilter?.Invoke(surveyScriptName) ?? true)
        {
            builder = builder.WithScript(surveyScriptName, new SurveyReaderMigration());
        }

        if (ScriptOutputLog is not null)
        {
            builder = builder.LogTo(ScriptOutputLog);
        }

        var upgrader = builder.Build();

        if (!upgrader.TryConnect(out string error))
        {
            return new DatabaseDeployResult.DatabaseDeployFailure(new Exception(error));
        }

        var result = upgrader.PerformUpgrade();
        return result.Successful
            ? new DatabaseDeployResult.DatabaseDeploySuccess()
            : new DatabaseDeployResult.DatabaseDeployFailure(result.Error);
    }
}
