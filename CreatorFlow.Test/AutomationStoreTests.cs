using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class AutomationStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    private static (AutomationStore Automations, AutomationRunStore Runs, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-automations-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var files = new WorkspaceFiles(root);
        return (new AutomationStore(files), new AutomationRunStore(files), root);
    }

    private static AutomationDefinition CreateDefinition() => new()
    {
        Id = "automation-1",
        Name = "Nightly summary",
        OwnerSessionId = "owner-1",
        SkillId = "skill-1",
        Task = "Summarize the canvas",
        ScheduleType = AutomationScheduleType.Once,
        AtUtc = Now.AddMinutes(5),
    };

    private static AutomationRun CreateRun(string automationId = "automation-1") => new()
    {
        Id = "run-1",
        AutomationId = automationId,
        OwnerSessionId = "owner-1",
        SessionId = "session-1",
        SkillId = "skill-1",
        Trigger = AutomationRunTrigger.Manual,
        Status = AutomationRunStatus.Error,
        Output = "partial output",
        Error = "failure",
        ExcludedTools = ["delegate_task"],
        StartedUtc = Now,
        CompletedUtc = Now.AddSeconds(5),
    };

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void ValidateAndNormalize_OnceAtNowOrPast_Throws(int secondsFromNow)
    {
        var definition = CreateDefinition();
        definition.AtUtc = Now.AddSeconds(secondsFromNow);

        Assert.Throws<ArgumentException>(() =>
            AutomationValidator.ValidateAndNormalize(definition, fallbackTask: null, Now));
    }

    [Fact]
    public void ValidateAndNormalize_FutureOnce_SetsNextRunAndNormalizesFields()
    {
        var definition = CreateDefinition();
        definition.OwnerSessionId = "  owner-1  ";
        definition.SkillId = "  skill-1  ";
        definition.Task = "  Summarize the canvas  ";
        definition.IntervalSeconds = 120;

        var normalized = AutomationValidator.ValidateAndNormalize(definition, fallbackTask: null, Now);

        Assert.Same(definition, normalized);
        Assert.Equal("owner-1", definition.OwnerSessionId);
        Assert.Equal("skill-1", definition.SkillId);
        Assert.Equal("Summarize the canvas", definition.Task);
        Assert.Equal(Now.AddMinutes(5), definition.NextRunUtc);
        Assert.Null(definition.IntervalSeconds);
    }

    [Fact]
    public void ValidateAndNormalize_OnceWithoutAtUtc_Throws()
    {
        var definition = CreateDefinition();
        definition.AtUtc = null;

        Assert.Throws<ArgumentException>(() =>
            AutomationValidator.ValidateAndNormalize(definition, fallbackTask: null, Now));
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public void ValidateAndNormalize_Interval_EnforcesMinimumAndSetsFirstRun(
        int intervalSeconds,
        bool valid)
    {
        var definition = CreateDefinition();
        definition.ScheduleType = AutomationScheduleType.Interval;
        definition.IntervalSeconds = intervalSeconds;

        if (!valid)
        {
            Assert.Throws<ArgumentException>(() =>
                AutomationValidator.ValidateAndNormalize(definition, fallbackTask: null, Now));
            return;
        }

        AutomationValidator.ValidateAndNormalize(definition, fallbackTask: null, Now);

        Assert.Equal(Now.AddSeconds(60), definition.NextRunUtc);
        Assert.Null(definition.AtUtc);
    }

    [Fact]
    public void ValidateAndNormalize_BlankTask_UsesTrimmedFallbackTask()
    {
        var definition = CreateDefinition();
        definition.Task = " \r\n ";

        AutomationValidator.ValidateAndNormalize(definition, "  Use the skill default  ", Now);

        Assert.Equal("Use the skill default", definition.Task);
    }

    [Fact]
    public void ValidateAndNormalize_BlankTaskAndFallback_Throws()
    {
        var definition = CreateDefinition();
        definition.Task = " ";

        Assert.Throws<ArgumentException>(() =>
            AutomationValidator.ValidateAndNormalize(definition, "\t", Now));
    }

    [Theory]
    [InlineData("", "skill-1")]
    [InlineData("owner-1", " ")]
    public void ValidateAndNormalize_MissingOwnerOrSkill_Throws(string ownerSessionId, string skillId)
    {
        var definition = CreateDefinition();
        definition.OwnerSessionId = ownerSessionId;
        definition.SkillId = skillId;

        Assert.Throws<ArgumentException>(() =>
            AutomationValidator.ValidateAndNormalize(definition, fallbackTask: null, Now));
    }

    [Fact]
    public async Task AutomationStore_SaveLoadAndList_RoundtripScheduleStateAtomically()
    {
        var (store, _, root) = Create();
        try
        {
            var definition = CreateDefinition();
            definition.ScheduleType = AutomationScheduleType.Interval;
            definition.AtUtc = null;
            definition.IntervalSeconds = 60;
            definition.Enabled = false;
            definition.NextRunUtc = Now.AddMinutes(1);
            definition.LastRunUtc = Now.AddMinutes(-1);
            definition.CreatedUtc = Now.AddDays(-1);
            definition.UpdatedUtc = Now;

            await store.SaveAsync(definition);
            var loaded = await store.LoadAsync(definition.Id);
            var listed = Assert.Single(await store.ListAsync());

            Assert.Equal(definition.Id, loaded.Id);
            Assert.Equal(definition.Name, loaded.Name);
            Assert.Equal(definition.OwnerSessionId, loaded.OwnerSessionId);
            Assert.Equal(definition.SkillId, loaded.SkillId);
            Assert.Equal(definition.Task, loaded.Task);
            Assert.Equal(AutomationScheduleType.Interval, loaded.ScheduleType);
            Assert.Null(loaded.AtUtc);
            Assert.Equal(60, loaded.IntervalSeconds);
            Assert.False(loaded.Enabled);
            Assert.Equal(definition.NextRunUtc, loaded.NextRunUtc);
            Assert.Equal(definition.LastRunUtc, loaded.LastRunUtc);
            Assert.Equal(definition.CreatedUtc, loaded.CreatedUtc);
            Assert.Equal(definition.UpdatedUtc, loaded.UpdatedUtc);
            Assert.Equal(definition.Id, listed.Id);
            Assert.False(listed.Enabled);
            Assert.Equal(definition.NextRunUtc, listed.NextRunUtc);
            Assert.Equal(definition.LastRunUtc, listed.LastRunUtc);
            Assert.True(File.Exists(Path.Combine(root, "automations", definition.Id + ".json")));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "automations"), "*.tmp"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AutomationStore_MissingDirectory_ReturnsEmptyList()
    {
        var (store, _, root) = Create();
        try
        {
            Assert.Empty(await store.ListAsync());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AutomationRunStore_SaveLoadAndList_PreservesAuditFieldsAndCapsText()
    {
        var (_, store, root) = Create();
        try
        {
            var run = CreateRun();
            run.Output = new string('o', 20_100);
            run.Error = new string('e', 20_200);

            await store.SaveAsync(run);
            var loaded = await store.LoadAsync(run.Id);
            var listed = Assert.Single(await store.ListByAutomationAsync(run.AutomationId));

            Assert.Equal(run.Id, loaded.Id);
            Assert.Equal(run.AutomationId, loaded.AutomationId);
            Assert.Equal(run.OwnerSessionId, loaded.OwnerSessionId);
            Assert.Equal(run.SessionId, loaded.SessionId);
            Assert.Equal(run.SkillId, loaded.SkillId);
            Assert.Equal(AutomationRunTrigger.Manual, loaded.Trigger);
            Assert.Equal(AutomationRunStatus.Error, loaded.Status);
            Assert.Equal(20_000, loaded.Output.Length);
            Assert.Equal(20_000, loaded.Error.Length);
            Assert.Equal('o', loaded.Output[0]);
            Assert.Equal('o', loaded.Output[^1]);
            Assert.Equal('e', loaded.Error[0]);
            Assert.Equal('e', loaded.Error[^1]);
            Assert.Equal(["delegate_task"], loaded.ExcludedTools);
            Assert.Equal(run.StartedUtc, loaded.StartedUtc);
            Assert.Equal(run.CompletedUtc, loaded.CompletedUtc);
            Assert.Equal(run.Id, listed.Id);
            Assert.Equal(20_000, listed.Output.Length);
            Assert.Equal(20_000, listed.Error.Length);
            Assert.Equal(["delegate_task"], listed.ExcludedTools);
            Assert.True(File.Exists(Path.Combine(root, "automationRuns", run.Id + ".json")));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "automationRuns"), "*.tmp"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task AutomationRunStore_MissingDirectory_ReturnsEmptyLists()
    {
        var (_, store, root) = Create();
        try
        {
            Assert.Empty(await store.ListAsync());
            Assert.Empty(await store.ListByAutomationAsync("automation-1"));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task UpdateAsync_DisableDuringManagerMutation_WinsAndPreservesNewerSchedule()
    {
        var (store, _, root) = Create();
        var releaseManager = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var definition = CreateDefinition();
            definition.ScheduleType = AutomationScheduleType.Interval;
            definition.IntervalSeconds = 60;
            await store.SaveAsync(definition);
            var otherStore = new AutomationStore(new WorkspaceFiles(root));
            var managerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var managerUpdate = store.UpdateAsync(definition.Id, async latest =>
            {
                managerEntered.SetResult();
                await releaseManager.Task;
                latest.Enabled = true;
                latest.LastRunUtc = Now;
                latest.NextRunUtc = Now.AddSeconds(60);
            });
            await managerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var uiDisable = otherStore.UpdateAsync(definition.Id, latest =>
            {
                latest.Enabled = false;
                return Task.CompletedTask;
            });
            releaseManager.SetResult();
            await Task.WhenAll(managerUpdate, uiDisable);

            var persisted = await store.LoadAsync(definition.Id);
            Assert.False(persisted.Enabled);
            Assert.Equal(Now, persisted.LastRunUtc);
            Assert.Equal(Now.AddSeconds(60), persisted.NextRunUtc);
        }
        finally
        {
            releaseManager.TrySetResult();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task UpdateAsync_DeleteDuringManagerMutation_DoesNotResurrectDefinition()
    {
        var (store, _, root) = Create();
        var releaseManager = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var definition = CreateDefinition();
            await store.SaveAsync(definition);
            var otherStore = new AutomationStore(new WorkspaceFiles(root));
            var managerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var managerUpdate = store.UpdateAsync(definition.Id, async latest =>
            {
                managerEntered.SetResult();
                await releaseManager.Task;
                latest.LastRunUtc = Now;
            });
            await managerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var delete = otherStore.DeleteAsync(definition.Id);
            releaseManager.SetResult();
            await Task.WhenAll(managerUpdate, delete);

            await Assert.ThrowsAsync<FileNotFoundException>(() => store.LoadAsync(definition.Id));
            Assert.False(File.Exists(Path.Combine(root, "automations", definition.Id + ".json")));
        }
        finally
        {
            releaseManager.TrySetResult();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task UpdateAsync_StaleUiCopy_PreservesLatestRunSchedule()
    {
        var (store, _, root) = Create();
        try
        {
            var definition = CreateDefinition();
            definition.ScheduleType = AutomationScheduleType.Interval;
            definition.IntervalSeconds = 60;
            await store.SaveAsync(definition);
            var staleUiCopy = await store.LoadAsync(definition.Id);
            staleUiCopy.Enabled = false;
            staleUiCopy.UpdatedUtc = Now.AddSeconds(2);
            await store.UpdateAsync(definition.Id, latest =>
            {
                latest.LastRunUtc = Now;
                latest.NextRunUtc = Now.AddSeconds(60);
                return Task.CompletedTask;
            });

            await store.UpdateAsync(definition.Id, latest =>
            {
                latest.Enabled = staleUiCopy.Enabled;
                latest.UpdatedUtc = staleUiCopy.UpdatedUtc;
                return Task.CompletedTask;
            });

            var persisted = await store.LoadAsync(definition.Id);
            Assert.False(persisted.Enabled);
            Assert.Equal(Now, persisted.LastRunUtc);
            Assert.Equal(Now.AddSeconds(60), persisted.NextRunUtc);
            Assert.Equal(Now.AddSeconds(2), persisted.UpdatedUtc);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task DeleteAutomation_RemovesDefinitionButKeepsRunHistory()
    {
        var (automations, runs, root) = Create();
        try
        {
            var definition = CreateDefinition();
            var run = CreateRun(definition.Id);
            await automations.SaveAsync(definition);
            await runs.SaveAsync(run);

            await automations.DeleteAsync(definition.Id);

            Assert.Empty(await automations.ListAsync());
            await Assert.ThrowsAsync<FileNotFoundException>(() => automations.LoadAsync(definition.Id));
            var history = Assert.Single(await runs.ListByAutomationAsync(definition.Id));
            Assert.Equal(run.Id, history.Id);
            Assert.Equal(AutomationRunTrigger.Manual, history.Trigger);
            Assert.Equal(AutomationRunStatus.Error, history.Status);
            Assert.Equal(["delegate_task"], history.ExcludedTools);
        }
        finally { Cleanup(root); }
    }
}
