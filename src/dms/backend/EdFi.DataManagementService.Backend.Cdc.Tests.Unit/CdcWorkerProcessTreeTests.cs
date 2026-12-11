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
                (rootId, descendants, token) =>
                {
                    CdcWorkerProcessTree.CaptureDescendants(rootId, descendants, token);
                    descendants.Should().Contain(child => child.Id == tree.GrandchildId);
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

    [Test]
    public async Task It_recognizes_exit_between_opening_and_reading_descendant_stat()
    {
        using var process = Process.Start(
            new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false }
        )!;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        IOException? readFailure = null;
        try
        {
            await CdcWorkerProcessTree.WaitForDescendantExitAsync(
                process,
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
        Exception readFailure = permissionDenied
            ? new UnauthorizedAccessException("stat access denied")
            : new IOException("stat I/O failure", 5); // Linux EIO, not ESRCH.
        Func<Task> act = () =>
            CdcWorkerProcessTree.WaitForDescendantExitAsync(process, CancellationToken.None, (_, _) =>
                Task.FromException<string>(readFailure)
            );

        var thrown = await act.Should().ThrowAsync<Exception>();

        thrown.Which.Should().BeSameAs(readFailure);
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
                (_, descendants, _) => descendants.Add(Process.GetProcessById(childId)),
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
}
