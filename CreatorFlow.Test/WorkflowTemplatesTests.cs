using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class WorkflowTemplatesTests
{
    [Fact]
    public async Task LoadAsync_MissingVideoWorkflow_DoesNotUseImageFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            await files.MkdirAsync("assets");
            await files.MkdirAsync("assets/workflows");

            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                WorkflowTemplates.LoadAsync(files, "text2video", "một đoạn phim"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAsync_CustomWorkflow_InjectsPromptIntoPositiveEncoder()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            await files.MkdirAsync("assets");
            await files.MkdirAsync("assets/workflows");
            await files.WriteAsync("assets/workflows/story.json", """
            {
              "3": { "class_type": "KSampler", "inputs": { "positive": ["15", 0], "negative": ["16", 0] } },
              "15": { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
              "16": { "class_type": "CLIPTextEncode", "inputs": { "text": "keep negative" } }
            }
            """);

            using var workflow = await WorkflowTemplates.LoadAsync(files, "story", "cô gái bên cửa sổ");

            Assert.Equal("cô gái bên cửa sổ",
                workflow.RootElement.GetProperty("15").GetProperty("inputs").GetProperty("text").GetString());
            Assert.Equal("keep negative",
                workflow.RootElement.GetProperty("16").GetProperty("inputs").GetProperty("text").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
