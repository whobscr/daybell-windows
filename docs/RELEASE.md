# Windows installer

## Distribution

DayBell is distributed as a single **self-contained Windows x64 installer**, `DayBell-Setup.exe`.

The installer is built with Inno Setup and bundles the published application together with the .NET runtime. End users do not need to install .NET separately.

## Install and launch

1. Download `DayBell-Setup.exe` from the latest successful Windows installer workflow artifact (or, once versioned releases are enabled, from GitHub Releases).
2. Run the installer.
3. Keep the desktop shortcut option enabled if you want a DayBell icon on the desktop.
4. Finish setup and launch DayBell from the desktop shortcut or the Start menu.

The installer is per-user and does not require administrator privileges. By default, it installs under `%LOCALAPPDATA%\Programs\DayBell`. The Start menu shortcut is always created; the desktop shortcut is selected by default and can be disabled in setup.

## Updates and uninstall

Run a newer `DayBell-Setup.exe` to update the existing installation. The installer uses a stable application ID and remembers the previous installation directory.

Uninstall DayBell through **Settings → Apps → Installed apps** (or the Start menu uninstall entry). The installer does not place user data inside the application directory and does not remove the user's data when uninstalling. SQLite data, settings and DPAPI-protected credentials remain under the user's LocalAppData scope.

Close DayBell before installing an update. The installer closes applications that are using files being replaced.

## Build locally

On Windows with the .NET 10 SDK and Inno Setup 6 installed:

```powershell
dotnet restore src/DayBell.Windows/DayBell.Windows.csproj --runtime win-x64
dotnet publish src/DayBell.Windows/DayBell.Windows.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish -p:PublishProfile=WinX64SelfContained
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" installer/DayBell.iss
```

The installer script is `installer/DayBell.iss`. The output is `artifacts/DayBell-Setup.exe`.

## CI

Run the **Windows installer** workflow manually from GitHub Actions. It publishes the self-contained app, installs Inno Setup on the runner, compiles the installer and uploads `daybell-windows-installer` for 14 days.

The current installer version is a bootstrap value (`0.1.0`). Centralized versioning and version-tagged GitHub Releases are a separate Phase 6 step.

## Code signing

The installer is currently unsigned. Windows SmartScreen may show an unknown-publisher warning. A trusted code-signing certificate and protected CI secrets are required before signing can be enabled; the workflow does not pretend to sign without them.
