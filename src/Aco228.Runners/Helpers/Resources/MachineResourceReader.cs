using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Aco228.Runners.Helpers.Resources;

public record ResourceLoad(double CpuPercent, double RamPercent)
{
    public double Peak => Math.Max(CpuPercent, RamPercent);
}

// Machine wide CPU and RAM usage. Windows hosts read the OS counters, Linux reads the cgroup limits
// when the process runs in a limited container, otherwise /proc. Other platforms return null.
internal class MachineResourceReader
{
    private const string CgroupRoot = "/sys/fs/cgroup";
    private (double Busy, double Total)? _lastCpu;

    public ResourceLoad? Read()
    {
        try
        {
            var cpu = ReadCpuCounters();
            var ram = ReadRamPercent();
            if (cpu == null || ram == null)
                return null;

            var last = _lastCpu;
            _lastCpu = cpu;
            if (last == null)
                return null;

            var totalDelta = cpu.Value.Total - last.Value.Total;
            var busyDelta = cpu.Value.Busy - last.Value.Busy;
            if (totalDelta <= 0)
                return null;

            var cpuPercent = Math.Clamp(busyDelta / totalDelta * 100, 0, 100);
            return new ResourceLoad(cpuPercent, Math.Clamp(ram.Value, 0, 100));
        }
        catch
        {
            return null;
        }
    }

    private static (double Busy, double Total)? ReadCpuCounters()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
                return null;

            // kernel time includes idle time
            var total = (double)kernel + user;
            return (total - idle, total);
        }

        if (OperatingSystem.IsLinux())
            return ReadCgroupCpu() ?? ReadProcCpu();

        return null;
    }

    private static double? ReadRamPercent()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
                return null;

            return (double)(status.ullTotalPhys - status.ullAvailPhys) / status.ullTotalPhys * 100;
        }

        if (OperatingSystem.IsLinux())
            return ReadCgroupRam() ?? ReadProcRam();

        return null;
    }

    private static (double Busy, double Total)? ReadCgroupCpu()
    {
        var cpuMax = ReadFile(Path.Combine(CgroupRoot, "cpu.max"))?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (cpuMax is not { Length: 2 } || cpuMax[0] == "max")
            return null;

        if (!double.TryParse(cpuMax[0], CultureInfo.InvariantCulture, out var quota)
            || !double.TryParse(cpuMax[1], CultureInfo.InvariantCulture, out var period)
            || quota <= 0 || period <= 0)
            return null;

        var usageLine = ReadFile(Path.Combine(CgroupRoot, "cpu.stat"))?
            .Split('\n')
            .FirstOrDefault(x => x.StartsWith("usage_usec "));
        if (usageLine == null || !double.TryParse(usageLine.Split(' ')[1], CultureInfo.InvariantCulture, out var usageUsec))
            return null;

        var wallUsec = Stopwatch.GetTimestamp() * 1_000_000d / Stopwatch.Frequency;
        return (usageUsec, wallUsec * (quota / period));
    }

    private static (double Busy, double Total)? ReadProcCpu()
    {
        var line = ReadFile("/proc/stat")?.Split('\n').FirstOrDefault(x => x.StartsWith("cpu "));
        if (line == null)
            return null;

        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Take(8)
            .Select(x => double.Parse(x, CultureInfo.InvariantCulture))
            .ToArray();
        if (values.Length < 5)
            return null;

        var total = values.Sum();
        var idle = values[3] + values[4];
        return (total - idle, total);
    }

    private static double? ReadCgroupRam()
    {
        var max = ReadFile(Path.Combine(CgroupRoot, "memory.max"))?.Trim();
        if (max == null || max == "max" || !double.TryParse(max, CultureInfo.InvariantCulture, out var limit) || limit <= 0)
            return null;

        var currentText = ReadFile(Path.Combine(CgroupRoot, "memory.current"))?.Trim();
        if (currentText == null || !double.TryParse(currentText, CultureInfo.InvariantCulture, out var current))
            return null;

        // page cache the kernel can drop is not real pressure
        var inactiveFile = ReadFile(Path.Combine(CgroupRoot, "memory.stat"))?
            .Split('\n')
            .FirstOrDefault(x => x.StartsWith("inactive_file "));
        if (inactiveFile != null && double.TryParse(inactiveFile.Split(' ')[1], CultureInfo.InvariantCulture, out var inactive))
            current = Math.Max(0, current - inactive);

        return current / limit * 100;
    }

    private static double? ReadProcRam()
    {
        var lines = ReadFile("/proc/meminfo")?.Split('\n');
        if (lines == null)
            return null;

        double? ReadKb(string key)
        {
            var line = lines.FirstOrDefault(x => x.StartsWith(key + ":"));
            var value = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
            return value != null && double.TryParse(value, CultureInfo.InvariantCulture, out var kb) ? kb : null;
        }

        var total = ReadKb("MemTotal");
        var available = ReadKb("MemAvailable");
        if (total is not > 0 || available == null)
            return null;

        return (total.Value - available.Value) / total.Value * 100;
    }

    private static string? ReadFile(string path)
        => File.Exists(path) ? File.ReadAllText(path) : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
