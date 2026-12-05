using System.Text.Json;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Test;

public class DelegateToolsTests
{
    private const string ChildReport = """{"title":"Morning","shots":[{"title":"Opening","description":"A quiet street","prompt":"Slow tracking shot","durationSeconds":5}]}""";

    [Theory]
    [InlineData("general", DelegationPurpose.General, "general", null)]
    [InlineData("storyboard", DelegationPurpose.Storyboard, "storyboard", "previous-delegation")]
    public async Task DelegateTask_MapsPurposeAndReturnsCamelCaseRecord(
        string purpose,
        DelegationPurpose expectedPurpose,
        string expectedJsonPurpose,
        string? repairOf)
    {
        using var fixture = new Fixture();
        var tools = fixture.CreateTools();

        var json = await tools.DelegateTask("Create a draft", purpose, repairOf);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(expectedJsonPurpose, root.GetProperty("purpose").GetString());
        Assert.Equal(fixture.Parent.Id, root.GetProperty("parentSessionId").GetString());
        Assert.False(root.TryGetProperty("ParentSessionId", out _));

        var record = await fixture.Delegations.LoadAsync(root.GetProperty("id").GetString()!);
        Assert.Equal(expectedPurpose, record.Purpose);
        Assert.Equal("Create a draft", record.Task);
        Assert.Equal(repairOf, record.RepairOf);
        Assert.Equal(ChildReport, record.Report);
    }

    [Fact]
    public async Task DelegateTask_InvalidPurpose_ThrowsArgumentException()
    {
        using var fixture = new Fixture();
        var tools = fixture.CreateTools();

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            tools.DelegateTask("Create a draft", "invalid", null));

        Assert.Equal("purpose", exception.ParamName);
    }

    private sealed class FakeChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, ChildReport);
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-delegate-tools-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Files = new WorkspaceFiles(Root);
            Sessions = new AgentSessionStore(Files);
            Delegations = new DelegationStore(Files);
            Storyboards = new StoryboardStore(Files);
            Parent = new AgentSession
            {
                Title = "Parent",
                Messages = [new AgentMessage { Role = AgentMessageRole.User, Content = "Create a storyboard" }],
            };
        }

        private string Root { get; }
        private WorkspaceFiles Files { get; }
        private AgentSessionStore Sessions { get; }
        public DelegationStore Delegations { get; }
        private StoryboardStore Storyboards { get; }
        public AgentSession Parent { get; }

        public DelegateTools CreateTools()
        {
            var service = new AgentDelegationService(
                Files, new CanvasDocument(), new FakeChatClient(), Sessions, Delegations, Storyboards);
            return new DelegateTools(service, Parent);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
