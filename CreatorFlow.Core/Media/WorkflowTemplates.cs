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

    /// <summary>
    /// Creates a server-owned built-in graph for one of the four external generation modes.
    /// Project workflow files are never read. Input modes require the provider-uploaded image name.
    /// </summary>
    public static JsonDocument CreateBuiltIn(string workflowName, string prompt, string? inputImageName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        return (workflowName?.ToLowerInvariant(), inputImageName is null) switch
        {
            ("text2img", true) => DefaultTextToImage(prompt),
            ("img2img", false) => DefaultImageToImage(prompt, inputImageName!),
            ("text2video", true) => DefaultTextToVideo(prompt),
            ("img2video", false) => DefaultImageToVideo(prompt, inputImageName!),
            _ => throw new ArgumentException("Workflow and input mode do not match a built-in generation mode.", nameof(workflowName)),
        };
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

    private static JsonDocument DefaultImageToImage(string prompt, string inputImageName)
    {
        if (string.IsNullOrWhiteSpace(inputImageName))
            throw new ArgumentException("An uploaded input image is required.", nameof(inputImageName));
        using var textToImage = DefaultTextToImage(prompt);
        var root = JsonNode.Parse(textToImage.RootElement.GetRawText())!.AsObject();
        root["8"] = new JsonObject
        {
            ["class_type"] = "LoadImage",
            ["inputs"] = new JsonObject { ["image"] = inputImageName },
        };
        root["9"] = new JsonObject
        {
            ["class_type"] = "VAEEncode",
            ["inputs"] = new JsonObject
            {
                ["pixels"] = new JsonArray("8", 0),
                ["vae"] = new JsonArray("3", 0),
            },
        };
        root["5"]!["inputs"]!["latent_image"] = new JsonArray("9", 0);
        root["5"]!["inputs"]!["denoise"] = 0.65;
        return JsonDocument.Parse(root.ToJsonString());
    }

    private static JsonDocument DefaultTextToVideo(string prompt)
    {
        var json = $$"""
        {
          "1": {
            "class_type": "UNETLoader",
            "inputs": { "unet_name": "wan2.1_t2v_1.3B_bf16.safetensors", "weight_dtype": "default" }
          },
          "2": {
            "class_type": "CLIPLoader",
            "inputs": { "clip_name": "umt5_xxl_fp8_e4m3fn_scaled.safetensors", "type": "wan", "device": "default" }
          },
          "3": {
            "class_type": "VAELoader",
            "inputs": { "vae_name": "wan_2.1_vae.safetensors" }
          },
          "4": {
            "class_type": "CLIPTextEncode",
            "inputs": { "clip": ["2", 0], "text": {{JsonSerializer.Serialize(prompt)}} }
          },
          "5": {
            "class_type": "CLIPTextEncode",
            "inputs": { "clip": ["2", 0], "text": "" }
          },
          "6": {
            "class_type": "EmptyHunyuanLatentVideo",
            "inputs": { "width": 832, "height": 480, "length": 33, "batch_size": 1 }
          },
          "7": {
            "class_type": "ModelSamplingSD3",
            "inputs": { "model": ["1", 0], "shift": 8 }
          },
          "8": {
            "class_type": "KSampler",
            "inputs": {
              "seed": 42, "steps": 30, "cfg": 6, "sampler_name": "uni_pc", "scheduler": "simple", "denoise": 1,
              "model": ["7", 0], "positive": ["4", 0], "negative": ["5", 0], "latent_image": ["6", 0]
            }
          },
          "9": {
            "class_type": "VAEDecode",
            "inputs": { "samples": ["8", 0], "vae": ["3", 0] }
          },
          "10": {
            "class_type": "SaveAnimatedWEBP",
            "inputs": {
              "filename_prefix": "CreatorFlow_WanT2V", "images": ["9", 0],
              "fps": 16, "lossless": false, "quality": 90, "method": "default"
            }
          }
        }
        """;
        return JsonDocument.Parse(json);
    }

    private static JsonDocument DefaultImageToVideo(string prompt, string inputImageName)
    {
        if (string.IsNullOrWhiteSpace(inputImageName))
            throw new ArgumentException("An uploaded input image is required.", nameof(inputImageName));
        var json = $$"""
        {
          "1": {
            "class_type": "UNETLoader",
            "inputs": { "unet_name": "wan2.1_i2v_480p_14B_bf16.safetensors", "weight_dtype": "default" }
          },
          "2": {
            "class_type": "CLIPLoader",
            "inputs": { "clip_name": "umt5_xxl_fp8_e4m3fn_scaled.safetensors", "type": "wan", "device": "default" }
          },
          "3": {
            "class_type": "VAELoader",
            "inputs": { "vae_name": "wan_2.1_vae.safetensors" }
          },
          "4": {
            "class_type": "CLIPTextEncode",
            "inputs": { "clip": ["2", 0], "text": {{JsonSerializer.Serialize(prompt)}} }
          },
          "5": {
            "class_type": "CLIPTextEncode",
            "inputs": { "clip": ["2", 0], "text": "" }
          },
          "6": {
            "class_type": "LoadImage",
            "inputs": { "image": {{JsonSerializer.Serialize(inputImageName)}} }
          },
          "7": {
            "class_type": "CLIPVisionLoader",
            "inputs": { "clip_name": "clip_vision_h.safetensors" }
          },
          "8": {
            "class_type": "CLIPVisionEncode",
            "inputs": { "clip_vision": ["7", 0], "image": ["6", 0], "crop": "none" }
          },
          "9": {
            "class_type": "WanImageToVideo",
            "inputs": {
              "positive": ["4", 0], "negative": ["5", 0], "vae": ["3", 0],
              "clip_vision_output": ["8", 0], "start_image": ["6", 0],
              "width": 832, "height": 480, "length": 33, "batch_size": 1
            }
          },
          "10": {
            "class_type": "ModelSamplingSD3",
            "inputs": { "model": ["1", 0], "shift": 8 }
          },
          "11": {
            "class_type": "KSampler",
            "inputs": {
              "seed": 42, "steps": 30, "cfg": 6, "sampler_name": "uni_pc", "scheduler": "simple", "denoise": 1,
              "model": ["10", 0], "positive": ["9", 0], "negative": ["9", 1], "latent_image": ["9", 2]
            }
          },
          "12": {
            "class_type": "VAEDecode",
            "inputs": { "samples": ["11", 0], "vae": ["3", 0] }
          },
          "13": {
            "class_type": "SaveAnimatedWEBP",
            "inputs": {
              "filename_prefix": "CreatorFlow_WanI2V", "images": ["12", 0],
              "fps": 16, "lossless": false, "quality": 90, "method": "default"
            }
          }
        }
        """;
        return JsonDocument.Parse(json);
    }
}
