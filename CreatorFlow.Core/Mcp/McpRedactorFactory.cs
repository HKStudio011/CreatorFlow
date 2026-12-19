using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Mcp;

/// <summary>Creates redactors from the currently configured MCP and application secrets.</summary>
public sealed class McpRedactorFactory
{
    private readonly McpConfigurationStore _store;

    /// <summary>Binds the factory to the global MCP configuration snapshot source.</summary>
    public McpRedactorFactory(McpConfigurationStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>Creates a redactor containing every non-empty configured secret value.</summary>
    public McpRedactor Create()
    {
        var settings = _store.Settings;
        return new McpRedactor(ConfiguredSecrets(_store.List(), settings));
    }

    private static IEnumerable<string> ConfiguredSecrets(
        IReadOnlyList<McpServerDefinition> servers,
        AppSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.LlmApiKey)) yield return settings.LlmApiKey;

        foreach (var server in servers)
        {
            foreach (var value in ServerSecrets(server)) yield return value;
        }

        if (settings.McpServer is { } external)
        {
            if (!string.IsNullOrEmpty(external.Token)) yield return external.Token;
            if (!string.IsNullOrEmpty(external.TlsCertificatePassword))
                yield return external.TlsCertificatePassword;
        }
    }

    private static IEnumerable<string> ServerSecrets(McpServerDefinition server)
    {
        if (server.Environment is not null)
        {
            foreach (var value in server.Environment.Values)
                if (!string.IsNullOrEmpty(value)) yield return value;
        }

        if (server.Headers is not null)
        {
            foreach (var value in server.Headers.Values)
                if (!string.IsNullOrEmpty(value)) yield return value;
        }
    }
}
