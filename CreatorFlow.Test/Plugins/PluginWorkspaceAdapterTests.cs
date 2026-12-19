using System.Diagnostics;
using System.Text;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test.Plugins;

public sealed class PluginWorkspaceAdapterTests
{
    [Fact]
    public async Task WriteThenReadTextAsync_EnforcesUtf8ByteLimit()
    {
        using var fixture = new Fixture();
        var content = new string('é', 32_768);
        await fixture.Files.MkdirAsync("assets");

        await fixture.Adapter.WriteTextAsync("assets/note.cfnote", content);
        var read = await fixture.Adapter.ReadTextAsync("assets/note.cfnote");

        Assert.Equal(65_536, Encoding.UTF8.GetByteCount(read));
        Assert.Equal(content, read);
        var oversized = new string('é', 32_769);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Adapter.WriteTextAsync("assets/oversize.cfnote", oversized));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "assets", "oversize.cfnote")));
    }

    [Fact]
    public async Task ReadTextAsync_OversizeFile_ThrowsBeforeReturningContent()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "oversize.txt"), new string('x', 65_537));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Adapter.ReadTextAsync("oversize.txt"));

        Assert.Equal("plugin_workspace_too_large", error.Message);
    }

    [Fact]
    public async Task OpenReadAsync_OversizeFile_StreamRejectsBeyondUtf8ByteLimit()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "oversize.txt"), new string('x', 65_537));

        await using var stream = await fixture.Adapter.OpenReadAsync(
            "oversize.txt", TestContext.Current.CancellationToken);
        var buffer = new byte[8_192];
        var total = 0;
        var error = await Record.ExceptionAsync(async () =>
        {
            while (true)
            {
                var read = await stream.ReadAsync(
                    buffer, TestContext.Current.CancellationToken);
                if (read == 0) break;
                total += read;
            }
        });

        var invalid = Assert.IsType<InvalidDataException>(error);
        Assert.Equal("plugin_workspace_too_large", invalid.Message);
        Assert.Equal(65_536, total);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("assets/../../outside.txt")]
    public async Task WriteTextAsync_Traversal_DoesNotChangeHost(string path)
    {
        using var fixture = new Fixture();
        var outside = Path.GetFullPath(Path.Combine(fixture.Root, "..", "outside.txt"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Adapter.WriteTextAsync(path, "must not escape"));

        Assert.False(File.Exists(outside));
    }

    [Fact]
    public async Task WriteTextAsync_ReparsePoint_DoesNotEscapeWorkspace()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var outside = Path.Combine(Path.GetTempPath(), "cf-plugin-workspace-outside-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(fixture.Root, "linked");
        Directory.CreateDirectory(outside);
        try
        {
            var start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(outside);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            if (process.ExitCode != 0 || !Directory.Exists(link)) return;

            await Assert.ThrowsAsync<ArgumentException>(() =>
                fixture.Adapter.WriteTextAsync("linked/escaped.txt", "must not escape"));

            Assert.False(File.Exists(Path.Combine(outside, "escaped.txt")));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task CreateDirectoryAsync_Traversal_DoesNotCreateOutsideDirectory()
    {
        using var fixture = new Fixture();
        var outside = Path.GetFullPath(Path.Combine(fixture.Root, "..", "outside-directory"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Adapter.CreateDirectoryAsync("../outside-directory"));

        Assert.False(Directory.Exists(outside));
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-plugin-workspace-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Files = new WorkspaceFiles(Root);
            Adapter = new PluginWorkspaceAdapter(Files);
        }

        public string Root { get; }
        public WorkspaceFiles Files { get; }
        public PluginWorkspaceAdapter Adapter { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
