using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

internal interface IExternalTaskStore
{
    Task SaveAsync(ExternalTask task, CancellationToken ct = default);
    Task<ExternalTask> LoadAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalTask>> ListAsync(CancellationToken ct = default);
}

/// <summary>Persists project-owned external tasks atomically.</summary>
public sealed class ExternalTaskStore : IExternalTaskStore
{
    private const string DirectoryName = "externalTasks";
    internal const int MaximumTextLength = 20_000;
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the store to one project's guarded file service.</summary>
    public ExternalTaskStore(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Saves one task atomically, bounding output and error text at 20,000 characters.</summary>
    public async Task SaveAsync(ExternalTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ValidateId(task.Id);
        task.Output = Cap(task.Output) ?? "";
        task.Error = Cap(task.Error);
        await _files.MkdirAsync(DirectoryName, ct).ConfigureAwait(false);
        await _files.WriteJsonAsync($"{DirectoryName}/{task.Id}.json", task, exclusive: false, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Loads one task by identifier.</summary>
    public Task<ExternalTask> LoadAsync(string id, CancellationToken ct = default)
    {
        ValidateId(id);
        return _files.ReadJsonAsync<ExternalTask>($"{DirectoryName}/{id}.json", ct);
    }

    /// <summary>Lists tasks newest first, then by stable identifier.</summary>
    public async Task<IReadOnlyList<ExternalTask>> ListAsync(CancellationToken ct = default)
    {
        try
        {
            var (_, entries) = await _files.ListAsync(DirectoryName, ct).ConfigureAwait(false);
            var tasks = new List<ExternalTask>();
            foreach (var entry in entries.Where(entry =>
                entry.Type == WorkspaceEntryType.File &&
                entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                tasks.Add(await _files.ReadJsonAsync<ExternalTask>(
                    $"{DirectoryName}/{entry.Name}", ct).ConfigureAwait(false));
            }

            return tasks
                .OrderByDescending(task => task.CreatedUtc)
                .ThenBy(task => task.Id, StringComparer.Ordinal)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static string? Cap(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= MaximumTextLength) return value;
        var length = MaximumTextLength;
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }

    private static void ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id is "." or ".." || id.Contains('/') || id.Contains('\\'))
            throw new ArgumentException("Task id must be a single file-name component.", nameof(id));
    }
}
