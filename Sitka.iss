; Sitka installer (Inno Setup 6)
;
; Wraps the self-contained publish folder (publish\) produced by
;   dotnet publish -c Release --self-contained true -o publish
; Build it with make-installer.bat, or let GitHub Actions do it
; (.github/workflows/release.yml). The version normally comes from
; the release tag via /DAppVersion=...; the default below covers
; local builds that pass no version.
;
; The uninstaller removes only the program folder. The library and
; settings in %LOCALAPPDATA%\Sitka are the user's data and are left
; alone, so they survive uninstalls and upgrades.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "Sitka"
#define AppPublisher "Andrew Kordula"
#define AppExeName "Sitka.exe"

[Setup]
; The AppId is the install's permanent identity: upgrades find the
; existing install through it, so it must never change.
AppId={{CF2427C9-6E36-47EB-982B-09DB2E575FE8}
AppName={#AppName}
AppVersion={#AppVersion}
; Without these two, Inno registers the app in Settings as
; "Sitka version 1.0.0"; pinning both keeps the entry name plain
; "Sitka", with the version in its own field where it belongs.
AppVerName={#AppName}
UninstallDisplayName={#AppName}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\Sitka
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Per-user install: no administrator rights, no UAC prompt.
PrivilegesRequired=lowest
OutputDir=installer-output
OutputBaseFilename=Sitka-Setup
SetupIconFile=Assets\sitka.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
; The published app. .pdb files are build by-products, not shipped.
Source: "publish\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion; Excludes: "*.pdb"
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
