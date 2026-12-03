namespace CreatorFlow.Core.Agents;

/// <summary>Role of a chat message within an agent session.</summary>
public enum AgentMessageRole
{
    /// <summary>System prompt or instructions.</summary>
    System,

    /// <summary>User input.</summary>
    User,

    /// <summary>Assistant (model) output.</summary>
    Assistant,

    /// <summary>Tool output returned to the model.</summary>
    Tool,
}

/// <summary>One message in an agent session, persisted to the session file.</summary>
public sealed class AgentMessage
{
    /// <summary>Who produced the message.</summary>
    public AgentMessageRole Role { get; set; }

    /// <summary>Message text.</summary>
    public string Content { get; set; } = "";

    /// <summary>UTC timestamp when the message was recorded.</summary>
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}
