using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class WorkspaceServiceTests : IDisposable
{
    private readonly string _root;
    private readonly WorkspaceService _service;

    public WorkspaceServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cf-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _service = new WorkspaceService(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void CreateProject_CreatesDirectory_AndListsIt()
    {
        _service.CreateProject("demo");

        Assert.True(Directory.Exists(Path.Combine(_root, "demo")));
        Assert.Contains("demo", _service.ListProjects());
    }

    [Fact]
    public void CreateProject_Duplicate_Throws_AndKeepsData()
    {
        _service.CreateProject("demo");
        File.WriteAllText(Path.Combine(_root, "demo", "keep.txt"), "keep");

        Assert.Throws<InvalidOperationException>(() => _service.CreateProject("demo"));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_root, "demo", "keep.txt")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("bad:name")]
    [InlineData("bad|name")]
    [InlineData("bad?name")]
    [InlineData("bad*name")]
    [InlineData("dot.")]
    [InlineData("space ")]
    public void CreateProject_InvalidName_Throws(string badName)
    {
        Assert.Throws<ArgumentException>(() => _service.CreateProject(badName));
    }

    [Fact]
    public void CreateProject_UnicodeName_Works()
    {
        _service.CreateProject("kịch bản mẫu");
        Assert.Contains("kịch bản mẫu", _service.ListProjects());
    }

    [Fact]
    public void OpenProject_ReturnsServiceRootedAtProject()
    {
        _service.CreateProject("demo");
        var files = _service.OpenProject("demo");

        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "demo")), files.Root);
    }

    [Fact]
    public void OpenProject_Missing_Throws()
    {
        Assert.Throws<DirectoryNotFoundException>(() => _service.OpenProject("nope"));
    }

    [Fact]
    public void ListProjects_EmptyRoot_ReturnsEmpty()
    {
        Assert.Empty(_service.ListProjects());
    }
}
