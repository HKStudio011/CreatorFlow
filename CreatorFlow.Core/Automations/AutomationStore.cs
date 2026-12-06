using System.Collections.Concurrent;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Automations;

/// <summary>
/// Persists automation definitions as atomic <c>automations/&lt;id&gt;.json</c> files.
/// </summary>
public sealed class AutomationStore
{
    private const string DirectoryName = "automations";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> MutationLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public AutomationStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Lists automation definitions in stable id order, optionally reporting and skipping unreadable entries.</summary>
    public async Task<IReadOnlyList<AutomationDefinition>> ListAsync(Action<string, Exception>? onReadError = null)
    {
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName).ConfigureAwait(false);
            var definitions = new List<AutomationDefinition>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File
                && entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    definitions.Add(await _files.ReadJsonAsync<AutomationDefinition>(
                        $"{DirectoryName}/{entry.Name}").ConfigureAwait(false));
                }
                catch (Exception error) when (onReadError is not null)
                {
                    onReadError(entry.Name, error);
                }
            }

            return definitions.OrderBy(definition => definition.Id, StringComparer.Ordinal).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Saves a whole definition atomically, creating <c>automations/</c> if needed.</summary>
    public async Task SaveAsync(AutomationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var mutationLock = GetMutationLock(definition.Id);
        await mutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await SaveCoreAsync(definition).ConfigureAwait(false);
        }
        finally
        {
            mutationLock.Release();
        }
    }

    /// <summary>Loads the latest definition and applies one mutation while holding its per-automation lock.</summary>
    public async Task<AutomationDefinition> UpdateAsync(
        string id,
        Func<AutomationDefinition, Task> mutate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(mutate);
        var mutationLock = GetMutationLock(id);
        await mutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var definition = await LoadAsync(id).ConfigureAwait(false);
            await mutate(definition).ConfigureAwait(false);
            await SaveCoreAsync(definition).ConfigureAwait(false);
            return definition;
        }
        finally
        {
            mutationLock.Release();
        }
    }

    /// <summary>Loads one automation definition by id.</summary>
    public Task<AutomationDefinition> LoadAsync(string id) =>
        _files.ReadJsonAsync<AutomationDefinition>($"{DirectoryName}/{id}.json");

    /// <summary>Deletes an automation definition without deleting its run history.</summary>
    public async Task DeleteAsync(string id)
    {
        var mutationLock = GetMutationLock(id);
        await mutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _files.RemoveAsync($"{DirectoryName}/{id}.json").ConfigureAwait(false);
        }
        finally
        {
            mutationLock.Release();
        }
    }

    private SemaphoreSlim GetMutationLock(string id) =>
        MutationLocks.GetOrAdd(_files.RootDirectory + "\n" + id, static _ => new SemaphoreSlim(1, 1));

    private async Task SaveCoreAsync(AutomationDefinition definition)
    {
        await _files.MkdirAsync(DirectoryName).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{definition.Id}.json", definition).ConfigureAwait(false);
    }
}
