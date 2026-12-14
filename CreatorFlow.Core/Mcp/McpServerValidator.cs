namespace CreatorFlow.Core.Mcp;

/// <summary>Validates and normalizes MCP server definitions before persistence or connection.</summary>
public static class McpServerValidator
{
    internal const int MaximumEnabledToolsPerServer = 128;
    private const int MaximumConnectTimeoutSeconds = 300;
    private const int MaximumCallTimeoutSeconds = 3600;

    /// <summary>Trims scalar configuration and rejects malformed or transport-irrelevant fields.</summary>
    /// <returns>The same normalized <paramref name="server"/> instance.</returns>
    /// <exception cref="ArgumentException">The definition is invalid.</exception>
    public static McpServerDefinition ValidateAndNormalize(McpServerDefinition server)
    {
        ArgumentNullException.ThrowIfNull(server);

        server.Id = server.Id?.Trim() ?? "";
        server.Name = server.Name?.Trim() ?? "";
        if (!McpToolNaming.IsValidServerId(server.Id))
            throw new ArgumentException("MCP server id must use only a-z, 0-9, and '-' and be at most 32 characters.", nameof(server));
        if (server.Name.Length == 0)
            throw new ArgumentException("MCP server name is required.", nameof(server));
        if (server.ConnectTimeoutSeconds is < 1 or > MaximumConnectTimeoutSeconds)
            throw new ArgumentException("MCP connect timeout must be between 1 and 300 seconds.", nameof(server));
        if (server.CallTimeoutSeconds is < 1 or > MaximumCallTimeoutSeconds)
            throw new ArgumentException("MCP call timeout must be between 1 and 3600 seconds.", nameof(server));

        server.EnabledTools = ValidateToolList(server, server.EnabledTools, "Enabled");
        server.ExternalAllowedTools = ValidateToolList(server, server.ExternalAllowedTools, "External allowed");
        server.TrustedReadOnlyTools = ValidateToolList(server, server.TrustedReadOnlyTools, "Trusted read-only");
        server.DestructiveAllowedTools = ValidateToolList(server, server.DestructiveAllowedTools, "Destructive allowed");
        switch (server.Transport)
        {
            case McpTransportType.Stdio:
                ValidateStdio(server);
                break;
            case McpTransportType.StreamableHttp:
                ValidateHttp(server);
                break;
            default:
                throw new ArgumentException("MCP transport is not supported.", nameof(server));
        }

        return server;
    }

    private static List<string> ValidateToolList(
        McpServerDefinition server,
        List<string>? tools,
        string category)
    {
        tools ??= [];
        if (tools.Count > MaximumEnabledToolsPerServer)
            throw new ArgumentException("An MCP server cannot have more than 128 enabled tool preferences.", nameof(server));

        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var exposedId in tools)
        {
            if (!McpToolNaming.IsValidExposedId(exposedId) ||
                !string.Equals(McpToolNaming.TryGetServerId(exposedId), server.Id, StringComparison.Ordinal))
                throw new ArgumentException($"{category} MCP tool id '{exposedId}' is invalid for server '{server.Id}'.", nameof(server));
            if (!unique.Add(exposedId))
                throw new ArgumentException($"{category} MCP tool id '{exposedId}' is duplicated.", nameof(server));
        }

        return tools;
    }

    private static void ValidateStdio(McpServerDefinition server)
    {
        if (server.Url is not null || server.Headers is not null)
            throw new ArgumentException("URL and headers are only valid for Streamable HTTP servers.", nameof(server));

        server.Command = server.Command?.Trim();
        if (string.IsNullOrWhiteSpace(server.Command))
            throw new ArgumentException("A stdio MCP server command is required.", nameof(server));

        server.Arguments ??= [];
        foreach (var argument in server.Arguments)
        {
            if (argument is null || argument.Contains('\0'))
                throw new ArgumentException("Stdio arguments cannot be null or contain NUL characters.", nameof(server));
        }

        server.WorkingDirectory = server.WorkingDirectory?.Trim();
        if (server.WorkingDirectory is { Length: 0 })
            server.WorkingDirectory = null;
        if (server.WorkingDirectory is not null)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(server.WorkingDirectory);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("The stdio working directory is invalid.", nameof(server), error);
            }

            if (!Path.IsPathRooted(server.WorkingDirectory) || !Directory.Exists(fullPath))
                throw new ArgumentException("The stdio working directory must be an existing absolute path.", nameof(server));
            server.WorkingDirectory = fullPath;
        }

        server.Environment ??= new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in server.Environment)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Contains('=') || pair.Key.Contains('\0') ||
                pair.Value is null || pair.Value.Contains('\0'))
                throw new ArgumentException("Stdio environment names or values are invalid.", nameof(server));
        }
    }

    private static void ValidateHttp(McpServerDefinition server)
    {
        if (server.Command is not null || server.Arguments is not null ||
            server.WorkingDirectory is not null || server.Environment is not null)
            throw new ArgumentException("Command, arguments, working directory, and environment are only valid for stdio servers.", nameof(server));

        server.Url = server.Url?.Trim();
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("A Streamable HTTP MCP server requires an absolute HTTP(S) URL.", nameof(server));
        if (uri.Scheme == Uri.UriSchemeHttp && !IsExplicitLoopback(uri))
            throw new ArgumentException("Plain HTTP is only allowed for localhost, 127.0.0.1, or ::1.", nameof(server));

        server.Headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in server.Headers)
        {
            if (!IsValidHeaderName(pair.Key) || pair.Value is null ||
                pair.Value.Contains('\0') || pair.Value.Contains('\r') || pair.Value.Contains('\n'))
                throw new ArgumentException("HTTP header names or values are invalid.", nameof(server));
        }
    }

    private static bool IsExplicitLoopback(Uri uri) =>
        uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.Equals("127.0.0.1", StringComparison.Ordinal) ||
        uri.Host.Trim('[', ']').Equals("::1", StringComparison.Ordinal);

    private static bool IsValidHeaderName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var character in name)
        {
            if (character is not (>= 'a' and <= 'z') &&
                character is not (>= 'A' and <= 'Z') &&
                character is not (>= '0' and <= '9') &&
                "!#$%&'*+-.^_`|~".IndexOf(character) < 0)
                return false;
        }

        return true;
    }
}
