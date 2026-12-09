using System.Diagnostics;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Mcp.Processes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.Mcp;

[Collection("Mcp process lifecycle")]
public class WindowsOwnedProcessTests
{
    [Fact]
    public async Task Start_RealStdioServer_ProcessIdAndEchoUseOwnedStreams()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var options = await CreateServerOptionsAsync(unresponsive: false, ct);
        using var process = OwnedProcessFactory.Create(options);

        Assert.True(process.Id > 0);
        Assert.True(process.StandardInput.CanWrite);
        Assert.True(process.StandardOutput.CanRead);
        Assert.True(process.StandardError.CanRead);
        Assert.False(process.HasExited);

        var client = await CreateClientAsync(process, ct);
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            var token = $"owned-{Guid.NewGuid():N}";
            var echo = await Assert.Single(tools, tool => tool.ProtocolTool.Name == "echo")
                .CallAsync(new Dictionary<string, object?> { ["text"] = token }, cancellationToken: ct);
            var processId = await Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id")
                .CallAsync(cancellationToken: ct);

            Assert.Equal(token, ReadSingleText(echo));
            Assert.Equal(process.Id.ToString(), ReadSingleText(processId));
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task KillTree_RealRootWithChild_TerminatesBothBeforeCleanup()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var options = await CreateServerOptionsAsync(unresponsive: true, ct);
        using var process = WindowsOwnedProcess.Start(options);
        var client = await CreateClientAsync(process, ct);
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            var rootId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id")
                .CallAsync(cancellationToken: ct));
            var childId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "context_value")
                .CallAsync(
                    new Dictionary<string, object?> { ["name"] = "CREATORFLOW_TEST_CHILD_PID" },
                    cancellationToken: ct));
            Assert.Equal(process.Id.ToString(), rootId);
            Assert.NotEqual(rootId, childId);
            Assert.True(int.TryParse(childId, out _));

            process.KillTree();

            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "The owned root did not exit after KillTree.");
            Assert.True(process.HasExited);
            await AssertProcessExitedAsync(rootId, ct);
            await AssertProcessExitedAsync(childId, ct);
        }
        finally
        {
            await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        }
    }

    private static async Task<StdioClientTransportOptions> CreateServerOptionsAsync(
        bool unresponsive,
        CancellationToken cancellationToken)
    {
        await using var fixture = new McpTransportFixture();
        var definition = await fixture.StartAsync(
            "stdio",
            enabled: true,
            cancellationToken,
            unresponsiveStdio: unresponsive);
        return SdkMcpClientSessionFactory.CreateStdioOptions(definition);
    }

    private static Task<McpClient> CreateClientAsync(IOwnedProcess process, CancellationToken cancellationToken) =>
        McpClient.CreateAsync(
            new StreamClientTransport(process.StandardInput, process.StandardOutput),
            cancellationToken: cancellationToken);

    private static string ReadSingleText(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static async Task AssertProcessExitedAsync(string processId, CancellationToken cancellationToken)
    {
        var pid = int.Parse(processId, System.Globalization.CultureInfo.InvariantCulture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return;
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(50, timeout.Token);
        }
    }
}
