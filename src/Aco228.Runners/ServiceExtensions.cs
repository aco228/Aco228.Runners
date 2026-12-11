using Aco228.Common.Extensions;
using Aco228.Common.Helpers;
using Aco228.Common.Models;
using Aco228.MongoDb.Helpers;
using Aco228.MongoDb.Services;
using Aco228.Runners.Core;
using Aco228.Runners.Core.Tasks;
using Aco228.Runners.Models.Actions.Exceptions;
using Aco228.Runners.Models.Resources;
using Aco228.Runners.Models.Tasks;
using Aco228.Runners.Services;
using Aco228.Runners.Services.Background;
using Microsoft.Extensions.DependencyInjection;

namespace Aco228.Runners;

internal static class TaskCollection
{
    public static List<Type> Tasks { get; set; } = new();
    // run mode set at registration, for tasks from libraries that can't override TaskBase.RunMode
    public static Dictionary<Type, TaskRunMode> RunModes { get; } = new();

    public static void Add(Type type, TaskRunMode? runMode = null)
    {
        if (runMode != null)
            RunModes[type] = runMode.Value;

        if (Tasks.Any(x => x.FullName == type.FullName))
            return;
        
        Tasks.Add(type);
    }
}

public static class ServiceExtensions
{
    public static void RegisterRunnersRepositories<T>(this IServiceCollection services) where T : IMongoDbContext
    {
        services.RegisterRepositoriesFromAssembly<T>(typeof(ServiceExtensions).Assembly);
    }

    public static void RegisterTaskByType(this IServiceCollection services, Type type, TaskRunMode? runMode = null)
    {
        TaskCollection.Add(type, runMode);
    }
    
    public static void RegisterTask<T>(this IServiceCollection services, TaskRunMode? runMode = null) where T : TaskBase
    {
        TaskCollection.Add(typeof(T), runMode);
    }

    public static void ClearBackgroundTasks(this IServiceCollection services)
    {
        TaskCollection.Tasks.Clear();
        TaskCollection.RunModes.Clear();
    }

    public static void RegisterTaskManager(this IServiceCollection services, bool isSyncRequired, bool canPerformRestart = true)
    {
        TaskManagerConstants.IsSyncRequired = isSyncRequired;
        TaskManagerConstants.CanPerformRestart = canPerformRestart;
        services.RegisterBackgroundServices<TaskManagerService>();
        services.RegisterBackgroundServices<ResourceMonitorService>();
    }

    public static void RegisterBackgroundServices<T>(this IServiceCollection services) where T : HostServiceBase
    {
        services.AddHostedService<T>();
    }

    public static void RegisterHostMachine(this IServiceCollection services)
    {
        var machineContract = HostMachineContract.CreateFromEnvironment();
        services.AddSingleton<IHostMachineService>(new HostMachineService(machineContract));
    }

    public static void ConfigureRunBackgroundServices(
        this IServiceCollection services,
        HostMachineContract machineContract,
        HostMachineType defaultMachineType = HostMachineType.Deamon)
    {
        HostMachineService.DefaultMachineType = defaultMachineType;
        services.AddHostedService<HeartbeatBackgroundService>();
        services.RegisterPostBuildActionAsync(async (pr) =>
        {
            await pr.GetService<IHostMachineService>()!.Initialize();
        });
    }
}