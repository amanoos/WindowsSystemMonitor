# Data format, version 1 (draft)

The collector is the only writer; dashboard and alerts only read.
Values marked **(guess)** are starting points that have not been confirmed. They live in the collector's settings, so read them from the data, do not copy them.

- Runtime: .NET 10 (LTS). `Microsoft.Data.Sqlite`.
- File: `%LOCALAPPDATA%\WindowsSystemMonitor\metrics.db` (SQLite, WAL mode).
- Open with `Mode=ReadOnly`, keep transactions short, set `Default Timeout=5`. Do not write to this file; keep your own state in your own database beside it.
- All timestamps are UTC, Unix **milliseconds** (INTEGER). Never local time.
- **A missing value is not zero.** No row means "not available" or "not applicable" (for example disk latency when the disk did nothing in the interval).
- Additive changes (new metric, new column, new table) keep `schema_version` = 1. Ignore ids you do not know.

## Tables

```sql
-- key/value: schema_version, interval_ms, min_samples, min_days, freeze_days,
-- reference_start_ms, elevated (0/1), logical_cpus, last_baseline_ms
CREATE TABLE schema_info (key TEXT PRIMARY KEY, value TEXT NOT NULL);

CREATE TABLE metrics (
  metric_key  INTEGER PRIMARY KEY,
  metric_id   TEXT NOT NULL,              -- see list below
  instance    TEXT NOT NULL DEFAULT '',   -- '' or drive / disk / sensor
  unit        TEXT NOT NULL,              -- '%','ms','MB','MB/s','C','count/s','count'
  label       TEXT NOT NULL,              -- display name
  bad_when    TEXT NOT NULL,              -- 'high' | 'low' | 'none'
  kind        TEXT NOT NULL,              -- 'range' (has a baseline) | 'capacity' (no baseline, use a fixed limit)
  UNIQUE (metric_id, instance));

CREATE TABLE samples (
  ts_ms       INTEGER PRIMARY KEY,        -- end of the interval
  interval_ms INTEGER NOT NULL,           -- actual elapsed time measured
  activity    TEXT NOT NULL);             -- building|ripping|watching|idle|general

CREATE TABLE sample_values (
  metric_key INTEGER NOT NULL, ts_ms INTEGER NOT NULL, value REAL NOT NULL,
  PRIMARY KEY (metric_key, ts_ms)) WITHOUT ROWID;

-- Top 5 (guess) by CPU, by memory and by I/O, merged. Processes with the same name are added together.
CREATE TABLE sample_processes (
  ts_ms INTEGER NOT NULL, name TEXT NOT NULL, instances INTEGER NOT NULL,
  cpu_pct REAL NOT NULL,                  -- share of the whole machine, 0-100
  memory_mb REAL NOT NULL,                -- working set; shared pages can be counted twice
  io_mb_s REAL NOT NULL,                  -- all file, device and network I/O, not only disk
  PRIMARY KEY (ts_ms, name)) WITHOUT ROWID;

CREATE TABLE baselines (
  metric_key   INTEGER NOT NULL,
  activity     TEXT NOT NULL,             -- an activity above, or 'all'
  baseline     TEXT NOT NULL,             -- 'reference' | 'rolling'
  status       TEXT NOT NULL,             -- 'learning' | 'provisional' | 'frozen' | 'current'
  low REAL, median REAL, high REAL,       -- NULL while learning
  p5 REAL, p95 REAL,                      -- raw percentiles before the minimum band is applied
  sample_count INTEGER NOT NULL, day_count INTEGER NOT NULL,
  from_ms INTEGER, to_ms INTEGER, computed_ms INTEGER NOT NULL,
  PRIMARY KEY (metric_key, activity, baseline)) WITHOUT ROWID;

-- Convenience views
-- v_samples  : ts_ms, interval_ms, activity, metric_id, instance, unit, value
-- v_baselines: metric_id, instance, unit, label, bad_when, + every baselines column
```

## Metric ids

| metric_id | instance | unit | bad_when | kind |
|---|---|---|---|---|
| `cpu.usage` | | % | high | range |
| `cpu.performance` (speed relative to base clock, can exceed 100) | | % | low | range |
| `memory.used` | | % | high | range |
| `memory.committed` | | % | high | range |
| `memory.pages_input` (hard faults) | | count/s | high | range |
| `disk.active` | disk, e.g. `0 C:` | % | high | range |
| `disk.read_latency`, `disk.write_latency` | disk | ms | high | range |
| `disk.queue` | disk | count | high | range |
| `disk.read`, `disk.write` | disk | MB/s | none | range |
| `disk.free` | drive, e.g. `C:` | % | low | capacity |
| `disk.free_mb` | drive | MB | low | capacity |
| `network.received`, `network.sent` (all adapters) | | MB/s | none | range |
| `gpu.usage` (busiest engine) | | % | high | range |
| `gpu.video_decode` | | % | none | range |
| `gpu.memory_used` | | MB | high | range |
| `temperature.cpu`, `temperature.gpu`, `temperature.disk` | sensor/hardware name | C | high | range |

Temperatures may be entirely absent. CPU temperature normally needs the collector elevated plus the PawnIO driver.

## Using the baselines

- `reference`: this machine's normal, learned first and then **frozen**, so slow degradation is not absorbed into "normal". Compare against this.
- `rolling`: the last 7 days (guess), `status` = `current`. Rolling drifting from reference is the slow-degradation signal.
- `learning`: under 720 samples or 3 distinct days (guess). Do not judge against it. `provisional`: usable, still updating. `frozen`: final until you run `relearn`.
- Look up the row for the current activity; if it is `learning`, fall back to `all`; if that is learning too, say "still learning".
- `low`/`high` come from the 5th and 95th percentiles, so about 1 sample in 10 is outside by design. Require a sustained deviation before alerting.
- Newest `samples.ts_ms` older than 3 intervals means the collector is stopped or the PC slept. Do not show old values as current.
