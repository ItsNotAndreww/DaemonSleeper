; DaemonSleeper native Inno Setup 6 installer
; Builds DaemonSleeper-Setup-v<AppVersion>.exe without spawning powershell.exe.

#ifndef AppVersion
  #define AppVersion "1.0.1"
#endif

#ifndef StagingDir
  #define StagingDir "..\dist\stage"
#endif

#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{8E3C6B2A-7F41-4A9D-9C65-1B4E2D9A8F10}
AppName=DaemonSleeper
AppVersion={#AppVersion}
AppVerName=DaemonSleeper {#AppVersion}
AppPublisher=DaemonSleeper
DefaultDirName={autopf}\DaemonSleeper
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern
LicenseFile=..\LICENSE
SetupIconFile=..\assets\DaemonSleeper.ico
UninstallDisplayIcon={app}\DaemonSleeper.UI.exe
UninstallDisplayName=DaemonSleeper
OutputDir={#OutputDir}
OutputBaseFilename=DaemonSleeper-Setup-v{#AppVersion}
Compression=lzma2
SolidCompression=yes
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[InstallDelete]
Type: files; Name: "{app}\profiles\curseforge-overwolf.json"

[Files]
Source: "{#StagingDir}\DaemonSleeper.Service.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\DaemonSleeper.Tray.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\DaemonSleeper.UI.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\profiles\*.json"; DestDir: "{app}\profiles"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\DaemonSleeper"; Filename: "{app}\DaemonSleeper.UI.exe"; WorkingDir: "{app}"; IconFilename: "{app}\DaemonSleeper.UI.exe"

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DaemonSleeper"; ValueData: """{app}\DaemonSleeper.Tray.exe"""; Flags: uninsdeletevalue

[Run]
Filename: "{app}\DaemonSleeper.Tray.exe"; WorkingDir: "{app}"; Flags: runasoriginaluser nowait
Filename: "{app}\DaemonSleeper.UI.exe"; WorkingDir: "{app}"; Description: "Open DaemonSleeper"; Flags: postinstall runasoriginaluser nowait skipifsilent

[Code]
const
  SC_MANAGER_CONNECT = $0001;
  SERVICE_CHANGE_CONFIG = $0002;
  SERVICE_QUERY_STATUS = $0004;
  SERVICE_STOPPED = $00000001;
  SERVICE_RUNNING = $00000004;
  SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;
  SERVICE_NAME = 'DaemonSleeper';

type
  TServiceStatus = record
    dwServiceType: DWORD;
    dwCurrentState: DWORD;
    dwControlsAccepted: DWORD;
    dwWin32ExitCode: DWORD;
    dwServiceSpecificExitCode: DWORD;
    dwCheckPoint: DWORD;
    dwWaitHint: DWORD;
  end;

  TServiceDelayedAutoStartInfo = record
    fDelayedAutostart: DWORD;
  end;

function OpenSCManagerW(lpMachineName: Longint; lpDatabaseName: Longint; dwDesiredAccess: DWORD): THandle;
  external 'OpenSCManagerW@advapi32.dll stdcall';

function OpenServiceW(hSCManager: THandle; lpServiceName: string; dwDesiredAccess: DWORD): THandle;
  external 'OpenServiceW@advapi32.dll stdcall';

function QueryServiceStatus(hService: THandle; var lpServiceStatus: TServiceStatus): BOOL;
  external 'QueryServiceStatus@advapi32.dll stdcall';

function ChangeServiceConfig2W(hService: THandle; dwInfoLevel: DWORD; var lpInfo: TServiceDelayedAutoStartInfo): BOOL;
  external 'ChangeServiceConfig2W@advapi32.dll stdcall';

function CloseServiceHandle(hSCObject: THandle): BOOL;
  external 'CloseServiceHandle@advapi32.dll stdcall';

function ServiceExists(const Name: string): Boolean;
var
  hScm, hSvc: THandle;
begin
  Result := False;
  hScm := OpenSCManagerW(0, 0, SC_MANAGER_CONNECT);
  if hScm = 0 then
    Exit;
  try
    hSvc := OpenServiceW(hScm, Name, SERVICE_QUERY_STATUS);
    if hSvc <> 0 then
    begin
      Result := True;
      CloseServiceHandle(hSvc);
    end;
  finally
    CloseServiceHandle(hScm);
  end;
end;

function GetServiceCurrentState(const Name: string): DWORD;
var
  hScm, hSvc: THandle;
  Status: TServiceStatus;
begin
  Result := 0;
  hScm := OpenSCManagerW(0, 0, SC_MANAGER_CONNECT);
  if hScm = 0 then
    Exit;
  try
    hSvc := OpenServiceW(hScm, Name, SERVICE_QUERY_STATUS);
    if hSvc <> 0 then
    begin
      try
        if QueryServiceStatus(hSvc, Status) then
          Result := Status.dwCurrentState;
      finally
        CloseServiceHandle(hSvc);
      end;
    end;
  finally
    CloseServiceHandle(hScm);
  end;
end;

function WaitForServiceState(const Name: string; DesiredState: DWORD; TimeoutMs: Integer): Boolean;
var
  Elapsed: Integer;
  State: DWORD;
begin
  Result := False;
  Elapsed := 0;
  while Elapsed < TimeoutMs do
  begin
    if not ServiceExists(Name) then
    begin
      Result := (DesiredState = SERVICE_STOPPED);
      Exit;
    end;
    State := GetServiceCurrentState(Name);
    if State = DesiredState then
    begin
      Result := True;
      Exit;
    end;
    Sleep(250);
    Elapsed := Elapsed + 250;
  end;
end;

procedure StopRunningProcessesAndService();
var
  TaskKillExe, ScExe: string;
  ResultCode: Integer;
begin
  TaskKillExe := ExpandConstant('{sys}\taskkill.exe');
  ScExe := ExpandConstant('{sys}\sc.exe');

  // Stop Tray first so clicks cannot re-launch UI during shutdown.
  Exec(TaskKillExe, '/IM DaemonSleeper.Tray.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(TaskKillExe, '/IM DaemonSleeper.UI.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  if ServiceExists(SERVICE_NAME) then
  begin
    Exec(ScExe, 'stop ' + SERVICE_NAME, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    WaitForServiceState(SERVICE_NAME, SERVICE_STOPPED, 20000);
  end;

  // Ensure the service binary handle is released before overwriting or running --restore.
  Exec(TaskKillExe, '/IM DaemonSleeper.Service.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(350);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningProcessesAndService();
  Result := '';
end;

procedure ClearServiceDelayedAutoStart(const Name: string);
var
  hScm, hSvc: THandle;
  DelayedInfo: TServiceDelayedAutoStartInfo;
begin
  hScm := OpenSCManagerW(0, 0, SC_MANAGER_CONNECT);
  if hScm = 0 then
    Exit;
  try
    hSvc := OpenServiceW(hScm, Name, SERVICE_CHANGE_CONFIG);
    if hSvc <> 0 then
    begin
      try
        DelayedInfo.fDelayedAutostart := 0;
        ChangeServiceConfig2W(hSvc, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, DelayedInfo);
      finally
        CloseServiceHandle(hSvc);
      end;
    end;
  finally
    CloseServiceHandle(hScm);
  end;
end;

procedure ConfigureAndStartService();
var
  ScExe, ServiceExe, BinPathArg, SvcArgs: string;
  ResultCode: Integer;
begin
  ScExe := ExpandConstant('{sys}\sc.exe');
  ServiceExe := ExpandConstant('{app}\DaemonSleeper.Service.exe');
  BinPathArg := 'binPath= "\"' + ServiceExe + '\""';

  if ServiceExists(SERVICE_NAME) then
    SvcArgs := 'config ' + SERVICE_NAME + ' ' + BinPathArg + ' start= auto DisplayName= "DaemonSleeper"'
  else
    SvcArgs := 'create ' + SERVICE_NAME + ' ' + BinPathArg + ' start= auto DisplayName= "DaemonSleeper"';

  if (not Exec(ScExe, SvcArgs, '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
  begin
    if not WizardSilent then
    begin
      if ResultCode = 1072 then
        MsgBox('Windows service "DaemonSleeper" is marked for deletion. Close Services (services.msc) or reboot, then re-run setup.', mbError, MB_OK)
      else
        MsgBox('Failed to configure the DaemonSleeper Windows service (sc.exe exit code ' + IntToStr(ResultCode) + ').', mbError, MB_OK);
    end;
    Exit;
  end;

  // Explicitly clear DelayedAutoStart on in-place upgrades from v1.0.0 (delayed-auto -> auto).
  ClearServiceDelayedAutoStart(SERVICE_NAME);

  Exec(ScExe, 'description ' + SERVICE_NAME + ' "Sleeps idle background services and helper processes for desktop suites and game launchers on demand."', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ScExe, 'failure ' + SERVICE_NAME + ' reset= 86400 actions= restart/10000/restart/30000//', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ScExe, 'failureflag ' + SERVICE_NAME + ' 1', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  if Exec(ScExe, 'start ' + SERVICE_NAME, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    if not WaitForServiceState(SERVICE_NAME, SERVICE_RUNNING, 20000) then
    begin
      if not WizardSilent then
        MsgBox('The DaemonSleeper service was installed but did not reach the Running state within 20 seconds. Check Windows Event Viewer (Application log).', mbInformation, MB_OK);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    ConfigureAndStartService();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ScExe, ServiceExe, ProgramDataDir, BaselinePath: string;
  RestoreCode, DeleteCode: Integer;
  RestoreOk: Boolean;
begin
  if CurUninstallStep = usUninstall then
  begin
    // 1. Stop Tray, UI, and DaemonSleeper service before restoring baseline or deleting files.
    StopRunningProcessesAndService();

    ScExe := ExpandConstant('{sys}\sc.exe');
    ServiceExe := ExpandConstant('{app}\DaemonSleeper.Service.exe');
    ProgramDataDir := ExpandConstant('{commonappdata}\DaemonSleeper');
    BaselinePath := ProgramDataDir + '\baseline.json';

    // 2. Restore original Windows service startup modes BEFORE deleting service or files.
    RestoreOk := True;
    RestoreCode := 0;
    if FileExists(ServiceExe) then
    begin
      if (not Exec(ServiceExe, '--restore', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, RestoreCode)) or (RestoreCode <> 0) then
        RestoreOk := False;
    end
    else if FileExists(BaselinePath) then
    begin
      RestoreOk := False;
      RestoreCode := -1;
    end;

    // 3. Delete DaemonSleeper Windows service.
    if ServiceExists(SERVICE_NAME) then
      Exec(ScExe, 'delete ' + SERVICE_NAME, '', SW_HIDE, ewWaitUntilTerminated, DeleteCode);

    // 4. Remove ProgramData\DaemonSleeper only if --restore succeeded; otherwise preserve baseline.json.
    if DirExists(ProgramDataDir) then
    begin
      if RestoreOk then
      begin
        DelTree(ProgramDataDir, True, True, True);
      end
      else if not UninstallSilent then
      begin
        MsgBox(
          'DaemonSleeper could not restore all baseline Windows services (exit code ' + IntToStr(RestoreCode) + ').' + #13#10 + #13#10 +
          'Your original baseline data was preserved at:' + #13#10 +
          BaselinePath + #13#10 + #13#10 +
          'Inspect baseline.json to manually restore any listed services in services.msc.',
          mbError,
          MB_OK);
      end;
    end;
  end;
end;
