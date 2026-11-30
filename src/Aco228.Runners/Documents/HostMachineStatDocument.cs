using Aco228.MongoDb.Models;
using Aco228.MongoDb.Models.Attributes;
using Aco228.Runners.Models.Resources;
using MongoDB.Bson.Serialization.Attributes;

namespace Aco228.Runners.Documents;

// One row per machine per minute written by the task manager, kept 7 days
[BsonCollection("HostMachineStats")]
[BsonIgnoreExtraElements]
public class HostMachineStatDocument : MongoDocument
{
    [MongoIndex] public required string MachineName { get; set; }
    public required string ApplicationName { get; set; }
    public HostMachineType MachineType { get; set; }
    [MongoTtl(Days = 7)] public DateTime MinuteUtc { get; set; }

    // null when the platform can't read CPU/RAM
    public double? CpuAvg { get; set; }
    public double? CpuMin { get; set; }
    public double? CpuMax { get; set; }
    public double? RamAvg { get; set; }
    public double? RamMin { get; set; }
    public double? RamMax { get; set; }

    public int RunningMin { get; set; }
    public int RunningMax { get; set; }
    public int HeavyRunningMax { get; set; }
    public int Limit { get; set; }
    public int MaximumPerTurn { get; set; }
    public int StopPercent { get; set; }
    public int ResumePercent { get; set; }

    public bool IsThrottled { get; set; }
    public string? ThrottleReason { get; set; }
    public bool IsPaused { get; set; }

    public List<string> RunningTasks { get; set; } = new();
    public List<string> StartedTasks { get; set; } = new();
    public List<string> HeldHeavyTasks { get; set; } = new();
}
