using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Automations;

/// <summary>
/// Persists automation definitions as atomic <c>automations/&lt;id&gt;.json</c> files.
/// </summary>
public sealed class AutomationStore
{
    private const string DirectoryName = "automations";
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public AutomationStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Lists automation definitions in stable id order.</summary>
    public async Task<IReadOnlyList<AutomationDefinition>> ListAsync()
    {
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName).ConfigureAwait(false);
            var definitions = new List<AutomationDefinition>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File
                && entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                definitions.Add(await _files.ReadJsonAsync<AutomationDefinition>(
                    $"{DirectoryName}/{entry.Name}").ConfigureAwait(false));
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
        await _files.MkdirAsync(DirectoryName).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{definition.Id}.json", definition).ConfigureAwait(false);
    }

    /// <summary>Loads one automation definition by id.</summary>
    public Task<AutomationDefinition> LoadAsync(string id) =>
        _files.ReadJsonAsync<AutomationDefinition>($"{DirectoryName}/{id}.json");

    /// <summary>Deletes an automation definition without deleting its run history.</summary>
    public Task DeleteAsync(string id) =>
        _files.RemoveAsync($"{DirectoryName}/{id}.json");
}
