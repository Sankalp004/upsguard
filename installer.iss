; Inno Setup script for the native C# build of UPSGuard.
;
; Build the payload first:
;   dotnet publish src\UPSGuard.App\UPSGuard.App.csproj -c Release -r win-x64 ^
;     --self-contained true -p:PublishSingleFile=false -o dist\UPSGuard
;
; Then compile this file with ISCC.exe. The installer is per-user; the two
; SYSTEM scheduled tasks are installed by UPSGuard.exe --install-boot, which
; raises its own UAC prompt. No PowerShell or helper scripts are shipped.

#define AppName "UPSGuard"
#define AppVersion "1.4.1"
#define AppPublisher "UPSGuard"
#define AppExe "UPSGuard.exe"
#define DataDir "{localappdata}\UPSGuard"

[Setup]
; Stable AppId for in-place upgrades of the native build.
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
SetupIconFile=src\UPSGuard.App\assets\upsguard.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; The app is stopped explicitly in PrepareToInstall, including the SYSTEM
; monitor. Restart Manager cannot close that one as a standard user.
CloseApplications=no
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Start UPSGuard automatically when I sign in"; GroupDescription: "Startup"; Flags: checkedonce
Name: "bootmonitor"; Description: "Keep watching before sign-in (SYSTEM task, needs administrator)"; GroupDescription: "Startup"; Flags: checkedonce
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Leftovers from the Python build. Removing them keeps an in-place upgrade from
; leaving dead scripts or a PyInstaller _internal folder behind.
Type: filesandordirs; Name: "{app}\_internal"
Type: files; Name: "{app}\elevated-setup.ps1"
Type: files; Name: "{app}\streamfix.ps1"
Type: files; Name: "{app}\watchdog.ps1"
Type: files; Name: "{app}\cancel-shutdown.cmd"
Type: files; Name: "{app}\elevated-setup-result.txt"
Type: files; Name: "{app}\streamfix-result.txt"

[Files]
Source: "dist\UPSGuard\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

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
; Registers UPSGuard-Boot (startup + every 5 min) and UPSGuard-Watchdog (every
; 5 min) as SYSTEM tasks. The exe self-elevates, so this still works when the
; installer itself ran as the signed-in user.
Filename: "{app}\{#AppExe}"; \
    Parameters: "--install-boot --data ""{#DataDir}"""; \
    StatusMsg: "Installing the pre-sign-in boot monitor..."; \
    Flags: runhidden waituntilterminated; Tasks: bootmonitor
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Flags: nowait runhidden runasoriginaluser; Check: WizardSilent

[UninstallRun]
; Stop the signed-in app first, then remove tasks, Run key and user data with
; the app's own native cleanup (it raises UAC for the SYSTEM tasks).
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden; RunOnceId: "StopUPSGuard"
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall-cleanup --data ""{#DataDir}"""; \
    Flags: runhidden waituntilterminated; RunOnceId: "RemoveAllTasks"; \
    Check: FileExists(ExpandConstant('{app}\{#AppExe}'))

[UninstallDelete]
; Program files plus the data folder (config, logs, runtime state). Upgrades do
; not uninstall first, so settings survive a version update.
Type: filesandordirs; Name: "{app}"
Type: filesandordirs; Name: "{#DataDir}"

[Code]
{ The native build and the Python build use the same AppId so a C# upgrade can
  replace a C# install in place. The Python build has a SYSTEM monitor that can
  hold the exe open and its own tasks/scripts, so require a clean uninstall of
  that build first rather than half-upgrading it. }
function InitializeSetup(): Boolean;
begin
  if FileExists(ExpandConstant('{localappdata}\Programs\UPSGuard\elevated-setup.ps1')) then
  begin
    MsgBox('The Python build of UPSGuard is still installed.' + #13#10#13#10 +
      'Uninstall it first from Settings > Apps (back up %LOCALAPPDATA%\UPSGuard\config.json ' +
      'first if you want to keep your settings), then run this installer again.',
      mbError, MB_OK);
    Result := False;
  end
  else
    Result := True;
end;

{ Stop the app and pause the tasks before the payload is replaced. schtasks is
  used only by the installer; the app itself registers tasks through COM. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\schtasks.exe'),
    '/Change /TN UPSGuard-Boot /DISABLE', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\schtasks.exe'),
    '/Change /TN UPSGuard-Watchdog /DISABLE', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /F', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode);
  { The app was stopped on purpose: remove only the crash marker. The tray
    ownership file stays until the new build replaces it, so a five-minute boot
    check cannot mistake the brief gap for "no signed-in watcher". }
  DeleteFile(ExpandConstant('{#DataDir}\runtime\last-exit.json'));
  Result := '';
end;
