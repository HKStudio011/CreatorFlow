using System.Net;
using System.Runtime.ExceptionServices;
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
    private readonly List<Func<CancellationToken, Task>> _cancellationFinalizers = [];
    private bool _cancellationFinalizersInvoked;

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

    /// <summary>Acquires the same shared lease for bounded compensation after task cancellation.</summary>
    public Task<IDisposable> AcquireCleanupMutationLeaseAsync(CancellationToken ct = default) =>
        _manager.AcquireCleanupMutationLeaseAsync(_state, ct);

    /// <summary>Persists cumulative progress and optional output while the task is running.</summary>
    public Task ReportProgressAsync(double progress, string? output = null, CancellationToken ct = default) =>
        _manager.ReportProgressAsync(_state, progress, output, ct);

    /// <summary>Registers cleanup that the manager awaits at most once when cancellation wins before durable completion.</summary>
    public void RegisterCancellationFinalizer(Func<CancellationToken, Task> finalizer)
    {
        ArgumentNullException.ThrowIfNull(finalizer);
        _cancellationFinalizers.Add(finalizer);
    }

    internal async Task RunCancellationFinalizersAsync()
    {
        if (_cancellationFinalizersInvoked) return;
        _cancellationFinalizersInvoked = true;
        try
        {
            for (var index = _cancellationFinalizers.Count - 1; index >= 0; index--)
                await _cancellationFinalizers[index](CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _cancellationFinalizers.Clear();
        }
    }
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

/// <summary>Signals that a lifecycle transition could not be committed to durable task storage.</summary>
public sealed class ExternalTaskPersistenceException : InvalidOperationException
{
    /// <summary>Creates a sanitized persistence failure without retaining raw storage exception content.</summary>
    public ExternalTaskPersistenceException()
        : base("External task state could not be persisted.")
    {
    }
}

/// <summary>Signals a sanitized lifecycle cleanup failure after owned execution cleanup has been awaited.</summary>
public sealed class ExternalTaskCleanupException : InvalidOperationException
{
    /// <summary>Creates a stable failure without retaining raw callback or startup exception content.</summary>
    public ExternalTaskCleanupException()
        : base("External task cleanup could not be completed.")
    {
    }
}

/// <summary>Owns persisted scheduling, cancellation, and startup reconciliation for external tasks.</summary>
public sealed class ExternalTaskManager : IAsyncDisposable
{
    private static readonly object RegistrySync = new();
    private static readonly Dictionary<string, ExternalTaskManager> LiveManagers = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly ProjectStore _projects;
    private readonly AutomationManager _automationManager;
    private readonly ExternalTaskRunner _runner;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<WorkspaceFiles, IExternalTaskStore> _storeFactory;
    private readonly string _workspaceKey;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, ExternalTaskExecutionState> _owned = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _terminalOwnership = new(StringComparer.Ordinal);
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
        Func<DateTime> utcNow,
        Func<WorkspaceFiles, IExternalTaskStore>? storeFactory = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(automationManager);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(utcNow);
        _projects = projects;
        _automationManager = automationManager;
        _runner = runner;
        _utcNow = utcNow;
        _storeFactory = storeFactory ?? (files => new ExternalTaskStore(files));
        _activeByProject = new Dictionary<string, ExternalTaskExecutionState>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _workspaceKey = Path.TrimEndingDirectorySeparator(_projects.RootDirectory);
        lock (RegistrySync)
        {
            LiveManagers.TryGetValue(_workspaceKey, out var previous);
            _startup = ReplacePreviousAndReconcileAsync(previous);
            LiveManagers[_workspaceKey] = this;
        }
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
            Store = CreateStore(files),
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
        return await CreateStore(_projects.OpenProject(projectName)).LoadAsync(id, ct)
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
        ExternalTaskExecutionState? state = null;
        string? terminalProjectName = null;
        lock (_sync)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var requestedProjectName = projectName.Trim();
            if (_terminalOwnership.TryGetValue(id, out terminalProjectName))
            {
                if (!string.Equals(terminalProjectName, requestedProjectName, comparison))
                    throw new KeyNotFoundException("The external task is not owned by this manager.");
            }
            else if (!_owned.TryGetValue(id, out state) ||
                     !string.Equals(state.Record.ProjectName, requestedProjectName, comparison))
            {
                throw new KeyNotFoundException("The external task is not owned by this manager.");
            }
        }

        if (state is null)
            return await CreateStore(_projects.OpenProject(terminalProjectName!)).LoadAsync(id, ct)
                .ConfigureAwait(false);

        await state.StateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (IsTerminal(state.Record.Status)) return state.Record.Copy();
            var requested = state.Record.Copy();
            requested.CancellationRequested = true;
            await SaveTransitionAsync(state, requested).ConfigureAwait(false);
            state.CancellationReason = "canceled";
            try
            {
                state.Cancellation.Cancel();
            }
            catch (Exception error)
            {
                _ = error; // The durable request stands; contain callbacks and always await owned terminal cleanup.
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

    internal Task<IDisposable> AcquireCleanupMutationLeaseAsync(
        ExternalTaskExecutionState state,
        CancellationToken ct) =>
        _automationManager.AcquireAgentRunLockAsync(ct);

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
            var updated = state.Record.Copy();
            updated.Progress = progress;
            if (output is not null) updated.Output = output;
            await SaveTransitionAsync(state, updated).ConfigureAwait(false);
        }
        finally
        {
            state.StateLock.Release();
        }
    }

    private IExternalTaskStore CreateStore(WorkspaceFiles files) => _storeFactory(files);

    private async Task ReplacePreviousAndReconcileAsync(ExternalTaskManager? previous)
    {
        // Publish the replacement before coordination starts, without running user cleanup on a caller.
        await Task.Yield();
        if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
        await ReconcileStartupAsync().ConfigureAwait(false);
    }

    private async Task ReconcileStartupAsync()
    {
        var completedUtc = _utcNow();
        foreach (var project in _projects.ListProjects())
        {
            var store = CreateStore(_projects.OpenProject(project.Name));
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
        lock (_sync)
        {
            foreach (var state in _activeByProject.Values) state.CancellationReason = "manager_disposed";
        }

        Exception? failure = null;
        try
        {
            _shutdown.Cancel();
        }
        catch (Exception error)
        {
            failure = SanitizeCleanupFailure(error);
        }

        try
        {
            await _startup.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Previous-disposal/startup failure takes precedence and must survive an intermediate replacement.
            failure = SanitizeCleanupFailure(error);
        }

        Task[] completions;
        lock (_sync)
            completions = _owned.Values.Select(state => state.Completion.Task).ToArray();
        try
        {
            await Task.WhenAll(completions).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure ??= SanitizeCleanupFailure(error);
        }

        lock (_sync)
        {
            foreach (var state in _owned.Values) state.Cancellation.Dispose();
            _owned.Clear();
            _terminalOwnership.Clear();
        }

        _shutdown.Dispose();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        lock (RegistrySync)
        {
            if (LiveManagers.TryGetValue(_workspaceKey, out var current) && ReferenceEquals(current, this))
                LiveManagers.Remove(_workspaceKey);
        }
    }

    private static Exception SanitizeCleanupFailure(Exception error) =>
        error is ExternalTaskPersistenceException or ExternalTaskCleanupException
            ? error
            : new ExternalTaskCleanupException();

    private void Launch(ExternalTaskExecutionState state)
    {
        // A synchronous runner must never block the StartAsync caller before it receives the task id.
        var execution = Task.Run(() => ExecuteActiveAsync(state));
        _ = execution.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ExecuteActiveAsync(ExternalTaskExecutionState state)
    {
        try
        {
            await ExecuteActiveCoreAsync(state).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The lease is already released. Keep admission closed because disk may still be nonterminal.
            state.Completion.TrySetException(error);
            return;
        }

        lock (_sync)
        {
            _owned.Remove(state.Record.Id);
            _terminalOwnership[state.Record.Id] = state.Record.ProjectName;
            if (_activeByProject.TryGetValue(state.Record.ProjectName, out var current) &&
                ReferenceEquals(current, state))
            {
                _activeByProject.Remove(state.Record.ProjectName);
            }

            state.Cancellation.Dispose();
            state.Completion.TrySetResult();
        }
    }

    private async Task ExecuteActiveCoreAsync(ExternalTaskExecutionState state)
    {
        IDisposable? lease = null;
        ExternalTaskExecutionContext? context = null;
        try
        {
            lease = await _automationManager.AcquireAgentRunLockAsync(state.Cancellation.Token)
                .ConfigureAwait(false);
            state.Cancellation.Token.ThrowIfCancellationRequested();
            await state.StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                state.Cancellation.Token.ThrowIfCancellationRequested();
                var running = state.Record.Copy();
                running.Status = ExternalTaskStatus.Running;
                running.StartedUtc = _utcNow();
                await SaveTransitionAsync(state, running).ConfigureAwait(false);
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
            context = new ExternalTaskExecutionContext(this, state);
            var result = await _runner(
                state.Record.Copy(), state.Payload, context, state.Cancellation.Token).ConfigureAwait(false);
            state.Cancellation.Token.ThrowIfCancellationRequested();
            await CompleteDoneAsync(state, result).ConfigureAwait(false);
        }
        catch (ExternalTaskPersistenceException)
        {
            // Done may be durable even when the store reports a failure; never compensate uncertain terminal state.
            throw;
        }
        catch (Exception error) when (state.Cancellation.IsCancellationRequested)
        {
            _ = error; // Owned cancellation wins over runner failures, but not over finalization/persistence failures.
            if (context is not null)
            {
                try
                {
                    await context.RunCancellationFinalizersAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    throw SanitizeCleanupFailure(cleanupError);
                }
            }
            await CompleteCanceledAsync(state).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await CompleteErrorAsync(state).ConfigureAwait(false);
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async Task CompleteDoneAsync(ExternalTaskExecutionState state, ExternalTaskResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        await state.StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            state.Cancellation.Token.ThrowIfCancellationRequested();
            var done = state.Record.Copy();
            done.Status = ExternalTaskStatus.Done;
            done.CompletedUtc = _utcNow();
            done.Progress = result.Progress;
            done.Output = result.Output ?? "";
            done.Error = null;
            done.FailureReason = null;
            done.SessionId = result.SessionId;
            done.DelegationId = result.DelegationId;
            done.MediaTaskId = result.MediaTaskId;
            done.ExportPath = result.ExportPath;
            await SaveTransitionAsync(state, done).ConfigureAwait(false);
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
            var canceled = state.Record.Copy();
            canceled.Status = ExternalTaskStatus.Canceled;
            canceled.CompletedUtc = _utcNow();
            canceled.CancellationRequested = true;
            canceled.FailureReason = state.CancellationReason;
            canceled.Error = null;
            await SaveTransitionAsync(state, canceled).ConfigureAwait(false);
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
            var error = state.Record.Copy();
            error.Status = ExternalTaskStatus.Error;
            error.CompletedUtc = _utcNow();
            error.FailureReason = "runner_error";
            error.Error = "External task failed.";
            await SaveTransitionAsync(state, error).ConfigureAwait(false);
        }
        finally
        {
            state.StateLock.Release();
        }
    }

    private static async Task SaveTransitionAsync(ExternalTaskExecutionState state, ExternalTask updated)
    {
        try
        {
            await state.Store.SaveAsync(updated, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            throw new ExternalTaskPersistenceException();
        }

        state.Record = updated;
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
    public required ExternalTask Record { get; set; }
    public required object? Payload { get; init; }
    public required WorkspaceFiles Files { get; init; }
    public required IExternalTaskStore Store { get; init; }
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
