using System.Runtime.CompilerServices;
using CreatorFlow.Core.FileHandlers;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Core.Plugins;

/// <summary>Loads, publishes, updates, and unloads full-trust plugin packages.</summary>
public sealed class PluginCatalog
{
    private static readonly HashSet<string> ReservedExtensions = FindReservedExtensions();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<string, PluginRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly TimeSpan _unloadObservationTimeout;
    private volatile PluginSnapshot _current = PluginSnapshot.Empty;

    /// <summary>Initializes an empty catalog with a ten-second unload observation period.</summary>
    public PluginCatalog()
        : this(TimeSpan.FromSeconds(10))
    {
    }

    internal PluginCatalog(TimeSpan unloadObservationTimeout)
    {
        if (unloadObservationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(unloadObservationTimeout));
        _unloadObservationTimeout = unloadObservationTimeout;
    }

    /// <summary>Raised after a new immutable snapshot has been published.</summary>
    public event Action? Changed;

    /// <summary>Gets the most recently published immutable catalog snapshot.</summary>
    public PluginSnapshot Current => _current;

    /// <summary>Loads a package or replaces the currently loaded plugin with the same identifier.</summary>
    /// <param name="packageDirectory">The local plugin package directory.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The loaded plugin descriptor.</returns>
    /// <exception cref="InvalidDataException">
    /// The package, contributions, or extension conflicts are invalid. The exception message is a stable error code.
    /// </exception>
    public async Task<PluginDescriptor> LoadAsync(
        string packageDirectory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manifest = await PluginManifestLoader.ReadAsync(packageDirectory, ct).ConfigureAwait(false);
            PluginRuntime? previous;
            lock (_sync)
                _runtimes.TryGetValue(manifest.Id, out previous);

            if (previous is not null && previous.Status != PluginStatus.Unloaded)
            {
                var status = await UnloadRuntimeAsync(previous, ct).ConfigureAwait(false);
                if (status != PluginStatus.Unloaded)
                    throw new InvalidOperationException("plugin_unavailable");
            }

            lock (_sync)
            {
                if (previous is not null
                    && _runtimes.TryGetValue(manifest.Id, out var current)
                    && ReferenceEquals(previous, current))
                {
                    _runtimes.Remove(manifest.Id);
                }

                _descriptors[manifest.Id] = new PluginDescriptor(
                    manifest.Id, manifest.Version, PluginStatus.Loading, Error: null);
            }

            PluginRuntime? candidate = null;
            WeakReference? failedContextReference = null;
            try
            {
                candidate = LoadRuntime(manifest, packageDirectory, ct, out failedContextReference);
                PluginDescriptor loaded;
                lock (_sync)
                {
                    ValidateConflictsLocked(candidate);
                    _runtimes[manifest.Id] = candidate;
                    loaded = new PluginDescriptor(
                        manifest.Id, manifest.Version, PluginStatus.Loaded, Error: null);
                    _descriptors[manifest.Id] = loaded;
                    PublishLocked();
                }

                RaiseChanged();
                return loaded;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (candidate is not null)
                    failedContextReference = await candidate.AbortAsync().ConfigureAwait(false);

                var errorCode = error is InvalidDataException
                    && error.Message is "plugin_contribution_invalid" or "plugin_conflict" or "plugin_load_failed"
                        ? error.Message
                        : "plugin_load_failed";
                lock (_sync)
                {
                    _descriptors[manifest.Id] = new PluginDescriptor(
                        manifest.Id, manifest.Version, PluginStatus.Faulted, errorCode)
                    {
                        LoadContextReference = failedContextReference,
                    };
                    PublishLocked();
                }

                RaiseChanged();
                if (error is OperationCanceledException) throw;
                throw new InvalidDataException(errorCode);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Blocks new operations, cancels active leases, and observes collectible unload.</summary>
    /// <param name="pluginId">The canonical plugin identifier.</param>
    /// <param name="ct">The caller's cancellation token; lifecycle cleanup continues in the background.</param>
    /// <returns><see cref="PluginStatus.Unloaded"/> or <see cref="PluginStatus.UnloadPending"/>.</returns>
    public async Task<PluginStatus> UnloadAsync(string pluginId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PluginRuntime? runtime;
            lock (_sync)
                _runtimes.TryGetValue(pluginId, out runtime);
            if (runtime is not null)
                return await UnloadRuntimeAsync(runtime, ct).ConfigureAwait(false);

            PluginDescriptor? faultedDescriptor = null;
            var changed = false;
            lock (_sync)
            {
                _descriptors.TryGetValue(pluginId, out var descriptor);
                if (descriptor?.Status is PluginStatus.Faulted or PluginStatus.UnloadPending)
                {
                    if (descriptor.LoadContextReference is null)
                        return PluginStatus.UnloadPending;
                    faultedDescriptor = descriptor;
                }
                else if (descriptor is not null && descriptor.Status != PluginStatus.Unloaded)
                {
                    _descriptors[pluginId] = descriptor with
                    {
                        Status = PluginStatus.Unloaded,
                        Error = null,
                    };
                    PublishLocked();
                    changed = true;
                }
            }

            if (faultedDescriptor is not null)
            {
                var observation = CompleteFaultedUnloadAsync(faultedDescriptor);
                try
                {
                    return await observation.WaitAsync(_unloadObservationTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    SetFaultedStatus(faultedDescriptor, PluginStatus.UnloadPending);
                    return PluginStatus.UnloadPending;
                }
            }

            if (changed) RaiseChanged();
            return PluginStatus.Unloaded;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal PluginOperationLease AcquireHandler(IFileHandler handler, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_sync)
        {
            foreach (var runtime in _runtimes.Values)
            {
                if (runtime.ContainsHandler(handler))
                    return runtime.Acquire(handler, tool: null, toolDescriptor: null, ct);
            }
        }

        throw new InvalidOperationException("plugin_unavailable");
    }

    internal PluginOperationLease AcquireTool(string exposedName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedName);
        lock (_sync)
        {
            foreach (var runtime in _runtimes.Values)
            {
                if (runtime.TryGetTool(exposedName, out var tool, out var descriptor))
                    return runtime.Acquire(handler: null, tool, descriptor, ct);
            }
        }

        throw new InvalidOperationException("plugin_unavailable");
    }

    private async Task<PluginStatus> UnloadRuntimeAsync(PluginRuntime runtime, CancellationToken ct)
    {
        var draining = false;
        lock (_sync)
        {
            if (runtime.Status == PluginStatus.Unloaded)
                return PluginStatus.Unloaded;
            if (runtime.MarkDraining())
            {
                _descriptors[runtime.Id] = new PluginDescriptor(
                    runtime.Id, runtime.Version, PluginStatus.Draining, Error: null);
                PublishLocked();
                draining = true;
            }
        }

        if (draining)
        {
            RaiseChanged();
            runtime.CancelOperations();
        }

        if (runtime.UnloadTask is null
            || (runtime.UnloadTask.IsCompleted
                && runtime.UnloadTask.Result == PluginStatus.UnloadPending
                && runtime.ActiveCount == 0))
        {
            runtime.UnloadTask = CompleteUnloadAsync(runtime);
        }

        try
        {
            return await runtime.UnloadTask.WaitAsync(_unloadObservationTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            SetRuntimeStatus(runtime, PluginStatus.UnloadPending);
            return PluginStatus.UnloadPending;
        }
    }

    private async Task<PluginStatus> CompleteUnloadAsync(PluginRuntime runtime)
    {
        try
        {
            await runtime.Drained.ConfigureAwait(false);
            var contextReference = await runtime.DisposeAndUnloadAsync().ConfigureAwait(false);
            var status = await ObserveContextAsync(contextReference).ConfigureAwait(false);
            SetRuntimeStatus(runtime, status);
            return status;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetRuntimeStatus(runtime, PluginStatus.UnloadPending);
            return PluginStatus.UnloadPending;
        }
    }

    private async Task<PluginStatus> CompleteFaultedUnloadAsync(PluginDescriptor descriptor)
    {
        try
        {
            var status = await ObserveContextAsync(descriptor.LoadContextReference!).ConfigureAwait(false);
            SetFaultedStatus(descriptor, status);
            return status;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetFaultedStatus(descriptor, PluginStatus.UnloadPending);
            return PluginStatus.UnloadPending;
        }
    }

    private async Task<PluginStatus> ObserveContextAsync(WeakReference contextReference)
    {
        using var timeout = new CancellationTokenSource(_unloadObservationTimeout);
        while (contextReference.IsAlive)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            if (!contextReference.IsAlive) break;
            try
            {
                await Task.Delay(10, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return PluginStatus.UnloadPending;
            }
        }

        return PluginStatus.Unloaded;
    }

    private void SetFaultedStatus(PluginDescriptor descriptor, PluginStatus status)
    {
        var changed = false;
        lock (_sync)
        {
            if (!_descriptors.TryGetValue(descriptor.Id, out var current)
                || current.Status == PluginStatus.Unloaded
                || !ReferenceEquals(current.LoadContextReference, descriptor.LoadContextReference))
            {
                return;
            }

            var error = status == PluginStatus.Unloaded ? null : current.Error;
            if (current.Status == status && current.Error == error) return;
            _descriptors[descriptor.Id] = current with
            {
                Status = status,
                Error = error,
            };
            PublishLocked();
            changed = true;
        }

        if (changed) RaiseChanged();
    }

    private void SetRuntimeStatus(PluginRuntime runtime, PluginStatus status)
    {
        var changed = false;
        lock (_sync)
        {
            if (!_runtimes.TryGetValue(runtime.Id, out var current)
                || !ReferenceEquals(runtime, current)
                || runtime.Status == status
                || runtime.Status == PluginStatus.Unloaded)
            {
                return;
            }

            runtime.SetStatus(status);
            _descriptors[runtime.Id] = new PluginDescriptor(
                runtime.Id,
                runtime.Version,
                status,
                Error: null);
            PublishLocked();
            changed = true;
        }

        if (changed) RaiseChanged();
    }

    private static PluginRuntime LoadRuntime(
        PluginManifest manifest,
        string packageDirectory,
        CancellationToken ct,
        out WeakReference? failedContextReference)
    {
        failedContextReference = null;
        var entryPath = WorkspacePaths.ResolveWithinNoReparsePoints(
            packageDirectory,
            manifest.EntryAssembly);
        var context = new PluginLoadContext(
            $"{manifest.Id}-{Guid.NewGuid():N}",
            entryPath);
        try
        {
            ct.ThrowIfCancellationRequested();
            return InstantiateRuntime(manifest, context, entryPath);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failedContextReference = new WeakReference(context);
            context.Unload();
            if (error is OperationCanceledException) throw;
            if (error is InvalidDataException
                && error.Message is "plugin_contribution_invalid" or "plugin_load_failed")
            {
                throw;
            }

            throw new InvalidDataException("plugin_load_failed");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginRuntime InstantiateRuntime(
        PluginManifest manifest,
        PluginLoadContext context,
        string entryPath)
    {
        var assembly = context.LoadFromAssemblyPath(entryPath);
        var entryType = assembly.GetType(manifest.EntryType, throwOnError: false, ignoreCase: false);
        if (entryType is null
            || entryType.IsAbstract
            || !typeof(ICreatorFlowPlugin).IsAssignableFrom(entryType)
            || Activator.CreateInstance(entryType) is not ICreatorFlowPlugin plugin)
        {
            throw new InvalidDataException("plugin_load_failed");
        }

        var contributions = plugin.CreateContributions()
            ?? throw new InvalidDataException("plugin_contribution_invalid");
        var handlers = ValidateHandlers(manifest, contributions.FileHandlers);
        var tools = ValidateTools(manifest, contributions.Tools);
        var toolDescriptors = manifest.Tools.Select(definition => new PluginToolDescriptor(
            manifest.Id,
            definition.Id,
            definition.Description,
            definition.ReadOnly,
            definition.InputSchema)).ToArray();
        return new PluginRuntime(manifest, context, handlers, tools, toolDescriptors);
    }

    private static IReadOnlyList<IFileHandler> ValidateHandlers(
        PluginManifest manifest,
        IReadOnlyList<IFileHandler>? handlers)
    {
        if (handlers is null) throw new InvalidDataException("plugin_contribution_invalid");
        var byId = new Dictionary<string, IFileHandler>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (handler is null
                || string.IsNullOrWhiteSpace(handler.Id)
                || !manifest.FileHandlers.Contains(handler.Id, StringComparer.Ordinal)
                || !byId.TryAdd(handler.Id, handler)
                || handler.Extensions is null
                || handler.Extensions.Count == 0)
            {
                throw new InvalidDataException("plugin_contribution_invalid");
            }

            foreach (var extension in handler.Extensions)
            {
                if (string.IsNullOrWhiteSpace(extension)
                    || extension.Length < 2
                    || extension[0] != '.'
                    || extension.Contains('/')
                    || extension.Contains('\\'))
                {
                    throw new InvalidDataException("plugin_contribution_invalid");
                }
            }
        }

        if (byId.Count != manifest.FileHandlers.Count
            || manifest.FileHandlers.Any(id => !byId.ContainsKey(id)))
        {
            throw new InvalidDataException("plugin_contribution_invalid");
        }

        return manifest.FileHandlers.Select(id => byId[id]).ToArray();
    }

    private static IReadOnlyList<IPluginTool> ValidateTools(
        PluginManifest manifest,
        IReadOnlyList<IPluginTool>? tools)
    {
        if (tools is null) throw new InvalidDataException("plugin_contribution_invalid");
        var byId = new Dictionary<string, IPluginTool>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (tool is null
                || string.IsNullOrWhiteSpace(tool.Id)
                || !manifest.Tools.Select(definition => definition.Id).Contains(tool.Id, StringComparer.Ordinal)
                || !byId.TryAdd(tool.Id, tool))
            {
                throw new InvalidDataException("plugin_contribution_invalid");
            }
        }

        if (byId.Count != manifest.Tools.Count
            || manifest.Tools.Any(definition => !byId.ContainsKey(definition.Id)))
        {
            throw new InvalidDataException("plugin_contribution_invalid");
        }

        return manifest.Tools.Select(definition => byId[definition.Id]).ToArray();
    }

    private void ValidateConflictsLocked(PluginRuntime candidate)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toolNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var runtime in _runtimes.Values.Where(runtime => runtime.Status == PluginStatus.Loaded))
        {
            foreach (var extension in runtime.Handlers.SelectMany(handler => handler.Extensions))
                extensions.Add(extension);
            foreach (var descriptor in runtime.ToolDescriptors)
                toolNames.Add(descriptor.Name);
        }

        foreach (var extension in candidate.Handlers.SelectMany(handler => handler.Extensions))
        {
            if (ReservedExtensions.Contains(extension) || !extensions.Add(extension))
                throw new InvalidDataException("plugin_conflict");
        }

        foreach (var descriptor in candidate.ToolDescriptors)
        {
            if (!toolNames.Add(descriptor.Name))
                throw new InvalidDataException("plugin_conflict");
        }
    }

    private void PublishLocked()
    {
        var loaded = _runtimes.Values
            .Where(runtime => runtime.Status == PluginStatus.Loaded)
            .OrderBy(runtime => runtime.Id, StringComparer.Ordinal)
            .ToArray();
        _current = new PluginSnapshot(
            loaded.SelectMany(runtime => runtime.Handlers),
            loaded.SelectMany(runtime => runtime.NodeSchemas),
            loaded.SelectMany(runtime => runtime.ToolDescriptors),
            _descriptors.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    private void RaiseChanged()
    {
        var changed = Changed;
        if (changed is null) return;
        foreach (Action handler in changed.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A catalog observer must not fault lifecycle mutations or other observers.
            }
        }
    }

    private static HashSet<string> FindReservedExtensions()
    {
        IFileHandler[] builtIns =
        [
            new ImageFileHandler(),
            new VideoFileHandler(),
            new AudioFileHandler(),
            new MarkdownFileHandler(),
            new TextFileHandler(),
        ];
        return new HashSet<string>(
            builtIns.SelectMany(handler => handler.Extensions),
            StringComparer.OrdinalIgnoreCase);
    }

    private sealed class PluginRuntime
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _drainCancellation = new();
        private TaskCompletionSource _drained;
        private IReadOnlyList<IFileHandler>? _handlers;
        private IReadOnlyList<IPluginTool>? _tools;
        private PluginLoadContext? _loadContext;
        private WeakReference? _contextReference;
        private PluginStatus _status = PluginStatus.Loaded;
        private int _activeCount;

        internal PluginRuntime(
            PluginManifest manifest,
            PluginLoadContext loadContext,
            IReadOnlyList<IFileHandler> handlers,
            IReadOnlyList<IPluginTool> tools,
            IReadOnlyList<PluginToolDescriptor> toolDescriptors)
        {
            Manifest = manifest;
            _loadContext = loadContext;
            _handlers = handlers;
            _tools = tools;
            ToolDescriptors = toolDescriptors;
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _drained.SetResult();
        }

        internal PluginManifest Manifest { get; }

        internal string Id => Manifest.Id;

        internal string Version => Manifest.Version;

        internal IReadOnlyList<PluginToolDescriptor> ToolDescriptors { get; }

        internal IEnumerable<KeyValuePair<string, PluginNodeDefinition>> NodeSchemas =>
            Manifest.Nodes.Select(node => new KeyValuePair<string, PluginNodeDefinition>(
                $"{Id}:{node.Id}",
                node with
                {
                    Fields = node.Fields.Select(definition => definition with
                    {
                        Options = definition.Options.ToList().AsReadOnly(),
                    }).ToList().AsReadOnly(),
                }));

        internal IReadOnlyList<IFileHandler> Handlers =>
            _handlers ?? throw new InvalidOperationException("plugin_unavailable");

        internal PluginStatus Status
        {
            get
            {
                lock (_sync) return _status;
            }
        }

        internal int ActiveCount
        {
            get
            {
                lock (_sync) return _activeCount;
            }
        }

        internal Task Drained
        {
            get
            {
                lock (_sync) return _drained.Task;
            }
        }

        internal Task<PluginStatus>? UnloadTask { get; set; }

        internal bool ContainsHandler(IFileHandler handler)
        {
            lock (_sync)
                return _status == PluginStatus.Loaded
                    && _handlers?.Any(candidate => ReferenceEquals(candidate, handler)) == true;
        }

        internal bool TryGetTool(
            string exposedName,
            out IPluginTool? tool,
            out PluginToolDescriptor? descriptor)
        {
            lock (_sync)
            {
                for (var index = 0; index < ToolDescriptors.Count; index++)
                {
                    if (ToolDescriptors[index].Name != exposedName) continue;
                    descriptor = ToolDescriptors[index];
                    tool = _status == PluginStatus.Loaded ? _tools?[index] : null;
                    descriptor = tool is null ? null : descriptor;
                    return tool is not null;
                }

                tool = null;
                descriptor = null;
                return false;
            }
        }

        internal PluginOperationLease Acquire(
            IFileHandler? handler,
            IPluginTool? tool,
            PluginToolDescriptor? toolDescriptor,
            CancellationToken ct)
        {
            lock (_sync)
            {
                if (_status != PluginStatus.Loaded || _loadContext is null)
                    throw new InvalidOperationException("plugin_unavailable");
                ct.ThrowIfCancellationRequested();
                if (_activeCount == 0)
                    _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeCount++;
                try
                {
                    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        ct, _drainCancellation.Token);
                    return new PluginOperationLease(
                        handler,
                        tool,
                        toolDescriptor,
                        _loadContext,
                        cancellation,
                        Release);
                }
                catch
                {
                    Release();
                    throw;
                }
            }
        }

        internal bool MarkDraining()
        {
            lock (_sync)
            {
                if (_status != PluginStatus.Loaded) return false;
                _status = PluginStatus.Draining;
                return true;
            }
        }

        internal void SetStatus(PluginStatus status)
        {
            lock (_sync) _status = status;
        }

        internal void CancelOperations() => _ = Task.Run(CancelCallbacks);

        private void CancelCallbacks()
        {
            try
            {
                _drainCancellation.Cancel();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Plugin cancellation callbacks are isolated from the bounded host lifecycle.
            }
        }

        internal async Task<WeakReference> DisposeAndUnloadAsync()
        {
            IReadOnlyList<IFileHandler>? handlers;
            IReadOnlyList<IPluginTool>? tools;
            PluginLoadContext? context;
            lock (_sync)
            {
                if (_contextReference is not null) return _contextReference;
                handlers = _handlers;
                tools = _tools;
                context = _loadContext;
                _handlers = null;
                _tools = null;
                _loadContext = null;
            }

            if (handlers is not null)
            {
                foreach (var handler in handlers)
                    await DisposeContributionAsync(handler).ConfigureAwait(false);
            }

            if (tools is not null)
            {
                foreach (var tool in tools)
                    await DisposeContributionAsync(tool).ConfigureAwait(false);
            }

            var reference = new WeakReference(context);
            lock (_sync) _contextReference = reference;
            context!.Unload();
            return reference;
        }

        internal async Task<WeakReference> AbortAsync()
        {
            SetStatus(PluginStatus.Faulted);
            return await DisposeAndUnloadAsync().ConfigureAwait(false);
        }

        private void Release()
        {
            lock (_sync)
            {
                if (_activeCount <= 0) return;
                _activeCount--;
                if (_activeCount == 0) _drained.TrySetResult();
            }
        }

        private static async ValueTask DisposeContributionAsync(object contribution)
        {
            try
            {
                if (contribution is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (contribution is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Full-trust cleanup failures are isolated and cannot block unrelated plugins.
            }
        }
    }
}
