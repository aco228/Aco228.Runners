using Aco228.Runners.Core;
using Aco228.Runners.Helpers.Resources;

namespace Aco228.Runners.Services.Background;

public record ResourceMinute(
    double CpuAvg, double CpuMin, double CpuMax,
    double RamAvg, double RamMin, double RamMax);

// Samples machine CPU and RAM every 2s. Current is the average of the last 30s so a short spike
// (a GC, one burst) does not throttle the task manager.
public class ResourceMonitorService : HostServiceBase
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    public static ResourceMonitorService? Instance { get; private set; }
    protected override TimeSpan DelayBetweenRetries => TimeSpan.FromSeconds(2);

    private readonly MachineResourceReader _reader = new();
    private readonly Queue<(DateTime Time, ResourceLoad Load)> _samples = new();
    private readonly List<ResourceLoad> _minuteSamples = new();
    private readonly object _lock = new();

    public ResourceLoad? Current { get; private set; }

    public ResourceMonitorService()
    {
        Instance = this;
    }

    protected override Task InitializeInternal() => Task.CompletedTask;

    protected override Task ExecuteTick()
    {
        var load = _reader.Read();
        if (load == null)
            return Task.CompletedTask;

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _samples.Enqueue((now, load));
            while (_samples.Count > 0 && now - _samples.Peek().Time > Window)
                _samples.Dequeue();

            _minuteSamples.Add(load);
            Current = new ResourceLoad(
                _samples.Average(x => x.Load.CpuPercent),
                _samples.Average(x => x.Load.RamPercent));
        }

        return Task.CompletedTask;
    }

    // Aggregate of the raw samples since the previous call, null when nothing was sampled
    public ResourceMinute? TakeMinute()
    {
        lock (_lock)
        {
            if (_minuteSamples.Count == 0)
                return null;

            var minute = new ResourceMinute(
                _minuteSamples.Average(x => x.CpuPercent),
                _minuteSamples.Min(x => x.CpuPercent),
                _minuteSamples.Max(x => x.CpuPercent),
                _minuteSamples.Average(x => x.RamPercent),
                _minuteSamples.Min(x => x.RamPercent),
                _minuteSamples.Max(x => x.RamPercent));
            _minuteSamples.Clear();
            return minute;
        }
    }
}
