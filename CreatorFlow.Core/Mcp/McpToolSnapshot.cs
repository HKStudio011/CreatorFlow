using Microsoft.Extensions.AI;

namespace CreatorFlow.Core.Mcp;

/// <summary>Contains the immutable MCP tool selection and policy diagnostics for one agent run.</summary>
public sealed record McpToolSnapshot(
    IReadOnlyList<AITool> Tools,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ExcludedTools,
    IReadOnlyList<string> Failures);
