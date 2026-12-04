# Windows installer and releases

## Distribution

DayBell is distributed as a single **self-contained Windows x64 installer**, `DayBell-Setup.exe`.

The installer is built with Inno Setup and bundles the published application together with the .NET runtime. End users do not need to install .NET separately.

## Install and launch

1. Open the repository's [GitHub Releases](https://github.com/whobscr/daybell-windows/releases).
2. Download `DayBell-Setup.exe` from the latest release.
3. Run the installer.
4. Keep the desktop shortcut option enabled if you want a DayBell icon on the desktop.
5. Choose whether DayBell should start automatically when you sign in to Windows.
6. Finish setup and launch DayBell from the desktop shortcut or the Start menu.

The installer is per-user and does not require administrator privileges. By default, it installs under `%LOCALAPPDATA%\\Programs\\DayBell`. The Start menu shortcut is always created; the desktop shortcut and automatic startup are selected by default on a first installation and can be disabled in setup. Updates preserve the existing automatic-startup preference.

## Updates and uninstall

Run a newer `DayBell-Setup.exe` to update the existing installation. The installer uses a stable application ID and remembers the previous installation directory.

Uninstall DayBell through **Settings → Apps → Installed apps** (or the Start menu uninstall entry). The installer does not place user data inside the application directory and does not remove the user's data when uninstalling. SQLite data, settings and DPAPI-protected credentials remain under the user's LocalAppData scope.

Close DayBell before installing an update. The installer closes applications that are using files being replaced.

## Versioning

`Directory.Build.props` is the single source of truth for the development/default version and assembly metadata. The current development version is `0.1.106`.

A release is created by pushing a version tag in the form `vMAJOR.MINOR.PATCH`, for example:

```powershell
git tag v0.1.9
git push origin v0.1.9
```

The **Versioned Windows release** workflow validates the tag, applies that version to the .NET assemblies and installer, runs build/tests, publishes a self-contained win-x64 app, builds `DayBell-Setup.exe`, and creates a GitHub Release with generated notes and the installer attached. A prerelease suffix such as `v0.2.0-rc.1` is also accepted. Assembly/FileVersion metadata uses the numeric `MAJOR.MINOR.PATCH.0` portion; InformationalVersion retains the full tag version.

Do not reuse or move an already published version tag. Publish a new tag for every release.

## Code signing

Windows releases are intentionally published unsigned. The project does not currently use or require an Authenticode certificate. Windows may show an unknown-publisher / SmartScreen warning; do not treat the absence of a signature as a failed or incomplete release.

## Build locally

On Windows with the .NET 10 SDK and Inno Setup 6 installed:

```powershell
dotnet restore src/DayBell.Windows/DayBell.Windows.csproj --runtime win-x64
dotnet publish src/DayBell.Windows/DayBell.Windows.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish -p:PublishProfile=WinX64SelfContained
& "${env:ProgramFiles(x86)}\\Inno Setup 6\\ISCC.exe" installer/DayBell.iss
```

The installer script is `installer/DayBell.iss`. The output is `artifacts/DayBell-Setup.exe`.

## CI

Pull request CI builds and tests the solution and compiles the installer. The **Windows installer** workflow can also be run manually to produce a short-lived validation artifact. Versioned public downloads are published through GitHub Releases by pushing a version tag.
