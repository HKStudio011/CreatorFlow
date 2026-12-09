using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Non-Windows process support is completed by the Linux launcher task.</summary>
internal static class DotNetOwnedProcess
{
    internal static IOwnedProcess Start(StdioClientTransportOptions options) =>
        throw new PlatformNotSupportedException(
            "Owned stdio processes are currently supported only on Windows. Non-Windows support requires its OS launcher.");
}
