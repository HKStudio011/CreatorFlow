using CreatorFlow.Core.Storyboard;

namespace CreatorFlow.Test;

public class StoryboardPreviewSelectorTests
{
    private static readonly DateTime InvalidCreatedUtc = new(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime RepairCreatedUtc = InvalidCreatedUtc.AddMinutes(5);

    [Theory]
    [InlineData(StoryboardStatus.Pending)]
    [InlineData(StoryboardStatus.Invalid)]
    public void SelectLatest_PendingOrInvalidRepair_RemainsVisible(StoryboardStatus status)
    {
        var olderInvalid = Draft("older-invalid", InvalidCreatedUtc, StoryboardStatus.Invalid);
        var repaired = Draft("repair", RepairCreatedUtc, status);

        var selected = StoryboardPreviewSelector.SelectLatest([olderInvalid, repaired]);

        Assert.NotNull(selected);
        Assert.Same(repaired, selected);
        Assert.Equal(status, selected.Status);
    }

    [Fact]
    public void SelectLatest_InvalidRepairApplied_RestoresAppliedInsteadOfOlderInvalid()
    {
        var olderInvalid = Draft("older-invalid", InvalidCreatedUtc, StoryboardStatus.Invalid);
        var applied = Draft("repair", RepairCreatedUtc, StoryboardStatus.Applied);
        applied.AppliedUtc = RepairCreatedUtc.AddMinutes(1);

        var selected = StoryboardPreviewSelector.SelectLatest([olderInvalid, applied]);

        Assert.NotNull(selected);
        Assert.Same(applied, selected);
        Assert.Equal(StoryboardStatus.Applied, selected.Status);
    }

    [Fact]
    public void SelectLatest_InvalidRepairCancelled_RestoresCancelledInsteadOfOlderInvalid()
    {
        var olderInvalid = Draft("older-invalid", InvalidCreatedUtc, StoryboardStatus.Invalid);
        var cancelled = Draft("repair", RepairCreatedUtc, StoryboardStatus.Cancelled);
        cancelled.CancelledUtc = RepairCreatedUtc.AddMinutes(1);

        var selected = StoryboardPreviewSelector.SelectLatest([olderInvalid, cancelled]);

        Assert.NotNull(selected);
        Assert.Same(cancelled, selected);
        Assert.Equal(StoryboardStatus.Cancelled, selected.Status);
    }

    [Fact]
    public void SelectLatest_NoDrafts_ReturnsNull()
    {
        Assert.Null(StoryboardPreviewSelector.SelectLatest([]));
    }

    private static StoryboardDraft Draft(string id, DateTime createdUtc, StoryboardStatus status) => new()
    {
        Id = id,
        DelegationId = "delegation-" + id,
        ParentSessionId = "parent-1",
        Title = "Storyboard " + id,
        Status = status,
        CreatedUtc = createdUtc,
    };
}
