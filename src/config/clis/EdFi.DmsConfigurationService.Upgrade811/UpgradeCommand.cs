// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal enum UpgradeMode
{
    DryRun,
    Apply,
}

internal static class UpgradeCommand
{
    private static int Main(string[] args)
    {
        var dms = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var preflight = CreatePreflight(Console.Out, Console.Error, dms, new DmsPrimaryUpgrade(dms));
        return Run(args, Console.Error, preflight.Run);
    }

    internal static SelectionPreflight CreatePreflight(
        TextWriter output,
        TextWriter error,
        DmsSchemaIdentity dms,
        DmsPrimaryUpgrade primary
    )
    {
        var cmsInspector = new ConnectedDatabaseInspector(
            (connection, database) => CmsJournal.Inspect(connection, database.Provider)
        );
        var cms = new CmsUpgrade(CmsUpgrade.Deploy, cmsInspector.Inspect);
        var primaryInspector = new ConnectedDatabaseInspector(dms.Inspect);
        return new SelectionPreflight(
            output,
            database =>
                database.SchemaSet is null ? cms.Inspect(database) : primaryInspector.Inspect(database),
            pending => ApplyPending(pending, output, error, cms.Apply, primary.Apply)
        );
    }

    internal static int ApplyPending(
        IReadOnlyList<DatabaseSelection> pending,
        TextWriter output,
        TextWriter error,
        Func<DatabaseSelection, DatabaseInspection> applyCms,
        Func<DatabaseSelection, DatabaseInspection> applyPrimary
    )
    {
        for (int i = 0; i < pending.Count; i++)
        {
            var database = pending[i];
            var result = database.SchemaSet is null ? applyCms(database) : applyPrimary(database);
            if (result.State != UpgradeState.Target)
            {
                error.WriteLine($"{database.Label} [Stopped] {result.Detail}");
                error.WriteLine($"Completed in this apply: {Labels(pending.Take(i))}");
                error.WriteLine($"Still pending after the stopped database: {Labels(pending.Skip(i + 1))}");
                error.WriteLine(
                    "Keep services offline and rerun dry-run over the whole selection. "
                        + "If every database passes, retry apply for the pending work."
                );
                return 1;
            }
            output.WriteLine($"{database.Label} [Target] {result.Detail}");
        }
        return 0;
    }

    private static string Labels(IEnumerable<DatabaseSelection> databases) =>
        string.Join(", ", databases.Select(database => database.Label).DefaultIfEmpty("none"));

    internal static int Run(string[] args, TextWriter error, Func<UpgradeMode, UpgradeSelection, int> execute)
    {
        if (args is not [("dry-run" or "apply"), "--settings", var path] || string.IsNullOrWhiteSpace(path))
        {
            error.WriteLine("Usage: Upgrade811 <dry-run|apply> --settings <file>");
            return 1;
        }

        UpgradeSelection selection;
        try
        {
            selection = UpgradeSelection.Load(path);
        }
        catch (InvalidDataException ex)
        {
            // Only our settings validation messages contain details suitable for operators.
            error.WriteLine(ex.Message);
            return 1;
        }
        catch (JsonException ex)
        {
            error.WriteLine(
                $"Invalid settings JSON near line {(ex.LineNumber ?? 0) + 1}. See settings.example.json."
            );
            return 1;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            error.WriteLine("Unable to read the settings file.");
            return 1;
        }

        return execute(args[0] == "dry-run" ? UpgradeMode.DryRun : UpgradeMode.Apply, selection);
    }
}
