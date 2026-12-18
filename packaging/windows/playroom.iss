; Playroom Windows x64 installer script (Inno Setup 6)
; Compiles via:
;   ISCC.exe /DAppVersion=1.0.0 /DAppNumericVersion=1.0.0.0 ^
;     /DPublishDir="...\staged-win-x64" /DOutputDir="...\dist\windows" ^
;     /DOutputBaseFilename="playroom-setup-1.0.0-win-x64" ^
;     packaging\windows\playroom.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef AppNumericVersion
  #define AppNumericVersion "1.0.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\..\dist\windows\staged-win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\dist\windows"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "playroom-setup-" + AppVersion + "-win-x64"
#endif

#define AppName "Playroom"
#define AppPublisher "gabors0"
#define AppURL "https://github.com/gabors0/playroom"
#define AppExeName "playroom.exe"

[Setup]
; Fixed GUID so future releases upgrade in place. Never regenerate this value.
AppId={{0378606A-71BD-46AE-8434-68D2FC76E1EF}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductName={#AppName}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoDescription={#AppName} Setup

; 64-bit Windows 10+ only
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

; Per-user install by default (no UAC prompt), with option to install for all users
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes

; Close running instances cleanly during upgrades and preserve %LOCALAPPDATA%\playroom
CloseApplications=yes
RestartApplications=yes

LicenseFile=..\..\LICENSE
SetupIconFile=..\..\Assets\playroom.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}

OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableWelcomePage=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\{#AppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "{#AppExeName}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

; Note: User data in %LOCALAPPDATA%\playroom (settings.json, cache, downloaded tools
; such as yt-dlp.exe/deno.exe/ffmpeg.exe) is intentionally preserved across upgrades
; and uninstalls. No playroom:// URL protocol handler is registered here.
