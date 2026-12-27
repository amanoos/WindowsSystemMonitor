using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SystemMonitor.Baseline;

/// <summary>The only writer of metrics.db. The format is described in docs/data-format.md.</summary>
public sealed class MetricStore : IDisposable
{
    private const long DayMs = 86_400_000;
    private readonly SqliteConnection _connection;
    private readonly CollectorSettings _settings;
    private readonly Dictionary<(string, string), long> _keys = [];

    public MetricStore(string path, CollectorSettings settings)
    {
        _settings = settings;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 10 }.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Execute(Schema);

        var version = GetInfo("schema_version");
        if (version is not (null or "1"))
            throw new InvalidDataException($"{path} has schema version {version}; this collector writes version 1.");
        SetInfo("schema_version", "1");
        if (GetInfo("reference_start_ms") is null) SetInfo("reference_start_ms", "0");
        SetInfo("interval_ms", Text(settings.IntervalSeconds * 1000));
        SetInfo("min_samples", Text(settings.MinSamples));
        SetInfo("min_days", Text(settings.MinDays));
        SetInfo("freeze_days", Text(settings.FreezeDays));
    }

    public void Add(Sample sample)
    {
        var ts = sample.Time.ToUnixTimeMilliseconds();
        using var transaction = _connection.BeginTransaction();
        Execute("INSERT OR REPLACE INTO samples VALUES ($ts, $interval, $activity)",
            ("$ts", ts), ("$interval", (long)sample.Interval.TotalMilliseconds), ("$activity", sample.Activity));
        foreach (var v in sample.Values.Where(v => double.IsFinite(v.Value)))
            Execute("INSERT OR REPLACE INTO sample_values VALUES ($key, $ts, $value)",
                ("$key", MetricKey(v.Id, v.Instance)), ("$ts", ts), ("$value", v.Value));
        foreach (var p in sample.TopProcesses)
            Execute("INSERT OR REPLACE INTO sample_processes VALUES ($ts, $name, $n, $cpu, $mem, $io)",
                ("$ts", ts), ("$name", p.Name), ("$n", p.Instances), ("$cpu", p.CpuPercent),
                ("$mem", p.MemoryMb), ("$io", p.IoMbPerSecond));
        transaction.Commit();
    }

    /// <summary>Recalculates every range except references that are already frozen.</summary>
    public void UpdateBaselines(BaselineCalculator calculator, DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        var rollingStart = nowMs - _settings.RollingDays * DayMs;
        var referenceStart = long.Parse(GetInfo("reference_start_ms")!, CultureInfo.InvariantCulture);

        foreach (var (key, id) in RangeMetrics())
        {
            var metric = MetricCatalog.All[id];
            var frozen = FrozenActivities(key);
            var open = Activity.Baselines.Where(a => !frozen.Contains(a)).ToHashSet();
            var rows = Load(key, rollingStart, long.MaxValue, null);
            // Older samples are only needed by references that are still learning. Reading just those
            // activities keeps this cheap when only a rare one, such as ripping, is left.
            if (referenceStart < rollingStart)
            {
                if (open.Contains(Activity.All)) rows.AddRange(Load(key, referenceStart, rollingStart, null));
                else foreach (var activity in open) rows.AddRange(Load(key, referenceStart, rollingStart, activity));
            }

            // One short transaction per metric, so a collector write never waits long.
            using var transaction = _connection.BeginTransaction();
            foreach (var activity in Activity.Baselines)
            {
                var matching = activity == Activity.All ? rows : rows.Where(r => r.Activity == activity).ToList();
                Save(key, activity, "rolling", nowMs, calculator.Rolling(metric,
                    matching.Where(r => r.Observation.TimeMs >= rollingStart).Select(r => r.Observation).ToList()));
                if (open.Contains(activity))
                    Save(key, activity, "reference", nowMs, calculator.Reference(metric,
                        matching.Where(r => r.Observation.TimeMs >= referenceStart).Select(r => r.Observation).ToList(), nowMs));
            }
            transaction.Commit();
        }
        SetInfo("last_baseline_ms", Text(nowMs));
    }

    /// <summary>Forgets the learned normal and starts learning again from now. Samples are kept.</summary>
    public void Relearn(DateTimeOffset now)
    {
        using var transaction = _connection.BeginTransaction();
        Execute("DELETE FROM baselines WHERE baseline = 'reference'");
        SetInfo("reference_start_ms", Text(now.ToUnixTimeMilliseconds()));
        transaction.Commit();
    }

    public void DeleteOld(DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeMilliseconds() - _settings.RetentionDays * DayMs;
        using var transaction = _connection.BeginTransaction();
        // By metric, because the primary key starts with metric_key.
        Execute("DELETE FROM sample_values WHERE metric_key IN (SELECT metric_key FROM metrics) AND ts_ms < $cutoff", ("$cutoff", cutoff));
        Execute("DELETE FROM sample_processes WHERE ts_ms < $cutoff", ("$cutoff", cutoff));
        Execute("DELETE FROM samples WHERE ts_ms < $cutoff", ("$cutoff", cutoff));
        transaction.Commit();
    }

    public void SetInfo(string key, string value) =>
        Execute("INSERT INTO schema_info VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));

    public string? GetInfo(string key)
    {
        using var command = Command("SELECT value FROM schema_info WHERE key = $k", ("$k", key));
        return command.ExecuteScalar() as string;
    }

    public IEnumerable<(string Metric, string Instance, string Unit, string Activity, string Baseline, BaselineResult Result)> ReadBaselines()
    {
        using var command = Command("""
            SELECT metric_id, instance, unit, activity, baseline, status, low, median, high, p5, p95,
                   sample_count, day_count, from_ms, to_ms
            FROM v_baselines ORDER BY metric_id, instance, activity, baseline
            """);
        using var reader = command.ExecuteReader();
        double? Number(int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
        long? Whole(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                new BaselineResult(reader.GetString(5), Number(6), Number(7), Number(8), Number(9), Number(10),
                    reader.GetInt32(11), reader.GetInt32(12), Whole(13), Whole(14)));
    }

    public void Dispose() => _connection.Dispose();

    private long MetricKey(string id, string instance)
    {
        if (_keys.TryGetValue((id, instance), out var known)) return known;
        var m = MetricCatalog.All[id];
        using var command = Command("""
            INSERT INTO metrics (metric_id, instance, unit, label, bad_when, kind)
            VALUES ($id, $instance, $unit, $label, $bad, $kind)
            ON CONFLICT(metric_id, instance) DO UPDATE SET label = excluded.label
            RETURNING metric_key
            """, ("$id", id), ("$instance", instance), ("$unit", m.Unit), ("$label", m.Label), ("$bad", m.BadWhen), ("$kind", m.Kind));
        return _keys[(id, instance)] = (long)command.ExecuteScalar()!;
    }

    private List<(long Key, string Id)> RangeMetrics()
    {
        var result = new List<(long, string)>();
        using var command = Command("SELECT metric_key, metric_id FROM metrics WHERE kind = 'range'");
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (MetricCatalog.All.ContainsKey(reader.GetString(1))) result.Add((reader.GetInt64(0), reader.GetString(1)));
        return result;
    }

    private HashSet<string> FrozenActivities(long key)
    {
        var result = new HashSet<string>();
        using var command = Command("SELECT activity FROM baselines WHERE metric_key = $k AND baseline = 'reference' AND status = 'frozen'", ("$k", key));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    private List<(Observation Observation, string Activity)> Load(long key, long fromMs, long beforeMs, string? onlyActivity)
    {
        var result = new List<(Observation, string)>();
        // CROSS JOIN fixes the join order in SQLite: start from the few samples of that activity.
        using var command = onlyActivity is null
            ? Command("""
                SELECT v.ts_ms, v.value, s.activity FROM sample_values v JOIN samples s ON s.ts_ms = v.ts_ms
                WHERE v.metric_key = $k AND v.ts_ms >= $from AND v.ts_ms < $before
                """, ("$k", key), ("$from", fromMs), ("$before", beforeMs))
            : Command("""
                SELECT v.ts_ms, v.value, s.activity FROM samples s CROSS JOIN sample_values v ON v.ts_ms = s.ts_ms
                WHERE s.activity = $a AND v.metric_key = $k AND s.ts_ms >= $from AND s.ts_ms < $before
                """, ("$k", key), ("$from", fromMs), ("$before", beforeMs), ("$a", onlyActivity));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add((new(reader.GetInt64(0), reader.GetDouble(1)), string.Intern(reader.GetString(2))));
        return result;
    }

    private void Save(long key, string activity, string baseline, long nowMs, BaselineResult r) =>
        Execute("""
            INSERT OR REPLACE INTO baselines
              (metric_key, activity, baseline, status, low, median, high, p5, p95, sample_count, day_count, from_ms, to_ms, computed_ms)
            VALUES ($k, $a, $b, $status, $low, $median, $high, $p5, $p95, $n, $days, $from, $to, $now)
            """, ("$k", key), ("$a", activity), ("$b", baseline), ("$status", r.Status), ("$low", r.Low), ("$median", r.Median),
            ("$high", r.High), ("$p5", r.P5), ("$p95", r.P95), ("$n", r.SampleCount), ("$days", r.DayCount),
            ("$from", r.FromMs), ("$to", r.ToMs), ("$now", nowMs));

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS schema_info (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS metrics (
          metric_key INTEGER PRIMARY KEY, metric_id TEXT NOT NULL, instance TEXT NOT NULL DEFAULT '',
          unit TEXT NOT NULL, label TEXT NOT NULL, bad_when TEXT NOT NULL, kind TEXT NOT NULL,
          UNIQUE (metric_id, instance));
        CREATE TABLE IF NOT EXISTS samples (
          ts_ms INTEGER PRIMARY KEY, interval_ms INTEGER NOT NULL, activity TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_samples_activity ON samples (activity, ts_ms);
        CREATE TABLE IF NOT EXISTS sample_values (
          metric_key INTEGER NOT NULL, ts_ms INTEGER NOT NULL, value REAL NOT NULL,
          PRIMARY KEY (metric_key, ts_ms)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS sample_processes (
          ts_ms INTEGER NOT NULL, name TEXT NOT NULL, instances INTEGER NOT NULL,
          cpu_pct REAL NOT NULL, memory_mb REAL NOT NULL, io_mb_s REAL NOT NULL,
          PRIMARY KEY (ts_ms, name)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS baselines (
          metric_key INTEGER NOT NULL, activity TEXT NOT NULL, baseline TEXT NOT NULL, status TEXT NOT NULL,
          low REAL, median REAL, high REAL, p5 REAL, p95 REAL,
          sample_count INTEGER NOT NULL, day_count INTEGER NOT NULL,
          from_ms INTEGER, to_ms INTEGER, computed_ms INTEGER NOT NULL,
          PRIMARY KEY (metric_key, activity, baseline)) WITHOUT ROWID;
        CREATE VIEW IF NOT EXISTS v_samples AS
          SELECT s.ts_ms, s.interval_ms, s.activity, m.metric_id, m.instance, m.unit, v.value
          FROM sample_values v JOIN samples s ON s.ts_ms = v.ts_ms JOIN metrics m ON m.metric_key = v.metric_key;
        CREATE VIEW IF NOT EXISTS v_baselines AS
          SELECT m.metric_id, m.instance, m.unit, m.label, m.bad_when, b.*
          FROM baselines b JOIN metrics m ON m.metric_key = b.metric_key;
        """;
}
