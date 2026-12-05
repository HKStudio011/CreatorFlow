namespace CreatorFlow.Core.Storyboard;

/// <summary>One ordered shot in a storyboard draft.</summary>
public sealed class StoryboardShot
{
    /// <summary>Short display title for the shot.</summary>
    public string Title { get; set; } = "";

    /// <summary>Description of the action and composition in the shot.</summary>
    public string Description { get; set; } = "";

    /// <summary>Media generation prompt for the shot.</summary>
    public string Prompt { get; set; } = "";

    /// <summary>Shot duration in seconds, from 0.1 through 60.</summary>
    public double DurationSeconds { get; set; }

    /// <summary>Zero-based position in the storyboard shot sequence.</summary>
    public int ShotOrder { get; set; }
}
