using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class DelegationStoreTests
{
    private static (DelegationStore Store, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-delegation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new DelegationStore(new WorkspaceFiles(root)), root);
    }

    private static DelegationRecord CreateRecord(
        string id,
        string parentSessionId,
        DateTime parentMessageUtc,
        DateTime createdUtc) => new()
    {
        Id = id,
        ParentSessionId = parentSessionId,
        ParentMessageUtc = parentMessageUtc,
        ChildSessionId = "child-" + id,
        Purpose = DelegationPurpose.General,
        Task = "Task for " + id,
        Status = DelegationStatus.Done,
        Report = "Report for " + id,
        CreatedUtc = createdUtc,
        StartedUtc = createdUtc.AddSeconds(1),
        CompletedUtc = createdUtc.AddSeconds(2),
    };

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SaveLoad_RoundtripsRecord_AndLeavesOnlyAtomicJsonFile()
    {
        var (store, root) = Create();
        try
        {
            var parentMessageUtc = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);
            var createdUtc = new DateTime(2026, 12, 5, 8, 0, 1, DateTimeKind.Utc);
            var record = new DelegationRecord
            {
                Id = "delegation-1",
                ParentSessionId = "parent-1",
                ParentMessageUtc = parentMessageUtc,
                ChildSessionId = "child-1",
                Purpose = DelegationPurpose.Storyboard,
                RepairOf = "delegation-0",
                Task = "Repair the storyboard",
                Status = DelegationStatus.Timeout,
                Report = "{\"title\":\"Partial storyboard\"}",
                ValidationErrors = ["Shot 1 prompt is required."],
                ErrorMessage = "Timed out after 120 seconds.",
                CreatedUtc = createdUtc,
                StartedUtc = createdUtc.AddMinutes(1),
                CompletedUtc = createdUtc.AddMinutes(3),
            };

            await store.SaveAsync(record);
            var loaded = await store.LoadAsync(record.Id);

            Assert.Equal("delegation-1", loaded.Id);
            Assert.Equal("parent-1", loaded.ParentSessionId);
            Assert.Equal(parentMessageUtc, loaded.ParentMessageUtc);
            Assert.Equal("child-1", loaded.ChildSessionId);
            Assert.Equal(DelegationPurpose.Storyboard, loaded.Purpose);
            Assert.Equal("delegation-0", loaded.RepairOf);
            Assert.Equal("Repair the storyboard", loaded.Task);
            Assert.Equal(DelegationStatus.Timeout, loaded.Status);
            Assert.Equal("{\"title\":\"Partial storyboard\"}", loaded.Report);
            Assert.Equal(["Shot 1 prompt is required."], loaded.ValidationErrors);
            Assert.Equal("Timed out after 120 seconds.", loaded.ErrorMessage);
            Assert.Equal(createdUtc, loaded.CreatedUtc);
            Assert.Equal(createdUtc.AddMinutes(1), loaded.StartedUtc);
            Assert.Equal(createdUtc.AddMinutes(3), loaded.CompletedUtc);
            var file = Assert.Single(Directory.GetFiles(Path.Combine(root, "delegations")));
            Assert.Equal("delegation-1.json", Path.GetFileName(file));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task CountForMessage_AndListByParent_UseParentAndTimestampBoundaries()
    {
        var (store, root) = Create();
        try
        {
            var firstMessageUtc = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);
            var secondMessageUtc = firstMessageUtc.AddMinutes(1);
            var first = CreateRecord("first", "parent-1", firstMessageUtc, firstMessageUtc.AddSeconds(1));
            var latest = CreateRecord("latest", "parent-1", firstMessageUtc, firstMessageUtc.AddSeconds(2));
            var secondMessage = CreateRecord("second-message", "parent-1", secondMessageUtc, firstMessageUtc.AddSeconds(3));
            var otherParent = CreateRecord("other-parent", "parent-2", firstMessageUtc, firstMessageUtc.AddSeconds(4));
            await store.SaveAsync(first);
            await store.SaveAsync(latest);
            await store.SaveAsync(secondMessage);
            await store.SaveAsync(otherParent);

            Assert.Equal(2, await store.CountForMessageAsync("parent-1", firstMessageUtc));
            Assert.Equal(1, await store.CountForMessageAsync("parent-1", secondMessageUtc));
            Assert.Equal(1, await store.CountForMessageAsync("parent-2", firstMessageUtc));
            Assert.Equal(
                new[] { "second-message", "latest", "first" },
                (await store.ListByParentAsync("parent-1")).Select(record => record.Id));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task MissingDelegationDirectory_ReturnsZeroAndEmptyList()
    {
        var (store, root) = Create();
        try
        {
            var messageUtc = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);
            Assert.Equal(0, await store.CountForMessageAsync("parent-1", messageUtc));
            Assert.Empty(await store.ListByParentAsync("parent-1"));
        }
        finally { Cleanup(root); }
    }
}
