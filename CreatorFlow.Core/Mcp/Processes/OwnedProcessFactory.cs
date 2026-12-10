using System.Diagnostics;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Selects the operating-system owned-process launcher.</summary>
internal static class OwnedProcessFactory
{
    internal static IOwnedProcess Create(StdioClientTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return OperatingSystem.IsWindows()
            ? WindowsOwnedProcess.Start(options)
            : CreateLinux(options);
    }

    internal static IOwnedProcess CreateLinux(
        StdioClientTransportOptions options,
        ILinuxPrerequisitesProbe? probe = null,
        Func<ProcessStartInfo, Process?>? startProcess = null) =>
        DotNetOwnedProcess.Start(options, probe, startProcess);
}
