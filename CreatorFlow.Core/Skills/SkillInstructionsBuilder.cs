using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Mcp;

namespace CreatorFlow.Core.Skills;

/// <summary>Builds deterministic parent-agent instructions and tool allowlists from skills.</summary>
public static class SkillInstructionsBuilder
{
    private static readonly string[] ToolOrder =
    [
        "create_text_node",
        "update_text_node",
        "get_canvas_summary",
        "read_workspace_file",
        "write_workspace_file",
        "remember",
        "recall",
        "delegate_task",
    ];

    private static readonly HashSet<string> KnownTools = new(ToolOrder, StringComparer.Ordinal);

    internal static string KnownToolList { get; } = string.Join(", ", ToolOrder);

    internal static bool IsKnownTool(string? tool) =>
        tool is not null && (KnownTools.Contains(tool) || McpToolNaming.IsValidExposedId(tool));

    /// <summary>
    /// Appends non-empty skill instructions to <see cref="AgentInstructions.Parent"/> in skill id order.
    /// Null skills and null or empty instruction content are ignored.
    /// </summary>
    public static string BuildInstructions(IEnumerable<SkillDefinition>? skills)
    {
        if (skills is null) return AgentInstructions.Parent;

        var parts = new List<string> { AgentInstructions.Parent };
        foreach (var skill in skills
            .Where(skill => skill is not null && !string.IsNullOrEmpty(skill.Instructions))
            .OrderBy(skill => skill.Id, StringComparer.Ordinal))
        {
            parts.Add(skill.Instructions);
        }

        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// Returns built-ins in legacy order followed by distinct valid MCP ids in Ordinal order.
    /// Null skills, null tool lists, and unknown tool names are ignored.
    /// </summary>
    public static IReadOnlyList<string> BuildTools(IEnumerable<SkillDefinition>? skills)
    {
        if (skills is null) return [];

        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var skill in skills)
        {
            if (skill?.Tools is null) continue;
            foreach (var tool in skill.Tools)
            {
                if (tool is not null) requested.Add(tool);
            }
        }

        return ToolOrder.Where(requested.Contains)
            .Concat(requested.Where(McpToolNaming.IsValidExposedId).Order(StringComparer.Ordinal))
            .ToArray();
    }
}
