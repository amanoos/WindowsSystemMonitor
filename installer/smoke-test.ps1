# Installs, upgrades and uninstalls for real, so run it only on a throwaway machine such as a GitHub runner.
param([Parameter(Mandatory)][string]$Setup)
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This test installs and removes the programs. It only runs on a build server.' }

$app = "$env:LOCALAPPDATA\Programs\WindowsSystemMonitor"
$data = "$env:LOCALAPPDATA\WindowsSystemMonitor"
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$logs = Join-Path (Split-Path $Setup) 'logs'
New-Item $logs -ItemType Directory -Force | Out-Null

function Check($what, $ok) { if (-not $ok) { throw "FAILED: $what" }; Write-Host "ok: $what" }
function WaitFor($what, $seconds, $test) {
    $end = (Get-Date).AddSeconds($seconds)
    while (-not ($ok = & $test) -and (Get-Date) -lt $end) { Start-Sleep 1 }
    Check $what $ok
}
function Install($name, $tasks) {
    $p = Start-Process $Setup "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS=`"$tasks`" /LOG=`"$logs\$name.log`"" -PassThru
    if (-not $p.WaitForExit(300000)) { throw "$name did not finish." }
    Check "$name exits with 0" ($p.ExitCode -eq 0)
}
function Ours($name) { @(Get-Process $name -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$app\*" }) }
function RunValue($name) { (Get-ItemProperty $runKey).$name }
function Page { try { (Invoke-WebRequest http://localhost:5141 -UseBasicParsing -TimeoutSec 10).Content } catch { '' } }

Install 'install' 'autostart\collector,autostart\alerts,autostart\dashboard'
WaitFor 'collector runs' 20 { (Ours SystemMonitor.Collector).Count -eq 1 }
WaitFor 'alerts run' 20 { (Ours PerfAlerts.App).Count -eq 1 }
WaitFor 'dashboard answers' 60 { (Page).Length -gt 0 }
WaitFor 'normal ranges file has readings' 60 {
    (& "$app\collector\SystemMonitor.Collector.exe" status) -match 'cpu\.usage' }
WaitFor 'alerts opened the readings' 30 { Test-Path "$data\alerts.db" }
Check 'dashboard shows recorded readings, not samples' ((Page) -notmatch 'sample data')
Check 'dashboard stylesheet is served' ((Invoke-WebRequest http://localhost:5141/app.css -UseBasicParsing).StatusCode -eq 200)

# Windows runs sign-in programs with its own folder as the current one.
Ours DesktopHealth.Dashboard | Stop-Process -Force
Start-Process (RunValue 'WindowsSystemMonitor.Dashboard').Trim('"') -WorkingDirectory "$env:windir\System32"
WaitFor 'dashboard answers when started like at sign-in' 60 { (Page).Length -gt 0 }
Check 'stylesheet is served when started like at sign-in' ((Invoke-WebRequest http://localhost:5141/app.css -UseBasicParsing).StatusCode -eq 200)

$stop = Start-Process "$app\collector\SystemMonitor.Collector.exe" stop -Wait -PassThru
Check 'collector stops when asked' ($stop.ExitCode -eq 0 -and (Ours SystemMonitor.Collector).Count -eq 0)
$command = RunValue 'WindowsSystemMonitor'
Check 'collector sign-in entry is right' ($command -eq "`"$app\collector\SystemMonitor.Collector.exe`" run --background")
Start-Process "$app\collector\SystemMonitor.Collector.exe" 'run --background' -WorkingDirectory "$env:windir\System32"
WaitFor 'collector runs when started like at sign-in' 20 { (Ours SystemMonitor.Collector).Count -eq 1 }

$json = "$app\collector\collector.json"
(Get-Content $json -Raw).Replace('"MinSamples": 720', '"MinSamples": 721') | Set-Content $json
Install 'upgrade while running, with only the collector ticked' 'autostart\collector'
Check 'edited settings are kept' ((Get-Content $json -Raw) -match '"MinSamples": 721')
WaitFor 'collector runs again' 20 { (Ours SystemMonitor.Collector).Count -eq 1 }
Check 'unticked programs no longer start at sign-in' (-not (RunValue 'WindowsSystemMonitor.Alerts') -and -not (RunValue 'WindowsSystemMonitor.Dashboard'))
Check 'old alerts and dashboard were ended' ((Ours PerfAlerts.App).Count -eq 0 -and (Ours DesktopHealth.Dashboard).Count -eq 0)

# Uninstall with everything running, because then nothing but our own script ends the programs.
Install 'install again with everything ticked' 'autostart\collector,autostart\alerts,autostart\dashboard'
WaitFor 'all three run again' 60 {
    (Ours SystemMonitor.Collector).Count -eq 1 -and (Ours PerfAlerts.App).Count -eq 1 -and (Page).Length -gt 0 }

$p = Start-Process "$app\unins000.exe" "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$logs\uninstall.log`"" -PassThru
$p.WaitForExit(120000) | Out-Null
WaitFor 'program folder is gone' 30 { -not (Test-Path $app) }
Check 'nothing is left running' (-not (Get-Process SystemMonitor.Collector, PerfAlerts.App, DesktopHealth.Dashboard -ErrorAction SilentlyContinue))
Check 'no sign-in entry is left' (-not (RunValue 'WindowsSystemMonitor') -and
    -not (RunValue 'WindowsSystemMonitor.Alerts') -and -not (RunValue 'WindowsSystemMonitor.Dashboard'))
Check 'the installer could end every program itself' (-not (Select-String "$logs\*.log" -Pattern 'Could not end'))
Check 'recorded readings are kept' (Test-Path "$data\metrics.db")
