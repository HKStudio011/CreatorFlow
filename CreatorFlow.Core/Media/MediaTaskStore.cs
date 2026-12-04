using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Media;

/// <summary>
/// Persists <see cref="MediaTask"/> objects as <c>mediaTasks/&lt;id&gt;.json</c>
/// inside a project (list, load, save, delete).
/// </summary>
public sealed class MediaTaskStore
{
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public MediaTaskStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Lists all tasks, newest first.</summary>
    public async Task<IReadOnlyList<MediaTask>> ListAsync()
    {
        try
        {
            var (_, entries) = await _files.ListAsync("mediaTasks").ConfigureAwait(false);
            var tasks = new List<MediaTask>();
            foreach (var entry in entries.Where(e =>
                e.Type == WorkspaceEntryType.File && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                tasks.Add(await _files.ReadJsonAsync<MediaTask>("mediaTasks/" + entry.Name).ConfigureAwait(false));
            }

            return tasks.OrderByDescending(t => t.CreatedUtc).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Loads one task by id.</summary>
    public Task<MediaTask> LoadAsync(string id) =>
        _files.ReadJsonAsync<MediaTask>($"mediaTasks/{id}.json");

    /// <summary>Saves (creates or overwrites) a task, creating <c>mediaTasks/</c> if needed.</summary>
    public async Task SaveAsync(MediaTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        await _files.MkdirAsync("mediaTasks").ConfigureAwait(false);
        task.UpdatedUtc = DateTime.UtcNow;
        await _files.WriteJsonAsync($"mediaTasks/{task.Id}.json", task).ConfigureAwait(false);
    }

    /// <summary>Deletes a task file.</summary>
    public Task DeleteAsync(string id) => _files.RemoveAsync($"mediaTasks/{id}.json");
}
