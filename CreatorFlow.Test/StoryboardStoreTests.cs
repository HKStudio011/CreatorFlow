using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class StoryboardStoreTests
{
    private static (StoryboardStore Store, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-storyboard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new StoryboardStore(new WorkspaceFiles(root)), root);
    }

    private static StoryboardDraft CreateDraft(
        string id,
        string parentSessionId,
        DateTime createdUtc,
        StoryboardStatus status = StoryboardStatus.Pending) => new()
    {
        Id = id,
        DelegationId = "delegation-" + id,
        ParentSessionId = parentSessionId,
        Title = "Storyboard " + id,
        Status = status,
        CreatedUtc = createdUtc,
        Shots =
        [
            new StoryboardShot
            {
                Title = "Shot 1",
                Description = "Description",
                Prompt = "Prompt",
                DurationSeconds = 4,
                ShotOrder = 0,
            },
        ],
    };

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SaveLoad_RoundtripsDraft_AndLeavesOnlyAtomicJsonFile()
    {
        var (store, root) = Create();
        try
        {
            var draft = CreateDraft(
                "draft-1",
                "parent-1",
                new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
                StoryboardStatus.Invalid);
            draft.ValidationErrors.Add("Shot 1 prompt is required.");
            draft.Shots[0].Prompt = "";

            await store.SaveAsync(draft);
            var loaded = await store.LoadAsync(draft.Id);

            Assert.Equal(draft.Id, loaded.Id);
            Assert.Equal(draft.DelegationId, loaded.DelegationId);
            Assert.Equal(draft.ParentSessionId, loaded.ParentSessionId);
            Assert.Equal(draft.Title, loaded.Title);
            Assert.Equal(draft.Status, loaded.Status);
            Assert.Equal(draft.CreatedUtc, loaded.CreatedUtc);
            Assert.Equal(draft.ValidationErrors, loaded.ValidationErrors);
            var shot = Assert.Single(loaded.Shots);
            Assert.Equal("Shot 1", shot.Title);
            Assert.Equal("Description", shot.Description);
            Assert.Equal("", shot.Prompt);
            Assert.Equal(4, shot.DurationSeconds);
            Assert.Equal(0, shot.ShotOrder);
            Assert.Null(loaded.SupersededById);
            Assert.Null(loaded.AppliedUtc);
            Assert.Null(loaded.CancelledUtc);
            Assert.Null(loaded.StaleUtc);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "storyboards")));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task ListByParent_AndGetLatestPending_FilterAndOrderDrafts()
    {
        var (store, root) = Create();
        try
        {
            var older = CreateDraft("older", "parent-1", new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));
            var latest = CreateDraft("latest", "parent-1", new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc));
            var applied = CreateDraft("applied", "parent-1", new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), StoryboardStatus.Applied);
            applied.AppliedUtc = applied.CreatedUtc.AddMinutes(1);
            var otherParent = CreateDraft("other", "parent-2", new DateTime(2026, 12, 5, 11, 0, 0, DateTimeKind.Utc));
            await store.SaveAsync(older);
            await store.SaveAsync(latest);
            await store.SaveAsync(applied);
            await store.SaveAsync(otherParent);

            var drafts = await store.ListByParentAsync("parent-1");
            var pending = await store.GetLatestPendingAsync("parent-1");

            Assert.Equal(new[] { "applied", "latest", "older" }, drafts.Select(draft => draft.Id));
            Assert.Equal("latest", pending?.Id);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task MarkStaleExcept_StalesOnlyOtherPendingDraftsForSameParent()
    {
        var (store, root) = Create();
        try
        {
            var oldPending = CreateDraft("old", "parent-1", DateTime.UtcNow.AddMinutes(-3));
            var newPending = CreateDraft("new", "parent-1", DateTime.UtcNow.AddMinutes(-2));
            var applied = CreateDraft("applied", "parent-1", DateTime.UtcNow.AddMinutes(-4), StoryboardStatus.Applied);
            var otherParent = CreateDraft("other", "parent-2", DateTime.UtcNow.AddMinutes(-1));
            await store.SaveAsync(oldPending);
            await store.SaveAsync(applied);
            await store.SaveAsync(otherParent);
            await store.SaveAsync(newPending);

            var before = DateTime.UtcNow;
            await store.MarkStaleExceptAsync("parent-1", newPending.Id);
            var after = DateTime.UtcNow;

            var stale = await store.LoadAsync(oldPending.Id);
            Assert.Equal(StoryboardStatus.Stale, stale.Status);
            Assert.Equal(newPending.Id, stale.SupersededById);
            Assert.NotNull(stale.StaleUtc);
            Assert.InRange(stale.StaleUtc.Value, before, after);
            Assert.Equal(StoryboardStatus.Pending, (await store.LoadAsync(newPending.Id)).Status);
            Assert.Equal(StoryboardStatus.Applied, (await store.LoadAsync(applied.Id)).Status);
            Assert.Equal(StoryboardStatus.Pending, (await store.LoadAsync(otherParent.Id)).Status);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task MissingStoryboardDirectory_ReturnsEmptyListAndNoPendingDraft()
    {
        var (store, root) = Create();
        try
        {
            Assert.Empty(await store.ListByParentAsync("parent-1"));
            Assert.Null(await store.GetLatestPendingAsync("parent-1"));
        }
        finally { Cleanup(root); }
    }
}
