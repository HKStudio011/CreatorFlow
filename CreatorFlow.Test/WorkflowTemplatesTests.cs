using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class WorkflowTemplatesTests
{
    [Fact]
    public void DefaultTextToImage_UsesQwenImage21ModelsAndGraph()
    {
        using var workflow = WorkflowTemplates.DefaultTextToImage("một con mèo trên mái nhà");
        var root = workflow.RootElement;

        Assert.True(root.TryGetProperty("1", out var unet));
        Assert.Equal("UNETLoader", unet.GetProperty("class_type").GetString());
        Assert.Equal("qwen_image_2.1_int8_convrot.safetensors",
            unet.GetProperty("inputs").GetProperty("unet_name").GetString());
        Assert.Equal("qwen3.5_9b_qwen_image_2.1_pe_t2i.int8_convrot.safetensors",
            root.GetProperty("2").GetProperty("inputs").GetProperty("clip_name").GetString());
        Assert.Equal("qwen_image",
            root.GetProperty("2").GetProperty("inputs").GetProperty("type").GetString());
        Assert.Equal("qwen_image_2.1_vae_bf16.safetensors",
            root.GetProperty("3").GetProperty("inputs").GetProperty("vae_name").GetString());
        Assert.Equal("một con mèo trên mái nhà",
            root.GetProperty("4").GetProperty("inputs").GetProperty("prompt").GetString());
        Assert.Equal(25, root.GetProperty("5").GetProperty("inputs").GetProperty("steps").GetInt32());
        Assert.Equal(1, root.GetProperty("5").GetProperty("inputs").GetProperty("cfg").GetDouble());
        Assert.Equal("4", root.GetProperty("5").GetProperty("inputs").GetProperty("latent_image")[0].GetString());
    }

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
    public async Task LoadAsync_CustomQwenWorkflow_InjectsPromptField()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new WorkspaceFiles(root);
            await files.MkdirAsync("assets");
            await files.MkdirAsync("assets/workflows");
            await files.WriteAsync("assets/workflows/text2img.json", """
            {
              "5": { "class_type": "KSampler", "inputs": { "positive": ["4", 0], "negative": ["4", 1], "latent_image": ["4", 2] } },
              "4": { "class_type": "TextEncodeQwenImage21", "inputs": { "prompt": "old prompt", "negative_prompt": "keep negative", "resolution": 1024 } }
            }
            """);

            using var workflow = await WorkflowTemplates.LoadAsync(files, "text2img", "phố cổ sau cơn mưa");

            Assert.Equal("phố cổ sau cơn mưa",
                workflow.RootElement.GetProperty("4").GetProperty("inputs").GetProperty("prompt").GetString());
            Assert.Equal("keep negative",
                workflow.RootElement.GetProperty("4").GetProperty("inputs").GetProperty("negative_prompt").GetString());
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
