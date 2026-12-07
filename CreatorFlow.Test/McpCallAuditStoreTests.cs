using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class McpCallAuditStoreTests
{
    private const string ArgumentSecret = "DUMMY-ARGUMENT-SECRET-51c8";
    private const string ResultSecret = "DUMMY-RESULT-SECRET-a904";
    private const string ErrorSecret = "DUMMY-ERROR-SECRET-e217";

    [Fact]
    public async Task SaveAsync_RedactsAndBoundsEveryPreviewBeforeWritingJson()
    {
        var (store, root) = Create();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var audit = new McpCallAudit
            {
                Id = "audit-redaction",
                ServerId = "policy",
                OriginalName = "echo",
                ExposedId = "mcp__policy__echo",
                SessionId = "session-1",
                AutomationRunId = "automation-1",
                Status = McpCallAuditStatus.Error,
                StartedUtc = DateTime.UtcNow.AddSeconds(-1),
                CompletedUtc = DateTime.UtcNow,
                DurationMs = 1_000,
                ArgumentsPreview = $"{{\"apiKey\":\"{ArgumentSecret}\",\"padding\":\"{new string('a', 4_500)}\"}}",
                ResultPreview = ResultSecret + new string('r', 4_500),
                ErrorCategory = "RemoteError",
                ErrorMessage = $"password={ErrorSecret}; {new string('e', 4_500)}",
            };

            await store.SaveAsync(audit, ct);

            var saved = Assert.Single(await store.ListAsync(ct));
            Assert.Equal(McpCallAuditStatus.Error, saved.Status);
            Assert.Equal("session-1", saved.SessionId);
            Assert.Equal("automation-1", saved.AutomationRunId);
            Assert.Equal("echo", saved.OriginalName);
            Assert.Equal("mcp__policy__echo", saved.ExposedId);
            Assert.True(saved.ArgumentsPreview.Length <= 4_000);
            Assert.True(saved.ResultPreview.Length <= 4_000);
            Assert.True(saved.ErrorMessage?.Length <= 4_000);
            Assert.Contains("[REDACTED]", saved.ArgumentsPreview, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", saved.ResultPreview, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", saved.ErrorMessage, StringComparison.Ordinal);

            var path = Assert.Single(Directory.GetFiles(Path.Combine(root, "mcpCalls"), "*.json"));
            var raw = await File.ReadAllTextAsync(path, ct);
            Assert.DoesNotContain(ArgumentSecret, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(ResultSecret, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(ErrorSecret, raw, StringComparison.Ordinal);
            Assert.Contains("\"status\": \"error\"", raw, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ListAsync_MissingDirectory_ReturnsEmpty()
    {
        var (store, root) = Create();
        try
        {
            Assert.Empty(await store.ListAsync(TestContext.Current.CancellationToken));
            Assert.Empty(await store.ListBySessionAsync("missing", TestContext.Current.CancellationToken));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ListBySessionAsync_FiltersAndReturnsNewestCallsFirst()
    {
        var (store, root) = Create();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await store.SaveAsync(Record("older", "session-1", DateTime.UtcNow.AddMinutes(-2)), ct);
            await store.SaveAsync(Record("other", "session-2", DateTime.UtcNow.AddMinutes(-1)), ct);
            await store.SaveAsync(Record("newer", "session-1", DateTime.UtcNow), ct);

            var all = await store.ListAsync(ct);
            var session = await store.ListBySessionAsync("session-1", ct);

            Assert.Equal(3, all.Count);
            Assert.Equal(["newer", "other", "older"], all.Select(audit => audit.Id));
            Assert.Equal(["newer", "older"], session.Select(audit => audit.Id));
            Assert.All(session, audit => Assert.Equal("session-1", audit.SessionId));
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static McpCallAudit Record(string id, string sessionId, DateTime startedUtc) => new()
    {
        Id = id,
        ServerId = "policy",
        OriginalName = "echo",
        ExposedId = "mcp__policy__echo",
        SessionId = sessionId,
        Status = McpCallAuditStatus.Done,
        StartedUtc = startedUtc,
        CompletedUtc = startedUtc.AddMilliseconds(10),
        DurationMs = 10,
        ArgumentsPreview = "{}",
        ResultPreview = "ok",
    };

    private static (McpCallAuditStore Store, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var files = new WorkspaceFiles(root);
        return (new McpCallAuditStore(files, [ArgumentSecret, ResultSecret, ErrorSecret]), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
