using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Agents;

/// <summary>
/// Persists <see cref="AgentSession"/> objects as <c>agents/&lt;id&gt;.json</c>
/// inside a project (list, load, create, save, rename, delete).
/// </summary>
public sealed class AgentSessionStore
{
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public AgentSessionStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Lists parent sessions in the project, oldest first; delegated child sessions are excluded.</summary>
    public async Task<IReadOnlyList<AgentSession>> ListAsync()
    {
        try
        {
            var (_, entries) = await _files.ListAsync("agents").ConfigureAwait(false);
            var sessions = new List<AgentSession>();
            foreach (var entry in entries.Where(e =>
                e.Type == WorkspaceEntryType.File && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                sessions.Add(await _files.ReadJsonAsync<AgentSession>("agents/" + entry.Name).ConfigureAwait(false));
            }

            return sessions
                .Where(session => session.ParentSessionId is null)
                .OrderBy(session => session.CreatedUtc)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Loads one session by id.</summary>
    public Task<AgentSession> LoadAsync(string id) =>
        _files.ReadJsonAsync<AgentSession>($"agents/{id}.json");

    /// <summary>Creates and saves a new empty session.</summary>
    public async Task<AgentSession> CreateAsync(string? title = null)
    {
        var session = new AgentSession { Title = title ?? "Phiên mới" };
        await SaveAsync(session).ConfigureAwait(false);
        return session;
    }

    /// <summary>Saves (creates or overwrites) a session file, creating <c>agents/</c> if needed.</summary>
    public async Task SaveAsync(AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _files.MkdirAsync("agents").ConfigureAwait(false);
        await _files.WriteJsonAsync($"agents/{session.Id}.json", session).ConfigureAwait(false);
    }

    /// <summary>Renames a session's title.</summary>
    public async Task RenameAsync(string id, string title)
    {
        var session = await LoadAsync(id).ConfigureAwait(false);
        session.Title = title;
        await SaveAsync(session).ConfigureAwait(false);
    }

    /// <summary>Deletes a session file.</summary>
    public Task DeleteAsync(string id) => _files.RemoveAsync($"agents/{id}.json");
}
