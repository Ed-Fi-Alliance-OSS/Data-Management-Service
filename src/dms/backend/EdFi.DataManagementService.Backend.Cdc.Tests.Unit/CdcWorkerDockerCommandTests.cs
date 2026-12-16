// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Unit;

[TestFixture]
[NonParallelizable]
[Platform("Linux")]
public sealed class Given_CdcWorkerDockerCommand
{
    // A hung subprocess or cleanup fails the test independently of explicit caller cancellation.
    private static readonly TimeSpan CommandHangGuard = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CleanupHangGuard = TimeSpan.FromSeconds(5);

    private CdcWorkerDockerCommand _command = null!;
    private string? _originalPath;

    [SetUp]
    public void Setup()
    {
        _command = new();
        _originalPath = Environment.GetEnvironmentVariable("PATH");
    }

    [TearDown]
    public void RestorePath() => Environment.SetEnvironmentVariable("PATH", _originalPath);

    [TestCase("stdout")]
    [TestCase("stderr")]
    public async Task It_terminates_continuous_overflow_before_caller_cancellation(string stream)
    {
        await WithDockerAsync(stream, async (run, _, directory) =>
        {
            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            await act.Should()
                .ThrowAsync<IOException>()
                .WithMessage("Docker inspection output exceeded its bound.");
            AssertTerminated(directory);
        });
    }

    [Test]
    public async Task It_returns_small_successful_output()
    {
        await WithDockerAsync("success", async (run, _, directory) =>
        {
            (await run.WaitAsync(CommandHangGuard)).Should().Be("worker output\n");
            AssertTerminated(directory);
        });
    }

    [Test]
    public async Task It_sanitizes_nonzero_exit_output()
    {
        await WithDockerAsync("failure", async (run, _, directory) =>
        {
            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            var thrown = await act.Should()
                .ThrowAsync<IOException>()
                .WithMessage("Docker worker inspection failed.");
            thrown.Which.Data.Contains("CdcWorkerProcessCleanup").Should().BeFalse();
            AssertTerminated(directory);
        });
    }

    [TestCase("cancel")]
    [TestCase("nested")]
    public async Task It_preserves_caller_cancellation_and_terminates_the_child(string mode)
    {
        await WithDockerAsync(mode, async (run, caller, directory) =>
        {
            await WaitForStartupAsync(run, directory, nested: mode == "nested");
            await caller.CancelAsync();
            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
            thrown.Which.CancellationToken.Should().Be(caller.Token);
            thrown.Which.Data.Contains("CdcWorkerProcessCleanup").Should().BeFalse();
            AssertTerminated(directory);
        });
    }

    [TestCase("cancel")]
    [TestCase("stdout")]
    public async Task It_waits_for_cleanup_before_propagating_the_original_failure(string mode)
    {
        TaskCompletionSource cleanupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cleanupFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        CancellationToken cleanupToken = default;
        _command = new(
            async (process, token) =>
            {
                Interlocked.Increment(ref calls);
                cleanupToken = token;
                await CdcWorkerProcessTree.TerminateAsync(process, token);
                process.HasExited.Should().BeTrue();
                cleanupStarted.SetResult();
                // Model a descendant whose exit observation completes after the parent.
                await cleanupFinished.Task.WaitAsync(token);
            },
            cleanupClock: new FakeTimeProvider()
        );
        await WithDockerAsync(mode, async (run, caller, directory) =>
        {
            try
            {
                if (mode == "cancel")
                {
                    await WaitForStartupAsync(run, directory);
                    await caller.CancelAsync();
                }
                await Task.WhenAny(cleanupStarted.Task, run).WaitAsync(CleanupHangGuard);
                run.IsCompleted.Should().BeFalse("parent exit alone must not complete the command");
                cleanupToken.CanBeCanceled.Should().BeTrue();
                cleanupToken.IsCancellationRequested.Should().BeFalse();
                cleanupToken.Should().NotBe(caller.Token);
            }
            finally
            {
                cleanupFinished.TrySetResult();
            }
            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            if (mode == "cancel")
            {
                var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
                thrown.Which.CancellationToken.Should().Be(caller.Token);
                thrown.Which.Data.Contains("CdcWorkerProcessCleanup").Should().BeFalse();
            }
            else
            {
                var thrown = await act.Should()
                    .ThrowAsync<IOException>()
                    .WithMessage("Docker inspection output exceeded its bound.");
                thrown.Which.Data.Contains("CdcWorkerProcessCleanup").Should().BeFalse();
            }
            calls.Should().Be(1);
            AssertTerminated(directory);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_reports_incomplete_cleanup_without_masking_caller_cancellation(bool timeout)
    {
        _command = new(
            async (process, token) =>
            {
                await CdcWorkerProcessTree.TerminateAsync(process, token);
                if (timeout)
                {
                    throw new OperationCanceledException(token);
                }
                throw new IOException("private cleanup details");
            }
        );
        await WithDockerAsync("cancel", async (run, caller, directory) =>
        {
            await WaitForStartupAsync(run, directory);
            await caller.CancelAsync();
            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
            thrown.Which.CancellationToken.Should().Be(caller.Token);
            thrown.Which.Data["CdcWorkerProcessCleanup"].Should().Be(timeout ? "TimedOut" : "Failed");
            thrown.Which.ToString().Should().NotContain("private cleanup details");
            AssertTerminated(directory);
        });
    }

    [TestCase(true, false, "Failed")]
    [TestCase(true, true, null)]
    [TestCase(false, false, "TimedOut")]
    public async Task It_reports_the_outcome_of_signaling_an_escaped_grandchild_on_caller_cancellation(
        bool permissionDenied,
        bool releaseGrandchild,
        string? expectedDiagnostic
    )
    {
        using var tree = new ReparentingProcessTree();
        using var caller = new CancellationTokenSource();
        using var guard = ReparentingProcessTree.CreateHangGuard(TimeSpan.FromSeconds(15));
        var cleanupClock = new FakeTimeProvider();
        int cleanupCalls = 0;
        CancellationToken cleanupToken = default;
        CapturedDescendant? grandchild = null;
        var sigkillTarget = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _command = new(
            (root, token) =>
            {
                Interlocked.Increment(ref cleanupCalls);
                cleanupToken = token;
                return CdcWorkerProcessTree.TerminateAsync(
                    root,
                    token,
                    (process, descendants, captureToken) =>
                    {
                        CdcWorkerProcessTree.CaptureDescendants(process, descendants, captureToken);
                        grandchild = descendants.Single(child =>
                            child.Id == tree.GrandchildId && child.IsVerified
                        );
                    },
                    process =>
                    {
                        // Reparenting must finish before the signal that lets us advance cleanup time.
                        tree.ReparentGrandchild(guard.Token);
                        process.Kill(entireProcessTree: true);
                    },
                    LinuxProcessSignals.Native with
                    {
                        Send = SendSignal,
                    }
                );
            },
            cleanupClock
        );
        var docker = tree.CreateDockerStartInfo();
        UseDockerFrom(Path.GetDirectoryName(docker.FileName)!);
        Task<string> run = _command.RunAsync(docker.ArgumentList.ToArray(), caller.Token);
        try
        {
            tree.BindGrandchild(guard.Token);
            await caller.CancelAsync();
            (await sigkillTarget.Task.WaitAsync(guard.Token)).Should().Be(tree.GrandchildId);
            if (releaseGrandchild)
            {
                run.IsCompleted.Should().BeFalse("the denied grandchild is still alive");
                await tree.ShutDownAsync(guard.Token);
            }
            else
            {
                ExpireCleanup(cleanupClock, cleanupToken, run);
            }

            Func<Task> act = () => run.WaitAsync(guard.Token);
            var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
            thrown.Which.CancellationToken.Should().Be(caller.Token);
            if (expectedDiagnostic is null)
            {
                thrown.Which.Data.Contains("CdcWorkerProcessCleanup").Should().BeFalse();
            }
            else
            {
                thrown.Which.Data["CdcWorkerProcessCleanup"].Should().Be(expectedDiagnostic);
            }
            cleanupCalls.Should().Be(1);
            cleanupToken.Should().NotBe(caller.Token);
            cleanupToken.IsCancellationRequested.Should().Be(!releaseGrandchild);
            tree.GrandchildIsAlive.Should().Be(!releaseGrandchild);
        }
        finally
        {
            using var teardown = ReparentingProcessTree.CreateHangGuard(TimeSpan.FromSeconds(10));
            await caller.CancelAsync();
            await tree.ShutDownAsync(teardown.Token);
            try
            {
                await run.WaitAsync(teardown.Token);
            }
            catch (OperationCanceledException exception) when (exception.CancellationToken == caller.Token)
            { /* The command observed caller cancellation. */
            }
        }

        LinuxSignalResult SendSignal(LinuxProcDirectory directory, int signal)
        {
            if (signal != 9 || directory != grandchild?.Directory)
            {
                return directory.SendSignal(signal);
            }
            string stat = File.ReadAllText(directory.StatPath);
            sigkillTarget.TrySetResult(
                int.Parse(stat.AsSpan(0, stat.IndexOf(' ')), CultureInfo.InvariantCulture)
            );
            return permissionDenied ? LinuxSignalResult.PermissionDenied : LinuxSignalResult.NotImplemented;
        }
    }

    [Test]
    public async Task It_reports_an_observation_failure_after_the_root_wait_expires_on_output_overflow()
    {
        var observationFailure = new IOException("Worker existence probe failed.");
        var cleanupClock = new FakeTimeProvider();
        var probedChild = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cleanupToken = default;
        bool rootStillRunning = false;
        _command = new(
            async (root, token) =>
            {
                cleanupToken = token;
                try
                {
                    await CdcWorkerProcessTree.TerminateAsync(
                        root,
                        token,
                        (process, descendants, captureToken) =>
                            CdcWorkerProcessTree.CaptureDescendants(
                                process,
                                descendants,
                                captureToken,
                                File.ReadAllText("/proc/self/status"),
                                id => id == process.Id ? LinuxProcDirectory.Open($"/proc/{id}") : null
                            ),
                        _ =>
                        { /* Leave the root waiting for its writer until teardown. */
                        },
                        LinuxProcessSignals.Native with
                        {
                            ProbePid = id =>
                            {
                                probedChild.SetResult(id);
                                throw observationFailure;
                            },
                        }
                    );
                }
                catch (IOException exception) when (exception == observationFailure)
                {
                    rootStillRunning = !root.HasExited;
                    throw;
                }
            },
            cleanupClock
        );
        await WithDockerAsync("stdout", async (run, _, directory) =>
        {
            // The writer records its PID before it starts writing the overflowing output.
            (await probedChild.Task.WaitAsync(CommandHangGuard))
                .Should()
                .Be(ReadPid(directory, "child.pid"));
            ExpireCleanup(cleanupClock, cleanupToken, run);

            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            var thrown = await act.Should()
                .ThrowAsync<IOException>()
                .WithMessage("Docker inspection output exceeded its bound.");
            thrown.Which.Data["CdcWorkerProcessCleanup"].Should().Be("Failed");
            rootStillRunning.Should().BeTrue();
        });
    }

    [Test]
    public async Task It_reports_partial_inventory_failure_on_the_original_caller_cancellation()
    {
        int capturedChild = 0;
        int grandchildPid = 0;
        _command = new(
            (root, token) =>
                CdcWorkerProcessTree.TerminateAsync(
                    root,
                    token,
                    (process, descendants, captureToken) =>
                        CdcWorkerProcessTree.CaptureDescendants(
                            process,
                            descendants,
                            captureToken,
                            File.ReadAllText("/proc/self/status"),
                            id =>
                            {
                                if (id == grandchildPid)
                                {
                                    capturedChild = descendants.Single(child => child.IsVerified).Id;
                                    throw new IOException("Could not open the grandchild's proc directory.");
                                }
                                return LinuxProcDirectory.Open($"/proc/{id}");
                            }
                        ),
                    process => process.Kill(entireProcessTree: true)
                )
        );
        await WithDockerAsync("nested", async (run, caller, directory) =>
        {
            await WaitForStartupAsync(run, directory, nested: true);
            grandchildPid = ReadPid(directory, "grandchild.pid");
            using var writer = Process.GetProcessById(ReadPid(directory, "child.pid"));
            await caller.CancelAsync();
            Func<Task> act = () => run.WaitAsync(CommandHangGuard);
            var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
            thrown.Which.CancellationToken.Should().Be(caller.Token);
            thrown.Which.Data["CdcWorkerProcessCleanup"].Should().Be("Failed");
            capturedChild.Should().Be(writer.Id);
            HasTerminated(writer).Should().BeTrue("the worker captured the writer before inventory failed");
        });
    }

    private static void ExpireCleanup(FakeTimeProvider clock, CancellationToken cleanupToken, Task run)
    {
        var lastTick = TimeSpan.FromTicks(1);
        clock.Advance(TimeSpan.FromSeconds(5) - lastTick);
        cleanupToken.IsCancellationRequested.Should().BeFalse();
        run.IsCompleted.Should().BeFalse("cleanup is still waiting for a live process");

        clock.Advance(lastTick);
        cleanupToken.IsCancellationRequested.Should().BeTrue();
    }

    private void UseDockerFrom(string directory) =>
        Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + _originalPath);

    private static int ReadPid(string directory, string name) =>
        int.Parse(File.ReadAllText(Path.Combine(directory, name)), CultureInfo.InvariantCulture);

    private static async Task WaitForStartupAsync(Task run, string directory, bool nested = false)
    {
        // The writer closes every PID file before signalling. Check after arming the watch
        // so a fast startup cannot slip between the file check and subscription.
        using var watcher = new FileSystemWatcher(directory, "ready");
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, _) => ready.TrySetResult();
        watcher.Error += (_, args) => ready.TrySetException(args.GetException());
        watcher.EnableRaisingEvents = true;
        if (!File.Exists(Path.Combine(directory, "ready")))
        {
            await ready.Task.WaitAsync(CommandHangGuard);
        }
        run.IsCompleted.Should().BeFalse();
        Directory.GetFiles(directory, "*.pid").Should().HaveCount(nested ? 3 : 2);
    }

    private async Task WithDockerAsync(
        string mode,
        Func<Task<string>, CancellationTokenSource, string, Task> verify
    )
    {
        string directory = Path.Combine(Path.GetTempPath(), $"cdc-docker-{Guid.NewGuid():N}");
        using var caller = new CancellationTokenSource();
        Task<string> run = Task.FromResult("");
        try
        {
            Directory.CreateDirectory(directory);
            string executable = Path.Combine(directory, "docker");
            await File.WriteAllTextAsync(executable, FakeDocker);
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(
                    executable,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }
            UseDockerFrom(directory);
            run = _command.RunAsync([mode, directory], caller.Token);
            await verify(run, caller, directory);
        }
        finally
        {
            await caller.CancelAsync();
            if (Directory.Exists(directory))
            {
                foreach (string file in Directory.GetFiles(directory, "*.pid"))
                {
                    try
                    {
                        using var process = Process.GetProcessById(
                            int.Parse(await File.ReadAllTextAsync(file), CultureInfo.InvariantCulture)
                        );
                        if (!HasTerminated(process))
                        {
                            process.Kill(entireProcessTree: true);
                            await WaitForCleanupAsync(process);
                        }
                    }
                    catch (ArgumentException)
                    { /* Already reaped. */
                    }
                    catch (InvalidOperationException)
                    { /* Already exited. */
                    }
                }
            }
            try
            {
                await run.WaitAsync(CleanupHangGuard);
            }
            catch (IOException)
            { /* Expected command failure, already asserted. */
            }
            catch (OperationCanceledException)
            { /* Expected cancellation, already asserted. */
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WaitForCleanupAsync(Process process)
    {
        // Non-child zombies can remain visible to Process.WaitForExitAsync until their parent reaps them.
        using var directory = LinuxProcDirectory.Open($"/proc/{process.Id}");
        if (directory is null)
        {
            return; // Already reaped.
        }
        using var cleanup = new CancellationTokenSource();
        try
        {
            await CdcWorkerProcessTree
                .WaitForDescendantExitAsync(
                    new CapturedDescendant(process.Id, directory),
                    cleanup.Token,
                    File.ReadAllTextAsync
                )
                .WaitAsync(CleanupHangGuard);
        }
        finally
        {
            await cleanup.CancelAsync();
        }
    }

    private static void AssertTerminated(string directory)
    {
        string[] files = Directory.GetFiles(directory, "*.pid");
        files.Should().NotBeEmpty();
        foreach (string file in files)
        {
            int pid = int.Parse(File.ReadAllText(file), CultureInfo.InvariantCulture);
            try
            {
                using var process = Process.GetProcessById(pid);
                HasTerminated(process)
                    .Should()
                    .BeTrue($"owned process {pid} must terminate before RunAsync returns");
            }
            catch (ArgumentException)
            { /* Already reaped. */
            }
        }
    }

    private static bool HasTerminated(Process process)
    {
        if (process.HasExited)
        {
            return true;
        }
        try
        {
            // An exited zombie is terminated even while its parent has yet to reap it.
            return File.ReadLines($"/proc/{process.Id}/status")
                .Any(line =>
                    line.StartsWith("State:\t", StringComparison.Ordinal) && line[7] is 'Z' or 'X' or 'x'
                );
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (IOException exception) when (exception.HResult == 3)
        {
            return true; // Linux ESRCH: the process exited after its proc file was opened.
        }
    }

    // The parent waits while its child writes indefinitely, filling the abandoned pipe on overflow.
    // Both PIDs are recorded before writing so process-tree cleanup is observable.
    private const string FakeDocker = """
        #!/bin/bash
        if [[ "$1" == writer ]]; then
            printf '%s' "$$" > "$2/child.pid"
            if [[ "$3" == cancel ]]; then
                : > "$2/ready"
                exec /bin/sleep 300
            fi
            if [[ "$3" == nested ]]; then
                /bin/sleep 300 &
                printf '%s' "$!" > "$2/grandchild.pid"
                : > "$2/ready"
                wait
                exit
            fi
            if [[ "$3" == stderr ]]; then
                exec 1>&2
            fi
            printf -v block '%4096s' 'private subprocess output'
            while :; do printf '%s' "$block"; done
        fi
        printf '%s' "$$" > "$2/parent.pid"
        case "$1" in
            success) printf 'worker output\n'; printf 'private stderr\n' >&2; exit 0 ;;
            failure) printf 'private stdout\n'; printf 'private stderr\n' >&2; exit 17 ;;
        esac
        /bin/bash "$0" writer "$2" "$1" &
        wait
        """;
}
