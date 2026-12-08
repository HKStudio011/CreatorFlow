using System.Collections.Concurrent;
using System.Diagnostics;
using CreatorFlow.Core.Mcp;

namespace CreatorFlow.Test.Mcp;

public class McpShutdownCoordinatorTests
{
    [Fact]
    public async Task ShutdownAsync_StopsAutomationBeforeMcpAndRunsOnce()
    {
        var events = new ConcurrentQueue<string>();
        var releaseAutomation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new McpShutdownCoordinator(
            stopAutomation: async () =>
            {
                events.Enqueue("automation:start");
                await releaseAutomation.Task;
                events.Enqueue("automation:stop");
            },
            disposeConnections: () =>
            {
                events.Enqueue("mcp:dispose");
                return ValueTask.CompletedTask;
            });

        var first = coordinator.ShutdownAsync();
        var second = coordinator.ShutdownAsync();

        Assert.Same(first, second);
        Assert.Equal(["automation:start"], events);
        releaseAutomation.SetResult();
        await first;
        coordinator.ShutdownAtProcessExit(TimeSpan.FromSeconds(1));

        Assert.Equal(["automation:start", "automation:stop", "mcp:dispose"], events);
    }

    [Fact]
    public async Task ShutdownAsync_AutomationFailureStillDisposesMcpOnce()
    {
        var connectionDisposals = 0;
        var coordinator = new McpShutdownCoordinator(
            stopAutomation: () => new ValueTask(Task.FromException(new InvalidOperationException("Automation failed."))),
            disposeConnections: () =>
            {
                connectionDisposals++;
                return ValueTask.CompletedTask;
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ShutdownAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ShutdownAsync());

        Assert.Equal(1, connectionDisposals);
    }

    [Fact]
    public async Task ShutdownAtProcessExit_ReturnsWithinBoundAndPreservesShutdownContinuation()
    {
        var releaseAutomation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionDisposals = 0;
        var coordinator = new McpShutdownCoordinator(
            stopAutomation: () => new ValueTask(releaseAutomation.Task),
            disposeConnections: () =>
            {
                connectionDisposals++;
                return ValueTask.CompletedTask;
            });

        var stopwatch = Stopwatch.StartNew();
        coordinator.ShutdownAtProcessExit(TimeSpan.FromMilliseconds(50));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Process exit waited {stopwatch.Elapsed}.");
        Assert.Equal(0, connectionDisposals);

        releaseAutomation.SetResult();
        await coordinator.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(1, connectionDisposals);
    }
}
