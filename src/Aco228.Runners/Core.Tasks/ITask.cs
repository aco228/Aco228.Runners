using Aco228.Runners.Documents;
using Aco228.Runners.Extensions;
using Aco228.Runners.Helpers.Tasks;
using Aco228.Runners.Models.Actions.Exceptions;
using Aco228.Runners.Models.Resources;
using Aco228.Runners.Models.Tasks;
using Aco228.Runners.Models.Timings;

namespace Aco228.Runners.Core.Tasks;

public interface ITask
{
    string Name { get; set; }
    Task ExecuteTask(bool forceExecute = false);
}

public abstract class TaskDateDefinition
{
    public virtual HourWindow From { get; } = HourWindow.DayStart;
    public virtual HourWindow To { get; } = HourWindow.DayEnd;
    public virtual DelayWindow Delay { get; } = new(1, DelayType.Hours);
    public virtual DelayWindow? DelaySuccess { get; } = null;
    public virtual List<DayOfWeek>? OnlyOnDays { get;  } = null;
    public abstract DateTime? LastExecutionInUtc { get; }
    public abstract DateTime? LastSuccessExecutionInUtc { get; }
}

public abstract class TaskBase : TaskDateDefinition, ITask
{
    public string Name { get; set; }
    public virtual int NumberOfCandidatesInParallelCount { get; set; } = 1;
    public virtual bool PanicOnException { get; } = true;
    public virtual string? Description { get; } = null;
    public virtual string? Category { get; } = null;
    public virtual TaskRunMode RunMode => TaskRunMode.Shared;
    public TaskStateDocument? Document { get; set; }
    protected TaskStateMachine StateMachine { get; set; } = new();
    public EventHandler? OnCompleted;
    public virtual int PriorityIndex { get; } = 0;
    public virtual TaskResourceProfile ResourceProfile { get; } = TaskResourceProfile.Light;
    // heavy tasks run only on deamons, so the web server keeps its CPU for the web; true lets this one run on a web server too
    public virtual bool IsHeavyAllowedOnWebServer { get; } = false;

    internal ITaskDefinition? TaskDefinition { get; set; } 
    internal virtual bool RunSync { get; } = false;
    internal bool IsPrepared { get; set; } = false;
    internal DateTime StartTime { get; set; }
    internal TaskRunResult Result { get; private set; } = TaskRunResult.None;
    // set when ExecuteTask got to its end, false when the run was abandoned (cancelled by the task manager)
    internal bool HasReachedEnd { get; private set; }
    private int _onFinishCalled = 0;
    public virtual TimeSpan MaximumExecutionAllowed { get; } = TimeSpan.FromMinutes(20);
    protected CancellationToken CancellationToken { get; set; }
    public override DateTime? LastExecutionInUtc => TaskDefinition?.LastExecutionInUtc ?? Document?.LastExecutionUtc;
    public override DateTime? LastSuccessExecutionInUtc => TaskDefinition?.LastSuccessExecutionInUtc ?? Document?.LastSuccessExecutionInUtc;

    protected abstract Task InternalExecute();
    protected virtual bool CanRun() => true;
    public virtual Task OnFinish() => Task.FromResult(true);
    
    public Task ExecuteTask(bool forceExecute = false)
        => ExecuteTask(Name, CancellationToken.None, forceExecute);
    
    protected virtual async Task PrepareResources() => await Task.CompletedTask;

    internal async Task<bool> Prepare(bool force)
    {
        if(!force && IsPrepared)
            return true;
        
        await PrepareResources();
        IsPrepared = true;
        return CanRun();
    }
    
    internal async Task ExecuteTask(string name, CancellationToken cancellationToken, bool forceExecute = false, bool? runAsync = null)
    {
        Name = name;
        StartTime = DateTime.Now;
        CancellationToken = cancellationToken;
        var lastExecutionUtc = DateTime.UtcNow;

        try
        {
            var runAsyncValue = runAsync ?? RunSync;

            var isTimeOk = this.IsTimeOkay();
            if (!forceExecute && !isTimeOk)
            {
                Result = TaskRunResult.Skipped;
                Document?.LastExecutionUtc = DateTime.UtcNow;
                HasReachedEnd = true;
                OnCompleted?.Invoke(this, EventArgs.Empty);
                return;
            }

            var canRun = await Prepare(force: false);
            IsPrepared = false;
            if (!forceExecute && !canRun)
            {
                Result = TaskRunResult.Skipped;
                HasReachedEnd = true;
                OnCompleted?.Invoke(this, EventArgs.Empty);
                return;
            }
            
            Document?.LastExecutionUtc = DateTime.UtcNow;
            if (runAsyncValue)
            {
                await InternalExecute();
            }
            else
            {
                await InternalExecute().WaitAsync(MaximumExecutionAllowed, cancellationToken);
            }

            await StateMachine.Wait();
            lastExecutionUtc = DateTime.UtcNow;
            Document?.LastSuccessExecutionInUtc = lastExecutionUtc;
            Result = TaskRunResult.Success;
        }
        catch (ActionContinueException ex)
        {
            // retry 15 minutes earlier than Delay
            lastExecutionUtc = DateTime.UtcNow.AddMinutes(-15);
            Result = TaskRunResult.Retry;
        }
        catch (Exception ex)
        {
            Result = ex is TimeoutException ? TaskRunResult.Timeout : TaskRunResult.Error;
            if (PanicOnException)
                CaptureError("CriticalTaskException", ex);
            
            ConsoleLog("");
            ConsoleLog("");
            ConsoleLog("");
            ConsoleLog($" [ENGINE]: Error: {ex}");
            ConsoleLog("[ENGINE]: " + ex.StackTrace);
            ConsoleLog("");
            ConsoleLog("");
            ConsoleLog("");
            lastExecutionUtc = DateTime.UtcNow;
        }
        
        await FinishOnce();
        Document?.LastExecutionUtc = lastExecutionUtc;
        HasReachedEnd = true;
        OnCompleted?.Invoke(this, EventArgs.Empty);
    }

    // OnFinish runs once per run: the task manager also calls it when the run passes its time limit
    internal async Task FinishOnce()
    {
        if (Interlocked.Exchange(ref _onFinishCalled, 1) == 1)
            return;

        await OnFinish();
    }

    protected void CaptureError(string problem, Exception? ex = null, params string[] tags)
    {
        void ConfigureScope(Scope scope)
        {
            scope.Level = SentryLevel.Error;
            scope.SetTag("TaskName", Name);
            scope.SetTag("TaskType", GetType().Name);
            scope.SetExtra("problem", problem);
        
            for (int i = 0; i < tags.Length - 1; i += 2)
                scope.SetTag(tags[i], tags[i + 1]);
        }
        
        ConsoleLog($"ERROR: {problem}, " + ex);

        if (ex == null)
        {
            SentrySdk.CaptureEvent(new SentryEvent
            {
                Message = new SentryMessage { Message = problem },
                Level = SentryLevel.Error,
            }, ConfigureScope);
        }
        else
        {
            SentrySdk.CaptureException(ex, ConfigureScope);
        }
        
        _ = Task.Run(() => SentrySdk.FlushAsync(TimeSpan.FromSeconds(3)));
    }
    
    public virtual void ConsoleLog(string message)
    {
        TaskConsoleHelper.Log($"{Name} | {message}");
    }
}