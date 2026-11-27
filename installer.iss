; Inno Setup script for UPSGuard.
; Build the exe first (build.ps1), then compile this file with ISCC.exe.
;
; What this installer changes is listed in README.md, section
; "What the installer changes". Keep the uninstall half of that list in step
; with elevated-setup.ps1 and [UninstallDelete] below.

#define AppName "UPSGuard"
#define AppVersion "1.2.3"
#define AppPublisher "UPSGuard"
#define AppExe "UPSGuard.exe"

[Setup]
AppId={{A3F1C2D4-7B6E-4A91-9C2D-5E8F1B0A3C77}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=dist
OutputBaseFilename=UPSGuard-Setup-{#AppVersion}
SetupIconFile=assets\upsguard.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; The app is stopped explicitly in PrepareToInstall, including the SYSTEM
; monitor. Restart Manager cannot close that one as a standard user and would
; abort the upgrade with exit code 5.
CloseApplications=no
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Start UPSGuard automatically when I sign in"; GroupDescription: "Startup"; Flags: checkedonce
Name: "bootmonitor"; Description: "Keep watching before sign-in (boot monitor, needs administrator)"; GroupDescription: "Startup"; Flags: checkedonce
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "dist\UPSGuard\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Stream-repair worker + elevated-setup script: stable paths next to the exe
; so scheduled tasks can invoke them without the _MEIPASS temp dir.
Source: "streamfix.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "elevated-setup.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "watchdog.ps1"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{#AppName} settings"; Filename: "{app}\{#AppExe}"; Parameters: "--settings"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Same value the tray's "Start with Windows" toggle manages, so the two agree.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"" --tray"; \
    Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Installs UPSGuard-Boot (SYSTEM, AtStartup + 5 min repetition). The script
; self-elevates when the installer is running as a standard user.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\elevated-setup.ps1"" -Mode install-boot -DataDir ""{localappdata}\UPSGuard"""; \
    StatusMsg: "Installing the pre-sign-in boot monitor..."; \
    Flags: runhidden waituntilterminated; Tasks: bootmonitor
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Flags: nowait runhidden runasoriginaluser; Check: WizardSilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden; RunOnceId: "StopUPSGuard"
; Removes UPSGuard-Boot (SYSTEM), StreamFix, AutoStart, Watchdog, the Run-key
; value and the runtime ownership files. Self-elevates through UAC because the
; uninstaller normally runs with the user's own token.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\elevated-setup.ps1"" -Mode remove-all -DataDir ""{localappdata}\UPSGuard"""; \
    Flags: runhidden waituntilterminated; RunOnceId: "RemoveAllTasks"

[UninstallDelete]
; Program files and the two result files the helper scripts write.
Type: filesandordirs; Name: "{app}\_internal"
Type: files; Name: "{app}\{#AppExe}"
Type: files; Name: "{app}\elevated-setup-result.txt"
Type: files; Name: "{app}\streamfix-result.txt"
; User data (config, logs, runtime state). Removed so an uninstall leaves no
; settings, tasks or ownership files behind. Upgrades do not uninstall first,
; so settings survive a version update.
Type: filesandordirs; Name: "{localappdata}\UPSGuard"

[Code]
{ Stop the signed-in app before replacing its exe. Inno's CloseApplications
  would otherwise send WM_QUERYENDSESSION and wait; older builds keep running,
  which aborts the install. The watchdog is paused for the few seconds needed
  so it cannot relaunch the old build halfway through. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  { The boot task must not revive a SYSTEM monitor while files are replaced. }
  if IsTaskSelected('bootmonitor') then
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Change /TN UPSGuard-Boot /DISABLE', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/Change /TN UPSGuard-Watchdog /DISABLE', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  { Kills the tray and, when this installer is elevated, the SYSTEM monitor. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  { This stop is deliberate. Remove only the crash marker; the current tray
    ownership file stays until the new build replaces it, so a five-minute
    boot check cannot mistake the brief gap for "no signed-in watcher". }
  DeleteFile(ExpandConstant('{localappdata}\UPSGuard\runtime\last-exit.json'));
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  { ssDone is after [Run], so the freshly started tray owns the watcher before
    the watchdog (or the boot task) is allowed to start another copy. }
  if CurStep = ssDone then
  begin
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Change /TN UPSGuard-Watchdog /ENABLE', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if IsTaskSelected('bootmonitor') then
      Exec(ExpandConstant('{sys}\schtasks.exe'), '/Change /TN UPSGuard-Boot /ENABLE', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

{ After the files are gone, warn if a task survived (for example because the
  UAC prompt was declined). The goal is an uninstall with no leftovers, and a
  silent failure would be worse than this message. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  Leftovers: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    Leftovers := '';
    if Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN UPSGuard-Boot', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
      Leftovers := Leftovers + '  - UPSGuard-Boot (SYSTEM boot task)' + #13#10;
    if Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN UPSGuard-Watchdog', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
      Leftovers := Leftovers + '  - UPSGuard-Watchdog' + #13#10;
    if Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN UPSGuard-AutoStart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
      Leftovers := Leftovers + '  - UPSGuard-AutoStart' + #13#10;
    if Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN UPSGuard-StreamFix', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
      Leftovers := Leftovers + '  - UPSGuard-StreamFix' + #13#10;
    if Leftovers <> '' then
      MsgBox('UPSGuard was uninstalled, but these scheduled tasks could not be removed:' + #13#10 + #13#10 +
             Leftovers + #13#10 +
             'An administrator can delete them in Task Scheduler. Everything else was removed.',
             mbError, MB_OK);
  end;
end;
