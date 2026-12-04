#define MyAppName "DayBell"
#ifndef AppVersion
  #define AppVersion "0.1.91"
#endif
#define MyAppVersion AppVersion
#define MyAppPublisher "DayBell"
#define MyAppExeName "DayBell.Windows.exe"

[Setup]
AppId={{8E4E9D1C-5E6A-4C8D-9F9D-3C2B2C7F6A41}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\DayBell
DefaultGroupName=DayBell
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\artifacts
OutputBaseFilename=DayBell-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\\src\\DayBell.Windows\\Assets\\daybell.ico
UninstallDisplayName=DayBell
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=yes
RestartApplications=no
UsePreviousAppDir=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: checkedonce
Name: "autostart"; Description: "Start DayBell automatically when I sign in to Windows"; GroupDescription: "Startup:"; Flags: checkedonce
Name: "autostart"; Description: "Запускать DayBell автоматически при входе в Windows"; Languages: russian; GroupDescription: "Автозагрузка:"; Flags: checkedonce

[Files]
Source: "..\\artifacts\\publish\\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKCU; Subkey: "Software\\Microsoft\\Windows\\CurrentVersion\\Run"; ValueType: string; ValueName: "DayBell"; ValueData: """""{app}\\{#MyAppExeName}"""""; Flags: uninsdeletevalue

[Icons]
Name: "{autoprograms}\\DayBell"; Filename: "{app}\\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\\{#MyAppExeName}"
Name: "{autodesktop}\\DayBell"; Filename: "{app}\\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\\{#MyAppExeName}"; Description: "Launch DayBell"; Flags: nowait postinstall skipifsilent
