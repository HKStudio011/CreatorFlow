using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class WorkspaceFilesTests
{
    private static (WorkspaceFiles Files, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new WorkspaceFiles(root), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Write_Atomic_LeavesNoTempFiles_AndContentMatches()
    {
        var (files, root) = Create();
        try
        {
            await files.WriteAsync("note.txt", "old");
            await files.WriteAsync("note.txt", "new-content");

            Assert.Equal("new-content", await File.ReadAllTextAsync(Path.Combine(root, "note.txt")));
            Assert.Single(Directory.GetFiles(root)); // no *.tmp leftovers
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task ReadTextAsync_DuringAtomicReplace_PermitsConcurrentReaders()
    {
        var (files, root) = Create();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var first = new string('a', 2 * 1024 * 1024);
            var second = new string('b', first.Length);
            await files.WriteAsync("note.txt", first, ct: ct);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await start.Task.WaitAsync(ct);
                for (var iteration = 0; iteration < 30; iteration++)
                {
                    var content = await files.ReadTextAsync("note.txt", ct);
                    Assert.Equal(first.Length, content.Length);
                    Assert.Equal(content[0], content[^1]);
                }
            }, ct)).ToList();
            tasks.Add(Task.Run(async () =>
            {
                await start.Task.WaitAsync(ct);
                for (var iteration = 0; iteration < 30; iteration++)
                    await files.WriteAsync("note.txt", iteration % 2 == 0 ? second : first, ct: ct);
            }, ct));

            start.SetResult();
            await Task.WhenAll(tasks);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Write_Exclusive_FailsWhenExists_AndKeepsOldContent()
    {
        var (files, root) = Create();
        try
        {
            await files.WriteAsync("note.txt", "original");

            await Assert.ThrowsAsync<IOException>(
                () => files.WriteAsync("note.txt", "overwrite", exclusive: true));

            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(root, "note.txt")));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Write_PathGuard_RejectsDotDotAndAbsolute()
    {
        var (files, root) = Create();
        var outside = Path.Combine(Path.GetTempPath(), "cf-outside-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => files.WriteAsync("../escape.txt", "x"));
            await Assert.ThrowsAsync<ArgumentException>(() => files.WriteAsync(outside, "x"));

            Assert.False(File.Exists(outside));
            Assert.Empty(Directory.GetFiles(root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Rename_ExistingTarget_Fails_WithoutOverwriting()
    {
        var (files, root) = Create();
        try
        {
            await files.WriteAsync("a.txt", "A");
            await files.WriteAsync("b.txt", "B");

            await Assert.ThrowsAsync<IOException>(() => files.RenameAsync("a.txt", "b.txt"));

            Assert.Equal("A", await File.ReadAllTextAsync(Path.Combine(root, "a.txt")));
            Assert.Equal("B", await File.ReadAllTextAsync(Path.Combine(root, "b.txt")));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task List_Mkdir_Remove_Work()
    {
        var (files, root) = Create();
        try
        {
            await files.MkdirAsync("assets");
            await files.WriteAsync("assets/img.png", "binary");
            await files.WriteAsync("readme.txt", "hello");

            var (_, entries) = await files.ListAsync();
            Assert.Contains(entries, e => e.Name == "assets" && e.Type == WorkspaceEntryType.Directory);
            Assert.Contains(entries, e => e.Name == "readme.txt" && e.Type == WorkspaceEntryType.File);

            var (dir, nested) = await files.ListAsync("assets");
            Assert.Single(nested);
            Assert.Equal("img.png", nested[0].Name);
            Assert.Equal("assets/img.png", nested[0].Path.Replace('\\', '/'));

            await files.RemoveAsync("readme.txt");
            var (_, afterDelete) = await files.ListAsync();
            Assert.DoesNotContain(afterDelete, e => e.Name == "readme.txt");

            await Assert.ThrowsAsync<IOException>(() => files.RemoveAsync("assets"));
            await files.RemoveAsync("assets", recursive: true);
            Assert.False(Directory.Exists(Path.Combine(root, "assets")));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task WriteJson_ReadJson_Roundtrips_AndRejectsInvalid()
    {
        var (files, root) = Create();
        try
        {
            await files.WriteJsonAsync("data.json", new { name = "demo", count = 3 });
            var value = await files.ReadJsonAsync<Dictionary<string, System.Text.Json.JsonElement>>("data.json");

            Assert.Equal("demo", value["name"].GetString());
            Assert.Equal(3, value["count"].GetInt32());

            await File.WriteAllTextAsync(Path.Combine(root, "broken.json"), "{not json");
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(
                () => files.ReadJsonAsync<Dictionary<string, object>>("broken.json"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task RootOperations_WriteRenameRemove_Rejected()
    {
        var (files, root) = Create();
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => files.WriteAsync("", "x"));
            await Assert.ThrowsAsync<ArgumentException>(() => files.RemoveAsync("", recursive: true));
            await Assert.ThrowsAsync<ArgumentException>(() => files.RemoveAsync(".", recursive: true));
            await Assert.ThrowsAsync<ArgumentException>(() => files.RenameAsync("", "other"));

            // Root is still allowed for listing only.
            var (_, entries) = await files.ListAsync();
            Assert.NotNull(entries);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SymlinkEscape_Rejected()
    {
        if (!OperatingSystem.IsWindows()) return; // junction creation differs per OS

        var (files, root) = Create();
        var outside = Path.Combine(Path.GetTempPath(), "cf-outside-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(root, "link");
        try
        {
            Directory.CreateDirectory(outside);
            var psi = new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{outside}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            System.Diagnostics.Process.Start(psi)!.WaitForExit();

            if (!Directory.Exists(link)) return; // environment cannot create junctions -> skip

            await Assert.ThrowsAsync<ArgumentException>(() => files.WriteAsync("link/escape.txt", "x"));
            Assert.Empty(Directory.GetFiles(outside));
        }
        finally
        {
            // Delete the junction itself first (recursive delete through it fails).
            if (Directory.Exists(link)) Directory.Delete(link);
            Cleanup(root);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task EntryPath_UsesForwardSlash()
    {
        var (files, root) = Create();
        try
        {
            await files.MkdirAsync("assets");
            await files.WriteAsync("assets/img.png", "x");

            var (_, entries) = await files.ListAsync("assets");
            Assert.Equal("assets/img.png", entries[0].Path);
        }
        finally { Cleanup(root); }
    }
}
