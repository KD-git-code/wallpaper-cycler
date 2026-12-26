; WallpaperCycle Inno Setup Installer Script
; Update-compatible per-user installer with automatic running-instance shutdown & relaunch.

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#define MyAppName "WallpaperCycle"
#define MyAppPublisher "Krishneal"
#define MyAppURL "https://github.com/KD-git-code/wallpaper-cycler"
#define MyAppExeName "WallpaperCycle.exe"
#define MyAppMutex "Local\WallpaperCycle.SingleInstance"
#define MyPublishDir "publish"

[Setup]
; Stable GUID: future installers with this same AppId automatically detect
; and upgrade any existing installation in-place without creating duplicates.
AppId={{7B6E8C3A-4E91-4D2B-A9F5-6C1E2D8A4B70}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=WallpaperCycle-Setup-{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
; Process shutdown and relaunch are handled automatically in [Code] PrepareToInstall / InitializeUninstall
; so upgrades never block the user with a manual "please close the app" prompt.
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Start {#MyAppName} automatically with Windows"; GroupDescription: "Additional options:"; Flags: checkedonce
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional icons:"; Flags: unchecked

[Files]
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Matches Services/StartupRegistration.cs so toggling "Start with Windows" in-app stays in sync.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
; Interactive install: checked by default so user can launch immediately.
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
; Silent/automated upgrade: relaunch automatically if an instance was running before the upgrade.
Filename: "{app}\{#MyAppExeName}"; Flags: nowait skipifnotsilent; Check: WasAppRunningBeforeInstall

[Code]
var
  AppWasRunning: Boolean;

function IsAppRunning(): Boolean;
begin
  Result := CheckForMutexes('{#MyAppMutex}');
end;

function WasAppRunningBeforeInstall(): Boolean;
begin
  Result := AppWasRunning;
end;

procedure StopRunningApp();
var
  ResultCode: Integer;
  Attempts: Integer;
begin
  if not IsAppRunning() then
    Exit;

  // Attempt graceful termination first so WallpaperCycle can flush its wallpaper state.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#MyAppExeName} /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  Attempts := 0;
  while IsAppRunning() and (Attempts < 15) do
  begin
    Sleep(100);
    Attempts := Attempts + 1;
  end;

  // Fallback force-close if the tray app had no top-level window to receive WM_CLOSE.
  if IsAppRunning() then
  begin
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName} /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Attempts := 0;
    while IsAppRunning() and (Attempts < 20) do
    begin
      Sleep(100);
      Attempts := Attempts + 1;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  AppWasRunning := IsAppRunning();
  if AppWasRunning then
  begin
    Log('Detected running {#MyAppExeName}; stopping cleanly before installing/updating.');
    StopRunningApp();
  end;
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if IsAppRunning() then
  begin
    Log('Detected running {#MyAppExeName}; stopping cleanly before uninstalling.');
    StopRunningApp();
  end;
end;
