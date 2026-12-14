using System.Net.Http.Headers;
using System.Text.Json;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class ExternalMcpToolServiceTests
{
    private const string ProjectName = "project-a";
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string DummySecret = "DUMMY-EXTERNAL-MCP-SECRET-8f42";
    private const string RotatedSecret = "DUMMY-ROTATED-MCP-SECRET-71bc";

    [Fact]
    public void Configuration_ExternalListsDefaultEmptyDoNotInheritAndAreDeepCloned()
    {
        using var harness = new ExternalToolHarness();
        var exposedId = McpToolNaming.Create("alpha", "read_item");
        var definition = harness.NewDefinition(
            new DiscoveredTool("read_item", McpExternalExecutionKind.ReadOnly));
        definition.EnabledTools = [exposedId];
        definition.ExternalAllowedTools = null!;
        definition.TrustedReadOnlyTools = null!;
        definition.DestructiveAllowedTools = null!;

        Assert.Empty(new McpServerDefinition().ExternalAllowedTools);
        Assert.Empty(new McpServerDefinition().TrustedReadOnlyTools);
        Assert.Empty(new McpServerDefinition().DestructiveAllowedTools);
        harness.Store.Save(definition);
        var saved = harness.Store.GetRequired("alpha");
        Assert.Empty(saved.ExternalAllowedTools);
        Assert.Empty(saved.TrustedReadOnlyTools);
        Assert.Empty(saved.DestructiveAllowedTools);

        saved.EnabledTools.Add(McpToolNaming.Create("alpha", "other"));
        saved.ExternalAllowedTools.Add(exposedId);
        saved.TrustedReadOnlyTools.Add(exposedId);
        saved.DestructiveAllowedTools.Add(exposedId);
        var reread = harness.Store.GetRequired("alpha");
        Assert.Equal([exposedId], reread.EnabledTools);
        Assert.Empty(reread.ExternalAllowedTools);
        Assert.Empty(reread.TrustedReadOnlyTools);
        Assert.Empty(reread.DestructiveAllowedTools);
    }

    [Theory]
    [InlineData("external")]
    [InlineData("trusted")]
    [InlineData("destructive")]
    public void Configuration_ExternalListsRejectInvalidOrDuplicateIds(string list)
    {
        using var harness = new ExternalToolHarness();
        var definition = harness.NewDefinition(
            new DiscoveredTool("read_item", McpExternalExecutionKind.ReadOnly));
        var invalid = McpToolNaming.Create("other", "read_item");
        if (list == "external") definition.ExternalAllowedTools = [invalid, invalid];
        else if (list == "trusted") definition.TrustedReadOnlyTools = [invalid, invalid];
        else definition.DestructiveAllowedTools = [invalid, invalid];

        Assert.Throws<ArgumentException>(() => harness.Store.Save(definition));
    }

    [Fact]
    public void Policy_ProcessClassificationOverridesReadOnlyMetadataAndUnknownDefaultsDenied()
    {
        var client = new FakeMcpClient();
        var process = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("run_shell", McpExternalExecutionKind.ReadOnly));
        var code = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("execute_code", McpExternalExecutionKind.ReadOnly));
        var destructive = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("delete_record", McpExternalExecutionKind.Destructive));
        var readOnly = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("read_item", McpExternalExecutionKind.ReadOnly));
        var unknown = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("mystery", McpExternalExecutionKind.Destructive, Annotate: false));
        var camelShell = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("runShell", McpExternalExecutionKind.ReadOnly));
        var camelCode = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("executeCode", McpExternalExecutionKind.ReadOnly));
        var camelDelete = ExternalToolHarness.CreateTool(client,
            new DiscoveredTool("deleteRecord", McpExternalExecutionKind.ReadOnly));

        Assert.Equal(McpExternalExecutionKind.ProcessExecution, ExternalMcpToolPolicy.Classify(process));
        Assert.Equal(McpExternalExecutionKind.ProcessExecution, ExternalMcpToolPolicy.Classify(code));
        Assert.Equal(McpExternalExecutionKind.ProcessExecution, ExternalMcpToolPolicy.Classify(camelShell));
        Assert.Equal(McpExternalExecutionKind.ProcessExecution, ExternalMcpToolPolicy.Classify(camelCode));
        Assert.Equal(McpExternalExecutionKind.Destructive, ExternalMcpToolPolicy.Classify(destructive));
        Assert.Equal(McpExternalExecutionKind.Destructive, ExternalMcpToolPolicy.Classify(camelDelete));
        Assert.Equal(McpExternalExecutionKind.ReadOnly, ExternalMcpToolPolicy.Classify(readOnly));
        Assert.Equal(McpExternalExecutionKind.ProcessExecution, ExternalMcpToolPolicy.Classify(unknown));
    }

    [Fact]
    public void Policy_ReadOnlyIsDeniedWithoutTrustedReadOnlyGrant()
    {
        const string exposedId = "mcp__alpha__read_item";
        var server = new McpServerDefinition
        {
            Enabled = true,
            EnabledTools = [exposedId],
            ExternalAllowedTools = [exposedId],
            DestructiveAllowedTools = [exposedId],
        };
        var permission = new McpProjectPermission { Read = true, ExternalMcp = true };

        Assert.False(ExternalMcpToolPolicy.IsAllowed(
            server, exposedId, McpExternalExecutionKind.ReadOnly, permission));
        server.TrustedReadOnlyTools = [exposedId];
        server.DestructiveAllowedTools = [];
        Assert.True(ExternalMcpToolPolicy.IsAllowed(
            server, exposedId, McpExternalExecutionKind.ReadOnly, permission));
        Assert.False(ExternalMcpToolPolicy.IsAllowed(
            server, exposedId, McpExternalExecutionKind.ProcessExecution, permission));
        server.TrustedReadOnlyTools = null!;
        Assert.False(ExternalMcpToolPolicy.IsAllowed(
            server, exposedId, McpExternalExecutionKind.ReadOnly, permission));
    }

    [Theory]
    [InlineData("server-off", "delete_record", "tool_disabled")]
    [InlineData("tool-off", "delete_record", "tool_disabled")]
    [InlineData("external-off", "delete_record", "tool_disabled")]
    [InlineData("trusted-readonly-off", "read_item", "tool_disabled")]
    [InlineData("project-off", "delete_record", "project_not_allowed")]
    [InlineData("destructive-off", "delete_record", "tool_disabled")]
    [InlineData("shell", "run_shell", "tool_disabled")]
    [InlineData("process", "spawn_process", "tool_disabled")]
    [InlineData("code", "execute_code", "tool_disabled")]
    [InlineData("ambiguous", "mystery", "tool_disabled")]
    [InlineData("compact-shell", "runshell", "tool_disabled")]
    [InlineData("compact-command", "executecommand", "tool_disabled")]
    public async Task CallExternalMcpTool_DenialsReturn403WithoutOutboundCall(
        string mode,
        string toolName,
        string reason)
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        harness.ApplyDenial(mode);

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            toolName,
            Args("{\"text\":\"approved\"}"),
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        Assert.Equal(reason, error.Reason);
        Assert.Equal(0, harness.Client("alpha").CallCount);
        var auditStore = mode == "project-off" ? harness.WorkspaceExternalAudits() : harness.ExternalAudits();
        var audit = Assert.Single(await auditStore.ListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(ExternalCallAuditStatus.Denied, audit.Status);
    }

    [Fact]
    public async Task CallExternalMcpTool_DestructiveNonShellWithAllFlagsInvokesOriginalToolWithoutRewrite()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        string? outboundArguments = null;
        harness.Client("alpha").Handler = (request, _) =>
        {
            outboundArguments = request.Params?["arguments"]?.ToJsonString();
            return Task.FromResult(McpPolicyToolTests.TextResult("deleted"));
        };

        var result = await harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "delete_record",
            Args("{\"text\":\"approved\",\"count\":2}"),
            TestContext.Current.CancellationToken);

        Assert.Contains("deleted", result, StringComparison.Ordinal);
        Assert.Equal(1, harness.Client("alpha").CallCount);
        Assert.Equal("delete_record", Assert.Single(harness.Client("alpha").RequestedNames));
        Assert.NotNull(outboundArguments);
        using var arguments = JsonDocument.Parse(outboundArguments);
        Assert.Equal("approved", arguments.RootElement.GetProperty("text").GetString());
        Assert.Equal(2, arguments.RootElement.GetProperty("count").GetInt32());
        var audit = Assert.Single(await harness.ExternalAudits().ListAsync(TestContext.Current.CancellationToken));
        Assert.Equal("alpha", audit.ExternalServerId);
        Assert.Equal("delete_record", audit.ExternalToolName);
        Assert.True(audit.DurationMs >= 0);
        Assert.True(audit.ArgumentsPreview.Length <= 4_000);
        Assert.True(audit.ResultPreview.Length <= 4_000);
    }

    [Fact]
    public async Task CallExternalMcpTool_ReadOnlyDoesNotNeedDestructiveFlag()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();

        var result = await harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "read_item",
            Args("{\"text\":\"approved\"}"),
            TestContext.Current.CancellationToken);

        Assert.Contains("ok", result, StringComparison.Ordinal);
        Assert.Equal(1, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"text\":42}")]
    [InlineData("{\"text\":\"ok\",\"extra\":true}")]
    [InlineData("[]")]
    public async Task CallExternalMcpTool_InvalidSchemaReturns422WithoutOutboundCall(string arguments)
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "delete_record",
            Args(arguments),
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("invalid_tool_arguments", error.Reason);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("{\"type\":\"array\"}")]
    public async Task CallExternalMcpTool_NonObjectRootSchema_Returns422WithoutOutbound(string rootSchema)
    {
        await using var harness = new ExternalToolHarness();
        harness.AddServer(new DiscoveredTool(
            "read_item",
            McpExternalExecutionKind.ReadOnly,
            InputSchemaJson: rootSchema));

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args("[]"), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("nested")]
    public async Task CallExternalMcpTool_UnsupportedKeywordAnywhereInSchema_Returns422WithoutOutbound(
        string unsupportedLocation)
    {
        await using var harness = new ExternalToolHarness();
        var schema = unsupportedLocation == "anyOf"
            ? """
              {
                "type":"object",
                "anyOf":[
                  {"type":"object"},
                  {"type":"object","unsupportedKeyword":true}
                ]
              }
              """
            : """
              {
                "type":"object",
                "properties":{
                  "optional":{"type":"array","items":{"type":"string","unsupportedKeyword":true}}
                }
              }
              """;
        harness.AddServer(new DiscoveredTool(
            "read_item",
            McpExternalExecutionKind.ReadOnly,
            InputSchemaJson: schema));

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args("{}"), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("numeric", "{\"values\":[1,1.0]}")]
    [InlineData("object", "{\"values\":[{\"a\":1,\"b\":2},{\"b\":2,\"a\":1}]}")]
    public async Task CallExternalMcpTool_SemanticDuplicateArrayItems_Returns422WithoutOutbound(
        string duplicateKind,
        string arguments)
    {
        await using var harness = new ExternalToolHarness();
        var itemSchema = duplicateKind == "numeric" ? "{\"type\":\"number\"}" : "{\"type\":\"object\"}";
        harness.AddServer(new DiscoveredTool(
            "read_item",
            McpExternalExecutionKind.ReadOnly,
            InputSchemaJson: """
                {
                  "type":"object",
                  "properties":{"values":{"type":"array","items":__ITEM_SCHEMA__,"uniqueItems":true}},
                  "required":["values"],
                  "additionalProperties":false
                }
                """.Replace("__ITEM_SCHEMA__", itemSchema)));

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args(arguments), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Fact]
    public void Policy_ValidateArguments_HonorsCancellationBeforeMatching()
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"values":{"type":"array","uniqueItems":true}}}
            """);
        using var arguments = JsonDocument.Parse("{\"values\":[0,1]}");

        Assert.Throws<OperationCanceledException>(() => ExternalMcpToolPolicy.ValidateArguments(
            schema.RootElement,
            arguments.RootElement,
            new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task CallExternalMcpTool_ArrayAbove256Items_Returns422BeforeUniquenessOrOutbound()
    {
        await using var harness = new ExternalToolHarness();
        AddNumericTool(harness, "{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"uniqueItems\":true}");
        var arguments = Args(JsonSerializer.Serialize(new { payload = Enumerable.Range(0, 257) }));

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", arguments, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal("invalid_tool_arguments", error.Reason);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("integer", "{\"count\":1.0000000001}")]
    [InlineData("multiple", "{\"value\":0.25000000001}")]
    public async Task CallExternalMcpTool_FractionalIntegerOrMultiple_Returns422WithoutOutbound(
        string numericKind,
        string arguments)
    {
        await using var harness = new ExternalToolHarness();
        var propertySchema = numericKind == "integer"
            ? "\"count\":{\"type\":\"integer\"}"
            : "\"value\":{\"type\":\"number\",\"multipleOf\":0.25}";
        var required = numericKind == "integer" ? "count" : "value";
        harness.AddServer(new DiscoveredTool(
            "read_item",
            McpExternalExecutionKind.ReadOnly,
            InputSchemaJson: """
                {
                  "type":"object",
                  "properties":{__PROPERTY_SCHEMA__},
                  "required":["__REQUIRED__"],
                  "additionalProperties":false
                }
                """.Replace("__PROPERTY_SCHEMA__", propertySchema).Replace("__REQUIRED__", required)));

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args(arguments), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("const", "{\"payload\":{\"b\":2,\"a\":1}}")]
    [InlineData("enum", "{\"payload\":{\"b\":2,\"a\":1}}")]
    [InlineData("numeric-const", "{\"payload\":1}")]
    public async Task CallExternalMcpTool_ConstAndEnum_UseRecursiveJsonValueEquality(
        string equalityKind,
        string arguments)
    {
        await using var harness = new ExternalToolHarness();
        var propertySchema = equalityKind switch
        {
            "const" => "{\"const\":{\"a\":1,\"b\":2}}",
            "enum" => "{\"enum\":[{\"a\":1,\"b\":2},{\"x\":0}]}",
            _ => "{\"const\":1.0}",
        };
        harness.AddServer(new DiscoveredTool(
            "read_item",
            McpExternalExecutionKind.ReadOnly,
            InputSchemaJson: """
                {
                  "type":"object",
                  "properties":{"payload":__PROPERTY_SCHEMA__},
                  "required":["payload"],
                  "additionalProperties":false
                }
                """.Replace("__PROPERTY_SCHEMA__", propertySchema)));

        _ = await harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args(arguments), TestContext.Current.CancellationToken);

        Assert.Equal(1, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("{\"const\":0}", "{\"payload\":1e-29}")]
    [InlineData("{\"enum\":[0]}", "{\"payload\":1e-29}")]
    [InlineData("{\"const\":0.10000000000000000000000000001}", "{\"payload\":0.1}")]
    [InlineData("{\"enum\":[0.10000000000000000000000000001]}", "{\"payload\":0.1}")]
    [InlineData("{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"uniqueItems\":true}", "{\"payload\":[1e-29,1e-29]}")]
    [InlineData("{\"type\":\"integer\"}", "{\"payload\":1e-29}")]
    [InlineData("{\"type\":\"integer\"}", "{\"payload\":1.00000000000000000000000000001}")]
    [InlineData("{\"minimum\":0}", "{\"payload\":-1e-29}")]
    [InlineData("{\"maximum\":0}", "{\"payload\":1e-29}")]
    [InlineData("{\"minimum\":1.00000000000000000000000000001}", "{\"payload\":1}")]
    [InlineData("{\"maximum\":0.99999999999999999999999999999}", "{\"payload\":1}")]
    [InlineData("{\"exclusiveMinimum\":0}", "{\"payload\":-1e-29}")]
    [InlineData("{\"exclusiveMaximum\":0}", "{\"payload\":1e-29}")]
    [InlineData("{\"multipleOf\":0.10000000000000000000000000001}", "{\"payload\":0.1}")]
    public async Task CallExternalMcpTool_NumericUnderflowOrRounding_Returns422WithoutOutbound(
        string propertySchema,
        string arguments)
    {
        await using var harness = new ExternalToolHarness();
        AddNumericTool(harness, propertySchema);

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args(arguments), TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error.StatusCode);
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Theory]
    [InlineData("{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"uniqueItems\":true}", "{\"payload\":[0,1e-29]}")]
    [InlineData("{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"uniqueItems\":true}", "{\"payload\":[0.1,0.10000000000000000000000000001]}")]
    [InlineData("{\"multipleOf\":1e-29}", "{\"payload\":2e-29}")]
    [InlineData("{\"exclusiveMinimum\":0}", "{\"payload\":1e-29}")]
    [InlineData("{\"exclusiveMaximum\":0}", "{\"payload\":-1e-29}")]
    public async Task CallExternalMcpTool_NumericPrecision_PreservesExactValidValues(
        string propertySchema,
        string arguments)
    {
        await using var harness = new ExternalToolHarness();
        AddNumericTool(harness, propertySchema);

        _ = await harness.Tools.CallExternalMcpToolAsync(
            ProjectName, "alpha", "read_item", Args(arguments), TestContext.Current.CancellationToken);

        Assert.Equal(1, harness.Client("alpha").CallCount);
    }

    [Fact]
    public async Task CallExternalMcpTool_TimeoutCancelsCooperativelyAndAudits()
    {
        await using var harness = new ExternalToolHarness(TimeSpan.FromMilliseconds(30));
        harness.AddDefaultServer();
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client("alpha").Handler = async (_, cancellationToken) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("Unreachable");
        };

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "read_item",
            Args("{\"text\":\"wait\"}"),
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status500InternalServerError, error.StatusCode);
        Assert.Equal("timeout", error.Reason);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var audit = Assert.Single(await harness.ExternalAudits().ListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(ExternalCallAuditStatus.Error, audit.Status);
        Assert.DoesNotContain("TaskCanceledException", audit.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallExternalMcpTool_ResultAndAuditsAreRedactedAndBounded()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        harness.Client("alpha").Handler = (_, _) => Task.FromResult(
            McpPolicyToolTests.TextResult($"token={DummySecret} " + new string('x', 5_000)));

        var result = await harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "read_item",
            Args("{\"text\":\"approved\"}"),
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain(DummySecret, result, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", result, StringComparison.Ordinal);
        Assert.True(result.Length <= 4_000);
        var rawAudits = await harness.ReadAllAuditRawAsync();
        Assert.DoesNotContain(DummySecret, rawAudits, StringComparison.Ordinal);
        var audit = Assert.Single(await harness.ExternalAudits().ListAsync(TestContext.Current.CancellationToken));
        Assert.True(audit.ResultPreview.Length <= 4_000);
    }

    [Fact]
    public async Task CallExternalMcpTool_ErrorAndAuditsNeverExposeSecretOrRawException()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        harness.Client("alpha").Handler = (_, _) =>
            throw new InvalidOperationException($"provider failed with token={DummySecret}");

        var error = await Assert.ThrowsAsync<McpToolError>(() => harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "read_item",
            Args("{\"text\":\"approved\"}"),
            TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status500InternalServerError, error.StatusCode);
        Assert.DoesNotContain(DummySecret, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", error.Message, StringComparison.Ordinal);
        var rawAudits = await harness.ReadAllAuditRawAsync();
        Assert.DoesNotContain(DummySecret, rawAudits, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", rawAudits, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListExternalMcpTools_FiltersPolicyBounds100AndRedactsMetadata()
    {
        await using var harness = new ExternalToolHarness();
        var discovered = Enumerable.Range(0, 105)
            .Select(index => new DiscoveredTool(
                $"read_{index:000}",
                McpExternalExecutionKind.ReadOnly,
                Description: index == 0 ? $"read token={DummySecret}" : "Read item"))
            .Concat(
            [
                new DiscoveredTool("run_shell", McpExternalExecutionKind.ReadOnly, DestructiveAllowed: true),
                new DiscoveredTool("delete_record", McpExternalExecutionKind.Destructive),
                new DiscoveredTool("hidden", McpExternalExecutionKind.ReadOnly, ExternalAllowed: false),
                new DiscoveredTool("client_off", McpExternalExecutionKind.ReadOnly, ClientEnabled: false),
            ])
            .ToArray();
        harness.AddServer(discovered);

        var json = await harness.Tools.ListExternalMcpToolsAsync(
            ProjectName, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(DummySecret, json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        var tools = document.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(100, tools.Length);
        Assert.Equal("read_000", tools[0].GetProperty("toolName").GetString());
        Assert.Equal("read_099", tools[^1].GetProperty("toolName").GetString());
        Assert.DoesNotContain(tools, tool => tool.GetProperty("toolName").GetString() is
            "run_shell" or "delete_record" or "hidden" or "client_off");
        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Fact]
    public async Task ExternalSnapshot_UsesOnlyToolsSelectedByPermittedSkills()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddServer(
            new DiscoveredTool("read_item", McpExternalExecutionKind.ReadOnly),
            new DiscoveredTool("other", McpExternalExecutionKind.ReadOnly));
        await harness.WriteSkillAsync("skill-a", "mcp__alpha__read_item");
        await harness.WriteSkillAsync("skill-b", "mcp__alpha__other");
        harness.SetEnabledSkills("skill-a");

        var snapshot = await harness.Gateway.CreateExternalSnapshotAsync(
            harness.Files,
            "parent-session",
            harness.CurrentPermission(),
            TestContext.Current.CancellationToken);

        Assert.Equal("mcp__alpha__read_item", Assert.Single(snapshot.Tools).Name);
        Assert.Empty(snapshot.Failures);
    }

    [Theory]
    [InlineData("server-off")]
    [InlineData("tool-off")]
    [InlineData("external-off")]
    [InlineData("trusted-readonly-off")]
    [InlineData("project-off")]
    [InlineData("destructive-off")]
    public async Task ExternalSnapshot_InvocationRechecksLivePolicyAfterRevoke(string mode)
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        var toolName = mode == "trusted-readonly-off" ? "read_item" : "delete_record";
        var exposedId = McpToolNaming.Create("alpha", toolName);
        await harness.WriteSkillAsync("skill-a", exposedId);
        harness.SetEnabledSkills("skill-a");
        var snapshot = await harness.Gateway.CreateExternalSnapshotAsync(
            harness.Files,
            "parent-session",
            harness.CurrentPermission(),
            TestContext.Current.CancellationToken);
        var tool = Assert.IsType<McpPolicyTool>(Assert.Single(
            snapshot.Tools, tool => tool.Name == exposedId));
        harness.ApplyDenial(mode);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await tool.InvokeAsync(
            new AIFunctionArguments { ["text"] = "approved" },
            TestContext.Current.CancellationToken));

        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Fact]
    public async Task ExternalSnapshot_SecretRotationBeforeInvocation_RedactsOldAndCurrentValuesInRawAudit()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        await harness.WriteSkillAsync("skill-a", "mcp__alpha__read_item");
        harness.SetEnabledSkills("skill-a");
        var snapshot = await harness.Gateway.CreateExternalSnapshotAsync(
            harness.Files,
            "parent-session",
            harness.CurrentPermission(),
            TestContext.Current.CancellationToken);
        var tool = Assert.IsType<McpPolicyTool>(Assert.Single(snapshot.Tools));
        var rotated = harness.Store.GetRequired("alpha");
        rotated.Environment!["DUMMY_SECRET"] = RotatedSecret;
        harness.Store.Save(rotated);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await tool.InvokeAsync(
            new AIFunctionArguments { ["text"] = $"old={DummySecret}; new={RotatedSecret}" },
            TestContext.Current.CancellationToken));

        Assert.Equal(0, harness.Client("alpha").CallCount);
        var directory = Path.Combine(harness.Files.RootDirectory, "mcpCalls");
        var raw = await File.ReadAllTextAsync(
            Assert.Single(Directory.GetFiles(directory, "*.json")),
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain(DummySecret, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(RotatedSecret, raw, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", raw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "project-read-off")]
    [InlineData(false, "project-off")]
    [InlineData(false, "skill-off")]
    [InlineData(true, "project-read-off")]
    [InlineData(true, "project-off")]
    [InlineData(true, "skill-off")]
    public async Task ExternalSnapshot_ProjectAndSkillRevocation_FailsClosedOnBothConstructionPaths(
        bool useLiveSettings,
        string mode)
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        await harness.WriteSkillAsync("skill-a", "mcp__alpha__delete_record");
        harness.SetEnabledSkills("skill-a");
        var gateway = useLiveSettings
            ? harness.Gateway
            : new McpToolGateway(harness.Store, harness.Manager);
        var snapshot = await gateway.CreateExternalSnapshotAsync(
            harness.Files,
            "parent-session",
            harness.CurrentPermission(),
            TestContext.Current.CancellationToken);
        var tool = snapshot.Tools.SingleOrDefault(tool => tool.Name == "mcp__alpha__delete_record");
        if (useLiveSettings) Assert.NotNull(tool);
        harness.ApplyDenial(mode);

        if (tool is not null)
        {
            await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await ((AIFunction)tool).InvokeAsync(
                new AIFunctionArguments { ["text"] = "approved" },
                TestContext.Current.CancellationToken));
        }

        Assert.Equal(0, harness.Client("alpha").CallCount);
    }

    [Fact]
    public async Task CallExternalMcpTool_WaitsForSharedAutomationLease()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        var lease = await harness.Automation.AcquireAgentRunLockAsync(TestContext.Current.CancellationToken);
        var pending = harness.Tools.CallExternalMcpToolAsync(
            ProjectName,
            "alpha",
            "read_item",
            Args("{\"text\":\"lease\"}"),
            TestContext.Current.CancellationToken);

        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, harness.Client("alpha").CallCount);
        lease.Dispose();
        var result = await pending;

        Assert.Contains("ok", result, StringComparison.Ordinal);
        Assert.Equal(1, harness.Client("alpha").CallCount);
    }

    [Fact]
    public async Task Host_ExposesExternalToolsAndStopDoesNotDisposeSharedGateway()
    {
        await using var harness = new ExternalToolHarness();
        harness.AddDefaultServer();
        harness.Settings.McpServer!.Port = 0;
        await using var host = new McpServerHost(
            harness.SettingsStore,
            harness.Projects,
            harness.Automation,
            new McpCertificateManager(),
            allowEphemeralPort: true,
            appSettings: harness.Settings,
            mcpToolGateway: harness.Gateway);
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

        var hostedTools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Contains(hostedTools, tool => tool.Name == "list_external_mcp_tools");
        Assert.Contains(hostedTools, tool => tool.Name == "call_external_mcp_tool");
        var listed = await client.CallToolAsync(
            "list_external_mcp_tools",
            new Dictionary<string, object?> { ["projectName"] = ProjectName },
            cancellationToken: timeout.Token);
        Assert.NotEqual(true, listed.IsError);
        Assert.Contains("read_item", Text(listed), StringComparison.Ordinal);
        Assert.DoesNotContain("run_shell", Text(listed), StringComparison.Ordinal);
        var called = await client.CallToolAsync(
            "call_external_mcp_tool",
            new Dictionary<string, object?>
            {
                ["projectName"] = ProjectName,
                ["serverId"] = "alpha",
                ["toolName"] = "read_item",
                ["arguments"] = Args("{\"text\":\"http\"}"),
            },
            cancellationToken: timeout.Token);
        Assert.NotEqual(true, called.IsError);
        Assert.Contains("ok", Text(called), StringComparison.Ordinal);
        Assert.Equal(1, harness.Client("alpha").CallCount);

        await host.StopAsync();
        _ = await harness.Service.CallAsync(
            harness.Files,
            ProjectName,
            "alpha",
            "read_item",
            Args("{\"text\":\"after-stop\"}"),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, harness.Client("alpha").CallCount);
    }

    private static void AddNumericTool(ExternalToolHarness harness, string propertySchema) =>
        harness.AddServer(new DiscoveredTool(
            "read_item",
            McpExternalExecutionKind.ReadOnly,
            InputSchemaJson: """
                {
                  "type":"object",
                  "properties":{"payload":__PROPERTY_SCHEMA__},
                  "required":["payload"],
                  "additionalProperties":false
                }
                """.Replace("__PROPERTY_SCHEMA__", propertySchema)));

    private static string Text(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text ?? "";

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed record DiscoveredTool(
        string Name,
        McpExternalExecutionKind Kind,
        bool ClientEnabled = true,
        bool ExternalAllowed = true,
        bool TrustedReadOnly = true,
        bool DestructiveAllowed = false,
        bool Annotate = true,
        string Description = "Test tool",
        string? InputSchemaJson = null);

    private sealed class ExternalToolHarness : IAsyncDisposable, IDisposable
    {
        private readonly Dictionary<string, FakeMcpClient> _clients = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DiscoveredTool[]> _discovered = new(StringComparer.Ordinal);

        public ExternalToolHarness(TimeSpan? callTimeout = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-external-tools-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Projects = new ProjectStore(Path.Combine(Root, "workspaces"));
            Directory.CreateDirectory(Path.Combine(Projects.RootDirectory, ProjectName));
            Files = new WorkspaceFiles(Path.Combine(Projects.RootDirectory, ProjectName));
            Settings = new AppSettings
            {
                McpServer = new McpServerSettings
                {
                    Enabled = true,
                    Port = 8765,
                    Token = ValidToken,
                    EnabledTools = ["list_external_mcp_tools", "call_external_mcp_tool"],
                    Projects =
                    [
                        new McpProjectPermission
                        {
                            ProjectName = ProjectName,
                            Read = true,
                            ExternalMcp = true,
                        },
                    ],
                },
            };
            Store = new McpConfigurationStore(Settings);
            SettingsStore = new McpServerSettingsStore(Settings);
            Factory = new MutableSessionFactory(this);
            Manager = new McpConnectionManager(Store, Factory);
            Gateway = new McpToolGateway(Store, Manager, SettingsStore);
            Automation = new AutomationManager(Projects, new ExternalMcpUnusedChatClient());
            Service = callTimeout is null
                ? new ExternalMcpToolService(Gateway, SettingsStore, Automation)
                : new ExternalMcpToolService(Gateway, SettingsStore, Automation, callTimeout.Value);
            var httpContext = new DefaultHttpContext();
            httpContext.Items[McpAuthMiddleware.ClientIdHashKey] = "client-hash";
            httpContext.Items[McpAuthMiddleware.ClientIpKey] = "127.0.0.1";
            Tools = new ExternalMcpTools(
                SettingsStore,
                Projects,
                new HttpContextAccessor { HttpContext = httpContext },
                Automation,
                externalToolService: Service,
                appSettings: Settings);
        }

        public string Root { get; }
        public WorkspaceFiles Files { get; }
        public ProjectStore Projects { get; }
        public AppSettings Settings { get; }
        public McpConfigurationStore Store { get; }
        public McpServerSettingsStore SettingsStore { get; }
        public MutableSessionFactory Factory { get; }
        public McpConnectionManager Manager { get; }
        public McpToolGateway Gateway { get; }
        public AutomationManager Automation { get; }
        public ExternalMcpToolService Service { get; }
        public ExternalMcpTools Tools { get; }

        public McpServerDefinition NewDefinition(params DiscoveredTool[] tools) => new()
        {
            Id = "alpha",
            Name = "alpha",
            Enabled = true,
            Transport = McpTransportType.Stdio,
            Command = "unused",
            Environment = new Dictionary<string, string> { ["DUMMY_SECRET"] = DummySecret },
            EnabledTools = tools.Where(tool => tool.ClientEnabled)
                .Select(tool => McpToolNaming.Create("alpha", tool.Name)).ToList(),
            ExternalAllowedTools = tools.Where(tool => tool.ExternalAllowed)
                .Select(tool => McpToolNaming.Create("alpha", tool.Name)).ToList(),
            TrustedReadOnlyTools = tools.Where(tool => tool.TrustedReadOnly)
                .Select(tool => McpToolNaming.Create("alpha", tool.Name)).ToList(),
            DestructiveAllowedTools = tools.Where(tool => tool.DestructiveAllowed)
                .Select(tool => McpToolNaming.Create("alpha", tool.Name)).ToList(),
        };

        public void AddServer(params DiscoveredTool[] tools)
        {
            Store.Save(NewDefinition(tools));
            _clients["alpha"] = new FakeMcpClient();
            _discovered["alpha"] = tools;
        }

        public void AddDefaultServer() => AddServer(
            new DiscoveredTool("read_item", McpExternalExecutionKind.ReadOnly),
            new DiscoveredTool("delete_record", McpExternalExecutionKind.Destructive, DestructiveAllowed: true),
            new DiscoveredTool("run_shell", McpExternalExecutionKind.ReadOnly, DestructiveAllowed: true),
            new DiscoveredTool("spawn_process", McpExternalExecutionKind.ReadOnly, DestructiveAllowed: true),
            new DiscoveredTool("execute_code", McpExternalExecutionKind.ReadOnly, DestructiveAllowed: true),
            new DiscoveredTool("mystery", McpExternalExecutionKind.Destructive, DestructiveAllowed: true, Annotate: false),
            new DiscoveredTool("runshell", McpExternalExecutionKind.ReadOnly, DestructiveAllowed: true),
            new DiscoveredTool("executecommand", McpExternalExecutionKind.ReadOnly, DestructiveAllowed: true));

        public FakeMcpClient Client(string id) => _clients[id];

        public IReadOnlyList<McpClientTool> ListTools(string id) => _discovered[id]
            .Select(tool => CreateTool(_clients[id], tool)).ToArray();

        public static McpClientTool CreateTool(FakeMcpClient client, DiscoveredTool discovered)
        {
            var annotations = discovered.Annotate
                ? new ToolAnnotations
                {
                    ReadOnlyHint = discovered.Kind == McpExternalExecutionKind.ReadOnly,
                    DestructiveHint = discovered.Kind == McpExternalExecutionKind.Destructive,
                }
                : null;
            return new McpClientTool(client, new Tool
            {
                Name = discovered.Name,
                Description = discovered.Description,
                Annotations = annotations,
                InputSchema = JsonDocument.Parse(discovered.InputSchemaJson ?? """
                    {
                      "type":"object",
                      "properties": {
                        "text": { "type":"string" },
                        "count": { "type":"integer" }
                      },
                      "required": ["text"],
                      "additionalProperties": false
                    }
                    """).RootElement.Clone(),
            });
        }

        public void ApplyDenial(string mode)
        {
            if (mode is "shell" or "process" or "code" or "ambiguous" or "compact-shell" or "compact-command") return;
            if (mode == "skill-off")
            {
                SetEnabledSkills();
                return;
            }

            if (mode is "project-off" or "project-read-off")
            {
                var settings = SettingsStore.Get();
                settings.Projects[0].ExternalMcp = false;
                if (mode == "project-read-off") settings.Projects[0].Read = false;
                SettingsStore.Save(settings);
                return;
            }

            if (mode == "server-off")
            {
                Store.SetEnabled("alpha", false);
                return;
            }

            var definition = Store.GetRequired("alpha");
            var target = mode switch
            {
                "shell" => "run_shell",
                "process" => "spawn_process",
                "code" => "execute_code",
                "trusted-readonly-off" => "read_item",
                _ => "delete_record",
            };
            var exposedId = McpToolNaming.Create("alpha", target);
            if (mode == "tool-off") definition.EnabledTools.Remove(exposedId);
            else if (mode == "external-off") definition.ExternalAllowedTools.Remove(exposedId);
            else if (mode == "trusted-readonly-off") definition.TrustedReadOnlyTools.Remove(exposedId);
            else if (mode == "destructive-off") definition.DestructiveAllowedTools.Remove(exposedId);
            else throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown denial mode");
            Store.Save(definition);
        }

        public McpProjectPermission CurrentPermission() => SettingsStore.Get().Projects.Single();

        public void SetEnabledSkills(params string[] skillIds)
        {
            var settings = SettingsStore.Get();
            settings.Projects[0].EnabledSkillIds = [.. skillIds];
            SettingsStore.Save(settings);
        }

        public async Task WriteSkillAsync(string id, string tool)
        {
            var directory = Path.Combine(Files.RootDirectory, "skills", id);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "skill.json"), JsonSerializer.Serialize(new
            {
                id,
                name = id,
                description = "Test skill",
                version = "1.0.0",
                tools = new[] { tool },
                defaultTask = "",
            }), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "instructions.md"), "Use the selected tool.", TestContext.Current.CancellationToken);
        }

        public ExternalCallAuditStore ExternalAudits() => new(Files, AuditSecrets());

        public ExternalCallAuditStore WorkspaceExternalAudits() => new(new WorkspaceFiles(Root), AuditSecrets());

        public async Task<string> ReadAllAuditRawAsync()
        {
            var parts = new List<string>();
            foreach (var directory in new[] { "mcpServerCalls", "mcpCalls" })
            {
                var path = Path.Combine(Files.RootDirectory, directory);
                if (!Directory.Exists(path)) continue;
                foreach (var file in Directory.GetFiles(path, "*.json"))
                    parts.Add(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
            }

            return string.Join('\n', parts);
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            await Automation.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }

        public void Dispose()
        {
            Manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Automation.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }

        private IEnumerable<string> AuditSecrets() =>
            [ValidToken, DummySecret];
    }

    private sealed class MutableSessionFactory(ExternalToolHarness harness) : IMcpClientSessionFactory
    {
        public Task<IMcpClientSession> ConnectAsync(
            McpServerDefinition server,
            CancellationToken cancellationToken) =>
            Task.FromResult<IMcpClientSession>(new MutableSession(() => harness.ListTools(server.Id)));
    }

    private sealed class MutableSession(Func<IReadOnlyList<McpClientTool>> tools) : IMcpClientSession
    {
        public Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(tools());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
