namespace PerfAlerts.Core;

public enum BadDirection { High, Low }

public enum CauseKind { Cpu, Memory, Disk, Throttling, Temperature, DiskSpace }

/// <summary>
/// One detection rule. A sample breaches a level when it is outside this machine's normal range AND
/// past the fixed limit. The fixed limit stops alerts such as "CPU is 14%, normally 3-10%".
/// </summary>
public sealed record Rule
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string MetricId { get; init; }
    public required string Unit { get; init; }
    public required CauseKind CauseKind { get; init; }

    /// <summary>Rules in one group describe one problem to the user, so they share a notification.</summary>
    public required string Group { get; init; }

    public BadDirection Direction { get; init; } = BadDirection.High;

    public required double WarningLimit { get; init; }
    public required double DegradedLimit { get; init; }
    public required TimeSpan WarningAfter { get; init; }
    public required TimeSpan DegradedAfter { get; init; }

    /// <summary>False for limits that don't depend on this machine's history, such as free disk space.</summary>
    public bool UsesBaseline { get; init; } = true;

    /// <summary>High load is expected while building or ripping, so it has to last this many times longer to alert.</summary>
    public double BusyActivityFactor { get; init; } = 1;

    /// <summary>Only judge samples where this is true. The string is the instance, such as "C:".</summary>
    public Func<Sample, string, bool>? AppliesTo { get; init; }

    /// <summary>Also warn when the value climbs steadily and will reach the degraded limit within this time.</summary>
    public TimeSpan? WarnIfReachingLimitWithin { get; init; }

    /// <summary>Divide by this for display, for example 1024 to show MB as GB.</summary>
    public double DisplayDivisor { get; init; } = 1;

    internal string GroupKey(string instance) =>
        CauseKind is CauseKind.Disk or CauseKind.DiskSpace ? $"{Group}|{instance}" : Group;

    internal string Format(double value) => $"{value / DisplayDivisor:0.#}{Unit}";
}

/// <summary>GUESS: every number here is a starting point to tune once there is real history from this desktop.</summary>
public static class DefaultRules
{
    private static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);

    public static IReadOnlyList<Rule> All { get; } =
    [
        new() { Id = "cpu-busy", Group = "cpu", Name = "CPU use", MetricId = Metrics.CpuUsage, Unit = "%", CauseKind = CauseKind.Cpu,
            WarningLimit = 80, DegradedLimit = 95, WarningAfter = Min(5), DegradedAfter = Min(5), BusyActivityFactor = 4 },

        new() { Id = "memory-full", Group = "memory", Name = "Memory use", MetricId = Metrics.MemoryUsed, Unit = "%", CauseKind = CauseKind.Memory,
            WarningLimit = 85, DegradedLimit = 93, WarningAfter = Min(5), DegradedAfter = Min(2),
            WarnIfReachingLimitWithin = Min(30) },

        new() { Id = "commit-full", Group = "memory", Name = "Memory plus page file use", MetricId = Metrics.MemoryCommitted, Unit = "%", CauseKind = CauseKind.Memory,
            WarningLimit = 85, DegradedLimit = 95, WarningAfter = Min(5), DegradedAfter = Min(1) },

        new() { Id = "disk-slow-read", Group = "disk", Name = "Disk read delay", MetricId = Metrics.DiskReadLatency, Unit = " ms", CauseKind = CauseKind.Disk,
            WarningLimit = 25, DegradedLimit = 60, WarningAfter = Min(3), DegradedAfter = Min(2) },

        new() { Id = "disk-slow-write", Group = "disk", Name = "Disk write delay", MetricId = Metrics.DiskWriteLatency, Unit = " ms", CauseKind = CauseKind.Disk,
            WarningLimit = 25, DegradedLimit = 60, WarningAfter = Min(3), DegradedAfter = Min(2) },

        // An idle CPU slows down on purpose, so its speed only means something under load.
        new() { Id = "cpu-throttled", Group = "cpu-speed", Name = "CPU speed", MetricId = Metrics.CpuPerformance, Unit = "%", CauseKind = CauseKind.Throttling,
            Direction = BadDirection.Low, AppliesTo = (s, _) => s.Highest(Metrics.CpuUsage) >= 40,
            WarningLimit = 85, DegradedLimit = 65, WarningAfter = Min(3), DegradedAfter = Min(2) },

        new() { Id = "cpu-hot", Group = "cpu-temperature", Name = "CPU temperature", MetricId = Metrics.CpuTemperature, Unit = " °C", CauseKind = CauseKind.Temperature,
            WarningLimit = 85, DegradedLimit = 95, WarningAfter = Min(3), DegradedAfter = Min(1) },

        new() { Id = "gpu-hot", Group = "gpu-temperature", Name = "GPU temperature", MetricId = Metrics.GpuTemperature, Unit = " °C", CauseKind = CauseKind.Temperature,
            WarningLimit = 84, DegradedLimit = 92, WarningAfter = Min(3), DegradedAfter = Min(1) },

        // The percentage check keeps small USB sticks and nearly empty small drives quiet.
        new() { Id = "disk-space", Group = "disk-space", Name = "Free disk space", MetricId = Metrics.DiskFreeMb, Unit = " GB", DisplayDivisor = 1024, CauseKind = CauseKind.DiskSpace,
            Direction = BadDirection.Low, UsesBaseline = false,
            AppliesTo = (s, drive) => !s.Values.TryGetValue(new(Metrics.DiskFreePercent, drive), out var percent) || percent < 15,
            WarningLimit = 25 * 1024, DegradedLimit = 8 * 1024, WarningAfter = Min(1), DegradedAfter = Min(1) },
    ];
}
