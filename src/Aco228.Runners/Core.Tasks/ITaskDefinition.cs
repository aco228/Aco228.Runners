using Aco228.Common;
using Aco228.MongoDb.Extensions.MongoDocuments;
using Aco228.Runners.Documents;
using Aco228.Runners.Models.Resources;
using Aco228.Runners.Models.Tasks;
using Aco228.Runners.Models.Timings;


namespace Aco228.Runners.Core.Tasks;

public interface ITaskDefinition
{
    string? Category { get; }
    Type Type { get; }
    string Name { get; }
    TaskStateDocument Document { get;}
    DateTime? LastExecutionInUtc { get; }
    DateTime? LastSuccessExecutionInUtc { get; }
}

public class TaskDefinition : TaskDateDefinition, ITaskDefinition
{
    public string? Category { get; set; }
    public Type Type { get; set; }
    public string Name => Type.Name;
    public TaskStateDocument Document { get; internal set; }
    public TaskRunMode RunMode { get; set; } = TaskRunMode.Shared;
    public bool IsShared => RunMode == TaskRunMode.Shared;
    public override HourWindow From => Document.From;
    public override HourWindow To => Document.To;
    public override DelayWindow Delay => Document.Delay;
    public override DelayWindow? DelaySuccess => Document.DelaySuccess;
    public override List<DayOfWeek>? OnlyOnDays => Document.OnlyOnDays;
    public override DateTime? LastExecutionInUtc => Document?.LastExecutionUtc;
    public override DateTime? LastSuccessExecutionInUtc => Document?.LastSuccessExecutionInUtc;
    public int PriorityIndex { get; set; } = 0;
    public TaskResourceProfile ResourceProfile { get; set; } = TaskResourceProfile.Light;
    public bool IsHeavyAllowedOnWebServer { get; set; } = false;
    public bool? ImmediateExecutionRequested { get; set; } = false;

    public TaskDefinition(Type type)
    {
        Type = type;
    }

    public TaskBase CreateInstance()
    {
        var instance = Activator.CreateInstance(Type) as TaskBase;
        Category = instance!.Category;
        ResourceProfile = instance.ResourceProfile;
        IsHeavyAllowedOnWebServer = instance.IsHeavyAllowedOnWebServer;
        RunMode = TaskCollection.RunModes.TryGetValue(Type, out var registeredMode) ? registeredMode : instance.RunMode;
        return instance;
    }

    public TaskBase Initialize()
    {
        var task =  ServiceProviderHelper.ConstructByType(Type) as TaskBase;
        task.Document = Document;
        task.Name = Name;
        task.TaskDefinition = this;
        return task;
    }
}
