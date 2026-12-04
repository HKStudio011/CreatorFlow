using CreatorFlow.Core.Media;

namespace CreatorFlow.Test;

public class ComfyUiProgressTests
{
    [Fact]
    public void Apply_IgnoresQueueStatusAndOtherPrompts()
    {
        var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Running };

        var status = ComfyUiProgress.Apply(task,
            "{\"type\":\"status\",\"data\":{\"status\":{\"exec_info\":{\"queue_remaining\":1}}}}");
        var other = ComfyUiProgress.Apply(task,
            "{\"type\":\"progress\",\"data\":{\"prompt_id\":\"other\",\"value\":4,\"max\":10}}");

        Assert.Equal(ComfyUiProgressResult.None, status);
        Assert.Equal(ComfyUiProgressResult.None, other);
        Assert.Null(task.ProgressValue);
        Assert.Equal(MediaTaskStatus.Running, task.Status);
    }

    [Fact]
    public void Apply_ProgressAndSuccess_UpdateMatchingTask()
    {
        var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Running };

        var progress = ComfyUiProgress.Apply(task,
            "{\"type\":\"progress\",\"data\":{\"prompt_id\":\"abc-123\",\"value\":4,\"max\":10}}");
        var success = ComfyUiProgress.Apply(task,
            "{\"type\":\"execution_success\",\"data\":{\"prompt_id\":\"abc-123\"}}");

        Assert.Equal(ComfyUiProgressResult.Updated, progress);
        Assert.Equal(4, task.ProgressValue);
        Assert.Equal(10, task.ProgressMax);
        Assert.Equal(ComfyUiProgressResult.Completed, success);
        Assert.Equal(MediaTaskStatus.Done, task.Status);
    }

    [Fact]
    public void Apply_ExecutionError_PreservesServerReason()
    {
        var task = new MediaTask { PromptId = "abc-123", Status = MediaTaskStatus.Running };

        var result = ComfyUiProgress.Apply(task,
            "{\"type\":\"execution_error\",\"data\":{\"prompt_id\":\"abc-123\",\"exception_message\":\"CUDA out of memory\"}}");

        Assert.Equal(ComfyUiProgressResult.Failed, result);
        Assert.Equal(MediaTaskStatus.Error, task.Status);
        Assert.Equal("CUDA out of memory", task.ErrorMessage);
    }
}
