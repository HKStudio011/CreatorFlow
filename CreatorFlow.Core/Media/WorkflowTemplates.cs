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
                .FirstOrDefault(id => id is not null && PromptInputName(root[id]) is not null);

            encoderId ??= root.FirstOrDefault(node => PromptInputName(node.Value) is not null).Key;
            if (encoderId is null)
                throw new InvalidOperationException("Workflow does not contain a supported prompt encoder node.");

            root[encoderId]!["inputs"]![PromptInputName(root[encoderId])!] = prompt;
            return JsonDocument.Parse(root.ToJsonString());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (string.Equals(workflowName, "text2img", StringComparison.OrdinalIgnoreCase))
                return DefaultTextToImage(prompt);
            throw;
        }
    }

    private static string? PromptInputName(JsonNode? node) => node?["class_type"]?.GetValue<string>() switch
    {
        "CLIPTextEncode" => "text",
        "TextEncodeQwenImage21" => "prompt",
        _ => null,
    };

    /// <summary>Built-in Qwen Image 2.1 text2img workflow (25 steps, cfg 1, euler/simple).</summary>
    public static JsonDocument DefaultTextToImage(string prompt)
    {
        var json = $$"""
        {
          "1": {
            "class_type": "UNETLoader",
            "inputs": {
              "unet_name": "qwen_image_2.1_int8_convrot.safetensors",
              "weight_dtype": "default"
            }
          },
          "2": {
            "class_type": "CLIPLoader",
            "inputs": {
              "clip_name": "qwen3.5_9b_qwen_image_2.1_pe_t2i.int8_convrot.safetensors",
              "type": "qwen_image"
            }
          },
          "3": {
            "class_type": "VAELoader",
            "inputs": { "vae_name": "qwen_image_2.1_vae_bf16.safetensors" }
          },
          "4": {
            "class_type": "TextEncodeQwenImage21",
            "inputs": {
              "clip": ["2", 0],
              "prompt": {{JsonSerializer.Serialize(prompt)}},
              "negative_prompt": "",
              "resolution": 1024
            }
          },
          "5": {
            "class_type": "KSampler",
            "inputs": {
              "seed": 42,
              "steps": 25,
              "cfg": 1.0,
              "sampler_name": "euler",
              "scheduler": "simple",
              "denoise": 1.0,
              "model": ["1", 0],
              "positive": ["4", 0],
              "negative": ["4", 1],
              "latent_image": ["4", 2]
            }
          },
          "6": {
            "class_type": "VAEDecode",
            "inputs": { "samples": ["5", 0], "vae": ["3", 0] }
          },
          "7": {
            "class_type": "SaveImage",
            "inputs": { "filename_prefix": "CreatorFlow_Qwen21", "images": ["6", 0] }
          }
        }
        """;

        return JsonDocument.Parse(json);
    }
}
