; Kes Automation - Inno Setup installer script (Inno Setup 7).
; Build with ..\pack-installer.ps1; the payload is prepared in ..\.artifacts\release.

#define MyAppName "Kes Automation"
#define MyAppVersion "1.0.0"
#define MyAppExeName "Kes.Gui.exe"

[Setup]
AppId={{30F6E1F1-DC0F-45DD-B039-79A712C265AD}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppName}
DefaultDirName={autopf}\KesAutomation
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\.artifacts\installer
OutputBaseFilename=KesAutomation-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
CloseApplications=yes
RestartApplications=no
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion=1.0.0.0
VersionInfoDescription={#MyAppName} Setup

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\.artifacts\release\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifexist "..\.artifacts\seed-configs\task-profiles.json"
Source: "..\.artifacts\seed-configs\task-profiles.json"; DestDir: "{localappdata}\KesAutomation\configs"; Flags: onlyifdoesntexist uninsneveruninstall
#endif
#ifexist "..\.artifacts\seed-configs\app-preferences.json"
Source: "..\.artifacts\seed-configs\app-preferences.json"; DestDir: "{localappdata}\KesAutomation\configs"; Flags: onlyifdoesntexist uninsneveruninstall
#endif
#ifexist "..\.artifacts\seed-configs\session-selections.json"
Source: "..\.artifacts\seed-configs\session-selections.json"; DestDir: "{localappdata}\KesAutomation\configs"; Flags: onlyifdoesntexist uninsneveruninstall
#endif

[Icons]
Name: "{userprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{userprograms}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\logs"
Type: filesandordirs; Name: "{app}\diagnostics"
