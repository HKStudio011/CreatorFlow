using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpReadToolsTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ConfiguredSecret = "DUMMY-EXTERNAL-SECRET-29f4";

    [Fact]
    public async Task ListProjects_NoAllowlist_IsForbiddenWithoutLeakingProjectNames()
    {
        using var harness = new ToolHarness();
        harness.CreateProject("project-alpha");
        harness.CreateProject("project-beta");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.ListProjectsAsync());

        Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        Assert.Equal("forbidden", error.Error);
        Assert.Equal("project_not_allowed", error.Reason);
        Assert.DoesNotContain("project-alpha", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("project-beta", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListProjects_ReturnsOnlyProjectsWithReadPermission()
    {
        using var harness = new ToolHarness();
        harness.CreateProject("project-alpha");
        harness.CreateProject("project-beta");
        harness.CreateProject("project-gamma");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-alpha", Read = true },
            new McpProjectPermission { ProjectName = "project-beta", Read = false },
        ];

        var json = await harness.Tools.ListProjectsAsync();

        using var document = JsonDocument.Parse(json);
        var project = Assert.Single(document.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("project-alpha", project.GetProperty("name").GetString());
        Assert.DoesNotContain("project-beta", json, StringComparison.Ordinal);
        Assert.DoesNotContain("project-gamma", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadTools_ProjectASucceedsWhileProjectBIsDenied()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        await harness.SeedReadProjectAsync("project-b");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = true },
            new McpProjectPermission { ProjectName = "project-b", Read = false },
        ];

        var canvas = await harness.Tools.GetCanvasSummaryAsync("project-a");
        var file = await harness.Tools.ReadWorkspaceFileAsync("project-a", "notes.txt");
        var memory = await harness.Tools.RecallAsync("project-a", "favorite");
        var timeline = await harness.Tools.GetTimelineAsync("project-a");

        Assert.Contains("node-1", canvas, StringComparison.Ordinal);
        Assert.Contains("hello-from-canvas", canvas, StringComparison.Ordinal);
        Assert.Equal("readable-content", file);
        Assert.Equal("green", memory);
        Assert.Contains("clip-1", timeline, StringComparison.Ordinal);

        var denied = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.GetCanvasSummaryAsync("project-b"));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        Assert.Equal("project_not_allowed", denied.Reason);
        Assert.DoesNotContain("project-b", denied.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadTools_DisabledServerOrTool_IsForbidden()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Allow("project-a");
        harness.Settings.EnabledTools = [];

        var toolDisabled = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.GetCanvasSummaryAsync("project-a"));
        Assert.Equal(StatusCodes.Status403Forbidden, toolDisabled.StatusCode);
        Assert.Equal("tool_disabled", toolDisabled.Reason);

        harness.Settings.EnabledTools = [.. ToolHarness.AllReadTools];
        harness.Settings.Enabled = false;
        var serverDisabled = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.GetCanvasSummaryAsync("project-a"));
        Assert.Equal(StatusCodes.Status403Forbidden, serverDisabled.StatusCode);
        Assert.Equal("tool_disabled", serverDisabled.Reason);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("..\\outside.txt")]
    [InlineData("/absolute/outside.txt")]
    public async Task ReadWorkspaceFile_PathEscape_IsRejectedWithoutRawException(string path)
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Allow("project-a");

        var error = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.ReadWorkspaceFileAsync("project-a", path));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("validation_error", error.Error);
        Assert.Equal("validation", error.Reason);
        Assert.DoesNotContain(path, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("outside.txt", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(65_536, true)]
    [InlineData(65_537, false)]
    public async Task ReadWorkspaceFile_ExternalReadByteLimit_IsEnforcedBeforeResult(int size, bool succeeds)
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Allow("project-a");
        await File.WriteAllBytesAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "bounded.txt"),
            Enumerable.Repeat((byte)'x', size).ToArray(),
            TestContext.Current.CancellationToken);

        if (succeeds)
        {
            var result = await harness.Tools.ReadWorkspaceFileAsync(
                "project-a", "bounded.txt", TestContext.Current.CancellationToken);
            Assert.Equal(size, result.Length);
            return;
        }

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.ReadWorkspaceFileAsync(
            "project-a", "bounded.txt", TestContext.Current.CancellationToken));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("validation", error.Reason);
        var audit = Assert.Single(await harness.CreateProjectAuditStore("project-a").ListAsync());
        Assert.Equal(ExternalCallAuditStatus.Error, audit.Status);
        Assert.Empty(audit.ResultPreview);
    }

    [Fact]
    public async Task ReadWorkspaceFile_Utf8BomWithinLimit_PreservesTextWithoutBom()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Allow("project-a");
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        await File.WriteAllBytesAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "bom.txt"),
            bom.Concat("Nội dung"u8.ToArray()).ToArray(),
            TestContext.Current.CancellationToken);

        var result = await harness.Tools.ReadWorkspaceFileAsync(
            "project-a", "bom.txt", TestContext.Current.CancellationToken);

        Assert.Equal("Nội dung", result);
    }

    [Fact]
    public async Task ReadWorkspaceFile_ReparsePoint_IsRejectedWithoutReadingTarget()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Allow("project-a");
        var outside = Path.Combine(harness.Root, "outside");
        Directory.CreateDirectory(outside);
        const string secret = "outside-content-must-not-be-returned";
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), secret);
        var link = Path.Combine(harness.ProjectDirectory("project-a"), "linked");
        CreateJunctionOrDirectorySymlinkOrSkip(link, outside);

        try
        {
            var error = await Assert.ThrowsAsync<McpToolError>(
                () => harness.Tools.ReadWorkspaceFileAsync("project-a", "linked/secret.txt"));

            Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
            Assert.Equal("validation", error.Reason);
            Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(link, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task ReadWorkspaceFile_ProjectRootReparsePoint_IsRejected()
    {
        using var harness = new ToolHarness();
        Directory.CreateDirectory(harness.Projects.RootDirectory);
        harness.Allow("project-a");
        var outside = Path.Combine(harness.Root, "outside-project");
        Directory.CreateDirectory(outside);
        const string secret = "project-root-target-must-not-be-read";
        await File.WriteAllTextAsync(Path.Combine(outside, "notes.txt"), secret);
        var link = harness.ProjectDirectory("project-a");
        CreateJunctionOrDirectorySymlinkOrSkip(link, outside);

        try
        {
            var error = await Assert.ThrowsAsync<McpToolError>(
                () => harness.Tools.ReadWorkspaceFileAsync("project-a", "notes.txt"));

            Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
            Assert.Equal("validation", error.Reason);
            Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task GetTimeline_InvalidJson_ReturnsSanitizedValidationErrorAndAudit()
    {
        using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.Allow("project-a");
        const string secret = "raw-timeline-secret";
        await File.WriteAllTextAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "timeline.json"),
            $"{{\"token\":\"{secret}\",\"clips\":[");
        harness.Settings.TlsCertificatePassword = secret;

        var error = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.GetTimelineAsync("project-a"));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("invalid_timeline", error.Reason);
        Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonException", error.Message, StringComparison.Ordinal);

        var audit = Assert.Single(await harness.CreateProjectAuditStore("project-a").ListAsync());
        Assert.Equal("project-a", audit.ProjectName);
        Assert.Equal("get_timeline", audit.Tool);
        Assert.Equal(ExternalCallAuditStatus.Error, audit.Status);
        Assert.DoesNotContain(secret, audit.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectCalls_AuditsArePhysicallyIsolatedIncludingDeniedCall()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        await harness.SeedReadProjectAsync("project-b");
        harness.Allow("project-a", "project-b");
        const string previewA = "PROJECT-A-PREVIEW-UNIQUE";
        const string previewB = "PROJECT-B-PREVIEW-UNIQUE";
        await File.WriteAllTextAsync(Path.Combine(harness.ProjectDirectory("project-a"), "notes.txt"), previewA);
        await File.WriteAllTextAsync(Path.Combine(harness.ProjectDirectory("project-b"), "notes.txt"), previewB);

        await harness.Tools.ReadWorkspaceFileAsync("project-a", "notes.txt");
        await harness.Tools.ReadWorkspaceFileAsync("project-b", "notes.txt");
        harness.Settings.Projects.Single(permission => permission.ProjectName == "project-b").Read = false;
        await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.GetCanvasSummaryAsync("project-b"));

        var filesA = AuditFiles(harness, "project-a");
        var filesB = AuditFiles(harness, "project-b");
        Assert.Single(filesA);
        Assert.Single(filesB);

        var auditsA = await harness.CreateProjectAuditStore("project-a").ListAsync();
        var auditA = Assert.Single(auditsA);
        Assert.Equal("project-a", auditA.ProjectName);
        Assert.Contains(previewA, auditA.ResultPreview, StringComparison.Ordinal);
        Assert.DoesNotContain(previewB, auditA.ResultPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("project-b", auditA.ResultPreview, StringComparison.Ordinal);

        var auditsB = await harness.CreateProjectAuditStore("project-b").ListAsync();
        var auditB = Assert.Single(auditsB);
        Assert.Contains(previewB, auditB.ResultPreview, StringComparison.Ordinal);
        Assert.DoesNotContain(previewA, auditB.ResultPreview, StringComparison.Ordinal);
        var deniedAudit = Assert.Single(await harness.CreateWorkspaceAuditStore().ListAsync());
        Assert.Equal(ExternalCallAuditStatus.Denied, deniedAudit.Status);
        Assert.Equal("project-b", deniedAudit.ProjectName);
    }

    [Fact]
    public async Task DeniedProject_ExistingOrNonexistent_HasNoOracleAndAuditsOnlyAtWorkspaceRoot()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-b");
        harness.Settings.Projects = [new McpProjectPermission { ProjectName = "project-b", Read = false }];

        var existing = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.GetCanvasSummaryAsync("project-b"));
        var nonexistent = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.GetCanvasSummaryAsync("missing-project"));

        Assert.Equal(StatusCodes.Status403Forbidden, existing.StatusCode);
        Assert.Equal("project_not_allowed", existing.Reason);
        Assert.Equal(existing.Message, nonexistent.Message);
        Assert.Equal(existing.StatusCode, nonexistent.StatusCode);
        Assert.Equal(existing.Reason, nonexistent.Reason);
        Assert.Empty(AuditFiles(harness, "project-b"));
        Assert.False(Directory.Exists(harness.ProjectDirectory("missing-project")));
        var audits = await harness.CreateWorkspaceAuditStore().ListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, audit => Assert.Equal(ExternalCallAuditStatus.Denied, audit.Status));
        Assert.Contains(audits, audit => audit.ProjectName == "project-b");
        Assert.Contains(audits, audit => audit.ProjectName == "missing-project");
    }

    [Fact]
    public async Task AuditStore_RedactsAndCapsPreviewsAndListsNewestFirst()
    {
        using var harness = new ToolHarness();
        const string argumentSecret = "DUMMY-ARGUMENT-SECRET-51c8";
        const string resultSecret = "DUMMY-RESULT-SECRET-a904";
        const string errorSecret = "DUMMY-ERROR-SECRET-e217";
        var store = new ExternalCallAuditStore(
            new WorkspaceFiles(harness.Root), [argumentSecret, resultSecret, errorSecret]);
        var older = DateTime.UtcNow.AddMinutes(-2);
        var newer = older.AddMinutes(1);
        await store.SaveAsync(new ExternalCallAudit
        {
            Id = "older",
            ClientIdHash = "client-hash",
            ClientIp = "127.0.0.1",
            ProjectName = "project-a",
            Tool = "recall",
            Status = ExternalCallAuditStatus.Error,
            StartedUtc = older,
            CompletedUtc = older.AddMilliseconds(25),
            DurationMs = 25,
            ArgumentsPreview = $"{{\"outer\":\"{{\\\"apiKey\\\":\\\"{argumentSecret}\\\"}}\",\"padding\":\"{new string('a', 4_500)}\"}}",
            ResultPreview = resultSecret + new string('r', 4_500),
            Error = $"password={errorSecret}; {new string('e', 4_500)}",
        });
        await store.SaveAsync(new ExternalCallAudit
        {
            Id = "newer",
            ClientIdHash = "client-hash",
            ClientIp = "127.0.0.1",
            ProjectName = "project-a",
            Tool = "list_projects",
            Status = ExternalCallAuditStatus.Done,
            StartedUtc = newer,
            CompletedUtc = newer.AddMilliseconds(10),
            DurationMs = 10,
            ArgumentsPreview = "{}",
            ResultPreview = "{\"projects\":[]}",
        });

        var audits = await store.ListAsync();

        Assert.Equal(["newer", "older"], audits.Select(audit => audit.Id));
        var saved = audits[1];
        Assert.Equal("client-hash", saved.ClientIdHash);
        Assert.Equal("127.0.0.1", saved.ClientIp);
        Assert.Equal("project-a", saved.ProjectName);
        Assert.Equal("recall", saved.Tool);
        Assert.Equal(older, saved.StartedUtc);
        Assert.Equal(older.AddMilliseconds(25), saved.CompletedUtc);
        Assert.Equal(25, saved.DurationMs);
        Assert.True(saved.ArgumentsPreview.Length <= 4_000);
        Assert.True(saved.ResultPreview.Length <= 4_000);
        Assert.True(saved.Error?.Length <= 4_000);
        Assert.Contains("[REDACTED]", saved.ArgumentsPreview, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", saved.ResultPreview, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", saved.Error, StringComparison.Ordinal);

        foreach (var path in Directory.GetFiles(Path.Combine(harness.Root, "mcpServerCalls"), "*.json"))
        {
            var raw = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain(argumentSecret, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(resultSecret, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(errorSecret, raw, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ReadTool_AuditRecordsClientProjectToolAndTimingWithoutSecrets()
    {
        using var harness = new ToolHarness();
        harness.CreateProject("project-a");
        harness.Allow("project-a");
        harness.Settings.TlsCertificatePassword = ConfiguredSecret;
        await File.WriteAllTextAsync(
            Path.Combine(harness.ProjectDirectory("project-a"), "memory.json"),
            $"{{\"favorite\":\"{ConfiguredSecret}\"}}");

        var before = DateTime.UtcNow;
        var result = await harness.Tools.RecallAsync("project-a", "favorite");
        var after = DateTime.UtcNow;

        Assert.Equal(ConfiguredSecret, result);
        var audit = Assert.Single(await harness.CreateProjectAuditStore("project-a").ListAsync());
        Assert.Equal("client-hash", audit.ClientIdHash);
        Assert.Equal("127.0.0.1", audit.ClientIp);
        Assert.Equal("project-a", audit.ProjectName);
        Assert.Equal("recall", audit.Tool);
        Assert.Equal(ExternalCallAuditStatus.Done, audit.Status);
        Assert.InRange(audit.StartedUtc, before, after);
        Assert.InRange(audit.CompletedUtc, audit.StartedUtc, after);
        Assert.True(audit.DurationMs >= 0);
        Assert.DoesNotContain(ConfiguredSecret, audit.ResultPreview, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidToken, audit.ArgumentsPreview, StringComparison.Ordinal);

        var path = Assert.Single(Directory.GetFiles(
            Path.Combine(harness.ProjectDirectory("project-a"), "mcpServerCalls"), "*.json"));
        var raw = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(ConfiguredSecret, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidToken, raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadWorkspaceFile_CancellationDuringReadRetry_PersistsCanceledTerminalAudit()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The deterministic locked-file read retry is Windows-specific.");
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Allow("project-a");
        harness.Settings.TlsCertificatePassword = ConfiguredSecret;
        var path = ConfiguredSecret + ".txt";
        var fullPath = Path.Combine(harness.ProjectDirectory("project-a"), path);
        await File.WriteAllTextAsync(fullPath, "content-must-not-be-read");
        await using var locked = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource();
        var before = DateTime.UtcNow;

        var call = harness.Tools.ReadWorkspaceFileAsync("project-a", path, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        var after = DateTime.UtcNow;

        var audit = Assert.Single(await harness.CreateProjectAuditStore("project-a").ListAsync());
        Assert.Equal("Canceled", audit.Status.ToString());
        Assert.Equal("canceled", audit.Error);
        Assert.InRange(audit.StartedUtc, before, after);
        Assert.InRange(audit.CompletedUtc, audit.StartedUtc, after);
        Assert.True(audit.DurationMs >= 0);
        Assert.DoesNotContain(ConfiguredSecret, audit.ArgumentsPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("OperationCanceledException", audit.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("TaskCanceledException", audit.Error, StringComparison.Ordinal);
        Assert.Empty(await harness.CreateWorkspaceAuditStore().ListAsync());

        var raw = await File.ReadAllTextAsync(Assert.Single(AuditFiles(harness, "project-a")));
        Assert.Contains("\"status\": \"canceled\"", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ConfiguredSecret, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("OperationCanceledException", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("TaskCanceledException", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeniedTool_AuditPersistenceFailure_ReturnsInternalError()
    {
        using var harness = new ToolHarness();
        harness.CreateProject("project-alpha");
        await File.WriteAllTextAsync(Path.Combine(harness.Root, "mcpServerCalls"), "audit path is not a directory");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.ListProjectsAsync());

        Assert.Equal(StatusCodes.Status500InternalServerError, error.StatusCode);
        Assert.Equal("internal", error.Reason);
    }

    [Fact]
    public void ToolError_MapsFailuresWithoutRawExceptionDetails()
    {
        (Exception Exception, int Status, string Error, string Reason)[] cases =
        [
            (new FileNotFoundException("raw-secret-details"), 404, "not_found", "not_found"),
            (new DirectoryNotFoundException("raw-secret-details"), 404, "not_found", "not_found"),
            (new ArgumentException("raw-secret-details"), 422, "validation_error", "validation"),
            (new JsonException("raw-secret-details"), 422, "validation_error", "validation"),
            (new IOException("raw-secret-details"), 409, "conflict", "conflict"),
            (new InvalidOperationException("raw-secret-details"), 500, "internal_error", "internal"),
        ];

        foreach (var item in cases)
        {
            var error = McpToolError.FromException(item.Exception);
            Assert.Equal(item.Status, error.StatusCode);
            Assert.Equal(item.Error, error.Error);
            Assert.Equal(item.Reason, error.Reason);
            Assert.DoesNotContain("raw-secret-details", error.Message, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(error.Message);
            Assert.Equal(item.Error, json.RootElement.GetProperty("error").GetString());
            Assert.Equal(item.Reason, json.RootElement.GetProperty("reason").GetString());
        }
    }

    [Fact]
    public async Task PluginTools_EnforceGlobalToolAndProjectReadPolicyWithoutProjectOracle()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        await harness.SeedReadProjectAsync("project-b");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = true },
            new McpProjectPermission { ProjectName = "project-b", Read = false },
        ];
        await harness.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        var cancellationToken = TestContext.Current.CancellationToken;

        harness.Settings.EnabledTools.Remove("list_plugin_tools");
        var disabled = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.ListPluginToolsAsync("project-a", cancellationToken));
        Assert.Equal("tool_disabled", disabled.Reason);
        harness.Settings.EnabledTools.Add("list_plugin_tools");

        var listed = await harness.Tools.ListPluginToolsAsync("project-a", cancellationToken);
        using var document = JsonDocument.Parse(listed);
        var names = document.RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString())
            .ToArray();
        Assert.Equal(
            ["plugin__sample.cfnote__create_note", "plugin__sample.cfnote__slow_note"],
            names);

        var deniedList = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.ListPluginToolsAsync("project-b", cancellationToken));
        var deniedCall = await Assert.ThrowsAsync<McpToolError>(
            () => harness.Tools.CallPluginToolAsync(
                "project-b",
                "plugin__sample.cfnote__create_note",
                JsonDocument.Parse("{}").RootElement,
                cancellationToken));
        Assert.Equal(deniedList.Message, deniedCall.Message);
        Assert.Equal("project_not_allowed", deniedList.Reason);
        Assert.DoesNotContain("project-b", deniedList.Message, StringComparison.Ordinal);
        Assert.Empty(AuditFiles(harness, "project-b"));
    }

    [Fact]
    public async Task PluginTools_MutatingCallRequiresProjectWriteAndAuditsExposedTool()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = true, Write = false },
        ];
        await harness.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string exposedName = "plugin__sample.cfnote__create_note";
        var arguments = JsonDocument.Parse("{\"name\":\"external-note\",\"body\":\"hello\"}").RootElement;

        var denied = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallPluginToolAsync(
            "project-a", exposedName, arguments, cancellationToken));

        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        Assert.Equal("project_not_allowed", denied.Reason);
        Assert.False(File.Exists(Path.Combine(harness.ProjectDirectory("project-a"), "assets", "external-note.cfnote")));
        var deniedAudit = Assert.Single(await harness.CreateProjectAuditStore("project-a").ListAsync(cancellationToken));
        Assert.Equal(ExternalCallAuditStatus.Denied, deniedAudit.Status);
        Assert.Empty(await harness.CreateWorkspaceAuditStore().ListAsync(cancellationToken));

        harness.Settings.Projects[0].Write = true;
        var result = await harness.Tools.CallPluginToolAsync(
            "project-a", exposedName, arguments, cancellationToken);

        Assert.Contains("assets/external-note.cfnote", result, StringComparison.Ordinal);
        var audit = Assert.Single(
            await harness.CreateProjectAuditStore("project-a").ListAsync(cancellationToken),
            candidate => candidate.Status == ExternalCallAuditStatus.Done);
        Assert.Equal("call_plugin_tool", audit.Tool);
        Assert.Equal(exposedName, audit.ExternalToolName);
        Assert.Contains("assets/external-note.cfnote", audit.ResultPreview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_PluginToolsFollowLiveCatalogWithoutListenerRebind()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = true, Write = true },
        ];
        await harness.Catalog.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "sample.cfnote"),
            TestContext.Current.CancellationToken);
        await using var host = new McpServerHost(
            harness.SettingsStore,
            harness.Projects,
            harness.Automation,
            new McpCertificateManager(),
            allowEphemeralPort: true,
            appSettings: harness.AppSettings,
            pluginCatalog: harness.Catalog,
            pluginToolGateway: harness.PluginGateway);
        var endpoint = await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(endpoint);

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ValidToken);
        await using var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpoint.Url),
                TransportMode = HttpTransportMode.StreamableHttp,
                ConnectionTimeout = TimeSpan.FromSeconds(10),
            },
            httpClient,
            loggerFactory: null,
            ownsHttpClient: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);

        var listed = await client.CallToolAsync(
            "list_plugin_tools",
            new Dictionary<string, object?> { ["projectName"] = "project-a" },
            cancellationToken: timeout.Token);
        Assert.NotEqual(true, listed.IsError);
        Assert.Contains("plugin__sample.cfnote__create_note", Text(listed), StringComparison.Ordinal);

        var called = await client.CallToolAsync(
            "call_plugin_tool",
            new Dictionary<string, object?>
            {
                ["projectName"] = "project-a",
                ["toolName"] = "plugin__sample.cfnote__create_note",
                ["arguments"] = JsonSerializer.SerializeToElement(new { name = "live-note", body = "live" }),
            },
            cancellationToken: timeout.Token);
        Assert.NotEqual(true, called.IsError);
        Assert.Contains("assets/live-note.cfnote", Text(called), StringComparison.Ordinal);

        await harness.Catalog.UnloadAsync("sample.cfnote", timeout.Token);
        Assert.Equal(McpServerHostState.Listening, host.ObservedState);
        Assert.Equal(endpoint.Url, host.ObservedEndpoint?.Url);

        var afterUnload = await client.CallToolAsync(
            "list_plugin_tools",
            new Dictionary<string, object?> { ["projectName"] = "project-a" },
            cancellationToken: timeout.Token);
        Assert.NotEqual(true, afterUnload.IsError);
        Assert.DoesNotContain("plugin__sample.cfnote__create_note", Text(afterUnload), StringComparison.Ordinal);

        var stale = await client.CallToolAsync(
            "call_plugin_tool",
            new Dictionary<string, object?>
            {
                ["projectName"] = "project-a",
                ["toolName"] = "plugin__sample.cfnote__create_note",
                ["arguments"] = JsonSerializer.SerializeToElement(new { name = "stale", body = "no" }),
            },
            cancellationToken: timeout.Token);
        Assert.Equal(true, stale.IsError);
        Assert.Contains("plugin_unavailable", Text(stale), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_ExposesReadToolsAndUsesAuthenticatedContextForAudit()
    {
        using var harness = new ToolHarness();
        await harness.SeedReadProjectAsync("project-a");
        await harness.SeedReadProjectAsync("project-b");
        harness.Settings.Projects =
        [
            new McpProjectPermission { ProjectName = "project-a", Read = true },
            new McpProjectPermission { ProjectName = "project-b", Read = false },
        ];
        await using var host = new McpServerHost(
            harness.SettingsStore, harness.Projects, harness.Automation, new McpCertificateManager(), allowEphemeralPort: true);
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ValidToken);
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri(endpoint.Url),
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = TimeSpan.FromSeconds(10),
        };
        await using var transport = new HttpClientTransport(
            transportOptions, httpClient, loggerFactory: null, ownsHttpClient: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(ToolHarness.AllTools, tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        var listed = await client.CallToolAsync("list_projects", cancellationToken: timeout.Token);
        Assert.NotEqual(true, listed.IsError);
        Assert.Contains("project-a", Text(listed), StringComparison.Ordinal);
        Assert.DoesNotContain("project-b", Text(listed), StringComparison.Ordinal);

        var denied = await client.CallToolAsync(
            "get_canvas_summary",
            new Dictionary<string, object?> { ["projectName"] = "project-b" },
            cancellationToken: timeout.Token);
        Assert.Equal(true, denied.IsError);
        Assert.Contains("project_not_allowed", Text(denied), StringComparison.Ordinal);
        Assert.DoesNotContain("project-b", Text(denied), StringComparison.Ordinal);

        var workspaceAudits = await harness.CreateWorkspaceAuditStore().ListAsync();
        Assert.Equal(2, workspaceAudits.Count);
        var workspaceAudit = Assert.Single(workspaceAudits, audit => audit.Tool == "list_projects");
        var deniedAudit = Assert.Single(workspaceAudits, audit => audit.Tool == "get_canvas_summary");
        Assert.Empty(await harness.CreateProjectAuditStore("project-b").ListAsync());
        Assert.Equal("", workspaceAudit.ProjectName);
        Assert.Equal("project-b", deniedAudit.ProjectName);
        Assert.Equal(ExternalCallAuditStatus.Denied, deniedAudit.Status);
        var audits = new[] { workspaceAudit, deniedAudit };
        Assert.All(audits, audit => Assert.Equal(harness.SettingsStore.GetPrincipalHash(), audit.ClientIdHash));
        Assert.All(audits, audit => Assert.Equal("127.0.0.1", audit.ClientIp));
        Assert.All(audits, audit => Assert.DoesNotContain(ValidToken, audit.ArgumentsPreview, StringComparison.Ordinal));
    }

    private static string Text(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text ?? "";

    private static string[] AuditFiles(ToolHarness harness, string projectName)
    {
        var directory = Path.Combine(harness.ProjectDirectory(projectName), "mcpServerCalls");
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
    }

    private static void CreateJunctionOrDirectorySymlinkOrSkip(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo(
                "cmd", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!;
            process.WaitForExit();
            if (process.ExitCode != 0)
                Assert.Skip($"Junction creation is unavailable (exit {process.ExitCode}).");
        }
        else
        {
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Assert.Skip($"Directory symlink creation is unavailable: {error.Message}");
            }
        }

        if (!Directory.Exists(link)) Assert.Skip("Junction/directory symlink creation is unavailable.");
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
    }

    private sealed class ToolHarness : IDisposable
    {
        public static readonly string[] AllReadTools =
        [
            "call_plugin_tool", "get_canvas_summary", "get_timeline", "list_plugin_tools", "list_projects",
            "read_workspace_file", "recall",
        ];
        public static readonly string[] AllTools =
        [
            "add_timeline_asset", "call_external_mcp_tool", "call_plugin_tool", "cancel_task", "create_text_node",
            "get_canvas_summary", "get_task_status", "get_timeline", "list_external_mcp_tools", "list_plugin_tools",
            "list_projects", "read_workspace_file", "recall", "set_timeline_audio", "start_agent_task",
            "start_delegation_task", "start_media_generation", "start_timeline_export", "update_text_node",
            "write_workspace_file",
        ];

        public ToolHarness()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-read-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Settings = new McpServerSettings
            {
                Enabled = true,
                Port = 0,
                Token = ValidToken,
                EnabledTools = [.. AllReadTools],
            };
            AppSettings = new AppSettings { McpServer = Settings };
            SettingsStore = new McpServerSettingsStore(AppSettings);
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            Catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
            PluginGateway = new PluginToolGateway(
                Catalog, new McpRedactorFactory(new McpConfigurationStore(AppSettings)));
            PluginToolService = new ExternalPluginToolService(Catalog, PluginGateway, Automation);
            var httpContext = new DefaultHttpContext();
            httpContext.Items[McpAuthMiddleware.ClientIdHashKey] = "client-hash";
            httpContext.Items[McpAuthMiddleware.ClientIpKey] = "127.0.0.1";
            Tools = new ExternalMcpTools(
                SettingsStore,
                Projects,
                new HttpContextAccessor { HttpContext = httpContext },
                Automation,
                pluginToolService: PluginToolService);
        }

        public string Root { get; }
        public ProjectStore Projects { get; }
        public McpServerSettings Settings { get; }
        public AppSettings AppSettings { get; }
        public McpServerSettingsStore SettingsStore { get; }
        public AutomationManager Automation { get; }
        public PluginCatalog Catalog { get; }
        public PluginToolGateway PluginGateway { get; }
        public ExternalPluginToolService PluginToolService { get; }
        public ExternalMcpTools Tools { get; }

        public string ProjectDirectory(string name) => Path.Combine(Projects.RootDirectory, name);

        public void CreateProject(string name) => Directory.CreateDirectory(ProjectDirectory(name));

        public void Allow(params string[] names) => Settings.Projects = names
            .Select(name => new McpProjectPermission { ProjectName = name, Read = true })
            .ToList();

        public async Task SeedReadProjectAsync(string name)
        {
            CreateProject(name);
            var directory = ProjectDirectory(name);
            await File.WriteAllTextAsync(Path.Combine(directory, "canvas.json"),
                "{\"nodes\":[{\"id\":\"node-1\",\"type\":0,\"x\":12,\"y\":34,\"data\":{\"textContent\":\"hello-from-canvas\"}}],\"edges\":[]}");
            await File.WriteAllTextAsync(Path.Combine(directory, "memory.json"), "{\"favorite\":\"green\"}");
            await File.WriteAllTextAsync(Path.Combine(directory, "notes.txt"), "readable-content");
            await File.WriteAllTextAsync(Path.Combine(directory, "timeline.json"),
                "{\"videoClips\":[{\"id\":\"clip-1\",\"assetPath\":\"assets/a.png\",\"duration\":4,\"order\":0,\"start\":0}],\"audioClip\":null}");
        }

        public ExternalCallAuditStore CreateWorkspaceAuditStore() => new(
            new WorkspaceFiles(Root), [ValidToken, ConfiguredSecret]);

        public ExternalCallAuditStore CreateProjectAuditStore(string projectName) => new(
            new WorkspaceFiles(ProjectDirectory(projectName)), [ValidToken, ConfiguredSecret]);

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
