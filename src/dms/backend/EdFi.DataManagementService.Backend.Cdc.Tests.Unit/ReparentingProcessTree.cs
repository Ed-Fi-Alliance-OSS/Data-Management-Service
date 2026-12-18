// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using FluentAssertions;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Unit;

internal sealed class ReparentingProcessTree : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cdc-reparent-");

    // Only the read ends cross exec. Closing the test's writers releases even a partially started tree.
    private readonly AnonymousPipeServerStream _releaseParent = new(
        PipeDirection.Out,
        HandleInheritability.Inheritable
    );
    private readonly AnonymousPipeServerStream _shutdown = new(
        PipeDirection.Out,
        HandleInheritability.Inheritable
    );
    private FileStream? _grandchildStat;
    private int _intermediateId;
    public int RootId { get; private set; }
    public int GrandchildId { get; private set; }
    public bool GrandchildIsAlive =>
        _grandchildStat is not null && ReadLiveParent(_grandchildStat) is not null;

    // A real deadline bounds Linux process and pipe I/O. Expiry must fail the test.
    public static CancellationTokenSource CreateHangGuard(TimeSpan timeout) =>
#pragma warning disable EDFI1001
        new(timeout, TimeProvider.System);
#pragma warning restore EDFI1001

    public ProcessStartInfo CreateDockerStartInfo()
    {
        string executable = Path.Combine(_directory.FullName, "docker");
        File.WriteAllText(
            executable,
            """
            #!/bin/bash
            (
                ( IFS= read -r -u "$3" ) &
                grandchild=$!
                printf '%s %s %s\n' "$$" "$BASHPID" "$grandchild" > "$1/ids"
                : > "$1/ready"
                # EOF before the test releases us means setup failed. Reap our own child.
                if ! IFS= read -r -u "$2"; then wait "$grandchild"; fi
            ) &
            wait "$!"
            : > "$1/reaped"
            IFS= read -r -u "$2"
            """
        );
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        return new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            ArgumentList =
            {
                _directory.FullName,
                _releaseParent.GetClientHandleAsString(),
                _shutdown.GetClientHandleAsString(),
            },
        };
    }

    public void BindGrandchild(CancellationToken token)
    {
        WaitForMarker("ready", token);
        string[] ids = File.ReadAllText(Path.Combine(_directory.FullName, "ids")).Trim().Split(' ');
        RootId = int.Parse(ids[0], CultureInfo.InvariantCulture);
        _intermediateId = int.Parse(ids[1], CultureInfo.InvariantCulture);
        GrandchildId = int.Parse(ids[2], CultureInfo.InvariantCulture);
        using var intermediate = OpenStat(_intermediateId);
        ReadLiveParent(intermediate).Should().Be(RootId);
        _grandchildStat = OpenStat(GrandchildId);
        ReadLiveParent(_grandchildStat).Should().Be(_intermediateId);
    }

    public void ReparentGrandchild(CancellationToken token)
    {
        _releaseParent.WriteByte((byte)'\n');
        WaitForMarker("reaped", token);
        int? newParent = ReadLiveParent(_grandchildStat!);
        newParent.Should().NotBeNull("the original grandchild must still be alive after reparenting");
        newParent.Should().NotBe(_intermediateId).And.NotBe(RootId);
    }

    private void WaitForMarker(string name, CancellationToken token)
    {
        string marker = Path.Combine(_directory.FullName, name);
        while (!File.Exists(marker))
        {
            if (token.WaitHandle.WaitOne(10))
            {
                throw new TimeoutException(
                    $"The process fixture did not publish '{name}' before its deadline."
                );
            }
        }
    }

    public async Task ShutDownAsync(CancellationToken token)
    {
        await _shutdown.DisposeAsync();
        await _releaseParent.DisposeAsync();
        while (GrandchildIsAlive)
        {
            // A reparented process cannot be reaped by this test. Poll its original proc
            // descriptor until the kernel confirms exit, even if the PID has been reused.
#pragma warning disable EDFI1001
            await Task.Delay(10, token);
#pragma warning restore EDFI1001
        }
    }

    // Re-read the same open proc file so PID reuse cannot change which process the test observes.
    private static FileStream OpenStat(int pid) =>
        new($"/proc/{pid}/stat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);

    private static int? ReadLiveParent(FileStream stat)
    {
        try
        {
            stat.Position = 0;
            using var reader = new StreamReader(stat, leaveOpen: true);
            string record = reader.ReadToEnd();
            string[] fields = record[(record.LastIndexOf(')') + 2)..].Split(' ', 3);
            return fields[0] is "Z" or "X" or "x" ? null : int.Parse(fields[1], CultureInfo.InvariantCulture);
        }
        catch (IOException exception) when (exception.HResult == 3)
        {
            return null; // ESRCH after the process was reaped.
        }
    }

    public void Dispose()
    {
        _releaseParent.Dispose();
        _shutdown.Dispose();
        _grandchildStat?.Dispose();
        _directory.Delete(recursive: true);
    }
}
