# Windows package

## Chosen distribution format

The first supported distribution format is a **self-contained Windows x64 folder package distributed as a ZIP archive**.

This is intentionally preferred over MSIX or a traditional installer for the first release:

- The application currently integrates with the current user's Task Scheduler, tray lifecycle and per-user DPAPI stores; it does not require machine-wide installation.
- A self-contained publish includes the .NET runtime, so end users do not need to install the .NET Desktop Runtime separately.
- A ZIP keeps installation and rollback simple while the upgrade/data-preservation behavior is validated.
- Keeping the publish output as a folder (rather than a single-file executable) avoids unnecessary single-file complications with WPF and native SQLite dependencies.

The package targets `win-x64`. ARM64 and x86 packages are not currently produced. The package is portable in the sense that it does not require an installer; application data and credentials remain in the current Windows user's LocalAppData/DPAPI scope and are not stored inside the ZIP.

## Build locally

On Windows with the .NET 10 SDK:

```powershell
dotnet restore src/DayBell.Windows/DayBell.Windows.csproj --runtime win-x64
dotnet publish src/DayBell.Windows/DayBell.Windows.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish -p:PublishProfile=WinX64SelfContained
Compress-Archive -Path artifacts/publish/* -DestinationPath artifacts/DayBell-win-x64.zip
```

The publish profile is `src/DayBell.Windows/Properties/PublishProfiles/WinX64SelfContained.pubxml`.

## CI package

Run the **Windows package** workflow manually from GitHub Actions. It builds the self-contained ZIP and uploads it as the `daybell-windows-win-x64` workflow artifact for 14 days. This is a validation/distribution artifact, not yet a versioned GitHub Release.

## Installation and data

Extract the ZIP to a user-writable directory and launch `DayBell.Windows.exe`. Do not extract over a running instance. Existing application data remains under the current user's LocalAppData and is not removed by replacing the application folder. Exit the application before replacing files during an update.

No code-signing certificate or signed installer is included in this stage. Signing and versioned release publication are tracked in the next release milestone.
