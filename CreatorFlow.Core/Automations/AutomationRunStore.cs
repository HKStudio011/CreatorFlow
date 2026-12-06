using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Automations;

/// <summary>
/// Persists automation audit runs as atomic <c>automationRuns/&lt;id&gt;.json</c> files.
/// </summary>
public sealed class AutomationRunStore
{
    private const string DirectoryName = "automationRuns";
    internal const int MaximumTextLength = 20_000;
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to a project's file service.</summary>
    public AutomationRunStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Saves a run atomically and caps output and error text at 20,000 characters.</summary>
    public async Task SaveAsync(AutomationRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        run.Output = Cap(run.Output);
        run.Error = Cap(run.Error);
        await _files.MkdirAsync(DirectoryName).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{run.Id}.json", run).ConfigureAwait(false);
    }

    /// <summary>Loads one automation run by id.</summary>
    public Task<AutomationRun> LoadAsync(string id) =>
        _files.ReadJsonAsync<AutomationRun>($"{DirectoryName}/{id}.json");

    /// <summary>Lists all run records, newest started run first.</summary>
    public async Task<IReadOnlyList<AutomationRun>> ListAsync()
    {
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName).ConfigureAwait(false);
            var runs = new List<AutomationRun>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File
                && entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                runs.Add(await _files.ReadJsonAsync<AutomationRun>(
                    $"{DirectoryName}/{entry.Name}").ConfigureAwait(false));
            }

            return runs
                .OrderByDescending(run => run.StartedUtc)
                .ThenBy(run => run.Id, StringComparer.Ordinal)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Lists run history for one automation, newest started run first.</summary>
    public async Task<IReadOnlyList<AutomationRun>> ListByAutomationAsync(string automationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(automationId);
        var runs = await ListAsync().ConfigureAwait(false);
        return runs.Where(run => string.Equals(
            run.AutomationId, automationId, StringComparison.Ordinal)).ToList();
    }

    private static string Cap(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= MaximumTextLength ? value : value[..MaximumTextLength];
    }
}
