# PerfAlerts

Watches the collector's `metrics.db`, warns when this PC's performance starts to degrade or has degraded, and says why.

## Try it (Windows 10 2004 or later, .NET 10 SDK)

    dotnet test tests/PerfAlerts.Tests
    dotnet run --project src/PerfAlerts.App -- --test-notification
    dotnet run --project src/PerfAlerts.App -- --demo

`--demo` plays made-up slowdowns, so it needs no collector. Without options, the program watches
`%LOCALAPPDATA%\WindowsSystemMonitor\metrics.db` and records alerts in `alerts.db` beside it. Run it in your own
Windows session; a Windows service can't show notifications.

The first run adds one registry entry for your user, which Windows needs to show notifications:
`HKCU\Software\Classes\AppUserModelId\WindowsSystemMonitor.Alerts`. `--unregister` removes it.

## How it decides

A reading counts against you only when it is outside this PC's normal range **and** past a fixed limit. At least 80% of
the readings in the time window have to be that bad. Until the normal range is learned, only the fixed limits apply.

| Problem | Early warning | Degraded |
|---|---|---|
| CPU use | 80% for 5 min | 95% for 5 min |
| Memory use | 85% for 5 min, or climbing steadily towards 93% within 30 min | 93% for 2 min |
| Memory plus page file | 85% for 5 min | 95% for 1 min |
| Disk read or write delay | 25 ms for 3 min | 60 ms for 2 min |
| CPU speed while at least 40% busy | below 85% for 3 min | below 65% for 2 min |
| CPU temperature | 85 °C for 3 min | 95 °C for 1 min |
| GPU temperature | 84 °C for 3 min | 92 °C for 1 min |
| Free disk space (drives under 15% free) | below 25 GB | below 8 GB |
| Slow decline | this week's typical value is 20% past the old normal range | |

**All these numbers are guesses.** They are in `src/PerfAlerts.Core/Rules.cs`, `AlertEngine.cs` (`EngineOptions`) and
`DriftCheck.cs`. Other guesses: CPU use may stay high four times longer while building or ripping; a problem clears after
3 good minutes; the same problem isn't shown again within 30 minutes; a program is named as the reason when it uses 35% or
more of what the listed programs use.

## The reason

The reason is what was using the resource while the problem was there, marked likely, possible or unknown. That is evidence,
not proof. Known limits:

- The collector counts disk and network traffic together per program, so a big download can be blamed for a slow disk.
- CPU temperature is often missing on Windows. The alert then says it can't tell heat from a power limit.
- A busy GPU alone does not alert.

## Not tested

Built and tested on Linux. The rules and the demo ran there, and so did the whole program against a database written by the
collector's own storage code, with made-up readings. **The Windows notification itself has never been shown**, and nothing
has run on a real Windows PC or with real readings.
Do Not Disturb, including its automatic setting for full-screen apps, can hide notifications.
