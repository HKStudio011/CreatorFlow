namespace CreatorFlow.Core.Media;

/// <summary>The completed result of an external process.</summary>
public sealed record ProcessResult
{
    /// <summary>Operating-system exit code returned by the process.</summary>
    public int ExitCode { get; init; }

    /// <summary>Complete text captured from standard output.</summary>
    public string StandardOutput { get; init; } = "";

    /// <summary>Complete text captured from standard error.</summary>
    public string StandardError { get; init; } = "";
}
