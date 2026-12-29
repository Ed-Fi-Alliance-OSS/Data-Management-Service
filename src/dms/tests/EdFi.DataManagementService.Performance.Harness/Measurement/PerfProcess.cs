// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;

namespace EdFi.DataManagementService.Performance.Harness.Measurement;

/// <summary>
/// Runs a command-line tool and returns what it prints. A failure quotes only its error output.
/// </summary>
internal static class PerfProcess
{
    public static string Run(string fileName, string arguments, string workingDirectory)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using Process process = Process.Start(startInfo)
            ?? throw new PerfObservationException($"{fileName} could not be started.");
        // Both pipes must drain concurrently: reading them to the end one after the other
        // can deadlock when the process fills the unread pipe's buffer.
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        string output = outputTask.GetAwaiter().GetResult();
        string error = errorTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            throw new PerfObservationException(
                $"{fileName} {arguments} failed ({process.ExitCode}): {error}"
            );
        }

        return output;
    }
}
