namespace PerfAlerts.Core;

/// <summary>Metric ids from the shared data format (collector/docs/data-format.md) that the rules use.</summary>
public static class Metrics
{
    public const string CpuUsage = "cpu.usage";
    /// <summary>CPU speed relative to its base clock. Turbo can push it over 100.</summary>
    public const string CpuPerformance = "cpu.performance";
    public const string CpuTemperature = "temperature.cpu";
    public const string GpuTemperature = "temperature.gpu";
    public const string MemoryUsed = "memory.used";
    public const string MemoryCommitted = "memory.committed";
    public const string DiskReadLatency = "disk.read_latency";
    public const string DiskWriteLatency = "disk.write_latency";
    public const string DiskFreePercent = "disk.free";
    public const string DiskFreeMb = "disk.free_mb";
}

/// <summary>The activity names the collector writes with every sample.</summary>
public static class Activities
{
    public const string Building = "building";
    public const string Ripping = "ripping";
    public const string Watching = "watching";
    public const string Idle = "idle";
    public const string General = "general";
}

/// <param name="Instance">Drive, disk or sensor; empty when the metric has only one.</param>
public readonly record struct MetricKey(string Id, string Instance = "");

/// <param name="CpuPercent">Share of the whole machine, 0-100.</param>
/// <param name="IoMbPerSec">File, device and network traffic together; Windows doesn't separate them cheaply.</param>
public sealed record ProcessUsage(string Name, int Instances, double CpuPercent, double MemoryMb, double IoMbPerSec);

/// <summary>A metric that is absent from Values was not available. It is not zero.</summary>
public sealed record Sample(
    DateTimeOffset Timestamp,
    TimeSpan Interval,
    string Activity,
    IReadOnlyDictionary<MetricKey, double> Values,
    IReadOnlyList<ProcessUsage> Processes)
{
    /// <summary>The highest reading across instances, such as the hottest of several CPU sensors.</summary>
    public double? Highest(string metricId)
    {
        double? highest = null;
        foreach (var (key, value) in Values)
            if (key.Id == metricId && (highest is null || value > highest)) highest = value;
        return highest;
    }
}

public sealed record NormalRange(double Low, double Median, double High);

/// <summary>What is normal on this machine. Returns null while it is still being learned.</summary>
public interface IBaseline
{
    NormalRange? Get(MetricKey key, string activity);
}

/// <summary>Where samples come from: the collector's database, or a simulation.</summary>
public interface ISampleSource
{
    IAsyncEnumerable<Sample> ReadAsync(CancellationToken cancellationToken);
}

public interface IAlertSink
{
    Task PublishAsync(Alert alert, CancellationToken cancellationToken);
}

public enum AlertLevel { Normal = 0, EarlyWarning = 1, Degraded = 2 }

public enum Confidence { Unknown, Possible, Likely }

/// <param name="RelatedRuleId">Set when another rule describes the same problem, so only one notification is shown.</param>
public sealed record Cause(string Text, Confidence Confidence, string? RelatedRuleId = null);

/// <summary>A change of level for one rule. Level Normal means the problem has cleared.</summary>
/// <param name="Notify">False when it should be recorded but not shown, for example a repeat.</param>
public sealed record Alert(
    DateTimeOffset Timestamp,
    string RuleId,
    string Instance,
    AlertLevel Level,
    AlertLevel PreviousLevel,
    string Title,
    string Problem,
    Cause Cause,
    double? Value,
    bool Notify);
