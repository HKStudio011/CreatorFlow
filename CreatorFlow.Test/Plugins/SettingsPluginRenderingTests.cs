using System.Text.Json.Nodes;
using Bunit;
using CreatorFlow.Core.Plugins;
using CreatorFlow.Core.Workspace;
using CreatorFlow.UI.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CreatorFlow.Test.Plugins;

public sealed class SettingsPluginRenderingTests
{
    private const string PluginId = "sample.cfnote";
    private const string FullTrustWarning =
        "Plugin là full-trust code, có thể thực thi quyền của app; chỉ cài nếu tin nguồn gốc.";
    private static readonly string SamplePackage = Path.Combine(AppContext.BaseDirectory, "sample.cfnote");

    [Fact]
    public async Task Page_PluginSection_UsesLocalAbsolutePathInputAndShowsFullTrustWarning()
    {
        await using var harness = new PageHarness();

        var page = harness.Render();

        var input = page.Find("#plugin-source-path");
        Assert.Equal("text", input.GetAttribute("type") ?? "text");
        Assert.DoesNotContain("file", input.GetAttribute("type"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(FullTrustWarning, page.Find("#plugin-trust-warning").TextContent, StringComparison.Ordinal);
        Assert.Empty(page.FindAll("#plugin-confirm-install"));
    }

    [Fact]
    public async Task Page_Inspect_ShowsManifestCapabilitiesWithoutInstalling()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();

        page.Find("#plugin-source-path").Input(SamplePackage);
        page.Find("#plugin-inspect").Click();

        page.WaitForAssertion(() =>
        {
            var inspection = page.Find("#plugin-inspection");
            Assert.Contains(PluginId, inspection.TextContent, StringComparison.Ordinal);
            Assert.Contains("1.0.0", inspection.TextContent, StringComparison.Ordinal);
            Assert.Contains("cfnote", inspection.TextContent, StringComparison.Ordinal);
            Assert.Contains("Note", inspection.TextContent, StringComparison.Ordinal);
            Assert.Contains("create_note", inspection.TextContent, StringComparison.Ordinal);
            Assert.Contains("slow_note", inspection.TextContent, StringComparison.Ordinal);
            Assert.NotNull(page.Find("#plugin-confirm-install"));
        });
        Assert.Empty(harness.Settings.Plugins);
        Assert.Empty(harness.Catalog.Current.Plugins);
        Assert.False(Directory.Exists(harness.PluginRoot));
    }

    [Fact]
    public async Task Page_DelayedInspection_DoesNotApplyStaleResultAfterPathChanges()
    {
        await using var harness = new PageHarness();
        var pathA = SamplePackage;
        var pathB = Path.Combine(harness.Root, "path-b");
        var expected = await harness.Packages.InspectAsync(pathA);
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<PluginInspection>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.UseGatedInspection((path, cancellationToken) =>
        {
            entered.TrySetResult(path);
            return release.Task.WaitAsync(cancellationToken);
        });

        try
        {
            var page = harness.Render();
            page.Find("#plugin-source-path").Input(pathA);
            var inspectButton = page.Find("#plugin-inspect");
            var inspectionTask = Task.Run(() =>
            {
                inspectButton.Click();
                return true;
            });
            Assert.Equal(pathA, await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            page.WaitForAssertion(() => Assert.True(
                page.Find("#plugin-source-path").HasAttribute("disabled")));

            page.Find("#plugin-source-path").Input(pathB);
            page.WaitForAssertion(() =>
            {
                Assert.Equal(pathB, page.Find("#plugin-source-path").GetAttribute("value"));
                Assert.Empty(page.FindAll("#plugin-inspection"));
                Assert.Empty(page.FindAll("#plugin-confirm-install"));
            });

            release.TrySetResult(expected);
            await inspectionTask.WaitAsync(TimeSpan.FromSeconds(5));
            page.WaitForAssertion(() =>
            {
                Assert.Equal(pathB, page.Find("#plugin-source-path").GetAttribute("value"));
                Assert.Empty(page.FindAll("#plugin-inspection"));
                Assert.Empty(page.FindAll("#plugin-confirm-install"));
                Assert.False(page.Find("#plugin-source-path").HasAttribute("disabled"));
            });
            Assert.Empty(harness.Settings.Plugins);
            Assert.Empty(harness.Catalog.Current.Plugins);
        }
        finally
        {
            release.TrySetResult(expected);
            harness.ClearGatedInspection();
        }
    }

    [Fact]
    public async Task Page_Inspection_ConfirmationIsRequiredBeforeInstallAndUpdate()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();
        page.Find("#plugin-source-path").Input(SamplePackage);
        page.Find("#plugin-inspect").Click();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#plugin-confirm-install")));

        Assert.Empty(harness.Settings.Plugins);
        Assert.Empty(harness.Catalog.Current.Tools);
        Assert.False(Directory.Exists(harness.PluginRoot));

        page.Find("#plugin-confirm-install").Click();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("Đã cài đặt", page.Find("#plugin-status").TextContent, StringComparison.Ordinal);
            Assert.Contains(PluginId, page.Find("#plugin-status").TextContent, StringComparison.Ordinal);
        });
        var state = Assert.Single(harness.Settings.Plugins);
        Assert.True(state.Enabled);
        Assert.Equal(PluginId, state.Id);
        Assert.Single(harness.Catalog.Current.Handlers);
        Assert.Single(harness.Catalog.Current.NodeSchemas);
        Assert.Equal(2, harness.Catalog.Current.Tools.Count);
    }

    [Fact]
    public async Task Page_Update_RequiresFreshConfirmationAndShowsUpdatedStatus()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();
        await harness.InstallAsync(page);
        var source = harness.CopySamplePackage();
        await EditManifestAsync(source, manifest => manifest["version"] = "2.0.0");

        page.Find("#plugin-source-path").Input(source);
        page.Find("#plugin-inspect").Click();
        page.WaitForAssertion(() => Assert.Contains("2.0.0", page.Find("#plugin-inspection").TextContent, StringComparison.Ordinal));
        Assert.Equal("1.0.0", Assert.Single(harness.Settings.Plugins).Version);

        page.Find("#plugin-confirm-install").Click();

        page.WaitForAssertion(
            () => Assert.Contains("Đã cập nhật", page.Find("#plugin-status").TextContent, StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        Assert.Equal("2.0.0", Assert.Single(harness.Settings.Plugins).Version);
        Assert.Equal("2.0.0", harness.Catalog.Current.Plugins[PluginId].Version);
    }



    [Fact]
    public async Task Page_Disable_ShowsObservedStatusAndPersistsDisabledState()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();
        await harness.InstallAsync(page);

        page.Find("[data-plugin-action='disable']").Click();

        page.WaitForAssertion(() => Assert.Contains("Đã tắt", page.Find("#plugin-status").TextContent, StringComparison.Ordinal));
        Assert.False(Assert.Single(harness.Settings.Plugins).Enabled);
        Assert.Equal(PluginStatus.Unloaded, harness.Catalog.Current.Plugins[PluginId].Status);
    }

    [Fact]
    public async Task Page_UninstallCleanupPending_IsReportedAndRetryCanComplete()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();
        await harness.InstallAsync(page);
        var installPath = Path.Combine(
            Path.GetDirectoryName(harness.SettingsPath)!,
            Assert.Single(harness.Settings.Plugins).InstallPath.Replace('/', Path.DirectorySeparatorChar));
        using var lockHandle = new FileStream(
            Path.Combine(installPath, "Sample.CfNote.deps.json"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.None);

        page.Find("[data-plugin-action='uninstall']").Click();

        page.WaitForAssertion(() =>
        {
            Assert.Contains("chưa dọn dẹp xong", page.Find("#plugin-status").TextContent, StringComparison.Ordinal);
            Assert.Contains("thử lại", page.Find("#plugin-status").TextContent, StringComparison.Ordinal);
        });
        Assert.False(Assert.Single(harness.Settings.Plugins).Enabled);
        Assert.True(Directory.Exists(installPath));

        lockHandle.Dispose();
        page.Find("[data-plugin-action='uninstall']").Click();

        page.WaitForAssertion(() => Assert.Contains("Đã gỡ", page.Find("#plugin-status").TextContent, StringComparison.Ordinal));
        Assert.Empty(harness.Settings.Plugins);
        Assert.False(Directory.Exists(installPath));
    }

    [Fact]
    public async Task Page_InvalidLocalPath_ShowsSanitizedStableErrorWithoutLeakingPath()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();
        var missing = Path.Combine(harness.Root, "secret-source-path", "missing");

        page.Find("#plugin-source-path").Input(missing);
        page.Find("#plugin-inspect").Click();

        page.WaitForAssertion(() =>
        {
            var error = page.Find("#plugin-error").TextContent;
            Assert.Contains("plugin_manifest_invalid", error, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-source-path", error, StringComparison.Ordinal);
            Assert.DoesNotContain(missing, error, StringComparison.Ordinal);
        });
        Assert.Empty(harness.Settings.Plugins);
    }

    [Fact]
    public async Task Page_RelativePath_IsRejectedBeforeInspection()
    {
        await using var harness = new PageHarness();
        var page = harness.Render();

        page.Find("#plugin-source-path").Input("relative/plugin");
        page.Find("#plugin-inspect").Click();

        page.WaitForAssertion(() => Assert.Contains(
            "plugin_path_invalid", page.Find("#plugin-error").TextContent, StringComparison.Ordinal));
        Assert.Empty(harness.Settings.Plugins);
        Assert.False(Directory.Exists(harness.PluginRoot));
    }

    private static async Task EditManifestAsync(string package, Action<JsonObject> edit)
    {
        var path = Path.Combine(package, "plugin.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        edit(manifest);
        await File.WriteAllTextAsync(path, manifest.ToJsonString());
    }

    private sealed class PageHarness : IAsyncDisposable
    {
        public PageHarness()
        {
            Root = Path.Combine(Path.GetTempPath(), "cf-settings-plugins-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            SettingsPath = Path.Combine(Root, "settings.json");
            Settings = AppSettings.Load(SettingsPath);
            Catalog = new PluginCatalog(TimeSpan.FromSeconds(2));
            Packages = new PluginPackageStore(Settings, Catalog);
            Context = new BunitContext();
            Context.Services.AddSingleton(Settings);
            Context.Services.AddSingleton(Catalog);
            Context.Services.AddSingleton(Packages);
        }

        public string Root { get; }
        public string SettingsPath { get; }
        public string PluginRoot => Path.Combine(Root, "plugins");
        public AppSettings Settings { get; }
        public PluginCatalog Catalog { get; }
        public PluginPackageStore Packages { get; }
        public BunitContext Context { get; }

        public IRenderedComponent<Settings> Render() => Context.Render<Settings>();

        public void UseGatedInspection(Func<string, CancellationToken, Task<PluginInspection>> inspect)
        {
            GatedSettings.Inspect = inspect;
            Context.ComponentFactories.Add<Settings, GatedSettings>();
        }

        public void ClearGatedInspection() => GatedSettings.Inspect = null;

        public string CopySamplePackage()
        {
            var destination = Path.Combine(Root, "source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(SamplePackage))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            return destination;
        }

        public async Task InstallAsync(IRenderedComponent<Settings> page)
        {
            page.Find("#plugin-source-path").Input(SamplePackage);
            page.Find("#plugin-inspect").Click();
            page.WaitForAssertion(() => Assert.NotNull(page.Find("#plugin-confirm-install")));
            page.Find("#plugin-confirm-install").Click();
            page.WaitForAssertion(() => Assert.Contains(
                "Đã cài đặt", page.Find("#plugin-status").TextContent, StringComparison.Ordinal));
        }

        internal sealed class GatedSettings : Settings
        {
            internal static Func<string, CancellationToken, Task<PluginInspection>>? Inspect { get; set; }

            protected override Task<PluginInspection> InspectPackageAsync(
                string sourceDirectory,
                CancellationToken cancellationToken) =>
                (Inspect ?? throw new InvalidOperationException("inspection_gate_missing"))(
                    sourceDirectory,
                    cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            Context.Dispose();
            foreach (var descriptor in Catalog.Current.Plugins.Values.ToArray())
            {
                try
                {
                    _ = await Catalog.UnloadAsync(descriptor.Id)
                        .WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
                {
                }
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                try
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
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