using Aco228.Runners.Extensions;
using Aco228.Runners.Models.Resources;
using Aco228.Runners.Services.Background;

namespace Aco228.Runners.Core.Tasks;

public class TaskCapsule
{
    private readonly TaskManagerService _manager;
    private readonly TaskStateStore _store;
    public string RunId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string Name => TaskDefinition.Name;
    public string? Category => TaskDefinition.Category;
    public bool IsHeavy => TaskDefinition.ResourceProfile == TaskResourceProfile.Heavy;
    public DateTime StartTime { get; private set; } = DateTime.Now;
    public DateTime LastHeartbeatUtc { get; set; } = DateTime.UtcNow;
    public TaskBase Task { get; private set; }
    public TaskDefinition TaskDefinition { get; private set; }
    public Task Execution { get; private set; }
    public TimeSpan MaximumAllowedExecution { get; private set; }
    public CancellationTokenSource CancellationToken { get; set; } = new();

    internal TaskCapsule(TaskManagerService manager, TaskStateStore store, TaskDefinition taskDefinition)
    {
        _manager = manager;
        _store = store;
        TaskDefinition = taskDefinition;
    }

    public async Task<bool> TryStart(bool forceExecute)
    {
        Task = TaskDefinition.Initialize();
        if (!Task.IsTimeOkay())
            return false;

        MaximumAllowedExecution = Task.MaximumExecutionAllowed.Add(TimeSpan.FromMinutes(5));
        var document = TaskDefinition.Document;
        var isLocked = false;

        try
        {
            if (TaskDefinition.IsShared)
            {
                var claimed = await _store.TryClaimShared(document.Name, RunId, _manager.RunningOn);
                if (claimed == null)
                    return false;

                isLocked = true;
                // another machine may have run it since the last refresh
                document.LastExecutionUtc = claimed.LastExecutionUtc;
                document.LastSuccessExecutionInUtc = claimed.LastSuccessExecutionInUtc;
                if (!Task.IsTimeOkay())
                {
                    await _store.ReleaseLock(document, RunId);
                    return false;
                }
            }

            var isReady = await Task.Prepare(force: true);
            if (isReady == false)
            {
                Task.IsPrepared = false;
                if (isLocked)
                    await _store.ReleaseLock(document, RunId);
                return false;
            }

            if (!isLocked)
                await _store.MarkStarted(document, RunId, _manager.RunningOn);

            StartTime = DateTime.Now;
            LastHeartbeatUtc = DateTime.UtcNow;
            Task.OnCompleted += (sender, args) =>
            {
                TaskDefinition.ImmediateExecutionRequested = false;
                _manager.OnTaskFinished(this);
            };

            TaskDefinition.ImmediateExecutionRequested = false;
            Execution = Task
                .ExecuteTask(TaskDefinition.Name, CancellationToken.Token, forceExecute)
                .WaitAsync(CancellationToken.Token);

            return true;
        }
        catch (Exception ex)
        {
            SentrySdk.CaptureException(ex, scope =>
            {
                scope.Level = SentryLevel.Error;
                scope.SetTag("Location", "TaskCapsule");
            });

            if (isLocked)
            {
                try { await _store.ReleaseLock(document, RunId); }
                catch { /* the lock expires on its own */ }
            }
            return false;
        }
    }

    public async Task Validate()
    {
        if (Execution.IsCompleted)
        {
            _manager.OnTaskFinished(this);
            return;
        }

        if (DateTime.Now - StartTime > MaximumAllowedExecution)
        {
            await Task.FinishOnce();
            await CancellationToken.CancelAsync();
        }
    }
}
