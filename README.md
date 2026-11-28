# DayBell for Windows

Native Windows desktop client for DayBell, designed to provide the same alarm, recurrence, offline and PersonalHub synchronization capabilities as the Android client.

## Status

The project is being implemented in phases. See [ROADMAP.md](docs/ROADMAP.md) for implemented versus planned functionality. To connect a Windows device, follow [the pairing guide](docs/WINDOWS_PAIRING.md). Google Calendar account setup is documented in [Google Calendar connection](docs/GOOGLE_CALENDAR.md).

## Technology

- C# 14 / .NET 10 LTS
- WPF + XAML, MVVM
- Material Design 3-inspired DayBell design system
- SQLite for durable local state
- PersonalHub REST + WebSocket synchronization
- Windows Task Scheduler for alarm execution

## Build

Requires the .NET 10 SDK and Windows (WPF is Windows-only).

```powershell
dotnet restore DayBell.sln
dotnet build DayBell.sln --configuration Release
dotnet test DayBell.sln --configuration Release
```

## Windows installation

DayBell is distributed as a single self-contained Windows x64 installer, `DayBell-Setup.exe`. Run it to install DayBell, create a Start menu entry and (optionally) a desktop shortcut. Download the latest `DayBell-Setup.exe` from [GitHub Releases](https://github.com/whobscr/daybell-windows/releases). See [the release guide](docs/RELEASE.md) for versioning and updates, [the operations guide](docs/OPERATIONS.md) for troubleshooting and data handling, and [the Ansible handoff](ansible/README.md) for managed Windows deployment.

## Development

Read `AGENTS.md`, `docs/ARCHITECTURE.md`, `docs/DAYBELL_SYNC.md`, and `docs/ROADMAP.md` before making architectural changes.
