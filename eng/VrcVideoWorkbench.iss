#ifndef AppVersion
  #define AppVersion "0.1.0-preview.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\windows\publish"
#endif
#ifndef MetadataDir
  #define MetadataDir "..\artifacts\windows\metadata"
#endif

[Setup]
AppId={{D185E5C3-EC98-4A21-9F8A-62B76986A9A7}
AppName=VRC Video Workbench
AppVersion={#AppVersion}
AppPublisher=SHIROH4
DefaultDirName={localappdata}\Programs\VrcVideoWorkbench
DefaultGroupName=VRC Video Workbench
PrivilegesRequired=lowest
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputBaseFilename=VrcVideoWorkbench-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\VrcWorkbench.App.exe
CloseApplications=yes
RestartApplications=no

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#MetadataDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MetadataDir}\sbom.cdx.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MetadataDir}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#MetadataDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MetadataDir}\LICENSE-DECISION.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#MetadataDir}\CHANGELOG-RELEASE.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\VRC Video Workbench"; Filename: "{app}\VrcWorkbench.App.exe"
Name: "{autodesktop}\VRC Video Workbench"; Filename: "{app}\VrcWorkbench.App.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Run]
Filename: "{app}\VrcWorkbench.App.exe"; Description: "Launch VRC Video Workbench"; Flags: postinstall nowait skipifsilent

; App data is intentionally stored under %LOCALAPPDATA%\VrcVideoWorkbench and is retained when uninstalling.
