using Aco228.Common;
using Aco228.Common.Models;
using Aco228.MongoDb.Extensions.RepoExtensions;
using Aco228.MongoDb.Services;
using Aco228.Runners.Documents;
using Aco228.Runners.Models.Resources;
using MongoDB.Driver;

namespace Aco228.Runners.Services;

public interface IHostMachineService
{
    HostMachineContract GetMachineContract();
    string Name { get; }
    string ApplicationName { get; }
    HostMachineType MachineType { get; }
    ResourceThresholds ResourceThresholds { get; }
    Task<IHostMachineService> Initialize();
    internal Task Tick();
}

public class HostMachineService : IHostMachineService
{
    // set by the app at startup, used only when the machine has no type yet
    public static HostMachineType DefaultMachineType { get; set; } = HostMachineType.Deamon;

    private readonly HostMachineContract _machineContract;

    public HostMachineContract GetMachineContract() => _machineContract;
    public string Name => _machineContract.MachineName;
    public string ApplicationName => _machineContract.ApplicationName;
    public HostMachineType MachineType => _document?.MachineType ?? DefaultMachineType;
    public ResourceThresholds ResourceThresholds
        => HostMachineTypes.Resolve(MachineType, _document?.ResourceStopPercent, _document?.ResourceResumePercent);
    private IMongoRepo<HostMachineDocument> HostMachineRepo { get; set; }
    private HostMachineDocument? _document = null;

    public HostMachineService(HostMachineContract machineContract)
    {
        _machineContract = machineContract;
    }
    
    public async Task<IHostMachineService> Initialize()
    {
        if (_document != null)
            return this;
        
        HostMachineRepo = ServiceProviderHelper.GetService<IMongoRepo<HostMachineDocument>>()!;
        _document = await HostMachineRepo.FirstOrDefault(x => x.ApplicationName == ApplicationName && x.MachineName == Name);
        if (_document == null)
        {
            _document = new()
            {
                ApplicationName = _machineContract.ApplicationName,
                MachineName = _machineContract.MachineName,
            };
        }
        
        _document.MachineType ??= DefaultMachineType;
        _document.StartTimeUtc =  DateTime.UtcNow;
        _document.TaskSchemaVersion = Background.TaskManagerService.TaskSchemaVersion;
        await HostMachineRepo.InsertOrUpdateAsync(_document);

        return this;
    }

    public async Task Tick()
    {
        // only the tick time: a full replace would overwrite flags changed from the UI
        _document!.LastTickUtc = DateTime.UtcNow;
        await HostMachineRepo.GetCollection().UpdateOneAsync(
            Builders<HostMachineDocument>.Filter.Eq(x => x.Id, _document.Id),
            Builders<HostMachineDocument>.Update.Set(x => x.LastTickUtc, _document.LastTickUtc));

        // pick up the machine type and marks changed from the UI
        var current = await HostMachineRepo.FirstOrDefault(x => x.Id == _document.Id);
        if (current == null)
            return;

        _document.MachineType = current.MachineType ?? _document.MachineType;
        _document.ResourceStopPercent = current.ResourceStopPercent;
        _document.ResourceResumePercent = current.ResourceResumePercent;
    }
}