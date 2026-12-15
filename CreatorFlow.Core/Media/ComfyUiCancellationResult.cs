namespace CreatorFlow.Core.Media;

/// <summary>Result of cancelling a ComfyUI prompt.</summary>
public enum ComfyUiCancellationResult
{
    /// <summary>The prompt was cancelled and is no longer present in the queue.</summary>
    Confirmed,

    /// <summary>The prompt was already absent from the queue.</summary>
    AlreadyCompleted,
}
