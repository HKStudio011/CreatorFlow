using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Mcp;

/// <summary>Persists redacted MCP call audits as atomic <c>mcpCalls/&lt;id&gt;.json</c> files.</summary>
public sealed class McpCallAuditStore
{
    private const string DirectoryName = "mcpCalls";
    private readonly IWorkspaceFiles _files;
    private readonly McpRedactor _redactor;

    /// <summary>Binds the store to a project and supplies configured values that must never be persisted.</summary>
    public McpCallAuditStore(IWorkspaceFiles files, IEnumerable<string>? configuredSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
        _redactor = new McpRedactor(configuredSecrets);
    }

    /// <summary>Redacts, bounds and saves one new audit record atomically.</summary>
    public async Task SaveAsync(McpCallAudit audit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentException.ThrowIfNullOrWhiteSpace(audit.Id);
        audit.OriginalName = _redactor.RedactAndCap(audit.OriginalName) ?? "";
        audit.ExposedId = _redactor.RedactAndCap(audit.ExposedId) ?? "";
        audit.ArgumentsPreview = _redactor.RedactAndCap(audit.ArgumentsPreview) ?? "";
        audit.ResultPreview = _redactor.RedactAndCap(audit.ResultPreview) ?? "";
        audit.ErrorMessage = _redactor.RedactAndCap(audit.ErrorMessage);
        await _files.MkdirAsync(DirectoryName, ct).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{audit.Id}.json", audit, exclusive: true, ct).ConfigureAwait(false);
    }

    /// <summary>Lists all project audits, newest started call first.</summary>
    public async Task<IReadOnlyList<McpCallAudit>> ListAsync(CancellationToken ct = default)
    {
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName, ct).ConfigureAwait(false);
            var audits = new List<McpCallAudit>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File &&
                entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                audits.Add(await _files.ReadJsonAsync<McpCallAudit>(
                    $"{DirectoryName}/{entry.Name}", ct).ConfigureAwait(false));
            }

            return audits
                .OrderByDescending(audit => audit.StartedUtc)
                .ThenByDescending(audit => audit.Id, StringComparer.Ordinal)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Lists audits belonging to one parent session, newest started call first.</summary>
    public async Task<IReadOnlyList<McpCallAudit>> ListBySessionAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var audits = await ListAsync(ct).ConfigureAwait(false);
        return audits.Where(audit => string.Equals(
            audit.SessionId, sessionId, StringComparison.Ordinal)).ToList();
    }

    internal string CreatePreview(object? value) => _redactor.CreatePreview(value);

    internal string? RedactMessage(string? message) => _redactor.RedactAndCap(message);
}
