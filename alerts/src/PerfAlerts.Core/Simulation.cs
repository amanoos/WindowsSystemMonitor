namespace PerfAlerts.Core;

/// <summary>Made-up samples for tests and the demo. Nothing here is measured.</summary>
public sealed class Simulation(TimeSpan? interval = null, int seed = 1)
{
    private readonly Random _random = new(seed);
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(5);

    public DateTimeOffset Now { get; private set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A healthy, lightly used desktop.</summary>
    public static Dictionary<MetricKey, double> Healthy() => new()
    {
        [new(Metrics.CpuUsage)] = 12,
        [new(Metrics.CpuPerformance)] = 115,
        [new(Metrics.CpuTemperature, "CPU Package")] = 48,
        [new(Metrics.GpuTemperature, "GPU Core")] = 45,
        [new(Metrics.MemoryUsed)] = 45,
        [new(Metrics.MemoryCommitted)] = 40,
        [new(Metrics.DiskReadLatency, "0 C:")] = 1,
        [new(Metrics.DiskWriteLatency, "0 C:")] = 1,
        [new(Metrics.DiskFreePercent, "C:")] = 40,
        [new(Metrics.DiskFreeMb, "C:")] = 400 * 1024,
    };

    public static List<ProcessUsage> HealthyProcesses() =>
    [
        new("chrome", 14, 3, 1500, 0.2),
        new("explorer", 1, 1, 200, 0.1),
        new("claude", 5, 2, 900, 0.1),
    ];

    /// <param name="change">Edits each sample. The double is the minutes since this call began.</param>
    public IEnumerable<Sample> Run(TimeSpan duration, string activity = Activities.General,
        Action<Dictionary<MetricKey, double>, List<ProcessUsage>, double>? change = null)
    {
        var start = Now;
        while (Now - start < duration)
        {
            Now += _interval;
            var values = Healthy();
            foreach (var key in values.Keys.ToList()) values[key] *= 0.97 + _random.NextDouble() * 0.06;
            var processes = HealthyProcesses();
            change?.Invoke(values, processes, (Now - start).TotalMinutes);
            yield return new Sample(Now, _interval, activity, values, processes);
        }
    }

    public void Sleep(TimeSpan duration) => Now += duration;
}

/// <summary>Normal ranges that match <see cref="Simulation.Healthy"/>.</summary>
public sealed class SampleBaseline : IBaseline
{
    public Dictionary<MetricKey, NormalRange> Ranges { get; } = new()
    {
        [new(Metrics.CpuUsage)] = new(3, 12, 45),
        [new(Metrics.CpuPerformance)] = new(95, 115, 130),
        [new(Metrics.CpuTemperature, "CPU Package")] = new(38, 48, 72),
        [new(Metrics.GpuTemperature, "GPU Core")] = new(35, 45, 70),
        [new(Metrics.MemoryUsed)] = new(30, 45, 62),
        [new(Metrics.MemoryCommitted)] = new(25, 40, 60),
        [new(Metrics.DiskReadLatency, "0 C:")] = new(0.1, 1, 6),
        [new(Metrics.DiskWriteLatency, "0 C:")] = new(0.1, 1, 6),
    };

    public NormalRange? Get(MetricKey key, string activity) => Ranges.GetValueOrDefault(key);
}

/// <summary>Four slowdowns in a row, played faster than real time.</summary>
public sealed class DemoSource(TimeSpan delayPerSample) : ISampleSource
{
    public async IAsyncEnumerable<Sample> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var sample in Story())
        {
            await Task.Delay(delayPerSample, cancellationToken);
            yield return sample;
        }
    }

    private static IEnumerable<Sample> Story()
    {
        var simulation = new Simulation();
        var minute = TimeSpan.FromMinutes(1);
        foreach (var s in simulation.Run(3 * minute)) yield return s;

        // A program leaks memory: early warning first, then degraded.
        foreach (var s in simulation.Run(28 * minute, change: (v, p, t) =>
        {
            v[new(Metrics.MemoryUsed)] = Math.Min(97, 45 + t * 2);
            p.Add(new("node", 6, 2, 2000 + t * 900, 0.1));
        })) yield return s;
        foreach (var s in simulation.Run(6 * minute)) yield return s;

        // The CPU overheats during a build and slows itself down.
        foreach (var s in simulation.Run(6 * minute, Activities.Building, (v, p, _) =>
        {
            v[new(Metrics.CpuUsage)] = 88;
            v[new(Metrics.CpuTemperature, "CPU Package")] = 97;
            v[new(Metrics.CpuPerformance)] = 55;
            p.Add(new("MSBuild", 8, 75, 3000, 20));
        })) yield return s;
        foreach (var s in simulation.Run(6 * minute)) yield return s;

        // Something hammers the disk.
        foreach (var s in simulation.Run(6 * minute, change: (v, p, _) =>
        {
            v[new(Metrics.DiskReadLatency, "0 C:")] = 90;
            p.Add(new("MsMpEng", 1, 9, 300, 180));
        })) yield return s;
        foreach (var s in simulation.Run(6 * minute)) yield return s;

        // The system drive fills up.
        foreach (var s in simulation.Run(4 * minute, change: (v, _, _) =>
        {
            v[new(Metrics.DiskFreeMb, "C:")] = 6 * 1024;
            v[new(Metrics.DiskFreePercent, "C:")] = 1;
        })) yield return s;
        foreach (var s in simulation.Run(5 * minute)) yield return s;
    }
}
