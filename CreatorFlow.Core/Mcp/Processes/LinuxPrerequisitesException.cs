namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Reports missing or unusable Linux parent-death launch prerequisites.</summary>
internal sealed class LinuxPrerequisitesException : Exception
{
    internal LinuxPrerequisitesException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
