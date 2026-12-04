using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class AppSettingsTests
{
    private static (string Path, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return (Path.Combine(root, "settings.json"), root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void SaveThenLoad_RoundtripsValues()
    {
        var (path, root) = Create();
        try
        {
            var settings = AppSettings.Load(path); // defaults when missing
            Assert.Equal("http://localhost:1234/v1", settings.LlmBaseUrl);
            Assert.Equal("ffmpeg", settings.FFmpegPath);
            Assert.Equal("ffprobe", settings.FFprobePath);

            settings.LlmBaseUrl = "http://localhost:8000";
            settings.LlmApiKey = "sk-test";
            settings.ComfyUiUrl = "http://127.0.0.1:9999";
            settings.FFmpegPath = @"C:\Media Tools\ffmpeg.exe";
            settings.FFprobePath = @"C:\Media Tools\ffprobe.exe";
            settings.Save();

            var loaded = AppSettings.Load(path);
            Assert.Equal("http://localhost:8000", loaded.LlmBaseUrl);
            Assert.Equal("sk-test", loaded.LlmApiKey);
            Assert.Equal("http://127.0.0.1:9999", loaded.ComfyUiUrl);
            Assert.Equal("vi", loaded.Language);
            Assert.Equal(@"C:\Media Tools\ffmpeg.exe", loaded.FFmpegPath);
            Assert.Equal(@"C:\Media Tools\ffprobe.exe", loaded.FFprobePath);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_OverwritesWholeFile_NoTempLeftovers()
    {
        var (path, root) = Create();
        try
        {
            var settings = AppSettings.Load(path);
            settings.LlmBaseUrl = "http://one";
            settings.Save();
            settings.LlmBaseUrl = "http://two";
            settings.Save();

            Assert.Equal("http://two", AppSettings.Load(path).LlmBaseUrl);
            Assert.Single(Directory.GetFiles(root));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Load_BrokenJson_ThrowsJsonException()
    {
        var (path, root) = Create();
        try
        {
            File.WriteAllText(path, "{not valid json");
            Assert.Throws<System.Text.Json.JsonException>(() => AppSettings.Load(path));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void LoadOrDefault_BrokenJson_ReturnsDefaults_WithError_AndFileUnchanged()
    {
        var (path, root) = Create();
        try
        {
            const string broken = "{not valid json";
            File.WriteAllText(path, broken);

            var settings = AppSettings.LoadOrDefault(path);

            Assert.Equal("http://localhost:1234/v1", settings.LlmBaseUrl);
            Assert.NotNull(settings.LoadError);
            Assert.Equal(broken, File.ReadAllText(path)); // broken file kept for user recovery
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_WritesCamelCaseJson_AndOmitsSettingsPath()
    {
        var (path, root) = Create();
        try
        {
            var settings = AppSettings.Load(path);
            settings.LlmBaseUrl = "http://localhost:8000";
            settings.Save();

            var raw = File.ReadAllText(path);
            Assert.Contains("\"llmBaseUrl\"", raw);
            Assert.Contains("\"comfyUiUrl\"", raw);
            Assert.DoesNotContain("SettingsPath", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LlmBaseUrl\"", raw); // not PascalCase
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_ReplacesWholeFile_NoLeftoverFields()
    {
        var (path, root) = Create();
        try
        {
            // Seed a file with an extra field that the model does not know.
            File.WriteAllText(path, "{ \"llmBaseUrl\": \"http://old\", \"obsoleteField\": 123 }");

            var settings = AppSettings.Load(path);
            settings.Save();

            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("obsoleteField", raw);
        }
        finally { Cleanup(root); }
    }
}
