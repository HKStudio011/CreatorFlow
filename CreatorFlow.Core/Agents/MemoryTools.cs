using System.ComponentModel;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Agents;

/// <summary>Tools for long-term memory stored in the project's <c>memory.json</c>.</summary>
public sealed class MemoryTools
{
    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the tools to a project's file service.</summary>
    public MemoryTools(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Stores a key-value fact in long-term memory.</summary>
    [Description("Stores a key-value fact in the project's long-term memory (memory.json).")]
    public async Task<string> Remember(
        [Description("Memory key (e.g. 'user_preference')")] string key,
        [Description("Value to remember")] string value)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Key must not be empty.", nameof(key));

        var memory = await LoadMemoryAsync().ConfigureAwait(false);
        memory[key] = value;
        await _files.WriteJsonAsync("memory.json", memory).ConfigureAwait(false);
        return "ok";
    }

    /// <summary>Recalls a value from long-term memory by key, or null when absent.</summary>
    [Description("Recalls a value from the project's long-term memory by key. Returns null when absent.")]
    public async Task<string?> Recall(
        [Description("Memory key to read")] string key)
    {
        var memory = await LoadMemoryAsync().ConfigureAwait(false);
        return memory.TryGetValue(key, out var value) ? value : null;
    }

    private async Task<Dictionary<string, string>> LoadMemoryAsync()
    {
        try
        {
            return await _files.ReadJsonAsync<Dictionary<string, string>>("memory.json").ConfigureAwait(false)
                ?? new Dictionary<string, string>();
        }
        catch (FileNotFoundException)
        {
            return new Dictionary<string, string>();
        }
    }
}
