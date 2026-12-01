using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class WorkspacePathsTests
{
    [Fact]
    public void ResolveWithin_RootWithTrailingSeparator_AcceptsChildren()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-trail") + Path.DirectorySeparatorChar;
        var resolved = WorkspacePaths.ResolveWithin(root, "a.txt");

        Assert.EndsWith("a.txt", resolved);
        Assert.DoesNotContain("..", resolved);
    }

    [Theory]
    [InlineData("a/../b.txt")]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    public void ResolveWithin_DotDotSegments_Rejected(string relative)
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-guard");
        Assert.Throws<ArgumentException>(() => WorkspacePaths.ResolveWithin(root, relative));
    }

    [Fact]
    public void FindRepositoryRoot_WalksUpToSlnx()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-repo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var nested = Path.Combine(root, "bin", "Debug", "net10.0");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(root, "CreatorFlow.slnx"), "<Solution />");

            var found = WorkspacePaths.FindRepositoryRoot(nested);

            Assert.Equal(root, found);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FindRepositoryRoot_NoSlnx_ReturnsNull()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-norepo-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            Assert.Null(WorkspacePaths.FindRepositoryRoot(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
