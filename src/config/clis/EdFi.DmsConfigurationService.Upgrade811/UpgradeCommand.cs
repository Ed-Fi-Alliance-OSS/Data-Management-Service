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
        var inspector = new ConnectedDatabaseInspector(
            (connection, database) =>
                database.SchemaSet is null
                    ? CmsJournal.Inspect(connection, database.Provider)
                    : new(
                        UpgradeState.Blocked,
                        "DMS release catalog inspection is unavailable in this build."
                    )
        );
        var preflight = new SelectionPreflight(Console.Out, inspector.Inspect, _ =>
        {
            Console.Error.WriteLine("Upgrade writers are unavailable in this build.");
            return 1;
        });
        return Run(args, Console.Error, preflight.Run);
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
