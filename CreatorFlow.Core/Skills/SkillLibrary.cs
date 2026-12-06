using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Skills;

/// <summary>
/// Loads and validates declarative skills stored under <c>skills/&lt;id&gt;/</c>
/// in one project workspace.
/// </summary>
public sealed class SkillLibrary
{
    private const string DirectoryName = "skills";
    private const int MaximumSkills = 32;
    private const int MaximumInstructionsBytes = 64 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Preamble = Encoding.UTF8.GetPreamble();

    private readonly IWorkspaceFiles _files;

    /// <summary>Binds the library to a project's file service.</summary>
    public SkillLibrary(IWorkspaceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files;
    }

    /// <summary>Lists all valid skills in skill id order, or an empty list when none exist.</summary>
    public async Task<IReadOnlyList<SkillDefinition>> ListAsync(CancellationToken ct = default)
    {
        IReadOnlyList<WorkspaceEntry> entries;
        try
        {
            (_, entries) = await _files.ListAsync(DirectoryName, ct).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        var directories = entries
            .Where(entry => entry.Type == WorkspaceEntryType.Directory)
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .ToList();
        if (directories.Count > MaximumSkills)
        {
            throw new InvalidDataException(
                $"Invalid skill library '{DirectoryName}': found {directories.Count} skills; maximum is {MaximumSkills}.");
        }

        var skills = new List<SkillDefinition>(directories.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            var skill = await LoadDirectoryAsync(directory.Name, ct).ConfigureAwait(false);
            if (!ids.Add(skill.Id))
            {
                throw InvalidManifest(
                    ManifestPath(directory.Name),
                    $"duplicate skill id '{skill.Id}'.");
            }

            skills.Add(skill);
        }

        return skills.OrderBy(skill => skill.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Loads and validates one skill by its directory id.</summary>
    public Task<SkillDefinition> LoadAsync(string id, CancellationToken ct = default)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException(
                "Skill id must be non-empty and contain only lowercase letters, digits, and hyphens.",
                nameof(id));
        }

        return LoadDirectoryAsync(id, ct);
    }

    private async Task<SkillDefinition> LoadDirectoryAsync(string directory, CancellationToken ct)
    {
        var manifestPath = ManifestPath(directory);
        SkillDefinition? skill;
        try
        {
            skill = await _files.ReadJsonAsync<SkillDefinition>(manifestPath, ct).ConfigureAwait(false);
        }
        catch (JsonException error)
        {
            throw InvalidManifest(manifestPath, $"malformed JSON: {error.Message}", error);
        }

        if (skill is null) throw InvalidManifest(manifestPath, "manifest must contain a JSON object.");
        ValidateManifest(skill, manifestPath, directory);

        var instructionsPath = $"{DirectoryName}/{directory}/instructions.md";
        var bytes = await _files.ReadBytesAsync(instructionsPath, ct).ConfigureAwait(false);
        if (bytes.Length > MaximumInstructionsBytes)
        {
            throw new InvalidDataException(
                $"Invalid skill file '{instructionsPath}': UTF-8 instructions are {bytes.Length} bytes; maximum is 64 KiB ({MaximumInstructionsBytes} bytes).");
        }

        try
        {
            var offset = bytes.AsSpan().StartsWith(Utf8Preamble) ? Utf8Preamble.Length : 0;
            skill.Instructions = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException(
                $"Invalid skill file '{instructionsPath}': instructions must be valid UTF-8 text.",
                error);
        }

        return skill;
    }

    private static void ValidateManifest(SkillDefinition skill, string manifestPath, string directory)
    {
        if (!IsValidId(skill.Id))
        {
            throw InvalidManifest(
                manifestPath,
                "id must be non-empty and contain only lowercase letters, digits, and hyphens.");
        }

        if (!string.Equals(skill.Id, directory, StringComparison.Ordinal))
        {
            throw InvalidManifest(
                manifestPath,
                $"id '{skill.Id}' must match directory id '{directory}'.");
        }

        if (string.IsNullOrWhiteSpace(skill.Name))
            throw InvalidManifest(manifestPath, "name must be a non-empty string.");
        if (skill.Description is null)
            throw InvalidManifest(manifestPath, "description must be a string.");
        if (string.IsNullOrWhiteSpace(skill.Version))
            throw InvalidManifest(manifestPath, "version must be a non-empty string.");
        if (skill.Tools is null)
            throw InvalidManifest(manifestPath, "tools must be an array of known tool names.");
        if (skill.DefaultTask is null)
            throw InvalidManifest(manifestPath, "defaultTask must be a string.");

        foreach (var tool in skill.Tools)
        {
            if (!SkillInstructionsBuilder.IsKnownTool(tool))
            {
                throw InvalidManifest(
                    manifestPath,
                    $"unknown tool '{tool ?? "<null>"}'. Allowed tools: {SkillInstructionsBuilder.KnownToolList}.");
            }
        }
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(character =>
            character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static string ManifestPath(string directory) => $"{DirectoryName}/{directory}/skill.json";

    private static InvalidDataException InvalidManifest(
        string path,
        string reason,
        Exception? innerException = null) =>
        new($"Invalid skill file '{path}': {reason}", innerException);
}
