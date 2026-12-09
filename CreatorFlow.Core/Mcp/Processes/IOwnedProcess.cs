namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Owns a directly launched process and its standard I/O streams.</summary>
internal interface IOwnedProcess : IDisposable
{
    int Id { get; }

    Stream StandardInput { get; }

    Stream StandardOutput { get; }

    Stream StandardError { get; }

    bool HasExited { get; }

    bool WaitForExit(TimeSpan timeout);

    void KillTree();
}
