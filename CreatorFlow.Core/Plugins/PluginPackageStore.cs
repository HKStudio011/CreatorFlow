using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Plugins;

/// <summary>Describes the result of a requested plugin package deletion.</summary>
public enum PluginUninstallResult
{
    /// <summary>The plugin was unloaded and its package files were deleted.</summary>
    Uninstalled,

    /// <summary>The plugin could not be confirmed unloaded, so its package was not deleted.</summary>
    UnloadPending,

    /// <summary>The plugin was unloaded, but its package files remain locked or otherwise unavailable.</summary>
    CleanupPending,
}

/// <summary>Installs, updates, disables, and removes app-managed plugin packages.</summary>
public sealed class PluginPackageStore
{
    private readonly AppSettings _settings;
    private readonly PluginCatalog _catalog;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly string _settingsDirectory;
    private readonly string _pluginRoot;

    /// <summary>Creates a store bound to the plugin root beside the supplied settings file.</summary>
    /// <param name="settings">Application settings used to persist installation preferences.</param>
    /// <param name="catalog">The live plugin catalog used for load and unload mutations.</param>
    /// <exception cref="ArgumentException">The settings instance has no bound file path.</exception>
    public PluginPackageStore(AppSettings settings, PluginCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.SettingsPath);

        _settings = settings;
        _catalog = catalog;
        _settingsDirectory = Path.GetFullPath(
            Path.GetDirectoryName(settings.SettingsPath)
                ?? throw new ArgumentException("Settings path must include a directory.", nameof(settings)));
        _pluginRoot = Path.Combine(_settingsDirectory, "plugins");
    }

    /// <summary>Reads and validates a local package manifest without loading or copying plugin code.</summary>
    /// <param name="sourceDirectory">The user-selected package directory.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <returns>The validated manifest inspection result.</returns>
    /// <exception cref="InvalidDataException">The package or manifest is invalid.</exception>
    public async Task<PluginInspection> InspectAsync(
        string sourceDirectory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        var manifest = await PluginManifestLoader.ReadAsync(sourceDirectory, ct).ConfigureAwait(false);
        return new PluginInspection(manifest);
    }

    /// <summary>
    /// Copies a confirmed package into app-managed storage, persists its enabled preference, and loads it.
    /// </summary>
    /// <param name="sourceDirectory">The user-selected package directory.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <returns>The loaded catalog descriptor.</returns>
    /// <exception cref="InvalidDataException">The package is invalid or the plugin could not be loaded.</exception>
    /// <exception cref="InvalidOperationException">The existing plugin cannot be safely replaced.</exception>
    public async Task<PluginDescriptor> InstallOrUpdateAsync(
        string sourceDirectory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var inspection = await InspectAsync(sourceDirectory, ct).ConfigureAwait(false);
            ValidateManagedDestination(_pluginRoot);
            Directory.CreateDirectory(_pluginRoot);
            ValidateManagedDestination(Path.Combine(
                _pluginRoot,
                inspection.Manifest.Id,
                inspection.Manifest.Version));
            var stagingDirectory = Path.Combine(_pluginRoot, ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                CopyPackageTree(sourceDirectory, stagingDirectory);
                var stagedManifest = await PluginManifestLoader
                    .ReadAsync(stagingDirectory, ct)
                    .ConfigureAwait(false);
                var installPath = Path.Combine(
                    _pluginRoot,
                    stagedManifest.Id,
                    stagedManifest.Version);
                ValidateManagedDestination(installPath);
                if (Directory.Exists(installPath) || File.Exists(installPath))
                    installPath = Path.Combine(installPath, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.GetDirectoryName(installPath)!);
                Directory.Move(stagingDirectory, installPath);
                stagingDirectory = null!;

                PersistState(stagedManifest, installPath, enabled: true);
                return await _catalog.LoadAsync(installPath, ct).ConfigureAwait(false);
            }
            finally
            {
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Persists the disabled preference before asking the catalog to drain and unload the plugin.</summary>
    /// <param name="pluginId">The canonical plugin identifier.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <returns>The observed unload status.</returns>
    public async Task<PluginStatus> DisableAsync(string pluginId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = FindState(pluginId);
            if (state is null) return PluginStatus.Unloaded;

            var previousEnabled = state.Enabled;
            state.Enabled = false;
            try
            {
                _settings.Save();
            }
            catch
            {
                state.Enabled = previousEnabled;
                throw;
            }

            return await _catalog.UnloadAsync(pluginId, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Disables a plugin and deletes its package only after the catalog confirms unload.</summary>
    /// <param name="pluginId">The canonical plugin identifier.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <returns>The deletion or pending-cleanup result.</returns>
    public async Task<PluginUninstallResult> UninstallAsync(string pluginId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = FindState(pluginId);
            if (state is null) return PluginUninstallResult.Uninstalled;

            var previousEnabled = state.Enabled;
            state.Enabled = false;
            try
            {
                _settings.Save();
            }
            catch
            {
                state.Enabled = previousEnabled;
                throw;
            }

            var status = await _catalog.UnloadAsync(pluginId, ct).ConfigureAwait(false);
            if (status != PluginStatus.Unloaded) return PluginUninstallResult.UnloadPending;

            var installPath = ResolveInstallPath(state.InstallPath);
            try
            {
                if (Directory.Exists(installPath))
                    Directory.Delete(installPath, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return PluginUninstallResult.CleanupPending;
            }

            _settings.Plugins.Remove(state);
            _settings.Save();
            return PluginUninstallResult.Uninstalled;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Loads every enabled persisted package, isolating individual load faults.</summary>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <returns>Descriptors for plugins that loaded successfully.</returns>
    public async Task<IReadOnlyList<PluginDescriptor>> LoadInstalledAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = new List<PluginDescriptor>();
            var states = _settings.Plugins
                .Where(state => state is not null)
                .OrderBy(state => state.Id, StringComparer.Ordinal)
                .ToArray();
            var ambiguousIds = states
                .GroupBy(state => state.Id, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var state in states)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!state.Enabled || ambiguousIds.Contains(state.Id)) continue;
                    var installPath = ResolveInstallPath(state.InstallPath);
                    if (!Directory.Exists(installPath)) continue;
                    loaded.Add(await _catalog.LoadAsync(installPath, ct).ConfigureAwait(false));
                }
                catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
                {
                    // One corrupt or incompatible package must not prevent the remaining plugins from loading.
                }
            }

            return loaded;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private PluginInstallState? FindState(string pluginId) =>
        _settings.Plugins.FirstOrDefault(state => string.Equals(state.Id, pluginId, StringComparison.Ordinal));

    private void PersistState(PluginManifest manifest, string installPath, bool enabled)
    {
        var relativePath = Path.GetRelativePath(_settingsDirectory, installPath)
            .Replace('\\', '/');
        var state = new PluginInstallState
        {
            Id = manifest.Id,
            Version = manifest.Version,
            InstallPath = relativePath,
            Enabled = enabled,
        };
        var index = _settings.Plugins.FindIndex(existing =>
            string.Equals(existing.Id, state.Id, StringComparison.Ordinal));
        var previous = index >= 0 ? _settings.Plugins[index] : null;
        if (index >= 0) _settings.Plugins[index] = state;
        else _settings.Plugins.Add(state);

        try
        {
            _settings.Save();
        }
        catch
        {
            if (previous is null) _settings.Plugins.Remove(state);
            else _settings.Plugins[index] = previous;
            throw;
        }
    }

    private void ValidateManagedDestination(string fullPath)
    {
        var relativePath = Path.GetRelativePath(_settingsDirectory, fullPath);
        string validatedPath;
        try
        {
            validatedPath = WorkspacePaths.ResolveWithin(_settingsDirectory, relativePath);
            EnsureNoReparsePointAncestors(validatedPath);
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException("plugin_manifest_invalid");
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!validatedPath.Equals(_pluginRoot, comparison)
            && !validatedPath.StartsWith(_pluginRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("plugin_manifest_invalid");
    }

    private void EnsureNoReparsePointAncestors(string fullPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var current = fullPath;
        while (!current.Equals(_settingsDirectory, comparison))
        {
            if (HasReparsePointAttribute(current))
                throw new InvalidDataException("plugin_manifest_invalid");

            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent.Length < _settingsDirectory.Length)
                break;
            current = parent;
        }
    }

    private static bool HasReparsePointAttribute(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private string ResolveInstallPath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var fullPath = WorkspacePaths.ResolveWithinNoReparsePoints(_settingsDirectory, relativePath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullPath.StartsWith(_pluginRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("plugin_manifest_invalid");
        return fullPath;
    }

    private static void CopyPackageTree(string sourceDirectory, string destinationDirectory)
    {
        EnsureNoReparsePoints(sourceDirectory);
        Directory.CreateDirectory(destinationDirectory);
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(sourceDirectory);
        while (pendingDirectories.Count > 0)
        {
            var currentSource = pendingDirectories.Pop();
            var currentDestination = Path.Combine(
                destinationDirectory,
                Path.GetRelativePath(sourceDirectory, currentSource));
            foreach (var directory in Directory.EnumerateDirectories(currentSource, "*", SearchOption.TopDirectoryOnly))
            {
                EnsureNoReparsePoints(directory);
                Directory.CreateDirectory(Path.Combine(currentDestination, Path.GetFileName(directory)));
                pendingDirectories.Push(directory);
            }

            foreach (var file in Directory.EnumerateFiles(currentSource, "*", SearchOption.TopDirectoryOnly))
            {
                EnsureNoReparsePoints(file);
                File.Copy(file, Path.Combine(currentDestination, Path.GetFileName(file)), overwrite: false);
            }
        }
    }

    private static void EnsureNoReparsePoints(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
            throw new InvalidDataException("plugin_manifest_invalid");
    }
}