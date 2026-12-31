; Inno Setup script for Alpha AI Tracker
; Produces a single .exe installer with wizard UI
; Requires Inno Setup 6+ (https://jrsoftware.org/isinfo.php)

; Generated app identifiers from APP_IDENTIFIERS
#include "windows\windows_vars.iss"

#define MyAppAssocName MyAppName + " File"
#define MyAppAssocExt ".myp"
#define MyAppAssocKey StringChange(MyAppAssocName, " ", "") + MyAppAssocExt

; Read version from VERSION file (single source of truth)
#define VERSION_FILE FileOpen("..\\VERSION")
#define MyAppVersion FileRead(VERSION_FILE)
#undef VERSION_FILE

[Setup]
AppId={{B0A0A0A0-1A2B-3C4D-5E6F-7A8B9C0D1E2F}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
; win-x64 publish — install under Program Files (not Program Files (x86)).
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ChangesAssociations=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
OutputDir=..\installers
OutputBaseFilename=AlphaAITracker-Setup-{#MyAppVersion}
Compression=lzma
SolidCompression=yes
WizardStyle=modern
SetupIconFile=avalonia-logo.ico
CloseApplications=force
AppMutex={#APP_MUTEX}
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
CreateUninstallRegKey=yes
; Force silent kill before any install steps

; DirectML.dll is now REQUIRED (DirectML ORT build: the phone worker runs on the NVIDIA card).
; It ships with the publish output — never delete it here.

[Languages]

Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "windows\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "Platform\Linux\*;Service\*;redist\*"
; restartreplace: if a handle still holds Service\*.dll after stop attempts, schedule
; replace on reboot instead of failing the whole upgrade with DeleteFile code 5.
; Service payload is REQUIRED — a missing windows\Service folder must fail the bake,
; not silently install an open endpoint without LocalSystem enforcement.
Source: "windows\Service\*"; DestDir: "{app}\Service"; Flags: ignoreversion recursesubdirs createallsubdirs restartreplace
Source: "windows\config.enc"; DestDir: "{app}"; Flags: ignoreversion; Check: FileExists(ExpandConstant('{src}\windows\config.enc'))
Source: "..\appsettings.json"; DestDir: "{app}"; Flags: ignoreversion
; Keep VC++ redistributables under {app}\redist (not only {tmp}) so post-install
; Exec can run them reliably and IT can re-run / verify. Bake always downloads both.
#if FileExists(AddBackslash(SourcePath) + "windows\redist\vc_redist.x64.exe")
Source: "windows\redist\vc_redist.x64.exe"; DestDir: "{app}\redist"; Flags: ignoreversion
#endif
#if FileExists(AddBackslash(SourcePath) + "windows\redist\vc_redist.x86.exe")
Source: "windows\redist\vc_redist.x86.exe"; DestDir: "{app}\redist"; Flags: ignoreversion
#endif

[Registry]
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocExt}\OpenWithProgids"; ValueType: string; ValueName: "{#MyAppAssocKey}"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocKey}"; ValueType: string; ValueName: ""; ValueData: "{#MyAppAssocName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocKey}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocKey}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""

; No Start menu or desktop shortcuts — the tracker is headless-only (watchdog / autostart use --background).
[InstallDelete]
Type: files; Name: "{autoprograms}\{#MyAppName}.lnk"
Type: files; Name: "{autodesktop}\{#MyAppName}.lnk"
Type: files; Name: "{commondesktop}\{#MyAppName}.lnk"

[Run]
; VC++ is installed from CurStepChanged(ssPostInstall) → InstallVcRedists (logged).
; [Run] alone was unreliable on clean Win10 (quiet child install skipped / no Control Panel entry).

[Code]

// ────────────────────────────────────────────────
// Upgrade / install must unlock Service\*.dll BEFORE file copy.
// Root cause of DeleteFile code 5: LocalSystem DLP service keeps
// AlphaAITracker.Service.dll mapped; admin "sc stop" is denied by locked DACL,
// so we stop/kill/delete via a short SYSTEM scheduled task (TEMP script — not
// ProgramData\dlp, which can be ACL-denied).
//
// ⚠️ NEVER pass taskkill /T (tree-kill). Self-updater is a descendant of the app.
// ────────────────────────────────────────────────

var
  GInstallSucceeded: Boolean;
  GServiceWasStoppedForUpgrade: Boolean;
  GNeedsRestart: Boolean;

procedure RestoreUsbStorage;
var
  ResultCode: Integer;
begin
  // DLP sets USBSTOR Start=4 (disabled). Must restore Start=3 (manual) on uninstall
  // or USB pendrives stay blocked after the service is gone.
  Exec('reg.exe',
    'add "HKLM\SYSTEM\CurrentControlSet\Services\USBSTOR" /v Start /t REG_DWORD /d 3 /f',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('sc.exe', 'config USBSTOR start= demand', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Strip AlphaAI-DLP hosts block + firewall rules left by DomainBlockEnforcer.
// Protected-uninstall also does this; Inno covers Apps & features uninstall path.
procedure ClearDlpWebBlock;
var
  ResultCode: Integer;
  ScriptDir, ScriptPath: string;
begin
  ScriptDir := ExpandConstant('{tmp}');
  ForceDirectories(ScriptDir);
  ScriptPath := ScriptDir + '\teardown-clear-hosts.ps1';
  SaveStringToFile(ScriptPath,
    '$ErrorActionPreference=''SilentlyContinue'''#13#10 +
    '$p=Join-Path $env:SystemRoot ''System32\drivers\etc\hosts'''#13#10 +
    'if (Test-Path $p) {'#13#10 +
    '  $c=Get-Content -LiteralPath $p -Raw'#13#10 +
    '  if ($null -ne $c -and $c -match ''AlphaAI-DLP'') {'#13#10 +
    '    $lines=$c -replace "`r`n","`n" -replace "`r","`n" -split "`n"'#13#10 +
    '    $kept=New-Object System.Collections.Generic.List[string]'#13#10 +
    '    $in=$false'#13#10 +
    '    foreach ($line in $lines) {'#13#10 +
    '      $t=$line.Trim()'#13#10 +
    '      if ($t -eq ''# AlphaAI-DLP-BEGIN'') { $in=$true; continue }'#13#10 +
    '      if ($t -eq ''# AlphaAI-DLP-END'') { $in=$false; continue }'#13#10 +
    '      if ($in) { continue }'#13#10 +
    '      if ($t -like ''*# AlphaAI-DLP*'') { continue }'#13#10 +
    '      [void]$kept.Add($line)'#13#10 +
    '    }'#13#10 +
    '    while ($kept.Count -gt 0 -and [string]::IsNullOrWhiteSpace($kept[$kept.Count-1])) { $kept.RemoveAt($kept.Count-1) }'#13#10 +
    '    $out=($kept -join "`r`n")'#13#10 +
    '    if ($out.Length -gt 0) { $out += "`r`n" }'#13#10 +
    '    [System.IO.File]::WriteAllText($p, $out, (New-Object System.Text.UTF8Encoding $false))'#13#10 +
    '  }'#13#10 +
    '}'#13#10 +
    '$out = netsh advfirewall firewall show rule name=all 2>$null'#13#10 +
    'foreach ($m in [regex]::Matches([string]$out, ''(?m)^Rule Name:\s*(.+?)\s*$'')) {'#13#10 +
    '  $n=$m.Groups[1].Value.Trim()'#13#10 +
    '  if ($n.StartsWith(''AlphaAI-DLP-'')) { netsh advfirewall firewall delete rule name="$n" | Out-Null }'#13#10 +
    '}'#13#10 +
    'ipconfig /flushdns | Out-Null'#13#10,
    False);
  Exec('powershell.exe',
    '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function ProcessExists(const ExeName: string): Boolean;
var
  ResultCode: Integer;
begin
  // find returns 0 when the image name is present in tasklist output.
  Result :=
    Exec('cmd.exe',
      '/C tasklist /FI "IMAGENAME eq ' + ExeName + '" | find /I "' + ExeName + '" >nul',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function ServiceDllUnlocked: Boolean;
var
  DllPath: string;
begin
  DllPath := ExpandConstant('{app}\Service\AlphaAITracker.Service.dll');
  if not FileExists(DllPath) then
  begin
    Result := True;
    Exit;
  end;
  // If we can rename aside and back, no process holds a mandatory lock.
  if RenameFile(DllPath, DllPath + '.upgrade-test') then
  begin
    RenameFile(DllPath + '.upgrade-test', DllPath);
    Result := True;
  end
  else
    Result := False;
end;

procedure RunSystemCmd(const CmdLine: string);
var
  ResultCode: Integer;
  Script: string;
  Task: string;
begin
  Script := ExpandConstant('{tmp}\aat-svc-upgrade.cmd');
  SaveStringToFile(Script,
    '@echo off' + #13#10 +
    CmdLine + #13#10, False);
  Task := '{#WINDOWS_SERVICE_MAINT_TASK}';
  Exec('schtasks.exe',
    '/Create /TN "' + Task + '" /TR "cmd.exe /c \"' + Script + '\"" /SC ONCE /ST 00:00 /RU SYSTEM /F',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('schtasks.exe', '/Run /TN "' + Task + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('ping', '127.0.0.1 -n 4 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('schtasks.exe', '/Delete /TN "' + Task + '" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Upgrade path: stop + kill + delete service registration so Service\*.dll unlocks.
// Does NOT clear hosts (avoids ProgramData ACL / long TR failures that used to skip stop).
procedure StopDeleteDlpServiceForUpgrade;
var
  ResultCode: Integer;
  Attempt: Integer;
begin
  GServiceWasStoppedForUpgrade := True;
  for Attempt := 1 to 3 do
  begin
    // Clear failure actions first (best-effort as admin; SYSTEM script repeats).
    Exec('sc.exe', 'failure {#WINDOWS_SERVICE_NAME} reset= 0 actions= //', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    RunSystemCmd(
      'sc.exe failure {#WINDOWS_SERVICE_NAME} reset= 0 actions= // >nul 2>&1 & ' +
      'sc.exe stop {#WINDOWS_SERVICE_NAME} >nul 2>&1 & ' +
      'ping 127.0.0.1 -n 3 -w 1000 >nul & ' +
      'taskkill /F /IM {#WINDOWS_SERVICE_EXE_NAME} >nul 2>&1 & ' +
      'sc.exe delete {#WINDOWS_SERVICE_NAME} >nul 2>&1 & ' +
      'taskkill /F /IM {#WINDOWS_SERVICE_EXE_NAME} >nul 2>&1');
    Exec('taskkill', '/F /IM {#WINDOWS_SERVICE_EXE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('ping', '127.0.0.1 -n 3 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if not ProcessExists('{#WINDOWS_SERVICE_EXE_NAME}') then
      Break;
  end;
end;

procedure StopDeleteDlpServiceAsSystem;
begin
  // Full uninstall path: hosts/USB cleanup + service stop.
  ClearDlpWebBlock;
  RestoreUsbStorage;
  StopDeleteDlpServiceForUpgrade;
  ClearDlpWebBlock;
end;

function KillRunningInstance: Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  // Kill tracker FIRST so a stuck --protected-uninstall cannot lock {app}\*.*
  // Kill by image name ONLY (no /T — see warning above).
  Exec('taskkill', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  StopDeleteDlpServiceForUpgrade;
  Exec('taskkill', '/F /IM {#WINDOWS_SERVICE_EXE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('ping', '127.0.0.1 -n 3 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure LockDlpServiceAcl;
var
  ResultCode: Integer;
begin
  // SY=full; BA=query only; AU=query status (LC) so the tracker is not Access Denied.
  // Must match ServiceAclHardener.LockedSddl. AU cannot stop the service.
  Exec('sc.exe',
    'sdset {#WINDOWS_SERVICE_NAME} D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCLCSWLOCRRC;;;BA)(A;;LC;;;AU)',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Upsert Key=Value — build-baked knobs from client/.env (via windows_vars.iss)
// must win on every install/upgrade. Never touches ALPHA_SERVER_URL / device tokens.
procedure SetEnvKey(const EnvPath, Key, Value: string);
var
  Content: AnsiString;
  Needle, NewLine: string;
  P, LineStart, LineEnd: Integer;
begin
  NewLine := Key + '=' + Value + #13#10;
  Needle := Key + '=';
  if not FileExists(EnvPath) then
  begin
    SaveStringToFile(EnvPath, NewLine, False);
    Exit;
  end;
  if not LoadStringFromFile(EnvPath, Content) then
    Exit;
  P := Pos(Needle, Content);
  if P = 0 then
  begin
    if (Length(Content) > 0) and (Content[Length(Content)] <> #10) then
      Content := Content + #13#10;
    Content := Content + NewLine;
    SaveStringToFile(EnvPath, Content, False);
    Exit;
  end;
  LineStart := P;
  LineEnd := P;
  while (LineEnd <= Length(Content)) and (Content[LineEnd] <> #10) do
    Inc(LineEnd);
  if LineEnd <= Length(Content) then
    Inc(LineEnd); // include LF
  Delete(Content, LineStart, LineEnd - LineStart);
  Insert(NewLine, Content, LineStart);
  SaveStringToFile(EnvPath, Content, False);
end;

procedure EnsureServiceEnvFile;
var
  DataDir: string;
  EnvPath: string;
begin
  DataDir := ExpandConstant('{commonappdata}\{#APP_MUTEX}\dlp');
  ForceDirectories(DataDir);
  EnvPath := DataDir + '\service.env';
  // Values come from client/.env at build (generate-windows-vars.sh → #defines).
  // Seed / heal ALPHA_SERVER_URL (http:// or https:// for nginx TLS). Do not clear device tokens.
  if '{#ALPHA_SERVER_URL}' <> '' then
    SetEnvKey(EnvPath, 'ALPHA_SERVER_URL', '{#ALPHA_SERVER_URL}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_ENABLED', '{#ALPHA_DLP_ENABLED}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_USB_BLOCK', '{#ALPHA_DLP_USB_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_WEB_BLOCK', '{#ALPHA_DLP_WEB_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_NETWORK_LOCKDOWN', '{#ALPHA_DLP_NETWORK_LOCKDOWN}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_APP_BLOCK', '{#ALPHA_DLP_APP_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_PORT_BLOCK', '{#ALPHA_DLP_PORT_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_DELETE_BLOCK', '{#ALPHA_DLP_DELETE_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_FILE_TRANSFER_BLOCK', '{#ALPHA_DLP_FILE_TRANSFER_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_STARTUP_BLOCK', '{#ALPHA_DLP_STARTUP_BLOCK}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_WALLPAPER', '{#ALPHA_DLP_WALLPAPER}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_LOGIN_REBOOT', '{#ALPHA_DLP_LOGIN_REBOOT}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_LOGIN_REBOOT_DELAY_SEC', '{#ALPHA_DLP_LOGIN_REBOOT_DELAY_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_POLICY_POLL_SEC', '{#ALPHA_DLP_POLICY_POLL_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_ENFORCE_TICK_SEC', '{#ALPHA_DLP_ENFORCE_TICK_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_APP_SWEEP_SEC', '{#ALPHA_DLP_APP_SWEEP_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_DNS_PIN_SEC', '{#ALPHA_DLP_DNS_PIN_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_TCP_KILL_SEC', '{#ALPHA_DLP_TCP_KILL_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_PORT_GUARD_SEC', '{#ALPHA_DLP_PORT_GUARD_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_DELETE_RECHECK_SEC', '{#ALPHA_DLP_DELETE_RECHECK_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_ALERT_SYNC_SEC', '{#ALPHA_DLP_ALERT_SYNC_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_PIPE_NAME', '{#WINDOWS_DLP_PIPE_NAME}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_WATCHDOG', '{#ALPHA_DLP_WATCHDOG}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_WATCHDOG_POLL_SEC', '{#ALPHA_DLP_WATCHDOG_POLL_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_AV_ENFORCE', '{#ALPHA_AV_ENFORCE}');
  // PC registration (MachineAccountWorker): the service registers the PC with this key.
  if '{#ALPHA_MACHINE_INSTALL_KEY}' <> '' then
    SetEnvKey(EnvPath, 'ALPHA_MACHINE_INSTALL_KEY', '{#ALPHA_MACHINE_INSTALL_KEY}');
  SetEnvKey(EnvPath, 'ALPHA_MACHINE_SYNC_SEC', '{#ALPHA_MACHINE_SYNC_SEC}');
  // Session / logon / camera blockers + production fail-closed profile (were shipped-default ON).
  SetEnvKey(EnvPath, 'ALPHA_DLP_PRODUCTION_PROFILE', '{#ALPHA_DLP_PRODUCTION_PROFILE}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_SINGLE_SESSION', '{#ALPHA_DLP_SINGLE_SESSION}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_SWITCH_IMMEDIATE', '{#ALPHA_DLP_SWITCH_IMMEDIATE}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_LOGON_HOURS', '{#ALPHA_DLP_LOGON_HOURS}');
  SetEnvKey(EnvPath, 'ALPHA_DLP_CAMERA_GATE', '{#ALPHA_DLP_CAMERA_GATE}');
  SetEnvKey(EnvPath, 'ALPHA_AV_GUARD_SEC', '{#ALPHA_AV_GUARD_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_AV_STATUS_SEC', '{#ALPHA_AV_STATUS_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_AV_QUICK_SCAN_HOURS', '{#ALPHA_AV_QUICK_SCAN_HOURS}');
  SetEnvKey(EnvPath, 'ALPHA_AV_ALLOWED_EXCLUSIONS', '{#ALPHA_AV_ALLOWED_EXCLUSIONS}');
  SetEnvKey(EnvPath, 'ALPHA_UPDATE_ENABLED', '{#ALPHA_UPDATE_ENABLED}');
  SetEnvKey(EnvPath, 'ALPHA_UPDATE_AUTO_INSTALL', '{#ALPHA_UPDATE_AUTO_INSTALL}');
  SetEnvKey(EnvPath, 'ALPHA_UPDATE_CHECK_INTERVAL_SEC', '{#ALPHA_UPDATE_CHECK_INTERVAL_SEC}');
  SetEnvKey(EnvPath, 'ALPHA_UPDATE_DOWNLOAD_JITTER_SEC', '{#ALPHA_UPDATE_DOWNLOAD_JITTER_SEC}');
end;

// Remove stale SCM registrations that still point at Program Files (x86) or a
// missing binary. Deny policy (hosts / AlphaAI-DLP-* FW) is intentionally left
// in place so an upgrade cannot open the endpoint while the service is stopped.
procedure MigrateLegacyDlpServiceRegistration;
var
  ResultCode: Integer;
  ImagePath: string;
  Pf86: string;
begin
  ImagePath := '';
  RegQueryStringValue(HKLM,
    'SYSTEM\CurrentControlSet\Services\{#WINDOWS_SERVICE_NAME}',
    'ImagePath', ImagePath);
  Pf86 := ExpandConstant('{pf32}');
  if (ImagePath <> '') and
     ((Pos(LowerCase(Pf86), LowerCase(ImagePath)) > 0) or
      (Pos('\program files (x86)\', LowerCase(ImagePath)) > 0) or
      (not FileExists(RemoveQuotes(ImagePath)))) then
  begin
    Log('Migrating legacy/stale DLP service ImagePath: ' + ImagePath);
    Exec('sc.exe', 'stop {#WINDOWS_SERVICE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('sc.exe', 'delete {#WINDOWS_SERVICE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec('ping', '127.0.0.1 -n 2 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

function WaitForDlpServiceRunning: Boolean;
var
  ResultCode: Integer;
  Attempt: Integer;
  StateFile: string;
  StateText: AnsiString;
begin
  Result := False;
  StateFile := ExpandConstant('{tmp}\alpha-dlp-svc-state.txt');
  // ~90 s: the first start after an upgrade is slow (new binaries scanned by Defender,
  // .NET first-run, models loading). 15 s was too short and left silent updates waiting.
  // Re-issue "sc start" every ~20 s in case the first start attempt was lost.
  for Attempt := 1 to 60 do
  begin
    if (Attempt mod 15) = 0 then
      Exec('sc.exe', 'start {#WINDOWS_SERVICE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    DeleteFile(StateFile);
    Exec('cmd.exe',
      '/C sc.exe query {#WINDOWS_SERVICE_NAME} | findstr /I "RUNNING" > "' + StateFile + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if FileExists(StateFile) and LoadStringFromFile(StateFile, StateText) then
    begin
      if Pos('RUNNING', UpperCase(StateText)) > 0 then
      begin
        Result := True;
        Exit;
      end;
    end;
    Exec('ping', '127.0.0.1 -n 2 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

function VerifyDlpServiceLocalSystem: Boolean;
var
  ObjName: string;
begin
  Result := False;
  ObjName := '';
  if not RegQueryStringValue(HKLM,
    'SYSTEM\CurrentControlSet\Services\{#WINDOWS_SERVICE_NAME}',
    'ObjectName', ObjName) then
    Exit;
  Result := (CompareText(ObjName, 'LocalSystem') = 0) or
            (CompareText(ObjName, '.\LocalSystem') = 0);
end;

function InstallDlpServiceVerified: Boolean;
var
  ResultCode: Integer;
  ExePath: string;
  ImagePath: string;
begin
  Result := False;
  ExePath := ExpandConstant('{app}\Service\{#WINDOWS_SERVICE_EXE_NAME}');
  if not FileExists(ExePath) then
  begin
    SuppressibleMsgBox(
      '{#MyAppName} setup cannot continue: the LocalSystem DLP service binary is missing.'#13#10#13#10 +
      'Expected:'#13#10 + ExePath + #13#10#13#10 +
      'Rebuild the Windows installer with the Service payload present.',
      mbError, MB_OK, IDOK);
    Exit;
  end;

  EnsureServiceEnvFile;
  MigrateLegacyDlpServiceRegistration;

  // Ensure no stale registration before create (upgrade already deleted; rollback may need recreate).
  Exec('sc.exe', 'stop {#WINDOWS_SERVICE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('sc.exe', 'delete {#WINDOWS_SERVICE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('ping', '127.0.0.1 -n 2 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  if not Exec('sc.exe',
    'create {#WINDOWS_SERVICE_NAME} binPath= "' + ExePath + '" start= auto DisplayName= "{#WINDOWS_SERVICE_DISPLAY_NAME}" obj= LocalSystem',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
  begin
    SuppressibleMsgBox(
      'Failed to register {#WINDOWS_SERVICE_NAME} as LocalSystem (sc create exit ' +
      IntToStr(ResultCode) + ').'#13#10 +
      'Setup will abort so this PC is not left without verified DLP.',
      mbError, MB_OK, IDOK);
    Exit;
  end;

  Exec('sc.exe',
    'description {#WINDOWS_SERVICE_NAME} "{#MyAppName} Security & DLP enforcement (USB / policy / alerts)."',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('sc.exe',
    'failure {#WINDOWS_SERVICE_NAME} reset= 86400 actions= restart/5000/restart/10000/restart/30000',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('sc.exe', 'start {#WINDOWS_SERVICE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  LockDlpServiceAcl;

  ImagePath := '';
  RegQueryStringValue(HKLM,
    'SYSTEM\CurrentControlSet\Services\{#WINDOWS_SERVICE_NAME}',
    'ImagePath', ImagePath);
  if (Pos(LowerCase(ExpandConstant('{app}\Service')), LowerCase(ImagePath)) = 0) or
     (not VerifyDlpServiceLocalSystem) or
     (not WaitForDlpServiceRunning) then
  begin
    SuppressibleMsgBox(
      '{#MyAppName} DLP service failed verified startup.'#13#10#13#10 +
      'ImagePath: ' + ImagePath + #13#10 +
      'Expected LocalSystem + RUNNING under {app}\Service.'#13#10#13#10 +
      'Reboot and re-run setup. Firewall/hosts deny artifacts were left in place.',
      mbError, MB_OK, IDOK);
    Exit;
  end;

  Result := True;
end;

procedure InstallDlpService;
begin
  // Compatibility wrapper for DeinitializeSetup rollback path.
  if not InstallDlpServiceVerified then
    Log('InstallDlpService: verification failed');
end;

procedure RemoveDlpService;
begin
  // Only reached after teardown.ok (removal code). Prefer SYSTEM maintenance task.
  ClearDlpWebBlock;
  RestoreUsbStorage;
  StopDeleteDlpServiceAsSystem;
end;

// ────────────────────────────────────────────────
// InitializeSetup — do NOT stop/delete DLP yet (user may cancel the wizard).
// Only free the tracker UI process so AppMutex does not block setup.
// ────────────────────────────────────────────────
function InitializeSetup: Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  GInstallSucceeded := False;
  GServiceWasStoppedForUpgrade := False;
  GNeedsRestart := False;
  Exec('taskkill', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Runs immediately before files are installed — MUST unlock Service\*.dll.
// Non-empty Result aborts setup BEFORE file copy (Inno changes nothing; we
// re-start the service in DeinitializeSetup if we had stopped it).
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Attempt: Integer;
  ResultCode: Integer;
begin
  NeedsRestart := False;
  GNeedsRestart := False;
  KillRunningInstance;

  for Attempt := 1 to 5 do
  begin
    if (not ProcessExists('{#WINDOWS_SERVICE_EXE_NAME}')) and ServiceDllUnlocked then
    begin
      Result := '';
      Exit;
    end;
    StopDeleteDlpServiceForUpgrade;
    Exec('ping', '127.0.0.1 -n 2 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;

  if not ProcessExists('{#WINDOWS_SERVICE_EXE_NAME}') then
  begin
    // Process gone but rename probe still failed — use reboot replace for Service\*.
    if not ServiceDllUnlocked then
    begin
      NeedsRestart := True;
      GNeedsRestart := True;
    end;
    Result := '';
    Exit;
  end;

  // Hard abort: service still running → do not partially overwrite files.
  Result :=
    'Could not stop the Alpha AI Tracker DLP service, so setup cannot replace ' +
    'Service\AlphaAITracker.Service.dll (Access Denied).'#13#10#13#10 +
    'Reboot this PC and run the installer again. No application files were changed.';
end;

// ────────────────────────────────────────────────
// InitializeUninstall — Alpha AI Tracker ONLY.
// Rule (2026-12-04): only two ways to remove the tracker —
//   1. the web (Device Specs → PCs → Remove tracker): the service writes teardown.ok
//      and runs this uninstaller as SYSTEM;
//   2. a Windows ADMINISTRATOR account (Control Panel / Apps & features): client.exe
//      --admin-uninstall asks the service, which checks the caller and the signed-in
//      user are administrators, then clears every policy.
// A standard account can never uninstall (not even by typing an admin password).
// ────────────────────────────────────────────────
function InitializeUninstall: Boolean;
var
  ResultCode: Integer;
begin
  // Only CHECK who is uninstalling here: Windows asks "Are you sure?" after this, and a "No"
  // must leave the tracker fully working. Nothing is cleared until usUninstall below.
  ResultCode := -1;
  if not Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--admin-uninstall --check-only', ExpandConstant('{app}'),
      SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := -1;
  if ResultCode <> 0 then
  begin
    SuppressibleMsgBox(
      '{#MyAppName} can only be uninstalled by a Windows administrator.'#13#10#13#10 +
      'Sign in with an administrator account and uninstall again, or ask your administrator '#13#10 +
      'to remove it from the web: Device Specs → PCs → Remove tracker.'#13#10#13#10 +
      'This restriction applies only to {#MyAppName}.',
      mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;
  Result := True;
end;

// Confirmed ("Yes" / silent): tell the web, clear every policy, then stop + delete the service
// before any file is removed.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--admin-uninstall', ExpandConstant('{app}'),
    SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // Safety net: never leave Windows Firewall on "block all outgoing" (Alpha's lockdown set it;
  // Windows' default is allow) and drop any leftover Alpha firewall rule.
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -Command "Set-NetFirewallProfile -Profile Domain,Private,Public -DefaultOutboundAction Allow; ' +
    'Get-NetFirewallRule -DisplayName ''AlphaAI*'',''Block QUIC'' -ErrorAction SilentlyContinue | Remove-NetFirewallRule"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // Safety net: the web desktop wallpaper must not outlive the tracker. The service already put
  // every account's own wallpaper back (--admin-uninstall); this only catches what it could not
  // (signed-in accounts): policy values pointing into our wallpaper folder are removed.
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -Command "$wp = ''' + ExpandConstant('{commonappdata}') + '\{#APP_MUTEX}\wallpaper\''; ' +
    '$def = Join-Path $env:WINDIR ''Web\Wallpaper\Windows\img0.jpg''; if (-not (Test-Path -LiteralPath $def)) { $def = '''' }; ' +
    'Get-ChildItem -LiteralPath ''Registry::HKEY_USERS'' -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match ''^S-1-(5-21|12-1)(-\d+){4}$'' } | ForEach-Object { ' +
    '$h = ''Registry::HKEY_USERS\'' + $_.PSChildName; $s = $h + ''\Software\Microsoft\Windows\CurrentVersion\Policies''; ' +
    '$p = (Get-ItemProperty -LiteralPath ($s + ''\System'') -Name Wallpaper -ErrorAction SilentlyContinue).Wallpaper; ' +
    'if ($p -and $p.StartsWith($wp, [StringComparison]::OrdinalIgnoreCase)) { ' +
    'Remove-ItemProperty -LiteralPath ($s + ''\System'') -Name Wallpaper,WallpaperStyle -ErrorAction SilentlyContinue; ' +
    'Remove-ItemProperty -LiteralPath ($s + ''\ActiveDesktop'') -Name NoChangingWallPaper -ErrorAction SilentlyContinue }; ' +
    '$c = (Get-ItemProperty -LiteralPath ($h + ''\Control Panel\Desktop'') -Name Wallpaper -ErrorAction SilentlyContinue).Wallpaper; ' +
    'if ($c -and $c.StartsWith($wp, [StringComparison]::OrdinalIgnoreCase)) { ' +
    'Set-ItemProperty -LiteralPath ($h + ''\Control Panel\Desktop'') -Name Wallpaper -Value $def -ErrorAction SilentlyContinue } }"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // Safety net: the AppLocker rules the service loaded through Windows' MDM channel (what
  // Windows 11 Pro really enforces) must never outlive the tracker. The service removes them
  // in --admin-uninstall; this catches a service that was not running. The MDM WMI bridge
  // only answers LocalSystem, hence the one-shot SYSTEM task.
  RunSystemCmd('"' + ExpandConstant('{sys}') + '\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -Command "' +
    'foreach ($c in ''MDM_AppLocker_ApplicationLaunchRestrictions01_EXE03'',''MDM_AppLocker_MSI03'',' +
    '''MDM_AppLocker_ApplicationLaunchRestrictions01_StoreApps03'',''MDM_AppLocker_Script03'') { ' +
    'Get-CimInstance -Namespace root\cimv2\mdm\dmmap -ClassName $c -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.ParentID -like ''*/ApplicationLaunchRestrictions/AlphaAI'' } | Remove-CimInstance -ErrorAction SilentlyContinue }" >nul 2>&1');
  Exec('ping', '127.0.0.1 -n 6 -w 1000', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill', '/F /IM {#WINDOWS_SERVICE_EXE_NAME}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // Removal authorised: the service guard task must not bring the service back.
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "{#WINDOWS_SERVICE_NAME}-Guard" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  DeleteFile(ExpandConstant('{app}\Service\service-guard.ps1'));
  // Kill + settle before SCM delete so file deletion does not hit Error 32.
  KillRunningInstance;
  RemoveDlpService;
end;

// Quiet-install Microsoft Visual C++ 2015-2022 (x64 + x86) from {app}\redist.
// Exit 0 = ok, 1638 = newer/same already installed, 3010 = ok + reboot needed.
// Writes {app}\redist\vc_redist_install.log so lab PCs can prove what ran.
function PsQuote(const S: string): string;
var
  T: string;
begin
  T := S;
  StringChangeEx(T, '''', '''''', True);
  Result := '''' + T + '''';
end;

// Run a program and wait at most TimeoutSec. A child that never returns (e.g. vc_redist
// waiting on a busy Windows Installer, certutil stuck) is killed with exit 1460
// (ERROR_TIMEOUT) instead of holding a silent auto-update open until the updater's
// safety timer ends the whole setup. Optional OutFile receives stdout+stderr.
function ExecWithTimeout(const Exe, Params, WorkDir: string; TimeoutSec: Integer;
  const OutFile: string; var ResultCode: Integer): Boolean;
var
  Script: string;
begin
  Script := ExpandConstant('{tmp}\aat-exec-timeout.ps1');
  SaveStringToFile(Script,
    '$psi = New-Object System.Diagnostics.ProcessStartInfo' + #13#10 +
    '$psi.FileName = ' + PsQuote(Exe) + #13#10 +
    '$psi.Arguments = ' + PsQuote(Params) + #13#10 +
    '$psi.WorkingDirectory = ' + PsQuote(WorkDir) + #13#10 +
    '$psi.UseShellExecute = $false' + #13#10 +
    '$psi.CreateNoWindow = $true' + #13#10 +
    '$out = ' + PsQuote(OutFile) + #13#10 +
    'if ($out) { $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true }' + #13#10 +
    'try { $p = [System.Diagnostics.Process]::Start($psi) } catch { if ($out) { Set-Content -LiteralPath $out -Value $_.Exception.Message }; exit 2 }' + #13#10 +
    'if ($out) { $o = $p.StandardOutput.ReadToEndAsync(); $e = $p.StandardError.ReadToEndAsync() }' + #13#10 +
    'if (-not $p.WaitForExit(' + IntToStr(TimeoutSec * 1000) + ')) {' + #13#10 +
    '  try { $p.Kill() } catch {}' + #13#10 +
    '  if ($out) { Set-Content -LiteralPath $out -Value ''TIMEOUT after ' + IntToStr(TimeoutSec) + ' s'' }' + #13#10 +
    '  exit 1460' + #13#10 +
    '}' + #13#10 +
    'if ($out) { Set-Content -LiteralPath $out -Value ($o.Result + $e.Result) }' + #13#10 +
    'exit $p.ExitCode' + #13#10,
    False);
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  DeleteFile(Script);
end;

// True when the VC++ 2015-2022 runtime for Arch ('x64'/'x86') is already installed at the
// same or a newer build than the bundled redistributable — then the (slow, Windows
// Installer-bound) redist run is skipped. Every upgrade of an existing tracker hits this.
function VcRuntimeUpToDate(const Arch, ExePath: string): Boolean;
var
  Key: string;
  Installed, Major, Bld: Cardinal;
  MS, LS: Cardinal;
  RootKey: Integer;
begin
  Result := False;
  Key := 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\' + Arch;
  if Arch = 'x64' then RootKey := HKLM64 else RootKey := HKLM32;
  if not RegQueryDWordValue(RootKey, Key, 'Installed', Installed) or (Installed <> 1) then Exit;
  if not RegQueryDWordValue(RootKey, Key, 'Major', Major) then Exit;
  if not RegQueryDWordValue(RootKey, Key, 'Bld', Bld) then Exit;
  if not GetVersionNumbers(ExePath, MS, LS) then
  begin
    Result := True; // runtime present, bundled version unreadable: do not reinstall
    Exit;
  end;
  Result := (Major > (MS shr 16)) or ((Major = (MS shr 16)) and (Bld >= (LS shr 16)));
end;

procedure InstallOneVcRedist(const ExeName, Arch: string; var LogText: string);
var
  ExePath: string;
  ResultCode: Integer;
  Ok: Boolean;
begin
  ExePath := ExpandConstant('{app}\redist\' + ExeName);
  if not FileExists(ExePath) then
  begin
    LogText := LogText + ExeName + ': MISSING' + #13#10;
    Exit;
  end;
  if VcRuntimeUpToDate(Arch, ExePath) then
  begin
    LogText := LogText + ExeName + ': already installed — skipped' + #13#10;
    Exit;
  end;
  // /install /quiet /norestart — official VS 2015-2022 redistributable switches.
  // At most 3 min: it can otherwise wait forever on a busy Windows Installer.
  Ok := ExecWithTimeout(ExePath, '/install /quiet /norestart', ExpandConstant('{app}\redist'),
    180, '', ResultCode);
  if not Ok then
    LogText := LogText + ExeName + ': Exec failed (GetLastError path)' + #13#10
  else if ResultCode = 1460 then
    LogText := LogText + ExeName + ': TIMEOUT after 180 s — skipped' + #13#10
  else if (ResultCode = 0) or (ResultCode = 1638) or (ResultCode = 3010) then
    LogText := LogText + ExeName + ': OK exit=' + IntToStr(ResultCode) + #13#10
  else
    LogText := LogText + ExeName + ': FAILED exit=' + IntToStr(ResultCode) + #13#10;
  if ResultCode = 3010 then
    GNeedsRestart := True;
end;

procedure InstallVcRedists;
var
  LogPath, LogText: string;
begin
  ForceDirectories(ExpandConstant('{app}\redist'));
  LogText := 'VC++ redistributable install ' + GetDateTimeString('yyyy-mm-dd hh:nn:ss', '-', ':') + #13#10;
  WizardForm.StatusLabel.Caption := 'Installing Visual C++ runtime (x64)…';
  InstallOneVcRedist('vc_redist.x64.exe', 'x64', LogText);
  WizardForm.StatusLabel.Caption := 'Installing Visual C++ runtime (x86)…';
  InstallOneVcRedist('vc_redist.x86.exe', 'x86', LogText);
  LogPath := ExpandConstant('{app}\redist\vc_redist_install.log');
  SaveStringToFile(LogPath, LogText, False);
end;

// Trust the organisation TLS root CA (nginx HTTPS, e.g. mkcert) machine-wide so the
// tracker AND the LocalSystem DLP service accept https://<server>. The bake copies the
// PUBLIC certificate to {app}\tls\rootCA.pem (publish/ensure-tls-ca.sh); no file = no-op.
// Silent on success. On failure the error is logged to {app}\tls\ca_install.log and
// shown in a message box — also under /VERYSILENT /SUPPRESSMSGBOXES (MsgBox is not
// suppressible) — except when setup runs as SYSTEM (silent auto-update in session 0,
// where nobody can see or click the box and it would block the update forever).
// A failure does NOT abort setup: the PC keeps the old trust state and IT can re-run
//   certutil -addstore -f Root "<app>\tls\rootCA.pem"
procedure InstallOneTlsCa(CaPath, LogPath: string);
var
  CertUtil, Output, Msg: string;
  ResultCode: Integer;
  Ok: Boolean;
  Raw: AnsiString;
begin
  WizardForm.StatusLabel.Caption := 'Installing organisation security certificate…';
  CertUtil := ExpandConstant('{sys}\certutil.exe');
  DeleteFile(LogPath);

  // Output goes to the log; at most 60 s so a stuck certutil cannot hold a silent update.
  Ok := ExecWithTimeout(CertUtil, '-f -addstore Root "' + CaPath + '"', ExpandConstant('{sys}'),
    60, LogPath, ResultCode);

  Output := '';
  if LoadStringFromFile(LogPath, Raw) then
    Output := Trim(String(Raw));

  if Ok and (ResultCode = 0) then
  begin
    Log('InstallOrgTlsCa: trusted ' + CaPath + ' in LocalMachine\Root');
    Exit;
  end;

  if not Ok then
    Msg := 'Could not start certutil.exe (' + SysErrorMessage(ResultCode) + ').'
  else
    Msg := 'certutil exit code ' + IntToStr(ResultCode) + '.';
  SaveStringToFile(LogPath, #13#10 + 'RESULT: FAILED — ' + Msg + #13#10, True);
  Log('InstallOrgTlsCa: FAILED — ' + Msg + ' ' + Output);

  if CompareText(GetUserNameString, 'SYSTEM') = 0 then
    Exit;

  SuppressibleMsgBox(
    '{#MyAppName} could not install the organisation security certificate.'#13#10#13#10 +
    Msg + #13#10 + Output + #13#10#13#10 +
    'Without it this PC cannot connect to the server over HTTPS ' +
    '("The SSL connection could not be established").'#13#10#13#10 +
    'Fix: run as Administrator:'#13#10 +
    '  certutil -addstore -f Root "' + CaPath + '"'#13#10#13#10 +
    'Log: ' + LogPath,
    mbError, MB_OK, IDOK);
end;

// Main root CA (tls\rootCA.pem) + every extra CA (tls\extra\*.pem, e.g. the FortiGate
// SSL-inspection CA), each into LocalMachine\Root. A missing file / folder is a no-op.
procedure InstallOrgTlsCa;
var
  FindRec: TFindRec;
  ExtraDir: string;
begin
  if FileExists(ExpandConstant('{app}\tls\rootCA.pem')) then
    InstallOneTlsCa(ExpandConstant('{app}\tls\rootCA.pem'), ExpandConstant('{app}\tls\ca_install.log'))
  else
    Log('InstallOrgTlsCa: no bundled root CA — skipped');

  ExtraDir := ExpandConstant('{app}\tls\extra');
  if FindFirst(ExtraDir + '\*.pem', FindRec) then
  begin
    try
      repeat
        if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY = 0 then
          InstallOneTlsCa(ExtraDir + '\' + FindRec.Name, ExtraDir + '\' + ChangeFileExt(FindRec.Name, '') + '_install.log');
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    // CRT system install BEFORE service start — face ORT / vpx need it on clean Win10.
    InstallVcRedists;
    // TLS trust BEFORE service start — the DLP service pulls policy over https at once.
    InstallOrgTlsCa;
    if not InstallDlpServiceVerified then
      RaiseException(
        'DLP service failed verified LocalSystem startup. Setup aborted; ' +
        'existing firewall/hosts deny artifacts were preserved.');
    GInstallSucceeded := True;
  end;
end;

// If setup is cancelled / fails after we stopped the DLP service, Inno rolls back
// replaced files automatically. Re-register + start the (restored) service so the
// machine is not left without DLP after a failed upgrade.
procedure DeinitializeSetup();
begin
  if GInstallSucceeded then
    Exit;
  if not GServiceWasStoppedForUpgrade then
    Exit;
  if FileExists(ExpandConstant('{app}\Service\{#WINDOWS_SERVICE_EXE_NAME}')) then
    InstallDlpService;
end;

function NeedRestart(): Boolean;
begin
  // True when Service DLL stayed locked after process exit (restartreplace pending).
  Result := GNeedsRestart;
end;

procedure InitializeWizard;
begin
  WizardForm.LicenseAcceptedRadio.Checked := True;
end;
