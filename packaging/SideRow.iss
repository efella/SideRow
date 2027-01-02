; Compile with Build-Windows.ps1 after it verifies the staged portable payload.
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\SideRow-" + AppVersion + "-win-x64"
#endif
#define AppExe "SideRow.Desktop.exe"

[Setup]
AppId={{F7A96478-B09F-4492-A636-06151F7A183F}
AppName=SideRow
AppVersion={#AppVersion}
VersionInfoVersion={#GetVersionNumbersString(AddBackslash(PublishDir) + AppExe)}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoTextVersion={#AppVersion}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={autopf}\SideRow
DisableProgramGroupPage=yes
AppMutex=SideRowDesktopMutex
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=yes
SetupIconFile=..\src\SideRow.Desktop\Assets\SideRow.ico
UninstallDisplayIcon={app}\{#AppExe}
OutputDir=..\artifacts
OutputBaseFilename=SideRow-{#AppVersion}-win-x64-Setup
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Version 1.0 ran rooms in a bundled Node.js. Setup created this folder, so it can go.
Type: filesandordirs; Name: "{app}\peer"
Type: files; Name: "{app}\licenses\Node-LICENSE.txt"

[Files]
; Keep user state in LocalAppData\SideRow outside the installation.
Source: "{#PublishDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\THIRD_PARTY_LICENSES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\*"; Excludes: "\LICENSE,\THIRD_PARTY_LICENSES.md"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\SideRow"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\SideRow"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\siderow"; ValueType: string; ValueName: ""; ValueData: "URL:SideRow Protocol"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\siderow"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\siderow\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"",0"
Root: HKA; Subkey: "Software\Classes\siderow\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""

[Run]
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Description: "Launch SideRow"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Flags: nowait skipifnotsilent runasoriginaluser; Check: ShouldRelaunchAfterSilentUpdate

[Code]
function ShouldRelaunchAfterSilentUpdate: Boolean;
begin
  Result := WizardSilent and
    (ExpandConstant('{param:AUTOLAUNCH|0}') = '1') and
    (not CheckForMutexes('SideRowDesktopMutex'));
end;
