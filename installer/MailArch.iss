; Inno Setup script for MailArch. Built by .github/workflows/build.yml:
;   iscc /DAppVersion=0.1.0 /DSourceDir=<publish folder> installer\MailArch.iss
; Installs for the current user only (no admin prompt). Uninstalling leaves the
; mail archive and settings in place.

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif

[Setup]
AppId={{6E2B7C1A-4F0D-4E59-9A0B-3D7C2F9A51E4}
AppName=MailArch
AppVersion={#AppVersion}
AppPublisher=MailArch
DefaultDirName={localappdata}\Programs\MailArch
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputBaseFilename=MailArch-{#AppVersion}-setup
SetupIconFile=..\src\MailArch.App\Assets\MailArch.ico
UninstallDisplayIcon={app}\MailArch.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\MailArch.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\MailArch"; Filename: "{app}\MailArch.exe"
Name: "{userdesktop}\MailArch"; Filename: "{app}\MailArch.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MailArch.exe"; Description: "Start MailArch"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{cmd}"; Parameters: "/c taskkill /im MailArch.exe /f"; Flags: runhidden; RunOnceId: "StopMailArch"

[Registry]
; MailArch adds this itself when "Start with Windows" is on; remove it on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "MailArch"; ValueType: none; Flags: uninsdeletevalue dontcreatekey

[Messages]
FinishedLabel=MailArch is installed. Your mail archive is never removed by uninstalling: delete its folder yourself if you no longer want it.
