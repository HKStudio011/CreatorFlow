using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Owns a kill-on-close Windows Job handle.</summary>
internal sealed class WindowsJobObject : IDisposable
{
    private SafeKernelHandle? _handle;

    private WindowsJobObject(SafeKernelHandle handle) => _handle = handle;

    internal SafeKernelHandle Handle => _handle ?? throw new ObjectDisposedException(nameof(WindowsJobObject));

    internal static WindowsJobObject Create()
    {
        var rawHandle = WindowsProcessNative.CreateJobObjectW(IntPtr.Zero, null);
        if (rawHandle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the owned-process Job object.");

        var handle = new SafeKernelHandle(rawHandle);
        try
        {
            var limits = new WindowsProcessNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new WindowsProcessNative.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = WindowsProcessNative.KILL_ON_JOB_CLOSE,
                },
            };
            if (!WindowsProcessNative.SetInformationJobObject(
                    handle,
                    WindowsProcessNative.JobObjectExtendedLimitInformation,
                    ref limits,
                    (uint)Marshal.SizeOf<WindowsProcessNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Could not enable kill-on-close for the owned-process Job object.");
            }

            return new WindowsJobObject(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal void Terminate()
    {
        if (!WindowsProcessNative.TerminateJobObject(Handle, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not terminate the owned-process Job object.");
    }

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
