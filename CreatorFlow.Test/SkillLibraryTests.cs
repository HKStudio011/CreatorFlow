using System.Text;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class SkillLibraryTests
{
    private static (WorkspaceFiles Files, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (new WorkspaceFiles(root), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static async Task WriteSkillAsync(
        WorkspaceFiles files,
        string directory,
        string id = "skill",
        string? name = "Skill",
        string description = "Description",
        string version = "1.0.0",
        string[]? tools = null,
        string defaultTask = "Default task",
        string instructions = "Follow the skill instructions.")
    {
        var ct = TestContext.Current.CancellationToken;
        await files.MkdirAsync("skills", ct);
        await files.MkdirAsync($"skills/{directory}", ct);
        await files.WriteJsonAsync($"skills/{directory}/skill.json", new
        {
            id,
            name,
            description,
            version,
            tools = tools ?? ["recall"],
            defaultTask,
        }, ct: ct);
        await files.WriteAsync($"skills/{directory}/instructions.md", instructions, ct: ct);
    }

    [Fact]
    public async Task LoadAsync_ValidSkill_ReadsManifestAndUtf8Instructions()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(
                files,
                "story-vi",
                id: "story-vi",
                name: "Story VI",
                description: "Mô tả điện ảnh",
                version: "2.1.0",
                tools: ["recall", "create_text_node"],
                defaultTask: "Tạo storyboard",
                instructions: "Giữ văn phong điện ảnh.\nDòng hai.");

            var skill = await new SkillLibrary(files).LoadAsync(
                "story-vi", TestContext.Current.CancellationToken);

            Assert.Equal("story-vi", skill.Id);
            Assert.Equal("Story VI", skill.Name);
            Assert.Equal("Mô tả điện ảnh", skill.Description);
            Assert.Equal("2.1.0", skill.Version);
            Assert.Equal(["recall", "create_text_node"], skill.Tools);
            Assert.Equal("Tạo storyboard", skill.DefaultTask);
            Assert.Equal("Giữ văn phong điện ảnh.\nDòng hai.", skill.Instructions);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task ListAsync_ValidSkills_ReturnsIdOrder()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "zeta", id: "zeta");
            await WriteSkillAsync(files, "alpha", id: "alpha");

            var skills = await new SkillLibrary(files).ListAsync(TestContext.Current.CancellationToken);

            Assert.Equal(["alpha", "zeta"], skills.Select(skill => skill.Id));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task ListAsync_MissingDirectory_ReturnsEmpty()
    {
        var (files, root) = Create();
        try
        {
            var skills = await new SkillLibrary(files).ListAsync(TestContext.Current.CancellationToken);
            Assert.Empty(skills);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task ManifestIdDifferentFromDirectory_LoadAndListThrowWithClearReason()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "directory-id", id: "other-id");
            var library = new SkillLibrary(files);

            var loadError = await Assert.ThrowsAsync<InvalidDataException>(
                () => library.LoadAsync("directory-id", TestContext.Current.CancellationToken));
            var listError = await Assert.ThrowsAsync<InvalidDataException>(
                () => library.ListAsync(TestContext.Current.CancellationToken));

            foreach (var error in new[] { loadError, listError })
            {
                Assert.Contains("skills/directory-id/skill.json", error.Message);
                Assert.Contains("other-id", error.Message);
                Assert.Contains("directory-id", error.Message);
                Assert.Contains("match", error.Message, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task LoadAsync_ValidMcpTool_AcceptsNamespacedId()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(
                files,
                "mcp",
                id: "mcp",
                tools: ["recall", "mcp__server-1__Tool_2"]);

            var skill = await new SkillLibrary(files).LoadAsync(
                "mcp", TestContext.Current.CancellationToken);

            Assert.Equal(["recall", "mcp__server-1__Tool_2"], skill.Tools);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("mcp__")]
    [InlineData("mcp__alpha__")]
    [InlineData("mcp__Alpha__echo")]
    [InlineData("mcp__alpha__echo.name")]
    public async Task LoadAsync_MalformedMcpTool_ThrowsWithFileAndReason(string tool)
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "bad", id: "bad", tools: [tool]);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SkillLibrary(files).LoadAsync(
                "bad", TestContext.Current.CancellationToken));

            Assert.Contains("skills/bad/skill.json", error.Message);
            Assert.Contains(tool, error.Message);
            Assert.Contains("tool", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task LoadAsync_UnknownTool_ThrowsWithFileAndReason()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "bad", id: "bad", tools: ["recall", "run_code"]);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SkillLibrary(files).LoadAsync(
                "bad", TestContext.Current.CancellationToken));

            Assert.Contains("skills/bad/skill.json", error.Message);
            Assert.Contains("run_code", error.Message);
            Assert.Contains("tool", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task ListAsync_MoreThan32Skills_ThrowsWithFileAndReason()
    {
        var (files, root) = Create();
        try
        {
            for (var index = 0; index < 33; index++)
            {
                var id = $"skill-{index:D2}";
                await WriteSkillAsync(files, id, id: id);
            }

            var error = await Assert.ThrowsAsync<InvalidDataException>(
                () => new SkillLibrary(files).ListAsync(TestContext.Current.CancellationToken));

            Assert.Contains("skills", error.Message);
            Assert.Contains("32", error.Message);
            Assert.Contains("33", error.Message);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task LoadAsync_InstructionsOver64KiBUtf8_ThrowsWithFileAndReason()
    {
        var (files, root) = Create();
        try
        {
            var instructions = new string('é', 32_769);
            Assert.True(Encoding.UTF8.GetByteCount(instructions) > 65_536);
            await WriteSkillAsync(files, "large", id: "large", instructions: instructions);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SkillLibrary(files).LoadAsync(
                "large", TestContext.Current.CancellationToken));

            Assert.Contains("skills/large/instructions.md", error.Message);
            Assert.Contains("64 KiB", error.Message);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task LoadAsync_InstructionsAt64KiB_Succeeds()
    {
        var (files, root) = Create();
        try
        {
            var instructions = new string('a', 65_536);
            await WriteSkillAsync(files, "boundary", id: "boundary", instructions: instructions);

            var skill = await new SkillLibrary(files).LoadAsync(
                "boundary", TestContext.Current.CancellationToken);

            Assert.Equal(65_536, Encoding.UTF8.GetByteCount(skill.Instructions));
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("has_underscore")]
    [InlineData("has space")]
    [InlineData("dots.are.bad")]
    [InlineData("../escape")]
    public async Task LoadAsync_InvalidId_ThrowsWithFileAndReason(string id)
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "bad", id: id);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SkillLibrary(files).LoadAsync(
                "bad", TestContext.Current.CancellationToken));

            Assert.Contains("skills/bad/skill.json", error.Message);
            Assert.Contains("id", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task LoadAsync_MalformedJson_ThrowsWithFileAndReason()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "bad", id: "bad");
            await files.WriteAsync("skills/bad/skill.json", "{not-json", ct: TestContext.Current.CancellationToken);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SkillLibrary(files).LoadAsync(
                "bad", TestContext.Current.CancellationToken));

            Assert.Contains("skills/bad/skill.json", error.Message);
            Assert.Contains("JSON", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task LoadAsync_MissingName_ThrowsWithFileAndReason()
    {
        var (files, root) = Create();
        try
        {
            await WriteSkillAsync(files, "bad", id: "bad", name: null);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new SkillLibrary(files).LoadAsync(
                "bad", TestContext.Current.CancellationToken));

            Assert.Contains("skills/bad/skill.json", error.Message);
            Assert.Contains("name", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Cleanup(root); }
    }
}
