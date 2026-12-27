using System.Globalization;
using Microsoft.Data.Sqlite;
using PerfAlerts.Core;

namespace PerfAlerts.Data;

/// <summary>Reads the collector's metrics.db (collector/docs/data-format.md, version 1). Never writes to it.</summary>
public sealed class MetricsDatabase(string path)
{
    private const int SupportedVersion = 1;

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly,
        DefaultTimeout = 5,
    }.ToString();

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsSystemMonitor", "metrics.db");

    public bool Exists => File.Exists(path);

    public void CheckVersion()
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT value FROM schema_info WHERE key = 'schema_version'");
        var version = command.ExecuteScalar() as string;
        if (version != SupportedVersion.ToString(CultureInfo.InvariantCulture))
            throw new InvalidOperationException($"metrics.db has format version {version ?? "(none)"}, but this program reads version {SupportedVersion}.");
    }

    /// <summary>Samples after the given time, oldest first.</summary>
    public IReadOnlyList<Sample> ReadSamples(DateTimeOffset after, int limit = 1000)
    {
        using var connection = Open();
        // One read transaction, so a sample can't arrive between the three queries.
        using var transaction = connection.BeginTransaction(deferred: true);

        var headers = new List<(long Ts, long Interval, string Activity)>();
        using (var command = Command(connection,
            "SELECT ts_ms, interval_ms, activity FROM samples WHERE ts_ms > $after ORDER BY ts_ms LIMIT $limit",
            ("$after", after.ToUnixTimeMilliseconds()), ("$limit", limit)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) headers.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
        if (headers.Count == 0) return [];

        var values = headers.ToDictionary(h => h.Ts, _ => new Dictionary<MetricKey, double>());
        var processes = headers.ToDictionary(h => h.Ts, _ => new List<ProcessUsage>());
        (string, object)[] range = [("$from", headers[0].Ts), ("$to", headers[^1].Ts)];

        using (var command = Command(connection,
            """
            SELECT v.ts_ms, m.metric_id, m.instance, v.value
            FROM metrics m JOIN sample_values v ON v.metric_key = m.metric_key
            WHERE v.ts_ms BETWEEN $from AND $to
            """, range))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (values.TryGetValue(reader.GetInt64(0), out var bag))
                    bag[new(reader.GetString(1), reader.GetString(2))] = reader.GetDouble(3);

        using (var command = Command(connection,
            "SELECT ts_ms, name, instances, cpu_pct, memory_mb, io_mb_s FROM sample_processes WHERE ts_ms BETWEEN $from AND $to", range))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (processes.TryGetValue(reader.GetInt64(0), out var list))
                    list.Add(new(reader.GetString(1), reader.GetInt32(2), reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5)));

        return [.. headers.Select(h => new Sample(DateTimeOffset.FromUnixTimeMilliseconds(h.Ts),
            TimeSpan.FromMilliseconds(h.Interval), h.Activity, values[h.Ts], processes[h.Ts]))];
    }

    /// <summary>The frozen (or nearly learned) normal ranges, by metric and activity.</summary>
    public IReadOnlyDictionary<(MetricKey Key, string Activity), NormalRange> ReadReferenceRanges()
    {
        var result = new Dictionary<(MetricKey, string), NormalRange>();
        using var connection = Open();
        using var command = Command(connection,
            """
            SELECT metric_id, instance, activity, low, median, high FROM v_baselines
            WHERE baseline = 'reference' AND status <> 'learning'
              AND low IS NOT NULL AND median IS NOT NULL AND high IS NOT NULL
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result[(new(reader.GetString(0), reader.GetString(1)), reader.GetString(2))] =
                new(reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5));
        return result;
    }

    /// <summary>The frozen range next to the last week's, for metrics where both are known.</summary>
    public IReadOnlyList<Drift> ReadDrifts(int minimumDays = 3)
    {
        var result = new List<Drift>();
        using var connection = Open();
        using var command = Command(connection,
            """
            SELECT f.metric_id, f.instance, f.low, f.median, f.high, r.low, r.median, r.high
            FROM v_baselines f JOIN v_baselines r
              ON r.metric_key = f.metric_key AND r.activity = f.activity AND r.baseline = 'rolling'
            WHERE f.baseline = 'reference' AND f.status = 'frozen' AND f.activity = 'all'
              AND r.status = 'current' AND r.day_count >= $days
              AND f.low IS NOT NULL AND f.median IS NOT NULL AND f.high IS NOT NULL
              AND r.low IS NOT NULL AND r.median IS NOT NULL AND r.high IS NOT NULL
            """, ("$days", minimumDays));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new(new(reader.GetString(0), reader.GetString(1)),
                new(reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4)),
                new(reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7))));
        return result;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}

/// <summary>Uses the range for the current activity, then the one for all activities.</summary>
public sealed class DatabaseBaseline(MetricsDatabase database) : IBaseline
{
    private IReadOnlyDictionary<(MetricKey Key, string Activity), NormalRange> _ranges =
        new Dictionary<(MetricKey, string), NormalRange>();

    public void Refresh() => _ranges = database.ReadReferenceRanges();

    public NormalRange? Get(MetricKey key, string activity) =>
        _ranges.GetValueOrDefault((key, activity)) ?? _ranges.GetValueOrDefault((key, "all"));
}
