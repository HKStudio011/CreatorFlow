using System.Text;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

namespace CreatorFlow.Core.Automations;

/// <summary>
/// Schedules declarative automations across every project and serializes all
/// automation and interactive agent execution through one application-wide lease.
/// </summary>
public sealed class AutomationManager : IAsyncDisposable
{
    private const string DelegateToolName = "delegate_task";
    private static readonly TimeSpan ProductionTickInterval = TimeSpan.FromSeconds(1);

    private readonly ProjectStore _projects;
    private readonly IChatClient _chatClient;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _agentRunLock = new(1, 1);
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _sync = new();
    private readonly Dictionary<AutomationKey, ActiveRun> _activeRuns = [];

    private Task _startup = Task.CompletedTask;
    private Task _scheduler = Task.CompletedTask;
    private bool _started;
    private bool _disposed;

    /// <summary>Binds the manager to a workspace and its shared chat client.</summary>
    public AutomationManager(ProjectStore projects, IChatClient chatClient)
        : this(projects, chatClient, static () => DateTime.UtcNow)
    {
    }

    internal AutomationManager(ProjectStore projects, IChatClient chatClient, Func<DateTime> utcNow)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(utcNow);
        _projects = projects;
        _chatClient = chatClient;
        _utcNow = utcNow;
    }

    /// <summary>Raised after a background run saves its project canvas.</summary>
    public event Action<string>? CanvasChanged;

    /// <summary>Starts startup reconciliation and the one-second scheduler once.</summary>
    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            _startup = ReconcileStartupAsync(_utcNow());
            _scheduler = RunSchedulerAsync(_startup);
        }
    }

    /// <summary>Queues a manual run when no other agent run is active and waits for its terminal state.</summary>
    /// <exception cref="InvalidOperationException">The global agent runner is busy.</exception>
    public async Task RunNowAsync(AutomationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Start();
        await AwaitStartupAsync().ConfigureAwait(false);
        var (projectName, files, persisted) = await FindDefinitionAsync(definition.Id).ConfigureAwait(false);
        var run = CreateRun(persisted, AutomationRunTrigger.Manual);
        var active = new ActiveRun(projectName, persisted.Id, files, run);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRuns.Count != 0 || !_agentRunLock.Wait(0))
                throw new InvalidOperationException("The agent runner is busy; try Run now again when it is idle.");
            active.LockAcquired = true;
            _activeRuns.Add(new AutomationKey(projectName, persisted.Id), active);
        }

        try
        {
            await new AutomationRunStore(files).SaveAsync(run).ConfigureAwait(false);
        }
        catch
        {
            RemoveActive(active);
            active.Completion.TrySetResult();
            ReleaseLock(active);
            throw;
        }

        Launch(active);
        await active.Completion.Task.ConfigureAwait(false);
    }

    /// <summary>Acquires the shared agent-run lease, waiting without bypassing scheduled work.</summary>
    public async Task<IDisposable> AcquireAgentRunLockAsync(CancellationToken ct = default)
    {
        lock (_sync) ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await _agentRunLock.WaitAsync(linked.Token).ConfigureAwait(false);
        lock (_sync)
        {
            if (_disposed)
            {
                _agentRunLock.Release();
                throw new ObjectDisposedException(nameof(AutomationManager));
            }
        }

        return new AgentRunLease(_agentRunLock);
    }

    /// <summary>Cancels queued/running automation, marks it skipped, and stops future ticks.</summary>
    public async ValueTask DisposeAsync()
    {
        Task scheduler;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _shutdown.Cancel();
            scheduler = _scheduler;
        }

        try
        {
            await scheduler.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }

        while (true)
        {
            Task[] completions;
            lock (_sync)
                completions = _activeRuns.Values.Select(active => active.Completion.Task).ToArray();
            if (completions.Length == 0) return;
            await Task.WhenAll(completions).ConfigureAwait(false);
        }
    }

    internal async Task TickAsync(DateTime nowUtc)
    {
        Start();
        await AwaitStartupAsync().ConfigureAwait(false);
        await _tickLock.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            foreach (var project in _projects.ListProjects())
            {
                var files = _projects.OpenProject(project.Name);
                var store = new AutomationStore(files);
                foreach (var definition in await store.ListAsync().ConfigureAwait(false))
                {
                    if (!definition.Enabled || definition.NextRunUtc is not { } nextRun || nextRun > nowUtc)
                        continue;

                    var key = new AutomationKey(project.Name, definition.Id);
                    var run = CreateRun(definition, AutomationRunTrigger.Scheduled);
                    var active = new ActiveRun(project.Name, definition.Id, files, run);
                    lock (_sync)
                    {
                        if (_disposed || _activeRuns.ContainsKey(key)) continue;
                        _activeRuns.Add(key, active);
                    }

                    try
                    {
                        await new AutomationRunStore(files).SaveAsync(run).ConfigureAwait(false);
                    }
                    catch
                    {
                        RemoveActive(active);
                        active.Completion.TrySetResult();
                        throw;
                    }

                    Launch(active);
                }
            }
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task RunSchedulerAsync(Task startup)
    {
        await startup.ConfigureAwait(false);
        using var timer = new PeriodicTimer(ProductionTickInterval);
        while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false))
            await TickAsync(_utcNow()).ConfigureAwait(false);
    }

    private Task AwaitStartupAsync()
    {
        lock (_sync) return _startup;
    }

    private async Task<(string ProjectName, WorkspaceFiles Files, AutomationDefinition Definition)> FindDefinitionAsync(
        string automationId)
    {
        foreach (var project in _projects.ListProjects())
        {
            var files = _projects.OpenProject(project.Name);
            var definition = (await new AutomationStore(files).ListAsync().ConfigureAwait(false))
                .FirstOrDefault(candidate => candidate.Id == automationId);
            if (definition is not null) return (project.Name, files, definition);
        }

        throw new FileNotFoundException($"Automation '{automationId}' was not found in any project.");
    }

    private async Task ReconcileStartupAsync(DateTime nowUtc)
    {
        foreach (var project in _projects.ListProjects())
        {
            var files = _projects.OpenProject(project.Name);
            var automationStore = new AutomationStore(files);
            var runStore = new AutomationRunStore(files);
            var runs = await runStore.ListAsync().ConfigureAwait(false);
            var interruptedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var run in runs.Where(run =>
                run.Status is AutomationRunStatus.Queued or AutomationRunStatus.Running))
            {
                interruptedIds.Add(run.AutomationId);
                run.Status = AutomationRunStatus.Skipped;
                run.CompletedUtc = nowUtc;
                run.Error = "Automation was interrupted by application shutdown.";
                await runStore.SaveAsync(run).ConfigureAwait(false);
            }

            foreach (var definition in await automationStore.ListAsync().ConfigureAwait(false))
            {
                if (interruptedIds.Contains(definition.Id))
                {
                    await ApplySkippedScheduleAsync(automationStore, definition, nowUtc).ConfigureAwait(false);
                    continue;
                }

                if (!definition.Enabled || definition.NextRunUtc is not { } nextRun || nextRun > nowUtc)
                    continue;

                var missed = CreateRun(definition, AutomationRunTrigger.Missed);
                missed.Status = AutomationRunStatus.Skipped;
                missed.CompletedUtc = nowUtc;
                missed.Error = "Scheduled time passed while the application was closed.";
                await runStore.SaveAsync(missed).ConfigureAwait(false);
                await ApplySkippedScheduleAsync(automationStore, definition, nowUtc).ConfigureAwait(false);
            }
        }
    }

    private static AutomationRun CreateRun(AutomationDefinition definition, AutomationRunTrigger trigger) => new()
    {
        AutomationId = definition.Id,
        OwnerSessionId = definition.OwnerSessionId,
        SkillId = definition.SkillId,
        Trigger = trigger,
        Status = AutomationRunStatus.Queued,
    };

    private void Launch(ActiveRun active)
    {
        _ = ExecuteActiveAsync(active).ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ExecuteActiveAsync(ActiveRun active)
    {
        var automationStore = new AutomationStore(active.Files);
        var runStore = new AutomationRunStore(active.Files);
        try
        {
            if (!active.LockAcquired)
            {
                await _agentRunLock.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                active.LockAcquired = true;
            }

            _shutdown.Token.ThrowIfCancellationRequested();
            var definition = await automationStore.LoadAsync(active.AutomationId).ConfigureAwait(false);
            if (active.Run.Trigger == AutomationRunTrigger.Scheduled && !definition.Enabled)
            {
                await MarkSkippedAsync(active, "Automation was disabled before its queued run started.")
                    .ConfigureAwait(false);
                return;
            }

            var startedUtc = _utcNow();
            ApplyStartedSchedule(definition, startedUtc);
            active.Run.Status = AutomationRunStatus.Running;
            active.Run.StartedUtc = startedUtc;
            await automationStore.SaveAsync(definition).ConfigureAwait(false);
            await runStore.SaveAsync(active.Run).ConfigureAwait(false);

            var sessions = new AgentSessionStore(active.Files);
            _ = await sessions.LoadAsync(definition.OwnerSessionId).ConfigureAwait(false);
            var skill = await new SkillLibrary(active.Files).LoadAsync(
                definition.SkillId, _shutdown.Token).ConfigureAwait(false);
            var requestedTools = SkillInstructionsBuilder.BuildTools([skill]);
            active.Run.ExcludedTools = requestedTools
                .Where(tool => tool == DelegateToolName)
                .ToList();
            var allowedTools = requestedTools.Where(tool => tool != DelegateToolName).ToArray();
            var effectiveTask = string.IsNullOrWhiteSpace(definition.Task)
                ? skill.DefaultTask?.Trim() ?? ""
                : definition.Task.Trim();
            if (effectiveTask.Length == 0)
                throw new InvalidDataException("Automation task or skill default task is required.");
            await runStore.SaveAsync(active.Run).ConfigureAwait(false);

            var canvasStore = new CanvasStore(active.Files);
            var canvas = await canvasStore.LoadAsync().ConfigureAwait(false);
            var child = new AgentSession
            {
                Title = $"Automation: {definition.Name}",
                ParentSessionId = definition.OwnerSessionId,
                EnabledSkillIds = [skill.Id],
                CreatedUtc = startedUtc,
            };
            await sessions.SaveAsync(child).ConfigureAwait(false);
            active.Run.SessionId = child.Id;
            await runStore.SaveAsync(active.Run).ConfigureAwait(false);

            var tools = AgentTooling.CreateTools(
                new CanvasTools(canvasStore, canvas),
                new WorkspaceTools(active.Files),
                new MemoryTools(active.Files),
                delegateTools: null,
                allowedTools);
            var instructions = SkillInstructionsBuilder.BuildInstructions([skill]);
            var runtime = new AgentRuntime(_chatClient, sessions);
            var output = new StringBuilder();
            try
            {
                await foreach (var chunk in runtime.SendAsync(
                    child, effectiveTask, tools, instructions, _shutdown.Token).ConfigureAwait(false))
                {
                    output.Append(chunk);
                    active.Run.Output = output.ToString();
                }

                active.Run.Status = AutomationRunStatus.Done;
                active.Run.CompletedUtc = _utcNow();
            }
            finally
            {
                active.Run.Output = output.ToString();
                await canvasStore.SaveAsync(canvas).ConfigureAwait(false);
                CanvasChanged?.Invoke(active.ProjectName);
            }

            await runStore.SaveAsync(active.Run).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            await MarkSkippedAsync(active, "Automation was canceled by application shutdown.")
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            active.Run.Status = AutomationRunStatus.Error;
            active.Run.Error = error.Message;
            active.Run.CompletedUtc = _utcNow();
            await runStore.SaveAsync(active.Run).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLock(active);
            RemoveActive(active);
            active.Completion.TrySetResult();
        }
    }

    private static void ApplyStartedSchedule(AutomationDefinition definition, DateTime startedUtc)
    {
        definition.LastRunUtc = startedUtc;
        definition.UpdatedUtc = startedUtc;
        switch (definition.ScheduleType)
        {
            case AutomationScheduleType.Once:
                definition.Enabled = false;
                definition.NextRunUtc = null;
                break;
            case AutomationScheduleType.Interval when definition.IntervalSeconds is >= 60:
                definition.NextRunUtc = startedUtc.AddSeconds(definition.IntervalSeconds.Value);
                break;
            default:
                throw new InvalidDataException("Automation interval must be at least 60 seconds.");
        }
    }

    private async Task MarkSkippedAsync(ActiveRun active, string reason)
    {
        active.Run.Status = AutomationRunStatus.Skipped;
        active.Run.Error = reason;
        active.Run.CompletedUtc = _utcNow();
        var automationStore = new AutomationStore(active.Files);
        try
        {
            var definition = await automationStore.LoadAsync(active.AutomationId).ConfigureAwait(false);
            await ApplySkippedScheduleAsync(automationStore, definition, active.Run.CompletedUtc.Value)
                .ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
        }

        await new AutomationRunStore(active.Files).SaveAsync(active.Run).ConfigureAwait(false);
    }

    private static async Task ApplySkippedScheduleAsync(
        AutomationStore store,
        AutomationDefinition definition,
        DateTime nowUtc)
    {
        definition.UpdatedUtc = nowUtc;
        switch (definition.ScheduleType)
        {
            case AutomationScheduleType.Once:
                definition.Enabled = false;
                definition.NextRunUtc = null;
                break;
            case AutomationScheduleType.Interval when definition.IntervalSeconds is >= 60:
                definition.NextRunUtc = nowUtc.AddSeconds(definition.IntervalSeconds.Value);
                break;
            default:
                definition.Enabled = false;
                definition.NextRunUtc = null;
                break;
        }

        await store.SaveAsync(definition).ConfigureAwait(false);
    }

    private void ReleaseLock(ActiveRun active)
    {
        if (!active.LockAcquired) return;
        active.LockAcquired = false;
        _agentRunLock.Release();
    }

    private void RemoveActive(ActiveRun active)
    {
        lock (_sync)
            _activeRuns.Remove(new AutomationKey(active.ProjectName, active.AutomationId));
    }

    private sealed record AutomationKey(string ProjectName, string AutomationId);

    private sealed class ActiveRun(string projectName, string automationId, WorkspaceFiles files, AutomationRun run)
    {
        public string ProjectName { get; } = projectName;
        public string AutomationId { get; } = automationId;
        public WorkspaceFiles Files { get; } = files;
        public AutomationRun Run { get; } = run;
        public bool LockAcquired { get; set; }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AgentRunLease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
