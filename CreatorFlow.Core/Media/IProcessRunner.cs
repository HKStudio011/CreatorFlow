using System.Diagnostics;

namespace CreatorFlow.Core.Media;

/// <summary>Runs an external process without invoking a command shell.</summary>
public interface IProcessRunner
{
    /// <summary>Runs a process to completion and captures its exit code and output streams.</summary>
    Task<ProcessResult> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken = default);
}
