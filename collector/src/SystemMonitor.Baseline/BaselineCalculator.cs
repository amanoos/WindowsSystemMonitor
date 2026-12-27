namespace SystemMonitor.Baseline;

public readonly record struct Observation(long TimeMs, double Value);

public sealed record BaselineResult(
    string Status, double? Low, double? Median, double? High, double? P5, double? P95,
    int SampleCount, int DayCount, long? FromMs, long? ToMs);

public sealed class BaselineCalculator(CollectorSettings settings, TimeZoneInfo? timeZone = null)
{
    private readonly TimeZoneInfo _zone = timeZone ?? TimeZoneInfo.Local;

    /// <summary>The learned normal. Once it returns "frozen", the caller must keep it as it is.</summary>
    public BaselineResult Reference(MetricDefinition metric, IReadOnlyList<Observation> observations, long nowMs)
    {
        var result = Compute(metric, observations, "provisional");
        if (result.Status == "learning") return result;
        var age = TimeSpan.FromMilliseconds(nowMs - result.FromMs!.Value);
        return result.DayCount >= settings.FreezeDays || age.TotalDays >= settings.FreezeAfterCalendarDays
            ? result with { Status = "frozen" }
            : result;
    }

    /// <summary>The recent range, used to see slow drift away from the reference.</summary>
    public BaselineResult Rolling(MetricDefinition metric, IReadOnlyList<Observation> observations) =>
        Compute(metric, observations, "current");

    private BaselineResult Compute(MetricDefinition metric, IReadOnlyList<Observation> observations, string readyStatus)
    {
        if (observations.Count == 0)
            return new("learning", null, null, null, null, null, 0, 0, null, null);

        var from = observations.Min(o => o.TimeMs);
        var to = observations.Max(o => o.TimeMs);
        var days = observations
            .Select(o => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(o.TimeMs), _zone).Date)
            .Distinct().Count();

        if (observations.Count < settings.MinSamples || days < settings.MinDays)
            return new("learning", null, null, null, null, null, observations.Count, days, from, to);

        var sorted = observations.Select(o => o.Value).Order().ToArray();
        double p5 = Percentile(sorted, 0.05), median = Percentile(sorted, 0.5), p95 = Percentile(sorted, 0.95);

        var low = Math.Max(0, Math.Min(p5, median - metric.MinHalfBand));
        var high = Math.Max(p95, median + metric.MinHalfBand);
        if (metric.Max is { } max) high = Math.Min(max, high);

        return new(readyStatus, low, median, high, p5, p95, observations.Count, days, from, to);
    }

    /// <summary>Linear interpolation between closest ranks, the same method as Excel's PERCENTILE.INC.</summary>
    public static double Percentile(double[] sorted, double fraction)
    {
        var position = (sorted.Length - 1) * fraction;
        var lower = (int)Math.Floor(position);
        var upper = Math.Min(lower + 1, sorted.Length - 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }
}
