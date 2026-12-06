using Microsoft.Extensions.AI;

namespace CreatorFlow.Core.Agents;

/// <summary>Creates the registered parent-agent tools selected by a skill allowlist.</summary>
public static class AgentTooling
{
    private delegate AITool ToolFactory(
        CanvasTools canvasTools,
        WorkspaceTools workspaceTools,
        MemoryTools memoryTools,
        DelegateTools? delegateTools);

    private sealed record ToolRegistration(string Name, ToolFactory Create);

    private static readonly ToolRegistration[] Registry =
    [
        new("create_text_node", static (canvas, _, _, _) =>
            AIFunctionFactory.Create(canvas.CreateTextNode, name: "create_text_node")),
        new("update_text_node", static (canvas, _, _, _) =>
            AIFunctionFactory.Create(canvas.UpdateTextNode, name: "update_text_node")),
        new("get_canvas_summary", static (canvas, _, _, _) =>
            AIFunctionFactory.Create(canvas.GetCanvasSummary, name: "get_canvas_summary")),
        new("read_workspace_file", static (_, workspace, _, _) =>
            AIFunctionFactory.Create(workspace.ReadWorkspaceFile, name: "read_workspace_file")),
        new("write_workspace_file", static (_, workspace, _, _) =>
            AIFunctionFactory.Create(workspace.WriteWorkspaceFile, name: "write_workspace_file")),
        new("remember", static (_, _, memory, _) =>
            AIFunctionFactory.Create(memory.Remember, name: "remember")),
        new("recall", static (_, _, memory, _) =>
            AIFunctionFactory.Create(memory.Recall, name: "recall")),
        new("delegate_task", static (_, _, _, delegateTools) =>
            AIFunctionFactory.Create(delegateTools!.DelegateTask, name: "delegate_task")),
    ];

    /// <summary>Gets all registered tool names in their stable legacy order.</summary>
    public static IReadOnlyList<string> RegisteredToolNames { get; } =
        Array.AsReadOnly(Registry.Select(registration => registration.Name).ToArray());

    /// <summary>
    /// Creates distinct known tools in registry order. Unknown names are ignored, and
    /// <c>delegate_task</c> is omitted when no <paramref name="delegateTools"/> is supplied.
    /// </summary>
    public static List<AITool> CreateTools(
        CanvasTools canvasTools,
        WorkspaceTools workspaceTools,
        MemoryTools memoryTools,
        DelegateTools? delegateTools,
        IEnumerable<string> allowedTools)
    {
        ArgumentNullException.ThrowIfNull(canvasTools);
        ArgumentNullException.ThrowIfNull(workspaceTools);
        ArgumentNullException.ThrowIfNull(memoryTools);
        ArgumentNullException.ThrowIfNull(allowedTools);

        var allowed = new HashSet<string>(allowedTools, StringComparer.Ordinal);
        var tools = new List<AITool>();
        foreach (var registration in Registry)
        {
            if (!allowed.Contains(registration.Name)) continue;
            if (registration.Name == "delegate_task" && delegateTools is null) continue;
            tools.Add(registration.Create(canvasTools, workspaceTools, memoryTools, delegateTools));
        }

        return tools;
    }
}
