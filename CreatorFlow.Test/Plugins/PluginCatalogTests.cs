using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.Core.Plugins;
using CreatorFlow.PluginSdk;

namespace CreatorFlow.Test.Plugins;

public class PluginCatalogTests
{
    private const string PluginId = "sample.cfnote";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public async Task LoadAsync_RealPackage_PublishesImmutableContributions()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        var changed = 0;
        catalog.Changed += () => changed++;

        var descriptor = await catalog.LoadAsync(SamplePackage);

        Assert.Equal(PluginStatus.Loaded, descriptor.Status);
        Assert.Equal("1.0.0", descriptor.Version);
        Assert.Equal(1, changed);
        AssertPublishedSnapshot(catalog);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<IFileHandler>)catalog.Current.Handlers).Add(catalog.Current.Handlers[0]));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<PluginToolDescriptor>)catalog.Current.Tools).Add(catalog.Current.Tools[0]));
        Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, PluginNodeDefinition>)catalog.Current.NodeSchemas).Add(
                "other:node", catalog.Current.NodeSchemas["sample.cfnote:note"]));
        var fields = (IList<PluginFieldDefinition>)catalog.Current.NodeSchemas["sample.cfnote:note"].Fields;
        Assert.Throws<NotSupportedException>(() => fields.Clear());
        var options = (IList<string>)fields[0].Options;
        Assert.Throws<NotSupportedException>(() => options.Clear());
    }

    [Fact]
    public async Task LoadAsync_RealPackage_SharesPluginSdkIdentity()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        await catalog.LoadAsync(SamplePackage);

        var handler = Assert.Single(catalog.Current.Handlers);
        var sdkContract = Assert.Single(
            handler.GetType().GetInterfaces(),
            type => type.FullName == typeof(IFileHandler).FullName);
        Assert.Same(typeof(IFileHandler), sdkContract);
        Assert.IsAssignableFrom<IFileHandler>(handler);
        Assert.NotEqual(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(handler.GetType().Assembly));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadAsync_UndeclaredOrMissingContribution_FaultsWithoutPublishing(bool undeclared)
    {
        var package = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        try
        {
            await EditManifestAsync(package, manifest =>
            {
                var tools = manifest["tools"]!.AsArray();
                if (undeclared)
                {
                    var createNote = tools.Single(node => node!["id"]!.GetValue<string>() == "create_note");
                    tools.Remove(createNote);
                }
                else
                {
                    tools.Add(new JsonObject
                    {
                        ["id"] = "missing_tool",
                        ["description"] = "Missing implementation.",
                        ["readOnly"] = true,
                        ["inputSchema"] = new JsonObject { ["type"] = "object" },
                    });
                }
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(package));

            Assert.Equal("plugin_contribution_invalid", error.Message);
            Assert.Empty(catalog.Current.Handlers);
            Assert.Empty(catalog.Current.Tools);
            Assert.Empty(catalog.Current.NodeSchemas);
            Assert.Equal(PluginStatus.Faulted, catalog.Current.Plugins[PluginId].Status);
            Assert.Equal("plugin_contribution_invalid", catalog.Current.Plugins[PluginId].Error);
        }
        finally
        {
            await CleanupAsync(catalog, package);
        }
    }

    [Fact]
    public async Task LoadAsync_DuplicateToolDeclaration_FailsClosed()
    {
        var package = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        try
        {
            await EditManifestAsync(package, manifest =>
            {
                var tools = manifest["tools"]!.AsArray();
                tools.Add(tools[0]!.DeepClone());
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(package));

            Assert.Equal("plugin_manifest_invalid", error.Message);
            Assert.Empty(catalog.Current.Handlers);
            Assert.Empty(catalog.Current.Tools);
        }
        finally
        {
            await CleanupAsync(catalog, package);
        }
    }

    [Fact]
    public async Task LoadAsync_BuiltInReservedExtension_FailsClosed()
    {
        var package = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        try
        {
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "CreatorFlow.Test.dll"),
                Path.Combine(package, "CreatorFlow.Test.dll"));
            await EditManifestAsync(package, manifest =>
            {
                manifest["entryAssembly"] = "CreatorFlow.Test.dll";
                manifest["entryType"] = typeof(ReservedExtensionPlugin).FullName;
                manifest["fileHandlers"] = new JsonArray("reserved_png");
                manifest["nodes"] = new JsonArray();
                manifest["tools"] = new JsonArray();
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(package));

            Assert.Equal("plugin_conflict", error.Message);
            Assert.Empty(catalog.Current.Handlers);
            Assert.Equal(PluginStatus.Faulted, catalog.Current.Plugins[PluginId].Status);
        }
        finally
        {
            await CleanupAsync(catalog, package);
        }
    }

    [Fact]
    public async Task LoadAsync_DuplicateExtension_DoesNotAffectLoadedPlugin()
    {
        var otherPackage = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(200));
        try
        {
            await EditManifestAsync(otherPackage, manifest =>
            {
                manifest["id"] = "other.cfnote";
                manifest["nodes"]![0]!["id"] = "other_note";
            });
            await catalog.LoadAsync(SamplePackage);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(otherPackage));

            Assert.Equal("plugin_conflict", error.Message);
            AssertPublishedSnapshot(catalog);
            Assert.Equal(PluginStatus.Loaded, catalog.Current.Plugins[PluginId].Status);
            Assert.Equal(PluginStatus.Faulted, catalog.Current.Plugins["other.cfnote"].Status);
        }
        finally
        {
            await CleanupAsync(catalog, otherPackage);
        }
    }

    [Fact]
    public async Task PluginLoadContext_ManagedDependency_ResolvesFromPackageAndCollects()
    {
        var package = CopySamplePackage();
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "Json.More.dll"),
            Path.Combine(package, "Json.More.dll"));
        try
        {
            var contextReference = LoadPackageDependency(package);

            await AssertCollectedAsync(contextReference);
        }
        finally
        {
            Cleanup(package);
        }
    }

    [Fact]
    public async Task LoadAsync_FailedUpdate_DoesNotPublishPartialSnapshot()
    {
        var updatePackage = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        try
        {
            await catalog.LoadAsync(SamplePackage);
            await EditManifestAsync(updatePackage, manifest =>
            {
                manifest["version"] = "2.0.0";
                var tools = manifest["tools"]!.AsArray();
                var createNote = tools.Single(node => node!["id"]!.GetValue<string>() == "create_note");
                tools.Remove(createNote);
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(updatePackage));

            Assert.Equal("plugin_contribution_invalid", error.Message);
            Assert.Empty(catalog.Current.Handlers);
            Assert.Empty(catalog.Current.Tools);
            Assert.Empty(catalog.Current.NodeSchemas);
            var descriptor = catalog.Current.Plugins[PluginId];
            Assert.Equal("2.0.0", descriptor.Version);
            Assert.Equal(PluginStatus.Faulted, descriptor.Status);
            Assert.Equal("plugin_contribution_invalid", descriptor.Error);
        }
        finally
        {
            await CleanupAsync(catalog, updatePackage);
        }
    }

    [Fact]
    public async Task LoadAsync_Update_ReplacesSnapshotAndCollectsOldContext()
    {
        var updatePackage = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        try
        {
            await EditManifestAsync(updatePackage, manifest => manifest["version"] = "2.0.0");
            await catalog.LoadAsync(SamplePackage);
            var oldContext = CaptureContext(catalog, "plugin__sample.cfnote__slow_note");

            var descriptor = await catalog.LoadAsync(updatePackage);

            Assert.Equal("2.0.0", descriptor.Version);
            Assert.Equal(PluginStatus.Loaded, descriptor.Status);
            await AssertCollectedAsync(oldContext);
        }
        finally
        {
            await CleanupAsync(catalog, updatePackage);
        }
    }

    [Fact]
    public async Task UnloadAsync_FaultedLoad_ObservesFailedCandidateAndPublishesUnloadedAfterCollection()
    {
        var package = CopySamplePackage();
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(1_000));
        try
        {
            await EditManifestAsync(package, manifest =>
            {
                var tools = manifest["tools"]!.AsArray();
                var createNote = tools.Single(node => node!["id"]!.GetValue<string>() == "create_note");
                tools.Remove(createNote);
            });
            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.LoadAsync(package));

            var status = await catalog.UnloadAsync(PluginId);

            Assert.Equal(PluginStatus.Unloaded, status);
            var descriptor = catalog.Current.Plugins[PluginId];
            Assert.Equal(PluginStatus.Unloaded, descriptor.Status);
            var contextReference = GetFaultedContextReference(descriptor);
            Assert.NotNull(contextReference);
            await AssertCollectedAsync(contextReference);
        }
        finally
        {
            await CleanupAsync(catalog, package);
        }
    }

    [Fact]
    public async Task UnloadAsync_AfterUpdate_CollectsReplacementContext()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        await catalog.LoadAsync(SamplePackage);
        await catalog.LoadAsync(SamplePackage);
        var replacementContext = CaptureContext(catalog, "plugin__sample.cfnote__slow_note");

        var status = await catalog.UnloadAsync(PluginId);

        Assert.Equal(PluginStatus.Unloaded, status);
        await AssertCollectedAsync(replacementContext);
    }

    [Fact]
    public async Task UnloadAsync_HeldLease_ReturnsPendingBlocksNewCallsThenCollects()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(100));
        await catalog.LoadAsync(SamplePackage);
        var lease = catalog.AcquireTool("plugin__sample.cfnote__slow_note");
        var contextReference = CaptureContext(lease);

        var pending = await catalog.UnloadAsync(PluginId);

        Assert.Equal(PluginStatus.UnloadPending, pending);
        Assert.Equal(PluginStatus.UnloadPending, catalog.Current.Plugins[PluginId].Status);
        Assert.Empty(catalog.Current.Tools);
        Assert.Empty(catalog.Current.Handlers);
        var unavailable = Assert.Throws<InvalidOperationException>(() =>
            catalog.AcquireTool("plugin__sample.cfnote__slow_note"));
        Assert.Equal("plugin_unavailable", unavailable.Message);

        lease.Dispose();
        var unloaded = await AwaitUnloadedAsync(catalog);

        Assert.Equal(PluginStatus.Unloaded, unloaded);
        Assert.Equal(PluginStatus.Unloaded, catalog.Current.Plugins[PluginId].Status);
        await AssertCollectedAsync(contextReference);
    }

    [Fact]
    public async Task UnloadAsync_CooperativeSlowTool_CancelsInvocationAndBlocksNewCallsImmediately()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        await catalog.LoadAsync(SamplePackage);
        var lease = catalog.AcquireTool("plugin__sample.cfnote__slow_note");
        using var input = JsonDocument.Parse("{}");
        var invocation = InvokeSlowTool(lease, input.RootElement);

        var unload = catalog.UnloadAsync(PluginId);
        var unavailable = Assert.Throws<InvalidOperationException>(() =>
            catalog.AcquireTool("plugin__sample.cfnote__slow_note"));
        Assert.Equal("plugin_unavailable", unavailable.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation);
        invocation = null!;
        lease.Dispose();
        lease = null!;

        _ = await unload;
        Assert.Equal(PluginStatus.Unloaded, await AwaitUnloadedAsync(catalog));
    }

    [Fact]
    public async Task UnloadAsync_ThrowingCancellationCallback_IsIsolated()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(300));
        await catalog.LoadAsync(SamplePackage);
        var lease = catalog.AcquireTool("plugin__sample.cfnote__slow_note");
        var callbackCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = lease.CancellationToken.Register(() =>
        {
            callbackCalled.TrySetResult();
            throw new InvalidOperationException("raw_callback_failure");
        });
        try
        {
            var unload = catalog.UnloadAsync(PluginId);
            await callbackCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            lease.Dispose();

            _ = await unload.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(PluginStatus.Unloaded, await AwaitUnloadedAsync(catalog));
        }
        finally
        {
            registration.Dispose();
            lease.Dispose();
        }
    }

    [Fact]
    public async Task UnloadAsync_BlockingCancellationCallback_DoesNotBypassBoundedPending()
    {
        var catalog = new PluginCatalog(TimeSpan.FromMilliseconds(100));
        await catalog.LoadAsync(SamplePackage);
        var lease = catalog.AcquireTool("plugin__sample.cfnote__slow_note");
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = lease.CancellationToken.Register(() =>
        {
            callbackEntered.TrySetResult();
#pragma warning disable xUnit1031 // Deliberately blocking callback for the lifecycle regression.
            releaseCallback.Task.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
        });
        var unload = Task.Run(() => catalog.UnloadAsync(PluginId));
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var status = await unload.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(PluginStatus.UnloadPending, status);
            var unavailable = Assert.Throws<InvalidOperationException>(() =>
                catalog.AcquireTool("plugin__sample.cfnote__slow_note"));
            Assert.Equal("plugin_unavailable", unavailable.Message);
        }
        finally
        {
            releaseCallback.TrySetResult();
            registration.Dispose();
            lease.Dispose();
            _ = await AwaitUnloadedAsync(catalog);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertPublishedSnapshot(PluginCatalog catalog)
    {
        var snapshot = catalog.Current;
        var handler = Assert.Single(snapshot.Handlers);
        Assert.Equal("cfnote", handler.Id);
        Assert.Equal([".cfnote"], handler.Extensions);

        var node = Assert.Single(snapshot.NodeSchemas);
        Assert.Equal("sample.cfnote:note", node.Key);
        Assert.Equal("note", node.Value.Id);
        Assert.Contains(node.Value.Fields, field => field.Id == "body" && field.Required);
        Assert.Contains(node.Value.Fields, field => field.Id == "asset_path" && field.Type == "assetPath");

        Assert.Equal(
            ["plugin__sample.cfnote__create_note", "plugin__sample.cfnote__slow_note"],
            snapshot.Tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.All(snapshot.Tools, tool => Assert.Equal(PluginId, tool.PluginId));
        Assert.False(snapshot.Tools.Single(tool => tool.Id == "create_note").ReadOnly);
        Assert.True(snapshot.Tools.Single(tool => tool.Id == "slow_note").ReadOnly);
        Assert.Equal(PluginStatus.Loaded, snapshot.Plugins[PluginId].Status);
    }

    private static WeakReference? GetFaultedContextReference(PluginDescriptor descriptor) =>
        typeof(PluginDescriptor)
            .GetProperty("LoadContextReference", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(descriptor) as WeakReference;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureContext(PluginCatalog catalog, string toolName)
    {
        using var lease = catalog.AcquireTool(toolName);
        return CaptureContext(lease);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureContext(PluginOperationLease lease) => new(lease.LoadContext!);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task InvokeSlowTool(PluginOperationLease lease, JsonElement input) =>
        lease.Tool!.InvokeAsync(input, null!, lease.CancellationToken);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadPackageDependency(string package)
    {
        var context = new PluginLoadContext(
            "dependency-test",
            Path.Combine(package, "Sample.CfNote.dll"));
        var dependency = context.LoadFromAssemblyName(new AssemblyName("Json.More"));
        Assert.Equal(Path.Combine(package, "Json.More.dll"), dependency.Location);
        Assert.Same(context, AssemblyLoadContext.GetLoadContext(dependency));
        var reference = new WeakReference(context);
        context.Unload();
        return reference;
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

    private static async Task AssertCollectedAsync(WeakReference reference)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (reference.IsAlive)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            if (!reference.IsAlive) break;
            await Task.Delay(10, timeout.Token);
        }

        Assert.False(reference.IsAlive);
    }

    private static string CopySamplePackage()
    {
        var destination = Path.Combine(Path.GetTempPath(), "cf-plugin-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        foreach (var source in Directory.GetFiles(SamplePackage))
            File.Copy(source, Path.Combine(destination, Path.GetFileName(source)));
        return destination;
    }

    private static async Task EditManifestAsync(string package, Action<JsonObject> edit)
    {
        var path = Path.Combine(package, "plugin.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        edit(manifest);
        await File.WriteAllTextAsync(path, manifest.ToJsonString());
    }

    private static async Task CleanupAsync(PluginCatalog catalog, string package)
    {
        _ = await catalog.UnloadAsync(PluginId).WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (Directory.Exists(package))
        {
            try
            {
                Cleanup(package);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline) throw;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }
    }

    private static void Cleanup(string package)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (Directory.Exists(package)) Directory.Delete(package, recursive: true);
    }
}

public sealed class ReservedExtensionPlugin : ICreatorFlowPlugin
{
    public PluginContributions CreateContributions() => new([new PngHandler()], []);

    private sealed class PngHandler : IFileHandler
    {
        public string Id => "reserved_png";

        public IReadOnlyCollection<string> Extensions { get; } = [".png"];

        public FilePreviewKind Kind => FilePreviewKind.Image;

        public bool CanHandle(string path) =>
            string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase);

        public Task<FilePreview> PreviewAsync(
            ITextFileReader files,
            string path,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
