using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Agents;

/// <summary>
/// Persists delegation audit records as atomic <c>delegations/&lt;id&gt;.json</c> files.
/// </summary>
public sealed class DelegationStore
{
    private const string DirectoryName = "delegations";
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public DelegationStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Saves a whole record atomically, creating <c>delegations/</c> if needed.</summary>
    public async Task SaveAsync(DelegationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _files.MkdirAsync(DirectoryName).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{record.Id}.json", record).ConfigureAwait(false);
    }

    /// <summary>Loads one delegation record by id.</summary>
    public Task<DelegationRecord> LoadAsync(string id) =>
        _files.ReadJsonAsync<DelegationRecord>($"{DirectoryName}/{id}.json");

    /// <summary>Lists delegation records for one parent session, newest first.</summary>
    public async Task<IReadOnlyList<DelegationRecord>> ListByParentAsync(string parentSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName).ConfigureAwait(false);
            var records = new List<DelegationRecord>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File
                && entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                var record = await _files.ReadJsonAsync<DelegationRecord>(
                    $"{DirectoryName}/{entry.Name}").ConfigureAwait(false);
                if (string.Equals(record.ParentSessionId, parentSessionId, StringComparison.Ordinal))
                    records.Add(record);
            }

            return records.OrderByDescending(record => record.CreatedUtc).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Counts delegations owned by one parent user message.</summary>
    public async Task<int> CountForMessageAsync(string parentSessionId, DateTime parentMessageUtc)
    {
        var records = await ListByParentAsync(parentSessionId).ConfigureAwait(false);
        return records.Count(record => record.ParentMessageUtc == parentMessageUtc);
    }
}
