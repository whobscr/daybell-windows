# Development

## Requirements

- Windows 10 or 11 for building and running the WPF desktop application.
- .NET 10 SDK.
- Python 3.11 for the local audio runtime tests and sidecar.
- Git.
- Inno Setup 6 only when building the installer locally.

Visual Studio Community with the .NET desktop development workload is optional; the .NET SDK and another editor are sufficient.

## Build and test

Run from the repository root in PowerShell:

```powershell
python -m unittest discover -s runtime/tests -v
dotnet restore DayBell.sln
dotnet build DayBell.sln --configuration Release
dotnet test DayBell.sln --configuration Release
dotnet run --project src/DayBell.Windows/DayBell.Windows.csproj
```

The Python tests cover the local audio worker. The .NET solution contains the WPF client and its supporting Core/runtime projects.

## Build the installer

See [RELEASE.md](RELEASE.md) for the full self-contained publish and Inno Setup commands. The installer output is `artifacts/DayBell-Setup.exe`.

## Current application structure

DayBell for Windows is a native WPF/.NET 10 desktop client. The current implementation includes:

- Meeting and recurrence management, local SQLite state and scheduled alarms.
- Tray lifecycle, single-instance activation and per-user startup.
- PersonalHub authentication, durable mutation outbox, synchronization and conflict resolution.
- Google Calendar integration with server-first projection.
- Meeting Workspace with notes, transcript segments and Meeting Intelligence.
- Optional local audio processing and live capture primitives.

This is a repository-level implementation summary, not a guarantee that every hardware-dependent workflow has been validated. See [CURRENT_STATUS.md](CURRENT_STATUS.md) for current boundaries and [features/README.md](features/README.md) for behavior by feature.

## CI runner routing

- Pull-request validation runs on GitHub-hosted Windows runners.
- Pushes to `main` and version-tag release builds use the separately registered self-hosted Windows runner.
- Manual installer packaging runs on a GitHub-hosted Windows runner.

The workflow files are the executable source of truth: `.github/workflows/ci.yml`, `ci-main.yml`, `release.yml` and `package.yml`.
