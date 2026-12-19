using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

[assembly: InternalsVisibleTo("CreatorFlow.Test")]

namespace CreatorFlow.Core.Agents;

/// <summary>
/// Runs bounded child-agent delegations with independent sessions, read-only tools,
/// persisted audit records, and immediate storyboard validation.
/// </summary>
public sealed class AgentDelegationService
{
    private const int MaxDelegationsPerMessage = 2;
    private const int MaxReportCharacters = 20_000;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ParentLocks = new();

    private readonly IWorkspaceFiles _files;
    private readonly CanvasDocument _document;
    private readonly IChatClient _chatClient;
    private readonly AgentSessionStore _sessions;
    private readonly DelegationStore _delegations;
    private readonly StoryboardStore _storyboards;
    private readonly PluginToolGateway? _pluginTools;
    private readonly TimeSpan _timeout;

    /// <summary>Binds the service to the parent session's workspace and shared chat client.</summary>
    public AgentDelegationService(
        IWorkspaceFiles files,
        CanvasDocument document,
        IChatClient chatClient,
        AgentSessionStore sessions,
        DelegationStore delegations,
        StoryboardStore storyboards,
        PluginToolGateway? pluginTools = null)
        : this(files, document, chatClient, sessions, delegations, storyboards, DefaultTimeout, pluginTools)
    {
    }

    internal AgentDelegationService(
        IWorkspaceFiles files,
        CanvasDocument document,
        IChatClient chatClient,
        AgentSessionStore sessions,
        DelegationStore delegations,
        StoryboardStore storyboards,
        TimeSpan timeout,
        PluginToolGateway? pluginTools = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(delegations);
        ArgumentNullException.ThrowIfNull(storyboards);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");

        _files = files;
        _document = document;
        _chatClient = chatClient;
        _sessions = sessions;
        _delegations = delegations;
        _storyboards = storyboards;
        _pluginTools = pluginTools;
        _timeout = timeout;
    }

    /// <summary>
    /// Delegates one task to a new child session. At most two delegations are allowed for
    /// the parent's latest user message, and children for the same parent run sequentially.
    /// </summary>
    public async Task<DelegationRecord> DelegateAsync(
        AgentSession parent,
        string task,
        DelegationPurpose purpose,
        string? repairOf,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        if (!Enum.IsDefined(purpose))
            throw new ArgumentOutOfRangeException(nameof(purpose));
        if (parent.ParentSessionId is not null)
            throw new InvalidOperationException("A delegated child session cannot delegate another task.");

        var parentMessage = parent.Messages.LastOrDefault(message => message.Role == AgentMessageRole.User)
            ?? throw new InvalidOperationException("The parent session must contain a user message before delegation.");
        var parentLock = ParentLocks.GetOrAdd(parent.Id, static _ => new SemaphoreSlim(1, 1));
        await parentLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var used = await _delegations.CountForMessageAsync(parent.Id, parentMessage.TimestampUtc)
                .ConfigureAwait(false);
            if (used >= MaxDelegationsPerMessage)
            {
                throw new InvalidOperationException(
                    $"Delegation budget exceeded: at most {MaxDelegationsPerMessage} delegations are allowed per parent user message.");
            }

            var child = new AgentSession
            {
                Title = "Delegated task",
                ParentSessionId = parent.Id,
            };
            child.Messages.Add(new AgentMessage
            {
                Role = AgentMessageRole.System,
                Content = CreateSystemInstructions(purpose),
            });
            await _sessions.SaveAsync(child).ConfigureAwait(false);

            var record = new DelegationRecord
            {
                ParentSessionId = parent.Id,
                ParentMessageUtc = parentMessage.TimestampUtc,
                ChildSessionId = child.Id,
                Purpose = purpose,
                RepairOf = repairOf,
                Task = task,
                Status = DelegationStatus.Pending,
            };
            await _delegations.SaveAsync(record).ConfigureAwait(false);

            var report = new StringBuilder();
            using var timeoutSource = new CancellationTokenSource(_timeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutSource.Token);
            try
            {
                record.Status = DelegationStatus.Running;
                record.StartedUtc = DateTime.UtcNow;
                await _delegations.SaveAsync(record).ConfigureAwait(false);

                var runtime = new AgentRuntime(_chatClient, _sessions);
                var truncated = false;
                await foreach (var chunk in runtime.SendAsync(
                    child, task, CreateReadOnlyTools(), linkedSource.Token).ConfigureAwait(false))
                {
                    var remaining = MaxReportCharacters - report.Length;
                    if (chunk.Length > remaining)
                    {
                        if (remaining > 0)
                            report.Append(chunk, 0, remaining);
                        truncated = true;
                        break;
                    }

                    report.Append(chunk);
                }

                if (truncated)
                {
                    record.Status = DelegationStatus.Error;
                    record.ErrorMessage = "Child report exceeded the 20,000 character limit and was truncated.";
                }
                else
                {
                    record.Status = DelegationStatus.Done;
                    if (purpose == DelegationPurpose.Storyboard)
                    {
                        var draft = StoryboardParser.Parse(record.Id, parent.Id, report.ToString());
                        record.ValidationErrors.AddRange(draft.ValidationErrors);
                        await _storyboards.SaveAsync(draft).ConfigureAwait(false);
                        await _storyboards.MarkStaleExceptAsync(parent.Id, draft.Id).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !timeoutSource.IsCancellationRequested)
            {
                record.Status = DelegationStatus.Error;
                record.ErrorMessage = "Delegation was cancelled by the caller.";
                throw;
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
            {
                record.Status = DelegationStatus.Timeout;
                record.ErrorMessage = "Delegation exceeded its configured time limit.";
            }
            catch (Exception ex)
            {
                record.Status = DelegationStatus.Error;
                record.ErrorMessage = ex.Message;
            }
            finally
            {
                record.Report = report.ToString();
                record.CompletedUtc = DateTime.UtcNow;
                await _delegations.SaveAsync(record).ConfigureAwait(false);
            }

            return record;
        }
        finally
        {
            parentLock.Release();
        }
    }

    private IList<AITool> CreateReadOnlyTools()
    {
        var canvasTools = new CanvasTools(new CanvasStore(_files), _document);
        var workspaceTools = new WorkspaceTools(_files);
        var memoryTools = new MemoryTools(_files);
        var pluginTools = _pluginTools?.CreateReadOnlyTools(_files, new CanvasStore(_files), _document) ?? [];
        return
        [
            AIFunctionFactory.Create(canvasTools.GetCanvasSummary, name: "get_canvas_summary"),
            AIFunctionFactory.Create(workspaceTools.ReadWorkspaceFile, name: "read_workspace_file"),
            AIFunctionFactory.Create(memoryTools.Recall, name: "recall"),
            ..pluginTools,
        ];
    }

    private static string CreateSystemInstructions(DelegationPurpose purpose)
    {
        const string common = """
            You are a delegated child agent. Complete only the assigned task.
            You may inspect the canvas, workspace, and long-term memory with the provided read-only tools.
            Do not modify the canvas or workspace, do not store memory, and do not delegate another task.
            Return a concise report to the parent agent.
            """;
        if (purpose != DelegationPurpose.Storyboard)
            return common;

        return common + """

            For a storyboard task, return only a JSON object with this schema:
            {"title":"...","shots":[{"title":"...","description":"...","prompt":"...","durationSeconds":5}]}
            Include 1 to 12 shots. Every shot field is required and durationSeconds must be from 0.1 to 60.
            Do not wrap the JSON in prose.
            """;
    }
}
