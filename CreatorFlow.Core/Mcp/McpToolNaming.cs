namespace CreatorFlow.Core.Mcp;

/// <summary>Creates and validates deterministic, collision-free identities for exposed MCP tools.</summary>
public static class McpToolNaming
{
    private const string Prefix = "mcp__";
    private const string Separator = "__";
    private const int MaximumExposedIdLength = 128;

    /// <summary>Creates an exposed id without renaming either the server id or original tool name.</summary>
    /// <exception cref="ArgumentException">Either identity component is invalid or the result exceeds 128 characters.</exception>
    public static string Create(string serverId, string originalToolName)
    {
        if (!IsValidServerId(serverId))
            throw new ArgumentException("MCP server id is invalid.", nameof(serverId));
        if (!IsValidOriginalToolName(originalToolName))
            throw new ArgumentException("MCP tool name is invalid.", nameof(originalToolName));

        var exposedId = Prefix + serverId + Separator + originalToolName;
        if (exposedId.Length > MaximumExposedIdLength)
            throw new ArgumentException("Exposed MCP tool id cannot exceed 128 characters.", nameof(originalToolName));

        return exposedId;
    }

    /// <summary>Returns whether a value is a valid, bounded exposed MCP tool id.</summary>
    public static bool IsValidExposedId(string? exposedId) => TryParse(exposedId, out _, out _);

    /// <summary>Extracts the server id from a valid exposed MCP tool id, or returns null.</summary>
    public static string? TryGetServerId(string? exposedId) =>
        TryParse(exposedId, out var serverId, out _) ? serverId : null;

    internal static bool IsValidServerId(string? serverId)
    {
        if (string.IsNullOrEmpty(serverId) || serverId.Length > 32) return false;
        foreach (var character in serverId)
        {
            if (character is not (>= 'a' and <= 'z') &&
                character is not (>= '0' and <= '9') &&
                character != '-')
                return false;
        }

        return true;
    }

    private static bool TryParse(string? exposedId, out string serverId, out string originalToolName)
    {
        serverId = "";
        originalToolName = "";
        if (exposedId is null || exposedId.Length > MaximumExposedIdLength ||
            !exposedId.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        var serverStart = Prefix.Length;
        var separatorIndex = exposedId.IndexOf(Separator, serverStart, StringComparison.Ordinal);
        if (separatorIndex < 0) return false;

        var originalStart = separatorIndex + Separator.Length;
        serverId = exposedId[serverStart..separatorIndex];
        originalToolName = exposedId[originalStart..];
        return IsValidServerId(serverId) && IsValidOriginalToolName(originalToolName);
    }

    private static bool IsValidOriginalToolName(string? originalToolName)
    {
        if (string.IsNullOrEmpty(originalToolName)) return false;
        foreach (var character in originalToolName)
        {
            if (character is not (>= 'a' and <= 'z') &&
                character is not (>= 'A' and <= 'Z') &&
                character is not (>= '0' and <= '9') &&
                character != '_' && character != '-')
                return false;
        }

        return true;
    }
}
