; Wraps a published win-x64 folder into a Windows installer. Needs Inno Setup 6.
; usage: ISCC.exe /DPublishDir=<absolute published folder> Packaging\playroom.iss
; The folder should already contain the Visual C++ runtime, see .github/workflows/package.yml.

#ifndef PublishDir
  #error Pass the published win-x64 folder with /DPublishDir=<absolute path>
#endif

; read from the app itself, so the installer can't claim a different version. the part after + is the commit
#define AppExe PublishDir + "\playroom.exe"
#define AppVersion GetStringFileInfo(AppExe, "ProductVersion")
#if Pos("+", AppVersion) > 0
  #define AppVersion Copy(AppVersion, 1, Pos("+", AppVersion) - 1)
#endif
#if AppVersion == ""
  #error Could not read the version of playroom.exe
#endif
#define AppUrl "https://github.com/gabors0/playroom"

[Setup]
; updates find the existing install through this id, so it must never change
AppId={{0378606A-71BD-46AE-8434-68D2FC76E1EF}
AppName=playroom
AppVersion={#AppVersion}
AppVerName=playroom {#AppVersion}
AppPublisher=gabors0
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#GetVersionNumbersString(AppExe)}
VersionInfoProductTextVersion={#AppVersion}

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

; installs for the current user without an admin prompt, or for everyone when asked to.
; settings and caches stay in %LOCALAPPDATA%\playroom, which neither updates nor uninstalling touch
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\playroom
DisableProgramGroupPage=yes
DisableWelcomePage=no
CloseApplications=yes

LicenseFile=..\LICENSE
SetupIconFile=..\Assets\playroom.ico
UninstallDisplayIcon={app}\playroom.exe
WizardStyle=modern

OutputDir=..\artifacts
OutputBaseFilename=playroom-win-x64-setup
Compression=lzma2/max
SolidCompression=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

; VLC loads every plugin it finds, so don't leave old ones behind when updating
[InstallDelete]
Type: filesandordirs; Name: "{app}\libvlc"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\playroom"; Filename: "{app}\playroom.exe"
Name: "{autodesktop}\playroom"; Filename: "{app}\playroom.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\playroom.exe"; Description: "{cm:LaunchProgram,playroom}"; Flags: nowait postinstall skipifsilent
; the app passes /relaunch=1 when it updates itself (Services/InnoInstaller.cs). an update for all users
; runs as admin, but the app shouldn't
Filename: "{app}\playroom.exe"; Flags: nowait runasoriginaluser; Check: RelaunchRequested

[Code]
function RelaunchRequested: Boolean;
begin
  Result := ExpandConstant('{param:relaunch|0}') = '1';
end;
