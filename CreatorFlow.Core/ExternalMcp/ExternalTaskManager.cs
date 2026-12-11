using System.Net;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Opaque runner payload plus redacted audit metadata supplied by the authenticated tool layer.</summary>
/// <param name="Value">Runner-specific payload; it is never persisted by the task manager.</param>
/// <param name="ClientIdHash">Lowercase SHA-256 token hash used only for audit.</param>
/// <param name="ClientIp">Connected client IP used only for audit.</param>
public sealed record ExternalTaskPayload(object? Value, string ClientIdHash = "", string ClientIp = "");

/// <summary>Successful runner outcome and optional links to concrete runtime records.</summary>
public sealed class ExternalTaskResult
{
    /// <summary>Output retained for audit, capped when saved.</summary>
    public string Output { get; set; } = "";

    /// <summary>Final successful progress; defaults to one.</summary>
    public double Progress { get; set; } = 1;

    /// <summary>Optional linked agent session identifier.</summary>
    public string? SessionId { get; set; }

    /// <summary>Optional linked delegation identifier.</summary>
    public string? DelegationId { get; set; }

    /// <summary>Optional linked media task identifier.</summary>
    public string? MediaTaskId { get; set; }

    /// <summary>Optional workspace-relative export path.</summary>
    public string? ExportPath { get; set; }
}

/// <summary>Bounded services available to an owned external task runner.</summary>
public sealed class ExternalTaskExecutionContext
{
    private readonly ExternalTaskManager _manager;
    private readonly ExternalTaskExecutionState _state;

    internal ExternalTaskExecutionContext(ExternalTaskManager manager, ExternalTaskExecutionState state)
    {
        _manager = manager;
        _state = state;
    }

    /// <summary>Guarded files for the task's project.</summary>
    public IWorkspaceFiles Files => _state.Files;

    /// <summary>Acquires the shared mutation lease for a short project-state mutation.</summary>
    public Task<IDisposable> AcquireMutationLeaseAsync(CancellationToken ct = default) =>
        _manager.AcquireMutationLeaseAsync(_state, ct);

    /// <summary>Persists cumulative progress and optional output while the task is running.</summary>
    public Task ReportProgressAsync(double progress, string? output = null, CancellationToken ct = default) =>
        _manager.ReportProgressAsync(_state, progress, output, ct);
}

/// <summary>Executes one owned task with cooperative cancellation and lifecycle hooks.</summary>
public delegate Task<ExternalTaskResult> ExternalTaskRunner(
    ExternalTask task,
    object? payload,
    ExternalTaskExecutionContext context,
    CancellationToken cancellationToken);

/// <summary>Signals the public 409/task_active conflict for a second active task in one project.</summary>
public sealed class ExternalTaskActiveException : InvalidOperationException
{
    /// <summary>Creates the conflict with stable transport-independent mapping metadata.</summary>
    public ExternalTaskActiveException(string projectName)
        : base($"An external task is already active for project '{projectName}'.")
    {
    }

    /// <summary>HTTP-compatible conflict status.</summary>
    public int StatusCode => 409;

    /// <summary>Stable public error reason.</summary>
    public string Reason => "task_active";
}

/// <summary>Owns persisted scheduling, cancellation, and startup reconciliation for external tasks.</summary>
public sealed class ExternalTaskManager : IAsyncDisposable
{
    private readonly ProjectStore _projects;
    private readonly AutomationManager _automationManager;
    private readonly ExternalTaskRunner _runner;
    private readonly Func<DateTime> _utcNow;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, ExternalTaskExecutionState> _owned = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExternalTaskExecutionState> _activeByProject;
    private readonly Task _startup;
    private bool _disposed;
    private Task? _disposeTask;

    /// <summary>Binds task execution to project storage and the application's shared agent-run lease.</summary>
    public ExternalTaskManager(
        ProjectStore projects,
        AutomationManager automationManager,
        ExternalTaskRunner runner)
        : this(projects, automationManager, runner, static () => DateTime.UtcNow)
    {
    }

    internal ExternalTaskManager(
        ProjectStore projects,
        AutomationManager automationManager,
        ExternalTaskRunner runner,
        Func<DateTime> utcNow)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(automationManager);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(utcNow);
        _projects = projects;
        _automationManager = automationManager;
        _runner = runner;
        _utcNow = utcNow;
        _activeByProject = new Dictionary<string, ExternalTaskExecutionState>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _startup = ReconcileStartupAsync();
    }

    /// <summary>Persists and schedules one task after startup reconciliation.</summary>
    /// <exception cref="ExternalTaskActiveException">The project already has a queued or running owned task.</exception>
    public async Task<ExternalTask> StartAsync(
        ExternalTaskType type,
        string projectName,
        object? payload,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        await _startup.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var files = _projects.OpenProject(projectName);
        var metadata = payload as ExternalTaskPayload;
        var record = new ExternalTask
        {
            ProjectName = projectName.Trim(),
            Type = type,
            Status = ExternalTaskStatus.Queued,
            CreatedUtc = _utcNow(),
            ClientIdHash = NormalizeClientHash(metadata?.ClientIdHash),
            ClientIp = NormalizeClientIp(metadata?.ClientIp),
        };
        var state = new ExternalTaskExecutionState
        {
            Record = record,
            Payload = metadata is not null ? metadata.Value : payload,
            Files = files,
            Store = new ExternalTaskStore(files),
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token),
        };

        lock (_sync)
        {
            if (_disposed)
            {
                state.Cancellation.Dispose();
                throw new ObjectDisposedException(nameof(ExternalTaskManager));
            }

            if (_activeByProject.ContainsKey(record.ProjectName))
            {
                state.Cancellation.Dispose();
                throw new ExternalTaskActiveException(record.ProjectName);
            }

            _owned.Add(record.Id, state);
            _activeByProject.Add(record.ProjectName, state);
        }

        try
        {
            await state.Store.SaveAsync(record, ct).ConfigureAwait(false);
        }
        catch
        {
            await TryCancelFailedStartAsync(state).ConfigureAwait(false);
            lock (_sync)
            {
                _owned.Remove(record.Id);
                _activeByProject.Remove(record.ProjectName);
            }

            state.Cancellation.Dispose();
            state.Completion.TrySetResult();
            throw;
        }

        var snapshot = record.Copy();
        Launch(state);
        return snapshot;
    }

    /// <summary>Reads one task without acquiring the shared execution lease.</summary>
    public async Task<ExternalTask> GetAsync(
        string projectName,
        string id,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        await _startup.WaitAsync(ct).ConfigureAwait(false);
        return await new ExternalTaskStore(_projects.OpenProject(projectName)).LoadAsync(id, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Requests and awaits cancellation of a task owned by this manager.</summary>
    /// <exception cref="KeyNotFoundException">The task is not registered to this manager and project.</exception>
    public async Task<ExternalTask> CancelAsync(
        string projectName,
        string id,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await _startup.WaitAsync(ct).ConfigureAwait(false);
        ExternalTaskExecutionState state;
        lock (_sync)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!_owned.TryGetValue(id, out state!) ||
                !string.Equals(state.Record.ProjectName, projectName.Trim(), comparison))
            {
                throw new KeyNotFoundException("The external task is not owned by this manager.");
            }
        }

        await state.StateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (IsTerminal(state.Record.Status)) return state.Record.Copy();
            var previousRequest = state.Record.CancellationRequested;
            var previousReason = state.CancellationReason;
            try
            {
                state.Record.CancellationRequested = true;
                state.CancellationReason = "canceled";
                await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
                state.Cancellation.Cancel();
            }
            catch
            {
                state.Record.CancellationRequested = previousRequest;
                state.CancellationReason = previousReason;
                throw;
            }
        }
        finally
        {
            state.StateLock.Release();
        }

        await state.Completion.Task.ConfigureAwait(false);
        return await state.Store.LoadAsync(id, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Cancels owned work and waits for terminal persistence and lease cleanup.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                _disposeTask = DisposeCoreAsync();
            }

            return new ValueTask(_disposeTask);
        }
    }

    internal async Task<IDisposable> AcquireMutationLeaseAsync(
        ExternalTaskExecutionState state,
        CancellationToken ct)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, state.Cancellation.Token);
        try
        {
            var lease = await _automationManager.AcquireAgentRunLockAsync(linked.Token).ConfigureAwait(false);
            return new LinkedExternalTaskLease(lease, linked);
        }
        catch
        {
            linked.Dispose();
            throw;
        }
    }

    internal async Task ReportProgressAsync(
        ExternalTaskExecutionState state,
        double progress,
        string? output,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, state.Cancellation.Token);
        await state.StateLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            if (state.Record.Status != ExternalTaskStatus.Running) return;
            state.Record.Progress = progress;
            if (output is not null) state.Record.Output = output;
            await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            state.StateLock.Release();
        }
    }

    private async Task ReconcileStartupAsync()
    {
        var completedUtc = _utcNow();
        foreach (var project in _projects.ListProjects())
        {
            var store = new ExternalTaskStore(_projects.OpenProject(project.Name));
            var tasks = await store.ListAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var task in tasks)
            {
                if (!IsTerminal(task.Status))
                {
                    task.Status = ExternalTaskStatus.Canceled;
                    task.CompletedUtc = completedUtc;
                    task.CancellationRequested = true;
                    task.FailureReason = "host_restart";
                    await store.SaveAsync(task, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task DisposeCoreAsync()
    {
        ExternalTaskExecutionState[] active;
        lock (_sync)
        {
            active = _activeByProject.Values.ToArray();
            foreach (var state in active) state.CancellationReason = "manager_disposed";
        }

        _shutdown.Cancel();
        try
        {
            await _startup.ConfigureAwait(false);
        }
        catch
        {
            // Startup failures remain visible to Start/Get; disposal still observes them and cleans owned work.
        }

        while (true)
        {
            Task[] completions;
            lock (_sync)
                completions = _activeByProject.Values.Select(state => state.Completion.Task).ToArray();
            if (completions.Length == 0) break;
            await Task.WhenAll(completions).ConfigureAwait(false);
        }

        lock (_sync)
        {
            foreach (var state in _owned.Values) state.Cancellation.Dispose();
            _owned.Clear();
        }

        _shutdown.Dispose();
    }

    private void Launch(ExternalTaskExecutionState state)
    {
        var execution = ExecuteActiveAsync(state);
        _ = execution.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ExecuteActiveAsync(ExternalTaskExecutionState state)
    {
        IDisposable? lease = null;
        try
        {
            lease = await _automationManager.AcquireAgentRunLockAsync(state.Cancellation.Token)
                .ConfigureAwait(false);
            state.Cancellation.Token.ThrowIfCancellationRequested();
            await state.StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                state.Cancellation.Token.ThrowIfCancellationRequested();
                state.Record.Status = ExternalTaskStatus.Running;
                state.Record.StartedUtc = _utcNow();
                await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                state.StateLock.Release();
            }

            if (state.Record.Type is ExternalTaskType.Media or ExternalTaskType.TimelineExport)
            {
                lease.Dispose();
                lease = null;
            }

            state.Cancellation.Token.ThrowIfCancellationRequested();
            var context = new ExternalTaskExecutionContext(this, state);
            var result = await _runner(
                state.Record.Copy(), state.Payload, context, state.Cancellation.Token).ConfigureAwait(false);
            state.Cancellation.Token.ThrowIfCancellationRequested();
            await CompleteDoneAsync(state, result).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Cancellation.IsCancellationRequested)
        {
            await CompleteCanceledAsync(state).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await CompleteErrorAsync(state).ConfigureAwait(false);
        }
        finally
        {
            lease?.Dispose();
            lock (_sync)
            {
                if (_activeByProject.TryGetValue(state.Record.ProjectName, out var current) &&
                    ReferenceEquals(current, state))
                {
                    _activeByProject.Remove(state.Record.ProjectName);
                }
            }

            state.Completion.TrySetResult();
        }
    }

    private async Task CompleteDoneAsync(ExternalTaskExecutionState state, ExternalTaskResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        await state.StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            state.Cancellation.Token.ThrowIfCancellationRequested();
            state.Record.Status = ExternalTaskStatus.Done;
            state.Record.CompletedUtc = _utcNow();
            state.Record.Progress = result.Progress;
            state.Record.Output = result.Output ?? "";
            state.Record.Error = null;
            state.Record.FailureReason = null;
            state.Record.SessionId = result.SessionId;
            state.Record.DelegationId = result.DelegationId;
            state.Record.MediaTaskId = result.MediaTaskId;
            state.Record.ExportPath = result.ExportPath;
            await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            state.StateLock.Release();
        }
    }

    private async Task CompleteCanceledAsync(ExternalTaskExecutionState state)
    {
        await state.StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (IsTerminal(state.Record.Status)) return;
            state.Record.Status = ExternalTaskStatus.Canceled;
            state.Record.CompletedUtc = _utcNow();
            state.Record.CancellationRequested = true;
            state.Record.FailureReason = state.CancellationReason;
            state.Record.Error = null;
            await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            state.StateLock.Release();
        }
    }

    private async Task CompleteErrorAsync(ExternalTaskExecutionState state)
    {
        await state.StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (IsTerminal(state.Record.Status)) return;
            state.Record.Status = ExternalTaskStatus.Error;
            state.Record.CompletedUtc = _utcNow();
            state.Record.FailureReason = "runner_error";
            state.Record.Error = "External task failed.";
            await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            state.StateLock.Release();
        }
    }

    private async Task TryCancelFailedStartAsync(ExternalTaskExecutionState state)
    {
        try
        {
            state.Record.Status = ExternalTaskStatus.Canceled;
            state.Record.CompletedUtc = _utcNow();
            state.Record.CancellationRequested = true;
            state.Record.FailureReason = "start_failed";
            await state.Store.SaveAsync(state.Record, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the original start failure; no background task is launched for this state.
        }
    }

    private static string NormalizeClientHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant() : "";

    private static string NormalizeClientIp(string? value) =>
        IPAddress.TryParse(value, out var address) ? address.ToString() : "";

    private static bool IsTerminal(ExternalTaskStatus status) =>
        status is ExternalTaskStatus.Done or ExternalTaskStatus.Error or ExternalTaskStatus.Canceled;
}

internal sealed class ExternalTaskExecutionState
{
    public required ExternalTask Record { get; init; }
    public required object? Payload { get; init; }
    public required WorkspaceFiles Files { get; init; }
    public required ExternalTaskStore Store { get; init; }
    public required CancellationTokenSource Cancellation { get; init; }
    public SemaphoreSlim StateLock { get; } = new(1, 1);
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile string CancellationReason = "canceled";
}

internal sealed class LinkedExternalTaskLease(IDisposable lease, CancellationTokenSource cancellation) : IDisposable
{
    private IDisposable? _lease = lease;
    private CancellationTokenSource? _cancellation = cancellation;

    public void Dispose()
    {
        Interlocked.Exchange(ref _lease, null)?.Dispose();
        Interlocked.Exchange(ref _cancellation, null)?.Dispose();
    }
}
