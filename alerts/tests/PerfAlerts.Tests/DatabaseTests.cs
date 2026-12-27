using Microsoft.Data.Sqlite;
using PerfAlerts.Core;
using PerfAlerts.Data;
using Monitor = PerfAlerts.Data.Monitor;

namespace PerfAlerts.Tests;

/// <summary>Runs against a real SQLite file with the tables from the shared data format.</summary>
public sealed class DatabaseTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("perfalerts").FullName;
    private readonly MetricsDatabase _database;
    private readonly Dictionary<MetricKey, long> _keys = [];

    private string MetricsPath => Path.Combine(_folder, "metrics.db");

    public DatabaseTests()
    {
        Write(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "metrics-schema.sql")));
        Write("INSERT INTO schema_info VALUES ('schema_version', '1')");
        foreach (var key in Simulation.Healthy().Keys)
        {
            _keys[key] = _keys.Count + 1;
            Write($"INSERT INTO metrics VALUES ({_keys[key]}, '{key.Id}', '{key.Instance}', '%', 'x', 'high', 'range')");
        }
        _database = new(MetricsPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private void Write(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={MetricsPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Write(IEnumerable<Sample> samples)
    {
        static string N(double d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sql = new System.Text.StringBuilder("BEGIN;");
        foreach (var s in samples)
        {
            var ts = s.Timestamp.ToUnixTimeMilliseconds();
            sql.Append($"INSERT INTO samples VALUES ({ts}, {s.Interval.TotalMilliseconds}, '{s.Activity}');");
            foreach (var (key, value) in s.Values) sql.Append($"INSERT INTO sample_values VALUES ({_keys[key]}, {ts}, {N(value)});");
            foreach (var p in s.Processes)
                sql.Append($"INSERT INTO sample_processes VALUES ({ts}, '{p.Name}', {p.Instances}, {N(p.CpuPercent)}, {N(p.MemoryMb)}, {N(p.IoMbPerSec)});");
        }
        Write(sql.Append("COMMIT;").ToString());
    }

    private void WriteBaseline(string id, string activity, string baseline, string status, double? low, double? median, double? high)
    {
        static string N(double? d) => d?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
        Write($"INSERT INTO baselines VALUES ({_keys[new(id)]}, '{activity}', '{baseline}', '{status}', {N(low)}, {N(median)}, {N(high)}, NULL, NULL, 5000, 7, 0, 0, 0)");
    }

    [Fact]
    public void Samples_survive_the_round_trip()
    {
        var written = new Simulation().Run(TimeSpan.FromMinutes(1), Activities.Watching).ToList();
        Write(written);
        var read = _database.ReadSamples(DateTimeOffset.UnixEpoch);
        Assert.Equal(written.Count, read.Count);
        Assert.Equal(written[3].Timestamp, read[3].Timestamp);
        Assert.Equal(Activities.Watching, read[3].Activity);
        Assert.Equal(written[3].Values.OrderBy(v => v.Key.Id), read[3].Values.OrderBy(v => v.Key.Id));
        Assert.Equal(written[3].Processes.OrderBy(p => p.Name), read[3].Processes.OrderBy(p => p.Name));
    }

    [Fact]
    public void Baseline_uses_the_activity_then_all_and_ignores_learning()
    {
        WriteBaseline(Metrics.CpuUsage, "all", "reference", "frozen", 1, 2, 3);
        WriteBaseline(Metrics.CpuUsage, Activities.Building, "reference", "provisional", 40, 60, 90);
        WriteBaseline(Metrics.CpuUsage, Activities.Ripping, "reference", "learning", null, null, null);
        WriteBaseline(Metrics.MemoryUsed, "all", "rolling", "current", 1, 2, 3);
        var baseline = new DatabaseBaseline(_database);
        baseline.Refresh();
        Assert.Equal(90, baseline.Get(new(Metrics.CpuUsage), Activities.Building)!.High);
        Assert.Equal(3, baseline.Get(new(Metrics.CpuUsage), Activities.Ripping)!.High);
        Assert.Null(baseline.Get(new(Metrics.MemoryUsed), Activities.General));
    }

    [Fact]
    public void Drift_pairs_the_frozen_range_with_the_last_week()
    {
        WriteBaseline(Metrics.MemoryUsed, "all", "reference", "frozen", 30, 45, 60);
        WriteBaseline(Metrics.MemoryUsed, "all", "rolling", "current", 60, 75, 85);
        WriteBaseline(Metrics.CpuUsage, "all", "reference", "provisional", 1, 2, 3);
        WriteBaseline(Metrics.CpuUsage, "all", "rolling", "current", 8, 9, 10);
        var drift = Assert.Single(_database.ReadDrifts());
        Assert.Equal(75, drift.Recent.Median);
        Assert.Equal(60, drift.Reference.High);
    }

    [Fact]
    public async Task Slowdown_in_the_database_ends_up_in_alert_history()
    {
        var simulation = new Simulation();
        Write(simulation.Run(TimeSpan.FromMinutes(6), change: (v, p, _) =>
        {
            v[new(Metrics.DiskReadLatency, "0 C:")] = 90;
            p.Add(new("hog", 1, 1, 100, 150));
        }));

        var alertsPath = Path.Combine(_folder, "alerts.db");
        var history = new AlertsDatabase(alertsPath);
        var clock = new FixedTime(simulation.Now);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var source = new DatabaseSource(_database, TimeSpan.FromMilliseconds(100), clock, (_, _) => { });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new Monitor(source, new AlertEngine(new SampleBaseline()), [history]) { Time = clock }.RunAsync(stop.Token));

        Assert.Equal(("degraded", 1L), Open(alertsPath));
        history.CloseLeftovers(simulation.Now);
        Assert.Null(Open(alertsPath));
    }

    [Fact]
    public async Task Silence_from_the_collector_is_reported_once()
    {
        var messages = new List<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var source = new DatabaseSource(_database, TimeSpan.FromMinutes(1), new InstantTime(), (m, _) => messages.Add(m));
        try { await foreach (var _ in source.ReadAsync(stop.Token)) { } } catch (OperationCanceledException) { }
        Assert.Single(messages);
    }

    private static (string, long)? Open(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT level, cause LIKE '%hog%' FROM v_open_alerts";
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetInt64(1)) : null;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Waiting takes no time.</summary>
    private sealed class InstantTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }
}
