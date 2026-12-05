using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Storyboard;

/// <summary>
/// Persists storyboard drafts as atomic <c>storyboards/&lt;id&gt;.json</c> files.
/// </summary>
public sealed class StoryboardStore
{
    private const string DirectoryName = "storyboards";
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public StoryboardStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Saves a whole draft atomically, creating <c>storyboards/</c> if needed.</summary>
    public async Task SaveAsync(StoryboardDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await _files.MkdirAsync(DirectoryName).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{draft.Id}.json", draft).ConfigureAwait(false);
    }

    /// <summary>Loads one draft by id.</summary>
    public Task<StoryboardDraft> LoadAsync(string id) =>
        _files.ReadJsonAsync<StoryboardDraft>($"{DirectoryName}/{id}.json");

    /// <summary>Lists drafts for one parent session, newest first.</summary>
    public async Task<IReadOnlyList<StoryboardDraft>> ListByParentAsync(string parentSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName).ConfigureAwait(false);
            var drafts = new List<StoryboardDraft>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File
                && entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                var draft = await _files.ReadJsonAsync<StoryboardDraft>(
                    $"{DirectoryName}/{entry.Name}").ConfigureAwait(false);
                if (string.Equals(draft.ParentSessionId, parentSessionId, StringComparison.Ordinal))
                    drafts.Add(draft);
            }

            return drafts.OrderByDescending(draft => draft.CreatedUtc).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Returns the newest pending draft for a parent session, or null.</summary>
    public async Task<StoryboardDraft?> GetLatestPendingAsync(string parentSessionId)
    {
        var drafts = await ListByParentAsync(parentSessionId).ConfigureAwait(false);
        return drafts.FirstOrDefault(draft => draft.Status == StoryboardStatus.Pending);
    }

    /// <summary>
    /// Marks every other pending draft for the parent as stale and links it to
    /// the newer draft. Applied, cancelled, stale, and other-parent drafts are unchanged.
    /// </summary>
    public async Task MarkStaleExceptAsync(string parentSessionId, string exceptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exceptId);
        var drafts = await ListByParentAsync(parentSessionId).ConfigureAwait(false);
        var staleUtc = DateTime.UtcNow;
        foreach (var draft in drafts.Where(draft =>
            draft.Status == StoryboardStatus.Pending
            && !string.Equals(draft.Id, exceptId, StringComparison.Ordinal)))
        {
            draft.Status = StoryboardStatus.Stale;
            draft.SupersededById = exceptId;
            draft.StaleUtc = staleUtc;
            await SaveAsync(draft).ConfigureAwait(false);
        }
    }
}
