using DesktopHealth.Dashboard.Health;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace DesktopHealth.Dashboard.Data;

/// <summary>Reads the collector's database (shared data format, version 1). Never writes to it.</summary>
public class SqliteMetricSource(IOptions<DataOptions> options, IOptions<HealthOptions> health, TimeProvider clock)
    : IMetricSource
{
    private const int ChartPoints = 90;
    private const string AnyActivity = "all";

    private readonly DataOptions _options = options.Value;

    private record Metric(long Key, MetricDefinition Definition, bool IsCapacity, double Scale);

    // Microsoft.Data.Sqlite has no true async I/O, so keep the work off the page's thread.
    public Task<SystemSnapshot> GetSnapshotAsync(TimeSpan window, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(window), cancellationToken);

    private SystemSnapshot Read(TimeSpan window)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _options.ExpandedDatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 5
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        var info = Query(connection, "SELECT key, value FROM schema_info", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(p => p.Item1, p => p.Item2);
        if (info.GetValueOrDefault("schema_version") != "1")
            throw new InvalidDataException(
                $"The collector's data is version {info.GetValueOrDefault("schema_version") ?? "unknown"}, and this dashboard reads version 1.");

        var now = clock.GetUtcNow();
        var latest = Query(connection, "SELECT ts_ms, interval_ms, activity FROM samples ORDER BY ts_ms DESC LIMIT 1",
            r => (At: r.GetInt64(0), IntervalMs: r.GetInt64(1), Activity: r.GetString(2))).Cast<(long At, long IntervalMs, string Activity)?>()
            .FirstOrDefault();
        var intervalMs = info.TryGetValue("interval_ms", out var text) && long.TryParse(text, out var parsed)
            ? parsed
            : latest?.IntervalMs ?? 10_000;

        var metrics = ReadMetrics(connection);
        var ranges = ReadReferenceRanges(connection);
        var driveSizes = ReadDriveSizesGb(connection);

        NormalRange? RangeFor(Metric metric, string activity) => metric.IsCapacity
            ? metric.Definition.Id == "disk.free_mb"
                ? _options.FreeSpaceRange(driveSizes.TryGetValue(metric.Definition.Instance, out var size) ? size : null)
                : null
            : ranges.GetValueOrDefault((metric.Key, activity)) ?? ranges.GetValueOrDefault((metric.Key, AnyActivity));

        var stepMs = Math.Max(intervalMs, (long)window.TotalMilliseconds / ChartPoints);
        var nowMs = now.ToUnixTimeMilliseconds();
        var recent = ReadReadings(connection, metrics, nowMs - (long)health.Value.RecentPeriod.TotalMilliseconds, stepMs: 1, RangeFor);
        // Aligned to whole steps, so finished points do not shift between refreshes.
        var trendFrom = (nowMs - (long)window.TotalMilliseconds) / stepMs * stepMs;
        var trend = ReadReadings(connection, metrics, trendFrom, stepMs, RangeFor);

        return new SystemSnapshot(
            now,
            latest is { } l ? DateTimeOffset.FromUnixTimeMilliseconds(l.At) : null,
            TimeSpan.FromMilliseconds(intervalMs),
            TimeSpan.FromMilliseconds(stepMs),
            latest?.Activity,
            metrics.Select(m => new MetricSeries(
                m.Definition,
                RangeFor(m, latest?.Activity ?? AnyActivity),
                recent.GetValueOrDefault(m.Key) ?? [],
                trend.GetValueOrDefault(m.Key) ?? [])).ToList());
    }

    /// <summary>Metrics with no bad direction cannot show a deviation. Free space is judged and shown in GB,
    /// so its percentage is left out.</summary>
    private static List<Metric> ReadMetrics(SqliteConnection connection) =>
        Query(connection, """
            SELECT metric_key, metric_id, instance, label, unit, bad_when, kind
            FROM metrics
            WHERE bad_when IN ('high', 'low') AND metric_id <> 'disk.free'
            ORDER BY metric_key
            """,
            r => new Metric(
                r.GetInt64(0),
                new MetricDefinition(r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(1) == "disk.free_mb" ? "GB" : r.GetString(4),
                    r.GetString(5) == "high" ? BadDirection.High : BadDirection.Low),
                r.GetString(6) == "capacity",
                Scale: r.GetString(1) == "disk.free_mb" ? 1 / 1024.0 : 1));

    /// <summary>Compares against the frozen reference, so slow degradation is not absorbed into "normal".</summary>
    private static Dictionary<(long, string), NormalRange> ReadReferenceRanges(SqliteConnection connection) =>
        Query(connection, """
            SELECT metric_key, activity, low, high
            FROM baselines
            WHERE baseline = 'reference' AND status <> 'learning' AND low IS NOT NULL AND high IS NOT NULL
            """,
            r => (Key: (r.GetInt64(0), r.GetString(1)), Range: new NormalRange(r.GetDouble(2), r.GetDouble(3))))
            .ToDictionary(x => x.Key, x => x.Range);

    /// <summary>The collector stores free space in MB and in percent, which together give the size.</summary>
    private static Dictionary<string, double> ReadDriveSizesGb(SqliteConnection connection) =>
        Query(connection, """
            SELECT mb.instance, vm.value / 1024 / (vp.value / 100)
            FROM metrics mb
            JOIN metrics pct ON pct.metric_id = 'disk.free' AND pct.instance = mb.instance
            JOIN sample_values vm ON vm.metric_key = mb.metric_key
                AND vm.ts_ms = (SELECT MAX(ts_ms) FROM sample_values WHERE metric_key = mb.metric_key)
            JOIN sample_values vp ON vp.metric_key = pct.metric_key AND vp.ts_ms = vm.ts_ms
            WHERE mb.metric_id = 'disk.free_mb' AND vp.value > 0
            """,
            r => (Drive: r.GetString(0), SizeGb: r.GetDouble(1)))
            .ToDictionary(x => x.Drive, x => x.SizeGb);

    private static Dictionary<long, List<MetricReading>> ReadReadings(
        SqliteConnection connection, List<Metric> metrics, long fromMs, long stepMs, Func<Metric, string, NormalRange?> rangeFor)
    {
        // CROSS JOIN fixes the join order so the (metric_key, ts_ms) primary key is used for the time filter.
        var rows = Query(connection, """
            SELECT v.metric_key, v.ts_ms / $step AS bucket, s.activity, AVG(v.value), COUNT(*), MAX(v.ts_ms)
            FROM metrics m
            CROSS JOIN sample_values v ON v.metric_key = m.metric_key AND v.ts_ms >= $from
            JOIN samples s ON s.ts_ms = v.ts_ms
            GROUP BY v.metric_key, bucket, s.activity
            """,
            r => (Key: r.GetInt64(0), Bucket: r.GetInt64(1), Activity: r.GetString(2), Value: r.GetDouble(3),
                Count: r.GetInt64(4), At: r.GetInt64(5)),
            ("$step", stepMs), ("$from", fromMs));

        var byKey = metrics.ToDictionary(m => m.Key);
        return rows
            .Where(r => byKey.ContainsKey(r.Key))
            .GroupBy(r => r.Key)
            .ToDictionary(g => g.Key, g => g
                .GroupBy(r => r.Bucket)
                // A step that spans two activities shows the longer one, since their ranges differ.
                .Select(b => b.MaxBy(r => r.Count))
                .OrderBy(r => r.At)
                .Select(r => new MetricReading(DateTimeOffset.FromUnixTimeMilliseconds(r.At),
                    r.Value * byKey[g.Key].Scale, r.Activity,
                    rangeFor(byKey[g.Key], r.Activity)))
                .ToList());
    }

    private static List<T> Query<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> map,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);

        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
            rows.Add(map(reader));
        return rows;
    }
}
