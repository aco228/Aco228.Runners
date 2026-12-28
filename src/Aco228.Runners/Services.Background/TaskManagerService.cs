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
using Aco228.Runners.Models.Tasks;
using MongoDB.Driver;

namespace Aco228.Runners.Services.Background;

public class TaskManagerService : HostServiceBase
{
    private static bool IS_DEBUG = false;
    public static TimeSpan Delay = TimeSpan.FromSeconds(15);
    public static TaskManagerService? Instance { get; private set; }
    public static event Action? OnStateChanged;
    public bool IsPaused => PauseUntil != null;
    public bool IsOnShutdown => _shutdownRequestedDate != null;
    // no new tasks and no exit until RequestShutdown or CancelDrain (distributed build)
    public bool IsDraining => _drainOnly;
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

    // bump when the TaskStates format changes; machines take shared tasks only while no online web server is older
    public const int TaskSchemaVersion = 2;
    public string RunningOn => $"{_hostMachineService.Name}/{_hostMachineService.ApplicationName}";
    public bool IsSharedAllowed { get; private set; }

    private DateTime? _shutdownRequestedDate = null;
    private bool _rebuildOnShutdown = false;
    private bool _drainOnly = false;
    private bool _restartOnly = false;
    private readonly TaskStateStore _store;
    private readonly IMongoRepo<HostMachineDocument> _hostMachineRepo;
    private DateTime _lastSharedGuardCheckUtc = DateTime.MinValue;
    private readonly IMongoRepo<HostMachineStatDocument> _statRepo;
    private MinuteStats _minute = new();
    private DateTime _minuteStartUtc;
    private readonly IHostMachineService _hostMachineService;
    private List<TaskDefinition> Tasks { get; set; } = new();
    // keyed by TaskCapsule.RunId
    public ConcurrentDictionary<string, TaskCapsule> RunningTasks { get; private set; } = new();
    private readonly ConcurrentDictionary<string, TaskCapsule> _completedTasks = new();
    public ConcurrentList<TaskIgnore> TaskIgnores { get; set; } = new();
    
    public TaskManagerService(
        IMongoRepo<TaskDocument> taskRepo,
        IMongoRepo<TaskStateDocument> stateRepo,
        IMongoRepo<HostMachineDocument> hostMachineRepo,
        IMongoRepo<HostMachineStatDocument> statRepo,
        IHostMachineService hostMachineService)
    {
        _store = new TaskStateStore(stateRepo, taskRepo);
        _hostMachineRepo = hostMachineRepo;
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
        
        await _store.EnsureIndex();
        await _store.ReleaseLeftoverLocks(RunningOn);

        foreach (var taskType in TaskCollection.Tasks)
        {
            var taskDefinition = new TaskDefinition(taskType);
            var instance = taskDefinition.CreateInstance();
            taskDefinition.PriorityIndex = instance.PriorityIndex;
            Tasks.Add(taskDefinition);
        }

        var ownTasks = Tasks.Where(x => !x.IsShared).ToList();
        var ownDocuments = await _store.Ensure(ownTasks, _hostMachineService.Name, _hostMachineService.Name, createMissing: true);
        foreach (var definition in ownTasks)
            definition.Document = ownDocuments.First(x => x.Name == definition.Name);

        await RefreshSharedGuard(force: true);
        await EnsureSharedDocuments();
    }

    private bool IsWebServer => _hostMachineService.MachineType == HostMachineType.WebServer;

    // Daemons take shared tasks only when no online web server runs an app from before TaskStates:
    // that one still runs every task on its own schedule.
    private async Task RefreshSharedGuard(bool force = false)
    {
        if (!force && DateTime.UtcNow - _lastSharedGuardCheckUtc < TimeSpan.FromMinutes(1))
            return;

        _lastSharedGuardCheckUtc = DateTime.UtcNow;
        if (IsWebServer)
        {
            IsSharedAllowed = true;
            return;
        }

        var onlineFrom = DateTime.UtcNow.AddMinutes(-5);
        var webServers = await _hostMachineRepo.GetCollection()
            .Find(Builders<HostMachineDocument>.Filter.Eq(x => x.MachineType, HostMachineType.WebServer)
                  & Builders<HostMachineDocument>.Filter.Gt(x => x.LastTickUtc, onlineFrom))
            .ToListAsync();

        var wasAllowed = IsSharedAllowed;
        IsSharedAllowed = webServers.All(x => x.TaskSchemaVersion >= TaskSchemaVersion);
        if (wasAllowed != IsSharedAllowed)
            Console.WriteLine(IsSharedAllowed ? "--- Shared tasks allowed" : "--- Shared tasks held: a web server runs an older app");
    }

    // The web server creates the shared documents from its own old dates. A daemon creates only the ones still missing
    // once shared tasks are allowed, from the dates of the web server.
    private async Task EnsureSharedDocuments()
    {
        var missing = Tasks.Where(x => x.IsShared && x.Document == null).ToList();
        if (!missing.Any() || !IsSharedAllowed)
            return;

        var seedOwner = IsWebServer ? _hostMachineService.Name : await FindWebServerName();
        var documents = await _store.Ensure(missing, TaskStateDocument.SharedOwner, seedOwner ?? "", createMissing: true);
        foreach (var definition in missing)
            definition.Document = documents.FirstOrDefault(x => x.Name == definition.Name)!;
    }

    private async Task<string?> FindWebServerName()
    {
        var webServer = await _hostMachineRepo.GetCollection()
            .Find(Builders<HostMachineDocument>.Filter.Eq(x => x.MachineType, HostMachineType.WebServer))
            .SortByDescending(x => x.LastTickUtc)
            .FirstOrDefaultAsync();
        return webServer?.MachineName;
    }

    // other machines run the shared tasks too, so their dates and locks are read every tick
    private async Task RefreshSharedDocuments()
    {
        if (!Tasks.Any(x => x.IsShared && x.Document != null))
            return;

        var documents = await _store.LoadShared();
        foreach (var definition in Tasks.Where(x => x.IsShared && x.Document != null))
        {
            if (RunningTasks.Values.Any(x => x.Name == definition.Name))
                continue;

            var fresh = documents.FirstOrDefault(x => x.Name == definition.Name);
            if (fresh == null)
                continue;

            var document = definition.Document;
            document.LastExecutionUtc = fresh.LastExecutionUtc;
            document.LastSuccessExecutionInUtc = fresh.LastSuccessExecutionInUtc;
            document.RunId = fresh.RunId;
            document.RunningOn = fresh.RunningOn;
            document.RunStartedUtc = fresh.RunStartedUtc;
            document.HeartbeatUtc = fresh.HeartbeatUtc;
        }
    }

    private static bool IsLockedElsewhere(TaskDefinition definition)
        => definition.IsShared
           && definition.Document.RunId != null
           && definition.Document.HeartbeatUtc > DateTime.UtcNow - TaskStateStore.LockExpiry;

    private async Task HandleCurrentTasks()
    {
        foreach (var runId in _completedTasks.Keys.ToList())
        {
            if (!_completedTasks.TryRemove(runId, out var capsule))
                continue;

            RunningTasks.TryRemove(runId, out _);
            var task = capsule.Task;
            var document = capsule.TaskDefinition.Document;

            // skipped runs and runs abandoned at the time limit count as executed, as before
            var result = task.HasReachedEnd ? task.Result : TaskRunResult.Timeout;
            if (!task.HasReachedEnd || result == TaskRunResult.Skipped)
                document.LastExecutionUtc = DateTime.UtcNow;

            try
            {
                var durationMs = (long)(DateTime.Now - capsule.StartTime).TotalMilliseconds;
                await _store.Finish(document, capsule.RunId, RunningOn, result, durationMs);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"--- Failed to store the finish of {capsule.Name}: {ex.Message}");
            }
        }
        
        TaskIgnores.ValidateIgnoreTasks();
        foreach (var (_, taskCapsule) in RunningTasks)
        {
            await taskCapsule.Validate();
            if (DateTime.UtcNow - taskCapsule.LastHeartbeatUtc < TaskStateStore.HeartbeatInterval)
                continue;

            taskCapsule.LastHeartbeatUtc = DateTime.UtcNow;
            try
            {
                await _store.Heartbeat(taskCapsule.TaskDefinition.Document, taskCapsule.RunId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"--- Failed heartbeat of {taskCapsule.Name}: {ex.Message}");
            }
        }
    }

    protected override async Task ExecuteTick()
    {
        await HandleCurrentTasks();
        UpdateThrottle();
        _minute.Observe(this);
        await FlushMinuteStats();
        if (_shutdownRequestedDate != null && _rebuildOnShutdown && SelfUpdateService.State is SelfUpdateState.Failed or SelfUpdateState.NothingChanged)
        {
            // Failed build costs nothing: leave shutdown mode and keep running the current version
            Console.WriteLine(SelfUpdateService.State == SelfUpdateState.Failed
                ? "--- Rebuild failed, shutdown cancelled"
                : "--- Nothing changed, shutdown cancelled");
            _shutdownRequestedDate = null;
            _rebuildOnShutdown = false;
            OnStateChanged?.Invoke();
        }

        if (_shutdownRequestedDate != null && _drainOnly)
        {
            Console.WriteLine("--- Draining, waiting for the new build. Running: " + string.Join(", ", RunningTasks.Values.Select(x => x.Name)));
            return;
        }

        if (_shutdownRequestedDate != null)
        {
            if ((DateTime.Now - _shutdownRequestedDate.Value).TotalMinutes < 25 && RunningTasks.Count > 0)
            {
                Console.WriteLine("--- Under shutdown mode. Waiting: " + string.Join(", ", RunningTasks.Values.Select(x => x.Name)));
                return;
            }

            if (_rebuildOnShutdown && SelfUpdateService.State != SelfUpdateState.Succeeded)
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
        
        await RefreshSharedGuard();
        await EnsureSharedDocuments();
        if (IsSharedAllowed)
            await RefreshSharedDocuments();

        var candidates = new List<TaskDefinition>();
        var taskDefinitions = Tasks
            .Where(x => x.Document != null)
            .OrderByDescending(x => x.PriorityIndex)
            .ThenByDescending(x => x.Document.LastExecutionUtc)
            .ToList();
        
        foreach (var taskDefinition in taskDefinitions)
        {
            if (TaskIgnores.Any(x => x.Name == taskDefinition.Name))
                continue;
            
            if (RunningTasks.Any(x => x.Value.Name == taskDefinition.Name))
                continue;

            if (taskDefinition.RunMode == TaskRunMode.WebOnly && !IsWebServer)
                continue;

            if (taskDefinition.IsShared && (!IsSharedAllowed || IsLockedElsewhere(taskDefinition)))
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
            
            var taskCapsule = new TaskCapsule(this, _store, candidate);
            var canRun = await taskCapsule.TryStart(forceExecute: false);
            if (canRun)
            {
                Console.WriteLine($" ++ adding task {taskCapsule.Name}");
                RunningTasks.TryAdd(taskCapsule.RunId, taskCapsule);
                _minute.StartedTasks.Add(taskCapsule.Name);
                heavyStarted |= isHeavy;
            }
        }
        
        Console.WriteLine($"Tick (exe) (running: {RunningTasks.Count}/{CurrentLimit}, ct: {_completedTasks.Count}) {LoadLog()}");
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
    /// The app exits only after the build succeeded; a failed build or no new commits cancel the shutdown.
    /// </param>
    /// <param name="forceBuild">Build even if nothing changed since the running build.</param>
    public void RequestShutdown(bool rebuild = false, bool forceBuild = false)
    {
        if (TaskManagerConstants.CanPerformRestart == false)
            return;

        if (_shutdownRequestedDate != null && _drainOnly && !rebuild)
        {
            // drained for a distributed build: the 25 min wait for running tasks starts now
            Console.WriteLine("[[- TASK MANAGER RECEIVED RESTART (drain -> shutdown)");
            _drainOnly = false;
            _shutdownRequestedDate = DateTime.Now;
            OnStateChanged?.Invoke();
            return;
        }

        if (_shutdownRequestedDate != null)
        {
            Console.WriteLine("[[- TASK MANAGER RECEIVED RESTART (already in shutdown mode -- ignored)");
            return;
        }

        Console.WriteLine($"[[- TASK MANAGER RECEIVED RESTART (rebuild: {rebuild})");
        _rebuildOnShutdown = rebuild;
        _shutdownRequestedDate = DateTime.Now;
        if (rebuild)
            SelfUpdateService.StartRebuild(forceBuild);

        OnStateChanged?.Invoke();
    }

    // restart on the current version. A rebuild or a downloaded build already waiting to restart is left alone
    public void RequestRestart()
    {
        if (_shutdownRequestedDate != null && !_drainOnly)
            return;

        RequestShutdown();
        _restartOnly = _shutdownRequestedDate != null;
    }

    public void CancelRestart()
    {
        if (!_restartOnly)
            return;

        Console.WriteLine("[[- TASK MANAGER RESTART CANCELLED");
        _restartOnly = false;
        _shutdownRequestedDate = null;
        OnStateChanged?.Invoke();
    }

    public void RequestDrain()
    {
        if (TaskManagerConstants.CanPerformRestart == false || _shutdownRequestedDate != null)
            return;

        Console.WriteLine("[[- TASK MANAGER DRAIN (no new tasks until the new build)");
        _drainOnly = true;
        _shutdownRequestedDate = DateTime.Now;
        OnStateChanged?.Invoke();
    }

    public void CancelDrain()
    {
        if (!_drainOnly)
            return;

        Console.WriteLine("[[- TASK MANAGER DRAIN CANCELLED");
        _drainOnly = false;
        _shutdownRequestedDate = null;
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
        if (_completedTasks.TryAdd(task.RunId, task))
            Console.WriteLine($" -- finished task {task.Name}");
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
        
        if (task.Document == null)
        {
            Console.WriteLine($" ||| RequestTaskExecution. No state yet: {taskName}");
            return;
        }

        Console.WriteLine($" ||| RequestTaskExecution. Scheduled: {taskName}");
        task.Document.LastExecutionUtc = DateTime.MinValue;
        task.Document.LastSuccessExecutionInUtc = DateTime.MinValue;
        task.ImmediateExecutionRequested = true;
        // shared: any machine picks it up
        _ = _store.ResetDates(task.Document);
    }

    public TaskManagerSyncResponse GetSyncModel()
        => new()
        {
            PausedUntil = PauseUntil,
            TaskIgnores = TaskIgnores.ToList(),
        };
}