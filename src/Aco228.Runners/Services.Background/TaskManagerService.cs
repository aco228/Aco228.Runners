using System.Collections.Concurrent;
using Aco228.Common;
using Aco228.Common.Extensions;
using Aco228.Common.Helpers;
using Aco228.Common.Models;
using Aco228.MongoDb.Extensions;
using Aco228.MongoDb.Extensions.MongoDocuments;
using Aco228.MongoDb.Extensions.MongoFiltersExtensions;
using Aco228.MongoDb.Extensions.RepoExtensions;
using Aco228.MongoDb.Services;
using Aco228.Runners.Core;
using Aco228.Runners.Core.Tasks;
using Aco228.Runners.Documents;
using Aco228.Runners.Extensions;
using Aco228.Runners.Helpers.Resources;
using Aco228.Runners.Models.Resources;
using Aco228.Runners.Models.TaskManager;

namespace Aco228.Runners.Services.Background;

public class TaskManagerService : HostServiceBase
{
    private static bool IS_DEBUG = false;
    public static TimeSpan Delay = TimeSpan.FromSeconds(15);
    public static TaskManagerService? Instance { get; private set; }
    public static event Action? OnStateChanged;
    public bool IsPaused => PauseUntil != null;
    public bool IsOnShutdown => _shutdownRequestedDate != null;
    public DateTime? ShutdownRequestedDate => _shutdownRequestedDate;

    public DateTime? PauseUntil { get; set; } = null;
    protected override TimeSpan DelayBetweenRetries => Delay;
    public bool IsRestartAlreadyRequested => _shutdownRequestedDate != null;
    public int MaximumPerTurn { get; set; } = 14;

    // light tasks always fill MaximumPerTurn, extra slots open only while the machine is below the resume mark
    public const double ExtraSlotsRatio = 0.3;
    public int CurrentLimit { get; private set; } = 14;
    public bool IsThrottled { get; private set; }
    public string? ThrottleReason { get; private set; }
    public ResourceLoad? CurrentLoad { get; private set; }

    private DateTime? _shutdownRequestedDate = null;
    private bool _rebuildOnShutdown = false;
    private readonly IMongoRepo<TaskDocument> _taskRepo;
    private readonly IMongoRepo<HostMachineStatDocument> _statRepo;
    private MinuteStats _minute = new();
    private DateTime _minuteStartUtc;
    private readonly IHostMachineService _hostMachineService;
    private List<TaskDefinition> Tasks { get; set; } = new();
    public ConcurrentDictionary<string, TaskCapsule> RunningTasks { get; private set; } = new();
    public HashSet<string> CompletedTasks { get; private set; } = new();
    public ConcurrentList<TaskIgnore> TaskIgnores { get; set; } = new();
    
    public TaskManagerService(
        IMongoRepo<TaskDocument> taskRepo,
        IMongoRepo<HostMachineStatDocument> statRepo,
        IHostMachineService hostMachineService)
    {
        _taskRepo = taskRepo;
        _statRepo = statRepo;
        _hostMachineService = hostMachineService;
        Instance = this;
    }
    
    protected override async Task InitializeInternal()
    {
        #if DEBUG
        IS_DEBUG = true;
        #endif
        
        var envMaxPerTurn = Environment.GetEnvironmentVariable("MAX_PER_TURN") ?? "14";
        if(int.TryParse(envMaxPerTurn, out int maxPerTurn))
            MaximumPerTurn = maxPerTurn;
        CurrentLimit = MaximumPerTurn;

        if (string.IsNullOrEmpty(_hostMachineService.Name))
            throw new InvalidOperationException($"Unknown machine name on TaskManagerInitialize");
        
        var currentTasks = await _taskRepo.Track().Full().Eq(x => x.Owner, _hostMachineService.Name).ToListAsync();
        foreach (var taskType in TaskCollection.Tasks)
        {
            var taskDefinition = new TaskDefinition(taskType);
            var instance = taskDefinition.CreateInstance();
            
            var taskDocument = currentTasks.FirstOrDefault(x => x.Name == taskType.Name);
            if (taskDocument == null)
            {
                taskDocument = new() { Name = taskType.Name, Owner = _hostMachineService.Name };
                currentTasks.Add(taskDocument);
            }

            taskDocument.Delay = instance.Delay;
            taskDocument.DelaySuccess = instance.DelaySuccess;
            taskDocument.From = instance.From;
            taskDocument.To = instance.To;
            taskDocument.OnlyOnDays = instance.OnlyOnDays;
            taskDefinition.Document = taskDocument;
            taskDefinition.PriorityIndex = instance.PriorityIndex;
            Tasks.Add(taskDefinition);
        }
        
        await _taskRepo.InsertOrUpdateManyAsync(currentTasks);
    }

    private async Task HandleCurrentTasks()
    {
        var completedSnapshot = CompletedTasks.ToList();
        foreach (var completedTask in completedSnapshot)
        {
            var taskDefinition = Tasks.FirstOrDefault(x => x.Name.Equals(completedTask));
            RunningTasks.TryRemove(completedTask, out _);
            if (taskDefinition != null)
            {
                taskDefinition.Document.LastExecutionUtc = DateTime.UtcNow;
                await taskDefinition.Document.InsertOrUpdateSingleAsync();
            }
        }
        CompletedTasks.Clear();
        
        TaskIgnores.ValidateIgnoreTasks();
        foreach (var (_, taskCapsule) in RunningTasks)
            await taskCapsule.Validate();
    }

    protected override async Task ExecuteTick()
    {
        await HandleCurrentTasks();
        UpdateThrottle();
        _minute.Observe(this);
        await FlushMinuteStats();
        if (_shutdownRequestedDate != null && _rebuildOnShutdown && SelfUpdateService.State == SelfUpdateState.Failed)
        {
            // Failed build costs nothing: leave shutdown mode and keep running the current version
            Console.WriteLine("--- Rebuild failed, shutdown cancelled");
            _shutdownRequestedDate = null;
            _rebuildOnShutdown = false;
            OnStateChanged?.Invoke();
        }

        if (_shutdownRequestedDate != null)
        {
            if ((DateTime.Now - _shutdownRequestedDate.Value).TotalMinutes < 25 && RunningTasks.Count > 0)
            {
                Console.WriteLine("--- Under shutdown mode. Waiting: " + string.Join(", ", RunningTasks.Keys));
                return;
            }

            if (_rebuildOnShutdown && SelfUpdateService.IsBuilding)
            {
                Console.WriteLine("--- Under shutdown mode. Waiting for rebuild");
                return;
            }

            Console.WriteLine("--- Shutdown");
            Environment.Exit(0);
            return;
        }

        if (TaskManagerConstants.IsSyncRequired)
        {
            await TryToSync();
        }
        
        if (IS_DEBUG == false && PauseUntil != null)
        {
            if (PauseUntil.Value > DateTime.Now)
                return;
            
            PauseUntil = null;   
        }
        
        if (RunningTasks.Count >= CurrentLimit)
        {
            Console.WriteLine($"Tick (max) {LoadLog()}"); 
            return;   
        }
        
        var candidates = new List<TaskDefinition>();
        var taskDefinitions = Tasks.OrderByDescending(x => x.PriorityIndex)
            .ThenByDescending(x => x.Document.LastExecutionUtc)
            .ToList();
        
        foreach (var taskDefinition in taskDefinitions)
        {
            if (TaskIgnores.Any(x => x.Name == taskDefinition.Name))
                continue;
            
            if (RunningTasks.Any(x => x.Value.Name == taskDefinition.Name))
                continue;

            if (!string.IsNullOrEmpty(taskDefinition.Category) 
                && RunningTasks.Any(x => x.Value.Category?.Equals(taskDefinition.Category) == true))
                continue;

            if (!taskDefinition.IsTimeOkay())
                continue;

            if (_hostMachineService.MachineType == HostMachineType.WebServer
                && taskDefinition.ResourceProfile == TaskResourceProfile.Heavy
                && !taskDefinition.IsHeavyAllowedOnWebServer)
                continue;
            
            candidates.Add(taskDefinition);
        }

        if (!candidates.Any())
        {
            // Console.WriteLine("Tick (no_can)");
            return;
        }

        candidates = candidates.OrderByDescending(x => x.PriorityIndex).ThenBy(x => x.Document.LastExecutionUtc).ToList();
        var heavyStarted = false;
        foreach (var candidate in candidates)
        {
            if (RunningTasks.Count >= CurrentLimit)
            {
                Console.WriteLine($"Tick (can_max) {LoadLog()}");
                return;
            }

            var isHeavy = candidate.ResourceProfile == TaskResourceProfile.Heavy;
            if (isHeavy && IsThrottled)
            {
                _minute.HeldHeavyTasks.Add(candidate.Name);
                continue;
            }

            // one heavy start per tick, so its load shows before the next one starts
            if (isHeavy && heavyStarted)
                continue;
            
            var taskCapsule = new TaskCapsule(this, candidate);
            var canRun = await taskCapsule.TryStart(forceExecute: false);
            if (canRun)
            {
                Console.WriteLine($" ++ adding task {taskCapsule.Name}");
                RunningTasks.TryAdd(taskCapsule.Name, taskCapsule);
                _minute.StartedTasks.Add(taskCapsule.Name);
                heavyStarted |= isHeavy;
            }
        }
        
        Console.WriteLine($"Tick (exe) (running: {RunningTasks.Count}/{CurrentLimit}, ct: {CompletedTasks.Count}) {LoadLog()}");
    }

    private void UpdateThrottle()
    {
        var load = ResourceMonitorService.Instance?.Current;
        CurrentLoad = load;
        if (load == null)
        {
            // unknown load: behave as before, fixed limit and no throttling
            IsThrottled = false;
            ThrottleReason = null;
            CurrentLimit = MaximumPerTurn;
            return;
        }

        var thresholds = _hostMachineService.ResourceThresholds;
        var wasThrottled = IsThrottled;
        if (load.Peak >= thresholds.StopPercent)
            IsThrottled = true;
        else if (load.Peak < thresholds.ResumePercent)
            IsThrottled = false;

        ThrottleReason = IsThrottled
            ? (load.CpuPercent >= load.RamPercent ? $"cpu {load.CpuPercent:0}%" : $"ram {load.RamPercent:0}%")
            : null;

        CurrentLimit = !IsThrottled && load.Peak < thresholds.ResumePercent
            ? MaximumPerTurn + (int)(MaximumPerTurn * ExtraSlotsRatio)
            : MaximumPerTurn;

        if (wasThrottled != IsThrottled)
        {
            Console.WriteLine(IsThrottled ? $"--- Throttled ({ThrottleReason}), heavy tasks wait" : "--- Throttle released");
            OnStateChanged?.Invoke();
        }
    }

    private string LoadLog()
        => CurrentLoad == null
            ? "(load: n/a)"
            : $"(cpu {CurrentLoad.CpuPercent:0}% ram {CurrentLoad.RamPercent:0}%{(IsThrottled ? $", throttled: {ThrottleReason}" : "")})";

    private async Task FlushMinuteStats()
    {
        var now = DateTime.UtcNow;
        var minuteStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        if (_minuteStartUtc == default)
            _minuteStartUtc = minuteStart;

        if (minuteStart == _minuteStartUtc)
            return;

        var minute = _minute;
        var minuteStartUtc = _minuteStartUtc;
        _minute = new MinuteStats();
        _minuteStartUtc = minuteStart;
        _minute.Observe(this);

        var resources = ResourceMonitorService.Instance?.TakeMinute();
        var thresholds = _hostMachineService.ResourceThresholds;
        try
        {
            await _statRepo.InsertOrUpdateAsync(new HostMachineStatDocument
            {
                MachineName = _hostMachineService.Name,
                ApplicationName = _hostMachineService.ApplicationName,
                MachineType = _hostMachineService.MachineType,
                MinuteUtc = minuteStartUtc,
                CpuAvg = resources?.CpuAvg,
                CpuMin = resources?.CpuMin,
                CpuMax = resources?.CpuMax,
                RamAvg = resources?.RamAvg,
                RamMin = resources?.RamMin,
                RamMax = resources?.RamMax,
                RunningMin = minute.RunningMin == int.MaxValue ? 0 : minute.RunningMin,
                RunningMax = minute.RunningMax,
                HeavyRunningMax = minute.HeavyRunningMax,
                Limit = minute.Limit,
                MaximumPerTurn = MaximumPerTurn,
                StopPercent = thresholds.StopPercent,
                ResumePercent = thresholds.ResumePercent,
                IsThrottled = minute.ThrottleReason != null,
                ThrottleReason = minute.ThrottleReason,
                IsPaused = minute.IsPaused,
                RunningTasks = minute.RunningTasks.OrderBy(x => x).ToList(),
                StartedTasks = minute.StartedTasks.OrderBy(x => x).ToList(),
                HeldHeavyTasks = minute.HeldHeavyTasks.OrderBy(x => x).ToList(),
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"--- Failed to store machine stats: {ex.Message}");
        }
    }

    private class MinuteStats
    {
        public int RunningMin { get; private set; } = int.MaxValue;
        public int RunningMax { get; private set; }
        public int HeavyRunningMax { get; private set; }
        public int Limit { get; private set; }
        public string? ThrottleReason { get; private set; }
        public bool IsPaused { get; private set; }
        public HashSet<string> RunningTasks { get; } = new();
        public HashSet<string> StartedTasks { get; } = new();
        public HashSet<string> HeldHeavyTasks { get; } = new();

        public void Observe(TaskManagerService manager)
        {
            var running = manager.RunningTasks.Values.ToList();
            RunningMin = Math.Min(RunningMin, running.Count);
            RunningMax = Math.Max(RunningMax, running.Count);
            HeavyRunningMax = Math.Max(HeavyRunningMax, running.Count(x => x.IsHeavy));
            Limit = manager.CurrentLimit;
            ThrottleReason = manager.ThrottleReason ?? ThrottleReason;
            IsPaused |= manager.IsPaused;
            foreach (var task in running)
                RunningTasks.Add(task.Name);
        }
    }

    public void AddOrRemoveIgnoreTask(string taskName) 
        => TaskIgnores.AddOrRemoveTask(taskName);

    /// <param name="rebuild">
    /// Also build the new version (SelfUpdateService) while running tasks finish.
    /// The app exits only after the build succeeded; a failed build cancels the shutdown.
    /// </param>
    public void RequestShutdown(bool rebuild = false)
    {
        if (TaskManagerConstants.CanPerformRestart == false)
            return;

        if (_shutdownRequestedDate != null)
        {
            Console.WriteLine("[[- TASK MANAGER RECEIVED RESTART (already in shutdown mode -- ignored)");
            return;
        }

        Console.WriteLine($"[[- TASK MANAGER RECEIVED RESTART (rebuild: {rebuild})");
        _rebuildOnShutdown = rebuild;
        _shutdownRequestedDate = DateTime.Now;
        if (rebuild)
            SelfUpdateService.StartRebuild();

        OnStateChanged?.Invoke();
    }

    public void RequestPause()
    {
        PauseUntil = DateTime.Now.AddHours(4);
        OnStateChanged?.Invoke();
    }

    public void RequestContinue()
    {
        PauseUntil = null;
        OnStateChanged?.Invoke();
    }
    
    internal void OnTaskFinished(TaskCapsule task)
    {
        Console.WriteLine($" -- finished task {task.Name}");
        CompletedTasks.Add(task.Name);
    }

    protected async Task TryToSync()
    {
        if(TaskManagerConstants.IsSyncRequired == false)
            return;
        
        Console.WriteLine($" ||| Try sync");
        
        var provider = ServiceProviderHelper.GetService<ITaskManagerSyncProvider>();
        if (provider == null)
        {
            Console.WriteLine($" ||| Sync provider is null !!!!!");
            return;   
        }

        var sync = await provider.Sync();
        if (sync == null)
        {
            PauseUntil = DateTime.UtcNow.AddMinutes(5);
            Console.WriteLine($" ||| Sync error !!!!!");
            return;
        }
        
        PauseUntil = sync.PausedUntil;
        TaskIgnores = sync.TaskIgnores.ToConcurrentList();
        
        Console.WriteLine($" ||| Sync completed");
    }

    public void RequestTaskExecution(string? taskName)
    {
        if(string.IsNullOrEmpty(taskName))
            return;
     
        var task = Tasks.FirstOrDefault(x => x.Name == taskName);
        if (task == null)
        {
            Console.WriteLine($" ||| RequestTaskExecution. Does not exist: {taskName}");
            return;
        }
        
        Console.WriteLine($" ||| RequestTaskExecution. Scheduled: {taskName}");
        task.Document.LastExecutionUtc = DateTime.MinValue;
        task.Document.LastSuccessExecutionInUtc = DateTime.MinValue;
        task.ImmediateExecutionRequested = true;
    }

    public TaskManagerSyncResponse GetSyncModel()
        => new()
        {
            PausedUntil = PauseUntil,
            TaskIgnores = TaskIgnores.ToList(),
        };
}