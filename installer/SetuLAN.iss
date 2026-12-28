; SetuLAN Windows 11 Installer (Inno Setup 6+)
; Packages the published self-contained win-x64 SetuLAN.Desktop build into SetuLANSetup.exe.
; Usage:
;   dotnet publish SetuLAN.Desktop/SetuLAN.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
;   iscc installer\SetuLAN.iss

#define MyAppName "SetuLAN"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Satish Yadav"
#define MyAppURL "https://www.satishyadav.in"
#define MyAppExeName "SetuLAN.Desktop.exe"
#define MyFirewallRuleName "SetuLAN (Private LAN)"

#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

#ifndef IconFile
  #define IconFile "..\SetuLAN.Desktop\Assets\SetuLAN.ico"
#endif

[Setup]
AppId={{8E3C6F4D-4B12-4F8A-9C3E-7B1A2D5E6F01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
DisableProgramGroupPage=auto
OutputDir=..\dist\installer
OutputBaseFilename=SetuLANSetup
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\Assets\SetuLAN.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Per-user install by default (no unnecessary UAC elevation); allows switching to All Users (HKLM) when desired.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "contextmenu"; Description: "Add ""Send with SetuLAN"" to Windows Explorer right-click menu (files & folders)"; GroupDescription: "Shell integration:"
Name: "firewallrule"; Description: "Add Windows Defender Firewall inbound rule (Private networks only)"; GroupDescription: "Network access:"; Check: IsAdminInstallMode

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#IconFile}"; DestDir: "{app}\Assets"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\SetuLAN.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\SetuLAN.ico"; Tasks: desktopicon

[Registry]
; HKA maps cleanly to HKCU (per-user, no elevation) or HKLM (all users, when elevated).
; All keys carry uninsdeletekey so uninstall cleanly removes the Explorer context menu.

; Files: *\shell\SendWithSetuLAN
Root: HKA; Subkey: "Software\Classes\*\shell\SendWithSetuLAN"; ValueType: string; ValueName: ""; ValueData: "Send with SetuLAN"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\*\shell\SendWithSetuLAN"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Assets\SetuLAN.ico"""; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\*\shell\SendWithSetuLAN\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey; Tasks: contextmenu

; Folders: Directory\shell\SendWithSetuLAN
Root: HKA; Subkey: "Software\Classes\Directory\shell\SendWithSetuLAN"; ValueType: string; ValueName: ""; ValueData: "Send with SetuLAN"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\Directory\shell\SendWithSetuLAN"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Assets\SetuLAN.ico"""; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\Directory\shell\SendWithSetuLAN\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey; Tasks: contextmenu

[Run]
; Optional Private-network Windows Defender Firewall inbound rule (only when elevated / admin install mode)
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#MyFirewallRuleName}"" dir=in action=allow program=""{app}\{#MyAppExeName}"" profile=private enable=yes"; Flags: runhidden waituntilterminated; StatusMsg: "Configuring Windows Defender Firewall rule (Private networks)..."; Tasks: firewallrule; Check: IsAdminInstallMode

Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Cleanly remove the Private-network firewall rule on uninstall (if installed elevated)
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#MyFirewallRuleName}"" program=""{app}\{#MyAppExeName}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveSetuLANFirewallRule"; Check: IsAdminInstallMode
