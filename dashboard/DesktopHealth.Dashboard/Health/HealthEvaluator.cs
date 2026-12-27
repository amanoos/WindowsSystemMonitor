using Microsoft.Extensions.Options;

namespace DesktopHealth.Dashboard.Health;

public enum DegradedRule
{
    /// <summary>Outside the normal range and past the alerts program's fixed limit, so both use the word the same way.</summary>
    AlertsLimit,

    /// <summary>Far outside the normal range, whatever the value itself.</summary>
    RangeWidth
}

/// <summary>Limits used to judge health. The defaults are guesses, to be tuned on real data.</summary>
public class HealthOptions
{
    /// <summary>The state is judged on the median over this period, so one spike does not count.</summary>
    public TimeSpan RecentPeriod { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>What turns drifting into degraded.</summary>
    public DegradedRule DegradedRule { get; set; } = DegradedRule.AlertsLimit;

    /// <summary>For DegradedRule.AlertsLimit: the limit per metric id, set in appsettings.json. They match the
    /// "degraded" limits of the alerts program. A metric without a limit can drift but is never degraded.</summary>
    public Dictionary<string, double> DegradedLimits { get; set; } = [];

    /// <summary>An idle CPU slows down on purpose, so its limit only counts while the CPU is at least this busy.</summary>
    public double CpuSpeedLimitNeedsUsePercent { get; set; } = 40;

    /// <summary>For DegradedRule.RangeWidth: how far outside the range, as a share of its width, is degraded.</summary>
    public double DegradedAtRangeWidths { get; set; } = 0.5;

    /// <summary>With no reading for this many intervals the collector has stopped or the PC slept.</summary>
    public int StaleAfterIntervals { get; set; } = 3;
}

/// <param name="Recent">Median over the recent period; what the state is judged on.</param>
/// <param name="Overshoot">Distance outside the range on the bad side, in the metric's unit; 0 when inside.</param>
/// <param name="Severity">How far outside the range compared with its width; puts the worst deviation first.</param>
public record MetricHealth(MetricSeries Series, HealthState State, double? Recent, double Overshoot, double Severity)
{
    public MetricDefinition Definition => Series.Definition;

    public string Explanation => State switch
    {
        HealthState.NoData => "No recent readings",
        HealthState.Learning => "Still learning what is normal",
        HealthState.Normal => "Within normal",
        HealthState.Degraded when Series.CurrentRange is null => "Past the fixed limit, normal still being learned",
        _ => $"{Definition.FormatDifference(Overshoot)} {(Definition.BadWhen == BadDirection.High ? "above" : "below")} normal"
    };

    /// <summary>The deviation in as few characters as a tile has room for.</summary>
    public string ShortDeviation => State is not (HealthState.Drifting or HealthState.Degraded) ? ""
        : Series.CurrentRange is null ? "Past limit"
        : (Definition.BadWhen == BadDirection.High ? "+" : "−") + Definition.FormatDifference(Overshoot).Replace("points", "pts");
}

public record SystemHealth(HealthState State, bool IsStale, IReadOnlyList<MetricHealth> Metrics)
{
    public IEnumerable<MetricHealth> Deviating => Metrics
        .Where(m => m.State is HealthState.Drifting or HealthState.Degraded)
        .OrderByDescending(m => m.State)
        .ThenByDescending(m => m.Severity);
}

public class HealthEvaluator(IOptions<HealthOptions> options)
{
    private readonly HealthOptions _options = options.Value;

    public SystemHealth Evaluate(SystemSnapshot snapshot)
    {
        var isStale = snapshot.LatestReadingAt is not { } latest
            || snapshot.TakenAt - latest > snapshot.ReadingInterval * _options.StaleAfterIntervals;

        var busyTimes = snapshot.Metrics
            .Where(m => m.Definition.Id == "cpu.usage")
            .SelectMany(m => m.Recent)
            .Where(r => r.Value >= _options.CpuSpeedLimitNeedsUsePercent)
            .Select(r => r.At)
            .ToHashSet();

        var metrics = snapshot.Metrics
            .Select(m => isStale ? new MetricHealth(m, HealthState.NoData, null, 0, 0) : Evaluate(m, snapshot.TakenAt, busyTimes))
            .ToList();

        // The worst metric decides. Missing or learning metrics never hide a problem on another one.
        var state = metrics.Count == 0 ? HealthState.NoData : metrics.Max(m => m.State);

        // Free disk space can be judged from day one. That alone must not read as "running normally"
        // while most other metrics are still learning their range.
        if (state == HealthState.Normal
            && metrics.Count(m => m.State == HealthState.Learning) >= metrics.Count(m => m.State == HealthState.Normal))
            state = HealthState.Learning;
        return new SystemHealth(state, isStale, metrics);
    }

    private MetricHealth Evaluate(MetricSeries series, DateTimeOffset now, HashSet<DateTimeOffset> cpuBusyTimes)
    {
        var recent = series.Recent.Where(r => r.At >= now - _options.RecentPeriod).ToList();
        if (recent.Count == 0)
            return new MetricHealth(series, HealthState.NoData, null, 0, 0);

        var value = Median(recent.Select(r => r.Value));

        var pastLimit = MostlyPastLimit(series.Definition, recent, cpuBusyTimes);

        // Each reading is compared with normal for what the PC was doing then, so starting a build
        // does not make the idle minutes before it look wrong, or the other way round.
        var judged = recent.Where(r => r.Range is not null).ToList();
        if (judged.Count == 0 || series.CurrentRange is null)
        {
            // The alerts apply their fixed limits before a normal range exists, so this does too.
            return new MetricHealth(series, pastLimit ? HealthState.Degraded : HealthState.Learning, value, 0, 0);
        }

        var overshoot = Median(judged.Select(r => Overshoot(series.Definition, r.Range!, r.Value)));
        var severity = Median(judged.Select(r => Severity(series.Definition, r.Range!, r.Value)));
        // Free disk space has its own fixed limits, carried by its range.
        var hasOwnLimit = series.CurrentRange.DegradedMargin is not null;
        var isDegraded = hasOwnLimit || _options.DegradedRule == DegradedRule.RangeWidth ? severity >= 1 : pastLimit;
        var state = overshoot <= 0 ? HealthState.Normal
            : isDegraded ? HealthState.Degraded
            : HealthState.Drifting;
        return new MetricHealth(series, state, value, overshoot, severity);
    }

    private bool MostlyPastLimit(MetricDefinition definition, List<MetricReading> recent, HashSet<DateTimeOffset> cpuBusyTimes)
    {
        if (_options.DegradedRule != DegradedRule.AlertsLimit || !_options.DegradedLimits.TryGetValue(definition.Id, out var limit))
            return false;

        var past = recent.Count(r =>
            (definition.BadWhen == BadDirection.High ? r.Value >= limit : r.Value <= limit)
            && (definition.Id != "cpu.performance" || cpuBusyTimes.Contains(r.At)));
        return past * 2 > recent.Count;
    }

    private double Severity(MetricDefinition definition, NormalRange range, double value)
    {
        var margin = range.DegradedMargin ?? range.Width * _options.DegradedAtRangeWidths;
        return Overshoot(definition, range, value) / Math.Max(margin, 1e-9);
    }

    private static double Overshoot(MetricDefinition definition, NormalRange range, double value) =>
        definition.BadWhen switch
        {
            BadDirection.High => Math.Max(0, value - range.High),
            BadDirection.Low => Math.Max(0, range.Low - value),
            _ => 0
        };

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
