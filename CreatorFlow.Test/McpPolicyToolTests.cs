using System.Collections.Concurrent;
using System.Text.Json;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test;

public class McpPolicyToolTests
{
    internal const string DummySecret = "DUMMY-MCP-SECRET-7f3c9a";
    private const string ExposedId = "mcp__policy__echo";

    [Fact]
    public async Task InvokeAsync_AllowedCall_KeepsProtocolIdentityAndAuditsDone()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient();
            var store = new McpCallAuditStore(files);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));
            var ct = TestContext.Current.CancellationToken;

            Assert.Equal(ExposedId, tool.Name);
            var result = await tool.InvokeAsync(new AIFunctionArguments
            {
                ["text"] = "hello",
            }, ct);

            Assert.Equal("ok", Assert.IsType<TextContent>(result).Text);
            Assert.Equal("echo", Assert.Single(client.RequestedNames));
            Assert.Equal(1, client.CallCount);
            var audit = Assert.Single(await store.ListAsync(ct));
            Assert.Equal(McpCallAuditStatus.Done, audit.Status);
            Assert.Equal("policy", audit.ServerId);
            Assert.Equal("echo", audit.OriginalName);
            Assert.Equal(ExposedId, audit.ExposedId);
            Assert.Equal("session-1", audit.SessionId);
            Assert.Equal("run-1", audit.AutomationRunId);
            Assert.Contains("hello", audit.ArgumentsPreview, StringComparison.Ordinal);
            Assert.Contains("ok", audit.ResultPreview, StringComparison.Ordinal);
            Assert.True(audit.CompletedUtc >= audit.StartedUtc);
            Assert.True(audit.DurationMs >= 0);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_Timeout_CancelsInnerAndAuditsError()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = async (_, cancellationToken) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new InvalidOperationException("Unreachable");
                },
            };
            var store = new McpCallAuditStore(files);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromMilliseconds(30));

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken));

            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(McpCallAuditStatus.Error, audit.Status);
            Assert.Equal("Timeout", audit.ErrorCategory);
            Assert.Contains("timed out", audit.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_OversizedResult_ThrowsAndPersistsBoundedAudit()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(TextResult(new string('x', 65_537))),
            };
            var store = new McpCallAuditStore(files);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));

            var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken));

            Assert.Contains("65536", error.Message, StringComparison.Ordinal);
            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(McpCallAuditStatus.Error, audit.Status);
            Assert.Equal("ResultTooLarge", audit.ErrorCategory);
            Assert.True(audit.ResultPreview.Length <= 4_000);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_Base64ResultAboveModelBudget_Throws()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(new CallToolResult
                {
                    Content = [ImageContentBlock.FromBytes(new byte[50_000], "image/png")],
                }),
            };
            var store = new McpCallAuditStore(files);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));

            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_UnsupportedContent_ThrowsExplicitError()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(new CallToolResult
                {
                    Content =
                    [
                        new ResourceLinkBlock
                        {
                            Uri = "https://example.com/resource",
                            Name = "unsupported",
                        },
                    ],
                }),
            };
            var store = new McpCallAuditStore(files);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));

            var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken));

            Assert.Contains("resource_link", error.Message, StringComparison.Ordinal);
            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(McpCallAuditStatus.Error, audit.Status);
            Assert.Equal("UnsupportedContent", audit.ErrorCategory);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_MultipleTextResults_AreReturnedAndAudited()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(new CallToolResult
                {
                    Content =
                    [
                        new TextContentBlock { Text = "first-text" },
                        new TextContentBlock { Text = "second-text" },
                    ],
                }),
            };
            var store = new McpCallAuditStore(files);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));

            var result = await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

            var contents = Assert.IsType<AIContent[]>(result);
            Assert.Equal(["first-text", "second-text"], contents.Select(content => Assert.IsType<TextContent>(content).Text));
            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Contains("first-text", audit.ResultPreview, StringComparison.Ordinal);
            Assert.Contains("second-text", audit.ResultPreview, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_ArgumentsAndResult_AreRedactedAndBoundedInAudit()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(TextResult($"result={DummySecret}")),
            };
            var store = new McpCallAuditStore(files, [DummySecret]);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));
            var longText = new string('a', 4_100);

            _ = await tool.InvokeAsync(new AIFunctionArguments
            {
                ["apiKey"] = DummySecret,
                ["message"] = longText,
            }, TestContext.Current.CancellationToken);

            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.DoesNotContain(DummySecret, audit.ArgumentsPreview, StringComparison.Ordinal);
            Assert.DoesNotContain(DummySecret, audit.ResultPreview, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", audit.ArgumentsPreview, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", audit.ResultPreview, StringComparison.Ordinal);
            Assert.True(audit.ArgumentsPreview.Length <= 4_000);
            Assert.True(audit.ResultPreview.Length <= 4_000);
            var raw = await ReadSingleAuditRawAsync(root);
            Assert.DoesNotContain(DummySecret, raw, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_ThrownError_IsRedactedInAudit()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => throw new InvalidOperationException($"remote failed with token={DummySecret}"),
            };
            var store = new McpCallAuditStore(files, [DummySecret]);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken));

            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(McpCallAuditStatus.Error, audit.Status);
            Assert.Equal("InvalidOperationException", audit.ErrorCategory);
            Assert.DoesNotContain(DummySecret, audit.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", audit.ErrorMessage, StringComparison.Ordinal);
            var raw = await ReadSingleAuditRawAsync(root);
            Assert.DoesNotContain(DummySecret, raw, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task InvokeAsync_ToolErrorResult_IsReturnedAndAuditedAsError()
    {
        var (files, root) = CreateWorkspace();
        try
        {
            var client = new FakeMcpClient
            {
                Handler = (_, _) => Task.FromResult(TextResult($"failed: {DummySecret}", isError: true)),
            };
            var store = new McpCallAuditStore(files, [DummySecret]);
            var tool = CreatePolicy(client, store, () => true, TimeSpan.FromSeconds(1));

            _ = await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

            var audit = Assert.Single(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(McpCallAuditStatus.Error, audit.Status);
            Assert.Equal("ToolError", audit.ErrorCategory);
            Assert.DoesNotContain(DummySecret, audit.ResultPreview, StringComparison.Ordinal);
            Assert.DoesNotContain(DummySecret, audit.ErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static McpPolicyTool CreatePolicy(
        FakeMcpClient client,
        McpCallAuditStore store,
        Func<bool> isAllowed,
        TimeSpan timeout) =>
        new(
            CreateTool(client),
            ExposedId,
            isAllowed,
            timeout,
            store,
            new McpCallAuditContext("session-1", "run-1"));

    internal static McpClientTool CreateTool(FakeMcpClient client, string name = "echo") =>
        new(client, new Tool
        {
            Name = name,
            Description = "Test tool",
            InputSchema = JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone(),
        });

    internal static CallToolResult TextResult(string text, bool isError = false) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        IsError = isError ? true : null,
    };

    private static (WorkspaceFiles Files, string Root) CreateWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new WorkspaceFiles(root), root);
    }

    private static async Task<string> ReadSingleAuditRawAsync(string root)
    {
        var path = Assert.Single(Directory.GetFiles(Path.Combine(root, "mcpCalls"), "*.json"));
        return await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}

#pragma warning disable MCPEXP001, MCPEXP002
internal sealed class FakeMcpClient : McpClient
{
    private int _callCount;

    public Func<JsonRpcRequest, CancellationToken, Task<CallToolResult>> Handler { get; init; } =
        (_, _) => Task.FromResult(McpPolicyToolTests.TextResult("ok"));

    public ConcurrentQueue<string> RequestedNames { get; } = new();

    public int CallCount => _callCount;

    public override ServerCapabilities ServerCapabilities => throw new NotSupportedException();
    public override Implementation? ServerInfo => null;
    public override string? ServerInstructions => null;
    public override string? SessionId => "fake-session";
    public override string? NegotiatedProtocolVersion => null;
    public override Task<ClientCompletionDetails> Completion => throw new NotSupportedException();

    public override ValueTask<IDictionary<string, InputResponse>> ResolveInputRequestsAsync(
        IDictionary<string, InputRequest> inputRequests,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public override async Task<JsonRpcResponse> SendRequestAsync(
        JsonRpcRequest request,
        CancellationToken cancellationToken = default)
    {
        Assert.Equal(RequestMethods.ToolsCall, request.Method);
        Interlocked.Increment(ref _callCount);
        RequestedNames.Enqueue(request.Params?["name"]?.GetValue<string>() ?? "");
        var result = await Handler(request, cancellationToken);
        return new JsonRpcResponse
        {
            Id = request.Id,
            Result = JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions),
        };
    }

    public override Task SendMessageAsync(
        JsonRpcMessage message,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public override IAsyncDisposable RegisterNotificationHandler(
        string method,
        Func<JsonRpcNotification, CancellationToken, ValueTask> handler) => throw new NotSupportedException();

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
#pragma warning restore MCPEXP001, MCPEXP002
