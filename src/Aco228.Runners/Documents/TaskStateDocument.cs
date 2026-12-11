using Aco228.MongoDb.Models;
using Aco228.MongoDb.Models.Attributes;
using Aco228.Runners.Models.Tasks;
using Aco228.Runners.Models.Timings;
using MongoDB.Bson.Serialization.Attributes;

namespace Aco228.Runners.Documents;

// Replaces the old "Tasks" collection. Shared tasks have one document with Owner = SharedOwner,
// the rest one document per machine. Timings come from code on every start; only run state is written here.
[BsonCollection("TaskStates")]
[BsonIgnoreExtraElements]
public class TaskStateDocument : MongoDocument
{
    public const string SharedOwner = "shared";
    // a lock whose heartbeat is older than this is free: its machine stopped
    public static readonly TimeSpan LockExpiry = TimeSpan.FromMinutes(5);

    [MongoIndex] public required string Name { get; set; }
    public required string Owner { get; set; }
    public TaskRunMode Mode { get; set; }

    public HourWindow From { get; set; }
    public HourWindow To { get; set; }
    public DelayWindow Delay { get; set; }
    public DelayWindow? DelaySuccess { get; set; }
    public List<DayOfWeek>? OnlyOnDays { get; set; }
    public double MaximumExecutionMinutes { get; set; }

    public DateTime? LastExecutionUtc { get; set; }
    public DateTime? LastSuccessExecutionInUtc { get; set; }

    // lock of the current run, free when RunId is null or HeartbeatUtc is older than the lock expiry
    public string? RunId { get; set; }
    public string? RunningOn { get; set; }
    public DateTime? RunStartedUtc { get; set; }
    public DateTime? HeartbeatUtc { get; set; }

    public DateTime? LastFinishedUtc { get; set; }
    public string? LastFinishedOn { get; set; }
    public TaskRunResult LastResult { get; set; }
    public long? LastDurationMs { get; set; }
}
