# Builds artifacts\WindowsSystemMonitor-Setup-<version>.exe. Needs the .NET 10 SDK and Inno Setup 6.3 or later.
param([ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '1.0.0')
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
          "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it with: winget install JRSoftware.InnoSetup' }

function Publish($name, $project, $extra) {
    # Self-contained, so the other PC does not need .NET.
    dotnet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained true `
        -o (Join-Path $publish $name) "-p:Version=$Version" @extra
    if ($LASTEXITCODE) { throw "Publishing $name failed." }
}
Publish 'collector' 'collector\src\SystemMonitor.Collector' @()
Publish 'dashboard' 'dashboard\DesktopHealth.Dashboard' @('-p:NoConsole=true')
Publish 'alerts' 'alerts\src\PerfAlerts.App' @('-p:NoConsole=true')

& $iscc /Qp "/DAppVersion=$Version" "/DPublishDir=$publish" (Join-Path $PSScriptRoot 'WindowsSystemMonitor.iss')
if ($LASTEXITCODE) { throw 'Building the installer failed.' }
