# Windows System Monitor

Shows whether a Windows PC is running as well as it normally does, and says why when it isn't. Everything stays on the PC.

| Program | What it does |
|---|---|
| [collector](collector/README.md) | Takes a reading every 10 seconds and learns what is normal for this PC |
| [dashboard](dashboard/README.md) | Blazor page at http://localhost:5141 that shows each reading against its normal range |
| [alerts](alerts/README.md) | Windows notification when performance gets worse, with the likely reason |

## Install it on a PC

Needs 64-bit Windows 10 (2004 or later) or Windows 11. It does not need .NET or administrator rights.

1. Download `WindowsSystemMonitor-Setup-<version>.exe` from this repository's Releases and run it. It is not signed, so Windows SmartScreen may warn: choose **More info**, then **Run anyway**.
2. Tick what should start when you sign in. The collector and alerts are ticked, the dashboard is not.
3. Open **Windows System Monitor** from the Start menu.

Each PC learns its own normal ranges, which takes at least 3 days of use. Until then only the fixed limits apply.
Programs that count as building, ripping or watching are listed in `collector\collector.json` in the install folder,
`%LOCALAPPDATA%\Programs\WindowsSystemMonitor`. The list has FlacRipper for ripping, so add what that PC uses,
then run `SystemMonitor.Collector.exe stop` and sign in again.

Installing a newer version keeps your settings and readings. It also takes over from a collector that was started from
another folder. Uninstall from Windows Settings; it asks whether to delete the readings in `%LOCALAPPDATA%\WindowsSystemMonitor`.

## Build it

Needs the .NET 10 SDK and Inno Setup 6.3 or later (`winget install JRSoftware.InnoSetup`).

```powershell
.\installer\build.ps1 -Version 1.0.0     # writes artifacts\WindowsSystemMonitor-Setup-1.0.0.exe
```

Every push to `main` builds the installer on GitHub and tries installing, upgrading and uninstalling it on a clean Windows
machine. Pushing a tag such as `v1.0.1` also attaches it to a release.

Third-party components in the installer are listed in [licenses](licenses/README.md).
