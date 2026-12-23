; Compile with Build-Windows.ps1 after it verifies the staged portable payload.
#ifndef AppVersion
  #define AppVersion "5.3.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\WatchTogether-" + AppVersion + "-win-x64"
#endif
#define AppExe "WatchTogether.Desktop.exe"

[Setup]
AppId={{E54C90A2-38D2-49DF-A47C-CC5E3E66372D}
AppName=WatchTogether
AppVersion={#AppVersion}
VersionInfoVersion={#GetVersionNumbersString(AddBackslash(PublishDir) + AppExe)}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoTextVersion={#AppVersion}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={autopf}\Watch Together
DisableProgramGroupPage=yes
AppMutex=WatchTogetherDesktopMutex
CloseApplications=yes
RestartApplications=yes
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
Name: "{userprograms}\WatchTogether"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\WatchTogether"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[InstallDelete]
Type: files; Name: "{userprograms}\Watch Together.lnk"
Type: files; Name: "{userdesktop}\Watch Together.lnk"

[Run]
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Description: "Launch WatchTogether"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Flags: nowait skipifnotsilent runasoriginaluser; Check: ShouldRelaunchAfterSilentUpdate

[Code]
function ShouldRelaunchAfterSilentUpdate: Boolean;
var
  I: Integer;
  HasRestartFlag, IsVerySilent: Boolean;
begin
  HasRestartFlag := False;
  IsVerySilent := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/RESTARTAPPLICATIONS') = 0 then
      HasRestartFlag := True
    else if CompareText(ParamStr(I), '/VERYSILENT') = 0 then
      IsVerySilent := True;
  end;
  Result := WizardSilent and not IsVerySilent and HasRestartFlag and
    not CheckForMutexes('WatchTogetherDesktopMutex');
end;
