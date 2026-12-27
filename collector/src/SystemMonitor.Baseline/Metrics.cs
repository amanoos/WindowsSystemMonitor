namespace SystemMonitor.Baseline;

/// <param name="MinHalfBand">
/// The normal range is never narrower than median +/- this, so that a very steady
/// metric does not look abnormal after a tiny change. Starting guesses.
/// </param>
public sealed record MetricDefinition(
    string Id, string Unit, string Label, string BadWhen, string Kind, double MinHalfBand, double? Max = null);

public static class MetricCatalog
{
    public static readonly IReadOnlyDictionary<string, MetricDefinition> All = new MetricDefinition[]
    {
        new("cpu.usage", "%", "CPU usage", "high", "range", 5, 100),
        new("cpu.performance", "%", "CPU speed vs base clock", "low", "range", 5),
        new("memory.used", "%", "Memory used", "high", "range", 5, 100),
        new("memory.committed", "%", "Memory committed", "high", "range", 5, 100),
        new("memory.pages_input", "count/s", "Hard page faults", "high", "range", 50),
        new("disk.active", "%", "Disk active time", "high", "range", 5, 100),
        new("disk.read_latency", "ms", "Disk read latency", "high", "range", 2),
        new("disk.write_latency", "ms", "Disk write latency", "high", "range", 2),
        new("disk.queue", "count", "Disk queue length", "high", "range", 0.5),
        new("disk.read", "MB/s", "Disk read", "none", "range", 1),
        new("disk.write", "MB/s", "Disk write", "none", "range", 1),
        new("disk.free", "%", "Free space", "low", "capacity", 0, 100),
        new("disk.free_mb", "MB", "Free space", "low", "capacity", 0),
        new("network.received", "MB/s", "Network received", "none", "range", 0.5),
        new("network.sent", "MB/s", "Network sent", "none", "range", 0.5),
        new("gpu.usage", "%", "GPU usage", "high", "range", 5, 100),
        new("gpu.video_decode", "%", "GPU video decode", "none", "range", 5, 100),
        new("gpu.memory_used", "MB", "GPU memory used", "high", "range", 200),
        new("temperature.cpu", "C", "CPU temperature", "high", "range", 3),
        new("temperature.gpu", "C", "GPU temperature", "high", "range", 3),
        new("temperature.disk", "C", "Disk temperature", "high", "range", 3),
    }.ToDictionary(m => m.Id);
}

public readonly record struct MetricValue(string Id, string Instance, double Value);

public sealed record ProcessUsage(string Name, int Instances, double CpuPercent, double MemoryMb, double IoMbPerSecond);

public sealed record Sample(
    DateTimeOffset Time, TimeSpan Interval, string Activity,
    IReadOnlyList<MetricValue> Values, IReadOnlyList<ProcessUsage> TopProcesses);
