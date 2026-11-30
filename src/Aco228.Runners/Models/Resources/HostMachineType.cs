namespace Aco228.Runners.Models.Resources;

public enum HostMachineType
{
    Deamon = 0,
    WebServer = 1,
}

public enum TaskResourceProfile
{
    Light = 0,
    // starts Chromium or does local image work, held back while the machine is throttled
    Heavy = 1,
}

public record ResourceThresholds(int StopPercent, int ResumePercent);

public static class HostMachineTypes
{
    // a deamon only runs tasks and can use the whole machine, a web server keeps room to serve the web
    public static ResourceThresholds Defaults(HostMachineType type) => type switch
    {
        HostMachineType.WebServer => new(85, 70),
        _ => new(95, 85),
    };

    public static ResourceThresholds Resolve(HostMachineType type, int? stopPercent, int? resumePercent)
    {
        var defaults = Defaults(type);
        var stop = Math.Clamp(stopPercent ?? defaults.StopPercent, 10, 100);
        var resume = Math.Clamp(resumePercent ?? defaults.ResumePercent, 5, 100);
        if (resume >= stop)
            resume = Math.Max(5, stop - 10);

        return new(stop, resume);
    }
}
