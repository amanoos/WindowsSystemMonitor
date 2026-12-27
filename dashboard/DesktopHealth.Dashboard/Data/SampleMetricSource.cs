using DesktopHealth.Dashboard.Health;

namespace DesktopHealth.Dashboard.Data;

public enum SampleScenario { Healthy, SlowingDisk, OverheatingBuild }

/// <summary>Made-up readings for a made-up PC, used until the collector has written its database.
/// Every range below is a guess. Values depend only on the metric and the time, so refreshes are stable.</summary>
public class SampleMetricSource(TimeProvider clock) : IMetricSource
{
    private static readonly TimeSpan ReadingInterval = TimeSpan.FromSeconds(10);
    private const int ChartPoints = 90;
    private const string Building = "building";
    private const string Idle = "idle";

    private readonly DateTimeOffset _started = clock.GetUtcNow();

    public SampleScenario Scenario { get; set; } = SampleScenario.OverheatingBuild;

    /// <param name="Max">Highest possible value; percentages of a whole stop at 100.</param>
    private record Profile(MetricDefinition Definition, NormalRange Building, NormalRange Idle, double Max = double.MaxValue);

    private static readonly Profile[] Profiles =
    [
        new(new("cpu.usage", "", "CPU usage", "%", BadDirection.High), new(35, 82), new(1, 12), 100),
        new(new("cpu.performance", "", "CPU speed vs base clock", "%", BadDirection.Low), new(96, 118), new(84, 122)),
        new(new("temperature.cpu", "CPU Package", "CPU temperature", "C", BadDirection.High), new(55, 76), new(34, 46)),
        new(new("memory.used", "", "Memory used", "%", BadDirection.High), new(42, 68), new(28, 44), 100),
        new(new("memory.committed", "", "Memory committed", "%", BadDirection.High), new(48, 70), new(34, 50), 100),
        new(new("gpu.usage", "", "GPU usage", "%", BadDirection.High), new(2, 24), new(0, 6), 100),
        new(new("gpu.memory_used", "", "GPU memory used", "MB", BadDirection.High), new(2400, 4300), new(1200, 2600)),
        new(new("temperature.gpu", "GPU Core", "GPU temperature", "C", BadDirection.High), new(38, 56), new(31, 42)),
        new(new("disk.active", "0 C:", "Disk active time", "%", BadDirection.High), new(4, 34), new(0, 6), 100),
        new(new("disk.queue", "0 C:", "Disk queue length", "count", BadDirection.High), new(0, 1.1), new(0, 0.3)),
        new(new("disk.read_latency", "0 C:", "Disk read latency", "ms", BadDirection.High), new(0.3, 2.8), new(0.1, 1.2)),
        new(new("disk.write_latency", "0 C:", "Disk write latency", "ms", BadDirection.High), new(0.2, 2.2), new(0.1, 1)),
        new(new("disk.free_mb", "C:", "Free space", "GB", BadDirection.Low), new(25, 1000, 17), new(25, 1000, 17)),
    ];

    public Task<SystemSnapshot> GetSnapshotAsync(TimeSpan window, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var step = TimeSpan.FromTicks(Math.Max(ReadingInterval.Ticks, window.Ticks / ChartPoints));

        var metrics = Profiles.Select((p, i) => new MetricSeries(
            p.Definition,
            p.Building,
            Readings(p, i, now, TimeSpan.FromMinutes(10), ReadingInterval),
            Readings(p, i, now, window, step))).ToList();

        return Task.FromResult(new SystemSnapshot(now, Align(now, ReadingInterval), ReadingInterval, step, Building, metrics));
    }

    private static DateTimeOffset Align(DateTimeOffset at, TimeSpan step) => new(at.Ticks - at.Ticks % step.Ticks, TimeSpan.Zero);

    private List<MetricReading> Readings(Profile profile, int seed, DateTimeOffset now, TimeSpan window, TimeSpan step)
    {
        var latest = Align(now, step);
        var count = (int)(window / step);
        return Enumerable.Range(0, count + 1)
            .Select(i => latest - step * (count - i))
            .Select(at => ReadingAt(profile, seed, at))
            .ToList();
    }

    private MetricReading ReadingAt(Profile profile, int seed, DateTimeOffset at)
    {
        // The sample PC sat idle until 48 minutes before the page was opened; the trouble came 16 minutes later.
        var building = at >= _started - TimeSpan.FromMinutes(48);
        var range = building ? profile.Building : profile.Idle;
        var problem = Math.Clamp((at - _started + TimeSpan.FromMinutes(32)) / TimeSpan.FromMinutes(22), 0, 1);

        double value;
        if (profile.Definition.Id == "disk.free_mb")
        {
            value = 410;
        }
        else
        {
            var seconds = at.ToUnixTimeSeconds();
            var minutes = seconds / 60.0;
            var swing = 0.45 * Math.Sin(minutes / 7 + seed) + 0.25 * Math.Sin(minutes / 2.3 + seed * 2);
            var noise = 0.3 * (Hash(seconds / 10, seed) - 0.5);
            value = range.Low + range.Width * (0.5 + (swing + noise) * 0.5) + problem * ShiftFor(profile.Definition.Id);
        }

        return new MetricReading(at, Math.Clamp(value, 0, profile.Max), building ? Building : Idle, range);
    }

    private double ShiftFor(string metricId) => (Scenario, metricId) switch
    {
        (SampleScenario.OverheatingBuild, "temperature.cpu") => 35,
        (SampleScenario.OverheatingBuild, "cpu.performance") => -48,
        (SampleScenario.OverheatingBuild, "memory.used") => 19,
        (SampleScenario.SlowingDisk, "disk.read_latency") => 2.1,
        (SampleScenario.SlowingDisk, "disk.active") => 24,
        _ => 0
    };

    /// <summary>A repeatable pseudo-random number from 0 to 1.</summary>
    private static double Hash(long tick, int seed)
    {
        var x = (ulong)tick * 0x9E3779B97F4A7C15UL + (ulong)seed * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 30)) * 0x94D049BB133111EBUL;
        return (x >> 40) / (double)(1 << 24);
    }
}
