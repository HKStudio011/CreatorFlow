using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class SettingsServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _settingsPath;

    public SettingsServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cf-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _settingsPath = Path.Combine(_root, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Load_MissingFile_ReturnsDefaults()
    {
        var service = new SettingsService(_settingsPath);
        await service.Load();

        Assert.Equal("vi", service.Current.Language);
        Assert.Empty(service.Current.Providers);
    }

    [Fact]
    public async Task Save_ThenLoad_Roundtrips()
    {
        var service = new SettingsService(_settingsPath);
        service.Current.Language = "en";
        service.Current.Providers.Add(new ProviderConfig
        {
            Id = "unsloth",
            Kind = "openai-compatible",
            BaseUrl = "http://localhost:8000",
            ApiKey = "sk-test",
        });
        await service.Save();

        var reloaded = new SettingsService(_settingsPath);
        await reloaded.Load();

        Assert.Equal("en", reloaded.Current.Language);
        var provider = Assert.Single(reloaded.Current.Providers);
        Assert.Equal("unsloth", provider.Id);
        Assert.Equal("openai-compatible", provider.Kind);
        Assert.Equal("http://localhost:8000", provider.BaseUrl);
        Assert.Equal("sk-test", provider.ApiKey);
    }

    [Fact]
    public async Task Load_CorruptFile_ReturnsDefaults_AndRenamesCorruptFile()
    {
        await File.WriteAllTextAsync(_settingsPath, "{ not-valid-json ");

        var service = new SettingsService(_settingsPath);
        await service.Load();

        Assert.Equal("vi", service.Current.Language);
        Assert.False(File.Exists(_settingsPath));
        Assert.Single(Directory.GetFiles(_root, "settings.corrupt-*"));
    }

    [Fact]
    public async Task Save_IsFullOverwrite_NotMerge()
    {
        var service = new SettingsService(_settingsPath);
        service.Current.Providers.Add(new ProviderConfig { Id = "a", Kind = "k", BaseUrl = "u" });
        await service.Save();

        service.Current.Providers.Clear();
        await service.Save();

        var reloaded = new SettingsService(_settingsPath);
        await reloaded.Load();
        Assert.Empty(reloaded.Current.Providers);
    }
}
