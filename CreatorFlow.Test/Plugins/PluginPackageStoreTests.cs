using System.Diagnostics;
using System.Text.Json.Nodes;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Test.Plugins;

public class PluginPackageStoreTests
{
    private const string PluginId = "sample.cfnote";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public async Task InspectAsync_RealPackage_ReturnsManifestWithoutLoadingOrCopying()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);

        var inspection = await store.InspectAsync(SamplePackage, TestContext.Current.CancellationToken);

        Assert.Equal(PluginId, inspection.Manifest.Id);
        Assert.Equal("1.0.0", inspection.Manifest.Version);
        Assert.Empty(catalog.Current.Handlers);
        Assert.Empty(catalog.Current.NodeSchemas);
        Assert.Empty(catalog.Current.Tools);
        Assert.Empty(catalog.Current.Plugins);
        Assert.False(Directory.Exists(fixture.PluginRoot));
    }

    [Fact]
    public async Task InspectAsync_RealPackageWithStaticInitializer_DoesNotExecutePluginCode()
    {
        var marker = Path.Combine(Path.GetTempPath(), "cf-plugin-store-static-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("CF_PLUGIN_STORE_STATIC_MARKER", marker);
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var package = fixture.CopySamplePackage();
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "CreatorFlow.Test.dll"),
            Path.Combine(package, "CreatorFlow.Test.dll"));
        try
        {
            await EditManifestAsync(package, manifest =>
            {
                manifest["id"] = "test.package-store";
                manifest["entryAssembly"] = "CreatorFlow.Test.dll";
                manifest["entryType"] = typeof(PackageStoreStaticProbePlugin).FullName;
                manifest["fileHandlers"] = new JsonArray();
                manifest["nodes"] = new JsonArray();
                manifest["tools"] = new JsonArray();
            });

            var inspection = await store.InspectAsync(
                package,
                TestContext.Current.CancellationToken);

            Assert.Equal("test.package-store", inspection.Manifest.Id);
            Assert.False(File.Exists(marker));
            Assert.Empty(catalog.Current.Plugins);
            Assert.False(Directory.Exists(fixture.PluginRoot));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CF_PLUGIN_STORE_STATIC_MARKER", null);
            if (File.Exists(marker)) File.Delete(marker);
            Cleanup(package);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_ConfirmedPackage_CopiesAtomicallyAndEnablesAllContributions()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(300));
        var store = new PluginPackageStore(fixture.Settings, catalog);

        var descriptor = await store.InstallOrUpdateAsync(
            SamplePackage,
            TestContext.Current.CancellationToken);

        Assert.Equal(PluginStatus.Loaded, descriptor.Status);
        Assert.Equal("1.0.0", descriptor.Version);
        Assert.Single(catalog.Current.Handlers);
        Assert.Single(catalog.Current.NodeSchemas);
        Assert.Equal(2, catalog.Current.Tools.Count);

        var state = Assert.Single(fixture.LoadSettings().Plugins);
        Assert.Equal(PluginId, state.Id);
        Assert.Equal("1.0.0", state.Version);
        Assert.True(state.Enabled);
        Assert.Equal("plugins/sample.cfnote/1.0.0", state.InstallPath);
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, state.InstallPath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Empty(Directory.GetDirectories(fixture.PluginRoot, ".tmp-*"));
        Assert.Equal("1.0.0", (await ReadManifestAsync(fixture.Settings)).Version);
    }

    [Fact]
    public async Task InstallOrUpdateAsync_SettingsAreSavedBeforeLoad_AndRawSourcePathIsNotSerialized()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(300));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var source = fixture.CopySamplePackage();

        try
        {
            await store.InstallOrUpdateAsync(source, TestContext.Current.CancellationToken);

            var raw = await File.ReadAllTextAsync(fixture.SettingsPath, TestContext.Current.CancellationToken);
            var plugins = JsonNode.Parse(raw)!["plugins"]!.AsArray();
            var state = plugins[0]!.AsObject();
            Assert.Equal(
                ["enabled", "id", "installPath", "version"],
                state.Select(property => property.Key).Order(StringComparer.Ordinal).ToArray());
            Assert.DoesNotContain(source, raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.Root, raw, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(source);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_TraversalEntry_IsRejectedWithoutCreatingManagedPackage()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var source = fixture.CopySamplePackage();
        try
        {
            await EditManifestAsync(source, manifest => manifest["entryAssembly"] = "../outside.dll");

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                source,
                TestContext.Current.CancellationToken));

            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.Empty(fixture.LoadSettings().Plugins);
            Assert.False(Directory.Exists(fixture.PluginRoot));
        }
        finally
        {
            Cleanup(source);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_ReparsePointEntry_IsRejectedWithoutCopyingOutsidePackage()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var source = fixture.CopySamplePackage();
        var outside = Path.Combine(Path.GetTempPath(), "cf-plugin-store-outside-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(source, "link");
        try
        {
            Directory.CreateDirectory(outside);
            File.Copy(
                Path.Combine(source, "Sample.CfNote.dll"),
                Path.Combine(outside, "Sample.CfNote.dll"));
            await CreateJunctionAsync(link, outside);
            await EditManifestAsync(source, manifest => manifest["entryAssembly"] = "link/Sample.CfNote.dll");

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                source,
                TestContext.Current.CancellationToken));

            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.Empty(fixture.LoadSettings().Plugins);
            Assert.False(Directory.Exists(fixture.PluginRoot));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Cleanup(source);
            Cleanup(outside);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_PluginRootJunction_IsRejectedWithoutTouchingExternalTarget()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var outside = Path.Combine(Path.GetTempPath(), "cf-plugin-store-root-outside-" + Guid.NewGuid().ToString("N"));
        var marker = Path.Combine(outside, "marker.txt");
        try
        {
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(marker, "unchanged", TestContext.Current.CancellationToken);
            var junction = await CreateJunctionAsync(fixture.PluginRoot, outside);
            Assert.True(junction.Attributes.HasFlag(FileAttributes.ReparsePoint));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                SamplePackage,
                TestContext.Current.CancellationToken));

            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.Equal("unchanged", await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken));
            Assert.Equal(["marker.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
            Assert.Empty(catalog.Current.Plugins);
            Assert.Empty(fixture.LoadSettings().Plugins);
            Assert.Empty(Directory.GetDirectories(outside, ".tmp-*"));
        }
        finally
        {
            await UnloadBestEffortAsync(catalog);
            if (Directory.Exists(fixture.PluginRoot) &&
                new DirectoryInfo(fixture.PluginRoot).Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(fixture.PluginRoot);
            Cleanup(outside);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_IdDestinationJunction_IsRejectedWithoutTouchingExternalTarget()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        Directory.CreateDirectory(fixture.PluginRoot);
        var outside = Path.Combine(Path.GetTempPath(), "cf-plugin-store-id-outside-" + Guid.NewGuid().ToString("N"));
        var marker = Path.Combine(outside, "marker.txt");
        try
        {
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(marker, "unchanged", TestContext.Current.CancellationToken);
            var junction = await CreateJunctionAsync(Path.Combine(fixture.PluginRoot, PluginId), outside);
            Assert.True(junction.Attributes.HasFlag(FileAttributes.ReparsePoint));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                SamplePackage,
                TestContext.Current.CancellationToken));

            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.Equal("unchanged", await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken));
            Assert.Equal(["marker.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
            Assert.Empty(catalog.Current.Plugins);
            Assert.Empty(fixture.LoadSettings().Plugins);
            Assert.Empty(Directory.GetDirectories(fixture.PluginRoot, ".tmp-*"));
        }
        finally
        {
            await UnloadBestEffortAsync(catalog);
            if (Directory.Exists(Path.Combine(fixture.PluginRoot, PluginId)) &&
                new DirectoryInfo(Path.Combine(fixture.PluginRoot, PluginId)).Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(Path.Combine(fixture.PluginRoot, PluginId));
            Cleanup(outside);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_DanglingIdDestinationJunction_IsRejectedBeforeExternalCreation()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        Directory.CreateDirectory(fixture.PluginRoot);
        var outside = Path.Combine(Path.GetTempPath(), "cf-plugin-store-dangling-outside-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(fixture.PluginRoot, PluginId);
        try
        {
            var junction = await CreateJunctionAsync(link, outside);
            Assert.True(junction.Attributes.HasFlag(FileAttributes.ReparsePoint));
            Assert.False(Directory.Exists(outside));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                SamplePackage,
                TestContext.Current.CancellationToken));

            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.False(Directory.Exists(outside));
            Assert.Empty(catalog.Current.Plugins);
            Assert.Empty(fixture.LoadSettings().Plugins);
            Assert.Empty(Directory.GetDirectories(fixture.PluginRoot, ".tmp-*"));
        }
        finally
        {
            await UnloadBestEffortAsync(catalog);
            if (Directory.Exists(link) &&
                new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(link);
            Cleanup(outside);
        }
    }

    [Fact]
    public async Task InstallOrUpdateAsync_FailedUpdate_PersistsNewEnabledStateAndKeepsOldPackage()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(300));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var source = fixture.CopySamplePackage();
        try
        {
            await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
            var oldPath = Path.Combine(fixture.Root, fixture.LoadSettings().Plugins[0].InstallPath);
            await EditManifestAsync(source, manifest =>
            {
                manifest["version"] = "2.0.0";
                var tools = manifest["tools"]!.AsArray();
                var createNote = tools.Single(node => node!["id"]!.GetValue<string>() == "create_note");
                tools.Remove(createNote);
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                source,
                TestContext.Current.CancellationToken));

            Assert.Equal("plugin_contribution_invalid", error.Message);
            var state = Assert.Single(fixture.LoadSettings().Plugins);
            Assert.Equal("2.0.0", state.Version);
            Assert.True(state.Enabled);
            Assert.True(Directory.Exists(oldPath));
            Assert.True(Directory.Exists(Path.Combine(fixture.Root, state.InstallPath.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Equal(PluginStatus.Faulted, catalog.Current.Plugins[PluginId].Status);
        }
        finally
        {
            Cleanup(source);
        }
    }

    [Fact]
    public async Task DisableAsync_HeldLease_PersistsDisabledBeforeUnloadCompletes()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(100));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        using var lease = catalog.AcquireTool(
            "plugin__sample.cfnote__slow_note",
            TestContext.Current.CancellationToken);

        var status = await store.DisableAsync(PluginId, TestContext.Current.CancellationToken);

        Assert.Equal(PluginStatus.UnloadPending, status);
        Assert.False(fixture.LoadSettings().Plugins[0].Enabled);
        Assert.Empty(catalog.Current.Tools);
        lease.Dispose();
        Assert.Equal(PluginStatus.Unloaded, await AwaitUnloadedAsync(catalog));
    }

    [Fact]
    public async Task LoadInstalledAsync_RestartsOnlyEnabledStates_AndIsFaultIsolated()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        var brokenSource = fixture.CopySamplePackage();
        try
        {
            await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
            await EditManifestAsync(brokenSource, manifest =>
            {
                manifest["id"] = "sample.broken";
                manifest["fileHandlers"] = new JsonArray();
                manifest["nodes"] = new JsonArray();
                manifest["tools"] = new JsonArray();
            });
            _ = await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallOrUpdateAsync(
                brokenSource,
                TestContext.Current.CancellationToken));

            var restartCatalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
            var restartStore = new PluginPackageStore(fixture.Settings, restartCatalog);
            var loaded = await restartStore.LoadInstalledAsync(TestContext.Current.CancellationToken);

            var descriptor = Assert.Single(loaded);
            Assert.Equal(PluginId, descriptor.Id);
            Assert.Equal(PluginStatus.Loaded, descriptor.Status);
            Assert.Equal(PluginStatus.Faulted, restartCatalog.Current.Plugins["sample.broken"].Status);
        }
        finally
        {
            Cleanup(brokenSource);
        }
    }

    [Fact]
    public async Task LoadInstalledAsync_NullState_IsSkippedWithoutBlockingHealthyPlugin()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var settings = JsonNode.Parse(
            await File.ReadAllTextAsync(fixture.SettingsPath, TestContext.Current.CancellationToken))!.AsObject();
        settings["plugins"]!.AsArray().Add(null);
        await File.WriteAllTextAsync(
            fixture.SettingsPath,
            settings.ToJsonString(),
            TestContext.Current.CancellationToken);

        var restartCatalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var restartStore = new PluginPackageStore(
            AppSettings.Load(fixture.SettingsPath),
            restartCatalog);
        var loaded = await restartStore.LoadInstalledAsync(TestContext.Current.CancellationToken);

        var descriptor = Assert.Single(loaded);
        Assert.Equal(PluginId, descriptor.Id);
        Assert.Equal(PluginStatus.Loaded, descriptor.Status);
    }

    [Fact]
    public async Task LoadInstalledAsync_DuplicateStates_AreNotExecuted()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var settings = JsonNode.Parse(
            await File.ReadAllTextAsync(fixture.SettingsPath, TestContext.Current.CancellationToken))!.AsObject();
        var plugins = settings["plugins"]!.AsArray();
        plugins.Add(plugins[0]!.DeepClone());
        await File.WriteAllTextAsync(
            fixture.SettingsPath,
            settings.ToJsonString(),
            TestContext.Current.CancellationToken);

        var restartCatalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(200));
        var restartStore = new PluginPackageStore(
            AppSettings.Load(fixture.SettingsPath),
            restartCatalog);
        var loaded = await restartStore.LoadInstalledAsync(TestContext.Current.CancellationToken);

        Assert.Empty(loaded);
        Assert.Empty(restartCatalog.Current.Plugins);
    }

    [Fact]
    public async Task UninstallAsync_HeldLease_WaitsForConfirmedUnloadBeforeDeleting()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(100));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var installPath = Path.Combine(fixture.Root, fixture.LoadSettings().Plugins[0].InstallPath);
        using var lease = catalog.AcquireTool(
            "plugin__sample.cfnote__slow_note",
            TestContext.Current.CancellationToken);

        var pending = await store.UninstallAsync(PluginId, TestContext.Current.CancellationToken);

        Assert.Equal(PluginUninstallResult.UnloadPending, pending);
        Assert.True(Directory.Exists(installPath));
        Assert.False(fixture.LoadSettings().Plugins[0].Enabled);
        lease.Dispose();
        Assert.Equal(PluginStatus.Unloaded, await AwaitUnloadedAsync(catalog));

        var result = await store.UninstallAsync(PluginId, TestContext.Current.CancellationToken);

        Assert.Equal(PluginUninstallResult.Uninstalled, result);
        Assert.Empty(fixture.LoadSettings().Plugins);
        Assert.False(Directory.Exists(installPath));
    }

    [Fact]
    public async Task UninstallAsync_LockedPackageAfterUnload_StaysDisabledAndCleanupPending()
    {
        await using var fixture = await Fixture.CreateAsync();
        var catalog = fixture.CreateCatalog(TimeSpan.FromMilliseconds(300));
        var store = new PluginPackageStore(fixture.Settings, catalog);
        await store.InstallOrUpdateAsync(SamplePackage, TestContext.Current.CancellationToken);
        var installPath = Path.Combine(fixture.Root, fixture.LoadSettings().Plugins[0].InstallPath);
        using var lockHandle = new FileStream(
            Path.Combine(installPath, "Sample.CfNote.deps.json"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.None);

        var pending = await store.UninstallAsync(PluginId, TestContext.Current.CancellationToken);

        Assert.Equal(PluginUninstallResult.CleanupPending, pending);
        Assert.True(Directory.Exists(installPath));
        Assert.False(fixture.LoadSettings().Plugins[0].Enabled);

        lockHandle.Dispose();
        var result = await store.UninstallAsync(PluginId, TestContext.Current.CancellationToken);

        Assert.Equal(PluginUninstallResult.Uninstalled, result);
        Assert.Empty(fixture.LoadSettings().Plugins);
        Assert.False(Directory.Exists(installPath));
    }

    private static async Task<PluginStatus> AwaitUnloadedAsync(PluginCatalog catalog)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = await catalog.UnloadAsync(PluginId, timeout.Token);
            if (status == PluginStatus.Unloaded) return status;
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task UnloadBestEffortAsync(PluginCatalog catalog)
    {
        foreach (var descriptor in catalog.Current.Plugins.Values.ToArray())
        {
            try
            {
                _ = await catalog.UnloadAsync(descriptor.Id).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
            {
            }
        }
    }

    private static async Task EditManifestAsync(string package, Action<JsonObject> edit)
    {
        var path = Path.Combine(package, "plugin.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        edit(manifest);
        await File.WriteAllTextAsync(path, manifest.ToJsonString());
    }

    private static async Task<DirectoryInfo> CreateJunctionAsync(string link, string target)
    {
        var startInfo = new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
        var directory = new DirectoryInfo(link);
        Assert.True(directory.Exists);
        Assert.True(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));
        return directory;
    }

    private static async Task<PluginManifest> ReadManifestAsync(AppSettings settings)
    {
        var path = settings.Plugins[0].InstallPath.Replace('/', Path.DirectorySeparatorChar);
        return await PluginManifestLoader.ReadAsync(
            Path.Combine(Path.GetDirectoryName(settings.SettingsPath)!, path));
    }

    private static void Cleanup(string? path)
    {
        if (path is not null && Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<PluginCatalog> _catalogs = [];

        private Fixture(string root)
        {
            Root = root;
            SettingsPath = Path.Combine(root, "settings.json");
            Settings = AppSettings.Load(SettingsPath);
            PluginRoot = Path.Combine(root, "plugins");
        }

        public string Root { get; }

        public string SettingsPath { get; }

        public AppSettings Settings { get; }

        public string PluginRoot { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "cf-plugin-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return await Task.FromResult(new Fixture(root));
        }

        public PluginCatalog CreateCatalog(TimeSpan unloadObservationTimeout)
        {
            var catalog = new PluginCatalog(unloadObservationTimeout);
            _catalogs.Add(catalog);
            return catalog;
        }

        public AppSettings LoadSettings() => AppSettings.Load(SettingsPath);

        public string CopySamplePackage()
        {
            var destination = Path.Combine(Root, "source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(SamplePackage))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            return destination;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var catalog in _catalogs)
            {
                foreach (var descriptor in catalog.Current.Plugins.Values.ToArray())
                {
                    try
                    {
                        _ = await catalog.UnloadAsync(descriptor.Id).WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
                    {
                    }
                }
            }

            await CleanupRootAsync();
        }

        private async Task CleanupRootAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                try
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Cleanup(Root);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (DateTime.UtcNow >= deadline) throw;
                    await Task.Delay(10);
                }
            }
        }
    }
}

public sealed class PackageStoreStaticProbePlugin : ICreatorFlowPlugin
{
    static PackageStoreStaticProbePlugin()
    {
        var marker = Environment.GetEnvironmentVariable("CF_PLUGIN_STORE_STATIC_MARKER");
        if (!string.IsNullOrWhiteSpace(marker)) File.WriteAllText(marker, "executed");
    }

    public PluginContributions CreateContributions() => new([], []);
}