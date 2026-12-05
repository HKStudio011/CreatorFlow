namespace CreatorFlow.Core.Storyboard;

/// <summary>Selects the storyboard draft whose state should be shown in the preview.</summary>
public static class StoryboardPreviewSelector
{
    /// <summary>Selects the newest draft by creation time, regardless of review status.</summary>
    public static StoryboardDraft? SelectLatest(IEnumerable<StoryboardDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        return drafts.OrderByDescending(draft => draft.CreatedUtc).FirstOrDefault();
    }
}
