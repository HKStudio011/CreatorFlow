using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class WorkspaceFilesTests : IDisposable
{
    private readonly string _root;
    private readonly WorkspaceFiles _files;

    public WorkspaceFilesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cf-wf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _files = new WorkspaceFiles(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task WriteText_ThenReadText_Roundtrips()
    {
        await _files.WriteText("note.txt", "hello");
        Assert.Equal("hello", await _files.ReadText("note.txt"));
    }

    [Fact]
    public async Task Write_IsAtomic_NoTempFilesLeft()
    {
        await _files.WriteText("note.txt", "atomic-content");

        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
        Assert.Equal("atomic-content", await _files.ReadText("note.txt"));
    }

    [Fact]
    public async Task Write_Overwrite_ReplacesContent()
    {
        await _files.WriteText("note.txt", "v1");
        await _files.WriteText("note.txt", "v2");
        Assert.Equal("v2", await _files.ReadText("note.txt"));
    }

    [Fact]
    public async Task Write_Exclusive_FailsWhenFileExists_AndKeepsOldContent()
    {
        await _files.WriteText("note.txt", "original");

        await Assert.ThrowsAsync<IOException>(() => _files.WriteText("note.txt", "new", exclusive: true));

        Assert.Equal("original", await _files.ReadText("note.txt"));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData("/abs/path.txt")]
    public async Task Write_PathGuard_RejectsEscapes(string badPath)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _files.WriteText(badPath, "x"));
    }

    [Fact]
    public async Task Write_PathGuard_RejectsWindowsAbsolutePath()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _files.WriteText(@"C:\temp\escape.txt", "x"));
    }

    [Fact]
    public async Task WriteJson_ReadJson_Roundtrips()
    {
        var data = new { Name = "demo", Count = 3 };
        await _files.WriteJson("data.json", data);

        var read = await _files.ReadJson<System.Text.Json.JsonElement>("data.json", TestContext.Current.CancellationToken);
        Assert.Equal("demo", read.GetProperty("Name").GetString());
        Assert.Equal(3, read.GetProperty("Count").GetInt32());
    }

    [Fact]
    public async Task Write_CreatesParentDirectories()
    {
        await _files.WriteText("sub/dir/note.txt", "nested");
        Assert.Equal("nested", await _files.ReadText("sub/dir/note.txt"));
    }

    [Fact]
    public async Task List_ReturnsFilesAndDirectories()
    {
        await _files.WriteText("a.txt", "12345");
        await _files.Mkdir("sub");

        var entries = await _files.List();

        Assert.Contains(entries, e => e.Name == "a.txt" && e.Type == WorkspaceEntryType.File && e.Size == 5);
        Assert.Contains(entries, e => e.Name == "sub" && e.Type == WorkspaceEntryType.Directory);
    }

    [Fact]
    public async Task Rename_MovesFile_AndFailsWhenTargetExists()
    {
        await _files.WriteText("a.txt", "A");
        await _files.WriteText("b.txt", "B");

        await Assert.ThrowsAsync<IOException>(() => _files.Rename("a.txt", "b.txt"));

        await _files.Rename("a.txt", "c.txt");
        Assert.Equal("A", await _files.ReadText("c.txt"));
        Assert.False(File.Exists(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public async Task Remove_DeletesFile_AndDirectoryOnlyWhenRecursive()
    {
        await _files.WriteText("sub/a.txt", "A");

        await Assert.ThrowsAsync<IOException>(() => _files.Remove("sub"));

        await _files.Remove("sub", recursive: true);
        Assert.False(Directory.Exists(Path.Combine(_root, "sub")));
    }

    [Fact]
    public async Task Mkdir_ParentMustExist()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _files.Mkdir("a/b/c"));
    }

    [Fact]
    public async Task Unicode_FileNames_Work()
    {
        const string name = "kịch bản tiếng Việt.txt";
        await _files.WriteText(name, "nội dung");

        Assert.Equal("nội dung", await _files.ReadText(name));
        var entries = await _files.List(ct: TestContext.Current.CancellationToken);
        Assert.Contains(entries, e => e.Name == name);
    }

    [Fact]
    public async Task Read_Binary_Roundtrips()
    {
        var bytes = new byte[] { 0, 1, 2, 250, 251, 252 };
        await _files.Write("img.bin", bytes, ct: TestContext.Current.CancellationToken);
        Assert.Equal(bytes, await _files.Read("img.bin", TestContext.Current.CancellationToken));
    }
}
