; Inno Setup script for Metrix.
; - Unattended-capable: /VERYSILENT /SUPPRESSMSGBOXES works with no further input.
; - Fixed, non-user-selectable install folder so future updates (see Services/UpdateChecker.cs)
;   can always find the same path and silently replace the exe in place.
; - Per-user folder (no admin needed to install/update) -- the app itself still elevates at
;   runtime on its own for FPS/ETW, which is unrelated to where it's installed.
; - Creates a desktop shortcut by default, even under a silent install.
#define MyAppName "Metrix"
#define MyAppVersion "1.0.10"
#define MyAppExeName "Metrix.App.exe"
#define MyAppPublisher "davidfores-dev"
#define MyAppURL "https://github.com/davidfores-dev/Metrix"

[Setup]
AppId={{B6E2B6B0-6B36-4C9F-9A6E-8E6C7A6B1F3B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\{#MyAppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=no
PrivilegesRequired=lowest
OutputDir=output
OutputBaseFilename=Metrix-Setup
SetupIconFile=..\Metrix.App\Metrix.App.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=force
RestartApplications=no

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "Crear un acceso directo en el escritorio"; GroupDescription: "Accesos directos:"; Flags: checkedonce

[Files]
Source: "..\Metrix.App\bin\Release\net10.0-windows\win-x64\publish\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; No "skipifsilent": the auto-updater relies on this to relaunch Metrix after a silent
; unattended update, same as a normal post-install launch.
Filename: "{app}\{#MyAppExeName}"; Flags: nowait postinstall
