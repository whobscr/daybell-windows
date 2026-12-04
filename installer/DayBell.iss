#define MyAppName "DayBell"
#ifndef AppVersion
  #define AppVersion "0.1.106"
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

[CustomMessages]
english.StartupGroup=Startup:
english.AutostartTask=Start DayBell automatically when I sign in to Windows
russian.StartupGroup=Автозагрузка:
russian.AutostartTask=Запускать DayBell автоматически при входе в Windows

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: checkedonce
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:StartupGroup}"; Flags: checkedonce

[Files]
Source: "..\\artifacts\\publish\\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; The application owns HKCU\\...\\Run and reconciles it with StartupEnabled.
; The installer seeds the preference only for a first-time installation.

[Icons]
Name: "{autoprograms}\\DayBell"; Filename: "{app}\\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\\{#MyAppExeName}"
Name: "{autodesktop}\\DayBell"; Filename: "{app}\\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\\{#MyAppExeName}"; Tasks: desktopicon

[Code]

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // Seed the preference once. Updates must preserve the user's existing choice.
  if CurStep = ssPostInstall then
  begin
    if not RegValueExists(HKCU, 'Software\DayBell', 'StartupEnabled') then
    begin
      if WizardIsTaskSelected('autostart') then
        RegWriteDWordValue(HKCU, 'Software\DayBell', 'StartupEnabled', 1)
      else
        RegWriteDWordValue(HKCU, 'Software\DayBell', 'StartupEnabled', 0);
    end;
  end;
  if CurStep = ssPostInstall then
    ;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RegDeleteValue(HKCU, 'Software\\Microsoft\\Windows\\CurrentVersion\\Run', 'DayBell');
end;

[Run]
Filename: "{app}\\{#MyAppExeName}"; Description: "Launch DayBell"; Flags: nowait postinstall skipifsilent
