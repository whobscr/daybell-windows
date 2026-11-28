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

## Windows package

The first distribution target is a self-contained Windows x64 ZIP package. See [the release guide](docs/RELEASE.md) for local publishing and the manual GitHub Actions package workflow.

## Development

Read `AGENTS.md`, `docs/ARCHITECTURE.md`, `docs/DAYBELL_SYNC.md`, and `docs/ROADMAP.md` before making architectural changes.
