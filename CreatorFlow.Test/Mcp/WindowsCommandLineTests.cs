using CreatorFlow.Core.Mcp.Processes;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test.Mcp;

public class WindowsCommandLineTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("argument with spaces", "\"argument with spaces\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hello\"", "\"say \\\"hello\\\"\"")]
    [InlineData("C:\\folder with space\\", "\"C:\\folder with space\\\\\"")]
    [InlineData("a\\ b", "\"a\\ b\"")]
    [InlineData("&^><|", "&^><|")]
    [InlineData("a\tb", "\"a\tb\"")]
    public void BuildApplicationCommand_UsesMicrosoftCRuntimeArgumentQuoting(
        string argument,
        string expectedArgument)
    {
        var options = new StdioClientTransportOptions
        {
            Command = @"C:\Tools\server.exe",
            Arguments = [argument],
        };

        var command = WindowsCommandLine.BuildApplicationCommand(options);

        Assert.Equal(@"C:\Tools\server.exe", command.ApplicationName);
        Assert.Equal($@"C:\Tools\server.exe {expectedArgument}", command.CommandLine);
    }

    [Fact]
    public void BuildApplicationCommand_QuotesApplicationNameWithoutShellEscaping()
    {
        var options = new StdioClientTransportOptions
        {
            Command = @"C:\Program Files\CreatorFlow\test server.exe",
            Arguments = ["value with spaces", "&^><|"],
        };

        var command = WindowsCommandLine.BuildApplicationCommand(options);

        Assert.Equal(options.Command, command.ApplicationName);
        Assert.Equal(
            @"""C:\Program Files\CreatorFlow\test server.exe"" ""value with spaces"" &^><|",
            command.CommandLine);
        Assert.DoesNotContain("cmd.exe", command.CommandLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/c", command.CommandLine, StringComparison.OrdinalIgnoreCase);
    }
}
