using System.Diagnostics;
using System.Text;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.Mcp;

[Collection("Mcp process lifecycle")]
public class McpConnectionContractTests
{
    private static readonly string[] ExpectedTools =
        ["context_value", "disconnect", "echo", "fail", "large_text", "process_id", "wait"];

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task SdkSession_InitializeListCallAndDispose_Works(string transport)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = new McpTransportFixture();
        IMcpClientSession? session = null;
        string? serverProcessId = null;
        try
        {
            var definition = await fixture.StartAsync(transport, enabled: true, ct);
            session = await new SdkMcpClientSessionFactory().ConnectAsync(definition, ct);
            var tools = await session.ListToolsAsync(ct);

            Assert.Equal(ExpectedTools, tools.Select(tool => tool.ProtocolTool.Name).Order(StringComparer.Ordinal));
            var token = $"contract-{Guid.NewGuid():N}";
            var echo = Assert.Single(tools, tool => tool.ProtocolTool.Name == "echo");
            var echoResult = await echo.CallAsync(
                new Dictionary<string, object?> { ["text"] = token }, cancellationToken: ct);
            Assert.Equal(token, ReadSingleText(echoResult));

            var processId = Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id");
            serverProcessId = ReadSingleText(await processId.CallAsync(cancellationToken: ct));
            Assert.True(int.TryParse(serverProcessId, out _));
        }
        finally
        {
            if (session is not null) await session.DisposeAsync();
            await fixture.DisposeAsync();
        }

        if (transport == "stdio") await AssertProcessExitedAsync(serverProcessId!, ct);
    }

    [Fact]
    public async Task StdioDispose_UnresponsiveServer_KillsTreeWithinSharedDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = new McpTransportFixture();
        string? serverProcessId = null;
        string? childProcessId = null;
        try
        {
            var definition = await fixture.StartAsync("stdio", enabled: true, ct, unresponsiveStdio: true);
            await using var transport = new DirectStdioClientTransport(
                SdkMcpClientSessionFactory.CreateStdioOptions(definition));
            var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            await using var session = new SdkMcpClientSession(new DelayedDisposeMcpClient(client), transport);
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            serverProcessId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "process_id")
                .CallAsync(cancellationToken: ct));
            childProcessId = ReadSingleText(await Assert.Single(tools, tool => tool.ProtocolTool.Name == "context_value")
                .CallAsync(new Dictionary<string, object?> { ["name"] = "CREATORFLOW_TEST_CHILD_PID" }, cancellationToken: ct));
            Assert.NotEqual(serverProcessId, childProcessId);

            // The 10s deadline has 2s for CI scheduling; a separate 20s watchdog prevents a hung test.
            var stopwatch = Stopwatch.StartNew();
            var disposal = session.DisposeAsync().AsTask();
            var watchdog = Task.Delay(TimeSpan.FromSeconds(20), ct);
            var completed = await Task.WhenAny(disposal, watchdog);
            Assert.True(completed == disposal, "Stdio disposal exceeded the 20s outer watchdog.");
            await disposal;
            stopwatch.Stop();
            Assert.True(
                stopwatch.Elapsed <= TimeSpan.FromSeconds(12),
                $"Stdio disposal took {stopwatch.Elapsed.TotalSeconds:F2}s; the shared budget is 10s plus 2s scheduling tolerance.");
            await AssertProcessExitedAsync(serverProcessId, ct);
            await AssertProcessExitedAsync(childProcessId, ct);
        }
        finally
        {
            await CleanupProcessTreeAsync(serverProcessId);
            await CleanupProcessTreeAsync(childProcessId);
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public async Task Manager_TestAndDiscover_EnforceEnabledWithoutExposingTestTools(string transport)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = new McpTransportFixture();
        McpConnectionManager? manager = null;
        try
        {
            var definition = await fixture.StartAsync(transport, enabled: false, ct);
            var store = new McpConfigurationStore(new AppSettings());
            store.Save(definition);
            manager = new McpConnectionManager(store);

            var testResult = await manager.TestConnectionAsync("contract", ct);
            Assert.Null(testResult.Error);
            Assert.Empty(testResult.Tools);

            var disabledResult = await manager.DiscoverAsync("contract", ct);
            Assert.NotNull(disabledResult.Error);
            Assert.Contains("disabled", disabledResult.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(disabledResult.Tools);

            store.SetEnabled("contract", true);
            var discovered = await manager.DiscoverAsync("contract", ct);
            Assert.Null(discovered.Error);
            Assert.Equal("contract", discovered.ServerId);
            Assert.Equal(ExpectedTools, discovered.Tools.Select(tool => tool.OriginalName));
            Assert.All(discovered.Tools, tool => Assert.Equal("contract", tool.ServerId));
            Assert.All(discovered.Tools, tool => Assert.Equal(
                $"mcp__contract__{tool.OriginalName}", tool.ExposedId));
            Assert.True(Assert.Single(discovered.Tools, tool => tool.OriginalName == "echo").Enabled);
            Assert.All(discovered.Tools.Where(tool => tool.OriginalName != "echo"), tool => Assert.False(tool.Enabled));
        }
        finally
        {
            if (manager is not null) await manager.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("duplicate", "duplicate")]
    [InlineData("invalid", "invalid")]
    [InlineData("too_many", "128")]
    public async Task Manager_InvalidDiscovery_FailsClosed(string failureMode, string expectedError)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = new McpTransportFixture();
        IMcpClientSession? realSession = null;
        McpConnectionManager? manager = null;
        try
        {
            var definition = await fixture.StartAsync("stdio", enabled: true, ct);
            realSession = await new SdkMcpClientSessionFactory().ConnectAsync(definition, ct);
            var tools = await realSession.ListToolsAsync(ct);
            IReadOnlyList<McpClientTool> invalidTools = failureMode switch
            {
                "duplicate" => [tools[0], tools[0]],
                "invalid" => InvalidName(tools[0]),
                "too_many" => Enumerable.Repeat(tools[0], 129).ToArray(),
                _ => throw new ArgumentOutOfRangeException(nameof(failureMode)),
            };
            var store = new McpConfigurationStore(new AppSettings());
            store.Save(definition);
            manager = new McpConnectionManager(store, new FixedSessionFactory(invalidTools));

            var result = await manager.DiscoverAsync("contract", ct);

            Assert.NotNull(result.Error);
            Assert.Contains(expectedError, result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(result.Tools);
        }
        finally
        {
            if (manager is not null) await manager.DisposeAsync();
            if (realSession is not null) await realSession.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Manager_ConnectsOnlyOncePerServer()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new McpConfigurationStore(new AppSettings());
        store.Save(new McpServerDefinition
        {
            Id = "cached",
            Name = "Cached",
            Enabled = true,
            Transport = McpTransportType.StreamableHttp,
            Url = "https://example.com/mcp",
        });
        var factory = new CountingSessionFactory();
        await using var manager = new McpConnectionManager(store, factory);

        Assert.Null((await manager.DiscoverAsync("cached", ct)).Error);
        Assert.Null((await manager.DiscoverAsync("cached", ct)).Error);
        Assert.Null((await manager.TestConnectionAsync("cached", ct)).Error);

        Assert.Equal(1, factory.ConnectCount);
        Assert.Equal(0, factory.Session.DisposeCount);
    }

    [Fact]
    public void DirectStdioProcessStartInfo_NeverUsesShellOrEscapesArguments()
    {
        var definition = new McpServerDefinition
        {
            Id = "options",
            Name = "Options",
            Transport = McpTransportType.Stdio,
            Command = @"C:\Tools\server.exe",
            Arguments = ["server.dll", "argument with spaces", "&|<>^;"],
            Environment = new Dictionary<string, string> { ["CREATORFLOW_CONTRACT"] = "configured-value" },
        };
        Environment.SetEnvironmentVariable("CREATORFLOW_PARENT_ONLY_SECRET", "must-not-leak");
        try
        {
            var options = SdkMcpClientSessionFactory.CreateStdioOptions(definition);
            var startInfo = DirectStdioClientTransport.CreateStartInfo(options);

            Assert.Equal(@"C:\Tools\server.exe", startInfo.FileName);
            Assert.False(startInfo.UseShellExecute);
            Assert.True(startInfo.CreateNoWindow);
            Assert.Equal(string.Empty, startInfo.Arguments);
            Assert.Equal(definition.Arguments, startInfo.ArgumentList);
            Assert.DoesNotContain("cmd.exe", startInfo.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/c", startInfo.ArgumentList);
            Assert.True(startInfo.RedirectStandardInput);
            Assert.True(startInfo.RedirectStandardOutput);
            Assert.True(startInfo.RedirectStandardError);
            AssertUtf8WithoutBom(startInfo.StandardInputEncoding);
            AssertUtf8WithoutBom(startInfo.StandardOutputEncoding);
            AssertUtf8WithoutBom(startInfo.StandardErrorEncoding);
            Assert.Equal("configured-value", startInfo.Environment["CREATORFLOW_CONTRACT"]);
            Assert.DoesNotContain("CREATORFLOW_PARENT_ONLY_SECRET", startInfo.Environment.Keys);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CREATORFLOW_PARENT_ONLY_SECRET", null);
        }
    }

    [Fact]
    public void StdioOptions_DirectArgumentsCuratedEnvironmentAndOverlay_AreBounded()
    {
        var definition = new McpServerDefinition
        {
            Id = "options",
            Name = "Options",
            Transport = McpTransportType.Stdio,
            Command = "dotnet",
            Arguments = ["server.dll", "argument with spaces"],
            Environment = new Dictionary<string, string>
            {
                ["PATH"] = "configured-path",
                ["CREATORFLOW_CONTRACT"] = "configured-value",
            },
        };
        Environment.SetEnvironmentVariable("CREATORFLOW_PARENT_ONLY_SECRET", "must-not-leak");
        try
        {
            var options = SdkMcpClientSessionFactory.CreateStdioOptions(definition);

            Assert.Equal("dotnet", options.Command);
            Assert.Equal(["server.dll", "argument with spaces"], options.Arguments);
            Assert.False(options.InheritEnvironmentVariables);
            Assert.Equal(TimeSpan.FromSeconds(10), options.ShutdownTimeout);
            Assert.Equal("configured-path", options.EnvironmentVariables?["PATH"]);
            Assert.Equal("configured-value", options.EnvironmentVariables?["CREATORFLOW_CONTRACT"]);
            Assert.DoesNotContain("CREATORFLOW_PARENT_ONLY_SECRET", options.EnvironmentVariables?.Keys ?? []);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CREATORFLOW_PARENT_ONLY_SECRET", null);
        }
    }

    [Fact]
    public void HttpOptions_ExplicitStreamableHttpAndHeaders_ArePreserved()
    {
        var options = SdkMcpClientSessionFactory.CreateHttpOptions(new McpServerDefinition
        {
            Id = "options",
            Name = "Options",
            Transport = McpTransportType.StreamableHttp,
            Url = "https://example.com/mcp",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer dummy" },
        });

        Assert.Equal(HttpTransportMode.StreamableHttp, options.TransportMode);
        Assert.Equal(new Uri("https://example.com/mcp"), options.Endpoint);
        Assert.Equal("Bearer dummy", options.AdditionalHeaders?["Authorization"]);
    }

    [Theory]
    [InlineData("http://example.com/mcp", false)]
    [InlineData("https://example.com/mcp", true)]
    [InlineData("http://localhost/mcp", true)]
    [InlineData("http://127.0.0.1/mcp", true)]
    [InlineData("http://[::1]/mcp", true)]
    public void HttpOptions_RemotePlainHttpIsRejected(string url, bool accepted)
    {
        var definition = new McpServerDefinition
        {
            Id = "options",
            Name = "Options",
            Transport = McpTransportType.StreamableHttp,
            Url = url,
        };

        if (accepted)
        {
            Assert.Equal(new Uri(url), SdkMcpClientSessionFactory.CreateHttpOptions(definition).Endpoint);
            return;
        }

        Assert.Throws<ArgumentException>(() => SdkMcpClientSessionFactory.CreateHttpOptions(definition));
    }

    [Fact]
    public async Task SdkSession_SseOnlyEndpoint_IsRejectedWithoutFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var endpoint = new SseOnlyEndpoint();
        var definition = new McpServerDefinition
        {
            Id = "legacy",
            Name = "Legacy",
            Enabled = true,
            Transport = McpTransportType.StreamableHttp,
            Url = endpoint.Url,
            ConnectTimeoutSeconds = 5,
        };

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new SdkMcpClientSessionFactory().ConnectAsync(definition, ct));

        Assert.Equal("POST /sse HTTP/1.1", await endpoint.RequestLineAsync(ct));
    }

    private static void AssertUtf8WithoutBom(Encoding? encoding)
    {
        Assert.NotNull(encoding);
        Assert.Equal(Encoding.UTF8.CodePage, encoding.CodePage);
        Assert.Empty(encoding.GetPreamble());
    }

    private static string ReadSingleText(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static async Task CleanupProcessTreeAsync(string? processId)
    {
        if (!int.TryParse(processId, out var pid)) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Best-effort backstop after the assertion path; never leave a fixture running.
        }
    }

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

    private static IReadOnlyList<McpClientTool> InvalidName(McpClientTool tool)
    {
        tool.ProtocolTool.Name = "invalid name";
        return [tool];
    }

#pragma warning disable MCPEXP001, MCPEXP002
    private sealed class DelayedDisposeMcpClient(McpClient inner) : McpClient
    {
        public override ServerCapabilities ServerCapabilities => inner.ServerCapabilities;
        public override Implementation? ServerInfo => inner.ServerInfo;
        public override string? ServerInstructions => inner.ServerInstructions;
        public override string? SessionId => inner.SessionId;
        public override string? NegotiatedProtocolVersion => inner.NegotiatedProtocolVersion;
        public override Task<ClientCompletionDetails> Completion => inner.Completion;

        public override ValueTask<IDictionary<string, InputResponse>> ResolveInputRequestsAsync(
            IDictionary<string, InputRequest> inputRequests, CancellationToken cancellationToken) =>
            inner.ResolveInputRequestsAsync(inputRequests, cancellationToken);

        public override Task<JsonRpcResponse> SendRequestAsync(
            JsonRpcRequest request, CancellationToken cancellationToken = default) =>
            inner.SendRequestAsync(request, cancellationToken);

        public override Task SendMessageAsync(
            JsonRpcMessage message, CancellationToken cancellationToken = default) =>
            inner.SendMessageAsync(message, cancellationToken);

        public override IAsyncDisposable RegisterNotificationHandler(
            string method, Func<JsonRpcNotification, CancellationToken, ValueTask> handler) =>
            inner.RegisterNotificationHandler(method, handler);

        public override async ValueTask DisposeAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await inner.DisposeAsync();
        }
    }
#pragma warning restore MCPEXP001, MCPEXP002

    private sealed class FixedSessionFactory(IReadOnlyList<McpClientTool> tools) : IMcpClientSessionFactory
    {
        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server, CancellationToken cancellationToken) =>
            Task.FromResult<IMcpClientSession>(new FixedSession(tools));
    }

    private sealed class FixedSession(IReadOnlyList<McpClientTool> tools) : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(tools);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingSessionFactory : IMcpClientSessionFactory
    {
        public int ConnectCount { get; private set; }
        public EmptySession Session { get; } = new();

        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server, CancellationToken cancellationToken)
        {
            ConnectCount++;
            return Task.FromResult<IMcpClientSession>(Session);
        }
    }

    private sealed class EmptySession : IMcpClientSession
    {
        public int DisposeCount { get; private set; }

        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<McpClientTool>>([]);

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
