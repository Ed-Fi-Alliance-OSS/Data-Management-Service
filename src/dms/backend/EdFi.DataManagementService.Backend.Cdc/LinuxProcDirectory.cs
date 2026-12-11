// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Runtime.InteropServices;

namespace EdFi.DataManagementService.Backend.Cdc;

internal sealed class LinuxProcDirectory : SafeHandle
{
    private LinuxProcDirectory()
        : base(IntPtr.Zero, ownsHandle: true) { }

    public override bool IsInvalid => handle == IntPtr.Zero;

    // Lookups through this link stay relative to the open directory even after PID reuse.
    // Capture owns the root handle, and TerminateAsync owns every descendant until its observer drains.
    internal string DescriptorPath => $"/proc/self/fd/{DirFd(this)}";
    internal string StatPath => Path.Combine(DescriptorPath, "stat");

    internal static LinuxProcDirectory? Open(string path)
    {
        // Linux opendir selects O_RDONLY | O_DIRECTORY | O_CLOEXEC for the host architecture.
        var directory = OpenDirectory(path);
        int error = Marshal.GetLastPInvokeError();
        if (!directory.IsInvalid)
        {
            return directory;
        }
        directory.Dispose();
        if (error == 2) // ENOENT
        {
            return null;
        }
        throw new IOException(
            $"Could not open the worker proc directory: {Marshal.GetPInvokeErrorMessage(error)}",
            error
        );
    }

    protected override bool ReleaseHandle() => CloseDirectory(handle) == 0;

#pragma warning disable SYSLIB1054 // Small Linux-only calls without enabling unsafe compilation.
    [DllImport("libc", EntryPoint = "opendir", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern LinuxProcDirectory OpenDirectory(string path);

    [DllImport("libc", EntryPoint = "dirfd")]
    private static extern int DirFd(LinuxProcDirectory directory);

    [DllImport("libc", EntryPoint = "closedir")]
    private static extern int CloseDirectory(IntPtr directory);
#pragma warning restore SYSLIB1054
}
