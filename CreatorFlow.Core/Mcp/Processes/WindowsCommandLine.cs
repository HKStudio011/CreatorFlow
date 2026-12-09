using System.Text;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp.Processes;

/// <summary>Builds a direct Windows command line using Microsoft C-runtime argument rules.</summary>
internal static class WindowsCommandLine
{
    internal static (string ApplicationName, string CommandLine) BuildApplicationCommand(
        StdioClientTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);

        var commandLine = new StringBuilder(QuoteArgument(options.Command));
        foreach (var argument in options.Arguments ?? [])
        {
            ArgumentNullException.ThrowIfNull(argument);
            commandLine.Append(' ').Append(QuoteArgument(argument));
        }

        return (options.Command, commandLine.ToString());
    }

    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
            return argument;

        var quoted = new StringBuilder(argument.Length + 2);
        quoted.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                quoted.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                quoted.Append('\\', backslashes).Append(character);
            }

            backslashes = 0;
        }

        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }
}
