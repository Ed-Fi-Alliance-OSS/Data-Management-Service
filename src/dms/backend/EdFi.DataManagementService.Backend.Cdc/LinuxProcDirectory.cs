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
        if (error is 2 or 3) // ENOENT or ESRCH
        {
            return null;
        }
        throw new IOException(
            $"Could not open the worker proc directory: {Marshal.GetPInvokeErrorMessage(error)}",
            error
        );
    }

    internal LinuxSignalResult SendSignal(int signal)
    {
        // DMS publishes linux/amd64 and linux/arm64. Both Linux syscall tables assign
        // pidfd_send_signal number 424. Never issue that number on an unverified ABI.
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            return LinuxSignalResult.NotImplemented;
        }

        // The retained proc directory identifies the original process even after its PID is
        // reused. glibc and musl expose syscall even without a named pidfd_send_signal wrapper.
        // Supply all six native-long argument slots read by musl's variadic syscall function.
        nint result = Syscall(424, DirFd(this), signal, 0, 0, 0, 0);
        int error = Marshal.GetLastPInvokeError();
        GC.KeepAlive(this);
        return result == 0 ? LinuxSignalResult.Success : (LinuxSignalResult)error;
    }

    internal static LinuxSignalResult ProbePid(int pid)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        int result = Kill(pid, 0);
        int error = Marshal.GetLastPInvokeError();
        return result == 0 ? LinuxSignalResult.Success : (LinuxSignalResult)error;
    }

    protected override bool ReleaseHandle() => CloseDirectory(handle) == 0;

#pragma warning disable SYSLIB1054 // Small Linux-only calls without enabling unsafe compilation.
    [DllImport("libc", EntryPoint = "opendir", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern LinuxProcDirectory OpenDirectory(string path);

    [DllImport("libc", EntryPoint = "dirfd")]
    private static extern int DirFd(LinuxProcDirectory directory);

    [DllImport("libc", EntryPoint = "closedir")]
    private static extern int CloseDirectory(IntPtr directory);

    [DllImport(
        "libc",
        EntryPoint = "syscall",
        CallingConvention = CallingConvention.Cdecl,
        SetLastError = true
    )]
    private static extern nint Syscall(
        nint number,
        nint fd,
        nint signal,
        nint info,
        nint flags,
        nint unused5,
        nint unused6
    );

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
#pragma warning restore SYSLIB1054
}

internal enum LinuxSignalResult
{
    Success = 0,
    PermissionDenied = 1, // EPERM
    NoSuchProcess = 3, // ESRCH
    NotImplemented = 38, // ENOSYS
}

internal sealed record LinuxProcessSignals(
    Func<LinuxProcDirectory, int, LinuxSignalResult> Send,
    Func<int, LinuxSignalResult> ProbePid
)
{
    internal static LinuxProcessSignals Native { get; } =
        new((directory, signal) => directory.SendSignal(signal), LinuxProcDirectory.ProbePid);
}
