using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RaGUI.Core.Native;

/// <summary>
/// A Windows job object with KILL_ON_JOB_CLOSE: every robocopy process RaGUI starts is put in it, so no robocopy
/// can outlive RaGUI (even if RaGUI crashes).
/// </summary>
public sealed class JobObject : IDisposable
{
    private readonly SafeFileHandle _handle;

    public JobObject()
    {
        _handle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (_handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!NativeMethods.SetInformationJobObject(_handle, NativeMethods.JobObjectExtendedLimitInformation, ref info,
                Marshal.SizeOf(typeof(NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>One job for the whole app; lives until the process exits.</summary>
    public static JobObject Shared { get; } = new();

    public bool Assign(IntPtr processHandle) => NativeMethods.AssignProcessToJobObject(_handle, processHandle);

    public void Dispose() => _handle.Dispose();
}
