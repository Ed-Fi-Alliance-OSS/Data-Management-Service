// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;

namespace EdFi.DataManagementService.Backend.Cdc;

internal static class CdcWorkerProcessTree
{
    internal static Task TerminateAsync(Process process, CancellationToken cancellationToken) =>
        TerminateAsync(process, cancellationToken, CaptureDescendants, root =>
            root.Kill(entireProcessTree: true)
        );

    internal static async Task TerminateAsync(
        Process process,
        CancellationToken cancellationToken,
        Action<Process, List<CapturedDescendant>, CancellationToken> captureDescendants,
        Action<Process> terminate,
        LinuxProcessSignals? signals = null,
        Func<int, Task, Task>? observeExit = null
    )
    {
        List<CapturedDescendant> descendants = [];
        observeExit ??= static (_, exit) => exit;
        List<Task> exits = [observeExit(process.Id, process.WaitForExitAsync(cancellationToken))];
        var treeAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExceptionDispatchInfo? inventoryFailure = null;
        try
        {
            try
            {
                if (OperatingSystem.IsLinux() && !process.HasExited)
                {
                    captureDescendants(process, descendants, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                exits.Add(Task.FromCanceled(cancellationToken));
            }
            catch (Exception exception)
            {
                inventoryFailure = ExceptionDispatchInfo.Capture(exception);
            }

            foreach (var descendant in descendants)
            {
                var exit = TerminateDescendantAsync(
                    descendant,
                    treeAttempted.Task,
                    cancellationToken,
                    signals ?? LinuxProcessSignals.Native
                );
                exits.Add(observeExit(descendant.Id, exit));
            }
            try
            {
                terminate(process);
            }
            catch (InvalidOperationException) when (process.HasExited)
            { /* Root already exited. */
            }
            catch (Exception exception)
            {
                exits.Add(Task.FromException(exception));
            }
            treeAttempted.SetResult();
            await Task.WhenAll(exits);
        }
        finally
        {
            foreach (var descendant in descendants)
            {
                descendant.Directory?.Dispose();
            }
            inventoryFailure?.Throw();
        }
    }

    private static async Task TerminateDescendantAsync(
        CapturedDescendant descendant,
        Task treeAttempted,
        CancellationToken cancellationToken,
        LinuxProcessSignals signals
    )
    {
        if (!descendant.IsVerified || descendant.Directory is not { } directory)
        {
            await WaitForDescendantExitAsync(descendant, cancellationToken, File.ReadAllTextAsync, signals);
            return;
        }

        using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task exit = WaitForDescendantExitAsync(descendant, observation.Token, File.ReadAllTextAsync, signals);
        Task<LinuxSignalResult> signal = SignalAfterTreeAttemptAsync();
        try
        {
            await Task.WhenAll(signal, exit);
        }
        catch (OperationCanceledException) when (signal.IsCompletedSuccessfully)
        {
            switch (await signal)
            {
                case LinuxSignalResult.NoSuchProcess:
                    return; // The descriptor-directed signal already confirmed exit.
                case LinuxSignalResult.PermissionDenied:
                    throw SignalFailure(LinuxSignalResult.PermissionDenied);
                default:
                    throw;
            }
        }

        async Task<LinuxSignalResult> SignalAfterTreeAttemptAsync()
        {
            await treeAttempted;
            if (exit.IsCompletedSuccessfully || cancellationToken.IsCancellationRequested)
            {
                return LinuxSignalResult.Success;
            }

            // The kernel resolves SIGKILL through the same proc descriptor as the observer.
            // If the original exits immediately before this call, a PID replacement cannot receive it.
            const int sigkill = 9;
            var result = signals.Send(directory, sigkill);
            switch (result)
            {
                case LinuxSignalResult.NoSuchProcess:
                    await observation.CancelAsync();
                    break;
                case LinuxSignalResult.Success:
                case LinuxSignalResult.NotImplemented:
                case LinuxSignalResult.PermissionDenied:
                    break; // Keep observing. Confirmed exit also resolves a denied signal.
                default:
                    throw SignalFailure(result);
            }
            return result;
        }

        static IOException SignalFailure(LinuxSignalResult result) =>
            new($"Worker process termination failed with errno {(int)result}.", (int)result);
    }

    internal static async Task WaitForDescendantExitAsync(
        CapturedDescendant descendant,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<string>> readStat,
        LinuxProcessSignals? signals = null
    )
    {
        signals ??= LinuxProcessSignals.Native;
        while (!await HasDescendantExitedAsync(descendant, cancellationToken, readStat, signals))
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    private static async Task<bool> HasDescendantExitedAsync(
        CapturedDescendant descendant,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<string>> readStat,
        LinuxProcessSignals signals
    )
    {
        if (descendant.Directory is { } directory)
        {
            try
            {
                // A zombie leader can still have running siblings. Read both fields together.
                var stat = ParseStat(await readStat(directory.StatPath, cancellationToken));
                return stat is { State: 'Z' or 'X' or 'x', ThreadCount: 1 };
            }
            catch (IOException exception) when (exception.HResult == (int)LinuxSignalResult.NoSuchProcess)
            {
                return true; // The bound process exited between opening and reading stat.
            }
            catch (IOException exception) when (IsMissingProcess(exception))
            {
                // Procfs can hide a live process. Probe its bound identity before inferring exit.
            }
        }
        var probe = ProbeExistence(descendant.Id, descendant.Directory, signals);
        return probe switch
        {
            LinuxSignalResult.NoSuchProcess => true,
            LinuxSignalResult.Success or LinuxSignalResult.PermissionDenied => false,
            _ => throw new IOException(
                $"Worker process existence probe failed with errno {(int)probe}.",
                (int)probe
            ),
        };
    }

    private static LinuxSignalResult ProbeExistence(
        int id,
        LinuxProcDirectory? directory,
        LinuxProcessSignals signals
    )
    {
        var probe = directory is null ? LinuxSignalResult.NotImplemented : signals.Send(directory, 0);
        // Capture verified the PID namespace. A reused PID can keep the numeric probe inconclusive.
        return probe == LinuxSignalResult.NotImplemented ? signals.ProbePid(id) : probe;
    }

    internal static void CaptureDescendants(
        Process root,
        List<CapturedDescendant> descendants,
        CancellationToken cancellationToken
    ) =>
        CaptureDescendants(root, descendants, cancellationToken, File.ReadAllText("/proc/self/status"), id =>
            LinuxProcDirectory.Open($"/proc/{id}")
        );

    internal static void CaptureDescendants(
        Process root,
        List<CapturedDescendant> descendants,
        CancellationToken cancellationToken,
        string selfStatus,
        Func<int, LinuxProcDirectory?> openDirectory,
        Func<string, string>? readStat = null,
        Func<string, string[]>? enumerateThreads = null
    )
    {
        // A procfs mount in an ancestor namespace can name an unrelated process with the same PID.
        const string field = "NStgid:";
        string? line = Array.Find(selfStatus.Split('\n'), s => s.StartsWith(field, StringComparison.Ordinal));
        if (
            line is null
            || !int.TryParse(
                line.AsSpan(field.Length).Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int namespacePid
            )
            || namespacePid != Environment.ProcessId
        )
        {
            throw new IOException("Cannot verify the PID namespace of the worker process tree.");
        }

        using var rootDirectory = openDirectory(root.Id);
        // If the original root exited before open, the directory might belong to a replacement.
        if (root.HasExited)
        {
            return;
        }
        if (rootDirectory is null)
        {
            throw new IOException("Cannot bind the running worker's proc directory.");
        }

        readStat ??= File.ReadAllText;
        enumerateThreads ??= Directory.GetDirectories;
        HashSet<int> seen = [root.Id];
        Queue<(int Id, LinuxProcDirectory Directory)> pending = new();
        pending.Enqueue((root.Id, rootDirectory));
        while (pending.TryDequeue(out var parent))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (int id in ReadChildren(parent, cancellationToken, enumerateThreads))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(id))
                {
                    continue;
                }

                var child = new CapturedDescendant(id, openDirectory(id));
                // Transfer ownership before further I/O so partial inventories retain their handles.
                descendants.Add(child);
                if (child.Directory is null || ReadParentId(child.Directory, readStat) != parent.Id)
                {
                    continue;
                }
                // PPID alone could name a new process that reused the parent's PID. The original
                // parent's descriptor must still resolve process-specific data after the match.
                if (ReadParentId(parent.Directory, readStat) is null)
                {
                    continue;
                }
                child.IsVerified = true;
                pending.Enqueue((id, child.Directory));
            }
        }
    }

    private static IEnumerable<int> ReadChildren(
        (int Id, LinuxProcDirectory Directory) parent,
        CancellationToken cancellationToken,
        Func<string, string[]> enumerateThreads
    )
    {
        string[] threads;
        try
        {
            threads = enumerateThreads(Path.Combine(parent.Directory.DescriptorPath, "task"));
        }
        catch (IOException exception) when (HasExitedDuringInventory(exception, parent))
        {
            yield break;
        }

        foreach (string thread in threads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string children;
            try
            {
                children = File.ReadAllText(Path.Combine(thread, "children"));
            }
            catch (IOException exception) when (HasExitedDuringInventory(exception, parent, thread))
            {
                continue;
            }
            foreach (string child in children.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                yield return int.Parse(child, NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }
    }

    private static bool HasExitedDuringInventory(
        IOException exception,
        (int Id, LinuxProcDirectory Directory) parent,
        string? threadPath = null
    )
    {
        if (exception.HResult == (int)LinuxSignalResult.NoSuchProcess)
        {
            return true;
        }
        if (!IsMissingProcess(exception))
        {
            return false;
        }

        // Procfs can hide a live task. Only the leader is bound to the parent's descriptor.
        int id = parent.Id;
        if (threadPath is not null)
        {
            string tid = Path.GetFileName(threadPath);
            if (!int.TryParse(tid, NumberStyles.None, CultureInfo.InvariantCulture, out id) || id <= 0)
            {
                return false;
            }
        }
        return ProbeExistence(id, id == parent.Id ? parent.Directory : null, LinuxProcessSignals.Native)
            == LinuxSignalResult.NoSuchProcess;
    }

    private static int? ReadParentId(LinuxProcDirectory directory, Func<string, string> readStat)
    {
        try
        {
            return ParseStat(readStat(directory.StatPath)).ParentId;
        }
        catch (IOException exception) when (IsMissingProcess(exception))
        {
            return null;
        }
    }

    private static (char State, int ParentId, int ThreadCount) ParseStat(string stat)
    {
        // The parenthesized process name can itself contain spaces and parentheses.
        int endOfName = stat.LastIndexOf(')');
        if (endOfName >= 0 && endOfName + 2 < stat.Length)
        {
            // The slice starts at field 3 (state), so field 20 (num_threads) is at index 17.
            var fields = stat[(endOfName + 2)..].Split(' ', 19);
            if (
                fields.Length >= 18
                && fields[0].Length == 1
                && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parentId)
                && int.TryParse(
                    fields[17],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int threadCount
                )
            )
            {
                return (fields[0][0], parentId, threadCount);
            }
        }
        throw new IOException("Invalid process stat record during worker cleanup.");
    }

    private static bool IsMissingProcess(IOException exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException || exception.HResult is 2 or 3; // Linux ENOENT or ESRCH
}

internal sealed class CapturedDescendant(int id, LinuxProcDirectory? directory)
{
    public int Id { get; } = id;
    public LinuxProcDirectory? Directory { get; } = directory;
    public bool IsVerified { get; set; }
}
