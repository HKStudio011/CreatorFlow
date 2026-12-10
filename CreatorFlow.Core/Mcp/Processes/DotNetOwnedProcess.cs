using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Owns a Linux process launched through setsid and its standard I/O streams.</summary>
internal sealed class DotNetOwnedProcess : IOwnedProcess
{
    private const int SIGKILL = 9;
    private const int ESRCH = 3;
    private readonly object _sync = new();
    private readonly Process _process;
    private bool _disposed;

    internal DotNetOwnedProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        _process = process;
        Id = process.Id;
    }

    public int Id { get; }

    public Stream StandardInput => _process.StandardInput.BaseStream;

    public Stream StandardOutput => _process.StandardOutput.BaseStream;

    public Stream StandardError => _process.StandardError.BaseStream;

    public bool HasExited
    {
        get
        {
            lock (_sync)
                return _disposed || _process.HasExited;
        }
    }

    internal static IOwnedProcess Start(
        StdioClientTransportOptions options,
        ILinuxPrerequisitesProbe? probe = null,
        Func<ProcessStartInfo, Process?>? startProcess = null) =>
        LinuxProcessLauncher.Start(options, probe, startProcess);

    public bool WaitForExit(TimeSpan timeout)
    {
        lock (_sync)
        {
            if (_disposed) return true;
            if (timeout != Timeout.InfiniteTimeSpan && timeout < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            var milliseconds = timeout == Timeout.InfiniteTimeSpan
                ? Timeout.Infinite
                : (int)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue - 1d);
            return _process.WaitForExit(milliseconds);
        }
    }

    public void KillTree()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            KillProcessGroup();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try
            {
                if (!_process.HasExited)
                {
                    KillProcessGroup();
                    if (!WaitForExit(Timeout.InfiniteTimeSpan))
                        throw new IOException("The owned Linux process did not exit after its process group was killed.");
                }
            }
            finally
            {
                _process.Dispose();
                _disposed = true;
            }
        }
    }

    private void KillProcessGroup()
    {
        if (kill(-Id, SIGKILL) == 0) return;
        var error = Marshal.GetLastWin32Error();
        if (error == ESRCH && _process.HasExited) return;
        throw new Win32Exception(error, "Could not kill the owned Linux process group.");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}
