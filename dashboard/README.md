# Desktop health dashboard

A local Blazor Server app (.NET 10) that shows each measurement against its normal range.

## Run it

Needs the .NET 10 SDK.

```
dotnet run --project DesktopHealth.Dashboard --launch-profile http
```

It opens http://localhost:5141 and only answers on this PC.
The look is frosted glass, light or dark after the Windows setting. The background shapes move four small steps a second to stay cheap, and all motion stops when Windows animation effects are off. You can also open `DesktopHealth.slnx` in Visual Studio or Rider.

## Where the readings come from

The page reads the collector's SQLite file, `%LOCALAPPDATA%\WindowsSystemMonitor\metrics.db`, and never writes to it.
If that file does not exist yet, the page shows sample data and says so at the top.
To force one or the other, set `Data:Source` in `appsettings.json` to `Sample` or `Collector`.

Any other source can replace it by implementing `IMetricSource`, registered in `Program.cs`.

## How the state is decided

| State | Rule | Setting |
|---|---|---|
| Normal | The median of the last 5 minutes is inside the range | `Health:RecentPeriod` |
| Drifting | It is outside, on the side that is bad | |
| Degraded | It is outside, and most of those readings are also past the fixed limit the alerts use | `Health:DegradedRule`, `Health:DegradedLimits` |
| Learning | The collector has no normal range for this yet | |
| No data | No recent reading, or the collector missed 3 in a row | `Health:StaleAfterIntervals` |

The fixed limits are copied from the alerts program's `Rules.cs`, so change both together. A measurement the alerts have no
limit for, such as GPU use, can drift but is never degraded. Before a normal range is learned, the fixed limit alone counts.
Set `Health:DegradedRule` to `RangeWidth` to judge by distance from normal instead: at least half the range's width outside it
(`Health:DegradedAtRangeWidths`).

Each reading is compared with normal for what the PC was doing at that moment, such as building or idle.
The headline takes the state of the worst measurement. If nothing is wrong but at least half are still learning, it says so instead of "Running normally".

## Guesses to tune

These have not been checked against a real PC:

- The 5 minutes, the fixed limits, half a range width and 3 missed readings above.
- Free disk space: drifting below 25 GB, degraded below 8 GB, and only for drives under 15% free (`Data:DiskFreeDriftingGb`, `Data:DiskFreeDegradedGb`, `Data:DiskFreeOnlyBelowPercent`). These match the alerts program, whose limits are in its `Rules.cs`; change both together.
- Every range and reading in the sample data.
