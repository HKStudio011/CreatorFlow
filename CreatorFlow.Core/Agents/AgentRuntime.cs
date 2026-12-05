using System.Text;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Core.Agents;

/// <summary>
/// Runs a chat with an <see cref="IChatClient"/>: appends the user message,
/// streams the assistant response back to the caller, and persists both
/// messages to the session file (even when streaming fails midway).
/// </summary>
public sealed class AgentRuntime
{
    private readonly IChatClient _chatClient;
    private readonly AgentSessionStore _sessions;

    /// <summary>Binds the runtime to an LLM client and a session store.</summary>
    public AgentRuntime(IChatClient chatClient, AgentSessionStore sessions)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(sessions);
        _chatClient = chatClient;
        _sessions = sessions;
    }

    /// <summary>Sends a user message using the original positional cancellation-token contract.</summary>
    public IAsyncEnumerable<string> SendAsync(
        AgentSession session,
        string userMessage,
        IList<AITool>? tools,
        CancellationToken ct) =>
        SendAsync(session, userMessage, tools, systemInstructions: null, ct);

    /// <summary>
    /// Sends a user message and yields assistant text chunks as they stream in.
    /// Optional system instructions are prepended to the request without being persisted.
    /// The session is saved after the user message and again after the assistant response completes.
    /// </summary>
    public async IAsyncEnumerable<string> SendAsync(
        AgentSession session,
        string userMessage,
        IList<AITool>? tools = null,
        string? systemInstructions = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(userMessage))
            throw new ArgumentException("Message must not be empty.", nameof(userMessage));

        session.Messages.Add(new AgentMessage { Role = AgentMessageRole.User, Content = userMessage });
        await _sessions.SaveAsync(session).ConfigureAwait(false);

        IEnumerable<ChatMessage> history = session.Messages.Select(m => new ChatMessage(
            m.Role switch
            {
                AgentMessageRole.User => ChatRole.User,
                AgentMessageRole.Assistant => ChatRole.Assistant,
                AgentMessageRole.System => ChatRole.System,
                _ => ChatRole.Tool,
            },
            m.Content));
        if (!string.IsNullOrWhiteSpace(systemInstructions))
            history = history.Prepend(new ChatMessage(ChatRole.System, systemInstructions));

        var options = tools is null ? null : new ChatOptions { Tools = tools };

        var full = new StringBuilder();
        try
        {
            await foreach (var update in _chatClient.GetStreamingResponseAsync(history, options, ct).ConfigureAwait(false))
            {
                var text = update.Text;
                if (!string.IsNullOrEmpty(text))
                {
                    full.Append(text);
                    yield return text;
                }
            }
        }
        finally
        {
            // Save whatever the assistant produced (full response, or a partial
            // one when the connection died mid-stream).
            if (full.Length > 0)
            {
                session.Messages.Add(new AgentMessage { Role = AgentMessageRole.Assistant, Content = full.ToString() });
                await _sessions.SaveAsync(session).ConfigureAwait(false);
            }
        }
    }
}
