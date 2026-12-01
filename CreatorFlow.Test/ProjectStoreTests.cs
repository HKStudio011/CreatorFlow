using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class ProjectStoreTests
{
    private static (ProjectStore Store, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-proj-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new ProjectStore(root), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void CreateProject_CreatesDirectoryAndValidCanvasJson()
    {
        var (store, root) = Create();
        try
        {
            var project = store.CreateProject("demo1");

            Assert.True(Directory.Exists(project.Directory));
            var canvas = File.ReadAllText(Path.Combine(project.Directory, "canvas.json"));
            var doc = System.Text.Json.JsonDocument.Parse(canvas);
            Assert.True(doc.RootElement.TryGetProperty("nodes", out var nodes));
            Assert.True(doc.RootElement.TryGetProperty("edges", out _));
            Assert.Equal(0, nodes.GetArrayLength());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void ListProjects_ContainsCreatedProject_AndOpenReturnsFiles()
    {
        var (store, root) = Create();
        try
        {
            store.CreateProject("demo1");
            store.CreateProject("demo2");

            var names = store.ListProjects().Select(p => p.Name).ToList();
            Assert.Contains("demo1", names);
            Assert.Contains("demo2", names);

            var files = store.OpenProject("demo1");
            var (_, entries) = files.ListAsync().GetAwaiter().GetResult();
            Assert.Contains(entries, e => e.Name == "canvas.json");
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("bad/name")]
    [InlineData("bad\\name")]
    [InlineData("bad:name")]
    [InlineData("bad*name")]
    [InlineData("bad?name")]
    [InlineData("bad\"name")]
    [InlineData("bad<name>")]
    [InlineData("bad|name")]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateProject_InvalidName_Throws(string name)
    {
        var (store, root) = Create();
        try
        {
            Assert.Throws<ArgumentException>(() => store.CreateProject(name));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void CreateProject_Duplicate_Throws()
    {
        var (store, root) = Create();
        try
        {
            store.CreateProject("demo1");
            Assert.Throws<IOException>(() => store.CreateProject("demo1"));
        }
        finally { Cleanup(root); }
    }
}
