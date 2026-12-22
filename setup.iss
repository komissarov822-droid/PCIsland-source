[Setup]
AppName=PC Dynamic Island
AppVersion=0.1
DefaultDirName={autopf}\PCIsland
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=PCIslandSetup
CloseApplications=yes
[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
[Icons]
Name: "{autoprograms}\PC Dynamic Island"; Filename: "{app}\PCIsland.exe"
[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PCIsland"; ValueData: """{app}\PCIsland.exe"""; Flags: uninsdeletevalue
[Run]
; право читать ETW для PresentMon (группа Performance Log Users, действует после повторного входа)
Filename: "powershell.exe"; Parameters: "-NoProfile -Command ""Add-LocalGroupMember -SID S-1-5-32-559 -Member '{username}'"""; Flags: runhidden
Filename: "{app}\PCIsland.exe"; Flags: postinstall nowait runasoriginaluser
[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/f /im PCIsland.exe"; Flags: runhidden; RunOnceId: "kill"
