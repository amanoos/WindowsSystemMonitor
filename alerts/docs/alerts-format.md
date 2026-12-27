# Alert history format, version 1

The alerts program is the only writer; open it with `Mode=ReadOnly`.

- File: `alerts.db`, beside `metrics.db` (SQLite, WAL). It doesn't exist until the alerts program has run.
- Table `alerts`, one row per change of level: `id`, `ts_ms` (UTC, Unix ms), `rule_id`, `instance` (`''` or drive/disk/sensor),
  `level` and `previous_level` (`normal` | `warning` | `degraded`), `title`, `problem`, `cause`,
  `confidence` (`unknown` | `possible` | `likely`), `value` (may be NULL), `notified` (0 = recorded but not shown).
- View `v_open_alerts`: the latest row per rule and instance where the level is not `normal`. Use it for "what is wrong now".
- `rule_id` starting with `drift:` is slow decline over a week, not a problem right now.
- Order by `id`, not `ts_ms`.
