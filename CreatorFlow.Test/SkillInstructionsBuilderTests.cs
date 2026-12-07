using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class SkillInstructionsBuilderTests
{
    [Fact]
    public void BuildInstructions_NoSkills_ReturnsParentInstructions()
    {
        var instructions = SkillInstructionsBuilder.BuildInstructions([]);

        Assert.Equal(AgentInstructions.Parent, instructions);
    }

    [Fact]
    public void BuildInstructions_SortsSkillsById_AndNeverIncludesDefaultTask()
    {
        var skills = new[]
        {
            new SkillDefinition
            {
                Id = "zeta",
                Instructions = "Zeta instructions.",
                DefaultTask = "ZETA DEFAULT MUST NOT BE INCLUDED",
            },
            new SkillDefinition
            {
                Id = "alpha",
                Instructions = "Alpha instructions.",
                DefaultTask = "ALPHA DEFAULT MUST NOT BE INCLUDED",
            },
        };

        var instructions = SkillInstructionsBuilder.BuildInstructions(skills);

        Assert.Equal(
            AgentInstructions.Parent + "\n\nAlpha instructions.\n\nZeta instructions.",
            instructions);
        Assert.DoesNotContain("DEFAULT MUST NOT BE INCLUDED", instructions);
    }

    [Fact]
    public void BuildInstructions_NullInputAndNullInstructions_AreSafe()
    {
        Assert.Equal(AgentInstructions.Parent, SkillInstructionsBuilder.BuildInstructions(null));
        Assert.Equal(
            AgentInstructions.Parent,
            SkillInstructionsBuilder.BuildInstructions([null!, new SkillDefinition { Instructions = null! }]));
    }

    [Fact]
    public void BuildTools_UnionsSkillsInKnownToolOrder()
    {
        var skills = new[]
        {
            new SkillDefinition
            {
                Tools = ["delegate_task", "recall", "update_text_node", "create_text_node"],
            },
            new SkillDefinition
            {
                Tools = [
                    "read_workspace_file",
                    "remember",
                    "get_canvas_summary",
                    "write_workspace_file",
                    "create_text_node"
                ],
            },
        };

        var tools = SkillInstructionsBuilder.BuildTools(skills);

        Assert.Equal([
            "create_text_node",
            "update_text_node",
            "get_canvas_summary",
            "read_workspace_file",
            "write_workspace_file",
            "remember",
            "recall",
            "delegate_task"
        ], tools);
    }

    [Fact]
    public void BuildTools_AppendsDistinctValidMcpIdsInOrdinalOrder()
    {
        var skills = new[]
        {
            new SkillDefinition
            {
                Tools = [
                    "mcp__zeta__echo",
                    "delegate_task",
                    "mcp__alpha__zulu",
                    "mcp__alpha__echo",
                ],
            },
            new SkillDefinition
            {
                Tools = [
                    "recall",
                    "mcp__alpha__echo",
                    "mcp__alpha__Alpha",
                    "mcp__malformed",
                    "run_code",
                ],
            },
        };

        var tools = SkillInstructionsBuilder.BuildTools(skills);

        Assert.Equal([
            "recall",
            "delegate_task",
            "mcp__alpha__Alpha",
            "mcp__alpha__echo",
            "mcp__alpha__zulu",
            "mcp__zeta__echo",
        ], tools);
    }

    [Fact]
    public void BuildTools_NullInputNullToolsAndUnknownTools_AreSafe()
    {
        Assert.Empty(SkillInstructionsBuilder.BuildTools(null));
        Assert.Empty(SkillInstructionsBuilder.BuildTools([
            null!,
            new SkillDefinition { Tools = null! },
            new SkillDefinition { Tools = ["run_code"] },
        ]));
    }

    [Fact]
    public async Task AgentSession_EnabledSkillIds_RoundTripsThroughStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-skill-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            var store = new AgentSessionStore(files);
            var session = await store.CreateAsync("Skills");
            session.EnabledSkillIds.Add("zeta");
            session.EnabledSkillIds.Add("alpha");

            await store.SaveAsync(session);
            var loaded = await store.LoadAsync(session.Id);

            Assert.Equal(["zeta", "alpha"], loaded.EnabledSkillIds);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("""
        {
          "id": "legacy",
          "title": "Legacy",
          "messages": []
        }
        """)]
    [InlineData("""
        {
          "id": "legacy",
          "title": "Legacy",
          "enabledSkillIds": null,
          "messages": []
        }
        """)]
    public async Task AgentSession_LegacyEnabledSkillIds_LoadsAsEmpty(string json)
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-skill-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            await files.MkdirAsync("agents", TestContext.Current.CancellationToken);
            await files.WriteAsync("agents/legacy.json", json, ct: TestContext.Current.CancellationToken);

            var loaded = await new AgentSessionStore(files).LoadAsync("legacy");

            Assert.NotNull(loaded.EnabledSkillIds);
            Assert.Empty(loaded.EnabledSkillIds);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
