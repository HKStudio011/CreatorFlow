using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Test;

public class AgentRuntimeTests
{
    private sealed class FakeChatClient : IChatClient
    {
        private readonly string[] _chunks;
        private readonly bool _throw;

        public FakeChatClient(string[] chunks, bool throwOnCall = false)
        {
            _chunks = chunks;
            _throw = throwOnCall;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = messages.ToList();
            foreach (var chunk in _chunks)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
            }
            if (_throw) throw new InvalidOperationException("server unreachable");
            await Task.CompletedTask;
        }

        public IReadOnlyList<ChatMessage>? LastRequest { get; private set; }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static (AgentSessionStore Sessions, AgentSession Session, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sessions = new AgentSessionStore(new WorkspaceFiles(root));
        var session = new AgentSession { Title = "test" };
        return (sessions, session, root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SendAsync_StreamsChunks_AndPersistsBothMessages()
    {
        var (sessions, session, root) = Create();
        try
        {
            var runtime = new AgentRuntime(new FakeChatClient(new[] { "Xin ", "chào", "!" }), sessions);

            var chunks = new List<string>();
            await foreach (var chunk in runtime.SendAsync(session, "Xin chào"))
                chunks.Add(chunk);

            Assert.Equal(new[] { "Xin ", "chào", "!" }, chunks);

            var loaded = await sessions.LoadAsync(session.Id);
            Assert.Equal(2, loaded.Messages.Count);
            Assert.Equal(AgentMessageRole.User, loaded.Messages[0].Role);
            Assert.Equal("Xin chào", loaded.Messages[0].Content);
            Assert.Equal(AgentMessageRole.Assistant, loaded.Messages[1].Role);
            Assert.Equal("Xin chào!", loaded.Messages[1].Content);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SendAsync_SystemInstructions_PrependsTransientSystemMessage()
    {
        var (sessions, session, root) = Create();
        session.Messages.Add(new AgentMessage { Role = AgentMessageRole.User, Content = "Earlier question" });
        session.Messages.Add(new AgentMessage { Role = AgentMessageRole.Assistant, Content = "Earlier answer" });
        try
        {
            var client = new FakeChatClient(["done"]);
            var runtime = new AgentRuntime(client, sessions);

            await foreach (var _ in runtime.SendAsync(
                session, "Latest question", systemInstructions: "Delegate storyboard requests",
                ct: TestContext.Current.CancellationToken)) { }

            var request = Assert.IsType<List<ChatMessage>>(client.LastRequest);
            Assert.Equal(4, request.Count);
            Assert.Equal(ChatRole.System, request[0].Role);
            Assert.Equal("Delegate storyboard requests", request[0].Text);
            Assert.Equal(
                [ChatRole.User, ChatRole.Assistant, ChatRole.User],
                request.Skip(1).Select(message => message.Role).ToArray());
            Assert.Equal(
                ["Earlier question", "Earlier answer", "Latest question"],
                request.Skip(1).Select(message => message.Text).ToArray());

            Assert.Equal(4, session.Messages.Count);
            Assert.DoesNotContain(session.Messages, message => message.Role == AgentMessageRole.System);
            var loaded = await sessions.LoadAsync(session.Id);
            Assert.Equal(4, loaded.Messages.Count);
            Assert.DoesNotContain(loaded.Messages, message => message.Role == AgentMessageRole.System);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SendAsync_ErrorDuringStreaming_SurfacesErrorAndKeepsUserMessage()
    {
        var (sessions, session, root) = Create();
        try
        {
            var runtime = new AgentRuntime(new FakeChatClient([], throwOnCall: true), sessions);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in runtime.SendAsync(session, "Xin chào")) { }
            });

            var loaded = await sessions.LoadAsync(session.Id);
            Assert.Single(loaded.Messages);
            Assert.Equal(AgentMessageRole.User, loaded.Messages[0].Role);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task SendAsync_ErrorAfterChunk_KeepsPartialAssistant()
    {
        var (sessions, session, root) = Create();
        try
        {
            var runtime = new AgentRuntime(new FakeChatClient(new[] { "phần đầu" }, throwOnCall: true), sessions);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in runtime.SendAsync(session, "Xin chào")) { }
            });

            var loaded = await sessions.LoadAsync(session.Id);
            Assert.Equal(2, loaded.Messages.Count);
            Assert.Equal(AgentMessageRole.Assistant, loaded.Messages[1].Role);
            Assert.Equal("phần đầu", loaded.Messages[1].Content);
        }
        finally { Cleanup(root); }
    }
}
