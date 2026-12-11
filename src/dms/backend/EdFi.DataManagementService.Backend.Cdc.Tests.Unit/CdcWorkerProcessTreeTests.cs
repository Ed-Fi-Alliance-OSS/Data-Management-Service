// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Unit;

[TestFixture]
[Platform("Linux")]
public sealed class Given_CdcWorkerProcessTree
{
    [Test]
    public async Task It_terminates_a_captured_grandchild_after_reparenting()
    {
        using var tree = new ReparentingProcessTree();
        using var root = Process.Start(tree.CreateDockerStartInfo())!;
        using var cleanup = new CancellationTokenSource();
        Task termination = Task.CompletedTask;
        try
        {
            using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            tree.BindGrandchild(setup.Token);
            tree.RootId.Should().Be(root.Id);
            cleanup.CancelAfter(TimeSpan.FromSeconds(5));
            termination = CdcWorkerProcessTree.TerminateAsync(
                root,
                cleanup.Token,
                (startedRoot, descendants, token) =>
                {
                    CdcWorkerProcessTree.CaptureDescendants(startedRoot, descendants, token);
                    descendants.Should().Contain(child => child.Id == tree.GrandchildId && child.IsVerified);
                },
                process =>
                {
                    tree.ReparentGrandchild(cleanup.Token);
                    process.Kill(entireProcessTree: true);
                }
            );
            try
            {
                await termination.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
                Assert.Fail(
                    $"Cleanup expired after capture and reparenting. Root exited = {root.HasExited}, "
                        + $"original grandchild alive = {tree.GrandchildIsAlive}."
                );
            }
            root.HasExited.Should().BeTrue();
            tree.GrandchildIsAlive.Should()
                .BeFalse("cleanup must terminate the grandchild before its shutdown pipe closes");
        }
        finally
        {
            using var teardown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await cleanup.CancelAsync();
            try
            {
                await Task.WhenAll(
                        tree.ShutDownAsync(teardown.Token),
                        root.WaitForExitAsync(teardown.Token),
                        termination
                    )
                    .WaitAsync(teardown.Token);
            }
            catch (OperationCanceledException)
                when (termination.IsCanceled && !teardown.IsCancellationRequested)
            {
                // The cleanup deadline was reported above. Both tasks have finished.
            }
        }
    }

    [TestCase("nested")]
    [TestCase("different")]
    [TestCase("missing directory")]
    public async Task It_attempts_tree_termination_after_failing_to_bind_a_live_root(string condition)
    {
        using var proc = new ProcInventoryFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string status = condition switch
        {
            "nested" => $"NStgid:\t{Environment.ProcessId}\t{Environment.ProcessId}",
            "different" => $"NStgid:\t{Environment.ProcessId + 1}",
            _ => CurrentNamespaceStatus,
        };
        int attempts = 0;
        Func<Task> terminate = () =>
            CdcWorkerProcessTree.TerminateAsync(
                proc.Root,
                deadline.Token,
                (root, descendants, token) =>
                    CdcWorkerProcessTree.CaptureDescendants(root, descendants, token, status, proc.Open),
                root =>
                {
                    attempts++;
                    root.Kill(entireProcessTree: true);
                }
            );

        await terminate.Should().ThrowAsync<IOException>();
        attempts.Should().Be(1);
        proc.Root.HasExited.Should().BeTrue();
        proc.Opened.Should().Equal(condition == "missing directory" ? [proc.Root.Id] : Array.Empty<int>());
        deadline.IsCancellationRequested.Should().BeFalse();
    }

    [Test]
    public async Task It_skips_inventory_for_an_already_exited_root()
    {
        using var proc = new ProcInventoryFixture();
        proc.StopRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await CdcWorkerProcessTree.TerminateAsync(
            proc.Root,
            deadline.Token,
            (_, _, _) => throw new AssertionException("Inventory ran after the started root had exited."),
            root => root.Kill(entireProcessTree: true)
        );
    }

    [Test]
    public async Task It_never_enumerates_a_replacement_root_if_the_started_root_exits_during_binding()
    {
        using var proc = new ProcInventoryFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        proc.AddProcess(proc.Root.Id, 1, proc.Root.Id + 1);
        LinuxProcDirectory? replacement = null;

        await CdcWorkerProcessTree.TerminateAsync(
            proc.Root,
            deadline.Token,
            (root, descendants, token) =>
                CdcWorkerProcessTree.CaptureDescendants(
                    root,
                    descendants,
                    token,
                    CurrentNamespaceStatus,
                    id =>
                    {
                        proc.StopRoot();
                        replacement = proc.Open(id);
                        return replacement;
                    }
                ),
            root => root.Kill(entireProcessTree: true)
        );

        proc.Opened.Should().Equal(proc.Root.Id);
        replacement.Should().NotBeNull();
        replacement!.IsClosed.Should().BeTrue();
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_requires_a_matching_child_ppid_and_a_still_bound_parent_before_traversal(
        bool replaceParent
    )
    {
        using var proc = new ProcInventoryFixture();
        int parent = proc.Root.Id + 1;
        int child = parent + 1;
        int unverifiedGrandchild = child + 1;
        proc.AddProcess(proc.Root.Id, 1, parent);
        string parentDirectory = proc.AddProcess(parent, proc.Root.Id, child);
        proc.AddProcess(child, replaceParent ? parent : 1, unverifiedGrandchild);
        CdcWorkerProcessTree.CaptureDescendants(
            proc.Root,
            proc.Descendants,
            CancellationToken.None,
            CurrentNamespaceStatus,
            proc.Open,
            path =>
            {
                string record = File.ReadAllText(path);
                if (replaceParent && record.StartsWith($"{child} ", StringComparison.Ordinal))
                {
                    // A fresh lookup of the parent's PID would still find a valid stat with that PID.
                    Directory.Move(parentDirectory, parentDirectory + ".reaped");
                    File.Delete(Path.Combine(parentDirectory + ".reaped", "stat"));
                    proc.AddProcess(parent, 1, child);
                }
                return record;
            }
        );

        proc.Opened.Should().Equal(proc.Root.Id, parent, child);
        proc.Descendants.Select(entry => (entry.Id, entry.IsVerified))
            .Should()
            .Equal((parent, true), (child, false));
        proc.Descendants.Select(entry => entry.Directory?.IsClosed).Should().Equal(false, false);
    }

    [Test]
    public async Task It_keeps_a_listed_child_for_bounded_observation_if_its_first_open_returns_ENOENT()
    {
        using var proc = new ProcInventoryFixture();
        using var child = StartPipeReader();
        using var input = child.StandardInput;
        int missing = child.Id;
        proc.AddProcess(proc.Root.Id, 1, missing);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = new LinuxProcessSignals(
            (_, signal) => throw new AssertionException($"Sent signal {signal} to an unbound child."),
            id =>
            {
                id.Should().Be(missing);
                probed.TrySetResult();
                return LinuxSignalResult.PermissionDenied;
            }
        );

        Task termination = CdcWorkerProcessTree.TerminateAsync(
            proc.Root,
            deadline.Token,
            (root, descendants, token) =>
            {
                CdcWorkerProcessTree.CaptureDescendants(
                    root,
                    descendants,
                    token,
                    CurrentNamespaceStatus,
                    proc.Open
                );
                var descendant = descendants.Should().ContainSingle().Which;
                descendant.Id.Should().Be(missing);
                descendant.IsVerified.Should().BeFalse();
                descendant.Directory.Should().BeNull();
            },
            root => root.Kill(entireProcessTree: true),
            signals
        );

        await probed.Task.WaitAsync(deadline.Token);
        await proc.Root.WaitForExitAsync(deadline.Token);
        proc.Opened.Should().Equal(proc.Root.Id, missing);
        termination.IsCompleted.Should().BeFalse("root exit cannot resolve EPERM for a listed child");
        deadline.CancelAfter(TimeSpan.Zero);
        Func<Task> wait = () => termination.WaitAsync(TimeSpan.FromSeconds(5));
        await wait.Should().ThrowAsync<OperationCanceledException>();
        termination.IsCanceled.Should().BeTrue();
        child.HasExited.Should().BeFalse();
        input.Close();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_keeps_observing_a_bound_live_process_when_stat_is_hidden(bool denyProbe)
    {
        using var proc = new ProcInventoryFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var directory = LinuxProcDirectory.Open($"/proc/{proc.Root.Id}")!;
        var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = new LinuxProcessSignals(
            (bound, signal) =>
            {
                bound.Should().BeSameAs(directory);
                signal.Should().Be(0);
                if (proc.Root.HasExited)
                {
                    return LinuxSignalResult.NoSuchProcess;
                }
                probed.TrySetResult();
                return denyProbe ? LinuxSignalResult.PermissionDenied : LinuxSignalResult.Success;
            },
            _ => throw new AssertionException("The bound probe resolved without a numeric fallback.")
        );
        Task observation = CdcWorkerProcessTree.WaitForDescendantExitAsync(
            new CapturedDescendant(proc.Root.Id, directory),
            deadline.Token,
            (_, _) => Task.FromException<string>(new FileNotFoundException()),
            signals
        );

        await probed.Task.WaitAsync(deadline.Token);
        observation.IsCompleted.Should().BeFalse();
        proc.StopRoot();
        await observation.WaitAsync(deadline.Token);
    }

    [Test]
    public async Task It_confirms_exit_with_the_numeric_probe_if_the_bound_probe_returns_ENOSYS()
    {
        using var proc = new ProcInventoryFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var child = StartPipeReader();
        using var input = child.StandardInput;
        proc.AddProcess(proc.Root.Id, 1, child.Id);
        string childPath = proc.AddProcess(child.Id, proc.Root.Id);
        LinuxProcDirectory? captured = null;
        List<string> probes = [];
        await CdcWorkerProcessTree.TerminateAsync(
            proc.Root,
            deadline.Token,
            (root, descendants, token) =>
            {
                CdcWorkerProcessTree.CaptureDescendants(
                    root,
                    descendants,
                    token,
                    CurrentNamespaceStatus,
                    proc.Open
                );
                captured = descendants.Single().Directory;
                input.Close();
                child.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
                // Force ENOENT on lookup. Real procfs can also return ESRCH directly after reaping.
                File.Delete(Path.Combine(childPath, "stat"));
            },
            root => root.Kill(entireProcessTree: true),
            new(
                (bound, signal) =>
                {
                    bound.Should().BeSameAs(captured);
                    signal.Should().Be(0);
                    probes.Add("bound");
                    return LinuxSignalResult.NotImplemented;
                },
                id =>
                {
                    id.Should().Be(child.Id);
                    probes.Add("numeric");
                    return LinuxProcDirectory.ProbePid(id);
                }
            )
        );

        probes.Should().Equal("bound", "numeric");
        proc.Root.HasExited.Should().BeTrue();
        deadline.IsCancellationRequested.Should().BeFalse();
    }

    [TestCase('Z')]
    [TestCase('X')]
    [TestCase('x')]
    public async Task It_waits_for_the_last_thread_when_the_leader_is_terminal(char state)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var directory = LinuxProcDirectory.Open("/proc/self")!;
        int reads = 0;
        await CdcWorkerProcessTree.WaitForDescendantExitAsync(
            new CapturedDescendant(Environment.ProcessId, directory) { IsVerified = true },
            deadline.Token,
            (path, _) =>
            {
                path.Should().Be(directory.StatPath);
                int threadCount = ++reads == 1 ? 2 : 1;
                return Task.FromResult(
                    ProcInventoryFixture.Stat(Environment.ProcessId, 1, state, threadCount)
                );
            }
        );
        reads.Should().Be(2, "the leader's terminal state only confirms exit once its sibling exits");
    }

    [Test]
    public async Task It_releases_bound_directories_after_partial_capture_fails()
    {
        using var proc = new ProcInventoryFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int child = proc.Root.Id + 1;
        int next = child + 1;
        proc.AddProcess(proc.Root.Id, 1, child, next);
        string childPath = proc.AddProcess(child, proc.Root.Id);
        var failure = new IOException("next directory unavailable");
        LinuxProcDirectory? retainedChild = null;

        Func<Task> terminate = () =>
            CdcWorkerProcessTree.TerminateAsync(
                proc.Root,
                deadline.Token,
                (root, descendants, token) =>
                    CdcWorkerProcessTree.CaptureDescendants(
                        root,
                        descendants,
                        token,
                        CurrentNamespaceStatus,
                        id =>
                        {
                            if (id == next)
                            {
                                throw failure;
                            }
                            var directory = proc.Open(id);
                            if (id == child)
                            {
                                retainedChild = directory;
                            }
                            return directory;
                        }
                    ),
                root =>
                {
                    retainedChild!.IsClosed.Should().BeFalse();
                    File.WriteAllText(
                        Path.Combine(childPath, "stat"),
                        ProcInventoryFixture.Stat(child, root.Id, 'Z')
                    );
                    root.Kill();
                }
            );

        (await terminate.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        retainedChild!.IsClosed.Should().BeTrue();
    }

    [Test]
    public async Task It_recognizes_exit_between_opening_and_reading_descendant_stat()
    {
        using var process = Process.Start(
            new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false }
        )!;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var directory = LinuxProcDirectory.Open($"/proc/{process.Id}")!;
        IOException? readFailure = null;
        try
        {
            await CdcWorkerProcessTree.WaitForDescendantExitAsync(
                new CapturedDescendant(process.Id, directory),
                cleanup.Token,
                async (path, token) =>
                {
                    using var stat = new StreamReader(File.OpenRead(path));
                    // Hold an open proc descriptor, then reap the process before reading it.
                    process.Kill();
                    await process.WaitForExitAsync(token);
                    try
                    {
                        return await stat.ReadToEndAsync(token);
                    }
                    catch (IOException exception)
                    {
                        readFailure = exception;
                        throw;
                    }
                }
            );

            readFailure.Should().BeOfType<IOException>().Which.HResult.Should().Be(3, "Linux reports ESRCH");
            process.HasExited.Should().BeTrue();
            cleanup.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_other_descendant_stat_read_failures(bool permissionDenied)
    {
        using var process = Process.GetCurrentProcess();
        using var directory = LinuxProcDirectory.Open($"/proc/{process.Id}")!;
        var descendant = new CapturedDescendant(process.Id, directory);
        Exception readFailure = permissionDenied
            ? new UnauthorizedAccessException("stat access denied")
            : new IOException("stat I/O failure", 5); // Linux EIO, not ESRCH.
        Func<Task> act = () =>
            CdcWorkerProcessTree.WaitForDescendantExitAsync(descendant, CancellationToken.None, (_, _) =>
                Task.FromException<string>(readFailure)
            );

        var thrown = await act.Should().ThrowAsync<Exception>();

        thrown.Which.Should().BeSameAs(readFailure);
    }

    [Test]
    public async Task It_reports_an_unexpected_existence_probe_error()
    {
        using var directory = LinuxProcDirectory.Open("/proc/self")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const int ioError = 5; // EIO
        var signals = LinuxProcessSignals.Native with { Send = (_, _) => (LinuxSignalResult)ioError };
        Func<Task> observe = () =>
            CdcWorkerProcessTree.WaitForDescendantExitAsync(
                new CapturedDescendant(Environment.ProcessId, directory),
                deadline.Token,
                (_, _) => Task.FromException<string>(new FileNotFoundException()),
                signals
            );

        (await observe.Should().ThrowAsync<IOException>()).Which.HResult.Should().Be(ioError);
    }

    [Test]
    public async Task It_completes_cleanup_when_a_killed_descendant_remains_an_unreaped_zombie()
    {
        using var holder = Process.Start(
            new ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                ArgumentList =
                {
                    "-c",
                    """
                    sleep 300 &
                    child=$!
                    trap 'kill "$child" 2>/dev/null; wait "$child" 2>/dev/null' EXIT
                    printf '%s\n' "$child"
                    kill -STOP $$
                    read -r
                    """,
                },
            }
        )!;
        using var root = Process.Start(
            new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false }
        )!;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task termination = Task.CompletedTask;
        try
        {
            int childId = int.Parse(
                (await holder.StandardOutput.ReadLineAsync(cleanup.Token))!,
                CultureInfo.InvariantCulture
            );
            // A stopped parent cannot reap its child. Observe the kernel state before killing it.
            while (
                !(await File.ReadAllTextAsync($"/proc/{holder.Id}/status", cleanup.Token)).Contains(
                    "State:\tT"
                )
            )
            {
                await Task.Delay(10, cleanup.Token);
            }
            using var child = Process.GetProcessById(childId);
            termination = CdcWorkerProcessTree.TerminateAsync(
                root,
                cleanup.Token,
                (_, descendants, _) =>
                    descendants.Add(
                        new(childId, LinuxProcDirectory.Open($"/proc/{childId}")) { IsVerified = true }
                    ),
                process =>
                {
                    process.Kill();
                    child.Kill();
                }
            );

            await termination;

            root.HasExited.Should().BeTrue();
            (await File.ReadAllTextAsync($"/proc/{childId}/status", cleanup.Token))
                .Should()
                .Contain("State:\tZ");
            cleanup.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            await cleanup.CancelAsync();
            root.Kill();
            await root.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            // Release the holder only after the assertion, then let its EXIT trap reap the child.
            holder.StandardInput.Close();
            using var resume = Process.Start(
                new ProcessStartInfo("/bin/kill")
                {
                    UseShellExecute = false,
                    ArgumentList = { "-CONT", holder.Id.ToString(CultureInfo.InvariantCulture) },
                }
            )!;
            await resume.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await termination;
            }
            catch (OperationCanceledException)
            { /* Observe the cleanup deadline if the regression fails. */
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_waits_for_root_exit_or_cleanup_cancellation_after_inventory_failure(
        bool cancelCleanup
    )
    {
        using var process = Process.Start(
            new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false }
        )!;
        using var cleanup = new CancellationTokenSource();
        var inventoryFailure = new IOException("inventory unavailable");
        bool terminationAttempted = false;
        Task termination = CdcWorkerProcessTree.TerminateAsync(
            process,
            cleanup.Token,
            (_, _, _) => throw inventoryFailure,
            _ => terminationAttempted = true
        );
        try
        {
            // Hold the actual exit until explicitly released, independently of OS kill timing.
            terminationAttempted.Should().BeTrue();
            termination.IsCompleted.Should().BeFalse("inventory failure must not bypass the root exit wait");
            if (cancelCleanup)
            {
                await cleanup.CancelAsync();
            }
            else
            {
                process.Kill();
            }

            Func<Task> act = async () => await termination.WaitAsync(TimeSpan.FromSeconds(5));
            var thrown = await act.Should().ThrowAsync<IOException>();
            thrown.Which.Should().BeSameAs(inventoryFailure);
            process.HasExited.Should().Be(!cancelCleanup);
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await cleanup.CancelAsync();
            try
            {
                await termination.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException)
            { /* Expected inventory failure, already asserted. */
            }
        }
    }

    private static string CurrentNamespaceStatus => $"NStgid:\t{Environment.ProcessId}\n";

    private static Process StartPipeReader() =>
        Process.Start(
            new ProcessStartInfo("/bin/cat") { UseShellExecute = false, RedirectStandardInput = true }
        )!;

    // Use real directory descriptors and change the simulated proc entries between kernel operations.
    private sealed class ProcInventoryFixture : IDisposable
    {
        private readonly DirectoryInfo _proc = Directory.CreateTempSubdirectory("cdc-proc-");
        public Process Root { get; } =
            Process.Start(new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false })!;
        public List<int> Opened { get; } = [];
        public List<CapturedDescendant> Descendants { get; } = [];

        public LinuxProcDirectory? Open(int id)
        {
            Opened.Add(id);
            return LinuxProcDirectory.Open(
                Path.Combine(_proc.FullName, id.ToString(CultureInfo.InvariantCulture))
            );
        }

        public static string Stat(int id, int parent, char state, int threadCount = 1) =>
            $"{id} (worker ) name) {state} {parent} 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 {threadCount} 0";

        public string AddProcess(int id, int parent, params int[] children)
        {
            string path = Path.Combine(_proc.FullName, id.ToString(CultureInfo.InvariantCulture));
            var task = Directory.CreateDirectory(
                Path.Combine(path, "task", id.ToString(CultureInfo.InvariantCulture))
            );
            File.WriteAllText(Path.Combine(path, "stat"), Stat(id, parent, 'S'));
            File.WriteAllText(Path.Combine(task.FullName, "children"), string.Join(' ', children));
            return path;
        }

        public void StopRoot()
        {
            Root.Kill();
            Root.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }

        public void Dispose()
        {
            foreach (var descendant in Descendants)
            {
                descendant.Directory?.Dispose();
            }
            StopRoot();
            Root.Dispose();
            _proc.Delete(recursive: true);
        }
    }
}
