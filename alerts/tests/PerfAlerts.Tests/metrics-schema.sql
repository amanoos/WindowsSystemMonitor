-- Copied from collector/docs/data-format.md, version 1. The view follows its description there.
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

CREATE VIEW v_baselines AS
  SELECT m.metric_id, m.instance, m.unit, m.label, m.bad_when, b.*
  FROM baselines b JOIN metrics m ON m.metric_key = b.metric_key;
