# Windows System Monitor: baseline collector

Samples this PC's performance every 10 seconds, stores it locally in SQLite, and learns what is normal for this machine. Nothing leaves the computer. Program names are stored; window titles and file names are not.

Needs 64-bit Windows and the .NET 10 SDK.

```powershell
dotnet test
dotnet run --project src/SystemMonitor.Collector -- probe     # one reading, printed, nothing stored
dotnet run --project src/SystemMonitor.Collector -- run       # collect until Ctrl+C or stop
dotnet run --project src/SystemMonitor.Collector -- status    # normal ranges learned so far
dotnet run --project src/SystemMonitor.Collector -- relearn   # start learning again, for example after new hardware
```

To collect all the time, publish a copy, so that rebuilding does not collide with the running one:

```powershell
dotnet publish src/SystemMonitor.Collector -c Release -o app
app\SystemMonitor.Collector.exe autostart on          # start hidden at every sign-in (also: off, status)
Start-Process app\SystemMonitor.Collector.exe "run --background"
app\SystemMonitor.Collector.exe stop
```

`autostart` adds one entry for your account under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. It appears in Task Manager's Startup apps, where it can also be switched off. A console window flashes briefly at sign-in. Messages go to `%LOCALAPPDATA%\WindowsSystemMonitor\collector.log`. Run `stop` before publishing again.

Start with `probe`. It lists anything it could not read on this PC.

Data goes to `%LOCALAPPDATA%\WindowsSystemMonitor\metrics.db`; `docs/data-format.md` describes it. Run the collector as your own signed-in user, not as a Windows service: it needs your profile folder, and it checks keyboard and mouse idle time.

**CPU temperature** normally needs an administrator terminal and the separate PawnIO driver, which LibreHardwareMonitor uses. This project does not install it. **Disk temperature** was also missing without administrator rights; whether they are enough to fix it is untested. Everything else was read without either.

## How the normal range is calculated

1. Each sample is labelled with what the PC seems to be doing: building, ripping, watching, idle or general. A 90% CPU is normal in a build and not normal when idle, so each activity gets its own range, plus one for everything together.
2. For each metric and activity, the samples are sorted. **Typical** is the median. **Low and high** are the 5th and 95th percentiles, so rare spikes do not stretch the range.
3. Very steady metrics get a minimum width (for example plus or minus 5 points for CPU usage, 3 °C for temperatures), so a trivial change does not look abnormal.
4. A range is not used until it has 720 samples (about 2 hours) from 3 different days.
5. After 7 days of data, or 28 days after its first sample for rarer activities, the reference range is **frozen**. If it kept moving, slow degradation would quietly become the new normal. A second range over the last 7 days shows drift away from it.

Two limits: about 1 sample in 10 falls outside the range by design, so only a sustained deviation means something. And the reference records how this PC runs during the learning week. If it is already slow then, that is what is learned.

Free disk space has no learned range, because it is a trend towards a limit.

## Guesses to confirm

All are defaults in `CollectorSettings.cs` and can be set in `collector.json`, except the minimum widths, which are in `Metrics.cs`.

| Guess | Value |
|---|---|
| Sampling interval | 10 s |
| Ready after / frozen after | 720 samples and 3 days / 7 days |
| Samples kept | 35 days (a synthetic test with 38 metrics came to about 280 MB, before process rows) |
| Building | listed build tools use at least 5% CPU together |
| Ripping | FlacRipper (confirmed) uses at least 1% CPU or 0.1 MB/s; the limits are not checked against a real rip |
| Watching | GPU video decoding at least 1% (3.8% was read while YouTube was playing), or a listed player uses at least 1% CPU |
| Idle | no keyboard or mouse input for 5 minutes |
| Program lists | FlacRipper and YouTube in the browser are confirmed; build tools and desktop video players are common names |

## What has been tested

- Range calculation, freezing, relearning, activity rules and reading while writing: 12 automated tests pass on Linux.
- The Windows program was built and run under Wine, a Windows compatibility layer. CPU usage, memory used, free space, top processes, storage and `status` worked.
- One `probe` reading on the real PC (Windows 11 Pro with an Intel processor and an NVIDIA graphics card), not as administrator: it built with no warnings and returned every metric except CPU and disk temperature. The values were not compared with Task Manager.
- Background collection on the real PC: samples arrive every 10 seconds, at about 1% of one CPU core and 90 MB of memory.
- **Not tested yet:** an actual sign-out and sign-in, a FlacRipper rip being labelled "ripping", CPU and disk temperature, recovery after sleep, and running for days.
