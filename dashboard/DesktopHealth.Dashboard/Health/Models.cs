namespace DesktopHealth.Dashboard.Health;

/// <summary>Which side of the normal range is a problem. Low CPU use is fine; low CPU speed is not.</summary>
public enum BadDirection { None, High, Low }

/// <summary>Ordered by how much attention it needs.</summary>
public enum HealthState { NoData, Learning, Normal, Drifting, Degraded }

public record MetricDefinition(string Id, string Instance, string Label, string Unit, BadDirection BadWhen)
{
    public string Name => Instance.Length == 0 || Label.Contains(Instance, StringComparison.OrdinalIgnoreCase)
        ? Label
        : $"{Label} ({Instance})";

    /// <summary>The heading the metric's tile sits under. Disks are grouped by drive letter, whatever Windows
    /// numbers them: "2 C:" and "C:" are the same drive.</summary>
    public string Group => Id.Split('.')[0] switch
    {
        "cpu" => "Processor",
        "memory" => "Memory",
        "gpu" => "Graphics",
        "disk" when DriveLetters.Length > 0 => $"Drive {DriveLetters}",
        "temperature" when Id == "temperature.cpu" => "Processor",
        "temperature" when Id == "temperature.gpu" => "Graphics",
        _ => "Other"
    };

    /// <summary>The name without what the heading above the tile already says.</summary>
    public string ShortName => Id switch
    {
        "cpu.performance" => "Speed vs base clock",
        "temperature.cpu" or "temperature.gpu" => Label, // without the sensor's name
        _ when !Id.StartsWith("disk.") => Name,
        _ when Label.StartsWith("Disk ") => char.ToUpperInvariant(Label[5]) + Label[6..],
        _ => Label
    };

    private string DriveLetters => string.Join(' ', Instance.Split(' ').Where(part => part.EndsWith(':')));

    /// <summary>A difference between two percentages is in points: 67% is 29 points below 96%, not 29%.</summary>
    public string FormatDifference(double value) => Unit == "%" ? $"{value:N0} points" : Format(value);

    public string FormatRange(NormalRange range)
    {
        if (Id == "disk.free_mb")
            return $"Normal {Format(range.Low)}+";

        // "35 to 82%" rather than "35% to 82%", unless the two ends have different units.
        var (low, high) = (Format(range.Low), Format(range.High));
        var unit = UnitOf(low);
        return $"Normal {(unit == UnitOf(high) ? low[..^unit.Length] : low)} to {high}";

        static string UnitOf(string text) => text[(text.LastIndexOfAny([.. "0123456789"]) + 1)..];
    }

    public string Format(double value)
    {
        if (Unit == "MB" && Math.Abs(value) >= 1000)
            return $"{value / 1024:N1} GB";

        var decimals = value != 0 && Math.Abs(value) < 10 && Unit is not "%" and not "C" ? 1 : 0;
        var number = value.ToString($"N{decimals}");
        return Unit switch
        {
            "%" => number + "%",
            "C" => number + " °C",
            "count" => number,
            "count/s" => number + "/s",
            _ => $"{number} {Unit}"
        };
    }
}

/// <param name="DegradedMargin">How far past the edge counts as degraded. Null uses HealthOptions.DegradedAtRangeWidths.</param>
public record NormalRange(double Low, double High, double? DegradedMargin = null)
{
    public double Width => High - Low;
}

/// <param name="Range">Normal for what the PC was doing at that moment. Null while the baseline is still learning.</param>
public record MetricReading(DateTimeOffset At, double Value, string Activity, NormalRange? Range);

/// <summary>One metric as the data source delivers it, readings oldest first. A missing reading means
/// "not available", never zero.</summary>
/// <param name="CurrentRange">Normal for the current activity.</param>
/// <param name="Recent">Unaveraged readings for at least HealthOptions.RecentPeriod. Health is judged on these,
/// so the verdict stays the same whatever period the charts show.</param>
/// <param name="Trend">Readings for the charted period, averaged into steps of SystemSnapshot.TrendStep.</param>
public record MetricSeries(
    MetricDefinition Definition,
    NormalRange? CurrentRange,
    IReadOnlyList<MetricReading> Recent,
    IReadOnlyList<MetricReading> Trend);

/// <param name="LatestReadingAt">Null when nothing has been collected yet.</param>
/// <param name="ReadingInterval">How often the collector takes a reading.</param>
public record SystemSnapshot(
    DateTimeOffset TakenAt,
    DateTimeOffset? LatestReadingAt,
    TimeSpan ReadingInterval,
    TimeSpan TrendStep,
    string? Activity,
    IReadOnlyList<MetricSeries> Metrics);
