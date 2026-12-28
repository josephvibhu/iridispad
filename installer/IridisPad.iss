; IridisPad — Production Inno Setup Script (generates IridisPad-Setup.exe)
; Build locally with Inno Setup 6 (iscc installer\IridisPad.iss) or automatically via GitHub Actions!

#define MyAppName "IridisPad"
#define MyAppVersion "1.5.1"
#define MyAppPublisher "IridisPad Open-Source"
#define MyAppExeName "IridisPad.exe"

[Setup]
AppId={{8E92D6F1-93B2-4F5A-A9C4-71B09E8A1301}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\IridisPad
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
OutputDir=..\dist
OutputBaseFilename=IridisPad-Setup-v{#MyAppVersion}-win-x64
SetupIconFile=..\src\PadSync.Hub\iridispad.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "autostart"; Description: "Start IridisPad silently in System Tray with Windows (0% GPU)"; GroupDescription: "Startup:"; Flags: unchecked
Name: "btpowerfix"; Description: "Apply Windows USB/Bluetooth Low-Latency & Firewall Rules (Recommended)"; GroupDescription: "Performance Tweaks:"

[Files]
Source: "..\dist\IridisPad-Portable\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\iridispad.ico"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\iridispad.ico"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "IridisPad"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\Fix-Bluetooth-Power.ps1"""; StatusMsg: "Applying Windows USB/Bluetooth power & Firewall optimizations..."; Flags: runhidden waituntilterminated; Tasks: btpowerfix
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
