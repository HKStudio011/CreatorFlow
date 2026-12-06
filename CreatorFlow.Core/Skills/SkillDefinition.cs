namespace CreatorFlow.Core.Skills;

/// <summary>
/// A declarative agent skill loaded from <c>skills/&lt;id&gt;/skill.json</c> and
/// its UTF-8 <c>instructions.md</c> file.
/// </summary>
public sealed class SkillDefinition
{
    /// <summary>Stable skill identifier containing only lowercase letters, digits, and hyphens.</summary>
    public string Id { get; set; } = "";

    /// <summary>Human-readable skill name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Human-readable description of the skill's purpose.</summary>
    public string Description { get; set; } = "";

    /// <summary>User-defined skill version.</summary>
    public string Version { get; set; } = "";

    /// <summary>Names of registered agent tools enabled by this skill.</summary>
    public List<string> Tools { get; set; } = [];

    /// <summary>Default task used only to prefill or supply an automation task.</summary>
    public string DefaultTask { get; set; } = "";

    /// <summary>UTF-8 prompt instructions loaded from the skill's instructions file.</summary>
    public string Instructions { get; set; } = "";
}
