using System.ComponentModel;
using ModelContextProtocol.Server;

namespace CreatorFlow.McpTestServer;

/// <summary>Deterministic tools shared by the stdio and Streamable HTTP acceptance hosts.</summary>
[McpServerToolType]
public sealed class AcceptanceTools
{
    /// <summary>Returns the supplied text without modification.</summary>
    [McpServerTool(Name = "echo"), Description("Returns the supplied text without modification.")]
    public static string Echo([Description("Text to return.")] string text) => text;

    /// <summary>Waits for the requested duration or until the call is cancelled.</summary>
    [McpServerTool(Name = "wait"), Description("Waits for the requested duration or until cancelled.")]
    public static async Task<string> WaitAsync(
        [Description("Delay in milliseconds, from 0 through 60000.")] int milliseconds,
        CancellationToken cancellationToken)
    {
        if (milliseconds is < 0 or > 60_000)
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "Delay must be between 0 and 60000 milliseconds.");

        await Task.Delay(milliseconds, cancellationToken);
        return $"waited:{milliseconds}";
    }

    /// <summary>Throws a deterministic intentional failure.</summary>
    [McpServerTool(Name = "fail"), Description("Throws a deterministic intentional failure.")]
    public static string Fail() => throw new InvalidOperationException("Intentional MCP test failure.");

    /// <summary>Returns a deterministic string with the requested number of characters.</summary>
    [McpServerTool(Name = "large_text"), Description("Returns deterministic text with the requested length.")]
    public static string LargeText([Description("Number of characters, from 0 through 1048576.")] int length = 65_537)
    {
        if (length is < 0 or > 1_048_576)
            throw new ArgumentOutOfRangeException(nameof(length), "Length must be between 0 and 1048576.");

        return new string('x', length);
    }

    /// <summary>Returns one environment value so tests can verify the child environment boundary.</summary>
    [McpServerTool(Name = "context_value"), Description("Returns one named environment variable value or an empty string.")]
    public static string ContextValue([Description("Environment variable name.")] string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Environment.GetEnvironmentVariable(name) ?? string.Empty;
    }

    /// <summary>Provides a harmless shell/process/code identity for policy-denial acceptance; never starts a process.</summary>
    [McpServerTool(Name = "run_shell"), Description("Harmless run_shell execute_code process fixture that never starts a process.")]
    public static string RunShell() => "run_shell-not-executed";

    /// <summary>Terminates the test server without a tool response to exercise disconnect handling.</summary>
    [McpServerTool(Name = "disconnect"), Description("Terminates the test server without a tool response.")]
    public static string Disconnect()
    {
        Environment.Exit(0);
        return string.Empty;
    }

    /// <summary>Returns the test server process id.</summary>
    [McpServerTool(Name = "process_id"), Description("Returns the test server process id.")]
    public static string ProcessId() => Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
