using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.Media;

/// <summary>
/// Loads workflow templates for ComfyUI from the project's
/// <c>assets/workflows/</c> folder, with a built-in text2img fallback so a
/// first generation works even before the user exports one.
/// </summary>
public static class WorkflowTemplates
{
    /// <summary>
    /// Loads <c>assets/workflows/&lt;workflowName&gt;.json</c>, or the built-in
    /// text2img template when the file does not exist. The prompt is injected
    /// into the CLIPTextEncode node referenced by a sampler's positive input.
    /// </summary>
    public static async Task<JsonDocument> LoadAsync(IWorkspaceFiles files, string workflowName, string prompt)
    {
        ArgumentNullException.ThrowIfNull(files);

        try
        {
            var json = await files.ReadTextAsync($"assets/workflows/{workflowName}.json").ConfigureAwait(false);
            var root = JsonNode.Parse(json) as JsonObject
                ?? throw new JsonException("ComfyUI workflow must be a JSON object.");

            var encoderId = root
                .Select(node => node.Value?["inputs"]?["positive"]?[0])
                .OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var id) ? id : null)
                .FirstOrDefault(id => id is not null && root[id]?["class_type"]?.GetValue<string>() == "CLIPTextEncode");

            encoderId ??= root.FirstOrDefault(node =>
                node.Value?["class_type"]?.GetValue<string>() == "CLIPTextEncode").Key;
            if (encoderId is null)
                throw new InvalidOperationException("Workflow does not contain a CLIPTextEncode node for the prompt.");

            root[encoderId]!["inputs"]!["text"] = prompt;
            return JsonDocument.Parse(root.ToJsonString());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (string.Equals(workflowName, "text2img", StringComparison.OrdinalIgnoreCase))
                return DefaultTextToImage(prompt);
            throw;
        }
    }

    /// <summary>Built-in text2img workflow (KSampler + VAEDecode + SaveImage) with the given positive prompt.</summary>
    public static JsonDocument DefaultTextToImage(string prompt)
    {
        var json = $$"""
        {
          "3": {
            "class_type": "KSampler",
            "inputs": {
              "seed": 42,
              "steps": 28,
              "cfg": 6.5,
              "sampler_name": "euler",
              "scheduler": "normal",
              "denoise": 1.0,
              "model": ["4", 0],
              "positive": ["6", 0],
              "negative": ["7", 0],
              "latent_image": ["5", 0]
            }
          },
          "4": {
            "class_type": "CheckpointLoaderSimple",
            "inputs": { "ckpt_name": "sdxl-base-1.0.safetensors" }
          },
          "5": {
            "class_type": "EmptyLatentImage",
            "inputs": { "width": 1024, "height": 1024, "batch_size": 1 }
          },
          "6": {
            "class_type": "CLIPTextEncode",
            "inputs": { "text": {{JsonSerializer.Serialize(prompt)}}, "clip": ["4", 1] }
          },
          "7": {
            "class_type": "CLIPTextEncode",
            "inputs": { "text": "", "clip": ["4", 1] }
          },
          "8": {
            "class_type": "VAEDecode",
            "inputs": { "samples": ["3", 0], "vae": ["4", 2] }
          },
          "9": {
            "class_type": "SaveImage",
            "inputs": { "filename_prefix": "CreatorFlow", "images": ["8", 0] }
          }
        }
        """;

        return JsonDocument.Parse(json);
    }
}
