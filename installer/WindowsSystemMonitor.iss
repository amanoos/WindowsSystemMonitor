; Installs the collector, dashboard and alerts for the current user. Build it with build.ps1.
; Needs Inno Setup 6.3 or later.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#define AppName "Windows System Monitor"
#define RunKey "Software\Microsoft\Windows\CurrentVersion\Run"
#define CollectorExe "SystemMonitor.Collector.exe"
#define DashboardExe "DesktopHealth.Dashboard.exe"
#define AlertsExe "PerfAlerts.App.exe"

[Setup]
; Never change AppId: Windows uses it to recognise an upgrade.
AppId={{A94650C6-10C3-4EDB-8B6B-F690A23F0DF5}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\WindowsSystemMonitor
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Everything runs as the signed-in user and starts from that user's Run key, so no administrator rights.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; Windows 10 2004, the oldest version the alerts' notifications support.
MinVersion=10.0.19041
OutputDir=..\artifacts
OutputBaseFilename=WindowsSystemMonitor-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
; The three programs each carry .NET. A dictionary larger than one copy stores it only once.
LZMADictionarySize=262144
LZMAUseSeparateProcess=yes
WizardStyle=modern
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\dashboard\{#DashboardExe}
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: autostart; Description: "Start when I sign in to Windows:"
Name: autostart\collector; Description: "Collector (needed to learn what is normal for this PC)"
Name: autostart\alerts; Description: "Alerts when performance gets worse"
Name: autostart\dashboard; Description: "Dashboard (otherwise the Start menu shortcut starts it)"; Flags: unchecked

[Files]
; Settings you may have edited are kept when upgrading.
Source: "{#PublishDir}\collector\collector.json"; DestDir: "{app}\collector"; Flags: onlyifdoesntexist
Source: "{#PublishDir}\dashboard\appsettings.json"; DestDir: "{app}\dashboard"; Flags: onlyifdoesntexist
Source: "{#PublishDir}\collector\*"; DestDir: "{app}\collector"; Excludes: "collector.json,*.pdb"; Flags: ignoreversion recursesubdirs
Source: "{#PublishDir}\dashboard\*"; DestDir: "{app}\dashboard"; Excludes: "\appsettings.json,*.pdb"; Flags: ignoreversion recursesubdirs
Source: "{#PublishDir}\alerts\*"; DestDir: "{app}\alerts"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs
Source: "..\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\dashboard\{#DashboardExe}"; Parameters: "--open"; WorkingDir: "{app}\dashboard"
Name: "{group}\Start alerts"; Filename: "{app}\alerts\{#AlertsExe}"; WorkingDir: "{app}\alerts"
Name: "{group}\Test alert notification"; Filename: "{app}\alerts\{#AlertsExe}"; Parameters: "--test-notification"; WorkingDir: "{app}\alerts"

[Registry]
; The collector's entry has the same name and form as its own "autostart on" command.
Root: HKCU; Subkey: "{#RunKey}"; ValueType: string; ValueName: "WindowsSystemMonitor"; ValueData: """{app}\collector\{#CollectorExe}"" run --background"; Flags: uninsdeletevalue; Tasks: autostart\collector
Root: HKCU; Subkey: "{#RunKey}"; ValueType: string; ValueName: "WindowsSystemMonitor.Alerts"; ValueData: """{app}\alerts\{#AlertsExe}"""; Flags: uninsdeletevalue; Tasks: autostart\alerts
Root: HKCU; Subkey: "{#RunKey}"; ValueType: string; ValueName: "WindowsSystemMonitor.Dashboard"; ValueData: """{app}\dashboard\{#DashboardExe}"""; Flags: uninsdeletevalue; Tasks: autostart\dashboard
; Unticking a box when installing again switches that one off.
Root: HKCU; Subkey: "{#RunKey}"; ValueType: none; ValueName: "WindowsSystemMonitor"; Flags: deletevalue; Tasks: not autostart\collector
Root: HKCU; Subkey: "{#RunKey}"; ValueType: none; ValueName: "WindowsSystemMonitor.Alerts"; Flags: deletevalue; Tasks: not autostart\alerts
Root: HKCU; Subkey: "{#RunKey}"; ValueType: none; ValueName: "WindowsSystemMonitor.Dashboard"; Flags: deletevalue; Tasks: not autostart\dashboard

[Run]
; Also stops a collector that was started from another folder, because only one can run at a time.
Filename: "{app}\collector\{#CollectorExe}"; Parameters: "stop"; Flags: runhidden; StatusMsg: "Starting the collector..."
Filename: "{app}\collector\{#CollectorExe}"; Parameters: "run --background"; Flags: runhidden nowait
Filename: "{app}\alerts\{#AlertsExe}"; Flags: nowait; Tasks: autostart\alerts
Filename: "{app}\dashboard\{#DashboardExe}"; Flags: nowait; Tasks: autostart\dashboard
Filename: "{app}\dashboard\{#DashboardExe}"; Parameters: "--open"; Description: "Open the dashboard"; Flags: nowait postinstall skipifsilent

[Code]
{ Ends only the copy in our own folder, never one that runs from somewhere else. }
procedure EndProgram(const Path: String);
var
  Locator, Service, Found, Item: Variant;
  I: Integer;
begin
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\cimv2');
    Found := Service.ExecQuery('SELECT * FROM Win32_Process WHERE Name = "' + ExtractFileName(Path) + '"');
    for I := 0 to Found.Count - 1 do
    begin
      Item := Found.ItemIndex(I);
      if not VarIsNull(Item.ExecutablePath) then
        if CompareText(Item.ExecutablePath, Path) = 0 then
          Item.Terminate();
    end;
  except
    Log('Could not end ' + Path + ': ' + GetExceptionMessage);
  end;
end;

procedure StopPrograms;
var
  Collector: String;
  ResultCode: Integer;
begin
  EndProgram(ExpandConstant('{app}\alerts\{#AlertsExe}'));
  EndProgram(ExpandConstant('{app}\dashboard\{#DashboardExe}'));
  Collector := ExpandConstant('{app}\collector\{#CollectorExe}');
  if FileExists(Collector) then
  begin
    { Asks it to finish writing first. }
    Exec(Collector, 'stop', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    EndProgram(Collector);
  end;
  { Windows releases a program's files a moment after it ends. }
  Sleep(1000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopPrograms;
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  Data: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopPrograms;
    Exec(ExpandConstant('{app}\alerts\{#AlertsExe}'), '--unregister', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\WindowsSystemMonitor');
    if DirExists(Data) then
      if SuppressibleMsgBox('Also delete the recorded readings and learned normal ranges?' + #13#10 + Data,
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
        DelTree(Data, True, True, True);
  end;
end;
