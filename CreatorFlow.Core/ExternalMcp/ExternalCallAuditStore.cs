using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Persists redacted external MCP call audits as atomic <c>mcpServerCalls/&lt;id&gt;.json</c> files.</summary>
public sealed class ExternalCallAuditStore
{
    private const string DirectoryName = "mcpServerCalls";
    private readonly IWorkspaceFiles _files;
    private readonly McpRedactor _redactor;

    /// <summary>Binds the store to audit storage and supplies configured values that must never be persisted.</summary>
    public ExternalCallAuditStore(IWorkspaceFiles files, IEnumerable<string>? configuredSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
        _redactor = new McpRedactor(configuredSecrets);
    }

    /// <summary>Redacts, bounds and saves one new audit record atomically.</summary>
    public async Task SaveAsync(ExternalCallAudit audit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentException.ThrowIfNullOrWhiteSpace(audit.Id);
        audit.Id = _redactor.RedactAndCap(audit.Id) ?? "";
        audit.ClientIdHash = _redactor.RedactAndCap(audit.ClientIdHash) ?? "";
        audit.ClientIp = _redactor.RedactAndCap(audit.ClientIp) ?? "";
        audit.ProjectName = _redactor.RedactAndCap(audit.ProjectName) ?? "";
        audit.Tool = _redactor.RedactAndCap(audit.Tool) ?? "";
        audit.TaskId = _redactor.RedactAndCap(audit.TaskId);
        audit.ExternalServerId = _redactor.RedactAndCap(audit.ExternalServerId);
        audit.ExternalToolName = _redactor.RedactAndCap(audit.ExternalToolName);
        audit.ArgumentsPreview = _redactor.RedactAndCap(audit.ArgumentsPreview) ?? "";
        audit.ResultPreview = _redactor.RedactAndCap(audit.ResultPreview) ?? "";
        audit.Error = _redactor.RedactAndCap(audit.Error);
        await _files.MkdirAsync(DirectoryName, ct).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{audit.Id}.json", audit, exclusive: true, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Lists all external MCP call audits, newest started call first.</summary>
    public async Task<IReadOnlyList<ExternalCallAudit>> ListAsync(CancellationToken ct = default)
    {
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName, ct).ConfigureAwait(false);
            var audits = new List<ExternalCallAudit>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File &&
                entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                audits.Add(await _files.ReadJsonAsync<ExternalCallAudit>(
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
}
