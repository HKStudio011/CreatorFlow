using System.Text.RegularExpressions;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test.Mcp;

public class McpPageRenderingTests
{
    [Fact]
    public async Task Page_ExternalToolIdsInToolAndAuditLists_AreRedacted()
    {
        const string dummySecret = "dummySecret123";
        const string originalToolName = "echo_dummySecret123_suffix";
        var exposedId = McpToolNaming.Create("alpha", originalToolName);
        Assert.True(McpToolNaming.IsValidExposedId(exposedId));
        var root = CreateRoot();
        try
        {
            var projects = new ProjectStore(root);
            _ = await projects.CreateProjectAsync("demo");
            var store = new McpConfigurationStore(new AppSettings());
            store.Save(new McpServerDefinition
            {
                Id = "alpha",
                Name = "Alpha",
                Enabled = true,
                Transport = McpTransportType.StreamableHttp,
                Url = "https://example.com/mcp",
                Headers = new Dictionary<string, string> { ["X-Dummy"] = dummySecret },
                EnabledTools = [exposedId],
            });
            await new McpCallAuditStore(projects.OpenProject("demo")).SaveAsync(new McpCallAudit
            {
                ServerId = "alpha",
                OriginalName = originalToolName,
                ExposedId = exposedId,
                SessionId = "session-1",
                Status = McpCallAuditStatus.Done,
                StartedUtc = DateTime.UtcNow,
            }, TestContext.Current.CancellationToken);
            await using var manager = new McpConnectionManager(store, new EmptySessionFactory());

            var html = await RenderPageAsync(store, manager, projects);
            var labels = Regex.Matches(
                html,
                "<code\\b[^>]*>(?<value>.*?)</code>",
                RegexOptions.Singleline | RegexOptions.CultureInvariant);

            Assert.Equal(2, labels.Count);
            foreach (Match label in labels)
            {
                Assert.Equal("mcp__alpha__echo_[REDACTED]_suffix", label.Groups["value"].Value);
                Assert.False(label.Groups["value"].Value.Contains(dummySecret, StringComparison.Ordinal));
            }
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Page_EnabledServer_ShowsUnknownUntilSuccessfulConnection()
    {
        var root = CreateRoot();
        try
        {
            var projects = new ProjectStore(root);
            var store = CreateEnabledStore();
            var factory = new EmptySessionFactory();
            await using var manager = new McpConnectionManager(store, factory);

            var initialHtml = System.Net.WebUtility.HtmlDecode(await RenderPageAsync(store, manager, projects));

            Assert.Contains("Cấu hình ON", initialHtml, StringComparison.Ordinal);
            Assert.Contains("Chưa kiểm tra", initialHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("mcp-status-dot is-connected", initialHtml, StringComparison.Ordinal);
            var result = await manager.TestConnectionAsync("alpha", TestContext.Current.CancellationToken);
            Assert.Null(result.Error);

            var connectedHtml = System.Net.WebUtility.HtmlDecode(await RenderPageAsync(store, manager, projects));

            Assert.Contains("Cấu hình ON", connectedHtml, StringComparison.Ordinal);
            Assert.Contains("Đã kết nối", connectedHtml, StringComparison.Ordinal);
            Assert.Contains("mcp-status-dot is-connected", connectedHtml, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Page_FailedConnection_ShowsRedactedErrorWithoutConnectedStyle()
    {
        const string dummySecret = "dummySecret123";
        var root = CreateRoot();
        try
        {
            var projects = new ProjectStore(root);
            var store = CreateEnabledStore(dummySecret);
            var factory = new EmptySessionFactory
            {
                Error = new InvalidOperationException($"expected failure with {dummySecret}"),
            };
            await using var manager = new McpConnectionManager(store, factory);
            var result = await manager.TestConnectionAsync("alpha", TestContext.Current.CancellationToken);
            Assert.NotNull(result.Error);

            var html = System.Net.WebUtility.HtmlDecode(await RenderPageAsync(store, manager, projects));
            var healthErrors = Regex.Matches(
                html,
                "<p class=\"mcp-health-error\"[^>]*>(?<value>.*?)</p>",
                RegexOptions.Singleline | RegexOptions.CultureInvariant);

            Assert.Contains("Cấu hình ON", html, StringComparison.Ordinal);
            Assert.Contains("Lỗi kết nối", html, StringComparison.Ordinal);
            Assert.DoesNotContain("mcp-status-dot is-connected", html, StringComparison.Ordinal);
            var healthError = Assert.Single(healthErrors);
            Assert.Contains("[REDACTED]", healthError.Groups["value"].Value, StringComparison.Ordinal);
            Assert.False(healthError.Groups["value"].Value.Contains(dummySecret, StringComparison.Ordinal));
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static McpConfigurationStore CreateEnabledStore(string? dummySecret = null)
    {
        var store = new McpConfigurationStore(new AppSettings());
        store.Save(new McpServerDefinition
        {
            Id = "alpha",
            Name = "Alpha",
            Enabled = true,
            Transport = McpTransportType.StreamableHttp,
            Url = "https://example.com/mcp",
            Headers = dummySecret is null ? [] : new Dictionary<string, string> { ["X-Dummy"] = dummySecret },
        });
        return store;
    }

    private static async Task<string> RenderPageAsync(
        McpConfigurationStore store,
        McpConnectionManager manager,
        ProjectStore projects)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton(manager);
        services.AddSingleton(projects);
        using var provider = services.BuildServiceProvider();
        using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = await renderer.RenderComponentAsync<CreatorFlow.UI.Components.Pages.Mcp>();
            return component.ToHtmlString();
        });
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class EmptySessionFactory : IMcpClientSessionFactory
    {
        public Exception? Error { get; init; }

        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken) =>
            Error is not null
                ? Task.FromException<IMcpClientSession>(Error)
                : Task.FromResult<IMcpClientSession>(new EmptySession());
    }

    private sealed class EmptySession : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<McpClientTool>>([]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
