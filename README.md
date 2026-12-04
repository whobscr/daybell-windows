# DayBell for Windows

Native Windows desktop client for DayBell, designed to provide the same alarm, recurrence, offline and PersonalHub synchronization capabilities as the Android client.

## Status

The Windows client is implemented. Current repository status and validation limits are in [docs/CURRENT_STATUS.md](docs/CURRENT_STATUS.md). Feature-specific behavior is documented in [docs/features/README.md](docs/features/README.md). To connect a Windows device, follow [the PersonalHub token connection guide](docs/PERSONALHUB_CONNECTION.md).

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

DayBell is distributed as a single self-contained Windows x64 installer, `DayBell-Setup.exe`. Run it to install DayBell, create a Start menu entry and (optionally) a desktop shortcut. Download the latest `DayBell-Setup.exe` from [GitHub Releases](https://github.com/whobscr/daybell-windows/releases). See [the release guide](docs/RELEASE.md) for versioning and updates and [the operations guide](docs/OPERATIONS.md) for troubleshooting and data handling.

## Development

Read `AGENTS.md` and `docs/CURRENT_STATUS.md`, then inspect only the feature contract and source files relevant to the change.
