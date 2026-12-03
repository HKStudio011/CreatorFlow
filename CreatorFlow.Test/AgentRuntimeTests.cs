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
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            foreach (var chunk in _chunks)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
            }
            if (_throw) throw new InvalidOperationException("server unreachable");
            await Task.CompletedTask;
        }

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
