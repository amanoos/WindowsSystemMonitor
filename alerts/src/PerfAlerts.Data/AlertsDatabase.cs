using Microsoft.Data.Sqlite;
using PerfAlerts.Core;

namespace PerfAlerts.Data;

/// <summary>Alert history for the dashboard: alerts.db, next to metrics.db. This program is its only writer.</summary>
public sealed class AlertsDatabase : IAlertSink
{
    private readonly string _connectionString;

    public AlertsDatabase(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        Execute("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS schema_info (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT OR IGNORE INTO schema_info VALUES ('schema_version', '1');
            CREATE TABLE IF NOT EXISTS alerts (
              id             INTEGER PRIMARY KEY,
              ts_ms          INTEGER NOT NULL,
              rule_id        TEXT NOT NULL,
              instance       TEXT NOT NULL,
              level          TEXT NOT NULL,   -- normal|warning|degraded
              previous_level TEXT NOT NULL,
              title          TEXT NOT NULL,
              problem        TEXT NOT NULL,
              cause          TEXT NOT NULL,
              confidence     TEXT NOT NULL,   -- unknown|possible|likely
              value          REAL,
              notified       INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_alerts_rule ON alerts (rule_id, instance, id);
            CREATE VIEW IF NOT EXISTS v_open_alerts AS
              SELECT * FROM alerts a WHERE level <> 'normal'
              AND id = (SELECT MAX(id) FROM alerts b WHERE b.rule_id = a.rule_id AND b.instance = a.instance);
            """);
    }

    public Task PublishAsync(Alert alert, CancellationToken cancellationToken)
    {
        Execute("""
            INSERT INTO alerts (ts_ms, rule_id, instance, level, previous_level, title, problem, cause, confidence, value, notified)
            VALUES ($ts, $rule, $instance, $level, $previous, $title, $problem, $cause, $confidence, $value, $notified)
            """,
            ("$ts", alert.Timestamp.ToUnixTimeMilliseconds()), ("$rule", alert.RuleId), ("$instance", alert.Instance),
            ("$level", Text(alert.Level)), ("$previous", Text(alert.PreviousLevel)), ("$title", alert.Title),
            ("$problem", alert.Problem), ("$cause", alert.Cause.Text), ("$confidence", alert.Cause.Confidence.ToString().ToLowerInvariant()),
            ("$value", alert.Value ?? (object)DBNull.Value), ("$notified", alert.Notify ? 1 : 0));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Closes alerts left open by the last run. The program can't know what happened while it was off;
    /// a problem that is still there is raised again within minutes.
    /// </summary>
    public void CloseLeftovers(DateTimeOffset now) => Execute("""
        INSERT INTO alerts (ts_ms, rule_id, instance, level, previous_level, title, problem, cause, confidence, value, notified)
        SELECT $now, rule_id, instance, 'normal', level, 'Monitoring restarted', 'Closed because the alerts program restarted.', '', 'unknown', NULL, 0
        FROM v_open_alerts WHERE rule_id NOT LIKE 'drift:%'
        """, ("$now", now.ToUnixTimeMilliseconds()));

    /// <summary>Closes slow-decline alerts that the latest check no longer finds, and returns those still open.</summary>
    public IReadOnlySet<(string RuleId, string Instance)> SyncDrift(IReadOnlyCollection<Alert> found, DateTimeOffset now)
    {
        var open = new HashSet<(string RuleId, string Instance)>();
        using (var connection = new SqliteConnection(_connectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT rule_id, instance FROM v_open_alerts WHERE rule_id LIKE 'drift:%'";
            using var reader = command.ExecuteReader();
            while (reader.Read()) open.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var gone in open.Where(o => !found.Any(f => f.RuleId == o.RuleId && f.Instance == o.Instance)).ToList())
        {
            Execute("""
                INSERT INTO alerts (ts_ms, rule_id, instance, level, previous_level, title, problem, cause, confidence, value, notified)
                VALUES ($now, $rule, $instance, 'normal', 'warning', 'Slow decline cleared', 'This week is back within the old normal range.', '', 'unknown', NULL, 0)
                """, ("$now", now.ToUnixTimeMilliseconds()), ("$rule", gone.RuleId), ("$instance", gone.Instance));
            open.Remove(gone);
        }
        return open;
    }

    private static string Text(AlertLevel level) => level switch
    {
        AlertLevel.Degraded => "degraded",
        AlertLevel.EarlyWarning => "warning",
        _ => "normal",
    };

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }
}
