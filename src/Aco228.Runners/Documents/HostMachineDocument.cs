using Aco228.MongoDb.Models;
using Aco228.MongoDb.Models.Attributes;
using Aco228.Runners.Models.Resources;
using MongoDB.Bson.Serialization.Attributes;

namespace Aco228.Runners.Documents;

[BsonCollection("HostMachines")]
[BsonIgnoreExtraElements]
public class HostMachineDocument : MongoDocument
{
    public required string MachineName { get; set; }
    public required string ApplicationName { get; set; }
    
    public DateTime? LastTickUtc { get; set; }
    public DateTime? StartTimeUtc { get; set; }

    // TaskManagerService.TaskSchemaVersion of the running app, null for apps from before TaskStates
    public int? TaskSchemaVersion { get; set; }

    // set from the app on first start, changeable from the UI
    public HostMachineType? MachineType { get; set; }

    // overrides of the machine type CPU/RAM marks, null = machine type default
    public int? ResourceStopPercent { get; set; }
    public int? ResourceResumePercent { get; set; }

    // set from the UI, read by the facebook scrape task on every run
    public bool IsFacebookScrapeEnabled { get; set; }

    // set from the UI, read by the adplexity scrape task on every run
    public bool IsAdplexityScrapeEnabled { get; set; }

    // set from the UI: this app instance may build apps for the distributed build (never on debug machines)
    public bool CanBuild { get; set; }

    // set from the UI: notify on slack when the machine stops sending heartbeats
    public bool IsOfflineAlertEnabled { get; set; }
    public DateTime? LastOfflineAlertUtc { get; set; }

    // distributed build: build id the app runs and what it is doing with the next build, written by the app
    public string? BuildId { get; set; }
    public string? BuildState { get; set; }
    public DateTime? BuildStateUtc { get; set; }

    // restart only: the request the app is restarting for, what it is doing, and the last request it has restarted for
    public string? RestartId { get; set; }
    public string? RestartState { get; set; }
    public DateTime? RestartStateUtc { get; set; }
    public string? RestartedId { get; set; }
}