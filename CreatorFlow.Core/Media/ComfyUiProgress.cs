using System.Text.Json;

namespace CreatorFlow.Core.Media;

/// <summary>Effect of a ComfyUI WebSocket message on a tracked task.</summary>
public enum ComfyUiProgressResult
{
    /// <summary>The message is unrelated or carries no task state change.</summary>
    None,

    /// <summary>The task was updated and should be persisted.</summary>
    Updated,

    /// <summary>Generation completed successfully.</summary>
    Completed,

    /// <summary>Generation failed.</summary>
    Failed,
}

/// <summary>Applies ComfyUI WebSocket messages to the matching <see cref="MediaTask"/>.</summary>
public static class ComfyUiProgress
{
    /// <summary>
    /// Updates <paramref name="task"/> from a JSON text message. Queue status,
    /// messages for other prompts, and unknown message types are ignored.
    /// </summary>
    public static ComfyUiProgressResult Apply(MediaTask task, string json)
    {
        ArgumentNullException.ThrowIfNull(task);
        using var document = JsonDocument.Parse(json);
        var message = document.RootElement;
        if (!message.TryGetProperty("type", out var typeElement)
            || !message.TryGetProperty("data", out var data)
            || !data.TryGetProperty("prompt_id", out var promptIdElement)
            || promptIdElement.ValueKind != JsonValueKind.String
            || promptIdElement.GetString() != task.PromptId)
        {
            return ComfyUiProgressResult.None;
        }

        switch (typeElement.GetString())
        {
            case "executing":
                task.Status = MediaTaskStatus.Running;
                return ComfyUiProgressResult.Updated;

            case "progress":
                task.ProgressValue = data.GetProperty("value").GetInt32();
                task.ProgressMax = data.GetProperty("max").GetInt32();
                return ComfyUiProgressResult.Updated;

            case "execution_success":
                task.Status = MediaTaskStatus.Done;
                return ComfyUiProgressResult.Completed;

            case "execution_error":
                task.Status = MediaTaskStatus.Error;
                task.ErrorMessage = data.TryGetProperty("exception_message", out var reason)
                    ? reason.GetString()
                    : data.ToString();
                return ComfyUiProgressResult.Failed;

            default:
                return ComfyUiProgressResult.None;
        }
    }
}
