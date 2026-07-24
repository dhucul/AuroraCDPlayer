; Inno Setup script for Aurora CD Player.
; Build (name the csproj, not the folder: a bare `dotnet publish` here picks up the
; .slnx and refuses a solution-level --output):
;   dotnet publish AuroraCDPlayer.csproj -c Release -r win-x64 --self-contained true -o dist\publish
;   "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\AuroraCDPlayer.iss
; Produces dist\AuroraCDPlayerSetup.exe from the self-contained publish in dist\publish.

#define MyAppName "Aurora CD Player"
#define MyAppVersion "1.0.2"
#define MyAppPublisher "David Hucul"
#define MyAppExeName "AuroraCDPlayer.exe"

[Setup]
AppId={{6C325F6B-45E8-4A1D-8C58-AB68D7CA375E}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\AuroraCDPlayer
DefaultGroupName=Aurora CD Player
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\Assets\AuroraCDPlayer.ico
; Install machine-wide into Program Files, which {autopf} only resolves to when setup is
; elevated - with PrivilegesRequired=lowest it silently becomes %LOCALAPPDATA%\Programs
; instead. This asks for UAC once, at install time; the player itself still runs
; unelevated, since reading a disc needs no elevation.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Reliable in-place upgrade: detect & close a running instance and don't auto-restart.
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
OutputDir=..\dist
OutputBaseFilename=AuroraCDPlayerSetup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion=1.0.2.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Wipe the install folder before copying so an older install is fully replaced.
Type: filesandordirs; Name: "{app}\*"

[Files]
; The entire self-contained app (exe + .NET runtime), so no runtime prerequisite.
Source: "..\dist\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
