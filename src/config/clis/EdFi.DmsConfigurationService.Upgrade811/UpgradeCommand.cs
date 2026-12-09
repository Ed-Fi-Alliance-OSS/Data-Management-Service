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
        var inspector = new ConnectedDatabaseInspector(
            (connection, database) =>
                database.SchemaSet is null
                    ? CmsJournal.Inspect(connection, database.Provider)
                    : dms.Inspect(connection, database)
        );
        var cms = new CmsUpgrade(CmsUpgrade.Deploy, inspector.Inspect);
        var preflight = new SelectionPreflight(Console.Out, inspector.Inspect, pending =>
            ApplyPending(pending, Console.Out, Console.Error, cms.Apply)
        );
        return Run(args, Console.Error, preflight.Run);
    }

    internal static int ApplyPending(
        IReadOnlyList<DatabaseSelection> pending,
        TextWriter output,
        TextWriter error,
        Func<DatabaseSelection, DatabaseInspection> applyCms,
        Func<DatabaseSelection, DatabaseInspection>? applyPrimary = null
    )
    {
        // Until the primary writer ships, reject an unsupported selection before changing its CMS.
        if (applyPrimary is null && pending.FirstOrDefault(db => db.SchemaSet is not null) is { } primary)
        {
            error.WriteLine(
                $"{primary.Label} [Blocked] The DMS primary writer is unavailable in this build."
            );
            return 1;
        }

        foreach (var database in pending)
        {
            var result = database.SchemaSet is null ? applyCms(database) : applyPrimary!(database);
            if (result.State != UpgradeState.Target)
            {
                error.WriteLine($"{database.Label} [Stopped] {result.Detail}");
                return 1;
            }
            output.WriteLine($"{database.Label} [Target] {result.Detail}");
        }
        return 0;
    }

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
