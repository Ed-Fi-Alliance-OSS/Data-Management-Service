// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Packaging;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Postgresql;

/// <summary>
/// The fake's signal read on Windows, where the watcher can report the rename of a signal file while the
/// writer (<c>move</c>) still holds it: a read that meets a sharing violation waits for the handle to go
/// and then returns the content, and any other failure is raised at once instead of being retried. The
/// first open attempt runs synchronously within the call, so whether the returned task is already complete
/// tells which of the two happened without depending on any timing.
/// </summary>
[Platform(Include = "Win")]
public class FakePsqlTests
{
    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(60);

    [TestFixture]
    public class Given_a_signal_file_its_writer_still_holds_exclusively
    {
        private const string Content = "PGAPPNAME=dms-provision:signal\r\n";

        private string _directory = null!;
        private bool _completedWhileHeld;
        private string _read = null!;

        [SetUp]
        public async Task Setup()
        {
            _directory = Path.Combine(
                Path.GetTempPath(),
                "dms-1438-signal-read-" + Guid.NewGuid().ToString("N")
            );
            Directory.CreateDirectory(_directory);
            string signal = Path.Combine(_directory, "started");
            await File.WriteAllTextAsync(signal, Content);

            Task<string> read;
            using (new FileStream(signal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                read = FakePsql.ReadSignalAsync(signal, _bound);
                _completedWhileHeld = read.IsCompleted;
            }

            _read = await read.WaitAsync(_bound);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, recursive: true);

        [Test]
        public void It_does_not_complete_while_the_writer_holds_the_file() =>
            _completedWhileHeld.Should().BeFalse();

        [Test]
        public void It_returns_the_whole_content_once_the_writer_lets_go() => _read.Should().Be(Content);
    }

    [TestFixture]
    public class Given_a_signal_file_that_does_not_exist
    {
        private bool _completedWithinTheCall;
        private Exception? _exception;

        [SetUp]
        public async Task Setup()
        {
            string missing = Path.Combine(
                Path.GetTempPath(),
                "dms-1438-signal-read-" + Guid.NewGuid().ToString("N"),
                "started"
            );
            Task<string> read = FakePsql.ReadSignalAsync(missing, _bound);
            _completedWithinTheCall = read.IsCompleted;
            _exception = await Record.ExceptionAsync(() => read.WaitAsync(_bound));
        }

        [Test]
        public void It_fails_within_the_call_instead_of_retrying() =>
            _completedWithinTheCall.Should().BeTrue();

        [Test]
        public void It_raises_the_failure_as_the_runtime_reported_it() =>
            _exception.Should().BeOfType<DirectoryNotFoundException>();
    }
}

[TestFixture]
[Platform("Linux")]
public class Given_FakePsql_process_cleanup
{
    // Only bound waits for real process signals. Expiry fails the test.
    private static readonly TimeSpan _hangGuard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _exitBound = TimeSpan.FromSeconds(5);

    [TestCase('Z', true)]
    [TestCase('X', true)]
    [TestCase('x', true)]
    [TestCase('S', false)]
    public void It_reads_the_state_after_the_complete_process_name(char state, bool exited)
    {
        FakePsql.HasExitedOnLinux(42, _ => $"42 (holder) Z) {state} 1").Should().Be(exited);
    }

    [Test]
    public void It_accepts_disappearance_before_or_during_the_stat_read()
    {
        FakePsql.HasExitedOnLinux(42, _ => throw new FileNotFoundException()).Should().BeTrue();
        FakePsql.HasExitedOnLinux(42, _ => throw new DirectoryNotFoundException()).Should().BeTrue();
        FakePsql.HasExitedOnLinux(42, _ => throw new IOException("ESRCH", 3)).Should().BeTrue();
    }

    [Test]
    public void It_preserves_unrelated_stat_read_failures()
    {
        IOException failure = new("EIO", 5);
        Action check = () => FakePsql.HasExitedOnLinux(42, _ => throw failure);
        check.Should().Throw<IOException>().Which.Should().BeSameAs(failure);
    }

    [Test]
    public async Task It_accepts_a_child_that_exited_but_has_not_been_reaped_at_the_bound()
    {
        using var holder = Process.Start(
            new ProcessStartInfo("/bin/bash")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                ArgumentList =
                {
                    "-c",
                    """
                    # Job control makes wait report when the child's parent stops.
                    set -m
                    (
                        sleep 300 &
                        child=$!
                        printf '%s\n' "$child"
                        kill -STOP "$BASHPID"
                        kill "$child" 2>/dev/null
                        wait "$child" 2>/dev/null
                        exit 0
                    ) &
                    wait "$!" 2>/dev/null
                    kill -l "$?"
                    read -r
                    fg %1 >/dev/null 2>&1
                    """,
                },
            }
        )!;
        try
        {
            int pid = int.Parse(
                (await holder.StandardOutput.ReadLineAsync().WaitAsync(_hangGuard))!,
                CultureInfo.InvariantCulture
            );
            (await holder.StandardOutput.ReadLineAsync().WaitAsync(_hangGuard)).Should().Be("STOP");
            using var child = Process.GetProcessById(pid);
            FakeTimeProvider clock = new();
            Task cleanup = FakePsql.WaitForExitAsync(pid, clock);
            child.Kill();
            SpinWait
                .SpinUntil(
                    () =>
                        File.ReadAllText($"/proc/{pid}/status")
                            .Contains("State:\tZ", StringComparison.Ordinal),
                    _hangGuard
                )
                .Should()
                .BeTrue();

            clock.Advance(_exitBound);
            await cleanup.WaitAsync(_hangGuard);
            (await File.ReadAllTextAsync($"/proc/{pid}/status")).Should().Contain("State:\tZ");
        }
        finally
        {
            // EOF resumes the stopped parent so it can reap its child.
            holder.StandardInput.Close();
            await holder.WaitForExitAsync().WaitAsync(_hangGuard);
            holder.ExitCode.Should().Be(0);
        }
    }

    [Test]
    public async Task It_kills_a_live_survivor_and_still_fails_cleanup_at_the_bound()
    {
        using var child = Process.Start(
            new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                ArgumentList = { "-c", "echo ready; read -r release" },
            }
        )!;
        try
        {
            (await child.StandardOutput.ReadLineAsync().WaitAsync(_hangGuard)).Should().Be("ready");
            FakeTimeProvider clock = new();
            Task cleanup = FakePsql.WaitForExitAsync(child.Id, clock);
            TimeSpan tick = TimeSpan.FromTicks(1);
            clock.Advance(_exitBound - tick);
            cleanup.IsCompleted.Should().BeFalse();
            child.HasExited.Should().BeFalse();

            clock.Advance(tick);
            Exception? failure = await Record.ExceptionAsync(() => cleanup).WaitAsync(_hangGuard);
            failure.Should().BeOfType<TimeoutException>();
            child.HasExited.Should().BeTrue();
            child.ExitCode.Should().Be(137, "cleanup should send SIGKILL");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(_hangGuard);
        }
    }
}
