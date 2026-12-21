; Compile with Build-Windows.ps1 after it verifies the staged portable payload.
#ifndef AppVersion
  #define AppVersion "5.0.1"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\WatchTogether-" + AppVersion + "-win-x64"
#endif
#define AppExe "WatchTogether.Desktop.exe"

[Setup]
AppId={{E54C90A2-38D2-49DF-A47C-CC5E3E66372D}
AppName=Watch Together
AppVersion={#AppVersion}
VersionInfoVersion={#GetVersionNumbersString(AddBackslash(PublishDir) + AppExe)}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoTextVersion={#AppVersion}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={autopf}\Watch Together
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\src\WatchTogether.Desktop\Assets\WatchTogether.ico
UninstallDisplayIcon={app}\{#AppExe}
OutputDir=..\artifacts
OutputBaseFilename=WatchTogether-{#AppVersion}-win-x64-Setup
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Keep user state in LocalAppData\WatchTogether outside the installation.
Source: "{#PublishDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\THIRD_PARTY_LICENSES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\*"; Excludes: "\LICENSE,\THIRD_PARTY_LICENSES.md"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Watch Together"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\Watch Together"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Description: "Launch Watch Together"; Flags: nowait postinstall skipifsilent
